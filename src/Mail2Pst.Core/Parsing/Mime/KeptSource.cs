// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mail2Pst.Core.Models;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>
/// The bytes of a mail as it was in the mailbox, so that an unchanged one can be given back exactly. The files are not in
/// it. Each has its place, and is only left out when its stored bytes give the same text again. The hash is over the
/// whole original, so a file that was exchanged is found too.
/// <para>The lines in which a mailbox keeps its own state are not part of the mail, see <see cref="IsState"/>.</para>
/// </summary>
internal sealed class KeptSource
{
    /// <summary>Private to the store: Outlook does not give it to a forwarded, attached or saved mail, nor to another PST.</summary>
    internal const PSTFileFormat.PropertyID Property = (PSTFileFormat.PropertyID)0x6610;
    internal const int SealSize = 32;
    private const int SmallestFile = 256, HashSize = 32;
    private const int MostKept = 512 << 20;       // compressed
    private static ReadOnlySpan<byte> Magic => "CMK2"u8;
    private const int CheckSize = 8;             // over the seal and everything before the bytes, which have a check of their own

    /// <param name="At">Place in the rest of the mail.</param>
    /// <param name="Line">Characters of Base64 in a line, or 0 for the bytes as they are.</param>
    /// <param name="Lf">Lines end in LF only.</param>
    internal readonly record struct Hole(long At, int File, int Line, bool Lf);

    internal IReadOnlyList<Hole> Holes { get; private init; } = [];
    /// <summary>What the stored mail looked like, see <see cref="SourceSeal"/>.</summary>
    internal byte[] Seal { get; private init; } = [];
    /// <summary>Bytes of the original.</summary>
    internal long Length { get; private init; }
    /// <summary>Bytes that are kept.</summary>
    internal int Size => _rest.Length;
    private long _restLength;
    private byte[] _hash = [], _rest = [];

    // ---- keeping ---------------------------------------------------------------------------------------

