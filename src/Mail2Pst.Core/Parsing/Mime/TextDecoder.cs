// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Text;
using MimeKit;

namespace Mail2Pst.Core.Parsing.Mime;

/// <param name="Guessed">The name of the character set is wrong or missing, so the letters can be others.</param>
/// <param name="Lost">Some bytes are no letter in any character set that comes into question.</param>
internal sealed record DecodedText(string Text, Encoding Used, bool Guessed, bool Lost = false);

/// <summary>
/// Reads text in the character set it is really in. A name that fits the bytes is believed. After that come the name
/// in the HTML itself, UTF-8, and windows-1252, the one that programs without a name used most.
/// </summary>
internal static class TextDecoder
{
    static TextDecoder() => CodePages.Register();

    private const char Lost = '\uFFFD';
    private static readonly Encoding Windows = Encoding.GetEncoding(1252);

    internal static DecodedText Decode(TextPart part)
    {
        if (part.Content is null) return new("", Encoding.UTF8, false);
        using var stream = new MemoryStream();
        part.Content.DecodeTo(stream);
        DecodedText found = Decode(stream.GetBuffer().AsSpan(0, (int)stream.Length), part.ContentType.Charset, part.IsHtml);
        return found with { Text = found.Text.Replace("\r\n", "\n").Replace("\n", "\r\n") };   // as everywhere in a PST
    }

    /// <summary>The text of a multipart that could not be divided. It names no character set.</summary>
    internal static DecodedText Decode(Multipart undivided)
    {
        string text = undivided.Preamble ?? "";
        if (Ascii.IsValid(text)) return new(text, Encoding.UTF8, false);
        using var stream = new MemoryStream();
        undivided.WriteTo(LineEnds.CrLf, stream, contentOnly: true);
        // The parser reads it as UTF-8, and when that does not fit as Latin-1, which keeps every byte.
        if (Strict(stream.GetBuffer().AsSpan(0, (int)stream.Length), Encoding.UTF8) is not null || text.Any(c => c > 0xFF)) return new(text, Encoding.UTF8, false);
        return Decode(Encoding.Latin1.GetBytes(text), null, html: false);
    }

    /// <summary>Text in a header outside encoded words. It has no name of a character set.</summary>
    internal static DecodedText DecodeHeader(byte[] raw) => Decode(raw, null, html: false);

    internal static DecodedText Decode(ReadOnlySpan<byte> bytes, string? charset, bool html = false)
    {
        if (string.IsNullOrWhiteSpace(charset)) charset = null;
        bool ascii = Ascii.IsValid(bytes);
        if (ascii && (charset is null || IsAsciiBased(charset))) return new(Encoding.ASCII.GetString(bytes), Encoding.UTF8, false);

        if (charset is not null && Named(bytes, charset) is { } named) return named;
        if (html && NameInHtml(bytes) is { } inHtml && IsAsciiBased(inHtml) && Named(bytes, inHtml) is { } found)
            // Almost any bytes fit most character sets. Letters that are whole in UTF-8 are no accident.
            return found.Used.CodePage != 65001 && Strict(bytes, Encoding.UTF8) is { } whole && !ascii ? new(whole, Encoding.UTF8, Guessed: true) : found;
        if (Strict(bytes, Encoding.UTF8) is { } utf8) return new(utf8, Encoding.UTF8, Guessed: charset is not null);
        // One damaged byte does not make it another character set.
        if (Damaged(bytes, charset is null ? Encoding.UTF8 : EncodingOf(charset)) is { } damaged) return damaged;
        if (charset is not null && Damaged(bytes, Encoding.UTF8) is { } other) return other;
        return AsWindows(bytes, guessed: true);
    }

    /// <summary>
    /// HTML that a PST stores. The code page that it states counts, then the name in the HTML, UTF-8 and the code page
    /// of the message. Null when the bytes fit none of them.
    /// </summary>
    internal static DecodedText? DecodeStored(byte[] bytes, int? stated, int? message)
    {
        bool ascii = Ascii.IsValid(bytes);
        if (stated is { } page && Paged(bytes, page) is { } known) return known;
        if (ascii && (stated is null or 65001 or 20127 || EncodingOf(stated.Value) is { } base7 && IsAsciiBased(base7.WebName))) return new(Encoding.ASCII.GetString(bytes), Encoding.UTF8, false);
        // An unknown page says that the letters can be others than the ones found below.
        bool unknown = stated is { } number && EncodingOf(number) is null;
        // Almost any bytes fit most character sets. Letters that are whole in UTF-8 are no accident.
        string? whole = Strict(bytes, Encoding.UTF8);
        if (NameInHtml(bytes) is { } name && Named(bytes, name) is { } named)
            return whole is null || ascii || named.Used.CodePage == 65001 ? named : new(whole, Encoding.UTF8, Guessed: true);
        if (whole is not null) return new(whole, Encoding.UTF8, Guessed: unknown);
        return message is { } own && Paged(bytes, own) is { } last ? last with { Guessed = last.Guessed || unknown } : null;
    }

