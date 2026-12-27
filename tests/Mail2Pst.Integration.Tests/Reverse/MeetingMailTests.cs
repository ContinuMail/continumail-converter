// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Reverse.Items;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;
using static Mail2Pst.Integration.Tests.Reverse.ReportMailTests;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>
/// Invitations, cancellations and answers, from Thunderbird to a real PST and back. The values are those that Outlook
/// 16 itself stores for the same mail.
/// </summary>
public class MeetingMailTests
{
    private const string Start = "DTSTART:20240312T130000Z\n", End = "DTEND:20240312T140000Z\n";
    private const string Bo = "ATTENDEE;PARTSTAT=NEEDS-ACTION;RSVP=TRUE:mailto:bo@example.org\n";

    private static string Calendar(string method, string more = "", string start = Start, string end = End, string people = Bo) =>
        $"BEGIN:VCALENDAR\nPRODID:-//Example//Synthetic//EN\nVERSION:2.0\nMETHOD:{method}\nBEGIN:VEVENT\nUID:uid-budget@example.com\nDTSTAMP:20240305T090000Z\n{start}{end}" +
        $"SEQUENCE:3\nSUMMARY:Budget meeting\nLOCATION:Room Synthetic 7\nORGANIZER;CN=Anna Example:mailto:anna@example.com\n{people}{more}END:VEVENT\nEND:VCALENDAR\n";

    private const string FromAnna = "From: Anna Example <anna@example.com>\nTo: Bo Example <bo@example.org>\nSubject: Invitation: Budget meeting";
    private const string FromBo = "From: Bo Example <bo@example.org>\nTo: Anna Example <anna@example.com>\nSubject: Accepted: Budget meeting";

    private static string Mail(string method, string calendar) =>
        "Content-Type: multipart/alternative; boundary=\"a1\"\n\n--a1\nContent-Type: text/plain; charset=utf-8\n\nPlease come.\n" +
        "--a1\nContent-Type: text/html; charset=utf-8\n\n<p>Please come.</p>\n" +
        $"--a1\nContent-Type: text/calendar; charset=utf-8; method={method}\n\n{calendar}\n--a1--\n";

    private static PropertyID? Id(MessageObject note, int id, Guid set) => note.File.NameToIDMap.GetIDFromName(new PropertyName((PropertyLongID)id, set));
    private static int? Number(MessageObject note, int id) => Id(note, id, PropertySetGuid.PSETID_Appointment) is { } known ? note.PC.GetInt32Property(known) : null;
    private static DateTime? Time(MessageObject note, int id) => Id(note, id, PropertySetGuid.PSETID_Appointment) is { } known ? note.PC.GetDateTimeProperty(known) : null;

    [Fact]
    public void MeetingRequest_IsAMeeting()
    {
        string calendar = Calendar("REQUEST");
        RoundTripFrom(FromAnna, null, Mail("REQUEST", calendar), note =>
        {
            Assert.Equal("IPM.Schedule.Meeting.Request", Value(note, 0x001A));
            Assert.Empty(Files(note));
            Assert.Equal(new DateTime(2024, 3, 12, 13, 0, 0), Time(note, 0x820D));
            Assert.Equal(new DateTime(2024, 3, 12, 14, 0, 0), Time(note, 0x820E));
            Assert.Equal("Room Synthetic 7", note.PC.GetStringProperty(Id(note, 0x8208, PropertySetGuid.PSETID_Appointment)!.Value));
            Assert.Equal(3, Number(note, 0x8201));     // the version of the invitation
            Assert.Equal(3, Number(note, 0x8217));     // a meeting that was received
            Assert.Equal(1, Number(note, 0x8205));     // tentative until it is answered
            Assert.Equal(2, Number(note, 0x8224));     // busy afterwards
            Assert.Equal(5, Number(note, 0x8218));     // not answered

            byte[] id = note.PC.GetBytesProperty(Id(note, 0x0003, PropertySetGuid.PSETID_Meeting)!.Value);
            Assert.Equal(75, id.Length);
            Assert.EndsWith("vCal-Uid\u0001\0\0\0uid-budget@example.com\0", Encoding.Latin1.GetString(id));
        }, "method=REQUEST\n\n" + calendar);
    }

    [Theory]
    [InlineData("REQUEST", "", "IPM.Schedule.Meeting.Request")]
    [InlineData("CANCEL", "STATUS:CANCELLED\n", "IPM.Schedule.Meeting.Canceled")]
    [InlineData("REPLY", "ACCEPTED", "IPM.Schedule.Meeting.Resp.Pos")]
    [InlineData("REPLY", "TENTATIVE", "IPM.Schedule.Meeting.Resp.Tent")]
    [InlineData("REPLY", "DECLINED", "IPM.Schedule.Meeting.Resp.Neg")]
    public void Answer_KeepsItsKind(string method, string what, string type)
    {
        string calendar = method == "REPLY" ? Calendar(method, people: $"ATTENDEE;PARTSTAT={what}:mailto:bo@example.org\n") : Calendar(method, what);
        RoundTripFrom(method == "REPLY" ? FromBo : FromAnna, null, Mail(method, calendar), note =>
        {
            Assert.Equal(type, Value(note, 0x001A));
            // Outlook has one time for what the organiser wrote and another one for what a guest wrote.
            DateTime? Written(int id) => Id(note, id, PropertySetGuid.PSETID_Meeting) is { } known ? note.PC.GetDateTimeProperty(known) : null;
            Assert.Equal(new DateTime(2024, 3, 5, 9, 0, 0), Written(method == "REPLY" ? 0x0001 : 0x001A));
            Assert.Null(Written(method == "REPLY" ? 0x001A : 0x0001));
        }, $"method={method}\n\n" + calendar);
    }

    // What Outlook has no place for must not get lost. Then the mail stays as it is, with the calendar as a file.
    [Theory]
    [InlineData("DTSTART;TZID=Nowhere/Unknown:20240312T130000\n", "")]
    [InlineData("DTSTART:20240312T130000\n", "")]
    [InlineData("DTSTART:someday\n", "")]
    [InlineData(Start, "BEGIN:VEVENT\n")]
    public void MeetingThatCannotBeExact_StaysAMailWithAFile(string start, string more)
    {
        string calendar = Calendar("REQUEST", more, start);
        RoundTripFrom(FromAnna, "invitation", Mail("REQUEST", calendar), note =>
        {
            Assert.Equal("IPM.Note", Value(note, 0x001A));
            Assert.Single(Files(note));
            Assert.Equal(calendar.TrimEnd(), Encoding.UTF8.GetString(note.GetAttachmentObject(0).PC.GetBytesProperty(PropertyID.PidTagAttachData)).ReplaceLineEndings("\n").TrimEnd());
        });
    }

