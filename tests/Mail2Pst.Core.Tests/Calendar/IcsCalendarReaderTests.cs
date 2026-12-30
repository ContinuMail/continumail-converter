// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Calendar;
using Xunit;

namespace Mail2Pst.Core.Tests.Calendar;

/// <summary>What Thunderbird makes of such a file (CalICSCalendar and CalIcsParser) is what the import has to see.</summary>
public class IcsCalendarReaderTests
{
    private const string Head = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:x\r\n", Tail = "END:VCALENDAR\r\n";

    private static CalendarReadResult Read(byte[] data)
    {
        string path = Path.GetTempFileName();
        try { File.WriteAllBytes(path, data); return new IcsCalendarReader().Read(path); }
        finally { File.Delete(path); }
    }
    private static CalendarReadResult Read(string text) => Read(Encoding.UTF8.GetBytes(text));
    private static RawEvent One(string lines) => Assert.Single(Read(Head + "BEGIN:VEVENT\r\nUID:a\r\n" + lines.Replace("\n", "\r\n") + "\r\nEND:VEVENT\r\n" + Tail).Calendars.Single().EventGroups).Master!;
    private static long Micros(int year, int month, int day, int hour = 0, int minute = 0) => new DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1000;
    private static string? Property(RawEvent row, string name) => row.Properties.Where(p => p.Key == name).Select(p => Encoding.UTF8.GetString(p.Value!)).SingleOrDefault();

    [Theory]
    [InlineData("")]
    [InlineData("\r\n \r\n")]
    [InlineData(Head + Tail)]
    public void AnEmptyFileIsAnEmptyCalendar(string text)
    {
        RawCalendarRead calendar = Assert.Single(Read(text).Calendars);
        Assert.Empty(calendar.EventGroups);
        Assert.Empty(calendar.TodoGroups);
    }

    /// <summary>Morocco keeps the time of London in winter all year from 20 September 2026, and Cuba did not turn its clocks back that autumn. Zone data that is older puts such an event one hour wrong.</summary>
    [Theory]
    [InlineData("Africa/Casablanca", 2026, 6, 3, 13)]      // before the change
    [InlineData("Africa/Casablanca", 2026, 11, 3, 14)]
    [InlineData("Africa/Casablanca", 2027, 6, 3, 14)]
    [InlineData("America/Havana", 2026, 6, 3, 18)]
    [InlineData("America/Havana", 2026, 12, 2, 18)]
    [InlineData("America/Havana", 2027, 2, 10, 18)]
    [InlineData("Europe/Copenhagen", 2026, 12, 2, 13)]
    public void AnEventAfterACountryChangedItsClocks_HasTheRightHour(string zone, int year, int month, int day, int utc) =>
        Assert.Equal(Micros(year, month, day, utc), One($"DTSTART;TZID={zone}:{year}{month:00}{day:00}T140000\nDURATION:PT1H").EventStart);

    /// <summary>Other programs write the names of Windows, often without rules. Thunderbird 162 knows them, only not in other letters.</summary>
    [Theory]
    [InlineData("Romance Standard Time", 8, "Europe/Paris", null)]
    [InlineData("Eastern Standard Time", 14, "America/New_York", null)]
    [InlineData("Tokyo Standard Time", 0, "Asia/Tokyo", null)]
    [InlineData("Customized Time Zone", 9, "floating", "calendar-zone-unknown")]
    [InlineData("Tokyo standard time", 9, "floating", "calendar-zone-unknown")]
    public void A_zone_can_have_its_name_of_Windows(string name, int utc, string zone, string? code)
    {
        CalendarReadResult read = Read(Head + $"BEGIN:VEVENT\r\nUID:a\r\nDTSTART;TZID={name}:20270310T090000\r\nDURATION:PT1H\r\nEND:VEVENT\r\n" + Tail);
        RawEvent row = read.Calendars.Single().EventGroups.Single().Master!;
        Assert.Equal((Micros(2027, 3, 10, utc), zone, Micros(2027, 3, 10, utc + 1)), (row.EventStart!.Value, row.EventStartTz, row.EventEnd!.Value));
        Assert.Equal(code is null ? [] : new[] { code }, read.Warnings.Classified().Select(w => w.Code).Distinct());
    }

