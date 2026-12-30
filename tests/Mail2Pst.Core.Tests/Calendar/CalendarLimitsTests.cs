// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Calendar;

/// <summary>What was once called a limit of Outlook and was one of this program. Each item goes into a PST and is read back from it.</summary>
public class CalendarLimitsTests
{
    private static long Micros(DateTime t) => (t - DateTime.UnixEpoch).Ticks / 10;
    private static DateTime Utc(int year, int month, int day, int hour = 0, int minute = 0) => new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

    private sealed record Result(List<AppointmentRecord> Items, string[] Codes, List<string> Missing);

    private static RawEvent Row(DateTime start, string? zone, params string[] rules)
    {
        var e = new RawEvent { Id = "e", Title = "E", EventStart = Micros(start), EventStartTz = zone, EventEnd = Micros(start.AddHours(1)), EventEndTz = zone };
        e.Recurrence.AddRange(rules.Select(r => new RawSideText(r)));
        return e;
    }

    private static Result Map(RawEventGroup group)
    {
        AppointmentRecord item = CalendarEventMapper.Map(group, out var warnings)!;
        var items = item.Others.Prepend(item).ToList(); string[] codes = warnings.Classified().Select(w => w.Code).ToArray();
        foreach (AppointmentRecord a in items) ConversionRunner.ApplyCalendarAttachments(a, a.SourceAttachments, new CalendarAttachmentResolver(null), (string _) => { });
        Stored(items.Select(a => new PlannedAppointment { TargetFolderPath = ["Items"], Appointment = a }).ToList(), []);
        return new(items, codes, ItemInventory.Missing(group, items, codes.ToHashSet()));
    }

    private static Result Map(RawEvent master, params RawEvent[] changed) => Map(new RawEventGroup { Master = master, Overrides = changed.ToList() });

    private static void Stored(List<PlannedAppointment> events, List<PlannedTask> tasks)
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var writer = new PstWriter(); var report = new ConversionReport();
            string path = Assert.Single(writer.WritePlan(new PstOutputPlan { Name = "A" }, [], [], [], tasks, [], events, [], dir, report));
            PstReadback.Compare(new[] { path }, writer.Expected, report, default, writer.ExpectedCategories);
            Assert.True(report.WarningCount == 0, string.Join("\n", report.Warnings.Select(w => w.Reason)));
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---- A zone that is known by its rules only ----

    private const string Office = "BEGIN:VTIMEZONE\r\nTZID:Customized Time Zone\r\nBEGIN:STANDARD\r\nDTSTART:16010101T030000\r\nTZOFFSETFROM:+0200\r\nTZOFFSETTO:+0100\r\nRRULE:FREQ=YEARLY;INTERVAL=1;BYDAY=-1SU;BYMONTH=10\r\nEND:STANDARD\r\n"
        + "BEGIN:DAYLIGHT\r\nDTSTART:16010101T020000\r\nTZOFFSETFROM:+0100\r\nTZOFFSETTO:+0200\r\nRRULE:FREQ=YEARLY;INTERVAL=1;BYDAY=-1SU;BYMONTH=3\r\nEND:DAYLIGHT\r\nEND:VTIMEZONE\r\n";

    [Fact]
    public void A_zone_without_a_known_name_is_made_from_its_rules()
    {
        // 09:00 on Mondays, one of them taken out. The clocks change on 29 March.
        Result r = Map(Row(Utc(2027, 3, 1, 8), Office, "RRULE:FREQ=WEEKLY;COUNT=8", "EXDATE;TZID=Customized Time Zone:20270405T090000"));
        AppointmentRecord a = Assert.Single(r.Items);
        Assert.Empty(r.Codes);
        Assert.Empty(r.Missing);
        Assert.Equal(new DateTime(2027, 4, 5), Assert.Single(a.DeletedOccurrences).OriginalStartLocal.Date);
        var (zone, _) = AppointmentWriter.ZonesOf(a);
        Assert.Equal(("Customized Time Zone", 60, 120), (zone!.Id, zone.GetUtcOffset(Utc(2027, 3, 1)).TotalMinutes, zone.GetUtcOffset(Utc(2027, 4, 1)).TotalMinutes));
    }

    [Fact]
    public void The_end_can_have_a_zone_that_is_known_by_its_rules_only()
    {
        RawEvent e = Row(Utc(2027, 7, 1, 8), "Asia/Tokyo"); e.EventEndTz = Office;
        Result r = Map(e);
        var (start, end) = AppointmentWriter.ZonesOf(Assert.Single(r.Items));
        Assert.Equal((540, 120), (start!.GetUtcOffset(Utc(2027, 7, 1)).TotalMinutes, end!.GetUtcOffset(Utc(2027, 7, 1)).TotalMinutes));
        Assert.Empty(r.Missing);
    }

    [Theory]
    [InlineData("RRULE:FREQ=YEARLY;INTERVAL=1;BYDAY=-1SU;BYMONTH=10", "RRULE:FREQ=YEARLY;BYMONTHDAY=25;BYMONTH=10")]   // Outlook has no such rule
    [InlineData("DTSTART:1601", "DTSTART:2028")]                                                                         // it begins after the event
    public void A_zone_that_outlook_cannot_have_stays_unknown_and_its_name_is_kept(string from, string to)
    {
        Result r = Map(Row(Utc(2027, 3, 1, 8), Office.Replace(from, to)));
        Assert.Contains("timezone-unresolved", r.Codes);
        Assert.Contains("event-fixed-utc", r.Codes);
        Assert.Equal(Utc(2027, 3, 1, 8), Assert.Single(r.Items).StartUtc);
        Assert.Contains("TZID:Customized Time Zone", Assert.Single(r.Items[0].UserFields, f => f.Name == "Time zone").Value);
        Assert.Empty(r.Missing);
    }

    // ---- Zones with other rules in Windows ----

