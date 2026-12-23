// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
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
    private const uint MozillaStatusForwarded = 0x1000;

    public MimeMessageMapper(long tempFileThresholdBytes = 4L * 1024 * 1024, bool measureOnly = false)
    {
        if (tempFileThresholdBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(tempFileThresholdBytes), tempFileThresholdBytes, "Temp-file threshold must be non-negative.");
        _tempFileThresholdBytes = tempFileThresholdBytes;
        _measureOnly = measureOnly;
    }

    // A missing Date header yields null; a present-but-unparseable one makes
    // MimeKit return DateTimeOffset.MinValue (0001-01-01). Treat both as "no
    // date" so a single bad message can't poison scan date ranges.
    private static DateTimeOffset? ParseDate(MimeMessage mime)
    {
        if (!mime.Headers.Contains(HeaderId.Date)) return null;
        DateTimeOffset date = mime.Date;
        return date == DateTimeOffset.MinValue ? null : date;
    }

    // Each server that handles a message prepends a Received header ending in "; <date>", so the
    // topmost one is the final delivery. A hop with a missing or unreadable date is skipped in
    // favour of the next one down, which is still closer to delivery than the sender's Date.
    internal static DateTimeOffset? ParseReceivedDate(MimeMessage mime)
    {
        foreach (Header header in mime.Headers)
        {
            if (header.Id != HeaderId.Received) continue;

            string value = header.Value;
            int separator = value.LastIndexOf(';');
            if (separator < 0) continue;

            if (DateUtils.TryParse(value[(separator + 1)..], out DateTimeOffset date) && date != DateTimeOffset.MinValue)
                return date;
        }
        // Thunderbird local folders also use Delivery-Date when no hop supplies a date.
        if (mime.Headers[HeaderId.DeliveryDate] is { } delivery &&
            DateUtils.TryParse(delivery, out var timestamp) && timestamp != DateTimeOffset.MinValue)
            return timestamp;
        return null;
    }

    public MailMessage Map(MimeMessage mime, SourceReference sourceRef, List<string> warnings)
    {
        uint? mozillaStatus = ParseMozillaStatus(mime);
        var headers = _measureOnly ? null : new StringBuilder();
        long headerChars = AppendHeaders(headers, InOriginalOrder(mime));
        // Thunderbird's own state wins over the marks that mutt and similar programs leave.
        string otherStatus = mozillaStatus is null ? mime.Headers["X-Status"] ?? string.Empty : string.Empty;
        var authors = mime.From.Mailboxes.Select(ToMailAddressNonNull).ToList();
        if (authors.Count > 1)
            warnings.Warn("additional-from", "A PST shows one author. The others are only in the stored internet headers.", Reporting.IssueOrigin.Destination);
        return new MailMessage
        {
            Subject = ParseSubject(mime),
            From = authors.FirstOrDefault(),
            AdditionalFrom = authors.Skip(1).ToList(),
            Sender = ToMailAddress(mime.Sender),
            To = mime.To.Mailboxes.Select(ToMailAddressNonNull).ToList(),
            Cc = mime.Cc.Mailboxes.Select(ToMailAddressNonNull).ToList(),
            Bcc = mime.Bcc.Mailboxes.Select(ToMailAddressNonNull).ToList(),
            ReplyTo = mime.ReplyTo.Mailboxes.Select(ToMailAddressNonNull).ToList(),
            Date = ParseDate(mime),
            ReceivedDate = ParseReceivedDate(mime),
            TextBody = mime.TextBody,
            HtmlBody = mime.HtmlBody,
            Attachments = ExtractAttachments(mime, warnings),
            Source = sourceRef,
            MessageId = MessageIdNormalizer.NormalizeForJoin(mime.MessageId),
            InReplyTo = ParseInReplyTo(mime),
            References = mime.References.Count > 0
                ? string.Join(" ", mime.References.Select(id => MessageIdNormalizer.NormalizeForJoin(id)).OfType<string>())
                : null,
            IsRead = ParseIsRead(mime, mozillaStatus),
            IsReplied = (mozillaStatus & MozillaStatusReplied) is > 0 || otherStatus.Contains('A'),
            IsFlagged = (mozillaStatus & MozillaStatusMarked) is > 0 || otherStatus.Contains('F'),
            IsForwarded = mozillaStatus is { } f3 && (f3 & MozillaStatusForwarded) != 0,
            IsDraft = mime.Headers.Contains(DraftInfo),
            Importance = ParseImportance(mime),
            Sensitivity = ParseSensitivity(mime),
            ReadReceiptRequested = mime.Headers.Contains(HeaderId.DispositionNotificationTo),
            Expires = ParseHeaderDate(mime, "Expires") ?? ParseHeaderDate(mime, "Expiry-Date"),
            ThreadTopic = mime.Headers["Thread-Topic"] is { Length: > 0 } topic ? topic : null,
            ThreadIndex = ParseThreadIndex(mime),
            MozillaKeywords = (mime.Headers["X-Mozilla-Keys"] ?? string.Empty)
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList(),
            TransportHeaders = headers is { Length: > 0 } ? headers.ToString() : null,
            MeasuredHeaderChars = headerChars,
        };
    }

    private const string DraftInfo = "X-Mozilla-Draft-Info";

    // The library trims the text and drops tabs. Here only the space after the colon and the folding go.
    private static string? ParseSubject(MimeMessage mime)
    {
        if (mime.Headers.FirstOrDefault(h => h.Id == HeaderId.Subject) is not { } header) return null;
        string raw = Encoding.Latin1.GetString(header.RawValue).TrimEnd('\r', '\n');
        raw = System.Text.RegularExpressions.Regex.Replace(raw, "\r?\n[ \t]", " ");
        if (raw.StartsWith(' ')) raw = raw[1..];
        return MimeKit.Utils.Rfc2047.DecodeText(Encoding.Latin1.GetBytes(raw));
    }

    private static string? ParseInReplyTo(MimeMessage mime)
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

    private static DateTimeOffset? ParseHeaderDate(MimeMessage mime, string field) =>
        mime.Headers[field] is { } value && DateUtils.TryParse(value, out var date) && date != DateTimeOffset.MinValue ? date : null;

    private static byte[]? ParseThreadIndex(MimeMessage mime)
    {
        const int headerBytes = 22;
        if (mime.Headers["Thread-Index"] is not { } value) return null;
        var bytes = new byte[value.Length];
        return Convert.TryFromBase64String(value, bytes, out int length) && length >= headerBytes ? bytes[..length] : null;
    }

    // MimeKit files the top-level Content-* headers under the body entity. Their offsets tell where they were.
    private static IEnumerable<Header> InOriginalOrder(MimeMessage mime)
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

            string value = DecodeHeaderBytes(header.RawValue)
                .Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n')
                .Replace("\0", string.Empty)
                .Replace("\n", "\r\n");
            chars += header.Field.Length + 1L + value.Length + 2; // colon and CRLF
            sb?.Append(header.Field).Append(':').Append(value).Append("\r\n");
        }
        return chars;
    }

    // Raw header bytes are ASCII in a conforming message; real archives also carry raw UTF-8 or a
    // legacy 8-bit charset. Latin-1 maps every byte, so the fallback never loses or throws.
    private static string DecodeHeaderBytes(byte[] raw)
    {
        try { return StrictUtf8.GetString(raw); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(raw); }
    }

    private static MailImportance ParseImportance(MimeMessage mime)
    {
        if (mime.Importance == MessageImportance.High) return MailImportance.High;
        if (mime.Importance == MessageImportance.Low) return MailImportance.Low;

        // Importance == Normal is treated as "not explicitly set"; check X-Priority fallback.
        // mime.XPriority (distinct from mime.Priority) reads the X-Priority header and handles
        // decorated values like "1 (Highest)" that raw int-parse would miss.
        // XMessagePriority: Highest=1, High=2 → our High; Low=4, Lowest=5 → our Low; Normal=3.
        XMessagePriority xp = mime.XPriority;
        if (xp == XMessagePriority.Highest || xp == XMessagePriority.High) return MailImportance.High;
        if (xp == XMessagePriority.Low || xp == XMessagePriority.Lowest) return MailImportance.Low;

        // An explicit "normal" is an answer too, so only look further when nothing was said.
        if (mime.Headers.Contains(HeaderId.Importance) || mime.Headers.Contains(HeaderId.XPriority)) return MailImportance.Normal;
        string other = (mime.Headers["X-MSMail-Priority"] ?? mime.Headers["Priority"] ?? string.Empty).Trim().ToLowerInvariant();
        return other switch
        {
            "high" or "urgent" => MailImportance.High,
            "low" or "non-urgent" => MailImportance.Low,
            _ => MailImportance.Normal,
        };
    }

    private static uint? ParseMozillaStatus(MimeMessage mime)
    {
        string? value = mime.Headers["X-Mozilla-Status"];
        if (value is null) return null;
        return uint.TryParse(value.Trim(), System.Globalization.NumberStyles.HexNumber,
                             System.Globalization.CultureInfo.InvariantCulture, out uint flags)
            ? flags
            : null; // malformed -> null, same fall-through tolerance as before
    }

    private static bool ParseIsRead(MimeMessage mime, uint? mozillaStatus)
    {
        string? gmailLabels = mime.Headers["X-Gmail-Labels"];
        if (gmailLabels is not null)
        {
            // Gmail exports labels in the account's display language; match known locale variants.
            // English: "Unread", Danish: "Ulæste"
            return !gmailLabels.Split(',').Any(t =>
                t.Trim().Equals("Unread", StringComparison.OrdinalIgnoreCase) ||
                t.Trim().Equals("Ulæste", StringComparison.OrdinalIgnoreCase));
        }

        // Mozilla nsMsgMessageFlags.h: Read = 0x0001, New = 0x10000 (NOT 0x0001).
        // https://searchfox.org/comm-central/source/mailnews/base/public/nsMsgMessageFlags.h
        // Bit 0 set -> read; the NEW bit is 0x10000, unrelated. Do NOT "fix" this to == 0.
        if (mozillaStatus is { } flags)
            return (flags & MozillaStatusRead) != 0;

        string? status = mime.Headers["Status"];
        if (status is not null)
            return status.Contains('R', StringComparison.OrdinalIgnoreCase);

        return true;
    }

    /// <summary>
    /// Classifies each entity in <paramref name="mime"/>'s MIME tree as either
    /// body content (skipped) or an attachment/inline resource. Any
    /// unrecognized or non-body leaf MIME part is preserved as an attachment
    /// rather than dropped (a deliberate v1 fidelity choice). Per-attachment
    /// decoding failures become warnings. Temporary storage failures abort conversion.
    /// </summary>
    internal List<MailAttachment> ExtractAttachments(MimeMessage mime, List<string> warnings)
    {
        var attachments = new List<MailAttachment>();
        try
        {
            ExtractInto(mime, warnings, attachments);
            return attachments;
        }
        catch
        {
            foreach (var attachment in attachments)
                attachment.Content.Dispose();
            throw;
        }
    }

    private void ExtractInto(MimeMessage mime, List<string> warnings, List<MailAttachment> attachments)
    {
        int index = 0;

        foreach (MimeEntity entity in mime.BodyParts)
        {
            if (entity is MessagePart messagePart)
            {
                // An embedded message (message/rfc822) is a user attachment only when it
                // is explicitly marked as one. NDR/bounce mail wraps the original
                // undelivered message in a message/rfc822 with no attachment disposition
                // (commonly inside multipart/report, sometimes nested below the top level) —
                // surfacing it as attached-message.eml is the KB-001 phantom. Requiring an
                // explicit attachment disposition or a filename (which legitimate forwards
                // carry) suppresses it regardless of how deeply the report is nested.
                bool isExplicitAttachment =
                    (messagePart.ContentDisposition?.Disposition is { } messageDisposition
                        && messageDisposition.Equals(ContentDisposition.Attachment, StringComparison.OrdinalIgnoreCase))
                    || !string.IsNullOrEmpty(messagePart.ContentDisposition?.FileName)
                    || !string.IsNullOrEmpty(messagePart.ContentType.Name);
                if (!isExplicitAttachment)
                    continue;

                index++;
                // Keep the sender's name for the attached email, as for any other attachment.
                string embeddedFileName = messagePart.ContentDisposition?.FileName ?? messagePart.ContentType.Name ?? string.Empty;
                if (string.IsNullOrWhiteSpace(embeddedFileName)) embeddedFileName = "attached-message.eml";
                const string embeddedMimeType = "message/rfc822";
                try
                {
                    attachments.Add(new MailAttachment
                    {
                        FileName = embeddedFileName,
                        MimeType = embeddedMimeType,
                        Content = WriteEmbeddedMessageContent(messagePart),
                    });
                }
                catch (Exception ex) when (ex is not (AttachmentSpillException or OutOfMemoryException))
                {
                    warnings.Warn("embedded-message-omitted", FormatDroppedAttachmentWarning(index, embeddedFileName, embeddedMimeType, ex));
                }

                continue;
            }

            if (entity is not MimePart part)
            {
                continue;
            }

            // message/delivery-status (and similar message/* parts) in an NDR are
            // machine-readable delivery metadata, not user-visible attachments. Skip them
            // unless explicitly marked as an attachment — independent of report nesting,
            // so a deeper-nested multipart/report doesn't leak a phantom (KB-001).
            if (part.ContentType.MediaType.Equals("message", StringComparison.OrdinalIgnoreCase)
                && !(part.ContentDisposition?.Disposition is { } messageMetaDisposition
                     && messageMetaDisposition.Equals(ContentDisposition.Attachment, StringComparison.OrdinalIgnoreCase)))
                continue;

            bool isAttachmentDisposition = part.ContentDisposition?.Disposition is { } disposition
                && disposition.Equals(ContentDisposition.Attachment, StringComparison.OrdinalIgnoreCase);
            bool isBodyMimeType = part.ContentType.IsMimeType("text", "plain") || part.ContentType.IsMimeType("text", "html");

            // text/plain and text/html parts are body content — only treat them as
            // attachments if they carry an explicit filename or attachment disposition.
            // A Content-ID alone on a body-typed part is a body-part label (e.g.
            // LinkedIn's "Content-ID: text-body"), not an inline resource reference.
            bool isAttachment = isAttachmentDisposition
                || !string.IsNullOrEmpty(part.FileName)
                || !isBodyMimeType;

            if (!isAttachment)
            {
                continue;
            }

            index++;

            // part.FileName is string? (MimeKit is nullable-annotated); IsNullOrEmpty
            // has [NotNullWhen(false)], so fileName is non-null after this block.
            string? fileName = part.FileName;
            if (string.IsNullOrEmpty(fileName))
            {
                fileName = $"attachment-{index}{GuessExtension(part.ContentType)}";
            }

            string mimeType = part.ContentType.MimeType;

            if (part.Content is null)
            {
                warnings.Warn("attachment-content-missing", FormatDroppedAttachmentWarning(index, fileName, mimeType,
                    new InvalidOperationException("attachment part has no content data")));
                continue;
            }

            try
            {
                AttachmentContent content = DecodeContent(part);

                string? contentId = string.IsNullOrEmpty(part.ContentId) ? null : NormalizeContentId(part.ContentId);
                bool isInlineDisposition = part.ContentDisposition?.Disposition is { } partDisposition
                    && partDisposition.Equals(ContentDisposition.Inline, StringComparison.OrdinalIgnoreCase);

                attachments.Add(new MailAttachment
                {
                    FileName = fileName,
                    MimeType = mimeType,
                    ContentId = contentId,
                    ContentLocation = part.ContentLocation?.ToString(),
                    // A Content-ID marks a part inline (body-embedded, hidden, no paperclip) ONLY when
                    // it is not also an explicit attachment. Many mailers attach genuine files (PDFs,
                    // ICS invites, signed parts) that carry BOTH Content-Disposition: attachment and a
                    // Content-ID — those must stay visible, so the explicit attachment disposition wins.
                    IsInline = isInlineDisposition || (contentId is not null && !isAttachmentDisposition),
                    Content = content,
                });
            }
            catch (Exception ex) when (ex is not (AttachmentSpillException or OutOfMemoryException))
            {
                warnings.Warn("attachment-decode-failed", FormatDroppedAttachmentWarning(index, fileName, mimeType, ex));
            }
        }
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
        // A message/rfc822 part with no parsed inner message has nothing to attach; surface it as a
        // dropped-attachment warning (the caller catches this) rather than NRE-ing on WriteTo.
        MimeMessage message = messagePart.Message
            ?? throw new InvalidOperationException("embedded message/rfc822 part has no message content");

        if (_measureOnly)
        {
            var counter = new CountingStream();
            message.WriteTo(counter);
            return AttachmentContent.FromLengthOnly(counter.BytesWritten);
        }
        using var buffer = new AttachmentBuffer(_tempFileThresholdBytes, NewTempPath);
        message.WriteTo(buffer);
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
    private static string GuessExtension(ContentType contentType)
    {
        string subtype = contentType.MediaSubtype;
        if (string.IsNullOrEmpty(subtype) || !subtype.All(char.IsLetterOrDigit))
        {
            return string.Empty;
        }

        if (subtype.Equals("octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        return "." + subtype.ToLowerInvariant();
    }

    /// <summary>
    /// Strips the optional "cid:" prefix and surrounding angle brackets from a
    /// Content-ID/cid: reference, so stored ContentId values can be compared
    /// directly against each other regardless of which form they came from.
    /// Note: <c>part.ContentId</c> (from MIME headers) never has a "cid:"
    /// prefix in practice — that prefix only appears in HTML
    /// <c>src="cid:..."</c> references. The "cid:"-stripping branch here is
    /// defensive/future-proofing, for if such an HTML reference is ever
    /// normalized through this same helper.
    /// </summary>
    private static string NormalizeContentId(string contentId)
    {
        contentId = contentId.Trim();

        if (contentId.StartsWith("cid:", StringComparison.OrdinalIgnoreCase))
        {
            contentId = contentId.Substring(4);
        }

        if (contentId.StartsWith("<") && contentId.EndsWith(">"))
        {
            contentId = contentId.Substring(1, contentId.Length - 2);
        }

        return contentId;
    }

    private static MailAddress? ToMailAddress(MailboxAddress? mailbox) =>
        mailbox is null ? null : ToMailAddressNonNull(mailbox);

    // MimeKit reports an address with no display name ("user@example.com", "<user@example.com>")
    // as an empty string, not null. Every consumer falls back to the email address with
    // `Name ?? Email`, so a blank name is normalized to null here; otherwise the fallback never
    // fires and the sender or recipient is written with an empty display name.
    private static MailAddress ToMailAddressNonNull(MailboxAddress mailbox) =>
        new() { Name = string.IsNullOrWhiteSpace(mailbox.Name) ? null : mailbox.Name, Email = mailbox.Address };
}
