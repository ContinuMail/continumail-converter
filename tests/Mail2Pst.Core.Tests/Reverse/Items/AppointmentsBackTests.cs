// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Linq;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse.Items;

/// <summary>Events of Thunderbird that went into a PST come back as they were.</summary>
public class AppointmentsBackTests
{
    private const string Head = "BEGIN:VEVENT\nUID:4c1f\nCREATED:20260101T080000Z\nLAST-MODIFIED:20260102T090000Z\n", Text = "SUMMARY:Planning\n", Oslo = "DTSTART;TZID=Europe/Oslo:20260310T090000\nDTEND;TZID=Europe/Oslo:20260310T100000\n", End = "END:VEVENT\n";
    private static string Event(string lines) => Head + Text + (lines.Contains("DTSTART") ? "" : Oslo) + lines + (lines.EndsWith('\n') ? "" : "\n") + End;

    public static TheoryData<string, string> Cases() => new()
    {
        { "plain", "" },
        { "utc", "DTSTART:20260310T090000Z\nDTEND:20260310T100000Z" },
        { "seconds", "DTSTART;TZID=Europe/Oslo:20260310T090017\nDTEND;TZID=Europe/Oslo:20260310T100042" },
        { "floating", "DTSTART:20260310T090000\nDTEND:20260310T100000" },
        { "end in another zone", "DTSTART;TZID=Europe/Oslo:20260310T090000\nDTEND;TZID=America/New_York:20260310T100000" },
        { "zone long ago", "DTSTART;TZID=America/New_York:19900410T090000\nDTEND;TZID=America/New_York:19900410T100000" },
        { "whole day", "DTSTART;VALUE=DATE:20260310\nDTEND;VALUE=DATE:20260311" },
        { "whole days over a change of the clock", "DTSTART;VALUE=DATE:20260327\nDTEND;VALUE=DATE:20260331" },
        { "tentative and free", "STATUS:TENTATIVE\nTRANSP:TRANSPARENT" },
        { "free", "TRANSP:TRANSPARENT" },
        { "opaque", "TRANSP:OPAQUE" },
        { "confirmed", "STATUS:CONFIRMED" },
        { "cancelled", "STATUS:CANCELLED" },
        { "priority 5", "PRIORITY:5" }, { "priority 3", "PRIORITY:3" }, { "priority 9", "PRIORITY:9" }, { "priority 1", "PRIORITY:1" }, { "priority 0", "PRIORITY:0" },
        { "public", "CLASS:PUBLIC" }, { "private", "CLASS:PRIVATE" }, { "confidential", "CLASS:CONFIDENTIAL" }, { "own class", "CLASS:X-SECRET" },
        { "text", "DESCRIPTION:One\\, two\\; three\\nfour \\\\ five\nLOCATION:Room 1\\, first floor" },
        { "html", "DESCRIPTION;ALTREP=\"data:text/html,%3Cp%3EBold%20%3Cb%3Etext%3C%2Fb%3E%20%C3%A6%3C%2Fp%3E\":Bold text \u00e6" },
        { "categories", "CATEGORIES:Work,Ice\\, cream" },
        { "guests without an organizer", "ATTENDEE;CN=Bo;PARTSTAT=ACCEPTED:mailto:bo@example.com" },
        { "sequence", "SEQUENCE:4" }, { "sequence 0", "SEQUENCE:0" },
        { "other values", "URL:https://example.com/a?b=1\\,2\nCOMMENT:A remark\\, with comma\nCONTACT:Kim\nGEO:59.91;10.75\nRESOURCES:Beamer,Car\nX-FOO-BAR:something\nX-UNDER_SCORE:7\nRELATED-TO;RELTYPE=PARENT:abc" },
        { "parameters", "LOCATION;ALTREP=\"https://example.com/room\":Room 1\nX-FOO;X-BAR=baz:1" },
        { "online", "X-GOOGLE-CONFERENCE:https://meet.example.com/abc" },
        { "alarm", "BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:Default Mozilla Description\nTRIGGER:-PT15M\nEND:VALARM" },
        { "alarm a day before", "BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER:-P1D\nEND:VALARM" },
        { "alarm at the end", "BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER;RELATED=END:-PT5M\nEND:VALARM" },
        { "alarm later", "BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER:PT5M\nEND:VALARM" },
        { "alarm at a time", "BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER;VALUE=DATE-TIME:20260309T120000Z\nEND:VALARM" },
        { "three alarms", "BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER:-PT15M\nEND:VALARM\nBEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER:-PT30M\nEND:VALARM\nBEGIN:VALARM\nACTION:EMAIL\nSUMMARY:s\nDESCRIPTION:x\nATTENDEE:mailto:a@example.com\nTRIGGER:-PT10M\nEND:VALARM" },
        { "alarm that is over", "X-MOZ-LASTACK:20260310T090000Z\nBEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER:-PT15M\nEND:VALARM" },
        { "alarm put off", "DTSTART;TZID=Europe/Oslo:20270310T090000\nDTEND;TZID=Europe/Oslo:20270310T100000\nX-MOZ-LASTACK:20270310T074500Z\nX-MOZ-SNOOZE-TIME:20270310T075500Z\nBEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER:-PT15M\nEND:VALARM" },
        { "meeting", "ORGANIZER;CN=Ann:mailto:ann@example.com\nATTENDEE;CN=Ann;PARTSTAT=ACCEPTED;ROLE=CHAIR:mailto:ann@example.com\nATTENDEE;CN=Bo;PARTSTAT=TENTATIVE;ROLE=OPT-PARTICIPANT;RSVP=TRUE:mailto:bo@example.com\nATTENDEE;CN=Room;CUTYPE=ROOM;PARTSTAT=ACCEPTED;ROLE=NON-PARTICIPANT:mailto:room@example.com\nX-MOZ-SEND-INVITATIONS:TRUE" },
        { "organizer alone", "ORGANIZER;CN=Ann:mailto:ann@example.com" },
        { "file", "ATTACH;ENCODING=BASE64;FILENAME=a.txt;FMTTYPE=text/plain;VALUE=BINARY:SGVsbG8=" },
        { "links", "ATTACH:https://example.com/a.pdf\nATTACH:http://example.com/b.pdf" },
        { "daily", "RRULE:FREQ=DAILY;COUNT=5" },
        { "weekly for ever", "RRULE:FREQ=WEEKLY;INTERVAL=2;BYDAY=TU,TH" },
        { "until", "RRULE:FREQ=WEEKLY;UNTIL=20260602T070000Z;BYDAY=TU" },
        { "without a date", "RRULE:FREQ=DAILY;COUNT=5\nEXDATE;TZID=Europe/Oslo:20260312T090000" },
        { "whole days of a year", "DTSTART;VALUE=DATE:20260310\nDTEND;VALUE=DATE:20260311\nRRULE:FREQ=YEARLY" },
        { "floating series", "DTSTART:20260310T090000\nDTEND:20260310T100000\nRRULE:FREQ=DAILY;COUNT=5\nEXDATE:20260312T090000" },
        { "series with seconds", "DTSTART;TZID=Europe/Oslo:20260310T090017\nDTEND;TZID=Europe/Oslo:20260310T100042\nRRULE:FREQ=DAILY;COUNT=5" },
        // Other systems do not know the rules of Windows. There it is one series, and its rule is made of the pattern.
        { "series in a zone that changed for good", $"DTSTART;TZID=Europe/Moscow:20130305T090000\nDTEND;TZID=Europe/Moscow:20130305T100000\nRRULE:FREQ=WEEKLY;{(OperatingSystem.IsWindows() ? "" : "BYDAY=TU;")}COUNT=150" },
        { "series of one date with a reminder before the clock changes", "DTSTART;TZID=Europe/Oslo:20271103T090000\nDTEND;TZID=Europe/Oslo:20271103T100000\nRRULE:FREQ=MONTHLY;COUNT=1\nBEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER:-P7D\nEND:VALARM" },
        { "the same, put off by that hour", "DTSTART;TZID=Europe/Oslo:20271103T090000\nDTEND;TZID=Europe/Oslo:20271103T100000\nX-MOZ-SNOOZE-TIME-1825232400000000:20271027T080000Z\nRRULE:FREQ=MONTHLY;COUNT=1\nBEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER:-P7D\nEND:VALARM" },
        { "no zone, ends when the clock skips", "DTSTART:20270327T223000\nDTEND:20270328T023000" },
        { "no zone, begins when the clock skips", "DTSTART:20270328T023000\nDTEND:20270328T043000" },
        { "no zone, a series that first ends when the clock skips", "DTSTART:20270327T163000\nDTEND:20270328T023000\nRRULE:FREQ=WEEKLY;COUNT=5" },
        { "no zone, a series that begins when the clock skips", "DTSTART:20270328T023000\nDTEND:20270328T043000\nRRULE:FREQ=WEEKLY;COUNT=5" },
        { "no zone, without the date that the clock skips", "DTSTART:20270326T023000\nDTEND:20270326T043000\nRRULE:FREQ=DAILY;COUNT=5\nEXDATE:20270328T023000" },
        { "no zone, a series over the night when the clock changes", "DTSTART:20270327T200700\nDTEND:20270328T060700\nRRULE:FREQ=WEEKLY;COUNT=5" },
        { "no zone, the same in autumn with a reminder before the end", "DTSTART:20271030T200700\nDTEND:20271031T060700\nRRULE:FREQ=WEEKLY;COUNT=5\nBEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER;RELATED=END:-PT11H\nEND:VALARM" },
        { "divided rule", "RRULE:FREQ=MONTHLY;BYMONTHDAY=10,20;COUNT=30" },
        { "more dates", "RRULE:FREQ=WEEKLY;COUNT=4;BYDAY=TU\nRDATE;TZID=Europe/Oslo:20260313T110000,20260320T120000" },
        { "series alarm", "X-MOZ-LASTACK:20261224T081500Z\nRRULE:FREQ=WEEKLY;BYDAY=TU\nBEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER:-PT15M\nEND:VALARM" },
        { "series alarm that nobody answered", "RRULE:FREQ=WEEKLY;BYDAY=TU\nBEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER:-PT15M\nEND:VALARM" },
        { "series alarm at a time", "DTSTART;TZID=Europe/Oslo:20270310T090000\nDTEND;TZID=Europe/Oslo:20270310T100000\nRRULE:FREQ=WEEKLY;COUNT=5;BYDAY=WE\nBEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER;VALUE=DATE-TIME:20270316T120000Z\nEND:VALARM" },
        { "series put off", "DTSTART;TZID=Europe/Oslo:20270310T090000\nDTEND;TZID=Europe/Oslo:20270310T100000\nX-MOZ-LASTACK:20270310T074500Z\nX-MOZ-SNOOZE-TIME-1804665600000000:20270310T075500Z\nRRULE:FREQ=WEEKLY;COUNT=5;BYDAY=WE\nBEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER:-PT15M\nEND:VALARM" },
    };

