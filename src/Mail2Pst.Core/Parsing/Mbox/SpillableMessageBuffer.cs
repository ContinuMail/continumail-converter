// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using Mail2Pst.Core.Parsing;

namespace Mail2Pst.Core.Parsing.Mbox;

/// <summary>Accumulates one raw message's bytes, keeping it in memory until it exceeds a threshold, then
/// spilling to a temp file (so per-message peak RAM is bounded by the threshold). <see cref="OpenRead"/>
/// returns a FRESH, caller-owned read stream; <see cref="Dispose"/> deletes the temp file. Temp create/write/read
/// failures throw <see cref="RawMessageSpillException"/> (fatal, never a skip).</summary>
internal sealed class SpillableMessageBuffer : IDisposable
{
    private readonly long _threshold;
    private MemoryStream? _memory = new();
    private FileStream? _writeFile;   // write handle while spilling; flushed+closed on OpenRead/Dispose
    private string? _tempPath;
    private bool _disposed;
    private uint _tail;   // the last four bytes

    // What went into the file. The last bytes are not in the hash yet, because they can be taken away again.
    private readonly bool _verified;
    private IncrementalHash? _hash;
    private byte[] _end = [];
    private const int EndSize = 4;

    /// <param name="verified">Whether <see cref="Verify"/> will be asked.</param>
    public SpillableMessageBuffer(long thresholdBytes, bool verified = false) => (_threshold, _verified) = (thresholdBytes, verified);

    public bool SpilledToDisk => _tempPath is not null;
    internal string? TempPathForTest => _tempPath;
    public long Length => _writeFile?.Length ?? _memory!.Length;

    /// <summary>The blank line before the next "From " line belongs to the file, not to the mail (RFC 4155). Some
    /// programs leave it out, so the last line break only goes when there is another one before it.</summary>
    public void RemoveSeparator()
    {
        int last = LineBreak(_tail);
        if (last == 0 || LineBreak(_tail >> (8 * last)) == 0) return;
        Stream target = (Stream?)_writeFile ?? _memory!;
        target.SetLength(target.Length - last);
        if (_hash is not null) _end = _end[..^last];
        _tail = 0;

        static int LineBreak(uint end) => (end & 0xFFFF) == 0x0D0A ? 2 : (end & 0xFF) == 0x0A ? 1 : 0;
    }

    /// <summary>A place to come back to with <see cref="Return"/>.</summary>
    public (long Length, uint Tail) Mark() => (Length, _tail);

    /// <summary>Takes away what was written after the mark.</summary>
    public void Return((long Length, uint Tail) mark)
    {
        Stream target = (Stream?)_writeFile ?? _memory!;
        try
        {
            target.SetLength(mark.Length);
            if (_hash is not null) HashFile();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new RawMessageSpillException("Failed to write the raw-message spill temp file.", ex); }
        _tail = mark.Tail;
    }

    public void Write(ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes[Math.Max(0, bytes.Length - 4)..]) _tail = (_tail << 8) | b;
        if (_tempPath is null && _memory!.Length + bytes.Length > _threshold)
            SpillNow();
        if (_writeFile is not null)
        {
            try { _writeFile.Write(bytes); Add(bytes); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { throw new RawMessageSpillException("Failed to write the raw-message spill temp file.", ex); }
        }
        else _memory!.Write(bytes);
    }

    private void SpillNow()
    {
        try
        {
            _tempPath = Path.Combine(Path.GetTempPath(), $"mail2pst-raw-{Environment.ProcessId}-{Guid.NewGuid()}");
            _writeFile = new FileStream(_tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            _memory!.Position = 0;
            _memory.CopyTo(_writeFile);
            if (_verified)
            {
                _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                Add(_memory.GetBuffer().AsSpan(0, (int)_memory.Length));
            }
            _memory.Dispose();
            _memory = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new RawMessageSpillException("Failed to create the raw-message spill temp file.", ex); }
    }

    private void Add(ReadOnlySpan<byte> bytes)
    {
        if (_hash is null) return;
        if (bytes.Length < EndSize)
        {
            byte[] all = [.. _end, .. bytes];
            int more = Math.Max(0, all.Length - EndSize);
            _hash.AppendData(all, 0, more);
            _end = all[more..];
            return;
        }
        _hash.AppendData(_end);
        _hash.AppendData(bytes[..^EndSize]);
        _end = bytes[^EndSize..].ToArray();
    }

    // A hash cannot go back. Only header fields over the limit are taken away again.
    private void HashFile()
    {
        _hash!.GetHashAndReset();
        _end = [];
        _writeFile!.Position = 0;
        var buffer = new byte[81920];
        for (int read; (read = _writeFile.Read(buffer)) > 0;) Add(buffer.AsSpan(0, read));
    }

    /// <summary>To be called when nobody needs the bytes any more. Everybody reads the same file, so nothing else can see that
    /// it is not what was written.</summary>
    /// <exception cref="RawMessageSpillException">The file on disk was damaged while it was in use.</exception>
    public void Verify()
    {
        if (_hash is null) return;
        _hash.AppendData(_end);
        byte[] written = _hash.GetHashAndReset();
        _hash.Dispose();
        _hash = null;
        using Stream file = OpenRead();
        byte[] there;
        try { there = HashOf(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new RawMessageSpillException("Failed to read the raw-message spill temp file.", ex); }
        if (!there.AsSpan().SequenceEqual(written)) throw new RawMessageSpillException("The raw-message spill temp file is not what was written.") { Damaged = true };
    }

    // The library reads 4 KB at a time, which takes long for a large file.
    private static byte[] HashOf(Stream file)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(PieceSize);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (int read; (read = file.Read(buffer)) > 0;) hash.AppendData(buffer, 0, read);
            return hash.GetHashAndReset();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
    private const int PieceSize = 64 * 1024;

    /// <summary>Returns a FRESH, read-only, seek-0 stream the caller OWNS and disposes. For a spilled message
    /// this flushes+closes the write handle and opens a new read-only FileStream over the temp.</summary>
    public Stream OpenRead()
    {
        if (_tempPath is not null)
        {
            if (_writeFile is { } written)
            {
                _writeFile = null;
                // The last bytes are written only now, so a full disk can show itself here too.
                try { written.Dispose(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { throw new RawMessageSpillException("Failed to write the raw-message spill temp file.", ex); }
            }
            try { return new FileStream(_tempPath, FileMode.Open, FileAccess.Read, FileShare.Read); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { throw new RawMessageSpillException("Failed to read the raw-message spill temp file.", ex); }
        }
        return new MemoryStream(_memory!.GetBuffer(), 0, (int)_memory.Length, writable: false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _memory?.Dispose();
        _hash?.Dispose();
        try { _writeFile?.Dispose(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a full disk and the like; nobody needs its last bytes any more */ }
        if (_tempPath is not null)
            try { File.Delete(_tempPath); } catch { /* best-effort: delete failure is a warning, not fatal */ }
    }
}
