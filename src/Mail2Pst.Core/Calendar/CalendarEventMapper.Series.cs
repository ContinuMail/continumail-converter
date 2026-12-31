// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;

namespace Mail2Pst.Core.Calendar;

public static partial class CalendarEventMapper
{
    /// <summary>
    /// Writes a repeated event as what Outlook can show: usually one series with its deleted and changed dates. A rule
    /// that Outlook does not have becomes several items with the same dates, and so does a changed date that differs in
    /// something that Outlook keeps for the whole series.
    /// </summary>
    private static AppointmentRecord? ApplyRecurrence(AppointmentRecord master, RawEvent row, RawEventGroup group, ForwardWarnings w, IReadOnlySet<string>? user)
    {
        TimeZoneInfo zone = master.TimeZone ?? TimeZoneInfo.Utc;
        // A whole day begins at 00:00, also where the clock skips that hour.
        DateTime Local(DateTime utc) => DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(utc, zone) is var clock && master.IsAllDay ? clock.Date : clock, DateTimeKind.Unspecified);
        DateTime start = Local(master.StartUtc), end = Local(master.EndUtc);
        var lines = row.Recurrence.Select(s => s.IcalString).OfType<string>().Where(s => s.Trim().Length > 0).ToList();
        IanaZone? real = master.IsAllDay ? null : IanaZone.Of(row.EventStartTz, zone, master.StartUtc);
        // Without a zone Thunderbird gives each date the hours that the clock counts from the start to the end, and with one those that pass in the first date.
        bool floats = !master.IsAllDay && TimeZoneResolver.Resolve(row.EventStartTz).IsFloating, counts = floats && TimeZoneResolver.Resolve(row.EventEndTz ?? row.EventStartTz).IsFloating && row.EventEnd > row.EventStart
            && start.Ticks == DateTime.UnixEpoch.AddTicks(row.EventStart!.Value * 10).Ticks;     // else the clock skips the start
        TimeSpan length = counts ? TimeSpan.FromMicroseconds(row.EventEnd!.Value - row.EventStart!.Value) : master.EndUtc - master.StartUtc;
        bool otherTimes = real is not null && !real.CanCompare(master.StartUtc);
        RecurrencePlan plan = RecurrencePlanner.Plan(real is null ? lines : lines.Select(real.Line).ToList(), start, zone, master.IsAllDay)
            ?? new(new[] { new RecurrencePiece(null, start, Array.Empty<DateTime>(), master.IsAllDay) }, new HashSet<DateTime>(), false, false);
        if (plan.Unread) w.Warn("recurrence-parse-failed", $"event '{master.Subject}': a repeat rule or date could not be read");

        var items = new List<(RecurrencePiece Piece, AppointmentRecord Item, List<RecurrenceInstanceId> Deleted, List<AppointmentException> Changed)>();
        foreach (RecurrencePiece piece in plan.Pieces)
        {
            AppointmentRecord item = master.Copy();
            item.IsAllDay = piece.AllDay;
            item.StartUtc = LocalToUtc(piece.Start, zone);
            item.Recurrence = piece.Spec;
            SetEnd(item);
            if (piece.Spec is { } spec) spec.FirstStartUtc = item.StartUtc;
            if (items.Count > 0) item.GlobalObjectId = null;   // it stands for one event
            items.Add((piece, item, piece.Deleted.Select(d => Instance(d + piece.Start.TimeOfDay)).ToList(), new()));
        }