    /// <summary>Whether such HTML or its message names a character set that we do not know. Another program can perhaps read it.</summary>
    internal static bool NamesUnknown(byte[] bytes, int? message) =>
        NameInHtml(bytes) is { } name && EncodingOf(name) is null || message is { } page && EncodingOf(page) is null;

    /// <summary>Null when the bytes do not fit the code page, or nobody knows it.</summary>
    internal static string? StrictPage(byte[] bytes, int page) => EncodingOf(page) is { } encoding ? Strict(bytes, encoding) : null;

    private static DecodedText? Paged(byte[] bytes, int page)
    {
        if (page == 65000) return Named(bytes, "utf-7");
        return EncodingOf(page) is not { } encoding ? null : Named(bytes, encoding.WebName) is { Lost: false } found ? found : null;
    }

    internal static Encoding? EncodingOf(int page)
    {
        try { return Encoding.GetEncoding(page); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return null; }
    }

    // Null when the bytes do not fit the character set.
    internal static DecodedText? Named(ReadOnlySpan<byte> bytes, string charset)
    {
        if (Regex.IsMatch(charset, @"^(unicode-1-1-)?utf-?7\z", RegexOptions.IgnoreCase))
            return Utf7(bytes) is { } text ? new(text, Encoding.ASCII, false) : null;
        if (EncodingOf(charset) is not { } encoding) return null;
        switch (encoding.CodePage)
        {
            case 20127:
                return null;   // the bytes above 0x7F are something else
            case 28599 when bytes.ContainsAnyInRange((byte)0x80, (byte)0x9F):
                encoding = Encoding.GetEncoding(1254);   // the same for Turkish
                break;
            case 28591 when bytes.ContainsAnyInRange((byte)0x80, (byte)0x9F):
                // Programs write windows-1252 and call it iso-8859-1. Every mail program reads it that way.
                return Strict(bytes, Encoding.UTF8) is { } utf8 ? new(utf8, Encoding.UTF8, Guessed: true) : AsWindows(bytes, guessed: false);
        }
        if (Regex.Match(charset, @"^(?:utf-?(16|32)|ucs-?([24])|iso-10646-ucs-([24])|unicode)\z", RegexOptions.IgnoreCase) is { Success: true } wide)
            return Wide(bytes, four: wide.Value.Contains('4') || wide.Value.Contains("32"));
        return Strict(bytes, encoding) is { } fitting ? new(fitting, encoding, false) : null;
    }

    // Without "le" or "be" in the name, the mark at the start tells which byte comes first.
    private static DecodedText? Wide(ReadOnlySpan<byte> bytes, bool four)
    {
        ReadOnlySpan<byte> low = four ? [0xFF, 0xFE, 0, 0] : [0xFF, 0xFE], high = four ? [0, 0, 0xFE, 0xFF] : [0xFE, 0xFF];
        bool lowFirst = bytes.StartsWith(low), highFirst = bytes.StartsWith(high);
        // Plain ASCII under this name has no zeros in it.
        if (!lowFirst && !highFirst && Ascii.IsValid(bytes) && !bytes.Contains((byte)0)) return null;
        Encoding encoding = four ? new UTF32Encoding(highFirst, false) : new UnicodeEncoding(highFirst, false);
        return Strict(bytes[(lowFirst || highFirst ? low.Length : 0)..], encoding) is { } text ? new(text, encoding, Guessed: !lowFirst && !highFirst) : null;
    }

    private static DecodedText AsWindows(ReadOnlySpan<byte> bytes, bool guessed)
    {
        string text = Windows.GetString(bytes);
        bool lost = HasControls(text);
        return new(text, Windows, guessed && !lost, lost);
    }

