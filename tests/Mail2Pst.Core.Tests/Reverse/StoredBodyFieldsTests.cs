// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using Mail2Pst.Core.Parsing.Mime;
using System;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Reverse;
using MimeKit;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

/// <summary>Outlook keeps what the header fields said about the body. It comes back when it is true for the body of now.</summary>
public class StoredBodyFieldsTests
{
    private const string Mixed = "MIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=\"m1\"\r\n";

    private static PstMailMessage Mail(string? headers, string? plain = "Text\r\n", string? html = null, params PstAttachment[] files) =>
        new("Subject", "anna@example.com", [], null, null, null, null, plain, html is null ? null : Encoding.UTF8.GetBytes(html), 65001, headers, false, false, false, [], files);

    private static PstAttachment File(string name, string type, string content = "%PDF") =>
        new(name, type, null, false, () => new MemoryStream(Encoding.Latin1.GetBytes(content)), content.Length);

    [Fact]
    public void FieldsOfAnotherMail_AreNotUsed()
    {
        Assert.Equal("text/html", StoredBodyFields.TypeOf("Content-Type: text/html\r\n")?.MimeType);
        Assert.Equal("text/ics", StoredBodyFields.TypeOf("Content-Type: text/ics \r\n")?.MimeType);
    }

    private static string Written(PstMailMessage mail)
    {
        using MimeMessage mime = new MimeReconstructor().Reconstruct(mail);
        using var bytes = new MemoryStream();
        mime.WriteTo(LineEnds.CrLf, bytes);
        return Encoding.Latin1.GetString(bytes.ToArray()).ReplaceLineEndings("\n");
    }

    [Fact]
    public void GroupHasItsOwnBoundaryAgain()
    {
        string mail = Written(Mail(Mixed, files: File("a.pdf", "application/pdf")));
        Assert.Contains("\nContent-Type: multipart/mixed; boundary=\"m1\"\n", mail);
        Assert.Equal(3, mail.Split("\n--m1").Length - 1);
    }

    // The text is written in pieces, so the line can begin in one of them and end in the next.
    [Fact]
    public void BoundaryIsFoundAtEveryPlaceOfALongText()
    {
        for (int before = 4080; before < 4110; before++)
            foreach (var (line, used) in new[] { ("--m1", true), ("-m1", false), ("x--m1", false), ("--m-m1", false), ("--m", false) })
                foreach (string end in new[] { "\r\n", "\n" })
                    Assert.Equal(!used, Written(Mail(Mixed, new string('a', before) + end + line + end + "more", files: File("a.pdf", "application/pdf"))).Contains("boundary=\"m1\""));
    }

    // RFC 2045 6.8: a line of text ends in CRLF, also inside base64.
    [Theory]
    [InlineData("utf-8")]
    [InlineData("iso-8859-1")]
    public void LinesInBase64_EndInCrLf(string charset)
    {
        string mail = Written(Mail($"MIME-Version: 1.0\r\nContent-Type: text/plain; charset={charset}\r\nContent-Transfer-Encoding: base64\r\n", "one\ntwo\r\nthree\n"));
        Assert.Equal("one\r\ntwo\r\nthree\r\n", Encoding.Latin1.GetString(Convert.FromBase64String(mail[(mail.IndexOf("\n\n", StringComparison.Ordinal) + 2)..].Trim())));
    }

    // Half a letter was replaced before, so it is a whole one here.
    [Theory]
    [InlineData("utf-8", "\u00E6\u20AC\U0001F600", true)]
    [InlineData("UTF8", "\u00E6", true)]
    [InlineData("utf-8", "\uFEFF\u00E6", true)]
    [InlineData("utf-8", "\u00E6\uD83D", true)]
    [InlineData("utf-8", "\uDE00\u00E6", true)]
    public void Utf8IsKeptForWholeLetters(string charset, string text, bool kept) =>
        Assert.Equal(kept, Written(Mail($"MIME-Version: 1.0\r\nContent-Type: text/plain; charset={charset}\r\nContent-Transfer-Encoding: base64\r\n", text)).Contains("base64"));