    // The class and the categories of a date have no place in a series of Outlook, so each becomes an appointment of its own.
    private static string EachChanged(string master, string first, string second, string own) => string.Join("\n", master, first + own, second + own) + "\n";
    private const string Up = "BEGIN:VEVENT\nUID:each\nCREATED:20260101T080000Z\nLAST-MODIFIED:20260102T090000Z\nSUMMARY:Unseen\nTRANSP:OPAQUE\n";
    public static TheoryData<string, string> AllChanged => new()
    {
        { "times", EachChanged(Up + "DTSTART;TZID=Europe/Oslo:20270310T090000\nDTEND;TZID=Europe/Oslo:20270310T100000\nRDATE;TZID=Europe/Oslo:20270317T090000\nEND:VEVENT",
            Up + "RECURRENCE-ID;TZID=Europe/Oslo:20270310T090000\nDTSTART;TZID=Europe/Oslo:20270310T110000\nDTEND;TZID=Europe/Oslo:20270310T120000\n", Up + "RECURRENCE-ID;TZID=Europe/Oslo:20270317T090000\nDTSTART;TZID=Europe/Oslo:20270317T090000\nDTEND;TZID=Europe/Oslo:20270317T100000\n", "CLASS:PRIVATE\nEND:VEVENT") },
        { "another zone and the end in a third one", EachChanged(Up + "DTSTART;TZID=Asia/Tokyo:20270310T010000\nDTEND;TZID=America/New_York:20270309T130000\nRDATE;TZID=Asia/Tokyo:20270317T010000\nEND:VEVENT",
            Up + "RECURRENCE-ID;TZID=Asia/Tokyo:20270310T010000\nDTSTART;TZID=Asia/Tokyo:20270310T010000\nDTEND;TZID=Asia/Tokyo:20270310T030000\n", Up + "RECURRENCE-ID;TZID=Asia/Tokyo:20270317T010000\nDTSTART;TZID=Asia/Tokyo:20270317T010000\nDTEND;TZID=Asia/Tokyo:20270317T030000\n", "CLASS:PRIVATE\nEND:VEVENT") },
        { "whole days that got a time", EachChanged(Up + "DTSTART;VALUE=DATE:20270310\nDTEND;VALUE=DATE:20270312\nRDATE;VALUE=DATE:20270317\nEND:VEVENT",
            Up + "RECURRENCE-ID;VALUE=DATE:20270310\nDTSTART;TZID=Europe/Oslo:20270310T110000\nDTEND;TZID=Europe/Oslo:20270310T120000\n", Up + "RECURRENCE-ID;VALUE=DATE:20270317\nDTSTART;VALUE=DATE:20270317\nDTEND;VALUE=DATE:20270319\n", "CLASS:PRIVATE\nEND:VEVENT") },
        { "without a zone", EachChanged(Up + "DTSTART:20270310T090000\nDTEND:20270310T100000\nRDATE:20270317T090000\nEND:VEVENT",
            Up + "RECURRENCE-ID:20270310T090000\nDTSTART:20270310T110000\nDTEND:20270310T120000\n", Up + "RECURRENCE-ID:20270317T090000\nDTSTART:20270317T090000\nDTEND:20270317T100000\n", "CLASS:PRIVATE\nEND:VEVENT") },
    };

