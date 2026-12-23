// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using Mail2Pst.Core.Reporting;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Mail2Pst.Core.Reverse;

/// <summary>One skipped message: which folder, its 0-based index in that folder (null when not applicable),
/// and why. Mirrors the forward <c>ConversionReport.Skipped</c>'s structured skip list.</summary>
public sealed record ExportSkip(string FolderPath, int? MessageIndex, string Reason);

/// <summary>
/// The report for a reverse (PST → Thunderbird) export. Unlike the forward <c>ConversionReport</c> (output
/// PST files, split parts, contact/task/appointment counters), the reverse export writes a folder TREE, so
/// this records the output root, the mbox files written, message/folder counts, structured per-message
/// <see cref="Skipped"/> entries, and the aggregated <see cref="Warnings"/> from the reader + reconstructor +
/// writer. Skips (a message that could not be read) are kept SEPARATE from warnings (lossy-but-recovered
/// reconstruction decisions), mirroring the forward report's Skipped/Warnings split.
/// </summary>
public sealed class ExportReport : FidelityReport
{
    private readonly List<(string Detail, string Code)> _warnings = new();
    private readonly List<(ExportSkip Detail, string Code, string Source)> _skipped = new();

    // The synchronous reader remains suspended at yield while the writer processes this row.
    internal string? CurrentFolder { get; set; }
    internal int? CurrentIndex { get; set; }

    /// <summary>Folders whose messages or subfolders could not be listed, so how much is missing is unknown.</summary>
    public int FoldersUnreadable { get; private set; }

    public ExportReport(string outputRoot) => OutputRoot = outputRoot;

    public string OutputRoot { get; }
    public int MessagesExported { get; private set; }
    public int FoldersWritten { get; private set; }
    public IReadOnlyList<string> MboxFiles { get; private set; } = Array.Empty<string>();
    /// <summary>Where the mail is when it was not published to <see cref="OutputRoot"/>.</summary>
    internal string? StagedIn { get; private set; }
    public TimeSpan Elapsed { get; private set; }

    public IReadOnlyList<string> Warnings { get { lock (ReportLock) return _warnings.Select(w => w.Detail).ToArray(); } }
    public int WarningCount { get { lock (ReportLock) return _warnings.Count; } }
    public IReadOnlyList<ExportSkip> Skipped { get { lock (ReportLock) return _skipped.Select(s => s.Detail).ToArray(); } }
    public int SkippedCount { get { lock (ReportLock) return _skipped.Count; } }

    /// <summary>The shared warning sink the runner injects into the reader, reconstructor, and writer.</summary>
    public void RecordWarning(string message) =>
        RecordWarning(message, "unclassified");

    public void RecordWarning(string message, string code, IssueOrigin origin = IssueOrigin.Converter)
    {
        lock (ReportLock)
        {
            _warnings.Add((message, code));
            if (code.StartsWith("folder-unreadable", StringComparison.Ordinal) ||
                code.StartsWith("folder-count-unreadable", StringComparison.Ordinal) ||
                code.StartsWith("subfolders-unreadable", StringComparison.Ordinal))
                FoldersUnreadable++;
            RecordIssue(new(code, origin, CurrentIndex is int i ? $"message #{i + 1}" : "", message), CurrentFolder ?? "");
        }
    }

    /// <summary>The structured skip sink the runner injects into the reader (per-message read failure).</summary>
    public void RecordSkipped(ExportSkip skip) =>
        RecordSkipped(skip, "unclassified");

    public void RecordSkipped(ExportSkip skip, string code, IssueOrigin origin = IssueOrigin.Converter)
    {
        lock (ReportLock)
        {
            _skipped.Add((skip, code, SourceId(CurrentFolder ?? skip.FolderPath)));
            RecordIssue(new(code, origin, skip.MessageIndex is int idx ? $"message #{idx + 1}" : "", skip.Reason), CurrentFolder ?? skip.FolderPath);
        }
    }

    /// <summary>Folds the writer's result and the run duration into the report. Called once by the runner.</summary>
    internal void Complete(MboxTreeWriteResult result, TimeSpan elapsed, string? stagedIn = null)
    {
        MessagesExported = result.MessagesWritten;
        FoldersWritten = result.FoldersWritten;
        MboxFiles = result.MboxFiles.ToArray();   // snapshot — do not retain the writer's backing list
        StagedIn = stagedIn;
        Elapsed = elapsed;
    }

    public string ToJson()
    {
        string outcome;
        ReportIssue[] issues;
        ReportSource[] sources;
        ReportPartial[] partials;
        string[] warnings;
        ExportSkip[] skipped;
        lock (ReportLock)
        {
            outcome = OutcomeName;
            issues = SerializedIssues();
            sources = SerializedSources();
            partials = SerializedPartials();
            warnings = _warnings.Select(w => w.Code).ToArray();
            skipped = SafeSkips();
        }

        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
        };
        return JsonSerializer.Serialize(new
        {
            outcome,
            issues,
            sources,
            partials,
            foldersUnreadable = FoldersUnreadable,
            outputRoot = OutputRoot,
            messagesExported = MessagesExported,
            foldersWritten = FoldersWritten,
            elapsedMs = (long)Elapsed.TotalMilliseconds,
            mboxFiles = MboxFiles,
            skippedCount = skipped.Length,
            skipped = Array.ConvertAll(skipped, s => new { folderPath = s.FolderPath, messageIndex = s.MessageIndex, reason = s.Reason }),
            warningCount = warnings.Length,
            warnings,
        }, options);
    }

    private ExportSkip[] SafeSkips() =>
        _skipped.Select(s => new ExportSkip(s.Source, s.Detail.MessageIndex, s.Code)).ToArray();

    public string ToSummary()
    {
        string outcome, issueText;
        string[] warnings;
        ExportSkip[] skipped;
        lock (ReportLock)
        {
            outcome = OutcomeName;
            issueText = IssueText();
            warnings = _warnings.Select(w => w.Code).ToArray();
            skipped = SafeSkips();
        }

        var builder = new StringBuilder();
        builder.AppendLine($"Outcome: {outcome}");
        builder.Append(issueText);
        builder.AppendLine($"Folders unreadable: {FoldersUnreadable}");
        builder.AppendLine($"Output root: {OutputRoot}");
        builder.AppendLine($"Messages exported: {MessagesExported}");
        builder.AppendLine($"Folders written: {FoldersWritten}");
        builder.AppendLine($"Mbox files: {MboxFiles.Count}");
        builder.AppendLine($"Skipped: {skipped.Length}");
        foreach (ExportSkip s in skipped)
        {
            string location = s.MessageIndex is int idx ? $"message #{idx + 1}" : "folder";
            builder.AppendLine($"  SKIP {location}: {s.Reason}");
        }
        builder.AppendLine($"Warnings: {warnings.Length}");
        foreach (string w in warnings)
            builder.AppendLine($"  WARN {w}");
        return builder.ToString();
    }
}
