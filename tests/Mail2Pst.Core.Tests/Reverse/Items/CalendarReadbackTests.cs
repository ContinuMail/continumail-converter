// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Reverse.Items;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse.Items;

/// <summary>A fault is put into a finished calendar file, and the check of the file has to find it.</summary>
public class CalendarReadbackTests
{
    private const string Times = "DTSTART;TZID=Europe/Paris:20270310T090000\nDTEND;TZID=Europe/Paris:20270310T100000\n";
    private const string Events =
        "BEGIN:VEVENT\nUID:one\nCREATED:20260101T080000Z\nLAST-MODIFIED:20260102T080000Z\nSUMMARY:Planning\nLOCATION:Room 1\nDESCRIPTION:Bring the plan\nCATEGORIES:Work,Red\n" + Times +
        "ORGANIZER;CN=Ann:mailto:ann@example.com\nATTENDEE;CN=Bo;PARTSTAT=ACCEPTED;ROLE=REQ-PARTICIPANT:mailto:bo@example.com\nATTENDEE;CN=Cy;PARTSTAT=DECLINED;ROLE=OPT-PARTICIPANT:mailto:cy@example.com\n" +
        "ATTACH;ENCODING=BASE64;VALUE=BINARY;X-FILENAME=a.txt:QUJDREVG\nBEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER:-PT15M\nEND:VALARM\nEND:VEVENT\n" +
        "BEGIN:VEVENT\nUID:two\nSUMMARY:Weekly\n" + Times + "RRULE:FREQ=WEEKLY;COUNT=6\nEXDATE;TZID=Europe/Paris:20270324T090000\nEND:VEVENT\n" +
        "BEGIN:VEVENT\nUID:two\nRECURRENCE-ID;TZID=Europe/Paris:20270331T090000\nSUMMARY:Moved\nDTSTART;TZID=Europe/Paris:20270401T110000\nDTEND;TZID=Europe/Paris:20270401T120000\nEND:VEVENT\n" +
        "BEGIN:VEVENT\nUID:three\nSUMMARY:Holiday\nDTSTART;VALUE=DATE:20270405\nDTEND;VALUE=DATE:20270407\nTRANSP:TRANSPARENT\nEND:VEVENT\n";
    private const string Tasks =
        "BEGIN:VTODO\nUID:t1\nCREATED:20260101T080000Z\nSUMMARY:Pay\nDTSTART;VALUE=DATE:20270310\nDUE;VALUE=DATE:20270312\nSTATUS:IN-PROCESS\nPERCENT-COMPLETE:25\nPRIORITY:1\nDESCRIPTION:The bill\nEND:VTODO\n" +
        "BEGIN:VTODO\nUID:t2\nSUMMARY:Water\nDTSTART;VALUE=DATE:20270310\nDUE;VALUE=DATE:20270310\nRRULE:FREQ=WEEKLY;COUNT=4\nEND:VTODO\n" +
        "BEGIN:VTODO\nUID:t3\nSUMMARY:Done\nDUE;VALUE=DATE:20270312\nSTATUS:COMPLETED\nCOMPLETED:20270311T120000Z\nPERCENT-COMPLETE:100\nEND:VTODO\n";