    [Theory, MemberData(nameof(AllChanged))]
    public void ASeriesWithAllDatesChangedComesBack(string name, string source)
    {
        int items = 0;
        CalendarLoop.Result back = CalendarLoop.Run(source, edit: (_, folder) => items = folder.MessageCount);
        Assert.Equal((2, 3), (items, back.Events.Count));       // no item is the series
        for (int i = 0; i < 3; i++) Same(Ics.Read(source).Parts[i].Canon(), Without(back.Events[i].Canon(), source), back);
        Assert.True(back.Issues.Count == 0, name + string.Join("\n", back.Issues));
        // With a rule Outlook has a series of which every date is left out.
        string rule = System.Text.RegularExpressions.Regex.Replace(source, "RDATE.*", "RRULE:FREQ=WEEKLY;COUNT=2");
        back = CalendarLoop.Run(rule, edit: (_, folder) => items = folder.MessageCount);
        Assert.Equal((3, 3), (items, back.Events.Count));
        for (int i = 0; i < 3; i++) Same(Ics.Read(rule).Parts[i].Canon(), Without(back.Events[i].Canon(), rule), back);
        // One of the two was deleted in Outlook.
        for (int left = 0; left < 2; left++) Assert.Equal(["calendar-event-apart"], CalendarLoop.Run(source, rows: new HashSet<int> { left }).Codes);
    }