    /// <summary>A line that says nothing about the meeting is no obstacle, and it comes back, also when Outlook changed the time.</summary>
    [Theory]
    [InlineData("X-APPLE-CREATOR-IDENTITY:com.apple.mobilecal")]
    [InlineData("X-APPLE-CREATOR-TEAM-IDENTITY:0000000000")]
    [InlineData("X-ENTOURAGE_UUID:C5F5B0E4-0000-4000-8000-000000000001")]
    [InlineData("X-MOZ-GENERATION:4")]
    [InlineData("X-MOZ-RECEIVED-DTSTAMP:20240304T090000Z")]
    [InlineData("X-MOZ-RECEIVED-SEQUENCE:2")]
    public void LineThatSaysNothing_IsNoObstacle(string line)
    {
        Assert.Contains(line[..line.IndexOf(':')], Core.Parsing.Mime.MeetingForm.Harmless.Keys);
        Assert.Equal(6, Core.Parsing.Mime.MeetingForm.Harmless.Count);      // a new one needs a row here
        string calendar = Calendar("REQUEST", line + "\n");
        RoundTripFrom(FromAnna, null, Mail("REQUEST", calendar), note => { Assert.Equal("IPM.Schedule.Meeting.Request", Value(note, 0x001A)); Assert.Empty(Files(note)); }, "method=REQUEST\n\n" + calendar);
        InFolder(dir =>
        {
            string pst = Convert(dir, Mail("REQUEST", calendar), FromAnna);
            Open(pst, FileAccess.ReadWrite, note => Move(note, new DateTime(2024, 3, 12, 15, 0, 0), new DateTime(2024, 3, 12, 16, 0, 0)));
            string text = File.ReadAllText(Assert.Single(new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false).MboxFiles)).ReplaceLineEndings("\n").Replace("\n ", "");
            Assert.Contains("DTSTART:20240312T150000Z", text);
            Assert.Contains(line, text);
        });
    }

    /// <summary>What a guest can see, or what changes the meeting, and what nobody knows.</summary>
    [Theory]
    [InlineData("X-EXAMPLE-UNKNOWN:1")]
    [InlineData("X-MOZ-GENERATION;X-EXAMPLE=1:4")]
    [InlineData("X-MOZ-GENERATIONS:4")]
    [InlineData("X-APPLE-TRAVEL-ADVISORY-BEHAVIOR:AUTOMATIC")]
    [InlineData("X-APPLE-TRAVEL-DURATION;VALUE=DURATION:PT30M")]
    [InlineData("X-APPLE-STRUCTURED-LOCATION;VALUE=URI:geo:55.0,12.0")]
    [InlineData("X-GOOGLE-CONFERENCE:https://meet.example.com/a")]
    [InlineData("X-MICROSOFT-LOCATIONS:[]")]
    [InlineData("X-MICROSOFT-ISRESPONSEREQUESTED:FALSE")]
    [InlineData("X-MOZ-SEND-INVITATIONS:TRUE")]
    public void LineThatSaysSomething_KeepsTheFile(string line)
    {
        string calendar = Calendar("REQUEST", line + "\n");
        RoundTripFrom(FromAnna, "invitation", Mail("REQUEST", calendar), note => { Assert.Equal("IPM.Note", Value(note, 0x001A)); Assert.Single(Files(note)); });
    }

    /// <summary>Thunderbird counts for each date how often it was saved.</summary>
    [Fact]
    public void LineThatSaysNothing_CanDifferOnADate()
    {
        const string date = "UID:uid-budget@example.com\nDTSTAMP:20240305T090000Z\nSEQUENCE:3\nSUMMARY:Budget meeting\nLOCATION:Room Synthetic 7\nORGANIZER;CN=Anna Example:mailto:anna@example.com\n" + Bo;
        string Two(string line) => Calendar("REQUEST", "RRULE:FREQ=DAILY;COUNT=3\nX-MOZ-GENERATION:4\nEND:VEVENT\nBEGIN:VEVENT\n" + date + "RECURRENCE-ID:20240313T130000Z\nDTSTART:20240313T150000Z\nDTEND:20240313T160000Z\n" + line);
        RoundTripFrom(FromAnna, null, Mail("REQUEST", Two("X-MOZ-GENERATION:7\n")), note => Assert.Equal("IPM.Schedule.Meeting.Request", Value(note, 0x001A)), "X-MOZ-GENERATION:7");
        RoundTripFrom(FromAnna, "invitation", Mail("REQUEST", Two("X-EXAMPLE-UNKNOWN:7\n")), note => Assert.Equal("IPM.Note", Value(note, 0x001A)));
    }

    // Outlook has each time twice, and the length.
    private static void Move(Note note, DateTime start, DateTime end)
    {
        foreach (var (id, time) in new[] { (Id(note, 0x820D, PropertySetGuid.PSETID_Appointment)!.Value, start), (Id(note, 0x820E, PropertySetGuid.PSETID_Appointment)!.Value, end), ((PropertyID)0x0060, start), ((PropertyID)0x0061, end) })
            note.PC.SetDateTimeProperty(id, DateTime.SpecifyKind(time, DateTimeKind.Utc));
        note.PC.SetInt32Property(Id(note, 0x8213, PropertySetGuid.PSETID_Appointment)!.Value, (int)(end - start).TotalMinutes);
    }

    // One test for each value that the calendar text also has.
    [Theory]
    [InlineData("start", "DTSTART:20240312T120000Z", true)]
    [InlineData("end", "DTEND:20240312T150000Z", true)]
    [InlineData("place", "LOCATION:Another room", true)]
    [InlineData("version", "SEQUENCE:4", true)]
    [InlineData("all day", null, false)]
    [InlineData("series", null, false)]
    [InlineData("id", "UID:0000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000", true)]
    [InlineData("kind", "METHOD:CANCEL", false)]
    [InlineData("subject", "SUMMARY:Another title", true)]
    [InlineData("organiser", "mailto:carl@example.net", true)]
    [InlineData("guest", "RSVP=TRUE:mailto:carl@example.net", true)]
    public void EditedMeeting_HasTheNewValueAndNotTheOldText(string what, string? now, bool whole) => InFolder(dir =>
    {
        string pst = Convert(dir, Mail("REQUEST", Calendar("REQUEST")), FromAnna);
        Open(pst, FileAccess.ReadWrite, note =>
        {
            PropertyID Of(int id, Guid? set = null) => Id(note, id, set ?? PropertySetGuid.PSETID_Appointment)!.Value;
            switch (what)
            {
                case "start": Move(note, new DateTime(2024, 3, 12, 12, 0, 0), new DateTime(2024, 3, 12, 14, 0, 0)); break;
                case "end": Move(note, new DateTime(2024, 3, 12, 13, 0, 0), new DateTime(2024, 3, 12, 15, 0, 0)); break;
                case "place": note.PC.SetStringProperty(Of(0x8208), "Another room"); note.PC.SetStringProperty(Of(0x0002, PropertySetGuid.PSETID_Meeting), "Another room"); break;
                case "version": note.PC.SetInt32Property(Of(0x8201), 4); break;
                case "all day": note.PC.SetBooleanProperty(Of(0x8215), true); break;
                case "series": note.PC.SetBooleanProperty(Of(0x8223), true); break;
                case "id": note.PC.SetBytesProperty(Of(0x0003, PropertySetGuid.PSETID_Meeting), new byte[56]); break;
                case "kind": note.PC.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.Schedule.Meeting.Canceled"); break;
                case "subject": note.PC.SetStringProperty(PropertyID.PidTagSubject, "Another title"); break;
                case "organiser": note.PC.SetStringProperty(PropertyID.PidTagSentRepresentingEmailAddress, "carl@example.net"); break;
                case "guest": note.AddRecipients([new MessageRecipient("Carl", "carl@example.net", false, RecipientType.To)]); break;
            }
        });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        string text = File.ReadAllText(Assert.Single(report.MboxFiles));
        Assert.DoesNotContain("-//Example//Synthetic//EN", text);
        if (now is null) Assert.DoesNotContain("BEGIN:VCALENDAR", text);   // it would say something wrong
        else Assert.Contains(now, text.ReplaceLineEndings("\n").Replace("\n ", ""));
        Assert.Contains("Please come.", text);
        Assert.Equal(!whole, report.Issues.Any(i => i.Code == (now is null ? "special-item-partial" : "meeting-values-kept")));
        Assert.DoesNotContain(report.Issues, i => i.Code == "readback-mismatch");
    });

    // Outlook lists who called the meeting among the people, and Exchange gives an address of its own.
    [Theory]
    [InlineData("REPLY", true)]
    [InlineData("REPLY", false)]
    [InlineData("REQUEST", true)]
    [InlineData("REQUEST", false)]
    public void Organiser_IsWhomOutlookMarks(string method, bool exchange) => InFolder(dir =>
    {
        bool reply = method == "REPLY";
        string pst = Convert(dir, Mail(method, reply ? Calendar(method, people: "ATTENDEE;PARTSTAT=ACCEPTED:mailto:bo@example.org\n") : Calendar(method)), reply ? FromBo : FromAnna);
        Open(pst, FileAccess.ReadWrite, note =>
        {
            note.AddRecipients([new MessageRecipient("Olga Organiser", exchange ? "/o=Example/cn=olga" : "olga@example.com", true, RecipientType.To)]);
            if (!exchange) return;
            var table = note.RecipientsTable;
            table.AddPropertyColumnIfNotExist((PropertyID)0x39FE, PropertyTypeName.PtypString);
            int row = Enumerable.Range(0, note.RecipientCount).Single(r => table.GetStringProperty(r, PropertyID.PidTagDisplayName) == "Olga Organiser");
            table.SetStringProperty(row, PropertyID.PidTagAddressType, "EX");
            table.SetStringProperty(row, (PropertyID)0x39FE, "olga@example.com");
        });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        string text = File.ReadAllText(Assert.Single(report.MboxFiles)).ReplaceLineEndings("\n").Replace("\n ", "");
        Assert.Contains("ORGANIZER;CN=\"Olga Organiser\":mailto:olga@example.com\n", text);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, "\nATTENDEE"));
        Assert.Contains(reply ? "\nTo: Anna Example <anna@example.com>\n" : "\nTo: Bo Example <bo@example.org>\n", text);   // the mail did not go to Olga
        Assert.DoesNotContain(report.Issues, i => i.Code is "content-changed" or "special-item-partial");
    });

    // Central European Time as Outlook stores it. The two clocks change on the last Sunday of March and October.
    private static byte[] Zone(string name, int minutes = -60, bool summer = true)
    {
        var rule = new TimeZoneRuleStructure { TZRuleFlags = (TimeZoneRuleFlags)2, wYear = 2024, lBias = minutes, lDaylightBias = summer ? -60 : 0 };
        if (summer)
        {
            rule.stStandardDate.wMonth = 10; rule.stStandardDate.wDay = 5; rule.stStandardDate.wHour = 3;
            rule.stDaylightDate.wMonth = 3; rule.stDaylightDate.wDay = 5; rule.stDaylightDate.wHour = 2;
        }
        return new TimeZoneDefinitionStructure { KeyName = name, TZRules = [rule] }.GetBytes();
    }

    private static void Bytes(MessageObject note, int id, byte[] value) => note.PC.SetBytesProperty(note.File.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, PropertySetGuid.PSETID_Appointment)), value);

    private const string Paris = "BEGIN:VTIMEZONE\nTZID:Romance Standard Time\nBEGIN:STANDARD\nDTSTART:16010101T030000\nTZOFFSETFROM:+0200\nTZOFFSETTO:+0100\nRRULE:FREQ=YEARLY;BYDAY=-1SU;BYMONTH=10\nEND:STANDARD\n" +
        "BEGIN:DAYLIGHT\nDTSTART:16010101T020000\nTZOFFSETFROM:+0100\nTZOFFSETTO:+0200\nRRULE:FREQ=YEARLY;BYDAY=-1SU;BYMONTH=3\nEND:DAYLIGHT\nEND:VTIMEZONE\n";

    private static (string Text, string[] Codes) Exported(string dir, Action<Note> change)
    {
        string pst = Convert(dir, Mail("REQUEST", Calendar("REQUEST")), FromAnna);
        Open(pst, FileAccess.ReadWrite, change);
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        return (File.ReadAllText(Assert.Single(report.MboxFiles)).ReplaceLineEndings("\n").Replace("\n ", ""), report.Issues.Select(i => i.Code).ToArray());
    }

    [Fact]
    public void ZoneOfOutlook_IsInTheCalendarText() => InFolder(dir =>
    {
        var (text, codes) = Exported(dir, note => { Bytes(note, 0x825E, Zone("Romance Standard Time")); Bytes(note, 0x825F, Zone("Romance Standard Time")); });
        Assert.Contains(Paris, text);
        Assert.Contains("\nDTSTART;TZID=\"Romance Standard Time\":20240312T140000\nDTEND;TZID=\"Romance Standard Time\":20240312T150000\n", text);
        Assert.Empty(codes);
    });

    /// <summary>
    /// After a restart Thunderbird (162 and ESR 153) shows an accepted meeting an hour wrong near a change of the clock. In UTC it is right when the clock of this computer
    /// does not change then. Else no form is, and the report says so. Not for a meeting that is over.
    /// </summary>
    [Theory]
    [InlineData("Europe/Paris", "2040-03-25T01:00", "DTSTART;TZID=\"Romance Standard Time\":20400325T030000", "invitation-near-clock-change")]
    [InlineData("Europe/Paris", "2040-10-28T00:00", "DTSTART:20401028T000000Z", "meeting-values-kept")]     // the first of two equal hours
    [InlineData("Asia/Tokyo", "2040-03-25T01:00", "DTSTART:20400325T010000Z", "meeting-values-kept")]
    [InlineData("Europe/Paris", "2040-03-25T04:00", "DTSTART;TZID=\"Romance Standard Time\":20400325T060000", null)]
    [InlineData("Europe/Paris", "2019-03-31T01:00", "DTSTART;TZID=\"Romance Standard Time\":20190331T030000", null)]
    public void InvitationNearAChangeOfTheClock_IsRightOrReported(string here, string start, string line, string? code) => InFolder(dir =>
    {
        ItemZone.Here = ItemZone.OfRow(here)!;
        DateTime at = DateTime.SpecifyKind(DateTime.Parse(start, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);
        var (text, codes) = Exported(dir, note =>
        {
            Bytes(note, 0x825E, Zone("Romance Standard Time")); Bytes(note, 0x825F, Zone("Romance Standard Time"));
            foreach (var (id, time) in new[] { (0x820D, at), (0x820E, at.AddMinutes(30)) }) note.PC.SetDateTimeProperty(note.File.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, PropertySetGuid.PSETID_Appointment)), time);
            note.PC.SetInt32Property(note.File.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x8213, PropertySetGuid.PSETID_Appointment)), 30);
            note.PC.SetDateTimeProperty((PropertyID)0x0060, at); note.PC.SetDateTimeProperty((PropertyID)0x0061, at.AddMinutes(30));
        });
        Assert.Contains("\n" + line + "\n", text);
        Assert.Equal(code is null ? [] : [code], codes);
        if (code != "meeting-values-kept") return;
        string mbox = Assert.Single(Directory.GetFiles(Path.Combine(dir, "out"), "*", SearchOption.AllDirectories), f => File.ReadAllText(f).Contains("BEGIN:VCALENDAR"));
        Open(Again(dir, mbox), FileAccess.Read, note => Assert.Equal(Zone("Romance Standard Time"), note.PC.GetBytesProperty(Id(note, 0x825E, PropertySetGuid.PSETID_Appointment)!.Value)));
    });

    /// <summary>Zero is only the same as nothing where a document says so. The time of day of a series is midnight, and it comes back.</summary>
    [Theory]
    [InlineData(0x8259, false, false)]     // nobody proposed another time
    [InlineData(0x000E, true, true)]       // the hour at which it begins
    [InlineData(0x8245, false, true)]      // no document has it
    public void ZeroInAMeeting_IsKept(int id, bool shared, bool kept) => InFolder(dir =>
    {
        Guid set = shared ? PropertySetGuid.PSETID_Meeting : PropertySetGuid.PSETID_Appointment;
        var (text, codes) = Exported(dir, note =>
        {
            note.PC.SetInt32Property(note.File.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, set)), 0);
            note.PC.RemoveProperty((PropertyID)PropertyNameToIDMap.ResolveStringNamedProperty(note.File, 2, MeetingWriter.Mark)!.Value);      // as if Outlook had received it
        });
        Assert.Equal(kept, text.Contains($"/{id:X4}/0003/AAAAAA==\n", StringComparison.Ordinal));
        Assert.Equal(kept ? ["meeting-values-kept"] : [], codes);
        if (!kept) return;
        string mbox = Assert.Single(Directory.GetFiles(Path.Combine(dir, "out"), "*", SearchOption.AllDirectories), f => File.ReadAllText(f).Contains("BEGIN:VCALENDAR"));
        Open(Again(dir, mbox), FileAccess.Read, note => Assert.Equal(0, note.PC.GetInt32Property(Id(note, id, set)!.Value)));
    });

    [Fact]
    public void TwoZones_AreBothInTheCalendarText() => InFolder(dir =>
    {
        var (text, codes) = Exported(dir, note => { Bytes(note, 0x825E, Zone("Romance Standard Time")); Bytes(note, 0x825F, Zone("India Standard Time", -330, summer: false)); });
        Assert.Contains(Paris + "BEGIN:VTIMEZONE\nTZID:India Standard Time\nBEGIN:STANDARD\nDTSTART:16010101T000000\nTZOFFSETFROM:+0530\nTZOFFSETTO:+0530\nEND:STANDARD\nEND:VTIMEZONE\n", text);
        Assert.Contains("\nDTSTART;TZID=\"Romance Standard Time\":20240312T140000\nDTEND;TZID=\"India Standard Time\":20240312T193000\n", text);
        Assert.Empty(codes);
    });

    private static readonly System.Text.Json.JsonElement Invited = System.Text.Json.JsonDocument.Parse(typeof(MeetingMailTests).Assembly.GetManifestResourceStream("OutlookInvitedSeries.json")!).RootElement.GetProperty("cases");
    public static TheoryData<string> InvitedNames() => new(Invited.EnumerateObject().Select(c => c.Name));

    /// <summary>A series of another program has the values that Outlook 16 itself stores for the same text.</summary>
    [Theory]
    [MemberData(nameof(InvitedNames))]
    public void SeriesOfAnotherProgram_IsWhatOutlookMakesOfIt(string name) => InFolder(dir =>
    {
        var outlook = Invited.GetProperty(name);
        string Of(string what) => outlook.GetProperty(what).GetString()!;
        if (name == "days" && TimeZoneInfo.Local.Id is not ("Romance Standard Time" or "Europe/Copenhagen")) return;     // the days are those of this computer
        string calendar = Calendar("REQUEST", Of("rule") + "\n", Of("start") + "\n", Of("end") + "\n");
        if (name is not ("utc" or "days")) calendar = In(Copenhagen, calendar);
        string pst = Convert(dir, Mail("REQUEST", calendar), FromAnna);
        Open(pst, FileAccess.Read, note =>
        {
            Assert.Equal("IPM.Schedule.Meeting.Request", Value(note, 0x001A));
            Assert.Empty(Files(note));
            PropertyID Own(int id) => Id(note, id, PropertySetGuid.PSETID_Appointment)!.Value;
            foreach (int id in new[] { 0x8216, 0x8233 }) Assert.Equal(Of($"{id:X4}"), System.Convert.ToHexString(note.PC.GetBytesProperty(Own(id))));
            foreach (int id in new[] { 0x8235, 0x8236 }) Assert.Equal(Of($"{id:X4}"), System.Convert.ToHexString(BitConverter.GetBytes(note.PC.GetDateTimeProperty(Own(id))!.Value.ToFileTimeUtc())));
            if (name != "days")
            {
                // Without a description Outlook writes that there is none, and the name of the zone is a better one.
                Assert.Equal(Of("8234"), note.PC.GetStringProperty(Own(0x8234)));
                Assert.Equal(Of("8260"), System.Convert.ToHexString(note.PC.GetBytesProperty(Own(0x8260))));
            }
            Assert.True(note.PC.GetBooleanProperty(Own(0x8223)));
            Assert.Equal(outlook.TryGetProperty("825E", out _), Id(note, 0x825E, PropertySetGuid.PSETID_Appointment) is { } zone && note.PC.GetBytesProperty(zone) is not null);
        });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Empty(report.Issues.Select(i => i.Code));
        Assert.Equal(calendar[..^"END:VCALENDAR\n".Length], CalendarOf(Assert.Single(report.MboxFiles)));

        // Another place: the text is made anew. It is still this series, and Outlook gets the same one again.
        Open(pst, FileAccess.ReadWrite, note => { foreach (var (id, set) in new[] { (0x8208, PropertySetGuid.PSETID_Appointment), (0x0002, PropertySetGuid.PSETID_Meeting) }) note.PC.SetStringProperty(Id(note, id, set)!.Value, "Room 9"); });
        report = new PstExportRunner().Run(pst, Path.Combine(dir, "out2"), false);
        Assert.Equal(["meeting-values-kept"], report.Issues.Select(i => i.Code));
        string text = CalendarOf(Assert.Single(report.MboxFiles)).Replace("\n ", "");
        Assert.Contains("LOCATION:Room 9\n", text);
        Assert.Contains("\nRRULE:FREQ=", text);
        if (name == "daily") Assert.Contains("\nEXDATE;TZID=\"Europe/Copenhagen\":20270316T140000\n", text);
        MailMessage again = Assert.Single(new MboxParser().Parse(report.MboxFiles[0])).Message!;
        Assert.Equal(Of("8216"), System.Convert.ToHexString(again.Meeting!.Beside.Single(v => v.Id == 0x8216).Data));
    });

    /// <summary>Outlook 16 gives the dates of whole days a zone without a name. The rules are those of the meeting.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WholeDaysOfASeries_HaveAZoneWithoutName(bool otherRules) => InFolder(dir =>
    {
        var outlook = Invited.GetProperty("days");
        byte[] Of(string what) => System.Convert.FromHexString(outlook.GetProperty(what).GetString()!);
        var (text, codes) = Exported(dir, note =>
        {
            byte[] dates = Of("8260");
            if (otherRules) dates[^44] ^= 1;      // the offset
            Bytes(note, 0x825E, Of("825E")); Bytes(note, 0x825F, Of("825E")); Bytes(note, 0x8260, dates); Bytes(note, 0x8216, Of("8216")); Bytes(note, 0x8233, Of("8233"));
            var own = PropertySetGuid.PSETID_Appointment;
            foreach (int id in new[] { 0x8215, 0x8223 }) note.PC.SetBooleanProperty(note.File.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, own)), true);
            note.PC.SetBooleanProperty(note.File.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x0005, PropertySetGuid.PSETID_Meeting)), true);
            Move(note, new DateTime(2027, 3, 11, 23, 0, 0, DateTimeKind.Utc), new DateTime(2027, 3, 12, 23, 0, 0, DateTimeKind.Utc));
        });
        Assert.Equal([otherRules ? "special-item-partial" : "meeting-values-kept"], codes);
        if (otherRules) Assert.DoesNotContain("RRULE:FREQ=WEEKLY", text);
        else Assert.Contains("\nDTSTART;VALUE=DATE:20270312\nDTEND;VALUE=DATE:20270313\nRRULE:FREQ=WEEKLY;BYDAY=FR;COUNT=5\n", text);
    });

    private static readonly System.Text.Json.JsonElement OneDates = System.Text.Json.JsonDocument.Parse(typeof(MeetingMailTests).Assembly.GetManifestResourceStream("OutlookInvitedSeries.json")!).RootElement.GetProperty("dates");
    public static TheoryData<string> OneDateNames() => new(OneDates.EnumerateObject().Select(c => c.Name));

    /// <summary>One date of a series of another program has the values that Outlook 16 itself stores for the same text.</summary>
    [Theory]
    [MemberData(nameof(OneDateNames))]
    public void OneDateOfAnotherProgram_IsWhatOutlookMakesOfIt(string name) => InFolder(dir =>
    {
        string Of(string what) => OneDates.GetProperty(name).GetProperty(what).GetString()!;
        if (name == "dateday" && TimeZoneInfo.Local.Id is not ("Romance Standard Time" or "Europe/Copenhagen")) return;     // the days are those of this computer
        string method = name switch { "datecancel" => "CANCEL", "datereply" => "REPLY", _ => "REQUEST" };
        string calendar = Calendar(method, Of("replaces") + "\n" + (method == "CANCEL" ? "STATUS:CANCELLED\n" : ""), Of("start") + "\n", Of("end") + "\n", method == "REPLY" ? Bo.Replace("NEEDS-ACTION", "ACCEPTED").Replace(";RSVP=TRUE", "") : Bo);
        if (calendar.Contains("TZID=")) calendar = In(Copenhagen, calendar);
        string pst = Convert(dir, Mail(method, calendar), method == "REPLY" ? FromBo : FromAnna);
        Open(pst, FileAccess.Read, note =>
        {
            Assert.Equal("IPM.Schedule.Meeting." + method switch { "CANCEL" => "Canceled", "REPLY" => "Resp.Pos", _ => "Request" }, Value(note, 0x001A));
            Assert.Empty(Files(note));
            PropertyID Own(int id) => Id(note, id, PropertySetGuid.PSETID_Appointment)!.Value;
            foreach (int id in new[] { 0x820D, 0x820E, 0x8228 }) Assert.Equal(Of($"{id:X4}"), System.Convert.ToHexString(BitConverter.GetBytes(note.PC.GetDateTimeProperty(Own(id))!.Value.ToFileTimeUtc())));
            Assert.Equal(Of("day"), System.Convert.ToHexString(note.PC.GetBytesProperty(Id(note, 0x0003, PropertySetGuid.PSETID_Meeting)!.Value)[16..20]));
            Assert.Equal("00000000", System.Convert.ToHexString(note.PC.GetBytesProperty(Id(note, 0x0023, PropertySetGuid.PSETID_Meeting)!.Value)[16..20]));
            foreach (int id in new[] { 0x0005, 0x000A }) Assert.True(note.PC.GetBooleanProperty(Id(note, id, PropertySetGuid.PSETID_Meeting)!.Value));
            Assert.False(note.PC.GetBooleanProperty(Own(0x8223)));
        });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Empty(report.Issues.Select(i => i.Code));
        Assert.Equal(calendar[..^"END:VCALENDAR\n".Length], CalendarOf(Assert.Single(report.MboxFiles)));

        // The text that is made anew names the same date, and gives the same meeting.
        Open(pst, FileAccess.ReadWrite, note => note.PC.SetStringProperty(PropertyID.PidTagInternetMessageId, "<other@example.com>"));
        report = new PstExportRunner().Run(pst, Path.Combine(dir, "edited"), false);
        Assert.All(report.Issues, i => Assert.Equal("meeting-values-kept", i.Code));
        string line = Of("replaces").Replace(";TZID=Europe/Copenhagen", ";TZID=\"Europe/Copenhagen\"");
        Assert.Contains("\n" + line + "\n", CalendarOf(Assert.Single(report.MboxFiles)));
        string second = Again(dir, Assert.Single(report.MboxFiles));
        Open(pst, FileAccess.Read, one => Open(second, FileAccess.Read, two =>
        {
            foreach (int id in new[] { 0x820D, 0x820E, 0x8228 }) Assert.Equal(Time(one, id), Time(two, id));
            Assert.Equal(one.PC.GetBytesProperty(Id(one, 0x0003, PropertySetGuid.PSETID_Meeting)!.Value), two.PC.GetBytesProperty(Id(two, 0x0003, PropertySetGuid.PSETID_Meeting)!.Value));
        }));
    });

    /// <summary>An update says what each guest answered before. Outlook has that beside the guest (PidTagRecipientTrackStatus).</summary>
    [Theory]
    [InlineData("REQUEST", "ACCEPTED", 3)]
    [InlineData("REQUEST", "TENTATIVE", 2)]
    [InlineData("REQUEST", "DECLINED", 4)]
    [InlineData("REQUEST", "NEEDS-ACTION", 0)]
    [InlineData("CANCEL", "ACCEPTED", 3)]
    public void WhatAGuestAnsweredBefore_IsBesideTheGuest(string method, string answer, int stored) => InFolder(dir =>
    {
        string more = method == "CANCEL" ? "STATUS:CANCELLED\n" : "", calendar = Calendar(method, more, people: Bo + "ATTENDEE;CN=Cy Example;ROLE=OPT-PARTICIPANT;PARTSTAT=" + answer + ";RSVP=TRUE:mailto:cy@example.org\n");
        string pst = Convert(dir, Mail(method, calendar), FromAnna.Replace("\nSubject", "\nCc: Cy Example <cy@example.org>\nSubject"));
        Open(pst, FileAccess.ReadWrite, note =>
        {
            Assert.StartsWith("IPM.Schedule.Meeting.", Value(note, 0x001A));
            Assert.Equal([0, stored], Enumerable.Range(0, 2).Select(i => note.RecipientsTable.GetInt32Property(i, (PropertyID)0x5FFF) ?? 0));
            note.PC.SetStringProperty(PropertyID.PidTagInternetMessageId, "<other@example.com>");      // so that the text is made anew
        });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.All(report.Issues, i => Assert.Equal("meeting-values-kept", i.Code));
        Assert.Contains("\nATTENDEE;CN=\"Cy Example\";ROLE=OPT-PARTICIPANT;PARTSTAT=" + answer + ";RSVP=TRUE:mailto:cy@example.org\n", CalendarOf(Assert.Single(report.MboxFiles)).Replace("\n ", ""));
        Open(Again(dir, Assert.Single(report.MboxFiles)), FileAccess.Read, note => Assert.Equal([0, stored], Enumerable.Range(0, 2).Select(i => note.RecipientsTable.GetInt32Property(i, (PropertyID)0x5FFF) ?? 0)));
    });

    /// <summary>Google lists who calls the meeting as a guest who has accepted, also in a cancellation.</summary>
    [Fact]
    public void CancellationThatListsTheOrganiser_IsOne()
    {
        string calendar = Calendar("CANCEL", "STATUS:CANCELLED\n", people: Guests[..(Guests.IndexOf('\n') + 1)] + Bo);
        RoundTripFrom(FromAnna, null, Mail("CANCEL", calendar), note => { Assert.Equal("IPM.Schedule.Meeting.Canceled", Value(note, 0x001A)); Assert.Empty(Files(note)); });
    }

    /// <summary>"The organiser" and "no answer yet" are no answers (MS-OXOCAL 2.2.4.10.2).</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(77)]
    public void StateOfAGuestThatIsNoAnswer_IsNone(int state) => InFolder(dir =>
    {
        var (text, codes) = Exported(dir, note =>
        {
            note.RecipientsTable.SetInt32Property(0, (PropertyID)0x5FFF, state);
            note.RecipientsTable.SaveChanges(note.SubnodeBTree, new NodeID((uint)InternalNodeName.NID_RECIPIENT_TABLE));
        });
        Assert.Contains(";PARTSTAT=NEEDS-ACTION", text);
        Assert.Empty(codes);
    });

    /// <summary>Outlook would look for another date than the one that is meant.</summary>
    [Theory]
    [InlineData("the day in UTC is another one", "RECURRENCE-ID:20240311T233000Z\n")]
    [InlineData("a day of a meeting with a time", "RECURRENCE-ID;VALUE=DATE:20240312\n")]
    [InlineData("this and all later ones", "RECURRENCE-ID;RANGE=THISANDFUTURE:20240312T130000Z\n")]
    [InlineData("a series too", "RECURRENCE-ID;TZID=Europe/Copenhagen:20240312T140000\nRRULE:FREQ=DAILY;COUNT=3\n")]
    public void OneDateThatOutlookWouldNotFind_KeepsTheFile(string what, string line)
    {
        string calendar = In(Copenhagen, Calendar("REQUEST", line, "DTSTART;TZID=Europe/Copenhagen:20240313T140000\n", "DTEND;TZID=Europe/Copenhagen:20240313T150000\n"));
        _ = what;
        RoundTripFrom(FromAnna, "invitation", Mail("REQUEST", calendar), note => { Assert.Equal("IPM.Note", Value(note, 0x001A)); Assert.Single(Files(note)); });
    }

    /// <summary>What Outlook would not show, or would show in another way, keeps the file.</summary>
    [Theory]
    [InlineData("a zone that no time has")]
    [InlineData("a day and a time")]
    [InlineData("a reminder of a cancelled meeting")]
    [InlineData("the organiser is a receiver")]
    [InlineData("a series that ends in another zone")]
    [InlineData("a guest who sends somebody else")]
    [InlineData("a NUL in the title")]
    public void PartThatOutlookWouldNotShow_KeepsTheFile(string what)
    {
        const string zoned = "DTEND;TZID=Europe/Copenhagen:20240313T150000\n";
        string calendar = what switch
        {
            "a zone that no time has" => In(Kolkata, Calendar("REQUEST")),
            "a day and a time" => In(Copenhagen, Calendar("REQUEST", start: "DTSTART;VALUE=DATE:20240312\n", end: zoned)),
            "the organiser is a receiver" => Calendar("REQUEST", people: Guests),
            "a NUL in the title" => Calendar("REQUEST").Replace("SUMMARY:", "SUMMARY:A\0"),
            "a guest who sends somebody else" => Calendar("REQUEST", people: Bo.Replace("NEEDS-ACTION", "DELEGATED")),
            "a series that ends in another zone" => In(Copenhagen + Kolkata, Calendar("REQUEST", "RRULE:FREQ=DAILY;COUNT=3\n", "DTSTART;TZID=Europe/Copenhagen:20240312T140000\n", "DTEND;TZID=Asia/Kolkata:20240312T193000\n")),
            _ => Calendar("CANCEL", Alarm(";RELATED=START:-PT15M") + "STATUS:CANCELLED\n"),
        };
        RoundTripFrom(what.StartsWith("the organiser") ? FromAnna.Replace("To: ", "To: Anna Example <anna@example.com>, ") : FromAnna, "invitation", Mail(what.EndsWith("cancelled meeting") ? "CANCEL" : "REQUEST", calendar), note => { Assert.Equal("IPM.Note", Value(note, 0x001A)); Assert.Single(Files(note)); });
    }

    /// <summary>What one pattern of Outlook cannot say stays in the file.</summary>
    [Theory]
    [InlineData("RRULE:FREQ=MONTHLY;BYMONTHDAY=31")]                                     // Outlook takes the last day of a short month
    [InlineData("RRULE:FREQ=WEEKLY;BYDAY=MO")]                                          // the first day is not in the rule
    [InlineData("RRULE:FREQ=WEEKLY\nRDATE;TZID=Europe/Copenhagen:20270314T140000")]
    [InlineData("RRULE:FREQ=WEEKLY\nRRULE:FREQ=MONTHLY")]
    [InlineData("RRULE:FREQ=WEEKLY\nEXDATE;TZID=Europe/Copenhagen:20270318T140000")]    // not one of the dates
    [InlineData("RRULE:FREQ=WEEKLY\nEXDATE;TZID=Europe/Paris:20270319T140000")]
    [InlineData("RRULE:FREQ=WEEKLY\nEXDATE:20270319T140000")]                           // no zone
    [InlineData("RRULE:FREQ=WEEKLY\nEXDATE;TZID=Europe/Copenhagen:20270312T140000")]    // the first one
    [InlineData("RRULE:FREQ=WEEKLY;BYHOUR=14,16")]
    [InlineData("RRULE:FREQ=MONTHLY;BYMONTHDAY=12,15")]                                  // Outlook has two series for it
    [InlineData("RRULE:FREQ=YEARLY;BYWEEKNO=10")]
    [InlineData("RRULE:FREQ=WEEKLY;COUNT=1")]
    [InlineData("RRULE:FREQ=FORTNIGHTLY")]
    [InlineData("EXDATE;TZID=Europe/Copenhagen:20270319T140000")]
    [InlineData("RRULE:FREQ=WEEKLY\nEND:VEVENT\nBEGIN:VEVENT\nUID:uid-budget@example.com\nRECURRENCE-ID;TZID=Europe/Copenhagen:20270319T140000")]
    public void SeriesThatOutlookDoesNotHave_StaysInTheFile(string rule) =>
        RoundTripFrom(FromAnna, "invitation", Mail("REQUEST", In(Copenhagen, Calendar("REQUEST", rule + "\n", "DTSTART;TZID=Europe/Copenhagen:20270312T140000\n", "DTEND;TZID=Europe/Copenhagen:20270312T150000\n"))),
            note => { Assert.Equal("IPM.Note", Value(note, 0x001A)); Assert.Single(Files(note)); });

    private static string WithChange(string change, string rule = "RRULE:FREQ=WEEKLY;COUNT=5\n", string more = "")
    {
        string calendar = Calendar("REQUEST", rule + more, "DTSTART;TZID=Europe/Copenhagen:20270312T140000\n", "DTEND;TZID=Europe/Copenhagen:20270312T150000\n");
        string one = Calendar("REQUEST", more, "RECURRENCE-ID;TZID=Europe/Copenhagen:20270319T140000\nDTSTART;TZID=Europe/Copenhagen:20270319T140000\n", "DTEND;TZID=Europe/Copenhagen:20270319T150000\n");
        one = one[one.IndexOf("BEGIN:VEVENT", StringComparison.Ordinal)..].Replace("END:VCALENDAR\n", "");
        foreach (string pair in change.Split('|')) { string[] two = pair.Split("=>"); Assert.Contains(two[0], one); one = one.Replace(two[0], two[1]); }
        return In(Copenhagen, calendar).Replace("END:VCALENDAR\n", one + "END:VCALENDAR\n");
    }

    /// <summary>Outlook 16 gives such an item the same dates as the calendar text itself.</summary>
    [Theory]
    [InlineData("DTSTART;TZID=Europe/Copenhagen:20270319T140000=>DTSTART;TZID=Europe/Copenhagen:20270320T160000|DTEND;TZID=Europe/Copenhagen:20270319T150000=>DTEND;TZID=Europe/Copenhagen:20270320T173000", "2027-03-20 16:00 2027-03-20 17:30 - -")]
    [InlineData("SUMMARY:Budget meeting=>SUMMARY:Budget meeting\\, last æ Ж", "2027-03-19 14:00 2027-03-19 15:00 Budget meeting, last æ Ж -")]
    [InlineData("LOCATION:Room Synthetic 7=>LOCATION:Room 9", "2027-03-19 14:00 2027-03-19 15:00 - Room 9")]
    [InlineData("ID;TZID=Europe/Copenhagen:20270319T140000=>ID:20270319T130000Z|START;TZID=Europe/Copenhagen:20270319T140000=>START:20270319T140000Z|END;TZID=Europe/Copenhagen:20270319T150000=>END:20270319T150000Z", "2027-03-19 15:00 2027-03-19 16:00 - -")]
    public void SeriesWithAChangedDate_IsAMeeting(string change, string expected) => InFolder(dir =>
    {
        string calendar = WithChange(change), pst = Convert(dir, Mail("REQUEST", calendar), FromAnna);
        byte[] series = [];
        void Same(MessageObject note)
        {
            Assert.Equal("IPM.Schedule.Meeting.Request", Value(note, 0x001A));
            Assert.Empty(Files(note));
            series = note.PC.GetBytesProperty(Id(note, 0x8216, PropertySetGuid.PSETID_Appointment)!.Value);
            var read = Mail2Pst.Core.Reverse.MeetingSeries.Read(series, new(2027, 3, 12, 14, 0, 0), new(2027, 3, 12, 15, 0, 0), false)!;
            var one = Assert.Single(read.Changes);
            Assert.Equal(new DateTime(2027, 3, 19, 14, 0, 0), one.Was);
            Assert.Equal(expected, $"{one.Start:yyyy-MM-dd HH:mm} {one.End:yyyy-MM-dd HH:mm} {one.Title ?? "-"} {one.Place ?? "-"}");
            Assert.Empty(read.Out);
        }
        Open(pst, FileAccess.Read, Same);
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Empty(report.Issues.Select(i => i.Code));
        Assert.Contains(calendar[..^"END:VCALENDAR\n".Length], CalendarOf(Assert.Single(report.MboxFiles)));

        // After another place in Outlook the text is made anew. The changed date is still in it.
        Open(pst, FileAccess.ReadWrite, note => { foreach (var (id, set) in new[] { (0x8208, PropertySetGuid.PSETID_Appointment), (0x0002, PropertySetGuid.PSETID_Meeting) }) note.PC.SetStringProperty(Id(note, id, set)!.Value, "Room 5"); });
        report = new PstExportRunner().Run(pst, Path.Combine(dir, "out2"), false);
        string text = CalendarOf(Assert.Single(report.MboxFiles)).Replace("\n ", "");
        Assert.Contains("\nRECURRENCE-ID;TZID=\"Europe/Copenhagen\":20270319T140000\n", text);
        Open(Again(dir, Assert.Single(report.MboxFiles)), FileAccess.Read, Same);
    });

    /// <summary>What the pattern of Outlook has no place for on one date keeps the file.</summary>
    [Theory]
    [InlineData("SEQUENCE:3=>SEQUENCE:4")]
    [InlineData("ATTENDEE;PARTSTAT=NEEDS-ACTION=>ATTENDEE;PARTSTAT=ACCEPTED")]
    [InlineData("END:VEVENT=>X-OTHER:1\nEND:VEVENT")]
    [InlineData("END:VEVENT=>STATUS:CANCELLED\nEND:VEVENT")]
    [InlineData("END:VEVENT=>RRULE:FREQ=DAILY;COUNT=2\nEND:VEVENT")]
    [InlineData("UID:uid-budget=>UID:uid-other")]
    [InlineData("ID;TZID=Europe/Copenhagen:20270319T140000=>ID;TZID=Europe/Copenhagen:20270416T140000")]              // after the last one
    [InlineData("LOCATION:Room Synthetic 7\n=>")]              // Outlook shows the place of the series
    [InlineData("SUMMARY:Budget meeting\n=>")]
    [InlineData("ID;TZID=Europe/Copenhagen:20270319T140000=>ID;TZID=Europe/Copenhagen:20270319T150000")]              // not one of the dates
    [InlineData("ID;TZID=Europe/Copenhagen:20270319T140000=>ID;RANGE=THISANDFUTURE;TZID=Europe/Copenhagen:20270319T140000")]
    [InlineData("RECURRENCE-ID;TZID=Europe/Copenhagen:20270319T140000\n=>")]
    [InlineData("START;TZID=Europe/Copenhagen:20270319T140000=>START;TZID=Asia/Kolkata:20270319T140000")]
    [InlineData("START;TZID=Europe/Copenhagen:20270319T140000=>START;TZID=Europe/Copenhagen:20270319T140030")]
    [InlineData("START;TZID=Europe/Copenhagen:20270319T140000=>START;TZID=Europe/Copenhagen:20270319T160000")]        // ends before it begins
    [InlineData("START;TZID=Europe/Copenhagen:20270319T140000=>START;TZID=Europe/Copenhagen:20270326T100000|END;TZID=Europe/Copenhagen:20270319T150000=>END;TZID=Europe/Copenhagen:20270326T110000")]   // on the day of the next
    public void ChangedDateThatSaysMore_KeepsTheFile(string change) =>
        RoundTripFrom(FromAnna, "invitation", Mail("REQUEST", WithChange(change)), note => { Assert.Equal("IPM.Note", Value(note, 0x001A)); Assert.Single(Files(note)); });

    /// <summary>Outlook shows it from midnight on the clock of the meeting, so that clock must be the one of this computer.</summary>
    [Fact]
    public void ChangedDateThatIsAWholeDay_IsOneOnlyInTheZoneOfThisComputer() =>
        RoundTripFrom(FromAnna, TimeZoneInfo.Local.Id is "Romance Standard Time" or "Europe/Copenhagen" ? null : "invitation",
            Mail("REQUEST", WithChange("START;TZID=Europe/Copenhagen:20270319T140000=>START;VALUE=DATE:20270319|END;TZID=Europe/Copenhagen:20270319T150000=>END;VALUE=DATE:20270320")), note =>
            {
                if (Value(note, 0x001A) == "IPM.Note") return;
                var one = Assert.Single(Mail2Pst.Core.Reverse.MeetingSeries.Read(note.PC.GetBytesProperty(Id(note, 0x8216, PropertySetGuid.PSETID_Appointment)!.Value), new(2027, 3, 12, 14, 0, 0), new(2027, 3, 12, 15, 0, 0), false)!.Changes);
                Assert.Equal((true, new DateTime(2027, 3, 19), new DateTime(2027, 3, 20)), (one.WholeDays, one.Start, one.End));
            });

    /// <summary>
    /// Whole days have no zone, so Outlook has the clock of this computer for the series. A date with a time in a zone with the same rules is right there.
    /// Outlook 16 has such a date in a series of whole days.
    /// </summary>
    [Theory]
    [InlineData("Europe/Copenhagen", "", true)]
    [InlineData("Asia/Kolkata", "", false)]
    [InlineData("Europe/Copenhagen", "a zone that no time has", false)]
    public void TimeInASeriesOfWholeDays_IsOneOnlyInTheZoneOfThisComputer(string zone, string more, bool same) => InFolder(dir =>
    {
        bool meeting = same && TimeZoneInfo.Local.Id is "Romance Standard Time" or "Europe/Copenhagen";
        string one = Calendar("REQUEST", "", $"RECURRENCE-ID;VALUE=DATE:20270319\nDTSTART;TZID={zone}:20270319T100000\n", $"DTEND;TZID={zone}:20270319T113000\n");
        string calendar = In((zone == "Asia/Kolkata" ? Kolkata : Copenhagen) + (more.Length > 0 ? Kolkata : ""), Calendar("REQUEST", "RRULE:FREQ=WEEKLY;COUNT=5\n", "DTSTART;VALUE=DATE:20270312\n", "DTEND;VALUE=DATE:20270313\n"))
            .Replace("END:VCALENDAR\n", one[one.IndexOf("BEGIN:VEVENT", StringComparison.Ordinal)..]);
        if (!meeting) { RoundTripFrom(FromAnna, "invitation", Mail("REQUEST", calendar), note => { Assert.Equal("IPM.Note", Value(note, 0x001A)); Assert.Single(Files(note)); }); return; }
        string pst = Convert(dir, Mail("REQUEST", calendar), FromAnna);
        void Same(MessageObject note)
        {
            Assert.Equal("IPM.Schedule.Meeting.Request", Value(note, 0x001A));
            Assert.Empty(Files(note));
            var changed = Assert.Single(Mail2Pst.Core.Reverse.MeetingSeries.Read(note.PC.GetBytesProperty(Id(note, 0x8216, PropertySetGuid.PSETID_Appointment)!.Value), new(2027, 3, 12), new(2027, 3, 13), true)!.Changes);
            Assert.Equal((false, new DateTime(2027, 3, 19), new DateTime(2027, 3, 19, 10, 0, 0), new DateTime(2027, 3, 19, 11, 30, 0)), (changed.WholeDays, changed.Was, changed.Start, changed.End));
        }
        Open(pst, FileAccess.Read, Same);
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Empty(report.Issues.Select(i => i.Code));
        Assert.Contains(calendar[..^"END:VCALENDAR\n".Length], CalendarOf(Assert.Single(report.MboxFiles)));
        Open(pst, FileAccess.ReadWrite, note => { foreach (var (id, set) in new[] { (0x8208, PropertySetGuid.PSETID_Appointment), (0x0002, PropertySetGuid.PSETID_Meeting) }) note.PC.SetStringProperty(Id(note, id, set)!.Value, "Room 5"); });
        report = new PstExportRunner().Run(pst, Path.Combine(dir, "out2"), false);
        Assert.Matches("\nRECURRENCE-ID;VALUE=DATE:20270319\n(?:DTSTAMP.*\n)?DTSTART;TZID=\"[^\"]+\":20270319T100000\nDTEND;TZID=\"[^\"]+\":20270319T113000\n", CalendarOf(Assert.Single(report.MboxFiles)).Replace("\n ", ""));
        Open(Again(dir, Assert.Single(report.MboxFiles)), FileAccess.Read, Same);
    });

    /// <summary>The text says nothing about the zone before its first rule.</summary>
    [Theory]
    [InlineData("20261102", true)]
    [InlineData("20261001", false)]
    public void ChangedDateBeforeTheRulesOfItsZone_KeepsTheFile(string day, bool known)
    {
        string calendar = WithChange($"START;TZID=Europe/Copenhagen:20270319=>START;TZID=Europe/Copenhagen:{day}|END;TZID=Europe/Copenhagen:20270319=>END;TZID=Europe/Copenhagen:{day}").Replace("DTSTART:19701025T", "DTSTART:20261025T").Replace("DTSTART:19700329T", "DTSTART:20260329T");
        RoundTripFrom(FromAnna, known ? null : "invitation", Mail("REQUEST", calendar), note => Assert.Equal(known ? "IPM.Schedule.Meeting.Request" : "IPM.Note", Value(note, 0x001A)));
    }

    [Fact]
    public void ChangedDateThatIsLeftOutToo_KeepsTheFile() =>
        RoundTripFrom(FromAnna, "invitation", Mail("REQUEST", WithChange("SEQUENCE:3=>SEQUENCE:3", "RRULE:FREQ=WEEKLY;COUNT=5\nEXDATE;TZID=Europe/Copenhagen:20270319T140000\n")), note => Assert.Equal("IPM.Note", Value(note, 0x001A)));

    // Who got the mail. Without it Outlook takes the reader for the organiser and lets nobody accept.
    private static (string? Name, string? Address) Reader(MessageObject note)
    {
        string? name = note.PC.GetStringProperty((PropertyID)0x0040), address = note.PC.GetStringProperty((PropertyID)0x0076);
        Assert.Equal(address is null ? null : "SMTP", note.PC.GetStringProperty((PropertyID)0x0075));
        Assert.Equal(address is null ? null : Entry(name!, address), note.PC.GetBytesProperty((PropertyID)0x003F));
        return (name, address);
        static byte[] Entry(string name, string address) => Mail2Pst.Core.Writing.ReplyRecipientEntries.BuildOneOffEntryId(name, address);
    }

    private static (string Pst, string[] Codes) FromProfile(string dir, string mail, params string[] own)
    {
        string box = Path.Combine(dir, "Mail", "Local Folders");
        Directory.CreateDirectory(box);
        File.WriteAllText(Path.Combine(dir, "prefs.js"), string.Concat(own.Select((a, i) => $"user_pref(\"mail.identity.id{i + 1}.useremail\", \"{a}\");\n")));
        File.WriteAllText(Path.Combine(box, "Inbox"), "From - Mon Jan 01 00:00:00 2024\nX-Mozilla-Status: 0001\n" + mail + "\n");
        var config = new Mail2Pst.Core.Config.ConversionConfig { ProfilePath = dir, Outputs = [new() { Name = "A", Sources = [new() { Path = Path.Combine(box, "Inbox"), Type = "mbox", TargetFolder = "Inbox" }] }] };
        var report = new Mail2Pst.Core.ConversionRunner().Run(config, Path.Combine(dir, "pst"));
        return (Assert.Single(report.OutputFiles), report.Issues.Select(i => i.Code).Where(c => c.StartsWith("meeting", StringComparison.Ordinal)).ToArray());
    }

    private const string Head = "\nDate: Tue, 05 Mar 2024 10:00:00 +0100\nMessage-ID: <invitation@example.com>\nMIME-Version: 1.0\n";

    [Theory]
    [InlineData("", "bo@example.org", "Bo Example", "bo@example.org", "")]
    [InlineData("", "other@example.net,BO@example.org", "Bo Example", "bo@example.org", "")]             // one of several identities
    [InlineData("Delivered-To: bo@example.org\n", "", "Bo Example", "bo@example.org", "")]              // the mail server says it
    [InlineData("Delivered-To: list-owner@example.net\n", "bo@example.org", "Bo Example", "bo@example.org", "")]
    [InlineData("Delivered-To: cy@example.net\n", "", "cy@example.net", "cy@example.net", "")]          // a hidden receiver
    [InlineData("Delivered-To: mailing list crew@example.net\n", "", null, null, "meeting-reader-unknown")]
    [InlineData("", "", null, null, "meeting-reader-unknown")]                                          // never the only name in To
    [InlineData("", "other@example.net", null, null, "meeting-reader-unknown")]
    [InlineData("", "anna@example.com", null, null, "")]                                                // the organiser's own copy
    [InlineData("Delivered-To: anna@example.com\n", "anna@example.com,bo@example.org", null, null, "")]
    public void ReaderOfAnInvitation_IsOneThatTheSourceNames(string header, string own, string? name, string? address, string code) => InFolder(dir =>
    {
        var (pst, codes) = FromProfile(dir, header + FromAnna + Head + Mail("REQUEST", Calendar("REQUEST")), own.Split(',', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(code.Length == 0 ? [] : [code], codes);
        Open(pst, FileAccess.Read, note => { Assert.Equal("IPM.Schedule.Meeting.Request", Value(note, 0x001A)); Assert.Equal((name, address), Reader(note)); });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Empty(report.Issues.Select(i => i.Code));
        Assert.Equal(Calendar("REQUEST")[..^"END:VCALENDAR\n".Length], CalendarOf(Assert.Single(report.MboxFiles)));
    });

    /// <summary>An answer has no buttons that need to know the reader.</summary>
    [Fact]
    public void AnswerWithoutAKnownReader_IsStillAnAnswer() => InFolder(dir =>
    {
        var (pst, codes) = FromProfile(dir, FromBo + Head + Mail("REPLY", Calendar("REPLY", people: "ATTENDEE;PARTSTAT=ACCEPTED:mailto:bo@example.org\n")));
        Assert.Empty(codes);
        Open(pst, FileAccess.Read, note => { Assert.Equal("IPM.Schedule.Meeting.Resp.Pos", Value(note, 0x001A)); Assert.Equal((null, null), Reader(note)); });
    });

    /// <summary>The import adds who got the mail, or takes it from the text. Both ways the text of the export is still right.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReaderOfAnExportedMeeting_DoesNotMakeTheTextOld(bool known) => InFolder(dir =>
    {
        var (_, codes) = Exported(dir, note =>
        {
            Teams(note);
            note.PC.RemoveProperty((PropertyID)PropertyNameToIDMap.ResolveStringNamedProperty(note.File, 2, MeetingWriter.Mark)!.Value);
            if (known) { note.PC.SetStringProperty((PropertyID)0x0040, "Bo Example"); note.PC.SetStringProperty((PropertyID)0x0075, "SMTP"); note.PC.SetStringProperty((PropertyID)0x0076, "bo@example.org"); note.PC.SetBytesProperty((PropertyID)0x003F, ReplyRecipientEntries.BuildOneOffEntryId("Bo Example", "bo@example.org")); }
        });
        Assert.Equal(["meeting-values-kept"], codes);
        string mail = File.ReadAllText(Directory.GetFiles(Path.Combine(dir, "out"), "*", SearchOption.AllDirectories).Single(f => Path.GetFileName(f) == "Inbox")).ReplaceLineEndings("\n");
        string again = Path.Combine(dir, "again");
        Directory.CreateDirectory(again);
        var (pst, second) = FromProfile(again, mail[(mail.IndexOf('\n') + 1)..], "bo@example.org");
        Assert.Empty(second);
        Open(pst, FileAccess.ReadWrite, note => { Assert.Equal(("Bo Example", "bo@example.org"), Reader(note)); note.PC.RemoveProperty((PropertyID)0x6610); });   // without the original
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out2"), false);
        Assert.Equal(["meeting-values-kept"], report.Issues.Select(i => i.Code).Where(c => c.StartsWith("meeting", StringComparison.Ordinal) || c.StartsWith("special", StringComparison.Ordinal)));
        Assert.Equal(mail[mail.IndexOf("BEGIN:VCALENDAR")..mail.IndexOf("END:VCALENDAR")], CalendarOf(Assert.Single(report.MboxFiles)));
    });

    /// <summary>The entry that Outlook has, also one of Exchange, comes back byte for byte.</summary>
    [Fact]
    public void ReaderThatOutlookHas_ComesBack() => InFolder(dir =>
    {
        byte[] entry = [0, 0, 0, 0, .. System.Convert.FromHexString("DCA740C8C042101AB4B908002B2FE182"), 1, 0, 0, 0, 0, 0, 0, 0, .. "/o=Example/cn=bo\0"u8];
        var (text, codes) = Exported(dir, note =>
        {
            // Outlook made this one, so it has nothing of ours.
            note.PC.RemoveProperty((PropertyID)PropertyNameToIDMap.ResolveStringNamedProperty(note.File, 2, MeetingWriter.Mark)!.Value);
            note.PC.SetBytesProperty((PropertyID)0x003F, entry); note.PC.SetStringProperty((PropertyID)0x0040, "Bo"); note.PC.SetStringProperty((PropertyID)0x0075, "EX"); note.PC.SetStringProperty((PropertyID)0x0076, "/o=Example/cn=bo");
        });
        Assert.Empty(codes);
        Assert.Contains("X-CONTINUMAIL-VALUE:", text);
        string mail = File.ReadAllText(Directory.GetFiles(Path.Combine(dir, "out"), "*", SearchOption.AllDirectories).Single(f => Path.GetFileName(f) == "Inbox")).ReplaceLineEndings("\n");
        string again = Path.Combine(dir, "again");
        Directory.CreateDirectory(again);
        var (pst, second) = FromProfile(again, mail[(mail.IndexOf('\n') + 1)..], "bo@example.org");
        Assert.Empty(second);
        Open(pst, FileAccess.Read, note =>
        {
            Assert.Equal(entry, note.PC.GetBytesProperty((PropertyID)0x003F));
            Assert.Equal(("Bo", "EX", "/o=Example/cn=bo"), (note.PC.GetStringProperty((PropertyID)0x0040), note.PC.GetStringProperty((PropertyID)0x0075), note.PC.GetStringProperty((PropertyID)0x0076)));
        });
    });

    private const string Copenhagen = "BEGIN:VTIMEZONE\nTZID:Europe/Copenhagen\nX-LIC-LOCATION:Europe/Copenhagen\nBEGIN:DAYLIGHT\nTZOFFSETFROM:+0100\nTZOFFSETTO:+0200\nTZNAME:CEST\nDTSTART:19700329T020000\nRRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=-1SU\nEND:DAYLIGHT\n" +
        "BEGIN:STANDARD\nTZOFFSETFROM:+0200\nTZOFFSETTO:+0100\nTZNAME:CET\nDTSTART:19701025T030000\nRRULE:FREQ=YEARLY;BYMONTH=10;BYDAY=-1SU\nEND:STANDARD\nEND:VTIMEZONE\n";
    private const string Kolkata = "BEGIN:VTIMEZONE\nTZID:Asia/Kolkata\nBEGIN:STANDARD\nTZOFFSETFROM:+0530\nTZOFFSETTO:+0530\nTZNAME:IST\nDTSTART:19700101T000000\nEND:STANDARD\nEND:VTIMEZONE\n";
    private static string In(string zone, string calendar) => calendar.Replace("BEGIN:VEVENT", zone + "BEGIN:VEVENT");

    /// <summary>Outlook 16 keeps the zone of another program under its own name, with the rule of the text.</summary>
    [Theory]
    [InlineData("Europe/Copenhagen", "20240312T140000", "Europe/Copenhagen", "20240312T150000", "2024-03-12T13:00", "2024-03-12T14:00")]
    [InlineData("Europe/Copenhagen", "20240712T140000", "Asia/Kolkata", "20240712T193000", "2024-07-12T12:00", "2024-07-12T14:00")]
    [InlineData("Europe/Copenhagen", "20241027T023000", "Europe/Copenhagen", "20241027T040000", "2024-10-27T00:30", "2024-10-27T03:00")]   // the first of the two
    public void ZoneOfAnotherProgram_IsKept(string from, string start, string to, string end, string startUtc, string endUtc) => InFolder(dir =>
    {
        string calendar = In(Copenhagen + (to == from ? "" : Kolkata), Calendar("REQUEST", start: $"DTSTART;TZID={from}:{start}\n", end: $"DTEND;TZID={to}:{end}\n"));
        string pst = Convert(dir, Mail("REQUEST", calendar), FromAnna);
        Open(pst, FileAccess.Read, note =>
        {
            Assert.Equal("IPM.Schedule.Meeting.Request", Value(note, 0x001A));
            Assert.Empty(Files(note));
            Assert.Equal(DateTime.Parse(startUtc, System.Globalization.CultureInfo.InvariantCulture), Time(note, 0x820D));
            Assert.Equal(DateTime.Parse(endUtc, System.Globalization.CultureInfo.InvariantCulture), Time(note, 0x820E));
            foreach (var (id, name) in new[] { (0x825E, from), (0x825F, to) })
            {
                var zone = new TimeZoneDefinitionStructure(note.PC.GetBytesProperty(Id(note, id, PropertySetGuid.PSETID_Appointment)!.Value));
                Assert.Equal(name, zone.KeyName);
                TimeZoneRuleStructure rule = Assert.Single(zone.TZRules);
                Assert.Equal(name == "Asia/Kolkata" ? (-330, 0, 0, 0) : (-60, -60, 10, 3), (rule.lBias, rule.lDaylightBias, rule.stStandardDate.wMonth, rule.stDaylightDate.wMonth));
            }
        });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Empty(report.Issues.Select(i => i.Code));
        Assert.Contains($"\nDTSTART;TZID={from}:{start}\nDTEND;TZID={to}:{end}\n", CalendarOf(Assert.Single(report.MboxFiles)));
        // Another place: the text is made anew, with the same zones. In the hour that comes twice Thunderbird is only right with UTC, and the zone is beside the text.
        Open(pst, FileAccess.ReadWrite, note => { foreach (var (id, set) in new[] { (0x8208, PropertySetGuid.PSETID_Appointment), (0x0002, PropertySetGuid.PSETID_Meeting) }) note.PC.SetStringProperty(Id(note, id, set)!.Value, "Room 9"); });
        report = new PstExportRunner().Run(pst, Path.Combine(dir, "out2"), false);
        bool twice = start == "20241027T023000";
        Assert.Equal(twice ? ["meeting-values-kept"] : [], report.Issues.Select(i => i.Code));
        string text = CalendarOf(Assert.Single(report.MboxFiles));
        Assert.Contains("LOCATION:Room 9\n", text);
        Assert.Contains(twice ? "\nDTSTART:20241027T003000Z\nDTEND:20241027T030000Z\n" : $"\nDTSTART;TZID=\"{from}\":{start}\nDTEND;TZID=\"{to}\":{end}\n", text);
    });

    /// <summary>What Outlook would have to change is not written.</summary>
    [Theory]
    [InlineData("RRULE:FREQ=YEARLY;BYMONTH=10;BYDAY=-1SU", "RRULE:FREQ=YEARLY;BYMONTH=10;BYDAY=-1SU;UNTIL=20201025T010000Z")]   // over
    [InlineData("RRULE:FREQ=YEARLY;BYMONTH=10;BYDAY=-1SU", "RRULE:FREQ=YEARLY;BYMONTH=10;BYDAY=SU;BYMONTHDAY=25,26,27,28,29,30,31")]
    [InlineData("RRULE:FREQ=YEARLY;BYMONTH=10;BYDAY=-1SU", "RDATE:20241027T030000")]
    [InlineData("TZOFFSETFROM:+0200\nTZOFFSETTO:+0100", "TZOFFSETFROM:+0300\nTZOFFSETTO:+0100")]     // the two do not fit
    [InlineData("TZOFFSETTO:+0100", "TZOFFSETTO:+010030")]
    [InlineData("DTSTART:19701025T030000", "DTSTART:20301027T030000")]                              // not yet
    [InlineData("TZID:Europe/Copenhagen", "TZID:Europe/Paris")]
    [InlineData("END:VTIMEZONE", "BEGIN:STANDARD\nTZOFFSETFROM:+0200\nTZOFFSETTO:+0100\nDTSTART:19401025T030000\nEND:STANDARD\nEND:VTIMEZONE")]
    public void ZoneThatOutlookDoesNotHave_StaysInTheFile(string old, string now) =>
        RoundTripFrom(FromAnna, "invitation", Mail("REQUEST", In(Copenhagen.Replace(old, now), Calendar("REQUEST", start: "DTSTART;TZID=Europe/Copenhagen:20240312T140000\n", end: "DTEND;TZID=Europe/Copenhagen:20240312T150000\n"))),
            note => { Assert.Equal("IPM.Note", Value(note, 0x001A)); Assert.Single(Files(note)); });

    private const string Text = "You have been invited to the following event.\n\nBudget meeting\nBring the numbers.\nCalendar: bo@example.org\nWho:\n* anna@example.com - organizer\n* cy@example.org\n* bo@example.org\n";
    private static string WithText(string text, string calendar) => Mail("REQUEST", calendar).Replace("\n\nPlease come.\n", "\n\n" + text).Replace("<p>Please come.</p>", "<p>" + text.Trim().Replace("\n", "<br>") + "</p>");

    // The people as Google writes them: the organiser among the guests, and one who got a mail of their own.
    private const string Guests = "ATTENDEE;CUTYPE=INDIVIDUAL;ROLE=REQ-PARTICIPANT;PARTSTAT=ACCEPTED;RSVP=TRUE;CN=Anna Example;X-NUM-GUESTS=0:mailto:anna@example.com\n" +
        "ATTENDEE;CUTYPE=INDIVIDUAL;ROLE=REQ-PARTICIPANT;PARTSTAT=NEEDS-ACTION;RSVP=TRUE;CN=bo@example.org;X-NUM-GUESTS=0:mailto:bo@example.org\n", Cy = "ATTENDEE;CUTYPE=INDIVIDUAL;ROLE=REQ-PARTICIPANT;PARTSTAT=NEEDS-ACTION;RSVP=TRUE;CN=cy@example.org;X-NUM-GUESTS=0:mailto:cy@example.org\n";

    /// <summary>What says nothing, and what the mail shows itself, does not keep an invitation from being one.</summary>
    [Theory]
    [InlineData("google", Guests + Cy, "DESCRIPTION:Bring the numbers.\nCREATED:20240301T080000Z\nLAST-MODIFIED:20240305T090000Z\nSTATUS:CONFIRMED\nTRANSP:OPAQUE\n")]
    [InlineData("exchange", "ATTENDEE;ROLE=REQ-PARTICIPANT;PARTSTAT=NEEDS-ACTION;RSVP=TRUE;CN=Bo Example:mailto:bo@example.org\n", "DESCRIPTION;LANGUAGE=en-US:You have been invited to the following event.\\n\\nBudget meeting\\nBring the numbers.\\n\nCLASS:PUBLIC\nPRIORITY:5\nTRANSP:OPAQUE\nSTATUS:CONFIRMED\nX-MICROSOFT-CDO-APPT-SEQUENCE:3\nX-MICROSOFT-CDO-OWNERAPPTID:2119283746\n" +
        "X-MICROSOFT-CDO-BUSYSTATUS:TENTATIVE\nX-MICROSOFT-CDO-INTENDEDSTATUS:BUSY\nX-MICROSOFT-CDO-ALLDAYEVENT:FALSE\nX-MICROSOFT-CDO-IMPORTANCE:1\nX-MICROSOFT-CDO-INSTTYPE:0\nX-MICROSOFT-DONOTFORWARDMEETING:FALSE\nX-MICROSOFT-DISALLOW-COUNTER:FALSE\n")]
    [InlineData("nothing", Bo, "DESCRIPTION:\n")]
    public void InvitationOfAnotherProgram_IsAMeeting(string program, string people, string more) => InFolder(dir =>
    {
        string calendar = Calendar("REQUEST", more, people: people);
        if (program == "exchange") calendar = calendar.Replace("SUMMARY:", "SUMMARY;LANGUAGE=en-US:").Replace("LOCATION:", "LOCATION;LANGUAGE=en-US:");
        string pst = Convert(dir, WithText(Text, calendar), FromAnna);
        Open(pst, FileAccess.Read, note =>
        {
            Assert.Equal("IPM.Schedule.Meeting.Request", Value(note, 0x001A));
            Assert.Empty(Files(note));
            Assert.Equal("Room Synthetic 7", note.PC.GetStringProperty(Id(note, 0x8208, PropertySetGuid.PSETID_Appointment)!.Value));
            Assert.Equal(program == "exchange" ? 2119283746 : null, note.PC.GetInt32Property((PropertyID)0x0062));
        });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Empty(report.Issues.Select(i => i.Code));
        Assert.Equal(calendar[..^"END:VCALENDAR\n".Length], CalendarOf(Assert.Single(report.MboxFiles)));
        // After a change in Outlook the text is made anew. What only the old one said is still there.
        Open(pst, FileAccess.ReadWrite, note => { foreach (var (id, set) in new[] { (0x8208, PropertySetGuid.PSETID_Appointment), (0x0002, PropertySetGuid.PSETID_Meeting) }) note.PC.SetStringProperty(Id(note, id, set)!.Value, "Room 9"); });
        report = new PstExportRunner().Run(pst, Path.Combine(dir, "out2"), false);
        Assert.Empty(report.Issues.Select(i => i.Code));
        string text = CalendarOf(Assert.Single(report.MboxFiles)).Replace("\n ", "");
        Assert.Contains("LOCATION:Room 9\n", text);
        if (program == "google") Assert.All(new[] { "DESCRIPTION:Bring the numbers.\n", Cy, Guests[..(Guests.IndexOf('\n') + 1)], "CREATED:20240301T080000Z\n" }, l => Assert.Contains("\n" + l, text));
        if (program == "exchange") Assert.All(new[] { "DESCRIPTION;LANGUAGE=en-US:You have been", "CLASS:PUBLIC\n", "PRIORITY:5\n", "X-MICROSOFT-CDO-OWNERAPPTID:2119283746\n" }, l => Assert.Contains("\n" + l, text));
        Assert.NotNull(Assert.Single(new MboxParser().Parse(report.MboxFiles[0])).Message!.Meeting);
        // A text that is no longer in the mail is not that of the meeting.
        if (program != "google") return;
        Open(pst, FileAccess.ReadWrite, note =>
        {
            note.PC.SetStringProperty((PropertyID)0x1000, "Something else. cy@example.org"); note.PC.RemoveProperty((PropertyID)0x1013);
        });
        report = new PstExportRunner().Run(pst, Path.Combine(dir, "out3"), false);
        Assert.DoesNotContain("Bring the numbers", File.ReadAllText(Assert.Single(report.MboxFiles)));
    });

    /// <summary>A length instead of an end says the same (RFC 5545 3.6.1). Only when the clock changes within it, programs differ, and the mail stays an ordinary one.</summary>
    [Theory]
    [InlineData("DTSTART:20240312T130000Z\n", "DURATION:PT1H30M\n", "", "2024-03-12T14:30")]
    [InlineData("DTSTART;TZID=Europe/Copenhagen:20240312T140000\n", "DURATION:P1DT1H\n", "", "2024-03-13T14:00")]
    [InlineData("DTSTART;VALUE=DATE:20240312\n", "DURATION:P1W\n", "", "2024-03-18T23:00")]
    [InlineData("DTSTART;TZID=Europe/Copenhagen:20240312T140000\n", "DURATION:PT1H\n", "RRULE:FREQ=DAILY;COUNT=3\n", "2024-03-12T14:00")]
    [InlineData("DTSTART;TZID=Europe/Copenhagen:20240330T140000\n", "DURATION:P1D\n", "", null)]
    [InlineData("DTSTART;VALUE=DATE:20240312\n", "DURATION:PT24H\n", "", null)]
    [InlineData("DTSTART:20240312T130000Z\n", "DURATION:-PT1H\n", "", null)]
    [InlineData("DTSTART:20240312T130000Z\n", "DURATION:PT1H\nDTEND:20240312T150000Z\n", "", null)]
    public void LengthInsteadOfAnEnd_IsTheEnd(string start, string length, string more, string? end) => InFolder(dir =>
    {
        if (start.Contains("DATE") && !TimeZoneInfo.Local.HasSameRules(TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen"))) return;
        string calendar = Calendar("REQUEST", more, start, length).Replace("BEGIN:VEVENT", (start.Contains("TZID") ? Copenhagen : "") + "BEGIN:VEVENT");
        if (end is null) { RoundTripFrom(FromAnna, "invitation", Mail("REQUEST", calendar), note => { Assert.Equal("IPM.Note", Value(note, 0x001A)); Assert.Single(Files(note)); }); return; }
        string pst = Convert(dir, Mail("REQUEST", calendar), FromAnna);
        Open(pst, FileAccess.Read, note =>
        {
            Assert.Equal("IPM.Schedule.Meeting.Request", Value(note, 0x001A));
            Assert.Equal(end, Time(note, 0x820E)!.Value.ToString("yyyy-MM-dd'T'HH:mm"));
        });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Empty(report.Issues.Select(i => i.Code));
        Assert.Contains("\n" + length, CalendarOf(Assert.Single(report.MboxFiles)));
    });

    private static string Alarm(string trigger, string text = "REMINDER") => $"BEGIN:VALARM\nDESCRIPTION:{text}\nTRIGGER{trigger}\nACTION:DISPLAY\nEND:VALARM\n";
    private static PropertyID Common(MessageObject note, int id) => note.File.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, PropertySetGuid.PSETID_Common));

    /// <summary>The reminder is where Outlook 16 has it when it gets the same invitation, and not a task beside the mail.</summary>
    [Theory]
    [InlineData(";RELATED=START:-PT15M", "REMINDER", 15)]
    [InlineData(":-P0DT0H30M0S", "This is an event reminder", 30)]
    [InlineData(":-P1D", "Budget meeting", 1440)]
    [InlineData(":PT0S", "Reminder", 0)]
    public void ReminderOfAnInvitation_IsThatOfTheMeeting(string trigger, string text, int minutes) => InFolder(dir =>
    {
        string calendar = Calendar("REQUEST", Alarm(trigger, text));
        string pst = Convert(dir, Mail("REQUEST", calendar), FromAnna);
        Open(pst, FileAccess.Read, note =>
        {
            Assert.Equal("IPM.Schedule.Meeting.Request", Value(note, 0x001A));
            Assert.Empty(Files(note));
            Assert.True(note.PC.GetBooleanProperty(Common(note, 0x8503)));
            Assert.Equal(minutes, note.PC.GetInt32Property(Common(note, 0x8501)));
            Assert.Equal(new DateTime(2024, 3, 12, 13, 0, 0), note.PC.GetDateTimeProperty(Common(note, 0x8502)));
            Assert.Equal(new DateTime(2024, 3, 12, 13, 0, 0).AddMinutes(-minutes), note.PC.GetDateTimeProperty(Common(note, 0x8560)));
        });
        (string Text, string All) Again(string name, params string[] codes)
        {
            var report = new PstExportRunner().Run(pst, Path.Combine(dir, name), false);
            Assert.Equal(codes, report.Issues.Select(i => i.Code));
            if (codes.Length == 0) Assert.Empty(Directory.GetFiles(Path.Combine(dir, name), "*.ics", SearchOption.AllDirectories));
            return (CalendarOf(Assert.Single(report.MboxFiles)), report.MboxFiles[0]);
        }
        Assert.Contains(Alarm(trigger, text), Again("out").Text);
        // Another place, and then another time to remind of it.
        Open(pst, FileAccess.ReadWrite, note => { foreach (var (id, set) in new[] { (0x8208, PropertySetGuid.PSETID_Appointment), (0x0002, PropertySetGuid.PSETID_Meeting) }) note.PC.SetStringProperty(Id(note, id, set)!.Value, "Room 9"); });
        Assert.Contains($"\nTRIGGER;RELATED=START:-PT{minutes}M\n", Again("out2").Text);
        Open(pst, FileAccess.ReadWrite, note => { note.PC.SetInt32Property(Common(note, 0x8501), 45); note.PC.SetDateTimeProperty(Common(note, 0x8560), new DateTime(2024, 3, 12, 12, 15, 0)); });
        var (now, file) = Again("out3");
        Assert.Contains("\nTRIGGER;RELATED=START:-PT45M\n", now);
        Assert.Equal(45, Assert.Single(new MboxParser().Parse(file)).Message!.Meeting!.Reminder);
        // One that was put off is not the one of the text.
        Open(pst, FileAccess.ReadWrite, note => note.PC.SetDateTimeProperty(Common(note, 0x8560), new DateTime(2024, 3, 12, 14, 15, 0)));
        Assert.DoesNotContain("VALARM", Again("out4", "follow-up-omitted", "reminder-not-shown").Text);
        Open(pst, FileAccess.ReadWrite, note => note.PC.SetBooleanProperty(Common(note, 0x8503), false));
        Assert.DoesNotContain("VALARM", Again("out5").Text);
    });

    /// <summary>A reminder that somebody set or closed in Outlook, when nothing else is changed.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChangedReminder_IsTheOneOfOutlook(bool had) => InFolder(dir =>
    {
        string pst = Convert(dir, Mail("REQUEST", Calendar("REQUEST", had ? Alarm(":-PT15M") : "")), FromAnna);
        Open(pst, FileAccess.ReadWrite, note =>
        {
            note.PC.SetBooleanProperty(Common(note, 0x8503), !had);
            if (had) return;
            note.PC.SetInt32Property(Common(note, 0x8501), 20); note.PC.SetDateTimeProperty(Common(note, 0x8502), new DateTime(2024, 3, 12, 13, 0, 0)); note.PC.SetDateTimeProperty(Common(note, 0x8560), new DateTime(2024, 3, 12, 12, 40, 0));
        });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Empty(report.Issues.Select(i => i.Code));
        Assert.Contains(had ? "\nTRIGGER:-PT15M\n" : "\nTRIGGER;RELATED=START:-PT20M\n", CalendarOf(Assert.Single(report.MboxFiles)));    // the invitation still suggests it
    });

    [Theory]
    [InlineData("BEGIN:VALARM\nACTION:EMAIL\nTRIGGER:-PT15M\nEND:VALARM\n")]
    [InlineData("BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:Bring the secret plan\nTRIGGER:-PT15M\nEND:VALARM\n")]
    [InlineData("BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:Reminder\nTRIGGER;RELATED=END:-PT15M\nEND:VALARM\n")]
    [InlineData("BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:Reminder\nTRIGGER:PT15M\nEND:VALARM\n")]
    [InlineData("BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:Reminder\nTRIGGER:-PT15M\nREPEAT:2\nDURATION:PT5M\nEND:VALARM\n")]
    [InlineData("BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:Reminder\nTRIGGER:-PT15M\nEND:VALARM\nBEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:Reminder\nTRIGGER:-PT5M\nEND:VALARM\n")]
    public void ReminderThatOutlookDoesNotHave_KeepsTheFile(string alarm) =>
        RoundTripFrom(FromAnna, "invitation", Mail("REQUEST", Calendar("REQUEST", alarm)), note => { Assert.Equal("IPM.Note", Value(note, 0x001A)); Assert.Single(Files(note)); });

    /// <summary>What nobody would see in Outlook keeps the file.</summary>
    [Theory]
    [InlineData(Guests + "ATTENDEE;PARTSTAT=NEEDS-ACTION;RSVP=TRUE:mailto:dee@example.org\n", "")]                 // a guest that the mail does not name
    [InlineData(Guests + "ATTENDEE;PARTSTAT=DECLINED;RSVP=TRUE:mailto:cy@example.org\n", "")]                     // an answer
    [InlineData("ATTENDEE;PARTSTAT=NEEDS-ACTION;RSVP=TRUE;X-NUM-GUESTS=2:mailto:bo@example.org\n", "")]
    [InlineData("ATTENDEE;PARTSTAT=NEEDS-ACTION;RSVP=TRUE;CN=Robert:mailto:bo@example.org\n", "")]
    [InlineData("ATTENDEE;PARTSTAT=DECLINED:mailto:anna@example.com\n" + Bo, "")]
    [InlineData(Bo, "DESCRIPTION:The secret plan.\n")]
    [InlineData(Bo, "CLASS:PRIVATE\n")]
    [InlineData(Bo, "PRIORITY:1\n")]
    [InlineData(Bo, "X-MICROSOFT-CDO-APPT-SEQUENCE:7\n")]
    [InlineData(Bo, "X-MICROSOFT-CDO-ALLDAYEVENT:TRUE\n")]
    [InlineData(Bo, "X-MICROSOFT-CDO-INTENDEDSTATUS:FREE\nTRANSP:OPAQUE\n")]
    [InlineData(Bo, "DESCRIPTION:Bring the numbers.\nDESCRIPTION:Budget meeting\n")]
    [InlineData(Bo, "X-GOOGLE-CONFERENCE:https://example.com/a\n")]
    public void WhatOutlookWouldNotShow_KeepsTheFile(string people, string more) =>
        RoundTripFrom(FromAnna, "invitation", WithText(Text, Calendar("REQUEST", more, people: people)), note => { Assert.Equal("IPM.Note", Value(note, 0x001A)); Assert.Single(Files(note)); });

    /// <summary>A day without a zone is that day on this computer, as in Outlook.</summary>
    [Theory]
    [InlineData("20240312", "20240313")]
    [InlineData("20241227", "20250102")]
    [InlineData("20240331", "20240401")]    // the clock changes: the length is 1440 minutes all the same, as in a day that Outlook 16 made
    [InlineData("20241027", "20241028")]
    public void WholeDaysOfAnotherProgram_AreThoseDays(string first, string last) => InFolder(dir =>
    {
        string pst = Convert(dir, Mail("REQUEST", Calendar("REQUEST", start: $"DTSTART;VALUE=DATE:{first}\n", end: $"DTEND;VALUE=DATE:{last}\n")), FromAnna);
        Open(pst, FileAccess.Read, note =>
        {
            Assert.Equal("IPM.Schedule.Meeting.Request", Value(note, 0x001A));
            Assert.Empty(Files(note));
            Assert.True(note.PC.GetBooleanProperty(Id(note, 0x8215, PropertySetGuid.PSETID_Appointment)!.Value));
            Assert.Equal(first + last, $"{Time(note, 0x820D)!.Value.ToLocalTime():yyyyMMdd}{Time(note, 0x820E)!.Value.ToLocalTime():yyyyMMdd}");
            Assert.Equal((first == "20241227" ? 6 : 1) * 1440, Number(note, 0x8213));
        });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Empty(report.Issues.Select(i => i.Code));
        Assert.Contains($"\nDTSTART;VALUE=DATE:{first}\nDTEND;VALUE=DATE:{last}\n", CalendarOf(Assert.Single(report.MboxFiles)));
        // Something that the text does not say is not kept quiet.
        Open(pst, FileAccess.ReadWrite, note => note.PC.SetInt32Property(note.File.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x8214, PropertySetGuid.PSETID_Appointment)), 3));
        Assert.NotEmpty(new PstExportRunner().Run(pst, Path.Combine(dir, "out2"), false).Issues);
    });

    /// <summary>Outlook has a whole day as midnight to midnight in the zone of the meeting. The text names the days.</summary>
    [Theory]
    [InlineData("REQUEST", "2024-03-11T23:00", "2024-03-12T23:00", "20240312", "20240313")]
    [InlineData("CANCEL", "2024-03-30T23:00", "2024-03-31T22:00", "20240331", "20240401")]    // the day has 23 hours
    [InlineData("REPLY", "2024-07-31T22:00", "2024-08-03T22:00", "20240801", "20240804")]
    public void WholeDays_AreDaysInTheTextAndComeBack(string method, string from, string to, string first, string last) => InFolder(dir =>
    {
        bool reply = method == "REPLY";
        string pst = Convert(dir, Mail(method, reply ? Calendar(method, people: "ATTENDEE;PARTSTAT=ACCEPTED:mailto:bo@example.org\n") : Calendar(method, method == "CANCEL" ? "STATUS:CANCELLED\n" : "")), reply ? FromBo : FromAnna);
        string[] before = [], after = [];
        Open(pst, FileAccess.ReadWrite, note =>
        {
            Move(note, DateTime.Parse(from, System.Globalization.CultureInfo.InvariantCulture), DateTime.Parse(to, System.Globalization.CultureInfo.InvariantCulture));
            note.PC.SetBooleanProperty(Id(note, 0x8215, PropertySetGuid.PSETID_Appointment)!.Value, true);
            note.PC.SetInt32Property(Id(note, 0x8213, PropertySetGuid.PSETID_Appointment)!.Value, (reply ? 3 : 1) * 1440);
            Bytes(note, 0x825E, Zone("Romance Standard Time")); Bytes(note, 0x825F, Zone("Romance Standard Time"));
            before = About(note);
        });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Equal(["meeting-values-kept"], report.Issues.Select(i => i.Code));
        string text = CalendarOf(Assert.Single(report.MboxFiles));
        Assert.Contains($"\nDTSTART;VALUE=DATE:{first}\nDTEND;VALUE=DATE:{last}\n", text);
        Assert.DoesNotContain("VTIMEZONE", text);
        string back = Again(dir, report.MboxFiles[0]);
        Open(back, FileAccess.Read, note => { Assert.StartsWith("IPM.Schedule.Meeting.", Value(note, 0x001A)); Assert.Empty(Files(note)); after = About(note); });
        Assert.Equal(before, after);
        var second = new PstExportRunner().Run(back, Path.Combine(dir, "out2"), false);
        Assert.Equal(["meeting-values-kept"], second.Issues.Select(i => i.Code));
        Assert.Equal(text, CalendarOf(second.MboxFiles[0]));
        // A day that somebody changed in the text is not the old one.
        File.WriteAllText(report.MboxFiles[0], File.ReadAllText(report.MboxFiles[0]).Replace("DATE:" + last, "DATE:20250101"));
        Assert.Null(Assert.Single(new MboxParser().Parse(report.MboxFiles[0])).Message!.Meeting);
    });

    private static readonly System.Text.Json.JsonElement Series = System.Text.Json.JsonDocument.Parse(typeof(MeetingMailTests).Assembly.GetManifestResourceStream("OutlookSeries.json")!).RootElement;
    public static TheoryData<string> SeriesNames() => new(Series.GetProperty("cases").EnumerateArray().Select(c => c.GetProperty("name").GetString()!));

    // As Outlook has a whole series. The values are its own.
    private static void WholeSeries(Note note, string name, Func<byte[], byte[]>? change = null)
    {
        var one = Series.GetProperty("cases").EnumerateArray().Single(c => c.GetProperty("name").GetString() == name);
        PropertyID Of(int id, bool meeting = false) => note.File.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, meeting ? PropertySetGuid.PSETID_Meeting : PropertySetGuid.PSETID_Appointment));
        Move(note, DateTime.FromFileTimeUtc(one.GetProperty("start").GetInt64()), DateTime.FromFileTimeUtc(one.GetProperty("end").GetInt64()));
        byte[] zone = Series.GetProperty("zones")[one.GetProperty("zone").GetInt32()].GetBytesFromBase64(), series = one.GetProperty("series").GetBytesFromBase64();
        Bytes(note, 0x825E, zone); Bytes(note, 0x825F, zone); Bytes(note, 0x8260, zone);
        Bytes(note, 0x8216, change is null ? series : change(series));
        note.PC.SetBooleanProperty(Of(0x8215), one.GetProperty("days").GetBoolean());
        note.PC.SetBooleanProperty(Of(0x8223), true);
        note.PC.SetBooleanProperty(Of(0x0005, true), true);
    }

    /// <summary>An invitation to a whole series says all its dates, and comes back with the same series, byte for byte.</summary>
    [Theory]
    [MemberData(nameof(SeriesNames))]
    public void WholeSeries_HasItsDatesInTheTextAndComesBack(string name) => InFolder(dir =>
    {
        string method = name[0] % 3 == 0 ? "CANCEL" : name[0] % 3 == 1 ? "REPLY" : "REQUEST";
        bool reply = method == "REPLY";
        string pst = Convert(dir, Mail(method, reply ? Calendar(method, people: "ATTENDEE;PARTSTAT=ACCEPTED:mailto:bo@example.org\n") : Calendar(method, method == "CANCEL" ? "STATUS:CANCELLED\n" : "")), reply ? FromBo : FromAnna);
        string[] before = [], after = [];
        Open(pst, FileAccess.ReadWrite, note => { WholeSeries(note, name); before = About(note); });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Equal(["meeting-values-kept"], report.Issues.Select(i => i.Code));
        string mbox = Assert.Single(report.MboxFiles), text = CalendarOf(mbox);
        Assert.Contains("\nRRULE:FREQ=", text);
        string back = Again(dir, mbox);
        Open(back, FileAccess.Read, note => { Assert.StartsWith("IPM.Schedule.Meeting.", Value(note, 0x001A)); Assert.Empty(Files(note)); after = About(note); });
        Assert.Equal(before, after);
        var second = new PstExportRunner().Run(back, Path.Combine(dir, "out2"), false);
        Assert.Equal(["meeting-values-kept"], second.Issues.Select(i => i.Code));
        Assert.Equal(text, CalendarOf(second.MboxFiles[0]));
        // Another rule than the one beside the text is not the series of Outlook.
        File.WriteAllText(mbox, File.ReadAllText(mbox).Replace("RRULE:FREQ=", "RRULE:INTERVAL=7;FREQ="));
        Assert.Null(Assert.Single(new MboxParser().Parse(mbox)).Message!.Meeting);
    });

    /// <summary>A series that is damaged, or that does not belong to these times, is reported and not guessed.</summary>
    [Theory]
    [InlineData("short")]
    [InlineData("other start")]
    [InlineData("other zone")]
    [InlineData("other old zone")]
    [InlineData("no zone")]
    [InlineData("no series")]
    [InlineData("not marked")]
    [InlineData("one date")]
    public void SeriesThatIsNotCertain_IsReported(string what) => InFolder(dir =>
    {
        var (text, codes) = Exported(dir, note =>
        {
            WholeSeries(note, "changed", what == "short" ? s => s[..^3] : null);
            PropertyID Of(int id, bool meeting = false) => Id(note, id, meeting ? PropertySetGuid.PSETID_Meeting : PropertySetGuid.PSETID_Appointment)!.Value;
            if (what == "other start") Move(note, new DateTime(2024, 3, 12, 12, 0, 0), new DateTime(2024, 3, 12, 13, 0, 0));
            if (what == "other old zone") Bytes(note, 0x8233, Mail2Pst.Core.Reverse.MeetingZone.Read(Zone("India Standard Time", -330, summer: false))!.OldData());
            if (what == "other zone") Bytes(note, 0x8260, Zone("India Standard Time", -330, summer: false));
            if (what == "no zone") foreach (int id in new[] { 0x825E, 0x825F, 0x8260 }) note.PC.RemoveProperty(Of(id));
            if (what == "no series") note.PC.RemoveProperty(Of(0x8216));
            if (what == "not marked") note.PC.SetBooleanProperty(Of(0x8223), false);
            if (what == "one date") note.PC.SetBooleanProperty(Of(0x000A, true), true);
        });
        Assert.DoesNotContain("BEGIN:VCALENDAR", text);
        Assert.Contains("special-item-partial", codes);
        Assert.DoesNotContain("meeting-values-kept", codes);
    });

    /// <summary>Only the zone of the dates is there, as some programs write it.</summary>
    [Fact]
    public void SeriesWithOnlyTheZoneOfItsDates_IsExportedToo() => InFolder(dir =>
    {
        string pst = Convert(dir, Mail("REQUEST", Calendar("REQUEST")), FromAnna);
        string[] before = [];
        Open(pst, FileAccess.ReadWrite, note =>
        {
            WholeSeries(note, "changed");
            foreach (int id in new[] { 0x825E, 0x825F }) note.PC.RemoveProperty(Id(note, id, PropertySetGuid.PSETID_Appointment)!.Value);
            before = About(note);
        });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Equal(["meeting-values-kept"], report.Issues.Select(i => i.Code));
        Open(Again(dir, report.MboxFiles[0]), FileAccess.Read, note => { Assert.StartsWith("IPM.Schedule.Meeting.", Value(note, 0x001A)); Assert.Equal(before, About(note)); });
    });

    // Outlook puts the day into the ID of one date of a series, and the time it had before into 0x8228.
    private static void OneDate(Note note, DateTime original, byte day)
    {
        PropertyID Of(int id, Guid set) => note.File.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, set));
        byte[] id = note.PC.GetBytesProperty(Of(0x0003, PropertySetGuid.PSETID_Meeting));
        id[16] = 2024 >> 8; id[17] = 2024 & 0xFF; id[18] = 3; id[19] = day;
        note.PC.SetBytesProperty(Of(0x0003, PropertySetGuid.PSETID_Meeting), id);
        note.PC.SetBooleanProperty(Of(0x0005, PropertySetGuid.PSETID_Meeting), true);
        note.PC.SetBooleanProperty(Of(0x000A, PropertySetGuid.PSETID_Meeting), true);
        note.PC.SetDateTimeProperty(Of(0x8228, PropertySetGuid.PSETID_Appointment), original);
        Bytes(note, 0x825E, Zone("Romance Standard Time")); Bytes(note, 0x825F, Zone("Romance Standard Time"));
    }

    private static void OnlyTimeOfSeries(Note note, int time)
    {
        note.PC.RemoveProperty(Id(note, 0x8228, PropertySetGuid.PSETID_Appointment)!.Value);
        note.PC.SetInt32Property(note.File.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x000E, PropertySetGuid.PSETID_Meeting)), time);
    }

    /// <summary>An invitation to one date of a series names the date that it replaces.</summary>
    [Theory]
    [InlineData("REQUEST", false)]
    [InlineData("CANCEL", false)]
    [InlineData("REPLY", false)]
    [InlineData("REQUEST", true)]     // Exchange only has the time of day of the series (MS-OXCICAL 2.1.3.1.1.20.20)
    public void OneDateOfASeries_NamesTheDateAndComesBack(string method, bool timeOfSeries) => InFolder(dir =>
    {
        bool reply = method == "REPLY";
        string pst = Convert(dir, Mail(method, reply ? Calendar(method, people: "ATTENDEE;PARTSTAT=ACCEPTED:mailto:bo@example.org\n") : Calendar(method, method == "CANCEL" ? "STATUS:CANCELLED\n" : "")), reply ? FromBo : FromAnna);
        string[] before = [], after = [];
        // 23:30 UTC on the 10th is the 11th on the clock of the meeting.
        Open(pst, FileAccess.ReadWrite, note => { OneDate(note, new DateTime(2024, 3, 10, 23, 30, 0, DateTimeKind.Utc), 11); if (timeOfSeries) OnlyTimeOfSeries(note, 0 << 12 | 30 << 6); before = About(note); });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Equal(["meeting-values-kept"], report.Issues.Select(i => i.Code));
        string text = CalendarOf(Assert.Single(report.MboxFiles));
        Assert.Contains("\nUID:uid-budget@example.com\nRECURRENCE-ID;TZID=\"Romance Standard Time\":20240311T003000\n", text);
        string back = Again(dir, report.MboxFiles[0]);
        Open(back, FileAccess.Read, note => { Assert.StartsWith("IPM.Schedule.Meeting.", Value(note, 0x001A)); Assert.Empty(Files(note)); after = About(note); });
        Assert.Equal(before, after);
        var second = new PstExportRunner().Run(back, Path.Combine(dir, "out2"), false);
        Assert.Equal(["meeting-values-kept"], second.Issues.Select(i => i.Code));
        Assert.Equal(text, CalendarOf(second.MboxFiles[0]));
    });

    private static void Propose(Note note, DateTime from, DateTime to)
    {
        PropertyID Of(int id) => note.File.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, PropertySetGuid.PSETID_Appointment));
        note.PC.SetBooleanProperty(Of(0x8257), true);
        note.PC.SetDateTimeProperty(Of(0x8250), DateTime.SpecifyKind(from, DateTimeKind.Utc));
        note.PC.SetDateTimeProperty(Of(0x8251), DateTime.SpecifyKind(to, DateTimeKind.Utc));
        note.PC.SetInt32Property(Of(0x8256), (int)(to - from).TotalMinutes);
    }

    /// <summary>Exchange also stores the length of another time when there is none. Then it is 0, which says nothing. Any other number is kept.</summary>
    [Theory]
    [InlineData("REPLY", 0)]
    [InlineData("REPLY", 30)]
    [InlineData("REQUEST", 0)]
    [InlineData("REQUEST", 30)]
    public void LengthOfNoOtherTime_IsNoDifference(string method, int minutes) => InFolder(dir =>
    {
        bool reply = method == "REPLY";
        string pst = Convert(dir, Mail(method, reply ? Calendar(method, people: "ATTENDEE;PARTSTAT=ACCEPTED:mailto:bo@example.org\n") : Calendar(method)), reply ? FromBo : FromAnna);
        Open(pst, FileAccess.ReadWrite, note =>
        {
            note.PC.RemoveProperty((PropertyID)PropertyNameToIDMap.ResolveStringNamedProperty(note.File, 2, MeetingWriter.Mark)!.Value);     // not from us
            note.PC.SetInt32Property(note.File.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x8256, PropertySetGuid.PSETID_Appointment)), minutes);
        });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Equal(minutes == 0 ? [] : ["meeting-values-kept"], report.Issues.Select(i => i.Code));
        Assert.Equal(minutes != 0, CalendarOf(Assert.Single(report.MboxFiles)).Contains("/8256/", StringComparison.Ordinal));
    });

    /// <summary>The check of the export looks at that number itself, also when the text leaves it out.</summary>
    [Fact]
    public void LengthThatTheTextLeavesOut_IsFound() => InFolder(dir =>
    {
        string pst = Convert(dir, Mail("REQUEST", Calendar("REQUEST")), FromAnna);
        Open(pst, FileAccess.ReadWrite, note =>
        {
            note.PC.RemoveProperty((PropertyID)PropertyNameToIDMap.ResolveStringNamedProperty(note.File, 2, MeetingWriter.Mark)!.Value);     // not from us
            note.PC.SetInt32Property(note.File.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x8256, PropertySetGuid.PSETID_Appointment)), 30);
        });
        var report = new PstExportRunner(warn => new WithoutValues(warn)).Run(pst, Path.Combine(dir, "out"), false);
        Assert.Contains("content-changed", report.Issues.Select(i => i.Code));
    });

    private sealed class WithoutValues(Action<string>? warn) : IMimeReconstructor
    {
        public MimeKit.MimeMessage Reconstruct(PstMailMessage message)
        {
            MimeKit.MimeMessage mime = new MimeReconstructor(warn).Reconstruct(message);
            foreach (var part in mime.BodyParts.OfType<MimeKit.TextPart>().Where(p => p.ContentType.IsMimeType("text", "calendar")))
            {
                string less = System.Text.RegularExpressions.Regex.Replace(part.Text, "X-CONTINUMAIL-(VALUE|SEAL):[^\n]*\n( [^\n]*\n)*", "");
                Assert.NotEqual(part.Text, less);
                part.Text = less;
            }
            return mime;
        }
    }

    /// <summary>The day of a date is one on the clock of the meeting. The check of the export does not take the same moment in UTC for it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DateInUtcOfAMeetingWithAZone_IsFound(bool utc) => InFolder(dir =>
    {
        string pst = Convert(dir, Mail("REQUEST", Calendar("REQUEST")), FromAnna);
        Open(pst, FileAccess.ReadWrite, note => OneDate(note, new DateTime(2024, 3, 11, 13, 0, 0, DateTimeKind.Utc), 11));
        var report = new PstExportRunner(warn => new Rewritten(warn, l => utc && l == "RECURRENCE-ID;TZID=\"Romance Standard Time\":20240311T140000" ? "RECURRENCE-ID:20240311T130000Z" : l)).Run(pst, Path.Combine(dir, "out"), false);
        Assert.Contains(utc ? "\nRECURRENCE-ID:20240311T130000Z\n" : "\nRECURRENCE-ID;TZID=\"Romance Standard Time\":20240311T140000\n", CalendarOf(Assert.Single(report.MboxFiles)));
        Assert.Equal(utc, report.Issues.Any(i => i.Code == "content-changed"));
    });

    /// <summary>The clocks change within the first date: 27 hours on the clock, and 26 that pass. For each later date Outlook takes the 27, and Thunderbird the 26.</summary>
    [Fact]
    public void SeriesWhoseFirstDateCrossesAChangeOfTheClock_IsNotTakenOrTold() => InFolder(dir =>
    {
        const string first = "DTSTART;TZID=Europe/Copenhagen:20270327T130000\n", last = "DTEND;TZID=Europe/Copenhagen:20270328T160000\n";
        string Of(string from, string to, string more) => Mail("REQUEST", Calendar("REQUEST", more, from, to).Replace("BEGIN:VEVENT", Copenhagen + "BEGIN:VEVENT"));
        RoundTripFrom(FromAnna, "invitation", Of(first, last, "RRULE:FREQ=WEEKLY;COUNT=3\n"), note => { Assert.Equal("IPM.Note", Value(note, 0x001A)); Assert.Single(Files(note)); });
        RoundTripFrom(FromAnna, null, Of(first, last, ""), note => Assert.Equal("IPM.Schedule.Meeting.Request", Value(note, 0x001A)));
        // Outlook can have such a series. A week earlier the same one says the same in both programs.
        string pst = Convert(dir, Of(first.Replace("0327", "0320"), last.Replace("0328", "0321"), "RRULE:FREQ=WEEKLY;COUNT=3\n"), FromAnna);
        Assert.Contains("\nRRULE:", Text());
        Open(pst, FileAccess.ReadWrite, note =>
        {
            var zone = Mail2Pst.Core.Reverse.MeetingZone.Read(note.PC.GetBytesProperty(Id(note, 0x825E, PropertySetGuid.PSETID_Appointment)!.Value))!;
            Bytes(note, 0x8216, MeetingPattern.Of(["RRULE:FREQ=WEEKLY;COUNT=3"], new(2027, 3, 27, 13, 0, 0), new(2027, 3, 28, 16, 0, 0), false, zone)!.Data);
            Move(note, new DateTime(2027, 3, 27, 12, 0, 0), new DateTime(2027, 3, 28, 14, 0, 0));
        });
        Assert.DoesNotContain("\nRRULE:", Text("special-item-partial"));

        string Text(params string[] codes)
        {
            var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out" + codes.Length), false);
            Assert.Equal(codes, report.Issues.Select(i => i.Code));
            return File.ReadAllText(Assert.Single(report.MboxFiles));
        }
    });

    /// <summary>The last Friday of February is the fourth one until 2036. The check of the export finds the other rule all the same.</summary>
    [Theory]
    [InlineData(1, "-1FR")]
    [InlineData(1, "4FR")]
    [InlineData(3, "4FR")]
    public void AnotherRuleThatDiffersOnlyAfterManyYears_IsFound(int interval, string written) => InFolder(dir =>
    {
        string rule = $"RRULE:FREQ=YEARLY;INTERVAL={interval};BYMONTH=2;BYDAY=-1FR\n";
        string pst = Convert(dir, Mail("REQUEST", Calendar("REQUEST", rule, "DTSTART:20090227T130000Z\n", "DTEND:20090227T140000Z\n")), FromAnna);
        Open(pst, FileAccess.ReadWrite, note => { foreach (var (id, set) in new[] { (0x8208, PropertySetGuid.PSETID_Appointment), (0x0002, PropertySetGuid.PSETID_Meeting) }) note.PC.SetStringProperty(Id(note, id, set)!.Value, "Room 9"); });
        var report = new PstExportRunner(warn => new Rewritten(warn, l => l.StartsWith("RRULE:") ? l.Replace("-1FR", written) : l)).Run(pst, Path.Combine(dir, "out"), false);
        Assert.Contains($"BYDAY={written}", File.ReadAllText(Assert.Single(report.MboxFiles)));
        Assert.Equal(written == "4FR", report.Issues.Any(i => i.Code == "content-changed"));
    });

    /// <summary>What an export would say wrongly about a series and its reminder. The check finds each by the values in the PST.</summary>
    [Theory]
    [InlineData("nothing", "", "", null)]
    [InlineData("no reminder", "(BEGIN:VALARM|ACTION:DISPLAY|DESCRIPTION:REMINDER|TRIGGER.*|END:VALARM)", "", "content-changed")]
    [InlineData("another end", "UNTIL=20270409T", "UNTIL=20270416T", "content-changed")]
    [InlineData("a date is not left out", "EXDATE.*", "", "content-changed")]
    [InlineData("a zone too much", "BEGIN:VEVENT", "BEGIN:VTIMEZONE\nTZID:India Standard Time\nBEGIN:STANDARD\nDTSTART:16010101T000000\nTZOFFSETFROM:+0530\nTZOFFSETTO:+0530\nEND:STANDARD\nEND:VTIMEZONE\nBEGIN:VEVENT", "part-added")]
    public void SeriesThatTheExportTellsWrongly_IsFound(string what, string from, string to, string? code) => InFolder(dir =>
    {
        const string rule = "RRULE:FREQ=WEEKLY;UNTIL=20270409T120000Z\nEXDATE;TZID=Europe/Copenhagen:20270326T140000\n";
        string calendar = Calendar("REQUEST", rule + Alarm(":-PT15M"), "DTSTART;TZID=Europe/Copenhagen:20270312T140000\n", "DTEND;TZID=Europe/Copenhagen:20270312T150000\n").Replace("BEGIN:VEVENT", Copenhagen + "BEGIN:VEVENT");
        string pst = Convert(dir, Mail("REQUEST", calendar), FromAnna);
        Open(pst, FileAccess.ReadWrite, note => { foreach (var (id, set) in new[] { (0x8208, PropertySetGuid.PSETID_Appointment), (0x0002, PropertySetGuid.PSETID_Meeting) }) note.PC.SetStringProperty(Id(note, id, set)!.Value, "Room 9"); });
        var report = new PstExportRunner(warn => new Rewritten(warn, l => from.Length == 0 ? l : System.Text.RegularExpressions.Regex.Replace(l, "^" + from + "$|(?<=;)" + from, to))).Run(pst, Path.Combine(dir, "out"), false);
        Assert.True(report.Issues.Select(i => i.Code).Where(c => c is "content-changed" or "part-added").SequenceEqual(code is null ? [] : [code]), what + ": " + string.Join(",", report.Issues.Select(i => i.Code)) + "\n" + CalendarOf(Assert.Single(report.MboxFiles)));
    });

    private sealed class Rewritten(Action<string>? warn, Func<string, string> change) : IMimeReconstructor
    {
        public MimeKit.MimeMessage Reconstruct(PstMailMessage message)
        {
            MimeKit.MimeMessage mime = new MimeReconstructor(warn).Reconstruct(message);
            foreach (var part in mime.BodyParts.OfType<MimeKit.TextPart>().Where(p => p.ContentType.IsMimeType("text", "calendar")))
            {
                List<string> lines = Mail2Pst.Core.Calendar.IcalParseSupport.UnfoldIcalLines(part.Text).Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).SelectMany(l => change(l).Split('\n')).Where(l => l.Length > 0).ToList();
                // With a seal that fits, so that only the changed line is wrong.
                if (lines.FindIndex(l => l.StartsWith("X-CONTINUMAIL-SEAL:", StringComparison.Ordinal)) is >= 0 and var seal) lines[seal] = MeetingValue.SealOf(lines);
                part.Text = string.Concat(lines.Select(l => l + "\r\n"));
            }
            return mime;
        }
    }

    /// <summary>An answer with another time names that time and the first one (MS-OXCICAL 2.1.3.1.1.20.58), and comes back.</summary>
    [Theory]
    [InlineData("TENTATIVE", false, false)]
    [InlineData("DECLINED", true, false)]
    [InlineData("TENTATIVE", true, true)]
    public void AnswerWithAnotherTime_NamesBothTimesAndComesBack(string answer, bool zone, bool oneDate) => InFolder(dir =>
    {
        string pst = Convert(dir, Mail("REPLY", Calendar("REPLY", people: $"ATTENDEE;PARTSTAT={answer}:mailto:bo@example.org\n")), FromBo);
        string[] before = [], after = [];
        Open(pst, FileAccess.ReadWrite, note =>
        {
            if (oneDate) OneDate(note, new DateTime(2024, 3, 10, 23, 30, 0, DateTimeKind.Utc), 11);
            else if (zone) { Bytes(note, 0x825E, Zone("Romance Standard Time")); Bytes(note, 0x825F, Zone("Romance Standard Time")); }
            Propose(note, new DateTime(2024, 4, 2, 7, 0, 0), new DateTime(2024, 4, 2, 7, 45, 0));
            before = About(note);
        });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Equal(oneDate ? ["meeting-values-kept"] : [], report.Issues.Select(i => i.Code));
        string mbox = Assert.Single(report.MboxFiles), text = CalendarOf(mbox);
        Assert.Contains("method=COUNTER", File.ReadAllText(mbox));
        Assert.Contains("\nMETHOD:COUNTER\n", text);
        Assert.Contains(zone ? "\nDTSTART;TZID=\"Romance Standard Time\":20240402T090000\nDTEND;TZID=\"Romance Standard Time\":20240402T094500\n" : "\nDTSTART:20240402T070000Z\nDTEND:20240402T074500Z\n", text);
        Assert.Contains("\nX-MS-OLK-ORIGINALSTART:20240312T130000Z\nX-MS-OLK-ORIGINALEND:20240312T140000Z\n", text);
        Assert.Contains(";PARTSTAT=" + answer + ":", text.Replace("\n ", ""));
        string back = Again(dir, mbox);
        Open(back, FileAccess.Read, note => { Assert.Equal("IPM.Schedule.Meeting.Resp." + (answer == "DECLINED" ? "Neg" : "Tent"), Value(note, 0x001A)); Assert.Empty(Files(note)); after = About(note); });
        Assert.Equal(before, after);
        var second = new PstExportRunner().Run(back, Path.Combine(dir, "out2"), false);
        Assert.Equal(oneDate ? ["meeting-values-kept"] : [], second.Issues.Select(i => i.Code));
        Assert.Equal(text, CalendarOf(second.MboxFiles[0]));
    });

    /// <summary>One that Outlook or Exchange sent to Thunderbird is one in Outlook again. Without the first time nobody knows what the answer is about.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnswerWithAnotherTimeOfSomebodyElse_NeedsTheFirstTime(bool known) => InFolder(dir =>
    {
        string calendar = Calendar("COUNTER", known ? "X-MS-OLK-ORIGINALSTART:20240311T130000Z\nX-MS-OLK-ORIGINALEND:20240311T143000Z\n" : "", people: "ATTENDEE;PARTSTAT=TENTATIVE:mailto:bo@example.org\n");
        string pst = Convert(dir, Mail("COUNTER", calendar), FromBo, known ? null : "invitation");
        Open(pst, FileAccess.Read, note =>
        {
            Assert.Equal(known ? "IPM.Schedule.Meeting.Resp.Tent" : "IPM.Note", Value(note, 0x001A));
            if (!known) { Assert.Single(Files(note)); return; }
            Assert.Equal((new DateTime(2024, 3, 11, 13, 0, 0), new DateTime(2024, 3, 11, 14, 30, 0)), (Time(note, 0x820D), Time(note, 0x820E)));
            Assert.Equal((new DateTime(2024, 3, 12, 13, 0, 0), new DateTime(2024, 3, 12, 14, 0, 0)), (Time(note, 0x8250), Time(note, 0x8251)));
            Assert.Equal((90, 60), (Number(note, 0x8213), Number(note, 0x8256)));
            Assert.True(note.PC.GetBooleanProperty(Id(note, 0x8257, PropertySetGuid.PSETID_Appointment)!.Value));
        });
    });

    /// <summary>Another time that is not whole, or is about something it cannot be about, is reported.</summary>
    [Theory]
    [InlineData("no end")]
    [InlineData("end first")]
    [InlineData("invitation")]
    [InlineData("series")]
    [InlineData("whole days")]
    public void OtherTimeThatIsNotCertain_IsReported(string what) => InFolder(dir =>
    {
        string pst = Convert(dir, what == "invitation" ? Mail("REQUEST", Calendar("REQUEST")) : Mail("REPLY", Calendar("REPLY", people: "ATTENDEE;PARTSTAT=TENTATIVE:mailto:bo@example.org\n")), what == "invitation" ? FromAnna : FromBo);
        Open(pst, FileAccess.ReadWrite, note =>
        {
            if (what == "series") WholeSeries(note, "daily");
            if (what == "whole days") { Move(note, new DateTime(2024, 3, 11, 23, 0, 0), new DateTime(2024, 3, 12, 23, 0, 0)); note.PC.SetBooleanProperty(Id(note, 0x8215, PropertySetGuid.PSETID_Appointment)!.Value, true); Bytes(note, 0x825E, Zone("Romance Standard Time")); Bytes(note, 0x825F, Zone("Romance Standard Time")); }
            Propose(note, new DateTime(2024, 4, 2, 7, 0, 0), new DateTime(2024, 4, 2, what == "end first" ? 6 : 8, 0, 0));
            if (what == "no end") note.PC.RemoveProperty(Id(note, 0x8251, PropertySetGuid.PSETID_Appointment)!.Value);
        });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.DoesNotContain("BEGIN:VCALENDAR", File.ReadAllText(Assert.Single(report.MboxFiles)));
        Assert.Contains("special-item-partial", report.Issues.Select(i => i.Code));
    });

    /// <summary>The day in the ID and the time it had must be the same date, or the text would name another one.</summary>
    [Theory]
    [InlineData("other day")]
    [InlineData("no time")]
    [InlineData("impossible time")]
    [InlineData("half")]
    [InlineData("time of a whole day")]
    public void OneDateThatIsNotCertain_IsReported(string what) => InFolder(dir =>
    {
        var (text, codes) = Exported(dir, note =>
        {
            OneDate(note, new DateTime(2024, 3, 10, 23, 30, 0, DateTimeKind.Utc), (byte)(what == "other day" ? 10 : 11));
            if (what == "no time") note.PC.RemoveProperty(Id(note, 0x8228, PropertySetGuid.PSETID_Appointment)!.Value);
            if (what == "impossible time") OnlyTimeOfSeries(note, 25 << 12);
            if (what == "time of a whole day")
            {
                Move(note, new DateTime(2024, 3, 11, 23, 0, 0), new DateTime(2024, 3, 12, 23, 0, 0));
                note.PC.SetBooleanProperty(Id(note, 0x8215, PropertySetGuid.PSETID_Appointment)!.Value, true);
            }
            if (what == "half") note.PC.SetBooleanProperty(Id(note, 0x0005, PropertySetGuid.PSETID_Meeting)!.Value, false);
        });
        Assert.DoesNotContain("BEGIN:VCALENDAR", text);
        Assert.Contains("special-item-partial", codes);
    });

    /// <summary>Without the zone nobody knows which days Outlook means, and a time after midnight is no whole day.</summary>
    [Theory]
    [InlineData("no zone", 23)]
    [InlineData("one zone", 23)]
    [InlineData("later", 22)]
    public void WholeDayThatIsNotCertain_IsReported(string what, int hour) => InFolder(dir =>
    {
        var (text, codes) = Exported(dir, note =>
        {
            Move(note, new DateTime(2024, 3, 11, hour, 0, 0), new DateTime(2024, 3, 12, 23, 0, 0));
            note.PC.SetBooleanProperty(Id(note, 0x8215, PropertySetGuid.PSETID_Appointment)!.Value, true);
            if (what != "no zone") Bytes(note, 0x825E, Zone("Romance Standard Time"));
            if (what == "later") Bytes(note, 0x825F, Zone("Romance Standard Time"));
        });
        Assert.DoesNotContain("BEGIN:VCALENDAR", text);
        Assert.Contains("special-item-partial", codes);
    });

    // 00:30 UTC on 27 October is 02:30 in summer time, and 01:30 UTC is 02:30 again. With a zone the text cannot tell the second from the first, and Thunderbird takes the first for the second.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void HourThatComesTwice_IsNotMixedUp(int hour) => InFolder(dir =>
    {
        var (text, codes) = Exported(dir, note =>
        {
            Move(note, new DateTime(2024, 10, 27, hour, 30, 0), new DateTime(2024, 10, 27, hour, 30, 0));
            Bytes(note, 0x825E, Zone("Romance Standard Time")); Bytes(note, 0x825F, Zone("Romance Standard Time"));
        });
        Assert.Contains($"\nDTSTART:20241027T0{hour}3000Z\n", text);
        Assert.Contains("meeting-values-kept", codes);
    });

    // What follows from other values is not a loss. Everything else must be reported.
    [Theory]
    [InlineData("same people", false)]
    [InlineData("other people", true)]
    [InlineData("class", false)]
    [InlineData("other class", true)]
    [InlineData("span", false)]
    [InlineData("other span", true)]
    [InlineData("label", false)]
    [InlineData("label alone", true)]
    [InlineData("damaged zone", true)]
    [InlineData("old place", true)]
    [InlineData("shown as free", true)]
    [InlineData("shown as busy after the answer", false)]
    [InlineData("length", true)]
    [InlineData("other end", true)]
    [InlineData("online meeting", true)]
    [InlineData("time of an answer", true)]
    [InlineData("nobody unsendable", false)]
    [InlineData("somebody unsendable", true)]
    [InlineData("first invitation", false)]
    [InlineData("out of date", true)]
    [InlineData("last version", false)]
    [InlineData("other last version", true)]
    [InlineData("part of a second", false)]
    [InlineData("start within a second", true)]
    public void HiddenValue_IsReportedUnlessTheTextHasIt(string what, bool reported) => InFolder(dir =>
    {
        var (text, codes) = Exported(dir, note =>
        {
            PropertyID Of(int id, bool meeting = false) => note.File.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, meeting ? PropertySetGuid.PSETID_Meeting : PropertySetGuid.PSETID_Appointment));
            note.PC.SetInt32Property(Of(0x8201), 4);   // so that the text is made anew
            switch (what)
            {
                case "same people": note.PC.SetStringProperty(Of(0x8238), "bo@example.org"); note.PC.SetStringProperty(Of(0x823B), "Bo Example"); break;
                case "other people": note.PC.SetStringProperty(Of(0x8238), "Bo Example; Carl Example"); break;
                case "class": note.PC.SetStringProperty(Of(0x0024, true), "IPM.Appointment"); break;
                case "other class": note.PC.SetStringProperty(Of(0x0024, true), "IPM.Appointment.Example"); break;
                case "span" or "other span":
                    note.PC.SetDateTimeProperty(Of(0x8235), new DateTime(2024, 3, 12, 13, 0, 0, DateTimeKind.Utc));
                    note.PC.SetDateTimeProperty(Of(0x8236), new DateTime(2024, 3, 12, what == "span" ? 14 : 15, 0, 0, DateTimeKind.Utc));
                    break;
                case "label" or "label alone":
                    note.PC.SetStringProperty(Of(0x8234), "(UTC+01:00) Brussels, Copenhagen, Madrid, Paris");
                    if (what == "label") { Bytes(note, 0x825E, Zone("Romance Standard Time")); Bytes(note, 0x825F, Zone("Romance Standard Time")); }
                    break;
                case "damaged zone": Bytes(note, 0x825E, [2, 1, 9, 0, 2, 0, 200, 0]); break;
                case "nobody unsendable": Bytes(note, 0x825D, [1, 0, 0, 0, 0, 0, 0, 0]); break;
                case "somebody unsendable": Bytes(note, 0x825D, [1, 0, 0, 0, 1, 0, 0, 0, 9]); break;
                case "first invitation": note.PC.SetInt32Property(Of(0x0026, true), 1); break;
                case "out of date": note.PC.SetInt32Property(Of(0x0026, true), 0x80000); break;
                case "last version": note.PC.SetInt32Property(Of(0x8203), 4); break;
                case "other last version": note.PC.SetInt32Property(Of(0x8203), 5); break;
                case "part of a second": note.PC.SetDateTimeProperty(Of(0x001A, true), new DateTime(2024, 3, 5, 9, 0, 0, 250, DateTimeKind.Utc)); break;
                case "start within a second": note.PC.SetDateTimeProperty(Of(0x820D), new DateTime(2024, 3, 12, 13, 0, 0, 250, DateTimeKind.Utc)); break;
                case "shown as free": note.PC.SetInt32Property(Of(0x8205), 0); break;
                case "shown as busy after the answer": note.PC.SetInt32Property(Of(0x8205), 2); break;
                case "length": note.PC.SetInt32Property(Of(0x8213), 45); break;
                case "other end": note.PC.SetDateTimeProperty((PropertyID)0x0061, new DateTime(2024, 3, 12, 17, 0, 0, DateTimeKind.Utc)); break;
                case "online meeting": note.PC.SetStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(note.File, 2, "OnlineMeetingExternalLink"), "https://meet.example.com/1"); break;
                case "time of an answer": note.PC.SetDateTimeProperty(Of(0x0001, true), new DateTime(2024, 3, 6, 9, 0, 0, DateTimeKind.Utc)); break;
                case "old place": note.PC.SetStringProperty(Of(0x0028, true), "Old room"); break;
            }
        });
        Assert.Contains("\nSEQUENCE:4\n", text);
        Assert.Equal(reported, codes.Contains("meeting-values-kept"));
        Assert.DoesNotContain("special-item-partial", codes);   // nothing is lost
        if (reported) Assert.Contains("\nX-CONTINUMAIL-VALUE:", text);
        Assert.DoesNotContain("content-changed", codes);
    });

    // Review 21. The people of the mail: the stored header fields know whether it also went to the organiser.
    [Theory]
    [InlineData("To: Bo Example <bo@example.org>", "To: Bo Example <bo@example.org>", false)]
    [InlineData("To: Anna Example <anna@example.com>, Bo Example <bo@example.org>", "To: Bo Example <bo@example.org>, Anna Example <anna@example.com>", false)]
    [InlineData("To: Bo Example <bo@example.org>", "To: Bo Example <bo@example.org>", true)]
    [InlineData("", "To: Bo Example <bo@example.org>", false)]
    public void Organiser_IsAReceiverOnlyWhenTheHeadersSaySo(string stored, string expected, bool series) => InFolder(dir =>
    {
        var (text, codes) = Exported(dir, note =>
        {
            note.AddRecipients([new MessageRecipient("Anna Example", "anna@example.com", true, RecipientType.To)]);
            string all = note.PC.GetStringProperty((PropertyID)0x007D);
            note.PC.SetStringProperty((PropertyID)0x007D, all.Replace("To: Bo Example <bo@example.org>\r\n", stored.Length == 0 ? "" : stored + "\r\n"));
            if (series) note.PC.SetBooleanProperty(Id(note, 0x8223, PropertySetGuid.PSETID_Appointment)!.Value, true);
        });
        Assert.Contains("\n" + expected + "\n", text);
        Assert.Equal(series, codes.Contains("special-item-partial"));
        Assert.DoesNotContain("content-changed", codes);
        if (!series) Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, "\nATTENDEE"));
    });

    /// <summary>The import leaves the subject as it came. When Outlook has only the title of the meeting later, the user took the rest away.</summary>
    [Theory]
    [InlineData("REQUEST", "Budget meeting")]
    [InlineData("REQUEST", "Budget")]
    [InlineData("CANCEL", "Budget meeting")]
    public void SubjectShortenedToTheTitle_IsKept(string method, string now) => InFolder(dir =>
    {
        string pst = Convert(dir, Mail(method, Calendar(method, method == "CANCEL" ? "STATUS:CANCELLED\n" : "")), FromAnna);
        Open(pst, FileAccess.ReadWrite, note =>
        {
            Assert.Equal("Invitation: Budget meeting", Value(note, 0x0070));
            foreach (int id in new[] { 0x0037, 0x0E1D }) note.PC.SetStringProperty((PropertyID)id, now);
        });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Contains("\nSubject: " + now + "\n", File.ReadAllText(Assert.Single(report.MboxFiles)).ReplaceLineEndings("\n"));
        Assert.Empty(report.Issues.Select(i => i.Code));
    });

    /// <summary>Outlook itself shows only the title. As long as nobody edited it (0x3016), any part of the subject that came counts as that title.</summary>
    [Theory]
    [InlineData(true, "Invitation: Budget meeting")]
    [InlineData(false, "Budget")]
    public void TitleThatOutlookShows_IsAnEditOnlyWhenOutlookSaysSo(bool fresh, string expected) => InFolder(dir =>
    {
        string pst = Convert(dir, Mail("REQUEST", Calendar("REQUEST")), FromAnna);
        Open(pst, FileAccess.ReadWrite, note =>
        {
            note.PC.RemoveProperty((PropertyID)PropertyNameToIDMap.ResolveStringNamedProperty(note.File, 2, MeetingWriter.Mark)!.Value);     // not from us
            foreach (int id in new[] { 0x0037, 0x0E1D }) note.PC.SetStringProperty((PropertyID)id, "Budget");
            if (fresh) note.PC.SetBooleanProperty((PropertyID)0x3016, true); else note.PC.RemoveProperty((PropertyID)0x3016);
        });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Contains("\nSubject: " + expected + "\n", File.ReadAllText(Assert.Single(report.MboxFiles)).ReplaceLineEndings("\n"));
        Assert.DoesNotContain("content-changed", report.Issues.Select(i => i.Code));
    });

    /// <summary>What a room answered is a value of the PST like any other.</summary>
    [Theory]
    [InlineData("bo@example.org", "Bo Example", RecipientType.To)]
    [InlineData("room7@example.org", "Room Synthetic 7", RecipientType.Bcc)]
    public void AnswerOfAGuestThatChanged_IsTheNewOne(string address, string name, RecipientType kind) => InFolder(dir =>
    {
        string pst = Convert(dir, Mail("REQUEST", Calendar("REQUEST")), FromAnna);
        if (kind == RecipientType.Bcc)
        {
            Open(pst, FileAccess.ReadWrite, note => note.AddRecipients([new MessageRecipient(name, address, false, kind)]));
            pst = Again(dir, new PstExportRunner().Run(pst, Path.Combine(dir, "first"), false).MboxFiles[0]);
        }
        Open(pst, FileAccess.ReadWrite, note =>
        {
            int row = Enumerable.Range(0, note.RecipientCount).Single(r => note.RecipientsTable.GetStringProperty(r, PropertyID.PidTagEmailAddress) == address);
            note.RecipientsTable.SetInt32Property(row, PropertyID.PidTagRecipientTrackStatus, 4);
        });
        Open(pst, FileAccess.Read, note => Assert.Contains(People(note), p => p.EndsWith(address + " 4", StringComparison.Ordinal)));
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Matches("PARTSTAT=DECLINED[^\n]*:mailto:" + address, CalendarOf(Assert.Single(report.MboxFiles)).Replace("\n ", ""));
        Assert.Empty(report.Issues.Select(i => i.Code));
    });

    /// <summary>Exchange can have the room among the guests too. The two rows can differ, and the text says both.</summary>
    [Fact]
    public void RoomWithTwoAnswers_KeepsBoth() => InFolder(dir =>
    {
        string pst = Convert(dir, Mail("REQUEST", Calendar("REQUEST")), FromAnna);
        string[] before = [];
        Open(pst, FileAccess.ReadWrite, note =>
        {
            note.AddRecipients([new MessageRecipient("Room Synthetic 7", "room7@example.org", false, RecipientType.Bcc)]);
            note.AddRecipients([new MessageRecipient("Room Synthetic 7", "room7@example.org", false, RecipientType.To) { ResponseStatus = 3 }]);
            before = People(note);
        });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Empty(report.Issues.Select(i => i.Code));
        string text = CalendarOf(Assert.Single(report.MboxFiles)).Replace("\n ", "");
        Assert.Matches("ROLE=NON-PARTICIPANT;PARTSTAT=NEEDS-ACTION[^\n]*:mailto:room7@", text);
        Assert.Matches("7\";PARTSTAT=ACCEPTED[^\n]*:mailto:room7@", text);
        Open(Again(dir, report.MboxFiles[0]), FileAccess.Read, note => { Assert.StartsWith("IPM.Schedule.Meeting.", Value(note, 0x001A)); Assert.Equal(before, People(note)); });
    });

    private static string[] People(MessageObject note)
    {
        var table = note.RecipientsTable;
        return Enumerable.Range(0, note.RecipientCount).Select(r => $"{table.GetInt32Property(r, PropertyID.PidTagRecipientType)} {table.GetStringProperty(r, PropertyID.PidTagDisplayName)} {table.GetStringProperty(r, PropertyID.PidTagEmailAddress)} {table.GetInt32Property(r, PropertyID.PidTagRecipientTrackStatus) ?? 0}").Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>Outlook has a room or another resource as a person of the third kind (MS-OXOCAL 2.2.4.10.7), as it has a blind copy. It comes back as one.</summary>
    [Theory]
    [InlineData("REQUEST", 0, false)]
    [InlineData("REQUEST", 3, false)]
    [InlineData("CANCEL", 0, false)]
    [InlineData("REQUEST", 0, true)]      // Exchange can have the room among the guests too
    public void Room_StaysARoom(string method, int answered, bool twice) => InFolder(dir =>
    {
        string pst = Convert(dir, Mail(method, Calendar(method, method == "CANCEL" ? "STATUS:CANCELLED\n" : "")), FromAnna);
        string[] before = [], after = [];
        Open(pst, FileAccess.ReadWrite, note =>
        {
            note.AddRecipients([new MessageRecipient("Room Synthetic 7", "room7@example.org", false, RecipientType.Bcc) { ResponseStatus = answered }]);
            if (twice) note.AddRecipients([new MessageRecipient("Room Synthetic 7", "room7@example.org", false, RecipientType.To) { ResponseStatus = answered }]);
            before = People(note);
        });
        Assert.Equal(twice ? 3 : 2, before.Length);
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Empty(report.Issues.Select(i => i.Code));
        string text = CalendarOf(Assert.Single(report.MboxFiles));
        Assert.Contains("ATTENDEE;CN=\"Room Synthetic 7\";CUTYPE=RESOURCE;ROLE=NON-PARTICIPANT;PARTSTAT=" + (answered == 3 ? "ACCEPTED" : "NEEDS-ACTION"), text.Replace("\n ", ""));
        string back = Again(dir, report.MboxFiles[0]);
        Open(back, FileAccess.Read, note => { Assert.StartsWith("IPM.Schedule.Meeting.", Value(note, 0x001A)); Assert.Empty(Files(note)); after = People(note); });
        Assert.Equal(before, after);
        var second = new PstExportRunner().Run(back, Path.Combine(dir, "out2"), false);
        Assert.Empty(second.Issues.Select(i => i.Code));
        Assert.Equal(text, CalendarOf(second.MboxFiles[0]));
    });

    /// <summary>The rows with a room in the next test differ from this one in one thing each.</summary>
    [Fact]
    public void RoomOfTheMailAndTheCalendar_IsAMeeting() =>
        RoundTripFrom(FromAnna.Replace("To: Bo Example <bo@example.org>", "To: Bo Example <bo@example.org>\nBcc: Room <room7@example.org>"), null, Mail("REQUEST", Calendar("REQUEST").Replace("ATTENDEE;PARTSTAT",
            "ATTENDEE;CUTYPE=RESOURCE;ROLE=NON-PARTICIPANT;RSVP=TRUE:mailto:room7@example.org\nATTENDEE;PARTSTAT")), note => Assert.Equal("IPM.Schedule.Meeting.Request", Value(note, 0x001A)));

    // Outlook shows the people of the mail as the guests, and has no place for these values.
    [Theory]
    [InlineData("To: Bo Example <bo@example.org>, List <list@example.org>", "", "")]
    [InlineData("To: Bo Example <bo@example.org>\nBcc: Carl Example <carl@example.net>", "", "")]
    [InlineData("To: Bo Example <bo@example.org>\nBcc: Carl Example <carl@example.net>", "ATTENDEE;PARTSTAT", "ATTENDEE;CUTYPE=RESOURCE;ROLE=NON-PARTICIPANT;RSVP=TRUE:mailto:room7@example.org\nATTENDEE;PARTSTAT")]
    [InlineData("To: Bo Example <bo@example.org>", "ATTENDEE;PARTSTAT", "ATTENDEE;CUTYPE=RESOURCE;ROLE=NON-PARTICIPANT;RSVP=TRUE:mailto:room7@example.org\nATTENDEE;PARTSTAT")]
    [InlineData("To: Bo Example <bo@example.org>\nBcc: Room <room7@example.org>", "ATTENDEE;PARTSTAT", "ATTENDEE;CUTYPE=ROOM;ROLE=NON-PARTICIPANT;RSVP=TRUE:mailto:room7@example.org\nATTENDEE;PARTSTAT")]
    [InlineData("To: Bo Example <bo@example.org>\nBcc: Room <room7@example.org>", "ATTENDEE;PARTSTAT", "ATTENDEE;CUTYPE=RESOURCE;ROLE=NON-PARTICIPANT;CN=Other;RSVP=TRUE:mailto:room7@example.org\nATTENDEE;PARTSTAT")]
    [InlineData("To: Bo Example <bo@example.org>\nBcc: Room <room7@example.org>", "ATTENDEE;PARTSTAT", "ATTENDEE;CUTYPE=RESOURCE;ROLE=REQ-PARTICIPANT;RSVP=TRUE:mailto:room7@example.org\nATTENDEE;PARTSTAT")]
    [InlineData("To: Bo Example <bo@example.org>\nBcc: Room <room7@example.org>, Room <room7@example.org>", "ATTENDEE;PARTSTAT", "ATTENDEE;CUTYPE=RESOURCE;ROLE=NON-PARTICIPANT;RSVP=TRUE:mailto:room7@example.org\nATTENDEE;PARTSTAT")]
    [InlineData("To: Bo Example <bo@example.org>\nBcc: Rooms: Room <room7@example.org>, Carl Example <carl@example.net>;", "ATTENDEE;PARTSTAT", "ATTENDEE;CUTYPE=RESOURCE;ROLE=NON-PARTICIPANT;RSVP=TRUE:mailto:room7@example.org\nATTENDEE;PARTSTAT")]
    [InlineData("To: Bo Example <bo@example.org>, Anna Example <anna@example.com>", "", "")]
    [InlineData("To: Bo Example <bo@example.org>", "RSVP=TRUE", "RSVP=TRUE;X-NUM-GUESTS=2")]
    [InlineData("To: Bo Example <bo@example.org>", "RSVP=TRUE", "RSVP=TRUE;CN=Another Name")]
    [InlineData("To: Bo Example <bo@example.org>", "CN=Anna Example", "CN=Someone Else")]
    [InlineData("To: Bo Example <bo@example.org>", "CN=Anna Example", "CN=Anna Example;SENT-BY=\"mailto:secret@example.net\"")]
    [InlineData("To: Bo Example <bo@example.org>", "VERSION:2.0", "VERSION:2.0\nX-WR-CALDESC:Bring the signed papers")]
    [InlineData("To: Bo Example <bo@example.org>", "LOCATION:", "LOCATION;ALTREP=\"https://meet.example.com/1\":")]
    [InlineData("To: Bo Example <bo@example.org>", "UID:uid-budget@example.com", "UID:040000008200e00074c5b7101a82e00800000000aaaaaaaaaaaaaaaa000000000000000010000000aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("To: Bo Example <bo@example.org>, Carl Example <carl@example.net>", "ATTENDEE;PARTSTAT", "ATTENDEE;PARTSTAT=NEEDS-ACTION;RSVP=FALSE:mailto:carl@example.net\nATTENDEE;PARTSTAT")]
    public void MeetingThatOutlookWouldShowInAnotherWay_StaysAMail(string people, string old, string now)
    {
        string calendar = Calendar("REQUEST");
        if (old.Length > 0) { Assert.Contains(old, calendar); calendar = calendar.Replace(old, now); }
        RoundTripFrom(FromAnna.Replace("To: Bo Example <bo@example.org>", people), "invitation", Mail("REQUEST", calendar), note => Assert.Equal("IPM.Note", Value(note, 0x001A)));
    }

    [Fact]
    public void AnswerThatIsMarkedAsFree_StaysAMail() =>
        RoundTripFrom(FromBo, "invitation", Mail("REPLY", Calendar("REPLY", "TRANSP:TRANSPARENT\n", people: "ATTENDEE;PARTSTAT=ACCEPTED:mailto:bo@example.org\n")), note => Assert.Equal("IPM.Note", Value(note, 0x001A)));

    [Fact]
    public void TwoInvitationsInOneMail_StayAMail() =>
        RoundTripFrom(FromAnna, "invitation", "Content-Type: multipart/mixed; boundary=\"m1\"\n\n--m1\n" + Mail("REQUEST", Calendar("REQUEST")) +
            $"\n--m1\nContent-Type: text/calendar; charset=utf-8; method=CANCEL\n\n{Calendar("CANCEL", "STATUS:CANCELLED\n").Replace("uid-budget", "uid-other")}\n--m1--\n", note => Assert.Equal("IPM.Note", Value(note, 0x001A)));

    [Fact]
    public void LettersThatDoNotFitTheCharacterSet_AreNotWritten() => InFolder(dir =>
    {
        string mail = Mail("REQUEST", Calendar("REQUEST").Replace("Room Synthetic 7", "Café Ørsted")).Replace("text/calendar; charset=utf-8", "text/calendar; charset=us-ascii"), source = Path.Combine(dir, "source");
        File.WriteAllText(source, "From - Mon Jan 01 00:00:00 2024\n" + FromAnna + "\nDate: Tue, 05 Mar 2024 10:26:00 +0100\nMessage-ID: <a@example.com>\nMIME-Version: 1.0\n" + mail + "\n");
        Assert.Null(Assert.Single(new Mail2Pst.Core.Parsing.MboxParser().Parse(source)).Message!.Meeting);
    });

    // An edit changes the value that was edited and no other one.
    [Fact]
    public void EditedMeeting_KeepsWhatWasNotEdited() => InFolder(dir =>
    {
        string pst = Convert(dir, Mail("REQUEST", Calendar("REQUEST", "STATUS:CONFIRMED\nCREATED:20240301T080000Z\nLAST-MODIFIED:20240302T080000Z\n").Replace("UID:uid-budget", "UID:a\\,b")), FromAnna);
        Open(pst, FileAccess.ReadWrite, note => Move(note, new DateTime(2024, 3, 12, 13, 0, 0), new DateTime(2024, 3, 12, 15, 0, 0)));
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        string text = File.ReadAllText(Assert.Single(report.MboxFiles)).ReplaceLineEndings("\n").Replace("\n ", "");
        foreach (string line in new[] { "SUMMARY:Budget meeting", "STATUS:CONFIRMED", "CREATED:20240301T080000Z", "UID:a\\,b@example.com", "DTEND:20240312T150000Z" }) Assert.Contains("\n" + line + "\n", text);
        Assert.DoesNotContain("LAST-MODIFIED", text);   // not true any more
        Assert.Empty(report.Issues.Select(i => i.Code));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditedText_KeepsTheCalendar(bool time) => InFolder(dir =>
    {
        var (text, codes) = Exported(dir, note =>
        {
            note.PC.SetStringProperty((PropertyID)0x1000, "Come later.");
            note.PC.SetBytesProperty((PropertyID)0x1013, Encoding.UTF8.GetBytes("<p>Come later.</p>"));
            if (time) Move(note, new DateTime(2024, 3, 12, 13, 0, 0), new DateTime(2024, 3, 12, 15, 0, 0));
        });
        Assert.Contains("Come later.", text);
        Assert.Contains("\nMETHOD:REQUEST\n", text);
        Assert.Contains(time ? "\nDTEND:20240312T150000Z\n" : "\nDTEND:20240312T140000Z\n", text);
        Assert.DoesNotContain("content-changed", codes);
        Assert.DoesNotContain("alternative-omitted", codes);
    });

    // The version of the invitation that an answer is about has a name of its own (MS-OXCICAL 2.1.3.1.1.20.40).
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void VersionThatWasAnswered_IsExported(bool answer, bool partial) => InFolder(dir =>
    {
        string pst = Convert(dir, answer ? Mail("REPLY", Calendar("REPLY", people: "ATTENDEE;PARTSTAT=ACCEPTED:mailto:bo@example.org\n")) : Mail("CANCEL", Calendar("CANCEL", "STATUS:CANCELLED\n")), answer ? FromBo : FromAnna);
        Open(pst, FileAccess.ReadWrite, note =>
        {
            if (answer) note.PC.SetDateTimeProperty(note.File.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x001A, PropertySetGuid.PSETID_Meeting)), new DateTime(2024, 3, 4, 7, 0, 0, DateTimeKind.Utc));
            else { note.PC.SetInt32Property(Id(note, 0x8218, PropertySetGuid.PSETID_Appointment)!.Value, 3); note.PC.SetInt32Property(Id(note, 0x8201, PropertySetGuid.PSETID_Appointment)!.Value, 4); }
        });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        string text = File.ReadAllText(Assert.Single(report.MboxFiles)).ReplaceLineEndings("\n").Replace("\n ", "");
        if (answer) Assert.Contains("\nX-MICROSOFT-CDO-OWNER-CRITICAL-CHANGE:20240304T070000Z\n", text);
        Assert.Equal(partial, report.Issues.Any(i => i.Code == "meeting-values-kept"));
        Assert.DoesNotContain(report.Issues, i => i.Code is "content-changed" or "special-item-partial");
    });

    [Theory]
    [InlineData("version")]
    [InlineData("date")]
    [InlineData("two organisers")]
    public void MeetingThatTheTextWouldSayWrong_HasNone(string what) => InFolder(dir =>
    {
        var (text, codes) = Exported(dir, note =>
        {
            byte[] id = note.PC.GetBytesProperty(Id(note, 0x0003, PropertySetGuid.PSETID_Meeting)!.Value);
            id[16] = 7; id[17] = 0xE8; id[18] = 3; id[19] = 12;
            if (what == "version") note.PC.SetInt32Property(Id(note, 0x8201, PropertySetGuid.PSETID_Appointment)!.Value, -1);
            else if (what == "date") note.PC.SetBytesProperty(Id(note, 0x0003, PropertySetGuid.PSETID_Meeting)!.Value, id);
            else note.AddRecipients([new MessageRecipient("Olga", "olga@example.com", true, RecipientType.To), new MessageRecipient("Carl", "carl@example.net", true, RecipientType.To)]);
        });
        Assert.DoesNotContain("BEGIN:VCALENDAR", text);
        Assert.Contains("special-item-partial", codes);
    });

    // ---- what the calendar text cannot say -------------------------------------------------------------

    private static string[] About(MessageObject note) => MeetingValue.AllOf(note)!.Where(v => !v.IsNothing).Select(v => v.ToLine()).Order(StringComparer.Ordinal).ToArray();

    private static void Teams(Note note)
    {
        PropertyID Of(int id, bool meeting = false) => note.File.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, meeting ? PropertySetGuid.PSETID_Meeting : PropertySetGuid.PSETID_Appointment));
        void Named(string name, string text) => note.PC.SetStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(note.File, 2, name), text);
        Named("SkypeTeamsMeetingUrl", "https://meet.example.com/l/1?x=1,2;3");
        Named("SkypeTeamsProperties", "{\"cid\":\"19:meeting@example.net\",\"private\":true,\"text\":\"\u00e6\u00f8\\n" + new string('x', 5000) + "\"}");
        // Exchange has this one by name among the numbers of meetings, and here it is there twice.
        foreach (Guid set in new[] { PropertySetGuid.PSETID_Meeting, PropertySetGuid.PS_PUBLIC_STRINGS })
            note.PC.SetStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(note.File, note.File.NameToIDMap.HintOf(set), "OnlineMeetingInformation"), "{\"set\":\"" + set + "\"}");
        note.PC.SetStringProperty(Of(0x0028, true), "Old room");
        note.PC.SetDateTimeProperty(Of(0x0029, true), new DateTime(2024, 3, 11, 13, 0, 0, DateTimeKind.Utc));
        note.PC.SetDateTimeProperty(Of(0x002A, true), new DateTime(2024, 3, 11, 14, 0, 0, DateTimeKind.Utc));
        note.PC.SetInt32Property(Of(0x0026, true), 0x10000);
        note.PC.SetInt32Property(Of(0x8204), 7);
        note.PC.SetInternalProperty(Of(0x0011, true), PropertyTypeName.PtypInteger16, 0x1234);
        note.PC.SetDateTimeProperty(Of(0x001A, true), new DateTime(2024, 3, 5, 9, 0, 0, 250, DateTimeKind.Utc));
        note.PC.RemoveProperty(Of(0x8229));
        Bytes(note, 0x825E, Zone("Romance Standard Time")); Bytes(note, 0x825F, Zone("India Standard Time", -330, summer: false));
        note.PC.SetStringProperty(Of(0x8234), "(UTC+01:00) Brussels, Copenhagen, Madrid, Paris");
    }

    private static string Again(string dir, string mbox)
    {
        ParseResult parsed = Assert.Single(new MboxParser().Parse(mbox));
        Assert.Empty(parsed.Warnings ?? []);
        var log = new ConversionReport();
        string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "B" }, [new PlannedMessage { TargetFolderPath = ["Inbox"], Message = parsed.Message! }], Directory.CreateDirectory(Path.Combine(dir, "again")).FullName, log));
        Assert.Empty(log.Warnings);
        return pst;
    }

    /// <summary>Outlook to Thunderbird and back to Outlook: all that Outlook had about the meeting is there again, byte for byte.</summary>
    [Theory]
    [InlineData("REQUEST")]
    [InlineData("CANCEL")]
    [InlineData("REPLY")]
    public void WhatOutlookHasBesideTheText_ComesBack(string method) => InFolder(dir =>
    {
        bool reply = method == "REPLY";
        string pst = Convert(dir, Mail(method, reply ? Calendar(method, people: "ATTENDEE;PARTSTAT=ACCEPTED:mailto:bo@example.org\n") : Calendar(method, method == "CANCEL" ? "STATUS:CANCELLED\n" : "")), reply ? FromBo : FromAnna);
        string[] before = [], after = [];
        Open(pst, FileAccess.ReadWrite, note => { Teams(note); before = About(note); });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Equal(["meeting-values-kept"], report.Issues.Select(i => i.Code));
        Assert.All(report.Issues, i => Assert.Equal(IssueOrigin.Destination, i.Origin));   // a known limitation
        string back = Again(dir, Assert.Single(report.MboxFiles));
        Open(back, FileAccess.Read, note => { Assert.StartsWith("IPM.Schedule.Meeting.", Value(note, 0x001A)); Assert.Empty(Files(note)); after = About(note); });
        Assert.Equal(before, after);
        // and once more
        var second = new PstExportRunner().Run(back, Path.Combine(dir, "out2"), false);
        Assert.Equal(["meeting-values-kept"], second.Issues.Select(i => i.Code));
        Assert.Equal(CalendarOf(report.MboxFiles[0]), CalendarOf(second.MboxFiles[0]));
    });

    /// <summary>Thunderbird shows a link that is there as URL. It shows none of the names that Microsoft has for it.</summary>
    [Theory]
    [InlineData("SkypeTeamsMeetingUrl", "https://meet.example.com/l/1?x=1,2;3", true)]
    [InlineData("OnlineMeetingExternalLink", "http://meet.example.com/1", true)]
    [InlineData("SkypeTeamsMeetingUrl", "javascript:alert(1)", false)]
    [InlineData("SkypeTeamsMeetingUrl", "https://meet.example.com/a b", false)]
    [InlineData("SkypeTeamsMeetingUrl", "https://meet.example.com/a\r\nSTATUS:CANCELLED", false)]
    [InlineData("SkypeTeamsMeetingUrl", "https://meet.example.com/\u00e6", false)]
    [InlineData("SkypeTeamsMeetingUrl", "/l/1", false)]
    [InlineData("SkypeMeetingNote", "https://meet.example.com/1", false)]
    public void LinkOfAnOnlineMeeting_IsShown(string name, string link, bool shown) => InFolder(dir =>
    {
        string pst = Convert(dir, Mail("REQUEST", Calendar("REQUEST")), FromAnna);
        string[] before = [];
        Open(pst, FileAccess.ReadWrite, note =>
        {
            note.PC.SetStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(note.File, 2, name), link);
            note.PC.SetInt32Property(Id(note, 0x8201, PropertySetGuid.PSETID_Appointment)!.Value, 4);   // so that the text is made anew
            before = About(note);
        });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Equal(["meeting-values-kept"], report.Issues.Select(i => i.Code));
        string[] lines = CalendarOf(Assert.Single(report.MboxFiles)).Replace("\n ", "").Split('\n');
        Assert.Equal(shown ? ["URL:" + link] : [], lines.Where(l => l.StartsWith("URL", StringComparison.Ordinal)));
        Assert.DoesNotContain("STATUS:CANCELLED", lines);
        Open(Again(dir, report.MboxFiles[0]), FileAccess.Read, note => { Assert.StartsWith("IPM.Schedule.Meeting.", Value(note, 0x001A)); Assert.Equal(before, About(note)); });
    });

    private static string CalendarOf(string mbox) => File.ReadAllText(mbox).ReplaceLineEndings("\n") is var text ? text[text.IndexOf("BEGIN:VCALENDAR", StringComparison.Ordinal)..text.IndexOf("END:VCALENDAR", StringComparison.Ordinal)] : "";

    /// <summary>Forms in which the export of a real mailbox came back as an ordinary mail.</summary>
    [Theory]
    [InlineData("two spaces")]
    [InlineData("free")]
    [InlineData("picture")]
    public void MeetingOfARealMailbox_StaysAMeeting(string what) => InFolder(dir =>
    {
        string method = what == "free" ? "CANCEL" : "REQUEST", mail = Mail(method, Calendar(method, method == "CANCEL" ? "STATUS:CANCELLED\n" : ""));
        string pst = Convert(dir, mail, FromAnna);
        string[] before = [], after = [];
        Open(pst, FileAccess.ReadWrite, note =>
        {
            if (what == "two spaces") note.PC.SetStringProperty(PropertyID.PidTagSubject, "Budget  meeting ");
            if (what == "free") note.PC.SetInt32Property(note.File.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x8224, PropertySetGuid.PSETID_Appointment)), 0);
            note.PC.SetInt32Property(Id(note, 0x8201, PropertySetGuid.PSETID_Appointment)!.Value, 4);
            before = About(note);
        });
        string mbox = Assert.Single(new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false).MboxFiles);
        if (what == "picture")
        {
            string text = File.ReadAllText(mbox).ReplaceLineEndings("\n"), boundary = System.Text.RegularExpressions.Regex.Match(text, "multipart/alternative;\\s*boundary=\"([^\"]+)\"").Groups[1].Value;
            int start = text.IndexOf("Content-Type: multipart/alternative", StringComparison.Ordinal);
            File.WriteAllText(mbox, text[..start] + "Content-Type: multipart/mixed; boundary=m1\n\n--m1\nContent-Type: multipart/related; boundary=r1\n\n--r1\n" + text[start..].Replace("<p>Please come.</p>", "<p>Please come.<img src=\"cid:p1@example.com\"></p>").TrimEnd('\n') +
                "\n--r1\nContent-Type: image/png; name=p.png\nContent-ID: <p1@example.com>\nContent-Disposition: inline; filename=p.png\nContent-Transfer-Encoding: base64\n\niVBORw0KGgo=\n--r1--\n\n--m1\nContent-Type: application/octet-stream; name=a.bin\nContent-Disposition: attachment; filename=a.bin\nContent-Transfer-Encoding: base64\n\nAAEC\n--m1--\n\n");
        }
        string back = Again(dir, mbox);
        Open(back, FileAccess.Read, note => { Assert.StartsWith("IPM.Schedule.Meeting.", Value(note, 0x001A)); after = About(note); Assert.Equal(what == "picture" ? ["p.png", "a.bin"] : [], Files(note)); });
        Assert.Equal(before, after);
        var second = new PstExportRunner().Run(back, Path.Combine(dir, "out2"), false);
        Assert.Empty(second.Issues.Select(i => i.Code));
        Assert.Contains("\nSEQUENCE:4\n", CalendarOf(second.MboxFiles[0]));
    });

    /// <summary>RFC 6868 is read from the left: ^^' is ^ and a quotation mark that was no code.</summary>
    [Theory]
    [InlineData("Bo ^' Example")]
    [InlineData("Bo ^n Example")]
    [InlineData("Example; Bo: B, \"C;\"")]
    [InlineData("Bo \"B\" Example")]
    public void NameWithACaret_IsThatName(string name) => InFolder(dir =>
    {
        string pst = Convert(dir, Mail("REQUEST", Calendar("REQUEST")), FromAnna.Replace("Bo Example", "\"" + name.Replace("\"", "\\\"") + "\""));
        Open(pst, FileAccess.ReadWrite, note => note.PC.SetInt32Property(Id(note, 0x8201, PropertySetGuid.PSETID_Appointment)!.Value, 4));
        string mbox = Assert.Single(new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false).MboxFiles);
        Assert.Contains("\nATTENDEE;CN=\"" + name.Replace("^", "^^").Replace("\"", "^'") + "\"", CalendarOf(mbox).Replace("\n ", ""));
        Open(Again(dir, mbox), FileAccess.Read, note => Assert.StartsWith("IPM.Schedule.Meeting.", Value(note, 0x001A)));
    });

    /// <summary>A later change in Outlook counts, also of a value that only stands in a line of its own.</summary>
    [Fact]
    public void ChangedValueBesideTheText_IsTheNewOne() => InFolder(dir =>
    {
        string pst = Convert(dir, Mail("REQUEST", Calendar("REQUEST")), FromAnna);
        Open(pst, FileAccess.ReadWrite, Teams);
        string back = Again(dir, Assert.Single(new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false).MboxFiles));
        string[] now = [], after = [];
        Open(back, FileAccess.ReadWrite, note => { note.PC.SetStringProperty(Id(note, 0x0028, PropertySetGuid.PSETID_Meeting)!.Value, "Another old room"); now = About(note); });
        var report = new PstExportRunner().Run(back, Path.Combine(dir, "out2"), false);
        Assert.Equal(["meeting-values-kept"], report.Issues.Select(i => i.Code));
        Directory.Delete(Path.Combine(dir, "again"), true);
        Open(Again(dir, Assert.Single(report.MboxFiles)), FileAccess.Read, note => after = About(note));
        Assert.Equal(now, after);
    });

    /// <summary>Lines that do not belong to the text any more are not believed.</summary>
    [Theory]
    [InlineData("SEQUENCE:3", "SEQUENCE:4")]
    [InlineData("Room Synthetic 7", "Room Synthetic 8")]
    [InlineData("X-CONTINUMAIL-SEAL:", "X-CONTINUMAIL-SEAL:0")]
    [InlineData("TZOFFSETTO:+0100", "TZOFFSETTO:+0300")]
    public void ChangedText_DoesNotGetTheOldValues(string old, string now) => InFolder(dir =>
    {
        string pst = Convert(dir, Mail("REQUEST", Calendar("REQUEST")), FromAnna);
        Open(pst, FileAccess.ReadWrite, Teams);
        string mbox = Assert.Single(new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false).MboxFiles), text = File.ReadAllText(mbox);
        Assert.Contains(old, text);
        File.WriteAllText(mbox, text.Replace(old, now));
        ParseResult parsed = Assert.Single(new MboxParser().Parse(mbox));
        Assert.Null(parsed.Message!.Meeting);
        Assert.Contains(parsed.Warnings!, w => w.Contains("meeting", StringComparison.OrdinalIgnoreCase) || w.Contains("invitation", StringComparison.OrdinalIgnoreCase));
    });

    // An answer in Outlook changes only the state of the invitation, not the invitation.
    [Fact]
    public void AnsweredMeeting_KeepsItsText() => InFolder(dir =>
    {
        string pst = Convert(dir, Mail("REQUEST", Calendar("REQUEST")), FromAnna);
        Open(pst, FileAccess.ReadWrite, note =>
        {
            note.PC.SetInt32Property(Id(note, 0x8218, PropertySetGuid.PSETID_Appointment)!.Value, 3);
            note.PC.SetInt32Property(Id(note, 0x8205, PropertySetGuid.PSETID_Appointment)!.Value, 2);
        });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Contains("-//Example//Synthetic//EN", File.ReadAllText(Assert.Single(report.MboxFiles)));
        Assert.Contains(report.Issues, i => i.Code == "special-item-partial");   // nothing in the mail can say what was answered
    });
}
