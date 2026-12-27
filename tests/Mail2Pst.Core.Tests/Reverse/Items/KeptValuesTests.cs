// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using Mail2Pst.Core.Reverse.Items;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse.Items;

/// <summary>The values that the export kept in a line of the calendar file go back to their places in Outlook.</summary>
public class KeptValuesTests
{
    private static readonly Guid P = PropertySetGuid.PSETID_Appointment, T = PropertySetGuid.PSETID_Task, C = PropertySetGuid.PSETID_Common, Public = PropertySetGuid.PS_PUBLIC_STRINGS;
    private static readonly MeetingValue Away = MeetingValue.Of(P, 0x8205, 3), Bill = MeetingValue.Of(C, 0x8535, "42"), By = MeetingValue.Of(Guid.Empty, 0x3FFA, "Ann"),
        At = MeetingValue.Of(Guid.Empty, 0x3008, new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc)), Waits = MeetingValue.Of(T, 0x8101, 3), Pattern = MeetingValue.Of(P, 0x8216, new byte[] { 1, 2, 3 });

    private static string Line(params MeetingValue[] values) => MeetingValue.Line + string.Join('|', values.Select(v => v.ToLine()[MeetingValue.Line.Length..]));
    private const string Unchanged = "LAST-MODIFIED:20260301T090000Z", Later = "LAST-MODIFIED:20260302T090000Z";
    private static string Event(params string[] lines) => "BEGIN:VEVENT\nUID:a@example.com\nDTSTART:20270310T090000Z\nDTEND:20270310T100000Z\nSUMMARY:Trip\n" + string.Join('\n', lines) + "\nEND:VEVENT\n";
    private static string Task(params string[] lines) => "BEGIN:VTODO\nUID:t@example.com\nSUMMARY:Call\n" + string.Join('\n', lines) + "\nEND:VTODO\n";

    /// <summary>What is stored, by the names of the readback, and what the next export says.</summary>
    private static (Dictionary<string, string> Stored, CalendarLoop.Result Back) Run(string source)
    {
        Dictionary<string, string>? stored = null;
        var back = CalendarLoop.Run(source, edit: (file, folder) => stored = ItemReadback.Stored(folder.GetMessage(0), ItemReadback.Names(file), null, _ => null).GroupBy(l => l[..l.IndexOf('=')]).ToDictionary(g => g.Key, g => string.Join("\n", g.Select(l => l[(l.IndexOf('=') + 1)..]))));
        return (stored!, back);
    }
    private static bool HasField(Dictionary<string, string> stored) => stored.Keys.Any(k => k.Contains("CONTINUMAIL"));
    private static List<MeetingValue> Kept(Ics item) => item.Lines.Where(l => l.StartsWith(MeetingValue.Line)).SelectMany(l => l[MeetingValue.Line.Length..].Split('|')).Select(p => MeetingValue.Parse(MeetingValue.Line + p)!).ToList();

    [Theory]
    [InlineData("TRANSP:OPAQUE", "3", true)]
    [InlineData("X-A:b", "3", true)]
    [InlineData("TRANSP:TRANSPARENT", "0", false)]
    [InlineData("STATUS:TENTATIVE", "1", false)]
    public void OutOfOfficeComesBackUnlessThunderbirdSaysOtherwise(string line, string busy, bool again)
    {
        var (stored, back) = Run(Event(line, Later, Line(Away, At)));
        Assert.Equal(busy, stored["P8205"]);
        Assert.False(HasField(stored));
        Assert.Equal(again, Kept(back.Events[0]).Exists(v => v.Says(Away)));
        Assert.DoesNotContain("values-in-user-fields", back.Codes.Where(_ => line != "X-A:b"));
    }

    [Theory]
    [InlineData("X-A:b", "3")]
    [InlineData("STATUS:IN-PROCESS", "1")]
    [InlineData("STATUS:COMPLETED", "2")]
    [InlineData("STATUS:NEEDS-ACTION", "0")]
    [InlineData("PERCENT-COMPLETE:40", "3")]
    [InlineData("PERCENT-COMPLETE:100", "2")]
    public void AWaitingTaskWaitsAgainUnlessThunderbirdSaysOtherwise(string line, string state)
    {
        var (stored, back) = Run(Task(line, Later, Line(Waits, At)));
        Assert.Equal((state, false), (stored["T8101"], HasField(stored)));
        Assert.Equal(state == "3", Kept(back.Events[0]).Exists(v => v.Says(Waits)));
        Assert.Equal(line.StartsWith("STATUS") || line.StartsWith("PERC") ? line : null, back.Events[0].Lines.Find(l => l.StartsWith("STATUS") || l.StartsWith("PERC")));
    }

    [Theory]
    [InlineData(Unchanged, true)]
    [InlineData(Later, false)]
    public void WhoChangedItLastIsTrueOnlyUntilTheNextChange(string changed, bool there)
    {
        var (stored, back) = Run(Task(changed, Line(Bill, By, At)));
        Assert.Equal(("42", there ? "Ann" : null, false), (stored["C8535"], stored.GetValueOrDefault("3FFA"), HasField(stored)));
        Assert.Equal(there, Kept(back.Events[0]).Exists(v => v.Says(By)));
        Assert.True(Kept(back.Events[0]).Exists(v => v.Says(Bill)));
    }

    [Fact]
    public void AValueThatWouldChangeWhatTheItemIsStaysInAField()
    {
        var (stored, back) = Run(Event(Unchanged, Line(Bill, Pattern, At)));
        Assert.Equal("42", stored["C8535"]);
        Assert.False(stored.ContainsKey("P8216"));
        Assert.Equal(Line(Pattern)[MeetingValue.Line.Length..], stored["S:Thunderbird: X-CONTINUMAIL-VALUE"]);
        Assert.True(Kept(back.Events[0]).Exists(v => v.Says(Pattern)) && Kept(back.Events[0]).Exists(v => v.Says(Bill)));
        Assert.Single(back.Events[0].Lines, l => l.StartsWith(MeetingValue.Line));
    }

    [Theory]
    [InlineData("what is this")]
    [InlineData("00000000000000000000000000000000/9000/001F/QQA=")]
    [InlineData("00000000000000000000000000000000/001A/001F/QQA=")]
    [InlineData("0002032900000000c000000000000046/=ContinuMailItem/001F/QQA=")]
    [InlineData("0002032900000000c000000000000046/=Keywords/001F/QQA=")]
    [InlineData("0006200800000000c000000000000046/8540/0102/AQIDBA==")]
    [InlineData("0006200800000000c000000000000046/85FF/0003/AQAAAA==")]
    public void NothingUnknownIsWritten(string text)
    {
        var (stored, _) = Run(Event(Unchanged, MeetingValue.Line + text));
        Assert.Equal(text, stored["S:Thunderbird: X-CONTINUMAIL-VALUE"]);
        Assert.Equal("IPM.Appointment", stored["001A"]);
    }

    [Fact]
    public void ASeriesThatWasDividedIsOneAgainWithItsValues()
    {
        string days = string.Join(',', Enumerable.Range(1, 2500).Where(i => i % 2 == 1).Select(i => new DateTime(2027, 3, 10, 9, 0, 0).AddDays(i).ToString("yyyyMMdd'T'HHmmss'Z'")));
        var items = 0;
        var back = CalendarLoop.Run(Event("RRULE:FREQ=DAILY;COUNT=5000", "CREATED:20260101T000000Z", "EXDATE:" + days + "," + string.Join(',', Enumerable.Range(2501, 900).Select(i => new DateTime(2027, 3, 10, 9, 0, 0).AddDays(i).ToString("yyyyMMdd'T'HHmmss'Z'"))), Unchanged, Line(Away, Bill, At)), edit: (_, folder) => items = folder.MessageCount);
        Assert.True(items > 1);
        List<MeetingValue> kept = Kept(Assert.Single(back.Events));
        Assert.Equal((1, 1), (kept.Count(v => v.Says(Away)), kept.Count(v => v.Says(Bill))));
    }

    [Fact]
    public void ATimeThatTheImportOftenWritesItselfIsKeptByTheNextExportToo()
    {
        var sent = MeetingValue.Of(Guid.Empty, 0x0039, new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        var (stored, back) = Run(Event("CREATED:20240101T000000Z", Unchanged, Line(sent, At)));
        Assert.Equal("2025-01-02T03:04:05", stored["0039"]);
        Assert.Contains(Kept(back.Events[0]), v => v.Says(sent));
    }

    [Fact]
    public void AFieldOfTheUserIsInTheListOfFieldsAgain()
    {
        var own = MeetingValue.Of(Public, 0, "Blue") with { Name = "Room colour" };
        var list = MeetingValue.Of(C, 0x8540, UserFieldWriter.Definition(["Room colour"]));
        var (stored, back) = Run(Event(Unchanged, "X-OTHER:1", Line(own, list, At)));
        Assert.Equal(("Blue", "Thunderbird: X-OTHER\0Room colour"), (stored["S:Room colour"], stored["fields"]));
        Assert.True(Kept(back.Events[0]).Exists(v => v.Says(own)));
    }

    [Fact]
    public void AChangedDateHasItsOwnValues()
    {
        string date = "BEGIN:VEVENT\nUID:a@example.com\nRECURRENCE-ID:2027031{0}T090000Z\nDTSTART:2027031{0}T110000Z\nDTEND:2027031{0}T120000Z\nSUMMARY:Trip\n" + Unchanged + "\n{1}END:VEVENT\n";
        var hers = MeetingValue.Of(C, 0x8535, "43");
        string series = Line(Away, Bill, At);
        var back = CalendarLoop.Run(Event("RRULE:FREQ=DAILY;COUNT=5", Unchanged, series) + string.Format(date, 1, "") + string.Format(date, 2, series + "\n") + string.Format(date, 3, Line(hers, At) + "\n"));
        Assert.DoesNotContain("occurrence-separate", back.Codes);
        Assert.Equal(4, back.Events.Count);
        List<MeetingValue> On(string? day) => Kept(back.Events.Single(e => e.First("RECURRENCE-ID")?[..8] == day));
        Assert.True(On(null).Exists(v => v.Says(Away)) && On(null).Exists(v => v.Says(Bill)));
        Assert.DoesNotContain(On("20270311"), v => v.Says(Away));
        Assert.Contains(On("20270312"), v => v.Says(Away));
        Assert.DoesNotContain(On("20270313"), v => v.Says(Away));
        Assert.Contains(On("20270313"), v => v.Says(hers));
        Assert.DoesNotContain("Thunderbird", string.Join('\n', back.Events.SelectMany(e => e.Lines)));
    }

    [Theory]
    [InlineData("X-A:b")]
    [InlineData("CREATED:20260101T000000Z")]
    [InlineData("LAST-MODIFIED:20260101T000000Z")]
    [InlineData("CREATED:20260101T000000Z\nLAST-MODIFIED:20260101T000000Z")]
    public void AnUnchangedEventIsKnownAsSuch(string lines)
    {
        bool? same = null;
        CalendarLoop.Run(Event(lines), edit: (file, folder) => { var l = ItemReadback.Stored(folder.GetMessage(0), ItemReadback.Names(file), null, _ => null); same = ItemMark.Read(l.Find(x => x.StartsWith(ItemMark.Key + "="))![(ItemMark.Key.Length + 1)..])!.Sum == ItemMark.SumOf(l); });
        Assert.True(same);
    }

    /// <summary>The PST needs both times. The file says only those that the source had.</summary>
    [Theory]
    [InlineData("X-A:b", "")]
    [InlineData("CREATED:20260101T000000Z", "CREATED:20260101T000000Z")]
    [InlineData("LAST-MODIFIED:20260101T000000Z", "LAST-MODIFIED:20260101T000000Z")]
    [InlineData("CREATED:20260101T000000Z\nLAST-MODIFIED:20260102T000000Z", "CREATED:20260101T000000Z LAST-MODIFIED:20260102T000000Z")]
    public void ATimeThatTheSourceDoesNotSayStaysUnsaid(string lines, string said)
    {
        string date = Event("RRULE:FREQ=DAILY;COUNT=3", lines) + Event("RECURRENCE-ID:20270311T090000Z", "LOCATION:Here");
        foreach (string source in new[] { Event(lines), Event(lines).Replace("VEVENT", "VTODO").Replace("DTEND", "DUE"), date })
        {
            var back = CalendarLoop.Run(source);
            Assert.Equal(said, string.Join(' ', back.Events[0].Lines.Where(l => l.StartsWith("CREATED", StringComparison.Ordinal) || l.StartsWith("LAST-MODIFIED", StringComparison.Ordinal)).Order()));
            if (back.Events.Count > 1) Assert.DoesNotContain(back.Events[1].Lines, l => l.StartsWith("CREATED", StringComparison.Ordinal) || l.StartsWith("LAST-MODIFIED", StringComparison.Ordinal));
        }
        // Somebody changed it in Outlook, so that time is real.
        var changed = CalendarLoop.Run(Event(lines), edit: (_, folder) => { var note = folder.GetMessage(0); note.SourceModified = new DateTime(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc); note.SaveChanges(); });
        Assert.Contains(changed.Events[0].Lines, l => l == "LAST-MODIFIED:20261225T000000Z");
    }
}
