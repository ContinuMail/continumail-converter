// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System;
using System.IO;
using System.Security.Cryptography;
using Mail2Pst.Core.Models;

namespace Mail2Pst.Core.Parsing.Mime;

// Own the spill until the decoder finishes successfully. Never remove a file we failed to create.
internal sealed class AttachmentBuffer(long threshold, Func<string> newPath) : Stream
{
    private readonly MemoryStream _memory = new();
    private FileStream? _file;
    private IncrementalHash? _hash;     // of what went into the file
    private string? _ownedPath;
    private bool _closed;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => !_closed;
    public override long Length => _file?.Position ?? _memory.Length;
    public override long Position { get => Length; set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        if (_file == null && _memory.Length + buffer.Length < Math.Min(threshold, Array.MaxLength))
        {
            _memory.Write(buffer);
            return;
        }
        try
        {
            if (_file == null)
            {
                string path = newPath();
                _file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                _ownedPath = path;
                _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                _hash.AppendData(_memory.GetBuffer(), 0, (int)_memory.Length);
                _memory.WriteTo(_file);
                _memory.Dispose();
            }
            _hash!.AppendData(buffer);
            _file.Write(buffer);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { throw new AttachmentSpillException(ex); }
    }

    public override void Flush()
    {
        try { _file?.Flush(); }
        catch (IOException ex) { throw new AttachmentSpillException(ex); }
    }

    public AttachmentContent Complete()
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        if (_file == null && threshold <= 0) Write(ReadOnlySpan<byte>.Empty);
        _closed = true;
        if (_file == null) return AttachmentContent.FromBytes(_memory.ToArray());
        long length = _file.Position;
        try { _file.Dispose(); }
        catch (IOException ex) { throw new AttachmentSpillException(ex); }
        var content = AttachmentContent.FromTempFile(_ownedPath!, length, _hash!.GetHashAndReset());
        _ownedPath = null;
        return content;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _closed = true;
            _memory.Dispose();
            _hash?.Dispose();
            try { _file?.Dispose(); }
            catch (IOException ex) { throw new AttachmentSpillException(ex); }
            finally
            {
                if (_ownedPath != null)
                {
                    try { File.Delete(_ownedPath); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    _ownedPath = null;
                }
            }
        }
        base.Dispose(disposing);
    }
}
