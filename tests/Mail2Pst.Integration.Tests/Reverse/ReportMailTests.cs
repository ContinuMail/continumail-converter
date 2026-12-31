// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>Delivery reports and receipts, from Thunderbird to a real PST and back past the check of the export.</summary>
public class ReportMailTests
{
    private const string Text = "Content-Type: text/plain; charset=utf-8\n\nYour message was not delivered.\n";
    private const string Status = "Content-Type: message/delivery-status\n\nReporting-MTA: dns; mx.example.org\n\nFinal-Recipient: rfc822; gone@example.org\nAction: failed\nStatus: 5.1.1\nDiagnostic-Code: smtp; 550 5.1.1 No such mailbox\n\n";
    private const string Returned = "Content-Type: message/rfc822\n\nFrom: Anna Example <anna@example.com>\nSubject: Returned subject\nMessage-ID: <returned@example.com>\nContent-Type: text/plain\n\nReturned text\n";
    private const string Headers = "Content-Type: text/rfc822-headers\n\nFrom: Anna Example <anna@example.com>\nSubject: Returned subject\n\n";
    private const string Receipt = "Content-Type: message/disposition-notification\n\nReporting-UA: mail.example.org; Synthetic\nFinal-Recipient: rfc822;bo@example.org\nOriginal-Message-ID: <asked@example.com>\nDisposition: manual-action/MDN-sent-manually; displayed\n\n";

    private static string Report(string type, params string[] parts) => $"Content-Type: multipart/report; report-type={type}; boundary=\"r1\"\n\n" + string.Concat(parts.Select(p => $"--r1\n{p}")) + "--r1--\n";
    private static string Bounce(params string[] more) => Report("delivery-status", [Text, Status, .. more]);
    private static string Read(string receipt) => Report("disposition-notification", [Text, receipt]);

    // ---- from Thunderbird ----

    // Outlook's own window for a report shows neither files nor receivers, so a bounce stays an ordinary mail, as Outlook itself imports it.
    [Fact]
    public void Bounce_IsAMailWithEveryPartInReach() => RoundTrip(Bounce(Returned), note =>
    {
        Assert.Equal("IPM.Note", Value(note, 0x001A));
        Assert.Equal(new[] { "details.txt", null }, Files(note));
        Assert.Equal("Returned subject", note.GetAttachmentObject(1).PC.GetStringProperty(PropertyID.PidTagDisplayName));
        Assert.Equal("Returned text", note.GetAttachmentObject(1).OpenMessage().Body.Trim());
    }, "report-type=delivery-status", Status, "Content-Type: message/rfc822\n\nFrom: Anna Example <anna@example.com>\nSubject: Returned subject\nMessage-ID: <returned@example.com>\n", "\n\nReturned text\n");

    [Fact]
    public void ReturnedHeaders_AreAFileOfTheirOwnKind() => RoundTrip(Bounce(Headers), note =>
    {
        Assert.Equal("details.txt", Files(note)[0]);
        Assert.Equal("text/rfc822-headers", note.GetAttachmentObject(1).PC.GetStringProperty(PropertyID.PidTagAttachMimeTag));
        Assert.EndsWith(".txt", Files(note)[1]);
    }, Status, Headers);

    // The library adds a blank line to header fields, and leaves out a line that is no field.
    [Theory]
    [InlineData("Subject: a\n")]
    [InlineData("Subject: a\n\n")]
    [InlineData("Subject: a\n\n\n")]
    [InlineData("no field\nSubject: =?utf-8?q?s=C3=B8d?=\n\n")]
    [InlineData("Subject: a\n\nsome text\n")]
    [InlineData("Subject: s\u00f8d")]
    public void ReturnedHeaders_AreTheBytesOfTheMail(string fields)
    {
        string mail = Bounce("Content-Type: text/rfc822-headers; charset=utf-8\nContent-Description: Headers\n\n" + fields + "\n");
        RoundTrip(mail, note =>
        {
            byte[] stored = note.GetAttachmentObject(1).PC.GetBytesProperty(PropertyID.PidTagAttachData);
            Assert.Equal(fields, System.Text.Encoding.UTF8.GetString(stored));
        }, "Content-Description: Headers", "\n\n" + fields + "\n--");
    }

    [Theory]
    [InlineData("displayed", "REPORT.IPM.Note.IPNRN")]
    [InlineData("deleted", "REPORT.IPM.Note.IPNNRN")]
    [InlineData("Displayed/error", "REPORT.IPM.Note.IPNRN")]
    public void Receipt_IsOneInOutlook(string what, string type) => RoundTrip(Read(Receipt.Replace("displayed", what)), note =>
    {
        Assert.Equal(type, Value(note, 0x001A));
        Assert.Equal(what, Value(note, 0x0080));
        Assert.Equal("manual-action/MDN-sent-manually", Value(note, 0x0081));
        Assert.Equal("<asked@example.com>", Value(note, 0x1042));
        Assert.Empty(Files(note));
    }, "report-type=disposition-notification", Receipt.Replace("displayed", what));

