// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;
using MimeKit.Encodings;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>
/// Whether text can be read with the character set that the mail names. The parser replaces bytes that do not fit,
/// reads an unknown character set as another one, guesses when none is named, and says nothing about any of it.
/// </summary>
internal static class CharsetCheck
{
    /// <param name="text">What the parser made of the part.</param>
    internal static bool Fits(TextPart part, string text)
    {
        string? charset = part.ContentType.Charset is { Length: > 0 } name ? name : null;
        // The parser writes a question mark, or a letter outside ASCII, for what it cannot read.
        if (part.Content is null || (charset is null || (IsAsciiBased(charset) && EncodingOf(charset) is not null)) && Ascii.IsValid(text) && !text.Contains('?')) return true;
        using var stream = new MemoryStream();
        part.Content.DecodeTo(stream);
        ReadOnlySpan<byte> bytes = stream.GetBuffer().AsSpan(0, (int)stream.Length);
        return Fits(bytes, charset) || (charset is null && part.IsHtml && part.TryDetectEncoding(out Encoding? found, out _) && Fits(bytes, found));
    }

    /// <param name="value">The value of a header field as it is in the mail.</param>
    /// <param name="decoded">What the parser made of it.</param>
    internal static bool HeaderFits(byte[] value, string? decoded)
    {
        string field = Encoding.Latin1.GetString(value);
        var texts = Words(field).Concat(Parameters(field)).ToList();
        if (!Fits(value, charset: null) || !texts.All(t => Fits(t.Bytes, t.Charset))) return false;
        // The parser can divide the field in another way than this class. Its sign for a lost letter must be in the mail.
        const char lost = '\uFFFD';
        return decoded?.Contains(lost) != true || Encoding.UTF8.GetString(value).Contains(lost) ||
            texts.Any(t => (t.Charset is null ? Encoding.UTF8 : EncodingOf(t.Charset))?.GetString(t.Bytes).Contains(lost) == true);
    }

    /// <summary>For a multipart that could not be divided. It names no character set.</summary>
    internal static bool Fits(Multipart undivided)
    {
        if (undivided.Preamble is not { } text || Ascii.IsValid(text)) return true;
        using var stream = new MemoryStream();
        undivided.WriteTo(stream, contentOnly: true);
        return Fits(stream.GetBuffer().AsSpan(0, (int)stream.Length), charset: null);
    }

    private static bool Fits(ReadOnlySpan<byte> bytes, string? charset)
    {
        if (bytes.IsEmpty) return true;
        if (!bytes.ContainsAnyExceptInRange((byte)0, (byte)0x7F) && (charset is null || IsAsciiBased(charset))) return true;
        // Without "le" or "be" only the mark at the start tells the order. The parser always reads the low byte first.
        if (charset is not null && Regex.IsMatch(charset, @"^(utf-?(16|32)|ucs-?[24]|iso-10646-ucs-[24]|unicode)\z", RegexOptions.IgnoreCase) &&
            !bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])) return false;
        return (charset is null ? Encoding.UTF8 : EncodingOf(charset)) is { } encoding && Fits(bytes, encoding);
    }

    private static bool Fits(ReadOnlySpan<byte> bytes, Encoding encoding)
    {
        var strict = (Encoding)encoding.Clone();
        strict.DecoderFallback = DecoderFallback.ExceptionFallback;
        try
        {
            string text = strict.GetString(bytes);
            if (strict.CodePage is 65001 or 65000 or 1200 or 1201 or 12000 or 12001 or 54936) return true;   // all of Unicode
            // Nobody writes these control characters. They are letters of another character set, such as the euro sign.
            // For a byte without a meaning .NET gives a character for private use. On a Mac one of them is the Apple logo.
            if (strict.CodePage is >= 10000 and < 10100) text = text.Replace("\uF8FF", "");
            return !text.AsSpan().ContainsAnyInRange('\u0080', '\u009F') && !text.AsSpan().ContainsAnyInRange('\uE000', '\uF8FF');
        }
        catch (DecoderFallbackException) { return false; }
    }

    // Encoded words (RFC 2047). A letter can be divided over two words that follow each other.
    private static IEnumerable<(string Charset, byte[] Bytes)> Words(string field)
    {
        var bytes = new List<byte>();
        string charset = "", encoding = "";
        int end = -1;
        // Up to the last end of a word: without one the search would go through the whole field for every beginning.
        field = field[..(field.LastIndexOf("?=", StringComparison.Ordinal) is var last and >= 0 ? last + 2 : 0)];
        foreach (Match word in Regex.Matches(field, @"=\?(?<charset>[^?*\s]+)(?:\*[^?\s]*)?\?(?<encoding>[bqBQ])\?(?<text>(?:[^?]|\?(?!=))*)\?="))
        {
            string name = word.Groups["charset"].Value, form = word.Groups["encoding"].Value.ToLowerInvariant();
            if (end >= 0 && (!name.Equals(charset, StringComparison.OrdinalIgnoreCase) || form != encoding || !string.IsNullOrWhiteSpace(field[end..word.Index])))
            {
                yield return (charset, bytes.ToArray());
                bytes.Clear();
            }
            (charset, encoding, end) = (name, form, word.Index + word.Length);
            IMimeDecoder decoder = form == "b" ? new Base64Decoder() : new QuotedPrintableDecoder(rfc2047: true);
            byte[] input = Encoding.Latin1.GetBytes(word.Groups["text"].Value), output = new byte[decoder.EstimateOutputLength(input.Length)];
            bytes.AddRange(output[..decoder.Decode(input, 0, input.Length, output)]);
        }
        if (end >= 0) yield return (charset, bytes.ToArray());
    }

    // File names in the form of RFC 2231: filename*=utf-8''name, or filename*0*=... in several pieces.
    private static IEnumerable<(string? Charset, byte[] Bytes)> Parameters(string field) =>
        Regex.Matches(field, @"\b(?<name>filename|name)\s*\*(?:(?<number>\d{1,4})(?<coded>\*)?)?\s*=\s*(?:""(?<value>[^""]*)""|(?<value>[^;\s]*))", RegexOptions.IgnoreCase)
            .GroupBy(m => m.Groups["name"].Value.ToLowerInvariant()).Select(pieces =>
            {
                var bytes = new List<byte>();
                string? charset = null;
                foreach (Match piece in pieces.OrderBy(m => m.Groups["number"].Success ? int.Parse(m.Groups["number"].Value) : 0))
                {
                    string value = piece.Groups["value"].Value;
                    if (piece.Groups["number"].Success && !piece.Groups["coded"].Success) { bytes.AddRange(Encoding.Latin1.GetBytes(value)); continue; }
                    if (bytes.Count == 0 && value.Split('\'', 3) is [var named, _, var rest]) (charset, value) = (named.Length > 0 ? named : null, rest);
                    bytes.AddRange(Encoding.Latin1.GetBytes(Regex.Replace(value, "%([0-9A-Fa-f]{2})", m => ((char)Convert.ToByte(m.Groups[1].Value, 16)).ToString())));
                }
                return (charset, bytes.ToArray());
            });

    private static Encoding? EncodingOf(string charset)
    {
        try { return new ContentType("text", "plain") { Charset = charset }.CharsetEncoding; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return null; }
    }

    // The others write other letters with ASCII bytes.
    private static bool IsAsciiBased(string charset) => !Regex.IsMatch(charset, "utf-?7|utf-?(16|32)|ucs|iso-2022|hz", RegexOptions.IgnoreCase);
}
