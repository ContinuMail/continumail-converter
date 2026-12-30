// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using PSTFileFormat;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// Reads every block, page and map of a finished PST once, and the header, and compares the checksum, the ID and the signature. The other
/// checks read what they compare, and that is not everything: not the rows of the list of mails in a folder, for example.
/// A block that something names has to be in the tree of blocks as well. One that is there and that nothing names is only lost space.
/// Nothing is taken from the writer or from pages that the library keeps. Windows can answer from its own memory, so this
/// finds what was written wrongly or changed since, and not a disk that fails later. It does not tell whether a value is the right one.
/// No checksum covers the filling of a block and the lowest bit of its ID, which readers ignore, and the first four bytes of the file, which
/// are looked at when it is opened. Only for a PST that we made: one from Outlook can have other values at the end of its header.
/// </summary>
internal static class PstBlocks
{
    private const int Page = 512, PageEnd = PageTrailer.OffsetFromPageStart, LargestBlock = 8192;
    private const int NodeRoot = 180 + 36, BlockRoot = 180 + 52;
    private const byte Whole = 0;    // a block, not a page

    /// <param name="Kind">The kind of page, or <see cref="Whole"/> for a block.</param>
    /// <param name="Size">The length of the data in a block.</param>
    private readonly record struct Piece(long At, ulong Id, ushort Size, byte Kind)
    {
        internal int Length => Kind == Whole ? Block.GetTotalBlockLength(Size) : Page;
    }

