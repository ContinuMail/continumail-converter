// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Msf;

namespace Mail2Pst.Core.Reporting;

/// <param name="Messages">Exactly as many as the indexes of mail servers list and the files do not have.</param>
/// <param name="FoldersUnknown">Folders that Thunderbird never opened, or whose index is gone. Nobody knows how much mail they have.</param>
/// <param name="AccountsUnknown">Accounts that have no folder on this computer. The same holds for them.</param>
/// <param name="LostLocally">Mail that a local folder lists and its file does not have. No server can give it, and it is not in Messages.</param>
public sealed record UnavailableMail(int Messages, int FoldersUnknown, int AccountsUnknown, int LostLocally = 0);

public class ConversionReport : FidelityReport
{
    private int _convertedCount;
    private int _contactsConverted;
    private int _contactsSkipped;
    private int _contactWarningCount;
    private int _appointmentsConverted;
    private int _appointmentsSkipped;
    private int _appointmentWarningCount;
    private int _tasksConverted;
    private int _tasksSkipped;
    private int _taskWarningCount;
    private readonly List<SkippedMessage> _skipped = new();
    private readonly List<SkippedMessage> _warnings = new();
    private readonly List<string> _outputFiles = new();
    private readonly List<string> _deletedFiles = new();
    private volatile bool _cancelled;

    private int _enrMatched, _enrMissing, _enrDup, _enrNoMatch, _enrExpunged, _enrDropped;
    private int _srcAttempted, _srcEnriched, _srcDegraded;
    private int _enrOrphanDropped, _lofEnabled, _lofDisabled, _lofDuplicates;

    private readonly List<string> _calendarCategoryNames = new();
    private readonly HashSet<string> _calendarCategorySeen = new(StringComparer.OrdinalIgnoreCase);

    public int ConvertedCount => Volatile.Read(ref _convertedCount);

    // Counters of contacts, appointments and tasks.
    public int ContactsConverted => Volatile.Read(ref _contactsConverted);
    public int ContactsSkipped => Volatile.Read(ref _contactsSkipped);
    public int ContactWarningCount => Volatile.Read(ref _contactWarningCount);

    public int AppointmentsConverted => Volatile.Read(ref _appointmentsConverted);
    public int AppointmentsSkipped => Volatile.Read(ref _appointmentsSkipped);
    public int AppointmentWarningCount => Volatile.Read(ref _appointmentWarningCount);
    public int TasksConverted => Volatile.Read(ref _tasksConverted);
    public int TasksSkipped => Volatile.Read(ref _tasksSkipped);
    public int TaskWarningCount => Volatile.Read(ref _taskWarningCount);

    /// <summary>All written item types — the count PstOutputVerifier expects across all parts.</summary>
    public int TotalWrittenItems =>
        ConvertedCount + ContactsConverted + AppointmentsConverted + TasksConverted;

    // Cheap, lock-protected counts for the hot path (progress ticks) that don't
    // need to copy the whole list.
    public int SkippedCount { get { lock (ReportLock) return _skipped.Count; } }
    public int WarningCount { get { lock (ReportLock) return _warnings.Count; } }

    // Snapshots: each access returns an immutable copy taken under the lock, so
    // callers can safely enumerate while the producer/consumer threads keep
    // recording. Never hand out the live backing list.
    public IReadOnlyList<SkippedMessage> Skipped { get { lock (ReportLock) return _skipped.ToArray(); } }
    public IReadOnlyList<SkippedMessage> Warnings { get { lock (ReportLock) return _warnings.ToArray(); } }
    public IReadOnlyList<string> OutputFiles { get { lock (ReportLock) return _outputFiles.ToArray(); } }
    public IReadOnlyList<string> CalendarCategoryNames { get { lock (ReportLock) return _calendarCategoryNames.ToArray(); } }

