// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Writing;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>
/// Thunderbird stores a time as its moment and the name of its zone, and looks up the offset with the digits of UTC as if they were a local
/// time (ical.js, until its pull request 1050). So after a restart a time near a change of the clock is an hour wrong. Such a time is written
/// in a form that is right all the same: in UTC, or as the clock of this computer without a zone. The exact line is in a hidden one, and the
/// import puts it back.
/// </summary>
internal static partial class SafeTimes
{
    internal const string Key = "X-CONTINUMAIL-TIME";
    internal const string Without = "calendar-time-without-zone", Wrong = "calendar-hour-wrong", Later = "calendar-hour-later";
    private const int Most = 400;

    // ------------------------------------------------------------------ the way out

    internal static void Apply(ExportedItem item, ItemZones zones)
    {
        if (item.Rules.Count > 0) Series(item, zones); else One(item, item, zones);
        if (item.Date is not null) Named(item, item, zones);
        foreach (ExportedItem date in item.Dates) { Named(item, date, zones); One(date, item, zones); }
    }

    /// <summary>The form that is right for one time.</summary>
    private static ItemClock Form(ItemClock clock, DateTime? time, bool late = false) => time is not { } at || clock.Kind is ItemClock.Form.Day or ItemClock.Form.Floating ? clock
        : clock.Zone is { } zone && zone.Says(at) && !zone.IsLate(at) ? clock : ItemZone.Here.Shows(at) ? ItemClock.InUtc : late && clock.Zone?.Says(at) == true ? clock : Loose;
    /// <summary>Thunderbird has another moment with this line.</summary>
    private static bool IsLate(ItemClock clock, DateTime? time) => clock is { Kind: ItemClock.Form.Zoned, Zone: { } zone } && time is { } at && zone.IsLate(at);
    private static ItemClock Loose => new(ItemClock.Form.Floating, ItemZone.Here, null);

    private static void One(ExportedItem e, ExportedItem item, ItemZones zones)
    {
        DateTime? start = e.StartSaid ?? e.Start, end = e.EndSaid ?? e.End;
        ItemClock from = Form(e.Clock, start, true), until = Form(e.EndClock, end, true);
        if (from == e.Clock && until == e.EndClock)
        {
            // Right as it is. The hidden line has the moment, and a reminder must not count from another one.
            if (IsLate(from, start) || IsLate(until, end)) Reminders(e, from, until, start, end);
            if (IsLate(from, start)) Mark(e, Said('S', There(from, start!.Value), start.Value, from, zones));
            if (IsLate(until, end)) Mark(e, Said('E', There(until, end!.Value), end.Value, until, zones));
            return;
        }
        // Thunderbird counts the length between the two, so a late one needs another late one or its own zone.
        (from, until) = (Form(e.Clock, start), Form(e.EndClock, end));
        bool both = e.Clock.Kind != ItemClock.Form.Floating && e.EndClock.Kind != ItemClock.Form.Floating;
        if (both && (from.Kind == ItemClock.Form.Floating || until.Kind == ItemClock.Form.Floating))
        {
            // Thunderbird counts the length between the two, so both need the same form.
            from = until = Loose;
            // Within the hour that comes twice the clock can go back.
            if (end >= start && ItemZone.Here.Clock(end.Value) < ItemZone.Here.Clock(start.Value)) { from = until = ItemClock.InUtc; Once(item, Wrong); }
        }
        Once(item, Without);
        Reminders(e, from, until, start, end);
        if (start is { } s && from != e.Clock) { Mark(e, Said('S', from.At(s), s, e.Clock, zones)); e.StartText = null; }
        if (end is { } t && until != e.EndClock) { Mark(e, Said('E', until.At(t), t, e.EndClock, zones)); e.EndText = null; }
        (e.Clock, e.EndClock) = (from, until);

        static string There(ItemClock clock, DateTime at) => CalendarText.Utc(clock.Zone!.Thunderbird(clock.Zone.Clock(at)));
    }

