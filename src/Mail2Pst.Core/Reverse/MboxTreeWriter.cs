// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Parsing.Mbox;
using Mail2Pst.Core.Parsing.Mime;
using MimeKit;

namespace Mail2Pst.Core.Reverse;

/// <summary>Result of writing the mbox tree: the mbox files created, folder count, and message count.</summary>
public sealed record MboxTreeWriteResult(
    IReadOnlyList<string> MboxFiles, int FoldersWritten, int MessagesWritten)
{
    /// <summary>The folders that have a file.</summary>
    internal IReadOnlyList<MboxFolderPlan> Folders { get; init; } = [];
}

/// <summary>
/// Writes a Thunderbird mail-folder tree to disk: a <c>.sbd</c>-nested mbox layout where each streamed
/// message becomes an mboxrd-escaped mbox entry carrying its <c>X-Mozilla-Status</c> / <c>-Status2</c> /
/// <c>-Keys</c> headers. Structure comes from a <see cref="MboxTreePlanner"/> plan; MIME body reconstruction
/// comes from the injected <see cref="IMimeReconstructor"/>. The writer owns the envelope
/// (<c>From </c> separator) and the three <c>X-Mozilla-*</c> header lines, which it writes as the FIRST
/// header lines of every entry so their position and formatting stay under its control.
/// </summary>
public sealed class MboxTreeWriter
{
    private static readonly byte[] FromMarker = Encoding.ASCII.GetBytes("From ");

    // Thunderbird reserves fixed-width blank space after "X-Mozilla-Keys: " so it can rewrite a message's
    // keywords in place. X_MOZILLA_KEYWORDS_BLANK_LEN = 80 in mozilla/releases-comm-central:
    // mailnews/base/src/nsMsgLocalFolderHdrs.h; the compactor right-pads the VALUE with spaces up to this
    // minimum. We reproduce the reserve so TB's in-place keyword edits behave. Applies ONLY to X-Mozilla-Keys
    // (Status/Status2 are already fixed-width via the x4 hex format / "00000000").
    private const int XMozillaKeywordsBlankLen = 80;

    private readonly IMimeReconstructor _reconstructor;

    /// <summary>The file and the bytes of the mail that was written last.</summary>
    internal (string Path, long Start, long End) LastEntry { get; private set; }
    /// <summary>The Message-ID of the last mail as Thunderbird reads it, or null when it has none.</summary>
    internal string? LastMessageId { get; private set; }
    /// <summary>The categories of all mail written so far.</summary>
    internal TagTable Tags { get; } = new();
    /// <summary>What the mails written so far are sealed with. The one of this PST comes first.</summary>
    internal IReadOnlyList<byte[]> OriginalKeys => (_reconstructor as MimeReconstructor)?.OriginalKey is { } own ? [own, .. _keys.Values] : [.. _keys.Values];
    private readonly SortedDictionary<string, byte[]> _keys = new(StringComparer.Ordinal);

    // Also an attached mail comes back as it was when the one around it was changed.
    private void KeepKeys(PstMailMessage message)
    {
        if (message.SealedWith is { } key) _keys[Convert.ToHexString(key)] = key;
        foreach (PstMailMessage inner in message.Attachments.Select(a => a.EmbeddedMessage).OfType<PstMailMessage>()) KeepKeys(inner);
    }

    public MboxTreeWriter(IMimeReconstructor reconstructor)
    {
        _reconstructor = reconstructor ?? throw new ArgumentNullException(nameof(reconstructor));
        if (reconstructor is MimeReconstructor own) own.Tags = Tags;
    }