    // Whoever wrote the mail knew the boundary. Outlook gives the text without its encoding, so a line of it could begin a part.
    [Theory]
    [InlineData("Text\r\n--m1\r\nContent-Type: text/html\r\n\r\n<p>no</p>\r\n")]
    [InlineData("--m1--")]
    [InlineData("Text\r\n--m12\r\n")]
    public void BoundaryThatIsInTheText_IsNotUsed(string text)
    {
        string mail = Written(Mail(Mixed, text, files: File("a.pdf", "application/pdf")));
        Assert.DoesNotContain("boundary=\"m1\"", mail);
        using MimeMessage read = MimeMessage.Load(new MemoryStream(Encoding.Latin1.GetBytes(mail)));
        Assert.Equal(2, Assert.IsAssignableFrom<Multipart>(read.Body).Count);
    }

    [Fact]
    public void BoundaryInAnAttachedText_IsNotUsed() =>
        Assert.DoesNotContain("boundary=\"m1\"", Written(Mail(Mixed, files: File("status", "message/delivery-status", "A: b\r\n\r\n--m1--\r\n"))));

    [Theory]
    [InlineData("Content-Type: multipart/alternative; boundary=\"m1\"\r\n")]                                        // another kind of group
    [InlineData("Content-Type: multipart/mixed; boundary=\"m1\"; report-type=x\r\n")]                              // says something that is not so
    [InlineData("Content-Type: multipart/mixed; boundary=\"m1\"\r\nContent-Type: multipart/mixed; boundary=m2\r\n")]
    [InlineData("Content-Type: multipart/mixed\r\n")]
    public void FieldThatDoesNotFit_IsLeftOut(string field)
    {
        string mail = Written(Mail(field, files: File("a.pdf", "application/pdf")));
        Assert.Matches("\nContent-Type: multipart/mixed; boundary=\"=-[^\"]+\"\n", mail);
        Assert.Single(mail.Split("\n\n")[0].Split('\n'), l => l.StartsWith("Content-Type:"));
    }

    [Fact]
    public void TextIsInItsOldCharacterSetAndEncoding()
    {
        string mail = Written(Mail("Content-type: text/plain; charset=iso-8859-1\r\nContent-Transfer-Encoding: 8bit\r\nContent-Disposition: inline\r\nMIME-Version: 1.0\r\n", "Bl\u00E5b\u00E6r\r\n"));
        Assert.Contains("\nContent-type: text/plain; charset=iso-8859-1\nContent-Transfer-Encoding: 8bit\nContent-Disposition: inline\n\nBl\u00E5b\u00E6r\n", mail);
        Assert.Contains("\nContent-Type: text/plain; charset=utf-8\nContent-Transfer-Encoding: base64\n\nQmzDpWLDpnINCg==\n",
            Written(Mail("MIME-Version: 1.0\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: base64\r\n", "Bl\u00E5b\u00E6r\r\n")));
    }

