// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System;
using System.IO;

namespace Mail2Pst.Core.Models;

// Only a non-owned source file can produce this error. Temporary storage
// and destination failures must abort the conversion.
internal sealed class AttachmentSourceException : IOException
{
    public AttachmentSourceException(Exception inner) : base(inner.Message, inner) { }
}

public sealed class AttachmentContent : IDisposable
{
    private readonly byte[]? _bytes;
    private readonly string? _tempPath;
    private readonly bool _lengthOnly;
    private readonly bool _ownsFile;
    private bool _disposed;

    public long Length { get; }

    internal bool IsTempFileBacked => _tempPath is not null;
    internal string? TempPath => _tempPath;
    /// <summary>Of the bytes that were written to the temporary file, not of what is in it now. Null for all other content.</summary>
    internal byte[]? Sha256 { get; private init; }

    private AttachmentContent(byte[]? bytes, string? tempPath, long length, bool lengthOnly = false, bool ownsFile = true)
    {
        _bytes = bytes;
        _tempPath = tempPath;
        _lengthOnly = lengthOnly;
        _ownsFile = ownsFile;
        Length = length;
    }

    public static AttachmentContent FromBytes(byte[] bytes) =>
        new(bytes, null, bytes.Length);

    public static AttachmentContent FromTempFile(string path, long length) =>
        new(null, path, length);

    internal static AttachmentContent FromTempFile(string path, long length, byte[] sha256) =>
        new(null, path, length) { Sha256 = sha256 };

    /// <summary>A non-owning reference to an existing file. The file is read on demand but NEVER
    /// deleted or mutated on <see cref="Dispose"/>. Use this for user's real calendar attachment
    /// files — as opposed to <see cref="FromTempFile"/> which deletes on dispose.</summary>
    public static AttachmentContent FromExistingFile(string path) =>
        new(null, path, ExistingFileLength(path), ownsFile: false);

    internal static long ExistingFileLength(string path) =>
        ReadSource(() => new FileInfo(path).Length);

    // Length alone succeeds on a file another program holds open. Open it too, so that
    // case is caught before anything has been written to the store.
    internal static long ReadableFileLength(string path) =>
        ReadSource(() =>
        {
            using FileStream stream = File.OpenRead(path);
            return stream.Length;
        });

    private static T ReadSource<T>(Func<T> read)
    {
        try { return read(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new AttachmentSourceException(ex);
        }
    }

    /// <summary>A scan measure-only attachment: carries the exact decoded <see cref="Length"/> but NO
    /// content. <see cref="OpenRead"/>/<see cref="ReadAllBytes"/> throw — it must never reach the writer.</summary>
    public static AttachmentContent FromLengthOnly(long length)
    {
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length)); // model invariant
        return new(null, null, length, lengthOnly: true);
    }

    // Materializes the whole attachment in memory (in-memory bytes, or the entire temp
    // file). Prefer OpenRead for streaming large attachments.
    public byte[] ReadAllBytes()
    {
        if (_lengthOnly)
            throw new InvalidOperationException(
                "This attachment was produced in scan measure-only mode and has no content (length only).");
        if (_disposed)
            throw new ObjectDisposedException(nameof(AttachmentContent));
        if (_bytes is not null) return _bytes;
        return _ownsFile ? File.ReadAllBytes(_tempPath!) : ReadSource(() => File.ReadAllBytes(_tempPath!));
    }

    /// <summary>
    /// Opens a readable, seekable stream over the content WITHOUT materializing it: a MemoryStream
    /// wrapping the existing byte[] (no copy) for in-memory content, or a FileStream over the temp file
    /// (no read). The caller owns + disposes the returned stream. Enables streaming attachment writes
    /// so a large attachment is never copied into a writer-side byte[].
    /// </summary>
    public Stream OpenRead()
    {
        if (_lengthOnly)
            throw new InvalidOperationException(
                "This attachment was produced in scan measure-only mode and has no content (length only).");
        if (_disposed) throw new ObjectDisposedException(nameof(AttachmentContent));
        if (_bytes is not null)
        {
            return new MemoryStream(_bytes, writable: false);
        }
        // Once streaming into the PST has started, any failure is fatal.
        return _ownsFile ? File.OpenRead(_tempPath!) : ReadSource(() => File.OpenRead(_tempPath!));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_tempPath is not null && _ownsFile)
        {
            try { File.Delete(_tempPath); } catch (Exception) { }
        }
    }
}
