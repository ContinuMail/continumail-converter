// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>Senders and recipients that are not plain "Name &lt;user@domain&gt;" pairs, from mbox to PST and back.</summary>
public class AddressRoundTripTests
{
    private static (string Mbox, List<string> Warnings) RoundTrip(string headers, Action<PlannedMessage>? edit = null, string body = "Text\n", Action<PSTFileFormat.PropertyContext>? inOutlook = null)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string source = Path.Combine(dir.FullName, "source");
            File.WriteAllText(source, "From - Mon Jan 01 00:00:00 2024\nX-Mozilla-Status: 0001\n" + headers + "Subject: x\nDate: Tue, 05 Mar 2024 10:41:00 +0100\n\n" + body);
            var planned = new PlannedMessage { TargetFolderPath = new[] { "Inbox" }, Message = Assert.Single(new MboxParser().Parse(source)).Message! };
            edit?.Invoke(planned);
            string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, new[] { planned }, dir.FullName, new ConversionReport()));
            if (inOutlook is not null)
            {
                var file = new PSTFileFormat.PSTFile(pst, FileAccess.ReadWrite);
                file.BeginSavingChanges();
                var note = PSTFileFormat.Note.GetNote(file, file.TopOfPersonalFolders.FindChildFolder("Inbox").GetMessage(0).NodeID);
                inOutlook(note.PC);
                note.SaveChanges();
                file.EndSavingChanges();
                file.CloseFile();
            }
            var report = new PstExportRunner().Run(pst, Path.Combine(dir.FullName, "out"), false);
            return (File.ReadAllText(Assert.Single(report.MboxFiles)).ReplaceLineEndings("\n"), report.Warnings.Select(w => w.ToString()!).ToList());
        }
        finally { dir.Delete(true); }
    }

    private static string? Field(string mbox, string name) =>
        Regex.Match(mbox.Split("\n\n")[0], $@"(?m)^{name}:[ ]*(.*(?:\n[ \t].*)*)") is { Success: true } m ? m.Groups[1].Value : null;

    [Theory]
    [InlineData("Bo <bo@example.org>, Carl Carlsen")]
    [InlineData("Carl Carlsen")]
    [InlineData("\"Carlsen, Carl\", Bo <bo@example.org>")]
    [InlineData("Carl Carlsen <>, Bo <bo@example.org>")]
    public void NameWithoutAnAddress_ComesBackAsItWasWritten(string people)
    {
        var (mbox, _) = RoundTrip($"From: Carl Carlsen\nTo: {people}\nCc: {people}\nReply-To: {people}\n");
        Assert.Equal(("Carl Carlsen", people, people, people), (Field(mbox, "From"), Field(mbox, "To"), Field(mbox, "Cc"), Field(mbox, "Reply-To")));
    }

    /// <summary>The PST has the name without its quotes and its code, and the stored field has it as it was written.</summary>
    [Theory]
    [InlineData("Carl Carlsen")]
    [InlineData("\"Carl Carlsen\"")]
    [InlineData("\"Carlsen, Carl\"")]
    [InlineData("=?utf-8?B?w4Zyw7ggU8O4bg==?=")]
    [InlineData("=?utf-8?B?U8O4cmVuc2VuLCDDhXNl?=")]
    [InlineData("=?iso-8859-1?Q?J=F8rgen_Hansen?=")]
    [InlineData("\"Carl Carlsen\" <>")]
    [InlineData("Carl Carlsen , Eva Lind")]
    [InlineData("\"Carlsen, Carl\", Eva Lind <eva@example.org>")]
    public void SenderWithoutAnAddress_IsTheStoredOne(string from)
    {
        var (mbox, warnings) = RoundTrip($"From: {from}\nTo: bo@example.org\n");
        Assert.Equal(from, Field(mbox, "From"));
        Assert.DoesNotContain(warnings, w => w.Contains("stored From") || w.Contains("reconstruct"));
    }

    [Theory]
    [InlineData("\"Carl Carlsen\"")]
    [InlineData("=?utf-8?B?w4Zyw7ggU8O4bg==?=")]
    public void SenderWithoutAnAddress_ThatOutlookChanged_IsTheNewOne(string from)
    {
        var (mbox, warnings) = RoundTrip($"From: {from}\nTo: bo@example.org\n", inOutlook: pc => pc.SetStringProperty((PSTFileFormat.PropertyID)0x0042, "Dora Dahl"));
        Assert.Contains("Dora Dahl", Field(mbox, "From"));
        Assert.Contains(warnings, w => w.Contains("stored From"));
    }

    [Theory]
    [InlineData("Team: Dan <dan@example.org>, cara@example.org;")]
    [InlineData("Rooms: Room 7 <r@example.org>;, Dan Example <dan@example.org>")]
    [InlineData("Hidden people:;")]
    [InlineData("Dan Example <dan@example.org>, Carl Carlsen")]
    public void Bcc_KeepsTheNameOfItsGroup(string bcc)
    {
        Assert.Equal(bcc, Field(RoundTrip($"From: anna@example.com\nTo: bo@example.org\nBcc: {bcc}\n").Mbox, "Bcc"));
        // Nobody comes back who is no longer in the PST.
        string now = Field(RoundTrip($"From: anna@example.com\nTo: bo@example.org\nBcc: {bcc}\n", p => p.Message.Bcc.Clear()).Mbox, "Bcc") ?? "";
        Assert.DoesNotContain("example.org", now);
        Assert.DoesNotContain("Carl", now);
    }

    [Theory]
    [InlineData("MAILER-DAEMON")]
    [InlineData("Cron Daemon <root>")]
    [InlineData("root (Cron Daemon)")]
    public void AddressWithoutDomain_ComesBack(string address)
    {
        var (mbox, warnings) = RoundTrip($"From: {address}\nTo: bo@example.org, {address}\nReply-To: {address}\n");
        Assert.Equal(address, Field(mbox, "From"));
        Assert.Equal($"bo@example.org, {address}", Field(mbox, "To"));
        Assert.Equal(address, Field(mbox, "Reply-To"));
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("The Board: Bo Example <bo@example.org>, cara@example.org;, Dan Example <dan@example.org>")]
    [InlineData("undisclosed-recipients:;")]
    [InlineData("bo@example.org")]
    [InlineData("=?utf-8?Q?Bo,_b@example.org?= <bo@example.org>, cara@example.org")]
    public void UnchangedRecipients_KeepTheirOriginalSpelling(string to) =>
        Assert.Equal(to, Field(RoundTrip($"From: anna@example.com\nTo: {to}\n").Mbox, "To"));

    [Fact]
    public void RecipientRemovedInOutlook_DoesNotComeBack()
    {
        string? to = Field(RoundTrip("From: anna@example.com\nTo: Team: bo@example.org, cara@example.org;\n", p => p.Message.To.RemoveAt(1)).Mbox, "To");
        Assert.Contains("bo@example.org", to);
        Assert.DoesNotContain("cara@example.org", to);
        Assert.DoesNotContain("Team", to);
    }

    // A piece of a split mail and a link to a file elsewhere are text files in the PST.
    [Theory]
    [InlineData("Content-Type: message/partial; id=\"a@example.com\"; number=2; total=2\n", "piece two\n")]
    [InlineData("Content-Type: multipart/mixed; boundary=\"b\"\n", "--b\nContent-Type: text/plain\n\nx\n--b\n" +
        "Content-Type: message/external-body; access-type=URL; URL=\"https://example.com/file.pdf\"\n\nContent-Type: application/pdf\nContent-ID: <a@example.com>\n\n\n--b--\n")]
    public void PartThatStandsForSomethingElse_ComesBack(string type, string body)
    {
        var (mbox, warnings) = RoundTrip("From: anna@example.com\n" + type, body: body);
        Assert.Empty(warnings);
        string kept = type.Contains("partial") ? type : "Content-Type: message/external-body; access-type=URL; URL=\"https://example.com/file.pdf\"\n\nContent-Type: application/pdf\n";
        Assert.Contains(kept.Replace(" ", ""), mbox.Replace("\n\t", "").Replace(" ", ""));
        if (type.Contains("partial")) Assert.EndsWith("\n\npiece two\n", mbox.TrimEnd('\n') + "\n");
        Assert.DoesNotContain("attachment-1", mbox);
    }

    // Outlook shows one author. The others are in the stored header fields.
    [Theory]
    [InlineData("Anna Example <anna@example.com>, Dora Example <dora@example.com>")]
    [InlineData("anna@example.com, =?utf-8?q?S=C3=B8ren?= <soren@example.com>, Dora <dora@example.com>")]
    public void EveryAuthor_ComesBack(string from)
    {
        var (mbox, warnings) = RoundTrip($"From: {from}\nSender: anna@example.com\nTo: bo@example.org\n");
        Assert.Equal(from, Field(mbox, "From"));
        Assert.Equal("anna@example.com", Field(mbox, "Sender"));
        Assert.Empty(warnings);
    }

    // The field may be damaged, or written in a way that the library reads only in part.
    [Theory]
    [InlineData("From: Anna <anna@example.com>; Bo <bo2@example.com>")]
    [InlineData("From: Bo <bo2@example.com>, Anna <>")]
    [InlineData("From: Anna <anna@example.com>\nFrom: Bo <bo2@example.com>")]
    [InlineData("From: Anna <anna@example.com>, Bo <bo2@exa mple.org>, Carl <carl@example.net>")]
    [InlineData("From: Anna <>, Bo <bo2@example.com>, Carl <carl@example.net>")]
    public void EveryAuthorOfAnOddField_ComesBack(string from)
    {
        var (mbox, _) = RoundTrip($"{from}\nSender: anna@example.com\nTo: bo@example.org\n");
        Assert.Contains("\n" + from + "\n", mbox);
    }

    [Theory]
    [InlineData(0x0042, "New Name", "anna@example.com")]
    [InlineData(0x0065, "new@example.com", "new@example.com")]
    [InlineData(0x1035, "<sent-again@example.com>", "anna@example.com")]
    [InlineData(0x0C1A, "Somebody Else", "anna@example.com")]
    public void MailThatIsNoLongerTheSame_HasTheAuthorOfOutlook(int property, string value, string address)
    {
        var (mbox, warnings) = RoundTrip("From: Anna Example <anna@example.com>, Dora Example <dora@example.com>\nSender: Anna Example <anna@example.com>\nTo: bo@example.org\n",
            inOutlook: pc => pc.SetStringProperty((PSTFileFormat.PropertyID)property, value));
        Assert.Contains($"<{address}>", Field(mbox, "From"));
        Assert.DoesNotContain("dora", mbox.Split("\n\n")[0]);
        Assert.NotEmpty(warnings);
    }

    // A PST of Outlook has the mail as it came, without our mark. Its ID, its date and its first author all belong to the stored fields.
    private const string TwoAuthors = "From: Anna Example <anna@example.com>, Dora Example <dora@example.com>\nTo: bo@example.org\nMessage-ID: <two@example.com>\n";

    [Fact]
    public void EveryAuthorOfAMailThatOutlookImported_ComesBack()
    {
        var (mbox, warnings) = RoundTrip(TwoAuthors, p => p.Message.AdditionalFrom.Clear());
        Assert.Equal("Anna Example <anna@example.com>, Dora Example <dora@example.com>", Field(mbox, "From"));
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData(0x0042, "New Name", "anna@example.com")]
    [InlineData(0x0065, "new@example.com", "new@example.com")]
    [InlineData(0x1035, "<sent-again@example.com>", "anna@example.com")]
    [InlineData(0x0C1F, "else@example.com", "anna@example.com")]
    [InlineData(0x0039, null, "anna@example.com")]
    public void ImportedMailThatIsNoLongerTheSame_HasTheAuthorOfOutlook(int property, string? value, string address)
    {
        var (mbox, warnings) = RoundTrip(TwoAuthors, p => p.Message.AdditionalFrom.Clear(), inOutlook: pc =>
        {
            if (value is null) pc.SetDateTimeProperty((PSTFileFormat.PropertyID)property, new DateTime(2024, 4, 1, 0, 0, 0, DateTimeKind.Utc));
            else pc.SetStringProperty((PSTFileFormat.PropertyID)property, value);
        });
        Assert.Contains($"<{address}>", Field(mbox, "From"));
        Assert.DoesNotContain("dora", mbox.Split("\n\n")[0]);
        Assert.NotEmpty(warnings);
    }

    // Outlook has no groups. It takes the name of one for a part of the first name.
    [Theory]
    [InlineData("The Board: Bo Example <bo@example.org>, cara@example.org;, Dan Example <dan@example.org>", "The Board: Bo Example", true)]
    [InlineData("The Board: Bo Example <bo@example.org>, cara@example.org;, Dan Example <dan@example.org>", "The Bored: Bo Example", false)]
    [InlineData("Bo Example <bo@example.org>, Dan Example <dan@example.org>", "The Board: Bo Example", false)]
    public void GroupThatOutlookTookForAName_ComesBack(string to, string shown, bool same)
    {
        var (mbox, warnings) = RoundTrip($"From: anna@example.com\nTo: {to}\n", p => p.Message.To[0].Name = shown);
        if (same) Assert.Equal(to, Field(mbox, "To"));
        else Assert.Contains($"\"{shown}\" <bo@example.org>", Field(mbox, "To"));
        Assert.Empty(warnings);
    }

    private const string Two = "From: Anna Example <anna@example.com>, Dora Example <dora@example.com>\n";
    private static readonly byte[] Both = ReplyRecipientEntries.BuildFlatEntryList([new() { Name = "Anna Example", Email = "anna@example.com" }, new() { Name = "Dora Example", Email = "dora@example.com" }]);

    /// <summary>Thunderbird answers every author. Outlook does so only when the PST names them as the people to answer.</summary>
    [Fact]
    public void AReplyInOutlook_GoesToEveryAuthor()
    {
        byte[]? stored = null;
        string? names = null;
        var (mbox, warnings) = RoundTrip(Two + "To: bo@example.org\n", inOutlook: pc => (stored, names) = (pc.GetBytesProperty((PSTFileFormat.PropertyID)0x004F), pc.GetStringProperty((PSTFileFormat.PropertyID)0x0050)));
        Assert.Equal(Both, stored);
        Assert.Equal("Anna Example; Dora Example", names);
        Assert.Equal("Anna Example <anna@example.com>, Dora Example <dora@example.com>", Field(mbox, "From"));
        Assert.Null(Field(mbox, "Reply-To"));
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData(Two + "Reply-To: di@example.com\n", "di@example.com")]                  // the mail says whom to answer
    [InlineData("From: Anna <anna@example.com>, Dora\n", null)]                         // nobody could answer Dora
    [InlineData("From: Anna <anna@example.com>\n", null)]
    public void OtherMail_HasOnlyItsOwnReplyTo(string headers, string? reply)
    {
        byte[]? stored = null;
        var (mbox, _) = RoundTrip(headers, inOutlook: pc => stored = pc.GetBytesProperty((PSTFileFormat.PropertyID)0x004F));
        Assert.Equal(reply is null, stored is null);
        if (reply is not null) Assert.Equal(reply, Field(mbox, "Reply-To"));
    }

    [Fact]
    public void ADraft_GetsNoPeopleToAnswer()
    {
        byte[]? stored = [];
        RoundTrip(Two, edit: p => p.Message.IsDraft = true, inOutlook: pc => stored = pc.GetBytesProperty((PSTFileFormat.PropertyID)0x004F));
        Assert.Null(stored);
    }

    [Fact]
    public void PeopleToAnswerChangedInOutlook_AreAReplyTo()
    {
        var di = new Mail2Pst.Core.Models.MailAddress { Name = "Di", Email = "di@example.com" };
        var (mbox, _) = RoundTrip(Two, inOutlook: pc =>
        {
            pc.SetStringProperty((PSTFileFormat.PropertyID)0x0050, "Di");
            pc.SetBytesProperty((PSTFileFormat.PropertyID)0x004F, ReplyRecipientEntries.BuildFlatEntryList([di]));
        });
        Assert.Equal("Di <di@example.com>", Field(mbox, "Reply-To"));
    }

    [Fact]
    public void AuthorChangedInOutlook_LeavesNoOldPeopleToAnswer()
    {
        var (mbox, warnings) = RoundTrip(Two, inOutlook: pc =>
        {
            foreach (int name in new[] { 0x0042, 0x0C1A }) pc.SetStringProperty((PSTFileFormat.PropertyID)name, "Eva");
            foreach (int address in new[] { 0x0065, 0x0C1F }) pc.SetStringProperty((PSTFileFormat.PropertyID)address, "eva@example.com");
        });
        Assert.Equal("Eva <eva@example.com>", Field(mbox, "From"));
        Assert.Null(Field(mbox, "Reply-To"));
        Assert.Contains(warnings, w => w.Contains("From header differs"));
    }

    private static string Many(int people) => string.Join(",\n ", Enumerable.Range(1, people).Select(i => $"Person {i:000} <person{i:000}@example.com>"));
    private static int Count(byte[]? entries) => entries is null ? 0 : BitConverter.ToInt32(entries);

    /// <summary>Outlook cannot open a mail of ours with 8,224 bytes of them. With 8,120 it can.</summary>
    [Theory]
    [InlineData(20)]
    [InlineData(79)]
    [InlineData(257)]
    public void ManyPeopleToAnswer_AreOnlyAsManyAsOutlookOpens_AndAllComeBack(int people)
    {
        byte[]? stored = null;
        string? names = null;
        var (mbox, warnings) = RoundTrip($"From: anna@example.com\nReply-To: {Many(people)}\n",
            inOutlook: pc => (stored, names) = (pc.GetBytesProperty((PSTFileFormat.PropertyID)0x004F), pc.GetStringProperty((PSTFileFormat.PropertyID)0x0050)));
        Assert.InRange(stored!.Length, people == 20 ? 1 : 7900, 8120);
        Assert.Equal(Count(stored), names!.Split(';').Length);
        Assert.Equal(people == 20, Count(stored) == people);
        Assert.Equal(Many(people).Replace("\n", ""), Regex.Replace(Field(mbox, "Reply-To")!, @"\n[ \t]", " "));
        Assert.Empty(warnings);
    }

    [Fact]
    public void ManyAuthors_AreNoReplyTo_AndAllComeBack()
    {
        byte[]? stored = null;
        var (mbox, _) = RoundTrip($"From: {Many(120)}\n", inOutlook: pc => stored = pc.GetBytesProperty((PSTFileFormat.PropertyID)0x004F));
        Assert.InRange(stored!.Length, 7900, 8120);
        Assert.Equal(Many(120).Replace("\n", ""), Regex.Replace(Field(mbox, "From")!, @"\n[ \t]", " "));
        Assert.Null(Field(mbox, "Reply-To"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ManyPeopleToAnswer_AreOnlyThoseOfOutlook_AfterAnEditThere(bool people)
    {
        var (mbox, _) = RoundTrip($"From: anna@example.com\nReply-To: {Many(100)}\n", inOutlook: pc =>
        {
            if (people)
            {
                pc.SetStringProperty((PSTFileFormat.PropertyID)0x0050, "Di");
                pc.SetBytesProperty((PSTFileFormat.PropertyID)0x004F, ReplyRecipientEntries.BuildFlatEntryList([new() { Name = "Di", Email = "di@example.com" }]));
            }
            else pc.SetStringProperty((PSTFileFormat.PropertyID)0x007D, "From: anna@example.com\r\nReply-To: someone@example.net\r\n");
        });
        string reply = Field(mbox, "Reply-To")!;
        Assert.Contains(people ? "di@example.com" : "person001@example.com", reply);
        Assert.DoesNotContain(people ? "person" : "someone", reply);
    }

    [Theory]
    [InlineData(20, true, null)]
    [InlineData(100, true, "reply-addresses-shortened")]
    [InlineData(100, false, "reply-addresses-lost")]        // the internet headers do not have them either
    public void ManyPeopleToAnswer_AreReported(int people, bool headers, string? code)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string source = Path.Combine(dir.FullName, "source");
            File.WriteAllText(source, $"From - Mon Jan 01 00:00:00 2024\nFrom: anna@example.com\nReply-To: {Many(people)}\nSubject: x\nDate: Tue, 05 Mar 2024 10:41:00 +0100\n\nText\n");
            var planned = new PlannedMessage { TargetFolderPath = new[] { "Inbox" }, Message = Assert.Single(new MboxParser().Parse(source)).Message! };
            if (!headers) planned.Message.TransportHeaders = "From: anna@example.com\r\n";
            var report = new ConversionReport();
            new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, new[] { planned }, dir.FullName, report);
            var found = report.Issues.Where(i => i.Code.StartsWith("reply-", StringComparison.Ordinal)).ToList();
            Assert.Equal(code is null ? [] : new[] { code }, found.Select(i => i.Code));
            if (code is not null) Assert.Equal(headers ? IssueOrigin.Destination : IssueOrigin.Converter, found[0].Origin);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void NameChangedInOutlook_Wins() =>
        Assert.Contains("New Name", Field(RoundTrip("From: anna@example.com\nTo: Old Name <bo@example.org>\n", p => p.Message.To[0].Name = "New Name").Mbox, "To"));
}