    /// <summary>A rule that needs two series in Outlook, and one of them was deleted. The other one begins with its own first date.</summary>
    [Theory]
    [InlineData(0, "20270310T090000")]
    [InlineData(1, "20270320T090000")]
    public void TheRestOfADividedSeriesHasItsOwnDates(int left, string start)
    {
        string source = Up + "DTSTART;TZID=Europe/Oslo:20270310T090000\nDTEND;TZID=Europe/Oslo:20270310T100000\nRRULE:FREQ=MONTHLY;BYMONTHDAY=10,20;COUNT=30\nEND:VEVENT\n";
        CalendarLoop.Result back = CalendarLoop.Run(source, rows: new HashSet<int> { left });
        Assert.Equal((";TZID=Europe/Oslo:" + start, "calendar-event-apart"), (Assert.Single(back.Events).Lines.Find(l => l.StartsWith("DTSTART", StringComparison.Ordinal))![7..], Assert.Single(back.Codes)));
        Assert.Contains("COUNT=15", back.Events[0].First("RRULE"));
    }

    [Theory, MemberData(nameof(Cases))]
    public void AnEventComesBackAsItWas(string name, string lines)
    {
        string source = Event(lines);
        CalendarLoop.Result back = CalendarLoop.Run(source);
        Assert.True(back.Events.Count == 1, name + "\n" + string.Join("\n", back.Issues) + back.Text);
        Same(Ics.Read(source).Parts[0].Canon(), Without(back.Events[0].Canon(), source), back);
        Assert.DoesNotContain(back.Issues, i => i.Code is not ("calendar-attachment-inside"));
    }

