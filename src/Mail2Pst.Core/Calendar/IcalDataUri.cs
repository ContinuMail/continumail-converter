// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Linq;
using System.Text;

namespace Mail2Pst.Core.Calendar;

/// <summary>
/// Decodes <c>data:</c> URIs as used in iCal ATTACH and ALTREP properties.
/// Handles both the <c>;base64</c> and percent-encoded variants, and honours
/// an optional <c>;charset=…</c> token (currently only read, not used for
/// decoding — callers handle charset themselves).
/// </summary>
internal static class IcalDataUri
{
    /// <summary>
    /// Tries to decode a <c>data:</c> URI into its media type and raw bytes.
    /// </summary>
    /// <param name="uri">The raw URI string (e.g. <c>data:text/html;base64,aGk=</c>).</param>
    /// <param name="mediaType">
    ///   On success, the bare media type without parameters (e.g. <c>text/html</c>).
    ///   Empty string when no media type is specified.
    /// </param>
    /// <param name="bytes">On success, the decoded payload bytes.</param>
    /// <returns><c>true</c> when the URI was successfully parsed and decoded.</returns>
    public static bool TryDecode(string uri, out string mediaType, out byte[] bytes)
    {
        mediaType = string.Empty;
        bytes     = Array.Empty<byte>();

        if (!uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return false;

        var commaIdx = uri.IndexOf(',');
        if (commaIdx < 0)
            return false;

        // meta = everything between "data:" and the first comma
        // e.g. "text/html;charset=utf-8;base64" or "text/plain"
        var meta    = uri.Substring("data:".Length, commaIdx - "data:".Length);
        var payload = uri.Substring(commaIdx + 1);

        // Split meta on ';' — first part is the media type, rest are params.
        var metaParts   = meta.Split(';');
        mediaType       = metaParts.Length > 0 ? metaParts[0] : string.Empty;
        bool isBase64   = false;

        for (int i = 1; i < metaParts.Length; i++)
        {
            if (metaParts[i].Equals("base64", StringComparison.OrdinalIgnoreCase))
                isBase64 = true;
            // charset= is recognised but not used — callers decode bytes themselves.
        }

        // A sign can be written as %3D, also in base64.
        byte[] plain = Percent(payload);
        if (!isBase64) { bytes = plain; return true; }
        if (Base64(Encoding.Latin1.GetString(plain)) is not { } decoded) return false;
        bytes = decoded;
        return true;
    }

    /// <summary>Base64 as Thunderbird takes it: with white space, and with or without the = at the end. Null when a part is missing or wrong.</summary>
    internal static byte[]? Base64(string text)
    {
        string letters = string.Concat(text.Where(c => c is not (' ' or '\t' or '\r' or '\n' or '\f')));
        if (letters.Length % 4 is 2 or 3 && !letters.EndsWith('=')) letters += new string('=', 4 - letters.Length % 4);
        try { return Convert.FromBase64String(letters); }
        catch (FormatException) { return null; }
    }

    // The bytes, which need not be a text. A % that no number follows stays.
    private static byte[] Percent(string text)
    {
        byte[] all = Encoding.UTF8.GetBytes(text);
        int length = 0;
        for (int i = 0; i < all.Length; i++)
            if (all[i] == '%' && i + 2 < all.Length && char.IsAsciiHexDigit((char)all[i + 1]) && char.IsAsciiHexDigit((char)all[i + 2]))
            {
                all[length++] = (byte)(Convert.ToInt32(((char)all[i + 1]).ToString(), 16) * 16 + Convert.ToInt32(((char)all[i + 2]).ToString(), 16));
                i += 2;
            }
            else all[length++] = all[i];
        return all[..length];
    }
}
