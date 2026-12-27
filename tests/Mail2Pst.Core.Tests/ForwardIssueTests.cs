// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Xunit;

namespace Mail2Pst.Core.Tests;

public class ForwardIssueTests
{
    [Fact]
    public void HeaderLimitIsConverterFailure()
    {
        using var dir = new TemporaryDirectory();
        var config = new ConversionConfig
        {
            Outputs = [new OutputGroupConfig
            {
                Name = "Out",
                Sources = [new SourceConfig { Path = dir.Mail, Type = "mbox" }]
            }]
        };
        var report = new ConversionRunner().Run(config, dir.Root.FullName);
        Assert.Empty(report.Skipped);   // only the header field is left out
        Assert.Equal(1, report.ConvertedCount);
        var issue = Assert.Single(report.Issues);
        Assert.Equal("header-size-limit", issue.Code);
        Assert.Equal("message #1", issue.ItemReference);
        Assert.Equal(IssueOrigin.Converter, issue.Origin);
        Assert.Equal(4, report.ExitCode);
    }

    [Fact]
    public void MessageLimitHasDistinctCode()
    {
        using var dir = new TemporaryDirectory();
        var result = Assert.Single(new MboxParser(maxMessageBytes: 1024).Parse(dir.Mail));
        Assert.False(result.Success);
        Assert.Equal("message-size-limit", result.ErrorCode);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public DirectoryInfo Root { get; } = Directory.CreateTempSubdirectory();
        public string Mail => Path.Combine(Root.FullName, "Inbox.mbox");

        public TemporaryDirectory() => File.WriteAllText(Mail,
            "From test@example.org Sat Jan  1 00:00:00 2022\r\nStatus: RO\r\nFrom: test@example.org\r\nX-Long: " +
            new string('a', 17_000_000) + "\r\n\r\nBody\r\n");

        public void Dispose() => Root.Delete(true);
    }
}