    // Seen in Outlook 16: its window for receipts shows From, To and the subject, and no other people.
    [Theory]
    [InlineData("Cc: Carl Example <carl@example.net>")]
    [InlineData("Bcc: Carl Example <carl@example.net>")]
    [InlineData("Sender: Carl Example <carl@example.net>")]
    public void ReceiptWithPeopleThatItsWindowHides_IsAnOrdinaryMail(string field) => RoundTrip(field + "\n" + Read(Receipt), note =>
    {
        Assert.Equal("IPM.Note", Value(note, 0x001A));
        Assert.Equal(["details.txt"], Files(note));
    }, field, Receipt);

    [Fact]
    public void ReceiptWithANul_KeepsItsDetailsInReach() =>
        RoundTrip(Read(Receipt.Replace("displayed", "displayed/a\0b")), note => { Assert.Equal("IPM.Note", Value(note, 0x001A)); Assert.Equal(["details.txt"], Files(note)); },
            System.Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes(Receipt.Split("\n\n", 2)[1].Replace("displayed", "displayed/a\0b")))[..60]);      // without its original, a part with a NUL must be encoded

    // Outlook has no kind for these, and its window for receipts would hide the files.
    [Fact]
    public void ReceiptThatOutlookDoesNotKnow_KeepsItsDetailsInReach()
    {
        RoundTrip(Read(Receipt.Replace("displayed", "denied")), note =>
        {
            Assert.Equal("IPM.Note", Value(note, 0x001A));
            Assert.Equal(["details.txt"], Files(note));
        }, Receipt.Replace("displayed", "denied"));
        RoundTrip(Report("disposition-notification", Text, Receipt, Headers), note =>
        {
            Assert.Equal("IPM.Note", Value(note, 0x001A));
            Assert.Equal(2, Files(note).Length);
        }, Receipt, Headers);
        RoundTrip(Read("Content-Type: message/disposition-notification\n\nnothing of use\n\n"), note => Assert.Equal(["details.txt"], Files(note)), "nothing of use");
    }

    [Fact]
    public void ReceiptWithAnInReplyTo_KeepsBoth() => RoundTrip("In-Reply-To: <other@example.com>\n" + Read(Receipt), note =>
    {
        Assert.Equal("<other@example.com>", Value(note, 0x1042));
        Assert.Equal("<asked@example.com>", Value(note, 0x1046));
    }, "In-Reply-To: <other@example.com>", Receipt);

    // ---- from Outlook ----

    private sealed record Failed(string Name, string Address, int? Status, int? Reason, int? Diagnostic, string? Details, string? Text = null, string? Server = null, DateTime? At = null, bool NoTime = false);
    private static readonly DateTime Sent = new(2024, 3, 5, 9, 41, 0, DateTimeKind.Utc);
    private static readonly Failed Gone = new("Gone Example", "gone@example.org", 511, 0, 35, "<mx.example.org #5.1.1 smtp;550 5.1.1 mailbox unknown>");

    // Exchange stores the people that a mail failed for as the receivers of the report.
    private static (string Text, MimeKit.MimeMessage Mail, ExportReport Report) Native(string type, Failed[] people, string? body = "Not delivered.", Action<Note>? change = null, string headers = "To: Anna Example <anna@example.com>\r\n", Action<MimeKit.MimeMessage>? tamper = null)
    {
        string text = "";
        ExportReport? report = null;
        InFolder(dir =>
        {
            string pst = Path.Combine(dir, "t.pst");
            PSTFile.CreateEmptyStore(pst);
            var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            file.BeginSavingChanges();
            PSTFolder folder = file.TopOfPersonalFolders.CreateChildFolder("Inbox", FolderItemTypeName.Note);
            Note note = Note.CreateNewNote(file, folder.NodeID);
            note.Subject = "Undeliverable: Hello";
            note.PC.SetStringProperty(PropertyID.PidTagMessageClass, type);
            note.SentRepresentingName = note.SenderName = "Postmaster";
            note.SentRepresentingAddressType = note.SenderAddressType = "SMTP";
            note.SentRepresentingEmailAddress = note.SenderEmailAddress = "postmaster@example.org";
            note.PC.SetDateTimeProperty(PropertyID.PidTagClientSubmitTime, Sent);
            if (body is not null) note.PC.SetStringProperty(PropertyID.PidTagBody, body);
            note.PC.SetStringProperty((PropertyID)0x007D, headers);
            if (people.Length > 0) note.AddRecipients(people.Select(p => new MessageRecipient(p.Name, p.Address, false)).ToList());
            for (int i = 0; i < people.Length; i++)
            {
                var table = note.RecipientsTable!;
                void Number(int id, int? value) { table.AddPropertyColumnIfNotExist((PropertyID)id, PropertyTypeName.PtypInteger32); if (value is { } v) table.SetInt32Property(i, (PropertyID)id, v); }
                void Words(int id, string? value) { table.AddPropertyColumnIfNotExist((PropertyID)id, PropertyTypeName.PtypString); if (value is not null) table.SetStringProperty(i, (PropertyID)id, value); }
                Number(0x0C20, people[i].Status); Number(0x0C04, people[i].Reason); Number(0x0C05, people[i].Diagnostic);
                Words(0x0C1B, people[i].Details); Words(0x1001, people[i].Text); Words(0x0C21, people[i].Server);
                table.AddPropertyColumnIfNotExist((PropertyID)0x0032, PropertyTypeName.PtypTime);
                if (!people[i].NoTime) table.SetDateTimeProperty(i, (PropertyID)0x0032, people[i].At ?? Sent);
            }
            change?.Invoke(note);
            note.SaveChanges();
            folder.AddMessage(note);
            folder.SaveChanges();
            file.EndSavingChanges();
            file.CloseFile();
            var runner = tamper is null ? new PstExportRunner() : new PstExportRunner(sink => new Tampered(new MimeReconstructor(sink), tamper));
            report = runner.Run(pst, Path.Combine(dir, "out"), false);
            text = File.ReadAllText(Assert.Single(report.MboxFiles)).ReplaceLineEndings("\n");
        });
        var parser = new MimeKit.MimeParser(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)), MimeKit.MimeFormat.Mbox);
        return (text, parser.ParseMessage(), report!);
    }

    private sealed class Tampered(IMimeReconstructor real, Action<MimeKit.MimeMessage> change) : IMimeReconstructor
    {
        public MimeKit.MimeMessage Reconstruct(PstMailMessage message)
        {
            MimeKit.MimeMessage mail = real.Reconstruct(message);
            change(mail);
            return mail;
        }
    }

    // The check after the export reads the PST by itself, so a mistake in the export does not hide itself.
    [Theory]
    [InlineData("gone@example.org", "bo@example.org")]
    [InlineData("Status: 5.1.1", "Status: 5.1.2")]
    [InlineData("Action: failed", "Action: delayed")]
    [InlineData("mailbox unknown", "mailbox full")]
    [InlineData("Remote-MTA: dns; mx.example.org\r\n", "")]
    [InlineData("X-Display-Name: Gone Example", "X-Display-Name: Bo Example")]
    [InlineData("X-Original-Subject: Hello", "X-Original-Subject: Hallo")]
    [InlineData("\r\n\r\nFinal-Recipient", "\r\nFinal-Recipient")]
    [InlineData("X-Outlook-Diagnostic-Code: 12", "X-Outlook-Diagnostic-Code: 13")]
    [InlineData("X-Report-Date: Tue", "X-Reported-On: Tue")]
    [InlineData(null, null)]
    [InlineData("to", null)]
    [InlineData("part", null)]
    public void MistakeInAReport_IsFound(string? from, string? to)
    {
        var people = new[] { Gone with { Server = "mx.example.org" }, new Failed("Bo", "bo2@example.org", 511, 5, 12, null, At: Sent.AddMinutes(3)) };
        var (_, _, report) = Native("REPORT.IPM.Note.NDR", people, change: n => n.PC.SetStringProperty((PropertyID)0x0049, "Hello"), tamper: mail =>
        {
            var report = Assert.IsAssignableFrom<MimeKit.Multipart>(mail.Body);
            var details = report.OfType<MimeKit.MimePart>().Single(p => p.ContentType.IsMimeType("message", "delivery-status"));
            if (from == "to") { mail.To.Clear(); mail.To.Add(new MimeKit.MailboxAddress("Gone Example", "gone@example.org")); }
            else if (from == "part") report.Remove(details);
            else if (from is not null)
            {
                using var bytes = new MemoryStream();
                Assert.NotNull(details.Content);
                details.Content.DecodeTo(bytes);
                string text = System.Text.Encoding.ASCII.GetString(bytes.ToArray());
                Assert.Contains(from, text);
                details.Content = new MimeKit.MimeContent(new MemoryStream(System.Text.Encoding.ASCII.GetBytes(text.Replace(from, to))));
            }
        });
        Assert.Equal(from is not null, report.Issues.Count > 0);
    }

    private static MimeKit.HeaderList[] Details(MimeKit.MimeMessage mail) => Assert.Single(mail.BodyParts.OfType<MimeKit.MessageDeliveryStatus>()).StatusGroups.ToArray();

    [Fact]
    public void Bounce_IsToTheOwnerOfTheMailbox_NotToWhomItFailedFor()
    {
        var (text, mail, report) = Native("REPORT.IPM.Note.NDR", [Gone], change: n => n.PC.SetStringProperty((PropertyID)0x6820, "mail.example.org"));

        Assert.Empty(report.Warnings.Select(w => w.ToString()));
        Assert.Equal("\"Anna Example\" <anna@example.com>", mail.To.ToString());
        Assert.Equal("Not delivered.", mail.TextBody?.TrimEnd());
        Assert.NotNull(mail.Body);
        Assert.Equal("delivery-status", mail.Body.ContentType.Parameters["report-type"]);
        var blocks = Details(mail);
        Assert.Equal("dns; mail.example.org", blocks[0]["Reporting-MTA"]);
        Assert.Equal(["rfc822; gone@example.org", "failed", "5.1.1", "<mx.example.org #5.1.1 smtp;550 5.1.1 mailbox unknown>", "Gone Example"],
            new[] { "Final-Recipient", "Action", "Status", "X-Supplementary-Info", "X-Display-Name" }.Select(f => blocks[1][f]));
        Assert.DoesNotContain("X-Outlook", text);
    }

    /// <summary>Another computer wrote the details. Only digits that mail knows are a status.</summary>
    [Fact]
    public void StatusInOtherDigits_IsNone() =>
        Assert.Equal(["5.1.10", "5.1.0"], new[] { "<mx #5.1.\u0661\u0660; #5.1.1\u0660; #5.1.10>", "#5.\u0661.0" }.Select(d => new ReportPerson("gone@example.org", null) { Status = 510, Details = d }.FullStatus(true)));

    /// <summary>The check does not know what kind of person it is, but another text is still another one.</summary>
    [Theory]
    [InlineData("\u0667", "\u0668")]
    [InlineData("99999999999", "99999999998")]
    public void PersonOfAKindThatIsNoNumber_IsStillCompared(string kind, string other)
    {
        static string Field(string kind) => $"Old <old@example.com> (type {kind})";
        void Stored(Note n) => n.PC.SetStringProperty(PropertyID.PidTagTransportMessageHeaders, $"X-Outlook-Other-Recipient: {Field(kind)}\r\n");
        void Change(MimeKit.MimeMessage m) => m.Headers.Single(h => h.Field == "X-Outlook-Other-Recipient").SetRawValue(System.Text.Encoding.UTF8.GetBytes($" {Field(other)}\r\n"));
        Assert.DoesNotContain(Native("REPORT.IPM.Note.NDR", [Gone], change: Stored).Report.Issues, i => i.Code == "address-changed");
        Assert.Contains(Native("REPORT.IPM.Note.NDR", [Gone], change: Stored, tamper: Change).Report.Issues, i => i.Code == "address-changed");
    }

    [Fact]
    public void ReportForThreePeople_KeepsEach()
    {
        var (text, mail, report) = Native("REPORT.IPM.Note.NDR",
        [
            Gone,
            new("Bo", "bo@example.org", 540, 0, 2, "<#5.7.134 smtp;550 other number>", "Søren må ikke skrive hertil. " + new string('x', 90), "mx2.example.org"),
            new("odd@example.org", "odd@example.org", 77, 5, 12, null, At: Sent.AddMinutes(3)),
        ]);

        Assert.Empty(report.Warnings.Select(w => w.ToString()));
        var blocks = Details(mail)[^3..];
        Assert.Equal(["5.1.1", "5.4.0", null], blocks.Select(b => b["Status"]));
        Assert.Equal(["Gone Example", "Bo", null], blocks.Select(b => b["X-Display-Name"]));
        Assert.Equal("Søren må ikke skrive hertil. " + new string('x', 90), blocks[1]["X-Report-Text"]);
        Assert.Equal("dns; mx2.example.org", blocks[1]["Remote-MTA"]);
        // Numbers that no status stands for are kept as they are.
        Assert.Equal(["77", "5", "12"], new[] { "X-Outlook-Status-Code", "X-Outlook-Reason-Code", "X-Outlook-Diagnostic-Code" }.Select(f => blocks[2][f]));
        Assert.Contains("X-Report-Date: Tue, 05 Mar 2024 09:44:00 +0000", text);
    }

    [Fact]
    public void ReportWithoutText_KeepsTheReason()
    {
        var (_, mail, report) = Native("REPORT.IPM.Note.NDR", [Gone with { Text = "550 5.1.1 mailbox unknown" }], body: null, change: n => n.PC.SetStringProperty((PropertyID)0x1001, "550 5.1.1 mailbox unknown"));

        Assert.Empty(report.Warnings.Select(w => w.ToString()));
        Assert.Equal("550 5.1.1 mailbox unknown", mail.TextBody?.TrimEnd());
        Assert.Equal("550 5.1.1 mailbox unknown", Details(mail)[^1]["X-Report-Text"]);
    }

    [Theory]
    [InlineData("DR", "delivered")]
    [InlineData("Delayed.DR", "delayed")]
    [InlineData("Relayed.DR", "relayed")]
    [InlineData("Expanded.DR", "expanded")]
    public void KindOfReport_IsTheAction(string type, string action)
    {
        var (_, mail, report) = Native("REPORT.IPM.Note." + type, [Gone]);
        Assert.Empty(report.Warnings.Select(w => w.ToString()));
        Assert.Equal(action, Details(mail)[^1]["Action"]);
    }

    [Fact]
    public void WhatTheReportIsAbout_IsKept()
    {
        var (_, mail, report) = Native("REPORT.IPM.Note.NDR", [Gone], change: n =>
        {
            n.PC.SetStringProperty((PropertyID)0x0049, "Hello  two spaces");
            n.PC.SetStringProperty((PropertyID)0x1046, "<first@example.com>");
            n.PC.SetStringProperty((PropertyID)0x0074, "Gone Example; Bo");
            n.PC.SetDateTimeProperty((PropertyID)0x004E, Sent.AddMinutes(-2));
        });
        Assert.Empty(report.Warnings.Select(w => w.ToString()));
        Assert.Equal(["<first@example.com>", "Hello  two spaces", "Tue, 05 Mar 2024 09:39:00 +0000", "Gone Example; Bo"],
            new[] { "X-Original-Message-ID", "X-Original-Subject", "X-Original-Date", "X-Original-To" }.Select(f => Details(mail)[0][f]));
    }

    [Theory]
    [InlineData("REPORT.IPM.Schedule.Meeting.Request.NDR", "IPM.Schedule.Meeting.Request", "failed")]
    [InlineData("REPORT.IPM.Schedule.Meeting.Resp.Pos.Delayed.DR", "IPM.Schedule.Meeting.Resp.Pos", "delayed")]
    public void ReportAboutAMeeting_SaysSo(string type, string about, string action)
    {
        var (_, mail, report) = Native(type, [Gone]);
        Assert.Empty(report.Warnings.Select(w => w.ToString()));
        Assert.Equal(about, Details(mail)[0]["X-Original-Message-Class"]);
        Assert.Equal(action, Details(mail)[1]["Action"]);
    }

    [Fact]
    public void Receipt_KeepsWhoAndWhen()
    {
        var (text, mail, report) = Native("Report.IPM.Note.IPNRN", [], "Your message was read on Tuesday.", n =>
        {
            n.AddRecipient(new MessageRecipient("Anna Example", "anna@example.com", false));
            n.PC.SetStringProperty((PropertyID)0x0080, "displayed");
            n.PC.SetStringProperty((PropertyID)0x0081, "manual-action/MDN-sent-manually");
            n.PC.SetStringProperty((PropertyID)0x1042, "<asked@example.com>");
        });
        Assert.Empty(report.Warnings.Select(w => w.ToString()));
        Assert.Contains("report-type=disposition-notification", text);
        Assert.Contains("Final-Recipient: rfc822; postmaster@example.org\nOriginal-Message-ID: <asked@example.com>\nDisposition: manual-action/MDN-sent-manually; displayed\nX-Display-Name: Postmaster\n", text);
        Assert.Equal(Sent, mail.Date.UtcDateTime);
        Assert.Equal("anna@example.com", Assert.Single(mail.To.Mailboxes).Address);
        Assert.DoesNotContain("In-Reply-To", text);
    }

    // Outlook imports a bounce as an ordinary mail with its parts as files. Its header fields still say what it was.
    [Fact]
    public void BounceThatOutlookImported_IsAReportAgain()
    {
        const string status = "Reporting-MTA: dns; mx.example.org\r\n\r\nFinal-Recipient: rfc822; gone@example.org\r\nAction: failed\r\nStatus: 5.1.1\r\n";
        (string, MimeKit.MimeMessage Mail, ExportReport Report) Of(string type, string headers) => Native("IPM.Note", [], change: n =>
        {
            n.AddRecipient(new MessageRecipient("Anna Example", "anna@example.com", false));
            n.CreateSubnodeBTreeIfNotExist();
            var file = AttachmentObject.CreateNewAttachmentObject(n.File, n.SubnodeBTree);
            file.PC.SetStringProperty(PropertyID.PidTagAttachLongFilename, "details.txt");
            file.PC.SetStringProperty(PropertyID.PidTagAttachMimeTag, type);
            file.PC.SetInt32Property(PropertyID.PidTagAttachMethod, (int)AttachMethod.ByValue);
            file.PC.SetBytesProperty(PropertyID.PidTagAttachData, System.Text.Encoding.ASCII.GetBytes(status));
            file.SaveChanges(n.SubnodeBTree);
            n.AddAttachment(file);
        }, headers: "To: Anna Example <anna@example.com>\r\n" + headers);
        const string field = "Content-Type: multipart/report;\r\n report-type=delivery-status; boundary=\"x\"\r\n";

        var (_, mail, report) = Of("message/delivery-status", field);
        Assert.Empty(report.Warnings.Select(w => w.ToString()));
        Assert.NotNull(mail.Body);
        Assert.Equal("multipart/report", mail.Body.ContentType.MimeType);
        Assert.Equal("delivery-status", mail.Body.ContentType.Parameters["report-type"]);
        Assert.Equal("5.1.1", Details(mail)[1]["Status"]);
        // The file was removed, or the mail never was a report.
        Assert.Equal("multipart/mixed", Of("text/plain", field).Mail.Body?.ContentType.MimeType);
        Assert.Equal("multipart/mixed", Of("message/delivery-status", "Content-Type: multipart/mixed; boundary=\"x\"\r\n").Mail.Body?.ContentType.MimeType);
    }

    [Fact]
    public void ReceiptWithNothingButItsClass_LosesNothing()
    {
        var (text, _, report) = Native("REPORT.IPM.Note.IPNNRN", [], "Not read", headers: "");
        Assert.Empty(report.Issues.Select(i => i.Code));
        Assert.Contains("X-Disposition-Type: deleted\n", text);
    }

    // ---- odd reports ----

    private static string[] Codes(ExportReport report) => report.Issues.Select(i => i.Code).ToArray();
    private static Action<Note> With(params (int Id, object Value)[] values) => n =>
    {
        foreach (var (id, value) in values)
            if (value is DateTime time) n.PC.SetDateTimeProperty((PropertyID)id, time); else n.PC.SetStringProperty((PropertyID)id, (string)value);
    };

    // Every row of a delivery report is somebody it is about, also one without numbers.
    [Fact]
    public void PersonWithoutNumbers_IsNoReceiver()
    {
        var (_, mail, report) = Native("REPORT.IPM.Note.NDR", [Gone, new("Bo Failed", "bo@example.org", null, null, null, null)]);
        Assert.Equal("anna@example.com", Assert.Single(mail.To.Mailboxes).Address);
        Assert.Equal("rfc822; bo@example.org", Details(mail)[^1]["Final-Recipient"]);
        Assert.Null(Details(mail)[^1]["Status"]);
        Assert.Empty(Codes(report));   // the time of the report is in the row

        // Without anything in the row it is not certain, and nobody is named as a receiver.
        (_, mail, report) = Native("REPORT.IPM.Note.NDR", [Gone, new("Bo Failed", "bo@example.org", null, null, null, null, NoTime: true)]);
        Assert.Equal("anna@example.com", Assert.Single(mail.To.Mailboxes).Address);
        Assert.Contains("special-item-partial", Codes(report));

        // The receiver of the report herself, as the header fields say.
        (_, mail, report) = Native("REPORT.IPM.Note.NDR", [Gone, new("Anna Example", "anna@example.com", null, null, null, null, NoTime: true)]);
        Assert.Equal("anna@example.com", Assert.Single(mail.To.Mailboxes).Address);
        Assert.Equal("rfc822; gone@example.org", Details(mail)[^1]["Final-Recipient"]);
        Assert.Empty(Codes(report));

        // A class that nobody knows does not make the person who was not reached a receiver either.
        (_, mail, report) = Native("REPORT.IPM.Note.Other", [Gone]);
        Assert.Equal("anna@example.com", Assert.Single(mail.To.Mailboxes).Address);
        Assert.Contains("special-item-partial", Codes(report));
    }

    [Theory]
    [InlineData("Your message of Monday")]
    [InlineData("<>")]
    public void ReceiptWithAnInReplyToThatIsNoId_KeepsItAsItIs(string value) =>
        RoundTrip($"In-Reply-To: {value}\n" + Read(Receipt), note =>
        {
            Assert.Equal("<asked@example.com>", Value(note, 0x1046));
            Assert.Null(Value(note, 0x1042));
        }, $"In-Reply-To: {value}\n", Receipt);

    [Fact]
    public void ReceiptWithTwoIds_KeepsBoth()
    {
        var (_, mail, report) = Native("REPORT.IPM.Note.IPNRN", [], change: With((0x1042, "<answered@example.com>"), (0x1046, "<asked@example.com>"), (0x0081, "manual-action/MDN-sent-manually")), headers: "");
        Assert.Equal("answered@example.com", mail.InReplyTo);
        Assert.Contains("Original-Message-ID: <asked@example.com>", Raw(mail));
        Assert.Empty(Codes(report));
    }

    private static string Raw(MimeKit.MimeMessage mail) { using var all = new MemoryStream(); mail.WriteTo(all); return System.Text.Encoding.UTF8.GetString(all.ToArray()).ReplaceLineEndings("\n"); }

    // Only a failure has a status that follows from its reason.
    [Theory]
    [InlineData(0, null)]
    [InlineData(0, 0)]
    public void ReportOfSuccess_GetsNoStatusOfAFailure(int reason, int? diagnostic)
    {
        var (text, _, report) = Native("REPORT.IPM.Note.DR", [new("Bo", "bo@example.org", null, reason, diagnostic, null)]);
        Assert.DoesNotContain("\nStatus:", text);
        Assert.Contains("X-Outlook-Reason-Code: 0", text);
        Assert.Empty(Codes(report));
    }

    [Theory]
    [InlineData(">From bounce@example.org Mon Jan  1 00:00:00 2024\n")]
    [InlineData("this is no field\n")]
    public void ReturnedMailWithAnOddFirstLine_KeepsIt(string first)
    {
        string mail = "Content-Type: message/rfc822\n\n" + first + "From: a@example.org\nSubject: q\n\ntext\n";
        RoundTrip(Bounce(mail), note => Assert.StartsWith(first.Trim().TrimStart('>') /* the mbox file adds it */, BytesOf(note.GetAttachmentObject(1))), "Content-Type: message/rfc822", first + "From: a@example.org\nSubject: q\n\ntext");
    }

    // The PST does not say who or what sent the receipt.
    [Fact]
    public void ReceiptWithoutItsMode_DoesNotMakeOneUp()
    {
        var (text, _, report) = Native("REPORT.IPM.Note.IPNRN", [], change: With((0x0080, "displayed")), headers: "");
        Assert.DoesNotContain("MDN-sent", text);
        Assert.Contains("X-Disposition-Type: displayed", text);
        Assert.Empty(Codes(report));
    }

    [Theory]
    [InlineData("postmaster@example.org", "wrong@example.net")]
    [InlineData("X-Display-Name: Postmaster", "X-Display-Name: Other")]
    [InlineData("X-Original-Subject: Hello", "X-Original-Subject: Other")]
    [InlineData("X-MSExch-Correlation-Key: AQI=", "X-MSExch-Correlation-Key: AQM=")]
    [InlineData("X-Report-Name: Read", "X-Report-Name: Other")]
    [InlineData("X-Original-Subject", "X-Made-Up: 1\r\nX-Original-Subject")]
    [InlineData("", "")]
    public void MistakeInAReceipt_IsFound(string from, string to)
    {
        var (_, _, report) = Native("REPORT.IPM.Note.IPNRN", [], change: n =>
        {
            With((0x0080, "displayed"), (0x0081, "manual-action/MDN-sent-manually"), (0x0049, "Hello"), (0x003A, "Read"))(n);
            n.PC.SetBytesProperty((PropertyID)0x0025, [1, 2]);
        }, headers: "", tamper: mail =>
        {
            if (from.Length == 0) return;
            var details = Assert.IsAssignableFrom<MimeKit.Multipart>(mail.Body).OfType<MimeKit.MimePart>().Single(p => p.ContentType.IsMimeType("message", "disposition-notification"));
            using var bytes = new MemoryStream();
            Assert.NotNull(details.Content);
            details.Content.DecodeTo(bytes);
            string text = System.Text.Encoding.ASCII.GetString(bytes.ToArray());
            Assert.Contains(from, text);
            details.Content = new MimeKit.MimeContent(new MemoryStream(System.Text.Encoding.ASCII.GetBytes(text.Replace(from, to))));
        });
        Assert.Equal(from.Length > 0, report.Issues.Count > 0);
    }

    [Fact]
    public void OtherValuesOfAReport_AreKept()
    {
        var (_, mail, report) = Native("REPORT.IPM.Note.NDR", [Gone], change: n =>
        {
            With((0x002A, Sent.AddMinutes(1)), (0x0055, Sent.AddMinutes(-3)), (0x003A, "Name of the report"), (0x005A, "Anna Original"), (0x004D, "Author Original"))(n);
            n.RecipientsTable!.AddPropertyColumnIfNotExist((PropertyID)0x0C06, PropertyTypeName.PtypInteger32);
            n.RecipientsTable.SetInt32Property(0, (PropertyID)0x0C06, 7);
            n.RecipientsTable.SetInt32Property(0, PropertyID.PidTagRecipientType, 2);
        });
        Assert.Empty(Codes(report));
        Assert.Equal(["Tue, 05 Mar 2024 09:42:00 +0000", "Tue, 05 Mar 2024 09:38:00 +0000", "Name of the report", "Anna Original", "Author Original"],
            new[] { "X-Receipt-Date", "X-Original-Delivery-Date", "X-Report-Name", "X-Original-Sender", "X-Original-From" }.Select(f => Details(mail)[0][f]));
        Assert.Equal(["7", "cc"], new[] { "X-Outlook-NDR-Status-Code", "X-Recipient-Type" }.Select(f => Details(mail)[1][f]));
    }

    [Fact]
    public void ReportWithOnlyRichText_RaisesNoFalseAlarm()
    {
        byte[] rtf = DamagedPstExportTests.UncompressedRtf("{\\rtf1\\ansi Rich words\\par}");
        var (text, _, report) = Native("REPORT.IPM.Note.NDR", [Gone], body: null, change: n => { n.PC.SetBytesProperty((PropertyID)0x1009, rtf); n.PC.SetStringProperty((PropertyID)0x1001, "REPORT TEXT"); });
        Assert.Contains("Rich words", text);
        Assert.Contains("X-Report-Text: REPORT TEXT", text);
        Assert.DoesNotContain("content-changed", Codes(report));
    }

    // Its text was changed in Outlook. The fields for programs still belong to it.
    [Fact]
    public void ReceiptWithAnotherText_KeepsItsOtherFields() => InFolder(dir =>
    {
        string pst = Convert(dir, Read(Receipt));
        Open(pst, FileAccess.ReadWrite, n => n.PC.SetStringProperty(PropertyID.PidTagBody, "Another text"));
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        string text = File.ReadAllText(Assert.Single(report.MboxFiles)).ReplaceLineEndings("\n");
        Assert.Contains("Another text", text);
        Assert.Contains("Reporting-UA: mail.example.org; Synthetic\n", text);
        Assert.Empty(Codes(report));
    });

    // But not when Outlook says something else about it.
    [Theory, InlineData(true), InlineData(false)]
    public void ReceiptThatSaysSomethingElseNow_DoesNotGetItsOldFields(bool otherText) => InFolder(dir =>
    {
        string pst = Convert(dir, Read(Receipt));
        Open(pst, FileAccess.ReadWrite, n => { if (otherText) n.PC.SetStringProperty(PropertyID.PidTagBody, "Another text"); n.PC.SetStringProperty((PropertyID)0x0080, "deleted"); });
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        string text = File.ReadAllText(Assert.Single(report.MboxFiles)).ReplaceLineEndings("\n");
        Assert.Contains("MDN-sent-manually; deleted\n", text);
        Assert.DoesNotContain("Reporting-UA", text);
        Assert.NotEmpty(Codes(report));
    });

    [Fact]
    public void ReceiptOfADelegate_DoesNotMixTwoPeople()
    {
        var (text, _, _) = Native("REPORT.IPM.Note.IPNRN", [], change: n => { n.SenderName = "Delegate"; n.SenderAddressType = "EX"; n.SenderEmailAddress = "/o=Ex/cn=delegate"; });
        Assert.Contains("Final-Recipient: rfc822; postmaster@example.org\n", text);
        Assert.DoesNotContain("X-Display-Name: Delegate", text);
        (text, _, _) = Native("REPORT.IPM.Note.IPNRN", [], change: n => { n.SenderAddressType = n.SentRepresentingAddressType = "EX"; n.SenderEmailAddress = n.SentRepresentingEmailAddress = "/o=Ex/cn=delegate"; });
        Assert.DoesNotContain("Final-Recipient", text);
    }

    [Fact]
    public void OddReceipts_RaiseNoFalseAlarm()
    {
        RoundTrip(Read(Receipt).Replace(" report-type=disposition-notification;", ""), _ => { }, Receipt);
        string encoded = Receipt.Replace("<asked@example.com>", "=?utf-8?Q?<asked@example.com>?=");
        RoundTrip(Read(encoded), _ => { }, encoded);
    }

    [Fact]
    public void ReceiptFromSeveralPeople_IsAnOrdinaryMail() => InFolder(dir =>
    {
        string pst = Convert(dir, Read(Receipt), "From: Team: a@example.org, b@example.org;");
        Open(pst, FileAccess.Read, note => Assert.Equal("IPM.Note", Value(note, 0x001A)));
    });

    [Fact]
    public void ReturnedHeadersInAnotherEncoding_HaveANameThatOpens() =>
        RoundTrip(Bounce(Headers.Replace("rfc822-headers\n", "rfc822-headers\nContent-Transfer-Encoding: quoted-printable\n")), note => Assert.EndsWith(".txt", Files(note)[1]));

    [Fact]
    public void ReportOfNoKind_NamesNoClass() => Assert.DoesNotContain("X-Original-Message-Class", Native("REPORT.DR", [Gone]).Text);

    // Something is missing, so the report must say so.
    [Fact]
    public void ReportThatLacksSomething_IsReported()
    {
        void Partial((string, MimeKit.MimeMessage, ExportReport Report) found) => Assert.Contains(found.Report.Issues, i => i.Code == "special-item-partial");
        Partial(Native("REPORT.IPM.Note.NDR", [Gone], headers: ""));                        // who got the report
        Partial(Native("REPORT.IPM.Note.NDR", []));                                         // whom it failed for
        Partial(Native("REPORT.IPM.Note.Other", [Gone]));
        Partial(Native("REPORT.IPM.Note.NDR", [Gone with { Address = "/o=Example/cn=gone" }]));
    }

    // ---- helpers ----

    internal static string? Value(MessageObject note, int id) => note.PC.GetStringProperty((PropertyID)id);
    // An attached mail has them as its original.
    private static string BytesOf(AttachmentObject file)
    {
        using var bytes = new MemoryStream();
        using Stream source = file.PC.GetInt32Property(PropertyID.PidTagAttachMethod) == 5 ? KeptMail.Open(file.OpenMessage())! : new MemoryStream(file.PC.GetBytesProperty(PropertyID.PidTagAttachData));
        source.CopyTo(bytes);
        return System.Text.Encoding.ASCII.GetString(bytes.ToArray());
    }

    internal static string[] Files(MessageObject note) => Enumerable.Range(0, note.AttachmentCount).Select(i => note.GetAttachmentObject(i).PC.GetStringProperty(PropertyID.PidTagAttachLongFilename)).ToArray();

    internal static void RoundTrip(string mail, Action<MessageObject> stored, params string[] back) => RoundTripFrom("From: Bo Example <bo@example.org>", null, mail, stored, back);

    /// <param name="from">The From field, or all fields with a subject.</param>
    /// <param name="warning">The only one that the import may give.</param>
    internal static void RoundTripFrom(string from, string? warning, string mail, Action<MessageObject> stored, params string[] back) => InFolder(dir =>
    {
        string pst = Convert(dir, mail, from, warning);
        Open(pst, FileAccess.Read, note => stored(note));
        var report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
        Assert.Empty(report.Warnings.Select(w => w.ToString()));
        string text = File.ReadAllText(Assert.Single(report.MboxFiles)).ReplaceLineEndings("\n").Replace("\n\t", " ");
        Assert.All(back, part => Assert.Contains(part.EndsWith("--") ? part : part.Trim('\n'), text));
        if (!mail.Contains("In-Reply-To")) Assert.DoesNotContain("In-Reply-To", text);
        Assert.DoesNotContain("details.txt", text);
    });

    internal static string Convert(string dir, string mail, string from = "From: Bo Example <bo@example.org>", string? warning = null)
    {
        string source = Path.Combine(dir, "source");
        File.WriteAllText(source, "From - Mon Jan 01 00:00:00 2024\nX-Mozilla-Status: 0001\n" + from + (from.Contains("\nSubject:") ? "" : "\nTo: Anna Example <anna@example.com>\nSubject: x") + "\nDate: Tue, 05 Mar 2024 10:41:00 +0100\nMIME-Version: 1.0\n" + mail);
        ParseResult parsed = Assert.Single(new MboxParser().Parse(source));
        if (warning is not null) Assert.Contains(warning, Assert.Single(parsed.Warnings!)); else if (!from.Contains(';')) Assert.Empty(parsed.Warnings ?? []);   // several authors are reported
        if (warning is null && !from.Contains(';')) Assert.Empty(Assert.Single(new MboxParser(measureOnly: true).Parse(source)).Warnings ?? []);
        var log = new ConversionReport();
        string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, [new PlannedMessage { TargetFolderPath = ["Inbox"], Message = parsed.Message! }], dir, log));
        if (!from.Contains(';')) Assert.Empty(log.Warnings);
        return pst;
    }

    internal static void Open(string pst, FileAccess access, Action<Note> use)
    {
        var file = new PSTFile(pst, access);
        try
        {
            if (access != FileAccess.Read) file.BeginSavingChanges();
            Note note = Note.GetNote(file, file.TopOfPersonalFolders.FindChildFolder("Inbox").GetMessage(0).NodeID);
            use(note);
            if (access != FileAccess.Read) { note.SaveChanges(); file.EndSavingChanges(); }
        }
        finally { file.CloseFile(); }
    }

    internal static void InFolder(Action<string> use)
    {
        var dir = Directory.CreateTempSubdirectory();
        try { use(dir.FullName); }
        finally { dir.Delete(true); }
    }
}
