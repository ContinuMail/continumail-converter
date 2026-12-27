// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using MimeKit;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing.Mime;

/// <summary>A PST has no place for what the parts of a mail say about themselves. The note about the arrangement keeps it.</summary>
public class PartFieldsTests
{
    private const string Flowed = "Content-Type: text/plain; charset=utf-8; format=flowed\n\nA long line that goes on \nhere.\n";
    private const string File = "Content-Type: application/pdf; name=\"a.pdf\"; x-unix-mode=0644\n" +
        "Content-Disposition: attachment; filename=\"a.pdf\"; size=5;\n modification-date=\"Wed, 01 May 2024 08:00:00 GMT\"\n" +
        "Content-Transfer-Encoding: base64\nContent-Description: The offer\nX-Attachment-Id: f_abc\nContent-Language: da\n\naGVsbG8=\n";

    private static string Multi(string subtype, params string[] parts) =>
        $"Content-Type: multipart/{subtype}; boundary=\"b\"\n\n" + string.Concat(parts.Select(p => $"--b\n{p}")) + "--b--\n";

    private static (MailMessage Mail, List<string> Codes) Map(string content)
    {
        var warnings = new ForwardWarnings();
        MimeMessage mime = MimeMessage.Load(new MemoryStream(Encoding.Latin1.GetBytes("From: a@example.com\nMIME-Version: 1.0\n" + content)));
        MailMessage mail = new MimeMessageMapper().Map(mime, new SourceReference(), warnings);
        MailInventory.Compare(mime, mail, warnings);
        return (mail, warnings.Classified().Select(w => w.Code).ToList());
    }

    private static PstMailMessage Stored(MailMessage m) => new(null, "a@example.com", [], null, null, null, null, m.TextBody,
        m.HtmlBody is null ? null : Encoding.UTF8.GetBytes(m.HtmlBody), 65001, m.TransportHeaders, true, false, false, [],
        m.Attachments.Select(a => new PstAttachment(a.FileName, a.MimeType, a.ContentId, a.IsInline, () => new MemoryStream(a.Content.ReadAllBytes()), null)
            { ContentLocation = a.ContentLocation, Charset = a.Charset }).ToList()) { Layout = m.Layout };

    private static string Back(string content)
    {
        var (mail, codes) = Map(content);
        Assert.DoesNotContain("part-fields-omitted", codes);
        return Written(Stored(mail));
    }

    private static string Written(PstMailMessage stored)
    {
        using MimeMessage mime = new MimeReconstructor().Reconstruct(stored);
        using var stream = new MemoryStream();
        mime.WriteTo(LineEnds.CrLf, stream);
        return Encoding.Latin1.GetString(stream.ToArray()).Replace("\r\n", "\n").Replace("\n\t", " ").Replace("\n ", " ");
    }

    [Fact]
    public void FlowedText_StaysFlowed()
    {
        Assert.Contains("format=flowed", Back(Flowed));
        Assert.Contains("format=flowed", Back(Multi("mixed", Flowed, File)));
    }

    // With DelSp the text is stored in whole lines. Then it is not divided any more.
    [Fact]
    public void TextWithoutItsSoftBreaks_DoesNotSayThatItHasThem() =>
        Assert.DoesNotContain("flowed", Back(Flowed.Replace("flowed", "flowed; delsp=yes")));

    [Fact]
    public void WhatAFileSaysAboutItself_ComesBack()
    {
        string back = Back(Multi("mixed", Flowed, File));

        foreach (string part in new[] { "x-unix-mode=0644", "size=5", "modification-date=\"Wed, 01 May 2024 08:00:00 GMT\"", "Content-Description: The offer", "X-Attachment-Id: f_abc", "Content-Language: da" })
            Assert.Contains(part, back);
        Assert.Single(back.Split("Content-Disposition:").Skip(1));
    }

    [Fact]
    public void TextPart_KeepsItsFields()
    {
        string back = Back(Multi("alternative", Flowed, "Content-Type: text/html; charset=utf-8\nContent-ID: <h1@example.com>\nContent-Location: http://example.com/x\nContent-Description: rich\n\n<p>A</p>\n"));

        foreach (string part in new[] { "Content-ID: <h1@example.com>", "Content-Location: http://example.com/x", "Content-Description: rich" }) Assert.Contains(part, back);
    }

