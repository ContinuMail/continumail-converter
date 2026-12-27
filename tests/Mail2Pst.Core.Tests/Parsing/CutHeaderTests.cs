// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing;

/// <summary>A full disk or a stopped copy can cut a folder off anywhere, also inside a header field.</summary>
public class CutHeaderTests : IDisposable
{
    private readonly string _file = Path.GetTempFileName();
    public void Dispose() => File.Delete(_file);

    private ParseResult[] Read(string text)
    {
        File.WriteAllBytes(_file, Encoding.Latin1.GetBytes("From - Mon Jan 01 00:00:00 2024\nFrom: Anna <anna@example.com>\nSubject: whole\n\nText\n\nFrom - Mon Jan 01 00:00:00 2024\n" + text));
        return new MboxParser(1024).Parse(_file).ToArray();
    }

    [Theory]
    [InlineData("Subject: m3 \u00E6bc", "m3 \u00E6bc")]
    [InlineData("Subject: m3 \u00E6bc\r", "m3 \u00E6bc")]
    [InlineData("Subject: =?utf-7?Q?m3_+AOY-bc?=", "m3 \u00E6bc")]
    public void TheSubject(string field, string subject)
    {
        ParseResult[] found = Read(field);
        Assert.Equal(["whole", subject], found.Select(m => m.Message!.Subject));
    }

    [Fact]
    public void TheAuthor() => Assert.Equal("J\u00F8rn", Read("From: J\u00F8rn <jo@example.com>")[1].Message!.From!.Name);

    [Theory]
    [InlineData("Subject: x\nContent-Type: application/pdf; name=\"\u00E6.pdf\"")]
    [InlineData("Subject: x\nContent-Type: application/pdf\nContent-Disposition: attachment; filename=\"\u00E6.pdf\"")]
    public void TheNameOfAFile(string fields)
    {
        ParseResult[] found = Read(fields);
        Assert.Equal(2, found.Length);
        Assert.Equal("\u00E6.pdf", Assert.Single(found[1].Message!.Attachments).FileName);
    }

    [Fact]
    public void AMailThatCannotBeTakenOver_CostsOnlyItself()
    {
        File.WriteAllText(_file, "From: Anna <anna@example.com>\nX-Gmail-Labels: private words\nSubject: secret\n\nText\n");
        var context = new MboxParser.FolderContext(() => throw new InvalidOperationException("private words"));
        ParseResult found = new MboxParser(1024).ParseFile(_file, new SourceReference { SourcePath = _file, Identifier = "one" }, context, out _);
        Assert.Null(found.Message);
        Assert.Equal("message-parse-failed", found.ErrorCode);
        Assert.DoesNotContain("private words", found.Error);
    }
}
