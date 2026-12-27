// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Security.Cryptography;

namespace Mail2Pst.Core.Reverse;

/// <summary>A hash of text lines. The kind of line break does not count, nor do line breaks at the very end.</summary>
internal sealed class LineHash(bool skipHeaders) : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private bool _skip = skipHeaders, _lineEmpty = true, _return;
    private long _breaks;

    public override void Write(ReadOnlySpan<byte> data)
    {
        Span<byte> output = stackalloc byte[1024];
        int used = 0;
        foreach (byte b in data)
        {
            if (_return && b != '\n') Put((byte)'\r', output, ref used);
            _return = false;
            if (b == '\r') { _return = true; continue; }
            if (b != '\n') { Put(b, output, ref used); continue; }
            if (_skip) { if (_lineEmpty) _skip = false; }
            else _breaks++;
            _lineEmpty = true;
        }
        _hash.AppendData(output[..used]);
    }

    private void Put(byte b, Span<byte> output, ref int used)
    {
        _lineEmpty = false;
        if (_skip) return;
        for (; _breaks > 0; _breaks--) Append((byte)'\n', output, ref used);
        Append(b, output, ref used);
    }

    private void Append(byte b, Span<byte> output, ref int used)
    {
        if (used == output.Length) { _hash.AppendData(output); used = 0; }
        output[used++] = b;
    }

    internal byte[] Finish() => _hash.GetHashAndReset();
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    protected override void Dispose(bool disposing) { if (disposing) _hash.Dispose(); base.Dispose(disposing); }
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
