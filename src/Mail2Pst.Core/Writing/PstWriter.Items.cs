// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Mail2Pst.Core;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Diagnostics;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Progress;
using Mail2Pst.Core.Reporting;
using PSTFileFormat;

namespace Mail2Pst.Core.Writing;

public partial class PstWriter
{
    // Mail phase: the producer/consumer write loop, extracted VERBATIM from the former inline
    // WritePlan body (only parameterized + returning its final progress state so WritePlan can
    // emit the post-Finish progress event after the contact phase). Behaviour is byte-for-byte
    // unchanged for mail. estimatedOutputBytes is run-wide here; NEVER reset on split.
    private (string? currentSource, string? currentFolder, long estimatedOutputBytes) WriteMailPhase(
        BlockingCollection<PlannedMessage> queue, QueueSpace space, PstPartManager partManager, ProgressThrottler throttler,
        ConversionReport report, CancellationToken cancellationToken, DurableMemoryObserver? memoryObserver)
    {
        string? currentSource = null;
        string? currentFolder = null;
        long estimatedOutputBytes = 0;   // run-wide; NEVER reset on split
        int messagesSinceProgress = 0;

        foreach (PlannedMessage planned in queue.GetConsumingEnumerable())
        {
            space.Give(QueueSpace.SizeOf(planned.Message));
            currentSource = planned.Message.Source.SourcePath;
            currentFolder = FolderPathDisplay.Join(planned.TargetFolderPath);

            long messageSize = 0;
            bool preflight = true;
            try
            {
                // Cancellation BEFORE the predictive split so a cancelled run never
                // creates an extra part. Inside the try so finally always disposes this
                // dequeued message's attachments even if cancel fires before the write.
                cancellationToken.ThrowIfCancellationRequested();

                ValidateAttachmentSizes(planned.Message);
                messageSize = EstimateMessageSize(planned.Message);

                // Once the store may have changed, a failed write must invalidate this part.
                preflight = false;
                if (partManager.ShouldSplitBefore(planned.TargetFolderPath, messageSize))
                    partManager.FlushAndSplit();

                partManager.Write(planned.TargetFolderPath, planned.Message);
                partManager.Seen?.Invoke(planned);
                report.RecordConverted();
            }
            catch (Exception ex) when (preflight && IsRecoverableWriteError(ex))
            {
                report.RecordSkipped(planned.Message.Source, ex.Message, "message-preflight-failed");
                continue;
            }
            finally
            {
                foreach (MailAttachment attachment in planned.Message.OwnedFiles)
                    attachment.Content.Dispose();
            }


            estimatedOutputBytes += messageSize;
            partManager.OnWritten(messageSize);
            messagesSinceProgress++;
            if (messagesSinceProgress >= _progressIntervalMessages)
            {
                throttler.Emit(report, currentSource, currentFolder, estimatedOutputBytes);
                messagesSinceProgress = 0;
            }

            if (partManager.CheckpointDue)
            {
                partManager.Flush();
                memoryObserver?.Observe(partManager.SnapshotDurableMemory(report.ConvertedCount));
                throttler.Emit(report, currentSource, currentFolder, estimatedOutputBytes);
                partManager.ResumeAfterFlush();
            }
        }

        return (currentSource, currentFolder, estimatedOutputBytes);
    }

