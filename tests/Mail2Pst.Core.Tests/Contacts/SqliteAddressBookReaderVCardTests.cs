// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Contacts;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Mail2Pst.Core.Tests.Contacts;

public class SqliteAddressBookReaderVCardTests(Xunit.Abstractions.ITestOutputHelper output)
{
    /// <summary>One card costs only itself, and a value that cannot be read is not guessed.</summary>
    [Theory]
    [InlineData("UTF-7", "J+APg-rgen", "Jørgen")]
    [InlineData("ISO-8859-1", "J=F8rgen", "Jørgen")]
    [InlineData("UTF-8", "J=C3=B8rgen", "Jørgen")]
    [InlineData("UTF-8", "J=F8rgen", null)]
    [InlineData("X-NOBODY-KNOWS", "J=F8rgen", null)]
    public void CharacterSetOfOneCard_CostsNoOtherCard(string charset, string written, string? name)
    {
        static string Card(string line) => $"BEGIN:VCARD\r\nVERSION:2.1\r\n{line}\r\nEMAIL:a@example.com\r\nEND:VCARD\r\n";
        string db = BuildDb(("a", "_vCard", Card("FN:Anna")), ("b", "_vCard", Card($"FN;CHARSET={charset};ENCODING=QUOTED-PRINTABLE:{written}")), ("c", "_vCard", Card("FN:Cy")));
        try
        {
            var read = new SqliteAddressBookReader().Read(new AddressBook { DisplayName = "Personal", Path = db, Format = AddressBookFormat.ThunderbirdSqlite }).ToList();
            Assert.Equal(["Anna", name, "Cy"], read.Select(r => r.Contact?.DisplayName));
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(db); }
    }

