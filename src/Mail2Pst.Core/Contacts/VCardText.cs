// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Parsing.Mime;

namespace Mail2Pst.Core.Contacts;

/// <summary>One line of a vCard. <see cref="Value"/> still has its escapes, <see cref="Raw"/> is the line as it is written.</summary>
internal sealed record VCardLine(string? Group, string Name, List<(string Key, string Value)> Parameters, string Value, string Raw)
{
    public IEnumerable<string> Values(string key) => Parameters.Where(p => p.Key == key).Select(p => p.Value);

    /// <summary>The kinds in lower case. vCard 2.1 writes them without TYPE=.</summary>
    public IEnumerable<string> Types => Values("TYPE").SelectMany(v => v.Split(',')).Select(t => t.Trim().ToLowerInvariant()).Where(t => t.Length > 0);

    /// <summary>1 is the first choice and 101 is none, as in Thunderbird.</summary>
    public int Preference => int.TryParse(Values("PREF").FirstOrDefault(), out int pref) && pref is > 0 and <= 100 ? pref : Types.Contains("pref") ? 1 : 101;

    public string Text => VCardText.Unescape(Value);
}

/// <summary>
/// Reads a vCard line by line, so that every line can be accounted for. Versions 4.0 (RFC 6350), 3.0 (RFC 2426) and 2.1 are read.
/// </summary>
internal static class VCardText
{
    /// <summary>The lines between BEGIN and END of the first card, or null if the text has no card.</summary>
    public static List<VCardLine>? Parse(string text)
    {
        var lines = new List<VCardLine>();
        bool inside = false;
        int depth = 0;
        foreach (string raw in Unfold(text))
        {
            VCardLine? line = ParseLine(raw);
            if (line?.Name == "BEGIN" && line.Value.Trim().Equals("VCARD", StringComparison.OrdinalIgnoreCase))
            {
                if (!inside) { inside = true; continue; }
                depth++;   // a card inside a card (AGENT in 2.1) is kept as text
            }
            if (!inside) continue;
            if (line?.Name == "END" && line.Value.Trim().Equals("VCARD", StringComparison.OrdinalIgnoreCase) && depth-- == 0) break;
            lines.Add(line ?? new(null, "", new(), raw, raw));
        }
        return inside ? lines : null;
    }

    private static IEnumerable<string> Unfold(string text)
    {
        StringBuilder? line = null;
        bool soft = false;
        // A line can be very long, so nothing is copied for a part of it.
        for (int from = 0, next; from <= text.Length; from = next)
        {
            int end = text.AsSpan(from).IndexOfAny('\r', '\n') is >= 0 and var length ? from + length : text.Length;
            next = end + (text.AsSpan(end).StartsWith("\r\n") ? 2 : 1);
            if (line is not null && soft) { line.Length--; line.Append(text, from, end - from); }
            else if (line is not null && end > from && text[from] is ' ' or '\t') line!.Append(text, from + 1, end - from - 1);
            else
            {
                if (line is { Length: > 0 }) yield return line.ToString();
                line = new StringBuilder().Append(text, from, end - from);
            }
            // Quoted-printable text goes on after a = at the end of a line.
            soft = end > from && text[end - 1] == '=' && line!.ToString().Contains("QUOTED-PRINTABLE", StringComparison.OrdinalIgnoreCase);
        }
        if (line is { Length: > 0 }) yield return line.ToString();
    }

    private static VCardLine? ParseLine(string raw)
    {
        List<string> head = SplitOutsideQuotes(raw, out string? value);
        if (value is null || head[0].Trim().Length == 0) return null;
        string name = head[0].Trim();
        int dot = name.IndexOf('.');
        string? group = dot > 0 ? name[..dot].ToUpperInvariant() : null;
        if (dot >= 0) name = name[(dot + 1)..];
        var parameters = new List<(string Key, string Value)>();
        foreach (string part in head.Skip(1).Where(p => p.Trim().Length > 0))
        {
            int equals = part.IndexOf('=');
            string key = equals < 0 ? "" : part[..equals].Trim().ToUpperInvariant(), said = part[(equals + 1)..].Trim();
            if (equals < 0) key = said.ToUpperInvariant() is "QUOTED-PRINTABLE" or "BASE64" or "8BIT" or "7BIT" ? "ENCODING" : "TYPE";
            parameters.Add((key, Mail2Pst.Core.Calendar.IcalParseSupport.Caret(said.Replace("\"", ""))));
        }
        var line = new VCardLine(group, name.ToUpperInvariant(), parameters, value, raw);
        return line.Values("ENCODING").Any(e => e.Equals("QUOTED-PRINTABLE", StringComparison.OrdinalIgnoreCase)) ? line with { Value = Decode(value, line) } : line;
    }

    private static List<string> SplitOutsideQuotes(string raw, out string? value)
    {
        var parts = new List<string>();
        bool quoted = false;
        int from = 0;
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '"') quoted = !quoted && raw.IndexOf('"', i + 1) > 0;   // one that is never closed is an ordinary character
            else if (!quoted && c is ';' or ':')
            {
                parts.Add(raw[from..i]);
                from = i + 1;
                if (c == ':') { value = raw[from..]; return parts; }
            }
        }
        value = null;
        parts.Add(raw[from..]);
        return parts;
    }

    private static string Decode(string value, VCardLine line)
    {
        var bytes = new List<byte>();
        string[] parts = value.Split('=');
        bytes.AddRange(Encoding.UTF8.GetBytes(parts[0]));
        foreach (string part in parts.Skip(1))
        {
            bool code = part.Length >= 2 && Uri.IsHexDigit(part[0]) && Uri.IsHexDigit(part[1]);
            bytes.Add(code ? Convert.ToByte(part[..2], 16) : (byte)'=');
            bytes.AddRange(Encoding.UTF8.GetBytes(code ? part[2..] : part));
        }
        string? charset = line.Values("CHARSET").FirstOrDefault();
        string text = (string.IsNullOrEmpty(charset) ? TextDecoder.Strict(bytes.ToArray(), Encoding.UTF8) : TextDecoder.Named(bytes.ToArray(), charset)?.Text)
            ?? throw new FormatException($"a value of the vCard is not in the character set {(string.IsNullOrEmpty(charset) ? "UTF-8" : "that it names")}");
        return text.Replace("\\", "\\\\").Replace("\r\n", "\\n").Replace("\n", "\\n").Replace("\\\\;", "\\;");
    }

    /// <summary>Splits at a separator that has no backslash before it. The parts still have their escapes.</summary>
    public static List<string> Split(string value, char separator)
    {
        var parts = new List<string>();
        int from = 0;
        for (int i = 0; i < value.Length; i++)
            if (value[i] == '\\') i++;
            else if (value[i] == separator) { parts.Add(value[from..i]); from = i + 1; }
        parts.Add(value[from..]);
        return parts;
    }

    public static string Unescape(string value)
    {
        if (!value.Contains('\\')) return value;
        var text = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] != '\\' || i + 1 == value.Length) { text.Append(value[i]); continue; }
            char next = value[++i];
            if (next is 'n' or 'N') text.Append("\r\n");
            else if (next is '\\' or ',' or ';' or ':') text.Append(next);
            else text.Append('\\').Append(next);
        }
        return text.ToString();
    }
}
