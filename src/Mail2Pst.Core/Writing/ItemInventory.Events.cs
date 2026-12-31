// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;

namespace Mail2Pst.Core.Writing;

internal static partial class ItemInventory
{
    // ---- Events ----

    public static List<string> Missing(RawEventGroup group, IReadOnlyList<AppointmentRecord> items, IReadOnlySet<string> said, Action? notCompared = null, IReadOnlySet<string>? own = null) => Checked(() => Look(group, items, said, notCompared, own ?? new HashSet<string>()));

    private static List<string> Look(RawEventGroup group, IReadOnlyList<AppointmentRecord> items, IReadOnlySet<string> said, Action? notCompared, IReadOnlySet<string> user)
    {
        var missing = new List<string>(group.Left);
        if (group.Master is not { RecurrenceId: null } master)
        {
            // Changed dates without their series.
            var left = items.ToList();
            foreach (RawEvent o in group.Overrides.Concat(group.Master is { } odd ? new[] { odd } : Array.Empty<RawEvent>()))
            {
                List<string>? best = null; AppointmentRecord? own = null;
                foreach (AppointmentRecord a in left) if (Event(ItemInventory.See(a, a.UserFields), o, o, false, said, user, Invited(o, user).Sent) is { } found && (best is null || found.Count < best.Count)) (best, own) = (found, a);
                if (own is not null) left.Remove(own);
                missing.AddRange(best ?? new() { "a changed date" });
                if (own is not null && PutOffIsGone(o, [own])) missing.Add("X-MOZ-SNOOZE-TIME");
                foreach (string rule in Texts(o.Recurrence)) if (own?.UserFields.Any(f => f.Value.Contains(rule.Trim(), StringComparison.Ordinal)) != true) missing.Add(Read(rule).Name0);
            }
            return missing.Distinct().ToList();
        }
        var seen = new Dictionary<AppointmentRecord, Item?>();
        Item? See(AppointmentRecord a)
        {
            if (!seen.TryGetValue(a, out Item? item)) seen[a] = item = ItemInventory.See(a, a.UserFields);
            return item is null ? null : new Item(item);
        }
        var whole = new HashSet<AppointmentRecord>();   // what a changed date accounts for
        var known = new HashSet<long>();
        // Who got an invitation to a series, or to one of its dates, got it for all of them.
        bool sent = group.Overrides.Where(o => o.RecurrenceId is not null && !Excluded(master.Recurrence, o.RecurrenceId.Value, o.RecurrenceIdTz)).DistinctBy(o => o.RecurrenceId).Prepend(master).Any(e => Invited(e, user).Sent);
        foreach (RawEvent o in group.Overrides.Where(o => o.RecurrenceId is not null))
        {
            if (!known.Add(o.RecurrenceId!.Value) || Excluded(master.Recurrence, o.RecurrenceId.Value, o.RecurrenceIdTz)) continue;   // Thunderbird does not show it either
            DateTime at = Moment(o.RecurrenceId, o.RecurrenceIdTz)!.Value, start = Moment(o.EventStart, o.EventStartTz) ?? default;
            SeriesDates.Zone? zone = ((master.Flags ?? 0) & 8) == 0 ? RealZone(master.EventStartTz) : null;
            // The date by the clock, where Windows has other rules for it.
            bool OnTheClock(AppointmentRecord a, AppointmentException x) => zone is not null && zone.Clock(at) + Ahead(zone, a.StartUtc) == x.OriginalInstance.OriginalStartLocal;
            bool Near(DateTime a, DateTime b) => (a - b).Duration() < (((o.Flags ?? 0) & 8) != 0 || ((master.Flags ?? 0) & 8) != 0 ? TimeSpan.FromHours(27) : TimeSpan.FromSeconds(1));
            List<string>? best = null;
            foreach (AppointmentRecord a in items)
            {
                if (a.Exceptions.Where(x => Near(x.OriginalInstance.OriginalStartUtc, at) || OnTheClock(a, x)).MinBy(x => (x.OriginalInstance.OriginalStartUtc - at).Duration()) is { } changed) Best(ref best, Event(ItemInventory.See(On(a, changed), a.UserFields), o, master, false, said, user, sent));
                else if (a.Recurrence is null && Near(a.StartUtc, start) && Event(See(a), o, master, false, said, user, sent) is { } found) { if (found.Count == 0) whole.Add(a); Best(ref best, found); }
                if (best is { Count: 0 }) break;
            }
            missing.AddRange(best ?? new() { "a changed date" });
        }
        bool hidden = master.Properties.Exists(p => p.Key.Equals("X-MOZ-FAKED-MASTER", NoCase)) || whole.Count > 0 && items.All(whole.Contains);
        if (hidden && master.Recurrence.Count > 0 && !master.Properties.Exists(p => p.Key.Equals("X-MOZ-FAKED-MASTER", NoCase))) missing.AddRange(Dates(group, items, whole, said, notCompared));
        if (!hidden)
        {
            List<string>? best = null; bool noDate = OnlyChanged(group);
            foreach (AppointmentRecord a in items.Where(a => !whole.Contains(a)).OrderBy(a => a.Recurrence is null).Take(20))
                if (best is not { Count: 0 }) Best(ref best, Event(See(a), master, master, master.Recurrence.Count > 0, said, user, sent, noDate));
            missing.AddRange(best ?? new());
            foreach (Line line in Texts(master.Recurrence).Select(Read))
            {
                bool plain = line.Name is "RRULE" or "RDATE" or "EXDATE" && line.Parameters.All(p => p.Key is "TZID" or "VALUE") && !(line.Name == "RDATE" && line.Value.Contains('/'));
                if (!plain && !items.Any(a => See(a)?.Has(line.Whole) == true)) missing.Add(line.Name0);
            }
            if (master.Recurrence.Count > 0 || items.Count > 1) missing.AddRange(Dates(group, items, whole, said, notCompared));
            if (PutOffIsGone(master, items)) missing.Add("X-MOZ-SNOOZE-TIME");
        }
        return missing.Distinct().ToList();
    }

