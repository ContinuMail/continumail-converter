// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Reverse;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

/// <summary>Series that Outlook 16 made, against the calendar text that Outlook itself wrote for each.</summary>
public class MeetingSeriesTests
{
    private sealed record Case(string Name, DateTime Start, DateTime End, bool Days, MeetingZone Zone, byte[] Series, List<List<string>> Outlook)
    {
        internal DateTime Begin => Zone.Local(Start)!.Value;
        internal MeetingSeries Read() => MeetingSeries.Read(Series, Begin, Zone.Local(End)!.Value, Days)!;
    }

    private static readonly Dictionary<string, Case> Cases = Load();

    private static Dictionary<string, Case> Load()
    {
        using var stream = typeof(MeetingSeriesTests).Assembly.GetManifestResourceStream("OutlookSeries.json")!;
        using JsonDocument all = JsonDocument.Parse(stream);
        MeetingZone[] zones = all.RootElement.GetProperty("zones").EnumerateArray().Select(z => MeetingZone.Read(z.GetBytesFromBase64())!).ToArray();
        return all.RootElement.GetProperty("cases").EnumerateArray().Select(c => new Case(c.GetProperty("name").GetString()!, DateTime.FromFileTimeUtc(c.GetProperty("start").GetInt64()), DateTime.FromFileTimeUtc(c.GetProperty("end").GetInt64()),
            c.GetProperty("days").GetBoolean(), zones[c.GetProperty("zone").GetInt32()], c.GetProperty("series").GetBytesFromBase64(),
            c.GetProperty("outlook").EnumerateArray().Select(e => e.EnumerateArray().Select(l => l.GetString()!).ToList()).ToList())).ToDictionary(c => c.Name);
    }

    public static TheoryData<string> Names() => new(Cases.Keys);

    private static List<DateTime> Dates(string rule, Case c) => RecurrenceRule.Parse(rule["RRULE:".Length..])!.Dates(c.Begin, c.Begin.AddYears(12), TimeZoneInfo.FindSystemTimeZoneById(c.Zone.Name), c.Days).Take(60).ToList();

    [Theory]
    [MemberData(nameof(Names))]
    public void Rule_GivesTheDatesOfOutlook(string name)
    {
        Case c = Cases[name];
        List<string> lines = c.Read().Lines(c.Zone)!;
        List<DateTime> dates = Dates(lines[0], c);
        Assert.Equal(c.Begin, dates[0]);
        // For the 29th to 31st the text of Outlook skips the months that are too short. Its calendar shows their last day.
        if (name is "month29x2" or "month30" or "month31")
        {
            int day = int.Parse(name[5..7], CultureInfo.InvariantCulture), step = name.EndsWith("x2", StringComparison.Ordinal) ? 2 : 1;
            Assert.Equal(Enumerable.Range(0, 6).Select(i => new DateTime(2026, 1, 1).AddMonths(i * step)).Select(m => m.AddDays(Math.Min(day, DateTime.DaysInMonth(m.Year, m.Month)) - 1).AddHours(10)), dates);
        }
        else Assert.Equal(Dates(c.Outlook[0].Single(l => l.StartsWith("RRULE:", StringComparison.Ordinal)), c), dates);
        Assert.Equal(c.Outlook[0].Where(l => l.StartsWith("EXDATE", StringComparison.Ordinal)), lines.Skip(1));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void ChangedDates_AreThoseOfOutlook(string name)
    {
        Case c = Cases[name];
        string[] series = ["BEGIN:VEVENT", "UID:u", "DTSTAMP:20260101T000000Z", "DTSTART:x", "DTEND:x", "RRULE:x", "EXDATE:x", $"SUMMARY:S {name}", "LOCATION:Room 1", .. c.Days ? new[] { "TRANSP:TRANSPARENT" } : [], "ATTENDEE:mailto:bo@example.com", "END:VEVENT"];
        List<string> ours = c.Read().ChangedEvents(c.Zone, series)!;
        var events = new List<List<string>>();
        foreach (string line in ours) { if (line == "BEGIN:VEVENT") events.Add([]); events[^1].Add(line); }
        Assert.Equal(c.Outlook.Skip(1).Select(e => Said(e, c, name)), events.Select(e => Said(e, c, name)));
        Assert.All(events, e => { Assert.Equal("END:VEVENT", e[^1]); Assert.Contains("UID:u", e); Assert.Contains("ATTENDEE:mailto:bo@example.com", e); Assert.DoesNotContain(e, l => l.StartsWith("RRULE", StringComparison.Ordinal) || l.EndsWith(":x", StringComparison.Ordinal)); });
    }

    public static TheoryData<string> ChangedNames() => new(Cases.Values.Where(c => c.Read().Changes.Count > 0 && c.Read().Changes.All(x => x.Busy is null)).Select(c => c.Name));

    /// <summary>What the converter writes for an invitation is what Outlook 16 stored for the same series, byte for byte.</summary>
    [Theory]
    [MemberData(nameof(ChangedNames))]
    public void SeriesWithChangedDates_IsWrittenAsOutlookDoes(string name)
    {
        Case c = Cases[name];
        MeetingSeries read = c.Read();
        byte[] made = Mail2Pst.Core.Writing.MeetingPattern.Of(read.Lines(c.Zone)!, c.Begin, c.Zone.Local(c.End)!.Value, c.Days, c.Zone, read.Changes)!.Data;
        Assert.Equal(Convert.ToHexString(c.Series), Convert.ToHexString(made));
    }

    // Outlook writes the times of a changed date in UTC, and leaves out what is as in the series.
    private static string Said(List<string> lines, Case c, string name)
    {
        string? Value(string field) => lines.Find(l => l.StartsWith(field + ":", StringComparison.Ordinal) || l.StartsWith(field + ";", StringComparison.Ordinal));
        string When(string field) => Value(field)![field.Length..] is var at && at.StartsWith(";TZID=", StringComparison.Ordinal) ? ":" + c.Zone.Utc(at[(at.IndexOf(':') + 1)..])!.Value.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture) : at;
        return string.Join('|', When("RECURRENCE-ID"), When("DTSTART"), When("DTEND"), Value("SUMMARY") ?? "SUMMARY:S " + name, Value("LOCATION") ?? "LOCATION:Room 1", (Value("TRANSP") ?? "TRANSP:OPAQUE"));
    }