        // Each changed date is a whole event in Thunderbird. A field that it does not have is empty, not that of the series.
        var single = new List<AppointmentRecord>(); var own = new HashSet<AppointmentRecord>(); var seen = new HashSet<(DateTime, bool)>(); int apart = 0; bool sent = false; var ofDates = new List<(DateTime Day, UserField Field)>();
        var dated = new List<(AppointmentRecord Item, RawEvent Row)>(); var marks = new Dictionary<string, ItemMark>();
        foreach (RawEvent o in group.Overrides.Where(o => o.RecurrenceId is not null))
        {
            bool dateOnly = TimeZoneResolver.Resolve(o.RecurrenceIdTz).IsFloating && master.IsAllDay;
            DateTime time = dateOnly ? PrTime.FromMicros(o.RecurrenceId)!.Value.UtcDateTime : ClockOf(Instant(o.RecurrenceId, o.RecurrenceIdTz)!.Value);
            if (plan.IsExcluded(time) || !seen.Add((time, dateOnly))) continue;   // Thunderbird does not show it either
            AppointmentRecord changed = MapOne(o, row, w, user);
            if (master.Attendees.Count == 0) Alone(changed);   // else the series shows who the organizer is
            sent |= changed.WasSent;
            dated.Add((changed, o));
            int at = items.FindIndex(i => i.Piece.Shows(time));
            if (at < 0) { Alone(changed); single.Add(changed); apart++; continue; }
            var (piece, item, deleted, exceptions) = items[at];
            if (piece.Spec is null) { Alone(changed); items[at] = (piece, changed, deleted, exceptions); own.Add(changed); }
            else if (Difference(master, row, changed, o, Instance(time)) is { } difference && SeriesSize.Of(difference) <= SeriesSize.Part / 2)
            {
                exceptions.Add(difference);
                // A date has no fields of its own, so the series names the date.
                HashSet<string> other = changed.UserFields.Except(master.UserFields).Select(f => f.Name).ToHashSet();
                IEnumerable<UserField> named = changed.UserFields.Where(f => other.Contains(f.Name));     // all of that name, or nobody knows which ones of the series it still has
                if (difference.IsCancelled == false && !changed.UserFields.Any(f => f.Name == "Status")) named = named.Append(new("Status", "Not cancelled"));     // the series says "Cancelled"
                List<UserField> onDate = named.Select(f => new UserField($"{f.Name} on {time:yyyy-MM-dd}", f.Value)).ToList();
                item.UserFields = item.UserFields.Concat(onDate).ToList();
                ofDates.AddRange(onDate.Select(f => (time.Date, f)));
                ItemMark mark = changed.Mark! with { Uid = "", Answered = PrTime.FromMicros(o.AlarmLastAck)?.UtcDateTime, Said = [.. changed.Mark!.Said, .. CalendarExtras.SnoozeLines(o.Properties)] };
                if (mark.ToString() != (master.Mark! with { Uid = "", Answered = null }).ToString()) marks.TryAdd(ItemMark.DayOf(time), mark);
            }
            else { Alone(changed); deleted.Add(Instance(time)); single.Add(changed); apart++; }
        }
        void Alone(AppointmentRecord date)
        {
            List<UserField> fields = date.UserFields.ToList();
            if (!AddLoneOrganizer(fields, date.Organizer, date.Attendees)) return;
            date.UserFields = fields;
            w.Warn("values-in-user-fields", $"event '{date.Subject}': values that Outlook has no field for are in user-defined fields", Reporting.IssueOrigin.Destination);
        }

        // The dates for which Windows has other rules get the right time as appointments of their own.
        if (real is not null)
            foreach (var (piece, item, deleted, exceptions) in items.Where(i => !own.Contains(i.Item)).ToList())
            {
                if (piece.Spec is not { } spec) { Move(item, real.Utc(piece.Start)); continue; }
                var gone = deleted.Concat(exceptions.Select(x => x.OriginalInstance)).Select(d => d.OriginalStartUtc).ToHashSet();
                var wrong = DatesOf(piece, spec).Where(t => !gone.Contains(t)).Select(t => (Shown: t, Real: real.Utc(Local(t)))).Where(t => t.Shown != t.Real).Take(MaxMoved + 1).ToList();
                if (otherTimes || wrong.Count > MaxMoved || wrong.Exists(t => !IanaZone.IsKnown(t.Shown))) otherTimes = true;
                if (wrong.Count > MaxMoved) continue;
                foreach (var (shown, right) in wrong.Where(t => IanaZone.IsKnown(t.Shown)))
                {
                    AppointmentRecord one = item.Copy();
                    (one.Recurrence, one.GlobalObjectId) = (null, null);
                    Move(one, right);
                    deleted.Add(Instance(Local(shown)));
                    items.Add((new(null, Local(right), Array.Empty<DateTime>(), false), one, new(), new()));
                }
            }
        foreach (var (_, item, deleted, exceptions) in items) if (item.Recurrence is not null) { item.DeletedOccurrences = deleted; item.Exceptions = exceptions; }

