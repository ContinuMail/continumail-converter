// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reverse.Items;
using Mail2Pst.Core.Storage;
using Mail2Pst.Core.Writing;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Mail2Pst.Core.Contacts;

public partial class SqliteAddressBookReader : IAddressBookReader
{
    private readonly ContactPropertyMapper _eav = new();
    private readonly VCardContactMapper _vcard = new();

    public IEnumerable<ContactReadResult> Read(AddressBook book)
    {
        // Materialize fully inside the snapshot's lifetime, then return.
        var results = new List<ContactReadResult>();
        using (SqliteSnapshot snap = SqliteSnapshot.Open(book.Path))
        {
            var cards = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            var order = new List<string>();
            var large = new Dictionary<string, long>(StringComparer.Ordinal);        // cards with files, which are read one by one
            using (var cmd = snap.Connection.CreateCommand())
            {
                cmd.CommandText = $"SELECT card, name, CASE WHEN name = '_vCard' AND length(value) > {Large} THEN rowid ELSE value END, name = '_vCard' AND length(value) > {Large} FROM properties";
                using SqliteDataReader r = cmd.ExecuteReader();
                while (Next(r))
                {
                    // Damage can leave a row without its contact. It costs that row, and it is said.
                    if (r.IsDBNull(0) || r.IsDBNull(1)) { results.Add(Lost(book, "a value does not say what it is or which contact it belongs to")); continue; }
                    string card = r.GetString(0);
                    if (!cards.TryGetValue(card, out var dict))
                    {
                        dict = new Dictionary<string, string>(StringComparer.Ordinal);
                        cards[card] = dict; order.Add(card);
                    }
                    if (r.GetString(1) == "_vCard") large.Remove(card);
                    if (!r.IsDBNull(3) && r.GetInt64(3) != 0) large[card] = r.GetInt64(2);
                    dict[r.GetString(1)] = r.IsDBNull(2) ? string.Empty : r.GetString(2);
                }
            }

            // A damaged page ends the reading. What came before it is right, so it is kept.
            bool Next(SqliteDataReader r)
            {
                try { return r.Read(); }
                catch (SqliteException) when (order.Count > 0) { results.Add(Lost(book, "the rest of the address book could not be read")); return false; }
            }

            string? mark = Table(snap.Connection, KeptValues.BookTable, "mark", r => r.GetString(0)).FirstOrDefault();
            var ofLists = new Dictionary<string, ContactReadResult>(StringComparer.Ordinal);       // cards that only a list needs
            string? folder = Path.GetDirectoryName(Path.GetFullPath(book.Path));
            var contacts = new Dictionary<string, ContactRecord>(StringComparer.Ordinal);
            foreach (string card in order)
            {
                try
                {
                    Dictionary<string, string> dict = cards[card];
                    var warnings = new ForwardWarnings();
                    NoteLines.Taken? taken = null;
                    string owner = KeptValues.OwnerOf(mark, card);
                    ContactRecord? rec = null;
                    bool fromCard = true, blank = false;       // the card says nothing at all
                    var kept = new List<string>();
                    (string Name, string Address) says = (dict.GetValueOrDefault("DisplayName") ?? "", dict.GetValueOrDefault("PrimaryEmail") ?? "");
                    if (large.TryGetValue(card, out long row)) dict = new(dict, StringComparer.Ordinal) { ["_vCard"] = Whole(snap.Connection, row) };
                    if (dict.TryGetValue("_vCard", out string? raw) && !string.IsNullOrWhiteSpace(raw))
                    {
                        if (VCardText.Parse(raw) is { } lines)
                        {
                            kept = lines.Where(l => l.Name.StartsWith(KeptValues.Prefix, StringComparison.Ordinal)).Select(KeptValues.LineOf).ToList();
                            lines.RemoveAll(l => l.Name.StartsWith(KeptValues.Prefix, StringComparison.Ordinal));
                            bool undone = KeptValues.UndoForm(lines, kept);
                            List<VCardLine> before = [.. lines];
                            // In a copy of the card nothing else has these values, so there the lines stay.
                            if (NoteLines.Take(lines, kept) is { } found && KeptValues.Fits(owner, kept, ItemReadback.Expected(_vcard.Map(lines, card, new ForwardWarnings(), dict, folder)))) taken = found;
                            else lines = before;
                            if (undone || taken is not null) raw = $"BEGIN:VCARD\n{string.Join('\n', lines.Select(l => l.Raw))}\nEND:VCARD";
                            else if (row != 0) dict["_vCard"] = raw = KeptValues.WithoutFiles(raw);      // they have their own check
                            says = (lines.Find(l => l.Name == "FN")?.Text ?? "", lines.Where(l => l.Name == "EMAIL").MinBy(l => l.Preference)?.Text ?? "");
                            rec = _vcard.Map(lines, card, warnings, dict, folder);
                        }
                        else warnings.Warn("vcard-parse-fallback", $"[{book.DisplayName}#{card}] the vCard cannot be read, so the index of the address book is used");
                    }
                    if (rec is null || IsEmpty(rec) && kept.Count == 0)
                    {
                        blank = IsBlank(raw);
                        if (rec is not null) warnings.Warn("vcard-identity-fallback", $"[{book.DisplayName}#{card}] the vCard is empty, so the index of the address book is used", blank ? Reporting.IssueOrigin.Destination : null);
                        rec = _eav.Map(dict, card, warnings, folder);
                        fromCard = false;
                    }
                    else if (raw is not null && rec.DisplayName is null && rec.GivenName is null && rec.Surname is null && rec.Emails.Count == 0
                        && _eav.Map(dict, card, new ForwardWarnings(), folder) is { } index && (index.DisplayName is not null || index.GivenName is not null || index.Surname is not null || index.Emails.Count > 0))
                    {
                        warnings.Warn("vcard-identity-fallback", $"[{book.DisplayName}#{card}] the vCard has no name and no address, so those of the index are used", IsWhole(raw) ? Reporting.IssueOrigin.Destination : null);
                        (rec.DisplayName, rec.GivenName, rec.Surname) = (index.DisplayName, index.GivenName, index.Surname);
                        rec.Emails.AddRange(index.Emails);
                    }
                    rec.NoteLines = taken is null ? [] : taken.Whole ? taken.Lines : null;
                    List<string> expected = kept.Count > 0 ? ItemReadback.Expected(rec) : [];
                    KeptValues.Found own = KeptValues.Take(owner, kept, expected, replaced: taken?.Gone);
                    if (IsEmpty(rec) && own.Values.Count == 0 && own.Files.Count == 0)
                    {
                        results.Add(blank && ItemInventory.Missing(null, dict, rec).Count == 0 ? ContactReadResult.Blank($"{book.DisplayName}#{card}", "the card is empty") : ContactReadResult.Failed($"{book.DisplayName}#{card}", "the card is empty"));
                        continue;
                    }
                    if (ItemInventory.Missing(fromCard ? raw : null, dict, rec) is { Count: > 0 } missing) warnings.Warn(ItemInventory.Code, ItemInventory.Message(missing));
                    rec.Uid = card;
                    int fields = rec.UserFields.Count;
                    if (KeptValues.Put(own, rec, expected) == 0 && fields > 0) warnings.Drop("values-in-user-fields");
                    if (own.Values.Count > 0 && !rec.UserFields.Exists(f => f.Name is "Birthday" or "Anniversary")) warnings.Drop("contact-birthday-without-year");      // Outlook had 1604 itself
                    KeptValues.Report(own, warnings, "a contact");
                    rec.AsMember = (OneEnd(says.Name), OneEnd(says.Address));
                    rec.WasLink = kept.Exists(l => l.StartsWith(KeptValues.Link, StringComparison.Ordinal));
                    rec.IsLink = mark is not null && kept.Contains(KeptValues.LinkOf(owner, expected));
                    rec.IsBareLink = rec.WasLink && KeptValues.LinkOf(owner, expected) == KeptValues.LinkOf(owner, ItemReadback.Expected(new ContactRecord { DisplayName = rec.DisplayName, Emails = [.. rec.Emails.Take(1)] }));
                    var result = ContactReadResult.Ok(rec, warnings);
                    if (mark is not null && kept.Contains(KeptValues.MemberOf(owner, expected))) ofLists[card] = result;
                    results.Add(result);
                    contacts[card] = rec;
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException or SqliteException))     // one card costs only itself
                {
                    results.Add(ContactReadResult.Failed($"{book.DisplayName}#{card}", ex.Message));
                }
            }
            try { ReadLists(book, snap.Connection, contacts, cards.ContainsKey, results, mark); }
            catch (SqliteException) { results.Add(Lost(book, "the mailing lists could not be read in full")); }
            // Outlook has such a member only in its group. Without a group it would be lost.
            var members = results.Where(r => r.Group is not null).SelectMany(r => r.Group!.Members).ToHashSet<ContactRecord>(ReferenceEqualityComparer.Instance);
            results.RemoveAll(r => r.Contact is { } c && members.Contains(c) && ofLists.ContainsValue(r));
        }
        return results;
    }

    private static string OneEnd(string text) => text.Replace("\r\n", "\n");
    private const int Large = 1 << 20;

    private static string Whole(SqliteConnection connection, long row)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT value FROM properties WHERE rowid = $0";
        cmd.Parameters.AddWithValue("$0", row);
        try
        {
            using SqliteDataReader r = cmd.ExecuteReader();
            return r.Read() ? r.GetString(0) : "";
        }
        catch (SqliteException ex) { throw new FormatException("the card could not be read", ex); }      // it costs only itself
    }

    /// <summary>The rows of a table that the export made. Other books do not have it.</summary>
    private static List<T> Table<T>(SqliteConnection connection, string table, string columns, Func<SqliteDataReader, T> read)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '{table}'";
        var rows = new List<T>();
        if (cmd.ExecuteScalar() is not 1L) return rows;
        cmd.CommandText = $"SELECT {columns} FROM {table} ORDER BY rowid";
        using SqliteDataReader r = cmd.ExecuteReader();
        while (r.Read()) if (!Enumerable.Range(0, r.FieldCount).Any(r.IsDBNull)) rows.Add(read(r));
        return rows;
    }

    private static ContactReadResult Lost(AddressBook book, string what) => ContactReadResult.Failed(book.DisplayName, what);

    /// <summary>The mailing lists. Thunderbird makes both tables with every book that has a version. When one is gone the book is damaged, and reading it fails.</summary>
    private static void ReadLists(AddressBook book, SqliteConnection connection, Dictionary<string, ContactRecord> contacts, Func<string, bool> exists, List<ContactReadResult> results, string? mark)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT (SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('lists', 'list_cards')) + (SELECT user_version FROM pragma_user_version)";
        if (cmd.ExecuteScalar() is 0L) return;
        var groups = new Dictionary<string, (ContactGroup Group, ForwardWarnings Warnings)>(StringComparer.Ordinal);
        cmd.CommandText = "SELECT uid, name, nickName, description FROM lists";
        using (SqliteDataReader r = cmd.ExecuteReader())
            while (r.Read())
            {
                if (r.IsDBNull(0)) { results.Add(Lost(book, "a mailing list has no ID")); continue; }
                string? Text(int i) => r.IsDBNull(i) || string.IsNullOrWhiteSpace(r.GetString(i)) ? null : r.GetString(i);
                var group = new ContactGroup { SourceId = r.GetString(0), Uid = r.GetString(0), Name = Text(1) ?? "", Nickname = Text(2), Description = Text(3) };
                (string name, string about) = (r.IsDBNull(1) ? "" : OneEnd(r.GetString(1)), r.IsDBNull(3) ? "" : OneEnd(r.GetString(3)));
                group.AsList = (name, about.Length > 0 ? about : name);
                var warnings = new ForwardWarnings();
                groups[group.SourceId] = (group, warnings);
                results.Add(ContactReadResult.Ok(group, warnings));
            }
        cmd.CommandText = "SELECT list, card FROM list_cards ORDER BY rowid";
        using (SqliteDataReader r = cmd.ExecuteReader())
            while (r.Read())
            {
                if (r.IsDBNull(0)) { results.Add(Lost(book, "a place in a mailing list does not name the list")); continue; }
                if (!groups.TryGetValue(r.GetString(0), out var list)) continue;
                if (r.IsDBNull(1)) { list.Warnings.Warn("group-member-missing", "a member of a mailing list could not be read"); continue; }
                if (contacts.TryGetValue(r.GetString(1), out ContactRecord? member)) list.Group.Members.Add(member);
                else if (exists(r.GetString(1))) list.Warnings.Warn("group-member-missing", "a member of a mailing list could not be read");   // Thunderbird does not show a deleted card either
            }
        foreach (var rows in Table(connection, AddressBookWriter.GroupValues, "list, value", r => (List: r.GetString(0), Value: r.GetString(1))).GroupBy(r => r.List))
        {
            if (!groups.TryGetValue(rows.Key, out var list)) continue;      // it was deleted in Thunderbird
            ILookup<bool, string> kept = rows.Select(r => r.Value).ToLookup(v => v.StartsWith(KeptValues.Prefix, StringComparison.Ordinal));
            foreach (string field in kept[false]) if (field.IndexOf(": ", StringComparison.Ordinal) is > 0 and var at) list.Group.UserFields.Add(new(field[..at], field[(at + 2)..]));
            List<string> expected = ItemReadback.Expected(list.Group);
            KeptValues.Found own = KeptValues.Take(KeptValues.OwnerOf(mark, rows.Key), kept[true].ToList(), expected, group: true);
            KeptValues.Put(own, list.Group, expected);
            KeptValues.Report(own, list.Warnings, "a mailing list");
            // Its card looks like a contact that nobody needs. Without it a mail to this list goes to fewer people.
            foreach (string link in kept[true].Where(l => l.StartsWith(KeptValues.Link, StringComparison.Ordinal)))
                if (!list.Group.Members.Exists(m => m.Uid == link[KeptValues.Link.Length..])) list.Warnings.Warn("group-link-removed", "the card that stood for a mailing list in another one was deleted in Thunderbird or taken out of the outer list, so the group no longer has the inner one in it", Reporting.IssueOrigin.Notice);
        }
    }

    // A card that is damaged is cut off, or has a line that is no field, or a character that no text has.
    private static bool IsWhole(string card)
    {
        string[] lines = card.Trim().Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        return lines[0].Trim().Equals("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase) && lines[^1].Trim().Equals("END:VCARD", StringComparison.OrdinalIgnoreCase)
            && lines.All(l => !l.Any(c => char.IsControl(c) && c != '\t') && (l.Length == 0 || l[0] is ' ' or '\t' || Field().IsMatch(l)));
    }
    [GeneratedRegex("^[A-Za-z0-9._-]+(?:;[^:]*)?:", RegexOptions.CultureInvariant)]
    private static partial Regex Field();

    // Nobody wrote anything in the card: it has only what every card has, and fields without a value.
    private static bool IsBlank(string? card) => string.IsNullOrWhiteSpace(card) || IsWhole(card) &&
        card.Split('\n').All(line => line.Trim().Length == 0 || BlankLine().IsMatch(line.TrimEnd('\r')));
    [GeneratedRegex(@"^(?:(?:BEGIN|END|VERSION|UID|PRODID|REV)[;:].*|(?!X-CONTINUMAIL)[A-Za-z0-9.-]+(?:;(?:TYPE=(?:HOME|WORK|CELL|FAX|PAGER|VOICE|INTERNET|PREF)|PREF=\d+|VALUE=[A-Z-]+))*:[;,\s]*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BlankLine();

    private static bool IsEmpty(ContactRecord c) =>
        new[] { c.DisplayName, c.NamePrefix, c.GivenName, c.MiddleName, c.Surname, c.NameSuffix, c.Nickname, c.CompanyName, c.JobTitle, c.Department, c.Profession, c.BusinessPhone, c.HomePhone,
            c.MobilePhone, c.OtherPhone, c.PagerNumber, c.BusinessFax, c.HomeFax, c.OtherFax, c.Webpage, c.PersonalHomePage, c.InstantMessaging, c.Language, c.Notes }.Concat(c.Custom).All(string.IsNullOrEmpty)
        && c.Emails.Count == 0 && c.HomeAddress is null && c.BusinessAddress is null && c.OtherAddress is null && c.Gender is null && c.Birthday is null && c.Anniversary is null
        && c.Photo is null && c.Categories.Count == 0 && c.Places.Count == 0 && c.Children.Count == 0 && c.UserFields.Count == 0;
}
