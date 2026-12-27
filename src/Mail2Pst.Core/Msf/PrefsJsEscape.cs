// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Globalization;
using System.Text;

namespace Mail2Pst.Core.Msf;

internal static class PrefsJsEscape
{
    /// <summary>A string as Thunderbird writes it. Only control characters need a code.</summary>
    public static string Quote(string text)
    {
        var sb = new StringBuilder("\"");
        foreach (char c in text)
            if (c is '\\' or '"') sb.Append('\\').Append(c);
            else if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            else sb.Append(c);
        return sb.Append('"').ToString();
    }

    /// <summary>Takes what Thunderbird takes, and nothing else. It ignores a setting with any other code, with NUL or with half of a pair.</summary>
    public static bool TryUnescape(string raw, out string result)
    {
        var sb = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '\0') { result = ""; return false; }
            if (c != '\\') { sb.Append(c); continue; }
            i++;
            if (i >= raw.Length) { result = ""; return false; } // dangling backslash
            switch (raw[i])
            {
                case '\\': sb.Append('\\'); break;
                case '"': sb.Append('"'); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case '\'': sb.Append('\''); break;
                case 'x' or 'u':
                    int digits = raw[i] == 'x' ? 2 : 4;
                    // TryParse takes NUL behind the digits.
                    if (i + digits >= raw.Length || raw.AsSpan(i + 1, digits).Contains('\0') || !ushort.TryParse(raw.AsSpan(i + 1, digits), NumberStyles.AllowHexSpecifier,
                            CultureInfo.InvariantCulture, out ushort code) || code == 0) { result = ""; return false; }
                    sb.Append((char)code);
                    i += digits;
                    break;
                default: result = ""; return false; // unknown escape -> skip line
            }
        }
        result = sb.ToString();
        for (int i = 0; i < result.Length; i++)
            if (char.IsSurrogate(result[i]) && !(i + 1 < result.Length && char.IsSurrogatePair(result[i], result[++i]))) { result = ""; return false; }
        return true;
    }
}
