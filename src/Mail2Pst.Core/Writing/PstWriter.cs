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

/// <summary>
/// Writes planned messages into one or more PST files, built from scratch via
/// <see cref="PSTFileFormat.PSTFile.CreateEmptyStore"/>. A single <see cref="PstOutputPlan"/>
/// may produce multiple physical files if it exceeds <see cref="PstOutputPlan.MaxSizeBytes"/>.
/// </summary>
public partial class PstWriter
{
    internal Action<PSTFile, PSTFolder, TaskRecord> WriteTaskCore { get; init; } = new TaskWriter().WriteTask;
    internal Action<PSTFile, PSTFolder, AppointmentRecord> WriteAppointmentCore { get; init; } = new AppointmentWriter().WriteAppointment;

    // Attachments below this never stream — running out of memory takes attachments of hundreds of MB.
    // internal (not const) so tests can lower it; production default is 16 MB.
    internal long StreamingThresholdBytes = 16L * 1024 * 1024;

    // Kill-switch: env var (read once on first use) forces the byte[] path for ALL attachments.
    private readonly bool _attachmentStreamingDisabled =
        Environment.GetEnvironmentVariable("MAIL2PST_NO_ATTACH_STREAM") is { Length: > 0 };

    // Holds the active WritePlan's cancellation token so the streaming attachment write (WriteAttachment ->
    // SetExternalProperty(Stream)) can honor it without threading a token through the token-less write delegate.
    // INVARIANT: set at the top of WritePlan and read only on that same WritePlan's (sequential) consumer thread.
    // ConversionRunner runs WritePlan calls sequentially, so this is single-active. REVISIT before any
    // multi-output / parallel WritePlan work — concurrent WritePlan calls on one PstWriter would race this field.
    private CancellationToken _activeCancellationToken;

    // built in WritePlan from the current streaming config
    private AttachmentWriter _attachmentWriter = null!;

    // Number of successfully-written messages between on-disk size checks.
    private readonly int _checkIntervalMessages;

    // Number of successfully-written messages between lightweight progress events
    // (decoupled from the flush/size-check interval so the GUI bar moves fluidly).
    private readonly int _progressIntervalMessages;

    // Parsed-but-not-yet-written messages buffered between the parser thread
    // and the PST-writer thread. Large enough to keep the writer busy during
    // brief parse stalls; small enough that we don't hold many messages in
    // memory simultaneously.
    private const int ParseQueueCapacity = 32;

    // The same limit for what those messages hold in memory. A message that is larger waits until it is alone.
    private const long ParseQueueBytes = 64L << 20;

    private sealed class QueueSpace
    {
        private long _used;

        internal static long SizeOf(MailMessage message) =>
            TextOf(message) + message.OwnedFiles.Sum(a => a.Content.IsTempFileBacked ? 0 : a.Content.Length);

        private static long TextOf(MailMessage message) => message.OriginalSize + message.KeptSize +
            2L * ((message.TextBody?.Length ?? 0) + (message.HtmlBody?.Length ?? 0) + (message.TransportHeaders?.Length ?? 0)) + message.AttachedMails.Sum(TextOf);

        internal void Take(long size, CancellationToken token)
        {
            using var wake = token.Register(() => { lock (this) Monitor.PulseAll(this); });
            lock (this)
            {
                while (_used > 0 && _used + size > ParseQueueBytes)
                {
                    token.ThrowIfCancellationRequested();
                    Monitor.Wait(this);
                }
                _used += size;
            }
        }

        internal void Give(long size)
        {
            lock (this)
            {
                _used -= size;
                Monitor.PulseAll(this);
            }
        }
    }

    /// <summary>For tests, see <see cref="PstPartManager.MostBlocks"/>.</summary>
    internal int MostBlocks { get; init; } = ushort.MaxValue + 1;

    public PstWriter(int checkIntervalMessages = 500, int progressIntervalMessages = 25)
    {
        if (checkIntervalMessages < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(checkIntervalMessages));
        }