    /// <param name="leaves">Where the contents of the parts are in the mail.</param>
    /// <param name="files">The files as they are stored.</param>
    /// <param name="attached">The mail is attached to another one. Then the state in it is part of that one.</param>
    /// <param name="values">Which of the fields with values of Outlook is ours, see <see cref="Reverse.OutlookValueField"/>. The others are part of the mail.</param>
    /// <returns>Null when it would be too large.</returns>
    internal static KeptSource? Of(Stream mail, IEnumerable<(long Start, long End)> leaves, IReadOnlyList<MailAttachment> files, bool attached = false, int values = -1)
    {
        var cuts = new List<(long Start, long End, Hole? File)>();
        if (!attached) foreach (var (start, end) in StateLines(mail, values)) cuts.Add((start, end, null));
        // An attached mail has an original of its own, which says whether it was changed. So it is always taken out.
        var free = Enumerable.Range(0, files.Count).Where(i => files[i].Mail is { } inner ? inner.Kept is not null : files[i].Content.Length >= SmallestFile).ToList();
        var starts = new (byte[] Plain, byte[] Coded)?[files.Count];
        long taken = 0;
        int last = -1;
        foreach (var (start, end) in leaves.OrderBy(l => l.Start).ThenByDescending(l => l.End))
        {
            if (start < taken) continue;
            byte[]? here = null;
            int tried = 0;
            // The files are mostly in the order of the parts.
            int next = free.FindIndex(i => i > last);
            for (int turn = 0; turn < free.Count; turn++)
            {
                int i = free[(Math.Max(next, 0) + turn) % free.Count];
                if (end - start < SmallestFile && files[i].Mail is null) continue;
                // Opening every file for every part would take minutes for a mail with thousands. The start excludes most.
                // The rest is limited too: a file that is not found costs space, and never the original.
                if (files[i].Mail is null && (!MayBe(here ??= StartOf(mail, start, end), starts[i] ??= StartsOf(files[i].Content)) || tried++ >= MostTried)) continue;
                if (Find(mail, start, end, files[i].Content) is not { } found) continue;
                cuts.Add((start, start + found.Length, new Hole(0, i, found.Line, found.Lf)));
                free.Remove(i);
                last = i;
                taken = end;
                break;
            }
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var kept = new MemoryStream();
        var holes = new List<Hole>();
        long rest = 0, length = 0, at = 0;
        var buffer = new byte[81920];
        using (var small = new ZLibStream(kept, CompressionLevel.Optimal, leaveOpen: true))
            foreach (var (start, end, file) in cuts.Append((mail.Length, mail.Length, null)))
            {
                Copy(at, start, keep: true);
                if (file is { } hole)
                {
                    holes.Add(hole with { At = rest });
                    Copy(start, end, keep: false);
                }
                at = end;
                if (kept.Length > MostKept) return null;

                void Copy(long from, long to, bool keep)
                {
                    mail.Position = from;
                    length += to - from;
                    if (keep) rest += to - from;
                    for (long left = to - from; left > 0;)
                    {
                        int read = mail.ReadAtLeast(buffer.AsSpan(0, (int)Math.Min(left, buffer.Length)), 1);
                        hash.AppendData(buffer, 0, read);
                        if (keep) small.Write(buffer, 0, read);
                        left -= read;
                    }
                }
            }
        return kept.Length > MostKept ? null : new() { Holes = holes, Length = length, _restLength = rest, _hash = hash.GetHashAndReset(), _rest = kept.ToArray() };
    }

    /// <summary>
    /// The read mark, the tags and the like, which Thunderbird writes into the mail and changes there, and our own note
    /// about Gmail labels that are in the tags already.
    /// </summary>
    internal static bool IsState(ReadOnlySpan<char> field) =>
        field.Equals("X-Mozilla-Status", StringComparison.OrdinalIgnoreCase) || field.Equals("X-Mozilla-Status2", StringComparison.OrdinalIgnoreCase) ||
        field.Equals("X-Mozilla-Keys", StringComparison.OrdinalIgnoreCase) || field.Equals(GmailLabels.History, StringComparison.OrdinalIgnoreCase);

    /// <summary>All that <see cref="IsIn(Stream, out bool)"/> needs. The bytes of every mail would not fit in memory.</summary>
    internal KeptSource ForCheck() => new() { Length = Length, _hash = _hash };

    /// <summary>Whether the mail in the file is this original, without the state in it.</summary>
    /// <param name="ended">A line break was added, because an mbox file needs one behind a mail.</param>
    internal bool IsIn(Stream entry, out bool ended) => IsIn(entry, -1, out ended) || IsIn(entry, 0, out ended);

    // The export writes the values of Outlook before the mail, so they are the first or there are none.
    private bool IsIn(Stream entry, int values, out bool ended)
    {
        var state = StateLines(entry, values);
        long length = entry.Length - state.Sum(l => l.End - l.Start);
        ended = length > Length;
        if (length - Length is < 0 or > 2) return false;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long at = 0, left = Length;
        foreach (var (start, end) in state.Append((entry.Length, entry.Length)))
        {
            entry.Position = at;
            for (long more = Math.Min(start - at, left); more > 0;)
            {
                int read = entry.ReadAtLeast(buffer.AsSpan(0, (int)Math.Min(more, buffer.Length)), 1);
                hash.AppendData(buffer, 0, read);
                more -= read;
                left -= read;
            }
            at = end;
        }
        return hash.GetHashAndReset().AsSpan().SequenceEqual(_hash);
    }

    private static List<(long Start, long End)> StateLines(Stream mail, int values)
    {
        int seen = 0;
        return Fields(mail, (field, line) => IsState(field) || Reverse.OutlookValueField.Is(field) && seen++ == values ||
            line.Length < 80 && OwnPriority.LevelOf(field, Encoding.Latin1.GetString(line[(line.IndexOf((byte)':') + 1)..])) is not null);
    }

    /// <summary>Behind the last field with such a name. 0 when there is none.</summary>
    internal static long LastField(Stream mail, Func<string, bool> name) => Fields(mail, (field, _) => name(field)) is [.., var last] ? last.End : 0;

    private delegate bool IsWanted(string field, ReadOnlySpan<byte> line);

    private static List<(long Start, long End)> Fields(Stream mail, IsWanted wanted)
    {
        var found = new List<(long, long)>();
        mail.Position = 0;
        var buffer = new byte[4096];
        int filled = 0, used = 0;
        long offset = 0;
        bool state = false;
        while (true)
        {
            // The start of the line decides, so a longer one need not be in memory.
            int end = buffer.AsSpan(used, filled - used).IndexOf((byte)'\n');
            if (end < 0 && used > 0)
            {
                buffer.AsSpan(used, filled - used).CopyTo(buffer);
                (filled, used) = (filled - used, 0);
            }
            if (end < 0 && filled < buffer.Length && mail.Read(buffer, filled, buffer.Length - filled) is > 0 and var read)
            {
                filled += read;
                continue;
            }
            ReadOnlySpan<byte> line = end < 0 ? buffer.AsSpan(used, filled - used) : buffer.AsSpan(used, end + 1);
            if (line.TrimEnd("\r\n"u8).IsEmpty) return found;
            long size = line.Length;
            bool more = line[0] is (byte)' ' or (byte)'\t';
            if (!more)
            {
                string field = line.IndexOf((byte)':') is > 0 and var colon ? Encoding.Latin1.GetString(line[..colon]).TrimEnd() : "";
                state = wanted(field, line);
            }
            used += line.Length;
            // The rest of a long line belongs to it.
            while (end < 0)
            {
                filled = mail.Read(buffer);
                used = 0;
                if (filled == 0) break;
                end = buffer.AsSpan(0, filled).IndexOf((byte)'\n');
                used = end < 0 ? filled : end + 1;
                size += used;
            }
            if (state) found.Add((offset, offset + size));
            offset += size;
            if (end < 0) return found;
        }
    }

    private const int StartSize = 48, MostTried = 4;

    // Without line ends, which can differ.
    private static byte[] StartOf(Stream mail, long start, long end)
    {
        var bytes = new byte[Math.Min(StartSize * 8, end - start)];
        mail.Position = start;
        int read = mail.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        return [.. bytes.AsSpan(0, read).ToArray().Where(b => b is not ((byte)'\r' or (byte)'\n'))];
    }

    private static (byte[] Plain, byte[] Coded) StartsOf(AttachmentContent file)
    {
        var bytes = new byte[StartSize];
        using Stream content = file.OpenRead();
        bytes = bytes[..content.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false)];
        return ([.. bytes.Where(b => b is not ((byte)'\r' or (byte)'\n'))], Encoding.ASCII.GetBytes(Convert.ToBase64String(bytes.AsSpan(0, bytes.Length / 3 * 3))));
    }

