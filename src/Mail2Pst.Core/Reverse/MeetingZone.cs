// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Mail2Pst.Core.Reverse;

/// <summary>A time zone of Outlook (MS-OXOCAL 2.2.1.41 to 43): its name, two offsets from UTC in minutes, and when the clocks change.</summary>
internal sealed record MeetingZone(string Name, int Winter, int Summer, MeetingZone.Change? ToWinter, MeetingZone.Change? ToSummer)
{
    /// <summary>The nth weekday of a month, the fifth being the last one, at a time of the clock before the change.</summary>
    internal sealed record Change(int Month, DayOfWeek Day, int Week, TimeSpan Time)
    {
        internal DateTime In(int year)
        {
            var first = new DateTime(year, Month, 1);
            int day = 1 + ((int)Day - (int)first.DayOfWeek + 7) % 7 + 7 * (Week - 1);
            while (day > DateTime.DaysInMonth(year, Month)) day -= 7;
            return first.AddDays(day - 1) + Time;
        }

        internal string Rule => $"RRULE:FREQ=YEARLY;BYDAY={(Week == 5 ? -1 : Week)}{Day.ToString()[..2].ToUpperInvariant()};BYMONTH={Month}";
    }

    /// <summary>Null when it is damaged, or when it says something that the calendar text would say in another way.</summary>
    internal static MeetingZone? Read(byte[]? data)
    {
        if (data is null || data.Length < 10) return null;
        int length = BitConverter.ToUInt16(data, 6), at = 8 + 2 * length;
        if (data.Length < at + 2) return null;
        string name = Encoding.Unicode.GetString(data, 8, 2 * length);
        int count = BitConverter.ToUInt16(data, at);
        at += 2;
        if (count == 0 || data.Length < at + 66 * count || string.IsNullOrWhiteSpace(name) || name.Any(c => char.IsControl(c) || c == '"')) return null;
        // One rule is marked as the one that the meeting was made with.
        int[] rules = Enumerable.Range(0, count).Select(i => at + 66 * i).ToArray();
        int[] marked = rules.Where(r => (BitConverter.ToUInt16(data, r + 4) & 2) != 0).ToArray();
        int? rule = marked.Length == 1 ? marked[0] : count == 1 ? rules[0] : null;
        return rule is { } start ? Of(name, data, start + 22, start + 34, start + 50) : null;
    }

    /// <summary>The old form of a zone, which has no name (MS-OXOCAL 2.2.1.39).</summary>
    internal static MeetingZone? ReadOld(byte[]? data, string name) => data is { Length: 48 } ? Of(name, data, 0, 14, 32) : null;

    private static MeetingZone? Of(string name, byte[] data, int numbers, int winterFrom, int summerFrom)
    {
        int bias = BitConverter.ToInt32(data, numbers), winter = -bias - BitConverter.ToInt32(data, numbers + 4), summer = -bias - BitConverter.ToInt32(data, numbers + 8);
        if (Math.Abs((long)winter) >= 24 * 60 || Math.Abs((long)summer) >= 24 * 60) return null;
        bool none = Part(winterFrom, 1) == 0 && Part(summerFrom, 1) == 0;
        if (none) return new(name, winter, winter, null, null);
        return At(winterFrom) is { } off && At(summerFrom) is { } on && off.Month != on.Month ? new(name, winter, summer, off, on) : null;

        int Part(int from, int index) => BitConverter.ToUInt16(data, from + 2 * index);
        // One with a year happens once.
        Change? At(int from) => Part(from, 0) == 0 && Part(from, 1) is >= 1 and <= 12 && Part(from, 2) <= 6 && Part(from, 3) is >= 1 and <= 5 && Part(from, 4) < 24 && Part(from, 5) < 60 && Part(from, 6) < 60 && Part(from, 7) == 0
            ? new(Part(from, 1), (DayOfWeek)Part(from, 2), Part(from, 3), new TimeSpan(Part(from, 4), Part(from, 5), Part(from, 6))) : null;
    }

