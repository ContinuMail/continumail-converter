// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Storage;

namespace Mail2Pst.Core.Contacts;

/// <summary>Best-effort, non-throwing contact count for a discovered address book.
/// null = unknown (count failed, or a format we don't cheaply count, e.g. .mab).</summary>
public static class AddressBookContactCounter
{
    public static int? TryCount(DiscoveredAddressBook book)
    {
        try
        {
            return book.Format switch
            {
                "thunderbird-sqlite" => CountSqlite(book.Path),
                _ => null, // .mab is not counted — shown as unknown, still convertible
            };
        }
        catch
        {
            return null; // never fail discovery over a contact count
        }
    }

    private static int? CountSqlite(string path)
    {
        using SqliteSnapshot snap = SqliteSnapshot.Open(path);
        using var cmd = snap.Connection.CreateCommand();
        // A mailing list becomes a contact group, which is an item too.
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'lists'";
        bool lists = cmd.ExecuteScalar() is 1L;
        // A card that our export made because a list needed it, or to link a list in a list, does not become a contact.
        cmd.CommandText = "SELECT (SELECT COUNT(DISTINCT card) FROM properties WHERE card NOT IN (SELECT card FROM properties WHERE name = '_vCard' AND value LIKE '%' || char(10) || 'X-CONTINUMAIL-MEMBER:%'" + (lists ? " OR name = '_vCard' AND value LIKE '%' || char(10) || 'X-CONTINUMAIL-GROUP:%' AND EXISTS (SELECT 1 FROM lists)" : "") + "))" + (lists ? " + (SELECT COUNT(*) FROM lists)" : "");
        object? result = cmd.ExecuteScalar();
        return result is long l ? (int)l : null;
    }
}
