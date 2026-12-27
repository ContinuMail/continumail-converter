// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Writing;
using NodaTime;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>
/// The time zone of an item, with the clock that Outlook shows: the rule of Windows for each year when the stored rule is
/// that of Windows, and else the stored rule for all years.
/// </summary>
internal sealed class ItemZone
{
    private readonly MeetingZone _stored;
    private readonly DateTimeZone? _real;
    private readonly ConcurrentDictionary<int, MeetingZone?> _years = new();

    internal ItemZone(MeetingZone stored, TimeZoneInfo? windows, DateTimeZone? real = null) => (_stored, Windows, _real) = (stored, windows, real);

    /// <summary>The same zone with the rules that Thunderbird has for this name, also of years long ago. Null when nobody knows the name.</summary>
    internal ItemZone? Real(string iana) => Reals.GetOrAdd((iana, Windows?.Id), _ => DateTimeZoneProviders.Tzdb.GetZoneOrNull(iana) is { } real ? new(_stored with { Name = iana }, Windows, real) : null);
    /// <summary>A clock that never changes.</summary>
    internal static ItemZone Fixed(TimeSpan offset) => new(new("", (int)offset.TotalMinutes, (int)offset.TotalMinutes, null, null), null);

    internal TimeZoneInfo? Windows { get; }
    internal string Name => _stored.Name;
    internal bool IsUtc => Windows?.Id == TimeZoneInfo.Utc.Id || Windows is null && _stored is { Winter: 0, Summer: 0, Name: "UTC" };

    /// <param name="at">A moment for which the rule was stored.</param>
    internal static ItemZone? Of(MeetingZone? stored, DateTime at)
    {
        if (stored is null) return null;
        TimeZoneInfo? windows = Known.GetOrAdd(stored.Name, Find);
        // Somebody can have changed the rules since. Then the moment counts, and the clock is that of the stored rule.
        at = DateTime.SpecifyKind(at, DateTimeKind.Utc);     // the day of a task has no kind
        if (windows is not null && windows.GetUtcOffset(at) != Offset(stored, at)) windows = null;
        return Made.GetOrAdd((stored, windows is not null), _ => new(stored, windows));
    }

    // It takes long to look at the rules of all years, and most items have the same few zones.
    private static readonly ConcurrentDictionary<(MeetingZone, bool), ItemZone> Made = new();
    private static readonly ConcurrentDictionary<(string, string?), ItemZone?> Reals = new();

    private static readonly ConcurrentDictionary<string, TimeZoneInfo?> Known = new(StringComparer.OrdinalIgnoreCase);
    private static TimeZoneInfo? Find(string name) => name == "UTC" ? TimeZoneInfo.Utc : ZoneNames.Find(name);

    private static TimeSpan Offset(MeetingZone zone, DateTime utc)
    {
        if (zone.ToWinter is not { } off || zone.ToSummer is not { } on) return TimeSpan.FromMinutes(zone.Winter);
        int year = utc.AddMinutes(zone.Winter).Year;
        DateTime summer = on.In(year).AddMinutes(-zone.Winter), winter = off.In(year).AddMinutes(-zone.Summer);
        return TimeSpan.FromMinutes((summer < winter ? utc >= summer && utc < winter : utc >= summer || utc < winter) ? zone.Summer : zone.Winter);
    }