    private static bool MayBe(ReadOnlySpan<byte> part, (byte[] Plain, byte[] Coded) file)
    {
        return Begins(part, file.Plain) || Begins(part, file.Coded);

        // A part that begins with many line ends shows less of itself.
        static bool Begins(ReadOnlySpan<byte> part, ReadOnlySpan<byte> with) => part.StartsWith(with[..Math.Min(with.Length, part.Length)]);
    }

    // How the file gives the text of the part. Null when it does not.
    private static (int Line, bool Lf, long Length)? Find(Stream mail, long start, long end, AttachmentContent file)
    {
        if (Same(0, false) is { } same) return (0, false, same);
        var head = new byte[8192];
        int line = 0;
        mail.Position = start;
        bool lf = false;
        for (int read; (read = mail.Read(head, 0, (int)Math.Min(head.Length, end - start - line))) > 0;)
        {
            int stop = head.AsSpan(0, read).IndexOfAny((byte)'\r', (byte)'\n');
            if (stop >= 0) lf = head[stop] == '\n';
            line += stop < 0 ? read : stop;
            if (stop >= 0 || line > file.Length * 2) break;
        }
        if (lf && Same(0, true) is { } lines) return (0, true, lines);
        return line > 0 && Same(line, lf) is { } text ? (line, lf, text) : null;

        long? Same(int line, bool lf)
        {
            // The length alone excludes most files.
            if (line > 0 ? (file.Length + 2) / 3 * 4 > end - start : !lf && file.Length > end - start) return null;
            using Stream content = file.OpenRead();
            var there = new byte[Math.Min(Block * 2, end - start)];
            long at = start;
            foreach (ArraySegment<byte> text in TextOf(content, line, lf))
            {
                if (at + text.Count > end) return null;
                mail.Position = at;
                for (int done = 0; done < text.Count;)
                {
                    int read = mail.ReadAtLeast(there.AsSpan(0, Math.Min(there.Length, text.Count - done)), 1);
                    if (!text.AsSpan(done, read).SequenceEqual(there.AsSpan(0, read))) return null;
                    done += read;
                }
                at += text.Count;
            }
            return at == start ? null : at - start;
        }
    }