        // A reminder at a fixed time comes once, so it goes to the date that it belongs to: the first one after it.
        if (!master.IsCancelled && CalendarExtras.FixedTimes(row.Alarms).Where(t => !(PrTime.FromMicros(row.AlarmLastAck)?.UtcDateTime >= t)).Order().Cast<DateTime?>().FirstOrDefault() is { } once)
        {
            w.Warn("reminder-at-fixed-time", $"event '{master.Subject}': a reminder at a fixed time is not one of every date");
            if (!master.ReminderSet) Remind(once);
        }

        TurnBackOnTheClock();
        DivideLarge();
        foreach (var (piece, item, deleted, exceptions) in items) if ((item.ReminderSet || exceptions.Exists(x => x.ReminderSet == true)) && !own.Contains(item)) SetNextReminder(piece, item, deleted, exceptions);

        CountMovedReminders();
        var all = items.Select(i => i.Item).Concat(single).ToList();
        MeetingOwner.ShareSent(all, sent);
        if (all.Count == 0) { w.Warn("event-without-dates", $"event '{master.Subject}': every date was taken out"); return null; }
        // The times of a series are whole minutes in Outlook.
        if ((start.Ticks % TimeSpan.TicksPerMinute | end.Ticks % TimeSpan.TicksPerMinute | (master.ReminderSet ? master.ReminderLead.Ticks % TimeSpan.TicksPerMinute : 0)) != 0 && items.Exists(i => i.Item.Recurrence is not null))
        {
            w.Warn("seconds-rounded", $"event '{master.Subject}': the times of a series have no seconds in Outlook");
            foreach (AppointmentRecord item in items.Select(i => i.Item).Where(i => i.Recurrence is not null))
                item.UserFields = item.UserFields.Concat(new UserField[] { new("Exact start", $"{start:yyyy-MM-dd HH:mm:ss}"), new("Exact end", $"{end:yyyy-MM-dd HH:mm:ss}") }).ToList();
        }
        if (plan.CutShort) w.Warn("recurrence-cut-short", $"event '{master.Subject}': the repeat rule has no counterpart in Outlook, and later dates are missing");
        else if (plan.EndAdded) w.Warn("recurrence-end-added", $"event '{master.Subject}': the repeat rule has no counterpart in Outlook, so the series ends in the far future");
        // Only the start is without a zone.
        if (floats && !counts && items.Exists(i => i.Item.Recurrence is not null || i.Item.StartUtc != master.StartUtc) && end - start != master.EndUtc - master.StartUtc) otherTimes = true;
        // Thunderbird gives the first date the length that it has on the clock of the others. As an item of its own it keeps the end that it says.
        if (!master.IsAllDay && items.Exists(i => !own.Contains(i.Item) && i.Item.Recurrence is null && i.Item.StartUtc == master.StartUtc) && EndOf(master.StartUtc) != master.EndUtc) otherTimes = true;
        if (otherTimes) w.Warn("series-zone-differs", $"event '{master.Subject}': the time zone has other rules in Windows, so some dates have another time in Outlook");
        if (items.Count > 1 && !CalendarExtras.IsStandIn(row.Properties)) w.Warn("recurrence-split", $"event '{master.Subject}': the repeat rule needs {items.Count} Outlook items", Reporting.IssueOrigin.Destination);
        if (apart > 0) w.Warn("occurrence-separate", $"event '{master.Subject}': {apart} changed dates became appointments of their own", Reporting.IssueOrigin.Destination);
        AppointmentRecord main = items.Select(i => i.Item).FirstOrDefault(i => i.Recurrence is not null) ?? all[0];
        main.GlobalObjectId = master.GlobalObjectId;
        main.Others = all.Where(i => i != main).ToList();
        foreach (AppointmentRecord other in main.Others) other.GlobalObjectId = null;
        var rest = CalendarExtras.OtherSnoozes(row.Properties, row.AlarmLastAck, all.Select(i => i.ReminderSignalUtc));
        rest.AddRange(RecurrencePlanner.NotShown(lines, plan).Select(l => new UserField("Repeat rule", l)));
        if (rest.Count > 0)
        {
            main.UserFields = main.UserFields.Concat(rest).ToList();
            if (!plan.Unread && !plan.CutShort && !plan.EndAdded) w.Warn("values-in-user-fields", $"event '{master.Subject}': values that Outlook has no field for are in user-defined fields", Reporting.IssueOrigin.Destination);
        }
        // For the way back: which dates these items are. A time that was moved to the clock of Windows does not say it.
        {
            string? DateOf(AppointmentRecord item) => dated.Find(d => d.Item == item).Row is { } r ? ItemMark.TimeOf(r.RecurrenceId, r.RecurrenceIdTz, master.IsAllDay) : null;
            // Every date was changed, so no item shows the series.
            bool unseen = real is null && DateOf(main) is not null && lines.Count > 0 && !CalendarExtras.IsStandIn(row.Properties), parts = unseen || real is null && main.IsAllDay == master.IsAllDay && DateOf(main) is null;
            for (int i = 0; i < all.Count; i++) all[i].Mark = all[i].Mark! with { Date = DateOf(all[i]), Part = parts ? i + 1 : 0, Parts = parts ? all.Count : 0, Dates = all[i].Recurrence is null ? all[i].Mark!.Dates : all.Count(a => a.Recurrence is not null) < 2 ? marks : marks.Where(m => all[i].Exceptions.Any(x => ItemMark.DayOf(x.OriginalInstance.OriginalStartLocal) == m.Key)).ToDictionary() };
            string? begins = ItemMark.TimeOf(row.EventStart, row.EventStartTz, master.IsAllDay);
            List<string> rules = lines.Select(l => IcalParseSupport.UnfoldIcalLines(l).Trim()).ToList();
            if (unseen) main.Mark = main.Mark! with { Series = master.Mark!.Unseen(CalendarExtras.Lines(row.Title, row.TimeCreated, row.LastModified, row.AlarmLastAck,
                [("STATUS", row.IcalStatus), ("PRIORITY", row.Priority?.ToString(CultureInfo.InvariantCulture)), ("CLASS", row.Privacy)],
                row.Properties, row.Parameters, [.. row.Attendees, .. row.Attachments, .. row.Relations], row.Alarms), rules, begins, ItemMark.TimeOf(row.EventEnd, row.EventEndTz ?? row.EventStartTz, master.IsAllDay)) };
            else if (parts) main.Mark = main.Mark! with { Start = begins, Rules = rules };
            main.Mark = CalendarExtras.Noted(main.Mark!, main.ReminderSignalUtc, rest);
        }
        return main;

