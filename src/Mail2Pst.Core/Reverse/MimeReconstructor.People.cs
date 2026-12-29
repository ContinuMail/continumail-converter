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

public sealed partial class MimeReconstructor
{
    // FLATENTRYLIST of one-off SMTP EntryIDs. Parse the entire property before
    // changing the MIME message so a damaged entry cannot silently truncate the list.
    private bool TryApplyReplyEntries(MimeMessage mime, ReadOnlySpan<byte> data, PstMailMessage m)
    {
        if (data.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) != data.Length - 8)
            return false;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data);
        data = data[8..];
        if (count == 0 || count > data.Length / 28) return false;
        // A semicolon inside a name cannot be told from one between two names.
        string[] names = count == 1 ? [m.ReplyRecipientNames ?? ""] : (m.ReplyRecipientNames ?? "").Split(';');
        var targets = new List<MailboxAddress>();
        Encoding? legacy = null;
        bool omittedName = false;
        var gaps = new List<AddressGap>();
        for (uint i = 0; i < count; i++)
        {
            if (data.Length < 4) return false;
            int length = BinaryPrimitives.ReadInt32LittleEndian(data);
            data = data[4..];
            if (length < 24 || length > data.Length) return false;
            var entry = data[..length];
            data = data[length..];
            // Outlook can write nonzero alignment bytes. They are not part of the address.
            int padding = i == count - 1 && data.IsEmpty ? 0 : (4 - length % 4) % 4;   // Exchange does not fill up the last one
            if (padding > data.Length) return false;
            data = data[padding..];
            if (DirectoryAddresses.NameIn(entry) is { } directoryName)
            {
                string shown = names.Length == count ? names[i].Trim() : "";
                var (found, gap) = m.FindAddress?.Invoke(directoryName) ?? default;
                if (found is null && shown.Length == 0) return false;
                if (found is null) gaps.Add(gap);
                targets.Add(new MailboxAddress(shown, found ?? ""));
                continue;
            }
            if (!entry[4..20].SequenceEqual(OneOffUid) || BinaryPrimitives.ReadUInt16LittleEndian(entry[20..]) != 0)
                return false;
            bool unicode = (BinaryPrimitives.ReadUInt16LittleEndian(entry[22..]) & 0x8000) != 0;
            var fields = entry[24..];
            Encoding encoding = unicode ? StrictUnicode : (legacy ??= LegacyEncoding(m.MessageCodepage));
            if (!ReadField(ref fields, encoding, out var name) ||
                !ReadField(ref fields, encoding, out var type) ||
                !string.Equals(type, "SMTP", StringComparison.OrdinalIgnoreCase) ||
                !ReadField(ref fields, encoding, out var address) || address is null ||
                (!address.Contains('@') && !PstMailReader.IsLocalName(address) && !(address.Length == 0 && !string.IsNullOrWhiteSpace(name))) || !fields.IsEmpty)
                return false;
            if (m.Restore is { } restore) (name, address) = (name is null ? null : restore(Writing.NullCharacters.OfReceiver, name), restore(Writing.NullCharacters.OfReceiver, address));
            if (name is null) omittedName = true;
            try { targets.Add(new MailboxAddress(name ?? string.Empty, address)); }
            catch (Exception e) when (e is ParseException or ArgumentException) { return false; }
        }
        if (!data.IsEmpty) return false;
        if (omittedName)
            _onWarning?.Report("reply-name-undecodable", "Could not decode a legacy Reply-To display name. Kept the SMTP address.");
        if (gaps.Count > 0) foreach (AddressGap gap in gaps.Distinct()) ReportNoAddress("reply", gap);
        else if (targets.Any(t => t.Address.Length == 0)) ReportNoAddress("reply", default);
        mime.ReplyTo.AddRange(targets);
        return true;
    }

    private static readonly byte[] OneOffUid = Convert.FromHexString("812B1FA4BEA310199D6E00DD010F5402");
    private static readonly Encoding StrictUnicode = new UnicodeEncoding(false, false, true);

    private static Encoding LegacyEncoding(int? codepage)
    {
        // Without a usable code page only ASCII bytes can be recovered reliably.
        try
        {
            if (codepage is > 0 and not (1200 or 1201 or 12000 or 12001))
                return Mail2Pst.Core.Text.WebEncodings.OfWindows(codepage.Value, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { }
        return Encoding.GetEncoding(20127, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    private static bool ReadField(ref ReadOnlySpan<byte> data, Encoding encoding, out string? value)
    {
        value = null;
        bool unicode = encoding.CodePage == StrictUnicode.CodePage;
        int width = unicode ? 2 : 1;
        for (int end = 0; end <= data.Length - width; end += width)
        {
            if (data[end] != 0 || (unicode && data[end + 1] != 0)) continue;
            var bytes = data[..end];
            data = data[(end + width)..];
            try { value = encoding.GetString(bytes); }
            catch (DecoderFallbackException) { return !unicode; } // Only a legacy name may be absent.
            return !value.Contains('\r') && !value.Contains('\n');
        }
        return false;
    }

    // Some programs write such a field without anybody in it. Nobody is lost then.
    private static bool NamesNobody(Header header) =>
        header.Id is HeaderId.From or HeaderId.Sender or HeaderId.ReplyTo or HeaderId.To or HeaderId.Cc && header.RawValue.AsSpan().Trim(" \t\r\n"u8).IsEmpty;

    // Fills what the PST properties left unset. A property that is present wins, with one exception: a stored
    // Date that means the same moment also tells the sender's time zone.
    private void FillFromStoredHeaders(MimeMessage mime, PstMailMessage m, List<Header> headers)
    {
        headers = headers.Where(h => !NamesNobody(h)).ToList();
        // MimeKit supplies a generated ID even when it rejects the PST value.
        // Only a successfully assigned discrete ID takes priority over transport.
        bool hasMessageId = !string.IsNullOrWhiteSpace(m.MessageId) &&
            TrySetHeader(() => mime.MessageId = StripAngle(m.MessageId!), "Message-Id");

        if (!hasMessageId && headers.Get(HeaderId.MessageId)?.Value is { } mid)
        {
            mime.Headers.Remove(HeaderId.MessageId);   // drop the auto-generated id before carrying the transport one
            mime.Headers.Add(HeaderId.MessageId, mid);
        }
        if (!mime.Headers.Contains(HeaderId.InReplyTo) && headers.Get(HeaderId.InReplyTo)?.Value is { } irt)
            AddAsWritten(mime, HeaderId.InReplyTo, irt);
        if (!mime.Headers.Contains(HeaderId.References) && headers.Get(HeaderId.References)?.Value is { } refs)
            AddAsWritten(mime, HeaderId.References, refs);

        // Never resolve a directory address by guessing from the display name.
        // Fill only empty roles. A transport Bcc list may be stale or redacted.
        var blind = mime.Bcc.Mailboxes.Select(b => b.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Outlook has room for one author. A stored field that names this one too is no proof of the others, but our own mark is.
        if (m.AuthorsProven)
        {
            if (AddressField.Mailboxes(headers, HeaderId.From).Count > 1) AsStored(HeaderId.From);
            else ReportUnverified("From");
        }
        else if (mime.From.Count == 0) RestoreMailboxes(HeaderId.From, mime.From);
        else if (headers.Get(HeaderId.From) is { } storedFrom && AddressField.TryParse(storedFrom.RawValue, out var authors))
        {
            // Even a matching first address does not prove that Outlook left the sender alone.
            var current = mime.From.Mailboxes.First();
            // The library takes a name that stands alone for an address. The import does not, so the name is compared with the name.
            var old = PstMailReader.IsAddress(current.Address) ? authors.Mailboxes.ToList() : AddressField.Mailboxes(headers, HeaderId.From);
            if (old.Count != 1 || !string.Equals(AddressField.OnWire(old[0].Address), AddressField.OnWire(current.Address), StringComparison.OrdinalIgnoreCase)) ReportUnverified("From");
            else if (NameOf(old[0]) != NameOf(current)) ReportUnverified("From", IssueOrigin.Notice);
        }
        RestoreMailboxes(HeaderId.To, mime.To);
        RestoreMailboxes(HeaderId.Cc, mime.Cc);
        if (headers.Get(HeaderId.Date) is { } date)
        {
            if (m.Date is not { } submitted || MailDate.Says(date.Value, submitted))
            {
                mime.Headers.RemoveAll(HeaderId.Date);
                mime.Headers.Add(date);
            }
        }

        // Every field of this kind, as it is written.
        void AsStored(HeaderId role)
        {
            mime.Headers.RemoveAll(role);
            foreach (Header field in headers.Where(h => h.Id == role)) mime.Headers.Add(field.Clone());
        }

        void RestoreMailboxes(HeaderId role, InternetAddressList target)
        {
            if (target.Count != 0) return;
            // The rows of a report are the people it is about, so only the header fields know who got it.
            if (role != HeaderId.From && m.Report is { IsReceipt: false }) { AsStored(role); return; }
            var field = headers.FirstOrDefault(h => h.Id == role);
            if (field is null) return;
            // Recipients in the PST are current. A role that none of them has was emptied, or never existed.
            var kind = role == HeaderId.Cc ? PstRecipientKind.Cc : PstRecipientKind.To;
            // Somebody without a name and an address was reported.
            if (role != HeaderId.From && m.Recipients.Count > 0)
            {
                if (m.Recipients.Any(r => r.Kind == kind)) return;
                if (!AddressField.TryParse(field.RawValue, out var dropped) || dropped.Mailboxes.Any()) ReportUnverified(role.ToString());
                return;
            }
            if (!AddressField.TryParse(field.RawValue, out var list))
            {
                _onWarning?.Report("transport-address-invalid", $"Could not parse {role} in the transport headers.");
                return;
            }
            foreach (var mailbox in list.Mailboxes)
            {
                if (!PstMailReader.IsAddress(mailbox.Address)) continue;
                if (role != HeaderId.From && blind.Contains(mailbox.Address)) continue;
                target.Add(mailbox);
            }
            if (target.Count == 0) return;
            // Nothing proves that old people are still right when the PST names someone else, or nobody at all.
            string? author = m.FromName ?? m.FallbackSenderName;
            if (role == HeaderId.From
                ? !string.IsNullOrWhiteSpace(author) && !target.Mailboxes.Any(a => author.Equals(a.Name, StringComparison.OrdinalIgnoreCase) || author.Equals(a.Address, StringComparison.OrdinalIgnoreCase))
                : m.Recipients.Count == 0) ReportUnconfirmed(role.ToString());
        }

        // ContinuMail 0.3.4 preserves the original Reply-To in the transport block.
        // Parse the raw field to preserve encoded display names and folded address lists.
        var reply = headers.FirstOrDefault(h => h.Id == HeaderId.ReplyTo);
        if (mime.ReplyTo.Count == 0 && reply is not null)
        {
            if (m.ReplyRecipientEntries is { Length: 0 })
            {
                ReportUnverified("Reply-To", IssueOrigin.Notice);   // our own mark proves that they were removed
                return;
            }
            if (AddressField.TryParse(reply.RawValue, out var addresses) && addresses.Count > 0)
            {
                // A directory path holds commas, so its pieces look like names without a domain.
                bool directory = addresses.Mailboxes.Any(a => a.Address.StartsWith('/'));
                foreach (var target in addresses.Mailboxes)
                {
                    if (directory ? PstMailReader.IsMailbox(target.Address) : PstMailReader.IsAddress(target.Address)) mime.ReplyTo.Add(target);
                    else _onWarning?.Report("reply-address-omitted", "Omitted invalid Reply-To mailbox from transport headers.");
                }
                if (mime.ReplyTo.Count > 0 && !m.ReplyIsShortened) ReportUnconfirmed("Reply-To");
            }
            else
                _onWarning?.Report("reply-header-invalid", "Could not parse Reply-To in the transport headers.");
        }
    }

    // Narrow catch: MimeKit's Message-Id/In-Reply-To/References setters reject a malformed value with
    // ArgumentException/FormatException — those are recoverable (warn + skip that one header). Anything else is a
    // real bug and must surface (repo fail-loud policy).
    private bool TrySetHeader(Action set, string what)
    {
        try { set(); return true; }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            _onWarning?.Report("header-write-failed", $"could not set {what} header: {ex.GetType().Name}");
            return false;
        }
    }

    // A malformed/legacy non-SMTP Outlook address makes new MailboxAddress throw ArgumentException; one bad
    // address must not abort the whole message, so warn + skip it (valid addresses still land).
    private void AddPerson(InternetAddressList target, string? displayName, string? address, string role, AddressGap gap)
    {
        if (!PstMailReader.IsAddress(address))
        {
            if (string.IsNullOrWhiteSpace(address) && AddressField.IsEmptyGroup(displayName))
            {
                target.Add(new GroupAddress(displayName!.TrimEnd().TrimEnd(':')));
                return;
            }
            // Thunderbird shows "Name <>", and leaves that person out of a reply to all.
            if (!string.IsNullOrWhiteSpace(displayName))
            {
                target.Add(new MailboxAddress(displayName, string.Empty));
                ReportNoAddress(role, gap);
                return;
            }
            _onWarning?.Report("address-reconstruction-failed", $"could not reconstruct {role} address from PST properties.");
            return;
        }
        try { target.Add(new MailboxAddress(displayName ?? string.Empty, address)); }
        catch (Exception ex) when (ex is ParseException or ArgumentException)
        {
            _onWarning?.Report("address-reconstruction-failed", $"could not reconstruct {role} address ({ex.GetType().Name}).");
        }
    }

    private void ReportNoAddress(string role, AddressGap gap)
    {
        if (gap == AddressGap.Conflict)
            _onWarning?.Report("address-conflict", $"The PST has two internet addresses for the same person ({role}). Exported the name without an address.");
        else if (gap == AddressGap.Damaged)
            _onWarning?.Report("address-reconstruction-failed", $"The PST has only the name of a person ({role}), and a damaged item may have the address. Exported the name without an address.");
        else
            _onWarning?.Report("address-not-in-source", $"The PST has only the name of a person ({role}). Their entry and search key, the other mail, the contacts and the attached mail have no internet address for them. Exported the name without an address.", IssueOrigin.Source);
    }

    // IDs may arrive bracketed (ContinuMail-written; NormalizeForJoin adds <>) or unbracketed (arbitrary source
    // PSTs) — strip any surrounding <> so MimeKit (which adds its own) never double-wraps.
    private static string StripAngle(string id)
    {
        id = id.Trim();
        if (id.Length >= 2 && id.StartsWith("<", StringComparison.Ordinal) && id.EndsWith(">", StringComparison.Ordinal))
            id = id.Substring(1, id.Length - 2);
        return id;
    }
}
