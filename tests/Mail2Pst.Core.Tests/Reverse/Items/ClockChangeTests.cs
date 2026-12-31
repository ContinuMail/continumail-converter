// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Reverse.Items;
using NodaTime;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse.Items;

/// <summary>
/// The two nights when the clock changes. Of two equal hours Outlook means the first and Thunderbird the second, and Thunderbird is an hour
/// early in the hour that does not exist (measured in Outlook 16, Thunderbird 162 and ESR 153).
/// </summary>
public class ClockChangeTests
{
    public ClockChangeTests() => ItemZone.Here = ItemZone.OfRow("Europe/Paris")!;

    private static string Event(string zone, string from, string to, string rest = "") => $"BEGIN:VEVENT\nUID:x\nSUMMARY:Night\nDTSTART;TZID={zone}:{from}\nDTEND;TZID={zone}:{to}\n{rest}END:VEVENT\n";
    private static string Alarm(string trigger) => $"BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:Night\nTRIGGER:{trigger}\nEND:VALARM\n";
    private static PropertyID Id(PSTFile file, int id, Guid set) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, set));
    private static DateTime Utc(string text) => DateTime.ParseExact(text, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);

    /// <summary>As Outlook has it: the first of the two hours.</summary>
    private static Action<AppointmentRecord> Outlook(string? start = null, string? end = null) => a =>
    {
        a.Mark = null;
        if (start is not null) a.StartUtc = Utc(start);
        if (end is not null) a.EndUtc = Utc(end);
    };
    private static string[] Times(Ics e) => e.Lines.Where(l => Ics.NameOf(l) is "DTSTART" or "DTEND").OrderDescending().ToArray();
    private static string? Trigger(Ics e) => e.Parts.SelectMany(p => p.Lines).FirstOrDefault(l => l.StartsWith("TRIGGER"));
    private static IEnumerable<string> Codes(CalendarLoop.Result back) => back.Codes.Where(c => c.StartsWith("calendar-hour") || c == SafeTimes.Without);

    [Theory]
    [InlineData("Europe/Paris", "20211031T023000", "20211031T024500", "20211031T003000Z", "20211031T004500Z", ":20211031T003000Z", ":20211031T004500Z", SafeTimes.Without)]
    [InlineData("Australia/Sydney", "20210404T023000", "20210404T024500", "20210403T153000Z", "20210403T154500Z", ":20210403T153000Z", ":20210403T154500Z", SafeTimes.Without)]
    [InlineData("America/New_York", "20211107T013000", "20211107T014500", "20211107T053000Z", "20211107T054500Z", ";TZID=America/New_York:20211107T013000", ";TZID=America/New_York:20211107T014500", null)]
    public void AnAppointmentInTheFirstOfTwoHours(string zone, string from, string to, string start, string end, string starts, string ends, string? code)
    {
        ItemZone.Here = ItemZone.OfRow(zone)!;
        CalendarLoop.Result back = CalendarLoop.Run(Event(zone, from, to, Alarm("-PT15M")), Outlook(start, end));
        Ics one = Assert.Single(back.Events);
        Assert.Equal(["DTSTART" + starts, "DTEND" + ends], Times(one));
        Assert.Equal(code is null ? [] : [code], Codes(back));
        // Thunderbird goes back from the start, so the reminder needs a moment of its own where it has another start.
        Assert.Equal($"TRIGGER;VALUE=DATE-TIME:{Utc(start).AddMinutes(-15):yyyyMMdd'T'HHmmss'Z'}", Trigger(one));
        Assert.DoesNotContain("SNOOZE", back.Text);
    }

    [Theory]
    [InlineData("Europe/Paris", "20211031T010000", "20211031T023000", "20211030T230000Z", "20211031T003000Z", ";TZID=Europe/Paris:20211031T010000", ":20211031T003000Z", SafeTimes.Without)]
    [InlineData("America/New_York", "20211107T003000", "20211107T013000", "20211107T043000Z", "20211107T053000Z", ":20211107T003000", ":20211107T013000", SafeTimes.Without)]
    public void AnAppointmentThatEndsInTheFirstOfTwoHours(string zone, string from, string to, string start, string end, string starts, string ends, string code)
    {
        ItemZone.Here = ItemZone.OfRow(zone)!;
        CalendarLoop.Result back = CalendarLoop.Run(Event(zone, from, to), Outlook(start, end));
        Assert.Equal(["DTSTART" + starts, "DTEND" + ends], Times(Assert.Single(back.Events)));
        Assert.Equal([code], Codes(back));
    }

    /// <summary>A line that somebody changed. No calendar can read such a time, so it is not put there.</summary>
    [Theory]
    [InlineData("20270610T080000: 2027061\u0660T082000Z")]
    [InlineData("2027061\u0660T080000: 20270610T082000Z")]
    public void AReminderPutOffInOtherDigitsIsNotInTheCalendar(string line)
    {
        const string task = "BEGIN:VTODO\nUID:x\nSUMMARY:Night\nDUE;TZID=Europe/Paris:20270610T100000\nEND:VTODO\n";
        foreach (CalendarLoop.Result back in new[]
        {
            CalendarLoop.Run(Event("Europe/Paris", "20270610T100000", "20270610T110000"), a => a.UserFields = [.. a.UserFields, new("Reminder put off", line)]),
            CalendarLoop.Run(task, beforeTask: t => t.UserFields = [.. t.UserFields, new("Reminder put off", line)]),
        })
        {
            Assert.Single(back.Events);
            Assert.DoesNotContain("SNOOZE", back.Text);
            Assert.Contains("calendar-value-kept", back.Codes);      // it stays in a line of the export, and that is reported
        }
    }

    /// <summary>The name of a line in the store of Thunderbird, in an event that the export wrote without its zone.</summary>
    [Fact]
    public void AStoreWithOtherDigitsInANameIsRead()
    {
        static RawProperty Line(string key, string value) => new(key, System.Text.Encoding.UTF8.GetBytes(value), null, null);
        DateTime clock = new(2021, 10, 31, 2, 30, 0), exact = Utc("20211031T003000Z");
        var e = new RawEvent { Id = "x", Title = "Night", EventStart = (clock - DateTime.UnixEpoch).Ticks / 10, EventStartTz = "floating" };
        e.Properties.Add(Line(SafeTimes.Key, "S=20211031T023000/20211031T003000Z/Europe%2FParis"));
        e.Properties.Add(Line("X-MOZ-SNOOZE-TIME-18\u0661", "20211031T004000Z"));
        var store = new RawCalendarRead();
        store.EventGroups.Add(new() { Master = e });
        SafeTimes.Restore(store);
        Assert.Equal((exact - DateTime.UnixEpoch).Ticks / 10, e.EventStart);
        Assert.Equal(["X-MOZ-SNOOZE-TIME-18\u0661"], e.Properties.Select(p => p.Key));
    }

    /// <summary>What Thunderbird has at 02:30 is the second hour. Outlook shows 02:30 too, and the line comes back as it was.</summary>
    [Theory]
    [InlineData("Europe/Paris", "20211031T023000", "20211031T024500", "2021-10-31 01:30", 0)]
    [InlineData("America/New_York", "20211107T013000", "20211107T014500", "2021-11-07 06:30", 0)]
    [InlineData("Europe/Paris", "20211031T023000", "20211031T024500", "2021-10-31 01:30", 1)]
    public void AnAppointmentOfThunderbirdInThatHourComesBackAsItWas(string zone, string from, string to, string stored, int without)
    {
        ItemZone.Here = ItemZone.OfRow(zone)!;
        DateTime? start = null;
        CalendarLoop.Result back = CalendarLoop.Run(Event(zone, from, to, Alarm("-PT15M")), a => { start = a.StartUtc; if (without > 0) a.Mark = null; });
        Assert.Equal(stored, $"{start:yyyy-MM-dd HH:mm}");
        Ics one = Assert.Single(back.Events);
        // The first hour of two is another moment for others, and after a restart the second one of Paris is an hour late.
        Assert.Equal(zone == "Europe/Paris" ? [$"DTSTART:{from}", $"DTEND:{to}"] : ["DTSTART:20211107T063000Z", "DTEND:20211107T064500Z"], Times(one));
        Assert.Equal(zone == "Europe/Paris" ? "TRIGGER;VALUE=DATE-TIME:20211031T011500Z" : "TRIGGER:-PT15M", Trigger(one));
        Assert.Equal([SafeTimes.Without], back.Codes);
        if (without == 0) Assert.Equal(CalendarLoop.Taken(Event(zone, from, to, Alarm("-PT15M"))), CalendarLoop.Taken(back.Text));
    }

    /// <summary>02:30 does not exist in the night of spring. Outlook has the moment of 03:30.</summary>
    [Fact]
    public void AnAppointmentInTheHourThatDoesNotExistHasTheHourAfterIt()
    {
        CalendarLoop.Result back = CalendarLoop.Run(Event("Europe/Paris", "20210328T033000", "20210328T034500"), Outlook("20210328T013000Z", "20210328T014500Z"));
        Assert.Equal(["DTSTART:20210328T033000", "DTEND:20210328T034500"], Times(Assert.Single(back.Events)));
        Assert.Equal([SafeTimes.Without], back.Codes);
    }

    [Theory]
    [InlineData("Europe/Paris", "20211029T023000", "20211029T024500", "20211031T023000", ":20211031T003000Z", ":20211031T004500Z", SafeTimes.Without)]
    [InlineData("Europe/Paris", "20211031T023000", "20211031T024500", "20211031T023000", ":20211031T003000Z", ":20211031T004500Z", SafeTimes.Without, true)]
    [InlineData("Europe/Paris", "20211031T023000", "20211031T031500", "20211031T023000", ":20211031T003000Z", ";TZID=Europe/Paris:20211031T031500", SafeTimes.Without, true)]
    [InlineData("America/New_York", "20211105T013000", "20211105T014500", "20211107T013000", ";TZID=America/New_York:20211107T013000", ";TZID=America/New_York:20211107T014500", null)]
    [InlineData("Europe/Paris", "20210326T023000", "20210326T024500", "20210328T023000", ":20210328T033000", ":20210328T034500", SafeTimes.Without)]
    [InlineData("America/New_York", "20210312T023000", "20210312T024500", "20210314T023000", ";TZID=America/New_York:20210314T033000", ";TZID=America/New_York:20210314T034500", null)]
    [InlineData("Australia/Sydney", "20210402T023000", "20210402T024500", "20210404T023000", ":20210403T153000Z", ":20210403T154500Z", SafeTimes.Without)]
    public void ADateOfASeriesInSuchAnHourIsWrittenByItself(string zone, string from, string to, string date, string starts, string ends, string? code, bool begins = false)
    {
        ItemZone.Here = ItemZone.OfRow(zone)!;
        CalendarLoop.Result back = CalendarLoop.Run(Event(zone, from, to, "RRULE:FREQ=DAILY;COUNT=5\n" + Alarm("-PT15M")), InTheFirstHour(zone));
        Assert.Equal(2, back.Events.Count);
        Ics series = back.Events[0], one = back.Events[1];
        // The first time of a series is stored, and there is no form of this hour that is right for all dates but the clock of this computer.
        Assert.Equal(begins ? [$"DTSTART:{from}", $"DTEND:{to}"] : [$"DTSTART;TZID={zone}:{from}", $"DTEND;TZID={zone}:{to}"], Times(series));
        // Others mean another moment with this name of the date, so it is an event of its own.
        if (begins) Assert.Equal(date, one.First("RECURRENCE-ID"));
        else
        {
            Assert.Null(one.First("RECURRENCE-ID"));
            Assert.Equal($"{series.First("UID")}-{date}", one.First("UID"));
            Assert.Contains($"EXDATE;TZID={zone}:{date}", series.Lines);
        }
        Assert.Equal(["DTSTART" + starts, "DTEND" + ends], Times(one));
        Assert.Equal(code is null ? [] : [code], Codes(back));
        Assert.Equal(starts.StartsWith(';') && date != "20211107T013000" ? "TRIGGER:-PT15M" : "TRIGGER;VALUE=DATE-TIME:" + (starts.EndsWith('Z') ? starts[1..].Replace("3000Z", "1500Z") : zone.StartsWith("Europe") ? "20210328T011500Z" : "20211107T051500Z"), Trigger(one));
        Assert.Equal("Night", one.First("SUMMARY"));
    }
    // The import takes the hour of Thunderbird for the first date. Outlook has the other one.
    private static Action<AppointmentRecord> InTheFirstHour(string zone) => a =>
    {
        a.Mark = null;
        TimeZoneInfo there = TimeZoneInfo.FindSystemTimeZoneById(zone);
        DateTime First(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(utc, there) is var clock && there.IsAmbiguousTime(clock) ? DateTime.SpecifyKind(clock - there.GetAmbiguousTimeOffsets(clock).Max(), DateTimeKind.Utc) : utc;
        // The pattern of Outlook has the length on the clock.
        TimeSpan length = a.EndUtc - a.StartUtc;
        (a.StartUtc, a.EndUtc) = (First(a.StartUtc), First(a.EndUtc));
        if (a.EndUtc - a.StartUtc != length) a.ClockLength = length;
    };

    /// <summary>Only the end is in such an hour.</summary>
    [Fact]
    public void ADateThatOnlyEndsInSuchAnHourHasItsOwnEnd()
    {
        CalendarLoop.Result back = CalendarLoop.Run(Event("Europe/Paris", "20211029T013000", "20211029T023000", "RRULE:FREQ=DAILY;COUNT=5\n"), Outlook());
        Assert.Equal(["DTSTART;TZID=Europe/Paris:20211031T013000", "DTEND:20211031T003000Z"], Times(back.Events[1]));
        Assert.Equal("20211031T013000", back.Events[1].First("RECURRENCE-ID"));
        Assert.Equal([SafeTimes.Without], back.Codes);
    }

    [Theory]
    [InlineData("20211031T023000", "20211025T023000")]     // where Thunderbird has the second hour
    [InlineData("20210328T023000", "20210322T023000")]
    public void ADeletedDateInSuchAnHourStaysDeleted(string date, string from)
    {
        CalendarLoop.Result back = CalendarLoop.Run(Event("Europe/Paris", from, from[..9] + "024500", $"RRULE:FREQ=DAILY;COUNT=10\nEXDATE;TZID=Europe/Paris:{date}\n"), Outlook());
        Assert.Contains($"EXDATE;TZID=Europe/Paris:{date}", Assert.Single(back.Events).Lines);
    }

    /// <summary>The last date must not be after the end of the rule as Thunderbird counts it.</summary>
    [Fact]
    public void ASeriesThatEndsInThatNightKeepsItsLastDate()
    {
        CalendarLoop.Result back = CalendarLoop.Run(Event("Europe/Paris", "20211025T023000", "20211025T024500", "RRULE:FREQ=DAILY;UNTIL=20211031T013000Z\n"), Outlook());
        Assert.Contains("UNTIL=20211031T013000Z", back.Events[0].First("RRULE"));
        Assert.Contains(back.Events, e => e.First("UID")!.EndsWith("-20211031T023000"));
    }

    /// <summary>Two dates a year, until 20 years from now, and the report says that there are more.</summary>
    [Fact]
    public void ASeriesWithoutAnEndHasThemForTwentyYears()
    {
        CalendarLoop.Result back = CalendarLoop.Run(Event("Europe/Paris", "20240601T023000", "20240601T024500", "RRULE:FREQ=DAILY\n"), Outlook());
        int now = DateTime.UtcNow.Year;
        List<string> own = back.Events.Skip(1).Select(e => e.First("UID")![^15..]).ToList();
        Assert.InRange(own.Count, 2 * (now + 20 - 2024) - 1, 2 * (now + 20 - 2024) + 1);
        Assert.Contains("calendar-hour-later", back.Codes);
        Assert.All(own, d => Assert.True(TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris") is var paris && DateTime.ParseExact(d, "yyyyMMdd'T'HHmmss", null) is var t && (paris.IsInvalidTime(t) || paris.IsAmbiguousTime(t)), d));
    }

    /// <summary>The series is of Thunderbird and nobody changed it, so it means what it meant there.</summary>
    [Theory]
    [InlineData("20211029T023000")]
    [InlineData("20210326T023000")]
    public void ASeriesOfThunderbirdComesBackWhole(string from)
    {
        CalendarLoop.Result back = CalendarLoop.Run(Event("Europe/Paris", from, from[..9] + "024500", "RRULE:FREQ=DAILY;COUNT=5\n" + Alarm("-PT15M")));
        Assert.Equal("RRULE:FREQ=DAILY;COUNT=5", Assert.Single(back.Events).Lines.Single(l => l.StartsWith("RRULE")));
        Assert.Empty(back.Codes);
    }

    /// <summary>
    /// The pattern has 02:30 and the first date 03:30. Thunderbird stores only a moment, so a series that begins at 02:30 on this day is one
    /// at 01:30 after its next start. The file has the first date, and the report says that the others are missing.
    /// </summary>
    [Fact]
    public void ASeriesThatBeginsInTheHourThatDoesNotExist()
    {
        CalendarLoop.Result back = CalendarLoop.Run(Event("Europe/Paris", "20210328T033000", "20210328T034500", "RRULE:FREQ=DAILY;COUNT=5\n"), Outlook(), edit: (file, folder) =>
        {
            MessageObject note = folder.GetMessage(0);
            PropertyID series = Id(file, 0x8216, PropertySetGuid.PSETID_Appointment);
            byte[] pattern = note.PC.GetBytesProperty(series)!;
            int at = pattern.AsSpan(4).IndexOf(new byte[] { 0x06, 0x30, 0, 0 }) + 4 + 8;
            foreach (int i in new[] { at, at + 4 }) BitConverter.TryWriteBytes(pattern.AsSpan(i), BitConverter.ToInt32(pattern, i) - 60);
            note.PC.SetBytesProperty(series, pattern);
            note.SaveChanges();
        });
        Assert.Equal(["DTSTART:20210328T033000", "DTEND:20210328T034500"], Times(Assert.Single(back.Events)));
        Assert.Contains("calendar-series-unreadable", back.Codes);
    }

    /// <summary>A task with a time that was changed in Outlook has the clock of the computer that made it.</summary>
    [Theory]
    [InlineData("Europe/Paris", 6, 10, 9, 7, "DTSTART;TZID=Europe/Paris:20210610T090000")]
    [InlineData("America/New_York", 6, 10, 9, 13, "DTSTART;TZID=America/New_York:20210610T090000")]
    [InlineData("Europe/Paris", 10, 31, 2, 0, "DTSTART:20211031T003000Z", SafeTimes.Without)]     // the first of the two hours
    [InlineData("Europe/Paris", 10, 31, 2, 1, "DTSTART:20211031T023000", SafeTimes.Without)]
    [InlineData("America/New_York", 11, 7, 1, 5, "DTSTART;TZID=America/New_York:20211107T013000")]
    [InlineData("Australia/Sydney", 10, 3, 3, -8, "DTSTART:20211003T033000", SafeTimes.Without)]
    [InlineData("Europe/Paris", 6, 10, 9, 8, "DTSTART:20210610T080000Z")]        // the moment is not of this clock
    [InlineData("", 6, 10, 9, 7, "DTSTART:20210610T070000Z")]                    // nobody knows the zone
    public void ATaskWithATimeHasTheZoneOfItsComputer(string here, int month, int day, int hour, int utc, string line, string? code = null)
    {
        if (here.Length > 0) ItemZone.Here = ItemZone.OfRow(here)!;
        int minute = month > 6 ? 30 : 0;
        CalendarLoop.Result back = CalendarLoop.Run("BEGIN:VTODO\nUID:x\nSUMMARY:Night\nDTSTART;VALUE=DATE:20210601\nEND:VTODO\n", beforeTask: t => t.Mark = here.Length == 0 ? null : t.Mark! with { Here = here }, edit: (file, folder) =>
        {
            MessageObject note = folder.GetMessage(0);
            foreach (int id in new[] { 0x8104, 0x8105 }) note.PC.SetDateTimeProperty(Id(file, id, PropertySetGuid.PSETID_Task), new(2021, month, day, hour, minute, 0, DateTimeKind.Utc));
            foreach (int id in new[] { 0x8516, 0x8517 }) note.PC.SetDateTimeProperty(Id(file, id, PropertySetGuid.PSETID_Common), new DateTime(2021, month, day, 0, minute, 0, DateTimeKind.Utc).AddHours(utc));
            note.SaveChanges();
        });
        Assert.Contains(line, Assert.Single(back.Events).Lines);
        Assert.Equal(code is null ? [] : [code], Codes(back).Distinct());
    }

    /// <summary>The check compares that time too, and not only the title.</summary>
    [Theory]
    [InlineData(6, 10, 9, 7)]
    [InlineData(10, 31, 2, 0)]
    [InlineData(6, 10, 1, -1)]     // the day before in UTC
    public void TheCheckComparesTheTimeOfATask(int month, int day, int hour, int utc)
    {
        const string Task = "BEGIN:VTODO\nUID:x\nSUMMARY:Night\nDESCRIPTION:Words\nDTSTART;VALUE=DATE:20210601\nDUE;VALUE=DATE:20210601\nEND:VTODO\n";
        void Edit(PSTFile file, PSTFolder folder)
        {
            MessageObject note = folder.GetMessage(0);
            foreach (var (task, common, more) in new[] { (0x8104, 0x8516, 0), (0x8105, 0x8517, 15) })
            {
                note.PC.SetDateTimeProperty(Id(file, task, PropertySetGuid.PSETID_Task), new(2021, month, day, hour, more, 0, DateTimeKind.Utc));
                note.PC.SetDateTimeProperty(Id(file, common, PropertySetGuid.PSETID_Common), new DateTime(2021, month, day, 0, more, 0, DateTimeKind.Utc).AddHours(utc));
            }
            note.SaveChanges();
        }
        bool Right(Func<string, string>? fault) => Holds(Task, _ => { }, fault, Edit);
        Assert.True(Right(null));
        Assert.False(Right(t => t.Replace("Words", "Other")));
        foreach (string name in new[] { "DTSTART", "DUE" })
            Assert.False(Right(t => System.Text.RegularExpressions.Regex.Replace(t, $"({name}[^\r]*T[0-9]{{2}})([0-9])", m => m.Groups[1].Value + (char)(m.Groups[2].Value[0] ^ 1))), name);
    }

    /// <summary>Havana has two midnights on 7 November 2021. The day of Outlook begins at the first.</summary>
    [Fact]
    public void ADayWithTwoMidnightsBeginsAtTheFirst()
    {
        TimeZoneInfo havana = TimeZoneInfo.FindSystemTimeZoneById("America/Havana");
        Assert.Equal(Utc("20211107T040000Z"), FollowUpReturn.MidnightOf(new(2021, 11, 7), havana));
        Assert.Equal(Utc("20211108T050000Z"), FollowUpReturn.MidnightOf(new(2021, 11, 8), havana));
    }

    /// <summary>A flag of mail has the moment and the zone in which it was chosen, so both hours stay what they are.</summary>
    [Theory]
    [InlineData("20211031T003000Z", "Europe/Paris", "20211031")]
    [InlineData("20211031T013000Z", "Europe/Paris", "20211031")]
    [InlineData("20211107T053000Z", "America/New_York", "20211107")]
    [InlineData("20211107T063000Z", "America/New_York", "20211107")]
    [InlineData("20210328T013000Z", "Europe/Paris", "20210328")]
    public void AFlagOfMailKeepsItsMoment(string time, string zone, string day)
    {
        string value = FollowUpTime.Of(Utc(time), Mail2Pst.Core.Calendar.TimeZoneResolver.Resolve(zone))!;
        Assert.Equal($"{time} {zone}", value);
        Assert.Equal(value, FollowUpTime.For(DateTime.ParseExact(day, "yyyyMMdd", null), value));
    }

    [Fact]
    public void AWholeDayWithTwoMidnightsIsThatDay()
    {
        TimeZoneInfo havana = TimeZoneInfo.FindSystemTimeZoneById("America/Havana");
        byte[] zone = Mail2Pst.Core.Writing.AppointmentWriter.Definition(havana).GetBytes();
        foreach (string start in new[] { "20211107T040000Z", "20211107T050000Z" })
        {
            CalendarLoop.Result back = CalendarLoop.Run(Event("Europe/Paris", "20211107T100000", "20211107T110000"), Outlook(), edit: (file, folder) =>
            {
                MessageObject note = folder.GetMessage(0);
                Guid set = PropertySetGuid.PSETID_Appointment;
                note.PC.SetBooleanProperty(Id(file, 0x8215, set), true);
                note.PC.SetDateTimeProperty(Id(file, 0x820D, set), Utc(start)); note.PC.SetDateTimeProperty(Id(file, 0x820E, set), Utc("20211108T050000Z"));
                foreach (int id in new[] { 0x825E, 0x825F }) note.PC.SetBytesProperty(Id(file, id, set), zone);
                note.SaveChanges();
            });
            Assert.Equal(["DTSTART;VALUE=DATE:20211107", "DTEND;VALUE=DATE:20211108"], Times(Assert.Single(back.Events)));
        }
    }

    // ---- Thunderbird of today, after its repair, and any reader of RFC 5545 ----

    private enum Reader { Today, Rfc }
    /// <summary>
    /// The moment of a line, and the clock that is shown. Today's Thunderbird takes the second of two equal hours, a skipped one an hour early,
    /// and looks up the offset of a time in UTC as if its digits were a local time (ical.js, repaired in its pull request 1050).
    /// RFC 5545 has the first of two hours (3.3.5), and that is what pull request 1090 of ical.js would do.
    /// </summary>
    private static (DateTime Utc, DateTime Shown) Read(string line, string zone, Reader reader)
    {
        DateTimeZone there = DateTimeZoneProviders.Tzdb[zone];
        string value = Ics.ValueOf(line);
        DateTime digits = DateTime.ParseExact(value.TrimEnd('Z'), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
        if (value.EndsWith('Z'))
            return (digits, digits + (reader == Reader.Today ? digits - Local(digits, there, reader) : there.GetUtcOffset(Instant.FromDateTimeUtc(DateTime.SpecifyKind(digits, DateTimeKind.Utc))).ToTimeSpan()));
        return (Local(digits, there, reader), digits);
    }
    private static DateTime Local(DateTime clock, DateTimeZone zone, Reader reader)
    {
        var map = zone.MapLocal(LocalDateTime.FromDateTime(clock));
        return clock - (map.Count == 0 ? reader == Reader.Today ? map.LateInterval : map.EarlyInterval : reader == Reader.Today ? map.LateInterval : map.EarlyInterval).WallOffset.ToTimeSpan();
    }

    /// <summary>
    /// The moment is that of Outlook and the clock too, today and later. A line without a zone has the clock, and its reminder has a moment.
    /// </summary>
    [Theory]
    [InlineData("Europe/Paris", "20211031T003000Z", false)]
    [InlineData("Europe/Paris", "20211031T013000Z", true)]
    [InlineData("Europe/Paris", "20210328T013000Z", true)]
    [InlineData("Europe/London", "20211031T003000Z", false)]
    [InlineData("Europe/London", "20211031T013000Z", false)]
    [InlineData("Europe/London", "20210328T013000Z", false)]
    [InlineData("America/New_York", "20211107T053000Z", false, true)]     // the first of two hours, with its zone
    [InlineData("America/New_York", "20211107T063000Z", false)]
    [InlineData("America/New_York", "20210314T073000Z", false)]
    [InlineData("America/Los_Angeles", "20211107T083000Z", false, true)]
    [InlineData("America/Los_Angeles", "20211107T093000Z", false)]
    [InlineData("Australia/Sydney", "20210403T153000Z", false)]
    [InlineData("Australia/Sydney", "20210403T163000Z", true)]
    [InlineData("Australia/Sydney", "20211002T163000Z", true)]
    public void TheLinesMeanTheSameToEveryReader(string zone, string start, bool floats, bool late = false)
    {
        ItemZone.Here = ItemZone.OfRow(zone)!;
        DateTime begin = Utc(start), clock = TimeZoneInfo.ConvertTimeFromUtc(begin, TimeZoneInfo.FindSystemTimeZoneById(zone));
        CalendarLoop.Result back = CalendarLoop.Run(Event(zone, "20210601T100000", "20210601T101500", Alarm("-PT15M")), Outlook(start, $"{begin.AddMinutes(15):yyyyMMdd'T'HHmmss'Z'}"));
        Ics one = Assert.Single(back.Events);
        foreach (Reader reader in Enum.GetValues<Reader>())
        {
            var (from, shown) = Read(Times(one)[0], zone, reader);
            var (until, ends) = Read(Times(one)[1], zone, reader);
            Assert.Equal((clock, clock.AddMinutes(15)), (shown, ends));
            Assert.Equal(TimeSpan.FromMinutes(15), until - from);
            Assert.Equal(floats, Times(one)[0] == "DTSTART:" + clock.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture));
            // Thunderbird has the right clock there with the moment of the second hour, and RFC 5545 both.
            if (!floats) Assert.Equal(late && reader != Reader.Rfc ? begin.AddHours(1) : begin, from);
            DateTime rings = Trigger(one) is "TRIGGER:-PT15M" ? from.AddMinutes(-15) : Utc(Trigger(one)![^16..]);
            Assert.Equal(begin.AddMinutes(-15), rings);
        }
    }

    /// <summary>The date of its own replaces that of the rule for both, and has the moment of Outlook.</summary>
    [Theory]
    [InlineData("Europe/Paris", "20211029T023000", false)]
    [InlineData("Europe/Paris", "20210326T023000", true)]
    [InlineData("America/New_York", "20211105T013000", false, true)]
    [InlineData("America/New_York", "20210312T023000", false)]
    [InlineData("Australia/Sydney", "20210402T023000", false)]
    [InlineData("Australia/Sydney", "20211001T023000", true)]
    public void ADateOfASeriesMeansTheSameToEveryReader(string zone, string from, bool floats, bool late = false)
    {
        ItemZone.Here = ItemZone.OfRow(zone)!;
        CalendarLoop.Result back = CalendarLoop.Run(Event(zone, from, from[..11] + "4500", "RRULE:FREQ=DAILY;COUNT=5\n"), Outlook());
        Ics own = back.Events[1];
        DateTime clock = DateTime.ParseExact(back.Events[0].First("EXDATE")!, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
        Assert.Equal(DateTime.ParseExact(from, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture).AddDays(2), clock);
        DateTime outlook = Local(clock, DateTimeZoneProviders.Tzdb[zone], Reader.Rfc);
        foreach (Reader reader in Enum.GetValues<Reader>()) if (!floats) Assert.Equal(late && reader != Reader.Rfc ? outlook.AddHours(1) : outlook, Read(Times(own)[0], zone, reader).Utc);
        Assert.Equal(floats, !Times(own)[0].Contains("TZID") && !Times(own)[0].EndsWith('Z'));
    }

    // ---- The check of the file ----

    internal static bool Holds(string source, Action<AppointmentRecord> before, Func<string, string>? fault, Action<PSTFile, PSTFolder>? edit = null)
    {
        bool holds = false;
        CalendarLoop.Run(source, before, edit: edit, inspect: pst =>
        {
            string path = Path.ChangeExtension(pst, ".check.ics");
            var open = new PSTFile(pst, FileAccess.Read);
            try
            {
                PSTFolder folder = open.TopOfPersonalFolders.FindChildFolder("Calendars").FindChildFolder("Home");
                CalendarExport count = CalendarItems.Export(open, folder, path, (_, _, _, _) => { }, new(() => DirectoryAddresses.Of(pst, default)), null, new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc));
                if (fault is not null)
                {
                    string text = File.ReadAllText(path), changed = fault(text);
                    Assert.NotEqual(text, changed);
                    File.WriteAllText(path, changed, new UTF8Encoding(false));
                }
                holds = CalendarReadback.Holds(open, folder, null, path, count.Said, default);
            }
            finally { open.CloseFile(); }
        });
        return holds;
    }

    [Fact]
    public void TheCheckReadsTheseHoursAsThunderbirdDoes()
    {
        const string Paris = "Europe/Paris", York = "America/New_York";
        string single = Event(Paris, "20211031T023000", "20211031T024500", Alarm("-PT15M")), west = Event(York, "20211107T013000", "20211107T014500", Alarm("-PT15M"));
        Action<AppointmentRecord> first = Outlook("20211031T003000Z", "20211031T004500Z"), west1 = Outlook("20211107T053000Z", "20211107T054500Z");
        Assert.True(Holds(single, first, null));
        Assert.False(Holds(single, first, t => t.Replace("DTSTART:20211031T003000Z", "DTSTART;TZID=Europe/Paris:20211031T023000").Replace("DTEND:20211031T004500Z", "DTEND;TZID=Europe/Paris:20211031T024500")));
        ItemZone.Here = ItemZone.OfRow(York)!;
        Assert.True(Holds(west, west1, null));
        Assert.False(Holds(west, west1, t => t.Replace("TRIGGER;VALUE=DATE-TIME:20211107T051500Z", "TRIGGER:-PT15M")));
        Assert.False(Holds(west, west1, t => t.Replace("DTSTART;TZID=America/New_York:20211107T013000", "DTSTART:20211107T053000Z")));
        Assert.False(Holds(west, west1, t => t.Replace("DTSTART;TZID=America/New_York:20211107T013000", "DTSTART;TZID=America/New_York:20211107T003000")));
        // Without the hidden line nobody knows that the first hour was meant.
        Assert.False(Holds(west, west1, t => System.Text.RegularExpressions.Regex.Replace(t, "X-CONTINUMAIL-TIME:.*\r\n( .*\r\n)*", "")));
        ItemZone.Here = ItemZone.OfRow(Paris)!;
        // The hour that does not exist: 02:30 is an hour early in Thunderbird.
        Assert.False(Holds(Event(Paris, "20210328T033000", "20210328T040000"), Outlook("20210328T013000Z", "20210328T020000Z"), t => t.Replace("DTSTART:20210328T033000", "DTSTART;TZID=Europe/Paris:20210328T023000")));
        foreach (var (zone, from, date) in new[] { (Paris, "20211029T023000", "20211031"), (Paris, "20210326T023000", "20210328"), (York, "20211105T013000", "20211107") })
        {
            ItemZone.Here = ItemZone.OfRow(zone)!;
            string series = Event(zone, from, from[..9] + (zone == York ? "014500" : "024500"), "RRULE:FREQ=DAILY;COUNT=5\n");
            Assert.True(Holds(series, Outlook(), null), date);
            Assert.False(Holds(series, Outlook(), t => System.Text.RegularExpressions.Regex.Replace(t, "BEGIN:VEVENT\r\nUID:[^\r]*-[0-9T]{15}\r\n.*?END:VEVENT\r\n", "", System.Text.RegularExpressions.RegexOptions.Singleline)), date);
        }
    }
}
