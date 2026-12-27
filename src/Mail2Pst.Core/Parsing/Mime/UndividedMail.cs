// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using MimeKit;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>
/// A mail that says it has parts, but its text uses another boundary than its header. Outlook gets everything as one plain
/// text. The note about the arrangement (<see cref="Models.BodyLayout"/>) holds the code page of the text and the type as
/// it was written, <c>65001; multipart/mixed; boundary="b"</c>, so an unchanged text goes back to where it was.
/// </summary>
internal static class UndividedMail
{
    /// <summary>Null when the text would not give the same bytes again.</summary>
    internal static string? NoteOf(Multipart damaged)
    {
        if (damaged.Preamble is not { Length: > 0 } || !string.IsNullOrEmpty(damaged.Epilogue) ||
            damaged.Headers.FirstOrDefault(h => h.Id == HeaderId.ContentType) is not { } type) return null;
        DecodedText read = TextDecoder.Decode(damaged);
        string note = $"{read.Used.CodePage};{Encoding.Latin1.GetString(type.RawValue)}";
        using Multipart? again = Build(note, read.Text);
        return again is not null && BytesOf(again).AsSpan().SequenceEqual(BytesOf(damaged)) ? note : null;
    }

    /// <summary>Null when the note is damaged.</summary>
    internal static Multipart? Build(string note, string text)
    {
        int end = note.IndexOf(';');
        if (end < 0 || !int.TryParse(note.AsSpan(0, end), out int page) || TextDecoder.EncodingOf(page) is not { } encoding) return null;
        string head = "Content-Type:" + note[(end + 1)..].TrimEnd('\r', '\n') + "\r\n\r\n";
        byte[] body = encoding.GetBytes(text.Replace("\r\n", "\n").Replace("\n", "\r\n"));
        return PartFields.Load([.. Encoding.Latin1.GetBytes(head), .. body]) as Multipart is { Count: 0 } whole ? whole : null;
    }

    internal static bool Is(MimeEntity part, string note) => part is Multipart { Count: 0 } && Build(note, "") is { } was &&
        part.ContentType.MimeType.Equals(was.ContentType.MimeType, StringComparison.OrdinalIgnoreCase) && part.ContentType.Boundary == was.ContentType.Boundary;

    // The library keeps the end of a line as it was read.
    private static byte[] BytesOf(Multipart damaged)
    {
        using var bytes = new MemoryStream();
        damaged.WriteTo(LineEnds.CrLf, bytes, contentOnly: true);
        return Encoding.Latin1.GetBytes(Encoding.Latin1.GetString(bytes.GetBuffer(), 0, (int)bytes.Length).Replace("\r\n", "\n"));
    }
}
