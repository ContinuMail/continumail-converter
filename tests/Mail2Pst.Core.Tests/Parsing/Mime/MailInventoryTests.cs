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
            Assert.Equal(w.Code == Guessed ? IssueOrigin.Source : IssueOrigin.Converter, w.Origin);
            foreach (string secret in new[] { "Secret", "a.bin", "example", "Hello" }) Assert.DoesNotContain(secret, w.Message);
        });
        return warnings.Classified().Select(w => w.Code).ToArray();
    }

    private const string Text = "--m\nContent-Type: text/plain\n\nHello\n--m\n";

    /// <summary>Protected mail that is whole keeps every byte. One that is damaged, and an invitation, become ordinary mail.</summary>
    [Theory]
    [InlineData("multipart/signed; protocol=\"application/pgp-signature\"; micalg=pgp-sha256", Text + "Content-Type: application/pgp-signature\n\nx\n--m--\n", "")]
    [InlineData("multipart/encrypted; protocol=\"application/pgp-encrypted\"", "--m\nContent-Type: application/pgp-encrypted\n\nVersion: 1\n--m\nContent-Type: application/octet-stream\n\nx\n--m--\n", "")]
    [InlineData("multipart/mixed", "--m\nContent-Type: multipart/signed; boundary=s\n\n--s\nContent-Type: text/plain\n\nHello\n--s\nContent-Type: application/pkcs7-signature\n\nx\n--s--\n--m--\n", "")]
    [InlineData("application/pkcs7-mime; smime-type=enveloped-data; name=smime.p7m", "x\n", "protected-mail-changed")]
    [InlineData("application/x-pkcs7-mime; name=smime.p7m", "x\n", "protected-mail-changed")]
    [InlineData("multipart/alternative", Text + "Content-Type: text/calendar; method=REQUEST\n\nBEGIN:VCALENDAR\nMETHOD:REQUEST\nBEGIN:VEVENT\nUID:a\nDTSTART:20260310T100000Z\nEND:VEVENT\nEND:VCALENDAR\n--m--\n", "meeting-mail-changed")]
    [InlineData("text/calendar; method=reply", "BEGIN:VCALENDAR\nMETHOD:REPLY\nBEGIN:VEVENT\nUID:a\nDTSTART:20260310T100000Z\nEND:VEVENT\nEND:VCALENDAR\n", "meeting-mail-changed")]
    [InlineData("multipart/mixed", Text + "Content-Type: application/pkcs7-mime; name=key.p7m\n\nx\n--m--\n", "")]                   // only a file
    [InlineData("multipart/mixed", Text + "Content-Type: text/calendar; name=plan.ics\n\nBEGIN:VCALENDAR\nEND:VCALENDAR\n--m--\n", "")]
    [InlineData("multipart/mixed", Text + "Content-Type: message/rfc822; name=a.eml\n\n" + Inner + "\n--m--\n", "")]                 // kept whole, as an .eml file
    public void MailThatIsMoreThanTextAndFiles_IsReported(string type, string body, string code)
    {
        var (mime, mapped) = Map(Head + "MIME-Version: 1.0\nContent-Type: " + type + (type.StartsWith("multipart") ? "; boundary=m" : "") + "\n\n" + body);
        var warnings = new ForwardWarnings();
        MailInventory.Compare(mime, mapped, warnings);
        Assert.Equal(code, string.Join(" ", warnings.Classified().Select(w => w.Code)));
        // The calendar file has all of a meeting. Without it, or with another one, something is missing.
        Assert.All(warnings.Classified(), w => Assert.Equal(code == "meeting-mail-changed" ? IssueOrigin.Destination : IssueOrigin.Converter, w.Origin));
        if (code != "meeting-mail-changed") return;
        foreach (Action<MailMessage> damage in new Action<MailMessage>[] { m => m.Attachments.Clear(), m => m.Attachments[0].Content = AttachmentContent.FromBytes("BEGIN:VCALENDAR"u8.ToArray()), m => m.Attachments[0].IsInline = true, m => m.Attachments[0].FileName = "a.exe",
            m => { using Stream now = m.Attachments[0].Content.OpenRead(); m.Attachments[0].Content = AttachmentContent.FromBytes(new byte[now.Length]); } })
        {
            (mime, mapped) = Map(Head + "MIME-Version: 1.0\nContent-Type: " + type + (type.StartsWith("multipart") ? "; boundary=m" : "") + "\n\n" + body);
            damage(mapped);
            var found = new ForwardWarnings();
            MailInventory.Compare(mime, mapped, found);
            Assert.Equal(IssueOrigin.Converter, Assert.Single(found.Classified(), w => w.Code == code).Origin);
        }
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
    public void PartWithoutADisposition_IsAFile_AndMissedWhenItIsGone(string type, string content)
    {
        string mail = Mixed + $"--m\nContent-Type: {type}\n\n{content}--m--\n";
        Assert.Empty(Codes(mail));
        Assert.Equal(new[] { "part-omitted" }, Codes(mail, m => m.Attachments.RemoveAt(m.Attachments.Count - 1)));
    }

    // Outlook's window for receipts shows no files, so the details are in properties and in the note.
    [Fact]
    public void DetailsOfAReceipt_AreMissedWhenTheNoteIsGone()
    {
        const string receipt = Head + "Content-Type: multipart/report; report-type=disposition-notification; boundary=\"m\"\n\n--m\nContent-Type: text/plain\n\nRead\n--m\nContent-Type: message/disposition-notification\n\nDisposition: manual-action/MDN-sent-manually; displayed\n--m--\n";
        Assert.Empty(Codes(receipt));
        Assert.Contains("part-omitted", Codes(receipt, m => m.Layout = null));
    }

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

    // A field may be 16 MB. The time must grow with its length, not with its square.
    [Theory]
    [InlineData("\\\"")]
    [InlineData("\\(")]
    [InlineData("(")]
    [InlineData("=?")]
    [InlineData("< ")]
    public void UnclosedQuote_TakesNoTime(string piece)
    {
        string field = "x <> " + (piece[^1] == '(' ? "(" : "\"") + string.Concat(Enumerable.Repeat(piece, 20_000));
        var time = System.Diagnostics.Stopwatch.StartNew();
        MailInventory.HoldsEverything(field, []);
        AddressField.WithoutEmpty(field);
        Assert.True(time.ElapsedMilliseconds < 1000, $"{time.ElapsedMilliseconds} ms");
    }

    [Theory]
    [InlineData("Ann <>, \"a <> b\" <b@example.com>", "Ann <!>, \"a <> b\" <b@example.com>")]
    [InlineData("Ann (<> \\) <>) <\t>", "Ann (<> \\) <>) <!>")]
    [InlineData("\"open <>", "\"open <!>")]
    [InlineData("a <<>>", "a <<>>")]
    public void EmptyAddress_IsFoundOutsideQuotesAndComments(string field, string expected) =>
        Assert.Equal(expected, AddressField.WithoutEmpty(field).Replace("continumail-no-address@example.com", "!"));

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
        Assert.Equal(Enumerable.Repeat(("delivery-date-differs", IssueOrigin.Notice), expected), warnings.Classified().Select(w => (w.Code, w.Origin)));
    }

    [Fact]
    public void PlainTextMissingFromTheHtml_IsDetected()
    {
        const string mail = Mixed + "--m\nContent-Type: text/html\n\n<p>Hi</p>\n--m--\n";
        Assert.Empty(Codes(mail));
        Assert.Equal(new[] { "part-omitted" }, Codes(mail, m => m.HtmlBody = "<p>Hi</p>"));
    }

    private const string Guessed = "charset-guessed", Lost = "charset-unsupported";

    [Theory]
    [InlineData("Content-Type: text/plain; charset=x-nobody-knows\n\nbl\u00e5", Guessed)]
    [InlineData("Content-Type: text/plain; charset=x-nobody-knows\n\nascii", null)]
    [InlineData("Subject: =?x-nobody-knows?Q?bl=E5?=\n\nascii", Guessed)]
    [InlineData("Subject: =?windows-1252?Q?bl=E5?=\nContent-Type: text/plain; charset=cp1252\n\nascii", null)]
    public void UnknownCharset_IsReported(string mail, string? expected) =>
        Assert.Equal(expected is null ? [] : [expected], Codes(mail));

    // The bytes are written as Latin-1, so "\u00e5" is one byte, E5.
    [Theory]
    [InlineData("Content-Type: text/plain; charset=us-ascii\n\nbl\u00e5", Guessed)]
    [InlineData("Content-Type: text/plain; charset=utf-8\n\nbl\u00e5 x", Guessed)]
    [InlineData("Content-Type: text/html; charset=utf-8\n\n<p>bl\u00e5</p>", Guessed)]
    [InlineData("Content-Type: text/plain; charset=shift_jis\n\nbl\u00e5", Guessed)]
    [InlineData("Content-Type: text/plain; charset=iso-8859-1\n\n5 \u0080", null)]
    [InlineData("Content-Type: text/plain\n\nbl\u00e5", Guessed)]
    [InlineData("Content-Type: text/plain\n\nbl\u00c3\u00a5", null)]
    [InlineData("Content-Type: text/plain; charset=utf-8\n\nbl\u00c3\u00a5 what?", null)]
    [InlineData("Content-Type: text/plain; charset=utf-8\n\nkept \u00ef\u00bf\u00bd", null)]
    [InlineData("Content-Type: text/plain; charset=iso-8859-1\n\nbl\u00e5 what?", null)]
    [InlineData("Content-Type: text/plain; charset=windows-1252\n\n5 \u0080", null)]
    [InlineData("Content-Type: text/html\n\n<html><head><meta charset=\"windows-1252\"></head><body>5 \u0080</body></html>", null)]
    [InlineData("Content-Type: text/html\n\n<html><head><meta charset=\"utf-8\"></head><body>bl\u00e5</body></html>", Guessed)]
    [InlineData("Subject: =?utf-8?Q?bl=E5?=\n\nascii", Guessed)]
    [InlineData("Subject: =?us-ascii?Q?bl=E5?=\n\nascii", Guessed)]
    [InlineData("Subject: bl\u00e5\n\nascii", Guessed)]
    [InlineData("Subject: bl\u00c3\u00a5\n\nascii", null)]
    [InlineData("Subject: =?utf-8?Q?bl=C3?=\n =?utf-8?Q?=A5?=\n\nascii", null)]
    [InlineData("Subject: =?utf-8?B?Ymw=?= =?utf-8?B?w6U=?= what?\n\nascii", null)]
    [InlineData("From: =?utf-8?Q?bl=E5?= <a@example.com>\n\nascii", Guessed)]
    [InlineData("Content-Type: application/pdf; name=\"=?utf-8?Q?bl=E5?=\"\n\nx", Guessed)]
    [InlineData("Content-Type: application/pdf; name=\"=?x-nobody?Q?bl=E5?=\"\n\nx", Guessed)]
    [InlineData("Content-Disposition: attachment; filename*=utf-8''bl%E5\n\nx", Lost)]
    [InlineData("Content-Disposition: attachment; filename*=x-nobody''bl%E5\n\nx", Lost)]
    [InlineData("Content-Disposition: attachment; filename*=utf-8''bl%C3%A5.txt\n\nx", null)]
    [InlineData("Content-Disposition: attachment; filename*0*=utf-8''bl%C3; filename*1*=%A5.txt\n\nx", null)]
    [InlineData("Content-Disposition: attachment; filename=\"bl\u00e5.txt\"\n\nx", Guessed)]
    [InlineData("Content-Disposition: attachment; filename * = utf-8''bl%E5.txt\n\nx", Lost)]
    // The byte order mark says that the bytes are the other way round.
    [InlineData("Content-Type: text/plain; charset=utf-16\n\n\u00fe\u00ff\0H\0\u00e5", null)]
    [InlineData("Subject: =?utf-16?B?/v8ASADl?=\n\nascii", null)]
    [InlineData("Content-Type: text/plain; charset=utf-16le\n\nH\0\u00e5\0", null)]
    // Bytes that the character set does not define.
    [InlineData("Content-Type: text/plain; charset=iso-8859-7\n\n10 \u00ae", Guessed)]
    [InlineData("Content-Type: text/plain; charset=windows-1253\n\n10 \u00aa", Guessed)]
    [InlineData("Content-Type: text/plain; charset=windows-1255\n\n10 \u00d9", Guessed)]
    [InlineData("Content-Type: text/plain; charset=windows-1257\n\n10 \u00a1", Guessed)]
    [InlineData("Content-Type: text/plain; charset=windows-874\n\n10 \u00db", Guessed)]
    [InlineData("Content-Type: text/plain; charset=iso-8859-3\n\n10 \u00a5", Guessed)]
    [InlineData("Content-Type: text/plain; charset=iso-8859-6\n\n10 \u00a1", Guessed)]
    [InlineData("Content-Type: text/plain; charset=iso-8859-8\n\n10 \u00a1", Guessed)]
    [InlineData("Content-Type: text/plain; charset=shift_jis\n\n10 \u00fd", Guessed)]
    [InlineData("Content-Type: text/plain; charset=iso-8859-7\n\n\u00e1\u00e2", null)]
    [InlineData("Content-Type: text/plain; charset=utf-8\n\nicon \u00ee\u0080\u0080", null)]
    // Encoded words that are written in odd ways.
    [InlineData("Subject: =?us-ascii?Q?Hvad_koster_=E5l??=\n\nascii", Guessed)]
    [InlineData("Subject: =?utf-8?Q?bl=E5\n a?=\n\nascii", Guessed)]
    [InlineData("Subject: =?utf-8?B?w6?=\n\nascii", Lost)]
    [InlineData("Subject: =?utf-8?Q?=C3?= =?utf-8?B?pQ==?=\n\nascii", null)]
    [InlineData("Subject: =?utf-8?Q?what??= =?utf-8?Q?_bl=C3=A5?=\n\nascii", null)]
    [InlineData("Subject: =?windows-1252?Q?5_=80?= =?koi8-r?B?8NLJ18XU?=\n\nascii", null)]
    [InlineData("Subject: =?iso-2022-jp?B?GyRCJDMkcxsoQg==?=\n\nascii", null)]
    [InlineData("Subject: =?iso-8859-7?Q?=AE?=\n\nascii", Guessed)]
    [InlineData("Content-Disposition: attachment; filename*=windows-1252''5%80.txt\n\nx", null)]
    [InlineData("Content-Type: text/plain; charset=utf-16\nContent-Transfer-Encoding: base64\n\n", null)]
    [InlineData("Content-Type: text/plain; charset=macintosh\n\n\u00f0", null)]
    [InlineData("Subject: kept =?utf-8?Q?=EF=BF=BD?=\n\nascii", null)]
    // The text that could not be divided into parts names no character set.
    [InlineData("Content-Type: multipart/mixed; boundary=x\n\nbl\u00e5", Guessed)]
    [InlineData("Content-Type: multipart/mixed; boundary=x\n\nbl\u00c3\u00a5", null)]
    public void TextThatDoesNotFitItsCharset_IsReported(string mail, string? expected)
    {
        using var mime = MimeMessage.Load(new MemoryStream(Encoding.Latin1.GetBytes(mail)));
        var warnings = new ForwardWarnings();
        MailMessage mapped = new MimeMessageMapper().Map(mime, new SourceReference(), new List<string>());
        MailInventory.Compare(mime, mapped, warnings);
        if (expected != Lost && !mail.Contains("=EF=BF=BD")) Assert.DoesNotContain('\uFFFD', mapped.Subject + mapped.HtmlBody + string.Concat(mapped.Attachments.Select(a => a.FileName)));
        Assert.Equal(expected is null ? [] : [expected], warnings.Classified().Select(w => w.Code).Where(c => c != "source-data-damaged"));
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

    private const string DelSp = Head + "Content-Type: text/plain; charset=utf-8; format=flowed; delsp=yes\n\n";

    /// <summary>The line above a signature is never joined with another one (RFC 3676 4.3).</summary>
    [Theory]
    [InlineData("Kind regards\n-- \nBob\nLtd\n", "Kind regards\n-- \nBob\nLtd\n")]
    [InlineData("Kind  \nregards \n-- \nBob \nBuilder\n", "Kind regards\n-- \nBobBuilder\n")]
    [InlineData("> a \n> -- \n> b\n -- \nc\n", "> a\n> -- \n> b\n-- \nc\n")]
    [InlineData("--  \nx\n", "-- x\n")]
    [InlineData("a\n-- ", "a\n-- ")]
    public void SignatureInFlowedText_KeepsItsLine(string source, string stored)
    {
        Assert.Equal(stored, Map(DelSp + source).Mapped.TextBody!.Replace("\r\n", "\n"));
        Assert.Empty(Codes(DelSp + source));
        Assert.Equal(stored.TrimEnd('\n'), MailInventory.Unflowed(source).TrimEnd('\n'));
    }

    /// <summary>The check has its own way to read flowed text, so it sees what the mapper does wrong.</summary>
    [Fact]
    public void JoinedSignature_IsReported() =>
        Assert.Equal(["content-changed"], Codes(DelSp + "Kind regards\n-- \nBob\n", m => m.TextBody = "Kind regards\r\n--Bob\r\n"));

    [Fact]
    public void BothWaysToReadFlowedText_AgreeOnAnything()
    {
        var random = new Random(3676);
        string[] pieces = ["\n", "\n", " \n", "-- \n", ">", "> ", " ", "a", "-- ", "--", "word", "\n\n", "-"];
        for (int i = 0; i < 20_000; i++)
        {
            string text = string.Concat(Enumerable.Range(0, random.Next(1, 12)).Select(_ => pieces[random.Next(pieces.Length)]));
            var part = new TextPart("plain") { Text = text };
            part.ContentType.Parameters["format"] = "flowed";
            part.ContentType.Parameters["delsp"] = "yes";
            string made = BodyMapper.Decode(part).Replace("\r\n", "\n");
            Assert.Equal(MailInventory.Unflowed(text).TrimEnd('\n'), made.TrimEnd('\n'));
        }
    }
}