    // With the lines that differ, which is what one wants to see.
    private static void Same(string wanted, string got, CalendarLoop.Result back)
    {
        string[] a = wanted.Split('\n'), b = got.Split('\n');
        Assert.True(wanted == got, "missing:\n" + string.Join("\n", a.Except(b)) + "\nadded:\n" + string.Join("\n", b.Except(a)) + "\n" + string.Join("\n", back.Issues));
    }

    // Without TRANSP an event takes up its time, so the line says the same.
    private static string Without(string canon, string source) => source.Contains("TRANSP") ? canon : canon.Replace("\nTRANSP:OPAQUE", "");

    private const string Series = "DTSTART;TZID=Europe/Oslo:20260310T090000\nDTEND;TZID=Europe/Oslo:20260310T100000\n";
    private static string Date(string id, string lines) => Head + "RECURRENCE-ID;TZID=Europe/Oslo:" + id + "\n" + lines + "\n" + End;

    [Theory]
    [InlineData("20270328T100000", "20270328T120000")]
    [InlineData("20270328T023000", "20270328T053000")]
    [InlineData("20270327T223000", "20270328T023000")]
    public void AChangedDateThatTheClockSkips(string start, string end)
    {
        string source = Event("DTSTART:20270326T023000\nDTEND:20270326T043000\nRRULE:FREQ=DAILY;COUNT=5\n") + Head + "RECURRENCE-ID:20270328T023000\nSUMMARY:Planning\nDTSTART:" + start + "\nDTEND:" + end + "\n" + End;
        var back = CalendarLoop.Run(source);
        string text = back.Text;
        // The import gives Outlook another time for this date than the series has, and that is no pattern of Outlook.
        if (back.Codes.Contains("calendar-series-unreadable")) { Assert.Contains("\nDTSTART:20270326T023000\r", text); Assert.DoesNotContain("\nRRULE", text); return; }
        foreach (string line in new[] { "RECURRENCE-ID:20270328T023000", "DTSTART:" + start, "DTEND:" + end }) Assert.Contains("\n" + line + "\r", text);
    }

    public static TheoryData<string, string> SeriesCases() => new()
    {
        { "moved", Date("20260312T090000", "SUMMARY:Planning\nDTSTART;TZID=Europe/Oslo:20260312T130000\nDTEND;TZID=Europe/Oslo:20260312T143000") },
        { "other text", Date("20260312T090000", "SUMMARY:Other\nLOCATION:Room 2\nDESCRIPTION:New text\n" + Series.Replace("0310T", "0312T")) },
        { "separate, with another class", Date("20260312T090000", "SUMMARY:Planning\nCLASS:PRIVATE\n" + Series.Replace("0310T", "0312T")) },
        { "separate, with other categories", Date("20260313T090000", "SUMMARY:Planning\nCATEGORIES:Work\n" + Series.Replace("0310T", "0313T")) },
        { "with seconds", Date("20260312T090000", "SUMMARY:Planning\nDTSTART;TZID=Europe/Oslo:20260312T090030\nDTEND;TZID=Europe/Oslo:20260312T100000") },
        { "cancelled", Date("20260312T090000", "SUMMARY:Planning\nSTATUS:CANCELLED\n" + Series.Replace("0310T", "0312T")) },
        { "with people", Date("20260312T090000", "SUMMARY:Planning\nORGANIZER;CN=Ann:mailto:ann@example.com\nATTENDEE;CN=Bo;PARTSTAT=ACCEPTED;ROLE=REQ-PARTICIPANT:mailto:bo@example.com\n" + Series.Replace("0310T", "0312T")) },
        { "with a file", Date("20260312T090000", "SUMMARY:Planning\nATTACH;ENCODING=BASE64;FILENAME=a.txt;FMTTYPE=text/plain;VALUE=BINARY:SGVsbG8=\n" + Series.Replace("0310T", "0312T")) },
        { "that ends before it starts", Date("20260312T090000", "SUMMARY:Planning\nDTSTART;TZID=Europe/Oslo:20260312T090000\nDTEND;TZID=Europe/Oslo:20260312T083000") },
        { "with an own value", Date("20260312T090000", "SUMMARY:Planning\nX-FOO:only here\n" + Series.Replace("0310T", "0312T")) },
    };

