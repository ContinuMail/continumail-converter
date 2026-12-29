// SPDX-FileCopyrightText: 2026 Chris Thorp
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Models;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// Builds the two properties Outlook uses for a message's Reply-To addresses:
/// <c>PidTagReplyRecipientNames</c> (0x0050, a semicolon-separated display list) and
/// <c>PidTagReplyRecipientEntries</c> (0x004F, a FLATENTRYLIST of one-off EntryIDs). The two must
/// list the same recipients in the same order ([MS-OXOMSG] 2.2.1.43–44), so both are derived from
/// one address list here.
/// </summary>
public static class ReplyRecipientEntries
{
    // [MS-OXCDATA] 2.2.5.1: the ProviderUID that marks an EntryID as a one-off (ad-hoc) address.
    private static readonly byte[] OneOffProviderUid =
    {
        0x81, 0x2B, 0x1F, 0xA4, 0xBE, 0xA3, 0x10, 0x19, 0x9D, 0x6E, 0x00, 0xDD, 0x01, 0x0F, 0x54, 0x02,
    };

    /// <summary>The addresses that can be written: those with an email address or at least a name.</summary>
    public static List<MailAddress> Usable(IEnumerable<MailAddress> addresses) =>
        addresses.Where(a => !string.IsNullOrWhiteSpace(a.Email) || !string.IsNullOrWhiteSpace(a.Name)).ToList();

    /// <summary>Outlook cannot open a mail whose entries take 8,224 bytes, and loses a longer list of its own. With 8,120 it opens.</summary>
    internal const int MaxListBytes = 8120;

    /// <summary>Whom Outlook answers when that is not simply the author, whether these are the authors themselves, and whether the
    /// list has more people than Outlook can open. Then it is the first of them.</summary>
    internal static (List<MailAddress> People, bool Authors, bool Shortened) Of(MailMessage mail)
    {
        var (all, authors) = Everybody(mail);
        int bytes = 8, fit = 0;
        while (fit < all.Count && (bytes += EntrySize(all[fit])) <= MaxListBytes) fit++;
        return fit == all.Count ? (all, authors, false) : (all.GetRange(0, fit), authors, true);
    }

    /// <summary>Whether the internet headers that go into the PST name everybody whom the mail wants to be answered.</summary>
    internal static bool AreInHeaders(MailMessage mail)
    {
        var (all, authors) = Everybody(mail);
        var stored = Reverse.StoredHeaders.Parse(mail.TransportHeaders ?? "", out _);
        return Parsing.Mime.AddressField.Mailboxes(stored, authors ? MimeKit.HeaderId.From : MimeKit.HeaderId.ReplyTo).Select(a => Parsing.Mime.AddressField.OnWire(a.Address))
            .SequenceEqual(all.Select(a => Parsing.Mime.AddressField.OnWire(a.Email)));
    }

    // With its length in front, filled up to four bytes.
    private static int EntrySize(MailAddress address) => 4 + (BuildOneOffEntryId(DisplayName(address), address.Email).Length + 3) / 4 * 4;

    private static (List<MailAddress> People, bool Authors) Everybody(MailMessage mail)
    {
        List<MailAddress> asked = Usable(mail.ReplyTo);
        if (asked.Count > 0 || mail.From is null || mail.AdditionalFrom.Count == 0 || mail.IsDraft) return (asked, false);
        List<MailAddress> authors = [mail.From, .. mail.AdditionalFrom];
        return authors.TrueForAll(a => a.Email.Contains('@')) ? (authors, true) : (asked, false);
    }

    /// <summary>Display names joined with ';'. A ';' inside a name would split it, so it becomes ','.</summary>
    public static string BuildNames(IReadOnlyList<MailAddress> addresses) =>
        string.Join("; ", addresses.Select(a => DisplayName(a).Replace(';', ',')));

    /// <summary>
    /// FLATENTRYLIST ([MS-OXCDATA] 2.3.3): entry count, total byte size of the entries, then each
    /// entry as a 4-byte length followed by its EntryID, padded to a 4-byte boundary.
    /// </summary>
    public static byte[] BuildFlatEntryList(IReadOnlyList<MailAddress> addresses)
    {
        using var entries = new MemoryStream();
        using (var writer = new BinaryWriter(entries, Encoding.Unicode, leaveOpen: true))
        {
            foreach (MailAddress address in addresses)
            {
                byte[] entryId = BuildOneOffEntryId(DisplayName(address), address.Email);
                writer.Write((uint)entryId.Length);
                writer.Write(entryId);
                int padding = (4 - entryId.Length % 4) % 4;
                for (int i = 0; i < padding; i++) writer.Write((byte)0);
            }
        }

        using var list = new MemoryStream();
        using (var writer = new BinaryWriter(list, Encoding.Unicode, leaveOpen: true))
        {
            writer.Write((uint)addresses.Count);
            writer.Write((uint)entries.Length);
            writer.Write(entries.ToArray());
        }
        return list.ToArray();
    }

    /// <summary>
    /// One-off EntryID ([MS-OXCDATA] 2.2.5.1) for an SMTP address, with Unicode strings.
    /// </summary>
    public static byte[] BuildOneOffEntryId(string displayName, string email, string type = "SMTP")
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.Unicode, leaveOpen: true))
        {
            writer.Write(0u);                 // Flags
            writer.Write(OneOffProviderUid);
            writer.Write((ushort)0);          // Version
            // Flag bits: 0x0001 = send plain MIME rather than TNEF to this address, 0x8000 = the
            // three strings that follow are UTF-16.
            writer.Write((ushort)0x8001);
            WriteUnicodeZ(writer, displayName);
            WriteUnicodeZ(writer, type);
            WriteUnicodeZ(writer, email);
        }
        return stream.ToArray();
    }

    private static string DisplayName(MailAddress address) =>
        string.IsNullOrWhiteSpace(address.Name) ? address.Email : address.Name!;

    private static void WriteUnicodeZ(BinaryWriter writer, string value)
    {
        writer.Write(Encoding.Unicode.GetBytes(value.Replace("\0", string.Empty)));
        writer.Write((ushort)0);
    }
}