    /// <summary>Damage can leave a row without its contact. It once stopped the whole conversion, with all mail.</summary>
    [Fact]
    public void RowThatNamesNoContact_CostsOnlyItself()
    {
        string db = BuildDb(("c1", "DisplayName", "Anna Example"), ("c1", "PrimaryEmail", "anna@example.com"));
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db};Pooling=False"))
        {
            conn.Open();
            using var c = conn.CreateCommand();
            c.CommandText = """
                INSERT INTO properties VALUES (NULL, 'DisplayName', 'Lost'), (NULL, NULL, NULL), ('c1', NULL, 'nameless');
                CREATE TABLE lists (uid TEXT PRIMARY KEY, name TEXT, nickName TEXT, description TEXT);
                CREATE TABLE list_cards (list TEXT, card TEXT, PRIMARY KEY(list, card));
                INSERT INTO lists VALUES (NULL, 'Lost list', '', ''), ('l1', 'Team', '', '');
                INSERT INTO list_cards VALUES (NULL, 'c1'), ('l1', NULL), ('l1', 'c1');
                """;
            c.ExecuteNonQuery();
        }
        var results = new SqliteAddressBookReader().Read(new AddressBook { DisplayName = "Book", Path = db, Format = AddressBookFormat.ThunderbirdSqlite }).ToList();
        Assert.Equal("Anna Example", Assert.Single(results, r => r.Contact is not null).Contact!.DisplayName);
        ContactReadResult team = Assert.Single(results, r => r.Group is not null);
        Assert.Equal(("Team", "Anna Example"), (team.Group!.Name, Assert.Single(team.Group.Members).DisplayName));
        Assert.Equal(["group-member-missing"], team.Warnings.Classified().Select(w => w.Code));
        Assert.Equal(5, results.Count(r => !r.Success && !r.BookFailed));   // three rows, a list and a place in a list
        Assert.DoesNotContain(results, r => r.Error?.Contains("Lost") == true);
    }

    /// <summary>Thunderbird makes both tables with every book, and gives each book a version. Without them the lists are gone.</summary>
    [Theory]
    [InlineData(4, "", true)]
    [InlineData(1, "", true)]
    [InlineData(4, "lists", true)]
    [InlineData(4, "list_cards", true)]
    [InlineData(0, "lists", true)]
    [InlineData(4, "lists list_cards", false)]
    [InlineData(0, "", false)]
    public void BookThatLostATable_SaysThatTheListsAreMissing(int version, string tables, bool missing)
    {
        string db = BuildDb(("c1", "DisplayName", "Anna Example"));
        using (var conn = new SqliteConnection($"Data Source={db};Pooling=False"))
        {
            conn.Open();
            using var c = conn.CreateCommand();
            c.CommandText = $"PRAGMA user_version = {version};" +
                (tables.Contains("lists") ? "CREATE TABLE lists (uid TEXT PRIMARY KEY, name TEXT, nickName TEXT, description TEXT); INSERT INTO lists VALUES ('l1', 'Team', '', '');" : "") +
                (tables.Contains("list_cards") ? "CREATE TABLE list_cards (list TEXT, card TEXT, PRIMARY KEY(list, card)); INSERT INTO list_cards VALUES ('l1', 'c1');" : "");
            c.ExecuteNonQuery();
        }
        try
        {
            var results = new SqliteAddressBookReader().Read(new AddressBook { DisplayName = "Book", Path = db, Format = AddressBookFormat.ThunderbirdSqlite }).ToList();
            Assert.Equal("Anna Example", Assert.Single(results, r => r.Contact is not null).Contact!.DisplayName);
            Assert.Equal(missing, results.Exists(r => r.Error == "the mailing lists could not be read in full"));
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(db); }
    }

    /// <summary>What can still be read is kept, and the rest is said.</summary>
    [Theory]
    [InlineData("list_cards", 400, "the mailing lists could not be read in full")]
    [InlineData("properties", 0, "the rest of the address book could not be read")]
    public void DamagedPage_LeavesTheOtherContacts(string table, int least, string said)
    {
        string db = BuildDb(Enumerable.Range(0, 400).SelectMany(i => new[] { ($"c{i}", "DisplayName", $"Person {i} {new string('x', 60)}"), ($"c{i}", "PrimaryEmail", $"p{i}@example.com") }).ToArray());
        long page, size;
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db};Pooling=False"))
        {
            conn.Open();
            using var c = conn.CreateCommand();
            c.CommandText = "CREATE TABLE lists (uid TEXT PRIMARY KEY, name TEXT, nickName TEXT, description TEXT); CREATE TABLE list_cards (list TEXT, card TEXT); INSERT INTO lists VALUES ('l1', 'Team', '', ''); INSERT INTO list_cards VALUES ('l1', 'c1')";
            c.ExecuteNonQuery();
            c.CommandText = "PRAGMA page_size"; size = (long)c.ExecuteScalar()!;
            // For the values a page in the middle, and for the lists the only one.
            c.CommandText = table == "properties" ? "SELECT pageno FROM dbstat WHERE name = 'properties' AND pagetype = 'leaf' ORDER BY path LIMIT 1 OFFSET 8" : "SELECT rootpage FROM sqlite_master WHERE name = 'list_cards'";
            try { page = (long)c.ExecuteScalar()!; }
            catch (Microsoft.Data.Sqlite.SqliteException) { page = 12; }   // this SQLite has no dbstat
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        using (var file = File.OpenWrite(db)) { file.Position = (page - 1) * size; file.Write(Enumerable.Repeat((byte)0xEE, (int)size).ToArray()); }
        var results = new SqliteAddressBookReader().Read(new AddressBook { DisplayName = "Book", Path = db, Format = AddressBookFormat.ThunderbirdSqlite }).ToList();
        int read = results.Count(r => r.Contact is not null);
        output.WriteLine($"{read} of 400 contacts");
        Assert.InRange(read, Math.Max(1, least), table == "properties" ? 399 : 400);
        Assert.Contains(results, r => r.Error == said);
    }

    private static string BuildDb(params (string card, string name, string value)[] rows)
    {
        string db = Path.Combine(Path.GetTempPath(), $"m2p-vc-{Guid.NewGuid():N}.sqlite");
        using var conn = new SqliteConnection($"Data Source={db}");
        conn.Open();
        using (var c = conn.CreateCommand()) { c.CommandText = "CREATE TABLE properties (card TEXT, name TEXT, value TEXT)"; c.ExecuteNonQuery(); }
        foreach (var (card, name, value) in rows)
        {
            using var ins = conn.CreateCommand();
            ins.CommandText = "INSERT INTO properties VALUES ($c,$n,$v)";
            ins.Parameters.AddWithValue("$c", card); ins.Parameters.AddWithValue("$n", name); ins.Parameters.AddWithValue("$v", value);
            ins.ExecuteNonQuery();
        }
        return db;
    }

    [Fact]
    public void Read_CardWithVCard_UsesVCardPath_RichFieldsPresent()
    {
        string vcard = "BEGIN:VCARD\nVERSION:4.0\nFN:Rich Card\nORG:Acme;Eng\nTITLE:Boss\nEMAIL:rich@example.com\nEND:VCARD\n";
        string db = BuildDb(
            ("c1", "DisplayName", "Rich Card"),
            ("c1", "PrimaryEmail", "rich@example.com"),
            ("c1", "_vCard", vcard));
        try
        {
            var book = new AddressBook { DisplayName = "P", Path = db, Format = AddressBookFormat.ThunderbirdSqlite };
            var r = new SqliteAddressBookReader().Read(book).Single();
            Assert.True(r.Success);
            Assert.Equal("Acme", r.Contact!.CompanyName);   // only in the vCard, NOT in EAV rows
            Assert.Equal("Boss", r.Contact.JobTitle);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(db); }
    }

    [Fact]
    public void Read_CardWithoutVCard_UsesEavPath()
    {
        string db = BuildDb(("c1", "DisplayName", "Plain"), ("c1", "PrimaryEmail", "p@example.com"), ("c1", "Company", "EavCo"));
        try
        {
            var book = new AddressBook { DisplayName = "P", Path = db, Format = AddressBookFormat.ThunderbirdSqlite };
            var r = new SqliteAddressBookReader().Read(book).Single();
            Assert.True(r.Success);
            Assert.Equal("EavCo", r.Contact!.CompanyName);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(db); }
    }

    [Fact]
    public void Read_MalformedVCard_FallsBackToEav_WithWarning()
    {
        string db = BuildDb(
            ("c1", "DisplayName", "Fallback Guy"),
            ("c1", "PrimaryEmail", "fb@example.com"),
            ("c1", "_vCard", "this is not a vcard"));
        try
        {
            var book = new AddressBook { DisplayName = "P", Path = db, Format = AddressBookFormat.ThunderbirdSqlite };
            var r = new SqliteAddressBookReader().Read(book).Single();
            Assert.True(r.Success);                       // not discarded
            Assert.Equal("Fallback Guy", r.Contact!.DisplayName); // from EAV
            Assert.NotEmpty(r.Warnings);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(db); }
    }

    [Fact]
    public void Read_ParsedButEmptyVCard_FallsBackToEav_WithWarning()
    {
        // A syntactically valid vCard with no usable identity (no FN, no EMAIL).
        string emptyish = "BEGIN:VCARD\nVERSION:4.0\nNOTE:hi\nEND:VCARD\n";
        string db = BuildDb(
            ("c1", "DisplayName", "Index Name"),
            ("c1", "PrimaryEmail", "idx@example.com"),
            ("c1", "_vCard", emptyish));
        try
        {
            var book = new AddressBook { DisplayName = "P", Path = db, Format = AddressBookFormat.ThunderbirdSqlite };
            var r = new SqliteAddressBookReader().Read(book).Single();
            Assert.True(r.Success);                            // not discarded
            Assert.Equal("Index Name", r.Contact!.DisplayName); // identity recovered from EAV index rows
            Assert.Contains("idx@example.com", r.Contact.Emails);
            Assert.Equal("hi", r.Contact.Notes);
            Assert.Single(r.Warnings);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(db); }
    }
}
