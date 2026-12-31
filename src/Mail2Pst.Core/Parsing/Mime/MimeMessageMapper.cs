// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Msf;
using MimeKit;
using MimeKit.Utils;

namespace Mail2Pst.Core.Parsing.Mime;

// ConversionRunner treats IOExceptions as unreadable sources. A temp storage fault
// must instead propagate to the writer so it discards the incomplete output.
internal sealed class AttachmentSpillException : Exception
{
    public AttachmentSpillException(Exception inner)
        : base("Could not save an attachment to temporary storage. Check free space and permissions.", inner) { }
}

/// <summary>
/// Maps a parsed MIME message into the converter's neutral <see cref="MailMessage"/> model
/// (subject, addresses, date, bodies, attachments, threading headers, read-state, importance).
/// Intended as a low-level building block for source parsers such as <c>MboxParser</c> and a
/// future <c>EmlParser</c> — it is public for reuse, NOT a stable end-user API; no backward-
/// compatibility is promised yet.
/// </summary>
public class MimeMessageMapper
{
    private readonly long _tempFileThresholdBytes;
    private readonly bool _measureOnly;
    internal Func<string> NewTempPath { get; init; } =
        () => Path.Combine(Path.GetTempPath(), $"mail2pst-{Guid.NewGuid()}");

    private const uint MozillaStatusRead = 0x0001;
    private const uint MozillaStatusReplied = 0x0002;
    private const uint MozillaStatusMarked = 0x0004;
    private const uint MozillaStatusExpunged = 0x0008;
    private const uint MozillaStatusForwarded = 0x1000;

    public MimeMessageMapper(long tempFileThresholdBytes = 4L * 1024 * 1024, bool measureOnly = false)
    {
        if (tempFileThresholdBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(tempFileThresholdBytes), tempFileThresholdBytes, "Temp-file threshold must be non-negative.");
        _tempFileThresholdBytes = tempFileThresholdBytes;
        _measureOnly = measureOnly;
    }

    // A PST has no place for a time before 1601, and the first one it has would be an invented date.
    internal static DateTimeOffset? ParseDate(MimeMessage mime) =>
        InPst(MailDate.Of(mime, "Date")?.Time);

    private static DateTimeOffset? InPst(DateTimeOffset? time) => time?.UtcDateTime >= Writing.PstWriter.MinFileTime ? time : null;

    // Each server that handles a message prepends a Received header ending in "; <date>", so the
    // topmost one is the final delivery. A hop with a missing or unreadable date is skipped in
    // favour of the next one down, which is still closer to delivery than the sender's Date.
    internal static DateTimeOffset? ParseLastHop(MimeMessage mime) => LastHop(mime, out _)?.Time;

    /// <param name="skipped">A later hop has a date that cannot be read.</param>
    internal static MailDate.Reading? LastHop(MimeMessage mime, out bool skipped)
    {
        skipped = false;
        foreach (string date in mime.Headers.Where(h => h.Id == HeaderId.Received).Select(h => MailDate.OfHop(h.Value)).OfType<string>())
        {
            if (MailDate.Read(date) is { } read && InPst(read.Time) is not null) return read;
            skipped |= !string.IsNullOrWhiteSpace(date);
        }
        return null;
    }

    /// <summary>Whether the last hop says this time, also as an earlier version read it.</summary>
    internal static bool IsLastHop(MimeMessage mime, DateTimeOffset delivered) =>
        ParseLastHop(mime) is { } hop && IsSameDelivery(hop, delivered) ||
        mime.Headers.Where(h => h.Id == HeaderId.Received && h.Value.Contains(';')).Select(h => MailDate.Earlier(h.Value[(h.Value.LastIndexOf(';') + 1)..])).FirstOrDefault(d => d is not null) is { } earlier && IsSameDelivery(earlier, delivered);

    /// <summary>Whether the versions before found a time in a Received field. Without one they stored the time of sending.</summary>
    internal static bool HadHop(MimeMessage mime) =>
        mime.Headers.Any(h => h.Id == HeaderId.Received && h.Value.Contains(';') && MailDate.Earlier(h.Value[(h.Value.LastIndexOf(';') + 1)..]) is not null);

    // Servers and mailboxes differ by seconds. A greater difference is another time.
    internal static bool IsSameDelivery(DateTimeOffset a, DateTimeOffset b) => (a - b).Duration() <= TimeSpan.FromMinutes(1);

    // Thunderbird local folders also use Delivery-Date when no hop supplies a date.
    internal static DateTimeOffset? ParseReceivedDate(MimeMessage mime) => ParseLastHop(mime) ?? InPst(ParseHeaderDate(mime, "Delivery-Date"));

    internal const string SeveralSenders = "additional-sender";

    public MailMessage Map(MimeMessage mime, SourceReference sourceRef, List<string> warnings) => Map(mime, sourceRef, warnings, null);