    // Said already: a rule that nothing can be made of, or that has no counterpart.
    private static readonly string[] NoDates = { "recurrence-parse-failed", "task-recurrence-parse-failed", "task-completed-recurrence", "task-recurrence-anchor-missing", "timezone-unresolved", "event-start-substituted" },
        CutDates = { "recurrence-cut-short", "recurrence-end-added" };

    private static List<SeriesDates.Source> Rules(List<RawSideText> lines) => Texts(lines).Select(Read).Select(l => new SeriesDates.Source(l.Name, l.Of("TZID"), l.Parameters.All(p => p.Key is "TZID" or "VALUE"), l.Value)).ToList();

    // Not to know is not the same as nothing missing.
    private static List<string> Not(Action? compared) { compared?.Invoke(); return new(); }

    /// <summary>Whether each date of the series is a changed one, so that nothing of the series itself is to be seen.</summary>
    private static bool OnlyChanged(RawEventGroup group)
    {
        RawEvent master = group.Master!; bool days = ((master.Flags ?? 0) & 8) != 0;
        if (group.Overrides.Count == 0 || master.EventStart is not { } first || ZoneOf(master.EventStartTz) is not { } here) return false;
        SeriesDates.Zone zone = (days ? null : RealZone(master.EventStartTz)) ?? here;
        DateTime On(long micros, string? tz) => DateTime.SpecifyKind(NoZone(tz) ? DateTime.UnixEpoch.AddTicks(micros * 10) : zone.Clock(Moment(micros, tz)!.Value), DateTimeKind.Unspecified);
        DateTime start = On(first, master.EventStartTz);
        return SeriesDates.Dates(Rules(master.Recurrence), days ? start.Date : start, zone, days, ZoneOf)?.IsSubsetOf(group.Overrides.Where(o => o.RecurrenceId is not null).Select(o => On(o.RecurrenceId!.Value, o.RecurrenceIdTz))) == true;
    }

