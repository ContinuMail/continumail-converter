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
        Assert.Empty(Codes("Sender: <>\n" + TwoFiles));   // names nobody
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

    // A PST has one time of delivery. The other one is still in the stored internet headers.
    [Theory]
    [InlineData("Delivery-Date: Fri, 1 Mar 2024 10:00:00 +0000\n", 1)]
    [InlineData("Delivery-Date: Mon, 1 Jan 2024 10:00:40 +0000\n", 0)]
    [InlineData("", 0)]
    public void SecondDeliveryTime_IsALimitation(string field, int expected)
    {
        var (mime, mapped) = Map(field + "Received: from a.example.com; Mon, 1 Jan 2024 10:00:00 +0000\n" + TwoFiles);
        var warnings = new ForwardWarnings();
        MailInventory.Compare(mime, mapped, warnings);
        Assert.Equal(Enumerable.Repeat(("delivery-date-differs", IssueOrigin.Destination), expected), warnings.Classified().Select(w => (w.Code, w.Origin)));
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

    // The bytes are written as Latin-1, so "\u00e5" is one byte, E5.
    [Theory]
    [InlineData("Content-Type: text/plain; charset=us-ascii\n\nbl\u00e5", 1)]
    [InlineData("Content-Type: text/plain; charset=utf-8\n\nbl\u00e5 x", 1)]
    [InlineData("Content-Type: text/html; charset=utf-8\n\n<p>bl\u00e5</p>", 1)]
    [InlineData("Content-Type: text/plain; charset=shift_jis\n\nbl\u00e5", 1)]
    [InlineData("Content-Type: text/plain; charset=iso-8859-1\n\n5 \u0080", 1)]
    [InlineData("Content-Type: text/plain\n\nbl\u00e5", 1)]
    [InlineData("Content-Type: text/plain\n\nbl\u00c3\u00a5", 0)]
    [InlineData("Content-Type: text/plain; charset=utf-8\n\nbl\u00c3\u00a5 what?", 0)]
    [InlineData("Content-Type: text/plain; charset=utf-8\n\nkept \u00ef\u00bf\u00bd", 0)]
    [InlineData("Content-Type: text/plain; charset=iso-8859-1\n\nbl\u00e5 what?", 0)]
    [InlineData("Content-Type: text/plain; charset=windows-1252\n\n5 \u0080", 0)]
    [InlineData("Content-Type: text/html\n\n<html><head><meta charset=\"windows-1252\"></head><body>5 \u0080</body></html>", 0)]
    [InlineData("Content-Type: text/html\n\n<html><head><meta charset=\"utf-8\"></head><body>bl\u00e5</body></html>", 1)]
    [InlineData("Subject: =?utf-8?Q?bl=E5?=\n\nascii", 1)]
    [InlineData("Subject: =?us-ascii?Q?bl=E5?=\n\nascii", 1)]
    [InlineData("Subject: bl\u00e5\n\nascii", 1)]
    [InlineData("Subject: bl\u00c3\u00a5\n\nascii", 0)]
    [InlineData("Subject: =?utf-8?Q?bl=C3?=\n =?utf-8?Q?=A5?=\n\nascii", 0)]
    [InlineData("Subject: =?utf-8?B?Ymw=?= =?utf-8?B?w6U=?= what?\n\nascii", 0)]
    [InlineData("From: =?utf-8?Q?bl=E5?= <a@example.com>\n\nascii", 1)]
    [InlineData("Content-Type: application/pdf; name=\"=?utf-8?Q?bl=E5?=\"\n\nx", 1)]
    [InlineData("Content-Type: application/pdf; name=\"=?x-nobody?Q?bl=E5?=\"\n\nx", 1)]
    [InlineData("Content-Disposition: attachment; filename*=utf-8''bl%E5\n\nx", 1)]
    [InlineData("Content-Disposition: attachment; filename*=x-nobody''bl%E5\n\nx", 1)]
    [InlineData("Content-Disposition: attachment; filename*=utf-8''bl%C3%A5.txt\n\nx", 0)]
    [InlineData("Content-Disposition: attachment; filename*0*=utf-8''bl%C3; filename*1*=%A5.txt\n\nx", 0)]
    [InlineData("Content-Disposition: attachment; filename=\"bl\u00e5.txt\"\n\nx", 1)]
    [InlineData("Content-Disposition: attachment; filename * = utf-8''bl%E5.txt\n\nx", 1)]
    // The byte order mark says that the bytes are the other way round.
    [InlineData("Content-Type: text/plain; charset=utf-16\n\n\u00fe\u00ff\0H\0\u00e5", 1)]
    [InlineData("Subject: =?utf-16?B?/v8ASADl?=\n\nascii", 1)]
    [InlineData("Content-Type: text/plain; charset=utf-16le\n\nH\0\u00e5\0", 0)]
    // Bytes that the character set does not define.
    [InlineData("Content-Type: text/plain; charset=iso-8859-7\n\n10 \u00a4", 1)]
    [InlineData("Content-Type: text/plain; charset=windows-1253\n\n10 \u00aa", 1)]
    [InlineData("Content-Type: text/plain; charset=windows-1255\n\n10 \u00d9", 1)]
    [InlineData("Content-Type: text/plain; charset=windows-1257\n\n10 \u00a1", 1)]
    [InlineData("Content-Type: text/plain; charset=windows-874\n\n10 \u00db", 1)]
    [InlineData("Content-Type: text/plain; charset=iso-8859-3\n\n10 \u00a5", 1)]
    [InlineData("Content-Type: text/plain; charset=iso-8859-6\n\n10 \u00a1", 1)]
    [InlineData("Content-Type: text/plain; charset=iso-8859-8\n\n10 \u00a1", 1)]
    [InlineData("Content-Type: text/plain; charset=shift_jis\n\n10 \u00fd", 1)]
    [InlineData("Content-Type: text/plain; charset=iso-8859-7\n\n\u00e1\u00e2", 0)]
    [InlineData("Content-Type: text/plain; charset=utf-8\n\nicon \u00ee\u0080\u0080", 0)]
    // Encoded words that are written in odd ways.
    [InlineData("Subject: =?us-ascii?Q?Hvad_koster_=E5l??=\n\nascii", 1)]
    [InlineData("Subject: =?utf-8?Q?bl=E5\n a?=\n\nascii", 1)]
    [InlineData("Subject: =?utf-8?B?w6?=\n\nascii", 1)]
    [InlineData("Subject: =?utf-8?Q?=C3?= =?utf-8?B?pQ==?=\n\nascii", 1)]
    [InlineData("Subject: =?utf-8?Q?what??= =?utf-8?Q?_bl=C3=A5?=\n\nascii", 0)]
    [InlineData("Subject: =?windows-1252?Q?5_=80?= =?koi8-r?B?8NLJ18XU?=\n\nascii", 0)]
    [InlineData("Subject: =?iso-2022-jp?B?GyRCJDMkcxsoQg==?=\n\nascii", 0)]
    [InlineData("Subject: =?iso-8859-7?Q?=A4?=\n\nascii", 1)]
    [InlineData("Content-Disposition: attachment; filename*=windows-1252''5%80.txt\n\nx", 0)]
    [InlineData("Content-Type: text/plain; charset=utf-16\nContent-Transfer-Encoding: base64\n\n", 0)]
    [InlineData("Content-Type: text/plain; charset=macintosh\n\n\u00f0", 0)]
    [InlineData("Subject: kept =?utf-8?Q?=EF=BF=BD?=\n\nascii", 0)]
    // The text that could not be divided into parts names no character set.
    [InlineData("Content-Type: multipart/mixed; boundary=x\n\nbl\u00e5", 1)]
    [InlineData("Content-Type: multipart/mixed; boundary=x\n\nbl\u00c3\u00a5", 0)]
    public void TextThatDoesNotFitItsCharset_IsReported(string mail, int expected)
    {
        using var mime = MimeMessage.Load(new MemoryStream(Encoding.Latin1.GetBytes(mail)));
        var warnings = new ForwardWarnings();
        MailMessage mapped = new MimeMessageMapper().Map(mime, new SourceReference(), new List<string>());
        MailInventory.Compare(mime, mapped, warnings);
        if (expected == 0 && !mail.Contains("=EF=BF=BD")) Assert.DoesNotContain('\uFFFD', mapped.Subject + mapped.HtmlBody + string.Concat(mapped.Attachments.Select(a => a.FileName)));
        Assert.Equal(Enumerable.Repeat("charset-unsupported", expected), warnings.Classified().Select(w => w.Code).Where(c => c != "source-data-damaged"));
    }

    [Theory]
    [InlineData("=?a?q? ")]
    [InlineData("=?a?q? \r")]
    [InlineData("=?utf-8?Q?x")]
    public void BrokenEncodedWords_AreCheckedQuickly(string piece)
    {
        byte[] field = Encoding.Latin1.GetBytes(string.Concat(Enumerable.Repeat(piece, 60_000 / piece.Length)));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        CharsetCheck.HeaderFits(field, "");
        CharsetCheck.HeaderFits([.. field, (byte)'?', (byte)'='], "");
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"{clock.Elapsed}");
    }

    [Theory]
    [InlineData("Hi", "")]
    [InlineData("", "Hi")]
    public void EmptyVersionWithTheSameName_RaisesNothing(string first, string second) => Assert.Empty(Codes(
        "Content-Type: multipart/alternative; boundary=m\n\n--m\nContent-Type: text/plain; name=n.txt\n\n" + first +
        "\n--m\nContent-Type: text/plain; name=n.txt\n\n" + second + "\n--m--\n"));

    [Fact]
    public void ChangedSubject_IsDetected() => Assert.Equal(new[] { "content-changed" }, Codes(TwoFiles, m => m.Subject = "Secre"));
}
