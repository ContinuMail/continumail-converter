// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Writing;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse.Items;

internal sealed partial class AppointmentItemReader
{
    /// <summary>A series without an end is looked at for so many years.</summary>
    private const int Years = 60;
    /// <summary>So many dates of a series get the moment of their reminder: two a year for 20 years. The files of a series are in each of them, so they can have so many characters together.</summary>
    private const int MaxReminders = 40, ReminderYears = 20, MaxCopies = 20_000_000;
    private const int UsualLines = 5;

    internal static MeetingSeries SeriesOf(ItemValues v, ItemZone zone, DateTime start, DateTime end, bool days)
    {
        byte[] data = v.Bytes("P8216", see: true)!;
        DateTime from = Minute(zone.Clock(start)), to = Minute(zone.Clock(end));
        if (days) (from, to) = (Day(from), Day(to));
        // The length in the pattern is one of the clock, or of the time that goes by.
        TimeSpan passes = Minute(end) - Minute(start);
        MeetingSeries? series = MeetingSeries.Read(data, from, to, days) is { } clock ? clock with { Longer = days ? default : to - from - passes } : MeetingSeries.Read(data, from, from + passes, days);
        if (series is null) throw new UnfitItemException("calendar-series-unreadable");
        // A number of dates that does not lead to the last one: nobody knows which of the two Outlook shows.
        if (series is { Count: { } count, LastDay: { } last } && (last.Year < 4500 ? RecurrencePlanner.OutlookDates(series.Pattern, from.Date, last).Take(count + 1).Count() : -1) != count) throw new UnfitItemException("calendar-series-unreadable");
        return series;

        static DateTime Minute(DateTime t) => t.AddTicks(-(t.Ticks % TimeSpan.TicksPerMinute));
        static DateTime Day(DateTime t) => t.TimeOfDay == TimeSpan.Zero ? t : t.AddHours(t.TimeOfDay.TotalHours > 12 ? 2 : 0).Date;
    }

    /// <summary>When the unchanged dates of the series begin.</summary>
    /// <param name="same">Nobody changed it since the import, and that takes the hours of Thunderbird.</param>
    private List<DateTime> DatesOf(MeetingSeries series, ItemZone zone, bool same)
    {
        DateTime start = series.Pattern.FirstStartLocal, last = series.LastDay ?? new DateTime(Math.Max(start.Year, Context.Now.Year) + Years, 1, 1);
        HashSet<DateTime> gone = [.. series.Out.Select(d => d.Date), .. series.Changes.Select(c => c.Was.Date)];
        return RecurrencePlanner.OutlookDates(series.Pattern, start.Date, last).Where(d => !gone.Contains(d)).Select(d => d + start.TimeOfDay).Select(d => MomentOf(zone, d, same)).ToList();
    }
    private static DateTime MomentOf(ItemZone zone, DateTime clock, bool same) => same && zone.IsTwice(clock) ? zone.Thunderbird(clock) : zone.Utc(clock);

    /// <summary>
    /// The dates of a series that Thunderbird puts on another moment than Outlook or shows an hour wrong, by the clock, until 20 years from
    /// now. Each of them has all values of the series, so a large item can have fewer.
    /// </summary>
    internal static List<DateTime> OddDates(ItemValues v, MeetingSeries series, ItemZone zone, out bool more)
    {
        DateTime start = series.Pattern.FirstStartLocal, now = CalendarEventMapper.UtcNow, last = new DateTime(Math.Max(start.Year, now.Year) + Years, 1, 1);
        HashSet<DateTime> gone = [.. series.Out.Select(d => d.Date), .. series.Changes.Select(c => c.Was.Date)];
        TimeSpan length = v.Time("P820E") - v.Time("P820D") + series.Longer ?? default;
        // A series without a zone has the clock of this computer already.
        bool loose = zone.IsHere && !zone.Keeps(zone.Utc(start));
        List<DateTime> all = RecurrencePlanner.OutlookDates(series.Pattern, start.Date, series.LastDay is { } end && end < last ? end : last).Where(d => !gone.Contains(d)).Select(d => d + start.TimeOfDay).Where(d => zone.IsOdd(d) || loose && zone.IsOdd(d + length) && !zone.IsTwice(d + length) || !loose && !(ItemZone.Here.Shows(zone.Utc(d)) && !zone.IsOdd(d + length) && ItemZone.Here.Shows(zone.Utc(d + length)))).ToList();
        List<DateTime> some = all.TakeWhile(d => d <= now.AddYears(ReminderYears)).Take(Math.Max(1, MaxCopies / Math.Max(1, v.Item.PC.GetInt32Property(PropertyID.PidTagMessageSize) ?? 0))).ToList();
        more = some.Count < all.Count;
        return some;
    }