    /// <param name="gmailLanguage">The language of the Gmail labels in the whole file. Without it, those of this mail decide.</param>
    /// <param name="originalKeys">See <see cref="Reverse.OriginalKey"/>.</param>
    /// <param name="attached">Reads an attached mail. Null when it stays a file.</param>
    /// <param name="isAttached">This is one itself.</param>
    /// <param name="ownFile">It was in a file that holds nothing else.</param>
    internal MailMessage Map(MimeMessage mime, SourceReference sourceRef, List<string> warnings, Func<GmailLabels.Found>? gmailLanguage, Func<IReadOnlyList<byte[]>>? originalKeys = null, ProtectedMail.Source? source = null,
        Func<MessagePart, AttachmentContent, MailMessage?>? attached = null, bool isAttached = false, bool ownFile = false)
    {
        source ??= new(null);
        uint? mozillaStatus = ParseMozillaStatus(mime);
        var headers = _measureOnly ? null : new StringBuilder();
        int? ownPriority = isAttached ? null : OwnPriority.Take(mime);       // in an attached mail it is part of that one
        var values = Reverse.OutlookValueField.Read(mime, originalKeys);     // before anything changes the mail
        long headerChars = AppendHeaders(headers, InOriginalOrder(mime).Where(h => h != values?.Field));
        var (guessed, lost) = HeaderText.Repair(mime);   // after the headers were copied as they are
        if (MalformedType.Repair(mime))
            warnings.Warn("content-type-malformed", "The type of a part of this mail is not written as it must be. Outlook gets the nearest type. The export writes the old one again where that is safe.", Reporting.IssueOrigin.Notice);
        // Thunderbird's own state wins over the marks that mutt and similar programs leave.
        string otherStatus = mozillaStatus is null ? mime.Headers["X-Status"] ?? string.Empty : string.Empty;
        var authors = People(HeaderId.From);
        List<MailAddress> People(HeaderId field)
        {
            List<MailboxAddress> people = AddressField.Mailboxes(mime, field);
            if (AddressField.LeavesOut(mime, field, people))
                warnings.Warn("address-list-partial", $"The {field} field is damaged, and not every address in it could be read. The whole field is in the stored internet headers.");
            return people.Select(ToMailAddress).ToList();
        }
        if (authors.Count > 1)
            warnings.Warn("additional-from", "Outlook shows one author. All of them are stored and come back on export.", Reporting.IssueOrigin.Destination);
        var senders = People(HeaderId.Sender);
        // The export takes the stored field again, which can only be one.
        if (senders.Count > 1 && mime.Headers.Count(h => h.Id == HeaderId.Sender) == 1)
            warnings.Warn(SeveralSenders, "Outlook shows one sender. All of them are in the stored internet headers and come back on export.", Reporting.IssueOrigin.Destination);
        GmailState? gmail = mime.Headers[GmailLabels.Field] is { } labels &&
            !(mozillaStatus is not null && mime.Headers.Contains("X-Mozilla-Keys") && mime.Headers[GmailLabels.History] == GmailLabels.Stamp(labels))
            ? GmailLabels.Parse(labels, gmailLanguage?.Invoke()) : null;
        var (read, readSource) = ParseIsRead(mime, mozillaStatus, gmail, ownFile);
        var attachments = new List<MailAttachment>();
        // A mail with an original of Outlook gets the files in the order of that one.
        List<(MimePart, MimePart)>? swaps = Reverse.OriginalFormat.IsIn(mime.Body, out _) ? null : [];
        for (int other = Reverse.EscapedLinks.OtherInOutlook(mime.Body, swaps); other > 0; other--)
            warnings.Warn("inline-picture-not-shown", "Outlook does not show a picture in the text, or shows another one, because of how its link is written. The picture is in the mail.");
        Reverse.EscapedLinks.RemoveCopies(mime.Body);   // after the check: they show what Outlook shows
        // The original of Outlook says more than the mail that was made of it.
        AttachmentContent? entity = ProtectedMail.IsSigned(mime.Body) && source.Of((Multipart)mime.Body!, mime.Body) is { } untouched ? WriteSigned(untouched) : null;
        BodyMapper body;
        try { body = MapBody(mime, warnings, attachments, source, entity is not null, attached, swaps); }
        catch { entity?.Dispose(); throw; }
        var message = new MailMessage
        {
            Subject = ParseSubject(mime),
            From = authors.FirstOrDefault(),
            AdditionalFrom = authors.Skip(1).ToList(),
            Sender = senders.FirstOrDefault(),
            To = People(HeaderId.To),
            Cc = People(HeaderId.Cc),
            Bcc = People(HeaderId.Bcc),
            ReplyTo = People(HeaderId.ReplyTo),
            Date = ParseDate(mime),
            ReceivedDate = ParseReceivedDate(mime),
            TextBody = body.Text,
            HtmlBody = body.Html,
            Attachments = attachments,
            Layout = body.Layout,
            Receipt = ReceiptForm.Of(mime)?.Form,
            Meeting = MeetingForm.Of(mime)?.Form,
            Source = sourceRef,
            MessageId = ParseMessageId(mime),
            InReplyTo = ParseInReplyTo(mime),
            References = ParseReferences(mime),
            IsRead = read || isAttached && readSource == ReadStateSource.None,     // an attached mail has no state of its own
            ReadStateSource = readSource,
            GmailLanguageUnknown = gmail is { LanguageKnown: false },
            GmailStateLost = gmail is { DraftLost: true } || mozillaStatus is null && gmail is { StarLost: true },
            GmailLabelsUnverified = gmail is { Unverified: true },
            Categories = gmail?.Labels.ToList() ?? new(),
            IsReplied = (mozillaStatus & MozillaStatusReplied) is > 0 || otherStatus.Contains('A'),
            IsFlagged = (mozillaStatus & MozillaStatusMarked) is > 0 || otherStatus.Contains('F') || mozillaStatus is null && gmail is { Starred: true },
            IsForwarded = mozillaStatus is { } f3 && (f3 & MozillaStatusForwarded) != 0,
            IsExpunged = (mozillaStatus & MozillaStatusExpunged) is > 0 || otherStatus.Contains('D'),
            IsDraft = !isAttached && (mime.Headers.Contains(DraftInfo) || gmail is { Draft: true }),
            Importance = (MailImportance)Reverse.StoredHeaders.ImportanceOf(mime.Headers.ToList()),
            ImportanceField = (MailImportance)Reverse.StoredHeaders.ImportanceOf(mime.Headers.ToList()),
            PriorityField = Reverse.StoredHeaders.PriorityOf(mime.Headers),
            ShownImportance = ShownImportance(mime),
            Sensitivity = ParseSensitivity(mime),
            WasReceived = mime.Headers.Contains(HeaderId.Received),
            ReadReceiptRequested = mime.Headers.Contains(HeaderId.DispositionNotificationTo) ? !(mime.Headers.Contains(HeaderId.Received) && ReceiptHandled(mime)) : !isAttached && Reverse.StoredHeaders.DraftAsks(mime.Headers[DraftInfo], "receipt") ? true : null,
            DeliveryReceiptRequested = !isAttached && Reverse.StoredHeaders.DraftAsks(mime.Headers[DraftInfo], "DSN"),
            Expires = ParseHeaderDate(mime, "Expires") ?? ParseHeaderDate(mime, "Expiry-Date"),
            ThreadTopic = mime.Headers["Thread-Topic"] is { Length: > 0 } topic ? topic : null,
            ThreadIndex = ParseThreadIndex(mime),
            MozillaKeywords = (mime.Headers["X-Mozilla-Keys"] ?? string.Empty)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList(),
            TransportHeaders = headers is { Length: > 0 } ? headers.ToString() : null,
            MeasuredHeaderChars = headerChars,
            HeadersGuessed = guessed,
            HeadersLost = lost,
        };
        if (ownPriority is { } priority) message.TakePriority(priority);
        List<Header> valueFields = mime.Headers.Where(h => Reverse.OutlookValueField.Is(h.Field)).ToList();
        if (values is { } proven)
        {
            // A star that was set or taken away since is newer. And a copy in a folder is a mail of its own, without the flag of the attached one.
            bool newer = proven.Values.Any(Reverse.OutlookOnlyValues.IsFlag) && !(isAttached && message.IsFlagged == Reverse.OutlookOnlyValues.IsStarred(proven.Values));
            if (newer && !_measureOnly)
                warnings.Warn("outlook-values-not-used", "The follow-up flag that this mail had in Outlook as an attached mail was not used: its star was changed since the export, or it is a copy in a folder now.", Reporting.IssueOrigin.Notice);
            message.OutlookValues = newer ? proven.Values.Where(v => !Reverse.OutlookOnlyValues.IsFlag(v)).ToList() : proven.Values;
            if (proven.Values.FirstOrDefault(v => v.Set == Guid.Empty && v.Id == Reverse.OutlookOnlyValues.Delivered) is { Data.Length: 8 } delivered && BitConverter.ToInt64(delivered.Data) is >= 0 and < 2_650_467_744_000_000_000 and var ticks)
                message.ReceivedDate = new DateTimeOffset(DateTime.FromFileTimeUtc(ticks));
            message.ValueField = valueFields.IndexOf(proven.Field);
            message.OriginalSize += proven.Values.Sum(v => (long)v.Data.Length);
            if (isAttached) message.OriginalKey = proven.Key;     // the field is in the original of an attached mail
        }
        if (valueFields.Count > (values is null ? 0 : 1) && !_measureOnly)
            warnings.Warn("outlook-values-not-used", $"This mail has values that only Outlook has a place for, such as voting buttons or fields of your own. It was changed since the export, or the file \"{Reverse.OriginalKey.FileName}\" of the export is not with the mail. They are kept as text among the internet headers.", Reporting.IssueOrigin.Notice);
        if (Reverse.OriginalFormat.IsIn(mime.Body, out _))
        {
            Reverse.OriginalFormat? kept = Reverse.OriginalFormat.Read(mime.Body, originalKeys?.Invoke() ?? []);
            message.Original = kept?.For(message, contents: !_measureOnly);
            message.OriginalKey = kept?.SealedWith ?? message.OriginalKey;
            if (message.Original is not null) message.OriginalSize += kept!.Size;
            else if (!_measureOnly)
                warnings.Warn("original-format-not-used", $"This mail has a copy of itself in Outlook's own format, but it was changed since, or the file \"{Reverse.OriginalKey.FileName}\" of the export is not with the mail. It is converted as it is now.", Reporting.IssueOrigin.Notice);
            if (message.Original is { Rtf: not null } or { Bodies: not null }) message.Layout = null;
        }
        if (entity is not null) message.Protected = new ProtectedForm(ProtectedMail.SignedClass, new MailAttachment { IsMail = true, MimeType = ProtectedMail.SignedType, Content = entity });
        else if (message.Original is null && ProtectedMail.IsCms(mime.Body) && attachments is [{ Link: null } cms] && (_measureOnly || IsComplete(cms)))
        {
            message.Protected = new ProtectedForm(ProtectedMail.Class, cms);
            // Outlook stores no text beside such a mail. The note says that there was none, so that a text from another program is seen.
            if (!_measureOnly) message.Layout ??= ProtectedMail.NoteOf(message.TextBody, message.HtmlBody);
        }
        return message;

        static bool IsComplete(MailAttachment cms) { using Stream content = cms.Content.OpenRead(); return ProtectedMail.IsCompleteCms(content); }
    }

