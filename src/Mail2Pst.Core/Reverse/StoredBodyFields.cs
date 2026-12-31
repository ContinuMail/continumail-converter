// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Parsing.Mime;
using MimeKit;

namespace Mail2Pst.Core.Reverse;

/// <summary>
/// The header fields of a mail also describe its body. Outlook keeps them as they were, but not the body. They come back
/// when they are true for the body that is made now: the same kind, the same parameters, and a text that fits.
/// </summary>
internal static class StoredBodyFields
{
    /// <summary>What the stored fields say the body was. Null when they do not say it, or say it twice.</summary>
    internal static ContentType? TypeOf(string? block) => Only(block, "Content-Type") is { } value && ContentType.TryParse(value, out ContentType? type) ? type : null;
    internal static string? FileNameOf(string? block) => Only(block, "Content-Disposition") is { } value && ContentDisposition.TryParse(value, out ContentDisposition? place) ? place.FileName : null;

    private static string? Only(string? block, string name) => MailComparison.Split(block, only: name) is [var one] ? one.Value : null;

    /// <summary>Whether a mail program reads this body in the same way when nothing describes it (RFC 2045 5.2).</summary>
    internal static bool IsDefault([NotNullWhen(true)] MimeEntity? body) => body is TextPart text && text.ContentType.IsMimeType("text", "plain") && text.ContentDisposition is null &&
        text.ContentTransferEncoding is default(ContentEncoding) or ContentEncoding.SevenBit && Ascii.IsValid(text.Text);

    internal static void Restore(MimeEntity body, IReadOnlyList<(string Name, string Value)> fields)
    {
        (string Name, string Value)? Only(string name) => fields.Where(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList() is [var one] ? one : null;
        if (Only("Content-Type") is not { } written || !ContentType.TryParse(Encoding.UTF8.GetBytes(written.Value), out ContentType? type) ||
            !type.IsMimeType(body.ContentType.MediaType, body.ContentType.MediaSubtype)) return;
        ContentEncoding? encoding = Only("Content-Transfer-Encoding") is { } way ? EncodingOf(way.Value) : null;

        if (body is Multipart group)
        {
            // Without this parameter a group of related parts is as good, so its absence says nothing about the parts.
            if (!Same(type.Parameters, group.ContentType.Parameters, "boundary", type.Parameters.Contains("type") ? null : "type")) return;
            if (type.Boundary is not { Length: > 0 and <= 70 } boundary || boundary != group.Boundary && IsUsed(boundary, group)) return;
            group.Boundary = boundary;
        }
        else if (body is TextPart text && !text.IsAttachment)
        {
            if (!Same(type.Parameters, text.ContentType.Parameters, "charset", null) || !Encode(text, type.Charset, encoding)) return;
        }
        else if (!Same(type.Parameters, body.ContentType.Parameters, null, null)) return;
        Put(body, written.Name, written.Value);

        foreach (var (name, value) in fields)
            if (Only(name) is not null && (name.Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase) ? IsPlace(value)
                : body is MimePart part && encoding == part.ContentTransferEncoding && name.Equals("Content-Transfer-Encoding", StringComparison.OrdinalIgnoreCase)))
            {
                body.Headers.RemoveAll(name);
                Put(body, name, value);
            }

        bool IsPlace(string value) => ContentDisposition.TryParse(Encoding.UTF8.GetBytes(value), out ContentDisposition? disposition) &&
            (body.ContentDisposition is { } now ? disposition.Disposition.Equals(now.Disposition, StringComparison.OrdinalIgnoreCase) && Same(disposition.Parameters, now.Parameters, null, null)
                : disposition.Disposition.Equals(ContentDisposition.Inline, StringComparison.OrdinalIgnoreCase) && disposition.Parameters.Count == 0);
    }

    private static void Put(MimeEntity body, string name, string raw)
    {
        var header = new Header(name, "text/plain");   // the library asks for a valid one
        header.SetRawValue(Encoding.UTF8.GetBytes(raw));
        body.Headers.Replace(header);
    }

    private static bool Same(ParameterList one, ParameterList other, string? but, string? also)
    {
        List<(string, string)> All(ParameterList list) => list.Where(p => !p.Name.Equals(but, StringComparison.OrdinalIgnoreCase) && !p.Name.Equals(also, StringComparison.OrdinalIgnoreCase))
            .Select(p => (p.Name.ToLowerInvariant(), p.Value)).Order().ToList();
        return All(one).SequenceEqual(All(other));
    }

    private static ContentEncoding? EncodingOf(string value) => value.Trim().ToLowerInvariant() switch
    {
        "7bit" => ContentEncoding.SevenBit, "8bit" => ContentEncoding.EightBit, "base64" => ContentEncoding.Base64, "quoted-printable" => ContentEncoding.QuotedPrintable, _ => null,
    };