        DateTime ClockOf(DateTime utc) => real?.Clock(utc) ?? RecurrencePlanner.ClockOf(utc, start, zone);
        void Move(AppointmentRecord item, DateTime to) => (item.StartUtc, item.EndUtc) = (to, to == master.StartUtc ? master.EndUtc : real.Utc(real.Clock(to) + (master.EndUtc - master.StartUtc)));

        // Outlook keeps one time for a series: that of the next reminder.
        void SetNextReminder(RecurrencePiece piece, AppointmentRecord item, List<RecurrenceInstanceId> deleted, List<AppointmentException> exceptions)
        {
            DateTime? answered = PrTime.FromMicros(row.AlarmLastAck)?.UtcDateTime;
            TimeSpan lead = item.ReminderLead;
            bool rings = item.ReminderSet && !item.IsCancelled;     // one date of a cancelled series can still take place
            var gone = deleted.Concat(exceptions.Select(x => x.OriginalInstance)).Select(d => d.OriginalStartUtc).ToHashSet();
            // Thunderbird puts off the reminder of one date, and it never comes earlier for that.
            var later = new Dictionary<DateTime, DateTime>();
            foreach (var (at, to) in CalendarExtras.Snoozes(row.Properties)) if (at is { } micros) later[LocalToUtc(TimeZoneResolver.Resolve(row.EventStartTz).IsFloating ? DateTime.UnixEpoch.AddTicks(micros * 10) : ClockOf(DateTime.UnixEpoch.AddTicks(micros * 10)), zone)] = to;
            DateTime Put(DateTime date, DateTime fire) => later.TryGetValue(date, out DateTime to) && to > fire ? to : fire;
            IEnumerable<DateTime> dates = !rings ? Array.Empty<DateTime>() : piece.Spec is not { } spec ? new[] { item.StartUtc } : DatesOf(piece, spec).Where(t => !gone.Contains(t));
            var fires = dates.Where(t => !later.ContainsKey(t)).Select(t => t - lead);
            var moved = rings ? later.Keys.Where(t => !gone.Contains(t) && (piece.Spec is null ? t == item.StartUtc : piece.Shows(Local(t)))).Select(t => Put(t, t - lead)) : Array.Empty<DateTime>();
            var changed = exceptions.Where(x => x.ReminderSet ?? rings).Select(x => Put(x.OriginalInstance.OriginalStartUtc, x.NewStartUtc!.Value - (x.ReminderLead ?? (x.ReminderMinutesBefore is { } m ? TimeSpan.FromMinutes(m) : lead))));
            DateTime First(Func<DateTime, bool> of) => fires.Where(of).Take(1).Concat(changed.Where(of)).Concat(moved.Where(of)).DefaultIfEmpty().Min();
            // Outlook 16 has the next one that is still to come. One of a date long ago makes it switch off the reminder of the whole series.
            DateTime next = First(t => Open(t) && t > UtcNow), open = First(Open);
            if (next == default) next = open;
            if (item.ReminderSet) item.ReminderDone = next == default || !rings;
            item.ReminderSignalUtc = next == default || rings && next == item.StartUtc.AddMinutes(-item.ReminderMinutesBefore) ? null : next;
            bool Open(DateTime t) => answered is not { } last || t > last;
        }