    private const string DraftInfo = "X-Mozilla-Draft-Info";

    // The library trims the text and drops tabs. Here only the space after the colon and the folding go.
    private static string? ParseSubject(MimeMessage mime) =>
        mime.Headers.FirstOrDefault(h => h.Id == HeaderId.Subject) is { } header ? ParseSubject(header) : null;

    internal static string ParseSubject(Header header)
    {
        string raw = Encoding.Latin1.GetString(header.RawValue).TrimEnd('\r', '\n');
        raw = System.Text.RegularExpressions.Regex.Replace(raw, "\r?\n[ \t]", " ");
        if (raw.StartsWith(' ')) raw = raw[1..];
        // An encoded word can hold an end of a line. A subject is one line.
        return System.Text.RegularExpressions.Regex.Replace(MimeKit.Utils.Rfc2047.DecodeText(Encoding.Latin1.GetBytes(raw)), "\r\n|\r|\n", " ");
    }

    // The field as it is, when it has more than IDs with spaces between them: commas, comments, an ID without its end.
    // The library leaves these out. Null when the list of IDs says it all.
    private static string? ReferencesOf(MimeMessage mime)
    {
        if (mime.Headers[HeaderId.References]?.Trim() is not { } value || !value.Contains('<')) return null;
        return value.Replace("><", "> <").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .All(id => id[0] == '<' && id[^1] == '>' && id.Count(c => c is '<' or '>') == 2) ? null : value;
    }

