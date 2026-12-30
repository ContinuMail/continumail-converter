// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Tests.Reverse.Items;
using Mail2Pst.Core.Writing;
using Mail2Pst.Core.Mapping;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Calendar;

/// <summary>Outlook 16 shows one date of a series whose pattern is larger than about 8 KB. So a large one is divided, and is one again on the way back.</summary>
public class LargeSeriesTests
{
    private static readonly CultureInfo C = CultureInfo.InvariantCulture;

    /// <summary>Daily or weekly at 09:00 from 5 January 2026, a Monday.</summary>
    private static string Source(string rule, int changed, int deleted, string title = "Another title", bool reminder = false)
    {
        int step = rule.Contains("WEEKLY") ? 7 : 1;
        DateTime first = new(2026, 1, 5, 9, 0, 0);
        string At(DateTime t) => t.ToString("yyyyMMdd'T'HHmmss", C);
        var s = new StringBuilder("BEGIN:VEVENT\nUID:big\nCREATED:20260101T000000Z\nLAST-MODIFIED:20260101T000000Z\nTRANSP:OPAQUE\nSUMMARY:A\n").Append($"DTSTART;TZID=Europe/Copenhagen:{At(first)}\nDTEND;TZID=Europe/Copenhagen:{At(first.AddHours(1))}\n{rule}\n");
        if (deleted > 0) s.Append("EXDATE;TZID=Europe/Copenhagen:" + string.Join(",", Enumerable.Range(0, deleted).Select(i => At(first.AddDays((2 * i + 1) * step)))) + "\n");
        if (reminder) s.Append("BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:A\nTRIGGER:-P1D\nEND:VALARM\n");
        s.Append("END:VEVENT\n");
        for (int i = 0; i < changed; i++)
        {
            DateTime d = first.AddDays(2 * i * step);
            s.Append($"BEGIN:VEVENT\nUID:big\nCREATED:20260101T000000Z\nLAST-MODIFIED:20260101T000000Z\nTRANSP:OPAQUE\nSUMMARY:{title} {i}\nLOCATION:Room {i}\nPRIORITY:{2 + i % 3}\nRECURRENCE-ID;TZID=Europe/Copenhagen:{At(d)}\nDTSTART;TZID=Europe/Copenhagen:{At(d.AddHours(1))}\nDTEND;TZID=Europe/Copenhagen:{At(d.AddHours(2))}\nEND:VEVENT\n");
        }
        return s.ToString();
    }

    /// <summary>The bytes of the pattern of each series in the file.</summary>
    private static List<byte[]> Patterns(PSTFile file, PSTFolder folder)
    {
        PropertyID id = file.NameToIDMap.GetIDFromName(new PropertyName((PropertyLongID)0x8216, PropertySetGuid.PSETID_Appointment))!.Value;
        return Enumerable.Range(0, folder.MessageCount).Select(i => folder.GetMessage(i).PC.GetBytesProperty(id)).OfType<byte[]>().ToList();
    }

