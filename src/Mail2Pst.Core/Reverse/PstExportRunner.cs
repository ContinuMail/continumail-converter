// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace Mail2Pst.Core.Reverse;

/// <summary>A progress tick, emitted AFTER a message is successfully written to the mbox tree.</summary>
public sealed record ExportProgress(int MessagesExported, string CurrentFolder);

/// <summary>
/// Orchestrates the reverse (PST → Thunderbird) mail export — the mirror image of the forward
/// <c>ConversionRunner</c>. Two passes over the source PST, NEITHER of which modifies it: pass 1
/// (<see cref="PstMailReader.EnumerateFolders"/>) defines the full folder structure; pass 2
/// (<see cref="PstMailReader.EnumerateMessages"/>) streams messages one at a time THROUGH the
/// <see cref="MboxTreeWriter"/> (never materialized), reconstructing each to MIME via the injected
/// <see cref="IMimeReconstructor"/>. A single warning collector is injected into the reader, reconstructor,
/// and writer; a structured skip sink into the reader — so every lossy/skip point lands in the returned
/// <see cref="ExportReport"/>. Progress ticks fire only AFTER a message is on disk.
///
/// Because <see cref="MboxTreeWriter"/> APPENDS, output is written to a sibling STAGING directory and
/// published to <paramref name="outputRoot"/> only on success, with the atomic directory move as the FINAL
/// throwable operation; a mid-export failure removes the staging dir and leaves <paramref name="outputRoot"/>
/// untouched. A non-empty existing destination (or an existing file at that path) is rejected up front.
///
/// Failure policy: damaged PST messages, attachments and subtrees are reported+skipped inside
/// <see cref="PstMailReader"/> and <see cref="MimeReconstructor"/>; lossy-but-recovered reconstruction
/// decisions are warnings. A failing source disk and UNEXPECTED reconstruction / MIME-serialization /
/// filesystem-write failures are FATAL and propagate
/// (the writer does not catch them) — the CLI turns a propagated failure into a fatal error event.
/// A fatal PST-open / root-walk failure likewise propagates.
/// </summary>
public sealed class PstExportRunner
{
    private readonly Func<Action<string>?, IMimeReconstructor> _reconstructorFactory;

    /// <summary>For tests: changes the finished files before they are read back.</summary>
    internal Action<string>? BeforeReadback { get; init; }

    /// <summary>
    /// Writes the follow-up flags that are more than a star to <see cref="Reverse.FollowUpCalendar.FileName"/>. The file has
    /// the titles of those mails, so the user can choose to leave it out.
    /// </summary>
    public bool FollowUpCalendar { get; init; } = true;

    /// <summary>Puts the values of a contact that Thunderbird does not show at the end of its note, as lines to read.</summary>
    public bool ContactValuesInNotes { get; init; } = true;

    internal long MostOriginalBytes { get; init; } = OriginalFormat.Most;

    public PstExportRunner(Func<Action<string>?, IMimeReconstructor>? reconstructorFactory = null)
        => _reconstructorFactory = reconstructorFactory ?? (onWarning => new MimeReconstructor(onWarning) { MostOriginalBytes = MostOriginalBytes });

    /// <param name="onWarning">Optional live sink (the CLI's warning-event stream). Invoked IN ADDITION to
    /// recording into the report. Skips are NOT forwarded here — see <paramref name="onSkipped"/>.</param>
    /// <param name="onProgress">Optional live progress sink, one tick per successfully written message.</param>
    /// <param name="onSkipped">Optional live sink for structured per-message skips (the CLI's skip-event
    /// stream). Invoked IN ADDITION to recording into the report; disjoint from <paramref name="onWarning"/>.</param>
    public ExportReport Run(
        string pstPath, string outputRoot, bool includeEmpty,
        Action<string>? onWarning = null, Action<ExportProgress>? onProgress = null,
        Action<ExportSkip>? onSkipped = null, IReadOnlySet<uint>? selected = null,
        CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pstPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputRoot);