    /// <summary>A date that Thunderbird would put on another moment is written by itself.</summary>
    private static void OwnDates(ExportedItem to, ItemValues v, Facts facts, MeetingSeries series, ItemZone zone)
    {
        if (to.Same || to.Clock.Kind is not (ItemClock.Form.Zoned or ItemClock.Form.Utc)) return;
        List<DateTime> odd = OddDates(v, series, zone, out bool more);
        if (more) to.Losses.Count("calendar-hour-later");
        int last = to.HasUsualReminder ? to.Lines.FindLastIndex(l => l.Text == "END:VALARM") : -1;
        List<CalendarLine> lines = to.Lines.Where((l, i) => (last < 0 || i <= last - UsualLines || i > last) && !IsOfReminders(l)).ToList();
        foreach (DateTime clock in odd)
        {
            DateTime start = zone.Utc(clock);
            bool first = clock == series.Pattern.FirstStartLocal;
            var date = new ExportedItem { Mark = to.Mark, Date = to.Clock.AtDate(zone, clock), Start = first ? to.Start : start, Clock = to.Clock, EndClock = to.EndClock };
            date.End = to.End is not { } end ? null : first ? end : zone.Utc(clock + (end - to.Start!.Value) + series.Longer);
            date.Lines.AddRange(lines);
            if (last >= 0) date.Lines.AddRange(AlarmBefore(date, facts, facts.Minutes!.Value).Select(a => (CalendarLine)a));
            to.Losses.Add(date.Losses);
            to.Dates.Add(date);
        }
    }
    private static bool IsOfReminders(CalendarLine l) => l.Text.StartsWith(CalendarExtras.Snooze, StringComparison.Ordinal) || l.Text.StartsWith("X-MOZ-LASTACK", StringComparison.Ordinal);

    private static void Rules(ExportedItem to, MeetingSeries series, ItemZone zone)
    {
        string rule = "RRULE:" + series.Rule;
        if (series.Last is { } last) rule += ";UNTIL=" + to.Clock.Kind switch { ItemClock.Form.Day => CalendarText.Day(last), ItemClock.Form.Floating => CalendarText.Clock(last), _ => CalendarText.Utc(zone.Thunderbird(last) is var there && there > zone.Utc(last) ? there : zone.Utc(last)) };
        to.Rules = [rule, .. series.Out.Select(d => "EXDATE" + to.Clock.AtDate(zone, d))];
    }