    /// <summary>With its rules in the file Thunderbird shows the right time too, so there is nothing to say.</summary>
    [Fact]
    public void A_name_of_Windows_with_its_rules_needs_no_note()
    {
        const string Rules = "BEGIN:VTIMEZONE\r\nTZID:Romance Standard Time\r\nBEGIN:STANDARD\r\nDTSTART:16010101T000000\r\nTZOFFSETFROM:+0100\r\nTZOFFSETTO:+0100\r\nEND:STANDARD\r\nEND:VTIMEZONE\r\n";
        CalendarReadResult read = Read(Head + Rules + "BEGIN:VEVENT\r\nUID:a\r\nDTSTART;TZID=Romance Standard Time:20270310T090000\r\nEND:VEVENT\r\n" + Tail);
        Assert.Equal(Micros(2027, 3, 10, 8), read.Calendars.Single().EventGroups.Single().Master!.EventStart);
        Assert.Empty(read.Warnings);
    }

    [Theory]
    [InlineData("DTSTART:20270310T090000Z\nDTEND:20270310T100000Z", 9, "UTC", 10)]
    [InlineData("DTSTART;TZID=Europe/Oslo:20270310T090000\nDTEND;TZID=Europe/Oslo:20270310T100000", 8, "Europe/Oslo", 9)]
    [InlineData("DTSTART;TZID=/mozilla.org/20050126_1/Europe/Oslo:20270310T090000\nDTEND;TZID=/mozilla.org/20050126_1/Europe/Oslo:20270310T100000", 8, "Europe/Oslo", 9)]
    [InlineData("DTSTART:20270310T090000\nDTEND:20270310T100000", 9, "floating", 10)]
    [InlineData("DTSTART;TZID=\"Europe/Oslo\":20270310T090000\nDURATION:PT1H", 8, "Europe/Oslo", 9)]
    public void TheTimesOfAnEvent(string lines, int start, string zone, int end)
    {
        RawEvent row = One(lines);
        Assert.Equal((Micros(2027, 3, 10, start), zone, Micros(2027, 3, 10, end)), (row.EventStart!.Value, row.EventStartTz, row.EventEnd!.Value));
    }

    /// <summary>Thunderbird 162 counts on from a time that no clock has, and shows the whole file.</summary>
    [Theory]
    [InlineData("20260105T240000Z", "2026-01-06T00:00:00", "UTC")]
    [InlineData("20260105T095960Z", "2026-01-05T10:00:00", "UTC")]
    [InlineData("20260105T099999Z", "2026-01-05T10:40:39", "UTC")]
    [InlineData("20261305T100000Z", "2027-01-05T10:00:00", "UTC")]
    [InlineData("20260005T100000Z", "2025-12-05T10:00:00", "UTC")]
    [InlineData("20260230T100000Z", "2026-03-02T10:00:00", "UTC")]
    [InlineData("20260100T100000Z", "2025-12-31T10:00:00", "UTC")]
    [InlineData("00010101T000000Z", "0001-01-01T00:00:00", "UTC")]
    [InlineData("99991231T235959Z", "9999-12-31T23:59:59", "UTC")]
    [InlineData("20260105T100000+0100", "2026-01-05T10:00:00", "floating")]
    [InlineData("20260105T100000z", "2026-01-05T10:00:00", "floating")]
    [InlineData("20260105T100000.5Z", "2026-01-05T10:00:00", "floating")]
    public void ATimeThatNoClockHas(string written, string shown, string zone)
    {
        RawEvent row = One("DTSTART:20260105T090000Z\nDTEND:" + written);
        Assert.Equal((new DateTimeOffset(DateTime.Parse(shown, System.Globalization.CultureInfo.InvariantCulture), TimeSpan.Zero).ToUnixTimeSeconds() * 1000000, zone), (row.EventEnd, row.EventEndTz));
    }

    [Theory]
    [InlineData("20260105T1000Z")]
    [InlineData("2026-01-05T10:00:00Z")]
    [InlineData("abc")]
    [InlineData("-20260105T100000Z")]
    [InlineData("20260105 T100000Z")]
    public void AValueThatIsNoTimeAtAllDamagesTheFile(string written) => Assert.Throws<InvalidDataException>(() => One("DTSTART:20260105T090000Z\nDTEND:" + written));