    private static List<string> Dates(RawEventGroup group, IReadOnlyList<AppointmentRecord> items, HashSet<AppointmentRecord> whole, IReadOnlySet<string> said, Action? notCompared)
    {
        RawEvent master = group.Master!; bool days = ((master.Flags ?? 0) & 8) != 0;
        if (master.EventStart is not { } first || NoDates.Any(said.Contains)) return new();
        if (ZoneOf(master.EventStartTz) is not { } here) return Not(notCompared);
        SeriesDates.Zone zone = (days ? null : RealZone(master.EventStartTz)) ?? here;
        DateTime On(long micros, string? tz) => NoZone(tz) ? DateTime.UnixEpoch.AddTicks(micros * 10) : zone.Clock(Moment(micros, tz)!.Value);
        DateTime Of(DateTime utc) => zone.Clock(utc) is var clock && days ? clock.Date : clock;
        DateTime Free(DateTime t) => DateTime.SpecifyKind(t, DateTimeKind.Unspecified);
        DateTime start = Free(On(first, master.EventStartTz)); if (days) start = start.Date;
        var own = group.Overrides.Where(o => o.RecurrenceId is not null).ToList();
        var changed = own.Select(o => Free(On(o.RecurrenceId!.Value, o.RecurrenceIdTz))).ToHashSet();
        var moved = own.Where(o => o.EventStart is not null).Select(o => Moment(o.EventStart, o.EventStartTz)!.Value).ToHashSet();
        var shown = new List<SeriesDates.Shown>();
        foreach (AppointmentRecord a in items)
        {
            DateTime at = Free(Of(a.StartUtc)); TimeSpan ahead = Ahead(zone, a.StartUtc);
            if (a.Recurrence is not null && (at + ahead).Date != at.Date) return Not(notCompared);
            var other = a.Exceptions.Select(x => (Day: Free(x.OriginalInstance.OriginalStartLocal - ahead), New: x.NewStartUtc is { } n ? Free(Of(n)) : Free(x.OriginalInstance.OriginalStartLocal - ahead))).ToList();
            shown.Add(new(a.Recurrence, a.Recurrence?.FirstStartLocal - ahead ?? at, at, a.DeletedOccurrences.Select(d => d.OriginalStartLocal.Date).Concat(other.Select(o => o.Day.Date)).ToHashSet(), whole.Contains(a) || moved.Contains(a.StartUtc), zone.Real is null ? null : t => new SeriesDates.Zone(here).Utc(t + ahead)));
            // One that no changed date of the source asks for is the date itself, with another reminder.
            shown.AddRange(other.Where(o => !changed.Contains(days ? o.Day : SeriesDates.Seen(o.Day, zone))).Select(o => new SeriesDates.Shown(null, o.New, o.New, new(), false)));
        }
        return SeriesDates.Compare(Rules(master.Recurrence), start, zone, days, ZoneOf, changed, shown, CutDates.Any(said.Contains))?.Where(p => p != SeriesDates.OtherTime || !said.Contains("series-zone-differs"))
            .Concat(Idle(master.Recurrence, start, zone, days, items.SelectMany(i => i.UserFields))).ToList() ?? Not(notCompared);
    }

    /// <summary>An EXDATE that takes no date out says nothing in Outlook, so a field has it.</summary>
    private static string[] Idle(List<RawSideText> lines, DateTime start, SeriesDates.Zone zone, bool days, IEnumerable<UserField> fields)
    {
        List<string> written = Texts(lines).ToList();
        return SeriesDates.Idle(Rules(lines), start, zone, days, ZoneOf).Any(i => !fields.Any(f => f.Value.Contains(Unfold(written[i]), StringComparison.Ordinal))) ? new[] { "EXDATE" } : Array.Empty<string>();
    }

