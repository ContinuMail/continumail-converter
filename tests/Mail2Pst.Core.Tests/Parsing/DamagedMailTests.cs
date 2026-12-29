// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using System.Linq;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing;

public class DamagedMailTests
{
    private const string Multipart = "Content-Type: multipart/mixed; boundary=\"m\"\n\n--m\nContent-Type: text/plain\n\nHello\n";
    private const string File1 = "--m\nContent-Type: application/octet-stream; name=\"a.bin\"\nContent-Transfer-Encoding: base64\n\n";

    private static ParseResult Parse(string mail)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "From - Mon Jan 01 00:00:00 2024\nSubject: Secret\n" + mail);
            return Assert.Single(new MboxParser().Parse(path));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(Multipart + File1 + "QUJD\n")]                         // cut between two lines
    [InlineData(Multipart + File1 + "QUJDRA\n--m--\n")]                // cut inside a group of four
    [InlineData(Multipart + File1 + "QU!JD\n--m--\n")]
    [InlineData("Content-Type: multipart/mixed; boundary=\"m\"\n\n--other\n\nHello\n--other--\n")]
    [InlineData("Content-Type: multipart/mixed\n\n--m\n\nHello\n--m--\n")]
    [InlineData("Content-Transfer-Encoding: quoted-printable\n\nHello =ZZ\n")]
    [InlineData("Content-Type: multipart/mixed; boundary=\"m\"\n\n--m\nContent-Type: text/plain\nThe key is under the mat.\nShut the window.\n\nBye\n--m--\n")]   // no empty line before the text
    [InlineData("Content-Type: multipart/mixed; boundary=\"m\"\n\n--m\n\nHello\n--m--\n\n--m\nContent-Type: image/png; name=\"a.png\"\n\nx\n--m--\n")]      // a part behind the end
    [InlineData("Message-ID: <a@b>\nHello Bob: this is the text of the mail.\nSecond line.\n\n")]
    [InlineData("Content-Type: text/plain\nDear Bob: the offer ends on Friday.\n\nRest of the text.\n")]
    public void DamageInTheSource_IsReportedOnce(string mail)
    {
        ParseResult result = Parse(mail);
        ForwardWarning issue = Assert.Single(result.Warnings!.Classified());
        Assert.Equal("source-data-damaged", issue.Code);
        Assert.Equal(IssueOrigin.Source, issue.Origin);
        Assert.DoesNotContain("Secret", issue.Message);
        Assert.DoesNotContain("a.bin", issue.Message);
    }

    [Theory]
    [InlineData(Multipart + File1 + "QUJD\n--m--\n")]
    [InlineData(Multipart + File1 + "QUI=\n--m--\n")]
    [InlineData("Content-Transfer-Encoding: quoted-printable\n\nHello =41=\n!\n")]
    [InlineData("Content-Type: text/plain; charset=utf-8\n\nBl\u00e5b\u00e6r\n")]
    [InlineData("\nHello\n")]
    [InlineData(">From bo@example.com Mon Jan  5 10:15:00 2026\n\nHello\n")]
    [InlineData("X-Own Name: a\nSummary: c\n\nHello\n")]
    [InlineData("odd line\nX-After: c\n\nHello\n")]
    [InlineData("Odd-Name : b\n\nHello\n")]
    [InlineData("Content-Type: multipart/mixed; boundary=\"m\"\n\n--m\nContent-Type: text/plain\nX-Own : odd\nX-Attachment Id: a\nNote: text\n\nHello\n--m--\n")]
    public void HealthyMail_IsNotReported(string mail) => Assert.Empty(Parse(mail).Warnings ?? []);

    [Fact]
    public void LongLine_IsNotDamage() => Assert.Empty(Parse("\n" + new string('x', 5000) + "\n").Warnings ?? []);

    [Theory]
    [InlineData("Content-Type: multipart/mixed; boundary=\"m\"\n\n--other\n\nHello\n--other--\n")]
    [InlineData("Content-Type: multipart/mixed\n\n--other\n\nHello\n--other--\n")]
    public void GroupWithoutParts_KeepsItsTextVisible(string mail) =>
        Assert.Equal("--other\n\nHello\n--other--\n", Parse(mail).Message!.TextBody?.Replace("\r\n", "\n"));

    [Fact]
    public void Scan_ReportsTheSameDamage()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "From - Mon Jan 01 00:00:00 2024\nSubject: x\n" + Multipart + File1 + "QU!JD\n--m--\n");
            var scanned = Assert.Single(new MboxParser().ScanRange(path, 0, new FileInfo(path).Length, null).Messages);
            Assert.Single(scanned.Warnings);
            Assert.Equal(new MboxParser().Parse(path).Single().Warnings, scanned.Warnings);
        }
        finally { File.Delete(path); }
    }
}
