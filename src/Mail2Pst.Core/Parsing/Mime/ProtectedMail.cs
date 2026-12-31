// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reverse;
using MimeKit;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>A mail that Outlook keeps as one signed or encrypted piece: its class, and the file that is the mail.</summary>
internal sealed record ProtectedForm(string MessageClass, MailAttachment File);

/// <summary>
/// Signed and encrypted mail. Outlook keeps a mail that is protected as a whole in one file, and shows the text and the
/// files in it from there. A protected part inside another mail has no such place, so the note about the arrangement
/// (<see cref="BodyLayout"/>) has an exact copy of it, in which the files of the PST are only named.
/// </summary>
internal static class ProtectedMail
{
    internal const string Class = "IPM.Note.SMIME", SignedClass = "IPM.Note.SMIME.MultipartSigned";
    internal const string SignedType = "multipart/signed";
    private const int MostCopied = 8 << 20;     // characters, without the files
    private const int SmallestFile = 256;       // a smaller one is copied

    internal static bool IsClass(string? type) => type?.StartsWith(Class, StringComparison.OrdinalIgnoreCase) == true;

    internal static bool IsGroup(MimeEntity? entity) => entity is Multipart group &&
        (group.ContentType.IsMimeType("multipart", "signed") || group.ContentType.IsMimeType("multipart", "encrypted"));

    internal static bool IsCms(MimeEntity? entity) => entity is MimePart part &&
        (part.ContentType.IsMimeType("application", "pkcs7-mime") || part.ContentType.IsMimeType("application", "x-pkcs7-mime"));

    /// <summary>The whole mail is signed in a way that Outlook knows, and is as it was sent.</summary>
    internal static bool IsSigned(MimeEntity? body) =>
        body is Multipart { Count: 2 } group && group.ContentType.IsMimeType("multipart", "signed") && !string.IsNullOrEmpty(group.Boundary) &&
        group.Headers.Count(h => h.Id == HeaderId.ContentType) == 1 && group[1] is MimePart { Content.Stream.Length: > 0 } &&
        group.ContentType.Parameters["protocol"]?.Trim().ToLowerInvariant() is "application/pkcs7-signature" or "application/x-pkcs7-signature" or "application/pgp-signature" &&
        !WasTakenApart(group) && !OriginalFormat.IsIn(group, out _);

    // Thunderbird took a file out, so the signature is broken and the file is only in the list of the ordinary mail.
    private static bool WasTakenApart(MimeEntity entity) => entity is Multipart group ? group.Any(WasTakenApart)
        : MimeMessageMapper.IsLink(entity) || entity.ContentType.IsMimeType("text", "x-moz-deleted");

    /// <summary>The note of a signed mail: only that the text is the one that was signed.</summary>
    internal static string NoteOf(string? text, string? html) => "3;" + BodyLayout.Digest(text, html);
    internal static bool IsNote(string layout) => layout.StartsWith("3;", StringComparison.Ordinal);

    /// <summary>
    /// A reader can get everything out of the stored entity: a closed boundary around exactly the content and a
    /// signature (RFC 1847).
    /// </summary>
    internal static bool IsCompleteSigned(Multipart signed, Stream bytes)
    {
        if (!signed.ContentType.IsMimeType("multipart", "signed") || string.IsNullOrEmpty(signed.Boundary) ||
            signed.Headers.Count(h => h.Id == HeaderId.ContentType) != 1 ||
            signed.Count != 2 || signed[1] is not MimePart { Content.Stream.Length: > 0 })
            return false;
        using var end = new EndStream(Stream.Null, signed.Boundary);
        bytes.Position = 0;
        bytes.CopyTo(end);
        return end.Closed;
    }

    // A CMS ContentInfo is a DER/BER SEQUENCE that starts with a PKCS object identifier. Check that all of it is there:
    // by the length at the start, or without one by the marks that end each part.
    internal static bool IsCompleteCms(Stream content)
    {
        content.Position = 0;
        Span<byte> start = stackalloc byte[32];
        ReadOnlySpan<byte> data = start[..content.ReadAtLeast(start, start.Length, throwOnEndOfStream: false)];
        if (data.Length < 2 || data[0] != 0x30) return false;
        int header = 2;
        if (data[1] != 0x80)
        {
            long length = data[1];
            if (length > 0x80)
            {
                int count = (int)length & 0x7F;
                if (count > 4 || data.Length < 2 + count) return false;
                length = 0;
                foreach (byte b in data.Slice(2, count)) length = length << 8 | b;
                header += count;
            }
            if (content.Length - header < length) return false;
        }
        else
        {
            var all = new byte[content.Length];
            content.Position = 0;
            content.ReadExactly(all);
            try { AsnDecoder.ReadEncodedValue(all, AsnEncodingRules.BER, out _, out _, out _); }
            catch (AsnContentException) { return false; }
        }
        ReadOnlySpan<byte> oid = new byte[] { 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01 };
        data = data[header..];
        return data.Length > 2 + oid.Length && data[0] == 0x06 && data[2..].StartsWith(oid);
    }

