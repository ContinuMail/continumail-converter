// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reverse.Items;
using Mail2Pst.Core.Writing;
using Xunit;

namespace Mail2Pst.Core.Tests.Calendar;

/// <summary>Ubuntu 24.04 and Debian 13 have the old names of time zones in a package that is not installed. Calendars have them, and .NET turns names of Windows into them.</summary>
public class ZoneNamesTests
{
    // A computer that knows only the new names.
    private static TimeZoneInfo? NewLinux(string id) =>
        id is "Asia/Calcutta" or "India Standard Time" or "Europe/Kiev" or "FLE Standard Time" or "America/Indianapolis" or "US Eastern Standard Time" or "US/Pacific" or "Asia/Saigon" || !TimeZoneInfo.TryFindSystemTimeZoneById(id, out TimeZoneInfo? zone) ? null : zone;

    [Theory]
    [InlineData("Asia/Calcutta", "Asia/Kolkata")]
    [InlineData("India Standard Time", "Asia/Kolkata")]
    [InlineData("Europe/Kiev", "Europe/Kyiv")]
    [InlineData("FLE Standard Time", "Europe/Kyiv")]
    [InlineData("America/Indianapolis", "America/Indiana/Indianapolis")]
    [InlineData("US Eastern Standard Time", "America/Indiana/Indianapolis")]
    [InlineData("US/Pacific", "America/Los_Angeles")]
    [InlineData("Asia/Saigon", "Asia/Ho_Chi_Minh")]
    public void An_old_name_is_found_by_its_new_one(string old, string now)
    {
        TimeZoneInfo zone = ZoneNames.Find(old, NewLinux)!, same = TimeZoneInfo.FindSystemTimeZoneById(now);
        for (var t = new DateTime(2000, 1, 1, 0, 30, 0, DateTimeKind.Utc); t.Year < 2050; t = t.AddDays(5)) Assert.Equal(same.GetUtcOffset(t), zone.GetUtcOffset(t));
    }

    [Theory]
    [InlineData("Asia/Kolkata", "India Standard Time")]
    [InlineData("Europe/Kyiv", "FLE Standard Time")]
    [InlineData("America/Indiana/Indianapolis", "US Eastern Standard Time")]
    [InlineData("India Standard Time", "India Standard Time")]
    [InlineData("UTC", "UTC")]
    public void Outlook_gets_the_name_that_it_knows(string id, string name)
    {
        TimeZoneInfo zone = ZoneNames.Find(id)!;
        Assert.Equal(name, AppointmentWriter.Definition(OutlookTimeZone.InYearOf(zone, new DateTime(2027, 7, 1, 0, 0, 0, DateTimeKind.Utc))).KeyName);
    }

    /// <summary>The zone of the item is the one that the system gave for the name of Windows. The file has the name that Thunderbird had.</summary>
    [Theory]
    [InlineData("Asia/Kolkata", "Asia/Calcutta")]
    [InlineData("Europe/Kyiv", "Europe/Kiev")]
    [InlineData("Europe/Kyiv", "Europe/Kyiv")]
    public void The_file_has_the_name_of_Thunderbird(string system, string wanted)
    {
        TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById(system);
        var item = new ItemZone(new("", 0, 0, null, null), zone);
        Assert.Equal(wanted, new ItemZones().Take(item, wanted, [new DateTime(2027, 7, 5, 9, 0, 0, DateTimeKind.Utc)], fixedTimes: false)?.Name);
    }

    [Theory]
    [InlineData("Europe/Copenhagen")]
    [InlineData("Romance Standard Time")]
    public void A_known_name_is_that_of_the_system(string id) => Assert.Equal(TimeZoneInfo.FindSystemTimeZoneById(id), ZoneNames.Find(id));

    /// <summary>For Windows it is one zone with Paris, whose clock was 50 minutes behind that of Copenhagen in 1905.</summary>
    [Fact]
    public void A_place_keeps_its_own_clock()
    {
        var (zone, _) = AppointmentWriter.ZonesOf(new AppointmentRecord { OriginatingTimeZoneId = "Europe/Copenhagen", StartUtc = new(1905, 1, 7, 9, 0, 0, DateTimeKind.Utc), EndUtc = new(1905, 1, 7, 10, 0, 0, DateTimeKind.Utc) });
        Assert.Equal((1, "Romance Standard Time"), (zone!.BaseUtcOffset.TotalHours, ZoneNames.OfWindows(zone)));
    }

    [Theory]
    [InlineData("Customized Time Zone")]
    [InlineData("Europe/")]
    [InlineData("\\\\")]
    [InlineData("")]
    public void Another_name_is_no_zone(string id) => Assert.Null(ZoneNames.Find(id));

    /// <summary>
    /// Every date of a series with a reminder asks for the zone, and the system takes long to say that it does not know a name.
    /// An event without a start has very many dates. This took a minute.
    /// </summary>
    [Fact]
    public void AnUnknownZoneIsLookedForOnce()
    {
        var row = new RawEvent { Id = "x", Title = "T", EventStartTz = "A zone of nobody" };
        row.Recurrence.Add(new("RRULE:FREQ=DAILY"));
        row.Alarms.Add(new("BEGIN:VALARM\r\nTRIGGER:-PT0M\r\nEND:VALARM"));
        var time = System.Diagnostics.Stopwatch.StartNew();
        Assert.NotNull(CalendarEventMapper.Map(new RawEventGroup { Master = row }, out _));
        Assert.InRange(time.Elapsed.TotalSeconds, 0, 20);
    }
}
