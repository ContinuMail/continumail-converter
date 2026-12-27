// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;
using MimeKit.Encodings;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>
/// Gives the MIME parser header fields that it can read. It replaces letters that do not fit the named character set.
/// Here such a piece is read by <see cref="TextDecoder"/> and written again in UTF-8, before anything uses the field.
/// </summary>
internal static class HeaderText
{
    /// <summary>One or more encoded words that belong together (RFC 2047). A letter can be divided over two of them.</summary>
    /// <param name="Mixed">Some are base64 and some are not. The parser reads those one by one.</param>
    internal readonly record struct Words(int Start, int End, string Charset, byte[] Bytes, bool Mixed);

    /// <summary>Repairs the people, the subject and the file names. The stored headers must have been copied before.</summary>
    internal static (bool Guessed, bool Lost) Repair(MimeMessage mime)
    {
        bool guessed = false, lost = false;
        foreach (Header header in mime.Headers.Where(h => h.Id is HeaderId.From or HeaderId.Sender or HeaderId.ReplyTo or HeaderId.To or HeaderId.Cc or HeaderId.Bcc
                     or HeaderId.Subject || h.Field.Equals("Thread-Topic", StringComparison.OrdinalIgnoreCase)).ToList())
            if (Repaired(header.RawValue) is { } value) header.SetRawValue(value);
        Names(mime.Body);
        return (guessed, lost);

        void Names(MimeEntity? entity)
        {
            if (entity is Multipart group) { foreach (MimeEntity part in group) Names(part); return; }
            if (entity is null) return;
            // The parser has already read these two, so the name is given to it as well.
            if (Field(HeaderId.ContentType) is { } type && Repaired(type.RawValue) is { } newType && ContentType.TryParse(newType, out ContentType? parsed))
            {
                type.SetRawValue(newType);
                if (entity.ContentType.Name != parsed.Name) entity.ContentType.Name = parsed.Name;
            }
            if (entity.ContentDisposition is { } disposition && Field(HeaderId.ContentDisposition) is { } old && Repaired(old.RawValue) is { } newValue &&
                ContentDisposition.TryParse(newValue, out ContentDisposition? found))
            {
                old.SetRawValue(newValue);
                if (disposition.FileName != found.FileName) disposition.FileName = found.FileName;
            }
            Header? Field(HeaderId field) => entity.Headers.FirstOrDefault(h => h.Id == field);
        }

        byte[]? Repaired(byte[] raw)
        {
            var (value, isGuess, isLost) = Repair(raw);
            guessed |= isGuess;
            lost |= isLost;
            return value;
        }
    }

