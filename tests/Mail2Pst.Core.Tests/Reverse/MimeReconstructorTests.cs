// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using Mail2Pst.Core.Parsing.Mime;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using MimeKit;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

public class MimeReconstructorTests
{
    // ---- builders --------------------------------------------------------------------------------

    private static PstMailMessage Msg(
        string? subject = "Subject",
        string? from = "sender@example.com",
        string? fromName = null,
        IReadOnlyList<PstRecipient>? recipients = null,
        DateTimeOffset? date = null,
        string? messageId = null,
        string? inReplyTo = null,
        string? references = null,
        string? plainBody = "Body text",
        byte[]? htmlBody = null,
        int? codepage = null,
        string? transportHeaders = null,
        IReadOnlyList<string>? categories = null,
        IReadOnlyList<PstAttachment>? attachments = null)
        => new PstMailMessage(
            Subject: subject, FromAddress: from,
            Recipients: recipients ?? Array.Empty<PstRecipient>(),
            Date: date, MessageId: messageId, InReplyTo: inReplyTo, References: references,
            PlainBody: plainBody, HtmlBody: htmlBody, InternetCodepage: codepage,
            TransportHeaders: transportHeaders,
            IsRead: false, IsReplied: false, IsForwarded: false,
            Categories: categories ?? Array.Empty<string>(),
            Attachments: attachments ?? Array.Empty<PstAttachment>())
        { FromName = fromName };   // init-only sender display name

    [Theory]
    [InlineData("X-Mozilla-Draft-Info", "internal/draft")]
    [InlineData("Disposition-Notification-To", "old@example.org")]
    [InlineData("Expires", "Sat, 11 Apr 2020 12:00:00 +0000")]
    [InlineData("Expiry-Date", "Sat, 11 Apr 2020 12:00:00 +0000")]
    public void RemovedMarkIsNotRevived(string field, string value)
    {
        var warnings = new List<string>();
        using var result = new MimeReconstructor(warnings.Add).Reconstruct(Msg(transportHeaders: $"{field}: {value}\r\n") with { WroteDraft = true, ReadReceiptRequested = false });
        Assert.False(result.Headers.Contains(field));
        Assert.Single(warnings);
    }

    // Each of these is left out, or cannot be proved. The export must say so with its own code.
    [Theory]
    [InlineData("sender-line-kept", "sender")]
    [InlineData("content-location-omitted", "place")]
    [InlineData("reply-address-omitted", "reply")]
    [InlineData("transport-address-invalid", "people")]
    [InlineData("smime-entity-count", "smime")]
    public void WhatIsLeftOut_IsReported(string code, string kind)
    {
        PstMailMessage mail = kind switch
        {
            "sender" => Msg(from: "/o=Example/cn=Sam", transportHeaders: "Sender: old@example.com\r\n") with { SenderAddress = "/o=Example/cn=Sam" },
            "place" => Msg(attachments: [Att("a.png", "image/png", null, false, [1, 2]) with { ContentLocation = "a\u0001b" }]),
            "reply" => Msg(transportHeaders: "Reply-To: good@example.com, /o=Example/cn=Sam\r\n"),
            "people" => Msg(transportHeaders: "To: <<<>>>,\r\n"),
            _ => Msg() with { MessageClass = "IPM.Note.SMIME" },
        };
        var codes = new List<string>();
        using var result = new MimeReconstructor(ExportIssues.Sink<string>((_, said, _) => codes.Add(said))).Reconstruct(mail);
        Assert.Contains(code, codes);
    }

    // The stored field is the one that came. Outlook leaves out white space at the start, and nobody sees it there.
    [Theory]
    [InlineData(" =?utf-8?B?QmzDpWLDpnI=?=", "Bl\u00E5b\u00E6r", true)]
    [InlineData(" =?utf-8?q?__Budget___2024_?=", "Budget   2024 ", true)]
    [InlineData(" =?utf-8?q?__Budget___2024_?=", "Budget   2024", false)]
    [InlineData(" =?utf-8?q?__Budget___2024_?=", " Budget   2024 ", false)]
    [InlineData(" Cancelled: Budget meeting", "Budget meeting", false)]   // no meeting, so the title was edited
    [InlineData(" Budget", "Other", false)]
    public void SubjectThatIsTheSame_IsWrittenAsItCame(string raw, string inOutlook, bool same)
    {
        using var result = new MimeReconstructor().Reconstruct(Msg(subject: inOutlook, transportHeaders: $"Subject:{raw}\r\n"));
        string written = System.Text.Encoding.ASCII.GetString(result.Headers.Single(h => h.Id == HeaderId.Subject).RawValue);
        if (same) Assert.Equal(raw + "\r\n", written);
        else { Assert.NotEqual(raw + "\r\n", written); Assert.Equal(inOutlook.Trim(), result.Subject?.Trim()); }
    }

    // Outlook shows the title of the meeting. The one of the mail stays in the topic and in the stored field.
    [Theory]
    [InlineData("Budget meeting", "Cancelled: Budget meeting", true, true)]
    [InlineData("Budget meeting", "Cancelled: Budget meeting", false, false)]
    [InlineData("Budget meeting", "Budget meeting", true, false)]
    [InlineData("Budget meeting", null, true, false)]
    [InlineData("New title", "Cancelled: Budget meeting", true, false)]
    [InlineData("", "Cancelled: Budget meeting", true, false)]
    public void SubjectOfAMeetingMail_IsTheOneThatCame(string shown, string? topic, bool meeting, bool same) =>
        Assert.Equal(same, StoredHeaders.IsSubject("Cancelled: Budget meeting", shown, meeting ? topic : null, false));

    // Outlook 16 lets the user edit it. It leaves the topic and takes the mark of the index away.
    [Theory]
    [InlineData("Cancelled: Budget meeting", "Budget", false)]
    [InlineData("Cancelled: Budget meeting", "meeting", false)]
    [InlineData("Cancelled: Budget meeting", "Cancelled", false)]
    [InlineData("Cancelled: Team: budget", "budget", false)]
    [InlineData("Cancelled: Team: budget", "Team: budget", true)]
    [InlineData("Annul\u00E9\u00A0: Budget", "Budget", true)]
    [InlineData("Invitation: Lunch @ Mon Mar 12, 2024 10am - 11am (CET) (bo@example.org)", "Lunch", true)]
    [InlineData("Invitation: Lunch @ Joe @ Mon Mar 12, 2024 10am - 11am (CET) (bo@example.org)", "Lunch @ Joe", true)]
    [InlineData("Invitation: Lunch @ Joe @ Mon Mar 12, 2024 10am - 11am (CET) (bo@example.org)", "Lunch", false)]
    [InlineData("Invitation: Lunch @ Joe", "Lunch", false)]
    [InlineData("Budget meeting was cancelled", "Budget meeting", false)]
    public void EditedSubjectOfAMeetingMail_Wins(string came, string shown, bool same)
    {
        Assert.Equal(same, StoredHeaders.IsSubject(came, shown, came, false));
        Assert.True(StoredHeaders.IsSubject(came, shown, came, true));       // nobody edited it
    }