    internal static string? ParseMessageId(MimeMessage mime) => MessageIdNormalizer.NormalizeForJoin(mime.MessageId);

    internal static string? ParseReferences(MimeMessage mime) => ReferencesOf(mime) ??
        (mime.References.Count > 0 ? string.Join(" ", mime.References.Select(id => MessageIdNormalizer.NormalizeForJoin(id)).OfType<string>()) : null);

    internal static string? ParseInReplyTo(MimeMessage mime)
    {
        if (mime.Headers[HeaderId.InReplyTo] is not { } value) return null;
        string ids = string.Join(" ", MimeUtils.EnumerateReferences(value).Select(MessageIdNormalizer.NormalizeForJoin).OfType<string>());
        return ids.Length == 0 ? null : ids;
    }

    private static int ParseSensitivity(MimeMessage mime) => mime.Headers["Sensitivity"]?.Trim().ToLowerInvariant() switch
    {
        "personal" => 1,
        "private" => 2,
        "company-confidential" => 3,
        _ => 0,
    };

    internal static DateTimeOffset? ParseHeaderDate(MimeMessage mime, string field) =>
        MailDate.Of(mime, field)?.Time;

    private static byte[]? ParseThreadIndex(MimeMessage mime)
    {
        const int headerBytes = 22;
        if (mime.Headers["Thread-Index"] is not { } value) return null;
        var bytes = new byte[value.Length];
        return Convert.TryFromBase64String(value, bytes, out int length) && length >= headerBytes ? bytes[..length] : null;
    }

    // MimeKit files the top-level Content-* headers under the body entity. Their offsets tell where they were.
    internal static IEnumerable<Header> InOriginalOrder(MimeMessage mime)
    {
        IEnumerable<Header> all = mime.Body is null ? mime.Headers : mime.Headers.Concat(mime.Body.Headers);
        return all.All(h => h.Offset is not null) ? all.OrderBy(h => h.Offset) : all;
    }

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    // Rebuilds the top-level header block from the raw header bytes MimeKit kept, so the text is the
    // message's own (original field names, folding and encoded-words), not a re-serialization.
    // Thunderbird's X-Mozilla-* bookkeeping lines were never part of the delivered message and are left out,
    // except for the settings of a draft, which nothing else in a PST can hold.
    private static long AppendHeaders(StringBuilder? sb, IEnumerable<Header> headers)
    {
        long chars = 0;
        foreach (Header header in headers)
        {
            if (header.Field.StartsWith("X-Mozilla-", StringComparison.OrdinalIgnoreCase) &&
                !header.Field.Equals(DraftInfo, StringComparison.OrdinalIgnoreCase))
                continue;

            bool odd = PartFields.IsNoField(header);
            // A single carriage return inside a field would otherwise make a line that is no field.
            string value = System.Text.RegularExpressions.Regex.Replace(StoredLines(odd ? header.RawField : header.RawValue), "\r\n(?![ \t])", "\r\n ");
            chars += (odd ? 0 : header.Field.Length + 1L) + value.Length + 2; // colon and CRLF
            if (!odd) sb?.Append(header.Field).Append(':');
            sb?.Append(value).Append("\r\n");
        }
        return chars;
    }

    internal static string StoredLines(byte[] raw) => DecodeHeaderBytes(raw).Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n').Replace("\n", "\r\n");