    internal TimeSpan OffsetAt(DateTime utc) => _real is not null ? _real.GetUtcOffset(Instant.FromDateTimeUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc))).ToTimeSpan() : Windows?.GetUtcOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)) ?? Offset(_stored, utc);
    internal DateTime Clock(DateTime utc) => DateTime.SpecifyKind(utc + OffsetAt(utc), DateTimeKind.Unspecified);

    /// <summary>A time that the clock skips is moved forward, and of two the first counts (RFC 5545, 3.3.5).</summary>
    internal DateTime Utc(DateTime clock)
    {
var utc = DateTime.SpecifyKind(clock, DateTimeKind.Utc);
        TimeSpan before = OffsetAt(utc.AddHours(-15)), after = OffsetAt(utc.AddHours(15));
        DateTime first = utc - before, second = utc - after;
        return OffsetAt(first) == before || OffsetAt(second) != after ? first : second;
    }

    /// <summary>
    /// The moment that Thunderbird takes for a clock time. Of two equal hours it is the second, and a time that the clock skips is an hour
    /// early (Thunderbird 162 and ESR 153). Outlook has that of <see cref="Utc"/>.
    /// </summary>
    internal DateTime Thunderbird(DateTime clock)
    {
        var utc = DateTime.SpecifyKind(clock, DateTimeKind.Utc);
        TimeSpan before = OffsetAt(utc.AddHours(-15)), after = OffsetAt(utc.AddHours(15));
        DateTime first = utc - before, second = utc - after;
        return OffsetAt(first) == before && OffsetAt(second) != after ? first : second;
    }

    /// <summary>Whether Outlook and Thunderbird mean another moment with this time.</summary>
    internal bool IsOdd(DateTime clock) => Thunderbird(clock) != Utc(clock);

    /// <summary>Whether the clock shows this time twice, as when summer ends.</summary>
    internal bool IsTwice(DateTime clock) => DateTime.SpecifyKind(clock, DateTimeKind.Utc) is var utc && new[] { OffsetAt(utc.AddHours(-15)), OffsetAt(utc.AddHours(15)) }.Distinct().Count(o => Clock(utc - o) == clock) > 1;

    /// <summary>
    /// The clock that Thunderbird shows for a moment, also for one that it stored with this zone: it takes the offset of a local time with
    /// these digits (ical.js, repaired in its pull request 1050).
    /// </summary>
    private DateTime Shown(DateTime utc) => utc + (utc - Thunderbird(utc));
    /// <summary>Whether that is the right clock.</summary>
    internal bool Shows(DateTime utc) => Shown(utc) == Clock(utc);
    /// <summary>Whether a line with this zone means this moment to everybody, and still does when Thunderbird stored it.</summary>
    internal bool Keeps(DateTime utc) => Clock(utc) is var clock && Thunderbird(clock) == utc && Utc(clock) == utc && Shows(utc);

    /// <summary>
    /// Whether a line with this zone means this moment to others, and Thunderbird shows it right in this zone and on this computer. Behind UTC
    /// that is also so in the first of two equal hours, where Thunderbird has the moment of the second.
    /// </summary>
    internal bool Says(DateTime utc) => Clock(utc) is var clock && Utc(clock) == utc && Thunderbird(clock) is var there && Shown(there) == clock && Here.Shown(there) == Here.Clock(utc);
    internal bool IsLate(DateTime utc) => Thunderbird(Clock(utc)) != utc;

    /// <summary>The zone of this computer, as Thunderbird has it. A test can set another one for itself.</summary>
    internal static ItemZone Here { get => Chosen.Value ?? OfComputer.Value; set => Chosen.Value = value; }
    private static readonly System.Threading.AsyncLocal<ItemZone?> Chosen = new();
    private static readonly Lazy<ItemZone> OfComputer = new(() => OfRow(TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out string? name) ? name : TimeZoneInfo.Local.Id) ?? new(new(TimeZoneInfo.Local.Id, 0, 0, null, null), TimeZoneInfo.Local));
    /// <summary>It has the rules of this computer.</summary>
    internal bool IsHere => Windows is not null && Here.Windows is { } here && ZoneNames.OfWindows(Windows) == ZoneNames.OfWindows(here);

    /// <summary>The zone that a time of Thunderbird names, or whose rules it has. Null for a time without one.</summary>
    internal static ItemZone? OfRow(string? said) => said is null or "" or "floating" ? null : Rows.GetOrAdd(said, name =>
    {
        if (name is "UTC" or "Z") return new(new("UTC", 0, 0, null, null), TimeZoneInfo.Utc);
        DateTimeZone? real = DateTimeZoneProviders.Tzdb.GetZoneOrNull(name);
        TimeZoneInfo? windows = TimeZoneInfo.TryConvertIanaIdToWindowsId(name, out string? id) ? ZoneNames.ForOutlook(name, id) : real is null ? TimeZoneResolver.Resolve(name).Zone : null;
        return real is null && windows is null ? null : new(new(name.Length > 100 ? "" : name, 0, 0, null, null), windows, real);
    });
    private static readonly ConcurrentDictionary<string, ItemZone?> Rows = new(StringComparer.Ordinal);

    /// <summary>The rule of one year. Null when no single rule says the clock of that year.</summary>
    internal MeetingZone? InYear(int year) => Windows is null && _real is null ? _stored : _years.GetOrAdd(year, y => _real is not null ? RealIn(y) :
        MeetingZone.Read(AppointmentWriter.Definition(OutlookTimeZone.InYearOf(Windows!, new DateTime(y, 7, 1, 0, 0, 0, DateTimeKind.Utc))).GetBytes()));

    private MeetingZone? RealIn(int year)
    {
        var first = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var parts = _real!.GetZoneIntervals(Instant.FromDateTimeUtc(first.AddHours(-14)), Instant.FromDateTimeUtc(first.AddYears(1).AddHours(14))).ToList();
        var changes = new List<(MeetingZone.Change At, int To)>();
        foreach (var (before, after) in parts.Zip(parts.Skip(1)))
        {
            if (before.WallOffset == after.WallOffset) continue;
            DateTime clock = after.Start.ToDateTimeUtc() + before.WallOffset.ToTimeSpan();
            if (clock.Year != year) continue;
            int week = clock.Day + 7 > DateTime.DaysInMonth(year, clock.Month) ? 5 : (clock.Day + 6) / 7;
            changes.Add((new(clock.Month, clock.DayOfWeek, week, clock.TimeOfDay), Minutes(after)));
        }
        if (parts.Any(p => p.WallOffset.Seconds % 60 != 0)) return null;
        if (changes.Count == 0) return new(_stored.Name, Minutes(parts[0]), Minutes(parts[0]), null, null);
        if (changes is not [var one, var two] || one.To == two.To || one.At.Month == two.At.Month) return null;
        var (summer, winter) = one.To > two.To ? (one, two) : (two, one);
        return new(_stored.Name, winter.To, summer.To, winter.At, summer.At);
        static int Minutes(NodaTime.TimeZones.ZoneInterval part) => part.WallOffset.Seconds / 60;
    }

    /// <summary>Whether the zone of this name shows the same clock at these moments.</summary>
    internal bool IsLike(string iana, IEnumerable<DateTime> moments)
    {
        if (DateTimeZoneProviders.Tzdb.GetZoneOrNull(iana) is not { } real) return false;
        foreach (var year in moments.GroupBy(m => m.Year))
        {
            if (Windows is not null && Same.GetOrAdd((iana, Windows, year.Key), k => Agrees(real, k.Windows, k.Year))) continue;
            if (year.Any(m => real.GetUtcOffset(Instant.FromDateTimeUtc(DateTime.SpecifyKind(m, DateTimeKind.Utc))).ToTimeSpan() != OffsetAt(m))) return false;
        }
        return true;
    }

    private static readonly ConcurrentDictionary<(string Iana, TimeZoneInfo Windows, int Year), bool> Same = new();
    private static bool Agrees(DateTimeZone real, TimeZoneInfo windows, int year)
    {
        if (year is < 2 or > 9998) return false;
        var start = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        return Enumerable.Range(0, 366 * 24).All(h => start.AddHours(h) is var at && real.GetUtcOffset(Instant.FromDateTimeUtc(at)).ToTimeSpan() == windows.GetUtcOffset(at));
    }

    /// <summary>
    /// Each time that the clock changes in these years, for a zone in which a year has no rule: Russia in 2014 changed once.
    /// Null when the file cannot say it, because an offset has seconds.
    /// </summary>
    internal List<(DateTime Clock, int Before, int After, bool Summer)>? Changes(int first, int last)
    {
        if (_real is null) return null;
        var parts = _real.GetZoneIntervals(Instant.FromUtc(first, 1, 1, 0, 0), Instant.FromUtc(last + 1, 1, 1, 0, 0)).ToList();
        if (parts.Exists(p => p.WallOffset.Seconds % 60 != 0)) return null;
        int Minutes(int i) => parts[i].WallOffset.Seconds / 60;
        List<(DateTime, int, int, bool)> all = [(new(first, 1, 1), Minutes(0), Minutes(0), parts[0].Savings.Seconds != 0)];
        for (int i = 1; i < parts.Count; i++)
            if (Minutes(i) != Minutes(i - 1)) all.Add((parts[i].Start.ToDateTimeUtc().AddMinutes(Minutes(i - 1)), Minutes(i - 1), Minutes(i), parts[i].Savings.Seconds != 0));
        return all;
    }

    /// <summary>Whether the rules by year, which the file gets, show the same clock at these moments.</summary>
    internal bool Follows(IEnumerable<DateTime> moments) => _real is not null || moments.All(m => InYear(Clock(m).Year) is { } rule && Offset(rule, m) == OffsetAt(m));
}