    /// <summary>The same answer as the pattern that stood here before, also for a subject that would keep it busy for hours.</summary>
    [Fact]
    public void AnnouncedTitle_IsFoundInOneLook()
    {
        string[] pieces = ["Lunch", " @ ", "@", " ", "1", "(", ")", "a@b", ":", ": ", "x", "\u0661", "\u00A0"];
        var random = new Random(24);
        int same = 0;
        for (int i = 0; i < 40_000; i++)
        {
            string came = random.Next(3) > 0 ? "New: Lunch" + (random.Next(2) == 0 ? " @ 1" : "") : "";
            for (int n = random.Next(0, 7); n > 0; n--) came += pieces[random.Next(pieces.Length)];
            if (random.Next(2) == 0) came += "(a@b)";
            bool slow = came == "Lunch" || came.TrimStart(' ', '\t') == "Lunch" || System.Text.RegularExpressions.Regex.IsMatch(came, @"\A[^:]+: Lunch( @ [^@]*\d[^@]*\([^\s()@]+@[^\s()@]+\))?\z");
            Assert.True(slow == StoredHeaders.IsSubject(came, "Lunch", came, false), came);
            if (slow) same++;
        }
        Assert.True(same > 1000);
        string endless = "New: Lunch @ " + new string('1', 1_000_000);
        var time = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(StoredHeaders.IsSubject(endless, "Lunch", endless, false));
        Assert.True(time.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void LegacyDraftHeaderWithoutProvenanceIsPreserved()
    {
        var warnings = new List<string>();
        using var result = new MimeReconstructor(warnings.Add).Reconstruct(Msg(transportHeaders: "X-Mozilla-Draft-Info: internal/draft\r\n"));
        Assert.Equal("internal/draft", result.Headers["X-Mozilla-Draft-Info"]);
        Assert.Empty(warnings);   // the field and the state are both as in the PST
    }

    [Fact]
    public void ReplacedExpiryWinsOverBothOldFields()
    {
        var edited = DateTimeOffset.FromUnixTimeSeconds(1700000000);
        using var result = new MimeReconstructor().Reconstruct(Msg(transportHeaders:
            "Expiry-Date: Sat, 11 Apr 2020 12:00:00 +0000\r\nExpires: Sat, 11 Apr 2020 12:00:00 +0000\r\n") with { Expires = edited });
        Assert.Equal(MimeKit.Utils.DateUtils.FormatDate(edited), result.Headers["Expires"]);
        Assert.False(result.Headers.Contains("Expiry-Date"));
    }

    [Fact]
    public void EmptyReplyListDoesNotRestoreOldRecipient()
    {
        using var result = new MimeReconstructor().Reconstruct(Msg(transportHeaders: "Reply-To: old@example.org\r\n")
            with { ReplyRecipientEntries = [] });
        Assert.Empty(result.ReplyTo);
    }

    [Fact]
    public void HistoricalGmailLabelsDoNotRestoreDeletedTagsAndDraft()
    {
        using var result = new MimeReconstructor().Reconstruct(Msg(transportHeaders: "X-Gmail-Labels: Draft,OldTag\r\n"));
        result.Headers.Add("X-Mozilla-Status", "0001");
        result.Headers.Add("X-Mozilla-Keys", "");
        var back = new Mail2Pst.Core.Parsing.Mime.MimeMessageMapper().Map(result, new(), []);
        Assert.Empty(back.Categories);
        Assert.False(back.IsDraft);
        Assert.Equal("Draft,OldTag", result.Headers["X-Gmail-Labels"]);
    }

    private static PstRecipient Rcpt(string address, PstRecipientKind kind, string? display = null)
        => new PstRecipient(address, display, kind);

    private static MimeReconstructor NewReconstructor(out List<string> warnings)
    {
        warnings = new List<string>();
        var captured = warnings;
        return new MimeReconstructor(captured.Add);
    }

    private static string Serialize(MimeMessage m)
    {
        using var ms = new MemoryStream();
        m.WriteTo(LineEnds.CrLf, ms);
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void AssertNoMozillaHeaders(MimeMessage m)
    {
        foreach (Header h in m.Headers)
            Assert.False(
                h.Field.StartsWith("X-Mozilla", StringComparison.OrdinalIgnoreCase),
                $"reconstructor must not emit '{h.Field}' (the mbox writer owns X-Mozilla-* headers)");
    }

    // ---- identity/header tests ---------------------------------------------------------------------

    [Theory]
    [InlineData("Agenda \u0097 Malmö", "Agenda — Malmö")]
    [InlineData("År \u0096 2026", "År – 2026")]
    [InlineData("Søren\u0092s rapport", "Søren’s rapport")]
    [InlineData("Q\u00974 and 2025\u00962026", "Q—4 and 2025–2026")]
    [InlineData("It\u0092s ready \u0097 東京", "It’s ready — 東京")]
    public void LegacySubject_RepairsPunctuationOnceWithoutLoggingContent(string raw, string expected)
    {
        var writer = NewReconstructor(out var warnings);
        using var mime = writer.Reconstruct(Msg(subject: raw, plainBody: raw));
        Assert.Equal(expected, mime.Subject);
        Assert.Equal(raw, mime.TextBody);
        string warning = Assert.Single(warnings);
        Assert.Contains("subject", warning, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(expected, warning);
        Assert.DoesNotContain(raw, warning);
    }

    [Theory]
    [InlineData("Résumé — Søren’s account – 東京 📦")]
    [InlineData("x\u0085y \u0081 z")]
    [InlineData("Status \u0092 unknown")]
    [InlineData("\u0097prefix and suffix\u0096")]
    [InlineData("control \u0097\u0097 sequence")]
    [InlineData("bad UTF-8: \u00e2\u0080\u0092")]
    public void LegacySubject_LeavesOtherTextAlone(string raw)
    {
        var writer = NewReconstructor(out var warnings);
        using var mime = writer.Reconstruct(Msg(subject: raw));
        Assert.Equal(raw, mime.Subject);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Reconstruct_DiscreteProps_SetsIdentityAndDisplayHeaders()
    {
        var msg = Msg(
            subject: "Hello world",
            from: "alice@example.com",
            recipients: new[]
            {
                Rcpt("bob@example.com", PstRecipientKind.To, "Bob"),
                Rcpt("carol@example.com", PstRecipientKind.Cc),
                Rcpt("dave@example.com", PstRecipientKind.Bcc),
            },
            date: new DateTimeOffset(2021, 6, 1, 12, 0, 0, TimeSpan.Zero),
            messageId: "id-1@example.com",           // unbracketed here; both forms covered by the Theory below
            inReplyTo: "parent@example.com",
            references: "root@example.com parent@example.com");

        MimeMessage m = new MimeReconstructor().Reconstruct(msg);

        Assert.Equal("Hello world", m.Subject);
        Assert.Equal("alice@example.com", Assert.IsType<MailboxAddress>(m.From[0]).Address);
        Assert.Equal("bob@example.com", Assert.IsType<MailboxAddress>(m.To[0]).Address);
        Assert.Equal("Bob", Assert.IsType<MailboxAddress>(m.To[0]).Name);
        Assert.Equal("carol@example.com", Assert.IsType<MailboxAddress>(m.Cc[0]).Address);
        Assert.Equal("dave@example.com", Assert.IsType<MailboxAddress>(m.Bcc[0]).Address);
        Assert.Equal(new DateTimeOffset(2021, 6, 1, 12, 0, 0, TimeSpan.Zero), m.Date);
        Assert.Equal("id-1@example.com", m.MessageId);          // MimeKit stores id without <>
        Assert.Equal("parent@example.com", m.InReplyTo);
        Assert.Equal(new[] { "root@example.com", "parent@example.com" }, m.References.ToArray());
        AssertNoMozillaHeaders(m);
    }

    [Theory]
    [InlineData("id-1@example.com")]        // arbitrary source PST may surface an unbracketed id
    [InlineData("<id-1@example.com>")]      // ContinuMail-written ids are bracketed (NormalizeForJoin adds <>)
    public void Reconstruct_MessageId_AcceptsBracketedAndUnbracketed(string id)
        => Assert.Equal("id-1@example.com", new MimeReconstructor().Reconstruct(Msg(messageId: id)).MessageId);

    [Fact]
    public void Reconstruct_FromName_Present_SetsDisplayNameOnFrom()
    {
        MimeMessage m = new MimeReconstructor().Reconstruct(
            Msg(from: "john@example.com", fromName: "John Doe"));

        MailboxAddress from = Assert.IsType<MailboxAddress>(m.From[0]);
        Assert.Equal("John Doe", from.Name);            // display name preserved -> "John Doe <john@example.com>"
        Assert.Equal("john@example.com", from.Address);
    }

    [Fact]
    public void Reconstruct_FromName_Null_LeavesBareAddress()
    {
        MimeMessage m = new MimeReconstructor().Reconstruct(
            Msg(from: "john@example.com", fromName: null));

        MailboxAddress from = Assert.IsType<MailboxAddress>(m.From[0]);
        Assert.Equal(string.Empty, from.Name);          // no display name -> bare address
        Assert.Equal("john@example.com", from.Address);
    }

    [Fact]
    public void Reconstruct_MalformedRecipientAddress_SkipsItWithWarning_KeepsValidOnes()
    {
        MimeReconstructor rec = NewReconstructor(out List<string> warnings);
        var msg = Msg(recipients: new[]
        {
            Rcpt("not an address", PstRecipientKind.To),      // malformed -> skipped + warned
            Rcpt("valid@example.com", PstRecipientKind.To),   // valid -> still lands
        });

        MimeMessage m = rec.Reconstruct(msg);                 // must NOT throw

        Assert.Contains(m.To.Mailboxes, mb => mb.Address == "valid@example.com");
        Assert.Contains(warnings, w => w.Contains("could not reconstruct to address"));
    }

    [Fact]
    public void Reconstruct_PlainOnly_ProducesTextPlainBody()
    {
        MimeMessage m = new MimeReconstructor().Reconstruct(Msg(plainBody: "Just plain text", htmlBody: null));

        TextPart body = Assert.IsType<TextPart>(m.Body);
        Assert.True(body.ContentType.IsMimeType("text", "plain"));
        Assert.Equal("Just plain text", body.Text);
    }

    [Fact]
    public void Reconstruct_NeverEmitsXMozillaHeaders()
        => AssertNoMozillaHeaders(new MimeReconstructor().Reconstruct(Msg()));

    [Fact]
    public void Reconstruct_EmptyMessage_ProducesMinimalTextPlain()
    {
        // No usable discrete props and no body at all: still round-trips as an empty text/plain part.
        var msg = Msg(subject: null, from: null, plainBody: null, htmlBody: null);
        MimeMessage m = new MimeReconstructor().Reconstruct(msg);

        TextPart body = Assert.IsType<TextPart>(m.Body);
        Assert.True(body.ContentType.IsMimeType("text", "plain"));
        Assert.Equal(string.Empty, body.Text);
        Assert.Null(m.Subject);   // no invented empty field
    }

    // ---- body tests ----------------------------------------------------------------------------------

    private static byte[] Utf8(string s) => System.Text.Encoding.UTF8.GetBytes(s);

    [Fact]
    public void Reconstruct_BothBodies_ProducesMultipartAlternative_PlainThenHtml()
    {
        var msg = Msg(plainBody: "plain version", htmlBody: Utf8("<p>html version</p>"), codepage: 65001);
        MimeMessage m = new MimeReconstructor().Reconstruct(msg);

        MultipartAlternative alt = Assert.IsType<MultipartAlternative>(m.Body);
        Assert.Equal(2, alt.Count);
        Assert.True(((TextPart)alt[0]).ContentType.IsMimeType("text", "plain"));   // least-rich first
        Assert.True(((TextPart)alt[1]).ContentType.IsMimeType("text", "html"));
        Assert.Equal("plain version", ((TextPart)alt[0]).Text);
        Assert.Contains("html version", ((TextPart)alt[1]).Text);
    }

    [Fact]
    public void Reconstruct_HtmlOnly_ProducesTextHtml()
    {
        MimeMessage m = new MimeReconstructor().Reconstruct(
            Msg(plainBody: null, htmlBody: Utf8("<p>only html</p>"), codepage: 65001));

        TextPart body = Assert.IsType<TextPart>(m.Body);
        Assert.True(body.ContentType.IsMimeType("text", "html"));
        Assert.Contains("only html", body.Text);
    }

    [Fact]
    public void Reconstruct_EmptyHtmlProperty_ProducesEmptyTextHtml()
    {
        // A present-but-empty PidTagHtml is a PRESENT html body, not an absent one -> empty text/html, not a
        // text/plain fallback.
        MimeMessage m = new MimeReconstructor().Reconstruct(
            Msg(plainBody: null, htmlBody: Array.Empty<byte>(), codepage: 65001));

        TextPart body = Assert.IsType<TextPart>(m.Body);
        Assert.True(body.IsHtml);
        Assert.Equal(string.Empty, body.Text);
    }

    [Fact]
    public void Reconstruct_HtmlBytes_DecodedAsUtf8_ByDefault()
    {
        // Non-ASCII content proves the bytes are decoded (not mangled). Forward writer always writes UTF-8.
        MimeMessage m = new MimeReconstructor().Reconstruct(
            Msg(plainBody: null, htmlBody: Utf8("<p>café — naïve</p>"), codepage: 65001));
        Assert.Contains("café — naïve", Assert.IsType<TextPart>(m.Body).Text);
    }

    [Fact]
    public void Reconstruct_LegacyCodepage1252_DecodesToCorrectUnicode()
    {
        // Windows-1252 byte 0xE9 = 'é' and 0x93/0x94 = curly double quotes. In UTF-8 these are invalid/mangled,
        // so a correct result proves the 1252 provider decode ran (not a UTF-8 fallback). Requires the
        // CodePages provider the static ctor registers.
        byte[] cp1252 = { 0x93, (byte)'c', (byte)'a', (byte)'f', 0xE9, 0x94 };   // "café" in curly quotes
        MimeMessage m = new MimeReconstructor().Reconstruct(
            Msg(plainBody: null, htmlBody: cp1252, codepage: 1252));

        string text = Assert.IsType<TextPart>(m.Body).Text;
        Assert.Contains("café", text);            // 0xE9 -> é
        Assert.Contains("“", text);          // 0x93 -> left double quotation mark
        Assert.Contains("”", text);          // 0x94 -> right double quotation mark
    }

    [Fact]
    public void Reconstruct_InvalidUtf8Bytes_FallBackTolerantly_AndWarn()
    {
        MimeReconstructor rec = NewReconstructor(out List<string> warnings);
        // {0xC3,0x28} is an invalid UTF-8 sequence. Under the STRICT UTF-8 decoder it throws
        // DecoderFallbackException; DecodeHtml then decodes tolerantly (invalid -> U+FFFD '�') and warns.
        MimeMessage m = rec.Reconstruct(Msg(plainBody: null, htmlBody: new byte[] { 0xC3, 0x28 }, codepage: 65001));

        Assert.Contains("�", Assert.IsType<TextPart>(m.Body).Text);     // '�' replacement char
        Assert.Contains(warnings, w => w.Contains("failed to decode HTML body"));
    }

    [Fact]
    public void Reconstruct_UnknownCodepage_FallsBackToUtf8_AndWarns()
    {
        MimeReconstructor rec = NewReconstructor(out List<string> warnings);
        // 999999 is not a real code page -> Encoding.GetEncoding throws -> UTF-8 fallback + warning.
        MimeMessage m = rec.Reconstruct(Msg(plainBody: null, htmlBody: Utf8("<p>hi</p>"), codepage: 999999));

        Assert.Contains("hi", Assert.IsType<TextPart>(m.Body).Text);
        Assert.Contains(warnings, w => w.Contains("999999") && w.Contains("UTF-8", StringComparison.OrdinalIgnoreCase));
    }

    // ---- attachment tests ------------------------------------------------------------------------

    // In-memory attachment; `read` flips true when the closure is invoked, proving synchronous reads.
    private static PstAttachment Att(
        string fileName, string? contentType, string? contentId, bool inline, byte[] bytes,
        Action? onOpen = null, string? contentLocation = null)
        => new PstAttachment(
            fileName, contentType, contentId, inline,
            OpenRead: () => { onOpen?.Invoke(); return new MemoryStream(bytes, writable: false); },
            Length: bytes.Length)
        { ContentLocation = contentLocation };   // init-only PidTagAttachContentLocation

    private static PstMailMessage Smime(string messageClass, PstAttachment blob) =>
        Msg(subject: "Secure", plainBody: "Outlook preview", attachments: new[] { blob }) with { MessageClass = messageClass };

    [Fact]
    public void OpaqueSmime_BecomesThePkcs7Body()
    {
        byte[] der = { 0x30, 0x80, 0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x07, 0x03, 0, 0 };
        using var mime = NewReconstructor(out var warnings).Reconstruct(Smime("IPM.Note.SMIME",
            Att("smime.p7m", "application/pkcs7-mime; smime-type=enveloped-data", null, false, der)));

        var part = Assert.IsType<MimeKit.Cryptography.ApplicationPkcs7Mime>(mime.Body);
        Assert.Equal(MimeKit.Cryptography.SecureMimeType.EnvelopedData, part.SecureMimeType);
        using var bytes = new MemoryStream();
        Assert.NotNull(part.Content);
        part.Content.DecodeTo(bytes);
        Assert.Equal(der, bytes.ToArray());
        Assert.Equal("Secure", mime.Subject);
        Assert.Empty(warnings);
    }

    [Fact]
    public void OpaqueSmimeWithoutSmimeType_UsesThePkcs7ContentTypeOid()
    {
        byte[] der = { 0x30, 0x80, 0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x07, 0x02, 0, 0 };
        using var mime = NewReconstructor(out var warnings).Reconstruct(Smime("IPM.Note.SMIME",
            Att("smime.p7m", "application/pkcs7-mime", null, false, der)));

        var part = Assert.IsType<MimeKit.Cryptography.ApplicationPkcs7Mime>(mime.Body);
        Assert.Equal(MimeKit.Cryptography.SecureMimeType.SignedData, part.SecureMimeType);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("application/octet-stream")]
    public void EncryptedMailWithoutType_Opens(string? type)
    {
        byte[] der = { 0x30, 0x80, 0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x07, 0x03, 0xA0, 0x80, 0x04, 1, 7, 0, 0, 0, 0 };
        using var mime = NewReconstructor(out var warnings).Reconstruct(Smime("IPM.Note.SMIME", Att("smime.p7m", type, null, false, der)));
        Assert.NotNull(mime.Body);
        Assert.Equal("application/pkcs7-mime", mime.Body.ContentType.MimeType);
        Assert.Equal("enveloped-data", mime.Body.ContentType.Parameters["smime-type"]);
        Assert.Empty(warnings);
    }

    // A signature alone holds no mail.
    [Fact]
    public void SignatureWithoutType_IsNoBody()
    {
        byte[] der = { 0x30, 0x80, 0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x07, 0x02, 0, 0 };
        using var mime = NewReconstructor(out var warnings).Reconstruct(Smime("IPM.Note.SMIME", Att("smime.p7s", null, null, false, der)));
        Assert.Equal("Outlook preview", mime.TextBody);
        Assert.Contains(warnings, w => w.Contains("S/MIME"));
    }

    // Without a length at the start, only the marks at the end show that nothing is missing.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(6)]
    public void CutOffContainer_KeepsTheReadableCopy(int missing)
    {
        byte[] der = { 0x30, 0x80, 0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x07, 0x03, 0xA0, 0x80, 0x04, 1, 7, 0, 0, 0, 0 };
        using var mime = NewReconstructor(out var warnings).Reconstruct(Smime("IPM.Note.SMIME",
            Att("smime.p7m", "application/pkcs7-mime; smime-type=enveloped-data", null, false, der[..^missing])));
        Assert.Equal("Outlook preview", mime.TextBody);
        Assert.Single(mime.Attachments);
        Assert.Contains(warnings, w => w.Contains("S/MIME"));
    }

    [Theory]
    [InlineData("cid:image%40example.com", true)]
    [InlineData("CID:IMAGE%40example.com", true)]
    [InlineData("cid:image%2540example.com", false)]
    [InlineData("cid:image%40example.com.old", false)]
    public void EncodedCidLink_FindsItsPicture(string link, bool found)
    {
        using var mime = NewReconstructor(out _).Reconstruct(Msg(htmlBody: Utf8($"<img src=\"{link}\">"),
            attachments: new[] { Att("a.png", "image/png", "image@example.com", false, new byte[] { 1 }) }));
        Assert.Equal(found, mime.Body is MultipartRelated);
    }

    [Fact]
    public void SmimeBlobThatIsNotSigned_FallsBackToAttachmentWithWarning()
    {
        using var mime = NewReconstructor(out var warnings).Reconstruct(Smime("IPM.Note.SMIME.MultipartSigned",
            Att("smime.p7m", "multipart/signed", null, false, Utf8("not a mime entity"))));

        var mixed = Assert.IsType<Multipart>(mime.Body);
        Assert.Equal("Outlook preview", ((TextPart)mixed[0]).Text);
        Assert.Equal("smime.p7m", Assert.IsType<MimePart>(mixed[1]).FileName);
        Assert.Contains(warnings, w => w.Contains("S/MIME"));
    }

    private static PstAttachment Embedded(string name, PstMailMessage message) =>
        new PstAttachment(name, "message/rfc822", null, false,
            OpenRead: () => throw new InvalidOperationException("embedded messages have no file bytes"), Length: null)
        { EmbeddedMessage = message };

    [Fact]
    public void AttachedMail_KeepsItsCategoriesOnOneLine()
    {
        string[] names = Enumerable.Range(1, 12).Select(i => $"Category number {i}").ToArray();
        using var mime = NewReconstructor(out _).Reconstruct(Msg(attachments: new[] { Embedded("Inner", Msg(subject: "Inner") with { Categories = names }) }));
        MimeMessage? inner = Assert.IsType<MessagePart>(Assert.Single(mime.Attachments)).Message;
        Assert.NotNull(inner);
        Header keys = inner.Headers.Single(h => h.Field == "X-Mozilla-Keys");
        Assert.Equal(names, keys.Value.Split(' ').Select(TagTable.NameOf));
        Assert.Equal(1, System.Text.Encoding.ASCII.GetString(keys.RawValue).Count(c => c == '\n'));
    }

    /// <summary>A field for people can be there and name nobody. Nothing is lost then, and it stays.</summary>
    [Theory]
    [InlineData("Cc:")]
    [InlineData("Cc: ")]
    [InlineData("Reply-To: ")]
    [InlineData("CC:\r\n ")]
    public void EmptyFieldForPeople_StaysAndIsNoLoss(string field)
    {
        using var mime = NewReconstructor(out var warnings).Reconstruct(Msg(recipients: [Rcpt("b@example.com", PstRecipientKind.To)]) with
        { TransportHeaders = $"Received: from mx.example.com by mx.example.org; Tue, 5 Mar 2024 10:00:00 +0000\r\nTo: b@example.com\r\n{field}\r\nSubject: x\r\n" });
        Assert.Empty(warnings);
        Header kept = Assert.Single(mime.Headers, h => h.Field.Equals(field[..field.IndexOf(':')], StringComparison.OrdinalIgnoreCase));
        Assert.Equal("", kept.Value.Trim());
        Assert.Equal(field[..field.IndexOf(':')], kept.Field);
    }

    /// <summary>The library does not read a mail whose first line is no field. One such mail stopped the whole export.</summary>
    [Theory]
    [InlineData(">From someone Tue Mar 5 10:00:00 2024")]
    [InlineData("\uFFFD\u00FF Anna <a@example.com>")]
    [InlineData("two lines\r\nthat are none")]
    public void FirstLineThatIsNoField_InAMailWithoutMimeVersion(string line)
    {
        string stored = $"{line}\r\nTo: b@example.com\r\nSubject: Subject\r\nX-Team: Blue\r\nContent-Type: text/plain; charset=utf-8\r\n";
        using var mime = NewReconstructor(out _).Reconstruct(Msg(from: "a@example.com", recipients: [Rcpt("b@example.com", PstRecipientKind.To)]) with { TransportHeaders = stored });
        string text = Serialize(mime).ReplaceLineEndings("\r\n");
        Assert.StartsWith(line + "\r\n", text);
        Assert.Contains("\r\nX-Team: Blue\r\n", text);
        Assert.DoesNotContain("MIME-Version", text);
        Assert.DoesNotContain("X-First", text);
    }

    /// <summary>A domain has two spellings (RFC 5890). The field stays as it was sent.</summary>
    [Theory]
    [InlineData("blåbær.example.com", "xn--blbr-roah.example.com")]
    public void DomainInItsOtherSpelling_IsTheSamePerson(string shown, string sent)
    {
        string field = $"From: \"Anna\"  <anna@{sent}>\r\n";
        using var mime = NewReconstructor(out var warnings).Reconstruct(Msg(from: $"anna@{shown}", fromName: "Anna") with { TransportHeaders = field + "Subject: Subject\r\n" });
        Assert.Empty(warnings);
        Assert.Contains(field, Serialize(mime).ReplaceLineEndings("\r\n"));
    }

    private static string Mangled(string text) => System.Text.Encoding.GetEncoding(1252).GetString(Utf8(text));

    /// <summary>Outlook reads header fields in UTF-8 as windows-1252. Its own value of the author or the subject shows that, and then all fields of the block are read right.</summary>
    [Theory]
    [InlineData("Östen@example.com", "Östen", "Plain", true)]
    [InlineData("Östen@example.com", "Anna", "Plain", true)]
    [InlineData("anna@example.com", "Anna", "Grøn uge – nu", true)]
    [InlineData("anna@example.com", "Anna", "Plain", false)]      // nothing proves it
    public void HeaderFieldsInTheWrongCharacterSet_AreReadRight(string address, string name, string subject, bool proven)
    {
        string sent = $"From: {name} <{address}>\r\nSubject: {subject}\r\nX-Team: Blå bær\r\n";
        using var mime = NewReconstructor(out var warnings).Reconstruct(Msg(subject: subject, from: address, fromName: name) with { TransportHeaders = Mangled(sent) });
        Assert.Empty(warnings);
        Assert.Equal(proven ? "Blå bær" : Mangled("Blå bær"), System.Text.Encoding.UTF8.GetString(mime.Headers.Single(h => h.Field == "X-Team").RawValue).Trim());
        Assert.Equal(address, Assert.Single(mime.From.Mailboxes).Address);
        Assert.Equal(subject, mime.Subject);
    }

    /// <summary>A subject in an encoded word is right in both readings, so it says nothing about the other fields. The author does.</summary>
    [Fact]
    public void HeaderFieldsInTheWrongCharacterSet_AreReadRightBesideAnEncodedSubject()
    {
        string sent = "From: \u00D6sten <a@example.com>\r\nSubject: =?utf-8?q?Gr=C3=B8n?=\r\nX-Team: Bl\u00E5 b\u00E6r\r\n";
        using var mime = NewReconstructor(out var warnings).Reconstruct(Msg(subject: "Gr\u00F8n", from: "a@example.com", fromName: "\u00D6sten") with { TransportHeaders = Mangled(sent) });
        Assert.Empty(warnings);
        Assert.Equal("Bl\u00E5 b\u00E6r", System.Text.Encoding.UTF8.GetString(mime.Headers.Single(h => h.Field == "X-Team").RawValue).Trim());
    }

    /// <summary>The mail was sent with such letters, and the user put the subject right in Outlook. That proves nothing about the other fields: Outlook keeps the old topic.</summary>
    [Theory]
    [InlineData("", "")]
    [InlineData("Re: ", "")]
    [InlineData("Re: ", "Re: ")]
    public void SubjectThatTheUserPutRight_ChangesNoOtherField(string before, string after)
    {
        string odd = Mangled("Gr\u00F8n");
        using var mime = NewReconstructor(out _).Reconstruct(Msg(subject: after + "Gr\u00F8n") with { ConversationTopic = () => odd, TransportHeaders = $"Subject: {before}{odd}\r\nX-Team: {odd}\r\n" });
        Assert.Equal(after + "Gr\u00F8n", mime.Subject);
        Assert.Equal(odd, System.Text.Encoding.UTF8.GetString(mime.Headers.Single(h => h.Field == "X-Team").RawValue).Trim());
    }

    /// <summary>The author speaks for one reading and the subject for the other, so nothing is proven.</summary>
    [Fact]
    public void ProofsThatContradict_ChangeNothing()
    {
        string odd = Mangled("Gr\u00F8n");
        using var mime = NewReconstructor(out _).Reconstruct(Msg(subject: odd, from: "a@example.com", fromName: "\u00D6sten") with { TransportHeaders = $"From: {Mangled("\u00D6sten")} <a@example.com>\r\nSubject: {odd}\r\nX-Team: {odd}\r\n" });
        Assert.Equal(odd, System.Text.Encoding.UTF8.GetString(mime.Headers.Single(h => h.Field == "X-Team").RawValue).Trim());
    }

    /// <summary>Somebody can really write such letters.</summary>
    [Fact]
    public void LettersThatOnlyLookMangled_Stay()
    {
        string odd = Mangled("Grøn");
        using var mime = NewReconstructor(out _).Reconstruct(Msg(subject: odd) with { TransportHeaders = $"Subject: {odd}\r\nX-Team: {odd}\r\n" });
        Assert.Equal(odd, mime.Subject);
        Assert.Equal(odd, System.Text.Encoding.UTF8.GetString(mime.Headers.Single(h => h.Field == "X-Team").RawValue).Trim());
    }

    [Fact]
    public void EmptyField_DoesNotHideSomebodyWhoWasAdded()
    {
        using var mime = NewReconstructor(out _).Reconstruct(Msg(recipients: [Rcpt("b@example.com", PstRecipientKind.To), Rcpt("c@example.com", PstRecipientKind.Cc)]) with
        { TransportHeaders = "To: b@example.com\r\nCc: \r\nSubject: x\r\n" });
        Assert.Equal("c@example.com", Assert.Single(mime.Cc.Mailboxes).Address);
        Assert.Single(mime.Headers, h => h.Id == HeaderId.Cc);
    }

    /// <summary>The library ends a text without a line break with "=" and a line break. The two belong together.</summary>
    [Theory]
    [InlineData("quoted-printable", "Grøn. ")]
    [InlineData("quoted-printable", "Grøn")]
    [InlineData("quoted-printable", "Grøn=")]
    [InlineData("quoted-printable", "Grøn\r\n")]
    [InlineData("base64", "Grøn. ")]
    [InlineData("8bit", "Grøn=")]
    [InlineData("7bit", "")]
    [InlineData("8bit", "")]
    [InlineData("quoted-printable", "")]
    [InlineData("base64", "")]
    public void AttachedMail_EndsWithItsOwnText(string encoding, string text)
    {
        var inner = Msg(subject: "Inner", plainBody: text) with { TransportHeaders = $"Subject: Inner\r\nMIME-Version: 1.0\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: {encoding}\r\n" };
        using var mime = NewReconstructor(out _).Reconstruct(Msg(attachments: new[] { Embedded("Inner", inner) }));
        using var read = MimeMessage.Load(new MemoryStream(Utf8(Serialize(mime))));
        var part = Assert.IsType<TextPart>(Assert.IsType<MessagePart>(Assert.Single(read.Attachments)).Message?.Body);
        Assert.Equal(encoding, part.Headers[HeaderId.ContentTransferEncoding]);
        Assert.Equal(text, LineEnds.TextOf(part));
    }

    [Fact]
    public void EmbeddedMessages_BecomeNestedAttachedEmails()
    {
        var innermost = Msg(subject: "Innermost", plainBody: "deep");
        var inner = Msg(subject: "Inner", plainBody: "middle", attachments: new[] { Embedded("Innermost", innermost) });
        using var mime = NewReconstructor(out var warnings).Reconstruct(Msg(attachments: new[] {
            Embedded("Inner", inner), Embedded("", Msg(subject: null)) }));

        var parts = mime.Attachments.Cast<MessagePart>().ToList();
        Assert.All(parts, p => Assert.NotNull(p.ContentDisposition));
        Assert.Equal(new[] { "Inner.eml", null }, parts.Select(p => p.ContentDisposition!.FileName));
        MimeMessage? middle = parts[0].Message;
        Assert.NotNull(middle);
        Assert.Equal("middle", middle.TextBody);
        var nested = Assert.IsType<MessagePart>(Assert.Single(middle.Attachments));
        Assert.Equal("Innermost", nested.Message?.Subject);
        Assert.Equal("deep", nested.Message?.TextBody);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Rfc822FileAttachment_BecomesAnAttachedEmailNotBase64()
    {
        byte[] eml = Utf8("From: inner@example.com\r\nSubject: Forwarded\r\nMessage-ID: <fwd@example.com>\r\n\r\nInner text\r\n");
        using var mime = NewReconstructor(out var warnings).Reconstruct(Msg(attachments: new[] {
            Att("Forwarded.eml", "message/rfc822", null, false, eml) }));

        var part = Assert.IsType<MessagePart>(Assert.Single(mime.Attachments));
        Assert.Equal("Forwarded.eml", part.ContentDisposition?.FileName);
        Assert.Equal("Forwarded", part.Message?.Subject);
        Assert.Equal("Inner text", part.Message?.TextBody?.Trim());
        Assert.DoesNotContain("base64", Serialize(mime), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Rfc822AttachmentThatIsNotAMessage_IsKeptAsAFile()
    {
        using var mime = NewReconstructor(out var warnings).Reconstruct(Msg(attachments: new[] {
            Att("broken.eml", "message/rfc822", null, false, "no mail"u8.ToArray()) }));

        var part = Assert.IsType<MimePart>(Assert.Single(mime.Attachments));
        Assert.Equal("application/octet-stream", part.ContentType.MimeType);
        Assert.Equal("broken.eml", part.FileName);
        Assert.Contains(warnings, w => w.Contains("attached email"));
    }

    /// <summary>An attached mail with nothing in it says nothing wrong, and comes back as what it was.</summary>
    [Fact]
    public void EmptyRfc822Attachment_StaysAnAttachedMail()
    {
        using var mime = NewReconstructor(out var warnings).Reconstruct(Msg(attachments: new[] {
            Att("empty.eml", "message/rfc822", null, false, Array.Empty<byte>()) }));
        var part = Assert.Single(mime.Attachments);
        Assert.Equal(("message/rfc822", "empty.eml"), (part.ContentType.MimeType, part.ContentDisposition?.FileName));
        Assert.Empty(warnings);
    }

    [Fact]
    public void SmimeClassWithEmbeddedMessage_KeepsTheAttachedEmail()
    {
        using var mime = NewReconstructor(out var warnings).Reconstruct(
            Smime("IPM.Note.SMIME", Embedded("Inner", Msg(subject: "Inner"))));
        Assert.Equal("Inner", Assert.IsType<MessagePart>(Assert.Single(mime.Attachments)).Message?.Subject);
        Assert.Contains(warnings, w => w.Contains("S/MIME"));
    }

    [Fact]
    public void P7mAttachmentOnOrdinaryMail_StaysAnAttachment()
    {
        using var mime = NewReconstructor(out _).Reconstruct(Msg(attachments: new[] {
            Att("smime.p7m", "application/pkcs7-mime", null, false, new byte[] { 1, 2, 3 }) }));
        var mixed = Assert.IsType<Multipart>(mime.Body);
        Assert.Equal("smime.p7m", Assert.IsType<MimePart>(mixed[1]).FileName);
    }

    [Fact]
    public void RejectedThreadingIds_AreKeptVerbatimWithoutLineBreaks()
    {
        var warnings = new List<string>();
        using var mime = new MimeReconstructor(warnings.Add).Reconstruct(Msg(
            inReplyTo: "<first@example.com> <second@example.com>",
            references: "<a@example.com> <not an id> <c@example.com>\r\nInjected: x"));
        Assert.Equal("<first@example.com> <second@example.com>", mime.Headers[HeaderId.InReplyTo]?.Trim());
        string? refs = mime.Headers[HeaderId.References];
        Assert.NotNull(refs);
        Assert.Contains("<a@example.com>", refs);
        Assert.Contains("<not an id>", refs);
        Assert.Contains("<c@example.com>", refs);
        Assert.DoesNotContain("\n", refs);
        Assert.Null(mime.Headers["Injected"]);
        Assert.Single(mime.Headers, h => h.Id == HeaderId.References);
        Assert.DoesNotContain(warnings, w => w.Contains("could not set"));
    }

    [Fact]
    public void MissingMimeType_InlinePngUsesSignatureWithoutLosingBytes()
    {
        byte[] bytes = { 137, 80, 78, 71, 13, 10, 26, 10, 1, 2 };
        using var mime = new MimeReconstructor().Reconstruct(Msg(
            htmlBody: System.Text.Encoding.UTF8.GetBytes("<img src='cid:gate'>"),
            attachments: new[] { Att("image.bin", null, "gate", true, bytes) }));
        var part = mime.BodyParts.OfType<MimePart>().Single(p => p.ContentId == "gate");
        Assert.Equal("image/png", part.ContentType.MimeType);
        using var decoded = new MemoryStream();
        part.Content!.DecodeTo(decoded);
        Assert.Equal(bytes, decoded.ToArray());
    }

    [Fact]
    public void Reconstruct_NonInlineAttachment_ProducesMultipartMixed_WithExactBytes()
    {
        byte[] payload = { 1, 2, 3, 4, 5, 42, 200, 255 };
        var msg = Msg(
            plainBody: "see attachment",
            attachments: new[] { Att("data.bin", "application/octet-stream", null, inline: false, payload) });

        MimeMessage m = new MimeReconstructor().Reconstruct(msg);

        Multipart mixed = Assert.IsType<Multipart>(m.Body);
        Assert.True(mixed.ContentType.IsMimeType("multipart", "mixed"));
        Assert.True(mixed[0].ContentType.IsMimeType("text", "plain"));           // body first
        MimePart att = Assert.IsType<MimePart>(mixed[1]);
        Assert.Equal("data.bin", att.FileName);
        Assert.Equal(ContentDisposition.Attachment, att.ContentDisposition!.Disposition);

        using var got = new MemoryStream();
        Assert.NotNull(att.Content);
        att.Content.DecodeTo(got);
        Assert.Equal(payload, got.ToArray());
    }

    [Fact]
    public void Reconstruct_InlineCidAttachment_ProducesMultipartRelated_WithContentId()
    {
        byte[] png = { 0x89, 0x50, 0x4E, 0x47 };
        var msg = Msg(
            plainBody: null, htmlBody: Utf8("<img src=\"cid:img1@example\">"), codepage: 65001,
            attachments: new[] { Att("logo.png", "image/png", "img1@example", inline: true, png) });

        MimeMessage m = new MimeReconstructor().Reconstruct(msg);

        MultipartRelated related = Assert.IsType<MultipartRelated>(m.Body);
        Assert.Equal(2, related.Count);                                          // root + one inline, no duplicate
        Assert.Same(related[0], related.Root);                                   // body is the root, added once
        Assert.True(related.Root!.ContentType.IsMimeType("text", "html"));       // root document is the html
        MimePart inline = related.OfType<MimePart>().Single(p => p.ContentId is not null);
        Assert.Equal("img1@example", inline.ContentId);                          // matches the cid: reference
        Assert.Equal(ContentDisposition.Inline, inline.ContentDisposition!.Disposition);
    }

    [Fact]
    public void Reconstruct_AttachmentContentLocation_IsRestored()
    {
        var msg = Msg(
            plainBody: null, htmlBody: Utf8("<img src=\"img/logo.png\">"), codepage: 65001,
            attachments: new[]
            {
                Att("logo.png", "image/png", "img1@example", inline: true, new byte[] { 1 },
                    contentLocation: "img/logo.png"),
            });

        MimeMessage m = new MimeReconstructor().Reconstruct(msg);

        MultipartRelated related = Assert.IsType<MultipartRelated>(m.Body);
        Assert.Equal(2, related.Count);                                          // root + one inline, no duplicate
        Assert.Same(related[0], related.Root);
        MimePart inline = related.OfType<MimePart>().Single(p => p.ContentId is not null);
        Assert.NotNull(inline.ContentLocation);
        Assert.Equal("img/logo.png", inline.ContentLocation!.ToString());
    }

    [Fact]
    public void Reconstruct_ReadsAttachmentBytesSynchronously_DuringReconstruct()
    {
        bool read = false;
        var msg = Msg(attachments: new[]
        {
            Att("f.bin", "application/octet-stream", null, inline: false, new byte[] { 9 }, onOpen: () => read = true),
        });

        new MimeReconstructor().Reconstruct(msg);
        Assert.True(read, "attachment OpenRead must be invoked synchronously during Reconstruct");
    }

    [Fact]
    public void Reconstruct_InlineAndRegular_NestsRelatedInsideMixed()
    {
        var msg = Msg(
            plainBody: "body", htmlBody: Utf8("<img src=\"cid:c@x\">"), codepage: 65001,
            attachments: new[]
            {
                Att("logo.png", "image/png", "c@x", inline: true, new byte[] { 1 }),
                Att("report.pdf", "application/pdf", null, inline: false, new byte[] { 2 }),
            });

        MimeMessage m = new MimeReconstructor().Reconstruct(msg);

        Multipart mixed = Assert.IsType<Multipart>(m.Body);
        Assert.True(mixed.ContentType.IsMimeType("multipart", "mixed"));
        MultipartRelated related = Assert.IsType<MultipartRelated>(mixed[0]);     // related nested inside mixed
        Assert.Equal(2, related.Count);                                          // root + one inline, no duplicate
        Assert.Equal("report.pdf", Assert.IsType<MimePart>(mixed[1]).FileName);
        AssertNoMozillaHeaders(m);
    }

    // ---- transport-header tests ------------------------------------------------------------------

    [Fact]
    public void ReplyTo_FoldedTransportList_PreservesBothTargets()
    {
        var msg = Msg(transportHeaders:
            "Reply-To: =?utf-8?Q?Ren=C3=A9?= <help@example.org>,\r\n other@example.org\r\n");
        using var mime = new MimeReconstructor().Reconstruct(msg);
        var targets = mime.ReplyTo.Mailboxes.ToList();
        Assert.Equal(new[] { "help@example.org", "other@example.org" }, targets.Select(t => t.Address));
        Assert.Equal("Ren\u00e9", targets[0].Name);
        Assert.Single(mime.Headers, h => h.Id == HeaderId.ReplyTo);
    }

    [Fact]
    public void ReplyTo_UnparseableTransportField_WarnsAndKeepsMessage()
    {
        var warnings = new List<string>();
        using var mime = new MimeReconstructor(warnings.Add)
            .Reconstruct(Msg(transportHeaders: "Reply-To: <\r\n"));
        Assert.Empty(mime.ReplyTo);
        Assert.Contains(warnings, w => w.Contains("Reply-To"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Reply-To: stale@example.org\r\n")]
    public void ReplyTo_UsesDiscreteEntriesEvenWithoutTransport(string? transport)
    {
        var entries = Mail2Pst.Core.Writing.ReplyRecipientEntries.BuildFlatEntryList(new[]
        {
            new Mail2Pst.Core.Models.MailAddress { Name = "Zo\u00eb", Email = "first@example.org" },
            new Mail2Pst.Core.Models.MailAddress { Name = "Sales", Email = "second@example.org" }
        });
        var message = Msg(transportHeaders: transport) with { ReplyRecipientEntries = entries };
        using var mime = new MimeReconstructor().Reconstruct(message);
        Assert.Equal(new[] { "first@example.org", "second@example.org" }, mime.ReplyTo.Mailboxes.Select(m => m.Address));
        Assert.Equal("Zo\u00eb", mime.ReplyTo.Mailboxes.First().Name);
        Assert.Single(mime.Headers, h => h.Id == HeaderId.ReplyTo);
    }

    private static byte[] FlatEntries(params byte[][] entries)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(entries.Length);
        writer.Write(0);
        foreach (byte[] entry in entries)
        {
            writer.Write(entry.Length);
            writer.Write(entry);
            while (stream.Length % 4 != 0) writer.Write((byte)0);
        }
        stream.Position = 4;
        writer.Write((int)stream.Length - 8);
        return stream.ToArray();
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("Reply-To: resolved@example.org\r\n", "resolved@example.org")]
    public void ReplyTo_MixedExchangeAndSmtp_NeverPublishesPartialList(string? headers, string? expected)
    {
        byte[] smtp = Mail2Pst.Core.Writing.ReplyRecipientEntries.BuildOneOffEntryId("User", "user@example.org");
        byte[] directory = Convert.FromHexString("00000000DCA740C8C042101AB4B908002B2FE1820100000000000000")
            .Concat(System.Text.Encoding.ASCII.GetBytes("/o=Example/ou=Test/cn=Recipients/cn=user\0")).ToArray();
        var warnings = new List<string>();
        using var mime = new MimeReconstructor(warnings.Add).Reconstruct(
            Msg(transportHeaders: headers) with { ReplyRecipientEntries = FlatEntries(smtp, directory) });
        Assert.Equal(expected, mime.ReplyTo.Mailboxes.SingleOrDefault()?.Address);
        Assert.Contains(warnings, w => w.Contains("Reply-To"));
    }

    // Exchange does not fill up the last entry.
    [Theory]
    [InlineData("a@example.org")]
    [InlineData("ab@example.org")]
    public void ReplyTo_LastEntryWithoutPadding_IsRead(string last)
    {
        byte[] Entry(string address) => Mail2Pst.Core.Writing.ReplyRecipientEntries.BuildOneOffEntryId("User", address);
        byte[] list = FlatEntries(Entry("first@example.org"), Entry(last));
        int padding = (4 - Entry(last).Length % 4) % 4;
        list = list[..^padding];
        BitConverter.GetBytes(list.Length - 8).CopyTo(list, 4);
        var warnings = new List<string>();
        using var mime = new MimeReconstructor(warnings.Add).Reconstruct(Msg() with { ReplyRecipientEntries = list });
        Assert.Equal(new[] { "first@example.org", last }, mime.ReplyTo.Mailboxes.Select(m => m.Address));
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData(1252, "François €")]
    [InlineData(null, "")]
    [InlineData(999999, "")]
    public void ReplyTo_LegacyName_KeepsAddressAndWarnsIfUndecodable(int? page, string expected)
    {
        byte[] entry = Convert.FromHexString("00000000812B1FA4BEA310199D6E00DD010F540200000100")
            .Concat(System.Text.Encoding.Latin1.GetBytes("François \u0080\0SMTP\0user@example.org\0")).ToArray();
        var warnings = new List<string>();
        using var mime = new MimeReconstructor(warnings.Add).Reconstruct(
            Msg(codepage: 65001) with { ReplyRecipientEntries = FlatEntries(entry), MessageCodepage = page });
        var address = Assert.Single(mime.ReplyTo.Mailboxes);
        Assert.Equal("user@example.org", address.Address);
        Assert.Equal(expected, address.Name);
        Assert.Equal(page != 1252, warnings.Any(w => w.Contains("Reply-To")));
    }

    [Fact]
    public void ReplyTo_InvalidEntriesWarnAndFallBackWithoutPartialTargets()
    {
        var entries = Mail2Pst.Core.Writing.ReplyRecipientEntries.BuildFlatEntryList(new[]
        {
            new Mail2Pst.Core.Models.MailAddress { Email = "one@example.org" },
            new Mail2Pst.Core.Models.MailAddress { Email = "two@example.org" }
        });
        foreach (int offset in new[] { 0, 4, 8, 16, entries.Length - 4 })
        {
            var bytes = (byte[])entries.Clone();
            Array.Fill(bytes, (byte)0xff, offset, 4);
            var warnings = new List<string>();
            var message = Msg(transportHeaders: "Reply-To: fallback@example.org\r\n") with { ReplyRecipientEntries = bytes };
            using var mime = new MimeReconstructor(warnings.Add).Reconstruct(message);
            Assert.Equal("fallback@example.org", Assert.Single(mime.ReplyTo.Mailboxes).Address);
            Assert.Contains(warnings, w => w.Contains("Reply-To"));
        }
    }

    [Fact]
    public void Reconstruct_EmptyBracketsDoNotMaskTransportMessageId()
    {
        var mime = NewReconstructor(out var warnings).Reconstruct(
            Msg(messageId: "<>", transportHeaders: TransportBlock));

        Assert.Equal("transport-id@example.com", mime.MessageId);
        Assert.Single(mime.Headers, h => h.Id == HeaderId.MessageId);
        Assert.Contains(warnings, w => w.Contains("Message-Id"));
    }

    // The library shows the given value, and writes another one.
    private static string Written(MimeMessage mime, HeaderId id) =>
        System.Text.Encoding.UTF8.GetString(mime.Headers.Single(h => h.Id == id).RawValue).Replace("\r\n", "").Trim();

    [Theory]
    [InlineData("<a@example.com> , <b@example.com>")]
    [InlineData("<a@example.com>, <b@example.com>")]
    [InlineData("<a@example.com>,<b@example.com>")]
    [InlineData("<a@example.com> (first) <b@example.com>")]
    public void ReferencesWithSomethingBetweenTheIds_StayAsTheyAre(string references) =>
        Assert.Equal(references, Written(new MimeReconstructor().Reconstruct(Msg(references: references)), HeaderId.References));

    [Fact]
    public void Reconstruct_AdjacentReferencesPreserveBothAncestors()
    {
        var mime = NewReconstructor(out var warnings).Reconstruct(
            Msg(references: "<root@example.org><parent@example.org>"));

        Assert.Equal(new[] { "root@example.org", "parent@example.org" }, mime.References.ToArray());
        Assert.Empty(warnings);
    }

    [Fact]
    public void DeliveryTime_WithoutSubmitTime_IsNotUsedAsTheSentDate()
    {
        var delivered = DateTimeOffset.UnixEpoch.AddDays(20000);
        var mime = new MimeReconstructor().Reconstruct(Msg() with { DeliveryTime = delivered });
        Assert.False(mime.Headers.Contains(HeaderId.Date));
        Assert.True(mime.Headers.Contains(HeaderId.DeliveryDate));
        Assert.False(mime.Headers.Contains(HeaderId.Received));
    }

    [Theory]
    [InlineData(null, 0, null)]
    [InlineData("Received: from example.org; Tue, 01 Jun 2021 12:00:00 +0000\r\n", 1, "Thu, 01 Jan 1970 01:00:00 +0000")]
    [InlineData("Delivery-Date: Tue, 01 Jun 2021 12:00:00 +0000\r\n", 0, "Thu, 01 Jan 1970 01:00:00 +0000")]
    [InlineData("Received: unknown\r\n", 1, "Thu, 01 Jan 1970 01:00:00 +0000")]
    public void DeliveryTime_PreservesUsableHeadersAndAvoidsRedundantDates(
        string? transport, int receivedCount, string? expectedDelivery)
    {
        var sent = DateTimeOffset.UnixEpoch;
        var msg = Msg(date: sent, transportHeaders: transport) with
        {
            DeliveryTime = transport is null ? sent : sent.AddHours(1)
        };
        var mime = new MimeReconstructor().Reconstruct(msg);
        Assert.Equal(sent, mime.Date);
        Assert.Equal(receivedCount, mime.Headers.Count(h => h.Id == HeaderId.Received));
        Assert.Equal(expectedDelivery, mime.Headers[HeaderId.DeliveryDate]);
    }

    [Fact]
    public void Transport_FillsOnlyWhatThePstDoesNotKnow()
    {
        var msg = Msg(from: null, recipients: new[]
        {
            Rcpt("/o=Directory/cn=Unknown", PstRecipientKind.To, "Unknown"),
            Rcpt("real@example.org", PstRecipientKind.Cc),
            Rcpt("private@example.org", PstRecipientKind.Bcc)
        }, transportHeaders:
            "From: =?windows-1252?Q?S=F8ren?= <author@example.org>\r\n" +
            "To: recovered@example.org, private@example.org\r\n" +
            "Cc: stale@example.org\r\nBcc: stale@example.org\r\n" +
            "Date: Wed, 11 Feb 2026 00:15:00 +0000\r\n");
        var mime = NewReconstructor(out var warnings).Reconstruct(msg);
        Assert.Equal("S\u00f8ren", Assert.Single(mime.From.Mailboxes).Name);
        Assert.Equal(("Unknown", ""), Assert.Single(People(mime, HeaderId.To)));
        Assert.Equal("real@example.org", Assert.Single(mime.Cc.Mailboxes).Address);
        Assert.Equal("private@example.org", Assert.Single(mime.Bcc.Mailboxes).Address);
        Assert.Equal(2026, mime.Date.Year);
        Assert.DoesNotContain(warnings, w => w.Contains("/o="));
    }

    [Fact]
    public void ContentIdWithoutInlineFlags_OnlyReferencedPartsBecomeRelated()
    {
        var msg = Msg(htmlBody: Utf8("<img src=\"cid:image@example.org\">"), attachments: new[]
        {
            Att("logo.png", "image/png", "<image@example.org>", false, new byte[] { 1 }),
            Att("report.pdf", "application/pdf", "image@example.or", false, new byte[] { 2 })
        });
        var mime = new MimeReconstructor().Reconstruct(msg);
        var mixed = Assert.IsType<Multipart>(mime.Body);
        var related = Assert.IsType<MultipartRelated>(mixed[0]);
        Assert.Equal("image@example.org", related[1].ContentId);
        Assert.True(mixed[1].IsAttachment);
        Assert.Equal("image@example.or", mixed[1].ContentId);
    }

    [Fact]
    public void MalformedContentId_KeepsAttachmentBytes()
    {
        var bytes = new byte[] { 1, 2, 3 };
        var mime = NewReconstructor(out var warnings).Reconstruct(
            Msg(attachments: new[] { Att("bad.png", "image/png", "<>", true, bytes) }));
        var part = Assert.IsType<MimePart>(Assert.IsType<MultipartRelated>(mime.Body)[1]);
        using var stream = new MemoryStream();
        Assert.NotNull(part.Content);
        part.Content.DecodeTo(stream);
        Assert.Equal(bytes, stream.ToArray());
        Assert.Contains(warnings, w => w.Contains("Content-ID"));
    }

    [Fact]
    public void ReleaseGate_ReplyToRejectsDirectoryPathsAndBareNames()
    {
        using var mime = NewReconstructor(out var warnings).Reconstruct(
            Msg(transportHeaders: "Reply-To: /o=Test/ou=District, person@example.org, sales\r\n"));
        Assert.Equal("person@example.org", Assert.Single(mime.ReplyTo.Mailboxes).Address);
        Assert.Contains(warnings, w => w.Contains("Reply-To"));
    }

    [Fact]
    public void MailWithoutSenderAndSubject_GetsNoEmptyFields()
    {
        using var mime = NewReconstructor(out _).Reconstruct(Msg(subject: null, from: null));
        Assert.False(mime.Headers.Contains(HeaderId.From));
        Assert.False(mime.Headers.Contains(HeaderId.Subject));
    }

    [Fact]
    public void SubjectOfSpaces_IsKept()
    {
        using var mime = NewReconstructor(out _).Reconstruct(Msg(subject: "  "));
        Assert.Equal("  ", MimeKit.Utils.Rfc2047.DecodeText(mime.Headers.Single(h => h.Id == HeaderId.Subject).RawValue.AsSpan().Trim(" \r\n"u8).ToArray()));
    }

    [Fact]
    public void EmptySubjectField_IsKept()
    {
        using var mime = NewReconstructor(out _).Reconstruct(Msg(subject: "", transportHeaders: "Subject: \r\nX-Other: 1\r\n"));
        Assert.Equal("", mime.Headers[HeaderId.Subject]);
    }

    [Theory]
    [InlineData("/o=Test/cn=Bo")]
    [InlineData("EX:BO")]
    public void DirectoryName_IsNotAnAddress(string address)
    {
        using var mime = NewReconstructor(out var warnings).Reconstruct(Msg(from: address));
        Assert.Empty(mime.From);
        Assert.NotEmpty(warnings);
    }

    private const string TransportBlock =
        "Message-ID: <transport-id@example.com>\r\n" +
        "In-Reply-To: <transport-parent@example.com>\r\n" +
        "References: <transport-root@example.com>\r\n" +
        "Received: from mx1.example.com by mx2.example.com; Tue, 01 Jun 2021 12:00:00 +0000\r\n" +
        "X-Mozilla-Status: 1234\r\n" +                       // must NOT be carried (writer owns it)
        "Content-Type: text/plain; boundary=\"STALE-BOGUS-BOUNDARY\"\r\n" +   // must NOT be copied
        "Content-Transfer-Encoding: x-bogus\r\n" +           // structural: must NOT be copied
        "Content-Disposition: attachment; filename=\"stale.txt\"\r\n" +       // structural: must NOT be copied
        "MIME-Version: 9.9\r\n";                             // must be regenerated, not copied

    [Fact]
    public void Reconstruct_TransportHeaders_RegeneratesStructuralHeaders_NotCopied()
    {
        // Both bodies force a multipart/alternative; NONE of the stale structural headers may appear — they are
        // regenerated from the real body/attachment tree, never copied from the transport block.
        var msg = Msg(
            messageId: null, plainBody: "p", htmlBody: Utf8("<p>h</p>"), codepage: 65001,
            transportHeaders: TransportBlock);

        MimeMessage m = new MimeReconstructor().Reconstruct(msg);
        string wire = Serialize(m);

        Assert.IsType<MultipartAlternative>(m.Body);
        Assert.DoesNotContain("STALE-BOGUS-BOUNDARY", wire);          // stale boundary dropped
        Assert.DoesNotContain("x-bogus", wire);                      // stale CTE dropped
        Assert.DoesNotContain("stale.txt", wire);                    // stale Content-Disposition dropped
        Assert.Contains("multipart/alternative", wire);              // fresh structural Content-Type
        Assert.Contains("MIME-Version: 1.0", wire);                  // regenerated, not the bogus 9.9
        Assert.DoesNotContain("MIME-Version: 9.9", wire);
    }

    [Fact]
    public void Reconstruct_TransportHeaders_CarryTraceAndThread_WhenDiscreteAbsent()
    {
        // No discrete Message-ID/In-Reply-To/References -> filled from the transport block; Received carried.
        var msg = Msg(messageId: null, inReplyTo: null, references: null, transportHeaders: TransportBlock);

        MimeMessage m = new MimeReconstructor().Reconstruct(msg);

        Assert.Equal("transport-id@example.com", m.MessageId);
        Assert.Equal("transport-parent@example.com", m.InReplyTo);
        Assert.Contains("transport-root@example.com", m.References);
        Assert.Contains(m.Headers, h => h.Id == HeaderId.Received);
        AssertNoMozillaHeaders(m);                                    // X-Mozilla-Status NOT carried
    }

    [Fact]
    public void Reconstruct_DiscreteProps_WinOverTransportHeaders()
    {
        // Discrete Message-ID is present -> the transport Message-ID must be ignored (conflict rule).
        var msg = Msg(messageId: "discrete-id@example.com", transportHeaders: TransportBlock);

        MimeMessage m = new MimeReconstructor().Reconstruct(msg);

        Assert.Equal("discrete-id@example.com", m.MessageId);
        Assert.Single(m.Headers, h => h.Id == HeaderId.MessageId);    // no duplicate Message-ID
    }

    [Fact]
    public void Reconstruct_TransportReceivedHeader_RoundTripsUnchanged()
    {
        const string received = "from mx1.example.com by mx2.example.com; Tue, 01 Jun 2021 12:00:00 +0000";
        var msg = Msg(transportHeaders: "Received: " + received + "\r\n");

        MimeMessage m = new MimeReconstructor().Reconstruct(msg);

        Header carried = Assert.Single(m.Headers, h => h.Id == HeaderId.Received);
        Assert.Equal(received, carried.Value);                       // Received value survives verbatim
    }

    // ---- stored internet headers -----------------------------------------------------------

    private static string[] HeaderLines(MimeMessage m) =>
        Serialize(m).Replace("\r\n", "\n").Split("\n\n")[0].Split('\n');

    private static string[] Fields(MimeMessage m) => m.Headers.Select(h => h.Field).ToArray();

    [Fact]
    public void StoredHeaders_AreExportedInOrder()
    {
        const string stored = "Return-Path: <bounce@example.com>\r\nReceived: from a.example.com\r\n\tby b.example.com; Tue, 01 Jun 2021 12:00:00 +0000\r\n" +
            "DKIM-Signature: v=1; a=rsa-sha256;\r\n  b=abc\r\n def\r\nX-Repeated: one\r\nFrom: sender@example.com\r\nX-repeated: two\r\n" +
            "Subject: Subject\r\nX-Empty:\r\nMIME-Version: 1.0\r\nContent-Type: text/plain\r\nContent-Language: da-DK\r\nContent-Length: 12\r\nX-Last: end\r\n";
        var m = NewReconstructor(out var warnings).Reconstruct(Msg(date: null, transportHeaders: stored));
        Assert.Equal(new[] { "Return-Path", "Received", "DKIM-Signature", "X-Repeated", "From", "X-repeated", "Subject", "X-Empty", "Content-Language", "X-Last" },
            Fields(m).Where(f => f != "MIME-Version"));
        string wire = Serialize(m).Replace("\r\n", "\n");
        Assert.Contains("Received: from a.example.com\n\tby b.example.com; Tue, 01 Jun 2021 12:00:00 +0000\n", wire);
        Assert.Contains("DKIM-Signature: v=1; a=rsa-sha256;\n  b=abc\n def\n", wire);
        Assert.Contains("\nContent-Language: da-DK\n", wire);
        Assert.DoesNotContain("Content-Length", wire);   // counts the bytes of the old body
        Assert.Single(HeaderLines(m), l => l.StartsWith("Content-Type:", StringComparison.Ordinal));
        Assert.Empty(warnings);
    }

    [Fact]
    public void StoredHeaders_NonAsciiText_IsKept()
    {
        var m = new MimeReconstructor().Reconstruct(Msg(transportHeaders: "Organization: Blåbær ApS\r\n"));
        Assert.Contains("Organization: Blåbær ApS", HeaderLines(m));
    }

    [Fact]
    public void FieldsFromProperties_KeepTheStoredPlaceAndSpelling()
    {
        var m = new MimeReconstructor().Reconstruct(Msg(messageId: "<a@example.com>",
            recipients: new[] { Rcpt("bcc@example.com", PstRecipientKind.Bcc) },
            transportHeaders: "Bcc: old@example.com\r\nMessage-ID: <a@example.com>\r\nSUBJECT: x\r\nX-Last: 1\r\n"));
        Assert.Equal(new[] { "Bcc", "Message-ID", "SUBJECT", "X-Last" }, Fields(m).Take(4));
        Assert.DoesNotContain("old@example.com", Serialize(m));
    }

    [Fact]
    public void LargeReceivedBlock_Survives()
    {
        // One header of 20 KB in a block of more than 26 KB. The library's own parser rejects the whole block.
        string big = "Received: from a.example.com" + string.Concat(Enumerable.Range(0, 400).Select(i => $"\r\n\t(hop {i:0000} abcdefghijklmnopqrstuvwxyz 0123456789)"));
        string many = string.Concat(Enumerable.Range(0, 80).Select(i => $"Received: from h{i}.example.com by mx.example.com with a long description of it all\r\n"));
        string stored = many + big + "\r\nX-After: here\r\n";
        Assert.True(stored.Length > 26_000 && big.Length > 16_384);
        var m = NewReconstructor(out var warnings).Reconstruct(Msg(transportHeaders: stored));
        Assert.Equal(81, m.Headers.Count(h => h.Id == HeaderId.Received));
        Assert.Contains(big, Serialize(m).ReplaceLineEndings("\r\n"));
        Assert.Equal("here", m.Headers["X-After"]);
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("Microsoft Mail Internet Headers Version 2.0\r\n", false, false, false)]   // Outlook's own first line
    [InlineData("this is not a header\r\n", false, true, false)]       // the fields of Thunderbird stand before it in the file
    [InlineData("this is not a header\r\n", true, false, true)]
    public void StoredHeaders_ExtraLine_DoesNotLoseTheRest(string line, bool attached, bool kept, bool reported)
    {
        var m = NewReconstructor(out var warnings).Reconstruct(Msg(transportHeaders: line + "X-Kept: yes\r\n") with { IsAttached = attached });
        Assert.Equal("yes", m.Headers["X-Kept"]);
        Assert.Equal(kept, m.Headers.Any(h => h.Field == line));
        Assert.Equal(reported, warnings.Count > 0);
        Assert.DoesNotContain(warnings, w => w.Contains("this is not"));
    }

    [Fact]
    public void StoredBcc_IsNeverExported()
    {
        var m = new MimeReconstructor().Reconstruct(Msg(transportHeaders:
            "To: open@example.com\r\nBcc: hidden@example.com\r\nResent-Bcc: hidden@example.com\r\nX-Kept: yes\r\n"));
        Assert.DoesNotContain("hidden@example.com", Serialize(m));
        Assert.True(m.Headers.Contains("X-Kept"));
    }

    [Fact]
    public void ResentMessage_StaleRecipientsNotExported()
    {
        var m = new MimeReconstructor().Reconstruct(Msg(recipients: new[] { Rcpt("new@example.com", PstRecipientKind.To) }, transportHeaders:
            "To: old@example.com\r\nResent-To: again@example.com\r\nResent-Bcc: hidden@example.com\r\nTo: older@example.com\r\nBcc: hidden@example.com\r\n"));
        Assert.Equal("new@example.com", Assert.Single(m.To.Mailboxes).Address);
        string wire = Serialize(m);
        Assert.DoesNotContain("old", wire);
        Assert.DoesNotContain("hidden", wire);
        Assert.Equal("again@example.com", m.Headers["Resent-To"]);   // part of the record of how the mail travelled
    }

    [Theory]
    [InlineData(PstRecipientKind.To, "Cc")]
    [InlineData(PstRecipientKind.Bcc, "To")]
    public void RoleWithoutRecipientsInThePst_IsNotFilledFromStoredHeaders(PstRecipientKind kind, string storedRole)
    {
        var m = NewReconstructor(out var warnings).Reconstruct(Msg(recipients: new[] { Rcpt("new@example.com", kind) },
            transportHeaders: $"{storedRole}: stale@example.com\r\n"));
        Assert.DoesNotContain("stale", Serialize(m));
        Assert.DoesNotContain("stale", Assert.Single(warnings));
    }

    [Theory]
    [InlineData("\"open", 1)]
    [InlineData("undisclosed-recipients:;", 0)]   // names nobody, so nothing is missing
    public void UnusedStoredRole_IsReportedUnlessItNamesNobody(string stored, int expected)
    {
        NewReconstructor(out var warnings).Reconstruct(Msg(recipients: new[] { Rcpt("new@example.com", PstRecipientKind.Cc) }, transportHeaders: $"To: {stored}\r\n"));
        Assert.Equal(expected, warnings.Count);
    }

    [Fact]
    public void BlankLineAfterOutlooksFirstLine_DoesNotLoseTheHeaders()
    {
        var m = new MimeReconstructor().Reconstruct(Msg(transportHeaders: "Microsoft Mail Internet Headers Version 2.0\r\n\r\nX-Kept: yes\r\n"));
        Assert.Equal("yes", m.Headers["X-Kept"]);
    }

    [Theory]
    [InlineData("Sam", 1)]
    [InlineData("Mona", 1)]   // perhaps the same person, but the PST does not say so
    public void SenderKnownOnlyByDirectoryName_IsReported(string name, int expected)
    {
        NewReconstructor(out var warnings).Reconstruct(Msg(from: "mona@example.com", fromName: "Mona") with { SenderAddress = "/O=X/CN=1", SenderName = name });
        Assert.Equal(expected, warnings.Count);
    }

    /// <summary>The place in the directory of Exchange is all that the PST has of this person, so it is the name.</summary>
    [Fact]
    public void AuthorWithOnlyADirectoryName_IsShownByIt()
    {
        var (mail, codes) = Rebuild(Msg(from: null) with { FromName = null, SenderAddress = "/O=X/CN=1", FallbackSender = "/O=X/CN=1" });
        Assert.Equal([("/O=X/CN=1", "")], People(mail, HeaderId.From));
        Assert.False(mail.Headers.Contains(HeaderId.Sender));
        Assert.Equal(["address-not-in-source"], codes);
    }

    [Fact]
    public void EditedSubject_WinsOverStoredHeader()
    {
        var m = new MimeReconstructor().Reconstruct(Msg(subject: "Edited", transportHeaders: "Subject: Original\r\nX-Kept: yes\r\n"));
        Assert.Equal("Edited", m.Subject);
        Assert.DoesNotContain("Original", Serialize(m));
    }

    [Theory]
    [InlineData("  Budget   2024 \tfinal  ")]
    [InlineData("Trailing ")]
    [InlineData("Blåbær  with   spaces and a line that is long enough to be folded somewhere in the middle of it  ")]
    [InlineData("=?utf-8?Q?not_encoded?=")]
    public void EditedSubjectWhitespace_Wins(string subject)
    {
        var m = new MimeReconstructor().Reconstruct(Msg(subject: subject, transportHeaders: "Subject: Budget 2024 final\r\n"));
        // Header.Value trims the decoded text, so decode the bytes that are written.
        byte[] raw = m.Headers.Single(h => h.Id == HeaderId.Subject).RawValue;
        Assert.Equal(subject, MimeKit.Utils.Rfc2047.DecodeText(raw.AsSpan(1).TrimEnd("\r\n"u8).ToArray()));
        Assert.All(System.Text.Encoding.ASCII.GetString(raw).Split('\n'), l => Assert.True(l.TrimEnd('\r').Length <= 78));
    }

    [Fact]
    public void RemovedSecondFrom_StaysRemoved_AndIsReported()
    {
        var m = NewReconstructor(out var warnings).Reconstruct(
            Msg(from: "a@example.com", transportHeaders: "From: a@example.com, b@example.com\r\n"));
        Assert.Equal("a@example.com", Assert.Single(m.From.Mailboxes).Address);
        Assert.DoesNotContain("b@example.com", Serialize(m));
        Assert.Single(warnings);
        Assert.DoesNotContain(warnings, w => w.Contains("example.com"));
    }

    [Fact]
    public void Sender_IsWrittenOnlyWhenItDiffersFromFrom()
    {
        var m = new MimeReconstructor().Reconstruct(Msg(from: "mona@example.com") with { SenderAddress = "sam@example.com", SenderName = "Sam" });
        Assert.Equal("sam@example.com", m.Sender?.Address);
        Assert.Equal("Sam", m.Sender?.Name);
        m = new MimeReconstructor().Reconstruct(Msg(from: "mona@example.com") with { SenderAddress = "MONA@example.com" });
        Assert.False(m.Headers.Contains(HeaderId.Sender));
    }

    // Nobody can read the lost value back from the export, so this is more than a limitation of mbox.
    [Fact]
    public void AuthorsAndSendersThatCannotBeVerified_MakeTheExportIncomplete()
    {
        PstMailMessage[] messages =
        {
            Msg(from: "a@example.com", transportHeaders: "From: a@example.com, b@example.com\r\n"),
            Msg(from: "a@example.com") with { SenderAddress = "/o=Example/cn=Sam", SenderName = "" },
        };
        foreach (PstMailMessage message in messages)
        {
            var issues = new List<(string Code, IssueOrigin Origin)>();
            new MimeReconstructor(ExportIssues.Sink<string>((_, code, origin) => issues.Add((code, origin)))).Reconstruct(message);
            Assert.Equal(IssueOrigin.Converter, Assert.Single(issues).Origin);
        }
    }

    // The library does not read a person without an address back.
    private static (string?, string)[] People(MimeMessage mail, HeaderId field) =>
        Mail2Pst.Core.Parsing.Mime.AddressField.Mailboxes(mail, field).Select(p => (p.Name, p.Address)).ToArray();

    private static (MimeMessage Mail, string[] Codes) Rebuild(PstMailMessage message)
    {
        var codes = new List<string>();
        MimeMessage mail = new MimeReconstructor(ExportIssues.Sink<string>((_, code, _) => codes.Add(code))).Reconstruct(message);
        return (mail, codes.ToArray());
    }

    // The user may have removed everyone from a mail before sending it again.
    [Theory]
    [InlineData("To: old@example.com\r\n", "stored-value-unverified")]
    [InlineData("Cc: old@example.com\r\n", "stored-value-unverified")]
    [InlineData("To: undisclosed-recipients:;\r\n", null)]
    public void StoredRecipientsOfAMailWithoutAny_AreReported(string headers, string? code) =>
        Assert.Equal(code is null ? [] : new[] { code }, Rebuild(Msg(transportHeaders: headers)).Codes);

    [Fact]
    public void StoredSenderOfSomeoneElse_IsNotUsed()
    {
        PstMailMessage message = Msg(from: "mona@example.com", fromName: "Mona", transportHeaders: "Sender: Old <old@example.com>\r\n") with
            { SenderAddress = "/O=X/CN=1", SenderName = "New Secretary" };
        var (mail, codes) = Rebuild(message);
        Assert.Equal(("New Secretary", ""), Assert.Single(People(mail, HeaderId.Sender)));
        Assert.Contains("\nX-ContinuMail-Stored-Sender: Old <old@example.com>\r\n", "\n" + Serialize(mail));
        Assert.Equal(new[] { "address-not-in-source", "sender-line-kept" }, codes);
        // A name that is not there is no agreement.
        (mail, codes) = Rebuild(message with { SenderName = "", TransportHeaders = "Sender: old@example.com\r\n" });
        Assert.Null(mail.Sender);
        Assert.Equal(new[] { "sender-omitted", "sender-line-kept" }, codes);
        // Two people can have one name.
        (mail, codes) = Rebuild(message with { SenderName = "old" });
        Assert.Equal(("old", ""), Assert.Single(People(mail, HeaderId.Sender)));
        Assert.Equal(new[] { "address-not-in-source", "sender-line-kept" }, codes);
    }

    /// <summary>"Sent by a service, on behalf of Mona": Exchange shows only Mona. The line of the service stays as it was written, for people and not for programs.</summary>
    [Theory]
    [InlineData("mona@example.com", null)]
    [InlineData("sam@example.com", "sam@example.com")]
    public void StoredSenderThatOutlookDoesNotShow_StaysUnderAnotherName(string sender, string? written)
    {
        const string line = " =?utf-8?q?Tj=C3=A6nesten?=\r\n <service@example.com>\r\n";
        var issues = new List<(string Code, IssueOrigin Origin)>();
        MimeMessage mail = new MimeReconstructor(ExportIssues.Sink<string>((_, code, origin) => issues.Add((code, origin)))).Reconstruct(
            Msg(from: "mona@example.com", fromName: "Mona", transportHeaders: "From: Mona <mona@example.com>\r\nSender:" + line + "X-Last: a\r\n") with { SenderAddress = sender, SenderName = "x" });
        Assert.Equal(written, mail.Sender?.Address);
        Assert.Equal("mona@example.com", mail.From.Mailboxes.Single().Address);
        Assert.Equal(line, System.Text.Encoding.ASCII.GetString(mail.Headers.Single(h => h.Field == "X-ContinuMail-Stored-Sender").RawValue));
        Assert.Equal([("sender-line-kept", IssueOrigin.Notice)], issues);
    }

    [Fact]
    public void StoredAuthorUnderAnotherName_IsReported()
    {
        PstMailMessage message = Msg(from: null, fromName: "New Boss", transportHeaders: "From: Old <old@example.com>\r\n");
        foreach (string name in new[] { "New Boss", "Old" })
        {
            var (mail, codes) = Rebuild(message with { FromName = name });
            Assert.Equal((name, ""), Assert.Single(People(mail, HeaderId.From)));
            Assert.Equal(new[] { "address-not-in-source", "stored-value-unverified" }, codes);
        }
    }

    // Seconds differ between servers. A month does not.
    [Theory]
    [InlineData(40, false)]
    [InlineData(5_000_000, true)]
    public void DeliveryTimeThatNoReceivedFieldHas_IsWritten(int seconds, bool written)
    {
        var received = new DateTimeOffset(2024, 1, 1, 10, 0, 0, TimeSpan.Zero);
        var (mail, codes) = Rebuild(Msg(date: received, transportHeaders: "Received: from a.example.com; Mon, 1 Jan 2024 10:00:00 +0000\r\n") with
            { DeliveryTime = received.AddSeconds(seconds) });
        Assert.Equal(written, mail.Headers.Contains(HeaderId.DeliveryDate));
        Assert.Empty(codes);
    }

    // The PST has the current time. Stored: seconds from the PST time.
    [Theory]
    [InlineData(0, true, false)]
    [InlineData(0, false, false)]
    [InlineData(-5_000_000, true, true)]
    [InlineData(-5_000_000, false, true)]
    [InlineData(-30, false, true)]
    public void StoredDeliveryDate_YieldsToThePst(int stored, bool hop, bool reported)
    {
        var delivered = new DateTimeOffset(2024, 3, 1, 10, 0, 0, TimeSpan.Zero);
        string headers = (hop ? "Received: from a.example.com; Mon, 1 Jan 2024 10:00:00 +0000\r\n" : "") + $"Delivery-Date: {delivered.AddSeconds(stored):r}\r\n";
        var (mail, codes) = Rebuild(Msg(date: delivered.AddDays(-90), transportHeaders: headers) with { DeliveryTime = delivered });
        Assert.True(MimeKit.Utils.DateUtils.TryParse(Assert.Single(mail.Headers, h => h.Id == HeaderId.DeliveryDate).Value, out var written));
        Assert.Equal(delivered, written);
        Assert.Equal(reported ? new[] { "stored-value-unverified" } : [], codes);
    }

    [Fact]
    public void SenderThatRepeatsTheAuthor_IsKeptWhenThePstAgrees()
    {
        var m = new MimeReconstructor().Reconstruct(Msg(from: "a@example.com", transportHeaders: "From: a@example.com\r\nSender: Anna <a@example.com>\r\n") with
            { SenderAddress = "a@example.com", SenderName = "Anna" });
        Assert.Equal("a@example.com", m.Sender?.Address);
        Assert.Equal("Anna", m.Sender?.Name);
    }

    [Fact]
    public void InReplyTo_WritesAllIds()
    {
        var m = new MimeReconstructor().Reconstruct(Msg(inReplyTo: "<a@example.com> <b@example.com>", transportHeaders: "In-Reply-To: <a@example.com>\r\n"));
        Assert.Equal("<a@example.com> <b@example.com>", Assert.Single(m.Headers, h => h.Id == HeaderId.InReplyTo).Value);
    }

    // ---- dates --------------------------------------------------------------------

    [Fact]
    public void SameInstant_KeepsOriginalOffset()
    {
        var m = new MimeReconstructor().Reconstruct(Msg(date: new DateTimeOffset(2024, 2, 11, 8, 15, 10, TimeSpan.Zero),
            transportHeaders: "Date: Sat, 10 Feb 2024 23:45:10 -0830 (synthetic zone)\r\n"));
        Assert.Contains("Date: Sat, 10 Feb 2024 23:45:10 -0830 (synthetic zone)", HeaderLines(m));
    }

    [Fact]
    public void EditedDate_Wins()
    {
        var edited = new DateTimeOffset(2024, 3, 1, 8, 0, 0, TimeSpan.Zero);
        var m = new MimeReconstructor().Reconstruct(Msg(date: edited, transportHeaders: "Date: Sat, 10 Feb 2024 23:45:10 -0830\r\n"));
        Assert.Equal(edited, m.Date);
        Assert.Single(m.Headers, h => h.Id == HeaderId.Date);
    }

    [Fact]
    public void NoDate_HasNoDateHeader() =>
        Assert.False(new MimeReconstructor().Reconstruct(Msg(transportHeaders: "X-Kept: yes\r\n")).Headers.Contains(HeaderId.Date));

    // ---- importance and sensitivity --------------------------------------------------------

    private static Dictionary<string, string> Marks(MimeMessage m) => m.Headers
        .Where(h => h.Field is "Importance" or "X-Priority" or "X-MSMail-Priority" or "Priority" or "Sensitivity").ToDictionary(h => h.Field, h => h.Value);

    [Theory]
    [InlineData(2, "high", "1")]
    [InlineData(0, "low", "5")]
    [InlineData(1, null, null)]
    [InlineData(null, null, null)]
    public void HighImportance_IsExported(int? importance, string? name, string? priority)
    {
        var marks = Marks(new MimeReconstructor().Reconstruct(Msg() with { Importance = importance }));
        Assert.Equal(name, marks.GetValueOrDefault("Importance"));
        Assert.Equal(priority, marks.GetValueOrDefault("X-Priority"));
    }

    [Fact]
    public void Importance_StoredWithTheSameMeaning_IsKeptAsItWas()
    {
        var marks = Marks(new MimeReconstructor().Reconstruct(Msg(transportHeaders: "X-Priority: 1 (Highest)\r\nX-MSMail-Priority: High\r\n") with { Importance = 2 }));
        Assert.Equal(new Dictionary<string, string> { ["X-Priority"] = "1 (Highest)", ["X-MSMail-Priority"] = "High" }, marks);
    }

    [Fact]
    public void Importance_ChangedInOutlook_ReplacesTheStoredFields()
    {
        const string high = "Importance: high\r\nX-Priority: 1\r\nX-MSMail-Priority: High\r\n";
        Assert.Empty(Marks(new MimeReconstructor().Reconstruct(Msg(transportHeaders: high) with { Importance = 1 })));
        Assert.Equal(new Dictionary<string, string> { ["Importance"] = "low", ["X-Priority"] = "5" },
            Marks(new MimeReconstructor().Reconstruct(Msg(transportHeaders: high) with { Importance = 0 })));
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(1, "Personal")]
    [InlineData(2, "Private")]
    [InlineData(3, "Company-Confidential")]
    public void Sensitivity_IsExported(int value, string? expected)
    {
        Assert.Equal(expected, Marks(new MimeReconstructor().Reconstruct(Msg() with { Sensitivity = value })).GetValueOrDefault("Sensitivity"));
        if (expected != null)
            Assert.Equal(expected.ToLowerInvariant(), Marks(new MimeReconstructor().Reconstruct(
                Msg(transportHeaders: $"Sensitivity: {expected.ToLowerInvariant()}\r\n") with { Sensitivity = value }))["Sensitivity"]);
    }

    // ---- bodies ----------------------------------------------------------------------------

    [Fact]
    public void EmptyPlainNextToHtml_IsNotWritten() =>
        Assert.True(Assert.IsType<TextPart>(new MimeReconstructor().Reconstruct(Msg(plainBody: "", htmlBody: Utf8("<p>x</p>"))).Body).IsHtml);

    [Fact]
    public void EmptyHtml_NeverHidesTheText() =>
        Assert.Equal("Visible", Assert.IsType<TextPart>(new MimeReconstructor().Reconstruct(Msg(plainBody: "Visible", htmlBody: Array.Empty<byte>())).Body).Text);
}