        // Normalize FIRST: a trailing separator makes Path.GetFileName empty -> staging would land INSIDE dest.
        string fullOutput = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputRoot));

        // Reject an existing FILE, and a non-empty existing DIR, before doing any work (MboxTreeWriter APPENDS).
        if (File.Exists(fullOutput))
            throw new IOException($"Output path '{fullOutput}' is an existing file.").Shown();
        bool allowEmptyDestination = Directory.Exists(fullOutput);
        if (allowEmptyDestination && Directory.EnumerateFileSystemEntries(fullOutput).Any())
            throw new IOException(
                $"Output directory '{fullOutput}' already exists and is not empty. Choose an empty or new folder.").Shown();

        var report = new ExportReport(fullOutput);

        // Two DISTINCT sinks: Collect writes report.Warnings (+ live warning stream). CollectSkip writes
        // report.Skipped ONLY (never report.Warnings — no double count) and forwards the STRUCTURED skip to
        // the live skip sink, so a consumer's warning and skip counts stay disjoint and match the report.
        var known = new HashSet<(uint, int)>();      // every item that was exported or skipped
        var reportedFolders = new HashSet<uint>();
        var codes = new List<string>();              // of the mail being written
        bool chosen = false;                         // the user took some of the mail folders, and not all
        uint FolderId() => uint.TryParse(report.CurrentFolder, out uint id) ? id : 0;
        void Collect(string message, string code, IssueOrigin origin, int count = 1)
        {
            bool otherItems = code is "non-mail-folder-excluded" or PstMailReader.NotesLeftOut;
            if (otherItems && chosen) origin = IssueOrigin.Notice;
            // This notice is about another spelling of a name. It must not explain a value that is missing.
            if (code != "stored-value-unverified" || origin != IssueOrigin.Notice) codes.Add(code);
            // A report about one mail says nothing about the others in its folder.
            if ((origin != IssueOrigin.Notice || otherItems) && report.CurrentIndex is null) reportedFolders.Add(FolderId());
            report.RecordWarning(message, code, origin, count);
            onWarning?.Report(code, message, origin);
        }
        var warnings = ExportIssues.Sink<string>((m, code, origin) => Collect(m, code, origin));
        void CollectSkip(ExportSkip skip, string code, IssueOrigin origin)
        {
            if (skip.MessageIndex is { } index) known.Add((FolderId(), index));
            report.RecordSkipped(skip, code, origin);
            onSkipped?.Report(code, skip, origin);
        }

        void Locate(string? folder, int? index, string? name)
        {
            if (folder != null && name != null) report.NameSource(folder, name);
            if (index != report.CurrentIndex || folder != report.CurrentFolder) codes.Clear();
            report.CurrentFolder = folder;
            report.CurrentIndex = index;
        }

        var stopwatch = Stopwatch.StartNew();

        // Pass 1 (structure authority) also performs the fatal PST-open — a bad/missing/corrupt store throws
        // here and propagates out of Run (before any staging dir is created).
        token.ThrowIfCancellationRequested();
        // Both passes walk the folders, so report a damaged folder only the first time.
        var folderWarnings = new HashSet<string>();
        var items = PstMailReader.InspectItemFolders(pstPath, token);
        var itemsById = items.ToDictionary(f => f.Id);
        var inventory = PstMailReader.InspectFolders(pstPath, ExportIssues.Sink<string>((w, code, origin) =>
        {
            folderWarnings.Add(w);
            Collect(w, code, origin);
        }, Locate), countMessages: false, token);
        Locate(null, null, null);
        var folders = inventory.Where(f => selected == null || selected.Contains(f.Id)).ToList();
        var itemFolders = items.Where(f => selected == null || selected.Contains(f.Id)).ToList();
        int Offered(IEnumerable<PstFolderInfo> mail, IEnumerable<PstItemFolder> other) => mail.Select(f => f.Id).Union(other.Select(f => f.Id)).Count();
        chosen = Offered(folders, itemFolders) < Offered(inventory, items);
        var planned = folders.SelectMany(f => f.Nodes).Distinct().ToList();
        var byId = planned.ToDictionary(f => f.NodeId);
        if (selected != null && (selected.Count == 0 || Offered(folders, itemFolders) != selected.Count))
            throw new ArgumentException("Folder selection is empty or out of date. Preview the PST again.").Shown();
        int emptyItems = includeEmpty ? 0 : itemFolders.RemoveAll(f => f.Empty != PstMailReader.ItemKind.None);

        string parent = Path.GetDirectoryName(fullOutput) ?? fullOutput;
        string name = Path.GetFileName(fullOutput);
        StagedOutput staged = StagedOutput.Create(parent, name);
        string staging = Path.Combine(staged.DirectoryPath, name);

        string mailRoot = ThunderbirdProfileWriter.MailRoot(staging);

        bool removedEmptyDestination = false, finished = false;
        try
        {
            // Read once, and only when somebody has no address of their own.
            var directory = new Lazy<DirectoryAddresses>(() => DirectoryAddresses.Of(pstPath, token));
            using var readback = new MboxReadback.Session(pstPath, directory, wait: BeforeReadback is not null, token);
            var conversionWarnings = new PstMailReader.WarningCap(warnings);
            IMimeReconstructor reconstructor = _reconstructorFactory(conversionWarnings.Add)
                ?? throw new InvalidOperationException("Reconstructor factory returned null.");
            var writer = new MboxTreeWriter(reconstructor);

            // Progress fires from the writer AFTER a successful append, so a message that throws never ticks.
            var tasks = new List<FollowUpTask>();
            HashSet<string> ids = new(StringComparer.Ordinal), repeated = new(StringComparer.Ordinal);   // Thunderbird opens the first mail with the ID
            void Written(PstMailItem item, int count)
            {
                conversionWarnings.Finish();
                if (writer.LastMessageId is { } id && !ids.Add(id)) repeated.Add(id);
                if (item.Message.FollowUp is { } flag)
                {
                    if (FollowUpCalendar)
                        tasks.Add(new(flag, item.Message.Subject ?? "", writer.LastMessageId, writer.HashLastEntry()));
                    Collect("The dates, reminder, text, colour or completion of a follow-up flag " + (FollowUpCalendar
                        ? $"are in \"{Reverse.FollowUpCalendar.FileName}\". Thunderbird does not show them with the mail." : "was not exported."), "follow-up-omitted", FollowUpCalendar ? IssueOrigin.Destination : IssueOrigin.Converter);
                    if (FollowUpCalendar && flag.Rings is { } ring)
                    {
                        // The time stands in the task. Most people import the calendar the same day, so a time within a day can pass before
                        // that. A longer margin would name reminders that do come.
                        DateTime now = DateTime.UtcNow, imported = now.AddDays(1);
                        if (ring > now && flag.ShownInThunderbird(now) != ring)
                            Collect("Thunderbird will not show a reminder, because the dates of its task are more than a month away from it.", "reminder-not-shown", IssueOrigin.Converter);
                        else if (ring <= imported && flag.ShownInThunderbird(imported) != imported)
                            Collect("The time of a reminder has passed, or comes within a day, so Thunderbird may not show it.", "reminder-not-shown", IssueOrigin.Destination);
                    }
                }
                int index = report.CurrentIndex ?? -1;
                known.Add((FolderId(), index));
                readback.Add(new WrittenMail(writer.LastEntry.Path, writer.LastEntry.Start, writer.LastEntry.End, FolderId(), index, codes.Count == 0 ? [] : codes.ToArray()) {
                    Original = writer.LastOriginal?.ForCheck(), Changed = writer.LastChanged, Signed = writer.LastOriginal is null ? SignatureResult.Named(item.Message) : [],
                });
                onProgress?.Invoke(new ExportProgress(count, FolderPathDisplay.Join(item.FolderPath)));
            }

            void CollectOnce(string w, string code, IssueOrigin origin, int count = 1) { if (!folderWarnings.Remove(w)) Collect(w, code, origin, count); }

            // Pass 2: lazy stream straight into the writer (attachment OpenRead fires while the item is current;
            // no .ToList()). Skips flow to CollectSkip, warnings to Collect.
            MboxTreeWriteResult written = writer.Write(
                PstMailReader.EnumerateMessages(pstPath, directory, ExportIssues.Sink<string>((w, code, origin) => CollectOnce(w, code, origin), Locate, CollectOnce), ExportIssues.Sink<ExportSkip>(CollectSkip), selected, token, itemsById),
                planned, mailRoot, includeEmpty, warnings, Written, token);

            Locate(null, null, null);
            (report.OriginalsReturned, report.ChangedSinceImport, report.OriginalsDamaged) = (writer.Originals, writer.ChangedMails, writer.DamagedOriginals);
            // A folder with mail that could not be read is not empty.
            var notEmpty = written.Folders.Select(f => f.NodeId).Concat(known.Select(k => k.Item1)).Concat(reportedFolders).Concat(itemFolders.Select(f => f.Id)).ToHashSet();
            if (emptyItems + planned.Count(f => !f.IsTop && !notEmpty.Contains(f.NodeId)) is > 0 and var empty)
                report.RecordIssue(new("empty-folders-omitted", IssueOrigin.Notice, "", "Empty folders were left out.") { Count = empty });
            if (writer.OriginalKeys is { Count: > 0 } keys) OriginalKey.Write(Path.Combine(mailRoot, OriginalKey.FileName), keys);
            string host = ThunderbirdProfileWriter.NewHost();
            var searches = SavedSearches.SavedSearchReturn.Export(pstPath, mailRoot, host, written.Folders, writer.Tags, (m, code, origin) => Collect(m, code, origin), token);
            if (writer.Tags.Entries.Count > 0)
            {
                var originals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var shared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                writer.Tags.Colour(PstMailReader.CategoryColours(pstPath, warnings, originals, shared), originals, shared);
                writer.Tags.Write(Path.Combine(mailRoot, TagTable.FileName));
                int plain = writer.Tags.Entries.Count(e => e.OutlookColor is null);
                if (plain > 0)
                    Collect($"{plain} categories have no colour. Thunderbird does not import a tag without one, so it shows them in grey.", "tag-without-colour", IssueOrigin.Destination);
            }

            if (tasks.Count > 0)
            {
                static bool CanLink(string id) => id.All(c => c is >= ' ' and < (char)127);
                Reverse.FollowUpCalendar.Write(Path.Combine(staging, Reverse.FollowUpCalendar.FileName),
                    tasks.ConvertAll(t => t.MessageId is { } id && (repeated.Contains(id) || !CanLink(id)) ? t with { MessageId = null } : t), DateTime.UtcNow);
                report.FollowUpTasks = tasks.Count;
                if (!FollowUpReturn.Holds(Path.Combine(staging, Reverse.FollowUpCalendar.FileName), tasks))
                    Collect($"\"{Reverse.FollowUpCalendar.FileName}\" does not hold every follow-up flag as it is in the PST.", "readback-mismatch", IssueOrigin.Converter);
            }

            var itemStores = ItemExport.Write(pstPath, staging, itemFolders, directory, (folder, code, text, origin, items) =>
            {
                // It says nothing about the mail of a mixed folder, so it must not count as a report about the folder.
                report.CurrentFolder = folder.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                report.NameSource(report.CurrentFolder, FolderPathDisplay.Join(folder.Path));
                report.RecordWarning(text, code, origin, items);
                onWarning?.Report(code, text, origin);
            }, token, ContactValuesInNotes);
            Locate(null, null, null);
            (report.ContactsExported, report.AppointmentsExported, report.TasksExported) = (itemStores.Contacts, itemStores.Appointments, itemStores.Tasks);
            foreach (PstItemFolder folder in itemFolders) known.UnionWith(folder.ContactRows.Concat(folder.CalendarRows).Select(row => (folder.Id, row)));

            // The import takes ".mbox" for the ending of a file when nothing else gives the name.
            var exact = Writing.OriginalFolderNames.Read(pstPath);
            string NameOf(uint id) => exact.GetValueOrDefault(id) ?? byId[id].Name;
            var named = written.Folders.Where(f => (f.Renamed || exact.ContainsKey(f.NodeId) || f.MboxFilePath.EndsWith(".mbox", StringComparison.OrdinalIgnoreCase)) && !byId[f.NodeId].IsTop).ToList();
            foreach (MboxFolderPlan folder in named)
                File.WriteAllBytes(folder.MboxFilePath + ".msf", MsfIndexWriter.Build(NameOf(folder.NodeId)));
            var files = written.Folders.ToDictionary(f => f.NodeId, f => Path.GetRelativePath(mailRoot, f.MboxFilePath).Replace('\\', '/'));
            var listed = written.Folders.Where(f => f.Moved || byId[f.NodeId].IsTop).Union(named).ToList();
            if (listed.Count > 0)
                FolderNameTable.Write(Path.Combine(mailRoot, FolderNameTable.FileName), listed.Select(f => new FolderNameEntry(files[f.NodeId], NameOf(f.NodeId),
                    FolderNameTable.FirstMailOf(f.MboxFilePath), f.Moved && byId[f.NodeId].ParentId is { } above ? files.GetValueOrDefault(above) : null, byId[f.NodeId].IsTop)));
            if (named.Count(f => f.Renamed || exact.ContainsKey(f.NodeId)) is > 0 and var renamed)
                Collect($"{renamed} folder(s) have a file with another name. Thunderbird shows the real name once the folder has been opened.", "folder-name-after-opening", IssueOrigin.Notice);
            ThunderbirdProfileWriter.Write(staging, Path.GetFileNameWithoutExtension(pstPath), writer.Tags.Entries, host, itemStores, fullOutput);

            BeforeReadback?.Invoke(staging);
            if (searches.Any(s => !s.Matches()))
                Collect("A saved search was not written correctly.", "readback-mismatch", IssueOrigin.Converter);
            readback.Finish(written.MboxFiles, (mail, code) =>
            {
                Locate(mail.Index < 0 ? null : mail.Folder.ToString(System.Globalization.CultureInfo.InvariantCulture), mail.Index < 0 ? null : mail.Index, null);
                Collect(MboxReadback.Describe(code), code, IssueOrigin.Converter);
            });
            foreach (var (kind, result) in readback.Signatures) report.AddSignature(kind, result);
            if (writer.OriginalKeys is { Count: > 0 } sealedWith && OriginalKey.Read(Path.Combine(mailRoot, OriginalKey.FileName)).Count != sealedWith.Count)
            {
                Locate(null, null, null);
                Collect($"\"{OriginalKey.FileName}\" does not hold every key.", MboxReadback.Mismatch, IssueOrigin.Converter);
            }
            foreach (uint folder in MboxReadback.Unaccounted(pstPath, known, reportedFolders, selected, token, itemsById).ToList())
            {
                Locate(folder.ToString(System.Globalization.CultureInfo.InvariantCulture), null, null);
                Collect("Items in this folder were neither exported nor reported.", MboxReadback.Mismatch, IssueOrigin.Converter);
            }

            foreach (MboxFolderPlan folder in written.Folders)
            {
                string source = SourceName(folder.NodeId);
                report.AddFolder(source, Path.GetRelativePath(staging, folder.MboxFilePath).Replace('\\', '/'), folder.Renamed);
                if (!folder.Moved && !byId[folder.NodeId].IsTop) continue;
                Locate(folder.NodeId.ToString(System.Globalization.CultureInfo.InvariantCulture), null, source);
                if (folder.Moved)
                    Collect("A folder lay deeper than Thunderbird on Windows can go. It is now beside the folder that it was in, and goes back into it on conversion to Outlook.", "folder-path-too-long", IssueOrigin.Converter);
                if (byId[folder.NodeId].IsTop) Collect("Mail at the top of the PST, outside every folder, is in a folder of its own. It goes back to the top on conversion to Outlook.", "folder-renamed", IssueOrigin.Destination);
            }
            string SourceName(uint id) => byId[id].IsTop ? PstMailReader.TopName : (byId[id].ParentId is { } above ? SourceName(above) + " / " : "") + byId[id].Name;

            stopwatch.Stop();
            Locate(null, null, null);
            token.ThrowIfCancellationRequested();
            string place = report.Outcome > RunOutcome.CompleteWithLimitations ? staging : fullOutput;
            if (OperatingSystem.IsWindows() && written.MboxFiles.Any(f => place.Length + f.Length - staging.Length + ".msf".Length > 259))
                Collect("The path of this export is too long for Thunderbird on Windows. Move the folder to a shorter place, such as C:\\Mail, before you import it.", "export-path-too-long", IssueOrigin.Notice);
            if (report.Outcome > RunOutcome.CompleteWithLimitations)
            {
                ThunderbirdProfileWriter.Relocate(staging, staging);
                staged.SetState(report.Outcome is RunOutcome.SourceDamaged or RunOutcome.SourceIncomplete ? StagedState.AwaitingAcceptance : StagedState.Withheld);
                report.AddPartial(staged);
                report.Complete(written, stopwatch.Elapsed, staged.DirectoryPath);
                return report;
            }

            // Build the published result BEFORE the move, so the move is the final throwable op.
            string[] publishedFiles = written.MboxFiles
                .Select(f => Path.Combine(fullOutput, Path.GetRelativePath(staging, f)))
                .ToArray();
            report.Complete(written with { MboxFiles = publishedFiles }, stopwatch.Elapsed);
            finished = true;

            // Re-check the destination immediately before publishing (TOCTOU): only remove an ALLOWED empty dir.
            if (allowEmptyDestination && Directory.Exists(fullOutput))
            {
                // Non-recursive deletion fails if another process added an entry.
                Directory.Delete(fullOutput, recursive: false);
                removedEmptyDestination = true;
            }
            staged.Publish(new[] { name }, n => n, moveDirectory: (from, to) => Publish(from, to, warnings, token));
            return report;
        }
        catch (Exception failure)
        {
            if (removedEmptyDestination)
            {
                try { Directory.CreateDirectory(fullOutput); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            if (finished && failure is not OperationCanceledException && staged.KeepFinishedOrRemove())
            {
                // Only the publishing failed. A long export must not be lost for that.
                var kept = new IOException(UserMessage.ForError(failure, "The export could not be given its final name.") +
                    $" All mail was exported and is in '{staged.DirectoryPath}'.", failure).Shown();
                kept.Data["Partials"] = new[] { staged.DirectoryPath };
                throw kept;
            }
            try { if (Directory.Exists(staged.DirectoryPath)) Directory.Delete(staged.DirectoryPath, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Preserve the original exception, including cancellation, if the warning sink fails.
                try { Collect($"Temporary mail files may remain in '{staged.DirectoryPath}'. Check after closing open files.", "staging-cleanup-failed", IssueOrigin.Converter); }
                catch { }
            }
            throw;
        }
    }

    private static void Publish(string staging, string destination, Action<string> warn, CancellationToken token)
    {
        // Windows also returns ERROR_ACCESS_DENIED when a child file is briefly open.
        // Retry the move only. Never remove a destination that appears between attempts.
        ReadOnlySpan<int> delays = [50, 100, 200, 400];
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                Directory.Move(staging, destination);
                return;
            }
            catch (IOException ex) when (OperatingSystem.IsWindows() &&
                (uint)ex.HResult is 0x80070005 or 0x80070020 or 0x80070021 &&
                Directory.Exists(staging) && !Path.Exists(destination))
            {
                if (attempt == delays.Length)
                    throw new IOException($"Could not publish the exported mail to '{destination}' after {attempt + 1} attempts. " +
                        $"Close any open files and check folder permissions (0x{ex.HResult:X8}).", ex).Shown();
                if (attempt == 0)
                    warn.Report("publish-retry", $"Windows blocked the final export folder rename (0x{ex.HResult:X8}). Retrying.", IssueOrigin.Notice);
                if (token.WaitHandle.WaitOne(delays[attempt]))
                    token.ThrowIfCancellationRequested();
            }
        }
    }
}