    // The text of now has a letter that the old character set has not, or reads as another one.
    [Theory]
    [InlineData("iso-8859-1", "\u20AC 5\r\n")]
    [InlineData("iso-8859-1", "x\u0092y \u00E5\r\n")]
    [InlineData("us-ascii", "Bl\u00E5\r\n")]
    [InlineData("no-such-set", "Bl\u00E5\r\n")]
    public void TextThatDoesNotFit_IsUtf8(string charset, string text)
    {
        string mail = Written(Mail($"MIME-Version: 1.0\r\nContent-Type: text/plain; charset={charset}\r\nContent-Transfer-Encoding: 7bit\r\n", text));
        Assert.Contains("\nContent-Type: text/plain; charset=utf-8\n", mail);
        Assert.DoesNotContain("7bit", mail);
        Assert.EndsWith(Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n"))), mail);
    }

    [Fact]
    public void MailThatIsOneFile_HasNoEmptyTextBesideIt()
    {
        string mail = Written(Mail("MIME-Version: 1.0\r\nContent-Type: application/pdf; name=\"only.pdf\"\r\nContent-Transfer-Encoding: base64\r\nContent-Disposition: attachment; filename=\"only.pdf\"\r\n",
            null, files: File("only.pdf", "application/pdf")));
        Assert.EndsWith("\nContent-Type: application/pdf; name=\"only.pdf\"\nContent-Transfer-Encoding: base64\nContent-Disposition: attachment; filename=\"only.pdf\"\n\nJVBERg==\n", mail);
    }

    [Theory]
    [InlineData("application/pdf; name=\"only.pdf\"", "A text that was written later", "only.pdf", "application/pdf")]
    [InlineData("application/pdf; name=\"only.pdf\"", null, "other.pdf", "application/pdf")]
    [InlineData("application/pdf", null, "only.zip", "application/zip")]
    [InlineData("text/plain; charset=utf-8", null, "added.txt", "text/plain")]
    [InlineData("multipart/mixed; boundary=m1", null, "only.pdf", "application/pdf")]
    public void FileOfAnotherMail_StaysAnAttachment(string type, string? text, string name, string fileType) =>
        Assert.Contains("\nContent-Type: multipart/mixed; ", Written(Mail($"MIME-Version: 1.0\r\nContent-Type: {type}\r\n", text, files: File(name, fileType))));

    // Only this form is an encrypted mail for a mail program. Outlook has it as two files.
    [Fact]
    public void EncryptedMailIsOneAgain()
    {
        string field = "Content-Type: multipart/encrypted; protocol=\"application/pgp-encrypted\";\r\n boundary=\"e1\"\r\n";
        PstAttachment version = File("version.dat", "application/pgp-encrypted", "Version: 1\r\n"), data = File("encrypted.asc", "application/octet-stream", "-----BEGIN PGP MESSAGE-----\r\n");
        using MimeMessage mime = new MimeReconstructor().Reconstruct(Mail("MIME-Version: 1.0\r\n" + field, null, files: [version, data]));
        var group = Assert.IsAssignableFrom<Multipart>(mime.Body);
        Assert.Equal("multipart/encrypted", group.ContentType.MimeType);
        Assert.Equal("e1", group.Boundary);
        Assert.Equal(["application/pgp-encrypted", "application/octet-stream"], group.Select(p => p.ContentType.MimeType));
        Assert.Contains("\n" + field.ReplaceLineEndings("\n"), Written(Mail("MIME-Version: 1.0\r\n" + field, null, files: [version, data])));

        foreach (PstMailMessage changed in new[] { Mail(field, "Text", files: [version, data]), Mail(field, null, files: [data, version]), Mail(field, null, files: [version, data, data]) })
            Assert.Contains("multipart/mixed", Written(changed));
    }

    [Fact]
    public void EmptyHtmlIsStillHtml()
    {
        Assert.Contains("\nContent-Type: text/html; charset=utf-8\n\n", Written(Mail("MIME-Version: 1.0\r\nContent-Type: text/html; charset=utf-8\r\n", null)));
        Assert.Contains("text/plain", Written(Mail(null, null)));
    }

    // Outlook keeps the best one of several texts. It is still a mail with a choice of texts, and only a group keeps the end of the text.
    [Fact]
    public void LastOfSeveralTexts_IsStillInItsGroup()
    {
        string field = "Content-Type: multipart/alternative; boundary=\"a1\"\r\n";
        Assert.EndsWith("\n" + field.ReplaceLineEndings("\n") + "\n--a1\nContent-Type: text/html; charset=utf-8\n\n<p>x</p>\n--a1--\n", Written(Mail("MIME-Version: 1.0\r\n" + field, null, "<p>x</p>")));
        Assert.DoesNotContain("multipart", Written(Mail("MIME-Version: 1.0\r\n" + field, "x")));        // nobody knows whether this is the text that came
        Assert.DoesNotContain("multipart", Written(Mail("MIME-Version: 1.0\r\nContent-Type: text/html\r\n", null, "<p>x</p>")));
    }

    // Plain ASCII text needs no field that says so.
    [Fact]
    public void FieldsThatTheMailDidNotHave_AreNotAdded()
    {
        Assert.DoesNotContain("MIME-Version", Written(Mail("X-A: b\r\nContent-Type: text/plain; charset=utf-8\r\n")));
        Assert.DoesNotContain("Content-Type", Written(Mail("X-A: b\r\n")));
        Assert.Contains("MIME-Version", Written(Mail("X-A: b\r\n", "Bl\u00E5")));
        Assert.Contains("MIME-Version", Written(Mail("X-A: b\r\n", files: File("a.pdf", "application/pdf"))));
        Assert.Contains("MIME-Version", Written(Mail(null)));
    }
}