    // Writes the text in its old character set. False when that cannot hold the text of now.
    private static bool Encode(TextPart part, string? charset, ContentEncoding? encoding)
    {
        // Text that nobody could read has only its bytes.
        if (part.ContentTransferEncoding != default(ContentEncoding) || part.ContentType.Charset is { } own && !own.Equals("utf-8", StringComparison.OrdinalIgnoreCase)) return false;
        Encoding? old = charset is null ? null : TextDecoder.EncodingOf(charset);
        bool wrapped = encoding is ContentEncoding.Base64 or ContentEncoding.QuotedPrintable;
        // Its bytes are what a reader of UTF-8 has to find, so nothing is written anew. The library ends each line in CRLF when it is asked for the text.
        if (old?.CodePage == 65001 && part.ContentType.Charset is not null && MadeOf(part) is { } made)
        {
            var look = new Look();
            CopyTo(made, look);
            if (look is { IsUtf8: true, HasOtherLines: false })
            {
                if (!wrapped && look.HasZero) return false;
                part.Content = new MimeContent(made);
                if (encoding is { } same && (wrapped || same == ContentEncoding.EightBit || look.IsAscii)) part.ContentTransferEncoding = same;
                return true;
            }
        }
        byte[] bytes;
        if (charset is null)
        {
            string text = LineEnds.TextOf(part);
            if (!Ascii.IsValid(text)) return false;
            bytes = Encoding.ASCII.GetBytes(text);
        }
        else
        {
            if (old is null) return false;
            string text = LineEnds.TextOf(part);
            bytes = old.GetBytes(text);
            // As a reader finds it, which for some names is another character set than the name says.
            if (TextDecoder.Decode(bytes, charset) is not { Guessed: false } read || read.Text != text) return false;
        }
        if (!wrapped && bytes.AsSpan().Contains((byte)0)) return false;
        part.Content = new MimeContent(new MemoryStream(bytes, writable: false));
        if (encoding is { } way && (wrapped || way == ContentEncoding.EightBit || Ascii.IsValid(bytes))) part.ContentTransferEncoding = way;
        return true;
    }

    /// <summary>The bytes of a part that has them in memory and without an encoding. Null for any other. They are not copied: for a large mailbox that costs seconds.</summary>
    private static MemoryStream? MadeOf(MimePart part) => part.ContentTransferEncoding == default(ContentEncoding) &&
        part.Content is { Encoding: default(ContentEncoding), Stream: MemoryStream { Position: 0 } bytes } ? bytes : null;

    private static void CopyTo(MemoryStream bytes, Stream other)
    {
        bytes.CopyTo(other);
        bytes.Position = 0;
    }

    private sealed class Look : ProtectedMail.Taker
    {
        internal bool IsUtf8 { get; private set; } = true;
        internal bool IsAscii { get; private set; } = true;
        internal bool HasZero { get; private set; }
        internal bool HasOtherLines { get; private set; }

        public override void Write(ReadOnlySpan<byte> data)
        {
            IsAscii = IsAscii && Ascii.IsValid(data);
            IsUtf8 = IsUtf8 && (IsAscii || System.Text.Unicode.Utf8.IsValid(data));
            HasZero = HasZero || data.Contains((byte)0);
            HasOtherLines = HasOtherLines || data.Count("\r\n"u8) != data.Count((byte)'\n');
        }
    }

    /// <summary>Whether a line in these parts would end one of them. Whoever wrote the mail knew its boundary, and Outlook gives the text without its encoding.</summary>
    private static bool IsUsed(string boundary, Multipart group)
    {
        if ("=-".StartsWith(boundary, StringComparison.Ordinal)) return true;   // how the boundaries begin that are made for the groups inside
        using var lines = new LineSearch(Encoding.UTF8.GetBytes("--" + boundary));
        return Holds(group);

        bool Holds(Multipart parts)
        {
            if (parts != group && parts.Boundary?.StartsWith(boundary, StringComparison.Ordinal) == true || Has(parts.Preamble) || Has(parts.Epilogue)) return true;
            foreach (MimeEntity part in parts)
            {
                if (part is Multipart inner) { if (Holds(inner)) return true; continue; }
                if (part is MimePart { ContentTransferEncoding: ContentEncoding.Base64 }) continue;
                if (part is MimePart one && MadeOf(one) is { } made)
                {
                    // The same as below, without the library's way of writing in small pieces.
                    part.Headers.WriteTo(LineEnds.CrLf, lines);
                    lines.Write("\n"u8);
                    CopyTo(made, lines);
                }
                else part.WriteTo(LineEnds.CrLf, lines);
                lines.Write("\n"u8);
                if (lines.Found) return true;
            }
            return false;
        }

        bool Has(string? text)
        {
            if (text is null) return false;
            lines.Write(Encoding.UTF8.GetBytes("\n" + text + "\n"));
            return lines.Found;
        }
    }

    private sealed class LineSearch(byte[] start) : ProtectedMail.Taker
    {
        private int _at;   // how much of the start this line has; -1 when it is another line
        internal bool Found { get; private set; }

        public override void Write(ReadOnlySpan<byte> data)
        {
            for (int i = 0; i < data.Length; i++)
            {
                if (_at < 0)      // nearly every line is another one after its first letter
                {
                    int end = data[i..].IndexOfAny((byte)'\n', (byte)'\r');
                    if (end < 0) return;
                    i += end;
                }
                byte b = data[i];
                if (b is (byte)'\n' or (byte)'\r') _at = 0;
                else if (_at >= 0 && _at < start.Length) _at = b == start[_at] ? _at + 1 : -1;
                if (_at == start.Length) Found = true;
            }
        }
    }
}
