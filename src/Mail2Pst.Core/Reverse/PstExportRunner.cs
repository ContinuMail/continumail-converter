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

    public PstExportRunner(Func<Action<string>?, IMimeReconstructor>? reconstructorFactory = null)
        => _reconstructorFactory = reconstructorFactory ?? (onWarning => new MimeReconstructor(onWarning));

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
                $"Output directory '{fullOutput}' already exists and is not empty; refusing to export into it.").Shown();

        var report = new ExportReport(fullOutput);

        // Two DISTINCT sinks: Collect writes report.Warnings (+ live warning stream). CollectSkip writes
        // report.Skipped ONLY (never report.Warnings — no double count) and forwards the STRUCTURED skip to
        // the live skip sink, so a consumer's warning and skip counts stay disjoint and match the report.
        var known = new HashSet<(uint, int)>();      // every item that was exported or skipped
        var reportedFolders = new HashSet<uint>();
        var codes = new List<string>();              // of the mail being written
        uint FolderId() => uint.TryParse(report.CurrentFolder, out uint id) ? id : 0;
        void Collect(string message, string code, IssueOrigin origin)
        {
            // This notice is about another spelling of a name. It must not explain a value that is missing.
            if (code != "stored-value-unverified" || origin != IssueOrigin.Notice) codes.Add(code);
            if (origin != IssueOrigin.Notice) reportedFolders.Add(FolderId());
            report.RecordWarning(message, code, origin);
            onWarning?.Report(code, message, origin);
        }
        var warnings = ExportIssues.Sink<string>(Collect);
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
        var inventory = PstMailReader.InspectFolders(pstPath, ExportIssues.Sink<string>((w, code, origin) =>
        {
            folderWarnings.Add(w);
            Collect(w, code, origin);
        }, Locate), countMessages: false, token);
        Locate(null, null, null);
        var folders = inventory.Where(f => selected == null || selected.Contains(f.Id)).Select(f => f.Path).ToList();
        if (selected != null && (selected.Count == 0 || folders.Count != selected.Count))
            throw new ArgumentException("Folder selection is empty or out of date. Preview the PST again.").Shown();

        string parent = Path.GetDirectoryName(fullOutput) ?? fullOutput;
        string name = Path.GetFileName(fullOutput);
        StagedOutput staged = StagedOutput.Create(parent, name);
        string staging = Path.Combine(staged.DirectoryPath, name);

        bool removedEmptyDestination = false, finished = false;
        try
        {
            using var readback = new MboxReadback.Session(pstPath, wait: BeforeReadback is not null, token);
            var conversionWarnings = new PstMailReader.WarningCap(warnings);
            IMimeReconstructor reconstructor = _reconstructorFactory(conversionWarnings.Add)
                ?? throw new InvalidOperationException("Reconstructor factory returned null.");
            var writer = new MboxTreeWriter(reconstructor);

            // Progress fires from the writer AFTER a successful append, so a message that throws never ticks.
            void Written(PstMailItem item, int count)
            {
                conversionWarnings.Finish();
                int index = report.CurrentIndex ?? -1;
                known.Add((FolderId(), index));
                readback.Add(new WrittenMail(writer.LastEntry.Path, writer.LastEntry.Start, writer.LastEntry.End, FolderId(), index, codes.Count == 0 ? [] : codes.ToArray()));
                onProgress?.Invoke(new ExportProgress(count, FolderPathDisplay.Join(item.FolderPath)));
            }

            // Pass 2: lazy stream straight into the writer (attachment OpenRead fires while the item is current;
            // no .ToList()). Skips flow to CollectSkip, warnings to Collect.
            MboxTreeWriteResult written = writer.Write(
                PstMailReader.EnumerateMessages(pstPath, ExportIssues.Sink<string>((w, code, origin) =>
                {
                    if (!folderWarnings.Remove(w)) Collect(w, code, origin);
                }, Locate), ExportIssues.Sink<ExportSkip>(CollectSkip), selected, token),
                folders, staging, includeEmpty, warnings, Written, token);

            BeforeReadback?.Invoke(staging);
            readback.Finish(written.MboxFiles, (mail, code) =>
            {
                Locate(mail.Index < 0 ? null : mail.Folder.ToString(System.Globalization.CultureInfo.InvariantCulture), mail.Index < 0 ? null : mail.Index, null);
                Collect(MboxReadback.Describe(code), code, IssueOrigin.Converter);
            });
            foreach (uint folder in MboxReadback.Unaccounted(pstPath, known, reportedFolders, selected, token).ToList())
            {
                Locate(folder.ToString(System.Globalization.CultureInfo.InvariantCulture), null, null);
                Collect("Mail in this folder was neither exported nor reported.", MboxReadback.Mismatch, IssueOrigin.Converter);
            }
            stopwatch.Stop();
            Locate(null, null, null);
            token.ThrowIfCancellationRequested();
            if (report.Outcome > RunOutcome.CompleteWithLimitations)
            {
                staged.SetState(report.Outcome == RunOutcome.SourceDamaged ? StagedState.AwaitingAcceptance : StagedState.Withheld);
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
