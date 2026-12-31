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

public static class CalendarTaskMapper
{
    /// <summary>The most tasks that an irregular series can become.</summary>
    private const int MaxSingles = 100;

    /// <summary>A task of another zone is worked out date by date for so many years, and at most so many tasks stand for it.</summary>
    private const int ClockYears = 20, MaxClocks = 6;

    public static TaskRecord? Map(RawTodoGroup group, out IReadOnlyList<string> warnings)
    {
        var w = new ForwardWarnings();
        warnings = w;

        RawTodo? master = group.Master;
        if (master is null && group.Overrides.Count == 0) { w.Warn("task-orphan-override", "orphan task override (no master) skipped"); return null; }
        // Changed dates whose series is not there. Each has all that a task needs.
        if (master?.RecurrenceId is not null || master is null)
        {
            w.Warn(master is null ? "task-orphan-override" : "task-misgrouped-override", "task override without its master became a task of its own");
            var alone = group.Overrides.Select(o => MapOne(o, o, w, alone: true)).ToList();
            if (master is not null)
            {
                alone.Insert(0, MapOne(master, master, w, alone: true));
                alone[0].UserFields = alone[0].UserFields.Concat(CalendarExtras.Rules(master.Recurrence)).ToList();
            }
            alone[0].Others = alone.Skip(1).ToList();
            return alone[0];
        }

        bool repeats = master.Recurrence.Count > 0 || group.Overrides.Count > 0;
        TaskRecord t = MapOne(master, master, w, alone: !repeats);
        return repeats ? ApplyRecurrence(t, master, group, w) : t;
    }