    private static List<string> Dates(RawTodoGroup group, IReadOnlyList<TaskRecord> items, HashSet<TaskRecord> whole, IReadOnlySet<string> said, Action? notCompared)
    {
        RawTodo master = group.Master!; bool entry = master.TodoEntry is not null, days = ((master.Flags ?? 0) & 8) != 0;
        string? tz = entry ? master.TodoEntryTz : master.TodoDueTz;
        if ((master.TodoEntry ?? master.TodoDue) is not { } first || NoDates.Any(said.Contains)) return new();
        if (ZoneOf(tz) is not { } zone) return Not(notCompared);
        DateTime On(long micros, string? of) => DateTime.SpecifyKind(NoZone(of) ? DateTime.UnixEpoch.AddTicks(micros * 10) : Clock(Moment(micros, of)!.Value, zone), DateTimeKind.Unspecified);
        DateTime Day(DateTime clock) => zone.Equals(TimeZoneInfo.Local) || zone.IsInvalidTime(clock) ? clock.Date : DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(clock, zone, TimeZoneInfo.Local).Date, DateTimeKind.Unspecified);
        var own = group.Overrides.Where(o => o.RecurrenceId is not null).ToList();
        var changed = own.Select(o => On(o.RecurrenceId!.Value, o.RecurrenceIdTz)).ToHashSet();
        var moved = own.Select(o => o.TodoEntry is { } e ? (e, o.TodoEntryTz) : (o.TodoDue ?? 0, o.TodoDueTz)).Select(t => Clock(Moment(t.Item1, t.Item2)!.Value, TimeZoneInfo.Local).Date).ToHashSet();
        // Outlook 16 never leaves a moved date that has a time of the day.
        if (items.Any(t => t.Recurrence?.Moved.Any(m => m.To.TimeOfDay != default || m.From.TimeOfDay != default) == true)) return ["a moved date with a time"];
        var shown = new List<SeriesDates.Shown>();
        foreach (TaskRecord t in items)
            if ((t.StartDate ?? t.DueDate) is { } at) shown.Add(new(t.Recurrence, t.Recurrence?.FirstStartLocal ?? at.DateTime, at.DateTime, t.Recurrence?.LeftOut.Concat(t.Recurrence.Moved.Select(m => m.From)).Select(d => d.Date).ToHashSet() ?? new(), whole.Contains(t) || (own.Count > 0 && t.Recurrence is null && moved.Contains(at.DateTime)), Onto: t.Recurrence?.Moved.Select(m => m.To).ToList()));
        return SeriesDates.Compare(Rules(master.Recurrence), On(first, tz), zone, days, ZoneOf, changed, shown, CutDates.Any(said.Contains), Day)?.Concat(Idle(master.Recurrence, On(first, tz), zone, days, items.SelectMany(i => i.UserFields))).Concat(DueDays()).ToList() ?? Not(notCompared);