    [Fact]
    public void AnEventThatWasMadeInTheYear0IsThere() => Assert.Equal(Micros(2026, 1, 5, 9), One("DTSTART:20260105T090000Z\nCREATED:00001231T000000Z").EventStart);

    [Theory]
    [InlineData("DTSTART;VALUE=DATE:20270310", 11)]
    [InlineData("DTSTART;VALUE=DATE:20270310\nDURATION:P2D", 12)]
    [InlineData("DTSTART;VALUE=DATE:20270310\nDTEND;VALUE=DATE:20270313", 13)]
    public void WholeDays(string lines, int end)
    {
        RawEvent row = One(lines);
        Assert.Equal((Micros(2027, 3, 10), Micros(2027, 3, end), 8), (row.EventStart!.Value, row.EventEnd!.Value, (int)row.Flags!));
    }

    /// <summary>Thunderbird moves the clock by it (Time.addDuration in Ical.sys.mjs), so the hour that comes twice does not count.</summary>
    [Theory]
    [InlineData("P1D", 31, 9)]
    [InlineData("PT24H", 31, 9)]
    [InlineData("PT18H", 31, 3)]
    public void ALengthOverAChangeOfTheClock(string length, int day, int hour) =>
        Assert.Equal(Micros(2027, 10, day, hour), One("DTSTART;TZID=Europe/Oslo:20271030T100000\nDURATION:" + length).EventEnd);

    /// <summary>Thunderbird 162 follows the rules in the file, also when it knows another zone by that name. Only UTC stays UTC.</summary>
    [Theory]
    [InlineData("Europe/Copenhagen", "+0500", "20270710T100000", 5)]
    [InlineData("Romance Standard Time", "+0500", "20270710T100000", 5)]
    [InlineData("Europe/Copenhagen", "+0200", "20271210T100000", 8)]
    [InlineData("Europe/Copenhagen", "+0200", "20270710T100000", 8)]
    [InlineData("UTC", "+0500", "20270710T100000", 10)]
    public void TheRulesInTheFileCountMoreThanTheName(string name, string offset, string clock, int utc)
    {
        string zone = $"BEGIN:VTIMEZONE\r\nTZID:{name}\r\nBEGIN:STANDARD\r\nDTSTART:19700101T000000\r\nTZOFFSETFROM:{offset}\r\nTZOFFSETTO:{offset}\r\nEND:STANDARD\r\nEND:VTIMEZONE\r\n";
        RawEvent row = Read(Head + zone + $"BEGIN:VEVENT\r\nUID:a\r\nDTSTART;TZID={name}:{clock}\r\nEND:VEVENT\r\n" + Tail).Calendars[0].EventGroups[0].Master!;
        var start = new DateTime(2027, clock[4] == '0' ? 7 : 12, 10, utc, 0, 0, DateTimeKind.Utc);
        Assert.Equal(Micros(start.Year, start.Month, start.Day, utc), row.EventStart);
        // The later dates of a series follow the same rules, also when the first one is right by both.
        if (name != "UTC") Assert.Equal(TimeSpan.FromHours(10 - utc), TimeZoneResolver.Resolve(row.EventStartTz).Zone!.GetUtcOffset(start.AddMonths(5)));
    }

    /// <summary>The usual rules of a known zone say nothing new, so it keeps its name.</summary>
    [Fact]
    public void AZoneWithItsOwnRulesKeepsItsName()
    {
        const string Rules = "BEGIN:VTIMEZONE\r\nTZID:Europe/Copenhagen\r\nBEGIN:DAYLIGHT\r\nTZOFFSETFROM:+0100\r\nTZOFFSETTO:+0200\r\nDTSTART:19700329T020000\r\nRRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=-1SU\r\nEND:DAYLIGHT\r\n" +
            "BEGIN:STANDARD\r\nTZOFFSETFROM:+0200\r\nTZOFFSETTO:+0100\r\nDTSTART:19701025T030000\r\nRRULE:FREQ=YEARLY;BYMONTH=10;BYDAY=-1SU\r\nEND:STANDARD\r\nEND:VTIMEZONE\r\n";
        foreach (string clock in new[] { "20270710T100000", "20271210T100000" })
            Assert.Equal("Europe/Copenhagen", Read(Head + Rules + $"BEGIN:VEVENT\r\nUID:a\r\nDTSTART;TZID=Europe/Copenhagen:{clock}\r\nEND:VEVENT\r\n" + Tail).Calendars[0].EventGroups[0].Master!.EventStartTz);
        Assert.Null(TimeZoneResolver.Resolve(Rules).Since);
    }