    /// <summary>One row without its repeat rule: a task, a series or one changed date of it.</summary>
    /// <param name="alone">No other date of it is there.</param>
    private static TaskRecord MapOne(RawTodo row, RawTodo parent, ForwardWarnings w, bool alone = false)
    {
        string title = row.Title ?? "", item = $"task '{title}'";
        var fields = CalendarExtras.Fields(row.Properties, row.Parameters, row.Relations, "DESCRIPTION", "CATEGORIES", "CLASS", "STATUS", "PRIORITY", "PERCENT-COMPLETE", "SEQUENCE", "COMPLETED", KeptItemValues.Key);
        CalendarExtras.KeepLong("Title", title, fields);
        foreach (string line in row.Attendees.Select(a => a.IcalString?.Trim()).OfType<string>().Where(l => l.Length > 0))
            fields.Add(new(line.StartsWith("ORGANIZER", StringComparison.OrdinalIgnoreCase) ? "Organizer" : "Assigned to", line));
        var t = new TaskRecord
        {
            Subject = title, SourceId = row.Id ?? "", SourceAttachments = row.Attachments,
            Body = PropValue(row, "DESCRIPTION"), BodyHtml = CalendarExtras.Html(row.Parameters), CreatedUtc = CalendarExtras.Stamp(row.TimeCreated, "Created", fields),
            ModifiedUtc = CalendarExtras.Stamp(row.LastModified, "Last-Modified", fields),
        };

        t.Categories = CalendarExtras.Categories(PropValue(row, "CATEGORIES"), fields);
        CalendarExtras.AttachmentDetails(row.Attachments, fields);
        CalendarExtras.KeepOther("Sequence number", PropValue(row, "SEQUENCE"), fields, "0");
        if (row.TodoCompleted is null) CalendarExtras.KeepOther("Completed", PropValue(row, "COMPLETED"), fields);
        if (row.IcalStatus is { } column) CalendarExtras.KeepOther("Status", PropValue(row, "STATUS"), fields, column);
        if (row.Privacy is { } privacy) CalendarExtras.KeepOther("Class", PropValue(row, "CLASS"), fields, privacy);
        int? priority = row.Priority ?? CalendarExtras.Number(PropValue(row, "PRIORITY"));
        CalendarExtras.KeepOther("Priority", PropValue(row, "PRIORITY"), fields, $"{priority}");

        string status = (row.IcalStatus ?? PropValue(row, "STATUS") ?? "").ToUpperInvariant();
        t.Status = status switch
        {
            "COMPLETED"  => TaskStatusKind.Complete,
            "IN-PROCESS" => TaskStatusKind.InProgress,
            "CANCELLED"  => TaskStatusKind.Deferred,
            _            => TaskStatusKind.NotStarted, // NEEDS-ACTION, null, unknown
        };
        if (status == "CANCELLED")
        {
            fields.Add(new("Status", "Cancelled"));
            w.Warn("task-cancelled", $"{item}: was cancelled");
        }
        if (status is not ("" or "NEEDS-ACTION" or "COMPLETED" or "IN-PROCESS" or "CANCELLED")) fields.Add(new("Status", status));

        // PercentComplete — cal_todos.todo_complete when populated; otherwise fall back to the
        // PERCENT-COMPLETE cal_properties row, which is where Thunderbird's storage calendar
        // actually persists it (leaving the column NULL — observed on a real TB 140 profile).
        int percent = row.TodoComplete
            ?? (int.TryParse(PropValue(row, "PERCENT-COMPLETE"), out int pc) ? pc : 0);
        t.PercentComplete = Math.Clamp(percent, 0, 100);

        // Status/percent invariants (Outlook treats these as coupled)
        // To Thunderbird a task with a completion date or 100 % is done, whatever its status says.
        if (t.PercentComplete == 100 || row.TodoCompleted is not null)
        {
            t.Status = TaskStatusKind.Complete;
            if (status is "NEEDS-ACTION" or "IN-PROCESS") fields.Add(new("Status", status));
        }
        // In Outlook "not started" is only for 0 %.
        else if (t.Status == TaskStatusKind.NotStarted && t.PercentComplete > 0)
        {
            t.Status = TaskStatusKind.InProgress;
            if (status == "NEEDS-ACTION") fields.Add(new("Status", status));
        }
        if (t.Status == TaskStatusKind.Complete && t.PercentComplete < 100)
            t.PercentComplete = 100;
        // A finished task has 100 % in Outlook.
        string? said = row.TodoComplete?.ToString(CultureInfo.InvariantCulture) ?? PropValue(row, "PERCENT-COMPLETE");
        if (said is not null) CalendarExtras.KeepOther("Percent complete", said, fields, t.PercentComplete.ToString(CultureInfo.InvariantCulture));
        if (row.TodoComplete is not null) CalendarExtras.KeepOther("Percent complete", PropValue(row, "PERCENT-COMPLETE"), fields, said!);

        // Outlook has only days. The day is the one that Thunderbird shows on this computer.
        t.StartDate     = Day(row.TodoEntry, row.TodoEntryTz, StartTime);
        t.DueDate       = Day(row.TodoDue, row.TodoDueTz, DueTime);
        if (Clock(row.TodoCompleted, "UTC") is { } done)
        {
            t.CompletedDate = new DateTimeOffset(done.Date, TimeSpan.Zero);
            if (done.TimeOfDay != default) fields.Add(new("Completed time", Written(done)));
        }

        // Importance from iCal PRIORITY column
        t.Importance = CalendarExtras.Importance(priority, fields);

        // Sensitivity from CLASS (Privacy column first, then CLASS property)
        var cls = row.Privacy ?? PropValue(row, "CLASS");
        t.Sensitivity = CalendarExtras.Sensitivity(cls, fields);

        // The reminder of a task is a moment in Outlook, so it can come at any time.
        var own = alone ? CalendarExtras.OwnSnooze(row.Properties, row.RecurrenceId, row.AlarmLastAck) : null;
        DateTime? answered = PrTime.FromMicros(parent.AlarmLastAck)?.UtcDateTime, snoozed = alone ? own?.To : CalendarExtras.SnoozedTo(parent.Properties, row.RecurrenceId);
        string? alarm = null;
        if (CalendarExtras.Reminder(row.Alarms, Moment(row.TodoEntry, row.TodoEntryTz) ?? Moment(row.TodoDue, row.TodoDueTz), Moment(row.TodoDue, row.TodoDueTz) ?? Moment(row.TodoEntry, row.TodoEntryTz),
                answered, snoozed, title, fields, w, item, row.TodoEntry is null ? row.TodoDueTz : row.TodoEntryTz, row.TodoDue is null ? row.TodoEntryTz : row.TodoDueTz, parent.Recurrence.Count > 0 ? parent.Alarms : null, oneDate: row.RecurrenceId is not null) is { } reminder)
        {
            alarm = reminder.Text;
            t.ReminderTime = new DateTimeOffset(reminder.Fire, TimeSpan.Zero);
            t.ReminderSet = reminder.Pending && t.Status != TaskStatusKind.Complete && !IsCancelled(row);     // neither program reminds of a finished task
            if (snoozed > reminder.Fire) t.ReminderSnoozedTo = new DateTimeOffset(snoozed.Value, TimeSpan.Zero);
        }
        if (own is not null && t.ReminderSnoozedTo?.UtcDateTime != own.Value.To) own = null;     // no reminder comes at that time
        if (alone) fields.AddRange(CalendarExtras.OtherSnoozes(row.Properties, row.AlarmLastAck, null, own, t.ReminderTime is not null));

        KeptItemValues.Take(t, row, parent == row ? null : parent, status, cls, fields);
        t.UserFields = fields;
        static string? Name(string? zone) => zone?.StartsWith("BEGIN:", StringComparison.OrdinalIgnoreCase) == true ? null : zone;
        bool dayOnly = ((row.Flags ?? 0) & AllDay) != 0;
        t.Mark = new()
        {
            Start = ItemMark.TimeOf(row.TodoEntry, row.TodoEntryTz, dayOnly), Due = ItemMark.TimeOf(row.TodoDue, row.TodoDueTz, dayOnly), Alarm = alarm, Said = Said(),
            Uid = row.Id ?? "", Zone = Name(row.TodoEntryTz), EndZone = Name(row.TodoDueTz), Here = TimeZoneInfo.Local.Id, Answered = answered,
            Keys = CalendarExtras.UnclearKeys(row.Properties, row.Parameters), Date = row.RecurrenceId is null ? null : ItemMark.TimeOf(row.RecurrenceId, row.RecurrenceIdTz, dayOnly),
        };
        if (fields.Count > 0) w.Warn("values-in-user-fields", $"{item}: values that Outlook has no field for are in user-defined fields", Reporting.IssueOrigin.Destination);
        return t;

        // The state as the source has it. Outlook has fewer states, and joins them with the percentage.
        List<string> Said()
        {
            List<string> said = [.. CalendarExtras.Said(row.Properties, priority, cls), .. CalendarExtras.OwnLine(own)];
            if ((row.IcalStatus ?? PropValue(row, "STATUS"))?.Trim() is { Length: > 0 } state) said.Add("STATUS:" + state);
            if ((row.TodoComplete?.ToString(CultureInfo.InvariantCulture) ?? PropValue(row, "PERCENT-COMPLETE"))?.Trim() is { Length: > 0 } part) said.Add("PERCENT-COMPLETE:" + part);
            if (PrTime.FromMicros(row.TodoCompleted)?.UtcDateTime is { } end) said.Add("COMPLETED:" + end.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture));
            return said;
        }