    /// <summary>Null when the parser can read the field as it is.</summary>
    internal static (byte[]? Value, bool Guessed, bool Lost) Repair(byte[] raw)
    {
        bool ascii = Ascii.IsValid(raw), utf8 = !ascii && System.Text.Unicode.Utf8.IsValid(raw);
        if (ascii && raw.AsSpan().IndexOf("=?"u8) < 0) return (null, false, false);
        string field = Encoding.Latin1.GetString(raw);
        bool changed = false, guessed = false, lost = false;
        var words = Find(field).ToList();

        Encoding? around = null;   // null: as it is
        if (!ascii)
        {
            var outside = new StringBuilder();
            int from = 0;
            foreach (Words w in words) { outside.Append(field, from, w.Start - from); from = w.End; }
            outside.Append(field, from, field.Length - from);
            DecodedText text = TextDecoder.DecodeHeader(Encoding.Latin1.GetBytes(outside.ToString()));
            (guessed, lost) = (text.Guessed, text.Lost);
            if (text.Used.CodePage != 65001) { around = text.Used; changed = true; }
        }

        var result = new List<byte>(raw.Length + 32);
        int at = 0;
        foreach (Words w in words)
        {
            Around(at, w.Start);
            at = w.End;
            byte[] coded = w.Bytes;
            Queue<char>? letters = null;
            // Thunderbird makes letters of a field in UTF-8 before it reads the words, so a letter in a word of Western Europe is that letter.
            if (utf8 && !w.Mixed && TextDecoder.EncodingOf(w.Charset)?.CodePage is 28591 or 1252 && !Ascii.IsValid(raw.AsSpan(w.Start..w.End)) && !coded.Contains((byte)1))
            {
                string said = Encoding.UTF8.GetString(raw, w.Start, w.End - w.Start);
                letters = new(said.Where(c => c >= 128));
                coded = Find(string.Concat(said.Select(c => c < 128 ? c : '\u0001'))).Single().Bytes;
            }
            DecodedText text = TextDecoder.Decode(coded, w.Charset);
            if (letters is not null) text = text with { Text = string.Concat(text.Text.Select(c => c == '\u0001' && letters.TryDequeue(out char letter) ? letter : c)) };
            guessed |= text.Guessed;
            lost |= text.Lost;
            // The parser knows neither UTF-7 nor the mark of UTF-16. A letter that is not coded in the word would be read apart from it.
            if (!w.Mixed && Ascii.IsValid(raw.AsSpan(w.Start..w.End)) && !text.Guessed && !text.Lost && !Regex.IsMatch(w.Charset, "^(utf-?7|unicode|utf-?(16|32)|ucs|iso-10646)", RegexOptions.IgnoreCase) &&
                (Ascii.IsValid(w.Bytes) || TextDecoder.EncodingOf(w.Charset)?.CodePage == text.Used.CodePage))
            {
                result.AddRange(raw[w.Start..w.End]);
                continue;
            }
            changed = true;
            result.AddRange(Encoding.ASCII.GetBytes(Write(text.Text)));
        }
        Around(at, raw.Length);
        // The parser takes only a value with an end of line. The last field of a file that was cut off has none.
        if (changed && result.LastOrDefault() != '\n') result.AddRange("\r\n"u8);
        return (changed ? result.ToArray() : null, guessed, lost);

        void Around(int from, int to) => result.AddRange(around is null ? raw[from..to] : Encoding.UTF8.GetBytes(around.GetString(raw, from, to - from)));
    }

    // A word has at most 75 signs, and a letter is never divided.
    private static string Write(string text)
    {
        var words = new List<string>();
        var bytes = new List<byte>();
        foreach (Rune letter in text.EnumerateRunes())
        {
            byte[] next = Encoding.UTF8.GetBytes(letter.ToString());
            if (bytes.Count + next.Length > 45) End();
            bytes.AddRange(next);
        }
        End();
        return string.Join(" ", words);

        void End()
        {
            if (bytes.Count > 0) words.Add($"=?utf-8?B?{Convert.ToBase64String(bytes.ToArray())}?=");
            bytes.Clear();
        }
    }

    internal static IEnumerable<Words> Find(string field)
    {
        var bytes = new List<byte>();
        string charset = "", encoding = "";
        int start = -1, end = -1;
        bool mixed = false;
        // Up to the last end of a word: without one the search would go through the whole field for every beginning.
        field = field[..(field.LastIndexOf("?=", StringComparison.Ordinal) is var last and >= 0 ? last + 2 : 0)];
        foreach (Match word in Regex.Matches(field, @"=\?(?<charset>[^?*\s]+)(?:\*[^?\s]*)?\?(?<encoding>[bqBQ])\?(?<text>(?:[^?]|\?(?!=))*)\?="))
        {
            string name = word.Groups["charset"].Value, form = word.Groups["encoding"].Value.ToLowerInvariant();
            if (end >= 0 && (!name.Equals(charset, StringComparison.OrdinalIgnoreCase) || !string.IsNullOrWhiteSpace(field[end..word.Index])))
            {
                yield return new(start, end, charset, bytes.ToArray(), mixed);
                bytes.Clear();
                start = -1;
            }
            mixed = start >= 0 && (mixed || form != encoding);
            if (start < 0) start = word.Index;
            (charset, encoding, end) = (name, form, word.Index + word.Length);
            IMimeDecoder decoder = form == "b" ? new Base64Decoder() : new QuotedPrintableDecoder(rfc2047: true);
            byte[] input = Encoding.Latin1.GetBytes(word.Groups["text"].Value), output = new byte[decoder.EstimateOutputLength(input.Length)];
            bytes.AddRange(output[..decoder.Decode(input, 0, input.Length, output)]);
        }
        if (end >= 0) yield return new(start, end, charset, bytes.ToArray(), mixed);
    }
}
