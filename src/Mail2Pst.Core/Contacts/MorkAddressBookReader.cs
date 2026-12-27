// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Mork;
using Mail2Pst.Core.Writing;

namespace Mail2Pst.Core.Contacts;

/// <summary>Reads legacy Thunderbird .mab (Mork) address books. Dedicated address-book table
/// reader — NOT the .msf message reader (different table semantics, same property key names).</summary>
public class MorkAddressBookReader : IAddressBookReader
{
    private const string ListRow = ":ns:addrbk:db:row:scope:list:";
    private readonly ContactPropertyMapper _mapper = new();

    public IEnumerable<ContactReadResult> Read(AddressBook book)
    {
        var results = new List<ContactReadResult>();
        // MorkReader.Parse(string) -> MorkDocument (verified API). ParseSharedReadWrite also exists
        // for files another process may have open; prefer it if .mab files are locked in practice.
        MorkDocument doc;
        try
        {
            doc = MorkReader.Parse(book.Path);
        }
        catch (MorkFormatException ex)
        {
            // A corrupt/truncated .mab is a whole-book format failure. The reader owns this
            // boundary: degrade the entire book to one skipped result (ConversionRunner routes
            // it to RecordSourceSkipped) rather than letting the format error abort the run.
            // Only MorkFormatException is caught — any other exception is a real bug and propagates.
            results.Add(ContactReadResult.FailedBook(book.DisplayName, ex.Message));
            return results;
        }

        string? folder = Path.GetDirectoryName(Path.GetFullPath(book.Path));
        var contacts = new Dictionary<long, ContactRecord>();
        var lists = new List<(ContactGroup Group, IReadOnlyDictionary<string, string> Cells)>();
        foreach (MorkRow row in EnumerateContactRows(doc))
        {
            if (row.Id.Contains(ListRow, StringComparison.Ordinal))
            {
                string? Text(string key) => row.Cells.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v) ? v : null;
                lists.Add((new ContactGroup { SourceId = row.Id, Name = Text("ListName") ?? "", Nickname = Text("ListNickName"), Description = Text("ListDescription") }, row.Cells));
                continue;
            }
            string cardId = string.IsNullOrEmpty(row.Id) ? Guid.NewGuid().ToString("N") : row.Id;
            try
            {
                var warnings = new ForwardWarnings();
                var cells = new Dictionary<string, string>(row.Cells, StringComparer.Ordinal);
                if (Number(cells.GetValueOrDefault("LastModifiedDate")) is { } changed) cells["LastModifiedDate"] = changed.ToString(CultureInfo.InvariantCulture);
                ContactRecord contact = _mapper.Map(cells, cardId, warnings, folder);
                if (ItemInventory.Missing(null, cells, contact) is { Count: > 0 } missing) warnings.Warn(ItemInventory.Code, ItemInventory.Message(missing));
                contact.Uid = cells.GetValueOrDefault("UID");
                results.Add(ContactReadResult.Ok(contact, warnings));
                if (Number(cardId.Split(':')[0]) is { } id) contacts[id] = contact;
            }
            catch (Exception ex) when (ex is FormatException or InvalidOperationException)
            {
                results.Add(ContactReadResult.Failed($"{book.DisplayName}#{cardId}", ex.Message));
            }
        }
        foreach (var (group, cells) in lists)
        {
            // Address1, Address2 and so on have the number of a card.
            var warnings = new ForwardWarnings();
            foreach (var (_, card) in cells.Where(c => c.Key.StartsWith("Address", StringComparison.Ordinal) && int.TryParse(c.Key.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out _)).OrderBy(c => int.Parse(c.Key.AsSpan(7), CultureInfo.InvariantCulture)))
                if (Number(card) is { } id && contacts.TryGetValue(id, out ContactRecord? member)) group.Members.Add(member);
                else if (Number(card) != 0) warnings.Warn("group-member-missing", "a member of a mailing list is not in the address book");
            results.Add(ContactReadResult.Ok(group, warnings));
        }
        return results;
    }

    // Mork writes every number in hexadecimal digits: capitals for a row, small letters in a cell.
    private static long? Number(string? text) => long.TryParse(text?.Trim(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long n) ? n : null;

    private static IEnumerable<MorkRow> EnumerateContactRows(MorkDocument doc)
    {
        // Rows of the table's own kind are the cards. Thunderbird keeps deleted cards in a table of their own,
        // and a count for itself beside the cards.
        foreach (MorkTable table in doc.Tables)
            if (table.Kind != "ns:addrbk:db:table:kind:deleted")
                foreach (MorkRow row in table.Rows.Values)
                    if (!row.Id.Contains(":ns:addrbk:db:row:scope:data:", StringComparison.Ordinal))
                        yield return row;
    }
}