    // Raw header bytes are ASCII in a conforming message; real archives also carry raw UTF-8 or a
    // legacy 8-bit charset. Latin-1 maps every byte, so the fallback never loses or throws.
    internal static string DecodeHeaderBytes(byte[] raw)
    {
        try { return StrictUtf8.GetString(raw); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(raw); }
    }

    // Measured in Thunderbird 162 and ESR 153.9.
    private static MailImportance? ShownImportance(MimeMessage mime)
    {
        MailImportance? number = !mime.Headers.Contains(HeaderId.XPriority) ? null : mime.XPriority switch
        {
            XMessagePriority.Highest or XMessagePriority.High => MailImportance.High,
            XMessagePriority.Low or XMessagePriority.Lowest => MailImportance.Low,
            _ => MailImportance.Normal,
        };
        MailImportance? word = mime.Headers["Priority"]?.Trim().ToLowerInvariant() switch
        {
            null => null,
            "high" or "urgent" or "highest" => MailImportance.High,
            "low" or "non-urgent" or "lowest" => MailImportance.Low,
            _ => MailImportance.Normal,
        };
        return number is not null && word is not null && number != word ? null : number ?? word ?? MailImportance.Normal;
    }

    private static bool ReceiptHandled(MimeMessage mime) =>
        uint.TryParse(mime.Headers["X-Mozilla-Status2"]?.Trim(), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out uint flags) &&
        (flags & (uint)Msf.MsfMessageFlags.ReceiptHandled) != 0;

    private static uint? ParseMozillaStatus(MimeMessage mime)
    {
        string? value = mime.Headers["X-Mozilla-Status"];
        if (value is null) return null;
        return uint.TryParse(value.Trim(), System.Globalization.NumberStyles.HexNumber,
                             System.Globalization.CultureInfo.InvariantCulture, out uint flags)
            ? flags
            : null; // malformed -> null, same fall-through tolerance as before
    }

    // Thunderbird's own state is newer than the label, and both are newer than the mark of a mail server.
    private static (bool Read, ReadStateSource Source) ParseIsRead(MimeMessage mime, uint? mozillaStatus, GmailState? gmail, bool ownFile)
    {
        // Mozilla nsMsgMessageFlags.h: Read = 0x0001, New = 0x10000 (NOT 0x0001).
        // https://searchfox.org/comm-central/source/mailnews/base/public/nsMsgMessageFlags.h
        // Bit 0 set -> read; the NEW bit is 0x10000, unrelated. Do NOT "fix" this to == 0.
        // Where every mail is a file of its own, Thunderbird writes the line once and never again. Then "unread" says nothing.
        if (mozillaStatus is { } flags && (!ownFile || (flags & MozillaStatusRead) != 0)) return ((flags & MozillaStatusRead) != 0, ReadStateSource.Header);
        if (gmail?.Unread is { } unread) return (!unread, ReadStateSource.Gmail);
        if (mime.Headers["Status"] is { } status) return (status.Contains('R', StringComparison.OrdinalIgnoreCase), ReadStateSource.Header);
        return (false, ReadStateSource.None);   // Thunderbird shows such mail as unread, also after a repair and a restart
    }

    internal List<MailAttachment> ExtractAttachments(MimeMessage mime, List<string> warnings)
    {
        var attachments = new List<MailAttachment>();
        MapBody(mime, warnings, attachments, new(null), signed: false);
        return attachments;
    }

    /// <summary>
    /// Sorts every part into body text or file. Parts that no mail program shows as text are kept as files, never
    /// dropped. A part that cannot be decoded becomes a warning. Temporary storage failures abort the conversion.
    /// </summary>
    private BodyMapper MapBody(MimeMessage mime, List<string> warnings, List<MailAttachment> attachments, ProtectedMail.Source source, bool signed,
        Func<MessagePart, AttachmentContent, MailMessage?>? attached = null, IReadOnlyList<(MimePart, MimePart)>? swaps = null)
    {
        int index = 0;
        MimeEntity? receipt = ReceiptForm.Of(mime)?.Part;
        var body = new BodyMapper(entity =>
        {
            if (entity == receipt) return null;   // Outlook has properties for it, and the note has the part itself
            if (ToAttachment(entity, ref index, warnings, attached) is not { } attachment) return null;
            if (attachment.Mail is null) (attachment.Created, attachment.Modified) = (FileDate(entity, CreationDate), FileDate(entity, ModificationDate));
            attachments.Add(attachment);
            return attachment;
        }, group => source.Of(group, mime.Body), MeetingForm.Of(mime)?.Part);
        try
        {
            body.Build(mime.Body, _measureOnly, signed, swaps);
            if (swaps?.Count > 0) { attachments.Clear(); attachments.AddRange(body.StoredOrder); }
            if (body.TabsLost) warnings.Warn("text-tabs-omitted", "The mail has too many tabs to keep their columns in the HTML. The tabs are in the plain text.");
            return body;
        }
        catch
        {
            foreach (var attachment in attachments)
            {
                attachment.MakeFile();
                attachment.Content.Dispose();
            }
            throw;
        }
    }

    internal const string CreationDate = "creation-date", ModificationDate = "modification-date";