    [Theory, MemberData(nameof(SeriesCases))]
    public void AChangedDateComesBackAsItWas(string name, string date)
    {
        string source = Event(Series + "RRULE:FREQ=DAILY;COUNT=10\n") + date;
        CalendarLoop.Result back = CalendarLoop.Run(source);
        Assert.True(back.Events.Count == 2, name + "\n" + string.Join("\n", back.Issues) + back.Text);
        for (int i = 0; i < 2; i++) Same(Ics.Read(source).Parts[i].Canon(), Without(back.Events[i].Canon(), source), back);
        Assert.DoesNotContain(back.Issues, i => i.Code is not ("calendar-attachment-inside"));
    }

    private const string Alarm = "BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER:-PT1H\nEND:VALARM\n", People = "ORGANIZER;CN=Ann:mailto:ann@example.com\nATTENDEE;CN=Bo;PARTSTAT=ACCEPTED:mailto:bo@example.com\n", Own = "SUMMARY:Planning\nDTSTART;TZID=Europe/Oslo:20270312T090000\nDTEND;TZID=Europe/Oslo:20270312T100000\n";

    public static TheoryData<string, string, string> BothCases() => new()
    {
        { "another answer", People, "ORGANIZER;CN=Ann:mailto:ann@example.com\nATTENDEE;CN=Bo;PARTSTAT=DECLINED:mailto:bo@example.com\n" },
        { "somebody else", People, "ORGANIZER;CN=Ann:mailto:ann@example.com\nATTENDEE;CN=Kim;PARTSTAT=TENTATIVE;X-NOTE=late:mailto:kim@example.com\n" },
        { "nobody", People, "ORGANIZER;CN=Ann:mailto:ann@example.com\n" },
        { "the same people", People, People + "LOCATION:Room 2\n" },
        { "the same people in other words", People, People.Replace("CN=Bo;", "CN=Bo;ROLE=REQ-PARTICIPANT;") + "LOCATION:Room 2\n" },
        { "marks of the invitation", People + "X-MOZ-RECEIVED-SEQUENCE:1\n", People + "X-MOZ-RECEIVED-SEQUENCE:2\nX-MOZ-RECEIVED-DTSTAMP:20270102T080910Z\nLOCATION:Room 2\n" },
        { "another reminder", Alarm, "LOCATION:Room 2\n" + Alarm.Replace("-PT1H", "-PT2H").Replace(":x", ":Soon") },
        { "the same reminder in other words", Alarm, "LOCATION:Room 2\n" + Alarm.Replace("-PT1H", "-PT60M") },
        { "a second reminder", Alarm, "LOCATION:Room 2\n" + Alarm + Alarm.Replace("-PT1H", "-P1D") },
        { "one of two reminders differs", Alarm + Alarm.Replace("-PT1H", "-P1D"), "LOCATION:Room 2\n" + Alarm.Replace("-PT1H", "-PT2H") + Alarm.Replace("-PT1H", "-P1D") },
        { "one of three reminders differs", Alarm + Alarm.Replace("-PT1H", "-P1D") + Alarm.Replace("-PT1H", "-P2D"), "LOCATION:Room 2\n" + Alarm + Alarm.Replace("-PT1H", "-P1D") + Alarm.Replace("-PT1H", "-P3D") },
        { "a reminder that was answered", Alarm, "LOCATION:Room 2\nX-MOZ-LASTACK:20270312T070000Z\n" + Alarm },
        { "a reminder that was put off", Alarm, "LOCATION:Room 2\nX-MOZ-LASTACK:20270312T070000Z\nX-MOZ-SNOOZE-TIME:20270312T073000Z\n" + Alarm },
        { "a date that was cancelled", "", "STATUS:CANCELLED\n" + Alarm },
        { "a date that takes place", "STATUS:CANCELLED\n" + Alarm, "STATUS:CONFIRMED\n" + Alarm },
        { "a date with another name that takes place", "STATUS:CANCELLED\n", "SUMMARY:Other\nSTATUS:CONFIRMED\n" },
        { "a cancelled date of a cancelled series", "STATUS:CANCELLED\n", "STATUS:CANCELLED\nLOCATION:Room 2\n" },
        { "two links", "COMMENT:one\nX-FOO:1\n", "COMMENT:one\nX-FOO:2\n" },
    };