    [Fact]
    public void AZoneThatOnlyTheFileKnowsHasItsRules()
    {
        string zone = "BEGIN:VTIMEZONE\r\nTZID:Office\r\nBEGIN:STANDARD\r\nDTSTART:19700101T000000\r\nTZOFFSETFROM:+0300\r\nTZOFFSETTO:+0300\r\nEND:STANDARD\r\nEND:VTIMEZONE\r\n", item = "BEGIN:VEVENT\r\nUID:a\r\nDTSTART;TZID=Office:20270310T090000\r\nEND:VEVENT\r\n";
        CalendarReadResult known = Read(Head + zone + item + Tail), none = Read(Head + item + Tail);
        Assert.Equal(Micros(2027, 3, 10, 6), known.Calendars[0].EventGroups[0].Master!.EventStart);
        Assert.Empty(known.Warnings);
        Assert.Equal((Micros(2027, 3, 10, 9), "floating"), (none.Calendars[0].EventGroups[0].Master!.EventStart!.Value, none.Calendars[0].EventGroups[0].Master!.EventStartTz));
        Assert.Contains("time zone", Assert.Single(none.Warnings));
    }

    /// <summary>A name of a time zone is one of its own calendar only (RFC 5545, 3.2.19), and a file can hold several calendars.</summary>
    [Fact]
    public void TwoCalendarsInAFileCanMeanTwoZonesByOneName()
    {
        static string One(string id, string offset) => Head + $"BEGIN:VEVENT\r\nUID:{id}\r\nDTSTART;TZID=Local:20260610T090000\r\nDURATION:PT1H\r\nEND:VEVENT\r\n" +
            $"BEGIN:VTIMEZONE\r\nTZID:Local\r\nBEGIN:STANDARD\r\nDTSTART:19700101T000000\r\nTZOFFSETFROM:{offset}\r\nTZOFFSETTO:{offset}\r\nEND:STANDARD\r\nEND:VTIMEZONE\r\n" + Tail;
        var events = Read(One("pune", "+0530") + One("recife", "-0300")).Calendars.Single().EventGroups.Select(g => g.Master!).ToDictionary(e => e.Id!, e => e.EventStart);   // a missing id is refused here
        Assert.Equal(Micros(2026, 6, 10, 3, 30), events["pune"]);
        Assert.Equal(Micros(2026, 6, 10, 12), events["recife"]);
    }

    [Fact]
    public void TheTextsAreTheOnesOfTheRow()
    {
        RawEvent row = One("DTSTART:20270310T090000Z\nSUMMARY:A\\, b\\; c\\\\d\nDESCRIPTION:one\\ntwo thr\n ee\nLOCATION:Room\\, 2\nCATEGORIES:Work,Red\\, dark\nCATEGORIES:Late\nX-CONTINUMAIL-VALUE:ab/cd\\n/==\nATTENDEE;CN=\"Bo; B:o\":mailto:bo@example.com");
        Assert.Equal("A, b; c\\d", row.Title);
        Assert.Equal(("one\ntwo three", "Room, 2", "Work,Red\\, dark,Late", "ab/cd\\n/=="), (Property(row, "DESCRIPTION"), Property(row, "LOCATION"), Property(row, "CATEGORIES"), Property(row, "X-CONTINUMAIL-VALUE")));
        Assert.Contains("bo@example.com", Assert.Single(row.Attendees).IcalString);
    }

