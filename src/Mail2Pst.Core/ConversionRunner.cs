// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Contacts;
using Mail2Pst.Core.Diagnostics;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Msf;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Progress;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using Microsoft.Data.Sqlite;

namespace Mail2Pst.Core;

/// <summary>
/// Ties together config -> mapping plan -> parsing -> PST writing -> report
/// for a full conversion run.
/// </summary>
public class ConversionRunner
{
    private readonly PstWriter _writer;

    public ConversionRunner(int checkIntervalMessages = 500, int progressIntervalMessages = 25)
    {
        _writer = new PstWriter(checkIntervalMessages, progressIntervalMessages);
    }

    public ConversionReport Run(ConversionConfig config, string outputDirectory, Action<ConversionProgressEvent>? onProgress = null, CancellationToken cancellationToken = default, DurableMemoryObserver? memoryObserver = null, int precomputedTotalMessages = -1, bool skipTasks = false, bool skipAppointments = false, Action<ConversionReport>? prepare = null)
    {
        // Validate the config up front (output names, duplicates, sizes, sources)
        // so problems fail loudly before any output file is created.
        ConfigValidator.Validate(config);

        var report = new ConversionReport();
        List<PstOutputPlan> plans = MappingEngine.BuildPlan(config);

        // Mirror-mode planning warnings (folder-name sanitization / collision disambiguation). Recorded
        // into the report now; the live WarningEvents are emitted after the ScanEvent below so the
        // documented event order (scan before any warning) is preserved.
        prepare?.Invoke(report);   // what the caller already knows is missing decides whether anything is published
        var planningWarnings = plans.SelectMany(p => p.PlanningWarnings.Classified()).ToList();
        for (int i = 0; i < plans.Count; i++)
        {
            report.CurrentOutput = i;
            foreach (var planningWarning in plans[i].PlanningWarnings.Classified())
                report.RecordWarning(new SourceReference { SourcePath = "", Identifier = "(mapping)" }, planningWarning.Message, planningWarning.Code, planningWarning.Origin);
        }

        var enrichmentOptions = new MsfEnrichmentOptions
        {
            TagResolver = MsfTagResolverFactory.Create(config.ProfilePath),
            JunkHandling = config.JunkHandling,
            DropExpunged = config.DropExpunged,
        };

        // Validate source types eagerly so an unsupported type fails loudly
        // before any output file is created, rather than mid-write.
        foreach (PstOutputPlan plan in plans)
        {
            foreach (SourceMapping mapping in plan.SourceMappings)
            {
                ParserRegistry.Get(mapping.Source.Type);
                report.NameSource(mapping.Source.Path, FolderPathDisplay.Join(mapping.TargetFolderPath));
            }
            // Files are written in a folder of their own, so look for taken names here and before any work.
            PstPartManager.EnsureOutputDoesNotExist(plan.Name, outputDirectory);
        }

        int total = 0;
        if (onProgress is not null)
        {
            if (precomputedTotalMessages >= 0)
            {
                // A caller that already counted (e.g. the GUI's preceding `scan`) passes the total here,
                // so a progress-mode convert skips a full second boundary pass over every source. When
                // omitted (-1, the default and the direct-CLI path) we count on demand as before.
                total = precomputedTotalMessages;
            }
            else
            {
                foreach (PstOutputPlan plan in plans)
                {
                    foreach (SourceMapping mapping in plan.SourceMappings)
                    {
                        try
                        {
                            total += ParserRegistry.Get(mapping.Source.Type).CountMessages(mapping.Source.Path);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            // best-effort: missing/unreadable source contributes 0 to the total
                        }
                    }
                }
            }
            onProgress(new ScanEvent(total));

            foreach (var planningWarning in planningWarnings)
                onProgress(new WarningEvent("", "(mapping)", planningWarning.Message, planningWarning.Code));
        }

        // Track whether the "X disabled by --no-X" warning has already been emitted
        // so each is emitted exactly once even when multiple output groups carry those mappings.
        bool noTasksWarned = false;
        bool noAppointmentsWarned = false;

        // Phase-1 assembly bundle: everything WritePlan needs for one output group, gathered
        // before ANY group is written, so the baked colour FAI (computed once, after all groups
        // are assembled) can be handed to every group's WritePlan call in phase 2.
        void EnterStore(string key, IReadOnlyList<string> folder)
        {
            report.NameSource(key, FolderPathDisplay.Join(folder));
            report.CurrentStore = key;
        }

        var bundles = new List<(
            PstOutputPlan Plan,
            IEnumerable<PlannedMessage> PlannedMessages,
            List<PlannedContact> Planned,
            List<IReadOnlyList<string>> ContactFolders,
            List<PlannedTask> PlannedTasks,
            List<IReadOnlyList<string>> TaskFolders,
            List<PlannedAppointment> PlannedAppointments,
            List<IReadOnlyList<string>> AppointmentFolders)>();

        try
        {
            foreach (PstOutputPlan plan in plans)
            {
                report.CurrentOutput = bundles.Count;
                IEnumerable<PlannedMessage> plannedMessages = EnumeratePlannedMessages(plan, report, enrichmentOptions, onProgress);

                // Assemble contacts for this output group before handing off to the writer.
                var planned = new List<PlannedContact>();
                var contactFolders = new List<IReadOnlyList<string>>();
                foreach (ContactMapping cm in plan.ContactMappings)
                {
                    contactFolders.Add(cm.TargetFolderPath);
                    EnterStore(cm.Source.Path, cm.TargetFolderPath);
                    IAddressBookReader reader = cm.Format == AddressBookFormat.ThunderbirdMab
                        ? new MorkAddressBookReader()
                        : new SqliteAddressBookReader();
                    var book = new AddressBook
                    {
                        DisplayName = cm.TargetFolderPath[^1],
                        Path = cm.Source.Path,
                        Format = cm.Format,
                    };
                    IEnumerable<ContactReadResult> results;
                    try { results = reader.Read(book).ToList(); }
                    catch (Exception ex) when (ex is IOException or SqliteException or UnauthorizedAccessException)
                    {
                        report.RecordSourceSkipped(book.Path, $"Address book skipped [{book.DisplayName}]: {ex.Message}", "address-book-read-failed");
                        continue;
                    }
                    foreach (ContactReadResult r in results)
                    {
                        if (r.Success)
                        {
                            foreach (var w in r.Warnings.Classified())
                                report.RecordContactWarning($"[{book.DisplayName}] {w.Message}", w.Code, w.Origin);
                            planned.Add(new PlannedContact { Contact = r.Contact!, TargetFolderPath = cm.TargetFolderPath });
                        }
                        else
                        {
                            if (r.BookFailed)
                                report.RecordSourceSkipped(book.Path, $"Address book skipped [{book.DisplayName}]: {r.Error}", "address-book-read-failed");
                            else
                                report.RecordContactSkipped(r.Source, r.Error!, "contact-read-failed");
                        }
                    }
                }

                report.CurrentStore = "";

                // Shared per-plan calendar read cache: reads each SQLite store at most once
                // regardless of whether it is accessed by the task loop, the appointment loop,
                // or both. Cross-platform key: normalize path; on Windows fold case.
                var calendarReadCache = new Dictionary<string, CalendarReadResult>(
                    OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

                CalendarReadResult ReadCalendarStore(string storePath, Action<ForwardWarning> recordStoreWarning)
                {
                    string key = Path.GetFullPath(storePath);
                    if (!calendarReadCache.TryGetValue(key, out var r))
                    {
                        try { r = new SqliteCalendarReader().Read(storePath); }
                        catch (Exception ex) when (ex is IOException or SqliteException or UnauthorizedAccessException)
                        {
                            report.RecordSourceSkipped(report.CurrentStore, $"Calendar store skipped [{storePath}]: {ex.Message}", "calendar-store-read-failed");
                            // Cache the failure too, so tasks and appointments count this store once.
                            return calendarReadCache[key] = new CalendarReadResult();
                        }
                        calendarReadCache[key] = r;
                        // Record store-level warnings once (not per-mapping). For a store backing BOTH a task
                        // and an appointment mapping, warnings are recorded via the first caller (task loop) —
                        // the appointment loop skips the cache miss branch entirely. Intentional, not a bug.
                        foreach (var warn in r.Warnings.Classified())
                            recordStoreWarning(warn);
                    }
                    return r;
                }

                // Assemble tasks for this output group.
                var plannedTasks = new List<PlannedTask>();
                var taskFolders = new List<IReadOnlyList<string>>();

                if (skipTasks && plan.TaskMappings.Count > 0 && !noTasksWarned)
                {
                    report.RecordTaskWarning("tasks disabled by --no-tasks", "tasks-excluded", IssueOrigin.Notice);
                    noTasksWarned = true;
                }
                else if (!skipTasks && plan.TaskMappings.Count > 0)
                {
                    foreach (TaskMapping tm in plan.TaskMappings)
                    {
                        taskFolders.Add(tm.TargetFolderPath);
                        EnterStore(tm.Source.StorePath + "\0" + FolderPathKey.Join(tm.TargetFolderPath), tm.TargetFolderPath);
                        var read = ReadCalendarStore(tm.Source.StorePath,
                            w => report.RecordTaskWarning(w.Message, w.Code, w.Origin));

                        // Filter to the specified calendar (or all calendars when CalId is empty).
                        IEnumerable<RawCalendarRead> cals = string.IsNullOrEmpty(tm.Source.CalId)
                            ? read.Calendars
                            : read.Calendars.Where(c => c.CalId == tm.Source.CalId);

                        var taskAttResolver = new CalendarAttachmentResolver(ResolveCalendarAttachmentRoot(tm.Source, config));
                        foreach (RawCalendarRead cal in cals)
                        {
                            foreach (RawTodoGroup group in cal.TodoGroups)
                            {
                                // Per-item containment: a single malformed todo must never abort the whole
                                // conversion (mail/contacts/other calendars). Mirrors SqliteCalendarReader's
                                // per-row catch — calendar data is fully untrusted.
                                try
                                {
                                    TaskRecord? mapped = CalendarTaskMapper.Map(group, out IReadOnlyList<string> warns);
                                    foreach (var w in warns.Classified())
                                        report.RecordTaskWarning(w.Message, w.Code, w.Origin);
                                    if (mapped is null)
                                    {
                                        // Map returned null; the first warning (if any) describes the reason.
                                        report.RecordTaskSkipped(
                                            tm.Source.StorePath,
                                            warns.Count > 0 ? warns[0] : "unmappable task", "task-unmappable");
                                    }
                                    else
                                    {
                                        ApplyCalendarAttachments(mapped, group.Master?.Attachments ?? new List<RawSideText>(), taskAttResolver,
                                            w => report.RecordTaskWarning(w.Message, w.Code, w.Origin));
                                        report.RecordCalendarCategories(mapped.Categories);
                                        plannedTasks.Add(new PlannedTask
                                        {
                                            Task = mapped,
                                            TargetFolderPath = tm.TargetFolderPath,
                                        });
                                    }
                                }
                                catch (Exception ex) when (ex is not OperationCanceledException)
                                {
                                    report.RecordTaskSkipped(tm.Source.StorePath,
                                        $"task '{group.Master?.Id ?? "(unknown)"}' skipped: {ex.Message}", "task-mapping-failed");
                                }
                            }
                        }
                    }
                }

                report.CurrentStore = "";

                // Assemble appointments for this output group.
                var plannedAppointments = new List<PlannedAppointment>();
                var appointmentFolders = new List<IReadOnlyList<string>>();

                if (skipAppointments && plan.AppointmentMappings.Count > 0 && !noAppointmentsWarned)
                {
                    report.RecordAppointmentWarning("appointments disabled by --no-appointments", "appointments-excluded", IssueOrigin.Notice);
                    noAppointmentsWarned = true;
                }
                else if (!skipAppointments && plan.AppointmentMappings.Count > 0)
                {
                    foreach (AppointmentMapping am in plan.AppointmentMappings)
                    {
                        appointmentFolders.Add(am.TargetFolderPath);
                        EnterStore(am.Source.StorePath + "\0" + FolderPathKey.Join(am.TargetFolderPath), am.TargetFolderPath);
                        var read = ReadCalendarStore(am.Source.StorePath,
                            w => report.RecordAppointmentWarning(w.Message, w.Code, w.Origin));

                        // Filter to the specified calendar (or all calendars when CalId is empty).
                        IEnumerable<RawCalendarRead> cals = string.IsNullOrEmpty(am.Source.CalId)
                            ? read.Calendars
                            : read.Calendars.Where(c => c.CalId == am.Source.CalId);

                        var apptAttResolver = new CalendarAttachmentResolver(ResolveCalendarAttachmentRoot(am.Source, config));
                        foreach (RawCalendarRead cal in cals)
                        {
                            foreach (RawEventGroup group in cal.EventGroups)
                            {
                                // Per-item containment: a single malformed event must never abort the whole
                                // conversion (mail/contacts/other calendars). Mirrors SqliteCalendarReader's
                                // per-row catch — calendar data is fully untrusted.
                                try
                                {
                                    AppointmentRecord? mapped = CalendarEventMapper.Map(group, out IReadOnlyList<string> warns);
                                    foreach (var w in warns.Classified())
                                        report.RecordAppointmentWarning(w.Message, w.Code, w.Origin);
                                    if (mapped is null)
                                    {
                                        // Map returned null; the first warning (if any) describes the reason.
                                        report.RecordAppointmentSkipped(
                                            am.Source.StorePath,
                                            warns.Count > 0 ? warns[0] : "unmappable event", "appointment-unmappable");
                                    }
                                    else
                                    {
                                        ApplyCalendarAttachments(mapped, group.Master?.Attachments ?? new List<RawSideText>(), apptAttResolver,
                                            w => report.RecordAppointmentWarning(w.Message, w.Code, w.Origin));
                                        report.RecordCalendarCategories(mapped.Categories);
                                        plannedAppointments.Add(new PlannedAppointment
                                        {
                                            Appointment = mapped,
                                            TargetFolderPath = am.TargetFolderPath,
                                        });
                                    }
                                }
                                catch (Exception ex) when (ex is not OperationCanceledException)
                                {
                                    report.RecordAppointmentSkipped(am.Source.StorePath,
                                        $"event '{group.Master?.Id ?? "(unknown)"}' skipped: {ex.Message}", "appointment-mapping-failed");
                                }
                            }
                        }
                    }
                }

                report.CurrentStore = "";
                bundles.Add((plan, plannedMessages, planned, contactFolders, plannedTasks, taskFolders, plannedAppointments, appointmentFolders));
            }

            // Compute the baked colour FAI ONCE, from the GLOBAL union of calendar/task category
            // names across every output group (report.CalendarCategoryNames was populated by
            // report.RecordCalendarCategories calls throughout phase 1, above) — plus the profile's
            // mail-tag colours (already global; read from prefs.js inside BuildXmlBytes). Baking the
            // same union into every PST means whichever one the user makes primary carries the full
            // category list (Outlook reads the master list from the primary store only).
            // Bake the yellow "Star" category whenever the conversion includes mail, so a
            // Thunderbird-starred message (surfaced as the "Star" category by the writer, not a
            // follow-up flag) renders in colour. The FAI is stamped before mail is streamed, so we
            // can't know here whether any message is actually starred; baking it for any mail
            // conversion is harmless (an unused category) and guarantees starred mail renders.
            bool hasMail = config.Outputs.Any(o => o.Sources is { Count: > 0 });
            byte[]? faiXml = CategoryFaiPlanner.BuildXmlBytes(
                config.ProfilePath, report.CalendarCategoryNames, includeStarCategory: hasMail);

            // Phase 2: write every output group now that the global FAI is known.
            for (int i = 0; i < bundles.Count; i++)
            {
                var bundle = bundles[i];
                report.CurrentOutput = i;
                cancellationToken.ThrowIfCancellationRequested();
                StagedOutput staged = StagedOutput.Create(outputDirectory, bundle.Plan.Name);
                try
                {
                    int before = report.TotalWrittenItems;
                    List<string> files = _writer.WritePlan(
                        bundle.Plan, bundle.PlannedMessages, bundle.Planned, bundle.ContactFolders,
                        bundle.PlannedTasks, bundle.TaskFolders, bundle.PlannedAppointments, bundle.AppointmentFolders,
                        staged.DirectoryPath, report, total, onProgress, cancellationToken, memoryObserver, faiXml);

                    // Prove that every PST of this output opens and holds what we counted, before it gets its
                    // final name. A failure is not a cancellation, so it ends the run as a fatal error.
                    try { PstOutputVerifier.Verify(files, report.TotalWrittenItems - before); }
                    catch (Exception ex) { ex.Data["UnverifiedOutputs"] = files.ToArray(); throw; }

                    RunOutcome outcome = report.OutcomeOf(i);
                    if (outcome <= RunOutcome.CompleteWithLimitations)
                        report.AddOutputFiles(staged.Publish(files.ConvertAll(f => Path.GetFileName(f)!)));
                    else
                    {
                        staged.SetState(outcome == RunOutcome.SourceDamaged ? StagedState.AwaitingAcceptance : StagedState.Withheld);
                        report.AddPartial(staged);
                    }
                }
                catch
                {
                    report.RemoveOutputFilesIn(staged.DirectoryPath);
                    if (staged.KeepFinishedOrRemove()) report.AddPartial(staged);
                    throw;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The writer already deleted the in-progress part and recorded that. Completed parts
            // stay in the partial folder, and outputs published earlier in this run stay published.
            report.MarkCancelled();
        }
        catch (Exception ex)
        {
            // Keep the original exception and include completed parts from earlier output groups.
            ex.Data["CompletedOutputs"] = report.OutputFiles.ToArray();
            ex.Data["Partials"] = report.Partials.Select(p => p.DirectoryPath).ToArray();
            throw;
        }

        return report;
    }

    // …/<profile>/calendar-data/local.sqlite → <profile>. Explicit ProfilePath wins. Returns null when the
    // store isn't under the expected calendar-data shape → local-file attachments become link-only (safe).
    internal static string? ResolveCalendarAttachmentRoot(CalendarSourceConfig source, ConversionConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.ProfilePath)) return config.ProfilePath;
        string? calDataDir = Path.GetDirectoryName(source.StorePath);
        if (calDataDir is null ||
            !string.Equals(Path.GetFileName(calDataDir), "calendar-data", StringComparison.OrdinalIgnoreCase))
            return null;
        return Path.GetDirectoryName(calDataDir);
    }

    internal static void ApplyCalendarAttachments(
        AppointmentRecord record, IEnumerable<RawSideText> raw,
        CalendarAttachmentResolver resolver, Action<string> recordWarning) =>
        ApplyCalendarAttachments(record, raw, resolver, (ForwardWarning w) => recordWarning(w.Message));

    internal static void ApplyCalendarAttachments(
        TaskRecord record, IEnumerable<RawSideText> raw,
        CalendarAttachmentResolver resolver, Action<string> recordWarning) =>
        ApplyCalendarAttachments(record, raw, resolver, (ForwardWarning w) => recordWarning(w.Message));

    // The resolve seam (unit-testable). subject used only for warning locality.
    internal static void ApplyCalendarAttachments(
        AppointmentRecord record, IEnumerable<RawSideText> raw,
        CalendarAttachmentResolver resolver, Action<ForwardWarning> recordWarning)
    {
        var (atts, warns) = resolver.ResolveAll(raw, record.Subject);
        record.Attachments = atts;
        foreach (var w in warns.Classified()) recordWarning(w);
    }

    // Overload for TaskRecord (same body; TaskRecord.Attachments / record.Subject).
    internal static void ApplyCalendarAttachments(
        TaskRecord record, IEnumerable<RawSideText> raw,
        CalendarAttachmentResolver resolver, Action<ForwardWarning> recordWarning)
    {
        var (atts, warns) = resolver.ResolveAll(raw, record.Subject);
        record.Attachments = atts;
        foreach (var w in warns.Classified()) recordWarning(w);
    }

    private static IEnumerable<PlannedMessage> EnumeratePlannedMessages(
        PstOutputPlan plan, ConversionReport report, MsfEnrichmentOptions enrichmentOptions,
        Action<ConversionProgressEvent>? onProgress = null)
    {
        foreach (SourceMapping mapping in plan.SourceMappings)
        {
            // Build optional .msf enrichment for this source (records attempted/degraded + any warning,
            // emitting a live WarningEvent through onProgress on degradation).
            SourceEnrichmentContext? enrichment =
                SourceEnrichmentContext.TryCreate(mapping.Source, enrichmentOptions, report, onProgress);

            // finally (not the natural foreach end) folds the per-message counts, so they survive early
            // disposal of this iterator (cancellation / split-cap stop / producer fault in the writer).
            try
            {
                IMailSourceParser parser = ParserRegistry.Get(mapping.Source.Type);
                using IEnumerator<ParseResult> results = parser.Parse(mapping.Source.Path).GetEnumerator();

                // 0-based per-ParseResult counter (success OR failure) so it stays aligned with
                // the boundary engine's physical-message indices / LiveOffsetFilter.KeepIndices.
                // Declared here so each source restarts at -1.
                int messageIndex = -1;

                while (true)
                {
                    ParseResult result;
                    try
                    {
                        if (!results.MoveNext())
                        {
                            break;
                        }

                        result = results.Current;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        report.RecordSourceSkipped(mapping.Source.Path, ex.Message, "mailbox-read-failed");
                        break;
                    }

                    // Advance on EVERY ParseResult (success or failure) — must come before any
                    // continue/break so the index stays aligned with keepIndices.
                    messageIndex++;

                    if (!result.Success)
                    {
                        report.RecordSkipped(result.Source, result.Error!, result.ErrorCode!);
                        continue;
                    }

                    foreach (var warning in result.Warnings.Classified())
                    {
                        report.RecordWarning(result.Source, warning.Message, warning.Code, warning.Origin);
                        onProgress?.Invoke(new WarningEvent(result.Source.SourcePath, result.Source.Identifier, warning.Message, warning.Code));
                    }

                    MailMessage message = result.Message!;

                    // Drop uncompacted dead copies (live-offset filter) BEFORE enriching: dead copies
                    // share an id with their live twin, so dropping them first leaves a clean unique-id
                    // set for enrichment. ShouldDropOrphan is pure — increment the counter here at the
                    // actual drop site (must-fix 1: not inside the predicate).
                    if (enrichment?.ShouldDropOrphan(messageIndex) == true)
                    {
                        enrichment.Result.OrphanedCopiesDropped++;
                        foreach (MailAttachment attachment in message.Attachments)
                            attachment.Content.Dispose();
                        continue;
                    }

                    bool keep = enrichment?.Apply(message) ?? true;
                    if (!keep)
                    {
                        // Expunged-dropped: never yielded, so it never reaches the writer's finally
                        // (PstWriter.WritePlan) that disposes attachment streams per dequeued message —
                        // dispose here in the producer so the dropped message's streams don't leak.
                        foreach (MailAttachment attachment in message.Attachments)
                            attachment.Content.Dispose();
                        continue;
                    }

                    // Without a matching .msf row, the X-Mozilla-Keys header is the only tag record.
                    if (!message.MsfMatched && message.MozillaKeywords.Count > 0)
                        foreach (string tag in enrichmentOptions.TagResolver.Resolve(message.MozillaKeywords))
                            if (!message.Categories.Contains(tag)) message.Categories.Add(tag);

                    // Route junk into a top-level "Junk Email" folder when JunkHandling.Folder.
                    // Evaluated AFTER enrichment, which is what makes message.IsJunk authoritative.
                    IReadOnlyList<string> targetPath = JunkRouting.ResolveTargetFolderPath(
                        mapping.TargetFolderPath, message.IsJunk, enrichmentOptions.JunkHandling);

                    yield return new PlannedMessage
                    {
                        Message = message,
                        TargetFolderPath = targetPath,
                    };
                }
            }
            finally
            {
                if (enrichment is not null)
                {
                    report.RecordEnrichmentCounts(enrichment.Result);
                }
            }
        }
    }
}