    [Fact]
    public void Calendar_KeepsItsMethodAndClass()
    {
        string back = Back(Multi("mixed", Flowed, "Content-Type: text/calendar; charset=utf-8; method=REQUEST; component=vevent\nContent-Class: urn:content-classes:calendarmessage\n\nBEGIN:VCALENDAR\nEND:VCALENDAR\n"));

        foreach (string part in new[] { "method=REQUEST", "component=vevent", "Content-Class: urn:content-classes:calendarmessage" }) Assert.Contains(part, back);
    }

    [Fact]
    public void Group_KeepsItsFieldsAndTheTextAroundItsParts()
    {
        string back = Back(Multi("mixed", Multi("related", "Content-Type: text/html\n\n<p>A</p>\n", File).Replace("b\"", "i\"; start=\"<x@example.com>\"\nContent-Description: inner").Replace("--b", "--i"), Flowed)
            .Replace("b\"\n\n", "b\"\n\nBefore the parts.\n") + "After the parts.\n");

        foreach (string part in new[] { "start=\"<x@example.com>\"", "Content-Description: inner", "Before the parts.", "After the parts." }) Assert.Contains(part, back);
    }

    [Fact]
    public void Bounce_StaysAReport()
    {
        string back = Back(Multi("report", Flowed, "Content-Type: message/delivery-status\n\nReporting-MTA: dns; example.com\n").Replace("multipart/report;", "multipart/report; report-type=delivery-status;"));

        Assert.Contains("multipart/report;", back);
        Assert.Contains("report-type=delivery-status", back);
    }

    // In Outlook they are files. The mail itself comes back whole.
    [Fact]
    public void PartsOfABounceForPrograms_ComeBack()
    {
        string bounce = Multi("report", Flowed, "Content-Type: message/delivery-status\n\nReporting-MTA: dns; example.com\n\nFinal-Recipient: rfc822; gone@example.com\n",
            "Content-Type: message/rfc822\n\nSubject: Returned\nMessage-ID: <r@example.com>\n\nold text\n");
        string back = Back(bounce);

        foreach (string part in new[] { "Content-Type: message/delivery-status\n", "Reporting-MTA: dns; example.com\n\nFinal-Recipient: rfc822; gone@example.com", "Content-Type: message/rfc822\n\nSubject: Returned\nMessage-ID: <r@example.com>\n\nold text" })
            Assert.Contains(part, back);
        Assert.Empty(Map(bounce).Codes);
    }

    // Thunderbird does not show such a line, and neither do we. It may be the text of a badly made part.
    [Fact]
    public void LineInTheHeaderOfAPartThatIsNoField_ComesBack() =>
        Assert.Contains("\nbar text\n", Back(Multi("mixed", Flowed, "Content-Type: text/plain\nbar text\n\nreal\n")));

    [Fact]
    public void AfterAnEditInOutlook_TheFieldsOfTheOldTextAreNotUsed()
    {
        PstMailMessage stored = Stored(Map(Flowed).Mail) with { PlainBody = "Edited \nin Outlook" };

        Assert.DoesNotContain("flowed", Written(stored));
    }

    // The export hides Outlook's own form of a mail behind the last part. That is no text of the mail, and it can be large.
    [Fact]
    public void OurOwnCopyBehindTheParts_IsNotStoredInTheNote()
    {
        var (mail, codes) = Map(Multi("mixed", Flowed, File) + OriginalFormat.Mark + "1\nAAAA\n");

        Assert.DoesNotContain(OriginalFormat.Mark, mail.Layout);
        Assert.DoesNotContain("part-fields-omitted", codes);
    }

    [Fact]
    public void MailWithNothingSpecial_GetsNoNote() =>
        Assert.Null(Map("Content-Type: text/plain; charset=utf-8\nContent-Transfer-Encoding: 8bit\n\ntext\n").Mail.Layout);

    [Fact]
    public void FieldsThatAreNotStored_AreReported()
    {
        var (mail, _) = Map(Multi("mixed", Flowed, File));
        mail.Layout = null;
        var warnings = new ForwardWarnings();
        MailInventory.Compare(MimeMessage.Load(new MemoryStream(Encoding.Latin1.GetBytes("From: a@example.com\nMIME-Version: 1.0\n" + Multi("mixed", Flowed, File)))), mail, warnings);

        Assert.Contains("part-fields-omitted", warnings.Classified().Select(w => w.Code));
    }
}