    /// <summary>When Outlook shows the dates: a series by the rules of Windows, and a single appointment at its time.</summary>
    private static List<DateTime> Shown(IEnumerable<AppointmentRecord> items, string zone)
    {
        TimeZoneInfo windows = TimeZoneInfo.FindSystemTimeZoneById(zone); var all = new List<DateTime>();
        foreach (AppointmentRecord a in items)
        {
            if (a.Recurrence is not { } r) { all.Add(a.StartUtc); continue; }
            TimeSpan clock = TimeZoneInfo.ConvertTimeFromUtc(a.StartUtc, windows).TimeOfDay; var gone = a.DeletedOccurrences.Select(d => d.OriginalStartLocal.Date).ToHashSet();
            for (DateTime d = r.FirstStartLocal.Date; d <= r.LastDay!.Value; d = d.AddDays(7)) if (!gone.Contains(d)) all.Add(TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(d + clock, DateTimeKind.Unspecified), windows));
        }
        return all.Order().ToList();
    }

    /// <summary>10:00 on every Monday, by the changes of the clock in Morocco: back for Ramadan, and one hour ahead for good since October 2018.</summary>
    private static List<DateTime> Mondays(DateTime first, int count) => Enumerable.Range(0, count).Select(i => first.Date.AddDays(7 * i)).Select(d => d.AddHours(d < new DateTime(2017, 3, 26) || d >= new DateTime(2017, 5, 21) && d < new DateTime(2017, 7, 2)
        || d >= new DateTime(2017, 10, 29) && d < new DateTime(2018, 3, 25) || d >= new DateTime(2018, 5, 13) && d < new DateTime(2018, 6, 17) || d >= new DateTime(2019, 5, 5) && d < new DateTime(2019, 6, 9) ? 10 : 9)).Select(d => DateTime.SpecifyKind(d, DateTimeKind.Utc)).ToList();

    [Theory]
    [InlineData("2017-01-02 10:00", 157, null)]
    [InlineData("2017-01-02 10:00", 157, "UNTIL=20191230T090000Z")]     // the last date, in the time of that day
    [InlineData("2017-05-29 10:00", 60, null)]                          // the first date is one for which Windows has another rule
    public void Each_date_has_the_time_of_the_real_zone(string first, int count, string? end)
    {
        if (!OperatingSystem.IsWindows()) return;     // no other system has the rules that Outlook uses
        DateTime start = DateTime.SpecifyKind(DateTime.Parse(first, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);
        Result r = Map(Row(start, "Africa/Casablanca", $"RRULE:FREQ=WEEKLY;{end ?? $"COUNT={count}"}"));
        Assert.Equal(Mondays(start, count), Shown(r.Items, "Africa/Casablanca"));
        Assert.Equal(["recurrence-split"], r.Codes);
        Assert.Empty(r.Missing);
        if (count == 157) Assert.Equal(39, r.Items.Count);      // Outlook 16 showed 38 of them an hour wrong
    }

    [Fact]
    public void A_deleted_and_a_changed_date_are_found_in_the_time_of_the_real_zone()
    {
        if (!OperatingSystem.IsWindows()) return;
        RawEvent moved = Row(Utc(2017, 6, 5, 15), "Africa/Casablanca"); moved.RecurrenceId = Micros(Utc(2017, 6, 5, 10)); moved.RecurrenceIdTz = "Africa/Casablanca";
        Result r = Map(Row(Utc(2017, 5, 1, 9), "Africa/Casablanca", "RRULE:FREQ=WEEKLY;COUNT=8", "EXDATE:20170529T100000Z"), moved);
        // 1, 8, 15 May at 9; 22 May, 12 and 19 June at 10 as items of their own, 5 June changed, 29 May deleted.
        Assert.Equal([Utc(2017, 5, 22, 10), Utc(2017, 6, 12, 10), Utc(2017, 6, 19, 10)], r.Items.Where(a => a.Recurrence is null).Select(a => a.StartUtc).Order());
        Assert.Equal(Utc(2017, 6, 5, 15), Assert.Single(r.Items[0].Exceptions).NewStartUtc);
        Assert.Equal([22, 29, 12, 19], r.Items[0].DeletedOccurrences.Select(d => d.OriginalStartLocal.Day).OrderBy(d => d is 12 or 19).ThenBy(d => d));
        Assert.Empty(r.Missing);
    }

    [Theory]
    [InlineData("Asia/Gaza", "RRULE:FREQ=WEEKLY", true)]      // the clock changes four times in some later years, which Windows cannot say
    [InlineData("Africa/Casablanca", "RRULE:FREQ=DAILY;UNTIL=20190101T000000Z", true)]      // more than a hundred
    [InlineData("Europe/Copenhagen", "RRULE:FREQ=WEEKLY", false)]
    [InlineData("America/New_York", "RRULE:FREQ=WEEKLY", false)]
    public void Too_many_dates_with_another_time_are_reported(string zone, string rule, bool reported)
    {
        Result r = Map(Row(Utc(2017, 1, 2, 10), zone, rule));
        Assert.Equal(reported, r.Codes.Contains("series-zone-differs"));
        Assert.Empty(r.Missing);
    }

    /// <summary>Morocco changed its clocks for the last time in September 2026. From June on Windows has the same times, so nothing is left to say. A Windows without that update has others, and then it is said.</summary>
    [Fact]
    public void A_series_over_the_last_change_of_the_clock_has_every_date_at_its_time_or_says_so()
    {
        if (!OperatingSystem.IsWindows()) return;
        Result r = Map(Row(Utc(2026, 6, 1, 9), "Africa/Casablanca", "RRULE:FREQ=WEEKLY"));
        Assert.Empty(r.Missing);
        bool known = TimeZoneInfo.FindSystemTimeZoneById("Morocco Standard Time").GetUtcOffset(Utc(2027, 6, 3, 12)) == TimeSpan.Zero;
        Assert.Equal(!known, r.Codes.Contains("series-zone-differs"));
    }

    /// <summary>One date for each would fill the calendar, and only the first hundred would be right. A forecast can be wrong itself.</summary>
    [Theory]
    [InlineData("Africa/Casablanca", 2017, "RRULE:FREQ=DAILY;UNTIL=20190101T000000Z")]      // more than a hundred
    [InlineData("Asia/Gaza", 2040, "RRULE:FREQ=WEEKLY;COUNT=52")]                    // later than the edition of the zone table
    public void Dates_that_are_only_reported_stay_in_the_series(string zone, int year, string rule)
    {
        if (!OperatingSystem.IsWindows()) return;
        Result r = Map(Row(Utc(year, 1, 6, 10), zone, rule));
        Assert.Contains("series-zone-differs", r.Codes);
        Assert.Empty(Assert.Single(r.Items).DeletedOccurrences);
        Assert.Empty(r.Missing);
    }

    [Fact]
    public void The_check_finds_a_date_that_outlook_shows_at_another_time()
    {
        if (!OperatingSystem.IsWindows()) return;
        var group = new RawEventGroup { Master = Row(Utc(2017, 5, 1, 9), "Africa/Casablanca", "RRULE:FREQ=WEEKLY;COUNT=4") };
        AppointmentRecord series = CalendarEventMapper.Map(group, out _)!;
        Assert.Equal(Utc(2017, 5, 22, 10), Assert.Single(series.Others).StartUtc);
        (series.Others, series.DeletedOccurrences) = ([], []);      // as it was before
        Assert.Equal(["the time of a date of the series"], ItemInventory.Missing(group, [series], new HashSet<string>()));
    }

    // ---- Changed dates without their series, and rows without an ID ----

    private static RawTodo Task(DateTime due, string? zone, params string[] rules)
    {
        var t = new RawTodo { Id = "t", Title = "T", TodoDue = Micros(due), TodoDueTz = zone };
        t.Recurrence.AddRange(rules.Select(r => new RawSideText(r)));
        return t;
    }

    private static (List<TaskRecord> Items, string[] Codes, List<string> Missing) Map(RawTodoGroup group)
    {
        TaskRecord item = CalendarTaskMapper.Map(group, out var warnings)!;
        var items = item.Others.Prepend(item).ToList(); string[] codes = warnings.Classified().Select(w => w.Code).ToArray();
        Stored([], items.Select(t => new PlannedTask { TargetFolderPath = ["Items"], Task = t }).ToList());
        return (items, codes, ItemInventory.Missing(group, items, codes.ToHashSet()));
    }

    [Theory]
    [InlineData(false, "event-orphan-override")]
    [InlineData(true, "event-misgrouped-override")]
    public void Changed_dates_without_their_series_are_appointments(bool asMaster, string code)
    {
        RawEvent One(int day, string title) { RawEvent e = Row(Utc(2027, 3, day, 9), "UTC"); (e.Title, e.RecurrenceId, e.RecurrenceIdTz) = (title, Micros(Utc(2027, 3, day, 8)), "UTC"); return e; }
        var group = new RawEventGroup { Overrides = [One(1, "A"), One(8, "B")] };
        if (asMaster) { group.Master = One(15, "C"); group.Master.Recurrence.Add(new("RRULE:FREQ=WEEKLY")); }
        Result r = Map(group);
        Assert.Equal(asMaster ? ["A", "B", "C"] : ["A", "B"], r.Items.Select(i => i.Subject).Order());
        Assert.Equal(Utc(2027, 3, 1, 9), r.Items.Single(i => i.Subject == "A").StartUtc);
        Assert.Contains(code, r.Codes);
        if (asMaster) Assert.Equal("RRULE:FREQ=WEEKLY", Assert.Single(r.Items[0].UserFields).Value);
        Assert.Empty(r.Missing);
        Assert.Contains("a changed date", ItemInventory.Missing(group, r.Items.Take(1).ToList(), new HashSet<string>()));
    }

    [Theory]
    [InlineData(false, "task-orphan-override")]
    [InlineData(true, "task-misgrouped-override")]
    public void Changed_dates_of_a_task_without_their_series_are_tasks(bool asMaster, string code)
    {
        RawTodo One(int day, string title) { RawTodo t = Task(Utc(2027, 3, day, 9), "UTC"); (t.Title, t.RecurrenceId, t.RecurrenceIdTz) = (title, Micros(Utc(2027, 3, day, 8)), "UTC"); return t; }
        var group = new RawTodoGroup { Overrides = [One(1, "A"), One(8, "B")] };
        if (asMaster) group.Master = One(15, "C");
        var r = Map(group);
        Assert.Equal(asMaster ? ["A", "B", "C"] : ["A", "B"], r.Items.Select(i => i.Subject).Order());
        Assert.Contains(code, r.Codes);
        Assert.Empty(r.Missing);
        Assert.Contains("a changed date", ItemInventory.Missing(group, r.Items.Take(1).ToList(), new HashSet<string>()));
    }

    // ---- Tasks that fall on another day here ----

    private static List<DateTime> Days(IEnumerable<TaskRecord> items, int most)
    {
        var all = new List<DateTime>();
        foreach (TaskRecord t in items)
            // Outlook 16 passes over a date that is left out, and has a moved one on its new day.
            if (t.Recurrence is { } r) all.AddRange(RecurrencePlanner.OutlookDates(r, t.DueDate!.Value.Date, r.LastDay ?? new DateTime(2100, 1, 1)).Where(d => !r.LeftOut.Contains(d) && !r.Moved.Any(m => m.From == d)).Take(most).Concat(r.Moved.Select(m => m.To)));
            else all.Add(t.DueDate!.Value.Date);
        return all.Order().Take(most).ToList();
    }

    [Theory]
    [InlineData("Pacific/Kiritimati", 5, 0, "FREQ=MONTHLY;BYDAY=1MO;COUNT=5", 5, "recurrence-split")]
    [InlineData("Pacific/Kiritimati", 5, 0, "FREQ=MONTHLY;BYMONTHDAY=1;COUNT=4", 4, "recurrence-split")]     // the last day of a month here
    [InlineData("Pacific/Kiritimati", 5, 0, "FREQ=MONTHLY;BYMONTHDAY=10", 1, null)]
    [InlineData("Pacific/Kiritimati", 5, 0, "FREQ=YEARLY;BYMONTH=6;BYMONTHDAY=10;COUNT=3", 1, null)]
    [InlineData("Pacific/Kiritimati", 5, 0, "FREQ=MONTHLY;BYDAY=1MO", 100, "recurrence-cut-short")]
    [InlineData("Pacific/Kiritimati", 5, 0, "FREQ=MONTHLY;BYDAY=1MO;COUNT=100", 100, "recurrence-split")]
    [InlineData("Pacific/Kiritimati", 5, 0, "FREQ=MONTHLY;BYDAY=1MO;COUNT=101", 100, "recurrence-cut-short")]
    [InlineData("America/Los_Angeles", 23, 0, "FREQ=MONTHLY;BYMONTHDAY=28;COUNT=14", 14, null)]     // the day after is 29 February, or 1 March
    [InlineData("UTC", 22, 30, "FREQ=WEEKLY;COUNT=60", 0, null)]                                            // another day in summer only, in Central Europe
    public void A_task_stands_on_the_days_that_this_computer_shows(string zone, int hour, int minute, string rule, int items, string? code)
    {
        TimeZoneInfo there = TimeZoneInfo.FindSystemTimeZoneById(zone);
        RecurrenceRule parsed = RecurrenceRule.Parse(rule)!;
        DateTime first = Enumerable.Range(0, 400).Select(i => new DateTime(2027, 1, 1, hour, minute, 0).AddDays(i)).First(d => parsed.Dates(d, d, there, false).Any(x => x == d) && (!rule.Contains("BYDAY=1MO") || d is { DayOfWeek: DayOfWeek.Monday, Day: < 8 })
            && (!rule.Contains("BYMONTHDAY=10") || d.Day == 10) && (!rule.Contains("BYMONTHDAY=28") || d.Day == 28) && (!rule.Contains("BYMONTHDAY=1;") || d.Day == 1) && (!rule.Contains("BYMONTH=6") || d.Month == 6));
        var expected = parsed.Dates(first, first.AddYears(12), there, false).Take(60).Select(d => TimeZoneInfo.ConvertTime(DateTime.SpecifyKind(d, DateTimeKind.Unspecified), there, TimeZoneInfo.Local).Date).ToList();
        if (zone != "UTC" && expected[0] == first.Date) return;     // no other day on this computer

        var r = Map(new RawTodoGroup { Master = Task(TimeZoneInfo.ConvertTimeToUtc(first, there), zone, "RRULE:" + rule) });

        Assert.Equal(expected, Days(r.Items, 60));
        if (items > 0) Assert.Equal(items, r.Items.Count);
        if (code is not null) Assert.Contains(code, r.Codes);
        Assert.Equal(code == "recurrence-cut-short", r.Codes.Contains("recurrence-cut-short"));
        Assert.DoesNotContain("task-recurrence-unsupported", r.Codes);
        Assert.Empty(r.Missing);
    }

    /// <summary>
    /// The day here changes with the clock (fuzz seeds 25446 and 25682). The dates with one clock time of the reminder are one repeated task, so that
    /// every date is there once with its day, its due day and its reminder: for 60 years when the rule has no end, and all of them when it has one.
    /// </summary>
    [Theory]
    [InlineData("Asia/Tokyo", "2024-06-20T07:30", null, "FREQ=WEEKLY", true)]
    [InlineData("Asia/Tokyo", "2024-06-20T07:30", null, "FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,TH", true)]
    [InlineData("Asia/Tokyo", "2024-06-20T07:30", null, "FREQ=WEEKLY;COUNT=60", false)]
    [InlineData("Asia/Tokyo", "2024-06-20T07:30", null, "FREQ=WEEKLY;UNTIL=20350101T000000Z", false)]
    [InlineData("Asia/Tokyo", "2024-06-20T07:30", "2024-06-21T09:00", "FREQ=WEEKLY", true)]
    [InlineData("America/New_York", "2024-06-20T10:00", "2024-06-20T18:30", "FREQ=WEEKLY", true)]     // only the due day moves, for some weeks
    [InlineData("Asia/Tokyo", "2024-06-20T07:30", null, "FREQ=DAILY;INTERVAL=3", true)]
    [InlineData("Asia/Tokyo", "2024-06-10T07:30", null, "FREQ=MONTHLY;BYMONTHDAY=10", true)]
    [InlineData("Asia/Tokyo", "2024-06-20T07:30", null, "FREQ=MONTHLY;BYDAY=3TH;COUNT=40", false)]           // this pattern cannot be moved
    [InlineData("Asia/Tokyo", "2024-06-20T07:30", null, "FREQ=WEEKLY", true, false)]
    [InlineData("Asia/Tokyo", "2024-06-20T07:30", null, "FREQ=DAILY", true)]
    [InlineData("Asia/Tokyo", "2024-06-20T07:30", null, "FREQ=DAILY", true, false)]
    [InlineData("America/New_York", "2024-06-20T18:30", null, "FREQ=DAILY", true)]
    [InlineData("America/New_York", "2024-06-20T18:30", null, "FREQ=DAILY", true, false)]                 // a day comes twice, and one not at all, four times a year
    [InlineData("America/New_York", "2024-06-20T12:00", "2024-06-20T18:30", "FREQ=DAILY;UNTIL=20290101T000000Z", false)]
    public void A_task_whose_day_changes_with_the_clock_keeps_every_date(string zone, string first, string? due, string rule, bool endless, bool alarm = true)
    {
        CalendarEventMapper.UtcNow = new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
        TimeZoneInfo there = TimeZoneInfo.FindSystemTimeZoneById(zone);
        DateTime Utc(DateTime clock) => TimeZoneInfo.ConvertTimeToUtc(clock, there);
        DateTime Here(DateTime clock) => TimeZoneInfo.ConvertTimeFromUtc(Utc(clock), TimeZoneInfo.Local);
        DateTime from = DateTime.Parse(first), to = DateTime.Parse(due ?? first);
        // With the day that is so many years from now.
        DateTime far = CalendarEventMapper.UtcNow.Date.AddYears(60).AddDays(1).AddTicks(-1);
        var dates = RecurrenceRule.Parse(rule)!.Dates(from, endless ? far : from.AddYears(30), there, false).ToList();
        var steps = dates.Select(d => ((Here(d).Date - d.Date).Days, (Here(d + (to - from)).Date - Here(d).Date).Days)).ToList();
        int stretches = 1 + steps.Zip(steps.Skip(1)).Count(p => p.First != p.Second);
        if (stretches == 1) return;     // the clock of this computer does not do it
        RawTodo task = Task(Utc(to), zone, "RRULE:" + rule);
        if (due is not null) (task.TodoEntry, task.TodoEntryTz) = (Micros(Utc(from)), zone);
        if (alarm) task.Alarms.Add(new("BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER" + (due is null ? ";RELATED=END" : "") + ":-PT30M\r\nEND:VALARM"));

        var group = new RawTodoGroup { Master = task };
        var r = Map(group);

        var found = new List<(DateTime Day, DateTime Due, DateTime? Reminder)>();
        foreach (TaskRecord t in r.Items)
        {
            DateTime begin = (t.StartDate ?? t.DueDate)!.Value.Date; DateTime? ring = t.ReminderTime is { } at ? TimeZoneInfo.ConvertTimeFromUtc(at.UtcDateTime, TimeZoneInfo.Local) : null;
            Assert.Equal(alarm, t.ReminderSet);
            if (t.Recurrence is { } s) Assert.Equal(begin, s.FirstStartLocal);
            // As Outlook 16 does: it passes over a date that is left out, takes a moved one on its new day, and the due day and the reminder move by as many days as the date.
            var days = t.Recurrence is not { } p ? [begin] : RecurrencePlanner.OutlookDates(p, begin, p.LastDay!.Value).Except(p.LeftOut).Except(p.Moved.Select(m => m.From)).Concat(p.Moved.Select(m => m.To));
            foreach (DateTime d in days) found.Add((d, t.DueDate!.Value.Date + (d - begin), ring + (d - begin)));
        }
        bool fits = !rule.Contains("BYDAY=3TH");
        var wanted = dates.Select(d => (Here(d).Date, Here(d + (to - from)).Date, alarm ? Here(d.AddMinutes(-30)) : (DateTime?)null)).ToList();
        if (fits) Assert.Equal((r.Items.Count, "", ""), (r.Items.Count, string.Join(" ", wanted.Except(found).Take(5)), string.Join(" ", found.Except(wanted).Take(5))));
        if (fits) Assert.Equal(wanted.Order(), found.Order());
        Assert.Equal(dates.Select(d => (Here(d).Date, Here(d + (to - from)).Date)).Order(), found.Select(f => (f.Day, f.Due)).Order());
        Assert.Equal(!endless, !r.Codes.Contains("recurrence-end-added"));
        Assert.DoesNotContain("recurrence-cut-short", r.Codes);
        // Every day takes more tasks: Outlook was seen to follow only so many dates that are left out.
        Assert.InRange(r.Items.Count, alarm ? 2 : 1, !fits ? 100 : rule == "FREQ=DAILY" ? 7 : 3);
        var right = wanted.Select(w => (w.Item1, w.Item3)).ToHashSet();
        var other = found.Where(f => !right.Contains((f.Day, f.Reminder))).ToList();
        if (other.Count == 0) Assert.DoesNotContain("reminder-clock-change", r.Codes); else if (other.Exists(o => o.Reminder > CalendarEventMapper.UtcNow)) Assert.Contains("reminder-clock-change", r.Codes);
        // The check of the import knows such a task, and finds a date too many and one that is missing, also when the rule has no end.
        List<string> Check(List<TaskRecord> items) => ItemInventory.Missing(group, items, r.Codes.ToHashSet(), () => Assert.Fail("not compared"));
        Assert.Empty(Check(r.Items));
        TaskRecord last = r.Items.Where(i => i.Recurrence is not null).MinBy(i => i.Recurrence!.LastDay)!;
        if (r.Items.Count > 1) Assert.Contains("a date of the series", Check(r.Items.Where(i => i != last).ToList()));
        DateTime[] all = last.Recurrence!.LeftOut; DateTime late = found.Where(f => f.Day < last.Recurrence.LastDay && last.Recurrence.FirstStartLocal < f.Day && !all.Contains(f.Day) && RecurrencePlanner.OutlookDates(last.Recurrence, f.Day, f.Day).Any()).Max(f => f.Day);
        last.Recurrence.LeftOut = [.. all, late];
        Assert.Contains("a date of the series", Check(r.Items));
        if (all is [.., _])
        {
            last.Recurrence.LeftOut = all[..^1];
            Assert.Contains(Check(r.Items), m => m is "a date that the source does not have" or "the day of DUE");
        }
        else
        {
            last.Recurrence.LeftOut = all;
            last.Recurrence.LastDay = last.Recurrence.LastDay!.Value.AddMonths(2);
            Assert.Contains(steps.Exists(s => s.Item1 != steps[0].Item1) ? "a date that the source does not have" : "the day of DUE", Check(r.Items));
        }
    }

    /// <summary>
    /// A task for every day (fuzz seed 25682, findings 86ddbbe2358b and a7f64931f92e). At each change of a clock one day here has two dates or none. The day without
    /// one is left out, and the second date of a day is in a task of its own, so every date is there and is compared.
    /// </summary>
    [Fact]
    public void A_task_for_every_day_that_moves_has_every_date_and_is_compared()
    {
        if (!TimeZoneInfo.Local.HasSameRules(TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen"))) return;
        CalendarEventMapper.UtcNow = new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
        var group = new RawTodoGroup { Master = Task(Utc(2029, 6, 23, 22).AddMinutes(30), "America/New_York", "RRULE:FREQ=DAILY") };
        var r = Map(group);
        Assert.Equal(6, r.Items.Count);
        Assert.True(r.Items.Max(i => i.Recurrence!.LastDay) >= new DateTime(2089, 6, 1));     // 60 years from its first date
        Assert.All(r.Items, i => Assert.True(i.Recurrence is { Frequency: Mail2Pst.Core.Models.RecurrenceFrequency.Daily, Interval: 1, Moved.Length: 0, LastDay.Year: >= 2039 }));
        // The task of most days leaves out the two days of each year that have no date, and the others have the two days of each year that come twice.
        // Each of those but the last has as many days left out as a pattern has room for, so that it begins and ends on the same days whenever the task is worked out.
        Assert.Equal([120, 4128, 4128, 4128, 4135, 4128], r.Items.Select(i => i.Recurrence!.LeftOut.Length));     // worked out apart from the converter too
        Assert.Contains("recurrence-end-added", r.Codes);
        Assert.DoesNotContain("series-dates-unchecked", r.Codes);
        Assert.Empty(ItemInventory.Missing(group, r.Items, r.Codes.ToHashSet(), () => Assert.Fail("not compared")));
    }

    /// <summary>The day changes for more than fifty years, and it is one task with every date.</summary>
    [Fact]
    public void A_task_whose_day_changes_for_many_years_is_one_task()
    {
        if (!TimeZoneInfo.Local.HasSameRules(TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen"))) return;
        var group = new RawTodoGroup { Master = Task(Utc(2024, 6, 19, 22).AddMinutes(30), "Asia/Tokyo", "RRULE:FREQ=WEEKLY;UNTIL=20800101T000000Z") };
        var r = Map(group);
        Assert.NotEmpty(Assert.Single(r.Items).Recurrence!.Moved);
        Assert.DoesNotContain(r.Codes, c => c is "recurrence-cut-short" or "recurrence-end-added" or "recurrence-split");
        Assert.Empty(ItemInventory.Missing(group, r.Items, r.Codes.ToHashSet(), () => Assert.Fail("not compared")));
    }

    /// <summary>A pattern that cannot be moved by a day is a task for each stretch between two changes. A hundred tasks are the most, and then the report says that dates are missing.</summary>
    [Fact]
    public void A_task_whose_day_changes_too_often_is_cut_short()
    {
        if (!TimeZoneInfo.Local.HasSameRules(TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen"))) return;
        // The third Thursday in Tokyo is a Wednesday here in winter, and the Wednesday before the third Thursday is no pattern.
        var r = Map(new RawTodoGroup { Master = Task(Utc(2024, 12, 18, 22).AddMinutes(30), "Asia/Tokyo", "RRULE:FREQ=MONTHLY;BYDAY=3TH;UNTIL=20800101T000000Z") });
        Assert.Equal(100, r.Items.Count);
        Assert.Contains("recurrence-cut-short", r.Codes);
    }

    // ---- A person without an address ----

    [Fact]
    public void A_person_without_an_address_is_one_of_the_people_of_the_meeting()
    {
        RawEvent e = Row(Utc(2027, 3, 1, 9), "UTC");
        e.Attendees.AddRange(new RawSideText[] { new("ORGANIZER;CN=Anna:mailto:anna@example.com"), new("ATTENDEE;CN=Bo;ROLE=OPT-PARTICIPANT;PARTSTAT=TENTATIVE:"), new("ATTENDEE;CN=Cy;PARTSTAT=ACCEPTED:mailto:cy@example.com"), new("ATTENDEE;CN=Di:tel:+4512345678") });
        Result r = Map(e);
        AppointmentRecord a = Assert.Single(r.Items);
        Assert.Equal([("Bo", "", AttendeeKind.Optional, AttendeeResponse.Tentative), ("Cy", "cy@example.com", AttendeeKind.Required, AttendeeResponse.Accepted), ("Di", "", AttendeeKind.Required, AttendeeResponse.None)],
            a.Attendees.Select(p => (p.DisplayName, p.Email, p.Kind, p.Response)));
        // Outlook 16 shows Bo with the answer. A row has no place for the number of Di.
        Assert.Equal([new UserField("Attendee details", "ATTENDEE;CN=Di:tel:+4512345678")], a.UserFields.Where(f => f.Name.StartsWith("Attendee", StringComparison.Ordinal)));
        Assert.Empty(r.Missing);
        a.Attendees = a.Attendees.Skip(1).ToList();
        Assert.Contains("ATTENDEE", ItemInventory.Missing(new RawEventGroup { Master = e }, [a], r.Codes.ToHashSet()));
    }

    // ---- A time without a zone ----

    [Theory]
    [InlineData("floating", null, "Time zone", "floating")]
    [InlineData(null, null, "Time zone", "floating")]
    [InlineData("(no TZ description)", null, "Time zone", "(no TZ description)")]
    [InlineData("Europe/Copenhagen", "floating", "Time zone of the end", "floating")]
    [InlineData("Europe/Copenhagen", null, null, null)]
    public void That_a_time_has_no_zone_is_kept(string? zone, string? end, string? field, string? value)
    {
        foreach (bool repeats in new[] { false, true })
        {
            RawEvent e = Row(Utc(2027, 3, 1, 9), zone!, repeats ? ["RRULE:FREQ=WEEKLY;COUNT=5"] : []); e.EventEndTz = end;
            RawEvent moved = Row(Utc(2027, 3, 8, 11), zone!); (moved.EventEndTz, moved.RecurrenceId, moved.RecurrenceIdTz) = (end, Micros(Utc(2027, 3, 8, 9)), zone);
            Result r = repeats ? Map(e, moved) : Map(e);
            Assert.All(r.Items, a => Assert.Equal(field is null ? [] : [(field, value)], a.UserFields.Select(f => (f.Name, (string?)f.Value))));
            Assert.Empty(r.Missing);
            if (value != "floating") continue;
            foreach (AppointmentRecord a in r.Items) a.UserFields = [];
            Assert.Contains("a time without a zone", ItemInventory.Missing(new RawEventGroup { Master = e, Overrides = repeats ? [moved] : [] }, r.Items, r.Codes.ToHashSet()));
        }
    }

    [Fact]
    public void A_day_without_a_zone_is_as_usual()
    {
        RawEvent e = Row(Utc(2027, 3, 1, 0), "floating"); e.Flags = 8;
        Assert.Empty(Assert.Single(Map(e).Items).UserFields);
    }

    // ---- What Outlook 16 showed ----

    /// <summary>Writes the item, and gives the stored series and each changed date with its attachment.</summary>
    private static T InPst<T>(AppointmentRecord item, Func<MessageObject, Func<int, PropertyID>, T> look)
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "S" }, [], [], [], [], [], [new PlannedAppointment { TargetFolderPath = ["Items"], Appointment = item }], [], dir, new ConversionReport()));
            var file = new PSTFile(pst, FileAccess.Read);
            try { return look(file.TopOfPersonalFolders.FindChildFolder("Items").GetMessage(0), id => file.NameToIDMap.GetIDFromName(new PropertyName((PropertyLongID)id, PropertySetGuid.PSETID_Appointment)) ?? (PropertyID)0xFFFF); }
            finally { file.CloseFile(); }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_changed_date_has_the_clock_time_of_its_own_year()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Turkey has been three hours ahead all the year since 2016. Outlook showed 11:00 UTC for 14:00 in the series.
        RawEvent moved = Row(Utc(2020, 1, 6, 12), "Europe/Istanbul"); (moved.RecurrenceId, moved.RecurrenceIdTz) = (Micros(Utc(2020, 1, 6, 7)), "Europe/Istanbul");
        Result r = Map(Row(Utc(2015, 1, 5, 8), "Europe/Istanbul", "RRULE:FREQ=WEEKLY;UNTIL=20211227T070000Z"), moved);
        Assert.Empty(r.Missing);
        AppointmentRecord series = Assert.Single(r.Items);
        ItemReadback.Different changed = InPst(series, (m, id) => Assert.Single(ItemReadback.DatesOf(m.PC.GetBytesProperty(id(0x8216))!).Changed));
        Assert.Equal((new DateTime(2020, 1, 6, 10, 0, 0), new DateTime(2020, 1, 6, 15, 0, 0), new DateTime(2020, 1, 6, 16, 0, 0)), (changed.Was, changed.Start, changed.End));
    }

    [Fact]
    public void The_people_and_files_of_one_date_are_in_that_date()
    {
        RawEvent series = Row(Utc(2027, 3, 1, 9), "UTC", "RRULE:FREQ=WEEKLY;COUNT=4"), one = Row(Utc(2027, 3, 8, 9), "UTC");
        (one.RecurrenceId, one.RecurrenceIdTz) = (Micros(Utc(2027, 3, 8, 9)), "UTC");
        foreach (RawEvent e in new[] { series, one })
        {
            e.Attendees.Add(new RawSideText("ORGANIZER;CN=Ann:mailto:ann@example.com"));
            e.Attendees.Add(new RawSideText("ATTENDEE;CN=Cy;PARTSTAT=ACCEPTED:mailto:cy@example.com"));
        }
        one.Attendees.Add(new RawSideText("ATTENDEE;CN=Di;RSVP=TRUE;ROLE=OPT-PARTICIPANT;PARTSTAT=DECLINED:mailto:di@example.com"));
        one.Attachments.Add(new RawSideText("ATTACH;FILENAME=note.txt;FMTTYPE=text/plain;ENCODING=BASE64;VALUE=BINARY:SGVsbG8="));

        Result r = Map(series, one);

        Assert.Empty(r.Missing);
        Assert.DoesNotContain("occurrence-separate", r.Codes);
        AppointmentRecord item = Assert.Single(r.Items);
        Assert.Contains(item.UserFields, f => f.Name == "Attendee details on 2027-03-08" && f.Value.Contains("RSVP=TRUE"));
        InPst(item, (m, id) =>
        {
            Assert.Equal(2, m.RecipientCount);
            Assert.True(m.PC.GetBooleanProperty(id(0x822B)));
            AttachmentObject row = m.GetAttachmentObject(0);
            Note date = row.OpenMessage();
            Assert.Equal(["Ann|ann@example.com|1|0|3", "Cy|cy@example.com|1|3|1", "Di|di@example.com|2|4|1"], Enumerable.Range(0, date.RecipientCount).Select(i => string.Join("|",
                date.RecipientsTable.GetStringProperty(i, PropertyID.PidTagDisplayName), date.RecipientsTable.GetStringProperty(i, PropertyID.PidTagEmailAddress), date.RecipientsTable.GetInt32Property(i, PropertyID.PidTagRecipientType),
                date.RecipientsTable.GetInt32Property(i, (PropertyID)0x5FFF), date.RecipientsTable.GetInt32Property(i, (PropertyID)0x5FFD))));
            PropertyContext file = date.GetAttachmentObject(0).PC;
            Assert.Equal(("note.txt", "Hello"), (file.GetStringProperty(PropertyID.PidTagAttachLongFilename), Encoding.ASCII.GetString(file.GetBytesProperty(PropertyID.PidTagAttachData)!)));
            Assert.Equal(16, (int)date.MessageFlags & 16);
            // The flags and the value that Outlook 16 wrote for a file in one date.
            byte[] blob = m.PC.GetBytesProperty(id(0x8216))!; ExceptionInfoStructure info = Assert.Single(AppointmentRecurrencePatternStructure.GetRecurrencePatternStructure(blob).ExceptionList);
            Assert.Equal(((OverrideFlags)0x40, true), (info.Flags, info.HasAttachment));
            return 0;
        });
    }

    [Fact]
    public void A_separate_date_without_guests_names_its_organizer_in_a_field()
    {
        RawEvent series = Row(Utc(2027, 3, 1, 9), "UTC", "RRULE:FREQ=WEEKLY;COUNT=4"), one = Row(Utc(2027, 3, 8, 9), "UTC");
        (one.RecurrenceId, one.RecurrenceIdTz, one.Privacy) = (Micros(Utc(2027, 3, 8, 9)), "UTC", "PRIVATE");
        foreach (RawEvent e in new[] { series, one }) e.Attendees.Add(new RawSideText("ORGANIZER;CN=Ann:mailto:ann@example.com"));
        series.Attendees.Add(new RawSideText("ATTENDEE;CN=Cy:mailto:cy@example.com"));
        Result r = Map(series, one);
        Assert.Empty(r.Missing);
        Assert.Contains("values-in-user-fields", r.Codes);
        Assert.Contains(Assert.Single(r.Items, i => i.Recurrence is null).UserFields, f => f == new UserField("Organizer", "Ann <ann@example.com>"));
        Assert.DoesNotContain(Assert.Single(r.Items, i => i.Recurrence is not null).UserFields, f => f.Name.StartsWith("Organizer"));
    }

    /// <summary>Outlook 16 showed these files on the date, and none for the last one.</summary>
    [Theory]
    [InlineData("a", "a", null)]
    [InlineData("a", "b", "b")]
    [InlineData("a", "a b", "a b")]
    [InlineData("", "b", "b")]
    [InlineData("a", "", "")]
    public void One_date_can_have_other_files_than_its_series(string all, string own, string? stored)
    {
        RawEvent series = Row(Utc(2027, 3, 1, 9), "UTC", "RRULE:FREQ=WEEKLY;COUNT=4"), one = Row(Utc(2027, 3, 8, 9), "UTC");
        (one.RecurrenceId, one.RecurrenceIdTz, one.Title) = (Micros(Utc(2027, 3, 8, 9)), "UTC", "another title");
        foreach (var (row, names) in new[] { (series, all), (one, own) })
            foreach (string name in names.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                row.Attachments.Add(new RawSideText($"ATTACH;FILENAME={name}.txt;ENCODING=BASE64;VALUE=BINARY:SGVsbG8="));

        Result r = Map(series, one);

        Assert.Empty(r.Missing);
        Assert.DoesNotContain("occurrence-separate", r.Codes);
        InPst(Assert.Single(r.Items), (m, id) =>
        {
            AttachmentObject[] rows = Enumerable.Range(0, m.AttachmentCount).Select(m.GetAttachmentObject).ToArray();
            string Name(AttachmentObject a) => Path.GetFileNameWithoutExtension(a.PC.GetStringProperty(PropertyID.PidTagAttachLongFilename)!);
            Assert.Equal(all, string.Join(" ", rows.Where(a => a.PC.GetInt32Property(PropertyID.PidTagAttachMethod) == 1).Select(Name)));
            Note date = Assert.Single(rows, a => a.PC.GetInt32Property(PropertyID.PidTagAttachMethod) == 5).OpenMessage();
            Assert.Equal(stored ?? "", string.Join(" ", Enumerable.Range(0, date.AttachmentCount).Select(i => Name(date.GetAttachmentObject(i)))));
            ExceptionInfoStructure info = Assert.Single(AppointmentRecurrencePatternStructure.GetRecurrencePatternStructure(m.PC.GetBytesProperty(id(0x8216))!).ExceptionList);
            Assert.Equal((stored is not null, stored is { Length: > 0 }), (info.HasModifiedHasAttachment, info.HasAttachment));
            return 0;
        });
    }

    [Theory]
    [InlineData("ATTACH:notes/plan.txt", false)]
    [InlineData("ATTACH:https://example.com/plan.txt", true)]
    public void A_date_says_that_it_has_files_only_when_it_has_one(string line, bool files)
    {
        RawEvent series = Row(Utc(2027, 3, 1, 9), "UTC", "RRULE:FREQ=WEEKLY;COUNT=4"), one = Row(Utc(2027, 3, 8, 9), "UTC");
        (one.RecurrenceId, one.RecurrenceIdTz) = (Micros(Utc(2027, 3, 8, 9)), "UTC");
        one.Attachments.Add(new RawSideText(line));

        AppointmentRecord item = Assert.Single(Map(series, one).Items);

        Assert.Equal(!files, item.UserFields.Any(f => f == new UserField("Attachment on 2027-03-08", "notes/plan.txt")));
        InPst(item, (m, id) =>
        {
            Assert.Equal(files ? 1 : 0, m.GetAttachmentObject(0).OpenMessage().AttachmentCount);
            Assert.Equal(files, Assert.Single(AppointmentRecurrencePatternStructure.GetRecurrencePatternStructure(m.PC.GetBytesProperty(id(0x8216))!).ExceptionList).HasAttachment);
            return 0;
        });
    }

    /// <summary>What Outlook 16 shows for a date: its own rows, and those of the series without a row that says otherwise. It brings back somebody without an address who is not on the date, at the next change.</summary>
    [Fact]
    public void Any_two_lists_of_people_are_kept_in_the_series_or_apart()
    {
        string[] people = ["", "ATTENDEE;CN=Bo;PARTSTAT=ACCEPTED:mailto:bo@example.com", "ATTENDEE;CN=Bo;PARTSTAT=DECLINED:mailto:BO@example.com", "ATTENDEE;CN=Bo;ROLE=OPT-PARTICIPANT;PARTSTAT=ACCEPTED:mailto:bo@example.com",
            "ATTENDEE;CN=Bob;PARTSTAT=ACCEPTED:mailto:bo@example.com", "ATTENDEE;CN=Bo;PARTSTAT=ACCEPTED:", "ATTENDEE;CN=Bo;PARTSTAT=DECLINED:", "ATTENDEE;CN=Ann;PARTSTAT=DECLINED:mailto:ann@example.com", "ATTENDEE;CN=Cy:mailto:cy@example.com"];
        string[] leads = ["", "ORGANIZER;CN=Ann:mailto:ann@example.com", "ORGANIZER;CN=Ann:"];
        string[][] lists = people.SelectMany(a => people.Select(b => new[] { a, b }.Where(x => x.Length > 0).ToArray())).DistinctBy(l => string.Join("\n", l)).ToArray();
        var wrong = new List<string>();
        foreach (string lead in leads)
            foreach (string[] all in lists)
                foreach (string[] own in lists.Where((_, n) => lead == leads[1] || n % 5 == 0))
                {
                    RawEvent series = Row(Utc(2027, 3, 1, 9), "UTC", "RRULE:FREQ=WEEKLY;COUNT=4"), one = Row(Utc(2027, 3, 8, 9), "UTC");
                    (one.RecurrenceId, one.RecurrenceIdTz, one.Title) = (Micros(Utc(2027, 3, 8, 9)), "UTC", "other");
                    foreach (var (row, list) in new[] { (series, all), (one, own) }) row.Attendees.AddRange(list.Prepend(lead).Where(l => l.Length > 0).Select(l => new RawSideText(l)));
                    var group = new RawEventGroup { Master = series, Overrides = [one] };
                    AppointmentRecord item = CalendarEventMapper.Map(group, out var warnings)!;
                    var items = item.Others.Prepend(item).ToList();
                    List<string> missing = ItemInventory.Missing(group, items, warnings.Classified().Select(w => w.Code).ToHashSet());
                    string what = $"{lead} | {string.Join(" + ", all)} | {string.Join(" + ", own)}: ";
                    if (missing.Count > 0) wrong.Add(what + string.Join(",", missing));
                    // "Bo" stands there twice without an address, or is not on the date.
                    static int Nameless(string[] list) => list.Count(l => l.EndsWith(':'));
                    bool apart = Nameless(all) > 0 && Nameless(own) == 0 || !all.SequenceEqual(own) && (Nameless(all) > 1 || Nameless(own) > 1);
                    // Who stands in the series twice is kept there in a field, and a field that the date does not have makes it separate.
                    bool twice = all.Append(lead).Where(l => l.Contains('@')).GroupBy(l => l[l.LastIndexOf(':')..].ToLowerInvariant()).Any(g => g.Count() > 1);
                    if (item.Exceptions.Count == 0 != apart && !(twice && item.Exceptions.Count == 0)) wrong.Add(what + (apart ? "in the series" : "separate"));
                }
        Assert.True(wrong.Count == 0, $"{wrong.Count}:\n" + string.Join("\n", wrong.Take(40)));
    }

    /// <summary>Without these flags Outlook 16 shows the people of the series on such a date too, each with the answer to the series.</summary>
    [Fact]
    public void Who_answered_otherwise_or_is_not_on_one_date_is_marked()
    {
        RawEvent series = Row(Utc(2027, 3, 1, 9), "UTC", "RRULE:FREQ=WEEKLY;COUNT=4"), one = Row(Utc(2027, 3, 8, 9), "UTC"), empty = Row(Utc(2027, 3, 15, 9), "UTC");
        (one.RecurrenceId, one.RecurrenceIdTz, empty.RecurrenceId, empty.RecurrenceIdTz) = (Micros(Utc(2027, 3, 8, 9)), "UTC", Micros(Utc(2027, 3, 15, 9)), "UTC");
        foreach (RawEvent e in new[] { series, one, empty }) e.Attendees.Add(new RawSideText("ORGANIZER;CN=Ann:mailto:ann@example.com"));
        foreach (string who in new[] { "Bo", "Cy", "Di" }) series.Attendees.Add(new RawSideText($"ATTENDEE;CN={who};PARTSTAT=ACCEPTED:mailto:{who}@example.com"));
        one.Attendees.Add(new RawSideText("ATTENDEE;CN=Bo;PARTSTAT=ACCEPTED:mailto:BO@example.com"));
        one.Attendees.Add(new RawSideText("ATTENDEE;CN=Cy;PARTSTAT=DECLINED:mailto:cy@example.com"));

        Result r = Map(series, one, empty);

        Assert.Empty(r.Missing);
        InPst(Assert.Single(r.Items), (m, _) =>
        {
            string Rows(int at)
            {
                Note date = m.GetAttachmentObject(at).OpenMessage();
                return date.PC.GetStringProperty(PropertyID.PidTagDisplayTo) + ": " + string.Join(" ", Enumerable.Range(0, date.RecipientCount).Select(i => $"{date.RecipientsTable.GetStringProperty(i, PropertyID.PidTagDisplayName)}/{date.RecipientsTable.GetInt32Property(i, (PropertyID)0x5FFF)}/{date.RecipientsTable.GetInt32Property(i, (PropertyID)0x5FFD):X}"));
            }
            Assert.Equal("Ann; Bo; Cy: Ann/0/3 Bo/3/1 Cy/4/11 Di/3/21", Rows(0));
            Assert.Equal("Ann: Ann/0/3 Bo/3/21 Cy/3/21 Di/3/21", Rows(1));
            return 0;
        });
    }

    [Theory]
    [InlineData("other organizer")]
    [InlineData("somebody without an address is gone")]
    [InlineData("field that is gone")]
    public void What_Outlook_is_not_known_to_show_for_one_date_is_an_appointment_of_its_own(string what)
    {
        RawEvent series = Row(Utc(2027, 3, 1, 9), "UTC", "RRULE:FREQ=WEEKLY;COUNT=4"), one = Row(Utc(2027, 3, 8, 9), "UTC");
        (one.RecurrenceId, one.RecurrenceIdTz) = (Micros(Utc(2027, 3, 8, 9)), "UTC");
        series.Attendees.Add(new RawSideText("ORGANIZER;CN=Ann:mailto:ann@example.com"));
        series.Attendees.Add(new RawSideText("ATTENDEE;CN=Cy:mailto:cy@example.com"));
        one.Attendees.Add(new RawSideText(what == "other organizer" ? "ORGANIZER;CN=Eve:mailto:eve@example.com" : "ORGANIZER;CN=Ann:mailto:ann@example.com"));
        one.Attendees.Add(new RawSideText("ATTENDEE;CN=Cy:mailto:cy@example.com"));
        if (what == "somebody without an address is gone") series.Attendees.Add(new RawSideText("ATTENDEE;CN=Eve:"));
        if (what == "field that is gone") series.Properties.Add(new RawProperty("URL", Encoding.UTF8.GetBytes("https://example.com/b"), null, null));
        Result r = Map(series, one);
        Assert.Empty(r.Missing);
        Assert.Contains("occurrence-separate", r.Codes);
        Assert.Equal(2, r.Items.Count);
    }

    // ---- What Outlook 16 showed for one date of a series ----

    private const string Ann = "ORGANIZER;CN=Ann:mailto:ann@example.com", Cy = "ATTENDEE;CN=Cy;PARTSTAT=ACCEPTED:mailto:cy@example.com", Me = "ATTENDEE;CN=Me;PARTSTAT=ACCEPTED:mailto:me@example.com";

    /// <summary>A weekly series in the zone of this computer, and its second date.</summary>
    private static (RawEvent Series, RawEvent Date) Weekly(string[]? all = null, string[]? own = null)
    {
        string zone = TimeZoneInfo.Local.Id == "UTC" ? "UTC" : TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out string? iana) ? iana : TimeZoneInfo.Local.Id;
        RawEvent series = Row(Utc(2027, 3, 1, 9), zone, "RRULE:FREQ=WEEKLY;COUNT=3"), one = Row(Utc(2027, 3, 8, 9), zone);
        (one.RecurrenceId, one.RecurrenceIdTz) = (Micros(Utc(2027, 3, 8, 9)), zone);
        foreach (var (row, lines) in new[] { (series, all), (one, own) }) row.Attendees.AddRange((lines ?? []).Select(l => new RawSideText(l)));
        return (series, one);
    }

    private static Result Map(RawEvent series, RawEvent date, string user)
    {
        var group = new RawEventGroup { Master = series, Overrides = [date] }; var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { user };
        AppointmentRecord item = CalendarEventMapper.Map(group, out var warnings, own)!;
        var items = item.Others.Prepend(item).ToList(); string[] codes = warnings.Classified().Select(w => w.Code).ToArray();
        Stored(items.Select(a => new PlannedAppointment { TargetFolderPath = ["Items"], Appointment = a }).ToList(), []);
        return new(items, codes, ItemInventory.Missing(group, items, codes.ToHashSet(), own: own));
    }

    /// <summary>The values of the date itself, and the state in the data of the series.</summary>
    private static (PropertyContext Date, Func<int, int?> Number, Func<int, bool?> Flag, uint? InSeries, string People) DateIn(MessageObject m, Func<int, PropertyID> id)
    {
        Note date = m.GetAttachmentObject(0).OpenMessage();
        ExceptionInfoStructure info = Assert.Single(AppointmentRecurrencePatternStructure.GetRecurrencePatternStructure(m.PC.GetBytesProperty(id(0x8216))!).ExceptionList);
        string people = string.Join(" ", Enumerable.Range(0, date.RecipientCount).Select(i => $"{date.RecipientsTable.GetStringProperty(i, PropertyID.PidTagDisplayName)}/{date.RecipientsTable.GetInt32Property(i, (PropertyID)0x5FFF)}/{date.RecipientsTable.GetInt32Property(i, (PropertyID)0x5FFD)}"));
        return (date.PC, n => date.PC.GetInt32Property(id(n)), n => date.PC.GetBooleanProperty(id(n)), (info.Flags & OverrideFlags.ModifiedStateFlags) != 0 ? info.AppointmentStateFlags : null, people);
    }

    [Theory]
    [InlineData("ann@example.com", 1, 1, null, true)]      // the user's own
    [InlineData("me@example.com", 3, 3, 0, null)]           // the user accepted
    [InlineData("else@example.com", 3, 0, 9, null)]         // the user is no guest
    public void One_date_can_be_a_meeting_in_a_series_without_people(string user, int state, int answer, int? noAnswer, bool? sent)
    {
        var (series, one) = Weekly(own: [Ann, Me, Cy]);
        one.Properties.Add(new RawProperty("X-MOZ-RECEIVED-DTSTAMP", Encoding.UTF8.GetBytes("20270201T080000Z"), null, null));

        Result r = Map(series, one, user);

        Assert.Empty(r.Missing); Assert.Empty(r.Codes);
        InPst(Assert.Single(r.Items), (m, id) =>
        {
            var date = DateIn(m, id);
            Assert.Equal((state, answer, noAnswer, sent, (uint?)state), (date.Number(0x8217), date.Number(0x8218), date.Number(0x8207), date.Flag(0x8229), date.InSeries));
            foreach (int name in new[] { 0x0042, 0x0C1A }) Assert.Equal("Ann", date.Date.GetStringProperty((PropertyID)name));
            foreach (int kind in new[] { 0x0064, 0x0C1E }) Assert.Equal("SMTP", date.Date.GetStringProperty((PropertyID)kind));
            foreach (int mail in new[] { 0x0065, 0x0C1F }) Assert.Equal("ann@example.com", date.Date.GetStringProperty((PropertyID)mail));
            foreach (int entry in new[] { 0x0041, 0x0C19 }) Assert.Equal(ReplyRecipientEntries.BuildOneOffEntryId("Ann", "ann@example.com"), date.Date.GetBytesProperty((PropertyID)entry));
            Assert.Equal("Ann/0/3 Me/3/1 Cy/3/1", date.People);
            Assert.Equal(state == 3 ? Utc(2027, 2, 1, 8) : null, date.Date.GetDateTimeProperty(PropertyID.PidTagClientSubmitTime));
            // The series itself stays an appointment without people.
            Assert.Null(m.PC.GetInt32Property(id(0x8217))); Assert.Equal(0, m.RecipientCount);
            Assert.True(m.PC.GetBooleanProperty(id(0x822B)));
            return 0;
        });
    }

    [Fact]
    public void Who_got_the_invitation_to_one_date_got_it_for_every_date_with_people()
    {
        var (series, one) = Weekly(own: [Ann, Cy]); var (_, two) = Weekly(own: [Ann, "ATTENDEE;CN=Di:mailto:di@example.com"]);
        (two.RecurrenceId, two.EventStart, two.EventEnd) = (Micros(Utc(2027, 3, 15, 9)), Micros(Utc(2027, 3, 15, 9)), Micros(Utc(2027, 3, 15, 10)));
        Result r = Map(series, one, two);
        Assert.Empty(r.Missing);
        Assert.All(Assert.Single(r.Items).Exceptions, x => Assert.True(x.WasSent));
    }

    [Theory]
    [InlineData("nobody", null, 4, null, null)]
    [InlineData("own", "ann@example.com", 5, 1, null)]
    [InlineData("accepted", "me@example.com", 7, 3, 0)]
    [InlineData("no guest", "else@example.com", 7, 0, 9)]
    public void One_date_can_be_cancelled_in_its_series(string what, string? user, int state, int? answer, int? noAnswer)
    {
        string[] people = user is null ? [] : [Ann, Me, Cy];
        var (series, one) = Weekly(people, people);
        one.IcalStatus = "CANCELLED";
        foreach (RawEvent e in new[] { series, one }) e.Alarms.Add(new RawSideText("BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-PT10M\r\nEND:VALARM"));

        Result r = Map(series, one, user ?? "me@example.com");

        Assert.Empty(r.Missing);
        Assert.Contains("event-cancelled", r.Codes);
        Assert.Equal("Canceled: " + r.Items[0].Subject, r.Items[0].Exceptions[0].Subject);
        Assert.DoesNotContain("occurrence-separate", r.Codes);
        AppointmentException x = Assert.Single(Assert.Single(r.Items).Exceptions);
        Assert.Equal((false, 10), (x.ReminderSet, x.ReminderMinutesBefore));       // Thunderbird does not remind of it
        InPst(r.Items[0], (m, id) =>
        {
            var date = DateIn(m, id);
            Assert.Equal((state, answer, noAnswer, (uint?)state), (date.Number(0x8217), date.Number(0x8218), date.Number(0x8207), date.InSeries));
            Assert.Equal(what, date.Number(0x8217) == 4 ? "nobody" : date.Number(0x8218) switch { 1 => "own", 3 => "accepted", _ => "no guest" });
            Assert.Equal(state == 4 ? null : state - 4, m.PC.GetInt32Property(id(0x8217)));
            return 0;
        });
    }

    /// <summary>The date would have said that it is not cancelled.</summary>
    [Fact]
    public void An_answer_to_one_date_of_a_cancelled_series_leaves_it_cancelled()
    {
        var (series, one) = Weekly([Ann, Me], [Ann, Me.Replace("ACCEPTED", "DECLINED")]);
        (series.IcalStatus, one.IcalStatus) = ("CANCELLED", "CANCELLED");
        Result r = Map(series, one, "me@example.com");
        Assert.Empty(r.Missing);
        InPst(Assert.Single(r.Items), (m, id) => { var date = DateIn(m, id); Assert.Equal((7, 4, null), (date.Number(0x8217), date.Number(0x8218), date.InSeries)); return 0; });
    }

    [Fact]
    public void The_reminder_at_a_fixed_time_does_not_go_to_a_cancelled_date()
    {
        var (series, one) = Weekly();
        one.IcalStatus = "CANCELLED";
        foreach (RawEvent e in new[] { series, one }) e.Alarms.Add(new RawSideText("BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER;VALUE=DATE-TIME:20270307T090000Z\r\nEND:VALARM"));
        AppointmentRecord item = Assert.Single(Map(series, one).Items);
        Assert.NotEqual(true, item.Exceptions.Single(x => x.IsCancelled == true).ReminderSet);
        Assert.Equal(Utc(2027, 3, 15, 9), item.Exceptions.Single(x => x.ReminderSet == true).NewStartUtc);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void One_date_can_refuse_other_times_or_allow_them(bool all, bool own)
    {
        var (series, one) = Weekly([Ann, Cy], [Ann, Cy]);
        foreach (var (row, no) in new[] { (series, all), (one, own) }) if (no) row.Properties.Add(new RawProperty("X-MICROSOFT-DISALLOW-COUNTER", Encoding.UTF8.GetBytes("TRUE"), null, null));
        Result r = Map(series, one);
        Assert.Empty(r.Missing);
        Assert.Empty(r.Codes);
        InPst(Assert.Single(r.Items), (m, id) => { Assert.Equal((own, all ? true : null), (DateIn(m, id).Flag(0x825A), m.PC.GetBooleanProperty(id(0x825A)))); return 0; });
    }

    /// <summary>Midnight of a date here, in UTC.</summary>
    private static DateTime Midnight(int day) => TimeZoneInfo.ConvertTimeToUtc(new DateTime(2027, 3, day), TimeZoneInfo.Local);

    [Fact]
    public void One_date_can_be_a_whole_day_in_a_series_with_times()
    {
        var (series, one) = Weekly();
        (one.Flags, one.EventStart, one.EventEnd, one.EventStartTz, one.EventEndTz) = (8, Micros(Utc(2027, 3, 8)), Micros(Utc(2027, 3, 9)), "floating", "floating");
        Result r = Map(series, one);
        Assert.Empty(r.Missing); Assert.Empty(r.Codes);
        InPst(Assert.Single(r.Items), (m, id) =>
        {
            var date = DateIn(m, id);
            Assert.Equal((true, false), (date.Flag(0x8215), m.PC.GetBooleanProperty(id(0x8215))));
            Assert.Equal((Midnight(8), Midnight(9)), (date.Date.GetDateTimeProperty(id(0x820D)), date.Date.GetDateTimeProperty(id(0x820E))));
            ExceptionInfoStructure info = AppointmentRecurrencePatternStructure.GetRecurrencePatternStructure(m.PC.GetBytesProperty(id(0x8216))!).ExceptionList[0];
            Assert.Equal((true, new DateTime(2027, 3, 8), new DateTime(2027, 3, 9)), (info.HasModifiedIsAllDayEvent, info.NewStartDT, info.NewEndDT));
            return 0;
        });
    }

    [Fact]
    public void One_date_can_have_a_time_in_a_series_of_whole_days()
    {
        var (series, one) = Weekly();
        (series.Flags, series.EventStart, series.EventEnd, series.EventStartTz, series.EventEndTz) = (8, Micros(Utc(2027, 3, 1)), Micros(Utc(2027, 3, 2)), "floating", "floating");
        (one.RecurrenceId, one.RecurrenceIdTz) = (Micros(Utc(2027, 3, 8)), "floating");
        Result r = Map(series, one);
        Assert.Empty(r.Missing); Assert.Empty(r.Codes);
        InPst(Assert.Single(r.Items), (m, id) =>
        {
            var date = DateIn(m, id);
            Assert.Equal((false, true), (date.Flag(0x8215), m.PC.GetBooleanProperty(id(0x8215))));
            Assert.Equal((Utc(2027, 3, 8, 9), Utc(2027, 3, 8, 10)), (date.Date.GetDateTimeProperty(id(0x820D)), date.Date.GetDateTimeProperty(id(0x820E))));
            ExceptionInfoStructure info = AppointmentRecurrencePatternStructure.GetRecurrencePatternStructure(m.PC.GetBytesProperty(id(0x8216))!).ExceptionList[0];
            Assert.Equal((new DateTime(2027, 3, 8), TimeZoneInfo.ConvertTimeFromUtc(Utc(2027, 3, 8, 9), TimeZoneInfo.Local)), (info.OriginalStartDT, info.NewStartDT));
            return 0;
        });
    }

    /// <summary>
    /// The form of Outlook's own series: the day begins at midnight in the zone of the series, and the
    /// times for the calendar are those of midnight here. Outlook could not save a day that began at midnight here in a series of Arizona.
    /// </summary>
    [Theory]
    [InlineData("Asia/Kolkata", 3, 15, "2027-03-14T18:30", "2027-03-15T18:30")]
    [InlineData("America/Phoenix", 3, 15, "2027-03-15T07:00", "2027-03-16T07:00")]
    [InlineData("Pacific/Kiritimati", 3, 15, "2027-03-14T10:00", "2027-03-15T10:00")]
    [InlineData("America/New_York", 3, 14, "2027-03-14T05:00", "2027-03-15T04:00")]        // the clock changes there on that day
    [InlineData("America/New_York", 3, 28, "2027-03-28T04:00", "2027-03-29T04:00")]        // and here on this one
    [InlineData("Australia/Sydney", 4, 4, "2027-04-03T13:00", "2027-04-04T14:00")]
    public void One_date_can_be_a_whole_day_in_a_series_of_another_zone(string zone, int month, int day, string start, string end)
    {
        static DateTime At(string s) => DateTime.Parse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
        TimeZoneInfo there = TimeZoneInfo.FindSystemTimeZoneById(zone);
        DateTime Noon(int days) => TimeZoneInfo.ConvertTimeToUtc(new DateTime(2027, month, day, 12, 0, 0).AddDays(days), there);
        RawEvent series = Row(Noon(-14), zone, "RRULE:FREQ=WEEKLY;COUNT=4"), one = Row(Noon(0), zone);
        (one.RecurrenceId, one.RecurrenceIdTz) = (Micros(Noon(0)), zone);
        (one.Flags, one.EventStart, one.EventEnd, one.EventStartTz, one.EventEndTz) = (8, Micros(Utc(2027, month, day)), Micros(Utc(2027, month, day).AddDays(1)), "floating", "floating");
        one.Alarms.Add(new RawSideText("BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-PT10M\r\nEND:VALARM"));

        Result r = Map(series, one);

        Assert.Empty(r.Missing); Assert.Empty(r.Codes);
        DateTime Here(int days) => TimeZoneInfo.ConvertTimeToUtc(new DateTime(2027, month, day).AddDays(days), TimeZoneInfo.Local);
        Assert.Equal(Here(0).AddMinutes(-10), Assert.Single(r.Items).ReminderSignalUtc);
        InPst(r.Items[0], (m, id) =>
        {
            PropertyContext date = DateIn(m, id).Date;
            Assert.Equal((At(start), At(end), 1440), (date.GetDateTimeProperty(id(0x820D)), date.GetDateTimeProperty(id(0x820E)), date.GetInt32Property(id(0x8213))));
            Assert.Equal((Here(0), Here(1)), (date.GetDateTimeProperty(id(0x8235)), date.GetDateTimeProperty(id(0x8236))));
            Assert.Equal((Here(0), Here(1)), (date.GetDateTimeProperty(PropertyID.PidTagStartDate), date.GetDateTimeProperty(PropertyID.PidTagEndDate)));
            ExceptionInfoStructure info = AppointmentRecurrencePatternStructure.GetRecurrencePatternStructure(m.PC.GetBytesProperty(id(0x8216))!).ExceptionList[0];
            Assert.Equal((new DateTime(2027, month, day), new DateTime(2027, month, day).AddDays(1), new DateTime(2027, month, day, 12, 0, 0)), (info.NewStartDT, info.NewEndDT, info.OriginalStartDT));
            PropertyContext holder = m.GetAttachmentObject(0).PC;
            Assert.Equal((new DateTime(2027, month, day), new DateTime(2027, month, day).AddDays(1)), (holder.GetDateTimeProperty((PropertyID)0x7FFB), holder.GetDateTimeProperty((PropertyID)0x7FFC)));
            Assert.True(TimeZoneInfo.TryConvertIanaIdToWindowsId(zone, out string? name));
            foreach (int definition in new[] { 0x825E, 0x825F }) Assert.Contains(name!, Encoding.Unicode.GetString(date.GetBytesProperty(id(definition))!));
            return 0;
        });
    }

    /// <summary>Outlook shows the zone of the series for every time of it, whatever the date says.</summary>
    [Fact]
    public void A_time_of_another_zone_in_a_series_of_whole_days_is_an_appointment_of_its_own()
    {
        var (series, one) = Weekly();
        (series.Flags, series.EventStart, series.EventEnd, series.EventStartTz, series.EventEndTz) = (8, Micros(Utc(2027, 3, 1)), Micros(Utc(2027, 3, 2)), "floating", "floating");
        (one.EventStartTz, one.EventEndTz, one.RecurrenceId, one.RecurrenceIdTz) = ("Pacific/Kiritimati", "Pacific/Kiritimati", Micros(Utc(2027, 3, 8)), "floating");
        Result r = Map(series, one);
        Assert.Empty(r.Missing);
        Assert.Contains("occurrence-separate", r.Codes);
    }

    [Theory]
    [InlineData(null, null, 0, null)]
    [InlineData("ann@example.com", null, 1, 1)]
    [InlineData("me@example.com", "CONFIRMED", 3, 3)]
    public void One_date_can_take_place_in_a_cancelled_series(string? user, string? status, int state, int? answer)
    {
        string[] people = user is null ? [] : [Ann, Me, Cy];
        var (series, one) = Weekly(people, people);
        (series.IcalStatus, one.IcalStatus) = ("CANCELLED", status);
        foreach (RawEvent e in new[] { series, one }) e.Alarms.Add(new RawSideText("BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-PT10M\r\nEND:VALARM"));

        Result r = Map(series, one, user ?? "me@example.com");

        Assert.Empty(r.Missing);
        Assert.DoesNotContain("occurrence-separate", r.Codes);
        AppointmentRecord item = Assert.Single(r.Items); AppointmentException x = Assert.Single(item.Exceptions);
        Assert.Equal((true, 10, Utc(2027, 3, 8, 8, 50)), (x.ReminderSet, x.ReminderMinutesBefore, item.ReminderSignalUtc));       // only this date rings
        Assert.Contains(new UserField("Status on 2027-03-08", status is null ? "Not cancelled" : "Confirmed"), item.UserFields);     // the series says "Cancelled"
        InPst(item, (m, id) =>
        {
            var date = DateIn(m, id);
            Assert.Equal((state, answer, (uint?)state), (date.Number(0x8217), date.Number(0x8218), date.InSeries));
            Assert.Equal(state | 4, m.PC.GetInt32Property(id(0x8217)));
            return 0;
        });
    }

    /// <summary>Outlook 16 kept each of these, also after a later change of the date.</summary>
    [Theory]
    [InlineData("ATTENDEE;CN=Cy;ROLE=OPT-PARTICIPANT;PARTSTAT=ACCEPTED:mailto:cy@example.com|ATTENDEE;CN=Eve;PARTSTAT=ACCEPTED:", "Ann/1/0/3 Cy/2/3/1 Eve/1/3/1")]
    [InlineData("ATTENDEE;CN=Cyrus;PARTSTAT=ACCEPTED:mailto:cy@example.com|ATTENDEE;CN=Eve;PARTSTAT=ACCEPTED:", "Ann/1/0/3 Cyrus/1/3/1 Eve/1/3/1")]
    [InlineData("ATTENDEE;CN=Cyrus;ROLE=OPT-PARTICIPANT;PARTSTAT=DECLINED:mailto:cy@example.com|ATTENDEE;CN=Eve;PARTSTAT=ACCEPTED:", "Ann/1/0/3 Cyrus/2/4/11 Eve/1/3/1")]
    [InlineData("ATTENDEE;CN=Cy;PARTSTAT=ACCEPTED:mailto:cy@example.com|ATTENDEE;CN=Eve;PARTSTAT=DECLINED:", "Ann/1/0/3 Cy/1/3/1 Eve/1/4/11")]
    [InlineData("ATTENDEE;CN=Cy;PARTSTAT=ACCEPTED:mailto:cy@example.com|ATTENDEE;CN=Eve;PARTSTAT=ACCEPTED:|ATTENDEE;CN=Flo;PARTSTAT=TENTATIVE:", "Ann/1/0/3 Cy/1/3/1 Eve/1/3/1 Flo/1/2/1")]
    [InlineData("ATTENDEE;CN=Cy;PARTSTAT=ACCEPTED:mailto:cy@example.com", null)]       // Eve would come back with the next change
    [InlineData("ATTENDEE;CN=Cy;PARTSTAT=ACCEPTED:mailto:cy@example.com|ATTENDEE;CN=Eve;PARTSTAT=ACCEPTED:mailto:eve@example.com", null)]
    public void Somebody_can_have_another_role_or_name_on_one_date(string own, string? rows)
    {
        var (series, one) = Weekly([Ann, Cy, "ATTENDEE;CN=Eve;PARTSTAT=ACCEPTED:"], [Ann, .. own.Split('|')]);
        Result r = Map(series, one);
        Assert.Empty(r.Missing);
        Assert.Equal(rows is null, r.Codes.Contains("occurrence-separate"));
        if (rows is not null) InPst(Assert.Single(r.Items), (m, id) =>
        {
            Note date = m.GetAttachmentObject(0).OpenMessage(); var table = date.RecipientsTable;
            Assert.Equal(rows, string.Join(" ", Enumerable.Range(0, date.RecipientCount).Select(i => $"{table.GetStringProperty(i, PropertyID.PidTagDisplayName)}/{table.GetInt32Property(i, PropertyID.PidTagRecipientType)}/{table.GetInt32Property(i, (PropertyID)0x5FFF)}/{table.GetInt32Property(i, (PropertyID)0x5FFD):X}")));
            return 0;
        });
    }

    [Fact]
    public void A_date_without_the_organizer_whom_a_series_without_guests_has_is_an_appointment_of_its_own()
    {
        var (series, one) = Weekly([Ann], [Cy]);
        Result r = Map(series, one);
        Assert.Empty(r.Missing);
        Assert.Contains("occurrence-separate", r.Codes);
    }

    [Theory]
    [InlineData("ORGANIZER;CN=Ann:")]
    [InlineData(null)]
    public void The_organizer_of_one_date_can_have_no_address_or_be_missing(string? lead)
    {
        var (series, one) = Weekly(own: lead is null ? [Cy] : [lead, Cy]);
        Result r = Map(series, one);
        Assert.Empty(r.Missing); Assert.Empty(r.Codes);
        InPst(Assert.Single(r.Items), (m, id) =>
        {
            var date = DateIn(m, id);
            Assert.Equal((1, (uint?)1, true, "Cy/3/1"), (date.Number(0x8217), date.InSeries, date.Flag(0x8229), date.People));
            Assert.Equal((lead is null ? null : "Ann", null), (date.Date.GetStringProperty((PropertyID)0x0042), date.Date.GetStringProperty((PropertyID)0x0065)));
            return 0;
        });
    }

    // ---- A changed date on the day when the clock changes ----

    [Theory]
    [InlineData(true, "2027-03-27T23:00", "2027-03-28T22:00", "2027-03-28T00:00", "2027-03-29T00:00")]    // a day of 23 hours. It ended on the day on which it begins
    [InlineData(true, "2027-10-30T22:00", "2027-10-31T23:00", "2027-10-31T00:00", "2027-11-01T00:00")]
    [InlineData(false, "2027-03-27T22:00", "2027-03-28T04:00", "2027-03-27T23:00", "2027-03-28T06:00")]    // a night. It ended an hour too early
    [InlineData(false, "2027-10-30T21:00", "2027-10-31T05:00", "2027-10-30T23:00", "2027-10-31T06:00")]
    public void A_changed_date_ends_at_its_time_when_the_clock_changes(bool day, string start, string end, string from, string to)
    {
        static DateTime At(string s) => DateTime.Parse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
        RawEvent series = Row(At(start).AddDays(-20), "Europe/Copenhagen", "RRULE:FREQ=DAILY;COUNT=5"), changed = Row(At(start), "Europe/Copenhagen");
        if (day) (series.Flags, changed.Flags, series.EventEnd) = (8, 8, Micros(At(start).AddDays(-19)));
        (changed.EventEnd, changed.RecurrenceId, changed.RecurrenceIdTz) = (Micros(At(end)), Micros(At(start).AddDays(-18)), "Europe/Copenhagen");
        if (day && At(start).Month == 10) series.EventStart = changed.RecurrenceId = Micros(At(start).AddDays(-18));
        InPst(Assert.Single(Map(series, changed).Items), (m, id) =>
        {
            ExceptionInfoStructure info = Assert.Single(AppointmentRecurrencePatternStructure.GetRecurrencePatternStructure(m.PC.GetBytesProperty(id(0x8216))!).ExceptionList);
            Assert.Equal((from, to), ($"{info.NewStartDT:yyyy-MM-ddTHH:mm}", $"{info.NewEndDT:yyyy-MM-ddTHH:mm}"));
            return 0;
        });
    }

    // ---- A long reminder of a series over a change of the clock ----

    /// <summary>Thunderbird goes back on the clock, and Outlook has one number of minutes for the series. The clocks change on 29 March 2020 and 25 October 2020.</summary>
    [Theory]
    [InlineData("RRULE:FREQ=WEEKLY", "-P1D", false)]     // two in each of 20 years
    [InlineData("RRULE:FREQ=DAILY", "-P1D", false)]
    [InlineData("RRULE:FREQ=WEEKLY", "-PT15M", null)]
    [InlineData("RRULE:FREQ=WEEKLY;BYDAY=TU,TH", "-P1W", false, 80)]
    [InlineData("RRULE:FREQ=DAILY", "-P1W", false, 280)]
    [InlineData("RRULE:FREQ=DAILY", "-P2W", false, 560)]
    public void A_series_without_an_end_reminds_right_for_20_years(string rule, string trigger, bool? told, int most = 40)
    {
        RawEvent e = Row(Utc(2020, 3, 1, 8), "Europe/Copenhagen", rule);
        e.Alarms.Add(new RawSideText($"BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:{trigger}\r\nEND:VALARM\r\n"));
        AppointmentRecord item = CalendarEventMapper.Map(new RawEventGroup { Master = e }, out var warnings)!;
        Assert.NotNull(item.Recurrence);
        var said = warnings.Classified().Where(w => w.Code == "reminder-clock-change").ToList();
        AppointmentRecord[] parts = [item, .. item.Others];      // a large pattern is divided
        List<AppointmentException> own = parts.OrderBy(p => p.StartUtc).SelectMany(p => p.Exceptions).ToList();
        Assert.InRange(own.Count, told is null ? 0 : most, told is null ? 0 : most + most / 40);
        Assert.All(parts, p => Assert.True(SeriesSize.Of(p.DeletedOccurrences.Count, p.Exceptions) <= SeriesSize.Limit));
        Assert.All(own, x => Assert.Contains(x.ReminderMinutesBefore!.Value - item.ReminderMinutesBefore, new[] { -60, 60 }));
        Assert.True(own.Zip(own.Skip(1)).All(p => p.First.NewStartUtc < p.Second.NewStartUtc));
        // Later ones are an accepted limit, and nearer ones are not.
        Assert.Equal(told is null ? [] : told.Value ? [IssueOrigin.Converter, IssueOrigin.Destination] : new[] { IssueOrigin.Destination }, said.Select(w => w.Origin));
        Assert.All(said, w => Assert.Contains(w.Origin == IssueOrigin.Destination ? "from 2040 on" : "from 2021 on", w.Message));
    }

    /// <summary>A series that ends has few such dates, and each gets its own minutes. The end stays where the clock of the other dates has it.</summary>
    [Theory]
    [InlineData("RRULE:FREQ=WEEKLY;UNTIL=20201231T000000Z", "-P1D", "03-29T07:00/03-29T08:00/1380 10-25T08:00/10-25T09:00/1500")]     // Sundays at 09:00: the days of both changes
    [InlineData("RRULE:FREQ=WEEKLY;UNTIL=20200601T000000Z", "-P2W", "03-29T07:00/03-29T08:00/20100 04-05T07:00/04-05T08:00/20100")]
    [InlineData("RRULE:FREQ=WEEKLY;UNTIL=20200327T000000Z", "-P1D", "")]
    [InlineData("RRULE:FREQ=DAILY;UNTIL=20200601T000000Z", "-P1D", "03-29T07:00/03-29T08:00/1380")]
    public void A_date_that_the_change_of_the_clock_moves_has_its_own_minutes(string rule, string trigger, string dates)
    {
        RawEvent e = Row(Utc(2020, 3, 1, 8), "Europe/Copenhagen", rule);
        e.Alarms.Add(new RawSideText($"BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:{trigger}\r\nEND:VALARM\r\n"));
        AppointmentRecord item = CalendarEventMapper.Map(new RawEventGroup { Master = e }, out var warnings)!;
        Assert.Empty(warnings);
        Assert.Equal(dates, string.Join(" ", item.Exceptions.Select(x => $"{x.NewStartUtc:MM-ddTHH:mm}/{x.NewEndUtc:MM-ddTHH:mm}/{x.ReminderMinutesBefore}")));
        Assert.All(item.Exceptions, x => { Assert.True(x.ReminderSet); Assert.Equal(x.NewStartUtc!.Value, x.OriginalInstance.OriginalStartUtc); });
    }

    /// <summary>A day before the end of a whole day is its start, also when the day has 25 hours.</summary>
    [Fact]
    public void A_reminder_before_the_end_of_a_long_day_has_the_minutes_of_the_series()
    {
        RawEvent e = Row(Utc(2020, 10, 24), "floating", "RRULE:FREQ=DAILY;COUNT=4");
        (e.Flags, e.EventEnd) = (8, Micros(Utc(2020, 10, 25)));
        e.Alarms.Add(new RawSideText("BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER;RELATED=END:-P1D\r\nEND:VALARM\r\n"));
        AppointmentRecord item = CalendarEventMapper.Map(new RawEventGroup { Master = e }, out var warnings)!;
        Assert.Empty(item.Exceptions);
        Assert.DoesNotContain("reminder-clock-change", warnings.Classified().Select(w => w.Code));
    }

    /// <summary>A night from 23:00 to 05:00 also when it has an hour less.</summary>
    [Fact]
    public void Such_a_date_ends_by_the_clock()
    {
        RawEvent e = Row(Utc(2020, 3, 26, 22), "Europe/Copenhagen", "RRULE:FREQ=DAILY;COUNT=4");
        e.EventEnd = Micros(Utc(2020, 3, 27, 4));
        e.Alarms.Add(new RawSideText("BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER;VALUE=DATE-TIME:20200328T120000Z\r\nEND:VALARM\r\n"));
        AppointmentException x = Assert.Single(CalendarEventMapper.Map(new RawEventGroup { Master = e }, out _)!.Exceptions);
        Assert.Equal((Utc(2020, 3, 28, 22), Utc(2020, 3, 29, 3)), (x.NewStartUtc, x.NewEndUtc));
    }

    /// <summary>The first date was taken out and one is left, a day after the clock changed.</summary>
    [Fact]
    public void The_check_knows_the_minutes_of_the_only_date_that_is_left()
    {
        RawEvent e = Row(Utc(2020, 3, 22, 8), "Europe/Copenhagen", "RRULE:FREQ=WEEKLY;COUNT=2", "EXDATE;VALUE=DATE:20200322");
        e.Alarms.Add(new RawSideText("BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-P1D\r\nEND:VALARM\r\n"));
        RawEventGroup group = new() { Master = e };
        AppointmentRecord item = CalendarEventMapper.Map(group, out _)!;
        Assert.Equal(1380, item.ReminderMinutesBefore);
        Assert.Empty(ItemInventory.Missing(group, [item], new HashSet<string>()));
        item.ReminderMinutesBefore = 1440;
        Assert.NotEmpty(ItemInventory.Missing(group, [item], new HashSet<string>()));
    }

    /// <summary>A date that the rule does not have is an appointment of its own, with its own minutes.</summary>
    [Fact]
    public void A_single_date_of_a_series_has_its_own_minutes()
    {
        RawEvent e = Row(Utc(2020, 3, 4, 8), "Europe/Copenhagen", "RRULE:FREQ=WEEKLY;COUNT=2", "RDATE;TZID=Europe/Copenhagen:20200329T090000");
        e.Alarms.Add(new RawSideText("BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-P1D\r\nEND:VALARM\r\n"));
        AppointmentRecord item = CalendarEventMapper.Map(new RawEventGroup { Master = e }, out var warnings)!;
        Assert.DoesNotContain("reminder-clock-change", warnings.Classified().Select(w => w.Code));
        Assert.Equal((1440, 1380), (item.ReminderMinutesBefore, Assert.Single(item.Others).ReminderMinutesBefore));
    }

    [Theory]
    [InlineData("answered")]
    [InlineData("deleted")]
    [InlineData("cancelled")]
    [InlineData("no zone change")]
    [InlineData("single")]
    public void A_reminder_that_still_comes_at_its_time_is_not(string kind)
    {
        RawEvent e = Row(Utc(2020, 3, 1, 8), kind == "no zone change" ? "Asia/Tokyo" : "Europe/Copenhagen", kind == "single" ? [] : ["RRULE:FREQ=WEEKLY;COUNT=6"]);
        if (kind == "single") (e.EventStart, e.EventEnd) = (Micros(Utc(2020, 3, 29, 7)), Micros(Utc(2020, 3, 29, 8)));
        if (kind == "answered") e.AlarmLastAck = Micros(Utc(2020, 3, 28, 12));
        if (kind == "cancelled") e.IcalStatus = "CANCELLED";
        if (kind == "deleted") e.Recurrence.Add(new RawSideText("EXDATE;TZID=Europe/Copenhagen:20200329T090000"));
        e.Alarms.Add(new RawSideText("BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-P1D\r\nEND:VALARM\r\n"));
        CalendarEventMapper.Map(new RawEventGroup { Master = e }, out var warnings);
        Assert.DoesNotContain("reminder-clock-change", warnings.Classified().Select(w => w.Code));
    }

    /// <summary>One date was moved to the day of the change, and another away from it.</summary>
    [Fact]
    public void A_changed_date_has_its_own_minutes()
    {
        const string alarm = "BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-P1D\r\nEND:VALARM\r\n";
        RawEvent e = Row(Utc(2020, 3, 4, 8), "Europe/Copenhagen", "RRULE:FREQ=WEEKLY;COUNT=6"), o = Row(Utc(2020, 3, 29, 7), "Europe/Copenhagen");
        (o.RecurrenceId, o.RecurrenceIdTz) = (Micros(Utc(2020, 3, 25, 8)), "Europe/Copenhagen");
        e.Alarms.Add(new RawSideText(alarm)); o.Alarms.Add(new RawSideText(alarm));
        RawEventGroup group = new() { Master = e, Overrides = [o] };
        AppointmentRecord item = CalendarEventMapper.Map(group, out var warnings)!;
        Assert.Empty(warnings);
        Assert.Equal(1380, Assert.Single(item.Exceptions).ReminderMinutesBefore);
        Assert.Empty(ItemInventory.Missing(group, [item], new HashSet<string>()));
    }

    // ---- Two changed whole days in a row ----

    /// <summary>The second was compared with the first, so a right PST was withheld.</summary>
    [Fact]
    public void Each_of_two_changed_days_in_a_row_is_compared_with_its_own()
    {
        static RawEvent Day(int day, string title, params string[] rules) { RawEvent e = Row(Utc(2027, 6, day), "floating", rules); (e.Flags, e.EventEnd, e.Title) = (8, Micros(Utc(2027, 6, day + 1)), title); return e; }
        static RawEvent Changed(int day, string title) { RawEvent e = Day(day, title); (e.RecurrenceId, e.RecurrenceIdTz) = (Micros(Utc(2027, 6, day)), "floating"); return e; }
        RawEventGroup group = new() { Master = Day(1, "Series", "RRULE:FREQ=DAILY;COUNT=5"), Overrides = [Changed(2, "One"), Changed(3, "Two")] };
        AppointmentRecord item = CalendarEventMapper.Map(group, out _)!;
        Assert.Empty(ItemInventory.Missing(group, [item], new HashSet<string>()));
        item.Exceptions = [item.Exceptions[0]];     // and one that is not there is still missed
        Assert.NotEmpty(ItemInventory.Missing(group, [item], new HashSet<string>()));
    }

    // ---- A time that is taken out of whole days ----

    /// <summary>Thunderbird 162 still shows the date (dayexz in thunderbird-rules.json), and so does Outlook. The line is not lost.</summary>
    [Theory]
    [InlineData(8, "EXDATE:20270602T000000Z", true)]
    [InlineData(8, "EXDATE;VALUE=DATE:20270602", false)]
    [InlineData(8, "EXDATE;VALUE=DATE:20270602,20280602", true)]     // the series has no such date
    [InlineData(0, "EXDATE:20270602T000000Z", false)]
    [InlineData(0, "EXDATE:20270602T010000Z", true)]
    [InlineData(0, "EXDATE;VALUE=DATE:20270602", false)]
    public void A_line_that_takes_no_date_out_is_in_a_field(int flags, string line, bool kept)
    {
        RawEvent e = Row(Utc(2027, 6, 1), flags == 8 ? "floating" : "UTC", "RRULE:FREQ=DAILY;COUNT=4", line);
        (e.Flags, e.EventEnd) = (flags, Micros(Utc(2027, 6, 2)));
        RawEventGroup group = new() { Master = e }; bool unknown = false;
        AppointmentRecord item = CalendarEventMapper.Map(group, out var warnings)!;
        Assert.Equal(kept ? [line] : [], item.UserFields.Where(f => f.Name == "Repeat rule").Select(f => f.Value));
        Assert.Equal(kept, warnings.Classified().Any(w => w.Code == "values-in-user-fields"));
        Assert.Equal(kept && !line.Contains(',') ? 0 : 1, item.DeletedOccurrences.Count);
        Assert.Empty(ItemInventory.Missing(group, [item], new HashSet<string>(), () => unknown = true));
        Assert.False(unknown);
        item.UserFields = [];
        Assert.Equal(kept, ItemInventory.Missing(group, [item], new HashSet<string>()).Contains("EXDATE"));
    }

    // ---- The reminder and the due time of a repeated task over a change of the clock ----

    /// <summary>Two weekends in March 2027. In the second one the clocks change on Sunday 28 March, and the first one is done.</summary>
    [Fact]
    public void The_dates_of_a_task_go_back_on_the_clock()
    {
        RawTodo t = Task(Utc(2027, 3, 21, 9), "Europe/Copenhagen", "RRULE:FREQ=WEEKLY;COUNT=2");
        (t.TodoEntry, t.TodoEntryTz) = (Micros(Utc(2027, 3, 20, 8)), "Europe/Copenhagen");      // Saturday 09:00 to Sunday 10:00
        t.Alarms.Add(new RawSideText("BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER;RELATED=END:-PT4H\r\nEND:VALARM\r\n"));       // Sunday at 06:00
        RawTodo done = Task(Utc(2027, 3, 21, 9), "Europe/Copenhagen");
        (done.TodoEntry, done.TodoEntryTz, done.RecurrenceId, done.RecurrenceIdTz, done.IcalStatus) = (t.TodoEntry, t.TodoEntryTz, t.TodoEntry, t.TodoEntryTz, "COMPLETED");
        TaskRecord item = CalendarTaskMapper.Map(new RawTodoGroup { Master = t, Overrides = [done] }, out _)!;
        TaskRecord last = item.Others.Append(item).Single(i => i.Status != TaskStatusKind.Complete);
        Assert.Equal(new DateTimeOffset(Utc(2027, 3, 28, 4)), last.ReminderTime);
        Assert.Contains("2027-03-28 10:00", last.UserFields.Single(f => f.Name == "Due time").Value);
    }

    [Theory]
    [InlineData(null, "RRULE:FREQ=WEEKLY", false)]
    [InlineData(null, "RRULE:FREQ=WEEKLY;COUNT=4", false)]
    [InlineData("Europe/Copenhagen", "RRULE:FREQ=WEEKLY", true)]
    [InlineData("Europe/Copenhagen", "RRULE:FREQ=WEEKLY;COUNT=2", false)]
    [InlineData("Europe/Copenhagen", "RRULE:FREQ=WEEKLY;COUNT=4", true)]
    [InlineData("Europe/Copenhagen", "RRULE:FREQ=WEEKLY;COUNT=4", false, "CANCELLED")]
    [InlineData("Asia/Tokyo", "RRULE:FREQ=WEEKLY", true)]                   // a task for each of the two clock times, and after 20 years one for both
    [InlineData("Asia/Tokyo", "RRULE:FREQ=WEEKLY;COUNT=2", false)]
    [InlineData("Asia/Tokyo", "RRULE:FREQ=WEEKLY;COUNT=100", false)]
    [InlineData("Australia/Sydney", "RRULE:FREQ=DAILY", true)]             // three clock times, and a pattern with too many days to leave out is two
    public void A_repeated_task_that_reminds_at_another_time_is_reported(string? zone, string rule, bool told, string? status = null)
    {
        // Outlook 16 goes by the clock of this computer. So only a zone that changes its clock on other days makes a difference.
        zone ??= TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out string? here) ? here : TimeZoneInfo.Local.Id;
        TimeSpan Apart(int month) => TimeZoneInfo.FindSystemTimeZoneById(zone).GetUtcOffset(Utc(2027, month, 10, 9)) - TimeZoneInfo.Local.GetUtcOffset(Utc(2027, month, 10, 9));
        told &= Apart(3) != Apart(7);
        RawTodo t = Task(Utc(2027, 3, 15, 9), zone, rule);
        t.IcalStatus = status;
        t.Alarms.Add(new RawSideText("BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-PT15M\r\nEND:VALARM\r\n"));
        CalendarTaskMapper.Map(new RawTodoGroup { Master = t }, out var warnings);
        // Only dates more than 20 years ahead are a known limitation. In another zone the nearer dates have a task for each clock time.
        IssueOrigin origin = zone is "Asia/Tokyo" or "Australia/Sydney" ? IssueOrigin.Destination : IssueOrigin.Converter;
        Assert.Equal(told, warnings.Classified().Any(w => w.Code == "reminder-clock-change" && w.Origin == origin));
        if (origin == IssueOrigin.Destination) Assert.DoesNotContain(warnings.Classified(), w => w.Code == "reminder-clock-change" && w.Origin == IssueOrigin.Converter);
    }

    // ---- How far a series without an end is compared ----

    /// <summary>The last and the fourth Friday of February are the same day until 2036. With every third year that comes round only after 84 years.</summary>
    [Theory]
    [InlineData(2009, 1)]
    [InlineData(2009, 3)]
    public void A_pattern_that_differs_only_after_many_years_is_found(int year, int interval)
    {
        RawEvent e = Row(Utc(year, 2, 27, 8), "Europe/Copenhagen", $"RRULE:FREQ=YEARLY;INTERVAL={interval};BYMONTH=2;BYDAY=-1FR");
        RawEventGroup group = new() { Master = e };
        AppointmentRecord item = CalendarEventMapper.Map(group, out _)!;
        Assert.Empty(ItemInventory.Missing(group, [item], new HashSet<string>()));
        Assert.Equal(-1, item.Recurrence!.NthOccurrence);
        item.Recurrence.NthOccurrence = 4;
        Assert.NotEmpty(ItemInventory.Missing(group, [item], new HashSet<string>()));
    }

    /// <summary>29 February comes every twelfth year here, and the first two are taken out. The later ones were left out without a word.</summary>
    [Fact]
    public void Dates_long_after_the_last_deleted_one_are_there()
    {
        RawEvent e = Row(Utc(2026, 9, 15, 7), "Europe/Copenhagen", "RRULE:FREQ=YEARLY;INTERVAL=3;BYMONTH=2,9;BYMONTHDAY=29,15", "EXDATE;TZID=Europe/Copenhagen:20320229T090000,20440229T090000,20530915T090000");
        RawEventGroup group = new() { Master = e };
        AppointmentRecord item = CalendarEventMapper.Map(group, out var warnings)!;
        AppointmentRecord[] items = [item, .. item.Others];
        Assert.Contains(items, i => i.StartUtc == Utc(2056, 2, 29, 8));
        Assert.DoesNotContain("recurrence-end-added", warnings.Classified().Select(w => w.Code));
        Assert.Empty(ItemInventory.Missing(group, items, new HashSet<string>()));
    }

    /// <summary>A pattern that was made from the last dates went on for ever and had dates of its own from 2089 on.</summary>
    [Fact]
    public void A_pattern_made_from_the_last_dates_does_not_go_on_with_others()
    {
        RawEvent e = Row(Utc(2026, 7, 3, 9), "Europe/Copenhagen", "RRULE:FREQ=YEARLY;INTERVAL=3;BYDAY=1MO;BYMONTH=12,5,2,10;BYMONTHDAY=1");
        RawEventGroup group = new() { Master = e };
        AppointmentRecord item = CalendarEventMapper.Map(group, out _)!;
        foreach (AppointmentRecord i in item.Others.Append(item).Where(i => i.Recurrence is { EndKind: RecurrenceEndKind.NoEnd }))
            Assert.All(RecurrencePlanner.OutlookDates(i.Recurrence!, i.Recurrence!.FirstStartLocal.Date, new DateTime(2150, 1, 1)), d => Assert.Equal((DayOfWeek.Monday, 1, 0), (d.DayOfWeek, d.Day, (d.Year - 2026) % 3)));
        Assert.Empty(ItemInventory.Missing(group, [item, .. item.Others], new HashSet<string> { "recurrence-end-added" }));
    }

    // ---- Series of which only changed or extra dates are left ----

    /// <summary>Only the changed first date and an extra one at another time are left. Both are right, and the check said that a value was missing.</summary>
    [Fact]
    public void An_extra_date_at_another_time_is_no_missing_value()
    {
        RawEvent e = Row(Utc(2027, 6, 1, 8), "UTC", "RRULE:FREQ=DAILY;COUNT=2", "EXDATE:20270602T080000Z", "RDATE:20270610T100000Z"), o = Row(Utc(2027, 6, 1, 8), "UTC");
        (o.RecurrenceId, o.RecurrenceIdTz) = (o.EventStart, "UTC");
        RawEventGroup group = new() { Master = e, Overrides = [o] };
        AppointmentRecord item = CalendarEventMapper.Map(group, out _)!;
        Assert.Empty(ItemInventory.Missing(group, [item, .. item.Others], new HashSet<string>()));
        AppointmentRecord extra = item.Others.Append(item).Single(i => i.StartUtc == Utc(2027, 6, 10, 10));
        (extra.StartUtc, extra.EndUtc) = (extra.StartUtc.AddHours(1), extra.EndUtc.AddHours(1));
        Assert.NotEmpty(ItemInventory.Missing(group, [item, .. item.Others], new HashSet<string>()));
    }

    /// <summary>Each date of the series was changed and has no reminder, so the series does not remind either. With one unchanged date it has to.</summary>
    [Theory]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public void A_series_with_only_changed_dates_needs_no_reminder(int count, bool needed)
    {
        RawEvent Changed(int day) { RawEvent o = Row(Utc(2027, 6, day, 9), "UTC"); (o.RecurrenceId, o.RecurrenceIdTz) = (Micros(Utc(2027, 6, day, 8)), "UTC"); return o; }
        RawEvent e = Row(Utc(2027, 6, 1, 8), "UTC", $"RRULE:FREQ=DAILY;COUNT={count}");
        e.Alarms.Add(new RawSideText("BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-PT15M\r\nEND:VALARM\r\n"));
        RawEventGroup group = new() { Master = e, Overrides = [Changed(1), Changed(2)] };
        AppointmentRecord item = CalendarEventMapper.Map(group, out _)!;
        Assert.Empty(ItemInventory.Missing(group, [item], new HashSet<string>()));
        item.ReminderDone = true;
        Assert.Equal(needed, ItemInventory.Missing(group, [item], new HashSet<string>()).Count > 0);
    }

    // ---- The zone of a task ----

    /// <summary>Outlook has no zone for a task, and its fields have the time of this computer. Without the zone the later dates of a series, and a time that floats, were not to be known.</summary>
    [Theory]
    [InlineData("Asia/Kolkata", "Asia/Kolkata", "Asia/Kolkata", "Asia/Kolkata")]
    [InlineData("floating", "Asia/Kolkata", "floating", "Asia/Kolkata")]
    [InlineData(null, null, "floating", "floating")]
    [InlineData("Example/Nowhere", "Example/Nowhere", "Example/Nowhere", "Example/Nowhere")]
    public void The_zone_of_a_task_is_kept(string? start, string? due, string startKept, string dueKept)
    {
        RawTodo t = Task(Utc(2027, 6, 21, 9), due!, "RRULE:FREQ=DAILY;INTERVAL=5");
        (t.TodoEntry, t.TodoEntryTz) = (Micros(Utc(2027, 6, 20, 8)), start);
        RawTodoGroup group = new() { Master = t };
        TaskRecord item = CalendarTaskMapper.Map(group, out _)!;
        Assert.Equal([$"Start time zone={startKept}", $"Due time zone={dueKept}"], item.UserFields.Where(f => f.Name.EndsWith("zone", StringComparison.Ordinal)).Select(f => $"{f.Name}={f.Value}"));
        var said = new HashSet<string> { "values-in-user-fields" };
        Assert.Empty(ItemInventory.Missing(group, [item], said));
        item.UserFields = item.UserFields.Where(f => f.Name != "Due time zone").ToList();
        Assert.Contains("the zone of DUE", ItemInventory.Missing(group, [item], said));
    }

    [Fact]
    public void The_zone_of_this_computer_and_of_a_whole_day_is_not_written()
    {
        RawTodo here = Task(Utc(2027, 6, 21, 9), TimeZoneInfo.Local.Id), day = Task(Utc(2027, 6, 21), "floating"); day.Flags = 8;
        foreach (RawTodo t in new[] { here, day })
            Assert.DoesNotContain(CalendarTaskMapper.Map(new RawTodoGroup { Master = t }, out _)!.UserFields, f => f.Name.EndsWith("zone", StringComparison.Ordinal));
    }

    // ---- The days of a repeated task from another zone (these need a computer with a clock like that of Copenhagen) ----

    /// <summary>It is due at 22:30 UTC: 00:30 on the next day here in summer, and 23:30 on the same day in winter. Outlook keeps the number of days between start and due.</summary>
    [Fact]
    public void A_task_that_is_due_on_another_day_in_winter_becomes_a_task_for_summer_and_one_for_winter()
    {
        if (!TimeZoneInfo.Local.HasSameRules(TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen"))) return;
        RawTodo t = Task(Utc(2027, 10, 22, 22).AddMinutes(30), "UTC", "RRULE:FREQ=WEEKLY;COUNT=4");
        (t.TodoEntry, t.TodoEntryTz) = (Micros(Utc(2027, 10, 22, 20)), "UTC");
        RawTodoGroup group = new() { Master = t };
        TaskRecord item = CalendarTaskMapper.Map(group, out _)!;
        TaskRecord[] all = [item, .. item.Others];
        Assert.Empty(ItemInventory.Missing(group, all, new HashSet<string>()));
        Assert.Equal(["10-22 10-23 2027-10-29", "11-05 11-05 2027-11-12"], all.Select(i => $"{i.StartDate:MM-dd} {i.DueDate:MM-dd} {i.Recurrence!.LastDay:yyyy-MM-dd}").Order());
        Assert.All(all, i => Assert.True(i.Recurrence!.LeftOut.Length == 0 && i.Recurrence.Moved.Length == 0));
        TaskRecord winter = all.Single(i => i.DueDate!.Value.Day == 5);
        winter.DueDate = winter.DueDate!.Value.AddDays(1);
        Assert.Contains("the day of DUE", ItemInventory.Missing(group, all, new HashSet<string>()));
    }

    /// <summary>Thursday and Sunday evening in New York are Friday and Monday here. That Monday belongs to the week before it.</summary>
    [Fact]
    public void The_week_of_a_moved_pattern_begins_a_day_later_too()
    {
        if (!TimeZoneInfo.Local.HasSameRules(TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen"))) return;
        RawTodo t = Task(Utc(2027, 1, 15, 1), "America/New_York", "RRULE:FREQ=WEEKLY;INTERVAL=2;BYDAY=TH,SU;WKST=MO");
        RawTodoGroup group = new() { Master = t };
        TaskRecord item = CalendarTaskMapper.Map(group, out _)!;
        Assert.Equal(["01-15", "01-18", "01-29", "02-01"], RecurrencePlanner.OutlookDates(item.Recurrence!, item.DueDate!.Value.Date, new DateTime(2027, 2, 10)).Select(d => d.ToString("MM-dd")));
        Assert.Empty(ItemInventory.Missing(group, [item, .. item.Others], new HashSet<string>()));
    }

    // ---- A first date without a zone, within which the clock changes: Thunderbird takes the hours of the clock ----

    [Theory]
    [InlineData("floating", "RRULE:FREQ=WEEKLY;COUNT=3", 27 * 60)]
    [InlineData("floating", null, 26 * 60)]
    [InlineData("floating", "RRULE:FREQ=WEEKLY;COUNT=3\nRDATE:20270407T130000", 27 * 60)]
    [InlineData("Europe/Copenhagen", "RRULE:FREQ=WEEKLY;COUNT=3", 26 * 60)]     // here it takes those that pass
    public void A_floating_series_over_a_clock_change_has_the_hours_of_the_clock(string zone, string? rule, int minutes)
    {
        if (!TimeZoneInfo.Local.HasSameRules(TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen"))) return;
        DateTime from = new(2027, 3, 27, 13, 0, 0, DateTimeKind.Utc), to = new(2027, 3, 28, 16, 0, 0, DateTimeKind.Utc);
        if (zone != "floating") (from, to) = (from.AddHours(-1), to.AddHours(-2));
        RawEvent e = rule is null ? Row(from, zone) : Row(from, zone, rule.Split('\n'));
        e.EventEnd = Micros(to);
        AppointmentRecord item = CalendarEventMapper.Map(new RawEventGroup { Master = e }, out var warnings)!;
        Assert.DoesNotContain(warnings.Classified(), w => w.Code == "series-zone-differs");
        Assert.Equal(TimeSpan.FromHours(26), item.EndUtc - item.StartUtc);      // the first date itself: Saturday 13:00 to Sunday 16:00
        Assert.All(item.Others, o => Assert.Equal(TimeSpan.FromHours(27), o.EndUtc - o.StartUtc));
        Assert.Equal(minutes, (item.ClockLength ?? item.EndUtc - item.StartUtc).TotalMinutes);
    }

    /// <summary>13:00 to 16:00 on the next day. As seen in Thunderbird 162: when the clock changes within the first date, every date ends at 15:00.</summary>
    [Theory]
    [InlineData(27, 3, "RRULE:FREQ=WEEKLY;COUNT=2", "15:00", false)]
    [InlineData(17, 3, "RDATE;TZID=Europe/Copenhagen:20270327T130000", "16:00 16:00", false)]     // the clock changes within the second one
    [InlineData(20, 10, "RDATE;TZID=Europe/Copenhagen:20271030T130000", "16:00 16:00", false)]
    [InlineData(27, 3, "RDATE;TZID=Europe/Copenhagen:20270407T130000", "16:00 15:00", true)]      // the first one keeps the end that it says
    public void Every_date_ends_as_in_Thunderbird(int day, int month, string rule, string ends, bool said)
    {
        TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");
        DateTime U(DateTime clock) => TimeZoneInfo.ConvertTimeToUtc(clock, zone);
        RawEvent e = Row(U(new(2027, month, day, 13, 0, 0)), "Europe/Copenhagen", rule);
        e.EventEnd = Micros(U(new(2027, month, day + 1, 16, 0, 0)));
        AppointmentRecord item = CalendarEventMapper.Map(new RawEventGroup { Master = e }, out var warnings)!;
        // A series has one length for all dates, and Outlook counts it on the clock.
        string End(AppointmentRecord a) => $"{(a.Recurrence is null ? TimeZoneInfo.ConvertTimeFromUtc(a.EndUtc, zone) : TimeZoneInfo.ConvertTimeFromUtc(a.StartUtc, zone) + (a.EndUtc - a.StartUtc)):HH:mm}";
        Assert.Equal(ends, string.Join(" ", item.Others.Append(item).OrderBy(a => a.StartUtc).Select(End)));
        Assert.Equal(said, warnings.Classified().Any(w => w.Code == "series-zone-differs"));
    }

    [Fact]
    public void A_date_with_other_rules_in_Windows_ends_at_the_same_time_too()
    {
        // Saturday 13:00 to Sunday 16:00. Morocco puts the clock back for Ramadan and forward again on a Sunday, so it changes within a date.
        var zone = NodaTime.DateTimeZoneProviders.Tzdb["Africa/Casablanca"];
        DateTime U(DateTime clock) => zone.AtLeniently(NodaTime.LocalDateTime.FromDateTime(clock)).ToDateTimeUtc();
        string Clock(DateTime utc) => NodaTime.Instant.FromDateTimeUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).InZone(zone).ToDateTimeUnspecified().ToString("HH:mm");
        RawEvent e = Row(U(new(2017, 5, 6, 13, 0, 0)), "Africa/Casablanca", "RRULE:FREQ=WEEKLY;COUNT=12");
        e.EventEnd = Micros(U(new(2017, 5, 7, 16, 0, 0)));
        AppointmentRecord item = CalendarEventMapper.Map(new RawEventGroup { Master = e }, out _)!;
        if (OperatingSystem.IsWindows()) Assert.NotEmpty(item.Others);
        Assert.All(item.Others.Where(o => o.Recurrence is null), o => Assert.Equal(("13:00", "16:00"), (Clock(o.StartUtc), Clock(o.EndUtc))));
    }

    [Fact]
    public void A_floating_task_is_due_at_the_same_time_on_each_date()
    {
        if (!TimeZoneInfo.Local.HasSameRules(TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen"))) return;
        RawTodo t = Task(Utc(2027, 3, 28, 16), "floating", "RDATE:20270410T130000");
        (t.TodoEntry, t.TodoEntryTz) = (Micros(Utc(2027, 3, 27, 13)), "floating");
        TaskRecord item = CalendarTaskMapper.Map(new RawTodoGroup { Master = t }, out _)!;
        Assert.Equal(["2027-03-28 16:00", "2027-04-11 16:00"], item.Others.Append(item).Select(i => i.UserFields.Single(f => f.Name == "Due time").Value).Order());
    }

    // ---- Found by planted faults: no test noticed them ----

    /// <summary>The clock changes between the reminder and the start of the second date.</summary>
    [Fact]
    public void A_date_with_its_own_minutes_keeps_its_version()
    {
        RawEvent e = Row(Utc(2027, 3, 21, 8), "Europe/Copenhagen", "RRULE:FREQ=WEEKLY;COUNT=2");
        e.Properties.Add(new RawProperty("SEQUENCE", "2"u8.ToArray(), null, null));
        e.Alarms.Add(new RawSideText("BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-P1D\r\nEND:VALARM\r\n"));
        RawEventGroup group = new() { Master = e };
        AppointmentRecord item = CalendarEventMapper.Map(group, out _)!;
        AppointmentException one = Assert.Single(item.Exceptions);
        Assert.Equal((1380, 2), (one.ReminderMinutesBefore, one.Sequence));
        Assert.Empty(ItemInventory.Missing(group, [item], new HashSet<string>()));
    }

    /// <summary>A changed date that the rule does not have. It is an appointment of its own, that is said, and only one item stands for the event.</summary>
    [Fact]
    public void A_changed_date_outside_the_rule_is_told_and_has_no_ID()
    {
        RawEvent e = Row(Utc(2027, 6, 1, 8), "UTC", "RRULE:FREQ=DAILY;COUNT=2"), o = Row(Utc(2027, 6, 9, 9), "UTC");
        (o.RecurrenceId, o.RecurrenceIdTz) = (Micros(Utc(2027, 6, 9, 8)), "UTC");
        e.Id = o.Id = "040000008200E00074C5B7101A82E00800000000" + "00112233445566770000000000000000" + "10000000" + "000102030405060708090A0B0C0D0E0F";
        AppointmentRecord item = CalendarEventMapper.Map(new RawEventGroup { Master = e, Overrides = [o] }, out var warnings)!;
        Assert.Contains("occurrence-separate", warnings.Classified().Select(w => w.Code));
        Assert.NotNull(item.GlobalObjectId);
        Assert.Null(Assert.Single(item.Others).GlobalObjectId);
    }

    /// <summary>A PST has no time before 1601, and .NET none before the year 1. It cost the whole item, or the time of the conversion took its place.</summary>
    [Theory]
    [InlineData(-62135683200000000, "00001231T000000Z")]
    [InlineData(-14831769600000000, "15000101T000000Z")]
    public void A_time_of_creation_that_a_PST_cannot_have_is_in_a_field(long micros, string written)
    {
        RawEvent e = Row(Utc(2027, 6, 1, 8), "UTC"); RawTodo t = Task(Utc(2027, 6, 1, 8), "UTC");
        (e.TimeCreated, e.LastModified, t.TimeCreated, t.LastModified) = (micros, micros, micros, micros);
        AppointmentRecord item = CalendarEventMapper.Map(new RawEventGroup { Master = e }, out _)!;
        TaskRecord task = CalendarTaskMapper.Map(new RawTodoGroup { Master = t }, out _)!;
        foreach (var (made, changed, fields) in new[] { (item.CreatedUtc, item.ModifiedUtc, item.UserFields), (task.CreatedUtc, task.ModifiedUtc, task.UserFields) })
        {
            Assert.Null(made);
            Assert.Null(changed);
            Assert.Equal([written, written], fields.Where(f => f.Name is "Created" or "Last-Modified").Select(f => f.Value));
        }
    }

    [Fact]
    public void One_later_date_with_another_reminder_is_a_task_of_its_own()
    {
        bool here = TimeZoneInfo.Local.GetUtcOffset(Utc(2027, 3, 21, 9)) != TimeZoneInfo.Local.GetUtcOffset(Utc(2027, 3, 28, 9));     // the clock of this computer changes
        RawTodo t = Task(Utc(2027, 3, 21, 9), here ? "Asia/Tokyo" : "Europe/Copenhagen", "RRULE:FREQ=WEEKLY;COUNT=2");
        t.Alarms.Add(new RawSideText("BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-PT15M\r\nEND:VALARM\r\n"));
        TaskRecord item = CalendarTaskMapper.Map(new RawTodoGroup { Master = t }, out var warnings)!;
        // In one task Outlook would remind an hour off on the second date. Each has the moment of Thunderbird, so there is nothing to report but the two tasks.
        Assert.Equal([new DateTimeOffset(Utc(2027, 3, 21, 8).AddMinutes(45)), new DateTimeOffset(Utc(2027, 3, 28, 8).AddMinutes(45))], item.Others.Append(item).Select(i => i.ReminderTime!.Value).Order());
        Assert.All(item.Others.Append(item), i => Assert.Null(i.Recurrence));
        Assert.Contains("recurrence-split", warnings.Classified().Select(w => w.Code));
        Assert.DoesNotContain("reminder-clock-change", warnings.Classified().Select(w => w.Code));
    }

    /// <summary>The evening in New York is the next day here, also for the last date.</summary>
    [Fact]
    public void The_end_of_a_moved_pattern_moves_too()
    {
        if (!TimeZoneInfo.Local.HasSameRules(TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen"))) return;
        RawTodoGroup group = new() { Master = Task(Utc(2027, 1, 15, 1), "America/New_York", "RRULE:FREQ=WEEKLY;BYDAY=TH;UNTIL=20270129T010000Z") };
        TaskRecord item = CalendarTaskMapper.Map(group, out _)!;
        Assert.Equal(new DateTime(2027, 1, 29), item.Recurrence!.LastDay);
        Assert.Empty(ItemInventory.Missing(group, [item], new HashSet<string>()));
    }

    [Fact]
    public void A_reminder_that_was_put_off_stays_with_its_date_of_a_task()
    {
        RawTodo t = Task(Utc(2027, 6, 1, 8), "UTC", "RDATE:20270610T080000Z");
        t.Alarms.Add(new RawSideText("BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-PT15M\r\nEND:VALARM\r\n"));
        t.Properties.Add(new RawProperty($"X-MOZ-SNOOZE-TIME-{Micros(Utc(2027, 6, 10, 8))}", "20270610T093000Z"u8.ToArray(), null, null));
        TaskRecord item = CalendarTaskMapper.Map(new RawTodoGroup { Master = t }, out _)!;
        TaskRecord[] all = [item, .. item.Others];
        Assert.Equal(new DateTimeOffset(Utc(2027, 6, 10, 9).AddMinutes(30)), all.Single(i => i.DueDate!.Value.Day == 10).ReminderSnoozedTo);
        Assert.Null(all.Single(i => i.DueDate!.Value.Day == 1).ReminderSnoozedTo);
    }

    [Fact]
    public void Later_dates_of_a_task_that_are_missing_are_told()
    {
        CalendarEventMapper.UtcNow = new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
        if (!TimeZoneInfo.Local.HasSameRules(TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen"))) return;
        RawTodo t = Task(Utc(2027, 10, 22, 22).AddMinutes(30), "UTC", "RRULE:FREQ=WEEKLY");
        (t.TodoEntry, t.TodoEntryTz) = (Micros(Utc(2027, 10, 22, 20)), "UTC");
        CalendarTaskMapper.Map(new RawTodoGroup { Master = t }, out var warnings);
        // Two tasks stand for 60 years of it, one for the dates in summer and one for those in winter.
        // The later dates are not in the PST. That is a known limitation after 60 years.
        Assert.Contains(warnings.Classified(), w => w.Code == "recurrence-end-added" && w.Origin == IssueOrigin.Destination && w.Message.Contains("after 2087"));
    }

    [Fact]
    public void A_task_that_ends_in_the_far_future_is_a_known_limitation_as_an_event_is()
    {
        RawTodo t = Task(new DateTime(2027, 1, 31), "floating", "RRULE:FREQ=MONTHLY;BYMONTHDAY=31");
        CalendarTaskMapper.Map(new RawTodoGroup { Master = t }, out var warnings);
        Assert.Contains(warnings.Classified(), w => w.Code == "recurrence-end-added" && w.Origin == IssueOrigin.Destination && w.Message.Contains("after 2102"));
    }

    [Theory, InlineData(0), InlineData(1), InlineData(2)]
    public void The_version_of_an_appointment_is_stored(int version)
    {
        RawEvent e = Row(Utc(2027, 6, 1, 8), "UTC");
        e.Properties.Add(new RawProperty("SEQUENCE", System.Text.Encoding.ASCII.GetBytes($"{version}"), null, null));
        InPst(CalendarEventMapper.Map(new RawEventGroup { Master = e }, out _)!, (m, id) => { Assert.Equal(version, m.PC.GetInt32Property(id(0x8201)) ?? 0); return 0; });
    }

    /// <summary>The first date is answered. The reminder of the second one was put off to a time before its own, and Thunderbird does not remind earlier for that.</summary>
    [Theory]
    [InlineData(7, 7, 45)]
    [InlineData(9, 9, 0)]
    public void A_reminder_never_comes_earlier_for_being_put_off(int to, int hour, int minute)
    {
        RawEvent e = Row(Utc(2027, 6, 1, 8), "UTC", "RRULE:FREQ=WEEKLY;COUNT=2");
        e.Alarms.Add(new RawSideText("BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-PT15M\r\nEND:VALARM\r\n"));
        e.AlarmLastAck = Micros(Utc(2027, 6, 1, 8));
        e.Properties.Add(new RawProperty($"X-MOZ-SNOOZE-TIME-{Micros(Utc(2027, 6, 8, 8))}", System.Text.Encoding.ASCII.GetBytes($"20270608T{to:00}0000Z"), null, null));
        Assert.Equal(Utc(2027, 6, 8, hour).AddMinutes(minute), CalendarEventMapper.Map(new RawEventGroup { Master = e }, out _)!.ReminderSignalUtc);
    }

    /// <summary>29 February comes every twelfth year, and five of the other dates are taken out. A pattern for the rest had a date that the source does not have.</summary>
    [Fact]
    public void A_pattern_for_the_rest_of_a_sparse_series_has_no_date_of_its_own()
    {
        RawEvent e = Row(Utc(2025, 3, 22, 5).AddMinutes(30), "Europe/Copenhagen", "RRULE:FREQ=YEARLY;INTERVAL=3;BYMONTH=11,2,9;BYMONTHDAY=31,29",
            "EXDATE;TZID=Europe/Copenhagen:20281129T063000,20311129T063000,20400929T063000,20460929T063000,20550929T063000,20250325T063000");
        RawEventGroup group = new() { Master = e };
        AppointmentRecord item = CalendarEventMapper.Map(group, out var warnings)!;
        AppointmentRecord[] all = [item, .. item.Others];
        string text = string.Join("\n", all.Where(i => i.Recurrence is not null).Select(i => $"{i.Recurrence!.FirstStartLocal:yyyy-MM-dd} {i.Recurrence.Frequency}/{i.Recurrence.Interval} day {i.Recurrence.DayOfMonth} {i.Recurrence.EndKind} {i.Recurrence.LastDay:yyyy-MM-dd} out {string.Join(",", i.DeletedOccurrences.Select(d => d.OriginalStartLocal.ToString("yyyy-MM-dd")))}"));
        Assert.True(ItemInventory.Missing(group, all, warnings.Classified().Select(w => w.Code).ToHashSet()).Count == 0, text);
    }

    /// <summary>Outlook takes 28 February in 2100, which is no leap year.</summary>
    [Theory]
    [InlineData("RRULE:FREQ=YEARLY;INTERVAL=4;BYMONTH=2;BYMONTHDAY=29")]
    [InlineData("RRULE:FREQ=YEARLY;BYMONTH=2;BYMONTHDAY=29")]
    public void The_29th_of_February_is_not_the_28th_in_2100(string rule)
    {
        RawEventGroup group = new() { Master = Row(Utc(2028, 2, 29, 8), "Europe/Copenhagen", rule) };
        AppointmentRecord item = CalendarEventMapper.Map(group, out var warnings)!;
        Assert.Equal(RecurrenceEndKind.NoEnd, item.Recurrence!.EndKind);
        Assert.Empty(item.Others);
        Assert.Contains(item.DeletedOccurrences, d => d.OriginalStartLocal.Date == new DateTime(2100, 2, 28));
        Assert.DoesNotContain("recurrence-end-added", warnings.Classified().Select(w => w.Code));
        Assert.Empty(ItemInventory.Missing(group, [item], new HashSet<string>()));
    }

    /// <summary>
    /// Events of eight months. The first goes over the change in spring, that of 28 March over the one in autumn, and its reminder over the one in spring.
    /// It has its own minutes. The length of the first, 242 days and 23 hours, is added on the clock: 26 November at 12:00.
    /// </summary>
    [Fact]
    public void A_date_with_its_own_minutes_ends_on_the_clock()
    {
        RawEvent e = Row(Utc(2027, 1, 28, 12), "Europe/Copenhagen", "RRULE:FREQ=MONTHLY;COUNT=3");
        e.EventEnd = Micros(Utc(2027, 9, 28, 11));
        e.Alarms.Add(new RawSideText("BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-P1D\r\nEND:VALARM\r\n"));
        AppointmentException one = Assert.Single(CalendarEventMapper.Map(new RawEventGroup { Master = e }, out _)!.Exceptions);
        Assert.Equal((Utc(2027, 11, 26, 11), 1380), (one.NewEndUtc, one.ReminderMinutesBefore));
    }

    /// <summary>For 20 years every date reminds at the time that the clock of the series shows in Thunderbird. The time here comes from the rule, not from the mapper.</summary>
    [Theory]
    [InlineData("RRULE:FREQ=DAILY", "Europe/Copenhagen", false, 1, 40)]
    [InlineData("RRULE:FREQ=DAILY", "Europe/Copenhagen", false, 7, 280)]     // two weeks in each year, so these are few
    [InlineData("RRULE:FREQ=DAILY", "America/New_York", false, 1, 40)]
    [InlineData("RRULE:FREQ=DAILY", "Australia/Sydney", false, 1, 40)]
    [InlineData("RRULE:FREQ=DAILY", "Asia/Tokyo", false, 7, 0)]
    [InlineData("RRULE:FREQ=WEEKLY;BYDAY=SU", "Europe/Copenhagen", false, 1, 40)]
    [InlineData("RRULE:FREQ=DAILY", "floating", true, 1, 40)]
    public void Every_date_of_an_endless_series_reminds_on_the_clock(string rule, string tz, bool days, int before, int most)
    {
        TimeZoneInfo zone = days ? TimeZoneInfo.Local : TimeZoneInfo.FindSystemTimeZoneById(tz);
        if (days && !zone.SupportsDaylightSavingTime) return;
        DateTime first = days ? new(2020, 3, 1) : new(2020, 3, 1, 9, 0, 0);     // a Sunday
        DateTime Of(DateTime clock) => TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(clock, DateTimeKind.Unspecified), zone);
        RawEvent e = Row(days ? DateTime.SpecifyKind(first, DateTimeKind.Utc) : Of(first), tz, rule, days ? "EXDATE;VALUE=DATE:20200302" : $"EXDATE;TZID={tz}:20200302T090000");
        if (days) (e.Flags, e.EventEnd) = (8, Micros(Utc(2020, 3, 2)));
        e.Alarms.Add(new RawSideText($"BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-P{before}D\r\nEND:VALARM\r\n"));
        RawEventGroup group = new() { Master = e };
        AppointmentRecord item = CalendarEventMapper.Map(group, out var warnings)!;

        AppointmentRecord[] parts = [item, .. item.Others];      // a large pattern is divided
        var own = parts.SelectMany(p => p.Exceptions).ToDictionary(x => x.OriginalInstance.OriginalStartUtc);
        Assert.Equal(most, own.Count);
        Assert.All(parts, p => Assert.Equal(item.ReminderMinutesBefore, p.ReminderMinutesBefore));
        DateTime last = own.Count == 0 ? DateTime.MaxValue : own.Values.Max(x => x.OriginalInstance.OriginalStartLocal);
        int near = 0, far = 0;
        for (DateTime d = first; d.Year < 2080; d = d.AddDays(rule.Contains("WEEKLY") ? 7 : 1))
        {
            AppointmentException? x = own.GetValueOrDefault(Of(d));
            bool right = Of(d.AddDays(-before)) == Of(d).AddMinutes(-(x?.ReminderMinutesBefore ?? item.ReminderMinutesBefore));
            if (d > last) { if (!right && d.Year < 2040) near++; else if (!right) far++; continue; }
            Assert.True(right);
            if (x is null) continue;
            // Nothing but the reminder is different.
            Assert.Equal((Of(d), Of(days ? d.AddDays(1) : d.AddHours(1)), true), (x.NewStartUtc!.Value, x.NewEndUtc!.Value, x.ReminderSet));
            Assert.Equal((null, null, null, null, null), (x.Subject, x.Location, x.BusyStatus, x.IsAllDay, x.Body));
        }
        // The report has the number of all others.
        Assert.Equal(0, near);
        int Said(IssueOrigin origin) => warnings.Classified().Where(w => w.Code == "reminder-clock-change" && w.Origin == origin).Sum(w => w.Count);
        Assert.Equal((near, far), (Said(IssueOrigin.Converter), Said(IssueOrigin.Destination)));
        Assert.Empty(ItemInventory.Missing(group, parts, new HashSet<string>()));
    }

    /// <summary>A date that was changed already keeps what was changed, and one that was taken out stays out.</summary>
    [Fact]
    public void An_endless_series_keeps_its_changed_dates()
    {
        const string alarm = "BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-P1D\r\nEND:VALARM\r\n";
        RawEvent e = Row(Utc(2020, 3, 1, 8), "Europe/Copenhagen", "RRULE:FREQ=WEEKLY", "EXDATE;TZID=Europe/Copenhagen:20201025T090000"), o = Row(Utc(2020, 3, 29, 7), "Europe/Copenhagen");
        (o.RecurrenceId, o.RecurrenceIdTz, o.Title) = (Micros(Utc(2020, 3, 29, 7)), "Europe/Copenhagen", "Another title");
        e.Alarms.Add(new RawSideText(alarm)); o.Alarms.Add(new RawSideText(alarm));
        RawEventGroup group = new() { Master = e }; group.Overrides.Add(o);
        AppointmentRecord item = CalendarEventMapper.Map(group, out _)!;
        AppointmentException one = Assert.Single(item.Exceptions, x => x.NewStartUtc!.Value.Year == 2020);
        Assert.Equal(("Another title", 1380), (one.Subject, one.ReminderMinutesBefore));
        Assert.Equal(item.Exceptions.Count, item.Exceptions.Select(x => x.OriginalInstance.OriginalStartUtc).Distinct().Count());
    }
}