    /// <summary>What the part says about its file. Null without a date, a zone, or a form in Outlook. The note keeps the words of the mail.</summary>
    internal static DateTime? FileDate(MimeEntity part, string kind) => FileDate(part.ContentDisposition?.Parameters[kind]);
    internal static DateTime? FileDate(string? said) =>
        MailDate.Read(said) is { ZoneCertain: true } date && date.Time.UtcDateTime >= Writing.PstWriter.MinFileTime ? date.Time.UtcDateTime : null;

    private static bool IsDetails(ContentType type) => type.MediaType.Equals("message", StringComparison.OrdinalIgnoreCase) &&
        (type.MediaSubtype.EndsWith("delivery-status", StringComparison.OrdinalIgnoreCase) || type.MediaSubtype.EndsWith("disposition-notification", StringComparison.OrdinalIgnoreCase));

    private MailAttachment? ToAttachment(MimeEntity entity, ref int index, List<string> warnings, Func<MessagePart, AttachmentContent, MailMessage?>? attached)
    {
        if (IsWholeFile(entity))
        {
            index++;
            return new MailAttachment
            {
                FileName = entity.ContentDisposition?.FileName is { Length: > 0 } own ? own : $"attachment-{index}.txt",
                NameMadeUp = entity.ContentDisposition?.FileName is not { Length: > 0 },
                MimeType = "text/plain",
                Content = WriteWhole(entity),
            };
        }

        if (LinkOf(entity) is { } link && IsStandIn(entity))
        {
            bool opens = link.StartsWith("https:", StringComparison.OrdinalIgnoreCase);
            if (Reverse.PstMailReader.LinkTo(link) is null)
                warnings.Warn("attachment-link-not-openable", $"Attachment #{index + 1} is a link that leads to no file. The PST has the text that stood in place of the file.");
            else
            {
                index++;
                string? told = opens ? null : $"Attachment #{index} lies outside the mail. The PST has its name and address, but Outlook opens only web links that begin with https.";
                if (told is not null) warnings.Warn("attachment-link-not-openable", told);
                string? named = (entity.ContentDisposition?.FileName is { Length: > 0 } saved ? saved : entity.ContentType.Name) is { Length: > 0 } known ? known : null;
                return new MailAttachment
                {
                    FileName = named ?? $"attachment-{index}{GuessExtension(entity.ContentType)}",
                    NameMadeUp = named is null,
                    MimeType = entity.ContentType.MimeType,
                    ContentId = Reverse.EscapedLinks.IdOf(entity) is { } linkId ? linkId.Trim() : null,
                    Link = link,
                    LinkWarning = told,
                };
            }
        }

        if (entity is MessagePart messagePart)
        {
            // Also without a name: Thunderbird shows it, and Outlook itself imports the returned mail of a bounce as a file.
            index++;
            // Keep the sender's name for the attached email, as for any other attachment.
            string embeddedFileName = messagePart.ContentDisposition?.FileName ?? messagePart.ContentType.Name ?? string.Empty;
            bool nameless = string.IsNullOrWhiteSpace(embeddedFileName);
            // Only the header fields of a mail are no mail that could be opened.
            bool fields = messagePart.ContentType.IsMimeType("text", "*");
            if (nameless) embeddedFileName = fields || messagePart.ContentType.MediaSubtype.EndsWith("headers", StringComparison.OrdinalIgnoreCase) ? $"attachment-{index}.txt" : NameFromSubject(messagePart.Message?.Subject);
            string embeddedMimeType = fields ? "text/rfc822-headers" : "message/rfc822";
            try
            {
                AttachmentContent content = WriteEmbeddedMessageContent(messagePart);
                try
                {
                    if (messagePart.ContentType.IsMimeType("message", "rfc822") && attached?.Invoke(messagePart, content) is { } mail)
                        return MailAttachment.Of(mail, content, nameless ? null : embeddedFileName);
                }
                catch { content.Dispose(); throw; }
                return new MailAttachment
                {
                    FileName = embeddedFileName,
                    NameMadeUp = nameless,
                    MimeType = embeddedMimeType,
                    Content = content,
                };
            }
            catch (Exception ex) when (ex is not (AttachmentSpillException or OutOfMemoryException))
            {
                warnings.Warn("embedded-message-omitted", FormatDroppedAttachmentWarning(index, embeddedFileName, embeddedMimeType, ex));
            }

            return null;
        }

        if (entity is not MimePart part)
        {
            return null;
        }

        index++;

        // part.FileName is string? (MimeKit is nullable-annotated); IsNullOrEmpty
        // has [NotNullWhen(false)], so fileName is non-null after this block.
        string? fileName = part.FileName;
        bool madeUp = string.IsNullOrEmpty(fileName);
        if (string.IsNullOrEmpty(fileName))
        {
            // Outlook gives the details of a report this name.
            fileName = NameFromDescription(part) ?? (IsDetails(part.ContentType) ? "details.txt" : null) ?? $"attachment-{index}{GuessExtension(part.ContentType)}";
        }

        string mimeType = StatedType.Of(part);

        try
        {
            AttachmentContent content = part.Content is null ? AttachmentContent.FromBytes([]) : DecodeContent(part);

            string? contentId = Reverse.EscapedLinks.IdOf(part) is { } id ? id.Trim() : null;
            return new MailAttachment
            {
                FileName = fileName,
                NameMadeUp = madeUp,
                MimeType = mimeType,
                ContentId = contentId,
                ContentLocation = Reverse.EscapedLinks.IsOurs(part) ? null : Reverse.EscapedLinks.LocationOf(part),
                Charset = part.ContentType.IsMimeType("text", "*") ? part.ContentType.Charset : null,
                Content = content,
            };
        }
        catch (Exception ex) when (ex is not (AttachmentSpillException or OutOfMemoryException))
        {
            warnings.Warn("attachment-decode-failed", FormatDroppedAttachmentWarning(index, fileName, mimeType, ex));
        }
        return null;
    }