/// <summary>The time zones of one calendar file. Each name stands for one set of rules.</summary>
internal sealed class ItemZones
{
    private sealed class Used(ItemZone zone) { internal ItemZone Zone = zone; internal int First = int.MaxValue, Last = int.MinValue; }
    private readonly SortedDictionary<string, Used> _used = new(StringComparer.Ordinal);

    /// <summary>The name of a zone in the file, and its clock. Null when the file cannot have a zone with this clock.</summary>
    /// <param name="wanted">The name that Thunderbird had for it.</param>
    /// <param name="moments">All times that the item shows in this zone.</param>
    /// <param name="fixedTimes">The moments count, and not the clock: nothing repeats.</param>
    internal (string Name, ItemZone Zone)? Take(ItemZone zone, string? wanted, IReadOnlyCollection<DateTime> moments, bool fixedTimes)
    {
        if (moments.Count == 0 || moments.Any(m => m.Year is < 1602 or > 9000)) return null;
        if (zone.Windows is { } windows)
        {
            if (wanted is not null && TimeZoneInfo.TryConvertIanaIdToWindowsId(wanted, out string? known) && known == ZoneNames.OfWindows(windows) && (fixedTimes || zone.IsLike(wanted, moments)) && Add(wanted, zone.Real(wanted)) is { } same) return same;
            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(ZoneNames.OfWindows(windows), out string? usual) && zone.IsLike(usual, moments) && Add(usual, zone.Real(usual)) is { } found) return found;
        }
        // Thunderbird knows the names of Windows and has rules of its own for them, so a zone with other rules needs a name that nobody knows.
        string name = zone.Name + " (Outlook)";
        for (int i = 2; _used.TryGetValue(name, out Used? there) && !IsSame(there.Zone, zone); i++) name = $"{zone.Name} (Outlook {i})";
        return Add(name, zone);