    /// <summary>Each changed date is a whole event in Thunderbird.</summary>
    private void Changed(ExportedItem series, ItemValues v, KeptFields whole, Facts facts, MeetingSeries pattern, ItemZone zone, List<Guest> people, string[] alarms)
    {
        List<ItemValues> items = [];
        for (int i = 0; i < v.Item.AttachmentCount; i++)
        {
            AttachmentObject file = v.Item.GetAttachmentObject(i);
            if (!IsDate(file)) continue;
            if (file.OpenMailNode() is not { } inside) { series.Losses.Count("calendar-item-incomplete"); continue; }
            StoredText.Prepare(inside, Context.Folder);
            items.Add(new(inside, v.Names, v));
        }
        foreach (MeetingSeries.Change change in pattern.Changes)
        {
            DateTime was = zone.Utc(change.Was);
            List<ItemValues> found = items.FindAll(i => i.Has("P8228") && i.Time("P8228", see: true) is { } said && Math.Abs((said - was).TotalMinutes) < 1);
            if (found.Count == 0) found = items.FindAll(i => i.Has("P8228") && zone.Clock(i.Time("P8228", see: true)!.Value).Date == change.Was.Date);
            ItemValues own = found.Count == 1 ? found[0] : v;
            items.RemoveAll(found.Contains);
            (DateTime start, DateTime end) = TimesOf(change, own == v ? null : own, zone);
            // Without its item the date has what the pattern says. That does not have its text, its files and its people.
            bool lacks = found.Count > 1 || found.Count == 0 && ((change.Flags & 0x202) != 0 || change.HasFiles == true);
            KeptFields kept = whole.OnDay(change.Was.Date);
            ItemMark? mark = series.Mark?.Dates.GetValueOrDefault(ItemMark.DayOf(change.Was)), at = mark is null ? series.Mark : mark with { Uid = series.Mark!.Uid, Here = mark.Here ?? series.Mark.Here };
            if (at?.Filled is not null && series.Mark!.Filled is { Count: > 0 } filled) at = at with { Filled = filled.Where(l => l.StartsWith(ItemMark.DayOf(change.Was) + " ", StringComparison.Ordinal)).Select(l => l[9..]).ToList() };
            var to = new ExportedItem { Mark = at, Same = series.Same, Start = start, End = end, Date = series.Clock.AtDate(zone, change.Was) };
            to.Clock = to.EndClock = change.WholeDays ? new(ItemClock.Form.Day, zone, null) : series.Clock.Kind == ItemClock.Form.Day ? ClockOfDate(to, own, kept, start, end) : series.Clock;
            if (to.Clock == series.Clock) to.EndClock = series.EndClock;
            if (change.WholeDays && end == start) to.End = null;
            if (lacks) to.Losses.Count("calendar-item-incomplete");
            if (to.Same && kept.See("End") is [{ Day: not null } early, ..] && Moment(early.Value) is { } before) { kept.Take(early); to.EndSaid = before; }
            int state = own.Has("P8217") ? own.Number("P8217")!.Value : change.State ?? facts.State;
            var date = facts with { Title = TitleOf(change.Title ?? facts.Title, state, kept), Place = change.Place ?? facts.Place, Busy = change.Busy ?? facts.Busy, State = state, Days = change.WholeDays, Reminds = change.Reminds ?? facts.Reminds, Minutes = change.Minutes ?? facts.Minutes };
            own.Tell("0037", "P8208", "P8205", "P820D", "P820E", "P8215", "C8501", "C8503", "C8560", "C8516", "C8517", "0060", "0061", "P825E", "P825F", "P8260", "P8233", "P8216", "P8217", "M0003", "M0023", "3007", "3008");
            bool text = own != v && own.Has("P8206") && own.Flag("P8206") == true || (change.Flags & 0x200) != 0, files = own != v && (change.HasFiles is not null || HasFiles(own));
            Event(to, own, kept, date, own == v ? people : People(to, own, people, state), !text ? v : own == v ? null : new(own.Item, v.Names), files ? own : change.HasFiles == false || own == v && change.HasFiles == true ? null : v);
            if (text) own.Tell("1000", "1013", "1016", "3FDE", "1009");
            if (mark?.Answered is { } answered) to.Lines.Add("X-MOZ-LASTACK:" + CalendarText.Utc(answered));
            foreach (string line in mark?.Said ?? []) if (series.Same && line.StartsWith(CalendarExtras.Snooze, StringComparison.Ordinal) && IsLine(line)) to.Lines.Add(line);
            if ((change.Flags & 0xC) == 0 && !(series.Same && (mark is not null || kept.IsOwn("Reminder")))) to.Lines.AddRange((series.HasUsualReminder ? [.. alarms[..^UsualLines], .. AlarmBefore(to, date, facts.Minutes!.Value)] : alarms).Select(a => (CalendarLine)a));
            else if (IsOnlyReminder(series, whole, change, start, date, own, text, files) || own != v && mark is null && IsOnTheClock(series, change, to, date, own, text, files, alarms)) continue;     // a reminder of the series says it
            else to.Lines.AddRange(DateAlarms(to, kept, date, mark is null && !series.Same).Select(a => (CalendarLine)a));
            // In the pattern only, or the date would seem to be as the series is.
            if (date.Busy is 3 or 4 && !to.Lines.Exists(l => l.Text.StartsWith("TRANSP:TRANSPARENT", StringComparison.Ordinal)) && (own == v || !own.HasOwn("P8205"))) to.Lines.Add(MeetingValue.Of(PropertySetGuid.PSETID_Appointment, 0x8205, date.Busy.Value).ToLine());
            if (own != v) Rest(to, own);
            series.Losses.Add(to.Losses);
            series.Dates.Add(to);
        }
        // Items of dates that the pattern does not know. Outlook does not show them.
        if (items.Count > 0) series.Losses.Count("calendar-date-hidden");
    }

