// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using Xunit;

namespace Mail2Pst.Core.Tests.Writing;

/// <summary>A date in a zone that nobody knows cannot be compared. That is said, and the check does not fail over it.</summary>
public class SeriesUnknownZoneTests
{
    private static readonly DateTime Start = new(2030, 1, 7, 9, 0, 0, DateTimeKind.Utc);
    private static long Micros(DateTime t) => (t - DateTime.UnixEpoch).Ticks / 10;

    [Theory]
    [InlineData("EXDATE")]
    [InlineData("RDATE")]
    public void DatesInAnUnknownZone_AreNotWorkedOut(string name)
    {
        SeriesDates.Source[] lines = [new("RRULE", null, true, "FREQ=WEEKLY;COUNT=4"), new(name, "Nowhere/Here", true, "20300115T100000")];
        Assert.Null(SeriesDates.Dates(lines, DateTime.SpecifyKind(Start, DateTimeKind.Unspecified), TimeZoneInfo.Utc, false, _ => null));
    }

    [Theory]
    [InlineData("EXDATE")]
    [InlineData("RDATE")]
    public void SeriesWithADateInAnUnknownZone_IsNotCompared(string name)
    {
        var master = new RawEvent { Id = "e", Title = "E", EventStart = Micros(Start), EventStartTz = "UTC", EventEnd = Micros(Start.AddHours(1)), EventEndTz = "UTC" };
        master.Recurrence.AddRange([new("RRULE:FREQ=WEEKLY;COUNT=4"), new($"{name};TZID=Nowhere/Here:20300115T100000")]);
        var group = new RawEventGroup { Master = master };
        AppointmentRecord item = CalendarEventMapper.Map(group, out var warnings)!;
        int said = 0;
        HashSet<string> codes = warnings.Classified().Select(w => w.Code).ToHashSet();
        List<string> missing = ItemInventory.Missing(group, item.Others.Prepend(item).ToList(), codes, () => said++);
        Assert.Empty(missing);
        Assert.Equal(1, said);
    }

    /// <summary>A calendar file from another program that names a zone and does not say what it is, or says it with a long name. The event was written and also counted as skipped.</summary>
    [Theory]
    [InlineData("Customized Time Zone", false, true)]
    [InlineData("Customized Time Zone", true, false)]
    [InlineData("A time zone of the company with a name that is so long that the line has to be folded in the file", true, false)]
    public void AWholeConversion_WritesTheSeriesAndSkipsNothing(string zone, bool rules, bool unchecked_)
    {
        static string Fold(string line) => line.Length > 75 ? line[..75] + "\r\n " + line[75..] : line;
        string block = rules ? "BEGIN:VTIMEZONE\r\n" + Fold("TZID:" + zone) + "\r\nBEGIN:STANDARD\r\nDTSTART:16010101T000000\r\nTZOFFSETFROM:+0300\r\nTZOFFSETTO:+0300\r\nEND:STANDARD\r\nEND:VTIMEZONE\r\n" : "";
        string file = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Example//EN\r\n" + block + "BEGIN:VEVENT\r\nUID:a@example.com\r\nSUMMARY:Weekly\r\n" +
            Fold($"DTSTART;TZID={zone}:20300107T090000") + "\r\nDURATION:PT1H\r\nRRULE:FREQ=WEEKLY;COUNT=4\r\n" + Fold($"EXDATE;TZID={zone}:20300114T090000") + "\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
        DirectoryInfo dir = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(dir.FullName, "team.ics"), output = Path.Combine(dir.FullName, "out");
            File.WriteAllText(path, file);
            Directory.CreateDirectory(output);
            var calendar = new CalendarSourceConfig { StorePath = path, CalId = "", IncludeAppointments = true, IncludeTasks = false, AppointmentFolderPath = ["Calendar"] };
            ConversionReport report = new ConversionRunner().Run(new ConversionConfig { Outputs = [new() { Name = "Out", Sources = [], Calendars = [calendar] }] }, output);
            string all = string.Join("; ", report.Skipped.Select(s => s.Reason).Concat(report.Issues.Select(i => i.Code)));
            Assert.True((report.AppointmentsConverted, report.AppointmentsSkipped) == (1, 0), $"{report.AppointmentsConverted} written, {report.AppointmentsSkipped} skipped: {all}");
            Assert.True(report.Issues.Any(i => i.Code == ItemInventory.NotCompared) == unchecked_, all);
        }
        finally { dir.Delete(true); }
    }
}
