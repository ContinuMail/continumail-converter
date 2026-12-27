// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;

namespace Mail2Pst.Core.Parsing.Mbox;

/// <summary>Reads a mailbox file line by line and can look at the start of the next line. A line longer than
/// <see cref="MaxSegment"/> comes in pieces, so its length never decides how much memory is used.</summary>
internal sealed class MboxLineReader
{
    internal const int BufferSize = 256 * 1024;
    internal const int MaxSegment = 64 * 1024;

    private readonly Stream _stream;
    private readonly bool _crOnly;
    private readonly byte[] _buffer = new byte[BufferSize];
    private long _base;                  // place of _buffer[0] in the file
    private int _start, _end, _filled;   // the current piece, and how much of the buffer is in use
    private bool _eof;

    public MboxLineReader(Stream stream, long offset, bool crOnly)
    {
        _stream = stream;
        _stream.Seek(offset, SeekOrigin.Begin);
        _base = offset;
        _crOnly = crOnly;
    }

    /// <summary>Where the current piece begins in the file.</summary>
    public long Offset => _base + _start;
    /// <summary>The current piece with its line end. Valid until the next call to <see cref="Read"/> or <see cref="PeekNext"/>.</summary>
    public ReadOnlySpan<byte> Current => _buffer.AsSpan(_start, _end - _start);
    public bool IsFirst { get; private set; } = true;
    public bool IsLast { get; private set; } = true;

    public bool Read()
    {
        _start = _end;
        IsFirst = IsLast;
        int length = 0;
        while (true)
        {
            int limit = Math.Min(_filled - _start, MaxSegment);
            var rest = _buffer.AsSpan(_start + length, limit - length);
            int found = _crOnly ? rest.IndexOfAny((byte)'\r', (byte)'\n') : rest.IndexOf((byte)'\n');
            if (found >= 0)
            {
                bool cr = rest[found] == (byte)'\r';
                length += found + 1;
                if (cr && (_start + length < _filled || Fill()) && _buffer[_start + length] == (byte)'\n') length++;
                _end = _start + length;
                IsLast = true;
                return true;
            }
            length = limit;
            if (length == MaxSegment || !Fill())
            {
                _end = _start + length;
                IsLast = false;
                return length > 0;
            }
        }
    }

    /// <summary>What follows the current piece, at most <paramref name="max"/> bytes.</summary>
    public ReadOnlySpan<byte> PeekNext(int max)
    {
        while (_filled - _end < max && Fill()) { }
        return _buffer.AsSpan(_end, Math.Min(max, _filled - _end));
    }

    private bool Fill()
    {
        if (_eof) return false;
        if (_filled == _buffer.Length)
        {
            _buffer.AsSpan(_start, _filled - _start).CopyTo(_buffer);
            _base += _start;
            _filled -= _start;
            _end -= _start;
            _start = 0;
        }
        int read = _stream.Read(_buffer, _filled, _buffer.Length - _filled);
        _filled += read;
        _eof = read == 0;
        return !_eof;
    }
}