    /// <param name="items">Lazy stream of read-back messages. Reconstruction/serialization happens
    /// one item at a time, so attachment OpenRead closures are invoked while the item is current.</param>
    /// <param name="folders">Every mail folder in the PST and the folders they are in (the structure authority —
    /// includes empty folders so <paramref name="includeEmpty"/> and structural parents can be honored).</param>
    /// <param name="includeEmpty">When true, empty LEAF folders are emitted as empty mbox files; structural
    /// parents are ALWAYS emitted regardless.</param>
    /// <param name="onMessageWritten">Optional callback invoked AFTER each message is successfully appended,
    /// with the item and the running written-count. Lets the export runner emit progress that reflects only
    /// messages actually on disk (a message that throws during reconstruction/serialization never ticks).</param>
    public MboxTreeWriteResult Write(
        IEnumerable<PstMailItem> items,
        IReadOnlyList<PlannedFolder> folders,
        string outputRoot,
        bool includeEmpty,
        Action<string>? onWarning = null,
        Action<PstMailItem, int>? onMessageWritten = null,
        System.Threading.CancellationToken token = default)
    {
        Directory.CreateDirectory(outputRoot);
        MboxTreePlan plan = MboxTreePlanner.Plan(folders, outputRoot, token);

        var created = new List<string>();
        var createdSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Scaffolding: structural parents ALWAYS (empty mbox + .sbd dir); empty leaves per includeEmpty.
        foreach (MboxFolderPlan fp in plan.Folders)
        {
            token.ThrowIfCancellationRequested();
            if (fp.IsStructuralParent)
            {
                Directory.CreateDirectory(fp.SbdDirPath!);
                EnsureMbox(fp.MboxFilePath, created, createdSet);
            }
            else if (includeEmpty || fp.HasFolders)
            {
                EnsureMbox(fp.MboxFilePath, created, createdSet);
            }
        }

        int messages = 0;
        // Keep the current folder's mbox open. Reopening it per message made antivirus
        // rescan the growing file on every close, slowing large folders several-fold.
        string? openPath = null;
        FileStream? open = _open = null;
        try
        {
            foreach (PstMailItem item in items)
            {
                token.ThrowIfCancellationRequested();
                string mboxPath = plan[item.FolderId].MboxFilePath;
                EnsureMbox(mboxPath, created, createdSet);
                if (open is null || !string.Equals(openPath, mboxPath, StringComparison.Ordinal))
                {
                    open?.Dispose();
                    open = null;
                    open = _open = new FileStream(mboxPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 1 << 16);
                    open.Seek(0, SeekOrigin.End);
                    openPath = mboxPath;
                }
                long start = open.Position;
                AppendMessage(open, item.Message, onWarning);   // throws (fatal) on reconstruct/serialize/write failure
                open.Flush();   // hand the complete entry to the OS before reporting it written
                LastEntry = (mboxPath, start, open.Position);
                messages++;
                onMessageWritten?.Invoke(item, messages);   // fires only AFTER a successful append
            }
        }
        finally { open?.Dispose(); }

        return new MboxTreeWriteResult(created, created.Count, messages) { Folders = plan.Folders.Where(f => createdSet.Contains(f.MboxFilePath)).ToList() };
    }

    private FileStream? _open;

    /// <summary>
    /// The <see cref="MailHash"/> of the mail that was just written; only while that is being reported. It uses the file
    /// as it is open, because a virus scanner reads a large file again whenever somebody opens it.
    /// </summary>
    internal string HashLastEntry()
    {
        var (_, start, end) = LastEntry;
        _open!.Position = start;
        try { return MailHash.Of(_open, end - start); }
        finally { _open.Position = end; }
    }

