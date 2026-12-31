// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using System.Formats.Asn1;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reporting;
using MimeKit;
using MimeKit.Cryptography;
using MimeKit.Utils;

namespace Mail2Pst.Core.Reverse;

/// <summary>
/// Reconstructs a MimeKit <see cref="MimeMessage"/> from one read-back <see cref="PstMailMessage"/> — the
/// inverse of the forward <c>PstWriter</c>/<c>AttachmentWriter</c>. Discrete MAPI props win for structure and
/// display fields; MIME-structural headers are regenerated from the built body tree; every other stored
/// header is kept in its place and as it was written. NEVER emits <c>X-Mozilla-*</c> state headers — the <c>MboxTreeWriter</c> owns those. Lossy points
/// are reported through the constructor-injected <paramref name="onWarning"/> sink (the <see cref="Reconstruct"/>
/// seam has no warning parameter).
/// </summary>
public sealed partial class MimeReconstructor : IMimeReconstructor
{
    private readonly Action<string>? _onWarning;

    /// <summary>The names of the tags in this export, which the main mails use too.</summary>
    internal TagTable? Tags { get; set; }
    /// <summary>What sealed the originals; null when no mail has one.</summary>
    internal byte[]? OriginalKey { get; private set; }
    /// <summary>A greater original is left out.</summary>
    internal long MostOriginalBytes { get; init; } = OriginalFormat.Most;

    public MimeReconstructor(Action<string>? onWarning = null) => _onWarning = onWarning;

    public MimeMessage Reconstruct(PstMailMessage message)
    {
        _key = message.Key;
        message = message with { TransportHeaders = StoredHeaders.AsSent(message.TransportHeaders, message.FromAddress, message.FromName, message.Subject, message.ConversationTopic) };
        var mime = new MimeMessage();
        // MimeKit's generated ID contains this computer's name. Keep a missing ID missing.
        mime.Headers.Remove(HeaderId.MessageId);
        ApplyIdentityHeaders(mime, message);   // discrete props WIN
        OriginalFormat? original = null;
        // S/MIME items keep the original secure entity; everything else gets a regenerated tree.
        MimeEntity? arranged = StoredSmimeBody(message) ?? OriginalLayout(message);
        mime.Body = arranged ?? WithOriginal(message, out original);
        List<Action> copies = [];
        for (int missing = EscapedLinks.Add(mime.Body, copies, exact: arranged is not null); missing > 0; missing--)
            _onWarning?.Report("inline-picture-not-shown", "Thunderbird does not show a picture in the text, because its link is written in another way than its name. The picture is in the mail.");
        ReportState(message, _onWarning);
        if (message.ReplyRecipientEntries is { Length: > 0 } entries && !TryApplyReplyEntries(mime, entries, message))
            _onWarning?.Report("reply-entries-invalid", "Invalid or unsupported Outlook Reply-To entries. Checking transport headers.");
        var described = new List<(string Name, string Value)>();
        List<Header> stored = ReadStoredHeaders(message, described);
        StoredBodyFields.Restore(mime.Body, described);
        FillFromStoredHeaders(mime, message, stored);
        if (mime.From.Count == 0 && !(string.IsNullOrWhiteSpace(message.FallbackSender) && string.IsNullOrWhiteSpace(message.FallbackSenderName)))
        {
            // Of some people Exchange keeps only their place in its directory. That is a name too, and the PST has no other.
            string? name = string.IsNullOrWhiteSpace(message.FallbackSenderName) && PstMailReader.IsDirectoryName(message.FallbackSender) ? message.FallbackSender : message.FallbackSenderName;
            AddPerson(mime.From, name, message.FallbackSender, "from", message.SenderGap);
        }
        ApplySender(mime, message, stored);
        ApplyMarks(mime, message, stored);
        AddOtherPeople(mime, message, stored);
        MergeStoredHeaders(mime, message, stored);
        bool plain = NeedsNoMimeFields(mime, message, stored);
        if (mime.Headers[GmailLabels.Field] is { } labels)
            mime.Headers[GmailLabels.History] = GmailLabels.Stamp(labels);
        if (message.DeliveryTime is { } delivered) ApplyDeliveryTime(mime, delivered, message.Date);
        int parts = 0;
        SetBoundaries(mime.Body, ref parts);
        if (original is not null && !original.AddTo((Multipart)mime.Body, OriginalKey = Reverse.OriginalKey.Of(message.Key!.Split(' ')[0]), MostOriginalBytes)) ReportTooLarge();
        foreach (Action copy in copies) copy();   // after the seal: the way back takes them out first
        if (!plain && !mime.Headers.Contains(HeaderId.MimeVersion)) mime.Headers.Add(HeaderId.MimeVersion, "1.0");
        MalformedType.Write(mime.Body);
        return message.IsAttached || !AddsVersion(mime) ? mime : Read(mime, withoutLine: false);
    }