    /// <summary>
    /// Outlook gives each date the hours of the clock, and Thunderbird the time that passes in the first one. When the clock changes within
    /// the first date, the series gets the length that is right for all dates, and the first one is a changed date with its own end.
    /// </summary>
    private static void KeepLength(ExportedItem to, MeetingSeries series, ItemZone zone)
    {
        if (to.Clock.Kind == ItemClock.Form.Floating && !to.Same && series.Longer == TimeSpan.Zero && to.End is { } until)
        {
            to.EndText = ":" + CalendarText.Clock(zone.Clock(to.Start!.Value) + (until - to.Start.Value));
            return;
        }
        if (to.Clock.Kind != ItemClock.Form.Zoned || to.Start is not { } start || to.End is not { } end) return;
        DateTime clock = series.Pattern.FirstStartLocal.Date + zone.Clock(start).TimeOfDay;
        if (series.Longer == TimeSpan.Zero) return;
        string date = to.Clock.AtDate(zone, clock);
        if (!series.Out.Any(d => zone.Utc(d) == start) && !to.Dates.Exists(d => d.Date == date))
        {
            var first = new ExportedItem { Mark = to.Mark, Same = to.Same, Date = date, Start = start, End = end, Clock = to.Clock, EndClock = to.EndClock };
            first.Lines.AddRange(to.Lines.Where(l => !l.Text.StartsWith(CalendarExtras.Snooze, StringComparison.Ordinal)));
            to.Dates.Insert(0, first);
        }
        to.End = end + series.Longer;
    }

    /// <summary>
    /// Outlook counts the minutes that go by. Thunderbird goes back on the clock, and that can change in between. Such a date to come is
    /// written with the moment of its reminder, as many of them as the import writes too.
    /// </summary>
    private void ClockDates(ExportedItem to, Facts facts, ItemZone zone, List<DateTime> dates)
    {
        if (!to.HasUsualReminder || to.Clock.Kind == ItemClock.Form.Utc) return;
        int minutes = facts.Minutes!.Value;
        List<DateTime> over = dates.FindAll(d => !to.Dates.Exists(x => x.Start == d) && d.AddMinutes(-minutes) > Context.Now && !IsOnTheClock(zone, d, minutes));
        // The usual reminder is the last one.
        int last = to.Lines.FindLastIndex(l => l.Text == "END:VALARM");
        List<CalendarLine> lines = to.Lines.Where((l, i) => (i <= last - UsualLines || i > last) && !IsOfReminders(l)).ToList();
        int most = Math.Min(Math.Max(MaxReminders, over.Count(d => d <= Context.Now.AddYears(ReminderYears))), MaxCopies / Math.Max(1, lines.Sum(l => l.Text.Length)));
        if (over.Count > most) to.Losses.Count("calendar-reminder-clock");
        TimeSpan length = zone.Clock(to.End ?? to.Start!.Value) - zone.Clock(to.Start!.Value);
        foreach (DateTime start in over.Take(most))
        {
            var date = new ExportedItem { Mark = to.Mark, Same = to.Same, Date = to.Clock.At(start), Start = start, Clock = to.Clock, EndClock = to.EndClock };
            date.End = to.End is null ? null : start == to.Start ? to.End : zone.Utc(zone.Clock(start) + length);
            date.Lines.AddRange(lines);
            date.Lines.AddRange(Usual(facts.Title, ";VALUE=DATE-TIME:" + CalendarText.Utc(start.AddMinutes(-minutes)), to.Losses).Select(a => (CalendarLine)a));
            to.Dates.Add(date);
        }
    }

    private static bool HasFiles(ItemValues v) => Enumerable.Range(0, v.Item.AttachmentCount).Any(i => !IsDate(v.Item.GetAttachmentObject(i)));

    /// <summary>A time on a date of a series of whole days has a zone of its own.</summary>
    private ItemClock ClockOfDate(ExportedItem to, ItemValues own, KeptFields kept, DateTime start, DateTime end)
    {
        ItemZone? zone = ItemZone.Of(MeetingZone.Read(own.Bytes("P825E", see: true)), start);
        return ClockOf(to, own, kept, zone, false, false, [start, end]);
    }

