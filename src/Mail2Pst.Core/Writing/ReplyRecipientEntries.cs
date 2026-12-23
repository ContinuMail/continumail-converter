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

    /// <summary>The addresses that can be written: those with a non-blank email address.</summary>
    public static List<MailAddress> Usable(IEnumerable<MailAddress> addresses) =>
        addresses.Where(a => !string.IsNullOrWhiteSpace(a.Email)).ToList();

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
    public static byte[] BuildOneOffEntryId(string displayName, string email)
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
            WriteUnicodeZ(writer, "SMTP");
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
