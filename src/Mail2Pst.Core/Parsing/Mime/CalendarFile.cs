// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>
/// Whether the calendar file beside an ordinary mail certainly has the whole meeting, where the user finds it. Everything
/// that is not certain counts as no.
/// </summary>
internal static partial class CalendarFile
{
    // A sign that is not seen, or a space before the ending, can hide what kind of file it is. Windows cannot write some other names.
    [GeneratedRegex(@"^(?![\p{Z}])(?:[^\p{Cc}\p{Cf}\p{Z}]| )*[^\p{Cc}\p{Cf}\p{Z}]\.ics$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Name();
    internal static bool IsName(string? name) => name is not null && !name.EndsWith('\n') && Name().IsMatch(name) && name.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) < 0 && !Device().IsMatch(name);
    [GeneratedRegex(@"^(?:CON|PRN|AUX|NUL|COM\d|LPT\d) *\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Device();

    /// <summary>A field that says one thing twice can be read in two ways.</summary>
    internal static bool SaysOnce(string? type) => type is not null && Repeated().Matches(type).GroupBy(m => m.Groups[1].Value.ToUpperInvariant()).All(g => g.Count() == 1);
    [GeneratedRegex(@"\b(charset|method)\b[\d*]*\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Repeated();

    /// <param name="charset">What the mail says. A file has no place for it, so it can only be what a calendar file has anyway.</param>
    /// <param name="method">What the mail says. The file has to say it too.</param>
    internal static bool IsWhole(byte[] bytes, string? charset, string? method)
    {
        Encoding? encoding = charset?.Trim().ToLowerInvariant() switch
        {
            null or "" or "utf-8" => new UTF8Encoding(false, true),
            "us-ascii" => Encoding.GetEncoding("us-ascii", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
            _ => null,
        };
        if (encoding is null || method is null) return false;
        string text;
        try { text = encoding.GetString(bytes).Replace("\r\n", "\n"); }
        catch (DecoderFallbackException) { return false; }
        if (text.Any(c => char.IsControl(c) && c is not ('\n' or '\t'))) return false;

        var open = new Stack<string>();
        int methods = 0, events = 0, dates = 0, ids = 0;
        List<string> lines = IcalParseSupport.UnfoldIcalLines(text.TrimEnd('\n')).Split('\n').ToList();
        for (int i = 0; i < lines.Count; i++)
        {
            if (IcalLine.Parse(lines[i]) is not { } line || !line.Name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') || open.Count == 0 && i > 0) return false;
            string value = line.Value.Trim().ToUpperInvariant();
            if (line.Name == "BEGIN")
            {
                if ((value == "VCALENDAR") != (i == 0)) return false;
                open.Push(value);
                if (value == "VEVENT") { if (open.Count != 2) return false; dates = ids = 0; }
            }
            else if (i == 0) return false;
            else if (line.Name == "END")
            {
                if (open.Pop() != value || value == "VEVENT" && (dates > 1 || dates == 0 && !MayLeaveOutStart(method) || ids != 1)) return false;
                if (value == "VEVENT") events++;
            }
            else if (line.Name == "METHOD")
            {
                if (open.Count != 1 || !lines[i].StartsWith("METHOD:", StringComparison.OrdinalIgnoreCase) || value != method.Trim().ToUpperInvariant()) return false;
                methods++;
            }
            else if (open.Peek() == "VEVENT")
            {
                if (line.Name == "UID" && value.Length > 0) ids++;
                if (line.Name is "DTSTART" or "DTEND" && !IsDate(value)) return false;
                if (line.Name == "DTSTART") dates++;
            }
        }
        return open.Count == 0 && methods == 1 && events > 0;
    }

    // RFC 5546 3.2.3, 3.2.5 and 3.2.8. The UID says which meeting it is.
    private static bool MayLeaveOutStart(string method) => method.Trim().ToUpperInvariant() is "REPLY" or "CANCEL" or "DECLINECOUNTER";

    private static bool IsDate(string value) =>
        DateTime.TryParseExact(value, ["yyyyMMdd", "yyyyMMdd'T'HHmmss", "yyyyMMdd'T'HHmmss'Z'"], CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    [GeneratedRegex(@"^cid:[\w.@$+=-]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PlainId();
    [GeneratedRegex(@"^(?:https?|data):", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Elsewhere();

    // A letter written as a number without its end, and an end of a line or a tab written as a number. Programs read these in more than one way.
    [GeneratedRegex(@"&#(?:x[0-9a-f]+(?![0-9a-f;])|[0-9]+(?![0-9;])|x0*[9ad];|0*(?:9|10|13);)|&(?:Tab|NewLine);", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Unusual();

    /// <summary>What Outlook does with a calendar that the text uses as a picture is not known. A link that programs may read in more than one way can be one.</summary>
    internal static bool IsPerhapsPicture(MailAttachment file, string? html)
    {
        string id = file.ContentId ?? "", place = file.ContentLocation ?? "";
        if (string.IsNullOrEmpty(html) || id.Length + place.Length == 0) return false;
        // Also what stands in a comment for Outlook only, or in a style sheet.
        string decoded = WebUtility.HtmlDecode(html);
        if (id.Length > 0 && (Reverse.MimeReconstructor.ReferencesContentId(html, id) || Reverse.MimeReconstructor.ReferencesContentId(decoded, id)) ||
            place.Length > 0 && decoded.Contains(place, StringComparison.OrdinalIgnoreCase)) return true;
        if (Unusual().IsMatch(html) || html.Contains("url(", StringComparison.OrdinalIgnoreCase) && html.Contains('\\')) return true;
        return new HtmlScan(html).Links.Exists(written =>
        {
            string link = WebUtility.HtmlDecode(written).Trim();
            if (PlainId().IsMatch(written.Trim())) return link[4..].Equals(id, StringComparison.OrdinalIgnoreCase);
            if (!Elsewhere().IsMatch(link)) return true;
            return place.Length > 0 && (written.Contains("&#") || link.Any(char.IsControl) || Uri.UnescapeDataString(link).Equals(Uri.UnescapeDataString(place), StringComparison.OrdinalIgnoreCase));
        });
    }
}