    [Theory]
    [InlineData("RRULE:FREQ=WEEKLY;COUNT=400", 150, 0)]
    [InlineData("RRULE:FREQ=WEEKLY", 150, 0)]
    [InlineData("RRULE:FREQ=WEEKLY", 150, 140)]
    [InlineData("RRULE:FREQ=DAILY;COUNT=6000", 0, 2500)]
    [InlineData("RRULE:FREQ=DAILY", 0, 2500)]
    [InlineData("RRULE:FREQ=DAILY;UNTIL=20400101T080000Z", 40, 1450)]
    [InlineData("RRULE:FREQ=DAILY;COUNT=700", 300, 300)]
    public void A_large_series_is_divided_and_is_one_again_on_the_way_back(string rule, int changed, int deleted)
    {
        string source = Source(rule, changed, deleted);
        var items = new List<AppointmentRecord>(); var sizes = new List<int>();
        var back = CalendarLoop.Run(source, items.Add, (file, folder) => sizes = Patterns(file, folder).Select(p => p.Length).ToList());
        Assert.True(sizes.Count > 1);
        Assert.All(sizes, s => Assert.InRange(s, 1, 6_000 + 200));

        // What Outlook shows, each day by itself.
        TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");
        var shown = new List<string>();
        DateTime end = new(2046, 1, 1);
        foreach (AppointmentRecord a in items)
        {
            if (a.Recurrence is not { } r) { shown.Add($"{TimeZoneInfo.ConvertTimeFromUtc(a.StartUtc, zone):yyyy-MM-dd HH:mm} {a.Subject} {a.Location}"); continue; }
            Assert.Equal(a.StartUtc, r.FirstStartUtc);
            HashSet<DateTime> gone = [.. a.DeletedOccurrences.Select(d => d.OriginalStartLocal.Date), .. a.Exceptions.Select(x => x.OriginalInstance.OriginalStartLocal.Date)];
            List<DateTime> dates = RecurrencePlanner.OutlookDates(r, r.FirstStartLocal.Date, r.LastDay ?? end).ToList();
            Assert.All(gone, d => Assert.Contains(d, dates));
            // What Outlook has no place for is named with its day, in the part that has that day.
            Assert.Equal(a.Exceptions.Where(x => x.Subject is not null).Select(x => $"Priority on {x.OriginalInstance.OriginalStartLocal:yyyy-MM-dd}").Order(), a.UserFields.Select(f => f.Name).Order());
            if (r.EndKind == RecurrenceEndKind.Count) Assert.Equal(dates.Count, r.Count);
            shown.AddRange(dates.Where(d => !gone.Contains(d)).Select(d => $"{d:yyyy-MM-dd} 09:00 {a.Subject} {a.Location}"));
            shown.AddRange(a.Exceptions.Select(x => $"{TimeZoneInfo.ConvertTimeFromUtc(x.NewStartUtc!.Value, zone):yyyy-MM-dd HH:mm} {x.Subject} {x.Location}"));
        }
        int step = rule.Contains("WEEKLY") ? 7 : 1, count = rule.Contains("COUNT=") ? int.Parse(rule[(rule.IndexOf("COUNT=") + 6)..]) : int.MaxValue;
        DateTime first = new(2026, 1, 5), last = rule.Contains("UNTIL") ? new(2040, 1, 1) : end;
        var wanted = new List<string>();
        for (int i = 0; i < count && first.AddDays(i * step) is var d && d <= last; i++)
            if (i % 2 == 1 && i / 2 < deleted) continue;
            else wanted.Add(i % 2 == 0 && i / 2 < changed ? $"{d:yyyy-MM-dd} 10:00 Another title {i / 2} Room {i / 2}" : $"{d:yyyy-MM-dd} 09:00 A ");
        Assert.Equal(wanted.Order(), shown.Where(s => string.CompareOrdinal(s, "2046-01-02") < 0).Order());

        // The way back.
        Assert.Empty(back.Codes);
        Ics[] before = [.. Ics.Read(source).Parts.OrderBy(e => e.First("RECURRENCE-ID"), StringComparer.Ordinal)];
        Ics[] after = [.. back.Events.OrderBy(e => e.First("RECURRENCE-ID"), StringComparer.Ordinal)];
        Assert.Equal(before.Length, after.Length);
        foreach (var (was, now) in before.Zip(after)) Assert.Equal(was.Canon(), now.Canon());
    }