    /// <summary>The text in a known character set, when more of its special letters fit than do not.</summary>
    private static DecodedText? Damaged(ReadOnlySpan<byte> bytes, Encoding? encoding)
    {
        if (encoding is null or { CodePage: 20127 }) return null;
        var lenient = (Encoding)encoding.Clone();
        lenient.DecoderFallback = new DecoderReplacementFallback(Lost.ToString());
        string text = lenient.GetString(bytes);
        int lost = text.Count(c => c == Lost || IsNoLetter(c) && !(c >= '\uE000' && WebEncodings.Knows(lenient))), letters = text.Count(c => c >= 0x80) - lost;
        // Two letters that are whole in UTF-8, before anything is wrong, are no accident either.
        int first = text.IndexOf(Lost);
        bool begun = encoding.CodePage == 65001 && first > 0 && text.AsSpan(0, first).ToString().Count(c => c >= 0x80) >= 2;
        return letters > lost || begun ? new(text, encoding, false, Lost: true) : null;
    }

    /// <summary>Null when a byte has no meaning in this character set.</summary>
    internal static string? Strict(ReadOnlySpan<byte> bytes, Encoding encoding)
    {
        var strict = (Encoding)encoding.Clone();
        strict.DecoderFallback = DecoderFallback.ExceptionFallback;
        try
        {
            string text = strict.GetString(bytes);
            if (strict.CodePage is 65001 or 1200 or 1201 or 12000 or 12001 or 54936) return text;   // all of Unicode
            return HasControls(text) || !WebEncodings.Knows(strict) && text.AsSpan().ContainsAnyInRange('\uE000', '\uF8FF') ? null : text;
        }
        catch (DecoderFallbackException) { return null; }
    }

    // Nobody writes these control characters. They are letters of another character set, such as the euro sign.
    // For a byte without a meaning .NET gives one of them, or a character for private use.
    private static bool HasControls(string text) => text.AsSpan().ContainsAnyInRange('\u0080', '\u009F');
    private static bool IsNoLetter(char c) => c is (>= '\u0080' and <= '\u009F') or (>= '\uE000' and <= '\uF8FF');

    private static string? NameInHtml(ReadOnlySpan<byte> bytes)
    {
        string start = Regex.Replace(Encoding.Latin1.GetString(bytes[..Math.Min(bytes.Length, 16 * 1024)]), "<!--.*?-->", "", RegexOptions.Singleline);
        return Regex.Match(start, @"<meta\b[^>]*?\bcharset\s*=\s*[""']?\s*(?<name>[^\s""'/>;]+)", RegexOptions.IgnoreCase) is { Success: true } meta ? meta.Groups["name"].Value : null;
    }

    // RFC 2152. .NET no longer reads it, because it can hide HTML from a filter.
    private static string? Utf7(ReadOnlySpan<byte> bytes)
    {
        if (!Ascii.IsValid(bytes)) return null;
        string source = Encoding.ASCII.GetString(bytes);
        var text = new StringBuilder(source.Length);
        for (int at = 0; at < source.Length;)
        {
            if (source[at] != '+') { text.Append(source[at++]); continue; }
            int end = ++at;
            while (end < source.Length && (char.IsAsciiLetterOrDigit(source[end]) || source[end] is '+' or '/')) end++;
            string coded = source[at..end];
            bool closed = end < source.Length && source[end] == '-';
            if (coded.Length == 0)
            {
                if (!closed) return null;
                text.Append('+');
            }
            else
            {
                // Six bits for each sign. What is left after the last whole letter must be zeros, less than one sign.
                if (coded.Length % 4 == 1 || coded.Length * 6 % 16 >= 6) return null;
                byte[] letters = Convert.FromBase64String(coded.PadRight((coded.Length + 3) / 4 * 4, '='));
                if (Strict(letters.AsSpan(0, letters.Length / 2 * 2), Encoding.BigEndianUnicode) is not { } piece) return null;
                text.Append(piece);
            }
            at = closed ? end + 1 : end;
        }
        return text.ToString();
    }

    internal static Encoding? EncodingOf(string charset)
    {
        try { return new ContentType("text", "plain") { Charset = charset }.CharsetEncoding; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return null; }
    }

    // The others write other letters with ASCII bytes.
    internal static bool IsAsciiBased(string charset) => !Regex.IsMatch(charset, "utf-?7|utf-?(16|32)|ucs|^unicode|iso-2022|hz", RegexOptions.IgnoreCase);
}