    [Fact]
    public void AMarkAtTheStartAndEndsOfALineDoNotMatter()
    {
        string text = Head + "BEGIN:VEVENT\r\nUID:a\r\nSUMMARY:Blåbær\r\nDTSTART:20270310T090000Z\r\nEND:VEVENT\r\n" + Tail;
        foreach (byte[] data in new[] { Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(text)).ToArray(), Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n")), Encoding.UTF8.GetBytes(text.TrimEnd()) })
            Assert.Equal("Blåbær", Read(data).Calendars[0].EventGroups[0].Master!.Title);
    }

    /// <summary>Thunderbird shows nothing of such a file. Neither the import nor the check may take a part of it for the whole.</summary>
    [Fact]
    public void ADamagedFileIsAnError()
    {
        string item = "BEGIN:VEVENT\r\nUID:a\r\nSUMMARY:Blåbær\r\nDTSTART:20270310T090000Z\r\nEND:VEVENT\r\n", text = Head + item + Tail;
        Assert.Throws<InvalidDataException>(() => Read(Encoding.Latin1.GetBytes(text)));
        foreach (string damaged in new[] { Head + item, text[..^40], Head + item.Replace("END:VEVENT\r\n", "") + Tail, item, Head + item.Replace("DTSTART:2027", "DTSTART:20x7") + Tail, Head + item.Replace("SUMMARY:", "SUMMARY") + Tail, "hello" })
            Assert.Throws<InvalidDataException>(() => Read(damaged));
    }

    [Fact]
    public void ItemsWithoutAnIdStayApartAndOfTwoWithOneIdTheLastOneCounts()
    {
        static string Item(string id, string title, string more = "") => $"BEGIN:VEVENT\r\n{id}SUMMARY:{title}\r\nDTSTART:20270310T090000Z\r\n{more}END:VEVENT\r\n";
        var groups = Read(Head + Item("", "one") + Item("", "two") + Item("UID:a\r\n", "old") + Item("UID:a\r\n", "new") + Item("UID:a\r\n", "date", "RECURRENCE-ID:20270317T090000Z\r\n") + Tail).Calendars[0].EventGroups;
        Assert.Equal(["one", "two", "new"], groups.Select(g => g.Master!.Title));
        Assert.Equal("a second row of the item", Assert.Single(groups[2].Left));
        Assert.Equal("date", Assert.Single(groups[2].Overrides).Title);
    }

    [Fact]
    public void ATaskAndWhatIsNoItem()
    {
        CalendarReadResult read = Read(Head + "BEGIN:VTODO\r\nUID:t\r\nDUE;VALUE=DATE:20270312\r\nPERCENT-COMPLETE:25\r\nSTATUS:IN-PROCESS\r\nBEGIN:VALARM\r\nTRIGGER:-PT5M\r\nEND:VALARM\r\nEND:VTODO\r\nBEGIN:VJOURNAL\r\nUID:j\r\nEND:VJOURNAL\r\n" + Tail);
        RawTodo task = Assert.Single(read.Calendars[0].TodoGroups).Master!;
        Assert.Equal((Micros(2027, 3, 12), 25, "IN-PROCESS"), (task.TodoDue!.Value, task.TodoComplete!.Value, task.IcalStatus));
        Assert.Contains("TRIGGER:-PT5M", Assert.Single(task.Alarms).IcalString);
        Assert.Single(read.Warnings);
    }

    [Fact]
    public async System.Threading.Tasks.Task AFileThatIsWrittenAllTheTimeIsAnError()
    {
        string path = Path.GetTempFileName(), item = "BEGIN:VEVENT\r\nUID:{0}\r\nDTSTART:20270310T090000Z\r\nEND:VEVENT\r\n";
        try
        {
            File.WriteAllText(path, Head + string.Concat(Enumerable.Range(0, 40_000).Select(i => string.Format(item, i))) + Tail);
            using var stop = new System.Threading.CancellationTokenSource();
            using var runs = new System.Threading.ManualResetEventSlim();
            var writer = System.Threading.Tasks.Task.Run(() => { for (int i = 0; !stop.IsCancellationRequested; i++) { File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(i)); runs.Set(); } });
            runs.Wait();
            Exception? error = Record.Exception(() => new IcsCalendarReader().Read(path));
            stop.Cancel(); await writer;
            Assert.IsType<IOException>(error);
        }
        finally { File.Delete(path); }
    }
}