    // ---- the exact copy of a part ----------------------------------------------------------------------

    // The outermost protected parts, in their order.
    internal static IEnumerable<Multipart> Groups(MimeEntity? entity) =>
        IsGroup(entity) ? [(Multipart)entity!] : entity is Multipart group ? group.SelectMany(Groups) : [];

    /// <summary>
    /// The mail as it is in the file. The mapper repairs types and names of parts, and that must not reach signed bytes, so
    /// a mail with a protected part is read a second time. Any other mail is not.
    /// </summary>
    /// <param name="read">Null when there is only the mail itself, which nobody repaired.</param>
    internal sealed class Source(Func<MimeMessage>? read) : IDisposable
    {
        private Dictionary<Multipart, Multipart>? _parts;
        private MimeMessage? _mail;

        internal Multipart? Of(Multipart group, MimeEntity? body)
        {
            if (read is null) return group;
            if (_parts is null)
            {
                _parts = new(ReferenceEqualityComparer.Instance);
                _mail = read();
                List<Multipart> ours = Groups(body).ToList(), theirs = Groups(_mail.Body).ToList();
                if (ours.Count == theirs.Count) foreach (var (one, other) in ours.Zip(theirs)) if (one.Boundary == other.Boundary) _parts[one] = other;
            }
            return _parts.GetValueOrDefault(group);
        }

        public void Dispose() => _mail?.Dispose();
    }

    /// <summary>The part with its header. A signature is over lines that end in CRLF (RFC 8551 3.1.1, RFC 3156 5).</summary>
    internal static void WriteTo(MimeEntity part, Stream target)
    {
        using var lines = new CrLfStream(target);
        part.WriteTo(LineEnds.CrLf, lines);
    }

    /// <param name="files">The files in the part, with their places in the list of the mail. They follow each other there.
    /// The parts are those of <paramref name="part"/>.</param>
    /// <returns>Null when the copy would be too large.</returns>
    internal static BodyLayout.Exact? Copy(Multipart part, IReadOnlyList<(int Index, MimeEntity Part, MailAttachment File)> files)
    {
        // The files stay where they are, so that the size of a mail does not matter. A mark stands for each while the rest is written.
        var marks = new List<(string Mark, int Index, int Line, MimePart Part, IMimeContent Content)>();
        string id = Guid.NewGuid().ToString("N");
        using var rest = new SmallStream(MostCopied);
        try
        {
            foreach (var (index, entity, file) in files)
            {
                if (entity is not MimePart { Content: { } content } leaf || file.Link is not null || file.Content.Length < SmallestFile) continue;
                if (HoleFor(content, file) is not { } hole) continue;
                string mark = $"{id}-{index}-";
                leaf.Content = new MimeContent(new MemoryStream(Encoding.Latin1.GetBytes(mark + hole.End)), content.Encoding);
                marks.Add((mark, index, hole.Line, leaf, content));
            }
            WriteTo(part, rest);
        }
        finally { foreach (var mark in marks) mark.Part.Content = mark.Content; }
        if (rest.Bytes is not { } bytes) return null;

        string whole = Encoding.Latin1.GetString(bytes);
        var text = new StringBuilder(whole.Length);
        var holes = new List<BodyLayout.Hole>();
        int at = 0;
        foreach (var (mark, index, line, _, _) in marks)
        {
            int start = whole.IndexOf(mark, at, StringComparison.Ordinal);
            if (start < 0) return null;
            text.Append(whole, at, start - at);
            holes.Add(new(text.Length, index, line));
            at = start + mark.Length;
        }
        text.Append(whole, at, whole.Length - at);
        return new BodyLayout.Exact(text.ToString(), files.Count == 0 ? 0 : files[0].Index, files.Count, holes);
    }