    private const int Block = 3 * 8192;

    // The text that the file has in the mail, in pieces. The pieces share their memory.
    private static IEnumerable<ArraySegment<byte>> TextOf(Stream file, int line, bool lf)
    {
        // Many files are small, and a mail can have thousands.
        var bytes = new byte[Math.Clamp(file.Length, 1, Block)];
        if (line == 0)
        {
            bool held = false;      // a CR whose next byte is not known yet
            for (int read; (read = file.Read(bytes)) > 0;)
            {
                if (!lf) { yield return new(bytes, 0, read); continue; }
                var text = new byte[read + 1];
                int size = 0;
                for (int i = 0; i < read; i++)
                {
                    if (held && bytes[i] != '\n') text[size++] = (byte)'\r';
                    held = bytes[i] == '\r';
                    if (!held) text[size++] = bytes[i];
                }
                if (size > 0) yield return new(text, 0, size);
            }
            if (held) yield return new("\r"u8.ToArray());
            yield break;
        }
        long left = file.Length;
        if (line >= (left + 2) / 3 * 4) line = 0;     // one line only
        else if (line % 4 != 0) yield break;
        int inLine = line / 4 * 3, lines = line == 0 ? 0 : Math.Max(1, Block / inLine);
        if (inLine > Block) lines = 1;
        int most = (int)Math.Min(line == 0 ? Block : lines * inLine, left);
        if (most > bytes.Length) bytes = new byte[most];
        var coded = new byte[(most + 2) / 3 * 4 + 2 * lines];
        for (bool first = true; left > 0; first = false)
        {
            int size = (int)Math.Min(left, most), written = 0;
            file.ReadExactly(bytes, 0, size);
            left -= size;
            for (int at = 0; at < size;)
            {
                int some = line == 0 ? size : Math.Min(inLine, size - at);
                if (line > 0 && !(first && at == 0))
                {
                    if (!lf) coded[written++] = (byte)'\r';
                    coded[written++] = (byte)'\n';
                }
                System.Buffers.Text.Base64.EncodeToUtf8(bytes.AsSpan(at, some), coded.AsSpan(written), out _, out int made);
                written += made;
                at += some;
            }
            yield return new(coded, 0, written);
        }
    }

    // ---- the value in the PST --------------------------------------------------------------------------

    internal byte[] ToBytes(ReadOnlySpan<byte> seal)
    {
        using var target = new MemoryStream(_rest.Length + 128);
        using var writer = new BinaryWriter(target);
        writer.Write(Magic);
        writer.Write(seal);
        writer.Write(new byte[CheckSize]);
        writer.Write(_hash);
        writer.Write7BitEncodedInt64(Length);
        writer.Write7BitEncodedInt64(_restLength);
        writer.Write7BitEncodedInt(Holes.Count);
        foreach (Hole hole in Holes)
        {
            writer.Write7BitEncodedInt64(hole.At);
            writer.Write7BitEncodedInt(hole.File);
            writer.Write7BitEncodedInt(hole.Line);
            writer.Write(hole.Lf);
        }
        int head = (int)target.Length;
        writer.Write(_rest);
        byte[] value = target.ToArray();
        CheckOf(value, head).CopyTo(value, Magic.Length + SealSize);
        return value;
    }

