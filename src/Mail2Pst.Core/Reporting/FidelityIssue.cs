// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Collections.Generic;
using System.Linq;
using System;

namespace Mail2Pst.Core.Reporting;

public enum IssueOrigin { Converter, Source, Destination, Notice }
public enum RunOutcome { Complete, CompleteWithLimitations, SourceDamaged, Incomplete }

public sealed record FidelityIssue(string Code, IssueOrigin Origin, string ItemReference, string Message)
{
    public string SourceReference { get; internal init; } = "";
}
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

    private sealed class Source(int number, string name)
    {
        public string Reference { get; } = $"source #{number}";
        public string Name { get; } = name;
        public bool Used { get; set; }
    }

    private readonly Dictionary<string, Source> _sources = new(StringComparer.Ordinal);

    /// <summary>Registers a source in input order, with the folder name that lets the user find it again.
    /// Only sources with an issue are listed in the report. The first name given to a key stays.</summary>
    internal void NameSource(string key, string name)
    {
        lock (ReportLock)
            _sources.TryAdd(key, new Source(_sources.Count + 1, HideAddresses(name)));
    }

    internal static string HideAddresses(string name) =>
        System.Text.RegularExpressions.Regex.Replace(name, @"[^\s/@]+@[^\s/@]+", "[address]");

    // An empty key means the source is unknown. Say nothing rather than invent one.
    protected string SourceId(string key)
    {
        if (key.Length == 0) return "";
        lock (ReportLock)
        {
            if (!_sources.TryGetValue(key, out var source))
                _sources[key] = source = new Source(_sources.Count + 1, "");
            source.Used = true;
            return source.Reference;
        }
    }

    public void RecordIssue(FidelityIssue issue) => RecordIssue(issue, "");

    protected void RecordIssue(FidelityIssue issue, string source)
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
            var item = SafeReference(issue.ItemReference);
            _issues.Add(issue with
            {
                SourceReference = SourceId(source),
                ItemReference = item.Length == 0 ? $"occurrence #{_issues.Count + 1}" : item,
                Message = issue.Code
            });
            if (severity > _outcome) _outcome = severity;
            int output = CurrentOutput ?? AllOutputs;
            if (severity > _outcomes.GetValueOrDefault(output)) _outcomes[output] = severity;
        }
    }

    // An issue belongs to the output being prepared or written. Without one it concerns them all.
    private const int AllOutputs = -1;
    private readonly Dictionary<int, RunOutcome> _outcomes = new();
    internal int? CurrentOutput { get; set; }

    internal RunOutcome OutcomeOf(int output)
    {
        lock (ReportLock)
            return (RunOutcome)Math.Max((int)_outcomes.GetValueOrDefault(output), (int)_outcomes.GetValueOrDefault(AllOutputs));
    }

    private readonly List<Writing.StagedOutput> _partials = new();
    internal IReadOnlyList<Writing.StagedOutput> Partials { get { lock (ReportLock) return _partials.ToArray(); } }
    internal void AddPartial(Writing.StagedOutput staged) { lock (ReportLock) _partials.Add(staged); }

    protected sealed record ReportPartial(string Folder, string State);

    protected ReportPartial[] SerializedPartials() => _partials.ConvertAll(p => new ReportPartial(p.DirectoryPath,
        p.State == Writing.StagedState.AwaitingAcceptance ? "awaiting-acceptance" : "withheld")).ToArray();

    public IssueCount[] IssueSummary => Issues.GroupBy(i => (i.Code, i.Origin))
        .Select(g => new IssueCount(g.Key.Code, g.Key.Origin.ToString().ToLowerInvariant(), g.Count()))
        .ToArray();

    // Only generated ordinals may cross the report boundary. Never copy diagnostics into issues.
    internal static string SafeReference(string? reference)
    {
        const string prefix = "message #";
        return reference is not null && reference.StartsWith(prefix, StringComparison.Ordinal)
            && reference.Length > prefix.Length && !reference.AsSpan(prefix.Length).ContainsAnyExceptInRange('0', '9')
            ? reference : "";
    }

    protected sealed record ReportIssue(string Code, string Origin, string ItemReference, string SourceReference);

    protected sealed record ReportSource(string Reference, string Name);

    protected ReportSource[] SerializedSources() => _sources.Values
        .Where(s => s.Used && s.Name.Length > 0).Select(s => new ReportSource(s.Reference, s.Name)).ToArray();

    protected string IssueText()
    {
        var text = new System.Text.StringBuilder();
        foreach (var partial in SerializedPartials())
            text.AppendLine($"Not published ({partial.State}): {partial.Folder}");
        foreach (var source in SerializedSources())
            text.AppendLine($"  {source.Reference}: {source.Name}");
        foreach (var group in IssueSummary)
            text.AppendLine($"  {group.Code} ({group.Origin}): {group.Count}");
        foreach (var issue in _issues)
            text.AppendLine($"  [{(issue.SourceReference.Length == 0 ? "" : issue.SourceReference + ", ")}{issue.ItemReference}] {issue.Code}");
        return text.ToString();
    }

    protected ReportIssue[] SerializedIssues() =>
        _issues.ConvertAll(i => new ReportIssue(i.Code, i.Origin.ToString().ToLowerInvariant(), i.ItemReference, i.SourceReference)).ToArray();
}
