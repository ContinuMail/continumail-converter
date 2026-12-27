// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Writing;

public class OutlookTimeZoneTests
{
    // What Outlook 16 itself writes for an appointment on 1 April 2027.
    private const string NewYork = "2C01000000000000C4FFFFFF00000B0000000100020000000000000000000300000002000200000000000000";
    private const string Romance = "C4FFFFFF00000000C4FFFFFF00000A0000000500030000000000000000000300000005000200000000000000";
    private const string Tokyo = "E4FDFFFF00000000C4FFFFFF0000000000000000000000000000000000000000000000000000000000000000";

    [Theory]
    [InlineData("America/New_York", NewYork)]
    [InlineData("Europe/Copenhagen", Romance)]
    public void The_stored_rule_is_the_one_that_Outlook_writes(string zone, string rule)
    {
        foreach (bool repeats in new[] { false, true })
            Assert.Equal(rule, Stored(zone, null, new DateTime(2027, 4, 1, 14, 0, 0, DateTimeKind.Utc), repeats).Start);
    }

    [Fact]
    public void The_end_keeps_its_own_time_zone()
    {
        var (_, end) = Stored("America/New_York", "Asia/Tokyo", new DateTime(2027, 4, 1, 14, 0, 0, DateTimeKind.Utc), false);
        // Without daylight saving Outlook's own value for the third number is of no effect.
        Assert.Equal(Tokyo[..16], end![..16]);
        Assert.Equal(new string('0', 64), end[24..]);
    }

    [Fact]
    public void An_appointment_from_before_2007_gets_the_rule_of_its_year()
    {
        // The United States changed on the first Sunday of April and the last Sunday of October.
        string rule = Stored("America/New_York", null, new DateTime(2005, 7, 1, 14, 0, 0, DateTimeKind.Utc), false).Start;
        Assert.Equal("00000A0000000500020000000000000000000400000001000200000000000000", rule[24..]);
    }

    [Theory]
    [InlineData("America/New_York")]
    [InlineData("Europe/London")]
    [InlineData("Europe/Dublin")]
    [InlineData("Australia/Sydney")]
    [InlineData("America/Sao_Paulo")]
    [InlineData("Asia/Tokyo")]
    [InlineData("Europe/Moscow")]
    [InlineData("Africa/Casablanca")]
    [InlineData("Asia/Kolkata")]
    public void The_rule_gives_the_right_time_all_through_its_year(string id)
    {
        TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById(id);
        foreach (int year in new[] { 1999, 2005, 2010, 2014, 2024, 2027 })
        {
            var noon = new DateTime(year, 7, 1, 12, 0, 0, DateTimeKind.Utc);
            Assert.Equal(zone.GetUtcOffset(noon), OutlookTimeZone.InYearOf(zone, noon).GetUtcOffset(noon));
            if (id is "Europe/Moscow" or "Africa/Casablanca") continue;     // more or fewer than two changes in some years
            TimeZoneInfo one = OutlookTimeZone.InYearOf(zone, noon);
            for (var day = new DateTime(year, 1, 2, 12, 0, 0, DateTimeKind.Utc); day.Year == year; day = day.AddDays(1))
                Assert.Equal(zone.GetUtcOffset(day), one.GetUtcOffset(day));
        }
    }

    private static (string Start, string? End) Stored(string zone, string? endZone, DateTime start, bool repeats)
    {
        TimeZoneInfo info = TimeZoneInfo.FindSystemTimeZoneById(zone);
        var record = new AppointmentRecord
        {
            Subject = "x", StartUtc = start, EndUtc = start.AddHours(1), TimeZone = info, OriginatingTimeZoneId = zone, EndTimeZoneId = endZone,
        };
        if (repeats)
            record.Recurrence = new RecurrenceSpec
            {
                Frequency = Mail2Pst.Core.Models.RecurrenceFrequency.Daily, Interval = 1, EndKind = RecurrenceEndKind.NoEnd, FirstStartUtc = start,
                FirstStartLocal = TimeZoneInfo.ConvertTimeFromUtc(start, info), 
            };
        string path = Path.Combine(Path.GetTempPath(), $"m2p-tz-{Guid.NewGuid():N}.pst");
        PSTFile? pst = null;
        try
        {
            PSTFile.CreateEmptyStore(path);
            pst = new PSTFile(path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            pst.BeginSavingChanges();
            PSTFolder folder = pst.TopOfPersonalFolders.CreateChildFolder("Calendar", FolderItemTypeName.Appointment);
            new AppointmentWriter().WriteAppointment(pst, folder, record);
            folder.SaveChanges();
            pst.EndSavingChanges();
            pst.CloseFile();
            pst = new PSTFile(path, FileAccess.Read, WriterCompatibilityMode.Outlook2007RTM);
            Appointment read = ((CalendarFolder)pst.TopOfPersonalFolders.FindChildFolder("Calendar")).GetAppointment(0);
            string? Rule(PropertyLongID id) => pst.NameToIDMap.GetIDFromName(new PropertyName(id, PropertySetGuid.PSETID_Appointment)) is { } p
                && read.PC.GetBytesProperty(p) is { } b ? Convert.ToHexString(b[^44..]) : null;
            return (Rule(PropertyLongID.PidLidAppointmentTimeZoneDefinitionStartDisplay)!, Rule(PropertyLongID.PidLidAppointmentTimeZoneDefinitionEndDisplay));
        }
        finally { pst?.CloseFile(); File.Delete(path); }
    }
}