        DateTimeOffset? Day(long? micros, string? tz, string name)
        {
            if (Clock(micros, tz) is not { } clock) return null;
            if (((row.Flags ?? 0) & AllDay) == 0 && !(clock.TimeOfDay == default && TimeZoneResolver.Resolve(tz).IsFloating))
            {
                fields.Add(new(name, Written(clock)));
                // Outlook has no zone for a task, and with a series the times of the later dates come from it.
                if (!IsHere(tz)) fields.Add(new(name + " zone", string.IsNullOrWhiteSpace(tz) ? "floating" : tz.Trim()));
            }
            return new DateTimeOffset(clock.Date, TimeSpan.Zero);
        }
    }

    private const string StartTime = "Start time", DueTime = "Due time";
    private static string Written(DateTime clock) => clock.ToString(clock.Second == 0 ? "yyyy-MM-dd HH:mm" : "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    private static bool IsHere(string? tz) =>
        TimeZoneResolver.Resolve(tz) is { IsFloating: false, Zone: { } zone } && zone.HasSameRules(TimeZoneInfo.Local) && ZoneNames.OfWindows(zone) == ZoneNames.OfWindows(TimeZoneInfo.Local);
    private static bool IsCancelled(RawTodo row) => (row.IcalStatus ?? PropValue(row, "STATUS") ?? "").Equals("CANCELLED", StringComparison.OrdinalIgnoreCase);
    private const int AllDay = 8;   // CAL_ITEM_FLAG.EVENT_ALLDAY, which Thunderbird also sets for a task that has only days

    private static DateTime? Moment(long? micros, string? tz) => CalendarEventMapper.Instant(micros, tz);

    /// <summary>The time that the clock of this computer shows.</summary>
    private static DateTime? Clock(long? micros, string? tz) => Moment(micros, tz) is { } utc ? DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(utc, TimeZoneInfo.Local), DateTimeKind.Unspecified) : null;

    /// <summary>
    /// Outlook repeats a task from its start date, has one current date and cannot skip a later one. So a date that was
    /// changed or done becomes its own task, and an irregular stretch becomes one task for each date.
    /// </summary>
    private static TaskRecord? ApplyRecurrence(TaskRecord t, RawTodo row, RawTodoGroup group, ForwardWarnings w)
    {
        string item = $"task '{t.Subject}'";
        // Outlook gives each next date of a repeated task the reminder again, so one at a fixed time is only in the field.
        if (CalendarExtras.FixedTimes(row.Alarms).Any(f => !(PrTime.FromMicros(row.AlarmLastAck)?.UtcDateTime >= f))) w.Warn("reminder-at-fixed-time", $"{item}: a reminder at a fixed time is not one of every date");
        var lines = row.Recurrence.Select(s => s.IcalString).OfType<string>().Where(s => s.Trim().Length > 0).ToList();
        (long? micros, string? tz) = row.TodoEntry is not null ? (row.TodoEntry, row.TodoEntryTz) : (row.TodoDue, row.TodoDueTz);
        TaskRecord With(string rule) { t.UserFields = t.UserFields.Append(new UserField("Repeat rule", rule)).ToList(); return t; }
        // Thunderbird shows every date of a finished one as finished. In Outlook each is a task of its own, when they are not too many.
        bool done = t.Status == TaskStatusKind.Complete;
        if (micros is null || done && lines.Count == 0) return Alone();
        TaskRecord Alone()
        {
            if (lines.Count > 0)
                w.Warn(micros is null ? "task-recurrence-anchor-missing" : "task-completed-recurrence", $"{item}: {(micros is null ? "repeats but has no date" : "a finished task cannot repeat in Outlook")}");
            t.Others = group.Overrides.Select(o => MapOne(o, row, w)).ToList();
            Divide(t, [t, .. t.Others]);
            if (CalendarExtras.OtherSnoozes(row.Properties, row.AlarmLastAck, t.Others.Prepend(t).Select(o => o.ReminderSnoozedTo?.UtcDateTime)) is { Count: > 0 } put)
            {
                t.UserFields = t.UserFields.Concat(put).ToList();
                t.Mark = CalendarExtras.Noted(t.Mark!, t.ReminderSnoozedTo?.UtcDateTime, put);
                w.Warn("values-in-user-fields", $"{item}: values that Outlook has no field for are in user-defined fields", Reporting.IssueOrigin.Destination);
            }
            return lines.Count > 0 ? With(string.Join("\r\n", lines)) : t;
        }

        TimeZoneInfo zone = TimeZoneResolver.Resolve(tz) is { IsFloating: false, Zone: { } found } ? found : TimeZoneInfo.Local;
        DateTime Local(DateTime utc) => DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(utc, zone), DateTimeKind.Unspecified);
        DateTime start = Local(Moment(micros, tz)!.Value), first = (t.StartDate ?? t.DueDate)!.Value.DateTime;
        bool dayOnly = ((row.Flags ?? 0) & AllDay) != 0;
        RecurrencePlan plan = RecurrencePlanner.Plan(lines, start, zone, dayOnly) ?? new(new[] { new RecurrencePiece(null, start, Array.Empty<DateTime>(), dayOnly) }, new HashSet<DateTime>(), false, false);
        if (done && (plan.Unread || plan.EndAdded || plan.CutShort || plan.Pieces.Any(p => p.Spec is { LastDay: null }) ||
            plan.Pieces.Sum(p => p.Spec is { } s ? RecurrencePlanner.OutlookDates(s, p.Start.Date, s.LastDay!.Value).Take(MaxSingles + p.Deleted.Count + 1).Count(d => !p.Deleted.Contains(d)) : 1) > MaxSingles)) return Alone();
        if (plan.Unread) w.Warn("task-recurrence-parse-failed", $"{item}: a repeat rule or date could not be read");

        var all = new List<TaskRecord>(); var own = new HashSet<DateTime>(); bool endAdded = plan.EndAdded, cutShort = plan.CutShort, early = false; var otherTimes = new List<DateTime>();
        Func<DateTime, DateTime>? rings = null; bool asked = false; DateTime? reach = null;
        foreach (RawTodo o in group.Overrides.Where(o => o.RecurrenceId is not null))
        {
            DateTime time = RecurrencePlanner.ClockOf(Moment(o.RecurrenceId, o.RecurrenceIdTz)!.Value, start, zone);
            if (!plan.IsExcluded(time) && own.Add(time)) all.Add(MapOne(o, row, w));
        }
        foreach (RecurrencePiece piece in plan.Pieces)
        {
            if (piece.Spec is not { } spec) { if (!own.Contains(piece.Start)) all.Add(At(piece.Start)); continue; }
            TimeSpan time = piece.Start.TimeOfDay;
            // For each next date Outlook 16 moves the reminder by whole days on the clock of its computer, and Thunderbird goes back from the start on the clock of the task.
            List<DateTime> Moved(TaskRecord series, DateTime next, IEnumerable<DateTime> later) => series.ReminderTime is not { } rings || series.Status == TaskStatusKind.Complete || IsCancelled(row) ? []
                : later.Select(d => (Day: d, Fire: Fire(CalendarEventMapper.LocalToUtc(d + time, zone)), Outlook: CalendarEventMapper.LocalToUtc(TimeZoneInfo.ConvertTimeFromUtc(rings.UtcDateTime, TimeZoneInfo.Local).AddDays((Shown(d + time) - Shown(next + time)).Days), TimeZoneInfo.Local)))
                    .Where(d => d.Fire != d.Outlook && d.Fire > CalendarEventMapper.UtcNow).Select(d => d.Day).ToList();
            var gone = piece.Deleted.Concat(own.Where(piece.Shows).Select(d => d.Date)).ToHashSet();
            // A task of another zone: its patterns leave out what is gone.
            // A zone with the clock of this computer under another name, such as Europe/Berlin in Denmark, has nothing to work out.
            DateTime begins = done || zone.Equals(TimeZoneInfo.Local) || zone.HasSameRules(TimeZoneInfo.Local) ? default : RecurrencePlanner.OutlookDates(spec, piece.Start.Date, spec.LastDay ?? DateTime.MaxValue.Date).Take(MaxSingles + gone.Count + 1).FirstOrDefault(d => !gone.Contains(d));
            // A rule that ends later is tried whole first.
            (List<TaskRecord> Tasks, DateTime? Ends, TaskRecord? Later, DateTime LaterDay)? Clocks(int years) => begins == default ? null : ByClock(spec, piece.Start, begins, time, gone, years);
            var clocks = spec.LastDay > begins.AddYears(ClockYears) ? Clocks(3 * ClockYears) ?? Clocks(ClockYears) : Clocks(ClockYears);
            // A rule without an end that cannot go on after these years gets 60, also when that takes more tasks.
            if (spec.LastDay is null && clocks is { Ends: not null, Later: null } && Clocks(3 * ClockYears) is { } more) clocks = more;
            if (clocks is { } made)
            {
                all.AddRange(made.Tasks);
                if (made.Ends is not { } far) continue;
                reach = reach < far ? reach : far;
                if (made.Later is not { } later)
                {
                    // Known limitation: a rule without an end stops after 60 years, and not before.
                    (endAdded, early) = (true, early || spec.LastDay is not null || far < CalendarEventMapper.UtcNow.Date.AddYears(3 * ClockYears).AddDays(-1));
                    continue;
                }
                // No date is missing. Only the reminder of some of the later dates is an hour off.
                all.Add(later);
                otherTimes.AddRange(Moved(later, made.LaterDay, RecurrencePlanner.OutlookDates(spec, made.LaterDay, spec.LastDay ?? made.LaterDay.AddYears(ClockYears)).Skip(1).Where(d => !gone.Contains(d))));
                continue;
            }
            DateTime last = gone.Count > 0 ? gone.Max() : DateTime.MinValue;
            // Outlook 16 passes over the dates that the pattern of a task leaves out, as many as it was seen to follow.
            bool leaves = SeriesSize.Base + SeriesSize.Deleted * gone.Count <= SeriesSize.TaskLimit;
            DateTime? current = null; int singles = 0; bool cut = false, passed = false;
            foreach (DateTime d in RecurrencePlanner.OutlookDates(spec, piece.Start.Date, spec.LastDay ?? DateTime.MaxValue.Date))
            {
                if (gone.Contains(d)) { passed = true; continue; }
                if (!done && (leaves || d > last || gone.All(g => g < d))) { current = d; break; }
                if (singles++ == MaxSingles) { cut = true; break; }
                all.Add(At(d + time));
            }
            if (cut) { endAdded = early = true; continue; }
            if (current is not { } next) continue;
            TaskRecord series = At(next + time);
            List<DateTime> moved = Moved(series, next, RecurrencePlanner.OutlookDates(spec, next, spec.LastDay ?? new DateTime(Math.Max(next.Year, CalendarEventMapper.UtcNow.Year) + 60, 1, 1)).Skip(1));
            // The pattern is that of the days that this computer shows.
            int shift = (Shown(piece.Start) - piece.Start.Date).Days;
            // With a change of the clock the step to that day is not always the same. For every day it makes no difference.
            bool steady = zone.Equals(TimeZoneInfo.Local) || spec is { Frequency: RecurrenceFrequency.Daily, Interval: 1 } ||
                RecurrencePlanner.OutlookDates(spec, piece.Start.Date, spec.LastDay ?? piece.Start.Date.AddYears(30)).Take(1500).All(d => (Shown(d + time) - d).Days == shift);
            // Outlook moves the due day by as many days as the start.
            bool both = row.TodoEntry is not null && row.TodoDue is not null && !dayOnly;
            int Length(DateTime d) => !both ? 0 : (TimeZoneInfo.ConvertTimeFromUtc(OnDate(row.TodoDue, row.TodoDueTz, CalendarEventMapper.LocalToUtc(d + time, zone)), TimeZoneInfo.Local).Date - Shown(d + time)).Days;
            if (both && steady)
            {
                int length = Length(next);
                steady = RecurrencePlanner.OutlookDates(spec, next, spec.LastDay ?? next.AddYears(30)).Take(1500).All(d => Length(d) == length);
            }
            // What is gone after the current date. The pattern ends on its last date that is there.
            List<DateTime> leftOut = gone.Where(g => g > next).Order().ToList();
            DateTime? ends = leftOut.Count > 0 && spec.LastDay is { } end ? RecurrencePlanner.OutlookDates(spec, next, end).Last(d => !gone.Contains(d)) : null;
            leftOut.RemoveAll(g => g > ends);
            if (!steady || shift != 0 && !Shift(spec, shift))
            {
                // One task for each stretch of dates with the same step to the day here, and to the day when it is due.
                DateTime now = CalendarEventMapper.UtcNow.Date;
                int room = MaxSingles; bool forever = spec.LastDay is null, full = false;
                var stretch = new List<DateTime>();
                foreach (DateTime d in RecurrencePlanner.OutlookDates(spec, next, spec.LastDay ?? (next > now ? next : now).AddYears(ClockYears)))
                {
                    if (gone.Contains(d)) { Close(); continue; }
                    if (stretch.Count > 0 && Step(d) != Step(stretch[0])) Close();
                    if (full) break;
                    stretch.Add(d);
                }
                Close();
                if (full) cutShort = true; else if (forever) endAdded = early = true;
                continue;

                (int, int) Step(DateTime d) => ((Shown(d + time) - d).Days, Length(d));
                void Close()
                {
                    if (stretch.Count == 0) return;
                    List<TaskRecord> tasks = room > 0 && Stretch() is { } one ? [one] : stretch.Take(room).Select(d => At(d + time)).ToList();
                    full |= tasks.Count < stretch.Count && tasks is not [{ Recurrence: not null }];
                    all.AddRange(tasks); room -= tasks.Count; stretch.Clear();
                }
                TaskRecord? Stretch()
                {
                    if (stretch.Count < 2) return null;
                    RecurrenceSpec part = spec.Copy(); DateTime begin = Shown(stretch[0] + time);
                    (part.LastDay, part.EndKind, part.Count) = (stretch[^1], RecurrenceEndKind.Until, null);
                    if (Step(stretch[0]).Item1 is not 0 and var by && !Shift(part, by)) return null;
                    // A pattern that is not exactly these days is none.
                    if (!RecurrencePlanner.OutlookDates(part, begin, part.LastDay!.Value).SequenceEqual(stretch.Select(d => Shown(d + time)))) return null;
                    (part.FirstStartLocal, part.FirstStartUtc) = (begin, DateTime.SpecifyKind(begin, DateTimeKind.Utc));
                    TaskRecord one = At(stretch[0] + time); one.Recurrence = part;
                    otherTimes.AddRange(Moved(one, stretch[0], stretch.Skip(1)));
                    return one;
                }
            }
            spec.FirstStartLocal = Shown(piece.Start); spec.FirstStartUtc = DateTime.SpecifyKind(spec.FirstStartLocal, DateTimeKind.Utc);
            if (ends is { } live && live.AddDays(shift) != spec.LastDay) (spec.EndKind, spec.Count, spec.LastDay) = (RecurrenceEndKind.Until, null, live.AddDays(shift));
            spec.LeftOut = leftOut.Select(g => g.AddDays(shift)).ToArray();
            // The pattern has the days of this computer by now, so the current date is asked for on its day here: a day earlier, it was taken for the last date when one more followed.
            if (passed || next != piece.Start.Date || !IsLast(spec, next.AddDays(shift))) series.Recurrence = spec;
            if (series.Recurrence is not null) otherTimes.AddRange(moved);
            // With a time it is told like a task for one clock time, so that a date that is ticked off in Outlook comes back with its time.
            if (series.Recurrence is not null && !dayOnly) series.Mark = series.Mark! with { Days = shift };
            all.Add(series);
        }
        if (all.Count == 0) { w.Warn("event-without-dates", $"{item}: every date was taken out"); return null; }
        if (cutShort) w.Warn("recurrence-cut-short", $"{item}: the repeat rule has no counterpart in Outlook, and later dates are missing");
        else if (endAdded) w.Warn("recurrence-end-added", $"{item}: the repeat rule has no counterpart in Outlook, so there are no dates after {all.Max(a => a.Recurrence?.LastDay ?? (a.StartDate ?? a.DueDate)?.DateTime):yyyy}",
            early ? Reporting.IssueOrigin.Converter : null);     // our end after 20 years is not complete. With null, as after 60 years, it is a known limitation, as the far end of an event
        // As for an event: a known limitation only for dates more than 20 years ahead.
        DateTime known = CalendarEventMapper.UtcNow.Date.AddYears(ClockYears);
        foreach (var dates in otherTimes.GroupBy(d => d.Date > known))
            w.Warn("reminder-clock-change", $"{item}: the clock changes before {dates.Count()} date{(dates.Count() == 1 ? "" : "s")} of the series from {dates.Min().Year} on, and there Outlook reminds at another time than Thunderbird",
                dates.Key ? Reporting.IssueOrigin.Destination : Reporting.IssueOrigin.Converter, dates.Count());
        if (all.Count > 1 && !CalendarExtras.IsStandIn(row.Properties)) w.Warn("recurrence-split", $"{item}: became {all.Count} tasks", Reporting.IssueOrigin.Destination);
        TaskRecord main = all.Find(a => a.Recurrence is not null) ?? all.Find(a => a.Mark!.Date is null) ?? all[0];
        main.Others = all.Where(a => a != main).ToList();
        var rest = CalendarExtras.OtherSnoozes(row.Properties, row.AlarmLastAck, all.Select(a => a.ReminderSnoozedTo?.UtcDateTime));
        if (!main.UserFields.Any(f => f.Name == "Repeat rule")) rest.AddRange((endAdded || cutShort ? lines : RecurrencePlanner.NotShown(lines, plan)).Select(l => new UserField("Repeat rule", l.Trim())));
        if (rest.Count > 0)
        {
            main.UserFields = main.UserFields.Concat(rest).ToList();
            if (!plan.Unread && !cutShort && !endAdded) w.Warn("values-in-user-fields", $"{item}: values that Outlook has no field for are in user-defined fields", Reporting.IssueOrigin.Destination);
        }
        Divide(main, all);
        main.Mark = CalendarExtras.Noted(main.Mark!, main.ReminderSnoozedTo?.UtcDateTime, rest);
        // Every date on a day before this one is in a pattern. It depends on the day of the import, so the check of an export needs it.
        if (reach is { } open) main.Mark = main.Mark! with { Reach = ItemMark.DayOf(open) };
        return main;

        // The items become one task again on the way back, when nobody changed them.
        void Divide(TaskRecord main, List<TaskRecord> all)
        {
            // Every date was changed, so no item shows the series.
            bool unseen = main.Mark!.Date is not null && lines.Count > 0 && !CalendarExtras.IsStandIn(row.Properties), parts = main.Mark.Date is null || unseen;
            string? Time(long? time, string? of) => ItemMark.TimeOf(time, of, ((row.Flags ?? 0) & AllDay) != 0);
            for (int i = 0; i < all.Count; i++)
                all[i].Mark = all[i].Mark! with { At = Moment(all[i].Mark!.Start), AtDue = Moment(all[i].Mark!.Due), Part = parts ? i + 1 : 0, Parts = parts ? all.Count : 0, Start = all[i] == main && !unseen ? Time(row.TodoEntry, row.TodoEntryTz) : null, Due = all[i] == main && !unseen ? Time(row.TodoDue, row.TodoDueTz) : null };
            static string? Moment(string? time) => time?.EndsWith('Z') == true ? time : null;     // a day, and a time without a zone, are not one
            List<string> rules = lines.Select(l => IcalParseSupport.UnfoldIcalLines(l).Trim()).ToList();
            if (unseen) main.Mark = main.Mark with { Series = t.Mark!.Unseen(CalendarExtras.Lines(row.Title, row.TimeCreated, row.LastModified, row.AlarmLastAck,
                [("STATUS", row.IcalStatus), ("PRIORITY", row.Priority?.ToString(CultureInfo.InvariantCulture)), ("CLASS", row.Privacy), ("PERCENT-COMPLETE", row.TodoComplete?.ToString(CultureInfo.InvariantCulture)), ("COMPLETED", PrTime.FromMicros(row.TodoCompleted)?.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture))],
                row.Properties, row.Parameters, [.. row.Attendees, .. row.Attachments, .. row.Relations], row.Alarms), rules, Time(row.TodoEntry, row.TodoEntryTz), Time(row.TodoDue, row.TodoDueTz)) };
            else if (parts) main.Mark = main.Mark with { Rules = rules };
        }

        // Outlook 16 gives every next date of one task the reminder at the same clock time of this computer, whole days later. So the dates with one
        // clock time are one task. Its pattern is that of the rule on the days of this computer at its first date. A date that falls on another day here
        // is moved, and a date of another clock is left out: Outlook follows both in a task.
        // After these years one more task goes on for ever, when its dates have the same step to the day here all year: then only its reminder is an hour off on some dates.
        // Null when nothing differs through the years, or when this way does not fit.
        /// <param name="first">The first date of the rule, which can be gone: the plain pattern counts from its day here.</param>
        (List<TaskRecord> Tasks, DateTime? Ends, TaskRecord? Later, DateTime LaterDay)? ByClock(RecurrenceSpec spec, DateTime first, DateTime next, TimeSpan time, HashSet<DateTime> gone, int years)
        {
            DateTime now = CalendarEventMapper.UtcNow.Date, far = (next > now ? next : now).AddYears(years);
            bool ends = spec.LastDay is not { } end || end > far;
            int most = MaxClocks * years / ClockYears;
            var groups = new List<List<(DateTime Day, int Shift, TaskRecord Task)>>(); var keys = new List<(TimeSpan? Length, TimeSpan? Rings)>();
            bool every = spec is { Frequency: RecurrenceFrequency.Daily, Interval: 1 };
            foreach (DateTime d in RecurrencePlanner.OutlookDates(spec, next, ends ? far : spec.LastDay!.Value).Where(d => !gone.Contains(d)))
            {
                TaskRecord one = At(d + time); DateTime day = (one.StartDate ?? one.DueDate)!.Value.DateTime;
                TimeSpan? rings = null;
                if (one.ReminderTime is { } fire && one.Status != TaskStatusKind.Complete && !IsCancelled(row))
                {
                    DateTime clock = TimeZoneInfo.ConvertTimeFromUtc(fire.UtcDateTime, TimeZoneInfo.Local);
                    if (TimeZoneInfo.Local.IsAmbiguousTime(clock) || TimeZoneInfo.Local.IsInvalidTime(clock)) return null;     // which of two such moments Outlook takes is not known
                    rings = clock - day;
                }
                var key = (one.StartDate is null ? null : one.DueDate - one.StartDate, rings);
                if (keys.IndexOf(key) is var at && at < 0) { keys.Add(key); groups.Add(new()); at = keys.Count - 1; }
                groups[at].Add((day, (day - d).Days, one));
            }
            // One plain pattern says it all, when it counts from a day that is as far from its day in the zone as the dates that are left: not when all dates before a change of the clock are gone.
            if (groups.Count == 0 || groups.Count == 1 && groups[0].All(g => g.Shift == groups[0][0].Shift) && groups[0][0].Shift == (Shown(first) - first.Date).Days) return null;
            var tasks = new List<TaskRecord>();
            if (!groups.All(Parts) || tasks.Count > most) return null;
            var (later, laterDay) = ends && groups.SelectMany(g => g).Select(g => g.Shift).Distinct().Count() == 1 && keys.Select(k => k.Length).Distinct().Count() == 1 ? Later(groups[0][0].Shift) : default;
            return (tasks.OrderBy(t => (t.StartDate ?? t.DueDate)!.Value).ToList(), ends ? far.AddDays(-1) : null, later, laterDay);

            (TaskRecord?, DateTime) Later(int shift)
            {
                var days = RecurrencePlanner.OutlookDates(spec, next, spec.LastDay ?? DateTime.MaxValue.Date).SkipWhile(d => d <= far).Where(d => !gone.Contains(d)).Take(2).ToList();
                if (days.Count == 0) return default;
                TaskRecord one = At(days[0] + time);
                one.Mark = one.Mark! with { Days = shift };
                if (days.Count == 1) return (one, days[0]);
                RecurrenceSpec s = spec.Copy();
                s.DaysOfWeek = spec.DaysOfWeek.ToArray();
                if (shift != 0 && !Shift(s, shift)) return default;
                DateTime day = (one.StartDate ?? one.DueDate)!.Value.DateTime;
                (s.FirstStartLocal, s.FirstStartUtc) = (day, DateTime.SpecifyKind(day, DateTimeKind.Utc));
                if (spec.LastDay is { } last) (s.EndKind, s.Count, s.LastDay) = (RecurrenceEndKind.Until, null, last.AddDays(shift));
                s.LeftOut = gone.Where(g => g > days[0]).Select(g => g.AddDays(shift)).Order().ToArray();
                one.Recurrence = s;
                return (one, days[0]);
            }

            // A day has one date in a task (Outlook 16 loses a date that is moved onto the day of another), so of two dates on one day here the moved one
            // is in a task of its own. A pattern with more dates left out than Outlook was seen to follow is two, one after the other.
            bool Parts(List<(DateTime Day, int Shift, TaskRecord Task)> dates)
            {
                if (tasks.Count > most) return false;
                var days = new HashSet<DateTime>();
                // A task for every day has the dates of summer and of winter. Of two dates on one day here it has the later one, and the earlier one is in the other task
                // also when the later one is left out: so the mark can say which of the two a day of a task is, whatever was left out or finished.
                var twice = Mixed(dates) ? dates.Where(d => Shown(d.Day.AddDays(1 - d.Shift) + time) == d.Day).ToList() : dates.OrderBy(d => d.Shift != dates[0].Shift).Where(d => !days.Add(d.Day)).ToList();
                var main = twice.Count == 0 ? dates : dates.Where(d => !twice.Contains(d)).ToList();
                if (Made(main, out bool much) is { } one) tasks.Add(one);
                else if (!much || main.Count < 2) return false;
                else
                {
                    // As many dates from the first one on as a pattern has room for. So the tasks begin on the same dates when an export, later, works out later years.
                    int fits = 1, not = main.Count;
                    while (not - fits > 1) { int half = (fits + not) / 2; if (Made(main[..half], out _) is null) not = half; else fits = half; }
                    if (!Parts(main[..fits]) || !Parts(main[fits..])) return false;
                }
                return twice.Count == 0 || Parts(twice);
            }

            bool Mixed(List<(DateTime Day, int Shift, TaskRecord Task)> dates) => every && dates.Exists(d => d.Shift != dates[0].Shift);

            TaskRecord? Made(List<(DateTime Day, int Shift, TaskRecord Task)> dates, out bool much)
            {
                much = false;
                TaskRecord first = dates[0].Task; int shift = dates[0].Shift;
                first.Mark = first.Mark! with { Days = shift, Later = Mixed(dates) };
                if (dates.Count == 1) return first;
                RecurrenceSpec s = spec.Copy();
                s.DaysOfWeek = spec.DaysOfWeek.ToArray();
                if (shift != 0 && !Shift(s, shift)) return null;
                // The day of the pattern for each date, and the day that this computer shows. Every day is a day of the pattern, so there no date is a moved one.
                var days = dates.Select(d => (On: every ? d.Day : d.Day.AddDays(shift - d.Shift), d.Day)).ToList();
                DateTime last = days.Max(d => d.On > d.Day ? d.On : d.Day);
                (s.FirstStartLocal, s.FirstStartUtc, s.EndKind, s.Count, s.LastDay) = (days[0].Day, DateTime.SpecifyKind(days[0].Day, DateTimeKind.Utc), RecurrenceEndKind.Until, null, last);
                var pattern = RecurrencePlanner.OutlookDates(s, days[0].Day, last).ToHashSet();
                var stay = days.Where(d => d.On == d.Day).Select(d => d.Day).ToHashSet();
                if (!days.All(d => pattern.Contains(d.On)) || days.Select(d => d.Day).Distinct().Count() != days.Count || days.Any(d => d.On != d.Day && stay.Contains(d.Day))) return null;
                s.Moved = days.Where(d => d.On != d.Day).ToArray();
                s.LeftOut = pattern.Except(days.Select(d => d.On)).Order().ToArray();
                if (SeriesSize.Base + SeriesSize.Deleted * (s.LeftOut.Length + 2 * s.Moved.Length) > SeriesSize.TaskLimit) { much = true; return null; }
                first.Recurrence = s;
                return first;
            }
        }

        DateTime Shown(DateTime clock) => TimeZoneInfo.ConvertTimeFromUtc(CalendarEventMapper.LocalToUtc(clock, zone), TimeZoneInfo.Local).Date;
        static bool IsLast(RecurrenceSpec s, DateTime d) => s.LastDay is { } end && RecurrencePlanner.OutlookDates(s, d, end).Take(2).Count() < 2;

        // A date that begins at this moment keeps the times of the clock, also when that changes in between. The first one has the times of the item.
        DateTime OnDate(long? at, string? of, DateTime utc) => Moment(micros, tz)!.Value is var begin && utc == begin ? Moment(at, of)!.Value :
            CalendarExtras.OnClock(utc, TimeZoneResolver.Resolve(tz).IsFloating && TimeZoneResolver.Resolve(of).IsFloating ? TimeSpan.FromMicroseconds(at!.Value - micros.Value) : Moment(at, of)!.Value - begin, tz);     // without a zone the hours of the clock count
        DateTime Fire(DateTime utc)
        {
            DateTime begin = Moment(micros, tz)!.Value; TimeSpan lead = begin - t.ReminderTime!.Value.UtcDateTime;
            // The reminders are read once for all dates.
            if (!asked)
            {
                bool due = row.TodoDue is not null; string? dueTz = due ? row.TodoDueTz : tz;
                (asked, rings) = (true, CalendarExtras.OfDates(row.Alarms, lead, due ? Moment(row.TodoDue, dueTz)!.Value - begin : default, d => due ? OnDate(row.TodoDue, dueTz, d) : d, tz, dueTz));
            }
            return rings?.Invoke(utc) ?? utc - lead;
        }

        TaskRecord At(DateTime clock)
        {
            TaskRecord one = t.Copy();
            DateTime utc = CalendarEventMapper.LocalToUtc(clock, zone); int days = (Shown(clock) - first).Days;
            if (t.StartDate is { } from) one.StartDate = from.AddDays(days);
            if (t.DueDate is { } to) one.DueDate = t.StartDate is null || dayOnly ? to.AddDays(days) : new DateTimeOffset(DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(OnDate(row.TodoDue, row.TodoDueTz, utc), TimeZoneInfo.Local).Date, DateTimeKind.Unspecified), TimeSpan.Zero);
            one.UserFields = t.UserFields.Select(f => f.Name switch { StartTime => Moved(f, row.TodoEntry, row.TodoEntryTz), DueTime => Moved(f, row.TodoDue, row.TodoDueTz), _ => f }).ToList();
            UserField Moved(UserField f, long? at, string? of) => new(f.Name, Written(TimeZoneInfo.ConvertTimeFromUtc(OnDate(at, of, utc), TimeZoneInfo.Local)));
            string? Exact(long? at, string? of) => at is null || dayOnly || TimeZoneResolver.Resolve(of).IsFloating ? null : Reverse.Items.CalendarText.Utc(OnDate(at, of, utc));
            one.Mark = one.Mark! with { Start = Exact(row.TodoEntry, row.TodoEntryTz), Due = Exact(row.TodoDue, row.TodoDueTz) };
            if (t.ReminderTime is null) return one;
            DateTime fire = Fire(utc); DateTime? answered = PrTime.FromMicros(row.AlarmLastAck)?.UtcDateTime;
            long at = (long)(utc - DateTime.UnixEpoch).TotalMilliseconds * 1000;
            DateTime? snoozed = CalendarExtras.SnoozedTo(row.Properties, at);
            one.ReminderTime = new DateTimeOffset(fire, TimeSpan.Zero);
            one.ReminderSnoozedTo = snoozed > fire ? new DateTimeOffset(snoozed.Value, TimeSpan.Zero) : null;
            one.ReminderSet = one.Status != TaskStatusKind.Complete && !IsCancelled(row) && (answered is not { } done || (one.ReminderSnoozedTo?.UtcDateTime ?? fire) > done);
            return one;
        }
    }

    /// <summary>Moves a pattern by days, where that is possible: every day, days of the week, and a day that is in every month before and after.</summary>
    private static bool Shift(RecurrenceSpec s, int days)
    {
        if (s.Frequency is RecurrenceFrequency.Monthly or RecurrenceFrequency.Yearly && s.DayOfMonth is >= 1 and <= 28 and var day && day + days is >= 1 and <= 28) s.DayOfMonth = day + days;
        else if (s.Frequency is not (RecurrenceFrequency.Daily or RecurrenceFrequency.Weekly)) return false;
        s.DaysOfWeek = s.DaysOfWeek.Select(d => (DayOfWeek)(((int)d + days + 7) % 7)).ToArray();
        s.WeekStart = (DayOfWeek)(((int)s.WeekStart + days + 7) % 7);
        if (s.LastDay is { } last) s.LastDay = last.AddDays(days);
        return true;
    }

    // ---------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------

    private static string? PropValue(RawTodo todo, string key)
    {
        RawProperty? p = todo.Properties.FirstOrDefault(
            x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));
        return p?.Value is { } b ? Encoding.UTF8.GetString(b) : null;
    }
}