    /// <summary>
    /// Series of many kinds with random deleted and changed dates, some with long titles. The first date of a part gives it its time and its
    /// day of the month, so it is shown, the clock does not skip it, and it is no 28th in a series on the 31st.
    /// </summary>
    [Theory]
    [InlineData("FREQ=DAILY", 9, 0)]
    [InlineData("FREQ=DAILY;COUNT=900", 9, 0)]
    [InlineData("FREQ=DAILY", 2, 30)]      // skipped on one day in March
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=-1", 9, 0)]
    [InlineData("FREQ=WEEKLY;INTERVAL=2;BYDAY=TU,SA", 9, 0)]
    public void Each_part_begins_and_ends_on_a_date_that_is_shown(string rule, int hour, int minute)
    {
        TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");
        long Micros(DateTime clock) => (CalendarEventMapper.LocalToUtc(clock, zone).Ticks - DateTime.UnixEpoch.Ticks) / 10;
        int divided = 0;
        for (int seed = 0; seed < 60; seed++)
        {
            var random = new Random(seed);
            DateTime first = (rule.Contains("MONTHLY") ? new DateTime(2026, 1, 31) : rule.Contains("WEEKLY") ? new(2026, 1, 6) : new DateTime(2026, 1, 5).AddDays(seed)) + new TimeSpan(hour, minute, 0);
            List<DateTime> dates = RecurrenceRule.Parse(rule)!.Dates(first, first.AddYears(40), zone, false).Take(260).ToList();
            RawEvent Row(DateTime at) => new() { Id = "e", Title = "A", EventStart = Micros(at), EventEnd = Micros(at.AddHours(1)), EventStartTz = "Europe/Copenhagen", EventEndTz = "Europe/Copenhagen" };
            var group = new RawEventGroup { Master = Row(first) };
            group.Master.Recurrence.Add(new("RRULE:" + rule));
            var changed = new HashSet<DateTime>(); var gone = new HashSet<DateTime>();
            foreach (DateTime d in dates.Skip(1))
                if (random.Next(10) is var what && what < 3 && !zone.IsInvalidTime(d)) { gone.Add(d.Date); group.Master.Recurrence.Add(new($"EXDATE;TZID=Europe/Copenhagen:{d:yyyyMMdd'T'HHmmss}")); }
                else if (what < 8)
                {
                    RawEvent o = Row(d); (o.RecurrenceId, o.RecurrenceIdTz, o.Title) = (o.EventStart, "Europe/Copenhagen", new string('b', random.Next(20) == 0 ? 900 : 1 + random.Next(60)));
                    group.Overrides.Add(o); changed.Add(d.Date);
                }
            AppointmentRecord item = CalendarEventMapper.Map(group, out var warnings)!;
            AppointmentRecord[] series = [.. item.Others.Prepend(item).Where(a => a.Recurrence is not null).OrderBy(a => a.StartUtc)];
            divided += series.Length - 1;
            for (int i = 0; i < series.Length; i++)
            {
                AppointmentRecord a = series[i]; RecurrenceSpec r = a.Recurrence!; DateTime begin = r.FirstStartLocal;
                Assert.InRange(SeriesSize.Of(a.DeletedOccurrences.Count, a.Exceptions), 1, rule.Contains("MONTHLY") ? SeriesSize.Limit : series.Length == 1 ? SeriesSize.Limit : SeriesSize.Part);
                Assert.Equal(new TimeSpan(hour, minute, 0), begin.TimeOfDay);
                Assert.False(zone.IsInvalidTime(begin));
                Assert.DoesNotContain(begin.Date, gone);
                if (r.DayOfMonth is { } day) Assert.Equal(day, begin.Day);
                if (r.LastDay is { } last && i + 1 < series.Length) { Assert.DoesNotContain(last, gone); Assert.True(last < series[i + 1].Recurrence!.FirstStartLocal.Date); }
            }
            HashSet<DateTime> shown = series.SelectMany(a => RecurrencePlanner.OutlookDates(a.Recurrence!, a.Recurrence!.FirstStartLocal.Date, a.Recurrence.LastDay ?? dates[^1].Date).Except(a.DeletedOccurrences.Select(d => d.OriginalStartLocal.Date)))
                .Concat(item.Others.Where(a => a.Recurrence is null).Select(a => TimeZoneInfo.ConvertTimeFromUtc(a.StartUtc, zone).Date)).Where(d => d <= dates[^1].Date).ToHashSet();
            Assert.Equal(dates.Select(d => d.Date).Where(d => !gone.Contains(d)), shown.Order());
            Assert.Equal(changed.Order(), series.SelectMany(a => a.Exceptions).Select(x => x.OriginalInstance.OriginalStartLocal.Date).Order());
            Assert.Empty(ItemInventory.Missing(group, [item, .. item.Others], warnings.Classified().Select(w => w.Code).ToHashSet()));
        }
        Assert.True(divided > 60);
    }

    /// <summary>A part that somebody changed is an event of its own, and nothing gets lost.</summary>
    [Fact]
    public void A_changed_part_keeps_its_dates()
    {
        var back = CalendarLoop.Run(Source("RRULE:FREQ=WEEKLY;COUNT=400", 150, 0), edit: (_, folder) => { MessageObject n = folder.GetMessage(1); n.PC.SetStringProperty(PropertyID.PidTagSubject, "New"); n.SaveChanges(); });
        Assert.Contains("calendar-event-apart", back.Codes);
        Assert.Equal(150, back.Events.Count(e => e.First("RECURRENCE-ID") is not null));
        Assert.Contains(back.Events, e => e.First("SUMMARY") == "New" && e.First("RRULE") is not null);
    }

