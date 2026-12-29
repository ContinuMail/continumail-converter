// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse.Items;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse.Items;

/// <summary>Appointments that never were in Thunderbird.</summary>
public class OutlookItemsTests
{
    private static readonly Guid P = PropertySetGuid.PSETID_Appointment, C = PropertySetGuid.PSETID_Common, M = PropertySetGuid.PSETID_Meeting;
    private static PropertyID Id(PSTFile file, int id, Guid set) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, set));
    private const string Plain = "BEGIN:VEVENT\nUID:x\nSUMMARY:Planning\nDTSTART;TZID=Europe/Paris:20270310T090000\nDTEND;TZID=Europe/Paris:20270310T100000\nEND:VEVENT\n";

    private static CalendarLoop.Result Run(Action<PSTFile, MessageObject> change, string source = Plain, IReadOnlySet<string>? user = null, Action<AppointmentRecord>? before = null) => CalendarLoop.Run(source, a => { a.Mark = null; a.UserFields = []; before?.Invoke(a); }, (file, folder) =>
    {
        for (int i = 0; i < folder.GetContentsTable().RowCount; i++) { MessageObject note = folder.GetMessage(i); change(file, note); note.SaveChanges(); }
    }, user);
    private static Ics One(CalendarLoop.Result back) => Assert.Single(back.Events);
    private static void Nothing(CalendarLoop.Result back, string code) { Assert.Empty(back.Text); Assert.Contains(code, back.Codes); Assert.Equal(1, back.Count.Omitted); }

    private static readonly JsonElement Made = JsonDocument.Parse(typeof(MeetingSeriesTests).Assembly.GetManifestResourceStream("OutlookSeries.json")!).RootElement;
    public static TheoryData<string> Series() => new(Made.GetProperty("cases").EnumerateArray().Select(c => c.GetProperty("name").GetString()!));

    // The moment of a line, a day as its midnight in Paris.
    private static DateTime Moment(IEnumerable<string> lines, string key)
    {
        string line = lines.Single(l => Ics.NameOf(l) == key), value = Ics.ValueOf(line);
        if (value.EndsWith('Z')) return DateTime.ParseExact(value, "yyyyMMdd'T'HHmmss'Z'", null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
        string zone = Ics.Parameters(line).FirstOrDefault(x => x.Key == "TZID").Value ?? "Europe/Paris";
        return TimeZoneInfo.ConvertTimeToUtc(DateTime.ParseExact(value, value.Length == 8 ? "yyyyMMdd" : "yyyyMMdd'T'HHmmss", null), TimeZoneInfo.FindSystemTimeZoneById(zone));
    }
    /// <summary>Paris shows two to three twice on 31 October 2021. The pattern of the series has only the clock, and the item of the date has the moment.</summary>
    [Theory]
    [InlineData(0, "DTSTART:20211031T023000", "DTEND:20211031T024500")]     // after a restart Thunderbird would show 03:30 in the zone
    [InlineData(-1, "DTSTART:20211031T003000Z", "DTEND:20211031T004500Z")]
    public void AMovedDateInTheHourThatComesTwiceKeepsItsMoment(int hours, string start, string end)
    {
        const string Moved = "BEGIN:VEVENT\nUID:x\nSUMMARY:Planning\nDTSTART;TZID=Europe/Paris:20211020T120000\nDTEND;TZID=Europe/Paris:20211020T130000\nRRULE:FREQ=DAILY;COUNT=30\nEND:VEVENT\n"
            + "BEGIN:VEVENT\nUID:x\nSUMMARY:Planning\nRECURRENCE-ID;TZID=Europe/Paris:20211031T120000\nDTSTART;TZID=Europe/Paris:20211031T023000\nDTEND;TZID=Europe/Paris:20211031T024500\nEND:VEVENT\n";
        CalendarLoop.Result back = CalendarLoop.Run(Moved, a =>
        {
            a.Mark = null;
            AppointmentException one = Assert.Single(a.Exceptions);
            (one.NewStartUtc, one.NewEndUtc) = (one.NewStartUtc!.Value.AddHours(hours), one.NewEndUtc!.Value.AddHours(hours));
        });
        Ics date = Assert.Single(back.Events, e => e.First("RECURRENCE-ID") is not null);
        Assert.Equal([start, end], date.Lines.Where(l => Ics.NameOf(l) is "DTSTART" or "DTEND").OrderDescending());
    }

    /// <summary>A reminder in the second of the two hours is no reminder that somebody put off.</summary>
    [Fact]
    public void AReminderInTheSecondHourIsNotPutOff()
    {
        const string Source = "BEGIN:VEVENT\nUID:x\nSUMMARY:Planning\nDTSTART;TZID=Europe/Paris:20211031T033000\nDTEND;TZID=Europe/Paris:20211031T040000\nBEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:Planning\nTRIGGER:-PT1H\nEND:VALARM\nEND:VEVENT\n";
        foreach (bool own in new[] { false, true }) Assert.DoesNotContain("SNOOZE", CalendarLoop.Run(Source, own ? a => a.Mark = null : null).Text);
    }

    private static void AddDate(PSTFile file, MessageObject series, DateTime was, DateTime start, DateTime end)
    {
        AttachmentObject at = AttachmentObject.CreateNewExceptionAttachmentObject(file, series.SubnodeBTree);
        ModifiedAppointmentInstance one = ModifiedAppointmentInstance.CreateNewModifiedInstance(file, at.SubnodeBTree);
        one.SetStartAndDuration(start, (int)(end - start).TotalMinutes);
        one.ExceptionReplaceTime = was;
        one.PC.SetBooleanProperty(Id(file, 0x8206, P), true);
        one.PC.SetStringProperty((PropertyID)0x1000, "Text of that date");
        one.SaveChanges(at.SubnodeBTree);
        at.StoreModifiedInstance(one, TimeZoneInfo.Utc);
        at.SaveChanges(series.SubnodeBTree);
        series.AddAttachment(at);
    }

    [Theory, MemberData(nameof(Series))]
    public void EverySeriesOfOutlookIsWrittenWithoutALoss(string name)
    {
        JsonElement c = Made.GetProperty("cases").EnumerateArray().Single(x => x.GetProperty("name").GetString() == name);
        byte[] zone = Made.GetProperty("zones")[c.GetProperty("zone").GetInt32()].GetBytesFromBase64();
        DateTime start = DateTime.FromFileTimeUtc(c.GetProperty("start").GetInt64()), end = DateTime.FromFileTimeUtc(c.GetProperty("end").GetInt64());
        List<List<string>> outlook = c.GetProperty("outlook").EnumerateArray().Select(e => e.EnumerateArray().Select(l => l.GetString()!).ToList()).ToList();
        CalendarLoop.Result Export(bool items) => Run((f, n) =>
        {
            foreach (var (id, time) in new[] { (0x820D, start), (0x820E, end), (0x8235, start), (0x8236, end) }) n.PC.SetDateTimeProperty(Id(f, id, P), time);
            foreach (var (id, time) in new[] { (0x8516, start), (0x8517, end) }) n.PC.SetDateTimeProperty(Id(f, id, C), time);
            foreach (int id in new[] { 0x825E, 0x825F, 0x8260 }) n.PC.SetBytesProperty(Id(f, id, P), zone);
            n.PC.SetBooleanProperty(Id(f, 0x8215, P), c.GetProperty("days").GetBoolean());
            n.PC.SetInt32Property(Id(f, 0x8205, P), outlook[0].Contains("TRANSP:TRANSPARENT") ? 0 : 2);
            n.PC.SetBooleanProperty(Id(f, 0x8223, P), true);
            n.PC.SetBytesProperty(Id(f, 0x8216, P), c.GetProperty("series").GetBytesFromBase64());
            foreach (int id in new[] { 0x0060, 0x0061 }) n.PC.RemoveProperty((PropertyID)id);
            if (items) foreach (List<string> date in outlook.Skip(1)) AddDate(f, n, Moment(date, "RECURRENCE-ID"), Moment(date, "DTSTART"), Moment(date, "DTEND"));
        });
        // The pattern says that a date has a text of its own, which is only in the item of that date.
        if (name == "changed")
        {
            var less = Export(false);
            Assert.Equal((outlook.Count, 1), (less.Events.Count, less.Numbers.Single(n => n.Code == "calendar-item-incomplete").Items));
        }
        var back = Export(name == "changed");
        Assert.True(back.Events.Count == outlook.Count, string.Join("\n", back.Issues));
        Assert.Empty(back.Issues);
        string Clock(IEnumerable<string> lines, string key) => lines.Where(l => l.StartsWith(key, StringComparison.Ordinal)).Select(Ics.ValueOf).Single();
        for (int i = 0; i < outlook.Count; i++)
            foreach (string key in new[] { "DTSTART", "DTEND" })
                if (!Clock(outlook[i], key).EndsWith('Z')) Assert.Equal(Clock(outlook[i], key), Clock(back.Events[i].Lines, key));
                else Assert.Equal(Moment(outlook[i], key), Moment(back.Events[i].Lines, key));
        Assert.Equal(outlook[0].Single(l => l.StartsWith("TRANSP")), back.Events[0].Lines.Single(l => l.StartsWith("TRANSP")));
        for (int i = 1; i < outlook.Count; i++)
        {
            Ics ours = back.Events[i];
            Assert.Equal(Moment(outlook[i], "RECURRENCE-ID"), Moment(ours.Lines, "RECURRENCE-ID"));
            Assert.Equal(outlook[i].Single(l => l.StartsWith("TRANSP")), ours.Lines.Single(l => l.StartsWith("TRANSP")));
            foreach (string key in new[] { "SUMMARY", "LOCATION" })
                if (outlook[i].Find(l => Ics.NameOf(l) == key) is { } line) Assert.Equal(Ics.ValueOf(line), ours.First(key));
        }
        Assert.Equal(outlook[0].Where(l => l.StartsWith("EXDATE", StringComparison.Ordinal)).Select(Ics.ValueOf), back.Events[0].Lines.Where(l => l.StartsWith("EXDATE", StringComparison.Ordinal)).Select(Ics.ValueOf));
    }

    [Fact]
    public void ADateThatOnlyThePatternCallsCancelled()
    {
        string series = Plain.Replace("END:VEVENT", "RRULE:FREQ=DAILY;COUNT=5\nEND:VEVENT");
        byte[] pattern = [];
        Run((f, n) => pattern = n.PC.GetBytesProperty(Id(f, 0x8216, P)), series + Plain.Replace("DTSTART", "RECURRENCE-ID;TZID=Europe/Paris:20270312T090000\nSTATUS:CANCELLED\nDTSTART").Replace("20270310", "20270312"));
        // Without the item of the date nobody knows what else is different.
        var back = Run((f, n) => n.PC.SetBytesProperty(Id(f, 0x8216, P), pattern), series);
        Assert.Equal([null, "CANCELLED"], back.Events.Select(e => e.First("STATUS")));
        Assert.Contains(("calendar-item-incomplete", 1), back.Numbers);
        back = Run((f, n) =>
        {
            n.PC.SetBytesProperty(Id(f, 0x8216, P), pattern);
            AddDate(f, n, new(2027, 3, 12, 8, 0, 0, DateTimeKind.Utc), new(2027, 3, 12, 8, 0, 0, DateTimeKind.Utc), new(2027, 3, 12, 9, 0, 0, DateTimeKind.Utc));     // it has no state
        }, series);
        Assert.Equal([null, "CANCELLED"], back.Events.Select(e => e.First("STATUS")));
    }

    [Theory]
    [InlineData("-P1D", 1)]
    [InlineData("-PT15M", 0)]
    public void AReminderOfASeriesOverAChangeOfTheClockIsCounted(string trigger, int count)
    {
        string without = Plain.Replace("END:VEVENT", "RRULE:FREQ=DAILY\nEND:VEVENT"), series = without.Replace("END:VEVENT", "BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER:" + trigger + "\nEND:VALARM\nEND:VEVENT");
        byte[] pattern = [];
        Run((f, n) => pattern = n.PC.GetBytesProperty(Id(f, 0x8216, P)), without);       // one that Outlook made has no dates with minutes of their own
        var made = Run((f, n) => n.PC.SetBytesProperty(Id(f, 0x8216, P), pattern), series);
        Assert.Equal(count, made.Codes.Count(c => c == "calendar-reminder-clock"));       // two a year, and the first 20 years are right
        Assert.Equal(1 + 40 * count, made.Events.Count);
        // As Thunderbird had it: the dates that the import gave minutes of their own are no changed dates.
        CalendarLoop.Result back = CalendarLoop.Run(series);
        Assert.Empty(back.Issues);
        Assert.Single(back.Events);
        Assert.Contains("TRIGGER:" + trigger, back.Text);
    }

    /// <summary>As the import does: all dates of the next 20 years, also when that is more than 40.</summary>
    [Fact]
    public void EveryReminderOverAChangeOfTheClockIsRightFor20Years()
    {
        string without = Plain.Replace("END:VEVENT", "RRULE:FREQ=DAILY\nEND:VEVENT"), series = without.Replace("END:VEVENT", "BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER:-P3D\nEND:VALARM\nEND:VEVENT");
        byte[] pattern = [];
        Run((f, n) => pattern = n.PC.GetBytesProperty(Id(f, 0x8216, P)), without);
        var made = Run((f, n) => n.PC.SetBytesProperty(Id(f, 0x8216, P), pattern), series);
        Assert.InRange(made.Events.Count, 1 + 114, 1 + 126);       // three dates, twice a year
        Assert.Contains("calendar-reminder-clock", made.Codes);     // the years after that
    }

    // [MS-OXCICAL] 2.1.3.1.1.20.62: "If PidLidReminderDelta is set to 0x5AE980E1, TRIGGER MUST be exported as 15 minutes."
    private const int Default = 0x5AE980E1;

    /// <summary>A meeting request, a phone or Exchange can leave the minutes to the settings of the user.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("RRULE:FREQ=WEEKLY;COUNT=5\n")]
    public void TheDefaultReminderIsFifteenMinutes(string rule)
    {
        void On(PSTFile f, MessageObject n)
        {
            n.PC.SetBooleanProperty(Id(f, 0x8503, C), true);
            n.PC.SetInt32Property(Id(f, 0x8501, C), Default);
            foreach (int id in new[] { 0x8502, 0x8560 }) n.PC.SetDateTimeProperty(Id(f, id, C), new DateTime(2027, 3, 10, 7, 45, 0, DateTimeKind.Utc));
        }
        var back = Run(On, Plain.Replace("END:VEVENT", rule + "END:VEVENT"));
        Assert.Contains("\nTRIGGER:-PT15M", back.Text);
        Assert.Single(back.Events);
        Assert.DoesNotContain("X-MOZ-", back.Text);
        Assert.Empty(back.Issues);
        var off = Run((f, n) => { On(f, n); n.PC.SetBooleanProperty(Id(f, 0x8503, C), false); }, Plain.Replace("END:VEVENT", rule + "END:VEVENT"));
        Assert.DoesNotContain("VALARM", off.Text);
        Assert.Single(off.Events);
    }

    [Fact]
    public void TheDefaultReminderOfOneDateIsFifteenMinutes()
    {
        const string Alarm = "BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:Planning\nTRIGGER:-PT{0}M\nEND:VALARM\n";
        string source = Plain.Replace("END:VEVENT", "RRULE:FREQ=WEEKLY;COUNT=5\n" + string.Format(Alarm, 60) + "END:VEVENT")
            + "BEGIN:VEVENT\nUID:x\nRECURRENCE-ID;TZID=Europe/Paris:20270317T090000\nSUMMARY:Planning\nDTSTART;TZID=Europe/Paris:20270317T100000\nDTEND;TZID=Europe/Paris:20270317T110000\n" + string.Format(Alarm, 1237) + "END:VEVENT\n";
        var back = Run((f, n) =>
        {
            byte[] data = n.PC.GetBytesProperty(Id(f, 0x8216, P));
            int at = data.AsSpan().IndexOf(BitConverter.GetBytes(1237));
            Assert.True(at > 0);
            BitConverter.GetBytes(Default).CopyTo(data, at);
            n.PC.SetBytesProperty(Id(f, 0x8216, P), data);
        }, source);
        Assert.Equal(["TRIGGER:-PT60M", "TRIGGER:-PT15M"], back.Text.Split("\r\n").Where(l => l.StartsWith("TRIGGER")));
    }

    /// <summary>Only a checksum shows that the PST is damaged. Any other failure can be a fault of ours, and then the source is not to blame.</summary>
    [Fact]
    public void AFailureOfOursIsNoDamageOfTheSource()
    {
        var back = Run((f, n) => { n.PC.SetBooleanProperty(Id(f, 0x8503, C), true); n.PC.SetInt32Property(Id(f, 0x8501, C), int.MaxValue); });
        Nothing(back, "calendar-item-unreadable");
        Assert.Equal(Mail2Pst.Core.Reporting.IssueOrigin.Converter, Mail2Pst.Core.Reverse.Items.ItemIssues.OriginOf("calendar-item-unreadable"));
        Assert.Equal(Mail2Pst.Core.Reporting.IssueOrigin.Converter, Mail2Pst.Core.Reverse.Items.ItemIssues.OriginOf("calendar-series-unreadable"));     // the pattern can be one that we do not know
        foreach (Exception ex in new Exception[] { new ArgumentOutOfRangeException(), new NullReferenceException(), new FormatException(), new OverflowException(), new InvalidOperationException(), new IndexOutOfRangeException(), new System.IO.InvalidDataException() })
            Assert.Equal("calendar-item-unreadable", Mail2Pst.Core.Reverse.Items.ItemIssues.CodeOf(ex));
        Assert.Equal("calendar-item-damaged", Mail2Pst.Core.Reverse.Items.ItemIssues.CodeOf(new InvalidChecksumException()));
        Assert.Equal(Mail2Pst.Core.Reporting.IssueOrigin.Source, Mail2Pst.Core.Reverse.Items.ItemIssues.OriginOf("calendar-item-damaged"));
    }

    /// <summary>Outlook counts the minutes that go by, so where the clock changes in between the date says the moment itself.</summary>
    [Theory]
    [InlineData("DTSTART;TZID=Europe/Paris:20270310T090000\nDTEND;TZID=Europe/Paris:20270310T100000", ";TZID=Europe/Paris:20270328T090000", "20270327T070000Z")]
    [InlineData("DTSTART;VALUE=DATE:20270310\nDTEND;VALUE=DATE:20270311", ";VALUE=DATE:20270329", "20270327T220000Z")]
    public void ADateAfterAChangeOfTheClockHasTheReminderOfOutlook(string times, string date, string fire)
    {
        string without = Plain.Replace("DTSTART;TZID=Europe/Paris:20270310T090000\nDTEND;TZID=Europe/Paris:20270310T100000", times + "\nRRULE:FREQ=DAILY;COUNT=30\nLOCATION:Room 4");
        var back = Run((f, n) => { n.PC.SetBooleanProperty(Id(f, 0x8503, C), true); n.PC.SetInt32Property(Id(f, 0x8501, C), 1440); }, without);
        Assert.Equal(2, back.Events.Count);
        Ics one = Assert.Single(back.Events, e => e.First("RECURRENCE-ID") is not null);
        Assert.Contains("RECURRENCE-ID" + date, one.Lines);
        Assert.Contains("DTSTART" + date, one.Lines);
        Assert.Equal("Room 4", one.First("LOCATION"));
        Assert.Contains("\nTRIGGER;VALUE=DATE-TIME:" + fire, back.Text);
        Assert.Contains("\nTRIGGER:-PT1440M", back.Text);
        Assert.Empty(back.Issues);
        // Into a PST again: that date has the minutes that it had, and the next export is the same.
        CalendarLoop.Result again = CalendarLoop.Run(string.Concat(back.Text.Replace("\r", "").Split("BEGIN:VEVENT\n").Skip(1).Select(e => "BEGIN:VEVENT\n" + e[..(e.IndexOf("END:VEVENT\n", StringComparison.Ordinal) + 11)])),
            edit: (f, folder) => { byte[] data = folder.GetMessage(0).PC.GetBytesProperty(Id(f, 0x8216, P)); DateTime day = date.EndsWith("0329") ? new(2027, 3, 29) : new(2027, 3, 28, 9, 0, 0);
                Mail2Pst.Core.Reverse.MeetingSeries.Change change = Assert.Single(Mail2Pst.Core.Reverse.MeetingSeries.Read(data, new DateTime(2027, 3, 10) + day.TimeOfDay, new DateTime(2027, 3, 10) + day.TimeOfDay + (day.Hour == 0 ? TimeSpan.FromDays(1) : TimeSpan.FromHours(1)), day.Hour == 0)!.Changes);
                Assert.Equal((day, 1440), (change.Was, change.Minutes ?? 1440)); });
        Assert.Equal(back.Events.Select(e => e.Canon()), again.Events.Select(e => e.Canon()));
    }

    [Theory]
    [InlineData("DTSTART;VALUE=DATE:20270329\nDTEND;VALUE=DATE:20270330")]      // a single day
    [InlineData("DTSTART;VALUE=DATE:20270310\nDTEND;VALUE=DATE:20270311\nRRULE:FREQ=WEEKLY;COUNT=2", "RECURRENCE-ID;VALUE=DATE:20270317\nDTSTART;VALUE=DATE:20270329\nDTEND;VALUE=DATE:20270330")]      // one date of a series was moved there
    [InlineData("DTSTART;TZID=Europe/Paris:20270310T090000\nDTEND;TZID=Europe/Paris:20270310T100000\nRRULE:FREQ=WEEKLY;COUNT=2", "RECURRENCE-ID;TZID=Europe/Paris:20270317T090000\nDTSTART;TZID=Europe/Paris:20270328T090000\nDTEND;TZID=Europe/Paris:20270328T100000")]
    public void AReminderBeforeAChangeOfTheClockSaysTheMoment(string times, string? moved = null)
    {
        const string Usual = "DTSTART;TZID=Europe/Paris:20270310T090000\nDTEND;TZID=Europe/Paris:20270310T100000";
        var back = Run((f, n) => { n.PC.SetBooleanProperty(Id(f, 0x8503, C), true); n.PC.SetInt32Property(Id(f, 0x8501, C), 1440); }, Plain.Replace(Usual, times) + (moved is null ? "" : Plain.Replace(Usual, moved)));
        Assert.Equal(moved is null ? 1 : 2, back.Events.Count);
        Assert.Contains("\nTRIGGER;VALUE=DATE-TIME:20270327T" + (times.Contains("TZID") ? "070000Z" : "220000Z"), back.Text);
    }

    [Fact]
    public void AReminderThatIsOffIsOffOnAChangedDateToo()
    {
        string item = Plain.Replace("END:VEVENT", "STATUS:CANCELLED\nBEGIN:VALARM\nACTION:DISPLAY\nTRIGGER:-P7D\nEND:VALARM\nBEGIN:VALARM\nACTION:DISPLAY\nTRIGGER:PT0M\nEND:VALARM\nEND:VEVENT");
        string source = item.Replace("STATUS", "RRULE:FREQ=DAILY;COUNT=5\nSTATUS") + item.Replace("DTSTART", "RECURRENCE-ID;TZID=Europe/Paris:20270312T090000\nDTSTART").Replace("20270310", "20270312").Replace("Planning", "Another");
        var back = CalendarLoop.Run(source, a => a.Mark = null);
        Assert.Equal(2, back.Events.Count);
        Assert.DoesNotContain("BEGIN:VALARM", back.Text);
        Assert.Contains("calendar-value-kept", back.Codes);
    }

    /// <summary>The import gives such a series the length that Thunderbird shows (seen in 162 and ESR 153), so the stated end says the same again.</summary>
    [Fact]
    public void ASeriesWhoseFirstNightHasAChangeOfTheClockIsOneSeries()
    {
        string night = Plain.Replace("20270310T090000", "20270327T230000").Replace("20270310T100000", "20270328T060000"), series = night.Replace("END:VEVENT", "RRULE:FREQ=DAILY;COUNT=3\nEND:VEVENT");
        var own = Run((_, _) => { }, series);
        Assert.Single(own.Events);
        Assert.Contains("DTEND;TZID=Europe/Paris:20270328T060000", own.Text);
        Assert.Contains("DTEND;TZID=Europe/Paris:20270328T060000", CalendarLoop.Run(series).Text);      // the lines of Thunderbird itself
        Assert.Single(Run((_, _) => { }, night).Events);
        Assert.Single(Run((_, _) => { }, series.Replace("0327T", "0320T").Replace("0328T", "0321T")).Events);     // it begins a week before
    }

    private static string NoFiles(string text) => text.Replace("END:VEVENT", "ATTACH;VALUE=BINARY;ENCODING=BASE64;FMTTYPE=text/plain;FILENAME=a.txt:YWJj\nEND:VEVENT");

    /// <summary>Real mailboxes have such a date: another title, and a flag that says whether it has files, without an item of its own.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AChangedDateWhoseItemIsNotThere(bool files)
    {
        string series = NoFiles(Plain.Replace("END:VEVENT", "RRULE:FREQ=DAILY;COUNT=5\nEND:VEVENT")), other = Plain.Replace("DTSTART", "RECURRENCE-ID;TZID=Europe/Paris:20270312T090000\nDTSTART").Replace("20270310", "20270312").Replace("Planning", "Another");
        byte[] pattern = [];
        Run((f, n) => pattern = n.PC.GetBytesProperty(Id(f, 0x8216, P)), series + (files ? NoFiles(other) : other));
        // The flag for files is not always written, so it is set here: after the times and the flags of the only change.
        int at = pattern.AsSpan().IndexOf([.. new byte[] { 1, 0 }, .. BitConverter.GetBytes((uint)((new DateTime(2027, 3, 12, 9, 0, 0) - new DateTime(1601, 1, 1)).TotalMinutes))]) + 14;
        int flags = BitConverter.ToUInt16(pattern, at), title = BitConverter.ToUInt16(pattern, at + 4), next = at + 2 + 4 + title;
        Assert.Equal(0x1, flags & 0x1F);
        if ((flags & 0x40) == 0) pattern = [.. pattern[..at], (byte)(flags | 0x40), (byte)(flags >> 8), .. pattern[(at + 2)..next], .. BitConverter.GetBytes(files ? 1 : 0), .. pattern[next..]];
        var back = Run((f, n) => n.PC.SetBytesProperty(Id(f, 0x8216, P), pattern), series);
        Assert.True(back.Events.Count == 2, string.Join("\n", back.Issues));
        Assert.Equal(["Planning", "Another"], back.Events.Select(e => e.First("SUMMARY")));
        Assert.Equal([true, false], back.Events.Select(e => e.First("ATTACH") is not null));
        Assert.Equal(files, back.Codes.Contains("calendar-item-incomplete"));
        Assert.DoesNotContain("calendar-series-unreadable", back.Codes);
    }

    [Fact]
    public void AWholeDaySeriesOfNoLengthHasOneDayEach()
    {
        string series = Plain.Replace("DTSTART;TZID=Europe/Paris:20270310T090000\nDTEND;TZID=Europe/Paris:20270310T100000", "DTSTART;VALUE=DATE:20270310\nDTEND;VALUE=DATE:20270311\nRRULE:FREQ=YEARLY");
        var back = Run((f, n) =>
        {
            byte[] pattern = n.PC.GetBytesProperty(Id(f, 0x8216, P));
            int at = pattern.AsSpan().IndexOf(new byte[] { 0x06, 0x30, 0, 0, 0x09, 0x30, 0, 0 }) + 12;     // the time of the end
            Assert.Equal(1440, BitConverter.ToInt32(pattern, at));
            BitConverter.GetBytes(0).CopyTo(pattern, at);
            n.PC.SetBytesProperty(Id(f, 0x8216, P), pattern);
            DateTime start = n.PC.GetDateTimeProperty(Id(f, 0x820D, P))!.Value;
            n.PC.SetDateTimeProperty(Id(f, 0x820E, P), start); n.PC.SetDateTimeProperty(Id(f, 0x8517, C), start); n.PC.SetInt32Property(Id(f, 0x8213, P), 0);
        }, series);
        Assert.Equal(("20270310", null), (One(back).First("DTSTART"), One(back).First("DTEND")));
        Assert.StartsWith("FREQ=YEARLY", One(back).First("RRULE"));
        Assert.Empty(back.Codes);
    }

    /// <summary>Without a zone Thunderbird counts the hours on the clock, so the end is the one that gives the other dates their length.</summary>
    [Fact]
    public void ASeriesWithoutAZoneThatFirstEndsWhenTheClockSkips()
    {
        string series = Plain.Replace("DTSTART;TZID=Europe/Paris:20270310T090000\nDTEND;TZID=Europe/Paris:20270310T100000", "DTSTART:20270327T163000\nDTEND:20270328T023000\nRRULE:FREQ=WEEKLY;COUNT=5");
        var back = CalendarLoop.Run(series, a => a.Mark = null);
        Assert.Equal(("20270327T163000", "20270328T023000"), (One(back).First("DTSTART"), One(back).First("DTEND")));
    }

    [Fact]
    public void TheReportCountsItems()
    {
        var back = Run((f, n) => n.PC.SetInt32Property(Id(f, 0x8214, P), 3), Plain + Plain.Replace("UID:x", "UID:y") + Plain.Replace("UID:x", "UID:z"));
        Assert.Equal([("calendar-value-kept", 3)], back.Numbers);
    }

    [Fact]
    public void AnItemHasAnIdAndTheUsualZone()
    {
        var back = Run((_, _) => { });
        Assert.Contains("DTSTART;TZID=Europe/Paris:20270310T090000", back.Text);
        Assert.EndsWith("@continumail", One(back).First("UID"));
        Assert.Empty(back.Issues);
        Assert.Single(back.Calendar.Parts, p => p.Kind == "VTIMEZONE");
    }

    [Theory]
    [InlineData(0, "TRANSPARENT", null, false)]
    [InlineData(1, "OPAQUE", "TENTATIVE", false)]
    [InlineData(2, "OPAQUE", null, false)]
    [InlineData(3, "OPAQUE", null, true)]
    [InlineData(4, "OPAQUE", null, true)]
    public void HowTheTimeIsShown(int busy, string shown, string? status, bool lost)
    {
        var back = Run((f, n) => n.PC.SetInt32Property(Id(f, 0x8205, P), busy));
        Assert.Equal((shown, status), (One(back).First("TRANSP"), One(back).First("STATUS")));
        Assert.Equal(lost, back.Issues.Exists(i => i.Text.Contains("out of office")));
        Assert.Equal(lost, back.Text.Contains("X-CONTINUMAIL-VALUE"));
    }

    private static void Own(PSTFile file, MessageObject note, string name, PropertyTypeName type, byte[] data) =>
        new MeetingValue(PropertySetGuid.PS_PUBLIC_STRINGS, 0, name, type, data).Write(file, note.PC);
    private static List<string> Kept(Ics item) => [.. (item.First("X-CONTINUMAIL-VALUE") ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries)];

    /// <summary>"No" and 0 are answers in a field that somebody made. Only for known values of Outlook they are the same as nothing.</summary>
    [Theory]
    [InlineData(PropertyTypeName.PtypBoolean, "000B", 4, true)]
    [InlineData(PropertyTypeName.PtypInteger32, "0003", 4, true)]
    [InlineData(PropertyTypeName.PtypFloating64, "0005", 8, true)]
    [InlineData(PropertyTypeName.PtypString, "001F", 0, false)]       // nothing was filled in, so there is nothing to tell
    public void NoAndZeroInAFieldOfYourOwnAreKeptAndCounted(PropertyTypeName type, string number, int length, bool said)
    {
        var back = Run((f, n) =>
        {
            Own(f, n, "Unpaid", type, new byte[length]);
            n.PC.SetBytesProperty(Id(f, 0x8540, C), ContactReturnTests.Fields("Unpaid"));
        });
        Assert.Contains($"{PropertySetGuid.PS_PUBLIC_STRINGS:N}/=Unpaid/{number}/{Convert.ToBase64String(new byte[length])}", Kept(One(back)));
        Assert.Equal(said ? [("calendar-value-kept", 1)] : [], back.Numbers);
    }

    /// <summary>Outlook 16 has these in every appointment (MS-OXOCAL says that a missing one is the same).</summary>
    [Fact]
    public void ZeroOfAKnownValueSaysNothing()
    {
        var back = Run((f, n) =>
        {
            foreach (int id in new[] { 0x8201, 0x8207, 0x8214, 0x8217, 0x8218, 0x8256, 0x8259 }) n.PC.SetInt32Property(Id(f, id, P), 0);
            foreach (int id in new[] { 0x8229, 0x8257, 0x825A }) n.PC.SetBooleanProperty(Id(f, id, P), false);
        });
        Assert.Empty(Kept(One(back)));
        Assert.Empty(back.Issues);
    }

    /// <summary>No document says that zero is the same as nothing, so it is kept. There is nothing to tell a person.</summary>
    [Fact]
    public void ZeroOfAnotherValueIsKept()
    {
        var back = Run((f, n) => n.PC.SetInt32Property(Id(f, 0x8245, P), 0));
        Assert.Contains($"{P:N}/8245/0003/AAAAAA==", Kept(One(back)));
        Assert.Empty(back.Issues);
    }

    /// <summary>The series has another value, so nothing on that date is a value too.</summary>
    [Fact]
    public void NothingOnAChangedDateIsKeptWhenTheSeriesHasSomething()
    {
        string series = Plain.Replace("END:VEVENT", "RRULE:FREQ=DAILY;COUNT=5\nEND:VEVENT") + Plain.Replace("DTSTART", "RECURRENCE-ID;TZID=Europe/Paris:20270312T090000\nDTSTART").Replace("20270310", "20270312").Replace("Planning", "Another");
        static MeetingValue[] Values(int colour, bool paid) => [MeetingValue.Of(P, 0x8214, colour), MeetingValue.Of(PropertySetGuid.PS_PUBLIC_STRINGS, 0, paid) with { Name = "Paid" }];
        var back = Run((_, _) => { }, series, before: a =>
        {
            a.Kept = Values(3, true);
            Assert.Single(a.Exceptions).Kept = Values(0, false);
        });
        Assert.Equal(2, back.Events.Count);
        Assert.Contains($"{P:N}/8214/0003/AAAAAA==", Kept(back.Events[1]));
        Assert.Contains($"{PropertySetGuid.PS_PUBLIC_STRINGS:N}/=Paid/000B/AAAAAA==", Kept(back.Events[1]));
    }

    [Fact]
    public void WhatThunderbirdHasNoPlaceForIsKeptAndCounted()
    {
        var back = Run((f, n) =>
        {
            n.PC.SetInt32Property(PropertyID.PidTagSensitivity, 1);
            n.PC.SetStringProperty(Id(f, 0x8535, C), "42");
            n.PC.SetInt32Property(Id(f, 0x8214, P), 3);
        });
        Assert.Equal(3, back.Issues.Count(i => i.Code == "calendar-value-kept"));
        Assert.Equal(4, Assert.Single(One(back).Lines, l => l.StartsWith("X-CONTINUMAIL-VALUE:")).Split('|').Length);     // the fourth says when the item was changed; Thunderbird keeps one line of a name
        Assert.DoesNotContain("42", string.Concat(back.Issues));
    }

    /// <summary>Outlook 16 asks for an answer in every appointment. Only a meeting has somebody who can give one.</summary>
    [Theory]
    [InlineData(0, true, true, false)]
    [InlineData(1, true, true, false)]     // the guests are asked for an answer in the file
    [InlineData(1, true, false, true)]
    public void WhatOutlookWritesByItselfIsNotCounted(int state, bool reply, bool response, bool said)
    {
        var back = Run((f, n) =>
        {
            n.PC.SetInt32Property(Id(f, 0x8217, P), state);
            n.PC.SetBooleanProperty((PropertyID)0x0C17, reply);
            n.PC.SetBooleanProperty((PropertyID)0x0063, response);
            n.PC.SetStringProperty((PropertyID)0x0C1A, "Unknown");
        });
        Assert.Equal(said, back.Codes.Contains("calendar-value-kept"));
        Assert.Contains("/0C17/", back.Text);      // it is in the file all the same
    }

    /// <summary>
    /// A whole file is in the calendar, seen or not, and so is a picture with its place in the text.
    /// </summary>
    [Theory]
    [InlineData("calendar-task-time-omitted", Mail2Pst.Core.Reporting.IssueOrigin.Converter)]
    [InlineData("calendar-task-time-unclear", Mail2Pst.Core.Reporting.IssueOrigin.Converter)]
    [InlineData("calendar-series-unreadable", Mail2Pst.Core.Reporting.IssueOrigin.Converter)]
    [InlineData("calendar-attachment-inside", Mail2Pst.Core.Reporting.IssueOrigin.Destination)]
    [InlineData("calendar-picture-hidden", Mail2Pst.Core.Reporting.IssueOrigin.Destination)]
    [InlineData("calendar-picture-omitted", Mail2Pst.Core.Reporting.IssueOrigin.Converter)]
    public void OnlyWhatIsWholeInTheFileIsAKnownLimitation(string code, Mail2Pst.Core.Reporting.IssueOrigin origin) => Assert.Equal(origin, ItemIssues.OriginOf(code));

    /// <summary>An appointment that came back with an import has no such state. A guest makes it something to tell.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AskingForAnAnswerIsCountedOnlyWithAGuest(bool guest)
    {
        var back = Run((f, n) =>
        {
            n.PC.SetBooleanProperty((PropertyID)0x0C17, true);
            if (guest) n.AddRecipient(new MessageRecipient("Guest", "guest@example.com", false, RecipientType.To));
        });
        Assert.Equal(guest, back.Codes.Contains("calendar-value-kept"));
        Assert.Contains("/0C17/", back.Text);
    }

    /// <summary>Outlook 16 writes no plain text beside the formatted one, but the start of it for the list.</summary>
    [Theory]
    [InlineData("Line 1 \r\n\r\nLine 3", false)]
    [InlineData("Line 1 \r\n\r\nLine 4", true)]
    public void TheStartOfAFormattedTextIsNotCounted(string start, bool said)
    {
        var back = Run((_, n) =>
        {
            n.PC.SetBytesProperty((PropertyID)0x1013, "<html><body><p>Line 1</p><p>Line 3</p><p>More</p></body></html>"u8.ToArray());
            foreach (int id in new[] { 0x3FD9, 0x6619 }) n.PC.SetStringProperty((PropertyID)id, start);
        });
        Assert.Contains("ALTREP", back.Text);
        Assert.Equal(said ? [("calendar-value-internal", 1)] : [], back.Numbers);
    }

    [Fact]
    public void TheReportHasWordsAndNoNumberOfAValue()
    {
        var back = Run((f, n) => { n.PC.SetStringProperty((PropertyID)0x3FD9, "Other"); n.PC.SetStringProperty((PropertyID)0x6619, "Other"); n.PC.SetInt32Property(Id(f, 0x8299, P), 3); });
        Assert.DoesNotContain(back.Issues, i => System.Text.RegularExpressions.Regex.IsMatch(i.Text, "[0-9A-F]{4}"));
        Assert.Equal([("calendar-value-internal", 1)], back.Numbers);
    }

    /// <summary>
    /// What Outlook does not show either is one notice, however many values there are. What means something to a person is a known
    /// limitation, named by its kind. Both are in the file, so the export is not incomplete.
    /// </summary>
    [Fact]
    public void InternalValuesAreOneNoticeAndTheOthersAreNamed()
    {
        var assistant = new Guid("11000e07-b51b-40d6-af21-caa85edab1d0");
        var back = Run((f, n) =>
        {
            // As Exchange has them in nearly every item.
            foreach (int id in new[] { 0x0062, 0x0E05, 0x0E4B, 0x0F02, 0x4030, 0x5D15, 0x3014, 0x1035 }) n.PC.SetInt32Property((PropertyID)id, 7);
            new MeetingValue(assistant, 5, null, PropertyTypeName.PtypBinary, [1, 2]).Write(f, n.PC);
            new MeetingValue(P, 0, "ResponseModeInternal", PropertyTypeName.PtypInteger32, [1, 0, 0, 0]).Write(f, n.PC);
            n.PC.SetInt32Property(Id(f, 0x8218, P), 3);
            n.PC.SetStringProperty(Id(f, 0x853A, C), "Ann");
            Own(f, n, "Project", PropertyTypeName.PtypString, Encoding.Unicode.GetBytes("Blue"));
        }, Plain + Plain.Replace("UID:x", "UID:y"));
        Assert.Equal([("calendar-value-internal", 2), ("calendar-value-kept", 2), ("calendar-value-kept", 2), ("calendar-value-kept", 2)], back.Numbers);
        Assert.Equal(["2 items with a value that Thunderbird has no place for: a field of your own or of another program. It is kept in the file.", "2 items with a value that Thunderbird has no place for: contacts. It is kept in the file.",
            "2 items with a value that Thunderbird has no place for: your own answer. It is kept in the file.", "2 items with internal values that Outlook does not show either. They are kept."], back.Issues.Select(i => i.Text).Order(StringComparer.Ordinal));
        Assert.Equal((IssueOrigin.Notice, IssueOrigin.Destination, IssueOrigin.Converter), (ItemIssues.OriginOf("calendar-value-internal"), ItemIssues.OriginOf("calendar-value-kept"), ItemIssues.OriginOf("calendar-value-omitted")));
        foreach (Ics item in back.Events) Assert.Equal(14, Kept(item).Count);       // and when it was changed
    }

    /// <summary>Lists of numbers and of binary values are kept too. What cannot be written is missing, and the report must not say that it is there.</summary>
    [Fact]
    public void AValueThatCannotBeWrittenIsMissing()
    {
        var back = Run((f, n) =>
        {
            n.PC.SetExternalProperty(Id(f, 0x8299, P), MeetingValue.ManyNumbers, [1, 0, 0, 0, 2, 0, 0, 0]);
            n.PC.SetExternalProperty(Id(f, 0x8298, P), (PropertyTypeName)0x1014, [1, 0, 0, 0, 0, 0, 0, 0]);
        });
        Assert.Equal([("calendar-value-internal", 1), ("calendar-value-omitted", 1)], back.Numbers);
        Assert.Contains($"{P:N}/8299/1003/AQAAAAIAAAA=", Kept(One(back)));
        Assert.Contains("is missing", back.Issues[1].Text);
    }

    [Fact]
    public void TimesThatAreMissingOrWrong()
    {
        Nothing(Run((f, n) => { foreach (int id in new[] { 0x820D, 0x8235 }) n.PC.RemoveProperty(Id(f, id, P)); n.PC.RemoveProperty(Id(f, 0x8516, C)); n.PC.RemoveProperty((PropertyID)0x0060); }), "calendar-item-without-start");
        // What is certain is exported, and the report says what is not.
        void Rest(CalendarLoop.Result some, string code, string? end)
        {
            Assert.Equal(("20270310T090000", end), (One(some).First("DTSTART"), One(some).First("DTEND")));
            Assert.Null(One(some).First("RRULE"));
            Assert.Contains((code, 1), some.Numbers);
            Assert.Equal(0, some.Count.Omitted);
        }
        Rest(Run((f, n) => n.PC.SetDateTimeProperty(Id(f, 0x820E, P), new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc))), "calendar-item-times-wrong", null);
        Rest(Run((f, n) => { n.PC.SetBooleanProperty(Id(f, 0x8223, P), true); n.PC.SetBytesProperty(Id(f, 0x8216, P), [1, 2, 3]); }), "calendar-series-unreadable", "20270310T100000");
        Rest(Run((f, n) => n.PC.SetBooleanProperty(Id(f, 0x8223, P), true)), "calendar-series-unreadable", "20270310T100000");
        var copy = Run((f, n) => { n.PC.RemoveProperty(Id(f, 0x820D, P)); n.PC.SetDateTimeProperty(Id(f, 0x8516, C), new(2027, 3, 10, 8, 0, 0, DateTimeKind.Utc)); });
        Assert.Equal("20270310T090000", One(copy).First("DTSTART"));
        Assert.Contains(("calendar-item-incomplete", 1), copy.Numbers);
        var back = Run((f, n) => { n.PC.RemoveProperty(Id(f, 0x820E, P)); n.PC.SetInt32Property(Id(f, 0x8213, P), 60); });
        Assert.Contains("DTEND;TZID=Europe/Paris:20270310T100000", back.Text);     // the length says it
        back = Run((f, n) => n.PC.RemoveProperty(Id(f, 0x820E, P)));
        Assert.DoesNotContain("DTEND", back.Text);
    }

    [Fact]
    public void AnItemWithoutATitleHasNone() => Assert.Null(One(Run((_, n) => n.PC.RemoveProperty(PropertyID.PidTagSubject))).First("SUMMARY")?.Trim() is { Length: > 0 } t ? t : null);

    [Fact]
    public void AWholeDayWithTheZoneOfAServer()
    {
        // Exchange writes UTC, although the day is one in Paris.
        byte[] utc = AppointmentWriter.Definition(TimeZoneInfo.Utc).GetBytes();
        void Day(PSTFile f, MessageObject n, DateTime start, DateTime end)
        {
            n.PC.SetBooleanProperty(Id(f, 0x8215, P), true);
            n.PC.SetDateTimeProperty(Id(f, 0x820D, P), start); n.PC.SetDateTimeProperty(Id(f, 0x820E, P), end);
            foreach (int id in new[] { 0x825E, 0x825F }) n.PC.SetBytesProperty(Id(f, id, P), utc);
        }
        var back = Run((f, n) => Day(f, n, new(2027, 3, 26, 23, 0, 0, DateTimeKind.Utc), new(2027, 3, 28, 22, 0, 0, DateTimeKind.Utc)));
        Assert.Contains("DTSTART;VALUE=DATE:20270327\r\nDTEND;VALUE=DATE:20270329", back.Text);
        Assert.Contains("calendar-day-derived", back.Codes);
        back = Run((f, n) => Day(f, n, new(2027, 3, 26, 11, 0, 0, DateTimeKind.Utc), new(2027, 3, 27, 11, 0, 0, DateTimeKind.Utc)));
        Assert.Contains("DTSTART:20270326T110000Z\r\nDTEND:20270327T110000Z", back.Text);     // the times are certain
        Assert.Contains(("calendar-day-unclear", 1), back.Numbers);
    }

    [Fact]
    public void TheSecondOfTwoEqualHoursIsTheOneOfThunderbird()
    {
        // 31 October 2027: the clock in Paris shows 02:30 at 00:30 and at 01:30 UTC.
        var back = Run((f, n) => { n.PC.SetDateTimeProperty(Id(f, 0x820D, P), new(2027, 10, 31, 1, 30, 0, DateTimeKind.Utc)); n.PC.SetDateTimeProperty(Id(f, 0x820E, P), new(2027, 10, 31, 2, 30, 0, DateTimeKind.Utc)); });
        Assert.Contains("DTSTART:20271031T023000\r\n", back.Text);
        Assert.Contains("S=20271031T023000/20271031T013000Z/", back.Text);
        Assert.DoesNotContain("calendar-zone-omitted", back.Codes);
    }

    [Theory]
    [InlineData(1601)]
    [InlineData(4500)]
    public void TheFirstAndTheLastYear(int year)
    {
        var back = Run((f, n) => { n.PC.SetDateTimeProperty(Id(f, 0x820D, P), new(year, 6, 1, 8, 0, 0, DateTimeKind.Utc)); n.PC.SetDateTimeProperty(Id(f, 0x820E, P), new(year, 6, 1, 9, 0, 0, DateTimeKind.Utc)); });
        Assert.Single(back.Events);
        Assert.Contains($"{year}0601T", back.Text);
    }

    private static readonly byte[] Goid = [.. Convert.FromHexString("040000008200E00074C5B7101A82E008"), 0, 0, 0, 0, .. new byte[16], 16, 0, 0, 0, .. Enumerable.Range(1, 16).Select(i => (byte)i)];

    [Fact]
    public void AMeetingHasTheIdThatEverybodyInItHas()
    {
        void Same(PSTFile f, MessageObject n) { n.PC.SetBytesProperty(Id(f, 0x03, M), Goid); n.PC.SetBytesProperty(Id(f, 0x23, M), Goid); }
        var back = Run(Same);
        Assert.Equal(Convert.ToHexString(Goid), One(back).First("UID"));
        Assert.Empty(back.Issues);
        back = Run(Same, Plain + Plain.Replace("UID:x", "UID:y"));
        Assert.Equal(2, back.Events.Select(e => e.First("UID")).Distinct().Count());
        Assert.Contains("calendar-id-repeated", back.Codes);
        // Another program gave it.
        byte[] other = [.. Convert.FromHexString("040000008200E00074C5B7101A82E008"), .. new byte[20], 25, 0, 0, 0, .. "vCal-Uid"u8, 1, 0, 0, 0, .. "a@example.org"u8, 0];
        Assert.Equal("a@example.org", One(Run((f, n) => { n.PC.SetBytesProperty(Id(f, 0x03, M), other); n.PC.SetBytesProperty(Id(f, 0x23, M), other); })).First("UID"));
    }

    [Fact]
    public void OneDateOfASeriesThatIsNotThere()
    {
        byte[] dated = [.. Goid]; (dated[16], dated[17], dated[18], dated[19]) = (2027 >> 8, 2027 & 255, 3, 9);
        var back = Run((f, n) => { n.PC.SetBytesProperty(Id(f, 0x03, M), dated); n.PC.SetBytesProperty(Id(f, 0x23, M), Goid); n.PC.SetDateTimeProperty(Id(f, 0x8228, P), new(2027, 3, 9, 8, 0, 0, DateTimeKind.Utc)); });
        Assert.Contains("RECURRENCE-ID;TZID=Europe/Paris:20270309T090000", back.Text);
        Assert.Equal(Convert.ToHexString(Goid), One(back).First("UID"));
        // Without the time nobody knows which date it was.
        back = Run((f, n) => { n.PC.SetBytesProperty(Id(f, 0x03, M), dated); n.PC.SetBytesProperty(Id(f, 0x23, M), Goid); });
        Assert.DoesNotContain("RECURRENCE-ID", back.Text);
        Assert.EndsWith("@continumail", One(back).First("UID"));
    }

    [Fact]
    public void AnotherKindOfItemIsCounted() => Nothing(Run((_, n) => n.PC.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.StickyNote")), "calendar-other-item-omitted");

    /// <summary>All the words are certain when the plain text of Outlook has them too. Then the result is published.</summary>
    [Theory]
    [InlineData("Some bold text", "", true)]
    [InlineData("Some bold text", @"\sl-400 ", true)]                                // only the height of the lines
    [InlineData("Some bold text and more", "", false)]
    [InlineData(null, "", false)]                                                    // nothing to compare with
    [InlineData("Some bold text", @"{\object\objemb{\*\objdata 00}}", false)]
    [InlineData("Some bold text", @"{\v secret}", false)]
    public void FormattedTextFromRtf(string? plain, string more, bool whole)
    {
        string rtf = @"{\rtf1\ansi\deff0{\fonttbl{\f0 Calibri;}}\f0 " + more + @"Some \b bold\b0  text\par}";
        byte[] body = Encoding.ASCII.GetBytes(rtf);
        byte[] data = [.. BitConverter.GetBytes(body.Length + 12), .. BitConverter.GetBytes(body.Length), .. BitConverter.GetBytes(0x414C454D), 0, 0, 0, 0, .. body];
        var back = Run((_, n) => { n.PC.SetBytesProperty((PropertyID)0x1009, data); if (plain is null) n.PC.RemoveProperty((PropertyID)0x1000); else n.PC.SetStringProperty((PropertyID)0x1000, plain); });
        string line = One(back).Lines.Single(l => l.StartsWith("DESCRIPTION"));
        Assert.Contains("ALTREP=\"data:text/html,", line);
        Assert.EndsWith(plain ?? "Some bold text", Ics.Plain(Ics.ValueOf(line)).Trim());
        string code = Assert.Single(back.Codes, c => c.StartsWith("calendar-text-"));
        Assert.Equal((whole ? "calendar-text-converted" : "calendar-text-uncompared", whole ? IssueOrigin.Destination : IssueOrigin.Converter), (code, ItemIssues.OriginOf(code)));
    }

    /// <summary>Shift+Enter in Outlook is a line break within a paragraph. The words beside it must not run together.</summary>
    [Fact]
    public void ALineBreakWithinAParagraph_IsALineBreak()
    {
        var back = Run((file, n) =>
        {
            n.PC.SetStringProperty(PropertyID.PidTagSubject, "Agenda\vBudget");
            n.PC.SetStringProperty(Id(file, 0x8208, P), "Room 1\vRoom 2");
            n.PC.SetStringProperty(PropertyID.PidTagBody, "First\vSecond\r\nThird");
        });
        Ics item = One(back);
        Assert.Equal(("Agenda\nBudget", "Room 1\nRoom 2", "First\nSecond\nThird"), (Ics.Plain(item.First("SUMMARY")!), Ics.Plain(item.First("LOCATION")!), Ics.Plain(item.First("DESCRIPTION")!)));
        Assert.DoesNotContain("calendar-characters-omitted", back.Codes);
    }

    [Fact]
    public void CharactersThatNoCalendarFileHolds()
    {
        var back = Run((_, n) => n.PC.SetStringProperty(PropertyID.PidTagSubject, "a\u0007b\ud800c \U0001F600 " + new string('\u00e6', 100)));
        Assert.Contains("calendar-characters-omitted", back.Codes);
        Assert.DoesNotContain('\u0007', back.Text);
        Assert.Contains("\U0001F600", One(back).First("SUMMARY"));
        Assert.All(back.Text.Split("\r\n"), l => Assert.True(Encoding.UTF8.GetByteCount(l) <= 75));
    }

    private const string Meeting = "BEGIN:VEVENT\nUID:x\nSUMMARY:Planning\nDTSTART;TZID=Europe/Paris:20270310T090000\nDTEND;TZID=Europe/Paris:20270310T100000\nORGANIZER;CN=Ann:mailto:ann@example.com\nATTENDEE;CN=Bo:mailto:bo@example.com\nATTENDEE;CN=Cy;CUTYPE=ROOM:mailto:cy@example.com\nEND:VEVENT\n";

    [Fact]
    public void AMeetingThatTheUserAccepted()
    {
        void Accept(PSTFile f, MessageObject n) { n.PC.SetInt32Property(Id(f, 0x8217, P), 3); n.PC.SetInt32Property(Id(f, 0x8218, P), 3); }
        var back = Run(Accept, Meeting, new HashSet<string> { "bo@example.com" });
        Assert.Contains(One(back).Lines, l => l.StartsWith("ATTENDEE") && l.Contains("PARTSTAT=ACCEPTED") && l.EndsWith("bo@example.com"));
        Assert.Contains(One(back).Lines, l => l.Contains("CUTYPE=RESOURCE") && l.EndsWith("cy@example.com"));
        Assert.Contains(One(back).Lines, l => l.StartsWith("ORGANIZER;CN=\"Ann\":mailto:ann@example.com"));
        Assert.DoesNotContain(back.Issues, i => i.Text.Contains("your own answer"));
        back = Run(Accept, Meeting);        // nobody says who the user is
        Assert.Contains(back.Issues, i => i.Text.Contains("your own answer"));
    }

    private const string BoAtWork = "/o=Example/ou=Group/cn=Recipients/cn=bo";

    /// <summary>Mails that somebody received. Nothing else in a PST says whose it is.</summary>
    private static void Received(PSTFile file, params (string By, string? Smtp, string? For)[] mails)
    {
        PSTFolder inbox = file.TopOfPersonalFolders.CreateChildFolder("Inbox", FolderItemTypeName.Note);
        foreach (var (by, smtp, forWhom) in mails)
        {
            Note mail = Note.CreateNewNote(file, inbox.NodeID);
            mail.PC.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.Note");
            mail.PC.SetStringProperty((PropertyID)0x0076, by);
            if (smtp is not null) mail.PC.SetStringProperty((PropertyID)0x5D07, smtp);
            if (forWhom is not null) mail.PC.SetStringProperty((PropertyID)0x0078, forWhom);
            mail.SaveChanges();
            inbox.AddMessage(mail);
        }
        inbox.SaveChanges();
    }
    private static (string, string?, string?)[] Times(int count, string by, string? smtp = null, string? forWhom = null) => [.. Enumerable.Repeat((by, smtp, forWhom), count)];

    private static void Answered(PSTFile f, MessageObject n, int answer) { n.PC.SetInt32Property(Id(f, 0x8217, P), 3); n.PC.SetInt32Property(Id(f, 0x8218, P), answer); }
    private static string AnswerOf(Ics item, string address) => Ics.Parameters(Assert.Single(item.Lines, l => l.StartsWith("ATTENDEE") && l.EndsWith(address))).Find(p => p.Key == "PARTSTAT").Value;

    [Theory]
    [InlineData(2, "TENTATIVE", "bo@example.com", null, null)]
    [InlineData(3, "ACCEPTED", "bo@example.com", null, null)]
    [InlineData(4, "DECLINED", "BO@example.com", null, "bo@example.com")]
    [InlineData(3, "ACCEPTED", BoAtWork, "bo@example.com", BoAtWork)]        // as Exchange stores it
    public void TheReceivedMailsSayWhoseAnswerItIs(int answer, string said, string by, string? smtp, string? forWhom)
    {
        var back = Run((f, n) => { Answered(f, n, answer); Received(f, Times(3, by, smtp, forWhom)); }, Meeting);
        Assert.Equal(said, AnswerOf(One(back), "bo@example.com"));
        Assert.Equal("NEEDS-ACTION", AnswerOf(One(back), "cy@example.com"));
        Assert.DoesNotContain(back.Issues, i => i.Text.Contains("your own answer"));
    }

    public static TheoryData<string> NotSure() => ["two mails only", "two people received mail", "not a guest", "received for another", "two addresses of one name"];

    /// <summary>An answer at the wrong person is worse than none, so the report says that it is not shown.</summary>
    [Theory, MemberData(nameof(NotSure))]
    public void NobodyKnowsForSureWhoseAnswerItIs(string why)
    {
        var back = Run((f, n) => { Answered(f, n, 3); Received(f, why switch
        {
            "two mails only" => Times(2, "bo@example.com"),
            "two people received mail" => [.. Times(9, "bo@example.com"), .. Times(1, "cy@example.com")],
            "not a guest" => Times(5, "di@example.com"),
            "received for another" => Times(5, "bo@example.com", null, "di@example.com"),
            _ => [.. Times(3, BoAtWork, "bo@example.com"), .. Times(3, BoAtWork, "bo@example.org")],
        }); }, Meeting);
        Assert.Equal("NEEDS-ACTION", AnswerOf(One(back), "bo@example.com"));
        Assert.Equal("NEEDS-ACTION", AnswerOf(One(back), "cy@example.com"));
        Assert.Contains(back.Issues, i => i.Text.Contains("your own answer"));
    }

    [Fact]
    public void ARowThatSaysAnotherAnswerIsNotChanged()
    {
        var back = Run((f, n) =>
        {
            Answered(f, n, 3); Received(f, Times(3, "bo@example.com"));
            for (int i = 0; i < n.RecipientCount; i++) if (Core.Reverse.StoredText.Column(n, i, PropertyID.PidTagEmailAddress) == "bo@example.com") n.RecipientsTable.SetInt32Property(i, (PropertyID)0x5FFF, 4);
        }, Meeting);
        Assert.Equal("DECLINED", AnswerOf(One(back), "bo@example.com"));
        Assert.Contains(back.Issues, i => i.Text.Contains("your own answer"));
    }

    /// <summary>The organizer of the user's own meetings is the user. A calendar of somebody else in the same PST says another name.</summary>
    [Theory]
    [InlineData("bo@example.com", "ACCEPTED")]
    [InlineData("di@example.com", "NEEDS-ACTION")]
    public void TheOwnMeetingsMustSayTheSame(string organizer, string said)
    {
        string own = Meeting.Replace("UID:x", "UID:y").Replace("SUMMARY:Planning", "SUMMARY:Own").Replace("ann@example.com", organizer);
        Assert.NotEqual(Meeting, own);
        var back = CalendarLoop.Run(Meeting + own, a => { a.Mark = null; a.UserFields = []; }, (f, folder) =>
        {
            for (int i = 0; i < folder.GetContentsTable().RowCount; i++)
            {
                MessageObject n = folder.GetMessage(i);
                if (n.Subject == "Own") { n.PC.SetInt32Property(Id(f, 0x8217, P), 1); n.PC.SetInt32Property(Id(f, 0x8218, P), 1); } else Answered(f, n, 3);
                n.SaveChanges();
            }
            Received(f, Times(3, "bo@example.com"));
        });
        Assert.Equal(said, AnswerOf(back.Events.Single(e => e.First("SUMMARY") == "Planning"), "bo@example.com"));
        Assert.Equal(said != "ACCEPTED", back.Issues.Exists(i => i.Text.Contains("your own answer")));
    }

    [Fact]
    public void ACancelledMeeting() => Assert.Equal("CANCELLED", One(Run((f, n) => n.PC.SetInt32Property(Id(f, 0x8217, P), 5), Meeting)).First("STATUS"));

    [Fact]
    public void ADamagedItemDoesNotStopTheOthers()
    {
        int seen = 0;
        var back = Run((f, n) =>
        {
            if (seen++ != 0) return;
            // A time that is stored as a number. To set a number alone would leave the time as it is.
            PropertyID id = Id(f, 0x820D, P);
            n.PC.RemoveProperty(id);
            n.PC.SetInt32Property(id, 7);
            Assert.Equal(PropertyTypeName.PtypInteger32, n.PC.GetRecordByPropertyID(id).wPropType);
        }, Plain + Plain.Replace("UID:x", "UID:y"));
        Assert.Single(back.Events);
        Assert.Equal((1, 1), (back.Count.Events, back.Count.Omitted));
        Assert.Contains("calendar-item-unreadable", back.Codes);     // nothing proves that the PST is damaged
    }

    [Fact]
    public void AZoneThatWindowsDoesNotKnowHasItsOwnRules()
    {
        TimeZoneInfo own = TimeZoneInfo.CreateCustomTimeZone("My zone", TimeSpan.FromMinutes(225), "My zone", "My zone");
        var back = Run((f, n) => { foreach (int id in new[] { 0x825E, 0x825F }) n.PC.SetBytesProperty(Id(f, id, P), AppointmentWriter.Definition(own).GetBytes()); });
        Assert.Contains("DTSTART;TZID=My zone (Outlook):20270310T114500", back.Text);
        Assert.Contains("TZOFFSETTO:+0345", back.Text);
    }
}
