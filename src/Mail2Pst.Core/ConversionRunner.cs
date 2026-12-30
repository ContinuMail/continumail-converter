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
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Progress;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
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

        DetachedFiles? detached = string.IsNullOrWhiteSpace(config.DetachedFilesFolder) ? null : new(config.DetachedFilesFolder);

        string? settings = PrefsAccountReader.FolderOfSettings(config.ProfilePath);
        IReadOnlySet<string> ownAddresses = PrefsAccountReader.OwnAddresses(settings);

        // Mail that we exported from a PST can lie next to a table with the colours of its tags.
        var byTable = new Dictionary<string, (TagTable? Table, MsfEnrichmentOptions Options)>(StringComparer.Ordinal);
        var enrichmentOptions = new Dictionary<string, MsfEnrichmentOptions>(StringComparer.Ordinal);   // by mail file
        var invalidTables = new List<string>();
        for (int i = 0; i < plans.Count; i++)
        {
            report.CurrentOutput = i;
            plans[i].PartCategories = new(settings, report, config.IncludeAllCategories);
            foreach (var group in plans[i].SourceMappings.Select(m => m.Source.Path).Distinct().GroupBy(s => TagTable.PathFor(s) ?? "").ToList())
            {
                if (!byTable.TryGetValue(group.Key, out var known))
                {
                    TagTable? table = group.Key.Length == 0 ? null : TagTable.Read(group.Key);
                    report.ExportedTags.AddRange(table?.Entries ?? []);
                    byTable[group.Key] = known = (table, new()
                    {
                        TagResolver = MsfTagResolverFactory.Create(settings),
                        OwnAddresses = ownAddresses,
                        JunkHandling = config.JunkHandling,
                        DropExpunged = config.DropExpunged,
                    });
                }
                foreach (string source in group) enrichmentOptions[source] = known.Options;
                plans[i].PartCategories?.Register(group, known.Table);
                if (group.Key.Length == 0 || known.Table is not null) continue;
                report.RecordWarning(new SourceReference { SourcePath = group.Key, Identifier = "(tags)" }, InvalidTable, "tag-table-invalid");
                invalidTables.Add(group.Key);
            }
        }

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
            PstPartManager.EnsureOutputDoesNotExist(plan.Name, outputDirectory, plan.PartMark);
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
            foreach (string table in invalidTables.Distinct())
                onProgress(new WarningEvent(table, "(tags)", InvalidTable, "tag-table-invalid"));
        }

        // Track whether the "X disabled by --no-X" warning has already been emitted
        // so each is emitted exactly once even when multiple output groups carry those mappings.
        bool noTasksWarned = false;
        bool noAppointmentsWarned = false;

        // Gather all groups first so the optional shared colour list can include every calendar.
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
            FollowUpReturn followUps = FollowUpReturn.Find(plans, enrichmentOptions, settings, report, cancellationToken);
            Dictionary<string, CalendarRegistryEntry> calendars = string.IsNullOrEmpty(settings) ? []
                : CalendarRegistryReader.Read(Path.Combine(settings, "prefs.js")).ToDictionary(c => c.CalId);
            void AddSettings(PstOutputPlan plan, IReadOnlyList<string> path, string calendar)
            {
                CalendarRegistryEntry? entry = calendars.GetValueOrDefault(calendar);
                plan.CalendarColours.Add(path, calendar, entry?.Colour);
                plan.FolderNames.AddCalendar(path, calendar, entry?.DisplayName);
            }
            var books = new List<ListLinks.Book>();
            foreach (PstOutputPlan plan in plans)
            {
                report.CurrentOutput = bundles.Count;
                IEnumerable<PlannedMessage> plannedMessages = EnumeratePlannedMessages(plan, report, enrichmentOptions, followUps, detached, config.KeepOriginals, onProgress);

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
                    // Whatever is wrong with one address book may not cost the mail.
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        report.RecordSourceSkipped(book.Path, $"Address book skipped [{book.DisplayName}]: {ex.Message}", "address-book-read-failed");
                        continue;
                    }
                    books.Add(new(Path.GetFullPath(book.Path), bundles.Count, results.Select(r => r.Contact).OfType<ContactRecord>().ToList(), results.Select(r => r.Group).OfType<ContactGroup>().ToList()));
                    foreach (ContactReadResult r in results)
                    {
                        if (r.Success)
                        {
                            foreach (var w in r.Warnings.Classified())
                                report.RecordContactWarning($"[{book.DisplayName}] {w.Message}", w.Code, w.Origin);
                            if (r.Group is { } group)
                            {
                                if (group.Nickname is not null || group.Members.Exists(ContactWriter.IsNameless))
                                    report.RecordContactWarning($"[{book.DisplayName}] values of a mailing list that Outlook has no field for are in user-defined fields", "values-in-user-fields", IssueOrigin.Destination);
                                planned.Add(new PlannedContact { Group = group, TargetFolderPath = cm.TargetFolderPath });
                                continue;
                            }
                            ContactRecord contact = r.Contact!;
                            planned.Add(new PlannedContact { Contact = contact, TargetFolderPath = cm.TargetFolderPath });
                        }
                        else
                        {
                            if (r.BookFailed)
                                report.RecordSourceSkipped(book.Path, $"Address book skipped [{book.DisplayName}]: {r.Error}", "address-book-read-failed");
                            else if (r.IsBlank)
                                report.RecordContactSkipped(r.Source, r.Error!, "contact-empty", IssueOrigin.Destination);
                            else
                                report.RecordContactSkipped(r.Source, r.Error!, "contact-read-failed");
                        }
                    }
                }

                report.CurrentStore = "";

                // Shared per-plan calendar read cache: reads each store at most once
                // regardless of whether it is accessed by the task loop, the appointment loop,
                // or both. Cross-platform key: normalize path; on Windows fold case.
                var calendarReadCache = new Dictionary<string, CalendarReadResult>(
                    OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

                // A calendar of which every task is deleted has no mapping for tasks. So whoever comes first says it for both.
                var saidDeleted = new HashSet<(string, string)>();
                void SayDeleted(string store, RawCalendarRead cal)
                {
                    int deleted = (skipTasks ? 0 : cal.DeletedTasks) + (skipAppointments ? 0 : cal.DeletedEvents);
                    if (deleted > 0 && saidDeleted.Add((store, cal.CalId))) report.RecordCount("", "calendar-item-deleted-offline", IssueOrigin.Notice, deleted);
                }
                CalendarReadResult ReadCalendarStore(string storePath, Action<ForwardWarning> recordStoreWarning)
                {
                    string key = Path.GetFullPath(storePath);
                    if (!calendarReadCache.TryGetValue(key, out var r))
                    {
                        try { r = IcsCalendarReader.For(storePath).Read(storePath); }
                        catch (Exception ex) when (ex is IOException or InvalidDataException or SqliteException or UnauthorizedAccessException)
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
                        int taken = 0, left = 0;
                        EnterStore(tm.Source.StorePath + "\0" + FolderPathKey.Join(tm.TargetFolderPath), tm.TargetFolderPath);
                        var read = ReadCalendarStore(tm.Source.StorePath,
                            w => report.RecordTaskWarning(w.Message, w.Code, w.Origin));

                        // Filter to the specified calendar (or all calendars when CalId is empty).
                        IEnumerable<RawCalendarRead> cals = read.Of(tm.Source.CalId);

                        var taskAttResolver = new CalendarAttachmentResolver(ResolveCalendarAttachmentRoot(tm.Source, config));
                        foreach (RawCalendarRead cal in cals)
                        {
                            SayDeleted(tm.Source.StorePath, cal);
                            foreach (RawTodoGroup group in cal.TodoGroups)
                            {
                                if (followUps.Took(plan, tm.Source.StorePath, group.Master)) { taken++; continue; }   // the flag of a mail
                                left++;
                                // Per-item containment: a single malformed todo must never abort the whole
                                // conversion (mail/contacts/other calendars). Mirrors SqliteCalendarReader's
                                // per-row catch — calendar data is fully untrusted.
                                try
                                {
                                    TaskRecord? mapped = CalendarTaskMapper.Map(group, out IReadOnlyList<string> warns);
                                    foreach (var w in warns.Classified())
                                        report.RecordTaskWarning(w.Message, w.Code, w.Origin);
                                    var codes = warns.Classified().Select(w => w.Code).ToHashSet();
                                    if (mapped is null)
                                    {
                                        // Map returned null; the first warning (if any) describes the reason.
                                        report.RecordTaskSkipped(
                                            tm.Source.StorePath,
                                            warns.Count > 0 ? warns[0] : "unmappable task", "task-unmappable");
                                    }
                                    else
                                    {
                                        var items = mapped.Others.Prepend(mapped).ToList();
                                        bool fits = true;
                                        foreach (TaskRecord item in items)
                                        {
                                            if (!PstDates.Fits(item))
                                            {
                                                report.RecordTaskSkipped(tm.Source.StorePath, "A date is before 1601. A PST has no place for it.", "date-out-of-range");
                                                fits = false;
                                                continue;
                                            }
                                            ApplyCalendarAttachments(item, item.SourceAttachments, taskAttResolver,
                                                w => { codes.Add(w.Code); report.RecordTaskWarning(w.Message, w.Code, w.Origin); });
                                            report.RecordCalendarCategories(OutlookCategories.TagIdentity.Exact(item.Categories, item.UserFields));
                                            plannedTasks.Add(new PlannedTask
                                            {
                                                Task = item,
                                                TargetFolderPath = tm.TargetFolderPath,
                                            });
                                        }
                                        if (fits && ItemInventory.Missing(group, items, codes, () => report.RecordTaskWarning(ItemInventory.NotComparedMessage, ItemInventory.NotCompared)) is { Count: > 0 } missing)
                                            report.RecordTaskWarning(ItemInventory.Message(missing), ItemInventory.Code);
                                    }
                                }
                                catch (Exception ex) when (ex is not OperationCanceledException)
                                {
                                    report.RecordTaskSkipped(tm.Source.StorePath,
                                        $"task '{group.Master?.Id ?? "(unknown)"}' skipped: {ex.Message}", "task-mapping-failed");
                                }
                            }
                        }
                        if (taken > 0 && left == 0) continue;
                        taskFolders.Add(tm.TargetFolderPath);
                        AddSettings(plan, tm.TargetFolderPath, tm.Source.CalId);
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
                        AddSettings(plan, am.TargetFolderPath, am.Source.CalId);
                        EnterStore(am.Source.StorePath + "\0" + FolderPathKey.Join(am.TargetFolderPath), am.TargetFolderPath);
                        var read = ReadCalendarStore(am.Source.StorePath,
                            w => report.RecordAppointmentWarning(w.Message, w.Code, w.Origin));

                        // Filter to the specified calendar (or all calendars when CalId is empty).
                        IEnumerable<RawCalendarRead> cals = read.Of(am.Source.CalId);

                        var apptAttResolver = new CalendarAttachmentResolver(ResolveCalendarAttachmentRoot(am.Source, config));
                        foreach (RawCalendarRead cal in cals)
                        {
                            SayDeleted(am.Source.StorePath, cal);
                            foreach (RawEventGroup group in cal.EventGroups)
                            {
                                // Per-item containment: a single malformed event must never abort the whole
                                // conversion (mail/contacts/other calendars). Mirrors SqliteCalendarReader's
                                // per-row catch — calendar data is fully untrusted.
                                try
                                {
                                    AppointmentRecord? mapped = CalendarEventMapper.Map(group, out IReadOnlyList<string> warns, ownAddresses);
                                    foreach (var w in warns.Classified())
                                        report.RecordAppointmentWarning(w.Message, w.Code, w.Origin, w.Count);
                                    var codes = warns.Classified().Select(w => w.Code).ToHashSet();
                                    if (mapped is null)
                                    {
                                        // Map returned null; the first warning (if any) describes the reason.
                                        report.RecordAppointmentSkipped(
                                            am.Source.StorePath,
                                            warns.Count > 0 ? warns[0] : "unmappable event", "appointment-unmappable");
                                    }
                                    else
                                    {
                                        var items = mapped.Others.Prepend(mapped).ToList();
                                        bool fits = true;
                                        foreach (AppointmentRecord item in items)
                                        {
                                            if (!PstDates.Fits(item))
                                            {
                                                report.RecordAppointmentSkipped(am.Source.StorePath, "A date is before 1601. A PST has no place for it.", "date-out-of-range");
                                                fits = false;
                                                continue;
                                            }
                                            ApplyCalendarAttachments(item, item.SourceAttachments, apptAttResolver,
                                                w => { codes.Add(w.Code); report.RecordAppointmentWarning(w.Message, w.Code, w.Origin); });
                                            report.RecordCalendarCategories(OutlookCategories.TagIdentity.Exact(item.Categories, item.UserFields));
                                            plannedAppointments.Add(new PlannedAppointment
                                            {
                                                Appointment = item,
                                                TargetFolderPath = am.TargetFolderPath,
                                            });
                                        }
                                        if (fits && ItemInventory.Missing(group, items, codes, () => report.RecordAppointmentWarning(ItemInventory.NotComparedMessage, ItemInventory.NotCompared), ownAddresses) is { Count: > 0 } missing)
                                            report.RecordAppointmentWarning(ItemInventory.Message(missing), ItemInventory.Code);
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

                // After the comparison with the source, which has them.
                foreach (PlannedContact c in planned) if (NullInItems.TakeOut(c.Group ?? (object)c.Contact)) report.RecordContactWarning(NullInItems.Message, NullInItems.Code, IssueOrigin.Notice);
                foreach (PlannedTask t in plannedTasks) if (NullInItems.TakeOut(t.Task)) report.RecordTaskWarning(NullInItems.Message, NullInItems.Code, IssueOrigin.Notice);
                foreach (PlannedAppointment a in plannedAppointments) if (NullInItems.TakeOut(a.Appointment)) report.RecordAppointmentWarning(NullInItems.Message, NullInItems.Code, IssueOrigin.Notice);

                report.CurrentStore = "";
                bundles.Add((plan, plannedMessages, planned, contactFolders, plannedTasks, taskFolders, plannedAppointments, appointmentFolders));
            }

            // Thunderbird looks for a list in a list in all address books.
            HashSet<ContactRecord> links = ListLinks.Resolve(books, (book, code, message, origin) =>
            {
                report.CurrentOutput = book.Output;
                report.RecordContactWarning(message, code, origin);
            });
            foreach (var bundle in bundles) bundle.Planned.RemoveAll(c => c.Group is null && links.Contains(c.Contact));

            // Write each output group.
            for (int i = 0; i < bundles.Count; i++)
            {
                var bundle = bundles[i];
                report.CurrentOutput = i;
                cancellationToken.ThrowIfCancellationRequested();
                foreach (SourceMapping m in bundle.Plan.SourceMappings) bundle.Plan.FolderNames.Add(m.TargetFolderPath, m.Source.Path, m.Source.MsfPath);
                foreach (ContactMapping m in bundle.Plan.ContactMappings)
                    if (bundle.Plan.FolderNames.AddBook(m.TargetFolderPath, m.Source.Path)) report.RecordContactWarning("The name of an address book has characters that Outlook cannot show. The exact name is kept.", "invalid-folder-name", IssueOrigin.Notice);
                StagedOutput staged = StagedOutput.Create(outputDirectory, bundle.Plan.Name);
                try
                {
                    int before = report.TotalWrittenItems;
                    List<string> files = _writer.WritePlan(
                        bundle.Plan, bundle.PlannedMessages, bundle.Planned, bundle.ContactFolders,
                        bundle.PlannedTasks, bundle.TaskFolders, bundle.PlannedAppointments, bundle.AppointmentFolders,
                        staged.DirectoryPath, report, total, onProgress, cancellationToken, memoryObserver);

                    // Prove that every PST of this output opens and holds what we counted, before it gets its
                    // final name. A failure is not a cancellation, so it ends the run as a fatal error.
                    try { PstOutputVerifier.Verify(files, report.TotalWrittenItems - before); }
                    catch (Exception ex) { ex.Data["UnverifiedOutputs"] = files.ToArray(); throw; }
                    bundle.Plan.Searches?.Compare(files, report);
                    bundle.Plan.CalendarColours.Compare(files, report);
                    bundle.Plan.FolderNames.Compare(files, report);
                    report.RecordCount("", "calendar-color-kept", IssueOrigin.Notice, bundle.Plan.CalendarColours.Count);
                    report.RecordCount("", "invalid-folder-name", IssueOrigin.Notice, bundle.Plan.FolderNames.Calendars);
                    PstReadback.Compare(files, _writer.Expected, report, cancellationToken, _writer.ExpectedCategories, bundle.Plan.ToDoBar, _writer.ExpectedViews);
                    PstBlocks.Check(files, cancellationToken);

                    // These decide whether this output is published. An approximated colour does not hold it back: Outlook
                    // has no other, and the exact one was found again in the finished file.
                    report.RecordCount("", "category-name-unsupported", IssueOrigin.Converter, report.UnsupportedCategories.Count);
                    report.RecordCount("", "category-name-changed", IssueOrigin.Destination, report.ChangedCategories.Count);
                    report.RecordCount("", "category-name-shortened", IssueOrigin.Destination, report.ShortenedCategories.Count);
                    report.RecordCount("", "category-color-approximated", IssueOrigin.Destination,
                        report.OutputColours.Where(OriginalColours.Differs).Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
                    report.UnsupportedCategories.Clear();
                    report.ChangedCategories.Clear();
                    report.ShortenedCategories.Clear();
                    report.OutputColours.Clear();

                    RunOutcome outcome = report.OutcomeOf(i);
                    if (outcome <= RunOutcome.CompleteWithLimitations)
                        report.AddOutputFiles(staged.Publish(files.ConvertAll(f => Path.GetFileName(f)!)));
                    else
                    {
                        staged.SetState(outcome is RunOutcome.SourceDamaged or RunOutcome.SourceIncomplete ? StagedState.AwaitingAcceptance : StagedState.Withheld);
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
            report.RecordCount("", "read-state-missing", IssueOrigin.Notice, report.MailWithoutReadState);
            report.DefinedColours.ExceptWith(report.UsedColours.Select(c => c.Name));
            if (!config.IncludeAllCategories) report.RecordCount("", "unused-categories-omitted", IssueOrigin.Notice, report.DefinedColours.Count);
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
        if (!string.IsNullOrWhiteSpace(config.ProfilePath)) return PrefsAccountReader.FolderOfSettings(config.ProfilePath);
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
        (record.Attachments, record.UserFields) = WithLinks(InText(atts, record.BodyHtml), record.UserFields);
        foreach (var w in warns.Classified()) recordWarning(w);
        foreach (AppointmentException one in record.Exceptions.Where(x => x.SourceAttachments.Count > 0))
        {
            var (files, about) = resolver.ResolveAll(one.SourceAttachments, record.Subject);
            (one.Attachments, var links) = WithLinks(InText(files, one.BodyHtml ?? (one.Body is null ? record.BodyHtml : null)), Array.Empty<UserField>());
            one.HasFiles = one.Attachments.Any(f => (f.InlineData ?? (object?)f.LocalPath ?? f.PreservedReference) is not null);
            record.UserFields = record.UserFields.Concat(links.Select(f => new UserField($"{f.Name} on {one.OriginalInstance.OriginalStartLocal:yyyy-MM-dd}", f.Value))).ToList();
            foreach (var w in about.Classified()) recordWarning(w);
        }
    }

    // Overload for TaskRecord (same body; TaskRecord.Attachments / record.Subject).
    internal static void ApplyCalendarAttachments(
        TaskRecord record, IEnumerable<RawSideText> raw,
        CalendarAttachmentResolver resolver, Action<ForwardWarning> recordWarning)
    {
        var (atts, warns) = resolver.ResolveAll(raw, record.Subject);
        (record.Attachments, record.UserFields) = WithLinks(InText(atts, record.BodyHtml), record.UserFields);
        foreach (var w in warns.Classified()) recordWarning(w);
        // Outlook 16 shows a picture in the text of an appointment. Of a task it has the file in the list only.
        var about = new ForwardWarnings();
        if (record.Attachments.Any(a => a.InText)) about.Warn("task-picture-not-shown", $"task '{record.Subject}': Outlook does not show the picture in the text. The file is with the task");
        foreach (var w in about.Classified()) recordWarning(w);
    }

    // Who took a picture out of the text in Thunderbird must find its file in Outlook.
    private static IReadOnlyList<CalendarAttachment> InText(IReadOnlyList<CalendarAttachment> files, string? page)
    {
        if (!files.Any(f => f.Link is not null)) return files;
        string[] places = PictureLink.In(page);
        return [.. files.Select(f => f.Link is { } link && places.Any(link.Fits) ? f with { InText = true } : f)];
    }

    // Outlook shows a link to an https address. The address of any other is also in a field, where the user can see it.
    private static (IReadOnlyList<CalendarAttachment>, IReadOnlyList<UserField>) WithLinks(IReadOnlyList<CalendarAttachment> attachments, IReadOnlyList<UserField> fields)
    {
        var hidden = attachments.Where(a => a.PreservedReference is { } link && !link.StartsWith("https:", StringComparison.OrdinalIgnoreCase)).ToList();
        if (hidden.Count == 0) return (attachments, fields);
        return (attachments.Where(a => a.PreservedReference is not { } link || Uri.TryCreate(link, UriKind.Absolute, out _)).ToList(),
            fields.Concat(hidden.Select(a => new UserField("Attachment", a.PreservedReference!))).ToList());
    }

    private const string InvalidTable = "The file with the tag colours of this export is damaged or of another version. All tags kept their names.";

    // The user chose from a list, and Thunderbird or a backup can have written since. The PST has what was read, so new mail
    // is only good to know. With fewer mails than in the list, only the user knows whether that is right.
    /// <param name="before">Null when nobody could tell its size and time. Then the number of mails still counts.</param>
    /// <param name="deleted">How many of the mails that were read have the mark of a deleted one. Null when the user wants those too.</param>
    private static void CompareWithTheList(SourceConfig source, SourceState? before, int read, int? deleted, ConversionReport report)
    {
        SourceState? after = SourceState.Of(source.Path);
        bool changed = after != before;
        int missing = 0;
        if (source.Scanned is { } seen && (before is null || before.Bytes != seen.Bytes || seen.Modified is { } at && before.Modified != at.ToUniversalTime()))
        {
            (changed, missing) = (changed || before is not null, seen.Messages - read);
            // Thunderbird can have cleared deleted mail out of the file. That is no loss when nobody asked for it.
            if (deleted is { } now && seen.Deleted is { } then) missing = Math.Min(missing, seen.Messages - then - (read - now));
        }
        if (before is not null && (after is null || after.Bytes < before.Bytes))
            report.RecordIssue(new("source-changed-while-read", IssueOrigin.Unavailable, "", "Another program made this folder smaller while it was read. Close Thunderbird and convert again."), source.Path);
        else if (missing > 0)
            report.RecordIssue(new("source-lost-mail", IssueOrigin.Unavailable, "", "This folder has fewer messages than when it was scanned. Close Thunderbird and scan again.") { Count = missing }, source.Path);
        else if (changed)
            report.RecordIssue(new("source-changed", IssueOrigin.Notice, "", "This folder changed after the scan. The PST has what was in it when it was read."), source.Path);
    }

    private static IEnumerable<PlannedMessage> EnumeratePlannedMessages(
        PstOutputPlan plan, ConversionReport report, IReadOnlyDictionary<string, MsfEnrichmentOptions> options, FollowUpReturn followUps,
        DetachedFiles? detached, bool keepOriginals, Action<ConversionProgressEvent>? onProgress = null)
    {
        var others = new OtherFolders(keepOriginals);
        HashSet<string> filled = new(StringComparer.Ordinal), empty = new(StringComparer.Ordinal);
        foreach (SourceMapping mapping in plan.SourceMappings)
        {
            string folder = FolderPathKey.Join(mapping.TargetFolderPath);
            // A folder without a file can still list mail that another folder has.
            SourceEnrichmentContext? onlyIndex = mapping.Source.Type.Equals(FolderWithoutMail.Index, StringComparison.OrdinalIgnoreCase)
                ? SourceEnrichmentContext.ForIndex(mapping.Source.Path, options[mapping.Source.Path]) : null;
            if (FolderWithoutMail.Is(mapping.Source.Type) && onlyIndex is not { NotInFile: > 0 })
            {
                if (!FolderWithoutMail.Report(mapping.Source.Type, mapping.Source.Path, report)) empty.Add(folder);
                continue;
            }
            bool unread = false;
            MsfEnrichmentOptions enrichmentOptions = options[mapping.Source.Path];
            // Build optional .msf enrichment for this source (records attempted/degraded + any warning,
            // emitting a live WarningEvent through onProgress on degradation).
            SourceEnrichmentContext? enrichment = onlyIndex ??
                SourceEnrichmentContext.TryCreate(mapping.Source, enrichmentOptions, report, onProgress);

            bool finished = false, brokenOff = false;
            string? indexPath = onlyIndex is null ? mapping.Source.MsfPath : mapping.Source.Path;
            int read = 0, marked = 0, taken = 0, notRead = 0, unindexed = 0, unknownLabels = 0, unverifiedLabels = 0, deletedKept = 0, deletedDropped = 0, droppedByIndex = 0, reattached = 0, notInPlace = 0;

            // finally (not the natural foreach end) folds the per-message counts, so they survive early
            // disposal of this iterator (cancellation / split-cap stop / producer fault in the writer).
            try
            {
                IMailSourceParser parser = ParserRegistry.Get(mapping.Source.Type, keepOriginals);
                SourceState? before = onlyIndex is null ? SourceState.Of(mapping.Source.Path) : null;
                using IEnumerator<ParseResult> results = parser.Parse(mapping.Source.Path, null, enrichment is null ? null : enrichment.Lists).Concat(FromOtherFolders()).GetEnumerator();
                // Asked for only when the file was read to its end.
                IEnumerable<ParseResult> FromOtherFolders() { foreach (ParseResult mail in enrichment is null ? [] : others.Take(indexPath!, mapping.Source.Path, enrichment.RowsWithoutMail())) yield return mail; }

                bool found = false, isMaildir = mapping.Source.Type.Equals(MaildirStore.Type, StringComparison.OrdinalIgnoreCase);
                try { if (isMaildir) notInPlace = MaildirStore.NotRead(mapping.Source.Path); }
                catch (DirectoryNotFoundException) { }      // the reader says it
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { notInPlace = 1; }

                while (true)
                {
                    ParseResult result;
                    try
                    {
                        if (!results.MoveNext())
                        {
                            if (!found && onlyIndex is null && File.Exists(mapping.Source.Path) && new FileInfo(mapping.Source.Path).Length > 0)
                            {
                                var source = new SourceReference { SourcePath = mapping.Source.Path, Identifier = "(source)" };
                                const string text = "No mail was found in this file, although it is not empty.";
                                report.RecordWarning(source, text, "source-without-mail");
                                onProgress?.Invoke(new WarningEvent(source.SourcePath, source.Identifier, text, "source-without-mail"));
                                unread = true;
                            }
                            break;
                        }

                        result = results.Current;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        report.RecordSourceSkipped(mapping.Source.Path, ex.Message, "mailbox-read-failed");
                        unread = brokenOff = true;
                        break;
                    }

                    if (result.Message?.ListedBy is null) (found, read) = (true, read + 1); else taken++;

                    if (!result.Success)
                    {
                        report.RecordSkipped(result.Source, result.Error!, result.ErrorCode!);
                        unread = true;
                        notRead++;
                        continue;
                    }

                    List<string?> attached = detached?.AddTo(result.Message!) ?? [];
                    reattached += attached.Count;
                    foreach (var warning in result.Warnings.Classified())
                    {
                        // The mail has the file now, and no link.
                        if (warning.Code == "attachment-link-not-openable" && attached.Contains(warning.Message)) continue;
                        if (warning.Code == "content-type-malformed" && result.Message!.Kept is not null) continue;      // it comes back byte for byte
                        if (warning.Code != TextBehindEnd.Code) Say(warning);
                    }

                    void Say(ForwardWarning warning)
                    {
                        report.RecordWarning(result.Source, warning.Message, warning.Code, warning.Origin);
                        onProgress?.Invoke(new WarningEvent(result.Source.SourcePath, result.Source.Identifier, warning.Message, warning.Code));
                    }

                    MailMessage message = result.Message!;
                    if (message.IsExpunged && message.ListedBy is null) marked++;
                    if (keepOriginals && message.Kept is null && attached.Count == 0 && !result.Warnings.Classified().Any(w => w.Code == "header-size-limit"))
                        report.RecordWarning(result.Source, "The original bytes of this mail could not be kept. It can only come back in another form.", "original-not-kept");
                    enrichment?.Found(message);

                    OrphanVerdict verdict = enrichment?.Judge(message) ?? SourceEnrichmentContext.Judge(message, enrichmentOptions.DropExpunged);
                    bool mayHoldAnother = false;
                    if (verdict == OrphanVerdict.DropDeleted && message.MayHoldAnother) (verdict, mayHoldAnother) = (OrphanVerdict.Keep, true);
                    if (verdict == OrphanVerdict.DropDeleted)
                    {
                        deletedDropped++;
                        foreach (MailAttachment attachment in message.OwnedFiles)
                            attachment.Content.Dispose();
                        continue;
                    }

                    bool keep = enrichment?.Apply(message) ?? true;
                    if (!keep && message.MayHoldAnother) keep = mayHoldAnother = message.IsExpunged = true;
                    if (mayHoldAnother)
                        report.RecordWarning(result.Source, "This mail was deleted, but another mail can be in it, because the line between them is damaged. It was kept.", "deleted-mail-holds-more", IssueOrigin.Source);
                    else if (keep && message.HoldsAnother)
                        report.RecordWarning(result.Source, "Another mail is in the text of this one, because the line between them is damaged.", "mail-holds-more", IssueOrigin.Source);
                    if (!keep)
                    {
                        // Expunged-dropped: never yielded, so it never reaches the writer's finally
                        // (PstWriter.WritePlan) that disposes attachment streams per dequeued message —
                        // dispose here in the producer so the dropped message's streams don't leak.
                        droppedByIndex++;
                        foreach (MailAttachment attachment in message.OwnedFiles)
                            attachment.Content.Dispose();
                        continue;
                    }

                    // It says that the text is in the PST, so the mail has to be there.
                    foreach (var warning in result.Warnings.Classified().Where(w => w.Code == TextBehindEnd.Code)) Say(warning);
                    if ((message.LostItsEnd || DamageLog.HasHole(message)) && !result.Warnings.Classified().Any(w => w.Code == DamageLog.Code))
                        report.RecordWarning(result.Source, DamageLog.Text, DamageLog.Code, IssueOrigin.Source);

                    message.NotShown = message.IsExpunged || verdict == OrphanVerdict.KeepUnindexed;
                    if (message.IsExpunged) deletedKept++;
                    else if (verdict == OrphanVerdict.KeepUnindexed) unindexed++;

                    // Without a matching .msf row, the X-Mozilla-Keys header is the only tag record.
                    if (!message.MsfMatched) TakeKeywords(message);
                    foreach (MailMessage inner in message.AttachedMails) TakeAll(inner);     // no index has these
                    void TakeAll(MailMessage mail)
                    {
                        TakeKeywords(mail);
                        foreach (MailMessage inner in mail.AttachedMails) TakeAll(inner);
                    }
                    void TakeKeywords(MailMessage mail)
                    {
                        if (mail.MozillaKeywords.Count == 0) return;
                        foreach (string tag in enrichmentOptions.TagResolver.Resolve(mail.MozillaKeywords))
                            if (!mail.Categories.Contains(tag)) mail.Categories.Add(tag);
                        mail.TakeTagKeys(mail.MozillaKeywords, enrichmentOptions.TagResolver);
                        mail.TagDoubt = enrichmentOptions.TagResolver.DoubtOf(mail.MozillaKeywords);
                        mail.KeywordLeftOut = enrichmentOptions.TagResolver.LeavesOut(mail.MozillaKeywords);
                    }
                    if (message.KeywordLeftOut)
                        report.RecordWarning(result.Source, "A mail server marked this mail. Thunderbird shows no tag for it, so it became no category.", "server-keyword-omitted", IssueOrigin.Notice);
                    if (message.TagDoubt == TagDoubt.Unknown)
                        report.RecordWarning(result.Source, "A tag has no name in the Thunderbird settings. The name was read from its key, which does not say how Thunderbird showed it.", "category-name-unverified", IssueOrigin.Source);
                    else if (message.TagDoubt == TagDoubt.Standard)
                        report.RecordWarning(result.Source, "A standard tag has no name in the Thunderbird settings. It has its English name.", "category-name-may-differ", IssueOrigin.Notice);

                    if (followUps.Of(mapping.Source.Path, message) is { } returned)
                    {
                        message.FollowUp = returned.Flag with { Title = FollowUpCalendar.Same(returned.Flag.Title, message.Subject) ? null : returned.Flag.Title };
                        if (message.FollowUp.IsEmpty) message.FollowUp = null;       // such as a reminder without a flag that was dismissed
                        message.IsFlagged = returned.Flag.Status == FollowUpFlag.Flagged;
                        if (returned.TimeOmitted)
                            report.RecordWarning(result.Source, "The task of this mail has a time of day. Outlook shows only the day of a flag. The time is kept beside it.", "follow-up-time-omitted");
                        if (returned.StarDiffers)
                            report.RecordWarning(result.Source, "The task of this mail was finished or opened again in Thunderbird. The flag says the same, and not what the star says.", "follow-up-star-differs", IssueOrigin.Notice);
                    }

                    if (!NameReader(message))
                        report.RecordWarning(result.Source, "The source does not say who got this invitation. Outlook shows it without the buttons for an answer.", "meeting-reader-unknown", IssueOrigin.Notice);
                    bool NameReader(MailMessage mail)
                    {
                        foreach (MailMessage inner in mail.AttachedMails) NameReader(inner);
                        return MeetingReader.AddTo(mail, enrichmentOptions.OwnAddresses);
                    }

                    bool noReadState = message.ReadStateSource == ReadStateSource.None;
                    if (message.GmailStateLost || noReadState && message.GmailLanguageUnknown) unknownLabels++;
                    else if (noReadState) report.MailWithoutReadState++;
                    if (message.GmailLabelsUnverified) unverifiedLabels++;

                    if (message.IsReplied && message.IsForwarded)
                        report.RecordWarning(result.Source, "Outlook shows one last action. The forward is stored but not shown.", "forwarded-mark-hidden", IssueOrigin.Destination);

                    // Route junk into a top-level "Junk Email" folder when JunkHandling.Folder.
                    // Evaluated AFTER enrichment, which is what makes message.IsJunk authoritative.
                    IReadOnlyList<string> targetPath = JunkRouting.ResolveTargetFolderPath(
                        mapping.TargetFolderPath, message.IsJunk, enrichmentOptions.JunkHandling);

                    filled.Add(FolderPathKey.Join(targetPath));
                    yield return new PlannedMessage
                    {
                        Message = message,
                        TargetFolderPath = targetPath,
                        MovedFrom = targetPath.SequenceEqual(mapping.TargetFolderPath) ? null : mapping.TargetFolderPath,
                    };
                }
                finished = true;
                // The index of a Maildir folder can say that a mail with the mark is not deleted.
                if (onlyIndex is null && !brokenOff) CompareWithTheList(mapping.Source, before, read, enrichmentOptions.DropExpunged && !isMaildir ? marked : null, report);
                if (onlyIndex is not null) FolderWithoutMail.Report(mapping.Source.Type, mapping.Source.Path, report, taken);
                if (mapping.Source.Type.Equals("mbox", StringComparison.OrdinalIgnoreCase) && Parsing.Mbox.MboxShape.IsDamagedAtStart(mapping.Source.Path))
                    report.RecordCount(mapping.Source.Path, "mailbox-start-damaged", IssueOrigin.Source, 1);
                // Stars, tags and the rest are only in the index then, so nothing else shows that they were lost.
                if (isMaildir && found && string.IsNullOrWhiteSpace(mapping.Source.MsfPath))
                    report.RecordCount(mapping.Source.Path, "folder-index-missing", IssueOrigin.Notice, 1);
                // Only the index says what the mail server has. Without it nobody knows whether all of that is here.
                if (onlyIndex is null && string.IsNullOrWhiteSpace(mapping.Source.MsfPath) && (FolderWithoutMail.IsInServerStore(mapping.Source.Path) || FolderWithoutMail.IsInNewsStore(mapping.Source.Path)) && !File.Exists(mapping.Source.Path + ".msf"))
                    FolderWithoutMail.ReportNotOpened(mapping.Source.Path, report, ConversionReport.FolderListMissing);
                if (!found && !unread && mapping.Source.MsfPath is { Length: > 0 } index && MsfFolderSummary.Read(index) is { NeverOpened: true })
                    FolderWithoutMail.ReportNotOpened(mapping.Source.Path, report);
                else if (onlyIndex is null && !unread && notInPlace == 0 && enrichment?.NotInFile is null or 0) empty.Add(folder);
            }
            finally
            {
                report.RecordCount(mapping.Source.Path, "unindexed-mail-kept", IssueOrigin.Notice, unindexed);
                int elsewhere = finished && !brokenOff && onlyIndex is null ? enrichment?.Missing(notRead) ?? 0 : 0;     // a mail that could not be read is in the report
                if (elsewhere > 0)
                    report.RecordMissingMail(mapping.Source.Path, elsewhere, FolderWithoutMail.CanDownload(mapping.Source.Path, MsfFolderSummary.Read(indexPath!)), enrichment!.LostStoredMail());
                report.RecordCount(mapping.Source.Path, "mail-taken-from-other-folder", IssueOrigin.Notice, taken);
                // Nothing proves that it is the same mail, so it stays missing.
                if (finished && !brokenOff && enrichment is { NotInFile: > 0 })
                    report.RecordCount(mapping.Source.Path, "possible-copy-elsewhere", IssueOrigin.Notice, enrichment.CountMissing(id => others.HasMessageId(indexPath!, id)));
                report.RecordCount(mapping.Source.Path, "maildir-file-not-read", IssueOrigin.Converter, notInPlace);
                report.RecordCount(mapping.Source.Path, "detached-file-added", IssueOrigin.Notice, reattached);
                report.RecordCount(mapping.Source.Path, "deleted-mail-kept", IssueOrigin.Notice, deletedKept);
                report.RecordCount(mapping.Source.Path, "deleted-mail-excluded", IssueOrigin.Notice, deletedDropped + droppedByIndex);
                MsfEnrichmentResult counts = enrichment?.Result ?? new();
                report.RecordCount(mapping.Source.Path, "state-unassigned", IssueOrigin.Converter, counts.Unassigned);
                report.RecordCount(mapping.Source.Path, "gmail-language-unknown", IssueOrigin.Converter, unknownLabels);
                report.RecordCount(mapping.Source.Path, "gmail-labels-unverified", IssueOrigin.Notice, unverifiedLabels);
                counts.ExpungedDropped += deletedDropped;
                report.RecordEnrichmentCounts(counts);
            }
        }

        if (!plan.IncludeEmptyFolders)
            report.RecordCount("", "empty-folders-omitted", IssueOrigin.Notice,
                empty.Count(e => !filled.Contains(e) && !filled.Any(f => f.StartsWith(e + '\0', StringComparison.Ordinal))));
    }
}