    /// <summary>The copy with the file in the place of the note that Thunderbird left for it. Null when the note is not found.</summary>
    internal static BodyLayout.Exact? WithFile(BodyLayout.Exact copy, int index, string address)
    {
        foreach (var (leaf, _) in MailInventory.Leaves(PartFields.Load(copy.Content)))
        {
            if (!MimeMessageMapper.IsLink(leaf) || MimeMessageMapper.LinkOf(leaf) != address) continue;
            using var bytes = new MemoryStream();
            WriteTo(leaf, bytes);
            string note = Encoding.Latin1.GetString(bytes.ToArray());
            int start = copy.Content.IndexOf(note, StringComparison.Ordinal);
            if (start < 0 || copy.Holes.Any(h => h.At > start && h.At < start + note.Length)) return null;
            foreach (string field in new[] { MimeMessageMapper.LinkField, "X-Mozilla-Altered", "Content-Transfer-Encoding" }) leaf.Headers.RemoveAll(field);
            string part = string.Concat(leaf.Headers.Select(PartFields.LineOf)) + "Content-Transfer-Encoding: base64\r\n\r\n";
            int more = part.Length - note.Length;
            var holes = copy.Holes.Select(h => h.At < start ? h : h with { At = h.At + more }).Append(new(start + part.Length, index, 76)).OrderBy(h => h.At).ToList();
            // The files have to follow each other, as the reader asks for.
            if (!holes.Select(h => h.File).SequenceEqual(holes.Select(h => h.File).Order())) return null;
            return copy with { Content = string.Concat(copy.Content.AsSpan(0, start), part, copy.Content.AsSpan(start + note.Length)), Holes = holes };
        }
        return null;
    }

    // The way to make the encoded content of the file itself, and the line breaks after it. Null when there is none.
    private static (int Line, string End)? HoleFor(IMimeContent content, MailAttachment file)
    {
        if (content.Stream is not { } encoded) return null;
        var tail = new byte[(int)Math.Min(encoded.Length, 4096)];
        encoded.Position = encoded.Length - tail.Length;
        encoded.ReadExactly(tail);
        int last = tail.AsSpan().LastIndexOfAnyExcept((byte)'\r', (byte)'\n');
        if (last < 0) return null;
        int line = 0;
        encoded.Position = 0;
        if (content.Encoding == ContentEncoding.Base64)
        {
            var buffer = new byte[8192];
            for (int read, end = -1; end < 0 && (read = encoded.Read(buffer)) > 0;)
            {
                end = buffer.AsSpan(0, read).IndexOfAny((byte)'\r', (byte)'\n');
                line += end < 0 ? read : end;
            }
            if (line == 0) return null;
        }
        using LineHash there = new(skipHeaders: false), made = new(skipHeaders: false);
        encoded.Position = 0;
        encoded.CopyTo(there);
        using Stream bytes = file.Content.OpenRead();
        return Fill(bytes, line, made) && there.Finish().AsSpan().SequenceEqual(made.Finish()) ? (line, Encoding.Latin1.GetString(tail, last + 1, tail.Length - last - 1)) : null;
    }

    // Line: characters of Base64 in each line, or 0 for the bytes as they are.
    private static bool Fill(Stream file, int line, Stream target)
    {
        if (line == 0) { file.CopyTo(target); return true; }
        long left = file.Length, all = (left + 2) / 3 * 4;
        if (line >= all) line = 0;
        else if (line % 4 != 0) return false;
        const int most = 3 * 8192;
        var bytes = new byte[most];
        var text = new byte[most / 3 * 4];
        for (int free = line / 4 * 3; left > 0;)
        {
            int size = (int)Math.Min(left, line == 0 ? most : Math.Min(most, free));
            file.ReadExactly(bytes, 0, size);
            System.Buffers.Text.Base64.EncodeToUtf8(bytes.AsSpan(0, size), text, out _, out int written);
            target.Write(text, 0, written);
            left -= size;
            if (line > 0 && (free -= size) <= 0 && left > 0) { target.Write("\r\n"u8); free = line / 4 * 3; }
        }
        return true;
    }