        // Outlook has one number of minutes for the series. Thunderbird goes back on the clock, and that can have changed in between.
        Func<DateTime, DateTime>? RightTime(AppointmentRecord item) => !item.ReminderSet || item.IsCancelled ? null : CalendarExtras.OfDates(row.Alarms, item.ReminderLead, master.EndUtc - master.StartUtc, EndOf,
            item.IsAllDay ? null : row.EventStartTz, item.IsAllDay ? null : row.EventEndTz ?? row.EventStartTz);

        List<DateTime> MovedReminders(RecurrencePiece piece, AppointmentRecord item, List<RecurrenceInstanceId> deleted, List<AppointmentException> exceptions)
        {
            if (piece.Spec is not { } spec || RightTime(item) is not { } right) return new();
            DateTime? answered = PrTime.FromMicros(row.AlarmLastAck)?.UtcDateTime;
            var gone = deleted.Concat(exceptions.Select(x => x.OriginalInstance)).Select(d => d.OriginalStartUtc).ToHashSet();
            return DatesOf(piece, spec).Where(t => !gone.Contains(t) && right(t) is var fire && fire != t - item.ReminderLead && fire > UtcNow && !(answered >= fire)).ToList();
        }

        // A single date has its own minutes, and so has each date of a series after a change of the clock.
        void TurnBackOnTheClock()
        {
            foreach (var (piece, item, deleted, exceptions) in items.Where(i => !own.Contains(i.Item)))
            {
                if (RightTime(item) is not { } right) continue;
                if (piece.Spec is not { } spec)
                {
                    item.ReminderLead = item.StartUtc - right(item.StartUtc);
                    item.ReminderMinutesBefore = Math.Max(0, (int)Math.Round(item.ReminderLead.TotalMinutes));
                    continue;
                }
                if (start.Second != 0 || end.Second != 0) continue;
                foreach (DateTime date in MovedReminders(piece, item, deleted, exceptions).Where((d, i) => i < MaxReminders || d <= UtcNow.AddYears(ReminderYears)))
                {
                    TimeSpan lead = date - right(date);
                    if (lead < TimeSpan.Zero) continue;
                    exceptions.Add(new() { OriginalInstance = Instance(Local(date)), NewStartUtc = date, NewEndUtc = EndOf(date), Sequence = master.Sequence,
                        ReminderSet = true, ReminderLead = lead, ReminderMinutesBefore = (int)Math.Round(lead.TotalMinutes) });
                }
                item.Exceptions = exceptions;
            }
        }