    /// <param name="fault">Null for a file that nothing happened to.</param>
    /// <param name="only">The rows that are exported.</param>
    private static bool Holds(string source, Func<string, string>? fault, IReadOnlySet<int>? rows = null, Action<string>? file = null, Action<PSTFile, PSTFolder>? edit = null, bool own = false, Action<AppointmentRecord>? before = null, IReadOnlySet<int>? only = null)
    {
        bool holds = false;
        CalendarLoop.Run(source, own ? a => a.Mark = null : before, edit, beforeTask: own ? t => t.Mark = null : null, inspect: pst =>
        {
            string path = Path.ChangeExtension(pst, ".check.ics");
            var open = new PSTFile(pst, FileAccess.Read);
            try
            {
                PSTFolder folder = open.TopOfPersonalFolders.FindChildFolder("Calendars").FindChildFolder("Home");
                CalendarExport count = CalendarItems.Export(open, folder, path, (_, _, _, _) => { }, new(() => DirectoryAddresses.Of(pst, default)), null, new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc), rows: only);
                if (fault is not null)
                {
                    string text = File.ReadAllText(path), changed = fault(text);
                    Assert.NotEqual(text, changed);
                    File.WriteAllText(path, changed, new UTF8Encoding(false));
                }
                file?.Invoke(path);
                holds = CalendarReadback.Holds(open, folder, rows, path, count.Said, default);
            }
            finally { open.CloseFile(); }
        });
        return holds;
    }

    private static string Without(string text, string kind, string words) => Regex.Replace(text, $@"BEGIN:{kind}\r\n((?!END:{kind}).)*?{words}.*?END:{kind}\r\n", "", RegexOptions.Singleline);

    public static TheoryData<string, string, string, string> Faults() => new()
    {
        { "an hour later", Events, "DTSTART;TZID=([^:]*):20270310T09", "DTSTART;TZID=$1:20270310T08" },
        { "an end", Events, "DTEND;TZID=([^:]*):20270310T10", "DTEND;TZID=$1:20270310T11" },
        { "another zone", Events, "DTSTART;TZID=Europe/Paris:20270310T090000\r\nDTEND;TZID=Europe/Paris", "DTSTART;TZID=Asia/Tokyo:20270310T090000\r\nDTEND;TZID=Asia/Tokyo" },
        { "one letter of a title", Events, "SUMMARY:Planning", "SUMMARY:Planming" },
        { "one letter of a place", Events, "Room 1", "Room 2" },
        { "one letter of a text", Events, "Bring the plan", "Bring the plans" },
        { "a category", Events, "CATEGORIES:Work\\,Red|CATEGORIES:Work,Red", "CATEGORIES:Work" },
        { "a guest", Events, "ATTENDEE[^\n]*(\n [^\n]*)*cy@example.com\r\n", "" },
        { "an answer", Events, "PARTSTAT=DECLINED", "PARTSTAT=ACCEPTED" },
        { "an address", Events, "bo@example.com", "bo@example.org" },
        { "the organizer", Events, "ORGANIZER;CN=Ann:mailto:ann@", "ORGANIZER;CN=Ann:mailto:kim@" },
        { "a file", Events, "QUJDREVG", "QUJDREVH" },
        { "a reminder", Events, "TRIGGER[^\r]*", "TRIGGER:-PT16M" },
        { "no reminder", Events, "BEGIN:VALARM.*?END:VALARM\r\n", "" },
        { "a date that was left out", Events, "EXDATE[^\n]*\n", "" },
        { "one more date left out", Events, "(EXDATE;TZID=[^:]*:)20270324T090000", "${1}20270324T090000,20270407T090000" },
        { "one date less", Events, "COUNT=6", "COUNT=5" },
        { "a moved date", Events, "20270401T11", "20270401T12" },
        { "the title of a date", Events, "SUMMARY:Moved", "SUMMARY:moved" },
        { "a day", Events, "DTEND;VALUE=DATE:20270407", "DTEND;VALUE=DATE:20270408" },
        { "a time in place of days", Events, "DTSTART;VALUE=DATE:20270405\r\nDTEND;VALUE=DATE:20270407", "DTSTART:20270405T000000\r\nDTEND:20270407T000000" },
        { "free is busy", Events, "TRANSP:TRANSPARENT", "TRANSP:OPAQUE" },
        { "no UID", Events, "UID:three\r\n", "" },
        { "when it was made", Tasks, "CREATED:20", "CREATED:19" },
        { "when it was changed", Events, "LAST-MODIFIED:20", "LAST-MODIFIED:19" },
        { "when it was made, which nobody knows", Events, "UID:three\r\n", "UID:three\r\nCREATED:20260101T080000Z\r\n" },
        { "a letter of the formatted text", Events, "DESCRIPTION:Bring", "DESCRIPTION;ALTREP=\"data:text/html,Bring%20the%20plam\":Bring" },
        { "a UID twice", Events, "UID:three", "UID:one" },
        { "a due day", Tasks, "DUE;VALUE=DATE:20270312", "DUE;VALUE=DATE:20270313" },
        { "a task without its start day", Tasks, "DTSTART;VALUE=DATE:20270310\r\nDUE;VALUE=DATE:20270310\r\nRRULE", "DUE;VALUE=DATE:20270310\r\nRRULE" },
        { "a percent", Tasks, "PERCENT-COMPLETE:25", "PERCENT-COMPLETE:26" },
        { "a task less often", Tasks, "COUNT=4", "COUNT=3" },
        { "a task that is done", Tasks, "COMPLETED:20270311", "COMPLETED:20270310" },
        { "a priority", Tasks, "PRIORITY:1", "PRIORITY:9" },
    };

    [Theory, MemberData(nameof(Faults))]
    public void AFaultIsFound(string name, string source, string of, string to) =>
        Assert.False(Holds(source, text => new Regex(of, RegexOptions.Singleline).Replace(text, to, 1)), name);

    /// <summary>Another program can have written a category that Outlook would divide. The file has its name, and an import gives it another character.</summary>
    [Theory]
    [InlineData(Events)]
    [InlineData(Tasks)]
    public void ACategoryWithACommaHolds(string source)
    {
        void Name(PSTFile file, PSTFolder folder)
        {
            for (int i = 0; i < folder.MessageCount; i++)
            {
                MessageObject item = folder.GetMessage(i);
                item.PC.SetMultiStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, "Keywords"), ["A, B", "Kunde; ny", "Red"]);
                item.SaveChanges();
            }
        }
        Assert.True(Holds(source, null, edit: Name));
        Assert.False(Holds(source, t => t.Replace("A\\, B", "A\\, C"), edit: Name));
    }

    [Theory]
    [InlineData(Events)]
    [InlineData(Tasks)]
    public void AFileWithoutAFaultHolds(string source)
    {
        Assert.True(Holds(source, null));
        Assert.True(Holds(source, null, own: true));
    }

    private static string Done(int day) => $"BEGIN:VTODO\nUID:all\nRECURRENCE-ID;VALUE=DATE:202703{day}\nSUMMARY:Done {day}\nDTSTART;VALUE=DATE:202703{day}\nDUE;VALUE=DATE:202703{day}\nSTATUS:COMPLETED\nCOMPLETED:202703{day}T120000Z\nPERCENT-COMPLETE:100\nEND:VTODO\n";
    private static string Series(int count) => $"BEGIN:VTODO\nUID:all\nSUMMARY:Unseen\nDTSTART;VALUE=DATE:20270310\nDUE;VALUE=DATE:20270310\nRRULE:FREQ=WEEKLY;COUNT={count}\nEND:VTODO\n";

    /// <summary>Every date of the task was done by itself, or the finished ones were deleted in Outlook.</summary>
    [Fact]
    public void AFaultInARepeatedTaskWithDatesThatAreDoneIsFound()
    {
        string all = Series(3) + Done(10) + Done(17) + Done(24), open = Series(10) + Done(10) + Done(17);
        IReadOnlySet<int> first = new HashSet<int> { 0 };
        foreach (var (of, to) in new[] { ("COUNT=3", "COUNT=4"), ("RRULE[^\n]*\n", ""), ("SUMMARY:Unseen", "SUMMARY:Seen"), ("SUMMARY:Done 17", "SUMMARY:Done 18"), ("COMPLETED:20270317", "COMPLETED:20270318"), ("DUE;VALUE=DATE:20270324", "DUE;VALUE=DATE:20270325") })
            Assert.False(Holds(all, t => new Regex(of, RegexOptions.Singleline).Replace(t, to, 1)), of);
        Assert.False(Holds(all, t => Without(t, "VTODO", "Done 17")));
        Assert.False(Holds(all, t => Regex.Replace(t, "\r\n(STATUS|PERCENT-COMPLETE|COMPLETED):[^\r]*", "")));      // nothing is done
        Assert.True(Holds(all, null));
        Assert.True(Holds(open, null, first, only: first));
        // The start of the whole series, which is what the export wrote before.
        Assert.False(Holds(open, t => t.Replace("DATE:20270324", "DATE:20270310"), first, only: first));
        Assert.False(Holds(open, t => t.Replace("COUNT=8", "COUNT=10"), first, only: first));
    }

    /// <summary>Outlook can list the organizer among the guests too, and so can Thunderbird. Both roles count.</summary>
    [Theory]
    [InlineData(true, "")]
    [InlineData(false, "")]
    [InlineData(true, "RRULE:FREQ=DAILY;COUNT=3\n")]
    public void AnOrganizerWhoIsAGuestTooIsCompared(bool outlook, string rule)
    {
        string source = "BEGIN:VEVENT\nUID:both\nSUMMARY:Both\nDTSTART;VALUE=DATE:20270405\nDTEND;VALUE=DATE:20270406\n" + rule + "ORGANIZER;CN=Ann:mailto:ann@example.com\n"
            + $"ATTENDEE;CN=Ann;ROLE=REQ-PARTICIPANT;PARTSTAT=NEEDS-ACTION;RSVP=TRUE:mailto:{(outlook ? "bo" : "ann")}@example.com\nATTENDEE;CN=Cy;PARTSTAT=ACCEPTED;ROLE=REQ-PARTICIPANT:mailto:cy@example.com\n"
            + "ATTENDEE;CN=Room;CUTYPE=RESOURCE;ROLE=NON-PARTICIPANT;PARTSTAT=ACCEPTED:mailto:room@example.com\nEND:VEVENT\n";
        void Twice(PSTFile file, PSTFolder folder)
        {
            MessageObject n = folder.GetMessage(0);
            TableContext rows = n.RecipientsTable;
            int bo = Enumerable.Range(0, rows.RowCount).First(i => rows.GetStringProperty(i, PropertyID.PidTagEmailAddress) == "bo@example.com");
            rows.SetStringProperty(bo, PropertyID.PidTagEmailAddress, "ann@example.com");
            if (rows.ContainsPropertyColumn((PropertyID)0x39FE, PropertyTypeName.PtypString)) rows.SetStringProperty(bo, (PropertyID)0x39FE, "ann@example.com");
            rows.SaveChanges(n.SubnodeBTree, new NodeID((uint)InternalNodeName.NID_RECIPIENT_TABLE));
            n.SaveChanges();
        }
        bool Right(string line, string of, string to) => Holds(source, t =>
        {
            t = t.Replace("\r\n ", "");
            string changed = Regex.Replace(t, $"(?m)^{line}[^\r]*ann@example.com\r\n", m => m.Value.Replace(of, to));
            Assert.NotEqual(t, changed);
            return changed;
        }, edit: outlook ? Twice : null, own: outlook);
        Assert.True(Holds(source, null, edit: outlook ? Twice : null, own: outlook));
        Assert.False(Right("ATTENDEE", "ATTENDEE", "X-NOBODY"));
        Assert.False(Right("ATTENDEE", "NEEDS-ACTION", "DECLINED"));
        Assert.False(Right("ATTENDEE", "REQ-", "OPT-"));
        Assert.False(Right("ATTENDEE", "Ann", "Anna"));
        Assert.False(Right("ATTENDEE", "ann@", "kim@"));
        Assert.False(Right("ORGANIZER", "ann@", "kim@"));
        Assert.False(Right("ORGANIZER", "ORGANIZER", "X-NOBODY"));
    }

    /// <summary>Outlook shows only the day of a task. The file has the time, and the check must see another one.</summary>
    [Theory]
    [InlineData("20211031T100000")]     // in Copenhagen the second of two hours
    [InlineData("20211020T100000")]
    public void AnotherTimeOfATaskIsFound(string done)
    {
        ItemZone.Here = ItemZone.OfRow("Asia/Tokyo")!;     // where no line needs another form
        string source = "BEGIN:VTODO\nUID:h\nSUMMARY:Hour\nDTSTART;TZID=Asia/Tokyo:20211001T100000\nDUE;TZID=Asia/Tokyo:20211001T110000\nRRULE:FREQ=DAILY;COUNT=60\nEND:VTODO\nBEGIN:VTODO\nUID:h\n"
            + $"RECURRENCE-ID;TZID=Asia/Tokyo:{done}\nSUMMARY:Hour\nDTSTART;TZID=Asia/Tokyo:{done}\nDUE;TZID=Asia/Tokyo:{done.Replace("T10", "T11")}\nSTATUS:COMPLETED\nPERCENT-COMPLETE:100\nCOMPLETED:20211101T100000Z\nEND:VTODO\n";
        const string Alone = "BEGIN:VTODO\nUID:a\nSUMMARY:Alone\nDTSTART;TZID=Asia/Tokyo:20211031T100000\nDUE;TZID=Asia/Tokyo:20211031T110000\nEND:VTODO\n";
        Assert.True(Holds(source, null));
        Assert.True(Holds(Alone, null));
        foreach (string hour in new[] { "09", "11" })
        {
            Assert.False(Holds(source, t => t.Replace("DTSTART;TZID=Asia/Tokyo:" + done, "DTSTART;TZID=Asia/Tokyo:" + done.Replace("T10", "T" + hour))), hour);
            Assert.False(Holds(source, t => t.Replace("DTSTART;TZID=Asia/Tokyo:20211001T10", "DTSTART;TZID=Asia/Tokyo:20211001T" + hour)), hour);
            Assert.False(Holds(Alone, t => t.Replace("DTSTART;TZID=Asia/Tokyo:20211031T10", "DTSTART;TZID=Asia/Tokyo:20211031T" + hour)), hour);
        }
        Assert.False(Holds(source, t => t.Replace("DUE;TZID=Asia/Tokyo:" + done.Replace("T10", "T11"), "DUE;TZID=Asia/Tokyo:" + done.Replace("T10", "T12"))));
        Assert.False(Holds(source, t => t.Replace("DTSTART;TZID=Asia/Tokyo:" + done, "DTSTART;VALUE=DATE:" + done[..8]).Replace("DUE;TZID=Asia/Tokyo:" + done.Replace("T10", "T11"), "DUE;VALUE=DATE:" + done[..8])));
    }

    /// <summary>Outlook goes on with the 30th in February too, on the 28th. The file has a rule for that, which the import divides when few dates are left.</summary>
    [Theory]
    [InlineData("DUE;VALUE=DATE:20270330\n", "DUE", "DTSTART")]
    [InlineData("DTSTART;VALUE=DATE:20270330\n", "DTSTART", "DUE")]
    [InlineData("DTSTART;VALUE=DATE:20270330\nDUE;VALUE=DATE:20270330\n", "DTSTART[^\r]*\r\n", "")]
    [InlineData("DTSTART;VALUE=DATE:20270330\nDUE;VALUE=DATE:20270331\n", "DUE[^\r]*\r\n", "")]
    public void ATaskOnTheLastDaysOfTheMonthHolds(string days, string of, string to)
    {
        string source = "BEGIN:VTODO\nUID:m\nSUMMARY:Monthly\n" + days + "RRULE:FREQ=MONTHLY;COUNT=8\nEND:VTODO\n";
        Assert.True(Holds(source, null, own: true));
        Assert.False(Holds(source, t => Regex.Replace(t, of, to), own: true));
        Assert.False(Holds(source, t => t.Replace("COUNT=8", "COUNT=7"), own: true));
    }

    /// <summary>Outlook can have two rows for one guest, and a calendar file two lines. The import makes one row, and keeps the other line.</summary>
    [Theory]
    [InlineData("CN=Bo;ROLE=REQ-PARTICIPANT;PARTSTAT=ACCEPTED", "")]
    [InlineData("CN=Bob;ROLE=REQ-PARTICIPANT;PARTSTAT=ACCEPTED", "")]
    [InlineData("CN=Bo;ROLE=OPT-PARTICIPANT;PARTSTAT=ACCEPTED", "")]
    [InlineData("CN=Bo;ROLE=REQ-PARTICIPANT;PARTSTAT=DECLINED", "")]
    [InlineData("CN=Bo;ROLE=REQ-PARTICIPANT;PARTSTAT=ACCEPTED", "RRULE:FREQ=DAILY;COUNT=3\n")]
    [InlineData("CN=Bo;ROLE=REQ-PARTICIPANT;PARTSTAT=DECLINED", "RRULE:FREQ=DAILY;COUNT=3\n")]
    public void AGuestWithTwoRowsIsCompared(string second, string rule)
    {
        string Source(string address, string more = "") => "BEGIN:VEVENT\nUID:two\nSUMMARY:Two\nDTSTART:20270405T090000Z\nDTEND:20270405T100000Z\n" + rule + People(address) + "END:VEVENT\n" + more;
        string People(string address) => $"ORGANIZER;CN=Ann:mailto:ann@example.com\nATTENDEE;CN=Bo;ROLE=REQ-PARTICIPANT;PARTSTAT=ACCEPTED:mailto:bo@example.com\nATTENDEE;{second}:mailto:{address}\n";
        static void Twice(PSTFile file, PSTFolder folder)
        {
            MessageObject n = folder.GetMessage(0); TableContext rows = n.RecipientsTable;
            int di = Enumerable.Range(0, rows.RowCount).First(i => rows.GetStringProperty(i, PropertyID.PidTagEmailAddress) == "di@example.com");
            rows.SetStringProperty(di, PropertyID.PidTagEmailAddress, "bo@example.com");
            if (rows.ContainsPropertyColumn((PropertyID)0x39FE, PropertyTypeName.PtypString)) rows.SetStringProperty(di, (PropertyID)0x39FE, "bo@example.com");
            rows.SaveChanges(n.SubnodeBTree, new NodeID((uint)InternalNodeName.NID_RECIPIENT_TABLE));
            n.SaveChanges();
        }
        int lines = 0;
        void Count(string path) => lines = Regex.Count(File.ReadAllText(path).Replace("\r\n ", ""), "(?m)^ATTENDEE[^\r]*bo@example.com");
        Assert.True(Holds(Source("di@example.com"), null, file: Count, edit: Twice, own: true));
        Assert.Equal(2, lines);
        for (int row = 0; row < 2; row++)
            foreach (var (of, to) in new[] { ("ATTENDEE", "X-NOBODY"), ("ACCEPTED", "TENTATIVE"), ("DECLINED", "TENTATIVE"), ("REQ-", "NON-"), ("OPT-", "REQ-"), ("bo@", "kim@") })
            {
                bool changes = false;
                bool holds = Holds(Source("di@example.com"), t =>
                {
                    t = t.Replace("\r\n ", ""); int seen = 0;
                    string changed = Regex.Replace(t, "(?m)^ATTENDEE[^\r]*bo@example.com", m => seen++ == row ? m.Value.Replace(of, to) : m.Value);
                    changes = changed != t;
                    return changes ? changed : t + " ";
                }, edit: Twice, own: true);
                if (changes) Assert.False(holds, $"{row} {of}");
            }
        // The same from Thunderbird, also on a changed date.
        Assert.True(Holds(Source("bo@example.com"), null));
        if (rule.Length > 0) Assert.True(Holds(Source("cy@example.com", "BEGIN:VEVENT\nUID:two\nRECURRENCE-ID:20270406T090000Z\nSUMMARY:Two\nDTSTART:20270406T110000Z\nDTEND:20270406T120000Z\n" + People("bo@example.com") + "END:VEVENT\n"), null));
    }

    /// <summary>Outlook can have a reminder at a meeting that was cancelled. Thunderbird keeps it in the file and does not ring.</summary>
    [Theory]
    [InlineData("", "ORGANIZER;CN=Ann:mailto:ann@example.com\nATTENDEE;PARTSTAT=ACCEPTED;ROLE=REQ-PARTICIPANT:mailto:bo@example.com\n")]
    [InlineData("", "ORGANIZER:mailto:ann@example.com\nATTENDEE;PARTSTAT=ACCEPTED;ROLE=REQ-PARTICIPANT:mailto:bo@example.com\n")]
    [InlineData("", "")]
    [InlineData("RRULE:FREQ=DAILY;COUNT=3\n", "ORGANIZER;CN=Ann:mailto:ann@example.com\nATTENDEE;PARTSTAT=ACCEPTED;ROLE=REQ-PARTICIPANT:mailto:bo@example.com\n")]
    public void TheReminderOfACancelledMeetingIsCompared(string rule, string people)
    {
        string source = "BEGIN:VEVENT\nUID:off\nSUMMARY:Off\nDTSTART:20270405T090000Z\nDTEND:20270405T100000Z\nSTATUS:CANCELLED\n" + rule + people
            + "BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:Off\nTRIGGER:-PT15M\nEND:VALARM\nEND:VEVENT\n";
        static void On(PSTFile file, PSTFolder folder)
        {
            MessageObject n = folder.GetMessage(0);
            n.PC.SetBooleanProperty(file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x8503, PropertySetGuid.PSETID_Common)), true);
            n.SaveChanges();
        }
        Assert.True(Holds(source, null, edit: On, own: true));
        Assert.True(Holds(source, null));
        Assert.True(Holds(source, null, own: true));
        foreach (var (of, to) in new[] { ("TRIGGER:-PT15M", "TRIGGER:-PT16M"), ("BEGIN:VALARM.*?END:VALARM\r\n", ""), ("STATUS:CANCELLED\r\n", "") })
            Assert.False(Holds(source, t => new Regex(of, RegexOptions.Singleline).Replace(t, to, 1), edit: On, own: true), of);
    }

    /// <summary>The clock changes on that Sunday, so every date to come has a moment of its own for its reminder. With a second reminder in the
    /// lines that were kept, the import does not put them in one series, and the dates before are a part that is over.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASeriesWhoseDatesBeforeAreOverHolds(bool second)
    {
        string source = "BEGIN:VEVENT\nUID:y\nSUMMARY:Sunday\nDTSTART;TZID=America/New_York:20201101T070700\nDTEND;TZID=America/New_York:20201101T080700\nRRULE:FREQ=YEARLY;INTERVAL=2;BYMONTH=11;BYDAY=1SU\n"
            + "BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:Sunday\nTRIGGER:-P1D\nEND:VALARM\n" + (second ? "BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:Again\nTRIGGER:-PT5M\nEND:VALARM\n" : "") + "END:VEVENT\n";
        Assert.True(Holds(source, null, own: true));
        Assert.True(Holds(source, null));
        void Found(string why, Func<string, string> fault) => Assert.False(Holds(source, fault, own: true), why);
        Found("other minutes", t => t.Replace("TRIGGER:-PT1440M", "TRIGGER:-PT1441M"));
        Found("no reminder for the dates before", t => new Regex("BEGIN:VALARM((?!END:VALARM).)*TRIGGER:-PT1440M.*?END:VALARM\r\n", RegexOptions.Singleline).Replace(t, "", 1));
        foreach (string late in new[] { "20281104T110700Z", "20350101T000000Z", "20990101T000000Z" })
            Found("answered until " + late, t => Regex.Replace(t, "X-MOZ-LASTACK:[^\r]*", "X-MOZ-LASTACK:" + late));
    }

    [Fact]
    public void AnotherTimeThanTheDefaultReminderIsFound()
    {
        const string Source = "BEGIN:VEVENT\nUID:d\nSUMMARY:Default\nDTSTART:20270405T090000Z\nDTEND:20270405T100000Z\nBEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:Default\nTRIGGER:-PT40M\nEND:VALARM\nEND:VEVENT\n";
        static void Default(PSTFile file, PSTFolder folder)
        {
            MessageObject n = folder.GetMessage(0);
            n.PC.SetInt32Property(file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x8501, PropertySetGuid.PSETID_Common)), 0x5AE980E1);
            n.SaveChanges();
        }
        Assert.True(Holds(Source, null, edit: Default, own: true));
        foreach (string to in new[] { "TRIGGER:-PT40M", "TRIGGER:-PT16M", "TRIGGER:PT15M" }) Assert.False(Holds(Source, t => t.Replace("TRIGGER:-PT15M", to), edit: Default, own: true), to);
    }

    /// <summary>Dates whose series is not there, as Thunderbird keeps an invitation to some dates of a series.</summary>
    [Fact]
    public void DatesWithoutASeriesHold()
    {
        string tasks = Done(10) + Done(17), events = string.Concat(Regex.Matches(Events, "BEGIN:VEVENT\nUID:two\nRECUR.*?END:VEVENT\n", RegexOptions.Singleline).Select(m => m.Value + m.Value.Replace("20270331", "20270407").Replace("20270401", "20270408")));
        foreach (string source in new[] { tasks, events })
        {
            Assert.True(Holds(source, null));
            Assert.False(Holds(source, t => t.Replace("SUMMARY:Done 17", "SUMMARY:Done 18").Replace("20270408T11", "20270408T10")));
        }
    }

    /// <summary>The import takes 25 percent for the state, so the line of the state itself is compared.</summary>
    [Fact]
    public void AnotherStateIsFound() => Assert.False(Holds(Tasks, t => t.Replace("STATUS:IN-PROCESS", "STATUS:NEEDS-ACTION"), own: true));

    /// <summary>An item without a zone has the time of the clock, also when it was imported on a computer with another zone.</summary>
    [Fact]
    public void AnItemWithoutAZoneMovesWithTheComputer()
    {
        const string Floating = "BEGIN:VEVENT\nUID:one\nSUMMARY:Planning\nDTSTART:20270310T090000\nDTEND:20270310T100000\nRRULE:FREQ=WEEKLY;COUNT=6\nEND:VEVENT\n";
        TimeZoneInfo tokyo = TimeZoneInfo.FindSystemTimeZoneById("Tokyo Standard Time");
        void There(AppointmentRecord a)
        {
            (a.StartUtc, a.EndUtc) = (new(2027, 3, 10, 0, 0, 0, DateTimeKind.Utc), new(2027, 3, 10, 1, 0, 0, DateTimeKind.Utc));
            (a.TimeZone, a.Mark) = (tokyo, a.Mark! with { Here = tokyo.Id });
        }
        Assert.True(Holds(Floating, null, before: There));
        Assert.False(Holds(Floating, t => t.Replace("DTSTART:20270310T09", "DTSTART:20270310T08"), before: There));
    }

    [Fact]
    public void AnItemThatIsMissingOrThereTwiceIsFound()
    {
        Assert.False(Holds(Events, t => Without(t, "VEVENT", "Holiday")));
        Assert.False(Holds(Events, t => Without(t, "VEVENT", "Moved")));
        Assert.False(Holds(Tasks, t => Without(t, "VTODO", "Pay")));
        Assert.False(Holds(Events, t => { string item = Regex.Match(t, @"BEGIN:VEVENT\r\n((?!END:VEVENT).)*?Holiday.*?END:VEVENT\r\n", RegexOptions.Singleline).Value; return t.Replace(item, item + item.Replace("UID:three", "UID:four")); }));
    }

    [Fact]
    public void AFileThatIsNotWholeIsFound()
    {
        Assert.False(Holds(Events, null, file: File.Delete));
        Assert.False(Holds(Events, null, file: p => File.WriteAllText(p, "")));
        foreach (double part in new[] { 0.3, 0.6, 0.9, 0.999 })
            Assert.False(Holds(Events, null, file: p => { using var f = File.OpenWrite(p); f.SetLength((long)(f.Length * part)); }), $"{part}");
        Assert.False(Holds(Events, null, file: p => { byte[] all = File.ReadAllBytes(p); all[Encoding.UTF8.GetString(all).IndexOf("Planning", StringComparison.Ordinal)] = 0xFF; File.WriteAllBytes(p, all); }));
    }

    [Fact]
    public void OnlyTheRowsThatWereAskedForAreCompared() => Assert.False(Holds(Events, null, new HashSet<int> { 0 }));

    /// <summary>A report about one value is no excuse for another.</summary>
    [Fact]
    public void AReportExcusesOnlyWhatItIsAbout()
    {
        static void Edit(PSTFile f, PSTFolder n) { MessageObject note = n.GetMessage(0); note.PC.SetInt32Property(f.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x8101, PropertySetGuid.PSETID_Task)), 3); note.SaveChanges(); }
        string one = Tasks[..(Tasks.IndexOf("END:VTODO\n", StringComparison.Ordinal) + 10)];
        Assert.True(Holds(one, null, edit: Edit));
        Assert.False(Holds(one, t => t.Replace("SUMMARY:Pay", "SUMMARY:Say"), edit: Edit));
        Assert.False(Holds(one, t => t.Replace("PERCENT-COMPLETE:25", "PERCENT-COMPLETE:30"), edit: Edit));
    }
}