    /// <summary>A reminder that would move with the form of the time gets its own moment.</summary>
    private static void Reminders(ExportedItem e, ItemClock from, ItemClock until, DateTime? start, DateTime? end)
    {
        for (int i = e.Lines.FindIndex(l => l.Text == "BEGIN:VALARM"); i >= 0; i = e.Lines.FindIndex(i + 1, l => l.Text == "BEGIN:VALARM"))
        {
            int last = e.Lines.FindIndex(i, l => l.Text == "END:VALARM"), trigger = e.Lines.FindIndex(i, l => l.Text.StartsWith("TRIGGER", StringComparison.OrdinalIgnoreCase));
            if (trigger < 0 || trigger > last || ICalTextParser.ParseAlarm(string.Join("\r\n", e.Lines.Skip(i).Take(last - i + 1).Select(l => l.Text))).Value is not { AbsoluteTimeUtc: null, RelativeOffset: { } offset } alarm) continue;
            bool ofEnd = alarm.Related == "END";
            if ((ofEnd ? end : start) is not { } at) continue;
            DateTime fire = AppointmentItemReader.Back(ofEnd ? e.EndClock : e.Clock, at, offset);
            if ((ofEnd ? until : from) is var form && form.Kind != ItemClock.Form.Floating && !IsLate(form, at) && fire == at + offset) continue;
            Mark(e, $"A={CalendarText.Utc(fire)}/{Uri.EscapeDataString(e.Lines[trigger].Text)}");
            e.Lines[trigger] = "TRIGGER;VALUE=DATE-TIME:" + CalendarText.Utc(fire);
        }
    }

    /// <summary>All dates of a series follow its first time, so that must not move. The dates themselves are not stored.</summary>
    private static void Series(ExportedItem e, ItemZones zones)
    {
        if (e.Clock is not { Kind: ItemClock.Form.Zoned, Zone: { } zone } || (e.StartSaid ?? e.Start ?? e.EndSaid ?? e.End) is not { } first) return;
        string[] rules = [.. e.Rules];
        string name = e.Clock.Name!;
        int counted = e.Same || e.Start is null ? -1 : Counted(e, zone, first);
        // With this the import knows whether the rule is still that of the same start.
        if (counted >= 0 && zone.Keeps(first)) Mark(e, Said('S', ":" + CalendarText.Utc(first), first, e.Clock, zones));
        if (!zone.Keeps(first))
        {
            if (zone.IsHere) WithoutZone(e, zone, zones);
            else if (!FromLater(e, zone, zones)) Once(e, Later);
            Once(e, Without);
        }
        for (int i = 0; i < rules.Length; i++) if (e.Rules[i] != rules[i] && !(e.Clock.Kind == ItemClock.Form.Floating && rules[i] == Tied(e.Rules[i], name, zone))) Mark(e, $"R={Uri.EscapeDataString(e.Rules[i])}/{Uri.EscapeDataString(rules[i])}");
        // The end only says how long the dates are.
        if (e.EndClock is { Kind: ItemClock.Form.Zoned, Zone: { } its } && e.Start is not null && (e.EndSaid ?? e.End) is { } end && !its.Keeps(end))
        {
            Mark(e, Said('E', ":" + CalendarText.Utc(end), end, e.EndClock, zones));
            (e.EndClock, e.EndText) = (ItemClock.InUtc, null);
        }
    }

    /// <summary>
    /// A number of dates over the hour that never is: Outlook and Thunderbird count that date, and RFC 5545 (3.3.10) does not. The last date is
    /// the same for all. Gives the place of the rule, or -1.
    /// </summary>
    private static int Counted(ExportedItem e, ItemZone zone, DateTime start)
    {
        int at = e.Rules.FindIndex(r => r.StartsWith("RRULE", StringComparison.OrdinalIgnoreCase));
        if (at < 0 || zone.Windows is not { } windows || RecurrenceRule.Parse(e.Rules[at][(e.Rules[at].IndexOf(':') + 1)..]) is not { Count: > 0 } rule) return -1;
        DateTime first = zone.Clock(start);
        List<DateTime> dates = rule.Dates(first, new(Math.Min(first.Year + 500, 9998), 1, 1), windows, false).ToList();
        if (dates.Count != rule.Count || !dates.Exists(d => zone.IsOdd(d) && !zone.IsTwice(d))) return -1;
        DateTime last = new[] { zone.Thunderbird(dates[^1]), zone.Utc(dates[^1]) }.Max();
        e.Rules[at] = Ends().Replace(e.Rules[at], "UNTIL=" + CalendarText.Utc(last));
        return at;
    }

