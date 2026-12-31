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

/// <summary>
/// A task of Outlook as a task of iCalendar. Outlook has days, so a task gets days, unless it came from Thunderbird and
/// still has the day of the time that it had there.
/// </summary>
internal sealed partial class TaskItemReader(ItemContext context) : ItemReader(context)
{
    /// <summary>A series without an end is looked at for so many years.</summary>
    private const int Years = 60;
    private const int Finished = 2, PutOff = 4;

    /// <param name="onlyFirst">Why the task gets only its current date: nobody can say the others.</param>
    /// <param name="apart">Other items of the same task were changed or deleted, so this one stands for its own dates only.</param>
    /// <param name="tick">Not None: it differs from the import only by dates that were ticked off, so the mark says all but that.</param>
    /// <param name="owner">The mark of its task, for the copy that Outlook keeps of a finished date.</param>
    /// <param name="hour">The mark with the time of the day of such a copy that is a task of its own in the file.</param>
    internal ExportedItem Read(ItemValues v, string? onlyFirst = null, bool apart = false, Tick tick = Tick.None, ItemMark? owner = null, ItemMark? hour = null)
    {
        var to = new ExportedItem { IsTask = true };
        (to.Mark, to.Same) = MarkOf(v);
        to.Mark ??= owner;
        to.Same |= tick != Tick.None;
        if (onlyFirst is not null) { to.Same = false; to.Losses.Count(onlyFirst); }
        KeptFields kept = KeptFields.Of(v).Whole();
        // The mark says all of it. Outlook has emptied these fields, or the copy has those of an earlier date.
        if (tick != Tick.None) foreach (string field in new[] { "Start time", "Start time zone", "Due time", "Due time zone", "Repeat rule" }) kept.Take(kept.See(field));
        DateTime? start = DayOf(v, "T8104"), due = DayOf(v, "T8105");
        if (due < start && !to.Same) { due = null; v.Miss("T8105"); to.Losses.Count("calendar-item-times-wrong"); }
        int state = v.Number("T8101") ?? 0;
        bool ends = onlyFirst is not null || state == Finished || v.Flag("T811C", see: true) == true;
        if (tick == Tick.Done || tick == Tick.Later && ends) v.Tell("T8116", "T8126", "T8109");     // as the task that it was, although Outlook finished it on its last date

        byte[]? data = ends ? null : v.Bytes("T8116", see: true);
        if (data is null && !ends && v.Flag("T8126", see: true) == true) throw new UnfitItemException("calendar-series-unreadable");
        if (data is { Length: > 22 } && data.AsSpan(18, 4).ContainsAnyExcept((byte)0)) throw new UnfitItemException("calendar-task-regenerates");
        MeetingSeries? series = data is null ? null : (start ?? due) is { } anchor ? MeetingSeries.ReadTask(data, anchor) ?? throw new UnfitItemException("calendar-series-unreadable") : throw new UnfitItemException("calendar-item-without-start");
        if (series is not null) v.Tell("T8116", "T8126", "T8109");

        if (to.Mark is null && hour is not null) { to.Mark = hour; Times(to, v, kept, start, due, series, apart, onlyFirst is not null); to.Mark = null; }
        else Times(to, v, kept, start, due, series, apart, onlyFirst is not null);
        bool moved = to.StartText is null && to.EndText is null && (start ?? due) is not null;
        // The current date was moved to another day in the pattern. The rule begins on the day that it stands for, and the rules leave that day out and add the current one.
        int back = series?.From is { } stands && tick == Tick.None ? (stands - (start ?? due)!.Value).Days : 0;
        if (back != 0)
        {
            if (!moved || to.Clock.Kind != ItemClock.Form.Day) throw new UnfitItemException("calendar-series-unreadable");
            (to.Start, to.End) = (to.Start?.AddDays(back), to.End?.AddDays(back));
        }
        if (series is not null) Rules(to, series);

        Stamps(to, v, kept, Context.Now);
        Texts(to, v, kept, v.Item.Subject, kept.See("Location") is [var place, ..] ? place.Value : null);
        v.Tell("0037");
        Body(to, v, kept);
        Categories(to, v, kept);
        State(to, v, kept, state, tick == Tick.Later);
        Priority(to, v, kept);
        Class(to, v, kept);
        if (kept.See("Sequence number") is [var version, ..] && IsLine(version.Value)) { kept.Take(version); to.Lines.Add("SEQUENCE:" + version.Value.Trim()); }
        else Say(to, "SEQUENCE", null, _ => true);
        People(to, v, kept);
        Files(to, v, kept);
        Pictures(to);
        Others(to, kept);
        Reminders(to, v, kept, start, due, series, moved, apart, tick != Tick.None);
        if (!to.Lines.Exists(l => l.Text.StartsWith("URL", StringComparison.Ordinal)) && MeetingValue.LinkIn(v.Left().Select(x => x.Value).OfType<MeetingValue>().ToList()) is { } link) to.Lines.Add("URL:" + link);
        if (to.Same) kept.Take(kept.See("Repeat rule"));     // the rules of the mark say it
        to.Uid = to.Mark?.Uid ?? "";
        to.Date = to.Mark?.Date is { } said ? LineOf(to.Clock, said) : null;
        if (tick == Tick.None) Rest(to, v);
        return to;
    }