    internal const string OtherRecipient = "X-Outlook-Other-Recipient";

    // Mail has no field for somebody who is neither To, Cc nor Bcc. A field that came with the mail stays.
    private void AddOtherPeople(MimeMessage mime, PstMailMessage m, List<Header> stored)
    {
        foreach (var (who, type) in m.OtherRecipients)
        {
            var one = new InternetAddressList();
            AddPerson(one, who.DisplayName, who.Address, "other", who.Gap);
            if (one.Count == 0) continue;
            string value = one[0].ToString(LineEnds.CrLf, encode: true) + (type is null ? " (no type)" : $" (type {type})");
            if (!stored.Any(h => h.Field.Equals(OtherRecipient, StringComparison.OrdinalIgnoreCase) && h.Value.Trim() == Rfc2047.DecodeText(Encoding.UTF8.GetBytes(value)))) AddAsWritten(mime, OtherRecipient, value);
        }
    }

    private const string Unset = "=-ContinuMail";

    // MimeKit takes boundaries by chance. Then the same mail is another one in every export, and Thunderbird takes the task
    // of a follow-up flag twice. The key is of the PST, so nobody who writes a mail can know a boundary in advance.
    private void SetBoundaries(MimeEntity entity, ref int count)
    {
        if (entity is not Multipart group) return;
        if (group.Boundary == Unset) group.Boundary = _key is null ? new Multipart().Boundary!     // the library makes one
            : "=-" + Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes($"{_key} {count++}")), 0, 16);   // as long as MimeKit makes them
        foreach (MimeEntity part in group) SetBoundaries(part, ref count);
    }

    private string? _key;

    // A delivery time alone cannot identify a server, so it never becomes a Received field. Delivery-Date holds a
    // time that those fields do not have. The PST has the current one.
    private void ApplyDeliveryTime(MimeMessage mime, DateTimeOffset delivered, DateTimeOffset? sent)
    {
        if (MimeMessageMapper.IsLastHop(mime, delivered)) return;
        if (mime.Headers[HeaderId.DeliveryDate] is { } old)
        {
            if (MailDate.Says(old, delivered)) return;
            ReportUnverified("Delivery-Date");
        }
        else if (!MimeMessageMapper.HadHop(mime) && delivered.ToUnixTimeSeconds() == sent?.ToUnixTimeSeconds()) return;
        mime.Headers[HeaderId.DeliveryDate] = DateUtils.FormatDate(delivered);
    }

    private List<Header> ReadStoredHeaders(PstMailMessage m, List<(string Name, string Value)> body)
    {
        if (string.IsNullOrEmpty(m.TransportHeaders)) return new();
        List<Header> stored = StoredHeaders.Parse(m.TransportHeaders, out int unreadable, body);
        // In front of all fields a line that is none hides the whole mail from other programs. A mail in a folder has the fields of Thunderbird before it.
        for (; m.IsAttached && stored.Count > 0 && PartFields.IsNoField(stored[0]); unreadable++) stored.RemoveAt(0);
        if (unreadable > 0)
            _onWarning?.Report("transport-headers-omitted", $"Omitted {unreadable} line(s) of the stored internet headers that are not headers. Kept the others.");
        return stored;
    }

    // [MS-OXOMSG]: the sender acted for the represented person, who is the author. Nothing proves that a
    // stored Sender is current when the PST names someone else, so the PST wins.
    private void ApplySender(MimeMessage mime, PstMailMessage m, List<Header> stored)
    {
        string? from = mime.From.Mailboxes.FirstOrDefault()?.Address;
        MailboxAddress? old = AddressField.Mailboxes(stored, HeaderId.Sender).FirstOrDefault() is { } parsed &&
            PstMailReader.IsAddress(parsed.Address) ? parsed : null;
        bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        if (!PstMailReader.IsAddress(m.SenderAddress))
        {
            // The stored sender counts only when the PST does not say anything. Two people can have one name.
            bool address = !string.IsNullOrWhiteSpace(m.SenderAddress), name = !string.IsNullOrWhiteSpace(m.SenderName);
            string? author = m.FromAddress ?? m.FallbackSender;
            if (!address && !name) mime.Sender = old;
            else if ((address && Same(m.SenderAddress, author)) ||
                (name && Same(m.SenderName, m.FromName ?? m.FallbackSenderName) && !(address && !string.IsNullOrWhiteSpace(author))))
            {
                // The author sent it. MergeStoredHeaders keeps what the field says.
            }
            else if (name)
            {
                mime.Sender = new MailboxAddress(m.SenderName, string.Empty);
                ReportNoAddress("sender", m.SenderGap);
            }
            else _onWarning?.Report("sender-omitted", "Omitted the actual sender, who has neither a name nor an internet address in the PST. Kept the author.");
            return;
        }
        if (!Same(m.SenderAddress, from) || Same(old?.Address, m.SenderAddress))
            mime.Sender = new MailboxAddress(m.SenderName ?? string.Empty, m.SenderAddress);
    }

    // The conversion to PST uses the address as the name when there is none.
    private static string NameOf(MailboxAddress mailbox) =>
        string.Equals(mailbox.Name, mailbox.Address, StringComparison.OrdinalIgnoreCase) ? string.Empty : mailbox.Name ?? string.Empty;

    private void ReportUnverified(string field, IssueOrigin origin = IssueOrigin.Converter) =>
        _onWarning?.Report("stored-value-unverified", $"The stored {field} header differs from the PST. Used the PST.", origin);

    private void ReportUnconfirmed(string field) =>
        _onWarning?.Report("stored-value-unverified", $"The PST does not confirm the stored {field} header. Used the stored one.");

    private static MimeEntity WithItsLineEnds(MimeEntity part)
    {
        if (!BodyMapper.HasOwnLineEnds(part)) return part;
        var file = (MimePart)part;
        var bytes = new MemoryStream();
        file.Content!.WriteTo(bytes);     // it has content, or it would have no line ends of its own
        file.Content = new MimeContent(bytes);
        file.ContentTransferEncoding = ContentEncoding.Base64;
        return part;
    }

    // The PST holds the current value. Stored fields stay only when they say the same.
    private void ApplyMarks(MimeMessage mime, PstMailMessage m, List<Header> stored)
    {
        void Drop(string field, IssueOrigin origin = IssueOrigin.Converter)
        {
            if (stored.RemoveAll(h => h.Field.Equals(field, StringComparison.OrdinalIgnoreCase)) > 0)
                ReportUnverified(field, origin);
        }
        // Outlook clears its mark when a request is handled. The mail that came still asks, and gets Thunderbird's mark for it.
        if (m.ReadReceiptRequested == false && (m.IsDraft || !Stored("Received"))) Drop("Disposition-Notification-To");
        // Outlook always notes one or the other. ContinuMail 0.3.4 did not.
        if (m.ReadReceiptRequested is null && Stored("Disposition-Notification-To"))
            _onWarning?.Report("receipt-state-unknown", "The PST does not say whether a receipt request was answered. Kept the request.", IssueOrigin.Source);
        // An attached mail cannot be sent from there, so for that one it is only a field.
        // Without our mark the field and the state are both as in the PST, so there is nothing to report.
        if (!m.IsDraft && !m.IsAttached && m.WroteDraft) Drop("X-Mozilla-Draft-Info", IssueOrigin.Notice);   // our own mark proves that it was removed
        if (StoredHeaders.Expiry(stored)?.ToUnixTimeSeconds() != m.Expires?.ToUnixTimeSeconds() && !(m.Expires is { } until && StoredHeaders.SaysExpiry(stored, until)))
        {
            if (m.Expires is null && StoredHeaders.HasOnlyNewExpiry(stored)) ReportUnconfirmed("Expires");
            else
            {
                Drop("Expires");
                Drop("Expiry-Date");
            }
        }
        bool Stored(string field) => stored.Any(h => h.Field.Equals(field, StringComparison.OrdinalIgnoreCase));
        // Thunderbird has the requests of a draft only in its settings. Sending adds the field.
        Header? settings = m.IsDraft ? stored.FirstOrDefault(h => h.Field.Equals("X-Mozilla-Draft-Info", StringComparison.OrdinalIgnoreCase)) : null;
        bool asked = settings is not null && StoredHeaders.DraftAsks(settings.Value, "receipt");
        settings?.SetRawValue(Encoding.UTF8.GetBytes(StoredHeaders.DraftInfo(Encoding.UTF8.GetString(settings.RawValue), m.ReadReceiptRequested, m.DeliveryReceiptRequested)));
        if (m.ReadReceiptRequested == true && !asked && !Stored("Disposition-Notification-To") && mime.From.Mailboxes.FirstOrDefault() is { Address.Length: > 0 } author)
            mime.Headers.Add(HeaderId.DispositionNotificationTo, author.ToString());
        if (m.Expires is { } expires && !Stored("Expires") && !Stored("Expiry-Date")) mime.Headers.Add("Expires", DateUtils.FormatDate(expires));
        // What Thunderbird writes for a draft without special settings. It is how it recognises one.
        if (m.IsDraft && !Stored("X-Mozilla-Draft-Info"))
            mime.Headers.Add("X-Mozilla-Draft-Info", StoredHeaders.DraftInfo("internal/draft; vcard=0; receipt=0; DSN=0; uuencode=0; attachmentreminder=0; deliveryformat=0", m.ReadReceiptRequested, m.DeliveryReceiptRequested));
        if (m.Priority is { } priority && Writing.PstWriter.Agrees(priority, m.Importance))
        {
            stored.RemoveAll(StoredHeaders.IsImportance);
            mime.Headers.Add(HeaderId.Importance, priority < 3 ? "high" : priority > 3 ? "low" : "normal");
            mime.Headers.Add(HeaderId.XPriority, priority.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        else if (m.Importance is { } importance && !StoredHeaders.SameImportance(stored, importance))
        {
            stored.RemoveAll(StoredHeaders.IsImportance);
            if (importance is 0 or 2)
            {
                mime.Headers.Add(HeaderId.Importance, importance == 2 ? "high" : "low");
                mime.Headers.Add(HeaderId.XPriority, importance == 2 ? "1" : "5");
            }
        }
        if (m.Sensitivity is { } sensitivity)
        {
            string? name = StoredHeaders.SensitivityName(sensitivity);
            if (stored.Any(h => h.Id == HeaderId.Sensitivity && string.Equals(h.Value.Trim(), name, StringComparison.OrdinalIgnoreCase))) return;
            stored.RemoveAll(h => h.Id == HeaderId.Sensitivity);
            if (name is not null) mime.Headers.Add(HeaderId.Sensitivity, name);
        }
    }

    // Plain ASCII text needs none of the fields that describe a body (RFC 2045 5.2). A mail that came without them stays without them.
    private static bool NeedsNoMimeFields(MimeMessage mime, PstMailMessage m, List<Header> stored)
    {
        if (m.IsDraft || !StoredBodyFields.IsDefault(mime.Body) ||
            (stored.Count > 0 ? stored.Any(h => h.Id == HeaderId.MimeVersion) : mime.Headers.Any(h => h.Id != HeaderId.MimeVersion) || ((TextPart)mime.Body).Text.Length > 0)) return false;
        mime.Headers.Remove(HeaderId.MimeVersion);
        if (StoredBodyFields.TypeOf(m.TransportHeaders) is null) mime.Body.Headers.Remove(HeaderId.ContentType);
        return true;
    }

    // Puts every stored header back in its place. Fields written from PST properties take the place of the
    // first stored one with the same name.
    private void MergeStoredHeaders(MimeMessage mime, PstMailMessage m, List<Header> stored)
    {
        // The library starts every message with these two. A mail without them stays without them.
        // The library sees nobody in a field with only names.
        if (mime.From.Count == 0 && AddressField.Mailboxes(mime, HeaderId.From).Count == 0) mime.Headers.Remove(HeaderId.From);
        if (mime.Headers.All(h => h.Id != HeaderId.Subject || h.RawValue.AsSpan().Trim(" \t\r\n"u8).IsEmpty) && stored.All(h => h.Id != HeaderId.Subject)) mime.Headers.Remove(HeaderId.Subject);
        if (stored.Count == 0) return;
        var written = mime.Headers.ToList();
        var merged = new List<Header>();
        foreach (Header header in stored)
        {
            // A program reads the first of these fields. The others stay as long as nobody changed that one.
            if (header.Id is HeaderId.Subject or HeaderId.Date or HeaderId.MessageId or HeaderId.InReplyTo or HeaderId.References && stored.Get(header.Id) is { } first && first != header)
            {
                if (IsCurrent(first)) merged.Add(header);
                else ReportUnverified(header.Field);
            }
            else if (SaysTheSame(header))
            {
                merged.Add(header);
                written.RemoveAll(h => h.Id == header.Id);
            }
            else if (StoredHeaders.IsFromProperties(header.Id))
            {
                // Exchange shows the person for whom a service sent the mail, and not the service. Its line stays readable, but no program takes it for the sender.
                if (header.Id == HeaderId.Sender && !(mime.Sender is { } sender && AddressField.Mailboxes([header], header.Id) is [var a] && string.Equals(a.Address, sender.Address, StringComparison.OrdinalIgnoreCase)))
                {
                    var aside = new Header(StoredHeaders.OtherSender, string.Empty);
                    aside.SetRawValue(header.RawValue);
                    merged.Add(aside);
                    _onWarning?.Report("sender-line-kept", "The internet headers name another sender than Outlook. The mail has the one of Outlook, and the old line under another name.", IssueOrigin.Notice);
                }
                foreach (Header current in written.Where(h => h.Id == header.Id))
                {
                    var spelled = new Header(header.Field, string.Empty);
                    spelled.SetRawValue(current.RawValue);
                    merged.Add(spelled);
                }
                written.RemoveAll(h => h.Id == header.Id);
            }
            // The body of a signed message brings its own Content headers.
            else if (!StoredHeaders.IsNeverRestored(header) && mime.Body?.Headers.Contains(header.Field) != true) merged.Add(header);
        }
        int end = written.FindIndex(h => h.Id == HeaderId.MimeVersion);
        merged.AddRange(end < 0 ? written : written.Where((_, i) => i != end).Append(written[end]));
        mime.Headers.Clear();
        foreach (Header header in merged) mime.Headers.Add(header);

        // The PST knows neither groups nor addresses without a name. When the people are the same, the original
        // field says more. Nobody in Bcc is ever taken from the stored headers.
        bool SaysTheSame(Header header)
        {
            // The mail stays as it came. These characters were repaired, see ExportSubject.
            if (header.Id == HeaderId.Subject) return IsCurrent(header) && (m.Subject ?? "").AsSpan().IndexOfAny('\u0092', '\u0096', '\u0097') < 0;
            InternetAddressList? current = header.Id switch
            {
                HeaderId.From => mime.From,
                HeaderId.Sender => mime.Sender is null ? new InternetAddressList() : new InternetAddressList { mime.Sender },
                HeaderId.ReplyTo => mime.ReplyTo,
                HeaderId.To => mime.To,
                HeaderId.Cc => mime.Cc,
                HeaderId.Bcc => mime.Bcc,
                _ => null,
            };
            if (current is { Count: 0 } && NamesNobody(header)) return true;
            if (current is null || stored.Count(h => h.Id == header.Id) != 1) return false;
            var now = current.Mailboxes.Select(a => (AddressField.OnWire(a.Address), NameOf(a))).ToList();
            // The library leaves out somebody without an address.
            if (now.Exists(a => a.Item1.Length == 0) && AddressField.Mailboxes([header], header.Id).Select(a => (AddressField.OnWire(a.Address), NameOf(a))).SequenceEqual(now)) return true;
            // A PST has the first of several senders. As long as that is the one of now, the field still says who the others are.
            if (header.Id == HeaderId.Sender && AddressField.Mailboxes([header], header.Id) is { Count: > 1 } senders) return senders.Take(1).Select(a => (AddressField.OnWire(a.Address), NameOf(a))).SequenceEqual(now);
            if (!AddressField.TryParse(header.RawValue, out var original) || original.Count == 0) return false;
            return original.Mailboxes.Select(a => (AddressField.OnWire(a.Address), NameOf(a))).SequenceEqual(now) || AddressField.WithoutGroups(original).Select(p => (AddressField.OnWire(p.Address), p.Name)).SequenceEqual(now);
        }

        bool IsCurrent(Header header)
        {
            if (header.Id == HeaderId.Subject) return StoredHeaders.IsSubject(MimeMessageMapper.ParseSubject(header) ?? "", m.Subject ?? "", m.Topic, m.TopicIsFresh);
            if (header.Id == HeaderId.Date) return m.Date is { } date ? MailDate.Says(header.Value, date) : MailDate.Read(header.Value) is null || m.IsDraft;
            return Ids(mime.Headers[header.Id]) == Ids(header.Value);
            static string Ids(string? value) => System.Text.RegularExpressions.Regex.Replace(value ?? "", @"[\s<>]+", " ").Trim();
        }
    }

    // The library collapses or trims white space when it folds a subject. Encoded words keep every character.
    private static void SetSubject(MimeMessage mime, string subject)
    {
        subject = subject.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');
        mime.Subject = subject;
        if (mime.Headers.FirstOrDefault(h => h.Id == HeaderId.Subject) is not { } header) return;
        var check = new Header(HeaderId.Subject, string.Empty);
        check.SetRawValue(header.RawValue);
        if (check.Value == subject) return;

        const int maxBytes = 45;   // an encoded word may have at most 75 characters
        var words = new List<string>();
        var word = new List<byte>();
        foreach (Rune rune in subject.EnumerateRunes())
        {
            byte[] bytes = Encoding.UTF8.GetBytes(rune.ToString());
            if (word.Count + bytes.Length > maxBytes) Close();
            word.AddRange(bytes);
        }
        Close();
        header.SetRawValue(Encoding.ASCII.GetBytes(" " + string.Join("\r\n ", words) + "\r\n"));

        void Close()
        {
            words.Add("=?utf-8?B?" + Convert.ToBase64String(word.ToArray()) + "?=");
            word.Clear();
        }
    }

    // Some Unicode PSTs contain Windows-1252 punctuation bytes widened into C1
    // controls. The HTML code page says nothing about the Unicode subject. Limit
    // recovery to word-internal apostrophes and dashes between words or spaces.
    private string ExportSubject(string subject)
    {
        char[]? repaired = null;
        for (int i = 1; i < subject.Length - 1; i++)
        {
            char c = subject[i];
            if (c is not ('\u0092' or '\u0096' or '\u0097')) continue;
            char left = subject[i - 1], right = subject[i + 1];
            if (c == '\u0092')
            {
                if (!char.IsLetter(left) || !char.IsLetter(right)) continue;
            }
            else if (!(left == ' ' && right == ' ') &&
                     !(char.IsLetterOrDigit(left) && char.IsLetterOrDigit(right)))
                continue;

            repaired ??= subject.ToCharArray();
            repaired[i] = c switch { '\u0092' => '’', '\u0096' => '–', _ => '—' };
        }

        if (repaired is null) return subject;
        _onWarning?.Report("subject-encoding-inferred", "Recovered probable Windows-1252 punctuation in an exported message subject.");
        return new string(repaired);
    }

    // Identity/display headers from discrete props. These are the authoritative values; the transport-header
    // pass only fills what these leave unset.
    private void ApplyIdentityHeaders(MimeMessage mime, PstMailMessage m)
    {
        SetSubject(mime, ExportSubject(m.Subject ?? string.Empty));

        // Sender display name (FromName) + address -> "John Doe <john@example.com>", or the bare address when
        // FromName is null. Routed through AddPerson so one malformed address can't abort the whole message.
        if (!string.IsNullOrWhiteSpace(m.FromAddress) || !string.IsNullOrWhiteSpace(m.FromName))
            AddPerson(mime.From, m.FromName, m.FromAddress, "from", m.FromGap);

        foreach (PstRecipient r in m.Recipients)
        {
            switch (r.Kind)
            {
                case PstRecipientKind.To: AddPerson(mime.To, r.DisplayName, r.Address, "to", r.Gap); break;
                case PstRecipientKind.Cc: AddPerson(mime.Cc, r.DisplayName, r.Address, "cc", r.Gap); break;
                case PstRecipientKind.Bcc: AddPerson(mime.Bcc, r.DisplayName, r.Address, "bcc", r.Gap); break;
            }
        }

        // MimeKit starts every message with the current time. A message without a date has no Date header.
        // The delivery time is no substitute: it goes in Delivery-Date.
        if (m.Date is { } date) mime.Date = date;
        else mime.Headers.Remove(HeaderId.Date);

        // MimeKit accepts one well-formed ID per In-Reply-To and rejects malformed
        // References entries. Keep such values verbatim so clients can still thread.
        // For a receipt this is the mail that asked for it, which has a place of its own there.
        if (!string.IsNullOrWhiteSpace(m.InReplyTo) && m.Report is not { IsReceipt: true, RepliesToo: false })
        {
            try { mime.InReplyTo = StripAngle(m.InReplyTo!); }
            catch (Exception ex) when (ex is ArgumentException or FormatException)
            {
                AddAsWritten(mime, HeaderId.InReplyTo, SingleLine(m.InReplyTo!));
            }
        }
        if (!string.IsNullOrWhiteSpace(m.References))
        {
            string[] ids = SingleLine(m.References!).Replace("><", "> <")
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            try
            {
                // Between IDs there may be commas or comments, which must not become IDs of their own.
                if (ids.Any(id => id[0] == '<') && !ids.All(id => id[0] == '<' && id[^1] == '>')) throw new FormatException();
                foreach (string id in ids) mime.References.Add(StripAngle(id));
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException)
            {
                mime.Headers.Remove(HeaderId.References);
                AddAsWritten(mime, HeaderId.References, string.Join(" ", ids));
            }
        }
    }

    // The library drops what it does not understand when it formats these fields. Long values are folded at spaces.
    private static void AddAsWritten(MimeMessage mime, HeaderId id, string value) => AddAsWritten(mime, id.ToHeaderName(), value);
    private static void AddAsWritten(MimeMessage mime, string field, string value)
    {
        var text = new StringBuilder();
        int line = field.Length + 2;
        foreach (string word in value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            bool fold = text.Length > 0 && line + 1 + word.Length > 78;
            text.Append(fold ? "\r\n " : " ").Append(word);
            line = (fold ? 0 : line) + 1 + word.Length;
        }
        var header = new Header(field, string.Empty);
        header.SetRawValue(Encoding.UTF8.GetBytes(text.Append("\r\n").ToString()));
        mime.Headers.Add(header);
    }

    // A header value from a PST property must never add header lines.
    private static string SingleLine(string value) =>
        string.Join(" ", value.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
}
