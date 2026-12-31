// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;
using MimeKit.Utils;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>
/// Reads the date of a header field (RFC 5322 3.3 and 4.3, and forms of other programs that have one meaning only).
/// MimeKit makes midnight of a time that it cannot read, and UTC of a zone that it does not know, and says neither.
/// </summary>
internal static class MailDate
{
    /// <param name="ZoneCertain">False when the field has no zone, or one without a certain meaning.</param>
    internal readonly record struct Reading(DateTimeOffset Time, bool ZoneCertain);

    // Hours and minutes with colons, or with dots as some programs write them. Second 60 is a leap second.
    private static readonly Regex Clock = new(
        @"(?<![\d:.+\-])(?<h>\d{1,2})(?:\s*:\s*(?<m>\d{1,2})(?:\s*:\s*(?<s>\d{1,2})(?:[.,](?<f>\d{1,7})\d*)?)?|\.(?<m>\d{2})(?:\.(?<s>\d{2}))?)(?![\d:.])(?:\s*(?<half>[ap])\.?m\b\.?)?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // In English, and in other languages where the word has one meaning.
    private const string Month = @"(?<mon>jan(?:v(?:ier)?|uary?)?|feb(?:ruary?)?|mar(?:ch|ts|s)?|apr(?:il)?|ma[yji]|jun[ei]?|jul[yi]?|aug(?:ust)?|sep(?:t(?:ember)?)?|o[ck]t(?:ober)?|nov(?:ember)?|de[cz](?:ember)?)(?!\p{L})\.?";
    private const string Between = @"[\s\-/.,]*";
    private const string Offset = @"(?:(?:GMT|UTC|UT)\s*)?[+\-]\d{1,2}:?(?:\d{2})?|\p{L}+";

    // "@" is where the time was. A word in front is the day of the week, in any language.
    private static readonly Regex Day = new(
        @"^[\s,]*(?:\p{L}+\.?[\s,]+)*?(?:" +
        @"(?<d>\d{1,2})(?:st|nd|rd|th)?" + Between + Month + Between + @"(?<y>\d{2,4})[\s,]*(?:at|-)?\s*@" +
        "|" + Month + @"\s*(?<d>\d{1,2})(?:st|nd|rd|th)?[\s,]+(?<y>\d{4})[\s,]*(?:at|-)?\s*@" +
        "|" + Month + @"\s*(?<d>\d{1,2})\s*@\s*(?<zone>" + Offset + @")?\s*(?<y>\d{4})(?!\d)" +
        @"|(?<y>\d{4})(?<between>[-/.])(?<mo>\d{1,2})\k<between>(?<d>\d{1,2})\s*T?\s*@" +
        @"|@\s*(?:\p{L}+\.?[\s,]+)?(?<d>\d{1,2})" + Between + Month + Between + @"(?<y>\d{4})(?!\d)" +
        @")(?<rest>.*)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);

    /// <summary>Null when the day or the time cannot be read with certainty.</summary>
    internal static Reading? Read(string? field)
    {
        // Nobody writes a longer one, and a stranger could make it slow.
        if (string.IsNullOrWhiteSpace(field) || field.Length > 1000) return null;
        string text = WithoutComments(field).Replace('"', ' ').Replace('@', ' ');
        if (Clock.Matches(text) is not [var clock] || Day.Match(text.Remove(clock.Index, clock.Length).Insert(clock.Index, " @ ")) is not { Success: true } day ||
            !AreNumbers(clock, "h", "m", "s", "f") || !AreNumbers(day, "d", "mo", "y")) return null;

        int Number(Match match, string group) => match.Groups[group].Success ? int.Parse(match.Groups[group].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture) : 0;
        int hour = Number(clock, "h"), minute = Number(clock, "m"), second = Number(clock, "s"), year = Number(day, "y");
        if (clock.Groups["half"].Success)
        {
            bool afternoon = clock.Groups["half"].Value is "p" or "P";
            if (hour > 12 && !afternoon) return null;
            if (hour <= 12) hour = hour % 12 + (afternoon ? 12 : 0);
        }
        if (hour > 23 || minute > 59 || second > 60) return null;
        // RFC 5322 4.3
        if (day.Groups["y"].Length == 2) year += year < 50 ? 2000 : 1900;
        else if (day.Groups["y"].Length == 3) year += 1900;
        int month = day.Groups["mon"].Success ? "janfebmaraprmayjunjulaugsepoctnovdec".IndexOf(day.Groups["mon"].Value[..3].ToLowerInvariant() switch { "maj" or "mai" => "may", "okt" => "oct", "dez" => "dec", var name => name }, StringComparison.Ordinal) / 3 + 1 : Number(day, "mo");
        int date = Number(day, "d");
        if (year < 1 || month is < 1 or > 12 || date < 1 || date > DateTime.DaysInMonth(year, month)) return null;

        if (Zone(day.Groups["zone"].Success ? day.Groups["zone"].Value : day.Groups["rest"].Value) is not var (offset, certain)) return null;
        long ticks = clock.Groups["f"].Success ? long.Parse(clock.Groups["f"].Value.PadRight(7, '0'), CultureInfo.InvariantCulture) : 0;
        try
        {
            // The leap second is the moment before the next minute begins, and no calendar of a computer has it.
            return new(new DateTimeOffset(new DateTime(year, month, date, hour, minute, 0).AddSeconds(second).AddTicks(ticks), offset), certain);
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    // \d takes the digits of every script. The patterns keep it, or they would read "1" and a digit of Arabic as the first of the month.
    private static bool AreNumbers(Match match, params ReadOnlySpan<string> groups)
    {
        foreach (string group in groups) if (match.Groups[group].ValueSpan.ContainsAnyExceptInRange('0', '9')) return false;
        return true;
    }

    private static readonly Regex Numbers = new(@"^(?<name>\p{L}+)?\s*(?<sign>[+\-])(?<h>\d{1,2}?)(?::?(?<m>\d{2}))?(?!\d)", RegexOptions.CultureInvariant);

    // RFC 5322 4.3 gives the names in the first two lines a meaning. The others have only one in the whole world.
    private static readonly Dictionary<string, int> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["UT"] = 0, ["GMT"] = 0, ["UTC"] = 0, ["Z"] = 0,
        ["EDT"] = -4, ["EST"] = -5, ["CDT"] = -5, ["CST"] = -6, ["MDT"] = -6, ["MST"] = -7, ["PDT"] = -7, ["PST"] = -8,
        ["WET"] = 0, ["WEST"] = 1, ["CET"] = 1, ["CEST"] = 2, ["MET"] = 1, ["MEST"] = 2, ["MEZ"] = 1, ["MESZ"] = 2, ["EET"] = 2, ["EEST"] = 3,
        ["JST"] = 9, ["KST"] = 9, ["AEST"] = 10, ["AEDT"] = 11, ["NZST"] = 12, ["NZDT"] = 13, ["AKST"] = -9, ["AKDT"] = -8,
    };
    // Thunderbird takes these as British, Atlantic and Newfoundland time. Each is also the time of another place.
    private static readonly Dictionary<string, double> Others = new(StringComparer.OrdinalIgnoreCase) { ["BST"] = 1, ["AST"] = -4, ["NST"] = -3.5 };

    /// <summary>Null when it is a number in the digits of another script.</summary>
    private static (TimeSpan Offset, bool Certain)? Zone(string text)
    {
        text = text.Trim(' ', '\t', '\r', '\n', ',', ';');
        if (Numbers.Match(text) is { Success: true } number)
        {
            if (!AreNumbers(number, "h", "m")) return null;
            int hours = int.Parse(number.Groups["h"].ValueSpan, CultureInfo.InvariantCulture), minutes = number.Groups["m"].Success ? int.Parse(number.Groups["m"].ValueSpan, CultureInfo.InvariantCulture) : 0;
            var offset = new TimeSpan(hours, minutes, 0);
            if (minutes > 59 || offset > TimeSpan.FromHours(14)) return (TimeSpan.Zero, false);
            if (number.Groups["sign"].Value == "-") offset = -offset;
            // "+0100", "+01:00" and "+01" say the same everywhere, also after GMT. Other names have an offset of their own.
            bool named = number.Groups["name"].Success, known = Names.TryGetValue(number.Groups["name"].Value, out int own);
            return (offset, number.Groups["h"].Length == 2 && (!named || known && (own == 0 || offset == TimeSpan.FromHours(own))));
        }
        string name = Regex.Match(text, @"^\p{L}+(?![^\s,;])").Value;
        // More words, such as "Romance Standard Time", are a name that the table does not have.
        if (name.Length == text.Length && Names.TryGetValue(name, out int certain)) return (TimeSpan.FromHours(certain), true);
        return (TimeSpan.FromHours(Others.GetValueOrDefault(name)), false);
    }

    private static readonly Regex Dated = new(@"\d{1,2}[\s-]+" + Month + @"[\s-]+\d{2,4}[\s,]+\d{1,2}:\d{2}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The date after the last semicolon of a Received field. Null without one. A field that has a date in another
    /// place is given as a whole, which nobody can read as a date, so that it is not passed over without a word.</summary>
    internal static string? OfHop(string field)
    {
        string text = WithoutComments(field, out bool whole);
        // The other computer chooses its name, and a bracket in it must not hide the date.
        if (!whole) text = field;
        text = text.TrimEnd(' ', '\t', '\r', '\n', ';');
        int at = text.LastIndexOf(';');
        return at >= 0 ? text[(at + 1)..] : Dated.IsMatch(text) ? text : null;
    }

    private static string WithoutComments(string field) => WithoutComments(field, out _);

    // Comments can be nested, and hold semicolons and other times.
    private static string WithoutComments(string field, out bool whole)
    {
        whole = true;
        if (!field.Contains('(') && !field.Contains('"')) return field;
        bool quoted = false;
        var text = new StringBuilder();
        int depth = 0;
        for (int i = 0; i < field.Length; i++)
        {
            char c = field[i];
            if (c == '\\' && (depth > 0 || quoted)) { if (quoted) text.Append(c).Append(i + 1 < field.Length ? field[i + 1] : ' '); i++; }
            else if (c == '"' && depth == 0) { quoted = !quoted; text.Append(c); }
            else if (quoted) text.Append(c);
            else if (c == '(') { if (depth++ == 0) text.Append(' '); }
            else if (c == ')' && depth > 0) depth--;
            else if (depth == 0) text.Append(c);
        }
        whole = depth == 0 && !quoted;
        return text.ToString();
    }

    /// <summary>Whether a stored field says this time. A PST of an earlier version has the time as MimeKit reads it,
    /// and then the field is still the one of the mail.</summary>
    internal static bool Says(string? field, DateTimeOffset time) =>
        field is not null && (Read(field)?.Time.ToUnixTimeSeconds() == time.ToUnixTimeSeconds() || Earlier(field)?.ToUnixTimeSeconds() == time.ToUnixTimeSeconds());

    /// <summary>As the versions before 0.4.0 read it.</summary>
    internal static DateTimeOffset? Earlier(string field) => DateUtils.TryParse(field, out DateTimeOffset date) && date != DateTimeOffset.MinValue ? date : null;

    /// <summary>The first field of this name.</summary>
    internal static Reading? Of(MimeMessage mime, string field) => Read(mime.Headers[field]);
}