    /// <summary>The size that the mapper works out is never less than that of the bytes, and close to it.</summary>
    [Theory]
    [InlineData("A", false)]
    [InlineData("\u5C71\u7530\u0394\u0416 long title", true)]
    public void The_size_is_that_of_the_bytes(string title, bool reminder)
    {
        for (int n = 1; n < 50; n += 16)
        {
            AppointmentRecord? item = null; int size = 0;
            CalendarLoop.Run(Source("RRULE:FREQ=WEEKLY;COUNT=200", n, n / 2, title, reminder), a => item = a, (file, folder) => size = Assert.Single(Patterns(file, folder)).Length);
            Assert.InRange(SeriesSize.Of(item!.DeletedOccurrences.Count, item.Exceptions), size, size + 60 + 12 * n);
        }
    }

    /// <summary>A daily series as Outlook can grow it: every second date is taken out, and some of the others have another title and place.</summary>
    private static AppointmentRecord Undivided(int deleted, int changed)
    {
        DateTime first = new(2026, 1, 5, 9, 0, 0);
        var item = new AppointmentRecord { Subject = "A", StartUtc = DateTime.SpecifyKind(first, DateTimeKind.Utc), EndUtc = DateTime.SpecifyKind(first.AddHours(1), DateTimeKind.Utc) };
        item.Recurrence = new() { Frequency = Core.Models.RecurrenceFrequency.Daily, EndKind = RecurrenceEndKind.NoEnd, FirstStartLocal = first, FirstStartUtc = item.StartUtc };
        RecurrenceInstanceId Id(int day) => new(item.StartUtc.AddDays(day), first.AddDays(day), null, false);
        item.DeletedOccurrences = Enumerable.Range(0, deleted).Select(i => Id(2 * i + 1)).ToList();
        item.Exceptions = Enumerable.Range(1, changed).Select(i => new AppointmentException { OriginalInstance = Id(2 * i), NewStartUtc = item.StartUtc.AddDays(2 * i), NewEndUtc = item.EndUtc.AddDays(2 * i), Subject = $"B {i}", Location = $"Room {i}" }).ToList();
        return item;
    }

    /// <summary>The other direction: Outlook can make such a series itself, and the export has all of it.</summary>
    [Fact]
    public void A_large_series_of_Outlook_is_exported_whole()
    {
        string dir = System.IO.Directory.CreateTempSubdirectory().FullName;
        try
        {
            var writer = new PstWriter();
            string path = Assert.Single(writer.WritePlan(new PstOutputPlan { Name = "A" }, [], [], [], [], [], [new PlannedAppointment { TargetFolderPath = ["Items"], Appointment = Undivided(3_000, 400) }], [], dir, new Core.Reporting.ConversionReport()));
            var file = new PSTFile(path, System.IO.FileAccess.Read);
            try { Assert.InRange(Assert.Single(Patterns(file, file.TopOfPersonalFolders.FindChildFolder("Items"))).Length, 40_000, 80_000); } finally { file.CloseFile(); }
            var back = CalendarLoop.Export(path, ["Items"]);
            Assert.Empty(back.Codes);
            Assert.Equal(401, back.Events.Count);
            Ics series = Assert.Single(back.Events, e => e.First("RRULE") is not null);
            Assert.Equal("FREQ=DAILY", series.First("RRULE"));
            DateTime first = new(2026, 1, 5, 9, 0, 0);
            Assert.Equal(Enumerable.Range(0, 3_000).Select(i => first.AddDays(2 * i + 1).ToString("yyyyMMdd'T'HHmmss'Z'", C)), series.Lines.Where(l => l.StartsWith("EXDATE")).SelectMany(l => Ics.ValueOf(l).Split(',')).Order());
            Assert.Equal(Enumerable.Range(1, 400).Select(i => $"{first.AddDays(2 * i):yyyyMMdd'T'HHmmss'Z'} B {i} Room {i}"),
                back.Events.Where(e => e.First("RRULE") is null).Select(e => $"{e.First("RECURRENCE-ID")} {e.First("SUMMARY")} {e.First("LOCATION")}").Order());
        }
        finally { System.IO.Directory.Delete(dir, true); }
    }

