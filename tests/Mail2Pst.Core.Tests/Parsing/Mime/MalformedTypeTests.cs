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
using MimeKit;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing.Mime;

/// <summary>What Thunderbird 162 shows for each of these types: as text, or as a file (checked on 24 December 2026).</summary>
public class MalformedTypeTests
{
    private static (MailMessage Mail, List<string> Codes) Map(string content)
    {
        var warnings = new ForwardWarnings();
        MimeMessage mime = MimeMessage.Load(new MemoryStream(Encoding.Latin1.GetBytes(
            "From: a@example.com\nTo: b@example.com\nSubject: s\nMIME-Version: 1.0\n" + content)));
        MailMessage mail = new MimeMessageMapper().Map(mime, new SourceReference(), warnings);
        MailInventory.Compare(mime, mail, warnings);
        return (mail, warnings.Classified().Select(w => w.Code).ToList());
    }

    public static TheoryData<string> Text() => new()
    {
        "text", "text; charset=iso-8859-1", "", "text/", "text/plain/x", "text/plain charset=iso-8859-1", "TEXT", "text;",
        ";charset=iso-8859-1", "text plain", "text/plain, charset=iso-8859-1",
        "text /plain; charset=iso-8859-1",
    };

    [Theory, MemberData(nameof(Text))]
    public void BodyOfAMalformedTextType_IsText(string type)
    {
        var (mail, codes) = Map($"Content-Type: {type}\nContent-Transfer-Encoding: 8bit\n\nr\u00f8d text\nline two\n");

        Assert.Equal("r\u00f8d text\nline two", mail.TextBody?.ReplaceLineEndings("\n").TrimEnd());
        Assert.Empty(mail.Attachments);
        Assert.DoesNotContain(codes, c => c is "part-omitted" or "part-added" or "content-changed");
    }

    [Theory, MemberData(nameof(Text))]
    public void PartOfAMalformedTextType_IsText(string type)
    {
        var (mail, codes) = Map("Content-Type: multipart/mixed; boundary=b\n\n--b\nContent-Type: text/plain\n\nfirst\n" +
            $"--b\nContent-Type: {type}\nContent-Transfer-Encoding: quoted-printable\n\nsecond =3D text\n--b--\n");

        Assert.Contains("first", mail.TextBody);
        Assert.Contains("second = text", mail.TextBody);
        Assert.Empty(mail.Attachments);
        Assert.Equal(type.StartsWith("text /") ? [] : ["content-type-malformed"], codes);       // the parser reads that one itself
    }

    [Fact]
    public void NamedPartOfAMalformedTextType_IsTheBodyOnlyWhenItIsTheOnlyText()
    {
        const string part = "Content-Type: text; charset=iso-8859-1; name=a.txt\nContent-Transfer-Encoding: 8bit\n\nr\u00f8d\n";
        var (alone, _) = Map(part);
        var (beside, _) = Map("Content-Type: multipart/mixed; boundary=b\n\n--b\nContent-Type: text/plain\n\nfirst\n--b\n" + part + "--b--\n");

        Assert.Equal("r\u00f8d", alone.TextBody?.TrimEnd());
        Assert.Empty(alone.Attachments);
        Assert.Equal("a.txt", Assert.Single(beside.Attachments).FileName);
    }

    [Fact]
    public void InvitationWithoutASemicolonInItsType_StaysAnInvitation()
    {
        var (mail, _) = Map("Content-Type: multipart/mixed; boundary=b\n\n--b\nContent-Type: text/plain\n\nfirst\n" +
            "--b\nContent-Type: text/calendar charset=utf-8\n\nBEGIN:VCALENDAR\nEND:VCALENDAR\n--b--\n");

        Assert.Equal("text/calendar", Assert.Single(mail.Attachments).MimeType);
        Assert.Equal("first", mail.TextBody?.TrimEnd());
    }

    [Theory]
    [InlineData("foo"), InlineData("/plain"), InlineData("plain/text"), InlineData("html"), InlineData("image"), InlineData("application"), InlineData("texture"), InlineData("\"text/plain\"")]
    public void AnyOtherMalformedType_IsAFile(string type)
    {
        var (mail, _) = Map($"Content-Type: {type}\n\ntext\n");

        Assert.Single(mail.Attachments);
        Assert.True(string.IsNullOrEmpty(mail.TextBody));
    }

    [Theory, InlineData("text"), InlineData("")]
    public void AttachedFileOfAMalformedType_StaysAFile(string type)
    {
        var (mail, _) = Map("Content-Type: multipart/mixed; boundary=b\n\n--b\nContent-Type: text/plain\n\nfirst\n" +
            $"--b\nContent-Type: {type}\nContent-Disposition: attachment; filename=\"notes.txt\"\n\nsecond\n--b--\n");

        Assert.Equal("notes.txt", Assert.Single(mail.Attachments).FileName);
        Assert.Equal("first", mail.TextBody?.TrimEnd());
    }
}
