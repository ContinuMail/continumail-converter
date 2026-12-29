// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Xunit;

namespace Mail2Pst.Core.Tests.Reporting;

public class FidelityOutcomeTests
{
    [Theory]
    [InlineData(RunOutcome.Complete, 0)]
    [InlineData(RunOutcome.Complete, 0, IssueOrigin.Notice)]
    [InlineData(RunOutcome.CompleteWithLimitations, 0, IssueOrigin.Destination, IssueOrigin.Notice)]
    [InlineData(RunOutcome.SourceDamaged, 3, IssueOrigin.Source, IssueOrigin.Destination)]
    [InlineData(RunOutcome.Incomplete, 4, IssueOrigin.Converter, IssueOrigin.Source, IssueOrigin.Notice)]
    [InlineData(RunOutcome.Incomplete, 4, IssueOrigin.Source, IssueOrigin.Converter)]
    [InlineData(RunOutcome.SourceIncomplete, 4, IssueOrigin.Unavailable, IssueOrigin.Source, IssueOrigin.Destination)]
    [InlineData(RunOutcome.Incomplete, 4, IssueOrigin.Unavailable, IssueOrigin.Converter)]
    public void Outcome_IsWorstIssue(RunOutcome expected, int exit, params IssueOrigin[] origins)
    {
        var forward = new ConversionReport();
        var reverse = new ExportReport("out");
        foreach (var origin in origins)
        {
            var issue = new FidelityIssue("example", origin, "1", "detail");
            forward.RecordIssue(issue);
            reverse.RecordIssue(issue);
        }
        Assert.Equal((expected, exit), (forward.Outcome, forward.ExitCode));
        Assert.Equal((expected, exit), (reverse.Outcome, reverse.ExitCode));
        Assert.Equal(exit switch { 0 => expected == RunOutcome.Complete ? "complete" : "complete-with-limitations", 3 => "source-damaged", _ => "incomplete" }, forward.OutcomeName);
    }

    /// <summary>Nothing of an item is missing or wrong but one named detail, so the user can have the rest. Any other loss of ours still holds it back.</summary>
    [Theory]
    [InlineData("original-not-kept", RunOutcome.SourceIncomplete)]
    [InlineData("calendar-reminder-clock", RunOutcome.SourceIncomplete)]
    [InlineData("calendar-reminder-twice", RunOutcome.SourceIncomplete)]
    [InlineData("embedded-item-partial", RunOutcome.SourceIncomplete)]
    [InlineData("content-changed", RunOutcome.Incomplete)]
    public void ASmallLossOfOurs_MayBeKept(string code, RunOutcome expected)
    {
        var report = new ConversionReport();
        report.RecordIssue(new(code, IssueOrigin.Converter, "", ""));
        report.RecordIssue(new("source-data-damaged", IssueOrigin.Source, "", ""));
        Assert.Equal((expected, "incomplete", 4, 1), (report.Outcome, report.OutcomeName, report.ExitCode, report.ConversionErrors));

        report.RecordIssue(new("content-changed", IssueOrigin.Converter, "", ""));
        Assert.Equal(RunOutcome.Incomplete, report.Outcome);
    }

    [Fact]
    public void UnclassifiedWarning_IsIncomplete()
    {
        var report = new ConversionReport();
        report.RecordTaskWarning("unknown");
        Assert.Equal("unclassified", Assert.Single(report.Issues).Code);
        Assert.Equal(RunOutcome.Incomplete, report.Outcome);
    }

    [Fact]
    public void SkippedMessage_WithConfirmedCorruption_IsSourceDamaged()
    {
        var report = new ExportReport("out");
        report.RecordSkipped(new("Inbox", 1, "checksum"), "checksum-failed", IssueOrigin.Source);
        Assert.Equal(RunOutcome.SourceDamaged, report.Outcome);
    }

    [Fact]
    public void ParseFailure_OfUnknownCause_IsIncomplete()
    {
        var report = new ExportReport("out");
        report.RecordSkipped(new("Inbox", 1, "checksum"));
        Assert.Equal(RunOutcome.Incomplete, report.Outcome);
    }

    [Fact]
    public void OwnSizeLimit_IsIncomplete()
    {
        var report = new ConversionReport();
        report.RecordSkipped(new(), "too large", "header-limit");
        Assert.Equal(RunOutcome.Incomplete, report.Outcome);
    }

    [Fact]
    public void IssueJson_HasNoSubjectOrAddress()
    {
        var report = new ConversionReport();
        for (int i = 0; i < 2; i++)
            report.RecordIssue(new("parse-error", IssueOrigin.Converter, "user@example.com", "private subject"));
        Assert.Equal(new IssueCount("parse-error", "converter", 2), Assert.Single(report.IssueSummary));
        Assert.All(report.Issues, issue =>
        {
            Assert.StartsWith("occurrence #", issue.ItemReference);
            Assert.DoesNotContain("private subject", issue.Message);
        });
        Assert.Contains("parse-error", report.ToJson());
        Assert.DoesNotContain("private subject", report.ToJson());
        Assert.DoesNotContain("@", report.ToJson());
    }
    [Fact]
    public void Reports_NeverPersistRawDiagnostics()
    {
        var forward = new ConversionReport();
        forward.RecordAppointmentSkipped("secret.ics", "secret subject");
        forward.RecordWarning(new() { Identifier = "secret@example.com" }, "secret.pdf", "attachment-omitted");
        var reverse = new ExportReport("out");
        reverse.RecordWarning("secret subject", "body-omitted");
        reverse.RecordSkipped(new("secret@example.com", 3, "secret.pdf"));
        foreach (var text in new[] { forward.ToJson(), forward.ToSummary(), reverse.ToJson(), reverse.ToSummary() })
        {
            Assert.DoesNotContain("secret", text);
            Assert.Contains("omitted", text);
        }
    }

    [Fact]
    public void FirstMessageInEachSourceHasDistinctPrivateReferences()
    {
        var forward = new ConversionReport();
        var reverse = new ExportReport("out");
        foreach (var path in new[] { "secretA", "secretB" })
        {
            forward.RecordSkipped(new() { SourcePath = path, Identifier = "message #1" }, "secret");
            reverse.RecordSkipped(new(path, 0, "secret"));
        }
        foreach (var report in new FidelityReport[] { forward, reverse })
            report.RecordIssue(new("direct-loss", IssueOrigin.Converter, "secret", "secret"));
        foreach (var (json, text) in new[] { (forward.ToJson(), forward.ToSummary()), (reverse.ToJson(), reverse.ToSummary()) })
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var issues = doc.RootElement.GetProperty("issues");
            for (int i = 0; i < 2; i++)
            {
                Assert.Equal("message #1", issues[i].GetProperty("itemReference").GetString());
                Assert.Equal($"source #{i + 1}", issues[i].GetProperty("sourceReference").GetString());
                Assert.Contains($"source #{i + 1}", text);
            }
            Assert.Contains("direct-loss", text);
            Assert.Equal("", issues[2].GetProperty("sourceReference").GetString());   // no source known, none invented
            Assert.DoesNotContain("source #3", json + text);
            Assert.DoesNotContain("secret", json + text);
        }
    }
}