        // Outlook shows one date of a series with a large pattern. So that becomes several, one after the other.
        void DivideLarge()
        {
            for (int at = 0; at < items.Count; at++)
            {
                var (piece, item, deleted, exceptions) = items[at];
                if (piece.Spec is not { } spec || own.Contains(item) || SeriesSize.Of(deleted.Count, exceptions) <= SeriesSize.Limit) continue;
                TimeSpan time = piece.Start.TimeOfDay;
                var changed = exceptions.GroupBy(x => x.OriginalInstance.OriginalStartLocal.Date).ToDictionary(g => g.Key, g => g.Sum(SeriesSize.Of));
                HashSet<DateTime> gone = deleted.Select(d => d.OriginalStartLocal.Date).ToHashSet();
                DateTime last = gone.Concat(changed.Keys).Max();
                // Where each part begins. That date gives the series its time and its day of the month.
                var begins = new List<DateTime> { piece.Start.Date };
                int size = SeriesSize.Base, since = 0; DateTime? next = null;     // the first day at which a part can begin after the last date that has a size, and what came since then
                foreach (DateTime d in RecurrencePlanner.OutlookDates(spec, piece.Start.Date, last))
                {
                    int more = changed.GetValueOrDefault(d) + (gone.Contains(d) ? SeriesSize.Deleted : 0);
                    if (!gone.Contains(d) && (spec.DayOfMonth is not { } day || day == d.Day) && (master.IsAllDay || !zone.IsInvalidTime(d + time)) && d != begins[^1]) (next, since) = (d, 0);
                    if (size + more > SeriesSize.Part && next is { } begin) { begins.Add(begin); (size, next) = (SeriesSize.Base + since, null); }
                    size += more; since += more;
                }
                if (begins.Count < 2) continue;
                items.RemoveAt(at);
                for (int i = 0; i < begins.Count; i++)
                {
                    DateTime from = begins[i], to = i + 1 < begins.Count ? begins[i + 1] : DateTime.MaxValue;
                    bool Here(DateTime day) => day >= from && day < to;
                    RecurrenceSpec part = spec.Copy();
                    AppointmentRecord one = item.Copy();
                    one.StartUtc = LocalToUtc(from + time, zone);
                    SetEnd(one);
                    (part.FirstStartLocal, part.FirstStartUtc) = (from + time, one.StartUtc);
                    if (to < DateTime.MaxValue) (part.EndKind, part.LastDay) = (RecurrenceEndKind.Until, RecurrencePlanner.OutlookDates(spec, from, to.AddDays(-1)).Last(d => !gone.Contains(d)));
                    if (part.Count is not null) part.Count = to < DateTime.MaxValue ? null : RecurrencePlanner.OutlookDates(part, from, part.LastDay!.Value).Count();
                    (one.Recurrence, one.UserFields) = (part, item.UserFields.Where(f => !ofDates.Exists(o => o.Field == f && !Here(o.Day))).ToList());
                    var out_ = deleted.Where(d => Here(d.OriginalStartLocal.Date) && !(d.OriginalStartLocal.Date > part.LastDay)).ToList();
                    var other = exceptions.Where(x => Here(x.OriginalInstance.OriginalStartLocal.Date)).ToList();
                    (one.DeletedOccurrences, one.Exceptions) = (out_, other);
                    items.Insert(at + i, (new(part, from + time, out_.Select(d => d.OriginalStartLocal.Date).ToList(), piece.AllDay), one, out_, other));
                }
                at += begins.Count - 1;
            }
        }

        void CountMovedReminders()
        {
            // A known limitation only for dates more than 20 years ahead.
            DateTime far = UtcNow.AddYears(ReminderYears), end = LastSeen(start);     // a part that begins later is not looked at for longer than the whole series
            foreach (var dates in items.Where(i => !own.Contains(i.Item)).SelectMany(i => MovedReminders(i.Piece, i.Item, i.Deleted, i.Changed).Where(t => i.Piece.Spec?.LastDay is not null || Local(t) <= end)).GroupBy(t => t > far))
                w.Warn("reminder-clock-change", $"event '{master.Subject}': the clock changes shortly before {dates.Count()} date{(dates.Count() == 1 ? "" : "s")} of the series from {dates.Min().Year} on, and there Outlook reminds at another time than Thunderbird",
                    dates.Key ? Reporting.IssueOrigin.Destination : Reporting.IssueOrigin.Converter, dates.Count());
        }

        DateTime EndOf(DateTime date) => LocalToUtc(Local(date) + (master.IsAllDay ? end - start : length), zone);    // by the clock, as Outlook does for the other dates

        void SetEnd(AppointmentRecord item)
        {
            item.EndUtc = item.StartUtc == master.StartUtc ? master.EndUtc : master.IsAllDay || counts || item.Recurrence is null ? EndOf(item.StartUtc) : item.StartUtc + length;
            item.ClockLength = counts && item.Recurrence is not null && item.EndUtc - item.StartUtc != length ? length : null;
        }

