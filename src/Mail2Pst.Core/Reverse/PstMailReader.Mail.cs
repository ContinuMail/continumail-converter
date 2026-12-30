// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reporting;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse;

public static partial class PstMailReader
{
    // Reads an optional property. One stored with the wrong type or damaged data counts as absent.
    private static T? Optional<T>(Func<T?> read, string what, Action<string>? warn)
    {
        try { return read(); }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex))
        {
            warn?.ReadFailure(ex, "property-unreadable", $"Could not read {what} ({ex.GetType().Name}). Continued without it.");
            return default;
        }
    }

    private static PstMailMessage ReadNote(MessageObject note, MailFolder folder, NamedProperties names, Action<string>? onWarning, ReadBudget budget, int depth = 0)
    {
        // Without its property list the message itself is unreadable. Every later read is optional.
        note.PC.GetRecordByPropertyID(PropertyID.PidTagMessageClass);
        StoredText.Prepare(note, folder);
        string message = $"message {note.NodeID.Value} in '{FolderName(folder)}'";
        string? Text(PropertyID id, string what) =>
            budget.Add(Optional(() => note.PC.GetStringProperty(id), $"the {what} of {message}", onWarning));
        int? Number(PropertyID id, string what) =>
            Optional(() => note.PC.GetInt32Property(id), $"the {what} of {message}", onWarning);

        var recipients = new List<PstRecipient>();
        var others = new List<(PstRecipient, int?)>();
        var rows = new Dictionary<int, PstRecipient>();
        int recipientCount = Optional<int?>(() => note.RecipientCount, $"the recipients of {message}", onWarning) ?? 0;
        // Every mail has the list, even if it is empty. The names above the mail then say that there were people.
        if (recipientCount == 0 && !HasPart(note, (uint)InternalNodeName.NID_RECIPIENT_TABLE) && string.IsNullOrWhiteSpace(Headers()) &&
            new[] { PropertyID.PidTagDisplayTo, PropertyID.PidTagDisplayCc, PropertyID.PidTagDisplayBcc }.Any(id => !string.IsNullOrWhiteSpace(Optional(() => note.PC.GetStringProperty(id), "", null))))
            onWarning?.Report("recipient-list-missing", $"The list of recipients of {message} is gone from the PST.", IssueOrigin.Source);
        for (int i = 0; i < recipientCount; i++)
        {
            if (!budget.TryAddRow(256, $"recipient {i + 1} of {message}")) break;
            var table = note.RecipientsTable!;
            try
            {
                // Meeting flags and tracking status can be absent on individual mail rows.
                string? Column(PropertyID id) => budget.Add(StoredText.Column(note, i, id));
                int? raw = table.ContainsPropertyColumn(PropertyID.PidTagRecipientType, PropertyTypeName.PtypInteger32)
                    ? table.GetInt32Property(i, PropertyID.PidTagRecipientType) : null;
                // MS-OXOMSG 2.2.3.1: resend flags do not change To/Cc/Bcc visibility.
                raw &= 0x6FFFFFFF;
                if (raw == 0) continue;   // the author
                PstRecipientKind? kind = raw switch { 1 => PstRecipientKind.To, 2 => PstRecipientKind.Cc, 3 => PstRecipientKind.Bcc, _ => null };
                string? address = Column(PropertyID.PidTagEmailAddress);
                string? name = Column(PropertyID.PidTagDisplayName);
                AddressGap gap = default;
                if (!IsMailbox(address))
                {
                    string? smtp = Column((PropertyID)0x39FE); // PidTagSmtpAddress
                    // Outlook drafts can store an unresolved, literal SMTP address only
                    // as the display name. Never override a directory or other identity.
                    if (string.IsNullOrWhiteSpace(address) && string.IsNullOrWhiteSpace(smtp) &&
                        string.IsNullOrWhiteSpace(Column(PropertyID.PidTagAddressType)) && IsMailbox(name))
                    {
                        smtp = name;
                        name = null;
                        onWarning?.Report("recipient-address-inferred", "Used a literal mailbox from an unresolved recipient display name.", IssueOrigin.Notice);
                    }
                    string? typed = WithType(address, Column(PropertyID.PidTagAddressType));
                    int row = i;
                    if (!string.IsNullOrWhiteSpace(smtp)) address = smtp;
                    else if (IsLocalName(typed)) address = typed;
                    else (address, gap) = DirectoryAddresses.Resolve(names.Directory, address, () => EntryId(table, row), () => SearchKey(table, row));
                }
                if (kind is null)
                {
                    onWarning?.Report("recipient-type-unsupported", $"A recipient with missing or unsupported recipient type ({raw}) is in a header field of its own.");
                    others.Add((new PstRecipient(address ?? string.Empty, name, default) { Gap = gap }, raw));
                    continue;
                }
                name = Writing.LongName.Whole(name, address, Headers);
                recipients.Add(rows[i] = new PstRecipient(address ?? string.Empty, name, kind.Value) { Gap = gap, IsOrganizer = table.ContainsPropertyColumn((PropertyID)0x5FFD, PropertyTypeName.PtypInteger32) && ((table.GetInt32Property(i, (PropertyID)0x5FFD) ?? 0) & 2) != 0,
                    Answered = table.ContainsPropertyColumn((PropertyID)0x5FFF, PropertyTypeName.PtypInteger32) ? table.GetInt32Property(i, (PropertyID)0x5FFF) ?? 0 : 0 });
            }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex))
            {
                onWarning?.ReadFailure(ex, "recipient-row-omitted", $"Omitted unreadable recipient row {i + 1}.");
            }
        }

        var attachments = new List<PstAttachment>();
        int? attachmentCount = Optional<int?>(() => note.AttachmentCount, $"the attachments of {message}", onWarning);
        if (attachmentCount == 0 && !HasPart(note, (uint)InternalNodeName.NID_ATTACHMENT_TABLE) && Optional(() => StoredFiles(note), "", null) is > 0 and var unlisted)
        {
            onWarning?.Report("attachment-list-missing", $"The list of attachments of {message} is gone from the PST. {unlisted} attachment(s) are missing.", IssueOrigin.Source, unlisted);
            attachmentCount = null;     // the mail had files, so the message about lost files applies
        }
        for (int i = 0; i < attachmentCount; i++)
        {
            string where = $"attachment {i + 1} in '{FolderName(folder)}', message {note.NodeID.Value}";
            if (!budget.TryAddRow(1024, where)) break;
            try
            {
                if (ReadAttachment(note, i, where, folder, names, onWarning, budget, depth) is { } attachment)
                    attachments.Add(attachment);
            }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex))
            {
                onWarning?.ReadFailure(ex, "attachment-omitted", $"Omitted {where}: unreadable attachment ({ex.GetType().Name}).");
            }
        }

        bool lostFiles = attachments.Count != attachmentCount;
        int? htmlCodepage = Number(PropertyID.PidTagInternetCodepage, "code page");
        byte[]? html = budget.Add(Optional(() =>
        {
            // The same property ID also exists as text (PidTagBodyHtml).
            if (note.PC.GetRecordByPropertyID(PropertyID.PidTagHtml) is not { } record) return null;
            if (record.wPropType != PropertyTypeName.PtypString)
                return Writing.NullCharacters.Html(note.PC) ?? Array.Empty<byte>();
            htmlCodepage = 65001;
            return Encoding.UTF8.GetBytes(note.PC.GetStringProperty(PropertyID.PidTagHtml));
        }, $"the HTML body of {message}", onWarning));
        string? plain = Text(PropertyID.PidTagBody, "text body");
        byte[]? original = null;
        StoredBodies? bodies = null;
        int? native = Number(StoredText.NativeBody, "kind of body");
        bool hasRtf = note.PC.GetRecordByPropertyID(PropertyID.PidTagRtfCompressed) is not null, hasWeb = html is { Length: > 0 };
        if (hasRtf || hasWeb && native is not null and not 3)
        {
            byte[]? compressed = !hasRtf ? null : Optional(() => note.PC.GetBytesProperty(PropertyID.PidTagRtfCompressed), $"the RTF body of {message}", onWarning) ?? [];
            budget.Add(compressed);
            var placed = attachments.Where(a => a.Position is not null).OrderBy(a => a.Position).ToList();
            RtfBody? rtf = compressed is null ? null : RtfBodyConverter.Convert(compressed, onWarning, budget.Token, placed.ConvertAll(a => a.InText!));
            // The converted text can be many times larger, and stays in memory with the message.
            budget.Add(rtf?.Html);
            budget.Add(rtf?.Plain);
            bool unreadable = hasRtf && rtf is null;
            string? web = !hasWeb ? null : TextDecoder.DecodeStored(html!, htmlCodepage, ReadMessageCodepage(note, folder, null))?.Text ?? Encoding.Latin1.GetString(html!);
            StoredText.Body body = StoredText.Choose(plain, web, rtf, native);
            if (unreadable)
                onWarning?.Report("rtf-body-omitted", $"Message {note.NodeID.Value} has an unreadable RTF body. Exported {(body.Web ? "its HTML" : string.IsNullOrWhiteSpace(plain) ? "with an empty body" : "only its plain text")}.");
            if (body.Differ)
                onWarning?.Report("rtf-out-of-date", $"Message {note.NodeID.Value} holds texts that differ in what they say or how they look. Exported the one that Outlook shows.");
            if (body.Keep || unreadable)
            {
                original = compressed;
                bodies = new(html, plain is null ? null : MemoryMarshal.AsBytes(plain.AsSpan()).ToArray(), htmlCodepage);
                if (depth > 0 && body.Differ)
                    onWarning?.Report("original-format-omitted", $"The other texts of message {note.NodeID.Value} cannot be kept, because it is attached to another mail.");
            }
            else if (body.Rtf is { Encapsulated: false, Html: not null }) original = compressed;
            plain = body.Plain;
            if (!body.Web) html = null;
            if (body.Html is not null)
            {
                html = Encoding.UTF8.GetBytes(body.Html);
                htmlCodepage = 65001;
            }
            foreach (RtfPicture picture in body.Rtf?.Pictures ?? [])
                attachments.Add(new PstAttachment("", picture.ContentType, picture.ContentId, IsInline: true,
                    OpenRead: () => new MemoryStream(budget.Add(picture.Data)!, writable: false), Length: picture.Data.Length) { Original = new(OriginalFile.Picture, attachments.Count) });
            if (body.Rtf is { Html: not null } && !body.Rtf.Lost.Contains("objattph"))
                foreach (PstAttachment picture in placed.Where(a => a.InText!.ContentId is { } id && body.Html!.Contains("cid:" + id)))
                    attachments[attachments.IndexOf(picture)] = picture with { IsInline = true, ContentId = picture.InText!.ContentId };
            if (body.Rtf?.Lost.Count > 0)
                onWarning?.Report("rtf-body-converted", $"Message {note.NodeID.Value} has formatted text in RTF. Converted it; formatting may differ.");
        }
        DateTimeOffset? date = null;
        DateTime? submit = Optional(() => note.PC.GetDateTimeProperty(PropertyID.PidTagClientSubmitTime), $"the sent date of {message}", onWarning);
        if (submit.HasValue)
            date = new DateTimeOffset(DateTime.SpecifyKind(submit.Value, DateTimeKind.Utc));

        int msgFlags = Number(PropertyID.PidTagMessageFlags, "read status") ?? 0;
        int? lastVerb = Number(PropertyID.PidTagLastVerbExecuted, "reply status");

        IReadOnlyList<string> categories = Array.Empty<string>();
        if (names.Keywords is ushort kid)
        {
            categories = Optional(() => note.PC.GetRecordByPropertyID((PropertyID)kid) is { } rec
                ? StoredText.Names(note.PC, rec, budget.Add(note.PC.GetExternalRecordData(rec))) : null,
                $"the categories of {message}", onWarning) ?? categories;
        }

        AddressGap fromGap = default, senderGap = default;
        string? from = Text(PropertyID.PidTagSentRepresentingEmailAddress, "sender");
        if (!IsMailbox(from)) from = (Text((PropertyID)0x5D02, "sender") is { } known && !string.IsNullOrWhiteSpace(known) ? known : null) ?? Directory(from, 0x0041, 0x003B, out fromGap, 0x0065, 0x5D02) ?? WithType(from, Text(PropertyID.PidTagSentRepresentingAddressType, "sender")); // PidTagSentRepresentingSmtpAddress
        string? Directory(string? address, int entryId, int searchKey, out AddressGap gap, params int[] own)
        {
            (string? found, gap) = DirectoryAddresses.Resolve(names.Directory, address, () => Bytes(entryId), () => Bytes(searchKey));
            if (found is null && gap == AddressGap.NotInSource && !(address is { Length: > 0 }) && (IsUnreadable(entryId) || IsUnreadable(searchKey) || own.Any(IsUnreadable))) gap = AddressGap.Damaged;
            return found;
            byte[]? Bytes(int id) => Optional(() => note.PC.GetBytesProperty((PropertyID)id), $"the sender of {message}", onWarning);
        }

        bool IsUnreadable(int id)
        {
            try { _ = id is 0x0065 or 0x5D02 or 0x0C1F or 0x5D01 ? note.PC.GetStringProperty((PropertyID)id) : (object?)note.PC.GetBytesProperty((PropertyID)id); return false; }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return true; }
        }

        string? fromName = Text(PropertyID.PidTagSentRepresentingName, "sender name");
        string? sender = Text((PropertyID)0x5D01, "sender"); // PidTagSenderSmtpAddress
        if (!IsMailbox(sender))
        {
            string? stored = Text(PropertyID.PidTagSenderEmailAddress, "sender");
            sender = Directory(stored, 0x0C19, 0x0C1D, out senderGap, 0x0C1F, 0x5D01) ?? WithType(stored, Text(PropertyID.PidTagSenderAddressType, "sender"));
        }
        string? senderName = Text(PropertyID.PidTagSenderName, "sender name");
        senderName = Writing.LongName.Whole(senderName, sender, Headers);
        fromName = Writing.LongName.Whole(fromName, from, Headers);
        string? Headers() => Optional(() => note.PC.GetStringProperty(PropertyID.PidTagTransportMessageHeaders), $"the header fields of {message}", null);
        // A delegate is not necessarily the author. Use Sender only as a last
        // resort when neither represented identity nor transport From is present.
        bool noAuthor = string.IsNullOrWhiteSpace(from) && string.IsNullOrWhiteSpace(fromName);

        int flag = Number(PropertyID.PidTagFlagStatus, "follow-up flag") ?? 0;
        FollowUpFlag? followUp = ReadFlag();

        OutlookOnlyValues? values = Optional(() => OutlookOnlyValues.Of(note, (msgFlags & 0x0008) != 0, depth > 0), $"the values that only Outlook has of {message}", onWarning);
        foreach (Writing.MeetingValue value in values?.Values ?? []) budget.Add(value.ToLine());
        // An attached mail has no place in the list of tasks. The values have its flag.
        if (followUp is not null && depth > 0 && values is null) onWarning?.Report("follow-up-omitted", $"The dates, reminder, text, colour or completion of the follow-up flag of {message} was not exported.");
        if (values is { Omitted.Count: > 0 })
            onWarning?.Report("outlook-values-omitted", $"Thunderbird has no place for these of {message}: {string.Join(", ", values.Omitted)}. They were not exported.");

        // A plain flag is a star. Null when there is nothing more than that.
        FollowUpFlag? ReadFlag()
        {
            bool Yes(PropertyID? id) => id is { } known && Optional(() => note.PC.GetBooleanProperty(known), $"the reminder of {message}", onWarning) == true;
            DateTime? Time(PropertyID? id) => id is { } known ? Optional(() => note.PC.GetDateTimeProperty(known), $"the flag of {message}", onWarning) : null;
            string? Words(PropertyID? id) => id is { } known && Text(known, "flag text") is { Length: > 0 } words ? words : null;
            bool rings = Yes(names.Flag.ReminderSet);
            if (flag == 0 && !rings) return null;      // Outlook leaves the old values behind when the flag is cleared
            DateTime? start = Time(names.Flag.Start), due = Time(names.Flag.Due), reminder = rings ? Time(names.Flag.Reminder) : null, signal = rings ? Time(names.Flag.Signal) : null;
            string? text = Words(names.Flag.Text), title = Words(names.Flag.Title);
            if (title == Optional(() => note.Subject, $"the subject of {message}", null)) title = null;
            int colour = Number(PropertyID.PidTagFollowupIcon, "flag colour") ?? 0;
            var (startAt, dueAt) = FollowUpTime.Read(Words(names.Flag.Times));
            bool finished = flag == FollowUpFlag.Finished, toDo = ((Number((PropertyID)0x0E2B, "To-Do mark") ?? 0) & 1) != 0;
            if (flag == FollowUpFlag.Flagged && !toDo && !rings && start is null && due is null && title is null && colour == 0 && text is null) return null;
            return new(flag, colour, text, title, start, due, reminder ?? signal, signal > reminder ? signal : null,
                finished ? Time(names.Flag.Done) : null, finished ? Time((PropertyID)0x1091) : null, toDo,
                toDo && Time(names.Flag.Place) is { } place ? $"{place.Ticks}/{string.Concat((Words(names.Flag.PlaceWithin) ?? "").Where(char.IsAsciiDigit))}" : null, FollowUpTime.For(start, startAt), FollowUpTime.For(due, dueAt));
        }

        // When and where the meeting is, is in properties of its own.
        string? type = Text(PropertyID.PidTagMessageClass, "message class");
        DeliveryReport? about = type is not null && IsClass(type, "REPORT") ? ReadReport() : null;
        // The note has the calendar text itself. It counts only as long as the meeting is the same.
        bool meeting = type is not null && IsClass(type, "IPM.Schedule");
        bool sameMeeting = meeting && Optional<bool?>(() => Writing.MeetingWriter.Fits(note), $"the meeting of {message}", onWarning) == true;
        MeetingCalendar? calendar = meeting ? Optional(() => MeetingCalendar.Read(note), $"the meeting of {message}", onWarning) : null;
        List<PstRecipient> callers = meeting ? recipients.Where(r => r.IsOrganizer).DistinctBy(r => r.Address, StringComparer.OrdinalIgnoreCase).ToList() : [];
        bool undecided = callers.Count > 0 && OnlyReceivers();
        calendar = callers.Count > 1 || calendar is null ? null : calendar with { Caller = callers.FirstOrDefault() };
        if (calendar?.ToPart("", null, author: IsAddress(from) ? from : null, recipients) is null) calendar = null;
        // A text of an earlier export also has the values beside it. They can have changed since.
        bool? sealedSame = sameMeeting ? calendar?.IsIn(Text(Models.BodyLayout.Property, "body layout")) : null;
        if (sealedSame == false) sameMeeting = false;
        // The text of another program says all of it, as long as Outlook has only what came from there.
        bool saysAll = sameMeeting && sealedSame is null && !undecided && Optional<bool?>(() => Writing.MeetingWriter.Unchanged(note), $"the meeting of {message}", onWarning) == true;
        if (saysAll) { }
        else if (meeting && !undecided && calendar is { Exact: false, Beside: not null } && (!sameMeeting || sealedSame == true))
            onWarning?.Report("meeting-values-kept", $"Outlook has more about {message}, a meeting message, than Thunderbird can show. The calendar text keeps it, and an import puts it back.", Reporting.IssueOrigin.Destination);
        else if (meeting && (undecided || calendar is not { Exact: true }))
            onWarning?.Report("special-item-partial", $"Not everything that the PST says about {message} could be exported: it is a meeting message.");

        if (!sameMeeting && calendar?.IsMisread(Calendar.CalendarEventMapper.UtcNow) == true)
            onWarning?.Report("invitation-near-clock-change", $"{message} is an invitation to a meeting near a change of the clock. Its text is right, but Thunderbird can show the meeting an hour wrong after you accept it.", Reporting.IssueOrigin.Converter);

        // The calendar text has the reminder of an invitation, so it is no task.
        if (calendar?.Reminder is not null) followUp = null;

        // Outlook lists who called the meeting among the people, whether the mail went there or not. Only the stored
        // fields know. True when they do not.
        bool OnlyReceivers()
        {
            var stored = StoredHeaders.Parse(Text(PropertyID.PidTagTransportMessageHeaders, "internet headers") ?? "", out _);
            var receivers = new[] { MimeKit.HeaderId.To, MimeKit.HeaderId.Cc }.SelectMany(f => AddressField.Mailboxes(stored, f)).ToList();
            bool answer = type!.Contains(".Resp.", StringComparison.OrdinalIgnoreCase), open = false;
            bool Is(string? a, string? b) => !string.IsNullOrWhiteSpace(a) && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            PstRecipient[] all = recipients.ToArray();
            recipients.RemoveAll(r =>
            {
                if (!r.IsOrganizer) return false;
                if (all.Any(o => !o.IsOrganizer && Is(o.Address, r.Address))) return true;
                if (receivers.Count > 0 && receivers.Exists(p => Is(p.Address, r.Address) || Is(p.Name, r.DisplayName))) return false;
                if (receivers.Count > 0 && IsMailbox(r.Address) || receivers.Count == 0 && !answer) return true;   // nobody invites themselves
                open |= receivers.Count > 0 || all.Length > 1;
                return false;
            });
            return open;
        }

        DeliveryReport? ReadReport()
        {
            void Partial() => onWarning?.Report("special-item-partial", $"Not everything that the PST says about {message} could be exported: it is a delivery report or a receipt.");
            // A class that nobody knows can still name the people who were not reached.
            bool known = DeliveryReport.OfClass(type) is not null;
            DeliveryReport kind = DeliveryReport.OfClass(type) ?? new(null, null);
            string? Of(int id) => Text((PropertyID)id, "report") is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;
            DateTimeOffset? sent = submit is { } utc ? new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)) : null;
            bool complete = known, numbers = false;
            var stored = StoredHeaders.Parse(Text(PropertyID.PidTagTransportMessageHeaders, "internet headers") ?? "", out _);
            var receivers = new[] { MimeKit.HeaderId.To, MimeKit.HeaderId.Cc }.SelectMany(f => AddressField.Mailboxes(stored, f)).Select(p => p.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var people = new List<ReportPerson>();
            var told = new HashSet<PstRecipient>(ReferenceEqualityComparer.Instance);
            for (int i = 0; i < recipientCount; i++)
            {
                int row = i;
                try
                {
                    var table = note.RecipientsTable!;
                    int? Code(int id) => table.ContainsPropertyColumn((PropertyID)id, PropertyTypeName.PtypInteger32) ? table.GetInt32Property(row, (PropertyID)id) : null;
                    DateTimeOffset? When(int id) => table.ContainsPropertyColumn((PropertyID)id, PropertyTypeName.PtypTime) && table.GetDateTimeProperty(row, (PropertyID)id) is { } t ? new(DateTime.SpecifyKind(t, DateTimeKind.Utc)) : null;
                    string? Words(int id) => budget.Add(StoredText.Column(note, row, (PropertyID)id)) is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;
                    var person = new ReportPerson(null, null) { Reason = Code(0x0C04), Diagnostic = Code(0x0C05), Status = Code(0x0C20), Details = Words(0x0C1B), Server = Words(0x0C21), Text = Words(0x1001), Delivered = When(0x0010), Reported = When(0x0032) is { } at && at != sent ? at : null, NdrStatus = Code(0x0C06) };
                    bool says = person != new ReportPerson(null, null);
                    if (kind.IsReceipt) { if (says) complete = false; continue; }
                    PstRecipient? who = rows.GetValueOrDefault(row);
                    if (who is not null) told.Add(who);
                    numbers |= says;
                    // Every row is somebody whom the report is about. Only the header fields can say that it is a receiver of the report.
                    if (!says && When(0x0032) is null)
                    {
                        if (who is not null && receivers.Contains(who.Address ?? "")) continue;
                        complete = false;
                    }
                    if (who is null || !IsMailbox(who.Address)) complete = false;
                    if (who?.Kind is PstRecipientKind.Cc or PstRecipientKind.Bcc) person = person with { Kind = who.Kind.ToString().ToLowerInvariant() };
                    people.Add(person with { Address = who is not null && IsMailbox(who.Address) ? who.Address : null, Name = who?.DisplayName });
                }
                catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { complete = false; }
            }
            if (!known && !numbers) { Partial(); return null; }
            // Outlook keeps the mail that asked for a receipt in the place of In-Reply-To. The stored field says which of them it is.
            string? answered = Of(0x1042);
            bool field = answered is not null && stored.Get(MimeKit.HeaderId.InReplyTo)?.Value.Contains(answered.Trim(' ', '<', '>'), StringComparison.Ordinal) == true;
            // The returned mail says it better.
            PstMailMessage? returned = attachments.Select(a => a.EmbeddedMessage).OfType<PstMailMessage>().FirstOrDefault();
            string? asked = Of(0x1046) ?? (kind.IsReceipt && !field ? answered : null);
            var original = new List<(string, string)>();
            void Original(string field, string? value, string? known) { if (value is not null && value != known) original.Add((field, value)); }
            string? Names(PstRecipientKind of) => returned is null ? null : string.Join("; ", returned.Recipients.Where(r => r.Kind == of).Select(r => r.DisplayName ?? r.Address));
            Original("X-Original-Message-Class", DeliveryReport.AboutClass(type), null);
            if (!kind.IsReceipt) Original("X-Original-Message-ID", asked, returned?.MessageId);
            Original("X-Original-Subject", Of(0x0049), returned?.Subject);
            DateTimeOffset? Moment(int id) => Optional(() => note.PC.GetDateTimeProperty((PropertyID)id), $"the report of {message}", onWarning) is { } t ? new(DateTime.SpecifyKind(t, DateTimeKind.Utc)) : null;
            foreach (var (name, id) in new[] { ("X-Report-Date", 0x0032), ("X-Receipt-Date", 0x002A), ("X-Original-Delivery-Date", 0x0055) })
                if (Moment(id) is { } moment && moment != sent) original.Add((name, MimeKit.Utils.DateUtils.FormatDate(moment)));
            Original("X-Report-Name", Of(0x003A), null);
            Original("X-Original-Sender", Of(0x005A), null);
            Original("X-Original-From", Of(0x004D), null);
            // Without a body this text is the body.
            if (!string.IsNullOrWhiteSpace(plain) || html is { Length: > 0 }) Original("X-Report-Text", Of(0x1001), plain?.Trim());
            if (Moment(0x004E) is { } time && returned?.Date?.ToUnixTimeSeconds() != time.ToUnixTimeSeconds())
                original.Add(("X-Original-Date", MimeKit.Utils.DateUtils.FormatDate(time)));
            Original("X-Original-To", Of(0x0074), Names(PstRecipientKind.To));
            Original("X-Original-Cc", Of(0x0073), Names(PstRecipientKind.Cc));
            Original("X-Original-Bcc", Of(0x0072), Names(PstRecipientKind.Bcc));
            // The rows are not the ones that the report was sent to. Only its own header fields say who that was.
            recipients.RemoveAll(r => told.Contains(r));
            // Nothing says whom the mail failed for, or who got the report.
            if (!kind.IsReceipt && people.Count == 0) complete = false;
            if (told.Count > 0 && !recipients.Any(r => r.Kind == PstRecipientKind.To) && stored.Get(MimeKit.HeaderId.To) is null) complete = false;
            if (!complete) Partial();
            byte[]? key = Optional(() => note.PC.GetBytesProperty((PropertyID)0x0025), $"the report of {message}", onWarning);
            return kind with
            {
                Disposition = kind.IsReceipt ? Of(0x0080) ?? kind.Disposition : null, How = Of(0x0081), RepliesToo = field || answered is not null && answered != asked, Server = Of(0x6820), OriginalId = asked, Text = Of(0x1001),
                Key = key is { Length: > 0 } ? Convert.ToBase64String(key) : null, Original = original, People = people,
            };
        }

        var tags = names.Tags is ushort noted ? TagIdentity.Read(Text((PropertyID)noted, "tags")) : [];
        KeptSource? kept = Optional(() => KeptSource.Read(note.PC.GetBytesProperty(KeptSource.Property)), $"the original of {message}", null);
        bool? sealed_ = kept is null ? false : Optional<bool?>(() => Writing.SourceSeal.Of(note, kept, depth > 0).AsSpan().SequenceEqual(kept.Seal), $"the original of {message}", null);
        bool same = sealed_ == true;
        bool shortened = Optional<bool?>(() => Writing.AuthorsMark.IsShortened(note.PC, names.ReplyIsShortened), "the mark of the replies", onWarning) == true;
        return new PstMailMessage(
            Subject: budget.Add(Optional(() => note.Subject, $"the subject of {message}", onWarning)),
            FromAddress: from,
            Recipients: recipients,
            Date: date,
            MessageId: Text(PropertyID.PidTagInternetMessageId, "Message-ID"),
            InReplyTo: Text(PropertyID.PidTagInReplyToId, "In-Reply-To ID"),
            References: Text(PropertyID.PidTagInternetReferences, "References"),
            PlainBody: plain,
            HtmlBody: html,
            InternetCodepage: htmlCodepage,
            TransportHeaders: Text(PropertyID.PidTagTransportMessageHeaders, "internet headers"),
            IsRead: (msgFlags & 0x0001) != 0,
            IsReplied: lastVerb is 102 or 103,
            IsForwarded: lastVerb is 104 || (lastVerb is 102 or 103 && names.Forwarded is ushort forwarded &&
                (Optional(() => note.PC.GetBooleanProperty((PropertyID)forwarded), $"the forward status of {message}", onWarning) ?? false)),
            Categories: TagIdentity.Exact(categories, tags),
            Attachments: attachments)
        {
            OtherRecipients = others,
            FromName = fromName,
            FallbackSender = noAuthor ? sender : null,
            FallbackSenderName = noAuthor ? senderName : null,
            SenderAddress = sender,
            SenderName = senderName,
            Importance = Number(PropertyID.PidTagImportance, "importance"),
            Sensitivity = Number(PropertyID.PidTagSensitivity, "sensitivity"),
            IsFlagged = flag == FollowUpFlag.Flagged,
            FollowUp = followUp,
            IsDraft = (msgFlags & 0x0008) != 0,
            IsAttached = depth > 0,
            WroteDraft = names.Draft is ushort draft && Optional(() => note.PC.GetBooleanProperty((PropertyID)draft), "the draft marker", onWarning) == true,
            Priority = names.Priority is ushort level ? Number((PropertyID)level, "priority") : null,
            ReadStateUnknown = (depth > 0 || (msgFlags & 0x0001) == 0) && names.UnknownRead is ushort unknown && Optional(() => note.PC.GetBooleanProperty((PropertyID)unknown), "the read state marker", onWarning) == true,
            ReadReceiptRequested = Optional(() => note.PC.GetBooleanProperty(PropertyID.PidTagReadReceiptRequested), $"the receipt request of {message}", onWarning),
            DeliveryReceiptRequested = Optional(() => note.PC.GetBooleanProperty((PropertyID)0x0023), $"the delivery receipt request of {message}", onWarning),
            Expires = Optional(() => note.PC.GetDateTimeProperty((PropertyID)0x0015), $"the expiry of {message}", onWarning) is { } expires
                ? new DateTimeOffset(DateTime.SpecifyKind(expires, DateTimeKind.Utc)) : null,
            Tags = tags,
            Layout = !meeting || sameMeeting ? Text(Models.BodyLayout.Property, "body layout") : null,
            Key = depth == 0 && names.Store is { } store ? $"{store} {note.NodeID.Value}" : null,
            Rtf = depth == 0 ? original : null,
            Bodies = depth == 0 ? bodies : null,
            LostFiles = lostFiles,
            OutlookValues = values?.Values ?? [],
            NativeBody = native,
            DeliveryTime = ReadDeliveryTime(note, onWarning),
            MessageCodepage = ReadMessageCodepage(note, folder, onWarning),
            ReplyIsShortened = shortened,
            ReplyRecipientEntries = shortened || Optional<bool?>(() => Writing.AuthorsMark.IsReply(note.PC, names.ReplyIsAuthors), "the mark of the replies", onWarning) == true ? null : ReadReplyEntries(note, onWarning) ??
                (names.Reply is ushort reply && Optional(() => note.PC.GetBooleanProperty((PropertyID)reply), "the reply marker", onWarning) == true ? [] : null),
            ReplyRecipientNames = Text((PropertyID)0x0050, "reply names"),
            Restore = note.PC.Restore,
            FindAddress = name => names.Directory.Value.Find(name) is { } found ? (found, default) : (null, names.Directory.Value.WhyNot(name)),
            FromGap = fromGap,
            SenderGap = senderGap,
            MessageClass = type,
            Kept = kept,
            KeptIsOld = !same,
            SealIsUnreadable = sealed_ is null,
            SealedWith = same ? Optional(() => note.PC.GetBytesProperty(OriginalKey.Property), $"the key of {message}", null) is { Length: OriginalKey.Length } sealedWith ? sealedWith : null : null,
            KeptIsDamaged = () => Optional<bool?>(() => KeptMail.IsDamaged(note, depth), $"the original of {message}", null) == true,
            KeptFile = index => KeptMail.FileOf(note, index, depth, verified: true),
            Report = about,
            Meeting = calendar,
            Topic = calendar is { Title: null } && Optional<bool?>(() => Writing.MeetingWriter.IsImported(note), $"the meeting of {message}", null) != true ? Text(PropertyID.PidTagConversationTopic, "topic") : null,
            ConversationTopic = () => Optional(() => note.PC.GetStringProperty(PropertyID.PidTagConversationTopic), $"the topic of {message}", null),
            TopicIsFresh = calendar is not null && Optional<bool?>(() => note.PC.GetBooleanProperty((PropertyID)0x3016), $"the topic of {message}", null) == true,
            AuthorsProven = Optional<bool?>(() => Writing.AuthorsMark.IsProof(note.PC, names.Authors), $"the authors of {message}", names.Authors is null ? null : onWarning) == true,
        };
    }
}
