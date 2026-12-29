// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Collections.Generic;
using System.Linq;
using System;

namespace Mail2Pst.Core.Reporting;

/// <summary><see cref="Unavailable"/>: Thunderbird knows of it, and it is not on this computer. Nothing went wrong in the conversion.
/// <see cref="Unsupported"/>: the other program has no place at all for such an item, so it was left out.</summary>
public enum IssueOrigin { Converter, Source, Destination, Notice, Unavailable, Unsupported }
/// <summary>From best to worst. <see cref="SourceIncomplete"/> is an incomplete result in which only mail is missing that is not on this
/// computer, or that is damaged, items that the other program has no place for, or one small detail of an item. The user may keep it.</summary>
public enum RunOutcome { Complete, CompleteWithLimitations, SourceDamaged, SourceIncomplete, Incomplete }

public sealed record FidelityIssue(string Code, IssueOrigin Origin, string ItemReference, string Message)
{
    public string SourceReference { get; internal init; } = "";
    /// <summary>How many items one issue stands for.</summary>
    public int Count { get; init; } = 1;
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

    /// <summary>The item is there and right but for this one detail, which the report names. The run is not complete, but the user may keep it.</summary>
    private static bool IsSmall(string code) => code is "original-not-kept" or "calendar-reminder-clock" or "calendar-reminder-twice" or "embedded-item-partial";

    public void RecordIssue(FidelityIssue issue) => RecordIssue(issue, "");

    protected internal void RecordIssue(FidelityIssue issue, string source)
    {
        var severity = issue.Origin switch
        {
            IssueOrigin.Notice => RunOutcome.Complete,
            IssueOrigin.Destination => RunOutcome.CompleteWithLimitations,
            IssueOrigin.Source => RunOutcome.SourceDamaged,
            IssueOrigin.Unavailable or IssueOrigin.Unsupported => RunOutcome.SourceIncomplete,
            IssueOrigin.Converter when IsSmall(issue.Code) => RunOutcome.SourceIncomplete,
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

    /// <summary>The folders of the outputs that the user may keep, although something is missing in them.</summary>
    public string[] AcceptablePartials => Partials.Where(p => p.State == Writing.StagedState.AwaitingAcceptance).Select(p => p.DirectoryPath).ToArray();

    /// <summary>Everything that the converter itself left out, changed or could not check.</summary>
    public int ConversionErrors => Issues.Where(i => i.Origin == IssueOrigin.Converter).Sum(i => i.Count);

    public IssueCount[] IssueSummary => Issues.GroupBy(i => (i.Code, i.Origin))
        .Select(g => new IssueCount(g.Key.Code, g.Key.Origin.ToString().ToLowerInvariant(), g.Sum(i => i.Count)))
        .ToArray();

    // Only generated ordinals may cross the report boundary. Never copy diagnostics into issues.
    internal static string SafeReference(string? reference)
    {
        const string prefix = "message #";
        return reference is not null && reference.StartsWith(prefix, StringComparison.Ordinal)
            && reference.Length > prefix.Length && !reference.AsSpan(prefix.Length).ContainsAnyExceptInRange('0', '9')
            ? reference : "";
    }

    protected sealed record ReportIssue(string Code, string Origin, string ItemReference, string SourceReference,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? Count);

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
            text.AppendLine($"  [{(issue.SourceReference.Length == 0 ? "" : issue.SourceReference + ", ")}{issue.ItemReference}] {issue.Code}{(issue.Count > 1 ? $" ({issue.Count})" : "")}");
        return text.ToString();
    }

    protected ReportIssue[] SerializedIssues() =>
        _issues.ConvertAll(i => new ReportIssue(i.Code, i.Origin.ToString().ToLowerInvariant(), i.ItemReference, i.SourceReference, i.Count > 1 ? i.Count : null)).ToArray();
}
