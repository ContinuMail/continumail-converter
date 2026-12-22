// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Collections.Generic;
using System.Linq;
using System;

namespace Mail2Pst.Core.Reporting;

public enum IssueOrigin { Converter, Source, Destination, Notice }
public enum RunOutcome { Complete, CompleteWithLimitations, SourceDamaged, Incomplete }

public sealed record FidelityIssue(string Code, IssueOrigin Origin, string ItemReference, string Message);
public sealed record IssueCount(string Code, string Origin, int Count);

public abstract class FidelityReport
{
    protected readonly object ReportLock = new();
    private readonly List<FidelityIssue> _issues = new();
    private RunOutcome _outcome;

    public IReadOnlyList<FidelityIssue> Issues { get { lock (ReportLock) return _issues.ToArray(); } }
    public RunOutcome Outcome { get { lock (ReportLock) return _outcome; } }

    public string OutcomeName => Outcome switch
    {
        RunOutcome.Complete => "complete",
        RunOutcome.CompleteWithLimitations => "complete-with-limitations",
        RunOutcome.SourceDamaged => "source-damaged",
        _ => "incomplete"
    };

    public int ExitCode => Outcome switch
    {
        RunOutcome.Complete or RunOutcome.CompleteWithLimitations => 0,
        RunOutcome.SourceDamaged => 3,
        _ => 4
    };

    public void RecordIssue(FidelityIssue issue)
    {
        var severity = issue.Origin switch
        {
            IssueOrigin.Notice => RunOutcome.Complete,
            IssueOrigin.Destination => RunOutcome.CompleteWithLimitations,
            IssueOrigin.Source => RunOutcome.SourceDamaged,
            _ => RunOutcome.Incomplete
        };
        lock (ReportLock)
        {
            _issues.Add(issue with { ItemReference = SafeReference(issue.ItemReference), Message = issue.Code });
            if (severity > _outcome) _outcome = severity;
        }
    }

    public IssueCount[] IssueSummary => Issues.GroupBy(i => (i.Code, i.Origin))
        .Select(g => new IssueCount(g.Key.Code, g.Key.Origin.ToString().ToLowerInvariant(), g.Count()))
        .ToArray();

    // Only generated ordinals may cross the report boundary. Never copy diagnostics into issues.
    protected static string SafeReference(string? reference)
    {
        const string prefix = "message #";
        return reference is not null && reference.StartsWith(prefix, StringComparison.Ordinal)
            && reference.Length > prefix.Length && !reference.AsSpan(prefix.Length).ContainsAnyExceptInRange('0', '9')
            ? reference : "";
    }

    protected sealed record ReportIssue(string Code, string Origin, string ItemReference);

    protected ReportIssue[] SerializedIssues() =>
        _issues.ConvertAll(i => new ReportIssue(i.Code, i.Origin.ToString().ToLowerInvariant(), i.ItemReference)).ToArray();
}