    /// <summary>Writes the bytes of the part again. False when the note is damaged. Then what was written is of no use.</summary>
    internal static bool Expand(BodyLayout.Exact copy, Func<int, Stream> file, Stream target)
    {
        int at = 0, last = copy.First - 1;
        foreach (var (place, index, line) in copy.Holes)
        {
            // Each file once and in order, so that a note cannot ask for more than the mail has.
            if (place < at || place > copy.Content.Length || line < 0 || index <= last || index >= copy.First + (long)copy.Count) return false;
            target.Write(Encoding.Latin1.GetBytes(copy.Content, at, place - at));
            using Stream bytes = file(index);
            using var lines = new CrLfStream(new TrimStream(target));
            if (!Fill(bytes, line, lines)) return false;
            (at, last) = (place, index);
        }
        target.Write(Encoding.Latin1.GetBytes(copy.Content, at, copy.Content.Length - at));
        return true;
    }

    /// <summary>Whether all these files are in the part. Line breaks do not count. A note can name files that the part does not have.</summary>
    internal static HashSet<int> FilesIn(MimeEntity part, IEnumerable<(int Index, byte[]? Lines)> files)
    {
        var there = new Dictionary<string, int>();
        foreach (var (leaf, _) in MailInventory.Leaves(part))
        {
            using var lines = new LineHash(skipHeaders: false);
            MailInventory.WriteFile(leaf, lines);
            string hash = Convert.ToHexString(lines.Finish());
            there[hash] = there.GetValueOrDefault(hash) + 1;
        }
        var found = new HashSet<int>();
        foreach (var (index, lines) in files)
            if (lines is not null && there.GetValueOrDefault(Convert.ToHexString(lines)) is > 0 and var count)
            {
                there[Convert.ToHexString(lines)] = count - 1;
                found.Add(index);
            }
        return found;
    }

    /// <summary>Something that only takes bytes. It leaves its target open.</summary>
    internal abstract class Taker : Stream
    {
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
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

    /// <summary>Makes every line end in CRLF.</summary>
    internal sealed class CrLfStream(Stream target) : Taker
    {
        private bool _return;

        public override void Write(ReadOnlySpan<byte> data)
        {
            while (data.IndexOf((byte)'\n') is >= 0 and var at)
            {
                bool there = at > 0 ? data[at - 1] == '\r' : _return;
                target.Write(data[..at]);
                target.Write(there ? "\n"u8 : "\r\n"u8);
                data = data[(at + 1)..];
                _return = false;
            }
            target.Write(data);
            if (data.Length > 0) _return = data[^1] == '\r';
        }
    }

    /// <summary>Leaves out the line breaks at the very end.</summary>
    private sealed class TrimStream(Stream target) : Taker
    {
        private readonly MemoryStream _breaks = new();

        public override void Write(ReadOnlySpan<byte> data)
        {
            int last = data.LastIndexOfAnyExcept((byte)'\r', (byte)'\n');
            if (last >= 0)
            {
                _breaks.WriteTo(target);
                _breaks.SetLength(0);
                target.Write(data[..(last + 1)]);
            }
            _breaks.Write(data[(last + 1)..]);
        }
    }

    /// <summary>Keeps the bytes up to a limit, and none of them beyond it.</summary>
    private sealed class SmallStream(int most) : Taker
    {
        private MemoryStream? _bytes = new();
        internal byte[]? Bytes => _bytes?.ToArray();

        public override void Write(ReadOnlySpan<byte> data)
        {
            if (_bytes is null) return;
            if (_bytes.Length + data.Length > most) _bytes = null;
            else _bytes.Write(data);
        }
    }

    /// <summary>Passes everything on and looks for the line that closes the boundary.</summary>
    internal sealed class EndStream(Stream target, string boundary) : Taker
    {
        private readonly byte[] _end = Encoding.UTF8.GetBytes("--" + boundary + "--");
        private int _same;          // so many bytes of the line are those of the end, or -1
        private bool _closed;

        /// <summary>Nothing but the end of the mail or a space follows it.</summary>
        internal bool Closed => _closed || _same == _end.Length;

        public override void Write(ReadOnlySpan<byte> data)
        {
            target.Write(data);
            while (!_closed && data.Length > 0)
            {
                if (_same < 0)
                {
                    int next = data.IndexOf((byte)'\n');
                    if (next < 0) return;
                    data = data[(next + 1)..];
                    _same = 0;
                    continue;
                }
                byte b = data[0];
                data = data[1..];
                if (_same == _end.Length) _closed = b is (byte)'\r' or (byte)'\n' or (byte)' ' or (byte)'\t';
                _same = b == '\n' ? 0 : _same < _end.Length && b == _end[_same] ? _same + 1 : -1;
            }
        }
    }
}
