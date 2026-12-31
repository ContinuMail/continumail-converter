// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse.Items;

/// <summary>Tasks: back as Thunderbird had them, with what was changed in Outlook, and those that Outlook made.</summary>
public class TasksTests
{
    private const string Head = "BEGIN:VTODO\nUID:7a2e\nCREATED:20260101T080000Z\nLAST-MODIFIED:20260102T090000Z\nSUMMARY:Report\n", End = "END:VTODO\n";
    private const string Days = "DTSTART;VALUE=DATE:20270310\nDUE;VALUE=DATE:20270312\n", Times = "DTSTART;TZID=Europe/Oslo:20270310T090000\nDUE;TZID=Europe/Oslo:20270312T160000\n";
    private static string Alarm(string trigger) => $"BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:Mozilla Alarm\nTRIGGER{trigger}\nEND:VALARM\n";

    private static readonly Guid T = PropertySetGuid.PSETID_Task, C = PropertySetGuid.PSETID_Common;
    private static PropertyID Id(PSTFile file, int id, Guid? set = null) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, set ?? T));
    private static DateTime Utc(int y, int m, int d, int h = 0, int min = 0) => new(y, m, d, h, min, 0, DateTimeKind.Utc);

    private static void Same(string source)
    {
        var back = CalendarLoop.Run(source);
        Ics[] wanted = Ics.Read(source).Parts.ToArray();
        Assert.True(wanted.Length == back.Events.Count, $"{back.Events.Count} tasks\n" + string.Join("\n", back.Issues));
        Assert.Equal((0, 1, 0), (back.Count.Events, back.Count.Tasks, back.Count.Omitted));
        for (int i = 0; i < wanted.Length; i++)
        {
            string[] a = wanted[i].Canon().Split('\n'), b = back.Events[i].Canon().Split('\n');
            Assert.True(a.SequenceEqual(b), "missing:\n" + string.Join("\n", a.Except(b)) + "\nadded:\n" + string.Join("\n", b.Except(a)) + "\n" + string.Join("\n", back.Issues));
        }
        Assert.DoesNotContain(back.Codes, c => c != "calendar-attachment-inside");
    }

    [Theory]
    [InlineData("nothing", "")]
    [InlineData("days", Days)]
    [InlineData("times", Times)]
    [InlineData("due only", "DUE;TZID=Europe/Oslo:20270312T160000\n")]
    [InlineData("due day only", "DUE;VALUE=DATE:20270312\n")]
    [InlineData("start only", "DTSTART;TZID=Europe/Oslo:20270310T090000\n")]
    [InlineData("utc", "DTSTART:20270310T090000Z\nDUE:20270310T230000Z\n")]
    [InlineData("floating", "DTSTART:20270310T090000\nDUE:20270310T100000\n")]
    [InlineData("floating midnight", "DTSTART:20270310T000000\nDUE:20270311T000000\n")]
    [InlineData("two zones", "DTSTART;TZID=America/New_York:20270310T200000\nDUE;TZID=Asia/Tokyo:20270312T010000\n")]
    [InlineData("second", "DUE;TZID=Europe/Oslo:20270312T160017\n")]
    [InlineData("needs action", Days + "STATUS:NEEDS-ACTION\n")]
    [InlineData("needs action with percent", Days + "STATUS:NEEDS-ACTION\nPERCENT-COMPLETE:40\n")]
    [InlineData("in process", Days + "STATUS:IN-PROCESS\nPERCENT-COMPLETE:33\n")]
    [InlineData("in process at zero", Days + "STATUS:IN-PROCESS\n")]
    [InlineData("percent only", Days + "PERCENT-COMPLETE:29\n")]
    [InlineData("percent zero", Days + "PERCENT-COMPLETE:0\n")]
    [InlineData("done", Days + "STATUS:COMPLETED\nCOMPLETED:20260311T101530Z\nPERCENT-COMPLETE:100\n")]
    [InlineData("done without a date", Days + "STATUS:COMPLETED\n")]
    [InlineData("done at fifty", Days + "STATUS:COMPLETED\nCOMPLETED:20260311T101500Z\nPERCENT-COMPLETE:50\n")]
    [InlineData("done but in process", Days + "STATUS:IN-PROCESS\nCOMPLETED:20260311T101500Z\nPERCENT-COMPLETE:100\n")]
    [InlineData("hundred only", Days + "PERCENT-COMPLETE:100\n")]
    [InlineData("cancelled", Days + "STATUS:CANCELLED\nPERCENT-COMPLETE:20\n")]
    [InlineData("other values", Days + "PRIORITY:3\nCLASS:CONFIDENTIAL\nSEQUENCE:4\nLOCATION:Room 1\nURL:https://example.com/a\nX-FOO:bar\nCATEGORIES:Work,Home\nDESCRIPTION:One\\, two\\nthree\n")]
    [InlineData("normal priority", Days + "PRIORITY:5\nCLASS:PUBLIC\nSEQUENCE:0\n")]
    [InlineData("people", Days + "ORGANIZER;CN=Ann:mailto:ann@example.com\nATTENDEE;CN=Bo;PARTSTAT=IN-PROCESS;X-A=1:mailto:bo@example.com\n")]
    [InlineData("file", Days + "ATTACH;FMTTYPE=text/plain;ENCODING=BASE64;VALUE=BINARY;FILENAME=a.txt:SGVsbG8=\nATTACH:https://example.com/file\n")]
    public void ATaskComesBackAsItWas(string name, string lines) { Assert.NotEmpty(name); Same(Head + lines + End); }

    [Theory]
    [InlineData(":-PT15M")]
    [InlineData(";RELATED=END:-PT30M")]
    [InlineData(";RELATED=END:-P1D")]
    [InlineData(";VALUE=DATE-TIME:20270309T120000Z")]
    [InlineData(":PT2H")]
    public void AReminderComesBackAsItWas(string trigger)
    {
        Same(Head + Times + Alarm(trigger) + End);
        Same(Head + Days + Alarm(trigger) + End);
        Same(Head + Times + Alarm(trigger) + Alarm(":-PT5M") + End);
        Same(Head + Times + "STATUS:COMPLETED\nCOMPLETED:20260311T101500Z\nPERCENT-COMPLETE:100\n" + Alarm(trigger) + End);
        Same(Head + Times + "X-MOZ-LASTACK:20270401T000000Z\n" + Alarm(trigger) + End);
        Same(Head + Times + "X-MOZ-SNOOZE-TIME:20270320T100000Z\n" + Alarm(trigger) + End);
    }

    [Theory]
    [InlineData("weekly", Times + "RRULE:FREQ=WEEKLY;COUNT=5\n")]
    [InlineData("without end", Times + "RRULE:FREQ=MONTHLY\n")]
    [InlineData("until", Days + "RRULE:FREQ=DAILY;UNTIL=20270320\n")]
    [InlineData("divided", Times + "RRULE:FREQ=MONTHLY;BYMONTHDAY=10,20;COUNT=6\n")]
    [InlineData("left out", Times + "RRULE:FREQ=WEEKLY;COUNT=5\nEXDATE;TZID=Europe/Oslo:20270317T090000\n")]
    [InlineData("left out, due only", "DUE;TZID=Asia/Tokyo:20270310T160000\nRRULE:FREQ=WEEKLY;COUNT=5\nEXDATE;TZID=Asia/Tokyo:20270317T160000\n")]
    [InlineData("first left out", Times + "RRULE:FREQ=WEEKLY;COUNT=5\nEXDATE;TZID=Europe/Oslo:20270310T090000\n")]
    [InlineData("more dates", Days + "RDATE;VALUE=DATE:20270401,20270415\n")]
    [InlineData("due only", "DUE;TZID=Europe/Oslo:20270312T160000\nRRULE:FREQ=WEEKLY;COUNT=3\n")]
    [InlineData("other zone", "DTSTART;TZID=Asia/Tokyo:20270310T010000\nRRULE:FREQ=WEEKLY;COUNT=5\n")]
    [InlineData("finished", Days + "STATUS:COMPLETED\nCOMPLETED:20270311T101500Z\nPERCENT-COMPLETE:100\nRRULE:FREQ=WEEKLY;COUNT=5\n")]
    [InlineData("finished, two days a month", Times + "STATUS:COMPLETED\nCOMPLETED:20270311T101500Z\nPERCENT-COMPLETE:100\nRRULE:FREQ=MONTHLY;BYMONTHDAY=10,20;COUNT=6\n")]
    [InlineData("finished without end", Days + "STATUS:COMPLETED\nCOMPLETED:20270311T101500Z\nPERCENT-COMPLETE:100\nRRULE:FREQ=WEEKLY\n")]
    [InlineData("without a date", "RRULE:FREQ=WEEKLY;COUNT=5\n")]
    [InlineData("reminder", Times + "RRULE:FREQ=WEEKLY;COUNT=5\nBEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:Mozilla Alarm\nTRIGGER:-PT15M\nEND:VALARM\n")]
    [InlineData("reminder put off", Times + "RRULE:FREQ=WEEKLY;COUNT=5\nX-MOZ-SNOOZE-TIME-1804665600000000:20270310T100000Z\nBEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:Mozilla Alarm\nTRIGGER:-PT15M\nEND:VALARM\n")]
    public void ARepeatedTaskComesBackAsItWas(string name, string lines) { Assert.NotEmpty(name); Same(Head + lines + End); }

    [Theory]
    [InlineData("done", "STATUS:COMPLETED\nCOMPLETED:20270317T101500Z\nPERCENT-COMPLETE:100\n")]
    [InlineData("other title", "PRIORITY:1\n")]
    public void AChangedDateComesBackAsItWas(string name, string lines)
    {
        Assert.NotEmpty(name);
        Same(Head + Times + "RRULE:FREQ=WEEKLY;COUNT=5\n" + End + Head.Replace("Report", "Other") + "RECURRENCE-ID;TZID=Europe/Oslo:20270317T090000\nDTSTART;TZID=Europe/Oslo:20270317T093000\nDUE;TZID=Europe/Oslo:20270319T160000\n" + lines + End);
    }

    // ------------------------------------------------------------------ changed in Outlook

    private static CalendarLoop.Result Changed(string lines, Action<PSTFile, MessageObject> change, int item = 0) => CalendarLoop.Run(Head + lines + End, edit: (file, folder) =>
    {
        MessageObject note = folder.GetMessage(item);
        change(file, note);
        note.SaveChanges();
    });
    private static Ics One(CalendarLoop.Result back) => Assert.Single(back.Events);
    private static string Line(Ics task, string name) => string.Join("|", task.Lines.Where(l => Ics.NameOf(l) == name));

    [Fact]
    public void AnotherDayCounts()
    {
        var back = Changed(Times, (f, n) => n.PC.SetDateTimeProperty(Id(f, 0x8105), Utc(2027, 3, 20)));
        // Outlook does not show the time, so it is the one of before.
        Assert.Equal(("DTSTART;TZID=Europe/Oslo:20270310T090000", "DUE;TZID=Europe/Oslo:20270320T160000"), (Line(One(back), "DTSTART"), Line(One(back), "DUE")));
        Assert.Equal(["calendar-value-internal"], back.Codes);
    }

    [Fact]
    public void AnotherTitleKeepsTheTimes()
    {
        var back = Changed(Times + "STATUS:NEEDS-ACTION\nPERCENT-COMPLETE:40\n" + Alarm(":-PT15M"), (_, n) => n.PC.SetStringProperty(PropertyID.PidTagSubject, "New"));
        Ics one = One(back);
        Assert.Equal(("DTSTART;TZID=Europe/Oslo:20270310T090000", "DUE;TZID=Europe/Oslo:20270312T160000", "New", "NEEDS-ACTION", "40", "7a2e"),
            (Line(one, "DTSTART"), Line(one, "DUE"), one.First("SUMMARY"), one.First("STATUS"), one.First("PERCENT-COMPLETE"), one.First("UID")));
        Assert.Contains("TRIGGER:-PT15M", back.Text);
        Assert.Empty(back.Issues);
    }

    [Fact]
    public void AFinishedTaskIsFinished()
    {
        var back = Changed(Times + "STATUS:IN-PROCESS\nPERCENT-COMPLETE:40\n" + Alarm(":-PT15M"), (f, n) =>
        {
            n.PC.SetInt32Property(Id(f, 0x8101), 2);
            n.PC.SetExternalProperty(Id(f, 0x8102), PropertyTypeName.PtypFloating64, BitConverter.GetBytes(1.0));
            n.PC.SetBooleanProperty(Id(f, 0x811C), true);
            n.PC.SetDateTimeProperty(Id(f, 0x810F), Utc(2027, 3, 10, 23));
            n.PC.SetBooleanProperty(Id(f, 0x8503, C), false);
        });
        Assert.Equal(("COMPLETED", "100", "20270310T230000Z"), (One(back).First("STATUS"), One(back).First("PERCENT-COMPLETE"), One(back).First("COMPLETED")));
        Assert.DoesNotContain("VALARM", back.Text);
    }

    [Fact]
    public void AReopenedTaskIsNotFinished()
    {
        var back = Changed(Days + "STATUS:COMPLETED\nCOMPLETED:20260311T101500Z\nPERCENT-COMPLETE:100\n", (f, n) =>
        {
            n.PC.SetInt32Property(Id(f, 0x8101), 0);
            n.PC.SetExternalProperty(Id(f, 0x8102), PropertyTypeName.PtypFloating64, BitConverter.GetBytes(0.0));
            n.PC.SetBooleanProperty(Id(f, 0x811C), false);
            n.PC.RemoveProperty(Id(f, 0x810F));
        });
        Assert.Null(One(back).First("COMPLETED"));
        Assert.Null(One(back).First("STATUS"));
        Assert.True(One(back).First("PERCENT-COMPLETE") is null or "0");
    }

    [Fact]
    public void AnotherReminderCounts()
    {
        var back = Changed(Times + Alarm(":-PT15M"), (f, n) => { foreach (int id in new[] { 0x8502, 0x8560 }) n.PC.SetDateTimeProperty(Id(f, id, C), Utc(2027, 3, 11, 7)); });
        Assert.Contains("TRIGGER;VALUE=DATE-TIME:20270311T070000Z", back.Text);
        Assert.DoesNotContain("-PT15M", back.Text);
        Assert.DoesNotContain("SNOOZE", back.Text);
        back = Changed(Times + Alarm(":-PT15M"), (f, n) => n.PC.SetDateTimeProperty(Id(f, 0x8560, C), Utc(2027, 3, 11, 7)));
        Assert.Contains("X-MOZ-SNOOZE-TIME:20270311T070000Z", back.Text);
        Assert.Contains("-PT15M", back.Text);
    }

    [Fact]
    public void ADividedTaskStaysApartWhenAPartChanged()
    {
        for (int item = 0; item < 2; item++)
        {
            var back = Changed(Times + "RRULE:FREQ=MONTHLY;BYMONTHDAY=10,20;COUNT=6\n", (_, n) => n.PC.SetStringProperty(PropertyID.PidTagSubject, "New"), item);
            Assert.Equal(2, back.Events.Select(e => e.First("UID")).Distinct().Count());
            Assert.Single(back.Events, e => e.First("SUMMARY") == "New");
            Assert.DoesNotContain(back.Events, e => e.First("RRULE")?.Contains("10,20") == true);
            Assert.Contains("calendar-event-apart", back.Codes);
        }
    }

    // ------------------------------------------------------------------ dates that were done one by one

    private static string Date(string at, string lines) => Head + $"RECURRENCE-ID{at}\n{lines}STATUS:COMPLETED\nCOMPLETED:20270301T101500Z\nPERCENT-COMPLETE:100\n" + End;
    private static string InOslo(int day) => Date($";TZID=Europe/Oslo:202703{day}T090000", $"DTSTART;TZID=Europe/Oslo:202703{day}T090000\nDUE;TZID=Europe/Oslo:202703{day + 2}T160000\n");
    private static string OnDay(int day) => Date($";VALUE=DATE:202703{day}", $"DTSTART;VALUE=DATE:202703{day}\nDUE;VALUE=DATE:202703{day + 2}\n");
    private static string InTokyo(int day) => Date($";TZID=Asia/Tokyo:202703{day}T010000", $"DTSTART;TZID=Asia/Tokyo:202703{day}T010000\n");

    public static TheoryData<string, string> DatesDone => new()
    {
        { "days", Head + Days + "RRULE:FREQ=WEEKLY;COUNT=3\n" + End + OnDay(10) + OnDay(17) + OnDay(24) },
        { "times", Head + Times + "RRULE:FREQ=WEEKLY;COUNT=3\n" + End + InOslo(10) + InOslo(17) + InOslo(24) },
        { "another zone", Head + "DTSTART;TZID=Asia/Tokyo:20270310T010000\nRRULE:FREQ=WEEKLY;COUNT=3\n" + End + InTokyo(10) + InTokyo(17) + InTokyo(24) },
        { "without a zone", Head + "DTSTART:20270310T090000\nRRULE:FREQ=WEEKLY;COUNT=2\n" + End + Date(":20270310T090000", "DTSTART:20270310T090000\n") + Date(":20270317T090000", "DTSTART:20270317T090000\n") },
        { "another title and state", Head.Replace("Report", "Nobody sees this\\, a\\nb") + Days + "PRIORITY:1\nSTATUS:IN-PROCESS\nPERCENT-COMPLETE:20\nRRULE:FREQ=WEEKLY;COUNT=2\n" + End + OnDay(10) + OnDay(17) },
        { "all kinds of lines that nobody sees", Head + Days + "DESCRIPTION:One\\, two\\nthree\nLOCATION;ALTREP=\"https://example.com/room\":Room 1\nCATEGORIES:Work,Ice\\, cream\nURL:https://example.com/a?b=1\nX-FOO;X-BAR=baz:1\nATTENDEE;CN=Bo:mailto:bo@example.com\nATTACH;ENCODING=BASE64;FILENAME=a.txt;FMTTYPE=text/plain;VALUE=BINARY:SGVsbG8=\nRRULE:FREQ=WEEKLY;COUNT=2\n" + Alarm(":-PT15M") + Alarm(";RELATED=END:-PT5M") + End + OnDay(10) + OnDay(17) },
        { "one date in all", Head + Days + "RRULE:FREQ=WEEKLY;COUNT=1\n" + End + OnDay(10) },
        { "one is left out", Head + Days + "RRULE:FREQ=WEEKLY;COUNT=3\nEXDATE;VALUE=DATE:20270317\n" + End + OnDay(10) + OnDay(24) },
        { "one is open", Head + Days + "RRULE:FREQ=WEEKLY;COUNT=3\n" + End + OnDay(10) + OnDay(17) },
        { "the last ones are done", Head + Days + "RRULE:FREQ=DAILY;COUNT=5\n" + End + OnDay(13) + OnDay(14) },
        { "the first and the last are done", Head + Days + "RRULE:FREQ=WEEKLY;COUNT=3\n" + End + OnDay(10) + OnDay(24) },
        { "a reminder", Head + Times + "RRULE:FREQ=WEEKLY;COUNT=2\n" + Alarm(":-PT15M") + End + InOslo(10) + InOslo(17) },
    };

    [Theory]
    [MemberData(nameof(DatesDone))]
    public void ARepeatedTaskWithAllDatesDoneComesBack(string name, string source)
    {
        Assert.NotEmpty(name);
        Same(source);
        // Any one of them was deleted in Outlook.
        int count = 0;
        CalendarLoop.Run(source, edit: (_, folder) => count = folder.MessageCount);
        for (int gone = 0; gone < count && count > 1; gone++) Assert.Contains("calendar-event-apart", CalendarLoop.Run(source, rows: Enumerable.Range(0, count).Where(i => i != gone).ToHashSet()).Codes);
    }

    public static TheoryData<string, string> DaysThatMove()
    {
        const string InTokyo = "DUE;TZID=Asia/Tokyo:20240620T073000\n";
        string On(string day, string lines) => Head + $"RECURRENCE-ID;TZID=Asia/Tokyo:{day}T073000\nDUE;TZID=Asia/Tokyo:{day}T073000\n" + lines + End;
        return new()
        {
            { "no end", Head + InTokyo + "RRULE:FREQ=WEEKLY\n" + End },
            { "an end", Head + InTokyo + "RRULE:FREQ=WEEKLY;COUNT=60\n" + End },
            { "a reminder", Head + InTokyo + "RRULE:FREQ=WEEKLY\n" + Alarm(";RELATED=END:-PT15M") + End },
            { "a start", Head + "DTSTART;TZID=Asia/Tokyo:20240619T100000\n" + InTokyo + "RRULE:FREQ=WEEKLY\n" + End },
            { "one is done", Head + InTokyo + "RRULE:FREQ=WEEKLY\n" + End + On("20240620", "STATUS:COMPLETED\nPERCENT-COMPLETE:100\nCOMPLETED:20240620T100000Z\n") },
            { "one was changed, in the winter", Head + InTokyo + "RRULE:FREQ=WEEKLY\n" + End + On("20241205", "PRIORITY:1\n") },
            { "one was deleted, in the winter", Head + InTokyo + "RRULE:FREQ=WEEKLY\nEXDATE;TZID=Asia/Tokyo:20241205T073000\n" + End },
        };
    }

    /// <summary>The day here changes with the clock, so it is a task for each stretch in Outlook. They are one again when nobody changed them.</summary>
    [Theory]
    [MemberData(nameof(DaysThatMove))]
    public void ATaskWhoseDayMovesIsOneAgain(string name, string source)
    {
        Assert.NotEmpty(name);
        Same(source);
    }

    /// <summary>Somebody deletes finished tasks in Outlook. The open one goes on from its own date.</summary>
    [Theory]
    [InlineData("days", Days, ";VALUE=DATE:20270324", ";VALUE=DATE:20270326", false)]
    [InlineData("times", Times, ";TZID=Europe/Oslo:20270324T090000", ";TZID=Europe/Oslo:20270326T160000", false)]
    [InlineData("due only", "DUE;TZID=Europe/Oslo:20270312T160000\n", "", ";TZID=Europe/Oslo:20270326T160000", false)]
    [InlineData("another zone, so days", "DTSTART;TZID=Asia/Tokyo:20270310T010000\n", ";VALUE=DATE:20270323", "", false)]     // in summer it is another hour here
    [InlineData("days, one of two", Days, ";VALUE=DATE:20270324", ";VALUE=DATE:20270326", true)]
    [InlineData("times, one of two", Times, ";TZID=Europe/Oslo:20270324T090000", ";TZID=Europe/Oslo:20270326T160000", true)]
    public void TheOpenPartOfATaskKeepsItsOwnDate(string name, string times, string start, string due, bool some)
    {
        Assert.NotEmpty(name);
        Func<int, string> date = times == Days ? OnDay : times.StartsWith("DUE") ? d => Date($";TZID=Europe/Oslo:202703{d + 2}T160000", $"DUE;TZID=Europe/Oslo:202703{d + 2}T160000\n") : times == Times ? InOslo : InTokyo;
        string source = Head + times + "RRULE:FREQ=WEEKLY;COUNT=10\n" + End + date(10) + date(17);
        var back = CalendarLoop.Run(source, rows: some ? new HashSet<int> { 0, 2 } : new HashSet<int> { 0 });
        Ics open = Assert.Single(back.Events, e => e.First("STATUS") != "COMPLETED");
        Assert.Equal((start.Length > 0 ? "DTSTART" + start : "", due.Length > 0 ? "DUE" + due : ""), (Line(open, "DTSTART"), Line(open, "DUE")));
        Assert.Contains("COUNT=8", open.First("RRULE"));
        Assert.Contains("calendar-event-apart", back.Codes);
        Assert.Equal(some ? 2 : 1, back.Events.Count);
    }

    // ------------------------------------------------------------------ made by Outlook

    private static CalendarLoop.Result Outlook(Action<PSTFile, MessageObject> change, string lines = Days, Action<TaskRecord>? before = null) => CalendarLoop.Run(Head + lines + End, beforeTask: t => { t.Mark = null; t.UserFields = []; before?.Invoke(t); }, edit: (file, folder) =>
    {
        MessageObject note = folder.GetMessage(0);
        change(file, note);
        note.SaveChanges();
    });
    private static void Nothing(CalendarLoop.Result back, string code) { Assert.Empty(back.Text); Assert.Contains(code, back.Codes); Assert.Equal((0, 1), (back.Count.Tasks, back.Count.Omitted)); }

    [Fact]
    public void ATaskOfOutlookHasDays()
    {
        var back = Outlook((_, _) => { });
        Assert.Equal(("DTSTART;VALUE=DATE:20270310", "DUE;VALUE=DATE:20270312"), (Line(One(back), "DTSTART"), Line(One(back), "DUE")));
        Assert.EndsWith("@continumail", One(back).First("UID"));
        Assert.Empty(back.Issues);
        Assert.DoesNotContain("VTIMEZONE", back.Text);
    }

    [Theory]
    [InlineData(0, 0.0, null, null, false)]
    [InlineData(1, 0.25, "IN-PROCESS", "25", false)]
    [InlineData(1, 0.29, "IN-PROCESS", "29", false)]
    [InlineData(3, 0.5, null, "50", true)]      // waiting for somebody
    [InlineData(4, 0.0, null, null, true)]      // put off
    [InlineData(1, 0.335, "IN-PROCESS", null, true)]
    public void TheStateOfATask(int state, double done, string? status, string? percent, bool kept)
    {
        var back = Outlook((f, n) => { n.PC.SetInt32Property(Id(f, 0x8101), state); n.PC.SetExternalProperty(Id(f, 0x8102), PropertyTypeName.PtypFloating64, BitConverter.GetBytes(done)); });
        Assert.Equal((status, percent), (One(back).First("STATUS"), One(back).First("PERCENT-COMPLETE")));
        Assert.Equal(kept, back.Codes.Contains("calendar-value-kept"));
        Assert.Equal(kept, back.Text.Contains("X-CONTINUMAIL-VALUE"));
    }

    [Fact]
    public void DaysThatAreNone()
    {
        var back = Outlook((f, n) => n.PC.SetDateTimeProperty(Id(f, 0x8105), Utc(2027, 3, 1)));
        Assert.Equal(("DTSTART;VALUE=DATE:20270310", ""), (Line(One(back), "DTSTART"), Line(One(back), "DUE")));
        Assert.Contains(("calendar-item-times-wrong", 1), back.Numbers);
        Assert.Contains("X-CONTINUMAIL-VALUE", back.Text);
        // Outlook means "none" with the last year.
        back = Outlook((f, n) => { foreach (int id in new[] { 0x8104, 0x8105 }) n.PC.SetDateTimeProperty(Id(f, id), Utc(4501, 1, 1)); });
        Assert.DoesNotMatch(@"(?<!\d{8}T\d{1,2})4501", back.Text);      // but the time of the run can be 23:45:01
        Assert.Equal("", Line(One(back), "DUE"));
    }

    /// <summary>The day is stored on the clock of the computer, and the common times say which moment that is.</summary>
    [Theory]
    [InlineData(9, 45, 7, 45, 10, 45, 8, 45, "DTSTART:20270310T074500Z", "DUE:20270310T084500Z", false)]
    [InlineData(9, 45, 9, 45, 10, 45, 10, 45, "DTSTART:20270310T094500Z", "DUE:20270310T104500Z", false)]
    [InlineData(9, 45, 7, 40, 10, 45, 8, 45, "DTSTART;VALUE=DATE:20270310", "DUE;VALUE=DATE:20270310", true)]      // no clock has this offset
    [InlineData(9, 45, 7, 45, 0, 0, 0, 0, "DTSTART;VALUE=DATE:20270310", "DUE;VALUE=DATE:20270310", true)]        // one time and one day
    [InlineData(10, 45, 8, 45, 9, 45, 7, 45, "DTSTART;VALUE=DATE:20270310", "DUE;VALUE=DATE:20270310", true)]     // it ends before it begins
    public void ATaskWithATimeOfDayIsExported(int h1, int m1, int uh1, int um1, int h2, int m2, int uh2, int um2, string start, string due, bool said)
    {
        var back = Outlook((f, n) =>
        {
            n.PC.SetDateTimeProperty(Id(f, 0x8104), Utc(2027, 3, 10, h1, m1)); n.PC.SetDateTimeProperty(Id(f, 0x8105), Utc(2027, 3, 10, h2, m2));
            n.PC.SetDateTimeProperty(Id(f, 0x8516, C), Utc(2027, 3, 10, uh1, um1)); n.PC.SetDateTimeProperty(Id(f, 0x8517, C), Utc(2027, 3, 10, uh2, um2));
        });
        Assert.Equal((start, due), (Line(One(back), "DTSTART"), Line(One(back), "DUE")));
        Assert.Equal(said, back.Codes.Contains("calendar-value-kept"));
        Assert.Equal(said, back.Text.Contains("X-CONTINUMAIL-VALUE"));
        Assert.Equal(0, back.Count.Omitted);
    }

    [Fact]
    public void AReminderIsAMoment()
    {
        var back = Outlook((f, n) => { n.PC.SetBooleanProperty(Id(f, 0x8503, C), true); foreach (int id in new[] { 0x8502, 0x8560 }) n.PC.SetDateTimeProperty(Id(f, id, C), Utc(2027, 3, 11, 7)); });
        Assert.Contains("TRIGGER;VALUE=DATE-TIME:20270311T070000Z", back.Text);
        Assert.Empty(back.Issues);
    }

    [Fact]
    public void ARepeatedTaskGoesOnFromItsDate()
    {
        const string weekly = Days + "RRULE:FREQ=WEEKLY;COUNT=5\n";
        Assert.Equal("5", Count(One(Outlook((_, _) => { }, weekly))));
        // Two are done: Outlook moves the days and leaves the pattern as it is.
        static void To(PSTFile f, MessageObject n, int start, int due)
        {
            foreach (var (day, local, date) in new[] { (0x8104, 0x8516, start), (0x8105, 0x8517, due) })
            {
                n.PC.SetDateTimeProperty(Id(f, day), Utc(2027, 3, date));
                n.PC.SetDateTimeProperty(Id(f, local, C), TimeZoneInfo.ConvertTimeToUtc(new DateTime(2027, 3, date), TimeZoneInfo.Local));
            }
        }
        var back = Outlook((f, n) => To(f, n, 24, 26), weekly);
        Assert.Equal(("DTSTART;VALUE=DATE:20270324", "3"), (Line(One(back), "DTSTART"), Count(One(back))));
        Assert.Empty(back.Issues);
        // This day is none of the pattern.
        void First(CalendarLoop.Result some, string code, string start)
        {
            Assert.Equal((start, null), (Line(One(some), "DTSTART"), One(some).First("RRULE")));
            Assert.Contains((code, 1), some.Numbers);
            Assert.Contains("X-CONTINUMAIL-VALUE", some.Text);
        }
        First(Outlook((f, n) => To(f, n, 25, 27), weekly), "calendar-series-unreadable", "DTSTART;VALUE=DATE:20270325");
        // The next one comes so many days after this one is done.
        First(Outlook((f, n) => { byte[] data = n.PC.GetBytesProperty(Id(f, 0x8116)); data[18] = 1; n.PC.SetBytesProperty(Id(f, 0x8116), data); }, weekly), "calendar-task-regenerates", "DTSTART;VALUE=DATE:20270310");
        First(Outlook((f, n) => n.PC.SetBytesProperty(Id(f, 0x8116), [1, 2, 3]), weekly), "calendar-series-unreadable", "DTSTART;VALUE=DATE:20270310");
        static string? Count(Ics task) => task.First("RRULE")!.Split(';').FirstOrDefault(p => p.StartsWith("COUNT="))?[6..];
    }

    [Fact]
    public void TheReminderOfARepeatedTaskComesOnEachDate()
    {
        DateTime midnight = TimeZoneInfo.ConvertTimeToUtc(new DateTime(2027, 3, 10), TimeZoneInfo.Local);
        var back = Outlook((f, n) => { n.PC.SetBooleanProperty(Id(f, 0x8503, C), true); foreach (int id in new[] { 0x8502, 0x8560 }) n.PC.SetDateTimeProperty(Id(f, id, C), midnight.AddHours(8)); }, Days + "RRULE:FREQ=WEEKLY;COUNT=5\n");
        Assert.Contains("TRIGGER:PT480M", back.Text);
    }

    public static TheoryData<string, int> KindsAndDays()
    {
        var all = new TheoryData<string, int>();
        foreach (string kind in new[] { "days", "times", "due only", "due day", "another reminder", "no end" }) foreach (int before in new[] { 0, 1, 20, 77, 400 }) all.Add(kind, before);
        return all;
    }

    /// <summary>The user gives a repeated task of Thunderbird a reminder in Outlook. It is one of every date.</summary>
    [Theory]
    [MemberData(nameof(KindsAndDays))]
    public void AReminderThatARepeatedTaskGotInOutlookIsInTheFile(string kind, int before)
    {
        DateTime midnight = TimeZoneInfo.ConvertTimeToUtc(new DateTime(2027, 3, 10), TimeZoneInfo.Local);
        string source = kind switch
        {
            "days" => Days + "RRULE:FREQ=WEEKLY;COUNT=5\n", "times" => Times + "RRULE:FREQ=WEEKLY;COUNT=5\n", "due only" => "DUE:20270310T140000\nRRULE:FREQ=WEEKLY;COUNT=5\n",
            "due day" => "DUE;VALUE=DATE:20270310\nRRULE:FREQ=WEEKLY;COUNT=5\n", "no end" => Times + "RRULE:FREQ=WEEKLY\n", _ => Times + "RRULE:FREQ=WEEKLY;COUNT=5\n" + Alarm(":-PT15M"),
        };
        var back = Changed(source, (f, n) => { n.PC.SetBooleanProperty(Id(f, 0x8503, C), true); foreach (int id in new[] { 0x8502, 0x8560 }) n.PC.SetDateTimeProperty(Id(f, id, C), midnight.AddDays(-before).AddHours(8)); });
        Assert.Contains("TRIGGER", back.Text);
        Assert.Contains("RRULE:FREQ=WEEKLY", back.Text);
        Assert.DoesNotContain("PT15M", back.Text);
    }

    /// <summary>Outlook reminds at the same time on the clock of this computer. A task in another zone moves on that clock, and Thunderbird reminds before its start.</summary>
    [Theory]
    [InlineData("DTSTART:20270310T090000Z\nDUE:20270310T100000Z\nRRULE:FREQ=WEEKLY\n", true)]
    [InlineData("DTSTART:20270310T090000Z\nDUE:20270310T100000Z\nRRULE:FREQ=WEEKLY;COUNT=2\n", false)]      // over before the clock changes
    [InlineData("DTSTART:20270310T090000Z\nDUE:20270310T100000Z\nRRULE:FREQ=WEEKLY;COUNT=5\n", true)]
    [InlineData("DTSTART:20270310T090000Z\nDUE:20270310T100000Z\nRRULE:FREQ=WEEKLY;COUNT=4\nEXDATE:20270331T090000Z\n", false)]     // the only date in summer is taken out
    [InlineData("DUE:20270310T100000Z\nRRULE:FREQ=WEEKLY\n", true)]
    [InlineData("DTSTART;TZID=America/New_York:20270310T090000\nDUE;TZID=America/New_York:20270310T100000\nRRULE:FREQ=WEEKLY\n", true)]
    [InlineData("DTSTART;TZID=Europe/Copenhagen:20270310T090000\nDUE;TZID=Europe/Copenhagen:20270310T100000\nRRULE:FREQ=WEEKLY\n", false)]
    [InlineData("DTSTART:20270310T090000\nDUE:20270310T100000\nRRULE:FREQ=WEEKLY\n", false)]
    public void AReminderThatDiffersByAnHourOnSomeDatesIsNamed(string times, bool named)
    {
        if (!ClockOfCopenhagen) return;
        foreach (int before in new[] { 0, 1, 20 })
        {
            var back = Changed(times, (f, n) => { n.PC.SetBooleanProperty(Id(f, 0x8503, C), true); foreach (int id in new[] { 0x8502, 0x8560 }) n.PC.SetDateTimeProperty(Id(f, id, C), Utc(2027, 3, 10, 9).AddDays(-before)); });
            // An hour before the start in Copenhagen is an hour less in UTC, and the file has it for the date that the reminder was set for.
            string line = back.Text.Split('\n').Single(l => l.StartsWith("TRIGGER")).Trim();
            int at = times.StartsWith("DUE") ? 60 : times.Contains("New_York") ? 300 : times.Contains("Z\n") ? 0 : -60;
            int minutes = before * 1440 + at;
            Assert.EndsWith(minutes == 0 ? ":PT0M" : minutes > 0 ? $":-PT{minutes}M" : $":PT{-minutes}M", line.Replace("PT0S", "PT0M").Replace(":-PT0M", ":PT0M"));
            bool allInWinter = times.Contains("COUNT=5") && before == 20;     // 20 days before 7 April
            Assert.Equal(named && !allInWinter, back.Codes.Contains("calendar-reminder-clock"));
        }
    }

    [Fact]
    public void TheReminderOfARepeatedTaskGoesByTheClockWhenItChangesInBetween()
    {
        // The last day before the clock of this computer changes. Without such a clock every day will do.
        DateTime day = Enumerable.Range(0, 366).Select(i => new DateTime(2027, 1, 1).AddDays(i)).FirstOrDefault(d => TimeZoneInfo.Local.GetUtcOffset(d) != TimeZoneInfo.Local.GetUtcOffset(d.AddDays(1).AddHours(12)), new DateTime(2027, 3, 10));
        DateTime Moment(DateTime clock) => TimeZoneInfo.ConvertTimeToUtc(clock, TimeZoneInfo.Local);
        var back = Outlook((f, n) =>
        {
            n.PC.SetBooleanProperty(Id(f, 0x8503, C), true);
            foreach (int id in new[] { 0x8502, 0x8560 }) n.PC.SetDateTimeProperty(Id(f, id, C), Moment(day.AddDays(3).AddHours(8)));
        }, $"DTSTART;VALUE=DATE:{day:yyyyMMdd}\nDUE;VALUE=DATE:{day.AddDays(4):yyyyMMdd}\nRRULE:FREQ=WEEKLY;COUNT=5\n");
        Assert.Contains("TRIGGER:PT4800M", back.Text);     // three days and eight hours, whatever the clock did
    }

    // On 31 October 2021 the clock here shows two to three twice: at 9 and at 10 o'clock in Tokyo.
    private static bool ClockOfCopenhagen => TimeZoneInfo.Local.HasSameRules(TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen"));
    private static string OneIsDone(int hour, bool start, bool due)
    {
        string At(string day) => (start ? $"DTSTART;TZID=Asia/Tokyo:{day}T{hour:00}2500\n" : "") + (due ? $"DUE;TZID=Asia/Tokyo:{day}T{hour:00}3000\n" : "");
        return Head + At("20210930") + "RRULE:FREQ=DAILY;COUNT=60\n" + End + Head + $"RECURRENCE-ID;TZID=Asia/Tokyo:20211031T{hour:00}{(start ? 25 : 30)}00\n" + At("20211031") + "STATUS:COMPLETED\nPERCENT-COMPLETE:100\nCOMPLETED:20211101T100000Z\n" + End;
    }
    private static void WithoutMoment(PSTFile file, PSTFolder folder)
    {
        for (int i = 0; i < folder.MessageCount; i++)
        {
            MessageObject n = folder.GetMessage(i); var key = (PropertyID)PropertyNameToIDMap.ResolveStringNamedProperty(file, 2, Mail2Pst.Core.Writing.ItemMark.PropertyName)!.Value;
            string text = n.PC.GetStringProperty(key), old = string.Join('\n', text.Split('\n').Where(l => !l.StartsWith("at=") && !l.StartsWith("at-due=")));
            n.PC.SetStringProperty(key, old);
            n.SaveChanges();
        }
    }

    [Theory]
    [InlineData(true, false)] [InlineData(false, true)] [InlineData(true, true)]
    public void ADoneDateInTheHourThatComesTwiceKeepsItsMoment(bool start, bool due)
    {
        for (int hour = 8; hour < 12; hour++) Assert.Equal(CalendarLoop.Taken(OneIsDone(hour, start, due)), CalendarLoop.Taken(CalendarLoop.Run(OneIsDone(hour, start, due)).Text));
    }

    private static void WithoutMark(PSTFile file, PSTFolder folder)
    {
        for (int i = 0; i < folder.MessageCount; i++)
        {
            MessageObject n = folder.GetMessage(i);
            n.PC.RemoveProperty((PropertyID)PropertyNameToIDMap.ResolveStringNamedProperty(file, 2, Mail2Pst.Core.Writing.ItemMark.PropertyName)!.Value);
            n.SaveChanges();
        }
    }

    /// <summary>Outlook leaves out the mark of the import when a task is copied by itself. The fields still say the time, on the clock of the computer that made the PST.</summary>
    [Theory]
    [InlineData("DTSTART:20270310T090000\nDUE:20270311T143000\n", "DTSTART:20270310T090000", "DUE:20270311T143000", false)]
    [InlineData("DUE:20270311T143015\n", "", "DUE:20270311T143015", false)]
    [InlineData("DTSTART:20270310T090000\nDUE:20270310T093000\nRRULE:FREQ=WEEKLY;COUNT=3\n", "DTSTART:20270310T090000", "DUE:20270310T093000", false)]
    [InlineData("DUE;VALUE=DATE:20270311\n", "", "DUE;VALUE=DATE:20270311", false)]
    [InlineData("DTSTART;TZID=Europe/Copenhagen:20270310T090000\nDUE;TZID=Europe/Copenhagen:20270311T143000\n", "DTSTART:20270310T090000", "DUE:20270311T143000", true)]
    public void ATaskCopiedAloneHasTheTimeOfItsFields(string times, string start, string due, bool said)
    {
        if (said && !ClockOfCopenhagen) return;
        var back = CalendarLoop.Run("BEGIN:VTODO\nUID:x\nSUMMARY:Call\n" + times + "END:VTODO\n", edit: WithoutMark);
        Ics task = Assert.Single(back.Events);
        Assert.Equal((start, due), (Line(task, "DTSTART"), Line(task, "DUE")));
        Assert.DoesNotContain("calendar-task-time-omitted", back.Codes);
        Assert.Equal(said, back.Codes.Contains("calendar-task-time-local"));
    }

    /// <summary>The user gave the copy another day. The field has the old one, so its time is not certain.</summary>
    [Fact]
    public void ATaskCopiedAloneAndMovedHasOnlyTheDay()
    {
        var back = CalendarLoop.Run("BEGIN:VTODO\nUID:x\nSUMMARY:Call\nDUE:20270311T143000\nEND:VTODO\n", edit: (file, folder) =>
        {
            WithoutMark(file, folder);
            MessageObject n = folder.GetMessage(0);
            foreach (int id in new[] { 0x8105 }) n.PC.SetDateTimeProperty(file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, PropertySetGuid.PSETID_Task)), new DateTime(2027, 3, 12, 0, 0, 0, DateTimeKind.Utc));
            n.PC.SetDateTimeProperty(file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x8517, PropertySetGuid.PSETID_Common)), new DateTime(2027, 3, 12, 0, 0, 0, DateTimeKind.Utc));
            n.SaveChanges();
        });
        Assert.Equal("DUE;VALUE=DATE:20270312", Line(Assert.Single(back.Events), "DUE"));
        Assert.Contains("calendar-task-time-omitted", back.Codes);
    }

    /// <summary>The mark of an older build does not have the moment. When the clock here fits two, only the day is certain.</summary>
    [Fact]
    public void WithoutTheMomentTheHourIsNotGuessed()
    {
        if (!ClockOfCopenhagen) return;
        for (int hour = 8; hour < 12; hour++)
        {
            var back = CalendarLoop.Run(OneIsDone(hour, true, true), edit: WithoutMoment);
            Ics done = Assert.Single(back.Events, e => e.First("STATUS") == "COMPLETED");
            bool twice = hour is 9 or 10;
            Assert.Equal(twice ? ("DTSTART;VALUE=DATE:20211031", "DUE;VALUE=DATE:20211031") : ($"DTSTART;TZID=Asia/Tokyo:20211031T{hour:00}2500", $"DUE;TZID=Asia/Tokyo:20211031T{hour:00}3000"), (Line(done, "DTSTART"), Line(done, "DUE")));
            Assert.Equal(twice ? [("calendar-task-time-unclear", 1)] : [], back.Numbers.Where(n => n.Item1 == "calendar-task-time-unclear"));
        }
    }

    /// <summary>The hour from two to three comes twice when summer ends, so the clock alone does not say which one Outlook means.</summary>
    [Fact]
    public void AReminderInTheHourThatComesTwiceSaysSo()
    {
        TimeZoneInfo here = TimeZoneInfo.Local;
        DateTime? twice = Enumerable.Range(0, 366 * 48).Select(i => new DateTime(2027, 1, 1).AddMinutes(30 * i)).Cast<DateTime?>().FirstOrDefault(t => here.IsAmbiguousTime(t!.Value));
        if (twice is not { } clock) return;     // the clock of this computer never changes
        DateTime day = clock.Date.AddDays(2);
        DateTime[] both = here.GetAmbiguousTimeOffsets(clock).Select(o => DateTime.SpecifyKind(clock - o, DateTimeKind.Utc)).Order().ToArray();
        var found = both.Select(at => Outlook((f, n) =>
        {
            n.PC.SetBooleanProperty(Id(f, 0x8503, C), true);
            foreach (int id in new[] { 0x8502, 0x8560 }) n.PC.SetDateTimeProperty(Id(f, id, C), at);
        }, $"DTSTART;VALUE=DATE:{day:yyyyMMdd}\nDUE;VALUE=DATE:{day.AddDays(4):yyyyMMdd}\nRRULE:FREQ=WEEKLY;COUNT=5\n")).ToList();
        // The later dates have the reminder at the time of the clock, whichever hour it was.
        Assert.All(found, b => Assert.Contains($"TRIGGER:-PT{(day - clock).TotalMinutes}M", b.Text));
        Assert.Equal([("calendar-reminder-twice", 1)], found[0].Numbers.Where(n => n.Item1.StartsWith("calendar-reminder")));
        Assert.DoesNotContain(found[1].Codes, c => c.StartsWith("calendar-reminder"));     // the second one is what the import takes
        Assert.Contains("shows twice", found[0].Issues.Single(i => i.Item2 == "calendar-reminder-twice").Item1);
    }

    /// <summary>The values of a task that Outlook 16 made itself. One that says more than that counts.</summary>
    [Theory]
    [InlineData("", false)]
    [InlineData("owner", true)]
    [InlineData("given", true)]
    [InlineData("moved", true)]
    [InlineData("moved within the day", true)]
    public void WhatOutlookWritesByItselfIsNotCounted(string change, bool said)
    {
        var back = Outlook((f, n) =>
        {
            DateTime saved = Utc(2026, 1, 2, 9);
            n.PC.SetDateTimeProperty((PropertyID)0x0039, saved); n.PC.SetDateTimeProperty((PropertyID)0x0E06, saved);
            n.PC.SetInt32Property(Id(f, 0x8129), change == "given" ? 1 : 0);
            n.PC.SetStringProperty(Id(f, 0x811F), change == "owner" ? "Ann" : "Unknown");
            n.PC.SetDateTimeProperty(Id(f, 0x85A0, C), change == "moved" ? saved.AddDays(3) : saved);
            n.PC.SetStringProperty(Id(f, 0x85A1, C), change == "moved within the day" ? "5555554" : "5555555");
        });
        Assert.Equal(said, back.Codes.Contains("calendar-value-kept"));
    }

    /// <summary>"No" is an answer in a field that somebody made, and comes back in its place.</summary>
    [Fact]
    public void NoInAFieldOfYourOwnIsKeptAndComesBack()
    {
        static MeetingValue No() => MeetingValue.Of(PropertySetGuid.PS_PUBLIC_STRINGS, 0, false) with { Name = "Unpaid" };
        var back = Outlook((f, n) => { No().Write(f, n.PC); n.PC.SetInt32Property(Id(f, 0x8111), 0); });
        Assert.Contains($"{PropertySetGuid.PS_PUBLIC_STRINGS:N}/=Unpaid/000B/AAAAAA==", back.Text.Replace("\r\n ", ""));
        Assert.Equal([("calendar-value-kept", 1)], back.Numbers);
        string task = "BEGIN:VTODO\n" + string.Join("\n", One(back).Lines) + "\nEND:VTODO\n";
        IReadOnlyList<MeetingValue> stored = [];
        CalendarLoop.Run(task, beforeTask: t => stored = t.Kept);
        Assert.Contains(stored, v => v.Says(No()));
        Assert.Contains(stored, v => v.Says(MeetingValue.Of(PropertySetGuid.PSETID_Task, 0x8111, 0)));       // no hours of work
    }

    [Fact]
    public void ATaskOfSomebodyElseSaysSo()
    {
        var back = Outlook((f, n) => { n.PC.SetInt32Property(Id(f, 0x8129), 2); n.PC.SetStringProperty(Id(f, 0x8121), "Ann"); n.PC.SetInt32Property(Id(f, 0x8111), 90); });
        Assert.Equal(4, Assert.Single(One(back).Lines, l => l.StartsWith("X-CONTINUMAIL-VALUE:")).Split('|').Length);     // the fourth says when the item was changed; Thunderbird keeps one line of a name
        Assert.Equal(3, back.Issues.Count(i => i.Code == "calendar-value-kept"));
        Assert.DoesNotContain("Ann", string.Concat(back.Issues));
    }
}
