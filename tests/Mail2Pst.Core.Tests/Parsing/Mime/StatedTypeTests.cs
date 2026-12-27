// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Parsing.Mime;
using MimeKit;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing.Mime;

public class StatedTypeTests
{
    private static string Mail(string type) => $"From: a@example.com\nSubject: s\nMIME-Version: 1.0\nContent-Type: multipart/mixed; boundary=b\n\n--b\nContent-Type: text/plain\n\nHello\n" +
        $"--b\nContent-Type: {type}\nContent-Disposition: attachment; filename=\"r.pdf\"\nContent-Transfer-Encoding: base64\n\nAQID\n--b--\n";

    [Theory]
    [InlineData("report.pdf/octet-stream; name=\"r.pdf\"", "report.pdf/octet-stream")]
    [InlineData("report.pdf/octet-stream", "report.pdf/octet-stream")]
    [InlineData("report.pdf/octet-stream;\n name=\"r.pdf\"", "report.pdf/octet-stream")]
    [InlineData("report.pdf/octet-stream (made by \\) a (small) program); name=\"r.pdf\"", "report.pdf/octet-stream")]
    [InlineData("(a/b) report.pdf / octet-stream ; name=\"r.pdf\"", "report.pdf/octet-stream")]
    [InlineData("report.pdf/octet-stream (no end; name=\"r.pdf\"", "application/octet-stream", true)]
    [InlineData("application/x.pdf; name=\"r.pdf\"", "application/x.pdf")]
    [InlineData("application/octet-stream; name=\"a.b/c\"", "application/octet-stream")]
    [InlineData("a report.pdf/octet-stream", "application/octet-stream", true)]   // not a type
    [InlineData("report.pdf", "application/octet-stream", true)]
    public void Import_KeepsATypeWithADot(string field, string expected, bool isWrong = false)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "From - Sat Dec 26 10:00:00 2026\n" + Mail(field) + "\n", new UTF8Encoding(false));
            var result = Assert.Single(new MboxParser().Parse(path));
            Assert.Equal(expected, Assert.Single(result.Message!.Attachments).MimeType);
            if (isWrong) Assert.Contains("is not written as it must be", Assert.Single(result.Warnings).ToString()); else Assert.Empty(result.Warnings);
        }
        finally { File.Delete(path); }
    }

    /// <summary>A file with other bytes than the mail has was changed. It was not left out.</summary>
    [Fact]
    public void ChangedFileWithADot_IsNotCalledMissing()
    {
        using MimeMessage mime = MimeMessage.Load(new MemoryStream(Encoding.ASCII.GetBytes(Mail("report.pdf/octet-stream"))));
        var warnings = new System.Collections.Generic.List<string>();
        var mapped = new MimeMessageMapper().Map(mime, new(), warnings);
        MailInventory.Compare(mime, mapped, warnings);
        Assert.Empty(warnings);
        mapped.Attachments[0].Content = Mail2Pst.Core.Models.AttachmentContent.FromBytes([9]);
        MailInventory.Compare(mime, mapped, warnings);
        Assert.Contains("differ", Assert.Single(warnings));
    }
}