    // ------------------------------------------------------------------ reminders

    /// <summary>The import gives a reminder at a fixed time to the date that it belongs to, because a series cannot have it.</summary>
    private static bool IsOnlyReminder(ExportedItem series, KeptFields whole, MeetingSeries.Change change, DateTime start, Facts date, ItemValues own, bool text, bool files) =>
        series.Same && (change.Flags & ~0xC) == 0 && change.Start == change.Was && !text && !files && own.Item.RecipientCount == 0 && date is { Reminds: true, Minutes: { } minutes } &&
        change.End - change.Start == series.End - series.Start && !whole.OnDay(change.Was.Date).See("Reminder").Any(f => f.Day is not null) &&
        whole.See("Reminder").Any(f => f.Day is null && Parsed(f.Value)?.AbsoluteTimeUtc is { } fixedAt && Math.Abs((start.AddMinutes(-minutes) - fixedAt).TotalMinutes) < 1);

    /// <summary>
    /// The import gives a date its own minutes when the clock changes before it, and Thunderbird does that by itself. As long as they
    /// are those, and nothing else of the date is different, nobody changed it, also when the series itself was changed.
    /// Such a date says itself that it reminds. One that the source had as a changed date does not, and stays one.
    /// </summary>
    private static bool IsOnTheClock(ExportedItem series, MeetingSeries.Change change, ExportedItem to, Facts date, ItemValues own, bool text, bool files, string[] alarms) =>
        series.Mark is not null && change.Reminds == true && (change.Flags & ~0xC) == 0 && change.Start == change.Was && !text && !files && own.Item.RecipientCount == 0 && date is { Reminds: true, Minutes: { } minutes } &&
        change.End - change.Start == series.Clock.Zone!.Clock(series.End!.Value) - series.Clock.Zone.Clock(series.Start!.Value) &&
        string.Join("\n", alarms).Split("BEGIN:VALARM\n").Skip(1).Any(a => Parsed(a.Replace("\nEND:VALARM", "").TrimEnd()) is { AbsoluteTimeUtc: null } alarm && FireOf(alarm, to) == to.Start!.Value.AddMinutes(-minutes)) &&
        (series.Same || !own.Left().Any() && to.Lines.All(l => Stamp().IsMatch(l.Text) || series.Lines.Exists(s => s.Text == l.Text)));

    [GeneratedRegex("^(CREATED|LAST-MODIFIED|DTSTAMP)[:;]")] private static partial Regex Stamp();

    private static string[] Usual(string? title, string trigger, ItemLosses losses) =>
        ["BEGIN:VALARM", "ACTION:DISPLAY", "DESCRIPTION:" + CalendarText.Text(string.IsNullOrWhiteSpace(title) ? "Reminder" : title, losses), "TRIGGER" + trigger, "END:VALARM"];

    /// <summary>So many minutes before on the clock is the same moment for everybody.</summary>
    private static bool IsOnTheClock(ItemZone zone, DateTime start, int minutes) => zone.OffsetAt(start) == zone.OffsetAt(start.AddMinutes(-minutes)) && !zone.IsOdd(zone.Clock(start).AddMinutes(-minutes));

    /// <summary>The usual reminder. Thunderbird goes back on the clock, and that can change before the start.</summary>
    private static string[] AlarmBefore(ExportedItem to, Facts facts, int minutes)
    {
        DateTime start = to.Start!.Value, fire = start.AddMinutes(-minutes);
        if (to.Rules.Count == 0 && to.Clock is { Kind: not ItemClock.Form.Utc, Zone: { } zone } && !IsOnTheClock(zone, start, minutes)) return Usual(facts.Title, ";VALUE=DATE-TIME:" + CalendarText.Utc(fire), to.Losses);
        return Usual(facts.Title, ":" + CalendarText.Trigger(TimeSpan.FromMinutes(minutes)), to.Losses);
    }