    /// <summary>The check of the written file finds a pattern that Outlook does not show, whoever made it.</summary>
    [Theory]
    [InlineData(1_800, false)]
    [InlineData(2_100, true)]
    public void A_pattern_over_the_limit_is_found_in_the_file(int deleted, bool found)
    {
        string dir = System.IO.Directory.CreateTempSubdirectory().FullName;
        try
        {
            AppointmentRecord item = Undivided(deleted, 0);
            var writer = new PstWriter(); var report = new Core.Reporting.ConversionReport();
            string path = Assert.Single(writer.WritePlan(new PstOutputPlan { Name = "A" }, [], [], [], [], [], [new PlannedAppointment { TargetFolderPath = ["Items"], Appointment = item }], [], dir, report));
            PstReadback.Compare(new[] { path }, writer.Expected, report, default, writer.ExpectedCategories);
            Assert.Equal(found ? new[] { "readback-mismatch" } : [], report.Issues.Select(i => i.Code));
        }
        finally { System.IO.Directory.Delete(dir, true); }
    }

    /// <summary>An invitation is one item, so it cannot be divided. A large one stays an ordinary mail.</summary>
    [Theory]
    [InlineData(40, true)]
    [InlineData(120, false)]
    public void An_invitation_with_too_many_changed_dates_has_no_pattern(int changed, bool fits)
    {
        DateTime first = new(2026, 1, 5, 9, 0, 0);
        var zone = Core.Reverse.MeetingZone.Read(AppointmentWriter.Definition(OutlookTimeZone.InYearOf(TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen"), first)).GetBytes())!;
        var dates = Enumerable.Range(1, changed).Select(i => first.AddDays(i)).Select(d => new Core.Reverse.MeetingSeries.Change(d, d.AddHours(1), d.AddHours(2), "Another title", "A room", null, false)).ToList();
        MeetingPattern? found = MeetingPattern.Of(["RRULE:FREQ=DAILY;COUNT=200"], first, first.AddHours(1), false, zone, dates);
        Assert.Equal(fits, found is not null);
    }

    /// <summary>One date with more text than a series has room for is an appointment of its own.</summary>
    [Fact]
    public void A_date_with_a_very_long_title_stands_alone()
    {
        var items = new List<AppointmentRecord>(); int size = 0;
        CalendarLoop.Run(Source("RRULE:FREQ=WEEKLY;COUNT=20", 2, 0, new string('x', 3_000)), items.Add, (file, folder) => size = Assert.Single(Patterns(file, folder)).Length);
        Assert.Equal(2, items.Count(i => i.Recurrence is null));
        Assert.InRange(size, 1, 6_000);
    }

    /// <summary>Without a zone each date has the hours of the clock, also in a part whose first date is over a change of the clock.</summary>
    [Fact]
    public void Every_part_of_a_series_without_a_zone_has_the_hours_of_the_clock()
    {
        TimeZoneInfo zone = TimeZoneInfo.Local;
        if (!zone.HasSameRules(TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen"))) return;
        static string At(DateTime t) => t.ToString("yyyyMMdd'T'HHmmss", C);
        (List<AppointmentRecord> Items, CalendarLoop.Result Back) Night(DateTime first)
        {
            var items = new List<AppointmentRecord>();
            string source = $"BEGIN:VEVENT\nUID:big\nCREATED:20260101T000000Z\nLAST-MODIFIED:20260101T000000Z\nTRANSP:OPAQUE\nSUMMARY:A\nDTSTART:{At(first)}\nDTEND:{At(first.AddHours(10))}\nRRULE:FREQ=DAILY;COUNT=5000\n" +
                "EXDATE:" + string.Join(",", Enumerable.Range(0, 2400).Select(i => At(first.AddDays(2 * i + 1)))) + "\nEND:VEVENT\n";
            return (items, CalendarLoop.Run(source, items.Add));
        }
        DateTime Clock(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, zone);
        // The second part begins so many days after the first, whenever that is. So it can begin in the night of 25 March 2034.
        DateTime some = new(2026, 1, 5, 20, 7, 0);
        int later = (Clock(Night(some).Items.OrderBy(i => i.StartUtc).ElementAt(1).StartUtc).Date - some.Date).Days;
        var (parts, back) = Night(new DateTime(2034, 3, 25, 20, 7, 0).AddDays(-later));
        AppointmentRecord part = parts.OrderBy(i => i.StartUtc).ElementAt(1);
        Assert.Equal((new DateTime(2034, 3, 25, 20, 7, 0), new DateTime(2034, 3, 26, 6, 7, 0)), (Clock(part.StartUtc), Clock(part.EndUtc)));
        Assert.Equal(TimeSpan.FromHours(10), part.ClockLength);
        Assert.Null(parts.MinBy(i => i.StartUtc)!.ClockLength);     // nothing changes there
        Assert.Empty(back.Codes);
        Assert.Single(back.Events);
    }
}