    private static void WithoutZone(ExportedItem e, ItemZone zone, ItemZones zones)
    {
        DateTime? start = e.StartSaid ?? e.Start, end = e.EndSaid ?? e.End;
        if (start is { } s) { e.StartText = ":" + CalendarText.Clock(zone.Clock(s)); Mark(e, Said('S', e.StartText, s, e.Clock, zones)); }
        if (end is { } t) { e.EndText = ":" + CalendarText.Clock(start is { } from ? zone.Clock(from) + (t - from) : zone.Clock(t)); Mark(e, Said('E', e.EndText, t, e.EndClock, zones)); }
        for (int i = 0; i < e.Rules.Count; i++) e.Rules[i] = Loosened(e.Rules[i], zone);
        for (int i = 0; i < e.Lines.Count; i++)
            if (PutOff().Match(e.Lines[i].Text) is { Success: true } put && long.Parse(put.Groups[1].Value, CultureInfo.InvariantCulture) is var micros)
                e.Lines[i] = $"{CalendarExtras.Snooze}-{Micros(zone.Clock(At(micros)))}:{put.Groups[2].Value}";
        e.Clock = e.EndClock = new(ItemClock.Form.Floating, zone, null);
    }

    /// <summary>The series begins at the next date whose time stays right, and each one before it is a changed date.</summary>
    private static bool FromLater(ExportedItem e, ItemZone zone, ItemZones zones)
    {
        int at = e.Rules.FindIndex(r => r.StartsWith("RRULE", StringComparison.OrdinalIgnoreCase));
        if (at < 0 || e.Rules.FindIndex(at + 1, r => r.StartsWith("RRULE", StringComparison.OrdinalIgnoreCase)) >= 0 || (e.StartSaid ?? e.Start) is not { } start || zone.Windows is not { } windows) return false;
        string was = e.Rules[at];
        DateTime first = zone.Clock(start);
        if (RecurrenceRule.Parse(was[(was.IndexOf(':') + 1)..]) is not { } rule) return false;
        List<DateTime> dates = rule.Dates(first, first.AddYears(100), windows, false).Take(Most).ToList();
        int next = dates.FindIndex(d => zone.Keeps(zone.Utc(d)));
        if (next < 1 || dates[0] != first) return false;
        DateTime? end = e.EndSaid ?? e.End;
        string gone = string.Join('\n', e.Rules.Where(r => r.StartsWith("EXDATE", StringComparison.OrdinalIgnoreCase)));
        List<CalendarLine> lines = e.Lines.Where(l => !l.Text.StartsWith(CalendarExtras.Snooze, StringComparison.Ordinal) && !l.Text.StartsWith(Key, StringComparison.Ordinal)).ToList();
        foreach (DateTime day in dates.Take(next))
        {
            string name = e.Clock.AtDate(zone, day);
            if (gone.Contains(CalendarText.Clock(day), StringComparison.Ordinal) || gone.Contains(CalendarText.Utc(zone.Thunderbird(day)), StringComparison.Ordinal) || e.Dates.Exists(d => d.Date == name)) continue;
            var own = new ExportedItem { IsTask = e.IsTask, Mark = e.Mark, Same = e.Same, Date = name, Start = day == first ? start : zone.Utc(day), Clock = e.Clock, EndClock = e.EndClock };
            own.End = end is not { } until ? null : day == first ? until : own.Start + (until - start);
            own.Lines.AddRange(lines);
            if (e.Same) Mark(own, "N=");     // only the file needs it
            e.Dates.Add(own);
        }
        DateTime begins = zone.Utc(dates[next]);
        Mark(e, Said('S', ":" + CalendarText.Utc(begins), start, e.Clock, zones));
        if (end is { } ends) { Mark(e, Said('E', ":" + CalendarText.Utc(begins + (ends - start)), ends, e.EndClock, zones)); e.End = begins + (ends - start); }
        e.Rules[at] = Number().Replace(was, m => $"{int.Parse(m.Value, CultureInfo.InvariantCulture) - next}");
        (e.Start, e.StartSaid, e.EndSaid, e.StartText, e.EndText) = (begins, null, null, null, null);
        return true;
    }