        // The start of each date is compared above. The day on which it is due can be another number of days later when the clock has changed.
        IEnumerable<string> DueDays()
        {
            if (days || !entry || Moment(master.TodoDue, master.TodoDueTz) is not { } due) yield break;
            TimeSpan length = due - Moment(first, tz)!.Value;
            var dates = SeriesDates.Dates(Rules(master.Recurrence), On(first, tz), zone, days, ZoneOf, CutDates.Any(said.Contains) ? SeriesDates.Reach(items.Select(i => i.Recurrence)) : null) ?? new();
            foreach (TaskRecord t in items.Where(t => !whole.Contains(t) && t.StartDate is not null && !(own.Count > 0 && t.Recurrence is null && moved.Contains(t.StartDate.Value.DateTime))))
            {
                DateTime begins = t.StartDate!.Value.DateTime; TimeSpan? there = t.DueDate?.DateTime - begins;
                foreach (DateTime d in dates.Where(d => t.Recurrence is { } s ? Day(d) >= begins && !(Day(d) > s.LastDay) && (s.Moved.Any(m => m.To == Day(d)) || SeriesDates.Shows(s, s.FirstStartLocal, Day(d)) && !s.LeftOut.Contains(Day(d)) && !s.Moved.Any(m => m.From == Day(d))) : Day(d) == begins))
                    if (d != On(first, tz) && Day(d + length) - Day(d) != there) { yield return "the day of DUE"; yield break; }
            }
        }
    }

    private static void Best(ref List<string>? best, List<string>? found) { if (found is not null && (best is null || found.Count < best.Count)) best = found; }

    // The time up to which a reminder was put off, as long as nobody answered it after that.
    private static IEnumerable<(string? At, DateTime To)> Snoozes(List<RawProperty> properties, long? ack) =>
        from p in properties where p.Value is not null && p.Key.StartsWith("X-MOZ-SNOOZE-TIME", NoCase)
        let to = Stamp(Encoding.UTF8.GetString(p.Value!)) where to is not null && !(ack is { } a && to <= DateTime.UnixEpoch.AddTicks(a * 10))
        select (p.Key.Length > 18 ? p.Key[18..] : null, to.Value);

    private static bool Excluded(List<RawSideText> rules, long micros, string? tz)
    {
        DateTime utc = DateTime.UnixEpoch.AddTicks(micros * 10);
        foreach (Line line in Texts(rules).Select(Read).Where(l => l.Name == "EXDATE"))
        {
            string clock = $"{(Floats(tz) ? utc : Clock(utc, ZoneOf(line.Of("TZID") ?? tz))):yyyyMMdd'T'HHmmss}";
            if (line.Value.Split(',').Select(v => v.Trim()).Any(v => v == $"{utc:yyyyMMdd'T'HHmmss'Z'}" || v == clock || v == clock[..8])) return true;
        }
        return false;
    }

    /// <summary>The appointment that Outlook shows on a changed date.</summary>
    private static AppointmentRecord On(AppointmentRecord series, AppointmentException x)
    {
        AppointmentRecord a = series.Copy();
        (a.Recurrence, a.Exceptions, a.DeletedOccurrences) = (null, Array.Empty<AppointmentException>(), Array.Empty<RecurrenceInstanceId>());
        a.StartUtc = x.NewStartUtc ?? x.OriginalInstance.OriginalStartUtc; a.EndUtc = x.NewEndUtc ?? a.StartUtc + (series.EndUtc - series.StartUtc);
        a.IsAllDay = x.IsAllDay ?? a.IsAllDay; a.Subject = x.Subject ?? a.Subject; a.Location = x.Location ?? a.Location;
        if (x.Body is not null) (a.Body, a.BodyHtml) = (x.Body, x.BodyHtml);
        a.BusyStatus = x.BusyStatus ?? a.BusyStatus; a.Importance = x.Importance ?? a.Importance; a.Sequence = x.Sequence;
        a.ReminderSet = x.ReminderSet ?? a.ReminderSet; a.ReminderMinutesBefore = x.ReminderMinutesBefore ?? a.ReminderMinutesBefore; a.ReminderSignalUtc = null;
        a.IsMeetingDate = series.Attendees.Count > 0; a.Attendees = x.Attendees ?? a.Attendees; a.Answer = x.Answer ?? a.Answer; a.Organizer = x.Organizer ?? a.Organizer; a.WasSent |= x.WasSent; if (x.HasFiles is not null) a.Attachments = x.Attachments;
        a.NoCounterProposal = x.NoCounterProposal ?? a.NoCounterProposal;
        a.Kept = [.. x.Kept, .. a.Kept.Where(v => !x.Kept.Any(o => o.Key == v.Key))];
        // Outlook keeps the minutes of a reminder that is off.
        if (x.IsCancelled is { } off) (a.IsCancelled, a.ReminderDone, a.ReminderSet) = (off, off, off ? x.ReminderMinutesBefore is not null : x.ReminderSet ?? false);
        // A series has one stamp for all its dates.
        a.CreatedUtc = a.ModifiedUtc = null;
        return a;
    }

    /// <summary>A time that a reminder was put off to is in no item. One without a date, from before the reminder of a single item, says nothing.</summary>
    private static bool PutOffIsGone(RawEvent row, IReadOnlyList<AppointmentRecord> items) => Snoozes(row.Properties, row.AlarmLastAck).Any(s => (s.At is not null || row.Recurrence.Count > 0 || items.Any(i => !i.ReminderSet || i.StartUtc - i.ReminderLead < s.To))
        && !items.Any(i => i.ReminderSignalUtc == s.To || i.UserFields.Any(f => f.Value.Contains($"{s.To:yyyyMMdd'T'HHmmss'Z'}", StringComparison.Ordinal))));

    private static List<string>? Event(Item? i, RawEvent e, RawEvent parent, bool repeats, IReadOnlySet<string> said, IReadOnlySet<string> user, bool sent, bool noDate = false)
    {
        if (i is null) return new();
        bool changed = e != parent, day = ((e.Flags ?? 0) & 8) != 0;
        Row row = Row.Of(e);
        Shared(i, changed && i["3007"] is null && i["3008"] is null ? row with { Created = null, Modified = null } : row, true, said);

        DateTime? start = Moment(e.EventStart, e.EventStartTz), end = Moment(e.EventEnd, e.EventEndTz ?? e.EventStartTz) ?? start, from = i.Time("P820D"), to = i.Time("P820E");
        i.Need(i["P8215"] == (day ? "1" : "0") || repeats, "all day");
        if (e.EventStart is null) i.Need(said.Contains("event-start-substituted") || !day, "DTSTART");
        else if (day)
        {
            TimeZoneInfo? zone = NoZone(e.EventStartTz) ? TimeZoneInfo.Local : ZoneOf(e.EventStartTz) ?? TimeZoneInfo.Local;
            DateTime Day(long micros) => NoZone(e.EventStartTz) || ZoneOf(e.EventStartTz) is null ? DateTime.UnixEpoch.AddTicks(micros * 10).Date : Clock(DateTime.UnixEpoch.AddTicks(micros * 10), zone).Date;
            DateTime first = Day(e.EventStart.Value), last = e.EventEnd is { } z && Day(z) > first ? Day(z) : first.AddDays(1);
            if (i["clock length"] is not null) i.Need(i.Number("clock length") == (last - first).TotalMinutes, "DTEND");
            else if (!repeats)
            {
                i.Need(from is { } f && Clock(f, zone).Date == first, "DTSTART");
                i.Need(to is { } t && Clock(t, zone).Date == last, "DTEND");
            }
        }
        else if (start is { } s && end is { } t)
        {
            bool backwards = t < s;
            if (backwards) { i.Need(i.Mentions($"{t:yyyy-MM-dd HH:mm:ss}"), "DTEND"); t = s; }
            if (!repeats)
            {
                i.Need(Same(from, s), "DTSTART");
                i.Need(Same(to, t), "DTEND");
            }
            else
            {
                DateTime clock = Clock(s, ZoneOf(e.EventStartTz)), until = Clock(t, ZoneOf(e.EventStartTz));
                bool series = i["clock start"] is not null;
                // Without a zone it is what the clock counts, unless the clock skips the start.
                TimeSpan? counts = NoZone(e.EventStartTz) && NoZone(e.EventEndTz ?? e.EventStartTz) && !backwards && e.EventEnd is { } z && clock.Ticks == DateTime.UnixEpoch.AddTicks(e.EventStart!.Value * 10).Ticks ? TimeSpan.FromMicroseconds(z - e.EventStart.Value) : null;
                i.Need(series ? i.Number("clock start") * 60 == Seconds(clock.TimeOfDay) || i.Mentions($"{clock:HH:mm:ss}") : from is { } f && (Seconds(Clock(f, ZoneOf(e.EventStartTz)).TimeOfDay) == Seconds(clock.TimeOfDay) || Texts(e.Recurrence).Any(l => Read(l).Name == "RDATE")), "DTSTART");   // an extra date has a time of its own, which is looked at with the dates
                i.Need(series ? i.Number("clock length") * 60 == Seconds(counts ?? t - s) || i.Mentions($"{until:HH:mm:ss}") : to - from is { } length && (Seconds(length) == Seconds(t - s) || counts is { } own && Same(to, CalendarEventMapper.LocalToUtc(Clock(from!.Value, TimeZoneInfo.Local) + own, TimeZoneInfo.Local))), "DTEND");
            }
            if (NoZone(e.EventStartTz)) i.Need(i.In("Time zone", Floats(e.EventStartTz) ? "floating" : e.EventStartTz!), "a time without a zone");
            else if (e.EventEnd is not null && e.EventEndTz is { } until0 && Floats(until0)) i.Need(i.In("Time zone of the end", "floating"), "a time without a zone");
            // The rules of a zone in the text can begin after the event.
            if (!Floats(e.EventStartTz) && !(said.Contains("timezone-unresolved") && e.EventStartTz!.StartsWith("BEGIN", NoCase))) i.Need(ZoneOf(e.EventStartTz) is { } zone ? from is { } f0 && i.Number("offset at start") == (long)zone.GetUtcOffset(DateTime.SpecifyKind(f0, DateTimeKind.Utc)).TotalMinutes : said.Contains("timezone-unresolved"), "TZID");
        }

        string? cancelled = e.IcalStatus ?? e.Properties.Where(p => p.Key.Equals("STATUS", NoCase) && p.Value is not null).Select(p => Encoding.UTF8.GetString(p.Value!)).FirstOrDefault();
        bool single = repeats && i["clock start"] is null && from is not null;
        List<DateTime> moments = Reminders(i, row, parent.AlarmLastAck, single ? from : start, single ? to : end < start ? start : end, repeats, cancelled?.Equals("CANCELLED", NoCase) == true || changed || noDate,
            (lead, fire) => (lead is { } l && i.Number("C8501") * 60 == Seconds(l)) || (!repeats && Same(i.Time("C8560"), fire)), day ? null : e.EventStartTz, day ? null : e.EventEndTz ?? e.EventStartTz, single);
        if (!repeats && !changed && i["C8503"] == "1")
            i.Need(moments.Concat(Snoozes(e.Properties, e.AlarmLastAck).Select(s => s.To)).Any(m => Same(i.Time("C8560"), m)), "TRIGGER");
        if (!repeats && !changed)
            foreach (var (at, put) in Snoozes(e.Properties, e.AlarmLastAck))
                if (at is null && i["C8503"] == "1" && i.Time("P820D") - TimeSpan.FromMinutes(i.Number("C8501")) < put) i.Need(Same(i.Time("C8560"), put), "X-MOZ-SNOOZE-TIME");

        People(i, Texts(e.Attendees).Select(Read).ToList());
        var asked = Invited(e, user);
        string? Is(string key, long? value) => i[key] == value?.ToString(CultureInfo.InvariantCulture) || Kept(e.Properties).Concat(Kept(parent.Properties)).Any(v => KeptItemValues.NameOf(v) == key && ItemReadback.TextOf(v) == i[key]) ? null : key;
        long state = (asked.Guests ? asked.Answer is null ? 1 : 3 : 0) + (cancelled?.Equals("CANCELLED", NoCase) == true ? 4 : 0);
        i.Need((Is("P8217", state == 0 ? null : state) ?? Is("P8218", asked is { Guests: true, Led: true } ? asked.Answer ?? 1 : null) ?? Is("P8207", asked.Answer == 0 ? 9 : null)
            ?? Is("P8229", asked is { Guests: true, Answer: null } && sent ? 1 : null)) is null, "whose meeting it is");
        return i.Missing;
    }

    /// <summary>
    /// Whether there are guests and an organizer, what the user answered (as Outlook counts it: 0 for no guest, and null when
    /// nobody else organizes the meeting), and whether the user has sent the invitations.
    /// </summary>
    private static (bool Guests, bool Led, int? Answer, bool Sent) Invited(RawEvent e, IReadOnlySet<string> user)
    {
        List<Line> lines = Texts(e.Attendees).Select(Read).ToList();
        Line? lead = lines.Find(l => l.Name == "ORGANIZER");
        string leader = lead is null ? "" : Mail(lead);
        var guests = lines.Where(l => l.Name == "ATTENDEE").Select(l => (Mail: Mail(l), Name: l.Of("CN")?.Trim(), Said: (l.Of("PARTSTAT") ?? "").Trim().ToUpperInvariant() switch { "TENTATIVE" => 2, "ACCEPTED" => 3, "DECLINED" => 4, _ => 5 }))
            .Where(g => g.Mail.Length > 0 ? !g.Mail.Equals(leader, NoCase) : g.Name is { Length: > 0 }).ToList();
        guests = guests.Where((g, at) => g.Mail.Length == 0 || guests.FindIndex(o => o.Mail.Equals(g.Mail, NoCase)) == at).ToList();      // a person that is there twice counts once
        bool others = guests.Count > 0 && leader.Length > 0 && user.Count > 0 && !user.Contains(leader), told = e.Properties.Exists(p => p.Key.Equals("X-MOZ-SEND-INVITATIONS", NoCase) && p.Value is not null && Encoding.UTF8.GetString(p.Value).Equals("TRUE", NoCase));
        return (guests.Count > 0, lead is not null && (leader.Length > 0 || !string.IsNullOrWhiteSpace(lead.Of("CN"))), others ? guests.Where(g => user.Contains(g.Mail)).Select(g => g.Said).OrderBy(s => s == 5).DefaultIfEmpty(0).First() : null,
            !others && guests.Count > 0 && (told || guests.Exists(g => g.Said != 5)));
    }

    private static string Mail(Line l)
    {
        string v = l.Value.Trim();
        if (v.StartsWith("mailto:", NoCase)) v = Uri.UnescapeDataString(v[7..]).Trim() is var a && a.Contains('@') ? a : "";
        else if (!Regex.IsMatch(v, "^[^:/]+@[^:/]+$")) v = "";
        return v.Length > 0 ? v : l.Of("EMAIL") ?? "";
    }

    private static void People(Item i, List<Line> lines)
    {
        var rows = i.All("person ").ToList();
        string leader = lines.Where(l => l.Name == "ORGANIZER").Select(Mail).FirstOrDefault() ?? "";
        foreach (Line l in lines)
        {
            string mail = Mail(l), value = l.Value.Trim(), name = l.Of("CN") is { Length: > 0 } cn ? cn : mail;
            bool nothing = value is "" || value.Equals("mailto:", NoCase);
            if (l.Name == "ATTENDEE" && mail.Length == 0 && name.Trim().Length > 0) i.Need(rows.Contains(Row(l, name, "")), l.Name0);      // also when the line is kept
            if (i.Has(l.Whole) || (nothing && name.Length == 0 && l.Parameters.Count == 0)) continue;       // kept as it is written
            bool organizer = l.Name == "ORGANIZER", leads = organizer || (mail.Length > 0 && mail.Equals(leader, NoCase));
            string role = (l.Of("ROLE") ?? "").ToUpperInvariant(), kind = (l.Of("CUTYPE") ?? "").ToUpperInvariant(), answer = (l.Of("PARTSTAT") ?? "").ToUpperInvariant();
            // What a row of Outlook, or its place as the organizer, says.
            bool said = (role is "" or "REQ-PARTICIPANT" || (role == "OPT-PARTICIPANT" && !leads) || (role == "CHAIR" && leads)) && kind is "" or "INDIVIDUAL" or "ROOM" or "RESOURCE" && !(leads && kind is "ROOM" or "RESOURCE")
                && (answer is "" or "ACCEPTED" || (!leads && answer is "DECLINED" or "TENTATIVE" or "NEEDS-ACTION")) && !(organizer && role + kind + answer is not ("" or "CHAIR" or "ACCEPTED" or "CHAIRACCEPTED" or "INDIVIDUAL" or "INDIVIDUALACCEPTED" or "CHAIRINDIVIDUALACCEPTED" or "CHAIRINDIVIDUAL"))
                && l.Parameters.All(p => p.Value.Length == 0 || p.Key is "CN" or "ROLE" or "CUTYPE" or "PARTSTAT" || (p.Key == "RSVP" && p.Value.Equals("FALSE", NoCase)) || (p.Key == "X-NUM-GUESTS" && p.Value == "0") || (p.Key == "EMAIL" && value.Equals("mailto:" + p.Value, NoCase)));
            if (!said) i.Need(false, l.Name0 + " parameter");
            if (mail.Length == 0) i.Need(nothing && (organizer ? i["0042"] == name || i.Has(name) : rows.Contains(Row(l, name, ""))), l.Name0);
            else if (leads) i.Need(rows.Contains($"{name.Trim()}|{mail}|1|0|organizer") || (l.Of("CN") is null && rows.Exists(r => r.EndsWith($"|{mail}|1|0|organizer", StringComparison.Ordinal)))
                || i.Has(name == mail ? mail : $"{name.Trim()} <{mail}>") || (l.Of("CN") is null && i.Mentions($"<{mail}>")), l.Name0);
            else i.Need(rows.Contains(Row(l, name, mail)), l.Name0);
        }

        static string Row(Line l, string name, string mail) => $"{name.Trim()}|{mail}|{((l.Of("CUTYPE") ?? "").ToUpperInvariant() is "ROOM" or "RESOURCE" ? 3 : (l.Of("ROLE") ?? "").ToUpperInvariant() is "OPT-PARTICIPANT" or "NON-PARTICIPANT" ? 2 : 1)}|"
            + (l.Of("PARTSTAT") ?? "").ToUpperInvariant() switch { "TENTATIVE" => 2, "ACCEPTED" => 3, "DECLINED" => 4, _ => 0 } + "|";
    }
}
