// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>
/// Whether a header field is read without loss. <see cref="HeaderText"/> has repaired it before, so this finds what
/// it cannot repair, and what the parser still makes of the rest.
/// </summary>
internal static class CharsetCheck
{
    /// <param name="value">The value of a header field as the parser got it.</param>
    /// <param name="decoded">What the parser made of it.</param>
    internal static bool HeaderFits(byte[] value, string? decoded)
    {
        const char lost = '\uFFFD';
        bool plain = Ascii.IsValid(value);
        if (plain && decoded?.Contains(lost) != true && value.AsSpan().IndexOf((byte)'*') < 0) return true;
        string field = Encoding.Latin1.GetString(value);
        var parameters = Parameters(field).ToList();
        if (!plain && TextDecoder.Strict(value, Encoding.UTF8) is null) return false;
        if (!parameters.All(p => Fits(p.Bytes, p.Charset))) return false;
        // The parser can divide the field in another way. Its sign for a lost letter must be in the mail.
        return decoded?.Contains(lost) != true || Encoding.UTF8.GetString(value).Contains(lost) ||
            parameters.Select(p => (p.Bytes, p.Charset)).Concat(HeaderText.Find(field).Select(w => (w.Bytes, (string?)w.Charset)))
                .Any(t => (t.Item2 is null ? Encoding.UTF8 : TextDecoder.EncodingOf(t.Item2))?.GetString(t.Bytes).Contains(lost) == true);
    }

    private static bool Fits(byte[] bytes, string? charset) =>
        Ascii.IsValid(bytes) || ((charset is null ? Encoding.UTF8 : TextDecoder.EncodingOf(charset)) is { } encoding && TextDecoder.Strict(bytes, encoding) is not null);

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
}