    // ------------------------------------------------------------------ days and times

    // A day is stored as its midnight in UTC (MS-OXOTASK 2.2.2.2.4), so no time zone can move it. The year 4501 means none.
    private static DateTime? DayOf(ItemValues v, string key)
    {
        if (v.Time(key) is not { } day || day.Year >= 4501) return null;
        return DateTime.SpecifyKind(day.Date, DateTimeKind.Unspecified);
    }

    private void Times(ExportedItem to, ItemValues v, KeptFields kept, DateTime? start, DateTime? due, MeetingSeries? series, bool apart, bool onlyFirst = false)
    {
        // The times of the mark are those of the whole task.
        bool whole = to.Same && !apart;
        // The midnight of the same day on the computer that wrote it.
        foreach (var (key, day) in new[] { ("C8516", start), ("C8517", due) })
            if (v.Time(key, see: true) is { } copy && (day is { } d ? Math.Abs((copy - d).TotalHours) <= 14 : copy.Year >= 4501)) v.Tell(key);

        ItemZone? here = ZoneNamed(to.Mark?.Here, start ?? due ?? Context.Now);
        // The clock of the computer that made it, when it is known.
        ItemClock ClockHere(string key, DateTime? time) => time is { } at && here is { IsUtc: false } && here.Clock(at) == v.Time(key, see: true) && Context.Zones.Take(here, null, [at], fixedTimes: true) is { } found
            ? new(ItemClock.Form.Zoned, found.Zone, found.Name) : ItemClock.InUtc;
        // Another program gave it a time of the day. Outlook shows only the day.
        bool HasTime(string key, DateTime? day) => day is not null && v.Time(key, see: true)!.Value.TimeOfDay != TimeSpan.Zero;
        if (!to.Same && (HasTime("T8104", start) || HasTime("T8105", due)))
        {
            DateTime? begins = Moment("T8104", "C8516", start), ends = Moment("T8105", "C8517", due);
            if (series is null && (start is null || begins is not null) && (due is null || ends is not null) && !(ends < begins))
            {
                (to.Start, to.End, to.Clock, to.EndClock) = (begins, ends, ClockHere("T8104", begins), ClockHere("T8105", ends));
                if (begins is null) to.Clock = to.EndClock;
                return;
            }
            to.Clock = to.EndClock = new(ItemClock.Form.Day, null, null);
            (to.Start, to.End) = (start, due);
            v.Miss(new[] { ("T8104", start), ("T8105", due) }.Where(t => HasTime(t.Item1, t.Item2)).Select(t => t.Item1));
            return;
        }

        bool unclear = false;
        string? from = Exact(to.Mark?.Start, to.Mark?.At, "Start time", to.Mark?.Zone, start), until = Exact(to.Mark?.Due, to.Mark?.AtDue, "Due time", to.Mark?.EndZone, due);
        if (unclear) to.Losses.Count("calendar-task-time-unclear");
        // Both are days, or both are times (RFC 5545, 3.8.2.3).
        bool exact = (start is null || from is not null) && (due is null || until is not null);
        // The rule of an edited series counts the days of this computer. Its times fit when each date is on the same day in their zone.
        if (series is not null && !whole) exact &= OnSameDays(from, to.Mark?.Zone, start) && OnSameDays(until, to.Mark?.EndZone, due);
        // Each time was set on its new day by itself.
        if (start == due && from is not null && until is not null && string.CompareOrdinal(until, from) < 0) exact = false;
        if (!exact || from is null && until is null)
        {
            to.Clock = to.EndClock = new(ItemClock.Form.Day, null, null);
            (to.Start, to.End) = (start, due);
            // It had a time of the day, by the mark of the import or by a field that the import wrote, and the file has only the day. The field can name another date:
            // Outlook 16 leaves it as it is when a date of a repeated task is ticked off, or empties it.
            if (!unclear && new[] { (to.Mark?.Start ?? to.Mark?.At, "Start time", start), (to.Mark?.Due ?? to.Mark?.AtDue, "Due time", due) }.Any(t => t.Item3 is not null && (t.Item1 is { Length: > 8 } || kept.See(t.Item2).Any(f => f.Value.Trim().Length > 0))))
                to.Losses.Count("calendar-task-time-omitted");
            return;
        }
        if (to.Mark is null && new[] { (from, "Start time zone"), (until, "Due time zone") }.Any(t => t.Item1 is not null && kept.See(t.Item2) is not [{ Value: "floating" }, ..])) to.Losses.Count("calendar-task-time-local");
        kept.Take(kept.See("Start time")); kept.Take(kept.See("Due time"));
        // The line of the time says the zone. Another one was written by somebody, and stays.
        if (from is not null) TakeZone("Start time zone", to.Mark?.Zone);
        if (until is not null) TakeZone("Due time zone", to.Mark?.EndZone);
        if (from is not null) (to.Start, to.Clock) = Read(from, to.Mark?.Zone);
        if (until is not null) (to.End, to.EndClock) = Read(until, to.Mark?.EndZone);
        if (from is null) to.Clock = to.EndClock;
        (to.StartText, to.EndText) = (from is null ? null : LineOf(to.Clock, from), until is null ? null : LineOf(to.EndClock, until));

        bool OnSameDays(string? said, string? name, DateTime? day)
        {
            if (said?.EndsWith('Z') != true) return true;
            if (here is null || ZoneNamed(name, day!.Value) is not { } own) return false;
            int days = (day.Value - (start ?? due)!.Value).Days;
            DateTime last = series!.LastDay ?? new DateTime(Math.Max(day.Value.Year, Context.Now.Year) + Years, 1, 1);
            TimeSpan time = own.Clock(FollowUpCalendar.TimeOf(said)!.Value).TimeOfDay;
            return RecurrencePlanner.OutlookDates(series.Pattern, (start ?? due)!.Value, last).Select(d => d.Date.AddDays(days)).All(d => here.Clock(own.Utc(d + time)).Date == d);
        }
        void TakeZone(string field, string? zone) => kept.Take(kept.See(field).Where(f => f.Value == (TimeZoneResolver.Resolve(zone).IsFloating ? "floating" : zone?.Trim())));
        // The time on the clock and the same one in UTC: together they say the moment, when a clock can be so far from UTC.
        DateTime? Moment(string key, string common, DateTime? day) => HasTime(key, day) && v.Time(common, see: true) is { } utc && v.Time(key, see: true)!.Value - utc is var offset
            && offset.Ticks % TimeSpan.FromMinutes(15).Ticks == 0 && offset >= TimeSpan.FromHours(-12) && offset <= TimeSpan.FromHours(14) ? utc : null;
        string? Exact(string? said, string? at, string field, string? zone, DateTime? day)
        {
            if (day is not { } d) return null;
            // Outlook leaves out the mark when it copies one task. Its time is in the field that everybody can see, on the clock of the computer that made it, and nothing says which one that was.
            if (to.Mark is null) return ClockOf(kept.See(field)) is { } plain && plain.Date == d && (series is null || !HasZone(field)) ? CalendarText.Clock(plain) : null;
            if (said is not null && (whole || DayHere(said) == d)) return said;
            if (!to.Same && OnNewDay(at ?? said, field, zone, d) is { } same) return same;
            // One of several items of a repeated task. Its time is only in the field, on the clock of the computer.
            if (said is not null && !to.Same || here is null || ClockOf(kept.See(field)) is not { } clock || clock.Date != d) return null;
            if (TimeZoneResolver.Resolve(zone).IsFloating) return CalendarText.Clock(clock);
            if (at is not null && FollowUpCalendar.TimeOf(at) is { } moment && here.Clock(moment) == clock) return at;
            // The mark of an older build has no moment, and the clock can have shown this time twice.
            if (here.IsTwice(clock)) { unclear = true; return null; }
            return CalendarText.Utc(here.Utc(clock));
        }
        // Outlook gave the task another day. It never shows the time, and leaves the field with the time on the old day or empties it. So the time is the one that it had.
        string? OnNewDay(string? said, string field, string? zone, DateTime day)
        {
            if (said is not { Length: > 8 } || here is null) return null;
            DateTime? utc = FollowUpCalendar.TimeOf(said);
            DateTime shown = utc is { } at ? here.Clock(at) : DateTime.ParseExact(said, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
            if (kept.See(field).Any(f => f.Value.Trim() is { Length: > 0 } text && text != shown.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) && text != shown.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))) return null;
            if (utc is not { } was) return CalendarText.Clock(day + shown.TimeOfDay);
            if (ZoneNamed(zone, was) is not { } own) return null;
            // In its zone it can be the day before or after. A time that the clock skips or shows twice there is none.
            TimeSpan time = own.Clock(was).TimeOfDay;
            DateTime[] fit = new[] { day.AddDays(-1), day, day.AddDays(1) }.Select(d => d + time).Where(c => !own.IsTwice(c) && own.Clock(own.Utc(c)) == c && here.Clock(own.Utc(c)).Date == day).ToArray();
            return fit is [var one] ? CalendarText.Utc(own.Utc(one)) : null;
        }
        static DateTime? ClockOf(IReadOnlyList<KeptFields.Field> found) => found is [var text, ..] && DateTime.TryParseExact(text.Value, ["yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime clock) ? clock : null;
        bool HasZone(string field) => kept.See(field + " zone") is [var zone, ..] && zone.Value != "floating";
        DateTime? DayHere(string said) => FollowUpCalendar.TimeOf(said) is { } utc ? here?.Clock(utc).Date : DateTime.TryParseExact(said, ["yyyyMMdd", "yyyyMMdd'T'HHmmss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime clock) ? clock.Date : null;

        (DateTime, ItemClock) Read(string said, string? name)
        {
            if (FollowUpCalendar.TimeOf(said) is not { } utc)
            {
                DateTime clock = DateTime.ParseExact(said, ["yyyyMMdd", "yyyyMMdd'T'HHmmss"], CultureInfo.InvariantCulture, DateTimeStyles.None);
                ItemZone any = here ?? ItemZone.Fixed(TimeSpan.Zero);
                return said.Length == 8 ? (clock, new(ItemClock.Form.Day, null, null)) : (any.Utc(clock), new(ItemClock.Form.Floating, any, null));
            }
            bool repeats = !onlyFirst && (to.Mark!.Rules.Count > 0 || series is not null);
            ItemZone? zone = ZoneNamed(name, utc);
            if (zone?.IsUtc == true) return (utc, ItemClock.InUtc);
            if (zone is not null && Context.Zones.Take(zone, name, Moments(to, utc, zone, series), fixedTimes: true) is { } found) return (utc, new(ItemClock.Form.Zoned, found.Zone, found.Name));
            if (repeats) throw new UnfitItemException("calendar-series-zone");
            to.Losses.Count("calendar-zone-omitted");
            return (utc, ItemClock.InUtc);
        }
    }

    /// <summary>A series of which every date was changed, so that no item shows it. It has the times and the lines that the import kept.</summary>
    /// <param name="v">The item that keeps it.</param>
    internal ExportedItem Unseen(ItemMark mark, ItemValues v, bool isTask)
    {
        var to = new ExportedItem { IsTask = isTask, Mark = mark, Same = true, Uid = mark.Uid };
        DateTime? Some(string? said) => said is null ? null : DateTime.ParseExact(said[..8], "yyyyMMdd", CultureInfo.InvariantCulture);
        Times(to, v, KeptFields.Of(v), Some(mark.Start), Some(mark.Due), null, apart: false);
        to.Lines.AddRange(mark.Said.Where(IsLine).Select(l => (CalendarLine)l));
        if (!mark.Said.Any(l => l.StartsWith("DTSTAMP:", StringComparison.Ordinal))) to.Lines.Insert(0, "DTSTAMP:" + CalendarText.Utc(Context.Now));     // every item needs one
        return to;
    }

    /// <summary>The first and the last time of a task, for which the file needs the rules of the zone.</summary>
    private List<DateTime> Moments(ExportedItem to, DateTime first, ItemZone zone, MeetingSeries? series)
    {
        var all = new List<DateTime> { first };
        var forever = new DateTime(Math.Max(first.Year, Context.Now.Year) + Years, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        if (series is not null) all.Add(series.LastDay ?? forever);
        foreach (string rule in to.Mark?.Rules ?? [])
            if (rule.StartsWith("RRULE", StringComparison.OrdinalIgnoreCase) && RecurrenceRule.Parse(rule[(rule.IndexOf(':') + 1)..]) is { } parsed && zone.Windows is { } windows)
                all.Add(parsed.Dates(zone.Clock(first), zone.Clock(forever), windows, false).Select(d => zone.Utc(d)).DefaultIfEmpty(first).Last());
        return all;
    }

    internal static ItemZone? ZoneNamed(string? name, DateTime at)
    {
        if (name is null) return null;
        if (TimeZoneResolver.Resolve(name).Zone is not { } zone) return null;
        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(zone.Id, out string? windows) && ZoneNames.ForOutlook(zone.Id, windows) is { } known) zone = known;
        return ItemZone.Of(MeetingZone.Read(AppointmentWriter.Definition(OutlookTimeZone.InYearOf(zone, at)).GetBytes()), at);
    }

    /// <summary>A time of the mark as the rest of a line.</summary>
    internal static string LineOf(ItemClock clock, string said) => said.Length == 8 ? ";VALUE=DATE:" + said : FollowUpCalendar.TimeOf(said) is { } utc && clock.Kind == ItemClock.Form.Zoned ? clock.At(utc) : ":" + said;

    /// <summary>The rule from the current date on. Outlook leaves the pattern as it was when dates are done.</summary>
    private static void Rules(ExportedItem to, MeetingSeries series)
    {
        (DateTime at, ItemClock clock) = to.Start is { } start ? (start, to.Clock) : (to.End!.Value, to.EndClock);
        TimeSpan time = clock.Zone is { } zone ? zone.Clock(at).TimeOfDay : TimeSpan.Zero;
        DateTime On(DateTime day) => clock.Zone is { } own ? own.Utc(day.Date + time) : day.Date;
        string rule = "RRULE:" + series.Rule;
        if (series.Last is { } last) rule += ";UNTIL=" + clock.Kind switch { ItemClock.Form.Day => CalendarText.Day(last), ItemClock.Form.Floating => CalendarText.Clock(last.Date + time), _ => CalendarText.Utc(clock.Zone is { } own && own.Thunderbird(last.Date + time) is var there && there > On(last) ? there : On(last)) };
        string Named(DateTime day) => clock.Zone is { } its ? clock.AtDate(its, day.Date + time) : clock.At(On(day));
        to.Rules = [rule, .. series.Out.Select(d => "EXDATE" + Named(d)), .. series.Extra.Select(d => "RDATE" + Named(d))];
    }

    // ------------------------------------------------------------------ state

    /// <param name="asMarked">The state is that of the import.</param>
    private static void State(ExportedItem to, ItemValues v, KeptFields kept, int state, bool asMarked = false)
    {
        double done = v.Real("T8102") ?? 0;
        DateTime? day = v.Time("T810F") is { Year: < 4501 } stored ? stored : null;
        if (v.Flag("T811C", see: true) is { } flag && flag == (state == Finished)) v.Tell("T811C");
        // Nobody touched it in Outlook, so it is as Thunderbird said it.
        if (to.Mark?.State is { } was && (asMarked || was == ItemMark.StateOf(state, done, day)))
        {
            if (state is 3 or PutOff && !to.Mark.Said.Any(l => l.StartsWith("STATUS:", StringComparison.Ordinal))) v.Miss("T8101");     // for these the file has no state
            string[] said = ["STATUS:", "PERCENT-COMPLETE:", "COMPLETED:"];
            foreach (string line in to.Mark.Said.Where(l => IsLine(l) && said.Any(s => l.StartsWith(s, StringComparison.Ordinal)))) to.Lines.Add(line);
            string? Of(string key) => to.Mark.Said.FirstOrDefault(l => l.StartsWith(key, StringComparison.Ordinal))?[key.Length..];
            kept.Take(kept.See("Completed time"));
            kept.Take(kept.See("Status").Where(f => string.Equals(f.Value, Of("STATUS:"), StringComparison.OrdinalIgnoreCase)));
            kept.Take(kept.See("Percent complete").Where(f => f.Value == Of("PERCENT-COMPLETE:")));
            return;
        }
        string? status = state switch { 1 => "IN-PROCESS", Finished => "COMPLETED", PutOff when kept.See("Status") is [{ Value: "Cancelled" } off, ..] && Taken(off) => "CANCELLED", _ => null };
        // Waiting for somebody and put off are no states of Thunderbird.
        if (status is null && state != 0) v.Miss("T8101");
        if (status is not null) to.Lines.Add("STATUS:" + status);
        double percent = done * 100, whole = Math.Round(percent);
        if (!(Math.Abs(percent - whole) < 1e-9 && whole is >= 0 and <= 100)) v.Miss("T8102");
        else if (whole > 0) to.Lines.Add("PERCENT-COMPLETE:" + whole.ToString(CultureInfo.InvariantCulture));
        if (day is { } finished) to.Lines.Add("COMPLETED:" + CalendarText.Utc(finished));

        bool Taken(KeptFields.Field field) { kept.Take(field); return true; }
    }

    // ------------------------------------------------------------------ people

    private void People(ExportedItem to, ItemValues v, KeptFields kept)
    {
        foreach (KeptFields.Field field in kept.See("Organizer").Concat(kept.See("Assigned to")).ToList())
            if (IcalParseSupport.UnfoldIcalLines(field.Value).Trim() is var line && IsLine(line) && IcalLine.Parse(line) is { Name: "ATTENDEE" or "ORGANIZER" }) { kept.Take(field); to.Lines.Add(line); }
        // To whom the task was given.
        for (int i = 0; i < v.Item.RecipientCount; i++)
        {
            int row = i;
            TableContext table = v.Item.RecipientsTable;
            string? Words(int id) => StoredText.Column(v.Item, row, (PropertyID)id) is { Length: > 0 } text ? text : null;
            string? address = PstMailReader.IsMailbox(Words(0x39FE)) ? Words(0x39FE) : PstMailReader.IsMailbox(Words(0x3003)) ? Words(0x3003)
                : DirectoryAddresses.Resolve(Context.Directory, Words(0x3003), () => PstMailReader.EntryId(table, row), () => PstMailReader.SearchKey(table, row)).Address;
            if (address is null) to.Losses.Count("calendar-person-without-address");
            to.Lines.Add("ATTENDEE" + MeetingCalendar.Name(Words(0x3001) ?? address ?? "", address ?? "") + ":mailto:" + address);
        }
    }

    // ------------------------------------------------------------------ reminder

    [GeneratedRegex(@"^([0-9]{8}T[0-9]{6}): ([0-9]{8}T[0-9]{6}Z)\z")] private static partial Regex Snoozed();

    /// <summary>The reminder of a task is a moment. That of a repeated one comes again on each date, so there it counts from the date.</summary>
    /// <param name="moved">The task has other days than Thunderbird knew, or never was there.</param>
    /// <param name="asMarked">The reminder is that of the import, for another date.</param>
    private void Reminders(ExportedItem to, ItemValues v, KeptFields kept, DateTime? start, DateTime? due, MeetingSeries? series, bool moved, bool apart, bool asMarked = false)
    {
        bool repeats = series is not null;
        bool on = v.Flag("C8503") == true, parts = !apart && (to.Mark?.Rules.Count > 0 || to.Mark?.Parts > 1);
        DateTime? at = v.Time("C8502"), signal = v.Time("C8560");
        if (v.Number("C8501", see: true) is null or 0 || !on) v.Tell("C8501");
        bool asImported = to.Mark?.Reminder is { } was && (asMarked || was == ItemMark.ReminderOf(on, at));
        // Times that are days in Thunderbird too are in the mark, and then nothing moved.
        if (to.Mark is not null && to.Clock.Kind == ItemClock.Form.Day && to.StartText is not null | to.EndText is not null) moved = false;
        var lines = new List<string>();
        // One of several items of a task that stands apart on its days: the reminder of the mark counts from a time that the file does not have.
        if (asImported && (!moved || to.Same && !(apart && repeats)))
        {
            if (to.Mark!.Alarm is { } main) lines.AddRange(AlarmOf(main));
            foreach (KeptFields.Field field in kept.See("Reminder").ToList())
            {
                if (!IsLine(field.Value.Replace("\r\n", ""))) continue;
                kept.Take(field);
                if (field.Value != to.Mark.Alarm) lines.AddRange(AlarmOf(field.Value));
            }
        }
        else if (on)
        {
            if (at is not { } fire) v.Miss("C8503");
            else if (!repeats) lines.AddRange(Usual(";VALUE=DATE-TIME:" + CalendarText.Utc(fire)));
            else if ((to.Clock.Kind != ItemClock.Form.Day ? start is null ? to.End : to.Start : v.Time(start is null ? "C8517" : "C8516", see: true)) is { } from)
            {
                TimeSpan before = (start is null ? to.EndClock : to.Clock).Before(from, fire, out bool exact);
                if (!exact) to.Losses.Count("calendar-reminder-twice");
                else if (Shifts(start is null ? to.EndClock : to.Clock, from, before)) to.Losses.Count("calendar-reminder-clock");
                lines.AddRange(Usual((start is null ? ";RELATED=END:" : ":") + CalendarText.Trigger(before)));
            }
            else v.Miss("C8503");
        }
        to.Lines.AddRange(lines.Select(l => (CalendarLine)l));

        foreach (KeptFields.Field field in kept.See("Reminder put off").ToList())
            if (Snoozed().Match(field.Value) is { Success: true } put && DateTime.TryParseExact(put.Groups[1].Value, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime of))
            { kept.Take(field); to.Lines.Add($"{CalendarExtras.Snooze}-{(of - DateTime.UnixEpoch).Ticks / 10}:{put.Groups[2].Value}"); }
        DateTime? answered = to.Mark?.Answered;
        if (signal > at && (on || asImported))
            to.Lines.Add($"{CalendarExtras.Snooze}{(repeats || parts && to.Mark!.Date is null ? $"-{(to.Start is { } s ? to.Clock.Micros(s) : to.EndClock.Micros(to.End!.Value))}" : "")}:{CalendarText.Utc(signal.Value)}");
        // An answer that is later than a reminder says that it is over, and this one is not.
        if (answered is { } last && (asImported || !on || last < (signal ?? at))) to.Lines.Add("X-MOZ-LASTACK:" + CalendarText.Utc(last));

        // Outlook gives each date the reminder at the same time on the clock of this computer. Thunderbird counts back from the time of the date, which can move on that clock.
        bool Shifts(ItemClock clock, DateTime from, TimeSpan before)
        {
            if (clock.Kind is not (ItemClock.Form.Utc or ItemClock.Form.Zoned)) return false;
            ItemZone zone = clock.Zone ?? ItemZone.Fixed(TimeSpan.Zero), here = ItemZone.Here;
            DateTime first = (start ?? due)!.Value, last = series!.LastDay ?? new DateTime(Math.Max(first.Year, Context.Now.Year) + Years, 1, 1);
            DateTime Ring(int days) => here.Clock(zone.Utc(zone.Clock(from).AddDays(days) - before)).AddDays(-days);
            return RecurrencePlanner.OutlookDates(series.Pattern, first, last).Except(series.Out).Union(series.Extra ?? []).Any(d => Ring((d.Date - first).Days) != Ring(0));
        }

        string[] Usual(string trigger) => ["BEGIN:VALARM", "ACTION:DISPLAY", "DESCRIPTION:" + CalendarText.Text(string.IsNullOrWhiteSpace(v.Item.Subject) ? "Reminder" : v.Item.Subject, to.Losses), "TRIGGER" + trigger, "END:VALARM"];
    }
}
