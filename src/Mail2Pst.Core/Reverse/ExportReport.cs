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
    /// <summary>Follow-up flags in <see cref="FollowUpCalendar.FileName"/>.</summary>
    public int FollowUpTasks { get; internal set; }
    /// <summary>With groups.</summary>
    public int ContactsExported { get; internal set; }
    /// <summary>A series counts as one.</summary>
    public int AppointmentsExported { get; internal set; }
    /// <summary>Tasks of Outlook. Flags of mail are not among them.</summary>
    public int TasksExported { get; internal set; }
    /// <summary>Mails that came back byte for byte as they were before they were converted to the PST.</summary>
    public int OriginalsReturned { get; internal set; }
    /// <summary>Mails that have an original and were changed in the PST since, so they are what Outlook has now.</summary>
    public int ChangedSinceImport { get; internal set; }
    /// <summary>Mails whose original is damaged in the PST. They are made from what Outlook has.</summary>
    public int OriginalsDamaged { get; internal set; }
    private int WithoutOriginal => MessagesExported - OriginalsReturned - ChangedSinceImport - OriginalsDamaged;
    private readonly SortedDictionary<string, SortedDictionary<string, int>> _signatures = new(StringComparer.Ordinal);
    internal void AddSignature(string kind, string result)
    {
        if (!_signatures.TryGetValue(kind, out var counts)) _signatures[kind] = counts = new(StringComparer.Ordinal);
        counts[result] = counts.GetValueOrDefault(result) + 1;
    }
    /// <summary>For each kind of signature how many mails have which result, with every result named.</summary>
    internal object Signatures => _signatures.ToDictionary(s => s.Key, s => SignatureResult.All.ToDictionary(r => r, r => s.Value.GetValueOrDefault(r)));
    internal string SignatureText => string.Join("; ", _signatures.Select(s => s.Key + ": " + string.Join(", ", SignatureResult.All.Where(s.Value.ContainsKey).Select(r => $"{s.Value[r]} {r}"))));
    /// <summary>The counts as programs read them. An exact copy says nothing about whether a signature is valid.</summary>
    internal object Originals => new { returnedExactly = OriginalsReturned, changedSinceImport = ChangedSinceImport, damaged = OriginalsDamaged, withoutOriginal = WithoutOriginal };
    public int FoldersWritten { get; private set; }
    public IReadOnlyList<string> MboxFiles { get; private set; } = Array.Empty<string>();
    /// <param name="Source">The name in the PST. Addresses are hidden.</param>
    /// <param name="File">Below the output folder.</param>
    public sealed record ExportedFolder(string Source, string File, bool Renamed);
    private readonly List<ExportedFolder> _folders = [];
    public IReadOnlyList<ExportedFolder> Folders { get { lock (ReportLock) return _folders.ToArray(); } }
    internal void AddFolder(string source, string file, bool renamed) { lock (ReportLock) _folders.Add(new(HideAddresses(source), file, renamed)); }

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

    public void RecordWarning(string message, string code, IssueOrigin origin = IssueOrigin.Converter, int count = 1)
    {
        lock (ReportLock)
        {
            _warnings.Add((message, code));
            if (code.StartsWith("folder-unreadable", StringComparison.Ordinal) ||
                code.StartsWith("folder-count-unreadable", StringComparison.Ordinal) ||
                code.StartsWith("subfolders-unreadable", StringComparison.Ordinal))
                FoldersUnreadable++;
            RecordIssue(new(code, origin, CurrentIndex is int i ? $"message #{i + 1}" : "", message) { Count = count }, CurrentFolder ?? "");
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
            contactsExported = ContactsExported,
            appointmentsExported = AppointmentsExported,
            tasksExported = TasksExported,
            followUpTasks = FollowUpTasks,
            originals = Originals,
            signatures = Signatures,
            foldersWritten = FoldersWritten,
            elapsedMs = (long)Elapsed.TotalMilliseconds,
            mboxFiles = MboxFiles,
            folders = Folders,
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
        if (OriginalsReturned + ChangedSinceImport + OriginalsDamaged > 0)
            builder.AppendLine($"Returned byte for byte: {OriginalsReturned}, changed in Outlook: {ChangedSinceImport}, {(OriginalsDamaged > 0 ? $"with a damaged original: {OriginalsDamaged}, " : "")}without an original: {WithoutOriginal}");
        if (SignatureText.Length > 0) builder.AppendLine($"Signatures ({SignatureText}). An S/MIME signature is checked with the certificate in the mail, and not whose it is. PGP and DKIM need a key that the mail does not have.");
        if (FollowUpTasks > 0) builder.AppendLine($"Follow-up tasks in \"{FollowUpCalendar.FileName}\": {FollowUpTasks}");
        if (ContactsExported > 0) builder.AppendLine($"Contacts exported: {ContactsExported}");
        if (AppointmentsExported > 0) builder.AppendLine($"Appointments exported: {AppointmentsExported}");
        if (TasksExported > 0) builder.AppendLine($"Tasks exported: {TasksExported}");
        if (AppointmentsExported + TasksExported > 0) builder.AppendLine(ItemExport.CalendarHelp);
        builder.AppendLine($"Folders written: {FoldersWritten}");
        builder.AppendLine($"Mbox files: {MboxFiles.Count}");
        foreach (ExportedFolder f in Folders.Where(f => f.Renamed))
            builder.AppendLine($"  RENAMED {f.Source}: {f.File}");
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