        if (progressIntervalMessages < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(progressIntervalMessages));
        }

        _checkIntervalMessages = checkIntervalMessages;
        _progressIntervalMessages = progressIntervalMessages;
    }

    public List<string> WritePlan(PstOutputPlan plan, IEnumerable<PlannedMessage> messages, string outputDirectory, ConversionReport report, int totalMessages = -1, Action<ConversionProgressEvent>? onProgress = null, CancellationToken cancellationToken = default, DurableMemoryObserver? memoryObserver = null)
        => WritePlan(plan, messages, Array.Empty<PlannedContact>(), Array.Empty<IReadOnlyList<string>>(),
                     Array.Empty<PlannedTask>(), Array.Empty<IReadOnlyList<string>>(),
                     Array.Empty<PlannedAppointment>(), Array.Empty<IReadOnlyList<string>>(),
                     outputDirectory, report, totalMessages, onProgress, cancellationToken, memoryObserver);

    public List<string> WritePlan(PstOutputPlan plan, IEnumerable<PlannedMessage> messages,
        IReadOnlyList<PlannedContact> contacts, IReadOnlyList<IReadOnlyList<string>> contactFolders,
        string outputDirectory, ConversionReport report, int totalMessages = -1,
        Action<ConversionProgressEvent>? onProgress = null, CancellationToken cancellationToken = default,
        DurableMemoryObserver? memoryObserver = null)
        => WritePlan(plan, messages, contacts, contactFolders,
                     Array.Empty<PlannedTask>(), Array.Empty<IReadOnlyList<string>>(),
                     Array.Empty<PlannedAppointment>(), Array.Empty<IReadOnlyList<string>>(),
                     outputDirectory, report, totalMessages, onProgress, cancellationToken, memoryObserver);

    public List<string> WritePlan(PstOutputPlan plan, IEnumerable<PlannedMessage> messages,
        IReadOnlyList<PlannedContact> contacts, IReadOnlyList<IReadOnlyList<string>> contactFolders,
        IReadOnlyList<PlannedTask> tasks, IReadOnlyList<IReadOnlyList<string>> taskFolders,
        string outputDirectory, ConversionReport report, int totalMessages = -1,
        Action<ConversionProgressEvent>? onProgress = null, CancellationToken cancellationToken = default,
        DurableMemoryObserver? memoryObserver = null)
        => WritePlan(plan, messages, contacts, contactFolders,
                     tasks, taskFolders,
                     Array.Empty<PlannedAppointment>(), Array.Empty<IReadOnlyList<string>>(),
                     outputDirectory, report, totalMessages, onProgress, cancellationToken, memoryObserver);

    public List<string> WritePlan(PstOutputPlan plan, IEnumerable<PlannedMessage> messages,
        IReadOnlyList<PlannedContact> contacts, IReadOnlyList<IReadOnlyList<string>> contactFolders,
        IReadOnlyList<PlannedTask> tasks, IReadOnlyList<IReadOnlyList<string>> taskFolders,
        IReadOnlyList<PlannedAppointment> appointments, IReadOnlyList<IReadOnlyList<string>> appointmentFolders,
        string outputDirectory, ConversionReport report, int totalMessages = -1,
        Action<ConversionProgressEvent>? onProgress = null, CancellationToken cancellationToken = default,
        DurableMemoryObserver? memoryObserver = null)
    {
        // Pre-flight: if already cancelled, create nothing so DeletedFiles stays empty.
        cancellationToken.ThrowIfCancellationRequested();
        _activeCancellationToken = cancellationToken;
        _expected.Clear();
        _fieldNames.Clear();
        _attachmentWriter = new AttachmentWriter(StreamingThresholdBytes, _attachmentStreamingDisabled);

        var contactWriter = new ContactWriter();
        PSTFile? previousFile = null;
        int part = -1;
        int Part(PSTFile file)
        {
            if (!ReferenceEquals(previousFile, file)) { previousFile = file; part++; }
            return part;
        }
        void ExpectItem(PSTFile file, PSTFolder folder, object item, string? id)
        {
            var source = new SourceReference { Identifier = id ?? "" };
            _expected.Add(new(ItemReadback.Hash(Part(file), folder.NodeID.Value, ItemReadback.Expected(item)), false, source));
        }
        void ExpectDescribed(PSTFile file, PSTFolder folder, string? id) =>
            _expected.Add(new(ItemReadback.Hash(Part(file), folder.NodeID.Value, _described!), false, new SourceReference { Identifier = id ?? "" }));
        void Check(MailMessage message)
        {
            bool kept = NullCharacters.TakeOut(message);
            if (message.NullCharacters is not null)
            {
                if (kept) report.RecordWarning(message.Source, "This mail has NUL or other control characters that Outlook cannot hold. The texts are complete without them, and an export puts them back.", "control-characters-hidden", IssueOrigin.Notice);
                else report.RecordWarning(message.Source, "A text of this mail lost control characters.", "content-changed");
            }
            var (subject, _) = Titles(message);
            if (subject.Length > ShownSubjectLength)
                report.RecordWarning(message.Source, "Outlook shows only the start of this long subject. All of it is stored.", "subject-shown-shortened", IssueOrigin.Destination);
            if (LongName.Shorten(message) is { } whole)
            {
                if (whole) report.RecordWarning(message.Source, "The name of a person has more than 4,088 characters, at which Outlook crashes. The PST has its start, and the internet headers have all of it.", LongName.Code, IssueOrigin.Destination);
                else report.RecordWarning(message.Source, "The name of a person has more than 4,088 characters, at which Outlook crashes. The end of it is not in the PST.", "person-name-cut");
            }
            if (ReplyRecipientEntries.Of(message).Shortened)
            {
                if (ReplyRecipientEntries.AreInHeaders(message)) report.RecordWarning(message.Source, "This mail names more people to answer than Outlook can open. A reply in Outlook goes to the first of them. The internet headers have them all.", "reply-addresses-shortened", IssueOrigin.Destination);
                else report.RecordWarning(message.Source, "This mail names more people to answer than Outlook can open. Only the first of them are in the PST.", "reply-addresses-lost");
            }
            foreach (MailMessage attached in message.AttachedMails) Check(attached);
        }
        var partManager = new PstPartManager(
            plan.Name, outputDirectory, plan.MaxSizeBytes, _checkIntervalMessages,
            writeMessage: (file, folder, message) =>
            {
                Check(message);
                var (subject, topic) = Titles(message);
                _expected.Add(new(PstReadback.Of(message, Part(file), folder.NodeID.Value, subject, topic), message.ThreadIndex is not null, message.Source));
                WriteMessageCore(file, folder, message);
            },
            writeContact: (file, folder, contact) =>
            {
                contact.ModifiedUtc ??= DateTime.UtcNow;
                contact.UserFields = UserFieldWriter.Fit(contact.UserFields, _fieldNames);
                ExpectItem(file, folder, contact, contact.SourceCardId);
                contactWriter.WriteContact(file, folder, contact);
            },
            writeTask: (file, folder, task) =>
            {
                ExpectDescribed(file, folder, task.SourceId);
                WriteTaskCore(file, folder, task);
            },
            writeAppointment: (file, folder, appointment) =>
            {
                ExpectDescribed(file, folder, appointment.SourceId);
                WriteAppointmentCore(file, folder, appointment);
            })
        {
            PartMark = plan.PartMark,
            Categories = plan.PartCategories,
            CalendarColours = plan.CalendarColours,
            FolderNames = plan.FolderNames,
            OutgoingViews = plan.OutgoingViews,
            ToDoBar = plan.ToDoBar,
            MostBlocks = MostBlocks,
            Seen = plan.Searches is null ? null : plan.Searches.Seen,
            WriteSearches = plan.Searches is null ? null : (file, top, folders, first, split) =>
                plan.Searches.Write(file, top, folders, first, split, report)
        };
        ExpectedCategories = partManager.ExpectedCategories;
        ExpectedViews = partManager.ExpectedViews;
        var throttler = new ProgressThrottler(onProgress, totalMessages);

        // Producer thread parses MIME (CPU-bound); this consumer writes PST (I/O-bound).
        // The bounded channel back-pressures the parser so it can't race far ahead.
        using var cts = new CancellationTokenSource();
        using var queue = new BlockingCollection<PlannedMessage>(boundedCapacity: ParseQueueCapacity);
        var space = new QueueSpace();
        Exception? producerException = null;

        var producer = Task.Run(() =>
        {
            // Tracks the message currently being handed to the bounded queue. On cancel/fatal while the
            // queue is full, queue.Add throws OperationCanceledException with this message NOT enqueued —
            // so the consumer's drain loop never sees it. Dispose its (possibly temp-backed) attachments
            // here, or that one in-flight message's temp file would leak.
            PlannedMessage? inFlight = null;
            try
            {
                foreach (PlannedMessage msg in messages)
                {
                    inFlight = msg;
                    space.Take(QueueSpace.SizeOf(msg.Message), cts.Token);
                    queue.Add(msg, cts.Token);
                    inFlight = null;
                }
            }
            catch (OperationCanceledException)
            {
                if (inFlight is not null)
                    foreach (MailAttachment attachment in inFlight.Message.OwnedFiles)
                        attachment.Content.Dispose();
            }
            catch (Exception ex) { producerException = ex; }
            finally { queue.CompleteAdding(); }
        });

        bool cancelled = false;
        ExceptionDispatchInfo? faultCapture = null;
        ExceptionDispatchInfo? closeFault = null;
        try
        {
            // Pre-create all folders via the typed inventory so every source type gets the
            // correct leaf container class and an empty source still appears as an empty folder.
            var precreate = new List<FolderToPrecreate>();
            if (plan.IncludeEmptyFolders)
                foreach (var m in plan.SourceMappings)
                    precreate.Add(new FolderToPrecreate(m.TargetFolderPath, FolderItemTypeName.Note));
            foreach (IReadOnlyList<string> contactFolder in contactFolders)
                precreate.Add(new FolderToPrecreate(contactFolder, FolderItemTypeName.Contact));
            foreach (IReadOnlyList<string> taskFolder in taskFolders)
                precreate.Add(new FolderToPrecreate(taskFolder, FolderItemTypeName.Task));
            foreach (IReadOnlyList<string> appointmentFolder in appointmentFolders)
                precreate.Add(new FolderToPrecreate(appointmentFolder, FolderItemTypeName.Appointment));
            partManager.Begin(precreate);

            // Mail, contacts, tasks, appointments — ALL inside this try and the same open-store
            // lifecycle, so cancel/fatal cleanup (below) covers every item type.
            (string? currentSource, string? currentFolder, long estimatedOutputBytes) =
                WriteMailPhase(queue, space, partManager, throttler, report, cancellationToken, memoryObserver);

            WriteContactPhase(partManager, contacts, (file, folder, group) =>
            {
                ExpectItem(file, folder, group, group.SourceId);
                contactWriter.WriteGroup(file, folder, group);
            }, contactWriter, totalMessages, estimatedOutputBytes, report, onProgress, cancellationToken);

            WriteTaskPhase(partManager, tasks, totalMessages, estimatedOutputBytes, report, onProgress, cancellationToken);

            WriteAppointmentPhase(partManager, appointments, totalMessages, estimatedOutputBytes, report, onProgress, cancellationToken);

            partManager.Finish();
            throttler.Emit(report, currentSource, currentFolder, estimatedOutputBytes);
        }
        catch (OperationCanceledException)
        {
            // Cooperative cancel: stop, let `finally` close the handle, delete in-progress part below.
            cancelled = true;
            cts.Cancel();
        }
        catch (Exception ex)
        {
            // Fatal write/setup failure: capture (preserving stack), stop the producer, let
            // `finally` close the handle, delete the in-progress part below.
            faultCapture = ExceptionDispatchInfo.Capture(ex);
            cts.Cancel();
        }
        finally
        {
            producer.Wait();
            // Closing writes the last buffered bytes, so it can fail on a full disk or a locked file.
            // Finish the cleanup first; without a closed file the part is incomplete.
            try { partManager.Close(); }
            catch (Exception ex) { closeFault = ExceptionDispatchInfo.Capture(ex); }

            // Drain any messages still queued after a fatal error and dispose their
            // (possibly temp-backed) attachments so temp files don't linger.
            while (queue.TryTake(out PlannedMessage? leftover))
            {
                foreach (MailAttachment attachment in leftover.Message.OwnedFiles)
                    attachment.Content.Dispose();
            }
        }

        void DiscardPart(bool recordDeletion)
        {
            string path = partManager.CurrentPath;
            if (string.IsNullOrEmpty(path)) return;
            if (partManager.DeleteCurrentPart())
            {
                if (recordDeletion) report.RecordDeletedFile(path);
                return;
            }
            string warning = $"Could not remove incomplete PST '{path}'.";
            report.RecordWarning(new SourceReference { SourcePath = path, Identifier = "cleanup" }, warning, "output-cleanup-failed");
            try { onProgress?.Invoke(new WarningEvent(path, "cleanup", warning, "output-cleanup-failed")); }
            catch (Exception) { /* Preserve the original failure if the progress pipe closed. */ }
        }

        if (cancelled)
        {
            DiscardPart(recordDeletion: true);
            report.AddOutputFiles(partManager.OutputFiles.Where(p => !string.Equals(p, partManager.CurrentPath, StringComparison.Ordinal)));
            throw new OperationCanceledException(cancellationToken);
        }

        // Fatal path: consumer fault (faultCapture), producer/parse fault or a failed close. Handle closed,
        // so delete only the in-progress part (CurrentPath is always the newest part), keep
        // completed parts, rethrow the ORIGINAL exception so ConversionRunner emits `error`.
        ExceptionDispatchInfo? fatal = faultCapture
            ?? (producerException is not null ? ExceptionDispatchInfo.Capture(producerException) : null)
            ?? closeFault;
        if (fatal is not null)
        {
            DiscardPart(recordDeletion: false);
            report.AddOutputFiles(partManager.OutputFiles.Where(p => !string.Equals(p, partManager.CurrentPath, StringComparison.Ordinal)));
            fatal.Throw();
        }

        return partManager.OutputFiles.ToList();
    }

    // Per-message PST structural overhead not captured by the content byte counts below:
    // node B-tree entry (~128 B) + property-context heap for ~20 properties (~512 B) +
    // recipient table for 1-2 recipients (~256 B) + the fixed string properties WriteMessage
    // always sets — sender, PidTagInternetMessageId, In-Reply-To/References, conversation
    // topic ×2 (~512 B) + attachment subnode pointer table (~256 B) + block alignment/padding
    // (~384 B) ≈ 2048 B. An order-of-magnitude estimate, NOT a measurement — the on-disk
    // checkpoint in WritePlan is the authoritative backstop, so this only has to be roughly right.
    private const long PerMessageOverheadBytes = 2048;

    // Per-attachment overhead beyond the raw content bytes: the attachment subnode plus its
    // 8-12 metadata properties (long/short filename, display name, extension, MIME tag, method,
    // size, optional content-id/location/flags/hidden). Dwarfed by real attachment content for
    // typical messages; the backstop covers the rare many-tiny-inline-attachments case where
    // this flat constant under-counts the aggregate.
    private const long PerAttachmentOverheadBytes = 512;

    // MAPI bit flags for PidTagMessageFlags (MS-OXCMSG). Named here so the bit math
    // at the write sites reads intentionally instead of as raw hex.
    private const int MSGFLAG_READ = 0x0001;
    private const int MSGFLAG_HASATTACH = 0x0010;
    private const int MSGFLAG_UNSENT = 0x0008;

    internal static long EstimateMessageSize(MailMessage message)
    {
        // UTF-16, and stored three times: the subject, the subject without its mark, and the topic.
        long size = 6L * (message.Subject?.Length ?? 0);
        size += 2L * (message.Layout?.Length ?? 0);
        size += 2L * (message.TransportHeaders?.Length ?? message.MeasuredHeaderChars);

        // PidTagBody = GetPlainTextBody(message): TextBody verbatim if present, else the HTML→text
        // fallback (HtmlToPlainText output is always <= HtmlBody.Length). Estimate its char count
        // WITHOUT running the regex converter a second time (WriteMessage already runs it):
        // TextBody.Length when present, otherwise HtmlBody.Length as a cheap UPPER-BOUND proxy —
        // a deliberate slight over-count, safe for a cap estimate (splits early, not late).
        // PidTagBody is Unicode → 2 bytes/char.
        int plainTextChars = !string.IsNullOrEmpty(message.TextBody)
            ? message.TextBody!.Length
            : (message.HtmlBody?.Length ?? 0);
        size += 2L * plainTextChars;

        // PidTagHtml is written as UTF-8 BYTES in WriteMessage, not UTF-16 code units.
        if (!string.IsNullOrEmpty(message.HtmlBody))
            size += Encoding.UTF8.GetByteCount(message.HtmlBody);

        foreach (MailAttachment attachment in message.Protected is { } whole ? [whole.File] : message.Attachments)
            size += (attachment.Mail is { } mail ? EstimateMessageSize(mail) : attachment.Content.Length) + PerAttachmentOverheadBytes;

        return size + message.AttachedSize + message.OriginalSize + message.KeptSize + PerMessageOverheadBytes;
    }

    // Per-message write, extracted as an overridable seam so tests can inject a
    // deterministic write failure without contriving exotic message data. Production
    // behavior is unchanged — it simply calls WriteMessage. internal: visible to the
    // test assembly via InternalsVisibleTo("Mail2Pst.Core.Tests").
    /// <summary>What the files of the last <c>WritePlan</c> must hold, for <see cref="PstReadback"/>.</summary>
    internal IReadOnlyList<ExpectedMail> Expected => _expected;
    private readonly List<ExpectedMail> _expected = new();

    // What the next appointment or task must look like in the PST. It is worked out before anything of the item is
    // written, so that one with impossible values is left out and reported, and the rest of the conversion goes on.
    private List<string>? _described;
    private readonly HashSet<string> _fieldNames = new(StringComparer.OrdinalIgnoreCase);

    private static List<string> Describe(object item)
    {
        try { return ItemMark.Seal(item); }
        catch (Exception ex) when (ex is ArgumentException or ArithmeticException or InvalidOperationException) { throw new UnwritableItemException(ex); }
    }

    private sealed class UnwritableItemException(Exception inner) : Exception("The item has values that Outlook cannot store.", inner);
}
