// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reporting;
using MimeKit;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing.Mime;

public class MailInventoryTests
{
    private const string Head = "From: Anna <anna@example.com>\nTo: Bo <bo@example.org>, cara@example.org\nSubject: Secret\n";
    private const string Mixed = Head + "Content-Type: multipart/mixed; boundary=\"m\"\n\n--m\nContent-Type: text/plain\n\nHello\n";
    private const string TwoFiles = Mixed +
        "--m\nContent-Type: application/octet-stream; name=\"a.bin\"\nContent-Transfer-Encoding: base64\n\nQUJD\n" +
        "--m\nContent-Type: application/octet-stream; name=\"b.bin\"\nContent-Transfer-Encoding: base64\n\nREVG\n--m--\n";
    private const string Inner = "Subject: Inner\nFrom: dan@example.org\n\nInner text\n";

    private static (MimeMessage Mime, MailMessage Mapped) Map(string mail)
    {
        var mime = MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(mail)));
        return (mime, new MimeMessageMapper().Map(mime, new SourceReference(), new List<string>()));
    }

    private static string[] Codes(string mail, Action<MailMessage>? damage = null)
    {
        var (mime, mapped) = Map(mail);
        damage?.Invoke(mapped);
        var warnings = new ForwardWarnings();
        MailInventory.Compare(mime, mapped, warnings);
        Assert.All(warnings.Classified(), w =>
        {
            Assert.Equal(IssueOrigin.Converter, w.Origin);
            foreach (string secret in new[] { "Secret", "a.bin", "example", "Hello" }) Assert.DoesNotContain(secret, w.Message);
        });
        return warnings.Classified().Select(w => w.Code).ToArray();
    }

    [Theory]
    [InlineData(TwoFiles)]
    [InlineData(Mixed + "--m\nContent-Type: text/plain\n\nFooter\n--m--\n")]
    [InlineData(Mixed + "--m\nContent-Type: text/html\n\n<p>Hi</p>\n--m--\n")]
    [InlineData(Mixed + "--m\nContent-Type: text/calendar\n\nBEGIN:VCALENDAR\nEND:VCALENDAR\n--m--\n")]
    [InlineData(Mixed + "--m\nContent-Type: message/rfc822\nContent-Disposition: attachment\n\n" + Inner + "--m--\n")]
    [InlineData(Head + "Content-Type: multipart/alternative; boundary=\"m\"\n\n--m\nContent-Type: text/plain\n\nHello\n--m\nContent-Type: text/richtext\n\n<b>Hello</b>\n--m\nContent-Type: text/html\n\n<p>Hello</p>\n--m--\n")]
    [InlineData(Head + "Content-Type: multipart/mixed; boundary=\"wanted\"\n\n--other\n\nHello\n--other--\n")]
    [InlineData("From: Doe, Jane <jane@example.org>\nTo: =?utf-8?q?=C3=85se?= <aase@example.org>, Team: x@example.org, y@example.org;\nCc: root (Cron)\n\nHello\n")]
    [InlineData("To: undisclosed-recipients:;\n\n")]
    [InlineData("\n")]
    public void CorrectConversion_RaisesNothing(string mail) => Assert.Empty(Codes(mail));

    [Theory]
    [InlineData("message/rfc822", Inner)]
    [InlineData("message/delivery-status", "Reporting-MTA: dns; mx\n\nAction: failed\n")]
    public void PartThatTheMapperLeavesOut_IsReported(string type, string content) =>
        Assert.Equal(new[] { "part-omitted" }, Codes(Mixed + $"--m\nContent-Type: {type}\n\n{content}--m--\n"));

    [Fact]
    public void OneCharacterRemovedFromBody_IsDetected() =>
        Assert.Equal(new[] { "content-changed" }, Codes(TwoFiles, m => m.TextBody = m.TextBody!.Replace("Hello", "Helo")));

    [Fact]
    public void AddedText_IsDetected() => Assert.Equal(new[] { "part-added" }, Codes(TwoFiles, m => m.TextBody += "More"));

    [Fact]
    public void MissingBody_IsDetected() => Assert.Equal(new[] { "part-omitted" }, Codes(TwoFiles, m => m.TextBody = null));

    [Fact]
    public void RecipientReplacedByAnother_IsDetected() =>
        Assert.Equal(new[] { "address-changed" }, Codes(TwoFiles, m => m.To[1].Email = "eve@example.org"));

    [Fact]
    public void RecipientMovedToAnotherRole_IsDetected() =>
        Assert.Equal(new[] { "address-changed" }, Codes(TwoFiles, m => { m.Bcc.Add(m.To[1]); m.To.RemoveAt(1); }));

    // What MimeKit 5.1 does with an address without a domain: it is gone before the mapper sees it.
    [Theory]
    [InlineData("root")]
    [InlineData("anna@example.com, root")]
    public void AddressThatTheParserDrops_IsDetected(string from)
    {
        var kept = new InternetAddressList { MailboxAddress.Parse("anna@example.com") };
        Assert.False(MailInventory.HoldsEverything(from, kept));
        Assert.True(MailInventory.HoldsEverything("anna@example.com", kept));
    }

    [Fact]
    public void ExtraAttachment_IsDetected() =>
        Assert.Equal(new[] { "part-added" }, Codes(TwoFiles, m => m.Attachments.Add(new MailAttachment { FileName = "c", Content = AttachmentContent.FromBytes([1]) })));

    [Fact]
    public void MissingAttachment_IsDetected() => Assert.Equal(new[] { "part-omitted" }, Codes(TwoFiles, m => m.Attachments.RemoveAt(0)));

    [Fact]
    public void ChangedByteInAttachment_IsDetected() =>
        Assert.Equal(new[] { "content-changed" }, Codes(TwoFiles, m => m.Attachments[0].Content = AttachmentContent.FromBytes("ABX"u8.ToArray())));

    [Fact]
    public void SwappedAttachments_AreDetected() => Assert.NotEmpty(Codes(TwoFiles, m => m.Attachments.Reverse()));

    [Fact]
    public void RenamedAttachment_IsDetected() => Assert.Equal(new[] { "content-changed" }, Codes(TwoFiles, m => m.Attachments[0].FileName = "c.bin"));

    [Fact]
    public void LostSender_IsDetected()
    {
        string mail = "Sender: Office <office@example.com>\n" + TwoFiles;
        Assert.Empty(Codes(mail));
        Assert.Equal(new[] { "address-changed" }, Codes(mail, m => m.Sender = null));
        Assert.Equal(new[] { "address-changed" }, Codes("Sender: broken <<>>\n" + TwoFiles));
    }

    [Theory]
    [InlineData("Date: soon", 1)]
    [InlineData("Date:", 0)]
    [InlineData("Date: Tue, 5 Mar 2024 10:41:00 +0100", 0)]
    public void UnreadableDate_IsDamage(string field, int expected)
    {
        var (mime, mapped) = Map(field + "\n" + TwoFiles);
        var warnings = new ForwardWarnings();
        MailInventory.Compare(mime, mapped, warnings);
        Assert.Equal(Enumerable.Repeat(("date-unreadable", IssueOrigin.Source), expected), warnings.Classified().Select(w => (w.Code, w.Origin)));
    }

    [Fact]
    public void PlainTextMissingFromTheHtml_IsDetected()
    {
        const string mail = Mixed + "--m\nContent-Type: text/html\n\n<p>Hi</p>\n--m--\n";
        Assert.Empty(Codes(mail));
        Assert.Equal(new[] { "part-omitted" }, Codes(mail, m => m.HtmlBody = "<p>Hi</p>"));
    }

    [Theory]
    [InlineData("Content-Type: text/plain; charset=x-nobody-knows\n\nbl\u00e5", 1)]
    [InlineData("Content-Type: text/plain; charset=x-nobody-knows\n\nascii", 0)]
    [InlineData("Subject: =?x-nobody-knows?Q?bl=E5?=\n\nascii", 1)]
    [InlineData("Subject: =?windows-1252?Q?bl=E5?=\nContent-Type: text/plain; charset=cp1252\n\nascii", 0)]
    public void UnknownCharset_IsReported(string mail, int expected) =>
        Assert.Equal(Enumerable.Repeat("charset-unsupported", expected), Codes(mail));

    [Fact]
    public void ChangedSubject_IsDetected() => Assert.Equal(new[] { "content-changed" }, Codes(TwoFiles, m => m.Subject = "Secre"));
}
