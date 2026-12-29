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
    /// <summary>Outlook's list of categories in each file of the last <c>WritePlan</c>.</summary>
    internal IReadOnlyList<ExpectedCategories?> ExpectedCategories { get; private set; } = [];
    internal IReadOnlyList<IReadOnlySet<uint>> ExpectedViews { get; private set; } = [];

    internal virtual void WriteMessageCore(PSTFile file, PSTFolder folder, MailMessage message)
        => WriteMessage(file, folder, message);

    // A PST writer failure is fatal unless PROVEN to be one bad message. By the time we
    // write, the message has parsed successfully, so a write failure is almost certainly
    // a bug, a vendored PST-library failure, invalid internal state, or a filesystem/temp
    // problem — all of which must surface as fatal (mirroring the parse-side taxonomy in
    // MboxParser). The allowlist is kept DELIBERATELY MINIMAL: add a specific exception type
    // ONLY after a real data-driven write failure is observed and proven safely skippable.
    // Only attachment size failures are recoverable. Overflow during serialization is fatal.
    internal static bool IsRecoverableWriteError(Exception ex) =>
        ex is AttachmentTooLargeException or CombinedAttachmentsTooLargeException;

    // Missing local attachments are item-specific. Do not skip a destination
    // IOException or a failure partway through streaming into the store.
    internal static bool IsRecoverableCalendarWriteError(Exception ex) =>
        IsRecoverableWriteError(ex) || ex is AttachmentSourceException or UnwritableItemException;

    // PidTagAttachSize is a PT_LONG (signed 32-bit), so an attachment can store at most
    // int.MaxValue content bytes; larger content cannot be represented and would also force
    // a >2 GB single allocation in AttachmentContent.ReadAllBytes.
    internal const long MaxAttachmentBytes = int.MaxValue;

    internal static bool AttachmentTooLarge(long contentLength) => contentLength > MaxAttachmentBytes;

    // Use actual payload lengths only. Split estimates include approximate overhead
    // and cannot determine whether a message fits the signed PST size fields.
    private static long AddAttachmentLength(long total, string fileName, long length)
    {
        if (AttachmentTooLarge(length))
            throw new AttachmentTooLargeException(fileName, length);
        if (total + length > int.MaxValue)
            throw new CombinedAttachmentsTooLargeException(total + length);
        return total + length;
    }

    private static void ValidateAttachmentSizes(MailMessage message)
    {
        long total = 0;
        foreach (var (attachment, _) in message.StoredFiles)
            total = AddAttachmentLength(total, attachment.FileName, attachment.Content.Length);
    }

    private void WriteMessage(PSTFile file, PSTFolder folder, MailMessage message)
    {
        Note note = Note.CreateNewNote(file, folder.NodeID);
        Fill(file, note, message, attached: false);
        note.SaveChanges();
        folder.AddMessage(note);
        // folder.SaveChanges() is intentionally NOT called per message: PstPartManager batches it
        // (SaveDirtyFolders) to each checkpoint/split/finish flush, before EndSavingChanges. Saving
        // a folder's whole contents table per message is ~O(n^2); batching avoids that.
    }

    private void Fill(PSTFile file, Note note, MailMessage message, bool attached)
    {
        if (message.MessageClass != "IPM.Note") note.PC.SetStringProperty(PropertyID.PidTagMessageClass, message.MessageClass);
        if (message.Receipt is { } receipt)
        {
            note.PC.SetStringProperty((PropertyID)0x0080, receipt.What);
            note.PC.SetStringProperty((PropertyID)0x0081, receipt.How);
            // Outlook itself puts the mail that asked in the place of In-Reply-To, and only a mail with both needs another one.
            if (message.AskedApart is { } asked) note.PC.SetStringProperty((PropertyID)0x1046, asked);   // PidTagOriginalMessageId
        }
        string sanitizedSubject = SanitizeSubject(message.Subject);
        note.Subject = sanitizedSubject;

        if (message.From is not null)
        {
            // A malformed/empty From header (e.g. "From: <>") can yield an empty email.
            // Only claim an SMTP sender address when we actually have one — otherwise we'd
            // write an "SMTP" address type with an empty address, which Outlook renders oddly.
            string email = message.From.Email;
            bool hasEmail = !string.IsNullOrWhiteSpace(email);
            string senderName = message.From.Name ?? (hasEmail ? email : string.Empty);
            note.SentRepresentingName = senderName;
            if (hasEmail)
            {
                note.SentRepresentingAddressType = "SMTP";
                note.SentRepresentingEmailAddress = email;
            }
        }
        // The Sender header names who sent the mail for the author. Without one, the author did.
        if ((message.Sender ?? message.From) is { } sender)
        {
            bool hasEmail = !string.IsNullOrWhiteSpace(sender.Email);
            note.SenderName = sender.Name ?? (hasEmail ? sender.Email : string.Empty);
            if (hasEmail)
            {
                note.SenderAddressType = "SMTP";
                note.SenderEmailAddress = sender.Email;
            }
        }

        // An HTML mail has no plain text of its own. Outlook makes a preview from the HTML.
        if (message.Original?.Bodies is { } bodies)
        {
            if (bodies.Text is { } text) note.Body = text;
            if (bodies.Html is { } web) note.PC.SetBytesProperty(PropertyID.PidTagHtml, web);
        }
        else if (message.TextBody is not null || message.HtmlBody is null)
            note.Body = message.TextBody ?? string.Empty;
        if (message.Original is { } original && (original.Rtf is not null || original.Bodies is not null))
        {
            if (original.Rtf is { } rtf) note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, rtf);
            if (original.Native is { } native) note.PC.SetInt32Property(PropertyID.PidTagNativeBody, native);
        }
        else if (message.HtmlBody is not null)
        {
            note.PC.SetBytesProperty(PropertyID.PidTagHtml, Encoding.UTF8.GetBytes(message.HtmlBody));
            note.PC.SetInt32Property(PropertyID.PidTagNativeBody, 3);
        }
        // The bytes of a stored HTML text come back as they were, so a page that the source did not have stays away.
        if (message.Original?.Bodies is { Page: null }) note.PC.RemoveProperty(PropertyID.PidTagInternetCodepage);
        else note.InternetCodepage = message.Original?.Bodies?.Page ?? 65001;

        // Sent time is the Date header; received time is the final delivery hop. Like Outlook's own import,
        // Date also stands in for a missing delivery time. Nothing stands in for a missing sent time, and
        // the "now" that the library starts with must not stay.
        SetTime(PropertyID.PidTagClientSubmitTime, message.IsDraft ? null : message.Date);
        SetTime(PropertyID.PidTagMessageDeliveryTime, message.IsDraft ? null : message.ReceivedDate ?? message.Date);
        void SetTime(PropertyID id, DateTimeOffset? time)
        {
            if (time is { } value) note.PC.SetDateTimeProperty(id, ClampToFileTimeRange(value.UtcDateTime));
            else note.PC.RemoveProperty(id);
        }

        IEnumerable<MessageRecipient> ToRecipients(IEnumerable<MailAddress> addresses, RecipientType type) =>
            addresses.Select(address =>
                new MessageRecipient(address.Name ?? address.Email, address.Email, isOrganizer: false, type) { ResponseStatus = (type == RecipientType.Bcc ? message.Meeting?.AnsweredByRoom : message.Meeting?.Answered)?.GetValueOrDefault(address.Email) ?? 0 });

        List<MessageRecipient> recipients = ToRecipients(message.To, RecipientType.To)
            .Concat(ToRecipients(message.Cc, RecipientType.Cc))
            .Concat(ToRecipients(message.Bcc, RecipientType.Bcc))
            .ToList();

        if (recipients.Count > 0)
        {
            note.AddRecipients(recipients);
        }

        // Reply-To: without these two properties Outlook replies to the From address.
        if (message.IsDraft)
            note.PC.SetBooleanProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, DraftMarker), true);
        if (message.Priority is { } priority)
            note.PC.SetInt32Property((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, PriorityMarker), priority);
        if (message.ReadStateSource == ReadStateSource.None)
            note.PC.SetBooleanProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, UnknownReadMarker), true);
        var (replyTo, areAuthors, shortened) = ReplyRecipientEntries.Of(message);
        if (replyTo.Count > 0)
        {
            note.PC.SetStringProperty((PropertyID)0x0050, ReplyRecipientEntries.BuildNames(replyTo));
            byte[] entries = ReplyRecipientEntries.BuildFlatEntryList(replyTo);
            note.PC.SetBytesProperty((PropertyID)0x004F, entries);
            if (areAuthors) note.PC.SetStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, AuthorsMark.ReplyName), AuthorsMark.OfReply(entries));
            else note.PC.SetBooleanProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, ReplyMarker), true);
        }

        if (message.MessageId is not null)
            note.PC.SetStringProperty(PropertyID.PidTagInternetMessageId, message.MessageId);
        if (message.Answered is { } answered)
            note.PC.SetStringProperty((PropertyID)0x1042, answered);
        if (message.References is not null)
            note.PC.SetStringProperty((PropertyID)0x1039, message.References);
        // PidTagTransportMessageHeaders: what Outlook shows as "Internet headers".
        if (!string.IsNullOrEmpty(message.TransportHeaders))
            note.PC.SetStringProperty((PropertyID)0x007D, message.TransportHeaders);
        if (shortened && !areAuthors && replyTo.Count > 0 && ReplyRecipientEntries.AreInHeaders(message))
            note.PC.SetStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, AuthorsMark.ShortenedName), AuthorsMark.OfShortened(note.PC));

        note.PC.SetInt32Property(PropertyID.PidTagImportance, (int)message.Importance);
        note.PC.SetInt32Property(PropertyID.PidTagPriority, (int)message.Importance - 1);

        if (message.Sensitivity != 0) note.PC.SetInt32Property(PropertyID.PidTagSensitivity, message.Sensitivity);
        if (message.ReadReceiptRequested is { } asks) note.PC.SetBooleanProperty(PropertyID.PidTagReadReceiptRequested, asks);   // Outlook too stores that a request was answered
        if (message.DeliveryReceiptRequested) note.PC.SetBooleanProperty((PropertyID)0x0023, true);     // PidTagOriginatorDeliveryReportRequested
        if (message.Expires is { } expires) note.PC.SetDateTimeProperty((PropertyID)0x0015, ClampToFileTimeRange(expires.UtcDateTime));

        // Outlook shows the prefix and the normalized subject one after the other, so together they must be the
        // whole subject. The topic groups a conversation and therefore drops every prefix.
        int prefix = SubjectPrefixLength(sanitizedSubject);
        note.SubjectRaw = "\u0001" + (char)(prefix + 1) + sanitizedSubject;
        note.PC.SetStringProperty((PropertyID)0x0E1D, sanitizedSubject[prefix..]);
        note.PC.SetStringProperty(PropertyID.PidTagConversationTopic, SanitizeSubject(message.ThreadTopic ?? StripThreadingPrefixes(sanitizedSubject)));
        if (message.ThreadIndex is not null) note.PC.SetBytesProperty(PropertyID.PidTagConversationIndex, message.ThreadIndex);

        foreach (var (attachment, stored) in message.StoredFiles) WriteAttachment(file, note, attachment, stored);

        // Set message flags AFTER attachments are written: the vendored
        // AddAttachment unconditionally sets MSGFLAG_HASATTACH for any attachment
        // (including inline ones), so we must have the final word here. We only
        // control the two bits we own (MSGFLAG_READ, MSGFLAG_HASATTACH) and
        // preserve everything else Note.CreateNewNote/AddAttachment set.
        int messageFlags = note.PC.GetInt32Property(PropertyID.PidTagMessageFlags) ?? 0;
        if (message.IsRead) messageFlags |= MSGFLAG_READ;
        else messageFlags &= ~MSGFLAG_READ;
        // Set MSGFLAG_HASATTACH whenever the message carries ANY attachment object — inline
        // included. scanpst validates the contents-table row against this rule ("Message flags
        // missing MSGFLAG_HASATTACH" → RepairRequired for every inline-only message otherwise).
        // Outlook leaves out the paperclip itself when every file is marked as part of the text.
        if (message.StoredFiles.Any()) messageFlags |= MSGFLAG_HASATTACH;
        else messageFlags &= ~MSGFLAG_HASATTACH;
        if (message.IsDraft) messageFlags |= MSGFLAG_UNSENT;
        note.PC.SetInt32Property(PropertyID.PidTagMessageFlags, messageFlags);

        // Outlook holds one last action and shows the reply. The forward is kept beside it for the way back.
        // The time of the action is unknown, and Outlook accepts it without one.
        int? lastVerb = message.IsReplied ? 102 : (message.IsForwarded ? 104 : (int?)null);
        if (lastVerb is { } verb)
        {
            note.PC.SetInt32Property(PropertyID.PidTagLastVerbExecuted, verb);
            note.PC.SetInt32Property(PropertyID.PidTagIconIndex, message.IsReplied ? 261 : 262);       // the arrow in Outlook's list
            if (message.IsReplied && message.IsForwarded)
                note.PC.SetBooleanProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, ForwardedMarker), true);
        }

        // A star is a plain flag. Outlook puts a mail in the To-Do list only when it also has task properties.
        if (message.FollowUp is { } flag) FollowUpWriter.Write(file, note.PC, flag, sanitizedSubject);
        else if (message.IsFlagged) note.PC.SetInt32Property(PropertyID.PidTagFlagStatus, 2);

        // The author, the ID, the date and the header fields are all written by now.
        if (message.AdditionalFrom.Count > 0)
            note.PC.SetStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, AuthorsMark.PropertyName), AuthorsMark.Of(note.PC));

        // The people, the subject and the header fields are all written by now.
        if (message.Meeting is { } meeting && message.MessageClass == meeting.MessageClass) MeetingWriter.Write(file, note, meeting);

        if (message.Layout is not null)
            note.PC.SetStringProperty(BodyLayout.Property, message.Layout);
        if (message.NullCharacters is { } places) note.PC.SetStringProperty(NullCharacters.Property, places);

        if (message.Categories.Count > 0)
        {
            ushort keywordsId = PSTFileFormat.PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, "Keywords");
            note.PC.SetMultiStringProperty((PSTFileFormat.PropertyID)keywordsId, TagIdentity.Stored(message.Categories, message.Tags));
        }
        if (TagIdentity.Write(message.Tags) is { } tags)
            note.PC.SetStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, TagIdentity.PropertyName), tags);

        foreach (MeetingValue value in message.OutlookValues) value.Write(file, note.PC);

        if (message.Kept is not null && message.OriginalKey is { } own) note.PC.SetBytesProperty(Reverse.OriginalKey.Property, own);

        // Everything that the mail says is written by now.
        if (message.Kept is { } kept) note.PC.SetBytesProperty(KeptSource.Property, kept.ToBytes(SourceSeal.Of(note, kept, attached)));
    }

    // As Outlook 16 stores a mail that is attached to another one: a message in the attachment, without a type.
    private void WriteAttachedMail(PSTFile file, Note owner, MailAttachment a, MailMessage mail, Reverse.OriginalFile? original)
    {
        _activeCancellationToken.ThrowIfCancellationRequested();
        owner.CreateSubnodeBTreeIfNotExist();
        AttachmentObject att = AttachmentObject.CreateNewAttachmentObject(file, owner.SubnodeBTree);
        Note inner = Note.CreateAttachedNote(file, att);
        // The library gives every message an index of its own. In an attached mail nobody could tell it from one of the source.
        if (mail.ThreadIndex is null) inner.PC.RemoveProperty(PropertyID.PidTagConversationIndex);
        Fill(file, inner, mail, attached: true);
        inner.SaveChanges();
        att.PC.SetStringProperty(PropertyID.PidTagDisplayName, original is { Shown: { Length: > 0 } shown } ? shown : a.FileName);
        if (!a.NameMadeUp) att.PC.SetStringProperty(PropertyID.PidTagAttachLongFilename, a.FileName);
        else if (string.IsNullOrWhiteSpace(mail.Subject)) att.PC.SetStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, AttachmentWriter.MadeUpName), a.FileName);
        att.PC.SetInt32Property(PropertyID.PidTagRenderingPosition, original?.Position ?? -1);
        if (original?.Hidden == true) att.PC.SetBooleanProperty(PropertyID.PidTagAttachmentHidden, true);
        if (original?.Icon is { } icon) att.PC.SetBytesProperty(PropertyID.PidTagAttachRendering, icon);
        if (!string.IsNullOrEmpty(original?.ContentId)) att.PC.SetStringProperty(PropertyID.PidTagAttachContentId, original.ContentId);
        att.StoreMessage(inner);
        att.SaveChanges(owner.SubnodeBTree);
        owner.AddAttachment(att);
    }

    private void WriteAttachment(PSTFile file, Note note, MailAttachment a, Reverse.OriginalFile? original)
    {
        if (a.Mail is { } mail) { WriteAttachedMail(file, note, a, mail, original); return; }
        _attachmentWriter.Write(file, note, new AttachmentSpec(
            a.FileName, a.MimeType, a.Content,
            ContentId: a.ContentId, ContentLocation: a.ContentLocation,
            IsInline: a.IsInline, Charset: a.Charset) { Original = original, Link = a.Link, NameMadeUp = a.NameMadeUp, IsMail = a.IsMail, Created = a.Created, Modified = a.Modified }, _activeCancellationToken);
    }

    // Windows FILETIME epoch is 1601-01-01. DateTime.ToFileTimeUtc() throws
    // ArgumentOutOfRangeException for dates before that, which would skip the
    // whole message. Clamp to the valid range instead.
    internal static readonly DateTime MinFileTime = new DateTime(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static DateTime ClampToFileTimeRange(DateTime utcDate) =>
        utcDate < MinFileTime ? MinFileTime : utcDate;
}