    [Fact]
    public void Rules_AreWrittenAsThunderbirdReadsThem()
    {
        string Rule(string name) => Cases[name].Read().Lines(Cases[name].Zone)![0];
        Assert.Equal("RRULE:FREQ=WEEKLY;INTERVAL=2;BYDAY=TU,TH;WKST=SU;UNTIL=20260630T123000Z", Rule("weekly2"));
        Assert.Equal("RRULE:FREQ=MONTHLY;BYDAY=2TU;COUNT=6", Rule("nth2tue"));
        Assert.Equal("RRULE:FREQ=YEARLY;BYYEARDAY=30,-307,-277,-246,-216,-185,-155,-124,-93,-63,-32,-2;COUNT=6", Rule("month30"));
        Assert.Equal("RRULE:FREQ=YEARLY;BYMONTH=6;BYMONTHDAY=24", Rule("yearnever"));
        Assert.Equal("RRULE:FREQ=MONTHLY;INTERVAL=12;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1;COUNT=4", Rule("yearlastwork"));
    }

    /// <summary>For days that some months do not have, against the last day of those months, counted by hand.</summary>
    [Fact]
    public void DaysThatAMonthDoesNotHave_AreItsLast()
    {
        Case c = Cases["month30"];
        int without = 0;
        foreach (int day in new[] { 28, 29, 30, 31 })
            foreach (int every in new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 24 })
                foreach (int month in Enumerable.Range(1, 12))
                {
                    DateTime On(int i) { var m = new DateTime(2026, month, 1).AddMonths(i * every); return m.AddDays(Math.Min(day, DateTime.DaysInMonth(m.Year, m.Month)) - 1).AddHours(10); }
                    byte[] data = [.. c.Series];
                    void Set(int at, uint value) => BitConverter.GetBytes(value).CopyTo(data, at);
                    uint Minutes(DateTime time) => (uint)(time - new DateTime(1601, 1, 1)).TotalMinutes;
                    Set(14, (uint)every); Set(22, (uint)day); Set(26, 0x2022); Set(30, 40);
                    Set(46, Minutes(On(0).Date)); Set(50, Minutes(On(39).Date));
                    MeetingSeries? series = MeetingSeries.Read(data, On(0), On(0).AddMinutes(45), false);
                    bool february = Enumerable.Range(0, 12).Any(i => On(i).Month == 2);
                    if (day is 29 or 30 && every % 12 != 0 && 12 % every != 0 && february) { Assert.Null(series); without++; continue; }     // no rule says it in all versions
                    string rule = series!.Lines(c.Zone)![0];
                    Assert.Equal(Enumerable.Range(0, 40).Select(On), RecurrenceRule.Parse(rule["RRULE:".Length..])!.Dates(On(0), On(0).AddYears(90), TimeZoneInfo.Utc, false).Take(41));
                    Assert.False(rule.Contains("BYMONTHDAY") && rule.Contains("BYSETPOS") || rule.Contains("BYMONTH=") && rule.Contains("FREQ=MONTHLY"), rule);
                }
        Assert.InRange(without, 1, 200);
    }

    /// <summary>Every shorter one, and one with a byte more, is damaged. A changed byte gives a series or none, and never an error.</summary>
    [Theory]
    [MemberData(nameof(Names))]
    public void DamagedSeries_IsNone(string name)
    {
        Case c = Cases[name];
        MeetingSeries? Of(byte[] data) => MeetingSeries.Read(data, c.Begin, c.Zone.Local(c.End)!.Value, c.Days);
        for (int length = 0; length < c.Series.Length; length++) Assert.Null(Of(c.Series[..length]));
        Assert.Null(Of([.. c.Series, 0]));
        for (int i = 0; i < c.Series.Length; i++)
            foreach (byte change in new byte[] { 1, 0x80, 0xFF })
            {
                byte[] data = [.. c.Series];
                data[i] ^= change;
                if (Of(data) is { } read) { read.Lines(c.Zone); read.ChangedEvents(c.Zone, ["BEGIN:VEVENT", "UID:u", "SUMMARY:s", "END:VEVENT"]); }
            }
        Assert.Null(MeetingSeries.Read(c.Series, c.Begin.AddDays(1), c.Zone.Local(c.End)!.Value.AddDays(1), c.Days));
        Assert.Null(MeetingSeries.Read(c.Series, c.Begin, c.Zone.Local(c.End)!.Value.AddMinutes(1), c.Days));
    }

    // Two changed dates: the first one goes behind the second.
    private static byte[]? Changed(DateTime first, DateTime second)
    {
        MeetingZone zone = Cases.Values.First(c => !c.Days).Zone;
        DateTime start = new(2027, 6, 7, 10, 0, 0);
        MeetingSeries.Change Of(DateTime was, DateTime to) => new(was, to, to.AddHours(1), null, null, null, false);
        return Mail2Pst.Core.Writing.MeetingPattern.Of(["RRULE:FREQ=WEEKLY;COUNT=5"], start, start.AddHours(1), false, zone, [Of(start.AddDays(7), first), Of(start.AddDays(14), second)])?.Data;
    }

    [Fact]
    public void ChangedDates_StandInTheOrderOfTheirNewTimes()
    {
        byte[] data = Changed(new(2027, 6, 24, 9, 0, 0), new(2027, 6, 22, 9, 0, 0))!;
        // MS-OXOCAL 2.2.1.44.1: the days that are left out, and the new days, each with its number before.
        uint Four(int at) => BitConverter.ToUInt32(data, at);
        DateTime Day(int at) => new DateTime(1601, 1, 1).AddMinutes(Four(at));
        int from = 22 + 4 + 12;      // the days of the week stand before the end
        Assert.Equal((2u, new DateTime(2027, 6, 14), new DateTime(2027, 6, 21)), (Four(from), Day(from + 4), Day(from + 8)));
        Assert.Equal((2u, new DateTime(2027, 6, 22), new DateTime(2027, 6, 24)), (Four(from + 12), Day(from + 16), Day(from + 20)));
    }

    /// <summary>Outlook lets nobody put two dates on one day.</summary>
    [Fact]
    public void TwoChangedDatesOnOneDay_AreNoPattern() => Assert.Null(Changed(new(2027, 6, 24, 9, 0, 0), new(2027, 6, 24, 14, 0, 0)));

    /// <summary>A changed date that the series also shows at its old time.</summary>
    [Fact]
    public void ChangedDateThatIsNotLeftOut_IsNone()
    {
        byte[] data = Changed(new(2027, 6, 24, 9, 0, 0), new(2027, 6, 22, 9, 0, 0))!;
        DateTime start = new(2027, 6, 7, 10, 0, 0);
        Assert.NotNull(MeetingSeries.Read(data, start, start.AddHours(1), false));
        BitConverter.GetBytes((uint)(new DateTime(2027, 6, 28) - new DateTime(1601, 1, 1)).TotalMinutes).CopyTo(data, 22 + 4 + 12 + 4);
        Assert.Null(MeetingSeries.Read(data, start, start.AddHours(1), false));
    }
}