        (string, ItemZone)? Add(string name, ItemZone? zone)
        {
            if (zone is null || !zone.Follows(moments)) return null;
            int first = moments.Min(m => zone.Clock(m).Year), last = moments.Max(m => zone.Clock(m).Year);
            // Every year in between needs a rule too.
            if (!CanSay(first - 1, last + 1)) return null;
            if (!_used.TryGetValue(name, out Used? used)) used = _used[name] = new(zone);
            else if (!CanSay(Math.Min(first, used.First) - 1, Math.Max(last, used.Last) + 1)) return null;
            (used.First, used.Last) = (Math.Min(used.First, first), Math.Max(used.Last, last));
            return (name, used.Zone);

            bool CanSay(int from, int to) => Enumerable.Range(from, to - from + 1).All(y => zone.InYear(y) is not null) || zone.Changes(from, to) is not null;
        }
    }

    private static bool IsSame(ItemZone one, ItemZone other) => one.Windows is not null ? other.Windows is not null && ZoneNames.OfWindows(one.Windows) == ZoneNames.OfWindows(other.Windows) : other.Windows is null && one.InYear(2000) == other.InYear(2000);

    /// <summary>The name when everybody knows it, and else the rules.</summary>
    internal string Said(string name) => DateTimeZoneProviders.Tzdb.GetZoneOrNull(name) is null && _used.TryGetValue(name, out Used? used) ? string.Concat(Lines(name, used).Select(l => l + "\r\n")) : name;

    internal IEnumerable<string> Lines() => _used.SelectMany(u => Lines(u.Key, u.Value));

    // One rule for all years, or one for each stretch of years.
    private static IEnumerable<string> Lines(string name, Used used)
    {
        if (Enumerable.Range(used.First - 1, used.Last - used.First + 3).Any(y => used.Zone.InYear(y) is null))
        {
            var each = new List<string> { "BEGIN:VTIMEZONE", "TZID:" + FollowUpCalendar.Text(name) };
            foreach (var (clock, before, after, summer) in used.Zone.Changes(used.First - 1, used.Last + 1)!)
                each.AddRange([summer ? "BEGIN:DAYLIGHT" : "BEGIN:STANDARD", "DTSTART:" + CalendarText.Clock(clock), "TZOFFSETFROM:" + MeetingZone.Offset(before), "TZOFFSETTO:" + MeetingZone.Offset(after), summer ? "END:DAYLIGHT" : "END:STANDARD"]);
            each.Add("END:VTIMEZONE");
            return each;
        }
        var runs = new List<(int From, MeetingZone Rule)>();
        for (int year = used.First - 1; year <= used.Last + 1; year++)
            if (used.Zone.InYear(year) is { } rule && (runs.Count == 0 || !HasRulesOf(runs[^1].Rule, rule))) runs.Add((year, rule));
        if (runs.Count == 1) return (runs[0].Rule with { Name = name }).Lines();
        var lines = new List<string> { "BEGIN:VTIMEZONE", "TZID:" + FollowUpCalendar.Text(name) };
        int earlier = AtNewYear(runs[0].Rule, runs[0].From);
        for (int i = 0; i < runs.Count; i++)
        {
            var (from, rule) = runs[i];
            int last = i + 1 < runs.Count ? runs[i + 1].From - 1 : int.MaxValue, begins = AtNewYear(rule, from);
            if (i == 0 || begins != earlier) Part("STANDARD", new DateTime(from, 1, 1), earlier, begins, null, null);
            earlier = begins;
            if (rule.ToWinter is not { } winter || rule.ToSummer is not { } summer) continue;
            Part("DAYLIGHT", summer.In(from), rule.Winter, rule.Summer, summer, last);
            Part("STANDARD", winter.In(from), rule.Summer, rule.Winter, winter, last);
            earlier = last == int.MaxValue ? earlier : AtNewYear(rule, last + 1);
        }
        lines.Add("END:VTIMEZONE");
        return lines;

        void Part(string kind, DateTime start, int off, int on, MeetingZone.Change? change, int? last)
        {
            lines.AddRange(["BEGIN:" + kind, "DTSTART:" + start.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture), "TZOFFSETFROM:" + MeetingZone.Offset(off), "TZOFFSETTO:" + MeetingZone.Offset(on)]);
            if (change is not null) lines.Add(change.Rule + (last == int.MaxValue ? "" : ";UNTIL=" + change.In(last!.Value).AddMinutes(-off).ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)));
            lines.Add("END:" + kind);
        }
    }

    private static bool HasRulesOf(MeetingZone one, MeetingZone other) => one with { Name = "" } == other with { Name = "" };
    private static int AtNewYear(MeetingZone rule, int year) => rule.ToWinter is { } winter && rule.ToSummer is { } summer && summer.In(year) > winter.In(year) ? rule.Summer : rule.Winter;
}