    /// <summary>A zone as another program writes it, and the clock time from which on it is right. Null when Outlook cannot have the same one.</summary>
    internal static (MeetingZone Zone, DateTime Since)? FromText(IReadOnlyList<string> lines)
    {
        string? name = null, kind = null;
        var parts = new Dictionary<string, Dictionary<string, string>>();
        foreach (string line in lines.Skip(1).SkipLast(1))
        {
            int colon = line.IndexOf(':');
            if (colon < 1) return null;
            string head = line[..colon], value = line[(colon + 1)..];
            if (head == "BEGIN") { if (kind is not null || value is not ("STANDARD" or "DAYLIGHT") || !parts.TryAdd(value, [])) return null; kind = value; }
            else if (head == "END") { if (value != kind) return null; kind = null; }
            else if (kind is null) { if (head == "TZID" && name is null) name = value; else if (head is not ("X-LIC-LOCATION" or "LAST-MODIFIED" or "TZURL")) return null; }
            else if (head.Split(';')[0] is not ("TZNAME" or "COMMENT") && (head is not ("DTSTART" or "TZOFFSETFROM" or "TZOFFSETTO" or "RRULE") || !parts[kind].TryAdd(head, value))) return null;
        }
        if (name is null || kind is not null || name.Contains('\\') || !parts.TryGetValue("STANDARD", out var winter) || Minutes(winter, "TZOFFSETTO") is not { } off || Minutes(winter, "TZOFFSETFROM") is not { } before || Start(winter) is not { } since) return null;
        MeetingZone zone;
        if (!parts.TryGetValue("DAYLIGHT", out var summer))
        {
            if (winter.ContainsKey("RRULE")) return null;
            zone = new(name, off, off, null, null);
        }
        else
        {
            if (Minutes(summer, "TZOFFSETTO") != before || Minutes(summer, "TZOFFSETFROM") != off || Start(summer) is not { } other || At(winter, since) is not { } toWinter || At(summer, other) is not { } toSummer) return null;
            zone = new(name, off, before, toWinter, toSummer);
            if (other > since) since = other;
        }
        return Read(zone.Data()) == zone ? (zone, since) : null;

        static DateTime? Start(Dictionary<string, string> part) => DateTime.TryParseExact(part.GetValueOrDefault("DTSTART"), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime time) ? time : null;
        static int? Minutes(Dictionary<string, string> part, string name) => part.GetValueOrDefault(name) is [var sign and ('+' or '-'), .. { Length: 4 } digits] && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int number) && number % 100 < 60
            ? (sign == '-' ? -1 : 1) * (number / 100 * 60 + number % 100) : null;
        static Change? At(Dictionary<string, string> part, DateTime start)
        {
            List<string> rule = (part.GetValueOrDefault("RRULE") ?? "").Split(';').ToList();
            if (!rule.Remove("FREQ=YEARLY")) return null;
            rule.Remove("INTERVAL=1");
            if (rule.Count != 2 || rule.Find(r => r.StartsWith("BYMONTH=", StringComparison.Ordinal))?[8..] is not { } months || !int.TryParse(months, NumberStyles.None, CultureInfo.InvariantCulture, out int month) || month is < 1 or > 12 ||
                rule.Find(r => r.StartsWith("BYDAY=", StringComparison.Ordinal))?[6..].TrimStart('+') is not { Length: 3 or 4 } day || Array.IndexOf(["SU", "MO", "TU", "WE", "TH", "FR", "SA"], day[^2..]) is not (>= 0 and var which) ||
                day[..^2] switch { "1" => 1, "2" => 2, "3" => 3, "4" => 4, "-1" => 5, _ => 0 } is not (> 0 and var week)) return null;
            return new(month, (DayOfWeek)which, week, start.TimeOfDay);
        }
    }

    /// <summary>As Outlook 16 stores the zone of another program.</summary>
    /// <param name="series">Outlook also marks the zone of a series as the one that its dates are in.</param>
    internal byte[] Data(bool series = false)
    {
        var rule = new PSTFileFormat.TimeZoneRuleStructure { TZRuleFlags = PSTFileFormat.TimeZoneRuleFlags.EffectiveTimeZoneRule | (series ? (PSTFileFormat.TimeZoneRuleFlags)1 : 0), wYear = 1601, lBias = -Winter, lDaylightBias = Winter - Summer };
        Put(ToWinter, rule.stStandardDate);
        Put(ToSummer, rule.stDaylightDate);
        byte[] data = new PSTFileFormat.TimeZoneDefinitionStructure { KeyName = Name, TZRules = [rule] }.GetBytes();
        data[^58] = data[^54] = 1;     // 1 January, after the year: Outlook has a whole date where the documentation has filling
        return data;

        static void Put(Change? change, Utilities.SystemTime at)
        {
            if (change is null) return;
            (at.wMonth, at.wDayOfWeek, at.wDay, at.wHour, at.wMinute, at.wSecond) = ((ushort)change.Month, (ushort)change.Day, (ushort)change.Week, (ushort)change.Time.Hours, (ushort)change.Time.Minutes, (ushort)change.Time.Seconds);
        }
    }

    /// <summary>The old form, which Outlook also writes for a series.</summary>
    internal byte[] OldData()
    {
        byte[] data = new byte[48];
        BitConverter.TryWriteBytes(data, -Winter); BitConverter.TryWriteBytes(data.AsSpan(8), Winter - Summer);
        Put(ToWinter, 14); Put(ToSummer, 32);
        return data;

        void Put(Change? change, int at)
        {
            if (change is null) return;
            foreach (int number in new[] { 0, change.Month, (int)change.Day, change.Week, change.Time.Hours, change.Time.Minutes, change.Time.Seconds }) { BitConverter.TryWriteBytes(data.AsSpan(at), (ushort)number); at += 2; }
        }
    }

    /// <summary>The same zone for calculations in .NET. Null when that cannot have it.</summary>
    internal TimeZoneInfo? ToTimeZoneInfo()
    {
        try
        {
            TimeSpan off = TimeSpan.FromMinutes(Winter);
            if (ToWinter is null || ToSummer is null || Winter == Summer) return TimeZoneInfo.CreateCustomTimeZone(Name, off, Name, Name);
            return TimeZoneInfo.CreateCustomTimeZone(Name, off, Name, Name, Name, [TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromMinutes(Summer - Winter), At(ToSummer), At(ToWinter))]);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidTimeZoneException) { return null; }

        static TimeZoneInfo.TransitionTime At(Change c) => TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1) + c.Time, c.Month, c.Week, c.Day);
    }

    private int OffsetAt(DateTime utc)
    {
        if (ToWinter is null || ToSummer is null) return Winter;
        int year = utc.AddMinutes(Winter).Year;
        DateTime on = ToSummer.In(year).AddMinutes(-Winter), off = ToWinter.In(year).AddMinutes(-Summer);
        return (on < off ? utc >= on && utc < off : utc >= on || utc < off) ? Summer : Winter;
    }

    /// <summary>The time on the clock. Null when the clock shows it twice and this is the second time (RFC 5545 3.3.5 means the first).</summary>
    internal DateTime? Local(DateTime utc)
    {
        if (utc.Year is < 1602 or > 9998) return null;
        DateTime local = utc.AddMinutes(OffsetAt(utc));
        return new[] { Winter, Summer }.Select(o => (At: local.AddMinutes(-o), Offset: o)).Where(c => OffsetAt(c.At) == c.Offset).Min(c => c.At) == utc ? local : null;
    }

    /// <summary>The other way round. Null when the clock never shows this time.</summary>
    internal DateTime? Utc(string text)
    {
        if (!DateTime.TryParseExact(text, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime local) || local.Year is < 1602 or > 9998) return null;
        foreach (int offset in new[] { Winter, Summer })
            if (DateTime.SpecifyKind(local.AddMinutes(-offset), DateTimeKind.Utc) is var utc && Local(utc) == local) return utc;
        return null;
    }

    internal IEnumerable<string> Lines()
    {
        yield return "BEGIN:VTIMEZONE";
        yield return "TZID:" + FollowUpCalendar.Text(Name);
        foreach (var (kind, change, from, to) in new[] { ("STANDARD", ToWinter, Summer, Winter), ("DAYLIGHT", ToSummer, Winter, Summer) })
        {
            if (change is null && kind == "DAYLIGHT") continue;
            yield return "BEGIN:" + kind;
            yield return "DTSTART:16010101T" + (change?.Time ?? TimeSpan.Zero).ToString("hhmmss", CultureInfo.InvariantCulture);   // as Outlook writes it
            yield return "TZOFFSETFROM:" + Offset(from);
            yield return "TZOFFSETTO:" + Offset(to);
            if (change is not null) yield return change.Rule;
            yield return "END:" + kind;
        }
        yield return "END:VTIMEZONE";
    }

    internal static string Offset(int minutes) => $"{(minutes < 0 ? '-' : '+')}{Math.Abs(minutes) / 60:00}{Math.Abs(minutes) % 60:00}";
}