        // An endless series is looked at for 60 years.
        DateTime LastSeen(DateTime from) => new(Math.Min(Math.Max(from.Year, UtcNow.Year) + 60, 9999), 1, 1);
        IEnumerable<DateTime> DatesOf(RecurrencePiece piece, RecurrenceSpec spec) => RecurrencePlanner.OutlookDates(spec, piece.Start.Date, spec.LastDay ?? LastSeen(piece.Start)).Select(d => LocalToUtc(d + piece.Start.TimeOfDay, zone));

        void Remind(DateTime fire)
        {
            var found = new List<(DateTime Start, Action<TimeSpan> Set)>();
            foreach (var (piece, item, deleted, exceptions) in items.Where(i => !own.Contains(i.Item)))
            {
                if (piece.Spec is not { } spec) { found.Add((item.StartUtc, lead => (item.ReminderSet, item.ReminderLead, item.ReminderMinutesBefore) = (true, lead, (int)Math.Round(lead.TotalMinutes)))); continue; }
                foreach (AppointmentException x in exceptions.Where(x => x.ReminderSet != true && x.IsCancelled != true)) found.Add((x.NewStartUtc!.Value, lead => Set(x, lead)));
                if (start.Second != 0 || end.Second != 0) continue;
                var gone = deleted.Concat(exceptions.Select(x => x.OriginalInstance)).Select(d => d.OriginalStartUtc).ToHashSet();
                if (DatesOf(piece, spec).Where(t => t >= fire && !gone.Contains(t)).Cast<DateTime?>().FirstOrDefault() is not { } date) continue;
                found.Add((date, lead =>
                {
                    var one = new AppointmentException { OriginalInstance = Instance(Local(date)), NewStartUtc = date, NewEndUtc = EndOf(date), Sequence = master.Sequence };
                    Set(one, lead);
                    item.Exceptions = exceptions.Append(one).ToList();
                    exceptions.Add(one);
                }));
            }
            if (found.Where(f => f.Start >= fire).OrderBy(f => f.Start).Select(f => ((DateTime, Action<TimeSpan>)?)f).FirstOrDefault() is { } first) first.Item2(first.Item1 - fire);
            static void Set(AppointmentException x, TimeSpan lead) => (x.ReminderSet, x.ReminderLead, x.ReminderMinutesBefore) = (true, lead, (int)Math.Round(lead.TotalMinutes));
        }

