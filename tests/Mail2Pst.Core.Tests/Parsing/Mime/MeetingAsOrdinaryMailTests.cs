// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Reporting;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing.Mime;

/// <summary>
/// A meeting mail that Outlook cannot hold as a meeting is published as an ordinary mail, because its calendar file has
/// all of it. When that file is not all there, or Outlook does not list it, the result is still held back.
/// </summary>
public sealed class MeetingAsOrdinaryMailTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private const string Ordinary = "From - Mon Mar 02 09:00:00 2026\nX-Mozilla-Status: 0001\nFrom: Ann <ann@example.com>\nTo: Bob <bob@example.org>\nSubject: Ordinary\nDate: Mon, 2 Mar 2026 10:00:00 +0100\nMessage-ID: <1@example.com>\n\nHello\n\n";
    private const string Times = "UID:u1@example.com\nDTSTAMP:20260301T100000Z\nDTSTART:20260310T100000Z\nDTEND:20260310T110000Z\nSEQUENCE:0\n";
    private const string Organizer = "ORGANIZER;CN=Ann:mailto:ann@example.com\n";
    private const string Asked = Organizer + "ATTENDEE;CN=Bob;PARTSTAT=NEEDS-ACTION;RSVP=TRUE:mailto:bob@example.org\nSUMMARY:Budget\n";

    private static string Answer(string how) => $"ATTENDEE;PARTSTAT={how};CN=Bob:mailto:bob@example.org\nCOMMENT;LANGUAGE=en-US:See you there\\n\nSUMMARY;LANGUAGE=en-US:Budget\nX-MICROSOFT-CDO-BUSYSTATUS:BUSY\n";

    public static TheoryData<string, string, string> Kinds => new()
    {
        { "Exchange, accepted", "REPLY", Answer("ACCEPTED") },
        { "Exchange, tentative", "REPLY", Answer("TENTATIVE") },
        { "Exchange, declined", "REPLY", Answer("DECLINED") },
        { "Exchange, another time", "COUNTER", Answer("TENTATIVE") + "X-MS-OLK-ORIGINALSTART:20260310T100000Z\n" },
        { "Microsoft 365", "REQUEST", Asked + "LOCATION:Room 7\nX-MICROSOFT-LOCATIONS:[{\"DisplayName\":\"Room 7\"}]\nX-MICROSOFT-ISRESPONSEREQUESTED:TRUE\nX-MICROSOFT-REQUESTEDATTENDANCEMODE:DEFAULT\n" },
        { "Google Meet", "REQUEST", Asked + "X-GOOGLE-CONFERENCE:https://meet.example.com/a\nDESCRIPTION:Join with Google Meet: https://meet.example.com/a\n" },
        { "Google Meet as the place", "REQUEST", Asked + "LOCATION:https://meet.example.com/a\nX-GOOGLE-CONFERENCE:https://meet.example.com/a\n" },
        { "Apple", "REQUEST", Asked + "LOCATION:Pier 4\nX-APPLE-STRUCTURED-LOCATION;VALUE=URI;X-TITLE=Pier 4:geo:55.0,12.0\nX-APPLE-TRAVEL-ADVISORY-BEHAVIOR:AUTOMATIC\n" },
        { "another address of the guest", "REPLY", Organizer + "ATTENDEE;PARTSTAT=ACCEPTED:mailto:robert@example.org\nSUMMARY:Budget\n" },
        { "called off", "CANCEL", Asked + "STATUS:CANCELLED\nCATEGORIES:Work\n" },
    };

    private static string Calendar(string method, string lines) =>
        $"BEGIN:VCALENDAR\nMETHOD:{method}\nPRODID:-//Example//EN\nVERSION:2.0\nBEGIN:VEVENT\n{lines}{Times}END:VEVENT\nEND:VCALENDAR\n";

    private static string Mail(string calendarPart, string text = "", string html = "<p>Please come</p>") =>
        "From - Mon Mar 02 09:00:00 2026\nX-Mozilla-Status: 0001\nFrom: Bob <bob@example.org>\nTo: Ann <ann@example.com>\nSubject: Budget\nDate: Mon, 2 Mar 2026 10:00:00 +0100\nMessage-ID: <2@example.com>\nMIME-Version: 1.0\n" +
        $"Content-Type: multipart/alternative; boundary=b\n\n--b\nContent-Type: text/plain; charset=utf-8\n\n{(text.Length == 0 ? "Please come" : text)}\n--b\nContent-Type: text/html; charset=utf-8\n\n{html}\n--b\n{calendarPart}\n--b--\n\n";

    private ConversionReport Convert(string mail)
    {
        string source = Path.Combine(_dir, "Inbox");
        File.WriteAllText(source, Ordinary + mail);
        return new ConversionRunner().Run(new ConversionConfig { Outputs = [new() { Name = "Out", Sources = [new() { Type = "mbox", Path = source, TargetFolderPath = ["Inbox"] }] }] }, Path.Combine(_dir, "out"));
    }

    /// <summary>What Outlook lists beside the second mail: files that are not hidden.</summary>
    private static (string Class, List<string> Files) Read(string pst)
    {
        var file = new PSTFile(pst);
        try
        {
            PSTFolder inbox = file.TopOfPersonalFolders.FindChildFolder("Inbox");
            Assert.Equal(2, inbox.MessageCount);
            MessageObject note = inbox.GetMessage(1);
            var files = new List<string>();
            for (int i = 0; i < note.AttachmentCount; i++)
            {
                PropertyContext pc = note.GetAttachmentObject(i).PC;
                if (pc.GetBooleanProperty(PropertyID.PidTagAttachmentHidden) == true || ((pc.GetInt32Property(PropertyID.PidTagAttachFlags) ?? 0) & 4) != 0) continue;
                files.Add(Encoding.UTF8.GetString(pc.GetBytesProperty(PropertyID.PidTagAttachData)).ReplaceLineEndings("\n").TrimEnd());
            }
            return (note.PC.GetStringProperty(PropertyID.PidTagMessageClass), files);
        }
        finally { file.CloseFile(); }
    }

    private static IssueOrigin? Origin(ConversionReport report) => report.Issues.SingleOrDefault(i => i.Code == "meeting-mail-changed")?.Origin;

    [Theory]
    [MemberData(nameof(Kinds))]
    public void The_whole_calendar_file_is_beside_the_mail_so_it_is_published(string kind, string method, string lines)
    {
        _ = kind;
        foreach (string coding in new[] { "8bit", "base64" })
        {
            string calendar = Calendar(method, lines);
            string body = coding == "8bit" ? calendar : System.Convert.ToBase64String(Encoding.UTF8.GetBytes(calendar), Base64FormattingOptions.InsertLineBreaks);
            ConversionReport report = Convert(Mail($"Content-Type: text/calendar; charset=utf-8; method={method}\nContent-Transfer-Encoding: {coding}\n\n{body}"));
            Assert.Equal(IssueOrigin.Destination, Origin(report));
            Assert.Equal(RunOutcome.CompleteWithLimitations, report.Outcome);
            var (type, files) = Read(Assert.Single(report.OutputFiles));
            Assert.Equal("IPM.Note", type);
            Assert.Equal(calendar.TrimEnd(), Assert.Single(files));
            Directory.Delete(Path.Combine(_dir, "out"), true);
        }
    }

    /// <summary>A text that uses the calendar file as a picture. Nobody has looked whether Outlook then lists it.</summary>
    [Theory]
    [InlineData("Content-ID: <c@x>", "cid:c@x")]
    [InlineData("Content-ID: <c@x>\nContent-Disposition: inline", "cid:c%40x")]
    [InlineData("Content-Location: http://x.example/a.png", "http://x.example/a.png")]
    [InlineData("Content-ID: <c@x>", "&#99;id:c@x")]
    [InlineData("Content-ID: <c@x>", "cid&#58;c@x")]
    [InlineData("Content-ID: <c@x>", "&#99id:c@x")]
    [InlineData("Content-ID: <c@x>", "ci&#9;d:c@x")]
    [InlineData("Content-ID: <c@x>", "cid:c&#64x")]
    [InlineData("Content-Location: http://x.example/a b.png", "http://x.example/a%20b.png")]
    [InlineData("Content-Location: a.png", "a.png")]
    [InlineData("Content-Location: http://x.example/a?b=1&c=2", "http://x.example/a?b=1&amp;c=2")]
    public void A_calendar_file_that_the_text_uses_as_a_picture_holds_the_result_back(string field, string link)
    {
        ConversionReport report = Convert(Mail($"Content-Type: text/calendar; charset=utf-8; method=REPLY\n{field}\n\n{Calendar("REPLY", Answer("ACCEPTED"))}", html: $"<p>Yes<img src=\"{link}\"></p>"));
        Assert.Equal((IssueOrigin.Converter, RunOutcome.Incomplete), (Origin(report), report.Outcome));
    }

    /// <summary>The same where only some programs look for a picture.</summary>
    [Theory]
    [InlineData("<!--[if gte mso 9]><v:imagedata src=\"&#99id:c@x\"/><![endif]-->")]
    [InlineData("<svg><image href=\"&#x63id:c@x\"/></svg>")]
    [InlineData("<style>p{background:url(c\\69 d:c@x)}</style>")]
    [InlineData("<!--[if gte mso 9]><v:imagedata src=\"ci&Tab;d:c@x\"/><![endif]-->")]
    public void A_link_that_can_be_read_in_two_ways_holds_the_result_back(string html)
    {
        ConversionReport report = Convert(Mail($"Content-Type: text/calendar; charset=utf-8; method=REPLY\nContent-ID: <c@x>\n\n{Calendar("REPLY", Answer("ACCEPTED"))}", html: html + "<p>Yes</p>"));
        Assert.Equal((IssueOrigin.Converter, RunOutcome.Incomplete), (Origin(report), report.Outcome));
    }

    /// <summary>Exchange gives a part an ID that no text uses.</summary>
    [Fact]
    public void An_ID_that_the_text_does_not_use_changes_nothing()
    {
        ConversionReport report = Convert(Mail($"Content-Type: text/calendar; charset=utf-8; method=REPLY\nContent-ID: <c@x>\n\n{Calendar("REPLY", Answer("ACCEPTED"))}"));
        Assert.Equal((IssueOrigin.Destination, RunOutcome.CompleteWithLimitations), (Origin(report), report.Outcome));
    }

    private static string Part(string method, string calendar, string name = "", string charset = "utf-8", Encoding? coding = null, string type = "text/calendar") =>
        $"Content-Type: {type}; charset={charset}; method={method}{(name.Length == 0 ? "" : $"; name=\"{name}\"")}\nContent-Transfer-Encoding: base64\n\n{System.Convert.ToBase64String((coding ?? Encoding.UTF8).GetBytes(calendar), Base64FormattingOptions.InsertLineBreaks)}";

    private static readonly string Whole = Calendar("REPLY", Answer("ACCEPTED").Replace("Budget", "Budget for K\u00F8ge"));

    public static TheoryData<string, string> NotToBeFound => new()
    {
        { "only the mail says that it is called off", Part("CANCEL", Whole.Replace("METHOD:REPLY\n", "")) },
        { "the file says something else", Part("CANCEL", Whole) },
        { "Outlook opens no such file", Part("REPLY", Whole, "invite.exe") },
        { "nothing opens it as a calendar", Part("REPLY", Whole, "invite") },
        { "letters of another character set", Part("REPLY", Whole, "invite.ics", "iso-8859-1", Encoding.Latin1) },
        { "the character set is wrong", Part("REPLY", Whole, "invite.ics", "utf-8", Encoding.Latin1) },
        { "UTF-16", Part("REPLY", Whole, "invite.ics", "utf-16", Encoding.Unicode) },
        { "the end is missing", Part("REPLY", Whole[..^30], "invite.ics") },
        { "one of two has no end", Part("REPLY", Whole, "a.ics") + "\n--b\n" + Part("REPLY", Whole[..^30], "b.ics") },
        { "it is empty", Part("REPLY", "", "invite.ics") },
        { "Japanese in 7 bits", Part("REPLY", Whole.Replace("K\u00F8ge", "\u001B$B2q5D\u001B(B"), "invite.ics", "iso-2022-jp") },
        { "UTF-7", Part("REPLY", Whole.Replace("K\u00F8ge", "K+APg-ge"), "invite.ics", "utf-7") },
        { "only the event says what it is", Part("REPLY", Whole.Replace("METHOD:REPLY\n", "").Replace("BEGIN:VEVENT\n", "BEGIN:VEVENT\nMETHOD:REPLY\n"), "invite.ics") },
        { "Latin-1 by name, plain letters in fact", Part("REPLY", Whole.Replace("\u00F8", "o"), "invite.ics", "iso-8859-1") },
        { "ASCII by name, and other letters", Part("REPLY", Whole, "invite.ics", "us-ascii") },
        { "Japanese in 7 bits without a name", Part("REPLY", Whole.Replace("K\u00F8ge", "\u001B$B2q5D\u001B(B"), "invite.ics").Replace("charset=utf-8; ", "") },
        { "two methods", Part("REPLY", Whole.Replace("VERSION:2.0\n", "VERSION:2.0\nMETHOD:REPLY\n"), "invite.ics") },
        { "a second method in the event", Part("REPLY", Whole.Replace("BEGIN:VEVENT\n", "BEGIN:VEVENT\nMETHOD:CANCEL\n"), "invite.ics") },
        { "a line that is none", Part("REPLY", Whole.Replace("END:VEVENT\n", "lost words\nEND:VEVENT\n"), "invite.ics") },
        { "an invitation without a start", Part("REQUEST", Whole.Replace("DTSTART:20260310T100000Z\n", "").Replace("METHOD:REPLY", "METHOD:REQUEST"), "invite.ics") },
        { "another time without a start", Part("COUNTER", Whole.Replace("DTSTART:20260310T100000Z\n", "").Replace("METHOD:REPLY", "METHOD:COUNTER"), "invite.ics") },
        { "two starts", Part("REPLY", Whole.Replace("DTSTART:20260310T100000Z\n", "DTSTART:20260310T100000Z\nDTSTART:20260311T100000Z\n"), "invite.ics") },
        { "a start that is no date", Part("REPLY", Whole.Replace("DTSTART:20260310T100000Z", "DTSTART:20261340T100000Z"), "invite.ics") },
        { "an event without its end", Part("REPLY", Whole.Replace("END:VEVENT\n", ""), "invite.ics") },
        { "a task", Part("REPLY", Whole.Replace("VEVENT", "VTODO"), "invite.ics") },
        { "two character sets", Part("REPLY", Whole, "invite.ics").Replace("charset=utf-8;", "charset=utf-8; charset=iso-2022-jp;") },
        { "a space in the name of the method", Part("REPLY", Whole.Replace("METHOD:", "METHOD :"), "invite.ics") },
        { "a method with more to it", Part("REPLY", Whole.Replace("METHOD:", "METHOD;X-A=1:"), "invite.ics") },
        { "a name with a folder", Part("REPLY", Whole, "a/b.ics") },
        { "a name of a device", Part("REPLY", Whole, "CON.ics") },
        { "another ending before spaces", Part("REPLY", Whole, "invite.exe .ics") },
        { "letters from right to left", Part("REPLY", Whole, "=?utf-8?B?" + System.Convert.ToBase64String(Encoding.UTF8.GetBytes("inv\u202Escr.ics")) + "?=") },
        { "no event is in it", Part("REPLY", "BEGIN:VCALENDAR\nVERSION:2.0\nMETHOD:REPLY\nlost\nEND:VCALENDAR\n", "invite.ics") },
    };

    /// <summary>The file is listed with every byte, and still the user does not find the whole meeting in it.</summary>
    [Theory]
    [MemberData(nameof(NotToBeFound))]
    public void A_file_that_does_not_show_the_meeting_holds_the_result_back(string why, string part)
    {
        _ = why;
        ConversionReport report = Convert(Mail(part));
        Assert.Equal((IssueOrigin.Converter, RunOutcome.Incomplete), (Origin(report), report.Outcome));
    }

    /// <summary>RFC 5546 3.2.3, 3.2.5 and 3.2.8: these may leave out the start, so nothing is missing.</summary>
    [Theory]
    [InlineData("REPLY")]
    [InlineData("CANCEL")]
    [InlineData("DECLINECOUNTER")]
    public void A_start_that_may_be_left_out_does_not_hold_the_result_back(string method)
    {
        ConversionReport report = Convert(Mail(Part(method, Whole.Replace("DTSTART:20260310T100000Z\n", "").Replace("METHOD:REPLY", "METHOD:" + method), "invite.ics")));
        Assert.Equal((IssueOrigin.Destination, RunOutcome.CompleteWithLimitations), (Origin(report), report.Outcome));
    }

    /// <summary>Without other letters the name of the character set makes no difference.</summary>
    [Theory]
    [InlineData("us-ascii")]
    [InlineData("UTF-8")]
    public void A_file_with_only_plain_letters_is_published(string charset) =>
        Assert.Equal(IssueOrigin.Destination, Origin(Convert(Mail(Part("REPLY", Whole.Replace("\u00F8", "o"), "My invite.ics", charset)))));

    /// <summary>Real mail has pictures of its own beside the calendar, and links with all kinds of signs.</summary>
    [Fact]
    public void Other_pictures_do_not_hold_the_result_back()
    {
        ConversionReport report = Convert(Mail(Part("REPLY", Whole, "invite.ics").Replace("\n\n", "\nContent-ID: <c@x>\n\n"),
            html: "<p style=\"color:red\">Yes<img src=\"cid:image001.png@01DC.5AF0\"><img src=\"https://x.example/a?b=1&c=2&amp;d=%20\"><img src=\"data:image/gif;base64,R0lGODlhAQABAAAAACw=\"></p>"));
        Assert.Equal(IssueOrigin.Destination, Origin(report));
    }

    [Fact]
    public void Two_whole_files_are_published()
    {
        ConversionReport report = Convert(Mail(Part("REPLY", Whole, "a.ics") + "\n--b\n" + Part("REPLY", Whole.Replace("Room", "Hall"), "b.ICS")));
        Assert.Equal((IssueOrigin.Destination, 2), (Origin(report), Read(Assert.Single(report.OutputFiles)).Files.Count));
    }

    /// <summary>A signed mail is stored as one sealed file, so the calendar file is not in the list of files.</summary>
    [Theory]
    [InlineData("application/pgp-signature")]
    [InlineData("application/pkcs7-signature")]
    public void A_signed_mail_holds_the_result_back(string signature)
    {
        string inner = Mail(Part("REPLY", Whole, "invite.ics"));
        int at = inner.IndexOf("Content-Type: multipart/alternative");
        ConversionReport report = Convert(inner[..at] + $"Content-Type: multipart/signed; micalg=sha-256; protocol=\"{signature}\"; boundary=s\n\n--s\n{inner[at..].TrimEnd()}\n--s\nContent-Type: {signature}; name=s\nContent-Transfer-Encoding: base64\n\nMAA=\n--s--\n\n");
        Assert.Equal((IssueOrigin.Converter, RunOutcome.Incomplete), (Origin(report), report.Outcome));
    }

    public static TheoryData<string, string> Damaged => new()
    {
        { "cut", Part("REPLY", Whole, "invite.ics")[..^45] },
        { "strange letters, and the file is still a calendar", Part("REPLY", Whole, "invite.ics").Insert(150, "*!") },
        { "no padding, and the file is still a calendar", Part("REPLY", Whole + new string('\n', (3 - Encoding.UTF8.GetByteCount(Whole) % 3) % 3 + 1), "invite.ics").TrimEnd('=') },
        { "another part is damaged", Part("REPLY", Whole, "invite.ics") + "\n--b\nContent-Type: application/pdf; name=a.pdf\nContent-Transfer-Encoding: base64\n\nAAAA*AAA" },
    };

    /// <summary>The source has lost something. The user cannot accept such a result, as before.</summary>
    [Theory]
    [MemberData(nameof(Damaged))]
    public void Damage_in_the_mail_holds_the_result_back(string how, string part)
    {
        _ = how;
        ConversionReport report = Convert(Mail(part));
        Assert.Contains(report.Issues, i => i.Code == "source-data-damaged");
        Assert.Equal((IssueOrigin.Converter, RunOutcome.Incomplete), (Origin(report), report.Outcome));
        Assert.Empty(report.AcceptablePartials);
    }
}