    /// <param name="asSeries">The import gave it the reminder of the series. When it has none now, somebody took it away.</param>
    private static string[] DateAlarms(ExportedItem to, KeptFields kept, Facts facts, bool asSeries)
    {
        var lines = new List<string>();
        bool main = false;
        string? first = to.Same ? to.Mark?.Alarm : null;
        if (first is not null) { main = true; lines.AddRange(AlarmOf(first)); }
        foreach (KeptFields.Field field in kept.See("Reminder").Where(f => first is not null || f.Day is not null || !facts.Reminds && !asSeries).ToList())
            if (IsLine(field.Value.Replace("\r\n", "")) && Parsed(field.Value) is { } alarm)
            {
                main |= FireOf(alarm, to) is { } fire && facts.Minutes is { } m && Math.Abs((to.Start!.Value.AddMinutes(-m) - fire).TotalMinutes) < 1;
                if (!to.Same && alarm.AbsoluteTimeUtc is not null) continue;
                kept.Take(field);
                if (field.Value != first) lines.AddRange(AlarmOf(field.Value));
            }
        if (facts.Reminds && !main) lines.AddRange(AlarmBefore(to, facts, facts.Minutes ?? 15));
        return [.. lines];
    }

    private static DateTime? FireOf(ParsedAlarm alarm, ExportedItem to) => alarm.AbsoluteTimeUtc ?? (alarm.RelativeOffset is { } offset && (alarm.Related == "END" ? to.End : to.Start) is { } from ? Back(to.Clock, from, offset) : null);
    /// <summary>The pattern has the times on the clock, which can show one twice. The item of the date has the moments.</summary>
    internal static (DateTime Start, DateTime End) TimesOf(MeetingSeries.Change change, ItemValues? own, ItemZone zone)
    {
        DateTime Of(string key, DateTime clock) => !change.WholeDays && zone.IsTwice(clock) && own?.Time(key, see: true) is { } at && zone.Clock(at) == clock ? at : zone.Utc(clock);
        return (Of("P820D", change.Start), Of("P820E", change.End));
    }
    internal static DateTime Back(ItemClock clock, DateTime from, TimeSpan offset)
    {
        if (clock.Zone is not { } zone || clock.Kind == ItemClock.Form.Utc) return from + offset;
        DateTime at = zone.Utc(zone.Clock(from) + offset);
        return zone.Clock(at) == zone.Clock(from) + offset && !zone.IsTwice(zone.Clock(at)) ? at : from + offset;
    }

    private string[] Alarms(ExportedItem to, ItemValues v, KeptFields kept, Facts facts)
    {
        string[] was = to.Mark?.Reminder?.Split(' ') ?? [];
        bool asImported = was.Length == 3 && was[0] == (facts.Reminds ? "1" : "0") && (was[1] == $"{facts.Minutes ?? -1}" || was[1] == "-1" && !facts.Reminds);
        string? main = asImported ? to.Mark!.Alarm : null;
        // The user can have moved the event. Then only a reminder that counts from the start is still right.
        if (main is not null && !to.Same && Parsed(main) is not { AbsoluteTimeUtc: null, Related: not "END" }) main = null;
        var lines = new List<string>();
        bool usual = facts.Reminds && main is null;
        if (main is not null) lines.AddRange(AlarmOf(main));
        foreach (KeptFields.Field field in kept.See("Reminder").ToList())
        {
            if (field.Value == main) { kept.Take(field); continue; }
            if (field.Value.EndsWith(" minutes after the start", StringComparison.Ordinal)) { if (main is not null) kept.Take(field); continue; }
            if (!asImported && !(to.Mark is null && facts.Reminds) || !IsLine(field.Value.Replace("\r\n", "")) || Parsed(field.Value) is not { } alarm && !to.Same) continue;     // the user chose another reminder, or none
            if (!to.Same && Parsed(field.Value) is not { AbsoluteTimeUtc: null }) continue;
            if (usual && Parsed(field.Value) is { } same && facts.Minutes is { } m && FireOf(same, to) is { } fire && Math.Abs((to.Start!.Value.AddMinutes(-m) - fire).TotalMinutes) < 1) usual = false;
            kept.Take(field);
            lines.AddRange(AlarmOf(field.Value));
        }
        to.HasUsualReminder = usual && facts.Minutes is > 0;
        if (usual && facts.Minutes is { } minutes) lines.AddRange(AlarmBefore(to, facts, minutes));
        else if (usual && v.Time("C8560", see: true) is { } at) lines.AddRange(Usual(facts.Title, ";VALUE=DATE-TIME:" + CalendarText.Utc(Whole(at)), to.Losses));
        else if (usual) v.Miss("C8503");
        return [.. lines];
    }