        RecurrenceInstanceId Instance(DateTime local) => new(LocalToUtc(local, zone), local, row.EventStartTz, master.IsAllDay);
    }

    /// <summary>Outlook shows an organizer only with guests.</summary>
    private static bool AddLoneOrganizer(List<UserField> fields, AppointmentAttendee? organizer, IReadOnlyList<AppointmentAttendee> guests)
    {
        if (organizer is null || guests.Count > 0 || fields.Exists(f => f.Name == "Organizer")) return false;
        fields.Add(new("Organizer", organizer.Email.Length > 0 && organizer.Email != organizer.DisplayName ? $"{organizer.DisplayName} <{organizer.Email}>" : organizer.DisplayName));
        return true;
    }

    /// <summary>What a changed date has other than its series. Null when Outlook cannot keep that in the series.</summary>
    private static AppointmentException? Difference(AppointmentRecord a, RawEvent row, AppointmentRecord b, RawEvent other, RecurrenceInstanceId id)
    {
        static string People(params IEnumerable<AppointmentAttendee?> people) => string.Join("\n", people.Select(p => p is null ? "" : $"{p.DisplayName}\t{p.Email}\t{p.Kind}\t{p.Response}"));
        static string Lines(List<RawSideText> l) => string.Join("\n", l.Select(x => x.IcalString?.Trim()).OrderBy(x => x, StringComparer.Ordinal));
        // Outlook 16 keeps the people and files of one date with that date, also when it has none or others than the series.
        bool people = People(a.Attendees) != People(b.Attendees), files = Lines(row.Attachments) != Lines(other.Attachments), days = a.IsAllDay != b.IsAllDay;
        // It shows a meeting on a date whose series has no people, with the organizer, the state and the answer of that date.
        bool first = a.Attendees.Count == 0 && b.Attendees.Count > 0;
        // Somebody without an address who is not on the date comes back there at the next change in Outlook, which knows such a person by the name only.
        static bool Twins(IReadOnlyList<AppointmentAttendee> all) => all.Where(p => p.Email.Length == 0).GroupBy(p => p.DisplayName).Any(g => g.Count() > 1);
        if (people && (Writing.AppointmentWriter.NotOn(b.Attendees, a.Attendees).Any(p => p.Email.Length == 0) || Twins(a.Attendees) || Twins(b.Attendees))) return null;
        bool back = a.IsCancelled && !b.IsCancelled;
        // The date has its own list of people. Any other field that it lacks would seem to be one of the date too.
        bool Replaced(UserField f) => people && f.Name == "Attendee details" || first && b.Organizer is not null && f.Name == "Organizer" || back && f.Name is "Status" or "Title" || days && b.IsAllDay && f.Name == "Time zone" || b.UserFields.Except(a.UserFields).Any(o => o.Name == f.Name);
        if (a.Sensitivity != b.Sensitivity || !a.Categories.SequenceEqual(b.Categories) || !first && People(a.Organizer) != People(b.Organizer) || a.UserFields.Except(b.UserFields).Any(f => !Replaced(f))
            || (b.StartUtc.Ticks % TimeSpan.TicksPerMinute | b.EndUtc.Ticks % TimeSpan.TicksPerMinute) != 0      // a series has whole minutes
            || (days ? !CanMix(a, b) : a.OriginatingTimeZoneId != b.OriginatingTimeZoneId || a.EndTimeZoneId != b.EndTimeZoneId)) return null;
        bool reminds = b.ReminderSet && !b.IsCancelled;     // Thunderbird does not remind of what was cancelled
        string? body = b.Body ?? "", html = b.BodyHtml ?? "";
        bool text = body != (a.Body ?? "") || html != (a.BodyHtml ?? "");
        return new AppointmentException
        {
            OriginalInstance = id, NewStartUtc = b.StartUtc, NewEndUtc = b.EndUtc, CreatedUtc = b.CreatedUtc, ModifiedUtc = b.ModifiedUtc,
            IsAllDay = b.IsAllDay == a.IsAllDay ? null : b.IsAllDay,
            Subject = b.Subject == a.Subject ? null : b.Subject,
            Location = (b.Location ?? "") == (a.Location ?? "") ? null : b.Location ?? "",
            Body = text ? body : null, BodyHtml = text && html.Length > 0 ? html : null,
            BusyStatus = b.BusyStatus == a.BusyStatus ? null : b.BusyStatus,
            Importance = b.Importance == a.Importance ? null : b.Importance,
            ReminderSet = reminds == (a.ReminderSet && !a.IsCancelled) ? null : reminds,
            ReminderMinutesBefore = !b.ReminderSet || (reminds && a.ReminderSet && !a.IsCancelled && a.ReminderMinutesBefore == b.ReminderMinutesBefore) ? null : b.ReminderMinutesBefore,
            ReminderLead = b.ReminderSet ? b.ReminderLead : null, Sequence = b.Sequence,
            IsCancelled = b.IsCancelled == a.IsCancelled ? null : b.IsCancelled, NoCounterProposal = b.NoCounterProposal == a.NoCounterProposal ? null : b.NoCounterProposal,
            Organizer = first ? b.Organizer : null, WasSent = first && b.WasSent, SentUtc = first ? b.SentUtc : null,
            Attendees = people ? b.Attendees : null, Answer = a.Answer == b.Answer ? null : b.Answer, HasFiles = files ? other.Attachments.Count > 0 : null, SourceAttachments = files ? b.SourceAttachments : Array.Empty<RawSideText>(),
            Kept = b.Kept.Where(v => !a.Kept.Any(v.Says)).ToList(),
        };
    }

    /// <summary>
    /// Whether a whole day and a time can be dates of one series. In Outlook 16 a whole day can be in a series of any zone, but it
    /// shows the zone of the series for every time.
    /// </summary>
    private static bool CanMix(AppointmentRecord a, AppointmentRecord b)
    {
        static string Zone(AppointmentRecord r) => ZoneNames.OfWindows(Writing.AppointmentWriter.ResolveWindowsZone(r) ?? TimeZoneInfo.Utc);
        return b.IsAllDay ? Zone(b) == ZoneNames.OfWindows(TimeZoneInfo.Local) : (b.EndTimeZoneId ?? b.OriginatingTimeZoneId) == b.OriginatingTimeZoneId && Zone(b) == Zone(a);
    }
}