    /// <summary>Tags of the exports that the mail files came from. The first table that names a key counts.</summary>
    internal List<Reverse.TagEntry> ExportedTags { get; } = [];
    internal HashSet<OutlookCategories.CategoryCandidate> UsedColours { get; } = [];
    /// <summary>The used colours of the output that is being written.</summary>
    internal HashSet<OutlookCategories.CategoryCandidate> OutputColours { get; } = [];
    /// <summary>Names in the output that is being written that Outlook cannot hold as one category.</summary>
    internal HashSet<string> UnsupportedCategories { get; } = new(StringComparer.Ordinal);
    /// <summary>Exact names that Outlook got with another comma or semicolon.</summary>
    internal HashSet<string> ChangedCategories { get; } = new(StringComparer.Ordinal);
    /// <summary>Whole names of which Outlook got the start.</summary>
    internal HashSet<string> ShortenedCategories { get; } = new(StringComparer.Ordinal);
    /// <summary>Names of the coloured tags in the settings and tables. The ones that no item uses are in no PST.</summary>
    internal HashSet<string> DefinedColours { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void AddOutputFiles(IEnumerable<string> files)
    {
        lock (ReportLock) _outputFiles.AddRange(files);
    }

    // The writer lists the parts it completed. They only count as outputs once they are published.
    internal void RemoveOutputFilesIn(string directory)
    {
        lock (ReportLock) _outputFiles.RemoveAll(f => string.Equals(System.IO.Path.GetDirectoryName(f), directory, StringComparison.OrdinalIgnoreCase));
    }

    public bool Cancelled => _cancelled;

    public IReadOnlyList<string> DeletedFiles { get { lock (ReportLock) return _deletedFiles.ToArray(); } }

    public void MarkCancelled() => _cancelled = true;

    public void RecordDeletedFile(string path)
    {
        lock (ReportLock) _deletedFiles.Add(path);
    }

    private int _sourcesSkipped;
    public int SourcesSkipped => Volatile.Read(ref _sourcesSkipped);

    // A failed source may contain any number of items. Count the source once.
    public void RecordSourceSkipped(string path, string reason, string code)
    {
        lock (ReportLock)
        {
            _sourcesSkipped++;
            RecordWarning(new SourceReference { SourcePath = path, Identifier = "(source)" }, reason, code);
        }
    }

    public void RecordConverted() => Interlocked.Increment(ref _convertedCount);

    public void RecordContactConverted() => Interlocked.Increment(ref _contactsConverted);

    public void RecordContactSkipped(string source, string error) =>
        RecordContactSkipped(source, error, "unclassified");

    public void RecordContactSkipped(string source, string error, string code, IssueOrigin origin = IssueOrigin.Converter)
    {
        Interlocked.Increment(ref _contactsSkipped);
        AddWarning($"Contact skipped [{source}]: {error}", code, origin);
    }

    public void RecordContactWarning(string message) =>
        RecordContactWarning(message, "unclassified");

    public void RecordContactWarning(string message, string code, IssueOrigin origin = IssueOrigin.Converter)
    {
        Interlocked.Increment(ref _contactWarningCount);
        AddWarning(message, code, origin);
    }

    public void RecordAppointmentConverted() => Interlocked.Increment(ref _appointmentsConverted);
    public void RecordAppointmentSkipped(string source, string error) =>
        RecordAppointmentSkipped(source, error, "unclassified");

    public void RecordAppointmentSkipped(string source, string error, string code, IssueOrigin origin = IssueOrigin.Converter)
    {
        Interlocked.Increment(ref _appointmentsSkipped);
        AddWarning($"Appointment skipped [{source}]: {error}", code, origin);
    }
    public void RecordAppointmentWarning(string message) =>
        RecordAppointmentWarning(message, "unclassified");

    public void RecordAppointmentWarning(string message, string code, IssueOrigin origin = IssueOrigin.Converter, int count = 1)
    {
        Interlocked.Increment(ref _appointmentWarningCount);
        AddWarning(message, code, origin, count);
    }
    public void RecordTaskConverted() => Interlocked.Increment(ref _tasksConverted);
    public void RecordTaskSkipped(string source, string error) =>
        RecordTaskSkipped(source, error, "unclassified");

    public void RecordTaskSkipped(string source, string error, string code, IssueOrigin origin = IssueOrigin.Converter)
    {
        Interlocked.Increment(ref _tasksSkipped);
        AddWarning($"Task skipped [{source}]: {error}", code, origin);
    }
    public void RecordTaskWarning(string message) =>
        RecordTaskWarning(message, "unclassified");

    public void RecordTaskWarning(string message, string code, IssueOrigin origin = IssueOrigin.Converter)
    {
        Interlocked.Increment(ref _taskWarningCount);
        AddWarning(message, code, origin);
    }

    /// <summary>Records category names written to appointments/tasks (global for the whole conversion;
    /// Outlook's Master Category List is global, not per output group). De-dups case-insensitively,
    /// keeping the first occurrence's casing; empties ignored.</summary>
    public void RecordCalendarCategories(IEnumerable<string> names)
    {
        if (names is null) return;
        lock (ReportLock)
        {
            foreach (string n in names)
            {
                if (string.IsNullOrWhiteSpace(n)) continue; // ignore empty/whitespace-only (would hash to hashColor(" "))
                if (_calendarCategorySeen.Add(n)) _calendarCategoryNames.Add(n);
            }
        }
    }

    /// <summary>The address book or calendar being read. Empty outside that phase, which is single-threaded.</summary>
    internal string CurrentStore { get; set; } = "";

    private void AddWarning(string message, string code, IssueOrigin origin, int count = 1)
    {
        var entry = new SkippedMessage { Code = code, SourcePath = CurrentStore, Identifier = string.Empty, Reason = message };
        lock (ReportLock)
        {
            _warnings.Add(entry);
            RecordIssue(new(code, origin, "", message) { Count = count }, CurrentStore);
        }
    }

    public void RecordSkipped(SourceReference source, string reason) =>
        RecordSkipped(source, reason, "unclassified");

    public void RecordSkipped(SourceReference source, string reason, string code, IssueOrigin origin = IssueOrigin.Converter)
    {
        var entry = new SkippedMessage { Code = code, SourcePath = source.SourcePath, Identifier = source.Identifier, Reason = reason };
        lock (ReportLock)
        {
            _skipped.Add(entry);
            RecordIssue(new(code, origin, source.Identifier, reason), source.SourcePath);
        }
    }

    public void RecordWarning(SourceReference source, string reason) =>
        RecordWarning(source, reason, "unclassified");

    public void RecordWarning(SourceReference source, string reason, string code, IssueOrigin origin = IssueOrigin.Converter)
    {
        var entry = new SkippedMessage { Code = code, SourcePath = source.SourcePath, Identifier = source.Identifier, Reason = reason };
        lock (ReportLock)
        {
            _warnings.Add(entry);
            RecordIssue(new(code, origin, source.Identifier, reason), source.SourcePath);
        }
    }

    /// <summary>Mails that no source says are read or unread. They arrive as read.</summary>
    internal int MailWithoutReadState { get; set; }

    /// <summary>One line for all the mails of a source that something applies to. It is not a warning.</summary>
    internal void RecordCount(string sourcePath, string code, IssueOrigin origin, int count)
    {
        if (count > 0) RecordIssue(new(code, origin, "", code) { Count = count }, sourcePath);
    }

    public void RecordEnrichmentSource(bool attempted, bool enriched, bool degraded)
    {
        lock (ReportLock)
        {
            if (attempted) _srcAttempted++;
            if (enriched) _srcEnriched++;
            if (degraded) _srcDegraded++;
        }
    }

    public void RecordEnrichmentCounts(MsfEnrichmentResult result)
    {
        lock (ReportLock)
        {
            _enrMatched += result.Matched;
            _enrMissing += result.SkippedMissingId;
            _enrDup += result.SkippedDuplicateId;
            _enrNoMatch += result.NoMsfMatch;
            _enrExpunged += result.ExpungedMatched;
            _enrDropped += result.ExpungedDropped;
            _enrOrphanDropped += result.OrphanedCopiesDropped;
            _lofEnabled += result.LiveOffsetFilterEnabledSources;
            _lofDisabled += result.LiveOffsetFilterDisabledSources;
            _lofDuplicates += result.DuplicateLiveOffsets;
        }
    }

    public MsfEnrichmentSummary EnrichmentSummary
    {
        get
        {
            lock (ReportLock)
                return new MsfEnrichmentSummary(
                    _enrMatched, _enrMissing, _enrDup, _enrNoMatch, _enrExpunged,
                    _enrDropped,
                    _srcAttempted, _srcEnriched, _srcDegraded,
                    _enrOrphanDropped, _lofEnabled, _lofDisabled, _lofDuplicates);
        }
    }

    internal const string MailNotHere = "mail-not-on-this-computer", FolderNotOpened = "folder-not-opened", FolderListMissing = "folder-list-missing", AccountNotHere = "profile-account-not-on-this-computer";

    /// <summary>What Thunderbird knows of and this computer does not have.</summary>
    public UnavailableMail Unavailable
    {
        get
        {
            var found = Issues;
            int Of(string code) => found.Where(i => i.Code == code && i.Origin == IssueOrigin.Unavailable).Sum(i => i.Count);
            int lost = Volatile.Read(ref _lostLocally);
            return new(Of(MailNotHere) - lost, Of(FolderNotOpened) + Of(FolderListMissing), Of(AccountNotHere), lost);
        }
    }

    private int _lostLocally;

    internal void RecordMissingMail(string path, int count, bool canDownload, bool wasStored)
    {
        if (count <= 0) return;
        if (Parsing.FolderWithoutMail.OldFolderOf(path, mayHaveMail: !wasStored) is { } old) { RecordOldFolder(path, old, count); return; }
        RecordCount(path, MailNotHere, Parsing.FolderWithoutMail.OriginOfMissing(path), count);
        if (!canDownload) Interlocked.Add(ref _lostLocally, count);
    }

    private readonly SortedDictionary<string, int> _oldFolders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A folder of an account that the user removed, whose mail is not or not all on this computer.</summary>
    /// <param name="count">How many mails its index lists, or 0 when that is not known.</param>
    internal void RecordOldFolder(string path, string accountFolder, int count)
    {
        lock (ReportLock) _oldFolders[accountFolder] = _oldFolders.GetValueOrDefault(accountFolder) + count;
        RecordCount(path, count > 0 ? "removed-account-mail-not-here" : "removed-account-folder-not-here", IssueOrigin.Notice, Math.Max(count, 1));
    }

    private string UnavailableText()
    {
        UnavailableMail missing = Unavailable;
        var text = new StringBuilder();
        lock (ReportLock)
            foreach (var (folder, count) in _oldFolders)
                text.AppendLine($"Old folder of a removed account: {folder}" + (count > 0 ? $" ({count} of the mails it lists are not on this computer)" : " (no mail of it, or of a folder in it, is on this computer)"));
        if (missing.LostLocally > 0)
            text.AppendLine($"Messages missing from local folders: {missing.LostLocally}").AppendLine("Thunderbird lists them, but their mail file does not have them. They cannot be downloaded again. Look for the folder in a backup.");
        if (missing with { LostLocally = 0 } == new UnavailableMail(0, 0, 0)) return text.ToString();
        if (missing.Messages > 0) text.AppendLine($"Messages not on this computer: {missing.Messages}");
        if (missing.FoldersUnknown > 0) text.AppendLine($"Folders of a mail server with an unknown amount of mail: {missing.FoldersUnknown}");
        if (missing.AccountsUnknown > 0) text.AppendLine($"Accounts without mail on this computer, so their content is unknown: {missing.AccountsUnknown}");
        return text.AppendLine("To get this mail, open Account Settings > Synchronization & Storage in Thunderbird and keep the messages of the account on this computer, of any age and size. " +
            "Open each folder that is missing, choose File > Offline > Download/Sync Now, wait until it is finished, close Thunderbird and convert again.").ToString();
    }

    public string ToJson()
    {
        string outcome;
        ReportIssue[] issues;
        ReportSource[] sources;
        ReportPartial[] partials;
        // Single consistent snapshot under the lock, then serialize outside it.
        SkippedMessage[] skipped, warnings;
        lock (ReportLock)
        {
            outcome = OutcomeName;
            issues = SerializedIssues();
            sources = SerializedSources();
            partials = SerializedPartials();
            skipped = _skipped.ToArray();
            warnings = _warnings.ToArray();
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
            unavailable = Unavailable,
            conversionErrors = ConversionErrors,
            sourcesSkipped = SourcesSkipped,
            converted = ConvertedCount,
            contactsConverted = ContactsConverted,
            contactsSkipped = ContactsSkipped,
            contactWarnings = ContactWarningCount,
            appointmentsConverted = AppointmentsConverted,
            appointmentsSkipped = AppointmentsSkipped,
            appointmentWarnings = AppointmentWarningCount,
            tasksConverted = TasksConverted,
            tasksSkipped = TasksSkipped,
            taskWarnings = TaskWarningCount,
            skipped = skipped.Select(s => new { source = SourceId(s.SourcePath), identifier = SafeReference(s.Identifier), reason = s.Code }),
            warnings = warnings.Select(w => new { source = SourceId(w.SourcePath), identifier = SafeReference(w.Identifier), reason = w.Code }),
            enrichment = EnrichmentSummary,
        }, options);
    }

