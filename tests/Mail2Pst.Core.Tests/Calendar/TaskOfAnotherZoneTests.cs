// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;
using RecurrenceFrequency = Mail2Pst.Core.Models.RecurrenceFrequency;

namespace Mail2Pst.Core.Tests.Calendar;

/// <summary>
/// A repeated task of another time zone. The tests model Outlook 16 as it was seen:
/// the next date is the next one of the pattern that is not left out, a moved date is on its new day, and the reminder keeps its clock time on this computer.
/// </summary>
public class TaskOfAnotherZoneTests
{
    private static long Micros(DateTime utc) => (DateTime.SpecifyKind(utc, DateTimeKind.Utc) - DateTime.UnixEpoch).Ticks / 10;
    private static readonly TimeZoneInfo Here = TimeZoneInfo.Local;

    /// <summary>What Thunderbird shows on this computer: the day, and the moment of the reminder, whole days on the clock of the task.</summary>
    private static List<(DateTime Day, DateTime? Rings)> Wanted(TimeZoneInfo zone, DateTime first, int step, int daysBefore, int minutesBefore, bool alarm, DateTime until)
    {
        var all = new List<(DateTime, DateTime?)>();
        for (DateTime clock = first; ; clock = clock.AddDays(step))
        {
            DateTime utc = TimeZoneInfo.ConvertTimeToUtc(clock, zone), day = TimeZoneInfo.ConvertTimeFromUtc(utc, Here).Date;
            if (day > until) return all;
            all.Add((day, alarm ? TimeZoneInfo.ConvertTimeToUtc(clock.AddDays(-daysBefore), zone).AddMinutes(-minutesBefore) : null));
        }
    }