    private static void EnsureMbox(string path, List<string> created, HashSet<string> createdSet)
    {
        if (!createdSet.Add(path)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // A file that is there already belongs to another folder, whose name this system takes for the same.
        using (new FileStream(path, FileMode.CreateNew)) { }
        created.Add(path);
    }

    /// <summary>How many mails came back as their original, and how many were changed in the PST since they were converted.</summary>
    internal int Originals { get; private set; }
    internal int ChangedMails { get; private set; }
    internal int DamagedOriginals { get; private set; }
    /// <summary>The original of the last mail, when that is what was written.</summary>
    internal KeptSource? LastOriginal { get; private set; }
    /// <summary>The last mail has an original that no longer fits.</summary>
    internal bool LastChanged { get; private set; }

    private void AppendMessage(FileStream fs, PstMailMessage message, Action<string>? onWarning)
    {
        (LastOriginal, LastChanged) = (null, false);
        KeepKeys(message);
        bool unreadable = message.SealIsUnreadable;
        if (message.Kept is { } kept && !message.KeptIsOld)
        {
            using Stream? mail = message.OpenOriginal(out unreadable);
            if (mail is not null) { AppendOriginal(fs, message, mail, onWarning); KeptMail.Check(mail); Originals++; LastOriginal = kept; return; }
        }
        // For the signatures an edited mail stays one, whatever is damaged in it.
        bool edited = message.Kept is not null && message.KeptIsOld;
        LastChanged = edited && !message.SealIsUnreadable;
        bool damaged = unreadable || OriginalIsDamaged(message);
        if (damaged) ReportDamaged();
        using MimeMessage mime = _reconstructor.Reconstruct(message);
        // A damaged file of an attached mail shows itself only when its original is made.
        if (_reconstructor.TakeUnreadableOriginal() && !damaged && edited) ReportDamaged();
        else if (!damaged && message.Kept is not null)
        {
            ChangedMails++;
            LastChanged = true;
        }

        void ReportDamaged()
        {
            DamagedOriginals++;
            onWarning?.Report("original-damaged", "The kept original of an email is damaged in the PST. The email was made from what Outlook shows.", Reporting.IssueOrigin.Source);
        }

        LastMessageId = mime.Headers[HeaderId.MessageId]?.Trim() is { Length: > 0 } id ? id is ['<', .. var inner, '>'] ? inner : id : null;
        MozillaStatusHeaders h = MozillaStatusMapper.Map(message, onWarning, Tags,
            receiptHandled: message.ReadReceiptRequested == false && mime.Headers.Contains(HeaderId.DispositionNotificationTo));

        // Envelope separator (postmark-shaped) then the three writer-owned X-Mozilla-* header lines, written
        // RAW (not via MimeKit's header collection, which trims/folds trailing whitespace and would destroy
        // the X-Mozilla-Keys reserve). Status/Status2 are already fixed-width; the Keys VALUE is right-padded
        // with spaces to a minimum of XMozillaKeywordsBlankLen so Thunderbird can rewrite keywords in place.
        WriteAscii(fs, "From - " + Asctime(MailDate.Of(mime, "Date")?.Time) + "\r\n");
        WriteAscii(fs, "X-Mozilla-Status: " + h.Status + "\r\n");
        WriteAscii(fs, "X-Mozilla-Status2: " + h.Status2 + "\r\n");
        WriteAscii(fs, "X-Mozilla-Keys: " + h.Keys.PadRight(XMozillaKeywordsBlankLen) + "\r\n");

        // Serialize the reconstructed message (its own headers + body), then mboxrd-escape every line.
        using (var escaped = new MboxrdStream(fs))
            if (message.OutlookValues.Count == 0) mime.WriteTo(LineEnds.CrLf, escaped);
            else
            {
                using SpillableMessageBuffer bytes = KeptMail.Buffer(SpillAbove);
                using (var target = new BufferedStream(new KeptMail.Target(bytes))) mime.WriteTo(LineEnds.CrLf, target);
                using Stream written = KeptMail.Read(bytes);
                WriteValues(fs, message, written, "\r\n");
                written.Position = 0;
                written.CopyTo(escaped);
                KeptMail.Check(written);
            }

        // blank-line separator before the next From_ boundary. The library has written one for a mail without text.
        if (mime.Body is not TextPart { Text.Length: 0 }) WriteAscii(fs, "\r\n");
    }

    // After an edit nobody needs the original of the mail itself. A mail that is attached to it can still have one that counts.
    // An attached mail that was edited is called damaged too when the seal of its original is damaged, because nobody can tell an edit
    // from damage then, or when any part of it is damaged and the mail around it was not edited or has no original.
    private static bool OriginalIsDamaged(PstMailMessage mail) =>
        mail.Kept is not null && mail.KeptIsOld ? mail.Attachments.Any(a => a.EmbeddedMessage is { } inside && OriginalIsDamaged(inside)) : mail.KeptIsDamaged();

    private const int SpillAbove = 4 << 20;

    // They stand among the state, so the mail itself stays as it is.
    private void WriteValues(FileStream fs, PstMailMessage message, Stream mail, string end)
    {
        if (_reconstructor.ValueField(message, message.Key, Load, end) is { } text) WriteAscii(fs, OutlookValueField.Field + ":" + text);

        MimeMessage Load()
        {
            try { return OutlookValueField.Load(mail); }
            // A damaged file of ours can be the reason, and then that is what has to be said.
            catch (FormatException) { KeptMail.Check(mail); throw; }
        }
    }

    // The mail as it was before it went into the PST. Only the state is of now.
    private void AppendOriginal(FileStream fs, PstMailMessage message, Stream mail, Action<string>? onWarning)
    {
        HeaderList headers;
        try { headers = OutlookValueField.Fields(mail, _headerOptions); }
        catch (FormatException) { headers = []; }
        mail.Position = 0;
        var start = new byte[64 * 1024];
        ReadOnlySpan<byte> first = start.AsSpan(0, mail.ReadAtLeast(start, start.Length, throwOnEndOfStream: false));
        string end = first.IndexOf((byte)'\n') is >= 0 and var at && (at == 0 || first[at - 1] != '\r') ? "\n" : "\r\n";     // as in the mail itself

        LastMessageId = headers[HeaderId.MessageId]?.Trim() is { Length: > 0 } id ? id is ['<', .. var inner, '>'] ? inner : id : null;
        MimeReconstructor.ReportState(message, onWarning);
        DateTimeOffset? date = MailDate.Read(headers[HeaderId.Date])?.Time;
        MozillaStatusHeaders h = MozillaStatusMapper.Map(message, onWarning, Tags,
            receiptHandled: message.ReadReceiptRequested == false && headers.Contains(HeaderId.DispositionNotificationTo));
        WriteAscii(fs, "From - " + Asctime(date) + end + "X-Mozilla-Status: " + h.Status + end + "X-Mozilla-Status2: " + h.Status2 + end + "X-Mozilla-Keys: " + h.Keys.PadRight(XMozillaKeywordsBlankLen) + end);
        // The labels are tags by now. Without this they would come back after the user took one away.
        if (headers[GmailLabels.Field] is { } labels) WriteAscii(fs, GmailLabels.History + ": " + GmailLabels.Stamp(labels) + end);
        mail.Position = 0;
        if (message.OutlookValues.Count > 0) WriteValues(fs, message, mail, end);
        mail.Position = 0;
        int? level = Writing.PstWriter.Agrees(message.Priority ?? 0, message.Importance) ? OwnPriority.Needed(message.Priority, headers) : null;
        long place = level is null ? 0 : OwnPriority.PlaceIn(mail);
        if (level is { } first0 && place == 0) WriteAscii(fs, OwnPriority.Line(first0, end));
        mail.Position = 0;
        using (var escaped = new MboxrdStream(fs))
        {
            if (level is { } behind && place > 0)
            {
                var part = new byte[81920];
                byte before = 0;
                for (long left = place; left > 0;)
                {
                    int read = mail.ReadAtLeast(part.AsSpan(0, (int)Math.Min(left, part.Length)), 1);
                    escaped.Write(part, 0, read);
                    before = part[read - 1];
                    left -= read;
                }
                escaped.Write(Encoding.ASCII.GetBytes((before == '\n' ? "" : end) + OwnPriority.Line(behind, end)));
            }
            mail.CopyTo(escaped);
        }
        if (mail.Length > 0) mail.Position = mail.Length - 1;
        // An mbox file has no other way to end a mail than a line break.
        if (mail.Length == 0 || mail.ReadByte() != '\n') WriteAscii(fs, end);
        WriteAscii(fs, end);
    }

    private readonly ParserOptions _headerOptions = CreateHeaderOptions();
    private static ParserOptions CreateHeaderOptions()
    {
        ParserOptions options = ParserOptions.Default.Clone();
        options.MaxHeaderLength = MboxParser.MaxHeaderBytes;
        return options;
    }

    private static string Asctime(DateTimeOffset? date)
        => (date?.UtcDateTime ?? DateTime.UnixEpoch)
            .ToString("ddd MMM dd HH:mm:ss yyyy", CultureInfo.InvariantCulture);

    private static void WriteAscii(Stream fs, string s)
    {
        byte[] b = Encoding.ASCII.GetBytes(s);
        fs.Write(b, 0, b.Length);
    }

    // Write leading '>' bytes as they arrive. Only an incomplete "From " can
    // require buffering, even when a quoted line spans many MIME writes.
    internal sealed class MboxrdStream(Stream destination) : Stream
    {
        private bool _prefix = true;
        private int _matched;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() => destination.Flush();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> data)
        {
            while (!data.IsEmpty)
            {
                if (_prefix)
                {
                    if (_matched == 0 && data[0] == (byte)'>')
                    {
                        destination.WriteByte(data[0]);
                        data = data[1..];
                        continue;
                    }
                    if (data[0] == FromMarker[_matched])
                    {
                        data = data[1..];
                        if (++_matched < FromMarker.Length) continue;
                        destination.WriteByte((byte)'>');
                    }
                    EmitPending();
                    _prefix = false;
                }
                int newline = data.IndexOf((byte)'\n');
                if (newline < 0)
                {
                    destination.Write(data);
                    return;
                }
                destination.Write(data[..(newline + 1)]);
                data = data[(newline + 1)..];
                _prefix = true;
            }
        }

        private void EmitPending()
        {
            if (_matched > 0) destination.Write(FromMarker, 0, _matched);
            _matched = 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) EmitPending();
            base.Dispose(disposing);
        }
    }
}
