// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using Mail2Pst.Core.Reverse;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

public class MeetingZoneTests
{
    /// <summary>The dates of a series are made with the clock of .NET, and read with our own. Both must show the same time.</summary>
    [Theory]
    [InlineData(60, "19961027T030000", "FREQ=YEARLY;BYDAY=-1SU;BYMONTH=10", 120, "19810329T020000", "FREQ=YEARLY;BYDAY=-1SU;BYMONTH=3")]     // Copenhagen
    [InlineData(600, "20080406T030000", "FREQ=YEARLY;BYDAY=1SU;BYMONTH=4", 660, "20081005T020000", "FREQ=YEARLY;BYDAY=1SU;BYMONTH=10")]    // Sydney
    [InlineData(630, "20080406T020000", "FREQ=YEARLY;BYDAY=1SU;BYMONTH=4", 660, "20081005T020000", "FREQ=YEARLY;BYDAY=1SU;BYMONTH=10")]    // Lord Howe, half an hour
    public void TheClockIsTheSameAllYear(int winter, string toWinter, string winterRule, int summer, string toSummer, string summerRule)
    {
        static string Part(string kind, int from, int to, string start, string rule) => $"BEGIN:{kind}|TZOFFSETFROM:{Text(from)}|TZOFFSETTO:{Text(to)}|DTSTART:{start}|RRULE:{rule}|END:{kind}|";
        static string Text(int minutes) => $"+{minutes / 60:00}{minutes % 60:00}";
        MeetingZone zone = MeetingZone.FromText(("BEGIN:VTIMEZONE|TZID:Here|" + Part("STANDARD", summer, winter, toWinter, winterRule) + Part("DAYLIGHT", winter, summer, toSummer, summerRule) + "END:VTIMEZONE").Split('|'))!.Value.Zone;
        TimeZoneInfo clock = zone.ToTimeZoneInfo()!;
        int seen = 0;
        for (var utc = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc); utc.Year == 2027; utc = utc.AddMinutes(30))
            if (zone.Local(utc) is { } local) { Assert.Equal(TimeZoneInfo.ConvertTimeFromUtc(utc, clock), local); seen++; }     // null: the clock shows it for the second time
        Assert.InRange(seen, 365 * 48 - 2, 365 * 48 - 1);
    }
}