    /// <summary>The address of a file that Thunderbird detached from the mail, or that a feed links to.</summary>
    internal const string LinkField = "X-Mozilla-External-Attachment-URL";
    private const int MostStandInBytes = 1 << 16;   // Thunderbird writes a few lines

    /// <summary>The address in the part as Thunderbird reads it: as it is written, but on one line. Null without one.</summary>
    internal static string? LinkOf(MimeEntity entity) =>
        entity.Headers.FirstOrDefault(h => h.Field.Equals(LinkField, StringComparison.OrdinalIgnoreCase)) is { } field &&
        Encoding.UTF8.GetString(field.RawValue).Replace("\r", "").Replace("\n", "").Trim() is { Length: > 0 } link ? link : null;

    /// <summary>The part is only the address of a file elsewhere.</summary>
    internal static bool IsLink(MimeEntity entity) => LinkOf(entity) is { } link && Reverse.PstMailReader.LinkTo(link) is not null && IsStandIn(entity);

    /// <summary>
    /// Whether the part holds nothing but the words that Thunderbird puts in place of a file. Any sender can add the
    /// field to a file that is there, and Thunderbird then hides the file.
    /// </summary>
    private static bool IsStandIn(MimeEntity entity)
    {
        if (SizeOf(entity) > MostStandInBytes) return false;
        using var stream = new MemoryStream();
        entity.WriteTo(LineEnds.CrLf, stream);
        string whole = Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length).Replace("\r\n", "\n");
        int start = whole.IndexOf("\n\n", StringComparison.Ordinal);
        string words = start < 0 ? "" : whole[start..].Trim();
        if (words.Length == 0) return true;
        if (entity.Headers[HeaderId.ContentTransferEncoding]?.Trim().ToLowerInvariant() is "base64" or "quoted-printable" or "x-uuencode") return false;
        return words == "This MIME attachment is stored separately from the message." || DetachedNote.IsMatch(words) ||
            // In a feed the words are in the language of the user. No sound, film or picture is a line of text.
            (entity.ContentType.MediaType.ToLowerInvariant() is "audio" or "video" or "image" && !entity.ContentType.IsMimeType("image", "svg+xml") &&
             words.Length <= 1000 && words.Contains(' ') && !words.Any(c => char.IsControl(c) || c == '\uFFFD'));
    }

    // Written by mimemult.cpp in every language, followed by the header fields that the part had.
    private static readonly Regex DetachedNote = new(
        @"^You deleted an attachment from this message\. The original MIME headers for the attachment were:(\n[!-9;-~]+:.*(\n[ \t].*)*)*\z", RegexOptions.CultureInvariant);

    private static long SizeOf(MimeEntity entity)
    {
        using var measure = new MimeKit.IO.MeasuringStream();
        entity.WriteTo(LineEnds.CrLf, measure);
        return measure.Length;
    }

    /// <summary>A piece of a split mail, or a link to a file elsewhere. What it is stands in its header fields, so the
    /// whole part becomes a text file. No mail program shows it in another way.</summary>
    internal static bool IsWholeFile(MimeEntity entity) =>
        (entity.ContentType.IsMimeType("message", "partial") && entity.ContentType.Parameters["number"] is not null) ||
        (entity.ContentType.IsMimeType("message", "external-body") && entity.ContentType.Parameters["access-type"] is not null);

    // Outlook opens an attached mail by its file name, so one without a name gets the name that Thunderbird shows.
    // Outlook 16 names such a file by its description too.
    private static string? NameFromDescription(MimePart part)
    {
        if (part.Headers[HeaderId.ContentDescription] is not { } said || Readable(said) is not { Length: > 0 } name) return null;
        string ending = GuessExtension(part.ContentType) is { Length: > 0 } known ? known : ".dat";
        return name.EndsWith(ending, StringComparison.OrdinalIgnoreCase) ? name : name + ending;
    }

    private static string Readable(string? text)
    {
        const int longest = 120;
        string name = Regex.Replace(Regex.Replace(text ?? "", @"\s+", " "), @"[\\/:*?""<>|\p{Cc}]", "_").Trim();
        return name.Length > longest ? name[..(char.IsHighSurrogate(name[longest - 1]) ? longest - 1 : longest)].TrimEnd() : name;
    }

    internal static string NameFromSubject(string? subject)
    {
        string name = Readable(subject);
        if (name.Length == 0) name = MailAttachment.NoSubject;
        return name.EndsWith(".eml", StringComparison.OrdinalIgnoreCase) ? name : name + ".eml";
    }

    // Null when the end is cut off. Outlook could not read such a mail.
    private AttachmentContent? WriteSigned(Multipart mail)
    {
        using var counter = _measureOnly ? new CountingStream() : null;
        using var buffer = _measureOnly ? null : new AttachmentBuffer(_tempFileThresholdBytes, NewTempPath);
        Stream target = (Stream?)counter ?? buffer!;
        using var end = new ProtectedMail.EndStream(target, mail.Boundary!);     // IsSigned asks for one
        end.Write("MIME-Version: 1.0\r\n"u8);   // as Outlook 16 stores it
        ProtectedMail.WriteTo(mail, end);
        if (!end.Closed) return null;
        return buffer?.Complete() ?? AttachmentContent.FromLengthOnly(counter!.BytesWritten);
    }

    private AttachmentContent WriteWhole(MimeEntity part)
    {
        if (_measureOnly)
        {
            var counter = new CountingStream();
            part.WriteTo(LineEnds.CrLf, counter);
            return AttachmentContent.FromLengthOnly(counter.BytesWritten);
        }
        using var buffer = new AttachmentBuffer(_tempFileThresholdBytes, NewTempPath);
        part.WriteTo(LineEnds.CrLf, buffer);
        return buffer.Complete();
    }

    // Scan measure-only: decode the part to get its exact length, retaining nothing (no buffer, no temp
    // file). Materialize mode keeps the existing memory/temp-spill behavior. Both run the decoder, so a
    // decode failure still throws and is recorded as a dropped-attachment warning by the caller.
    private AttachmentContent DecodeContent(MimeKit.MimePart part)
    {
        if (_measureOnly)
        {
            var counter = new CountingStream();
            part.Content!.DecodeTo(counter);
            return AttachmentContent.FromLengthOnly(counter.BytesWritten);
        }
        using var buffer = new AttachmentBuffer(_tempFileThresholdBytes, NewTempPath);
        part.Content!.DecodeTo(buffer);
        return buffer.Complete();
    }

    // Same measure-only contract as DecodeContent, for an embedded message/rfc822 attachment: in scan
    // measure-only mode, serialize the embedded message into a CountingStream to capture its exact length
    // while retaining nothing — otherwise a large forwarded .eml would be fully buffered (and temp-spilled
    // past the threshold) per scan worker, defeating the parallel-scan memory-safety guarantee.
    private AttachmentContent WriteEmbeddedMessageContent(MessagePart messagePart)
    {
        if (_measureOnly)
        {
            var counter = new CountingStream();
            SourceParser.WriteTo(messagePart, counter);
            return AttachmentContent.FromLengthOnly(counter.BytesWritten);
        }
        using var buffer = new AttachmentBuffer(_tempFileThresholdBytes, NewTempPath);
        SourceParser.WriteTo(messagePart, buffer);
        return buffer.Complete();
    }

    /// <summary>
    /// Formats the warning recorded when an attachment is dropped due to an
    /// extraction failure.
    /// </summary>
    private static string FormatDroppedAttachmentWarning(int index, string fileName, string mimeType, Exception ex) =>
        $"Dropped attachment #{index} '{fileName}' ({mimeType}): {ex.Message}";

    /// <summary>
    /// Returns a best-effort file extension (including the leading '.') for a
    /// part with no filename, derived from its MIME subtype (e.g. "image/png"
    /// -> ".png"). Returns "" for "octet-stream" or for subtypes that aren't a
    /// single alphanumeric token (e.g. "svg+xml"), since those wouldn't make a
    /// sensible bare extension.
    /// </summary>
    // Outlook lets nobody open or save a file with one of these endings.
    private static readonly HashSet<string> Blocked = new(StringComparer.OrdinalIgnoreCase)
    {
        ".app", ".bat", ".chm", ".cmd", ".com", ".cpl", ".crt", ".csh", ".dll", ".exe", ".hlp", ".hta", ".inf", ".ins", ".isp", ".jar", ".jnlp", ".js", ".jse", ".ksh",
        ".lnk", ".msc", ".msi", ".msp", ".mst", ".ocx", ".pif", ".pl", ".ps1", ".py", ".reg", ".scr", ".sct", ".shb", ".tmp", ".url", ".vb", ".vbe", ".vbs", ".ws", ".wsf", ".wsh", ".xll",
    };

    internal static string GuessExtension(ContentType contentType)
    {
        string subtype = contentType.MediaSubtype ?? "";
        if (subtype.Equals("octet-stream", StringComparison.OrdinalIgnoreCase)) return "";
        if (contentType.IsMimeType("text", "rfc822-headers")) return ".txt";
        if (!MimeTypes.TryGetExtension(contentType.MimeType, out string? ending) &&
            !(subtype.StartsWith("x-", StringComparison.OrdinalIgnoreCase) && MimeTypes.TryGetExtension($"{contentType.MediaType}/{subtype[2..]}", out ending)))
            ending = subtype.Length > 0 && subtype.All(char.IsLetterOrDigit) ? "." + subtype.ToLowerInvariant() : "";
        return Blocked.Contains(ending) ? "" : ending;
    }

    // MimeKit reports an address with no display name ("user@example.com", "<user@example.com>")
    // as an empty string, not null. Every consumer falls back to the email address with
    // `Name ?? Email`, so a blank name is normalized to null here; otherwise the fallback never
    // fires and the sender or recipient is written with an empty display name.
    private static MailAddress ToMailAddress(MailboxAddress mailbox) =>
        new() { Name = string.IsNullOrWhiteSpace(mailbox.Name) ? null : mailbox.Name, Email = mailbox.Address };
}