    /// <summary>What Outlook 16 goes through when each date is ticked off, by the model above.</summary>
    private static List<(DateTime Day, DateTime? Rings)> Outlook(IEnumerable<TaskRecord> tasks)
    {
        var all = new List<(DateTime, DateTime?)>();
        foreach (TaskRecord t in tasks)
        {
            DateTime first = (t.StartDate ?? t.DueDate)!.Value.DateTime;
            DateTime? clock = t.ReminderSet && t.ReminderTime is { } r ? TimeZoneInfo.ConvertTimeFromUtc(r.UtcDateTime, Here) : null;
            if (t.Recurrence is not { } s) { all.Add((first, t.ReminderTime?.UtcDateTime)); continue; }
            Assert.Equal(first, s.FirstStartLocal);
            Assert.True(s.Interval == 1 && s.Frequency is RecurrenceFrequency.Daily or RecurrenceFrequency.Weekly && s.EndKind == RecurrenceEndKind.Until);
            // Experiments 1 and 1b: a deleted day is passed over, a moved one comes on its new day unless that day has a date of its own, and the reminder goes whole days along.
            var days = new SortedSet<DateTime>();
            for (DateTime d = first; d <= s.LastDay; d = d.AddDays(1))
                if ((s.Frequency == RecurrenceFrequency.Daily || s.DaysOfWeek.Contains(d.DayOfWeek)) && !s.LeftOut.Contains(d) && !s.Moved.Any(m => m.From == d)) days.Add(d);
            foreach (var (_, to) in s.Moved) { Assert.Equal(to.Date, to); days.Add(to); }
            foreach (DateTime d in days)
                all.Add((d, clock is null ? null : TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(clock.Value.AddDays((d - first).Days), DateTimeKind.Unspecified), Here)));
        }
        return all.OrderBy(a => a.Item1).ThenBy(a => a.Item2).ToList();
    }

    public static TheoryData<string, string, int, int, string, int, int, int, bool> Cases => new()
    {
        // name, zone, hour, minute, rule, days before, minutes before (-1: no reminder), tasks of the first 20 years (60 when no other one goes on), whether another one goes on after them
        { "a reminder 15 min before", "Asia/Tokyo", 18, 0, "WEEKLY", 0, 15, 2, true },
        { "a reminder 2 days before", "Asia/Tokyo", 18, 0, "WEEKLY", 2, 0, 2, true },
        { "b every day over midnight", "Asia/Tokyo", 7, 30, "DAILY", 0, -1, 6, false },      // the days that come twice are two tasks, one after the other
        { "b every day with a reminder", "Asia/Tokyo", 7, 30, "DAILY", 0, 15, 7, false },    // the winters are two tasks, one after the other
        { "c every week over midnight", "Asia/Tokyo", 7, 30, "WEEKLY", 0, -1, 1, false },
        { "c every week, a day before", "Asia/Tokyo", 7, 30, "WEEKLY", 1, 0, 4, false },
        { "New York, a day before", "America/New_York", 9, 0, "WEEKLY", 1, 0, 2, true },
        { "Sydney", "Australia/Sydney", 8, 0, "WEEKLY", 0, 15, 3, false },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Twenty_years_of_a_task_of_another_zone_have_the_right_day_and_reminder(string name, string zoneName, int hour, int minute, string rule, int daysBefore, int minutesBefore, int open, bool goesOn)
    {
        TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById(zoneName), denmark = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");
        if (!Here.HasSameRules(denmark)) return;     // the numbers are those of a computer in Denmark
        CalendarEventMapper.UtcNow = new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
        DateTime first = new(2027, 1, 4, hour, minute, 0); bool alarm = minutesBefore >= 0;
        RawTodo row = new() { Id = "h1", Title = name, TodoEntry = Micros(TimeZoneInfo.ConvertTimeToUtc(first, zone)), TodoEntryTz = zoneName };
        (row.TodoDue, row.TodoDueTz) = (row.TodoEntry, row.TodoEntryTz);
        row.Recurrence.Add(new RawSideText("RRULE:FREQ=" + rule));
        if (alarm) row.Alarms.Add(new RawSideText($"BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-P{(daysBefore > 0 ? daysBefore + "D" : "T" + minutesBefore + "M")}\r\nEND:VALARM\r\n"));
        RawTodoGroup group = new() { Master = row };

        {
            TaskRecord main = CalendarTaskMapper.Map(group, out var warnings)!;
            List<TaskRecord> tasks = [main, .. main.Others];
            string[] codes = warnings.Classified().Select(w => w.Code).ToArray();
            TaskRecord? later = tasks.SingleOrDefault(t => t.Recurrence?.EndKind == RecurrenceEndKind.NoEnd);
            Assert.Equal((open, goesOn), (tasks.Count(t => t != later), later is not null));
            Assert.DoesNotContain("recurrence-cut-short", codes);
            // After 20 years either later dates are missing, or one more task has them all and only its reminder is an hour off in a part of the year.
            // The owner accepted both as a known limitation, the first one only after 60 years.
            Assert.Equal(IssueOrigin.Destination, Assert.Single(warnings.Classified(), w => w.Code == (goesOn ? "reminder-clock-change" : "recurrence-end-added")).Origin);
            Assert.DoesNotContain(goesOn ? "recurrence-end-added" : "reminder-clock-change", codes);
            var got = Outlook(tasks.Where(t => t != later));
            if (later is not null)
            {
                var after = Wanted(zone, first, 7, daysBefore, Math.Max(0, minutesBefore), alarm, new DateTime(2060, 1, 1)).Where(d => d.Day > got[^1].Day).ToList();
                Assert.Equal((after[0].Day, after[0].Rings), (later.StartDate!.Value.DateTime, later.ReminderTime?.UtcDateTime));
                Assert.Equal((RecurrenceFrequency.Weekly, 1, 0, 0), (later.Recurrence!.Frequency, later.Recurrence.Interval, later.Recurrence.LeftOut.Length, later.Recurrence.Moved.Length));
                Assert.Equal(after[0].Day, later.Recurrence.FirstStartLocal);
                Assert.All(after, d => Assert.Equal([d.Day.DayOfWeek], later.Recurrence.DaysOfWeek));
            }
            DateTime until = got[^1].Day;
            // One that cannot go on has 60 years. Every day that takes more tasks: Outlook 16 was seen to go through 4,280 days that are left out, which is 19 years of the summers.
            Assert.True(until >= new DateTime(goesOn ? 2046 : 2086, 12, 1), $"ends {until:yyyy-MM-dd}");
            var wanted = Wanted(zone, first, rule == "DAILY" ? 1 : 7, daysBefore, Math.Max(0, minutesBefore), alarm, until).OrderBy(a => a.Day).ThenBy(a => a.Rings).ToList();
            Assert.Equal(wanted.Count, got.Count);
            Assert.Empty(wanted.Zip(got).Where(p => p.First != p.Second).Take(5));
            Assert.Empty(ItemInventory.Missing(group, tasks, codes.ToHashSet()));

            // A real PST, and the pattern as it is stored (MS-OXOCAL 2.2.1.44.1), read here byte by byte.
            string dir = Directory.CreateTempSubdirectory().FullName;
            try
            {
                var planned = tasks.Select(t => new PlannedTask { TargetFolderPath = ["Tasks"], Task = t }).ToList();
                var report = new ConversionReport(); var writer = new PstWriter();
                string path = Assert.Single(writer.WritePlan(new PstOutputPlan { Name = "H1" }, [], [], [], planned, [], [], [], dir, report));
                // What is stored is what was meant, and no pattern is larger than Outlook 16 was seen to follow.
                PstReadback.Compare([path], writer.Expected, report, default, writer.ExpectedCategories, false, writer.ExpectedViews);
                Assert.Equal((tasks.Count, 0), (report.TasksConverted, report.Issues.Count(i => i.Code == "readback-mismatch")));
                var file = new PSTFile(path, FileAccess.Read, WriterCompatibilityMode.Outlook2007RTM);
                try
                {
                    PSTFolder folder = file.TopOfPersonalFolders.FindChildFolder("Tasks");
                    PropertyID id = file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x8116, PropertySetGuid.PSETID_Task));
                    var stored = Enumerable.Range(0, folder.MessageCount).Select(i => folder.GetMessage(i).PC.GetBytesProperty(id)).Where(b => b is not null).Select(LeftOut).ToList();
                    Assert.Equal(tasks.Where(t => t.Recurrence is not null).Select(t => string.Join(",", t.Recurrence!.LeftOut.Concat(t.Recurrence.Moved.Select(m => m.From)).Order().Select(d => d.ToString("yyyyMMdd")))
                        + "|" + string.Join(",", t.Recurrence.Moved.Select(m => m.To).Order().Select(d => d.ToString("yyyyMMdd")))).Order(), stored.Order());
                }
                finally { file.CloseFile(); }
                if (Environment.GetEnvironmentVariable("CM_HARD_OUT") is { Length: > 0 } keep) File.Copy(path, Path.Combine(keep, "h1-" + name.Replace(' ', '-').Replace(",", "") + ".pst"), true);
            }
            finally { Directory.Delete(dir, true); }
        }
    }

    /// <summary>
    /// Tokyo 07:30 is 23:30 of the day before in a winter here and 00:30 of the same day in a summer. So the last Sunday of October has two dates here.
    /// The task for every day always has the later one, and its mark says so. The earlier one is in a second task, also when the later one is left out in Thunderbird,
    /// or when the task begins in a summer. Else nothing could say, after a tick or an export in another season, which of the two a day of a task is.
    /// </summary>
    [Theory]
    [InlineData(1, 4, "", false)]
    [InlineData(1, 4, "EXDATE;TZID=Asia/Tokyo:20271101T073000", true)]      // the later date of 31 October here
    [InlineData(1, 4, "EXDATE;TZID=Asia/Tokyo:20271031T073000", false)]     // the earlier one
    [InlineData(6, 14, "", false)]
    [InlineData(6, 14, "EXDATE;TZID=Asia/Tokyo:20271101T073000", true)]
    public void The_task_for_every_day_has_the_later_of_two_dates_on_a_day(int month, int day, string more, bool leftOut)
    {
        if (!Here.HasSameRules(TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen"))) return;
        CalendarEventMapper.UtcNow = new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
        RawTodo row = new() { Id = "h1", Title = "every day", TodoEntry = Micros(TimeZoneInfo.ConvertTimeToUtc(new DateTime(2027, month, day, 7, 30, 0), TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo"))), TodoEntryTz = "Asia/Tokyo" };
        (row.TodoDue, row.TodoDueTz) = (row.TodoEntry, row.TodoEntryTz);
        row.Recurrence.Add(new RawSideText("RRULE:FREQ=DAILY"));
        if (more.Length > 0) row.Recurrence.Add(new RawSideText(more));
        RawTodoGroup group = new() { Master = row };
        TaskRecord main = CalendarTaskMapper.Map(group, out var warnings)!;
        List<TaskRecord> tasks = [main, .. main.Others];
        Assert.Empty(ItemInventory.Missing(group, tasks, warnings.Classified().Select(w => w.Code).ToHashSet()));
        TaskRecord every = tasks.MinBy(t => t.StartDate)!;
        Assert.True(every.Mark!.Later);
        Assert.Equal(leftOut, every.Recurrence!.LeftOut.Contains(new DateTime(2027, 10, 31)));
        // The earlier date of that day, 00:30 here, is in a task whose dates are all such dates. Left out in Thunderbird, that task begins a year later.
        TaskRecord other = tasks.Where(t => t != every).MinBy(t => t.StartDate)!;
        Assert.Equal((more.EndsWith("1031T073000", StringComparison.Ordinal) ? new DateTime(2028, 10, 29) : new DateTime(2027, 10, 31), 0, false), (other.StartDate!.Value.DateTime, other.Mark!.Days, other.Mark.Later));
        Assert.All(tasks.Where(t => t != every), t => Assert.All(Outlook([t]), d => Assert.Equal((10, DayOfWeek.Sunday), (d.Day.Month, d.Day.DayOfWeek))));
    }

    /// <summary>
    /// Eight days from 23 March at 07:30 in Tokyo, and the six before the clock changes here are finished. The two that are left are on 29 and 30 March here, the same
    /// day as in Tokyo. A pattern that counts from the day of the first date here, 22 March, has 28 and 29 March: Outlook showed one date, and the other was lost.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_dates_after_a_change_of_the_clock_are_on_their_days_when_all_before_are_finished(bool alarm)
    {
        if (!Here.HasSameRules(TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen"))) return;
        CalendarEventMapper.UtcNow = new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
        RawTodo row = new() { Id = "h1", Title = "eight days", TodoEntry = Micros(TimeZoneInfo.ConvertTimeToUtc(new DateTime(2027, 3, 23, 7, 30, 0), TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo"))), TodoEntryTz = "Asia/Tokyo" };
        (row.TodoDue, row.TodoDueTz) = (row.TodoEntry, row.TodoEntryTz);
        row.Recurrence.Add(new RawSideText("RRULE:FREQ=DAILY;COUNT=8"));
        if (alarm) row.Alarms.Add(new RawSideText("BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-PT15M\r\nEND:VALARM\r\n"));
        RawTodoGroup group = new() { Master = row };
        for (int n = 0; n < 6; n++)
        {
            long at = row.TodoEntry!.Value + n * 86_400_000_000L;
            group.Overrides.Add(new() { Id = "h1", Title = "eight days", TodoEntry = at, TodoEntryTz = "Asia/Tokyo", TodoDue = at, TodoDueTz = "Asia/Tokyo", RecurrenceId = at, RecurrenceIdTz = "Asia/Tokyo", IcalStatus = "COMPLETED", TodoComplete = 100 });
        }
        TaskRecord main = CalendarTaskMapper.Map(group, out var warnings)!;
        List<TaskRecord> tasks = [main, .. main.Others];
        Assert.Equal(6, tasks.Count(t => t.Status == TaskStatusKind.Complete));
        // The days that Outlook shows for the tasks that are open: from the current date on, those of the pattern that are not left out.
        var open = tasks.Where(t => t.Status != TaskStatusKind.Complete).SelectMany(t => t.Recurrence is not { } s ? [t.StartDate!.Value.DateTime]
            : RecurrencePlanner.OutlookDates(s, s.FirstStartLocal, s.LastDay!.Value).Where(d => d >= t.StartDate!.Value.DateTime && !s.LeftOut.Contains(d))).Order();
        Assert.Equal([new DateTime(2027, 3, 29), new DateTime(2027, 3, 30)], open);
        Assert.Empty(ItemInventory.Missing(group, tasks, warnings.Classified().Select(w => w.Code).ToHashSet()));
    }

    /// <summary>
    /// Two weeks, from 13 May 02:00 to 21 May 02:00 in Tokyo, which is 12 to 20 May here, a day earlier. Both dates are in Outlook: start 12 and 19 May, due 20 and 27 May.
    /// The first date was asked for on its day in Tokyo in a pattern that has the days here, so it was taken for the last one: the second date was missing, and the
    /// conversion was held back (`item-value-missing`). With three dates it was right.
    /// </summary>
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void The_second_of_two_dates_is_there_when_the_days_here_are_a_day_earlier(int count)
    {
        if (!Here.HasSameRules(TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen"))) return;
        CalendarEventMapper.UtcNow = new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
        TimeZoneInfo tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");
        RawTodo row = new() { Id = "h1", Title = "two weeks", TodoEntry = Micros(TimeZoneInfo.ConvertTimeToUtc(new DateTime(2025, 5, 13, 2, 0, 0), tokyo)), TodoEntryTz = "Asia/Tokyo",
            TodoDue = Micros(TimeZoneInfo.ConvertTimeToUtc(new DateTime(2025, 5, 21, 2, 0, 0), tokyo)), TodoDueTz = "Asia/Tokyo", IcalStatus = "IN-PROCESS", TodoComplete = 10 };
        row.Recurrence.Add(new RawSideText($"RRULE:FREQ=WEEKLY;COUNT={count}"));
        RawTodoGroup group = new() { Master = row };
        TaskRecord main = CalendarTaskMapper.Map(group, out var warnings)!;
        List<TaskRecord> tasks = [main, .. main.Others];
        string[] codes = warnings.Classified().Select(w => w.Code).ToArray();
        Assert.Empty(ItemInventory.Missing(group, tasks, codes.ToHashSet()));
        var dates = tasks.SelectMany(t => t.Recurrence is not { } s ? [(t.StartDate!.Value.DateTime, t.DueDate!.Value.DateTime)]
            : RecurrencePlanner.OutlookDates(s, s.FirstStartLocal, s.LastDay!.Value).Where(d => d >= t.StartDate!.Value.DateTime && !s.LeftOut.Contains(d)).Select(d => (d, d + (t.DueDate!.Value - t.StartDate!.Value)))).Order();
        Assert.Equal(Enumerable.Range(0, count).Select(n => (new DateTime(2025, 5, 12).AddDays(7 * n), new DateTime(2025, 5, 20).AddDays(7 * n))), dates);
    }

    private static string LeftOut(byte[] b)
    {
        int type = BitConverter.ToUInt16(b, 6), at = 22 + (type == 0 ? 0 : type == 3 ? 8 : 4) + 12;
        int n = BitConverter.ToInt32(b, at), m = BitConverter.ToInt32(b, at + 4 + 4 * n);
        string Days(int from, int count) => string.Join(",", Enumerable.Range(0, count).Select(i => new DateTime(1601, 1, 1).AddMinutes(BitConverter.ToUInt32(b, from + 4 * i)).ToString("yyyyMMdd")));
        return Days(at + 4, n) + "|" + Days(at + 8 + 4 * n, m);
    }

    /// <summary>Experiment 1b: with a time of the day in a moved date Outlook 16 shows the same date after every tick, for good. So none is ever written, and the check of the import knows one.</summary>
    [Fact]
    public void A_moved_date_with_a_time_of_the_day_is_never_written()
    {
        if (!Here.HasSameRules(TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen"))) return;
        CalendarEventMapper.UtcNow = new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
        TimeZoneInfo tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");
        RawTodo row = new() { Id = "h1", Title = "t", TodoDue = Micros(TimeZoneInfo.ConvertTimeToUtc(new DateTime(2027, 1, 4, 7, 30, 0), tokyo)), TodoDueTz = "Asia/Tokyo" };
        row.Recurrence.Add(new RawSideText("RRULE:FREQ=WEEKLY;COUNT=60"));
        RawTodoGroup group = new() { Master = row };
        TaskRecord task = CalendarTaskMapper.Map(group, out var warnings)!;
        HashSet<string> codes = warnings.Classified().Select(w => w.Code).ToHashSet();
        Assert.Empty(task.Others);
        Assert.NotEmpty(task.Recurrence!.Moved);
        Assert.All(task.Recurrence.Moved, m => Assert.Equal((m.From.Date, m.To.Date), (m.From, m.To)));
        Assert.Empty(ItemInventory.Missing(group, [task], codes));
        _ = TaskRecurrenceBlob.Build(task.Recurrence, TimeZoneInfo.Utc);

        task.Recurrence.Moved[0] = (task.Recurrence.Moved[0].From, task.Recurrence.Moved[0].To.AddHours(9));
        Assert.Contains("a moved date with a time", ItemInventory.Missing(group, [task], codes));
        Assert.Throws<ArgumentException>(() => TaskRecurrenceBlob.Build(task.Recurrence, TimeZoneInfo.Utc));
    }

    /// <summary>A file with two ordinary repeated tasks with a time, as the import writes them, to be ticked by hand in Outlook.</summary>
    [Fact]
    public void The_file_for_experiment_1d()
    {
        if (Environment.GetEnvironmentVariable("CM_HARD_OUT") is not { Length: > 0 } keep) return;
        CalendarEventMapper.UtcNow = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);
        TimeZoneInfo paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");
        var tasks = new List<TaskRecord>();
        foreach (var (id, title, rule) in new[] { ("e1d-day", "E1d every day 09:00", "RRULE:FREQ=DAILY"), ("e1d-week", "E1d every week 09:00", "RRULE:FREQ=WEEKLY;COUNT=30") })
        {
            long at = Micros(TimeZoneInfo.ConvertTimeToUtc(new DateTime(2027, 1, 4, 9, 0, 0), paris));
            RawTodo row = new() { Id = id, Title = title, TodoEntry = at, TodoEntryTz = "Europe/Paris", TodoDue = at, TodoDueTz = "Europe/Paris" };
            row.Recurrence.Add(new RawSideText(rule));
            row.Alarms.Add(new RawSideText("BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-PT15M\r\nEND:VALARM"));
            TaskRecord task = CalendarTaskMapper.Map(new RawTodoGroup { Master = row }, out _)!;
            Assert.Empty(task.Others);
            tasks.Add(task);
        }
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var planned = tasks.Select(t => new PlannedTask { TargetFolderPath = ["Tasks"], Task = t }).ToList();
            var report = new ConversionReport(); var writer = new PstWriter();
            string path = Assert.Single(writer.WritePlan(new PstOutputPlan { Name = "E1d" }, [], [], [], planned, [], [], [], dir, report));
            PstReadback.Compare([path], writer.Expected, report, default, writer.ExpectedCategories, false, writer.ExpectedViews);
            Assert.Equal((2, 0), (report.TasksConverted, report.Issues.Count(i => i.Code == "readback-mismatch")));
            File.Copy(path, Path.Combine(keep, "e1d-paris.pst"), true);
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>A file with "1st and 15th" as one daily series with the other days deleted, once with the pattern in words (PidLidRecurrencePattern, 0x8232) and once without.</summary>
    [Fact]
    public void The_file_for_experiment_3()
    {
        if (Environment.GetEnvironmentVariable("CM_HARD_OUT") is not { Length: > 0 } keep) return;
        TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");
        AppointmentRecord Series(string title)
        {
            DateTime first = new(2027, 1, 1, 9, 0, 0), last = new(2027, 12, 15);
            DateTime Utc(DateTime clock) => TimeZoneInfo.ConvertTimeToUtc(clock, zone);
            var gone = Enumerable.Range(0, (last - first.Date).Days + 1).Select(i => first.AddDays(i)).Where(d => d.Day is not (1 or 15)).Select(d => new RecurrenceInstanceId(Utc(d), d, "Europe/Copenhagen", false)).ToList();
            return new AppointmentRecord
            {
                Subject = title, StartUtc = Utc(first), EndUtc = Utc(first).AddHours(1), BusyStatus = 2, TimeZone = zone, OriginatingTimeZoneId = "Europe/Copenhagen", DeletedOccurrences = gone,
                Recurrence = new RecurrenceSpec { Frequency = RecurrenceFrequency.Daily, Interval = 1, EndKind = RecurrenceEndKind.Until, LastDay = last, FirstStartUtc = Utc(first), FirstStartLocal = first },
            };
        }
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var planned = new[] { Series("E3 with words"), Series("E3 control") }.Select(a => new PlannedAppointment { TargetFolderPath = ["Calendar E3"], Appointment = a }).ToList();
            string path = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "E3" }, [], [], [], [], [], planned, [], dir, new ConversionReport()));
            var file = new PSTFile(path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            try
            {
                file.BeginSavingChanges();
                PSTFolder folder = file.TopOfPersonalFolders.FindChildFolder("Calendar E3");
                MessageObject worded = Enumerable.Range(0, folder.MessageCount).Select(folder.GetMessage).Single(m => m.PC.GetStringProperty(PropertyID.PidTagSubject).Contains("with words"));
                worded.PC.SetStringProperty(file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x8232, PropertySetGuid.PSETID_Appointment)), "E3-WORDS on day 1 and day 15 of every month from 09:00 to 10:00");
                worded.SourceModified = worded.PC.GetDateTimeProperty(PropertyID.PidTagLastModificationTime);
                worded.SaveChanges();
                file.EndSavingChanges();
            }
            finally { file.CloseFile(); }
            File.Copy(path, Path.Combine(keep, "e3.pst"), true);
        }
        finally { Directory.Delete(dir, true); }
    }
}