    // Contact phase: runs after the mail phase inside the SAME open-store lifecycle, reusing the
    // part manager's split/checkpoint machinery. Contact folders are pre-created in Begin so an
    // empty address book still yields an IPF.Contact folder. Emits additive contact progress
    // (Phase="contacts"); mail Converted/Total/Warnings/Skipped are preserved via the same report
    // accessors the mail phase reads.
    private void WriteContactPhase(PstPartManager partManager, IReadOnlyList<PlannedContact> contacts, Action<PSTFile, PSTFolder, ContactGroup> writeGroup, ContactWriter writer,
        int mailTotal, long mailEstimatedOutputBytes, ConversionReport report, Action<ConversionProgressEvent>? onProgress,
        CancellationToken cancellationToken)
    {
        int contactsTotal = contacts.Count;
        static long SizeOf(PlannedContact c) => c.Group is { } list ? 2048L + 300L * list.Members.Count + list.OfOutlook.Sum(v => (long)v.Data.Length) : EstimateContactSize(c.Contact);
        // Groups can hold each other, also from several address books. So those from the first to the last of them stay in one part, after all contacts.
        var linked = new HashSet<ContactGroup>(ReferenceEqualityComparer.Instance);
        foreach (ContactGroup outer in contacts.Select(c => c.Group).OfType<ContactGroup>())
            foreach (ContactGroup inner in outer.Members.Select(m => m.Inner).OfType<ContactGroup>()) { linked.Add(outer); linked.Add(inner); }
        int first = -1, last = -1;
        if (linked.Count > 0)
        {
            List<PlannedContact> sorted = [.. contacts.Where(c => c.Group is null), .. contacts.Where(c => c.Group is not null)];
            contacts = sorted;
            (first, last) = (sorted.FindIndex(c => c.Group is { } g && linked.Contains(g)), sorted.FindLastIndex(c => c.Group is { } g && linked.Contains(g)));
            if (first >= 0 && !partManager.Fits(contacts.Take(last + 1).Skip(first).Sum(SizeOf), last - first + 1)) first = last = -1;
        }
        for (int i = 0; i < contacts.Count; i++)
        {
            PlannedContact planned = contacts[i];
            cancellationToken.ThrowIfCancellationRequested();
            long size = SizeOf(planned);
            bool together = i > first && i <= last;
            if (!together && partManager.ShouldSplitBefore(planned.TargetFolderPath, i == first ? contacts.Take(last + 1).Skip(first).Sum(SizeOf) : size, i == first ? last - first + 1 : 1)) partManager.FlushAndSplit();
            if (i == first) foreach (PlannedContact one in contacts.Take(last + 1).Skip(first)) writer.Reserve(partManager.Current, one.Group!);
            if (planned.Group is { } holder)
                for (int lost = Unlink(holder, inner => writer.IsIn(partManager.Current, inner)); lost > 0; lost--)
                    report.RecordContactWarning("a mailing list in another one is in another PST file, so its members were put in its place", "group-link-lost");
            try
            {
                if (planned.Group is { } group) partManager.WriteGroup(planned.TargetFolderPath, group, writeGroup);
                else partManager.WriteContact(planned.TargetFolderPath, planned.Contact);
                report.RecordContactConverted();
            }
            catch (ConfigValidationException) { throw; } // collision = fatal
            partManager.OnWritten(size);
            // Additive contact progress: mail Converted/Total stay as-is (phase="contacts").
            onProgress?.Invoke(new ProgressEvent(
                Converted: report.ConvertedCount,
                TotalMessages: mailTotal,
                Warnings: report.WarningCount,
                Skipped: report.SkippedCount,
                CurrentSource: planned.Group?.SourceId ?? planned.Contact.SourceCardId,
                CurrentFolder: FolderPathDisplay.Join(planned.TargetFolderPath),
                EstimatedOutputBytes: mailEstimatedOutputBytes,
                ContactsConverted: report.ContactsConverted,
                ContactsTotal: contactsTotal,
                Phase: "contacts"));
            if (partManager.CheckpointDue)
            {
                partManager.Flush();
                partManager.ResumeAfterFlush();
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <summary>Puts the members of a list in its place when it is not in the same PST. The result is how many lists that was.</summary>
    private static int Unlink(ContactGroup group, Func<ContactGroup, bool> isHere)
    {
        if (group.Members.TrueForAll(m => m.Inner is null || isHere(m.Inner))) return 0;
        HashSet<ContactRecord> seen = new(ReferenceEqualityComparer.Instance);
        HashSet<ContactGroup> open = new(ReferenceEqualityComparer.Instance) { group };
        var members = new List<ContactRecord>();
        int lost = 0;
        Add(group);
        group.Members.Clear();
        group.Members.AddRange(members);
        return lost;

        void Add(ContactGroup from)
        {
            foreach (ContactRecord member in from.Members)
                if (member.Inner is not { } inner || isHere(inner)) { if ((from == group || member.Inner != group) && seen.Add(member)) members.Add(member); }
                else { lost++; if (open.Add(inner)) Add(inner); }
        }
    }

    // Task phase: runs after the contact phase inside the SAME open-store lifecycle, reusing the
    // part manager's split/checkpoint machinery. Task folders are pre-created in Begin so an
    // empty calendar still yields an IPF.Task folder. Emits additive task progress (Phase="tasks").
    private void WriteTaskPhase(PstPartManager partManager, IReadOnlyList<PlannedTask> tasks,
        int mailTotal, long mailEstimatedOutputBytes, ConversionReport report, Action<ConversionProgressEvent>? onProgress,
        CancellationToken cancellationToken)
    {
        int tasksTotal = tasks.Count;
        foreach (PlannedTask planned in tasks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long size;
            try
            {
                size = EstimateTaskSize(planned.Task);
                (DateTime? made, DateTime? changed) = (planned.Task.CreatedUtc, planned.Task.ModifiedUtc);
                planned.Task.ModifiedUtc ??= planned.Task.CreatedUtc ?? DateTime.UtcNow;
                planned.Task.CreatedUtc ??= planned.Task.ModifiedUtc;     // it was made then at the latest
                if (planned.Task.Mark is { } mark) planned.Task.Mark = mark with { Filled = ItemMark.FilledIn(made, changed, planned.Task.CreatedUtc, planned.Task.ModifiedUtc).ToList() };
                planned.Task.UserFields = UserFieldWriter.Fit(planned.Task.UserFields, _fieldNames);
                _described = Describe(planned.Task);
            }
            catch (Exception ex) when (IsRecoverableCalendarWriteError(ex))
            {
                report.RecordTaskSkipped(planned.Task.SourceId, ex.Message, "task-write-failed");
                continue;
            }
            if (partManager.ShouldSplitBefore(planned.TargetFolderPath, size)) partManager.FlushAndSplit();
            partManager.WriteTask(planned.TargetFolderPath, planned.Task);
            report.RecordTaskConverted();
            partManager.OnWritten(size);
            // Additive task progress: mail Converted/Total stay as-is (phase="tasks").
            onProgress?.Invoke(new ProgressEvent(
                Converted: report.ConvertedCount,
                TotalMessages: mailTotal,
                Warnings: report.WarningCount,
                Skipped: report.SkippedCount,
                CurrentSource: planned.Task.SourceId,
                CurrentFolder: FolderPathDisplay.Join(planned.TargetFolderPath),
                EstimatedOutputBytes: mailEstimatedOutputBytes,
                TasksConverted: report.TasksConverted,
                TasksTotal: tasksTotal,
                Phase: "tasks"));
            if (partManager.CheckpointDue)
            {
                partManager.Flush();
                partManager.ResumeAfterFlush();
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    // Appointment phase: runs after the task phase inside the SAME open-store lifecycle, reusing the
    // part manager's split/checkpoint machinery. Appointment folders are pre-created in Begin so an
    // empty calendar still yields an IPF.Appointment folder. Emits additive appointment progress (Phase="appointments").
    private void WriteAppointmentPhase(PstPartManager partManager, IReadOnlyList<PlannedAppointment> appointments,
        int mailTotal, long mailEstimatedOutputBytes, ConversionReport report, Action<ConversionProgressEvent>? onProgress,
        CancellationToken cancellationToken)
    {
        int appointmentsTotal = appointments.Count;
        foreach (PlannedAppointment planned in appointments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long size;
            try
            {
                size = EstimateAppointmentSize(planned.Appointment);
                planned.Appointment.HasNoStamps = planned.Appointment.CreatedUtc is null;
                (DateTime? made, DateTime? changed) = (planned.Appointment.CreatedUtc, planned.Appointment.ModifiedUtc);
                planned.Appointment.ModifiedUtc ??= planned.Appointment.CreatedUtc ?? DateTime.UtcNow;
                planned.Appointment.CreatedUtc ??= planned.Appointment.ModifiedUtc;     // it was made then at the latest
                if (planned.Appointment is { Mark: { } mark } a)
                    a.Mark = mark with { Filled = [.. ItemMark.FilledIn(made, changed, a.CreatedUtc, a.ModifiedUtc), .. a.Exceptions.SelectMany(x => ItemMark.FilledIn(x.CreatedUtc, x.ModifiedUtc, a.CreatedUtc, a.ModifiedUtc, ItemMark.DayOf(x.OriginalInstance.OriginalStartLocal) + " "))] };
                planned.Appointment.UserFields = UserFieldWriter.Fit(planned.Appointment.UserFields, _fieldNames);
                _described = Describe(planned.Appointment);
            }
            catch (Exception ex) when (IsRecoverableCalendarWriteError(ex))
            {
                report.RecordAppointmentSkipped(planned.Appointment.SourceId, ex.Message, "appointment-write-failed");
                continue;
            }
            if (partManager.ShouldSplitBefore(planned.TargetFolderPath, size)) partManager.FlushAndSplit();
            partManager.WriteAppointment(planned.TargetFolderPath, planned.Appointment);
            report.RecordAppointmentConverted();
            partManager.OnWritten(size);
            // Additive appointment progress: mail Converted/Total stay as-is (phase="appointments").
            onProgress?.Invoke(new ProgressEvent(
                Converted: report.ConvertedCount,
                TotalMessages: mailTotal,
                Warnings: report.WarningCount,
                Skipped: report.SkippedCount,
                CurrentSource: planned.Appointment.SourceId,
                CurrentFolder: FolderPathDisplay.Join(planned.TargetFolderPath),
                EstimatedOutputBytes: mailEstimatedOutputBytes,
                AppointmentsConverted: report.AppointmentsConverted,
                AppointmentsTotal: appointmentsTotal,
                Phase: "appointments"));
            if (partManager.CheckpointDue)
            {
                partManager.Flush();
                partManager.ResumeAfterFlush();
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    // A contact is far smaller than a mail message, apart from its photo and what Outlook had kept with it.
    private static long EstimateContactSize(ContactRecord c) => 2048L + (c.Photo?.Bytes.Length ?? 0) + c.FilesOfOutlook.Sum(f => f.Content.Length) + c.OfOutlook.Sum(v => (long)v.Data.Length);

    // A task is small; body is plain text (UTF-16 in PST → 2 bytes/char) + attachment bytes.
    internal static long EstimateTaskSize(TaskRecord t) =>
        2048L + (t.Body?.Length ?? 0) * 2L + EstimateAttachmentsSize(t.Attachments);

    // An appointment: fixed overhead + plain body (UTF-16, 2 bytes/char) + HTML body (2× char count —
    // conservative upper bound for split sizing, not UTF-8) + attachment bytes.
    internal static long EstimateAppointmentSize(AppointmentRecord a) =>
        2048L + (a.Body?.Length ?? 0) * 2L + (a.BodyHtml?.Length ?? 0) * 2L + EstimateAttachmentsSize(a.Attachments);

    // Attachment bytes for split sizing: inline decoded bytes, or the local-file length for ByValue
    // (LinkOnly carries no PST attachment row — its reference lives in the body, already counted).
    // Open local sources before rotation to catch missing, locked or oversized items early.
    private static long EstimateAttachmentsSize(IReadOnlyList<CalendarAttachment> atts)
    {
        long payload = 0, overhead = 0;
        foreach (CalendarAttachment att in atts)
        {
            long length;
            if (att.Kind == CalendarAttachmentKind.InlineBytes)
                length = att.InlineData?.LongLength ?? 0;
            else if (att.Kind == CalendarAttachmentKind.LocalFileByValue && att.LocalPath is not null)
                length = AttachmentContent.ReadableFileLength(att.LocalPath);
            else
                continue;
            payload = AddAttachmentLength(payload, att.FileName, length);
            overhead += PerAttachmentOverheadBytes;
        }
        return payload + overhead;
    }
}