    public string ToSummary()
    {
        string outcome, issueText;
        SkippedMessage[] skipped, warnings;
        lock (ReportLock)
        {
            outcome = OutcomeName;
            issueText = IssueText();
            skipped = _skipped.ToArray();
            warnings = _warnings.ToArray();
        }

        var builder = new StringBuilder();
        builder.AppendLine($"Outcome: {outcome}");
        builder.Append(issueText);
        builder.Append(UnavailableText());
        builder.AppendLine($"Conversion errors: {ConversionErrors}");
        builder.AppendLine($"Sources skipped: {SourcesSkipped}");
        builder.AppendLine($"Converted: {ConvertedCount}");
        builder.AppendLine($"Appointments: {AppointmentsConverted}");
        builder.AppendLine($"Tasks: {TasksConverted}");
        builder.AppendLine($"Skipped: {skipped.Length}");

        foreach (SkippedMessage skip in skipped)
        {
            builder.AppendLine($"  SKIP [{SafeReference(skip.Identifier)}]: {skip.Code}");
        }

        builder.AppendLine($"Warnings: {warnings.Length}");

        foreach (SkippedMessage warning in warnings)
        {
            builder.AppendLine($"  WARN [{SafeReference(warning.Identifier)}]: {warning.Code}");
        }

        MsfEnrichmentSummary enr = EnrichmentSummary;
        builder.AppendLine(
            $"Enrichment: matched={enr.Matched} missingId={enr.SkippedMissingId} " +
            $"duplicateId={enr.SkippedDuplicateId} noMsfMatch={enr.NoMsfMatch} expunged={enr.ExpungedMatched} " +
            $"dropped={enr.ExpungedDropped} " +
            $"(sources attempted={enr.SourcesAttempted} enriched={enr.SourcesEnriched} degraded={enr.SourcesDegraded}) " +
            $"orphansDropped={enr.OrphanedCopiesDropped} lofEnabled={enr.LiveOffsetFilterEnabledSources} " +
            $"lofDisabled={enr.LiveOffsetFilterDisabledSources} dupLiveOffsets={enr.DuplicateLiveOffsets}");

        return builder.ToString();
    }
}