    /// <exception cref="InvalidChecksumException">Something is damaged. The same error as when the other checks read a damaged block.</exception>
    internal static void Check(IReadOnlyList<string> files, CancellationToken token)
    {
        foreach (string path in files)
        {
            FileStream? file = null;
            TransientFileRetry.Run(() => file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0));
            using (file) Check(file!, token);
        }
    }

    internal static void Check(FileStream file, CancellationToken token) => new Reader(file, token).Check();

    private sealed class Reader(FileStream file, CancellationToken token)
    {
        // Blocks are written in the order of their IDs, nearly. So the blocks of a part of the tree lie together, and
        // a PST of 50 GB does not need a list of all its blocks in memory.
        private const int Most = 1 << 16;

        private readonly long _length = file.Length;
        private readonly byte[] _buffer = new byte[1 << 20], _one = new byte[LargestBlock];
        private readonly List<Piece> _pieces = [];
        private readonly Marks _named = new(), _there = new();
        private ulong _nextPage;

        internal void Check()
        {
            byte[] header = new byte[PSTHeader.HeaderLength];
            Read(0, header);
            if (Number(header, 4) != PSTCRCCalculation.ComputeCRC(header, 8, 471) || Number(header, 524) != PSTCRCCalculation.ComputeCRC(header, 8, 516)
                || header.AsSpan(528).ContainsAnyExcept((byte)0)      // reserved and in no checksum: our writer leaves zeros, and Outlook may use it
                || BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(184)) is var end && (end <= AllocationMapPage.FirstPageOffset || end > _length)) throw new InvalidChecksumException();

            _nextPage = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(32));
            using IEnumerator<Piece> maps = Maps(end).GetEnumerator();
            bool more = maps.MoveNext();
            foreach (Piece _ in Leaves(header.AsSpan(NodeRoot, 16).ToArray(), (byte)PageTypeName.ptypeNBT)) { }     // it marks what the nodes name
            foreach (Piece block in Leaves(header.AsSpan(BlockRoot, 16).ToArray(), (byte)PageTypeName.ptypeBBT))
            {
                _there.Add(block.Id);
                _pieces.Add(block);
                if (_pieces.Count == Most) ReadPieces();
            }
            ReadPieces();
            while (more) { AddMap(); if (_pieces.Count == Most) ReadPieces(); }
            ReadPieces();
            if (!_named.AreAllIn(_there)) throw new InvalidChecksumException();

            void AddMap() { _pieces.Add(maps.Current); more = maps.MoveNext(); }

            // In the order of the file, with the maps that lie between. Free space is not read: a bad place on the disk there harms nobody.
            void ReadPieces()
            {
                long last = 0;
                foreach (Piece piece in _pieces) last = Math.Max(last, piece.At);
                while (more && maps.Current.At < last) AddMap();
                _pieces.Sort((a, b) => a.At.CompareTo(b.At));
                for (int i = 0, next; i < _pieces.Count; i = next)
                {
                    token.ThrowIfCancellationRequested();
                    long start = _pieces[i].At, stop = start;
                    for (next = i; next < _pieces.Count && _pieces[next].At <= stop && _pieces[next].At + _pieces[next].Length <= start + _buffer.Length; next++)
                        stop = Math.Max(stop, _pieces[next].At + _pieces[next].Length);
                    Read(start, _buffer.AsSpan(0, (int)(stop - start)));
                    for (int n = i; n < next; n++) Compare(_pieces[n], _buffer.AsSpan((int)(_pieces[n].At - start), _pieces[n].Length));
                }
                _pieces.Clear();
            }
        }

        private void Compare(in Piece piece, ReadOnlySpan<byte> data)
        {
            ReadOnlySpan<byte> end = data[^BlockTrailer.Length..];
            int size = piece.Kind == Whole ? piece.Size : PageEnd;
            ulong id = BinaryPrimitives.ReadUInt64LittleEndian(end[8..]);
            // Nothing leads to the list of densities with its ID, and its signature covers only half of that. But its ID comes from a
            // counter in the header, which has the next one (bidNextP, 2.2.2.6 and 2.2.2.7.1), and our writer only counts up. That it is lower follows from
            // this, the specification does not say it. Two wrong bits can stay unseen here.
            bool good;
            if (piece.Kind == Whole)
                good = BinaryPrimitives.ReadUInt16LittleEndian(end) == size && (id | 1) == (piece.Id | 1);     // readers must ignore the lowest bit ([MS-PST] 2.2.2.2)
            else
                good = end[0] == piece.Kind && end[1] == piece.Kind && (piece.Kind == (byte)PageTypeName.ptypeDL ? id < _nextPage : id == piece.Id);
            // The ID of a map is its place, and it has no signature.
            int signature = piece.Kind is Whole or (byte)PageTypeName.ptypeBBT or (byte)PageTypeName.ptypeNBT ? BlockTrailer.ComputeSignature((ulong)piece.At, piece.Id)
                : piece.Kind == (byte)PageTypeName.ptypeDL ? BlockTrailer.ComputeSignature((ulong)piece.At, id) : 0;
            data[..size].CopyTo(_one);
            if (!good || BinaryPrimitives.ReadUInt16LittleEndian(end[2..]) != signature || BinaryPrimitives.ReadUInt32LittleEndian(end[4..]) != PSTCRCCalculation.ComputeCRC(_one, size))
                throw new InvalidChecksumException();
            if (piece.Kind == Whole && (piece.Id & 2) != 0) Name(data[..size]);
        }

        // [MS-PST] 2.2.2.8.3: these blocks hold no data, only which blocks belong to a large value or to what lies in a node.
        private void Name(ReadOnlySpan<byte> list)
        {
            if (list.Length < 8) throw new InvalidChecksumException();
            int count = BinaryPrimitives.ReadUInt16LittleEndian(list[2..]);
            var (step, first, second) = ((BlockType)list[0], list[1]) switch
            {
                (BlockType.XBlock, 1 or 2) => (8, 0, -1),
                (BlockType.SLBLOCK, 0) => (24, 8, 16),
                (BlockType.SLBLOCK, 1) => (16, 8, -1),
                _ => throw new InvalidChecksumException(),
            };
            if (8 + count * step > list.Length) throw new InvalidChecksumException();
            for (int i = 0; i < count; i++)
            {
                _named.Add(BinaryPrimitives.ReadUInt64LittleEndian(list[(8 + i * step + first)..]));
                if (second > 0) _named.Add(BinaryPrimitives.ReadUInt64LittleEndian(list[(8 + i * step + second)..]));
            }
        }

        // [MS-PST] 2.2.2.7: each map is at a fixed distance from the one before.
        private static IEnumerable<Piece> Maps(long end)
        {
            yield return Map(DensityListPage.FirstPageOffset, PageTypeName.ptypeDL);
            for (long at = AllocationMapPage.FirstPageOffset; at < end; at += AllocationMapPage.MapppedLength)
            {
                yield return Map(at, PageTypeName.ptypeAMap);
                if (Is(PMapPage.FirstPageOffset, PMapPage.MapppedLength, Page)) yield return Map(at + Page, PageTypeName.ptypePMap);
                if (Is(FreeMapPage.FirstPageOffset, FreeMapPage.MapppedLength, 2 * Page)) yield return Map(at + 2 * Page, PageTypeName.ptypeFMap);
                if (Is(FPMapPage.FirstPageOffset, FPMapPage.MapppedLength, 2 * Page)) yield return Map(at + 2 * Page, PageTypeName.ptypeFPMap);

                bool Is(long first, long step, int behind) => at + behind >= first && (at + behind - first) % step == 0;
            }
            static Piece Map(long at, PageTypeName kind) => new(at, (ulong)at, 0, (byte)kind);
        }

        /// <summary>Compares the pages of a tree, and gives the blocks that it leads to, in the order of their IDs.</summary>
        private IEnumerable<Piece> Leaves(byte[] root, byte kind)
        {
            var todo = new Stack<(Piece Page, int Level)>();
            todo.Push((At(root, 0), -1));
            while (todo.TryPop(out var next))
            {
                token.ThrowIfCancellationRequested();
                byte[] page = new byte[Page];
                Read(next.Page.At, page);
                Compare(next.Page, page);
                int count = page[488], size = page[490], level = page[491];
                // Each step down is one level, so no page can lead back to itself.
                if (count * size > 488 || count > 0 && size < 24 || next.Level >= 0 && level != next.Level) throw new InvalidChecksumException();
                if (level > 0)
                    for (int i = count - 1; i >= 0; i--) todo.Push((At(page, i * size + 8), level - 1));
                else if (kind == (byte)PageTypeName.ptypeBBT)
                    for (int i = 0; i < count; i++)
                    {
                        var block = At(page, i * size) with { Size = BinaryPrimitives.ReadUInt16LittleEndian(page.AsSpan(i * size + 16)), Kind = Whole };
                        if (block.Length > LargestBlock) throw new InvalidChecksumException();
                        yield return block;
                    }
                else if (count > 0 && size < 32) throw new InvalidChecksumException();
                else
                    for (int i = 0; i < count; i++)
                    {
                        _named.Add(BinaryPrimitives.ReadUInt64LittleEndian(page.AsSpan(i * size + 8)));
                        _named.Add(BinaryPrimitives.ReadUInt64LittleEndian(page.AsSpan(i * size + 16)));
                    }
            }

            Piece At(byte[] from, int at) => new(BinaryPrimitives.ReadInt64LittleEndian(from.AsSpan(at + 8)), BinaryPrimitives.ReadUInt64LittleEndian(from.AsSpan(at)), 0, kind);
        }

        // A file that ends early is damaged. The error of the stream would look like a failing disk.
        private void Read(long at, Span<byte> data)
        {
            if (at < 0 || at > _length - data.Length) throw new InvalidChecksumException();
            file.Position = at;
            file.ReadExactly(data);
        }
    }

    /// <summary>
    /// A bit for each ID. The IDs are given out by counting up, so they lie close together. Only the parts that have one take memory: the
    /// highest ID, or the counter in the header, can be any number in a damaged file.
    /// </summary>
    private sealed class Marks
    {
        private const int Bits = 4096;
        private readonly Dictionary<ulong, ulong[]> _parts = [];
        private ulong _at = ulong.MaxValue;
        private ulong[] _last = [];

        internal void Add(ulong id)
        {
            id >>= 1;       // readers ignore the lowest bit
            if (id == 0) return;        // nothing there
            if (id / Bits != _at)
            {
                _at = id / Bits;
                if (!_parts.TryGetValue(_at, out _last!)) _parts[_at] = _last = new ulong[Bits / 64];
            }
            _last[id % Bits / 64] |= 1UL << (int)(id % 64);
        }

        internal bool AreAllIn(Marks other)
        {
            foreach (var (at, bits) in _parts)
            {
                other._parts.TryGetValue(at, out ulong[]? there);
                for (int i = 0; i < bits.Length; i++)
                    if ((bits[i] & ~(there?[i] ?? 0)) != 0) return false;
            }
            return true;
        }
    }

    private static uint Number(byte[] data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at));
}