    [GeneratedRegex(@"^([0-9]{8}T[0-9]{6}): ([0-9]{8}T[0-9]{6}Z)\z")] private static partial Regex PutOff();

    /// <summary>What was put off, and which reminders are over. Outlook keeps the time of the next one.</summary>
    private void NextReminder(ExportedItem to, ItemValues v, KeptFields kept, Facts facts, MeetingSeries? series, ItemZone? zone, List<DateTime> dates)
    {
        foreach (KeptFields.Field field in kept.See("Reminder put off").ToList())
            if (PutOff().Match(field.Value) is { Success: true } put && DateTime.TryParseExact(put.Groups[1].Value, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime of))
            { kept.Take(field); to.Lines.Add($"{CalendarExtras.Snooze}-{(of - new DateTime(1970, 1, 1)).Ticks / 10}:{put.Groups[2].Value}"); }
        DateTime? answered = to.Mark?.Answered, signal = v.Time("C8560", see: true) is { } at ? Whole(at) : null;
        if (signal is not { } next || !facts.Reminds && series?.Changes.Any(c => c.Reminds == true) != true)
        {
            v.Tell("C8560");     // of a reminder that is over
            if (answered is { } last) to.Lines.Add("X-MOZ-LASTACK:" + CalendarText.Utc(last));
            return;
        }
        TimeSpan before = TimeSpan.FromMinutes(facts.Minutes ?? 0);
        if (series is null)
        {
            List<string> lines = to.Lines.Select(l => l.Text).ToList();
            List<DateTime> fires = Enumerable.Range(0, lines.Count).Where(i => lines[i] == "BEGIN:VALARM").Select(i => Parsed(string.Join("\r\n", lines.Skip(i + 1).TakeWhile(l => l != "END:VALARM"))) is { } alarm && FireOf(alarm, to) is { } exact ? Whole(exact) : to.Start!.Value - before).ToList();
            // The import counts the minutes that go by for all that has a rule, also when one date is left of it.
            DateTime fire = fires.Contains(next) || to.Mark?.Rules.Count > 0 && next == to.Start!.Value - before ? next : fires.FirstOrDefault(to.Start!.Value - before);
            if (next > fire) to.Lines.Add($"{CalendarExtras.Snooze}:{CalendarText.Utc(next)}");
            if (next >= fire) v.Tell("C8560");       // an earlier one is no setting of Outlook
            if (answered is { } last) to.Lines.Add("X-MOZ-LASTACK:" + CalendarText.Utc(last));
            return;
        }
        // Every reminder of a series with the time that its date had.
        List<(DateTime Fire, DateTime Was)> all = facts.Reminds ? dates.Select(d => (d - before, d)).ToList() : [];
        foreach (MeetingSeries.Change c in series.Changes) if (c.Reminds ?? facts.Reminds) all.Add((MomentOf(zone!, c.Start, to.Same).AddMinutes(-(c.Minutes ?? facts.Minutes ?? 0)), MomentOf(zone!, c.Was, to.Same)));
        v.Tell("C8560");
        DateTime over = next.AddSeconds(-1);
        if (!all.Exists(a => a.Fire == next) && all.Where(a => a.Fire < next).DefaultIfEmpty().MaxBy(a => a.Fire) is { Fire.Ticks: > 0 } late)
        {
            to.Lines.Add($"{CalendarExtras.Snooze}-{to.Clock.Micros(late.Was)}:{CalendarText.Utc(next)}");
            over = late.Fire.AddSeconds(-1);
        }
        // The answer of Thunderbird itself, unless more reminders are over by now.
        if (answered is { } said && !all.Exists(a => a.Fire > said && a.Fire <= over)) to.Lines.Add("X-MOZ-LASTACK:" + CalendarText.Utc(said));
        // Nobody answered one in Outlook when it still has the time that the import gave it.
        else if (all.Exists(a => a.Fire <= over) && !(answered is null && to.Mark?.Reminder?.EndsWith(" " + CalendarText.Utc(next), StringComparison.Ordinal) == true)) to.Lines.Add("X-MOZ-LASTACK:" + CalendarText.Utc(over));
    }
}