    // With the place of the check itself empty.
    private static byte[] CheckOf(ReadOnlySpan<byte> value, int head)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(value[Magic.Length..(Magic.Length + SealSize)]);
        hash.AppendData(value[(Magic.Length + SealSize + CheckSize)..head]);
        return hash.GetHashAndReset()[..CheckSize];
    }

    /// <summary>Whether there is a value that cannot give the original any more, whatever became of the mail.</summary>
    internal static bool IsDamaged(byte[]? value)
    {
        if (value is null) return false;
        if (Read(value) is not { } kept) return true;
        long left = kept._restLength;
        try
        {
            using var rest = new ZLibStream(new MemoryStream(kept._rest), CompressionMode.Decompress);
            var buffer = new byte[81920];
            for (int read; left >= 0 && (read = rest.Read(buffer)) > 0;) left -= read;
        }
        catch (InvalidDataException) { return true; }
        return left != 0;
    }

    /// <summary>The value with an empty seal, to compare it with what was to be written.</summary>
    internal static byte[]? WithoutSeal(byte[]? value)
    {
        if (value?.Length >= Magic.Length + SealSize + CheckSize) value.AsSpan(Magic.Length, SealSize + CheckSize).Clear();
        return value;
    }

    /// <summary>Null when it is none, or a damaged one.</summary>
    internal static KeptSource? Read(byte[]? value)
    {
        if (value is null || !value.AsSpan().StartsWith(Magic)) return null;
        using var reader = new BinaryReader(new MemoryStream(value, Magic.Length, value.Length - Magic.Length));
        try
        {
            byte[] seal = reader.ReadBytes(SealSize), check = reader.ReadBytes(CheckSize), hash = reader.ReadBytes(HashSize);
            long length = reader.Read7BitEncodedInt64(), rest = reader.Read7BitEncodedInt64(), last = 0;
            int count = reader.Read7BitEncodedInt();
            if (hash.Length != HashSize || rest < 0 || length < rest || length > MboxParser.DefaultMaxMessageBytes || count < 0 || count > value.Length) return null;
            var holes = new Hole[count];
            var used = new HashSet<int>();
            for (int i = 0; i < count; i++)
            {
                holes[i] = new(reader.Read7BitEncodedInt64(), reader.Read7BitEncodedInt(), reader.Read7BitEncodedInt(), reader.ReadBoolean());
                if (holes[i].At < last || holes[i].At > rest || holes[i].File < 0 || holes[i].Line < 0 || !used.Add(holes[i].File)) return null;
                last = holes[i].At;
            }
            int head = Magic.Length + (int)reader.BaseStream.Position;
            if (!CheckOf(value, head).AsSpan().SequenceEqual(check)) return null;
            return new() { Seal = seal, Holes = holes, Length = length, _restLength = rest, _hash = hash, _rest = value[head..] };
        }
        catch (Exception ex) when (ex is EndOfStreamException or FormatException) { return null; }
    }

    // ---- giving back -----------------------------------------------------------------------------------

    /// <summary>Writes the original. False when it is not that. Then what was written is of no use.</summary>
    /// <param name="file">The stored bytes of a file, or null when there is none.</param>
    internal bool WriteTo(Func<int, Stream?> file, Stream target)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long left = Length, at = 0;
        try
        {
            using var rest = new ZLibStream(new MemoryStream(_rest), CompressionMode.Decompress);
            var buffer = new byte[81920];
            foreach (Hole hole in Holes.Append(new Hole(_restLength, -1, 0, false)))
            {
                for (long more = hole.At - at; more > 0;)
                {
                    int read = rest.Read(buffer, 0, (int)Math.Min(more, buffer.Length));
                    if (read == 0 || !Give(buffer.AsSpan(0, read))) return false;
                    more -= read;
                }
                at = hole.At;
                if (hole.File < 0) break;
                using Stream? content = file(hole.File);
                if (content is null) return false;
                foreach (ArraySegment<byte> text in TextOf(content, hole.Line, hole.Lf))
                    if (!Give(text)) return false;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException) { return false; }     // the compressed bytes are damaged
        return left == 0 && hash.GetHashAndReset().AsSpan().SequenceEqual(_hash);

        // Never more than the original had, whatever the value says.
        bool Give(ReadOnlySpan<byte> bytes)
        {
            if ((left -= bytes.Length) < 0) return false;
            hash.AppendData(bytes);
            target.Write(bytes);
            return true;
        }
    }
}