    [Theory, MemberData(nameof(BothCases))]
    public void AChangedDateHasItsOwnLines(string name, string series, string date)
    {
        string source = Event(Series.Replace("2026", "2027") + "RRULE:FREQ=DAILY;COUNT=10\n" + series) + Date("20270312T090000", (date.StartsWith("SUMMARY") ? Own.Replace("SUMMARY:Planning\n", "") : Own) + date.TrimEnd('\n'));
        CalendarLoop.Result back = CalendarLoop.Run(source);
        Assert.True(back.Events.Count == 2, name + "\n" + string.Join("\n", back.Issues) + back.Text);
        for (int i = 0; i < 2; i++) Same(Ics.Read(source).Parts[i].Canon(), Without(back.Events[i].Canon(), source), back);
    }

    [Fact]
    public void ATimeInASeriesOfWholeDaysKeepsTheNameOfItsZone()
    {
        string source = Event("DTSTART;VALUE=DATE:20270310\nDTEND;VALUE=DATE:20270311\nRRULE:FREQ=DAILY;COUNT=10\n") + Head + "RECURRENCE-ID;VALUE=DATE:20270312\nSUMMARY:Planning\nDTSTART;TZID=Europe/Copenhagen:20270312T090000\nDTEND;TZID=Europe/Copenhagen:20270312T100000\n" + End;
        CalendarLoop.Result back = CalendarLoop.Run(source);
        for (int i = 0; i < 2; i++) Same(Ics.Read(source).Parts[i].Canon(), Without(back.Events[i].Canon(), source), back);
    }

    /// <summary>
    /// Thunderbird can store a date as changed that looks like all the others. The import gives the first date after the change of the clock its own
    /// minutes, but not this one. The check of the file took that for a fault, and nothing was exported.
    /// </summary>
    [Theory]
    [InlineData("MONTHLY", "20250801", "20251101", "-P7D", true)]
    [InlineData("MONTHLY", "20250801", "20251101", "-P7D", false)]
    [InlineData("WEEKLY", "20250919", "20251031", "-P7D", true)]
    [InlineData("DAILY;COUNT=8", "20270325", "20270328", "-P1D", true)]
    [InlineData("DAILY;COUNT=8", "20270325", "20270328", "-P1D", false)]
    public void ADateStoredAsChangedAfterTheClockChangedIsRight(string rule, string first, string day, string trigger, bool reminds)
    {
        string alarm = $"BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:Planning\nTRIGGER:{trigger}\nEND:VALARM\n";
        string source = $"BEGIN:VEVENT\nUID:x\nSUMMARY:Planning\nDTSTART;TZID=Europe/Paris:{first}T091500\nDTEND;TZID=Europe/Paris:{first}T101500\nRRULE:FREQ={rule}\n{alarm}END:VEVENT\n"
            + $"BEGIN:VEVENT\nUID:x\nSUMMARY:Planning\nRECURRENCE-ID;TZID=Europe/Paris:{day}T091500\nDTSTART;TZID=Europe/Paris:{day}T091500\nDTEND;TZID=Europe/Paris:{day}T101500\n{(reminds ? alarm : "")}END:VEVENT\n";
        CalendarLoop.Result back = CalendarLoop.Run(source);     // checks the file too
        Ics series = Assert.Single(back.Events, e => e.First("RECURRENCE-ID") is null);
        Assert.Equal(["TRIGGER:" + trigger], series.Parts.SelectMany(a => a.Lines).Where(l => l.StartsWith("TRIGGER")));
        Assert.Equal(!reminds, back.Events.Exists(e => e.First("RECURRENCE-ID") is not null && e.Parts.Count == 0));
    }
}
