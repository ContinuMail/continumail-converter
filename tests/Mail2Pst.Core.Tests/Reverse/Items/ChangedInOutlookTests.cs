// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse.Items;

/// <summary>What somebody changed in Outlook after the import counts, and nothing old comes back beside it.</summary>
public class ChangedInOutlookTests
{
    private const string Head = "BEGIN:VEVENT\nUID:4c1f\nCREATED:20260101T080000Z\nLAST-MODIFIED:20260102T090000Z\nSUMMARY:Planning\n", Times = "DTSTART;TZID=Europe/Oslo:20270310T090000\nDTEND;TZID=Europe/Oslo:20270310T100000\n", End = "END:VEVENT\n";
    private const string Alarm = "BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER:-PT15M\nEND:VALARM\n";

    private static PropertyID Id(PSTFile file, int id, Guid set) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, set));
    private static readonly Guid P = PropertySetGuid.PSETID_Appointment, C = PropertySetGuid.PSETID_Common;

    private static CalendarLoop.Result Run(string source, Action<PSTFile, MessageObject> change, int item = 0) => CalendarLoop.Run(source, edit: (file, folder) =>
    {
        MessageObject note = folder.GetMessage(item);
        change(file, note);
        note.SaveChanges();
    });

    [Fact]
    public void TheNewTitleAndPriorityCount()
    {
        var back = Run(Head + Times + "PRIORITY:3\nX-FOO:1\n" + End, (_, n) => { n.PC.SetStringProperty(PropertyID.PidTagSubject, "New"); n.PC.SetInt32Property(PropertyID.PidTagImportance, 0); });
        Assert.Equal(("New", "9", "1", "4c1f"), (back.Events[0].First("SUMMARY"), back.Events[0].First("PRIORITY"), back.Events[0].First("X-FOO"), back.Events[0].First("UID")));
        Assert.Contains("calendar-value-kept", back.Codes);     // the old priority
    }

    /// <summary>The import puts "Canceled: " in front of it. The title comes back without the word, unless somebody changed it since.</summary>
    [Theory]
    [InlineData("Planning", null, "Planning")]
    [InlineData("Canceled: Planning", null, "Canceled: Planning")]
    [InlineData("", null, null)]
    [InlineData("Planning", "Canceled: Planning 2", "Canceled: Planning 2")]
    [InlineData("Planning", "Planning", "Planning")]
    [InlineData("Planning", "Other", "Other")]
    public void TheTitleOfACancelledEvent(string title, string? changed, string? wanted)
    {
        string source = Head.Replace("SUMMARY:Planning", "SUMMARY:" + title) + Times + "STATUS:CANCELLED\n" + End;
        var back = Run(source, (_, n) => { Assert.StartsWith("Canceled: ", n.Subject); if (changed is not null) n.PC.SetStringProperty(PropertyID.PidTagSubject, changed); });
        Assert.Equal(wanted ?? "", back.Events[0].First("SUMMARY") ?? "");
        Assert.Equal("CANCELLED", back.Events[0].First("STATUS"));
        if (changed is null) Assert.Empty(back.Codes);
    }

    [Theory]
    [InlineData("STATUS:CANCELLED\n", "")]
    [InlineData("", "")]
    [InlineData("STATUS:CANCELLED\n", "RRULE:FREQ=DAILY;COUNT=5\n")]
    [InlineData("", "RRULE:FREQ=DAILY;COUNT=5\n")]
    public void ALongTitleAndPlaceThatOutlookCutOff(string state, string rule)
    {
        string title = new('x', 300), place = new('y', 300);
        var back = Run(Head.Replace("SUMMARY:Planning", "SUMMARY:" + title) + Times + "LOCATION:" + place + "\n" + state + rule + End, (f, n) =>
        {
            n.PC.SetStringProperty(PropertyID.PidTagSubject, n.Subject[..255]);
            n.PC.SetStringProperty(Id(f, 0x8208, P), place[..255]);
        });
        if (rule.Length == 0)
        {
            var task = CalendarLoop.Run("BEGIN:VTODO\nUID:4c1e\nSUMMARY:" + title + "\nDUE;VALUE=DATE:20270310\nEND:VTODO\n", edit: (_, folder) => { MessageObject n = folder.GetMessage(0); n.PC.SetStringProperty(PropertyID.PidTagSubject, title[..255]); n.SaveChanges(); });
            Assert.Contains("\nSUMMARY:x", task.Text);
        }
        Assert.Equal((title, place), (back.Events[0].First("SUMMARY"), back.Events[0].First("LOCATION")));
    }

    [Fact]
    public void AMovedEventKeepsAReminderBeforeItsStartOnly()
    {
        string fixedAt = "BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:y\nTRIGGER;VALUE=DATE-TIME:20270301T120000Z\nEND:VALARM\n";
        void Move(PSTFile f, MessageObject n)
        {
            foreach (int id in new[] { 0x820D, 0x8235 }) n.PC.SetDateTimeProperty(Id(f, id, P), new(2027, 3, 11, 9, 0, 0, DateTimeKind.Utc));
            foreach (int id in new[] { 0x820E, 0x8236 }) n.PC.SetDateTimeProperty(Id(f, id, P), new(2027, 3, 11, 9, 30, 0, DateTimeKind.Utc));
        }
        var back = Run(Head + Times + Alarm + End, (f, n) => { Move(f, n); n.PC.SetDateTimeProperty(Id(f, 0x8560, C), new(2027, 3, 11, 8, 45, 0, DateTimeKind.Utc)); });
        Assert.Contains("DTSTART;TZID=Europe/Oslo:20270311T100000", back.Text);
        Assert.Contains("DTEND;TZID=Europe/Oslo:20270311T103000", back.Text);
        Assert.Contains("TRIGGER:-PT15M", back.Text);
        back = Run(Head + Times + fixedAt + End, Move);
        Assert.DoesNotContain("20270301T120000Z", back.Text);
    }

    [Fact]
    public void ASeriesKeepsItsSecondsWhenItsTimeIsStillTheSame()
    {
        var back = Run(Head + "DTSTART;TZID=Europe/Oslo:20270310T090017\nDTEND;TZID=Europe/Oslo:20270310T100042\nRRULE:FREQ=DAILY;COUNT=5\n" + End, (_, n) => n.PC.SetStringProperty(PropertyID.PidTagSubject, "New"));
        Assert.Contains("DTSTART;TZID=Europe/Oslo:20270310T090017", back.Text);
        Assert.Contains("DTEND;TZID=Europe/Oslo:20270310T100042", back.Text);
        Assert.Empty(back.Codes);
    }

    [Fact]
    public void AReminderThatIsOffStaysOff()
    {
        var back = Run(Head + Times + Alarm + End, (f, n) => n.PC.SetBooleanProperty(Id(f, 0x8503, C), false));
        Assert.DoesNotContain("VALARM", back.Text);
    }

    [Fact]
    public void AnotherReminderReplacesTheOldOne()
    {
        var back = Run(Head + Times + Alarm + End, (f, n) => { n.PC.SetInt32Property(Id(f, 0x8501, C), 60); n.PC.SetDateTimeProperty(Id(f, 0x8560, C), new(2027, 3, 10, 7, 0, 0, DateTimeKind.Utc)); });
        Assert.Contains("TRIGGER:-PT60M", back.Text);
        Assert.Single(back.Events[0].Parts);
        Assert.DoesNotContain("SNOOZE", back.Text);
    }

    [Fact]
    public void APutOffReminderIsPutOffInThunderbirdToo()
    {
        var back = Run(Head + Times + Alarm + End, (f, n) => n.PC.SetDateTimeProperty(Id(f, 0x8560, C), new(2027, 3, 10, 7, 55, 0, DateTimeKind.Utc)));
        Assert.Contains("X-MOZ-SNOOZE-TIME:20270310T075500Z", back.Text);
    }

    [Fact]
    public void AnOldFieldDoesNotReplaceANewTimeZoneOrState()
    {
        var back = Run(Head + Times.Replace(";TZID=Europe/Oslo", "") + "STATUS:CONFIRMED\n" + End, (f, n) =>
        {
            n.PC.SetBytesProperty(Id(f, 0x825E, P), AppointmentWriter.Definition(OutlookTimeZone.InYearOf(TimeZoneInfo.FindSystemTimeZoneById("Tokyo Standard Time"), DateTime.UtcNow)).GetBytes());
            n.PC.SetBytesProperty(Id(f, 0x825F, P), AppointmentWriter.Definition(OutlookTimeZone.InYearOf(TimeZoneInfo.FindSystemTimeZoneById("Tokyo Standard Time"), DateTime.UtcNow)).GetBytes());
            n.PC.SetInt32Property(Id(f, 0x8205, P), 1);
        });
        Assert.Contains("DTSTART;TZID=Asia/Tokyo:", back.Text);
        Assert.Equal("TENTATIVE", back.Events[0].First("STATUS"));
    }

    // Outlook gives each date the hours of the clock. Thunderbird takes the time that passes in the first one, here an hour less or more.
    [Theory]
    [InlineData("20270327T130000", "20270328T160000", 60, "20270328T170000", "28 14:00")]
    [InlineData("20271030T130000", "20271031T160000", -60, "20271031T150000", "31 15:00")]
    [InlineData("20271030T220000", "20271031T030000", -60, "20271031T010000Z", "31 02:00")]      // 02:00 is there twice
    public void ASeriesOverAClockChangeEndsAsInOutlook(string from, string to, int more, string end, string first)
    {
        var back = CalendarLoop.Run($"BEGIN:VEVENT\nUID:4c1f\nSUMMARY:A\nDTSTART;TZID=Europe/Oslo:{from}\nDTEND;TZID=Europe/Oslo:{to}\nRRULE:FREQ=WEEKLY;COUNT=3\n" + End, edit: (file, folder) => LengthOnTheClock(file, folder, more));
        Assert.Empty(back.Codes);
        Assert.Equal(2, back.Events.Count);
        Assert.Equal(end, back.Events[0].First("DTEND"));
        Assert.Equal((from, from, to), (back.Events[1].First("RECURRENCE-ID"), back.Events[1].First("DTSTART"), back.Events[1].First("DTEND")));
        Assert.Null(back.Events[1].First("RRULE"));
        // And in again: all dates end as they did. The first one is a changed date, or an appointment of its own.
        DateTime? ends = null; double length = 0;
        CalendarLoop.Run(string.Concat(back.Events.Select(e => "BEGIN:VEVENT\n" + string.Concat(e.Lines.Select(l => l + "\n")) + "END:VEVENT\n")), a =>
        {
            if (a.Recurrence is null) { ends = a.EndUtc; return; }
            length = (a.EndUtc - a.StartUtc).TotalMinutes;
            if (a.Exceptions.Count > 0) ends = a.Exceptions.Single().NewEndUtc;
        });
        Assert.Equal(first, $"{ends:dd HH:mm}");
        Assert.Equal((DateTime.ParseExact(to, "yyyyMMdd'T'HHmmss", null) - DateTime.ParseExact(from, "yyyyMMdd'T'HHmmss", null)).TotalMinutes, length);
    }

    private static void LengthOnTheClock(PSTFile file, PSTFolder folder, int more)
    {
        MessageObject note = folder.GetMessage(0);
        PropertyID series = Id(file, 0x8216, P);
        byte[] pattern = note.PC.GetBytesProperty(series)!;
        int at = pattern.AsSpan(4).IndexOf(new byte[] { 0x06, 0x30, 0, 0 }) + 4 + 12;       // where the end of the day's time is
        BinaryPrimitives.WriteInt32LittleEndian(pattern.AsSpan(at), BinaryPrimitives.ReadInt32LittleEndian(pattern.AsSpan(at)) + more);
        note.PC.SetBytesProperty(series, pattern);
        note.SaveChanges();
    }

    [Theory]
    [InlineData(End, 1)]       // it was deleted
    [InlineData(End + "BEGIN:VEVENT\nUID:4c1f\nSUMMARY:B\nRECURRENCE-ID;TZID=Europe/Oslo:20270327T130000\nDTSTART;TZID=Europe/Oslo:20270327T130000\nDTEND;TZID=Europe/Oslo:20270328T160000\n" + End, 2)]      // it has its own end already
    public void AFirstDateOverAClockChangeComesOnce(string rest, int events)
    {
        var back = CalendarLoop.Run("BEGIN:VEVENT\nUID:4c1f\nSUMMARY:A\nDTSTART;TZID=Europe/Oslo:20270327T130000\nDTEND;TZID=Europe/Oslo:20270328T160000\nRRULE:FREQ=WEEKLY;COUNT=3\n" + rest,
            a => { if (events == 1) a.DeletedOccurrences = [new(a.StartUtc, new(2027, 3, 27, 13, 0, 0), null, false)]; }, (file, folder) => LengthOnTheClock(file, folder, 60));
        Assert.Equal(events, back.Events.Count);
        Assert.Equal("20270328T170000", back.Events[0].First("DTEND"));
        Assert.Equal(events == 1 ? "20270327T130000" : null, back.Events[0].First("EXDATE"));
        Assert.All(back.Events.Skip(1), e => Assert.Equal(("B", "20270328T160000"), (e.First("SUMMARY"), e.First("DTEND"))));
    }

    private const string Divided = Head + Times + "RRULE:FREQ=MONTHLY;BYMONTHDAY=10,20;COUNT=30\n" + End;

    [Fact]
    public void ADividedEventStaysApartWhenAPartChanged()
    {
        for (int item = 0; item < 2; item++)
        {
            var back = Run(Divided, (_, n) => n.PC.SetStringProperty(PropertyID.PidTagSubject, "New"), item);
            Assert.Equal(2, back.Events.Count);
            Assert.Equal(2, back.Events.Select(e => e.First("UID")).Distinct().Count());
            Assert.Single(back.Events, e => e.First("UID") == "4c1f");
            Assert.Single(back.Events, e => e.First("SUMMARY") == "New");
            Assert.All(back.Events, e => Assert.DoesNotContain("10,20", e.First("RRULE")));
            Assert.Contains("calendar-event-apart", back.Codes);
        }
    }

    [Fact]
    public void TheIdIsTheSameInEveryExport()
    {
        string[] first = [];
        var again = CalendarLoop.Run(Divided, edit: (_, folder) => { MessageObject n = folder.GetMessage(0); n.PC.SetStringProperty(PropertyID.PidTagSubject, "New"); n.SaveChanges(); }, inspect: pst =>
        {
            first = CalendarLoop.Export(pst, ["Calendars", "Home"]).Events.Select(e => e.First("UID")!).ToArray();
            File.Delete(Path.ChangeExtension(pst, ".ics"));
        });
        Assert.Equal(first, again.Events.Select(e => e.First("UID")));
    }

    [Fact]
    public void SomebodyWhoWasTakenOutDoesNotComeBack()
    {
        string people = "ORGANIZER;CN=Ann:mailto:ann@example.com\nATTENDEE;CN=Bo;PARTSTAT=ACCEPTED;ROLE=REQ-PARTICIPANT;RSVP=TRUE:mailto:bo@example.com\nATTENDEE;CN=Cy;PARTSTAT=NEEDS-ACTION;ROLE=REQ-PARTICIPANT;RSVP=TRUE:mailto:cy@example.com\n";
        var back = Run(Head + Times + people + End, (f, n) =>
        {
            TableContext rows = n.RecipientsTable;
            int bo = Enumerable.Range(0, rows.RowCount).First(i => rows.GetStringProperty(i, PropertyID.PidTagEmailAddress) == "bo@example.com");
            rows.SetInt32Property(bo, (PropertyID)0x5FFF, 4);
            rows.SetStringProperty(bo, PropertyID.PidTagEmailAddress, "di@example.com");
            rows.SetStringProperty(bo, PropertyID.PidTagDisplayName, "Di");
            rows.SaveChanges(n.SubnodeBTree, new NodeID((uint)InternalNodeName.NID_RECIPIENT_TABLE));
        });
        string[] lines = back.Events[0].Lines.Where(l => l.StartsWith("ATTENDEE")).ToArray();
        Assert.Equal(2, lines.Length);
        Assert.Contains(lines, l => l.Contains("di@example.com") && l.Contains("DECLINED"));
        Assert.DoesNotContain(lines, l => l.Contains("bo@example.com"));
        Assert.Contains(lines, l => l.Contains("cy@example.com") && l.Contains("RSVP=TRUE"));
    }

    /// <summary>
    /// Outlook leaves out the status of an item (0E17) when it copies one. It is always 0 in ours, so nobody changed anything:
    /// a series that needs several items in Outlook is still one event, and all that Thunderbird knows about it is right.
    /// </summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData(0, true)]
    [InlineData(8, false)]          // somebody did something to it
    public void ACopyMadeByOutlook_IsNotAnEdit(int? status, bool same)
    {
        string source = Head + "DTSTART;TZID=Europe/Oslo:20270310T090000\nDTEND;TZID=Europe/Oslo:20270310T100000\nRRULE:FREQ=DAILY;COUNT=2\n" + End
            + Head.Replace("Planning", new string('T', 1791)) + "RECURRENCE-ID;TZID=Europe/Oslo:20270311T090000\nDTSTART;TZID=Europe/Oslo:20270311T110000\nDTEND;TZID=Europe/Oslo:20270311T120000\n" + End;
        int items = 0;
        string Out(bool copied) => string.Join("\n", CalendarLoop.Run(source, edit: (_, folder) =>
        {
            items = folder.MessageCount;
            for (int i = 0; copied && i < items; i++) Copied(folder.GetMessage(i), status);
        }).Events.Select(e => e.Canon()));
        string whole = Out(false);
        Assert.Equal(2, items);
        Assert.Contains("RECURRENCE-ID", whole);
        string copy = Out(true);
        if (same) Assert.Equal(whole, copy); else Assert.NotEqual(whole, copy);
    }

    [Theory]
    [InlineData("BEGIN:VEVENT\nUID:4c1f\nSUMMARY:Planning\n" + Times + "ORGANIZER;CN=Ann:mailto:ann@example.com\nATTENDEE;CN=Bo;X-FOO=1:mailto:bo@example.com\n" + End)]
    public void ACopyMadeByOutlook_KeepsWhatOnlyThunderbirdKnows(string source)
    {
        string Out(bool copied) => CalendarLoop.Run(source, edit: (_, folder) => { if (copied) Copied(folder.GetMessage(0), null); }).Events[0].Canon();
        Assert.Contains("X-FOO=1", Out(false));
        Assert.Equal(Out(false), Out(true));
    }

    /// <summary>Outlook refuses to copy an item whose topic is longer. The title may be as long as it is.</summary>
    [Theory]
    [InlineData("VEVENT", 4088)]
    [InlineData("VEVENT", 4089)]
    [InlineData("VEVENT", 20000)]
    [InlineData("VTODO", 4089)]
    public void ALongTitle_HasATopicThatOutlookCopies(string kind, int length)
    {
        string title = new('T', length), zone = "TZID=Europe/Oslo:20270310T1";
        var back = CalendarLoop.Run($"BEGIN:{kind}\nUID:4c1f\nSUMMARY:{title}\nDTSTART;{zone}00000\n{(kind == "VTODO" ? "DUE" : "DTEND")};{zone}10000\nEND:{kind}\n", edit: (_, folder) =>
        {
            MessageObject item = folder.GetMessage(0);
            Assert.Equal((title, title[..4088]), (item.Subject, item.ConversationTopic));
        });
        Assert.Equal(title, back.Events[0].First("SUMMARY"));
        Assert.Empty(back.Codes);
    }

    internal static void Copied(MessageObject item, int? status)
    {
        item.SourceModified = item.PC.GetDateTimeProperty(PropertyID.PidTagLastModificationTime);
        Assert.Equal(0, item.PC.GetInt32Property((PropertyID)0x0E17));
        if (status is { } value) item.PC.SetInt32Property((PropertyID)0x0E17, value); else item.PC.RemoveProperty((PropertyID)0x0E17);
        item.SaveChanges();
    }

    [Fact]
    public void ACopyToGiveAwayHasNoMark()
    {
        CalendarLoop.Run(Head + Times + "ORGANIZER;CN=Ann:mailto:ann@example.com\nATTENDEE;CN=Bo;X-SECRET=hidden:mailto:bo@example.com\n" + End, inspect: pst =>
        {
            string copy = pst + ".copy.pst";
            Assert.Equal(1, CleanCopy.Make(pst, copy).Mails);
            var file = new PSTFile(copy, FileAccess.Read);
            try
            {
                MessageObject note = file.TopOfPersonalFolders.FindChildFolder("Calendars").FindChildFolder("Home").GetMessage(0);
                Assert.Null(note.PC.GetStringProperty((PropertyID)PropertyNameToIDMap.ResolveStringNamedProperty(file, 2, ItemMark.PropertyName)!.Value));
                Assert.Equal("Planning", note.Subject);
            }
            finally { file.CloseFile(); }
        });
    }

    /// <summary>
    /// The clock changes before some dates of a series, and the import gives them reminder minutes of their own. Thunderbird needs
    /// no changed date for that. One that the user changed in Outlook comes back as one.
    /// </summary>
    [Theory]
    [InlineData("nothing", 0, "-P1D")]
    [InlineData("title", 0, "-P1D")]
    [InlineData("minutes of a date", 1, "-P1D")]
    [InlineData("minutes of the series again", 1, "-P1D")]
    [InlineData("reminder of a date off", 1, "-P1D")]
    [InlineData("reminder of the series", 3, "-PT15M")]
    [InlineData("importance of a date", 1, "-P1D")]
    public void ADateWithItsOwnMinutesIsNoChange(string what, int dates, string trigger)
    {
        const string source = Head + Times + "RRULE:FREQ=DAILY;UNTIL=20280601T070000Z\nBEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER:-P1D\nEND:VALARM\n" + End;
        var back = CalendarLoop.Run(source, before: a => { if (what == "importance of a date") a.Exceptions[0].Importance = 2; }, edit: (file, folder) =>
        {
            MessageObject note = folder.GetMessage(0);
            PropertyID series = Id(file, 0x8216, PropertySetGuid.PSETID_Appointment);
            byte[] pattern = note.PC.GetBytesProperty(series);
            // OverrideFlags 0x0004 and 0x0008, then the minutes and the switch (MS-OXOCAL 2.2.1.44.2). The clock changes on 28 March 2027, 31 October 2027 and 26 March 2028.
            int at = pattern.AsSpan().IndexOf(new byte[] { 0x0C, 0, 0x64, 0x05, 0, 0, 1, 0, 0, 0 });
            Assert.True(at > 0);
            if (what is "title" or "importance of a date") note.PC.SetStringProperty(PropertyID.PidTagSubject, "Other");
            if (what == "minutes of a date") pattern[at + 2] = 0x3C; if (what == "minutes of a date") pattern[at + 3] = 0;
            if (what == "minutes of the series again") pattern[at + 2] = 0xA0;
            if (what == "reminder of a date off") pattern[at + 6] = 0;
            if (what == "reminder of the series") note.PC.SetInt32Property(Id(file, 0x8501, PropertySetGuid.PSETID_Common), 15);
            note.PC.SetBytesProperty(series, pattern);
            note.SaveChanges();
        });
        Assert.Equal(1 + dates, back.Events.Count);
        Assert.Contains(back.Events[0].Parts, a => a.Lines.Any(l => l.StartsWith("TRIGGER") && l.EndsWith(":" + trigger)));
        Assert.Equal(what is "title" or "importance of a date" ? "Other" : "Planning", back.Events[0].First("SUMMARY"));
        if (dates == 0) { Assert.DoesNotContain("RECURRENCE-ID", back.Text); return; }
        Ics date = back.Events[1];
        Assert.Equal("20270328T090000", date.First("RECURRENCE-ID"));
        string? rings = date.Parts.SingleOrDefault()?.First("TRIGGER");
        Assert.Equal(what switch { "minutes of a date" => "-PT60M", "minutes of the series again" => "20270327T070000Z", "reminder of the series" => "20270327T080000Z", "importance of a date" => rings, _ => null }, rings);
    }
}