    /// <summary>
    /// Thunderbird finds the date of a series by the moment of its name. After a restart it has another one near a change of the clock, but in
    /// UTC it is right. An hour that comes twice or never is another moment for others, so such a date is an event of its own.
    /// </summary>
    private static void Named(ExportedItem item, ExportedItem date, ItemZones zones)
    {
        if (date.Date is not { } line || line[(line.LastIndexOf(':') + 1)..] is not { Length: 15 } said) return;
        if (item.Clock.Kind == ItemClock.Form.Floating) { date.Date = ":" + said; return; }
        if (item.Clock is not { Kind: ItemClock.Form.Zoned, Zone: { } zone }) return;
        DateTime clock = ClockOf(said), moment = zone.Thunderbird(clock);
        if (zone.IsOdd(clock) && item.Rules.Count > 0)
        {
            string gone = "EXDATE" + item.Clock.AtDate(zone, clock);
            if (!item.Rules.Contains(gone)) item.Rules.Add(gone);
            (date.Uid, date.Date) = ($"{item.Uid}-{said}", null);
            Mark(date, $"D={said}", $"U={Uri.EscapeDataString(item.Uid)}");
            string late = $"{CalendarExtras.Snooze}-{Micros(moment)}";
            foreach (CalendarLine put in item.Lines.Where(l => l.Text.StartsWith(late + ":", StringComparison.Ordinal)).ToList()) { item.Lines.Remove(put); date.Lines.Add(CalendarExtras.Snooze + put.Text[late.Length..]); }
        }
        else if (!zone.Keeps(moment)) { date.Date = ":" + CalendarText.Utc(moment); Mark(date, "D=" + said, "Z=" + Zone(item.Clock, zones)); }
    }

    private static void Once(ExportedItem item, string code) { if (!item.Losses.All.Any(l => l.Code == code)) item.Losses.Count(code); }
    private static string Said(char kind, string line, DateTime exact, ItemClock was, ItemZones zones) => $"{kind}={line[(line.LastIndexOf(':') + 1)..]}/{CalendarText.Utc(exact)}/{Zone(was, zones)}";
    private static string Zone(ItemClock clock, ItemZones zones) => clock.Kind == ItemClock.Form.Zoned ? Uri.EscapeDataString(zones.Said(clock.Name!)) : "UTC";
    private static void Mark(ExportedItem e, params string[] parts)
    {
        int at = e.Lines.FindIndex(l => l.Text.StartsWith(Key + ":", StringComparison.Ordinal));
        if (at < 0) e.Lines.Add(Key + ":" + string.Join('|', parts)); else e.Lines[at] = e.Lines[at].Text + "|" + string.Join('|', parts);
    }

    // ------------------------------------------------------------------ both ways

