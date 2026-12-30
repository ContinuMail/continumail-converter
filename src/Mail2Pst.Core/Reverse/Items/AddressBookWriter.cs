// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Mail2Pst.Core.Contacts;
using Mail2Pst.Core.Models;
using Microsoft.Data.Sqlite;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>Writes an address book as Thunderbird 153 and 162 do (SQLiteDirectory.sys.mjs, version 4).</summary>
public static class AddressBookWriter
{
    private const int Version = 4;
    /// <summary>What Outlook has about a group and Thunderbird has no column for. Thunderbird looks only at its own tables.</summary>
    internal const string GroupValues = "continumail_group_values";

    /// <summary>For tests: a command to SQLite before anything is written.</summary>
    internal static AsyncLocal<string?> AtStart { get; } = new();

    /// <param name="sqlitePath">A new file. Thunderbird takes a name of letters, digits, points, _ and -, with an ending.</param>
    public static void Write(string sqlitePath, IReadOnlyList<ExportedContact> items)
    {
        try { WriteAll(sqlitePath, items); }
        catch (SqliteException ex) when (AddressBookException.IsOfTheDisk(ex)) { throw new AddressBookException(ex); }
    }

    private static void WriteAll(string sqlitePath, IReadOnlyList<ExportedContact> items)
    {
        if (File.Exists(sqlitePath)) throw new IOException("The address book exists already.");
        var uids = new Dictionary<ContactRecord, string>(ReferenceEqualityComparer.Instance);
        foreach (ExportedContact item in items) if (item.Contact is { } contact) uids.Add(contact, item.Uid);

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sqlitePath, Pooling = false }.ToString());
        db.Open();
        if (AtStart.Value is { } first) Run(first);
        using SqliteTransaction all = db.BeginTransaction();
        Run("""
            CREATE TABLE properties (card TEXT, name TEXT, value TEXT);
            CREATE TABLE lists (uid TEXT PRIMARY KEY, name TEXT, nickName TEXT, description TEXT);
            CREATE TABLE list_cards (list TEXT, card TEXT, PRIMARY KEY(list, card));
            CREATE INDEX properties_card ON properties(card);
            CREATE INDEX properties_name ON properties(name);
            """);
        Run($"PRAGMA user_version = {Version}");

        foreach (ExportedContact item in items)
            if (item.Contact is { } contact)
                foreach (var (name, value) in Rows(contact, item)) Run("INSERT INTO properties (card, name, value) VALUES ($0, $1, $2)", item.Uid, name, value);
        foreach (ExportedContact item in items)
        {
            if (item.Group is not { } group) continue;
            Run("INSERT INTO lists (uid, name, nickName, description) VALUES ($0, $1, $2, $3)", item.Uid, group.Name, group.Nickname ?? "", (group.Description ?? "").Replace("\r\n", "\n"));
            // Thunderbird shows the members in the order of these rows.
            foreach (ContactRecord member in group.Members) Run("INSERT INTO list_cards (list, card) VALUES ($0, $1)", item.Uid, uids[member]);
            foreach (string value in item.Kept.Concat(group.Members.Where(m => m.InnerNode != 0).Select(m => KeptValues.Link + uids[m])).Concat(group.UserFields.Select(f => $"{f.Name}: {f.Value}")))
            {
                Run($"CREATE TABLE IF NOT EXISTS {GroupValues} (list TEXT, value TEXT)");
                Run($"INSERT INTO {GroupValues} (list, value) VALUES ($0, $1)", item.Uid, value);
            }
        }
        if (items.FirstOrDefault(i => i.Kept.Count > 0) is { Book: var book })
        {
            Run($"CREATE TABLE {KeptValues.BookTable} (mark TEXT)");
            Run($"INSERT INTO {KeptValues.BookTable} (mark) VALUES ($0)", book);
        }
        all.Commit();

        void Run(string sql, params string[] values)
        {
            using SqliteCommand command = db.CreateCommand();
            command.CommandText = sql;
            for (int i = 0; i < values.Length; i++) command.Parameters.AddWithValue($"${i}", values[i]);
            command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// The vCard, and what Thunderbird copies out of it to search and to sort (prepareToSaveCard in AddrBookDirectory.sys.mjs).
    /// Without the copies a list shows its members without a name.
    /// </summary>
    private static List<(string Name, string Value)> Rows(ContactRecord c, ExportedContact item)
    {
        VCardWriter.Card card = VCardWriter.Make(c);
        var rows = card.Rows.Select(r => (r.Key, r.Value)).ToList();
        void Add(string name, string? value)
        {
            if (rows.FindIndex(r => r.Key == name) is >= 0 and var taken) rows[taken] = (name + " 2", rows[taken].Value);      // a field of Outlook with this name
            if (!string.IsNullOrWhiteSpace(value)) rows.Add((name, value));
        }
        List<VCardLine> lines = VCardText.Parse(card.Text)!;
        string? First(string name) => lines.Find(l => l.Name == name)?.Value;
        // Several values in one place have a blank between them.
        static string Flat(string value) => string.Join(' ', VCardText.Split(value, ',').Select(Plain));
        static string Plain(string value) => VCardText.Unescape(value).Replace("\r\n", "\n");
        List<string> name = VCardText.Split(First("N") ?? ";", ';');
        string[] mails = [.. lines.Where(l => l.Name == "EMAIL").Select(l => Plain(l.Value))];
        rows.Add(("_vCard", VCardWriter.With(NoteLines.Put(card.Text, item.Kept), item.Kept.Concat(item.Files?.Invoke() ?? []), item.Uid)));
        Add("DisplayName", Plain(First("FN") ?? ""));
        Add("FirstName", Flat(name.ElementAtOrDefault(1) ?? ""));
        Add("LastName", Flat(name[0]));
        Add("PrimaryEmail", mails.FirstOrDefault());
        Add("SecondEmail", mails.ElementAtOrDefault(1));
        Add("NickName", Flat(First("NICKNAME") ?? ""));
        if (c.ModifiedUtc is { } changed && changed > DateTime.UnixEpoch) Add("LastModifiedDate", new DateTimeOffset(DateTime.SpecifyKind(changed, DateTimeKind.Utc)).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        return rows;
    }
}