    private static DateTime ClockOf(string text) => DateTime.ParseExact(text.TrimEnd('Z'), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
    /// <summary>A time that is one, in the years that a zone can be reckoned for.</summary>
    private static bool IsTime(string text) => DateTime.TryParseExact(text.EndsWith('Z') ? text[..^1] : text, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime time) && time.Year is > 1600 and < 9999;
    private static long Micros(DateTime time) => (time.Ticks - DateTime.UnixEpoch.Ticks) / 10;
    private static DateTime At(long micros) => DateTime.UnixEpoch.AddTicks(micros * 10);

    [GeneratedRegex(@"^X-MOZ-SNOOZE-TIME-([0-9]{1,17}):(.*)$")] private static partial Regex PutOff();
    [GeneratedRegex(@"(?<=[;:]COUNT=)\d+", RegexOptions.IgnoreCase)] private static partial Regex Number();
    [GeneratedRegex(@"(?<=[;:]UNTIL=)\d{8}T\d{6}Z?", RegexOptions.IgnoreCase)] private static partial Regex Until();
    [GeneratedRegex(@"^(EXDATE|RDATE|EXRULE)((?:;(?:[^"":;]|""[^""]*"")*)*):(.*)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)] private static partial Regex Dated();
    [GeneratedRegex(@";TZID=(""[^""]*""|[^"":;]*)", RegexOptions.IgnoreCase)] private static partial Regex ZoneOf();
    [GeneratedRegex(@"\d{8}T\d{6}Z?")] private static partial Regex Time();

    /// <summary>A rule on the clock of the zone, without its name.</summary>
    private static string Loosened(string rule, ItemZone zone)
    {
        if (Dated().Match(rule) is not { Success: true } m) return Until().Replace(rule, t => t.Value.EndsWith('Z') && IsTime(t.Value) ? CalendarText.Clock(zone.Clock(ClockOf(t.Value))) : t.Value);
        ItemZone? its = ZoneOf().Match(m.Groups[2].Value) is { Success: true } named ? ItemZone.OfRow(named.Groups[1].Value.Trim('"')) : null;
        return m.Groups[1].Value + ZoneOf().Replace(m.Groups[2].Value, "") + ":" + Time().Replace(m.Groups[3].Value, t => !IsTime(t.Value) ? t.Value : t.Value.EndsWith('Z') ? CalendarText.Clock(zone.Clock(ClockOf(t.Value))) : its is null || its.Windows?.Id == zone.Windows?.Id ? t.Value : CalendarText.Clock(zone.Clock(its.Thunderbird(ClockOf(t.Value)))));
    }

    /// <summary>The other way round.</summary>
    private static string Tied(string rule, string name, ItemZone zone)
    {
        if (Dated().Match(rule) is not { Success: true } m) return Until().Replace(rule, t => t.Value.EndsWith('Z') || !IsTime(t.Value) ? t.Value : CalendarText.Utc(zone.Thunderbird(ClockOf(t.Value))));
        return ZoneOf().IsMatch(m.Groups[2].Value) || !Time().IsMatch(m.Groups[3].Value) || m.Groups[3].Value.Contains('Z') ? rule : $"{m.Groups[1].Value}{m.Groups[2].Value};TZID={(name.AsSpan().IndexOfAny(":;,") >= 0 ? $"\"{name}\"" : name)}:{m.Groups[3].Value}";
    }

    // ------------------------------------------------------------------ the way back

    /// <summary>An event or a task of the store.</summary>
    private sealed class Row
    {
        internal required object Raw;
        internal string? Id;
        internal (long? At, string? Zone) Start, End, Date;
        internal required List<RawProperty> Properties;
        internal required List<RawSideText> Rules, Alarms;
        internal bool Days;
        /// <summary>What a change in Thunderbird changes.</summary>
        internal (long?, string?, int) Stamp;
        internal required Action<Row> Save;
        internal List<string[]> Parts = [];

        internal static Row Of(RawEvent e) => new()
        {
            Raw = e, Id = e.Id, Start = (e.EventStart, e.EventStartTz), End = (e.EventEnd, e.EventEndTz), Date = (e.RecurrenceId, e.RecurrenceIdTz), Properties = e.Properties, Rules = e.Recurrence, Alarms = e.Alarms, Days = (e.Flags & 8) != 0, Stamp = (e.LastModified, e.Title, e.Alarms.Count),
            Save = r => { e.Id = r.Id; (e.EventStart, e.EventStartTz) = r.Start; (e.EventEnd, e.EventEndTz) = r.End; (e.RecurrenceId, e.RecurrenceIdTz) = r.Date; },
        };
        internal static Row Of(RawTodo e) => new()
        {
            Raw = e, Id = e.Id, Start = (e.TodoEntry, e.TodoEntryTz), End = (e.TodoDue, e.TodoDueTz), Date = (e.RecurrenceId, e.RecurrenceIdTz), Properties = e.Properties, Rules = e.Recurrence, Alarms = e.Alarms, Days = (e.Flags & 8) != 0, Stamp = (e.LastModified, e.Title, e.Alarms.Count),
            Save = r => { e.Id = r.Id; (e.TodoEntry, e.TodoEntryTz) = r.Start; (e.TodoDue, e.TodoDueTz) = r.End; (e.RecurrenceId, e.RecurrenceIdTz) = r.Date; },
        };
        internal string[]? this[string key] => Parts.Find(p => p[0] == key);
        internal IEnumerable<string[]> Every(string key) => Parts.Where(p => p[0] == key);
    }

    /// <summary>Puts the exact times back where nobody changed them in Thunderbird.</summary>
    internal static void Restore(RawCalendarRead calendar)
    {
        calendar.EventGroups = Restore(calendar.EventGroups, g => g.Master is { } m ? Row.Of(m) : null, g => g.Overrides.ConvertAll(Row.Of), (to, from) => to.Overrides.Add(from.Master!), (g, r) => g.Overrides.Remove((RawEvent)r.Raw));
        calendar.TodoGroups = Restore(calendar.TodoGroups, g => g.Master is { } m ? Row.Of(m) : null, g => g.Overrides.ConvertAll(Row.Of), (to, from) => to.Overrides.Add(from.Master!), (g, r) => g.Overrides.Remove((RawTodo)r.Raw));
    }

    private static List<T> Restore<T>(List<T> groups, Func<T, Row?> main, Func<T, List<Row>> dates, Action<T, T> join, Action<T, Row> drop) where T : class
    {
        var all = groups.ConvertAll(g => (Group: g, Main: main(g), Dates: dates(g)));
        List<Row> marked = all.SelectMany(g => g.Main is { } m ? g.Dates.Prepend(m) : g.Dates).Where(Read).ToList();
        if (marked.Count == 0) return groups;
        var byId = all.Where(g => g.Main?.Id is not null).GroupBy(g => g.Main!.Id!).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var joined = new HashSet<T>();
        foreach (var own in all)
        {
            if (own.Main is not { } row || row["U"] is not [_, var id] || row["D"] is not [_, var said] || !byId.TryGetValue(Uri.UnescapeDataString(id), out var series) || series.Main == row) continue;
            // Without this line somebody did more to the series.
            if (series.Main!.Rules.RemoveAll(r => r.IcalString is { } text && text.StartsWith("EXDATE", StringComparison.OrdinalIgnoreCase) && text.TrimEnd().EndsWith(":" + said, StringComparison.Ordinal)) == 0) continue;
            (row.Id, row.Date) = (series.Main.Id, (Micros(ClockOf(said)), "floating"));
            foreach (RawProperty put in row.Properties.Where(p => p.Key == CalendarExtras.Snooze).ToList())
                if (ZoneIn(series.Main) is { } zone) { row.Properties.Remove(put); series.Main.Properties.Add(put with { Key = $"{CalendarExtras.Snooze}-{Micros(zone.Thunderbird(ClockOf(said)))}" }); }
            join(series.Group, own.Group);
            series.Dates.Add(row);
            joined.Add(own.Group);
        }
        foreach (var (group, row, its) in all.Where(g => !joined.Contains(g.Group)))
        {
            bool loose = row?["S"]?[1].EndsWith('Z') == false || row?["S"] is null && row?["E"]?[1].EndsWith('Z') == false, back = row is not null && Times(row);
            if (row is not null && back) Rules(row, loose);
            foreach (Row date in its)
            {
                bool same = Times(date);
                if (back && same && date["N"] is not null && date.Stamp == row!.Stamp) { drop(group, date); continue; }
                (string? name, ItemZone? zone) = row is not null && ZoneIn(row) is { } of ? ((row.Start.At is null ? row.End : row.Start).Zone, of) : date["Z"] is [_, var z] && Uri.UnescapeDataString(z) is var own ? (own, ItemZone.OfRow(own)) : (null, null);
                if (zone is null) continue;
                // Only for the name that the export wrote, or that was put back above.
                if (date["D"] is [_, var said] && Micros(zone.Thunderbird(ClockOf(said))) is var day && (date.Date == (day, "UTC") || date.Date == (Micros(ClockOf(said)), "floating"))) date.Date = (day, name);
                else if (back && loose && date.Date is { At: { } digits, Zone: "floating" }) date.Date = (Micros(zone.Thunderbird(At(digits))), name);
                // The first of two hours has the clock of its series, which means the second one in Thunderbird. In UTC it stays another time.
                if (same && date.Date.At is { } named && zone.Clock(At(named)) is var clock && zone.IsTwice(clock) && date.Start.At == Micros(zone.Utc(clock))) (date.Start.Zone, date.End.Zone) = ("UTC", date.End.At is null ? null : "UTC");
            }
        }
        foreach (var (_, row, its) in all) foreach (Row r in row is null ? its : its.Prepend(row)) { r.Properties.RemoveAll(p => p.Key == Key); r.Save(r); }
        return groups.Where(g => !joined.Contains(g)).ToList();
    }

    private static bool Read(Row row)
    {
        if (row.Properties.Find(p => p.Key == Key)?.Value is not { } value) return false;
        // Somebody can have written another line of this name. Then it says nothing.
        row.Parts = Encoding.UTF8.GetString(value).Split('|').Select(p => p.Split('=', 2)).Where(p => p.Length == 2).Select(p => (string[])[p[0], .. p[1].Split('/')]).Where(p => p[0] switch
        {
            "S" or "E" => p.Length == 4 && IsTime(p[1]) && IsTime(p[2]) && p[2].EndsWith('Z') && ItemZone.OfRow(Uri.UnescapeDataString(p[3])) is not null,
            "A" => p.Length == 3 && IsTime(p[1]) && p[1].EndsWith('Z') && Uri.UnescapeDataString(p[2]) is var trigger && trigger.StartsWith("TRIGGER", StringComparison.OrdinalIgnoreCase) && !trigger.Any(char.IsControl),
            "R" => p.Length == 3 && IsOf(Uri.UnescapeDataString(p[1]), Uri.UnescapeDataString(p[2])), "U" or "Z" or "N" => p.Length == 2,
            "D" => p.Length == 2 && !p[1].EndsWith('Z') && IsTime(p[1]), _ => false,
        }).ToList();
        return true;
    }

    private static ItemZone? ZoneIn(Row row) => (row["S"] ?? row["E"]) is { } said ? ItemZone.OfRow(Uri.UnescapeDataString(said[3])) : ItemZone.OfRow((row.Start.At is null ? row.End : row.Start).Zone);

    /// <summary>The start and the end, when both are as they were written.</summary>
    private static bool Times(Row row)
    {
        string[]? start = row["S"], end = row["E"];
        if (start is null && end is null || !Is(start, row.Start) || !Is(end, row.End)) return false;
        // The series begins later in the file. With another rule nobody knows how much of it was taken off.
        if (start is not null && start[1].EndsWith('Z') && row.Rules.Count > 0 && row.Every("R").Any(r => !row.Rules.Exists(t => Same(t.IcalString, Uri.UnescapeDataString(r[1]))))) return false;
        if (start is not null)
        {
            if (end is null && row.End == row.Start) row.End = Exact(start);
            row.Start = Exact(start);
        }
        if (end is not null) row.End = Exact(end);
        foreach (string[] was in row.Every("A"))
        {
            string trigger = Uri.UnescapeDataString(was[2]);
            int at = row.Alarms.FindIndex(a => ICalTextParser.ParseAlarm(a.IcalString ?? "").Value?.AbsoluteTimeUtc is { } fire && CalendarText.Utc(fire) == was[1]);
            if (at < 0) continue;
            string text = string.Join("\r\n", IcalParseSupport.UnfoldIcalLines(row.Alarms[at].IcalString!).TrimEnd().Split('\n').Select(l => l.TrimEnd('\r')).Select(l => l.StartsWith("TRIGGER", StringComparison.OrdinalIgnoreCase) ? trigger : l)) + "\r\n";
            // The report of the export stands on this: the moment is that of the old line.
            if (ICalTextParser.ParseAlarm(text).Value is { AbsoluteTimeUtc: null, RelativeOffset: { } offset } alarm && (alarm.Related == "END" ? row.End : row.Start) is { At: { } from, Zone: { } name } && ItemZone.OfRow(name) is { } zone
                && CalendarText.Utc(AppointmentItemReader.Back(zone.IsUtc ? ItemClock.InUtc : new(ItemClock.Form.Zoned, zone, name), At(from), offset)) == was[1]) row.Alarms[at] = new(text);
        }
        return true;

        static bool Is(string[]? said, (long? At, string? Zone) now) => said is null || now.At == Micros(ClockOf(said[1])) && said[1].EndsWith('Z') != (now.Zone is null or "floating");
        static (long?, string?) Exact(string[] said) => (Micros(ClockOf(said[2])), Uri.UnescapeDataString(said[3]));
    }

    private static void Rules(Row row, bool loose)
    {
        ItemZone zone = ZoneIn(row)!;
        string name = (row.Start.At is null ? row.End : row.Start).Zone!;
        for (int i = 0; i < row.Rules.Count; i++)
            if (row.Rules[i].IcalString?.TrimEnd() is { } text)
                row.Rules[i] = new((row.Every("R").FirstOrDefault(r => Same(text, Uri.UnescapeDataString(r[1]))) is { } was ? Uri.UnescapeDataString(was[2]) : loose ? Tied(text, name, zone) : text) + "\r\n");
        // The export gives them the clock of the dates in a series only.
        if (!loose || row.Rules.Count == 0) return;
        for (int i = 0; i < row.Properties.Count; i++)
            if (PutOff().Match(row.Properties[i].Key + ":") is { Success: true } put) row.Properties[i] = row.Properties[i] with { Key = $"{CalendarExtras.Snooze}-{Micros(zone.Thunderbird(At(long.Parse(put.Groups[1].Value, CultureInfo.InvariantCulture))))}" };
    }

    /// <summary>The export only changes the end of a rule and the form of its times.</summary>
    private static bool IsOf(string now, string was) => !was.Any(char.IsControl) && NameOf(now) is var name && name == NameOf(was) && name is ("RRULE" or "EXRULE" or "EXDATE" or "RDATE") && (name != "RRULE" || Same(Ends().Replace(now, "INTERVAL=1"), Ends().Replace(was, "INTERVAL=1")));
    private static string NameOf(string line) => line[..Math.Max(0, line.AsSpan().IndexOfAny(';', ':'))].ToUpperInvariant();
    [GeneratedRegex("(?<=[;:])(COUNT|UNTIL)=[^;]*", RegexOptions.IgnoreCase)] private static partial Regex Ends();

    // Thunderbird writes the parts of a rule in an order of its own.
    private static bool Same(string? one, string other) => one is not null && Parts(one) == Parts(other);
    private static string Parts(string rule) => rule.IndexOf(':') is var at && rule.StartsWith("RRULE", StringComparison.OrdinalIgnoreCase) ? string.Join(';', rule[(at + 1)..].Trim().ToUpperInvariant().Split(';').Where(p => p is not ("INTERVAL=1" or "WKST=MO")).Order(StringComparer.Ordinal)) : rule.Trim();

    // ------------------------------------------------------------------ the check

    /// <summary>
    /// Puts the exact times back, and counts the items with a line that Thunderbird would not show right, before and after a restart: the clock
    /// of a time, the moment of a reminder, or the name of a date.
    /// </summary>
    internal static int Check(RawCalendarRead calendar)
    {
        var before = calendar.EventGroups.Select(g => (g.Master is { } m ? g.Overrides.Prepend(m) : g.Overrides).Select(Row.Of).ToList())
            .Concat(calendar.TodoGroups.Select(g => (g.Master is { } m ? g.Overrides.Prepend(m) : g.Overrides).Select(Row.Of).ToList())).ToList();
        foreach (Row row in before.SelectMany(g => g)) row.Alarms = [.. row.Alarms];     // as the lines are
        Restore(calendar);
        return before.Count(g => g.Exists(r => !IsRight(r, r.Raw is RawEvent e ? Row.Of(e) : Row.Of((RawTodo)r.Raw))));
    }

    private static bool IsRight(Row was, Row now)
    {
        if (was.Days) return true;
        bool repeats = was.Rules.Count > 0;
        return was.Alarms.TrueForAll(Rings) && Right(was.Start, now.Start) && Right(was.End, now.End, isLength: repeats && was.Start.At is not null) && (was.Date.At is not { } name || was.Date.Zone is null or "floating" or "UTC" || ItemZone.OfRow(was.Date.Zone) is { } of && of.Keeps(At(name)));

        // A reminder that counts from a time in another form than the exact one can come an hour early or late.
        bool Rings(RawSideText alarm)
        {
            if (repeats || ICalTextParser.ParseAlarm(alarm.IcalString ?? "").Value is not { AbsoluteTimeUtc: null, RelativeOffset: { } offset } a) return true;
            var (line, exact) = a.Related == "END" ? (was.End, now.End) : (was.Start, now.Start);
            if (line == exact || line.At is not { } from || ItemZone.OfRow(exact.Zone) is not { } zone) return true;
            return line.Zone is not (null or "floating") && At(from) + offset == AppointmentItemReader.Back(new(ItemClock.Form.Zoned, zone, exact.Zone), At(exact.At!.Value), offset);
        }
        bool Right((long? At, string? Zone) line, (long? At, string? Zone) exact, bool isLength = false)
        {
            if (line.At is not { } digits) return true;
            // The same clock for all, or the one of an exact time.
            if (line.Zone is null or "floating") return exact.Zone is null or "floating" || isLength || (repeats ? ItemZone.OfRow(exact.Zone)! : ItemZone.Here).Clock(At(exact.At!.Value)) == At(digits);
            if (ItemZone.OfRow(line.Zone) is not { } zone) return false;
            // A hidden line can say that the clock is right and the moment is another one.
            if (!repeats && exact.At is { } moment && moment != digits) return zone.Says(At(moment)) && zone.Thunderbird(zone.Clock(At(moment))) == At(digits);
            return (zone.IsUtc || zone.Keeps(At(digits))) && (repeats || ItemZone.Here.Shows(At(digits)));
        }
    }
}
