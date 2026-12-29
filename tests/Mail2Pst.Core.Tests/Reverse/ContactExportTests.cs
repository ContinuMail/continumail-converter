// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Contacts;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse.Items;
using Mail2Pst.Core.Writing;
using Microsoft.Data.Sqlite;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

/// <summary>Contacts and contact groups on their way from a PST to an address book of Thunderbird.</summary>
public sealed class ContactExportTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("m2p-contacts-").FullName;
    private readonly List<string> _report = [], _items = [], _origins = [];
    public void Dispose() => Directory.Delete(_dir, true);

    /// <summary>One contact with two files and two addresses that nothing resolves is one contact.</summary>
    [Fact]
    public void The_report_has_the_number_of_contacts()
    {
        string pst = Pst((f, folder) =>
        {
            for (int i = 0; i < 2; i++)
                Outlook(f, folder, pc =>
                {
                    pc.SetStringProperty(PropertyID.PidTagDisplayName, $"P{i}");
                    foreach (int block in new[] { 0x8080, 0x8090 }) { pc.SetStringProperty(A(f, block + 2), "EX"); pc.SetStringProperty(A(f, block + 3), $"/o=Example/cn=Recipients/cn=p{i}.{block}"); }
                    pc.SetDateTimeProperty(PropertyID.PidTagBirthday, new DateTime(1980, 3, 1, 12, 0, 0, DateTimeKind.Utc)); pc.SetDateTimeProperty((PropertyID)0x3A41, new DateTime(2001, 3, 1, 12, 0, 0, DateTimeKind.Utc));
                });
        });
        Export(pst);
        Assert.Contains("contact-address-unresolved 2", _items);
        Assert.Contains(_report, r => r.StartsWith("contact-address-unresolved 4 address(es)", StringComparison.Ordinal));
        Assert.Contains("contact-day-unclear 2", _items);
        Assert.Contains(_report, r => r.StartsWith("contact-day-unclear 2 contact(s)", StringComparison.Ordinal));
    }

    // ---- Tools ----

    private string[] Codes => _report.Select(r => r.Split(' ')[0]).Distinct().Order(StringComparer.Ordinal).ToArray();
    private const string Person = "BEGIN:VCARD\r\nVERSION:4.0\r\n";

    /// <summary>A PST with a folder for contacts.</summary>
    private string Pst(Action<PSTFile, PSTFolder> fill)
    {
        string path = Path.Combine(_dir, $"{Guid.NewGuid():N}.pst");
        PSTFile.CreateEmptyStore(path);
        var pst = new PSTFile(path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            pst.BeginSavingChanges();
            PSTFolder folder = pst.TopOfPersonalFolders.CreateChildFolder("Contacts", FolderItemTypeName.Contact);
            fill(pst, folder);
            folder.SaveChanges();
            pst.EndSavingChanges();
        }
        finally { pst.CloseFile(); }
        return path;
    }

    private static PropertyID A(PSTFile file, int id) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, PropertySetGuid.PSETID_Address));
    private static PropertyID C(PSTFile file, int id) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, PropertySetGuid.PSETID_Common));

    /// <summary>A contact as another program than ours stores it: only what is given here.</summary>
    private static ContactMessage Outlook(PSTFile file, PSTFolder folder, Action<PropertyContext> set, string kind = "IPM.Contact")
    {
        ContactMessage item = ContactMessage.CreateNewContact(file, folder.NodeID);
        item.PC.SetStringProperty(PropertyID.PidTagMessageClass, kind);
        set(item.PC);
        item.SaveChanges();
        folder.AddMessage(item);
        return item;
    }

    private string Export(string pst, long mostFiles = ContactItemReader.MostFiles)
    {
        string book = Path.Combine(_dir, $"{Guid.NewGuid():N}.sqlite");
        _report.Clear(); _items.Clear(); _origins.Clear();
        var file = new PSTFile(pst, FileAccess.Read);
        try { ContactExport.Write(file, file.TopOfPersonalFolders.FindChildFolder("Contacts"), book, (code, message, origin, items) => { _report.Add($"{code} {message}"); _origins.Add($"{code} {origin}"); _items.Add($"{code} {items}"); }, null, new HashSet<string>(), mostFiles: mostFiles); }
        finally { file.CloseFile(); }
        return book;
    }

    /// <summary>The lines of each card without folding, and its rows.</summary>
    private static List<(string Uid, List<string> Lines, Dictionary<string, string> Rows)> Cards(string book)
    {
        var found = new List<(string, List<string>, Dictionary<string, string>)>();
        foreach (var card in Query(book, "SELECT card, name, value FROM properties").GroupBy(r => r[0]))
        {
            var rows = card.ToDictionary(r => r[1], r => r[2]);
            Assert.All(rows["_vCard"].Split("\r\n"), l => Assert.True(Encoding.UTF8.GetByteCount(l) <= 75));
            List<string> lines = rows["_vCard"].Replace("\r\n ", "").Split("\r\n", StringSplitOptions.RemoveEmptyEntries).ToList();
            Assert.Equal(["BEGIN:VCARD", "VERSION:4.0"], lines.Take(2));
            Assert.Equal(["UID:" + card.Key, "END:VCARD"], lines.TakeLast(2));
            rows.Remove("_vCard");
            found.Add((card.Key, lines.Skip(2).SkipLast(2).ToList(), rows));
        }
        return found;
    }

    private static List<string[]> Query(string book, string sql)
    {
        using var db = new SqliteConnection($"Data Source={book};Mode=ReadOnly;Pooling=False");
        db.Open();
        using SqliteCommand command = db.CreateCommand();
        command.CommandText = sql;
        using SqliteDataReader r = command.ExecuteReader();
        var rows = new List<string[]>();
        while (r.Read()) rows.Add(Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "" : r.GetValue(i).ToString()!).ToArray());
        return rows;
    }

    private List<string> OutlookCard(Action<PSTFile, PropertyContext> set) =>
        Cards(Export(Pst((file, folder) => Outlook(file, folder, pc => set(file, pc))))).Single().Lines;

    /// <summary>Thunderbird, PST, and Thunderbird again.</summary>
    private (List<string> Lines, Dictionary<string, string> Rows, string Uid) There(string card, Dictionary<string, string>? rows = null, Action<ContactRecord>? edit = null)
    {
        string source = Path.Combine(_dir, $"{Guid.NewGuid():N}.sqlite");
        using (var db = new SqliteConnection($"Data Source={source};Pooling=False"))
        {
            db.Open();
            void Run(string sql, params string[] values)
            {
                using SqliteCommand command = db.CreateCommand();
                command.CommandText = sql;
                for (int i = 0; i < values.Length; i++) command.Parameters.AddWithValue($"${i}", values[i]);
                command.ExecuteNonQuery();
            }
            Run("CREATE TABLE properties (card TEXT, name TEXT, value TEXT)");
            foreach (var (name, value) in (rows ?? []).Append(new("_vCard", $"{Person}{card}\r\nUID:the-uid\r\nEND:VCARD\r\n"))) Run("INSERT INTO properties VALUES ('the-uid', $0, $1)", name, value);
        }
        ContactRecord read = new SqliteAddressBookReader().Read(new AddressBook { Path = source, DisplayName = "b" }).Single().Contact!;
        edit?.Invoke(read);
        var back = Cards(Export(Pst((file, folder) => new ContactWriter().WriteContact(file, folder, read)))).Single();
        return (back.Lines, back.Rows, back.Uid);
    }

    private static byte[] Utf16(string text) => System.Runtime.InteropServices.MemoryMarshal.AsBytes(text.AsSpan()).ToArray();

    // Parameters in any order, and without how the value is written.
    private static string Plain(string line)
    {
        VCardLine l = VCardText.Parse($"BEGIN:VCARD\r\n{line}\r\nEND:VCARD")!.Single();
        return $"{l.Group}.{l.Name};{string.Join(';', l.Parameters.Where(p => p.Key != "VALUE").SelectMany(p => p.Value.Split(',').Select(v => $"{p.Key}={v}")).Order())}:{l.Value}";
    }

    private void Same(string card, Dictionary<string, string>? rows = null)
    {
        var back = There(card, rows);
        Assert.Equal(card.Split("\r\n").Select(Plain).Order(), back.Lines.Select(Plain).Order());
        Assert.Equal("the-uid", back.Uid);
        foreach (var (name, value) in rows ?? []) Assert.Equal(value, back.Rows.GetValueOrDefault(name));
        Assert.Empty(_report);
    }

    // ---- (a) The way back ----

    [Theory]
    [InlineData("FN:Ann Lee\r\nN:Lee;Ann;Marie;Dr.;Jr.\r\nNICKNAME:Annie,A\r\nORG:Example\\, Inc.;Sales;North\r\nTITLE:Head\r\nROLE:Engineer\r\nNOTE:One\\nTwo; three\\, four \\\\ five")]
    [InlineData("FN:A\r\nTEL;TYPE=home,cell;VALUE=TEXT:1\r\nTEL;TYPE=cell;VALUE=TEXT:2\r\nTEL;TYPE=home,cell;VALUE=TEXT:3")]
    [InlineData("FN:A\r\nitem1.TEL;TYPE=home,fax;VALUE=TEXT:1\r\nitem1.X-ABLABEL:x\r\nitem2.TEL;TYPE=home,cell;VALUE=TEXT:2\r\nitem2.X-ABLABEL:two\\nlines")]
    [InlineData("FN:A\r\nNOTE:one\\ntwo\\nx=y\r\nADR;TYPE=home:;;x=y,z;a=b;;;")]
    [InlineData("FN:A\r\nEMAIL;PREF=1:a@example.com\r\nEMAIL:b@example.com\r\nEMAIL:c@example.com\r\nEMAIL:d@example.com\r\nEMAIL:e@example.com")]
    [InlineData("FN:A\r\nEMAIL;PREF=1;TYPE=work:a@example.com\r\nEMAIL;TYPE=home:b@example.com")]
    // Thunderbird 162 keeps an address without PREF as it is, such as from a server or a file. The order of the lines counts then.
    [InlineData("FN:A\r\nEMAIL;TYPE=HOME:a@example.com")]
    [InlineData("FN:A\r\nEMAIL;TYPE=HOME:a@example.com\r\nEMAIL;TYPE=WORK:b@example.com\r\nEMAIL:c@example.com")]
    [InlineData("FN:A\r\nEMAIL;PREF=2;TYPE=HOME:a@example.com\r\nEMAIL;PREF=3;TYPE=WORK:b@example.com")]
    [InlineData("FN:A\r\nEMAIL;PREF=1;TYPE=HOME:a@example.com\r\nEMAIL;PREF=1;TYPE=WORK:b@example.com")]
    [InlineData("FN:A\r\nEMAIL;PREF=1:a@example.com\r\nEMAIL;TYPE=home:b@example.com")]
    [InlineData("FN:A\r\nEMAIL;PREF=1:a@example.com\r\nEMAIL:b@example.com\r\nEMAIL;TYPE=work:c@example.com")]
    [InlineData("FN:A\r\nEMAIL:a@example.com\r\nEMAIL;PREF=1:b@example.com")]
    [InlineData("FN:A\r\nTEL;TYPE=work:1\r\nTEL;TYPE=work:2\r\nTEL;TYPE=work:3\r\nTEL;TYPE=home:4\r\nTEL;TYPE=home:5\r\nTEL;TYPE=home:6\r\nTEL;TYPE=cell:7\r\nTEL;TYPE=cell:8\r\nTEL:9\r\nTEL:10")]
    [InlineData("FN:A\r\nTEL;TYPE=pager:1\r\nTEL;TYPE=fax:2\r\nTEL;TYPE=fax,work:3\r\nTEL;TYPE=fax,home:4\r\nTEL;TYPE=car:5\r\nTEL;TYPE=isdn:6\r\nTEL;TYPE=textphone:7\r\nTEL;TYPE=main-number,work:8\r\nTEL;TYPE=pager:9\r\nTEL;TYPE=fax:10")]
    [InlineData("FN:A\r\nTEL;TYPE=x-assistant:1\r\nTEL;TYPE=x-callback:2\r\nTEL;TYPE=x-radio:3\r\nTEL;TYPE=x-primary:4\r\nTEL;TYPE=x-telex:5")]
    [InlineData("FN:A\r\nTEL;TYPE=home,cell:1\r\nTEL;PREF=1;TYPE=work:2\r\nTEL;PREF=2;TYPE=work:3")]
    [InlineData("FN:A\r\nADR;TYPE=work:Box 1;Floor 2;Main St 1,Yard;Town;State;1000;Denmark\r\nADR;TYPE=home:;;Side\\; St 2;Village;;2000;\r\nADR:;;Third 3;Place;;;")]
    [InlineData("FN:A\r\nADR;TYPE=work:;;Main St 1;Town;;1000;Denmark\r\nADR;TYPE=work:;;Other St 2;City;;2000;Sweden")]
    [InlineData("FN:A\r\nURL;TYPE=work:https://example.com/a\r\nURL;TYPE=home:https://example.org\r\nURL;TYPE=work:https://example.net\r\nURL;TYPE=home:https://example.org/2")]
    [InlineData("FN:A\r\nBDAY;VALUE=DATE:19800229\r\nANNIVERSARY;VALUE=DATE:--0229")]
    [InlineData("FN:A\r\nBDAY:1980-02-29T10:00:00\r\nANNIVERSARY;VALUE=TEXT:around 1990")]
    [InlineData("FN:A\r\nCATEGORIES:Red,Blue\\, green,red\r\nGENDER:F\r\nLANG:da\r\nLANG:en\r\nTZ:Europe/Copenhagen\r\nGEO:geo:55.6\\,12.5\r\nX-CUSTOM1:a\r\nX-CUSTOM1:b\r\nX-CUSTOM4:c")]
    [InlineData("FN:A\r\nRELATED;TYPE=spouse;VALUE=TEXT:Bo\r\nRELATED;TYPE=child;VALUE=TEXT:Eva\r\nRELATED;TYPE=child;VALUE=TEXT:Ida\r\nRELATED;TYPE=manager;VALUE=TEXT:Kim\r\nRELATED;TYPE=friend:urn:uuid:1\r\nHOBBY:Chess\\, golf\r\nHOBBY;LEVEL=high:Skiing\r\nFBURL:https://example.com/busy")]
    [InlineData("FN:A\r\nIMPP:xmpp:a@example.com\r\nIMPP:sip:a@example.com\r\nX-PHONETIC-FIRST-NAME:an\r\nX-PHONETIC-LAST-NAME:li\r\nX-OWN;X-P=\"a;b\":what\r\nX-OWN:ever\r\nMEMBER:urn:uuid:2")]
    [InlineData("FN:A\r\nITEM1.TEL;TYPE=work:1\r\nITEM1.X-ABLABEL:Desk: old\r\nITEM2.URL;TYPE=work:https://example.com\r\nITEM2.X-ABLABEL:Shop")]
    [InlineData("FN:A\r\nFN:B\r\nN:A;;;;;Sen;Jr.\r\nTITLE:x\r\nTITLE:y\r\nROLE:z\r\nROLE:w\r\nNOTE;LANGUAGE=en:Hello")]
    [InlineData("FN:A\r\nPHOTO:data:image/png;base64\\,iVBORw0KGgo=")]
    [InlineData("FN:A\r\nPHOTO:https://example.com/a.png")]
    [InlineData("FN:Æ ø 漢字 😀 😀 😀 😀 😀 😀 😀 😀 😀 😀 😀 😀 😀 😀 😀 😀 😀 😀 😀 😀 😀")]
    public void A_card_comes_back_as_it_was(string card) => Same(card);

    /// <summary>Thunderbird takes the first address then, and writes PREF=1 when it saves the card. A field in Outlook for that would say nothing.</summary>
    [Theory]
    [InlineData("EMAIL:a@example.com\r\nEMAIL;TYPE=home:b@example.com")]
    [InlineData("EMAIL:a@example.com\r\nEMAIL:b@example.com")]
    [InlineData("EMAIL:a@example.com")]
    public void The_first_address_is_the_preferred_one_when_none_is_said_to_be(string mails) =>
        Assert.Equal(mails.Replace("EMAIL:a@", "EMAIL;PREF=1:a@").Split("\r\n"), There("FN:A\r\n" + mails).Lines.Where(l => l.StartsWith("EMAIL", StringComparison.Ordinal)));

    [Theory]
    [InlineData("1980-02-29", "19800229")]
    [InlineData("--02-29", "--02-29")]
    [InlineData("1604-04-15", "--0415")]        // no year. Thunderbird 162 would show 1604
    public void A_day_has_the_form_of_version_4(string written, string back) => Assert.Contains(There($"FN:A\r\nBDAY:{written}").Lines, l => l.StartsWith("BDAY", StringComparison.Ordinal) && l.EndsWith(":" + back, StringComparison.Ordinal));

    [Fact]
    public void Rows_beside_the_card_come_back() => Same("FN:A\r\nEMAIL;PREF=1:a@example.com",
        new() { ["_Skype"] = "ann.lee", ["_JabberId"] = "x", ["PreferMailFormat"] = "2", ["FamilyName"] = "f", ["SomeAddOn"] = "v" });

    [Fact]
    public void The_book_is_as_Thunderbird_makes_it()
    {
        string book = Export(Pst((file, folder) => new ContactWriter().WriteContact(file, folder, new() { DisplayName = "Ann Lee", GivenName = "Ann", Surname = "Lee", Nickname = "A", Emails = { "a@example.com", "b@example.com" }, ModifiedUtc = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc) })));
        Assert.Equal("4", Query(book, "PRAGMA user_version").Single()[0]);
        Assert.Equal([
            "CREATE INDEX properties_card ON properties(card)", "CREATE INDEX properties_name ON properties(name)", "CREATE TABLE continumail_book (mark TEXT)", "CREATE TABLE list_cards (list TEXT, card TEXT, PRIMARY KEY(list, card))",
            "CREATE TABLE lists (uid TEXT PRIMARY KEY, name TEXT, nickName TEXT, description TEXT)", "CREATE TABLE properties (card TEXT, name TEXT, value TEXT)"], Query(book, "SELECT sql FROM sqlite_master WHERE sql IS NOT NULL ORDER BY sql").Select(r => r[0]));
        Assert.Equal(new Dictionary<string, string> { ["DisplayName"] = "Ann Lee", ["FirstName"] = "Ann", ["LastName"] = "Lee", ["PrimaryEmail"] = "a@example.com", ["SecondEmail"] = "b@example.com", ["NickName"] = "A", ["LastModifiedDate"] = "1704164645" }, Cards(book).Single().Rows);
        Assert.Equal(Path.GetFileName(book), Path.GetFileName(Assert.Single(Directory.GetFiles(_dir, "*.sqlite*"))));     // no journal beside it
    }

    [Fact]
    public void A_value_that_was_changed_in_Outlook_wins_over_what_was_noted()
    {
        var back = There("FN:A\r\nTEL;TYPE=work;X-OLD=1:1\r\nBDAY:1980-02-29T10:00:00\r\nITEM1.URL;TYPE=work:https://example.com\r\nITEM1.X-ABLABEL:Shop", null, c =>
        {
            c.BusinessPhone = "2"; c.Birthday = new DateTimeOffset(1981, 3, 4, 0, 0, 0, TimeSpan.Zero); c.Webpage = "https://example.org";
        });
        Assert.Equal(["FN:A", "TEL;VALUE=TEXT;TYPE=work:2", "URL;TYPE=work:https://example.org", "BDAY;VALUE=DATE:19810304"], back.Lines);
        Assert.Equal(("TEL;TYPE=work;X-OLD=1:1", "1980-02-29T10:00:00", "https://example.com: Shop"), (back.Rows["Phone details"], back.Rows["Birthday"], back.Rows["Label"]));
        Assert.Equal(["contact-form-outdated"], Codes);
    }

    [Fact]
    public void The_order_in_Outlook_wins_over_the_noted_preference()
    {
        const string Card = "FN:A\r\nTEL;TYPE=work;PREF=2:1\r\nTEL;TYPE=work;PREF=1:2";
        Assert.Equal(["TEL;TYPE=work;PREF=1:2", "TEL;TYPE=work;PREF=2:1"], There(Card).Lines.Skip(1));
        Assert.Equal(["TEL;TYPE=work:1", "TEL;TYPE=work:2"], There(Card, null, c => (c.BusinessPhone, c.BusinessPhone2) = (c.BusinessPhone2, c.BusinessPhone)).Lines.Skip(1));
    }

    // prepareToSaveCard in AddrBookDirectory.sys.mjs. A list shows its members by DisplayName.
    [Fact]
    public void The_rows_beside_the_card_are_those_of_Thunderbird()
    {
        string book = Export(Pst((file, folder) => Outlook(file, folder, pc =>
        {
            pc.SetStringProperty(PropertyID.PidTagDisplayName, "Ann; B\\C, D\r\nE "); pc.SetStringProperty((PropertyID)0x3A06, "Ann, M;"); pc.SetStringProperty((PropertyID)0x3A11, " Lee"); pc.SetStringProperty((PropertyID)0x3A4F, "Annie, Nan");
            pc.SetStringProperty(A(file, 0x8083), "a@example.com"); pc.SetStringProperty(A(file, 0x8093), "b@example.com"); pc.SetStringProperty(A(file, 0x80A3), "c@example.com");
        })));
        Dictionary<string, string> rows = Cards(book).Single().Rows;
        Assert.Equal(["DisplayName", "FirstName", "LastModifiedDate", "LastName", "NickName", "PrimaryEmail", "SecondEmail"], rows.Keys.Where(k => k != "_vCard").Order(StringComparer.Ordinal));
        Assert.Equal(("Ann; B\\C, D\nE ", "Ann, M;", " Lee", "Annie Nan", "a@example.com", "b@example.com"), (rows["DisplayName"], rows["FirstName"], rows["LastName"], rows["NickName"], rows["PrimaryEmail"], rows["SecondEmail"]));
    }

    [Fact]
    public void Two_fields_of_one_name_both_stay()
    {
        string book = Export(Pst((file, folder) => Outlook(file, folder, pc =>
        {
            void S(string name, string text) => pc.SetStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, "Thunderbird: " + name), text);
            pc.SetStringProperty((PropertyID)0x3A4F, "Annie");
            S("Phone details", "TEL;TYPE=work;X-A=1:1\r\nTEL;TYPE=work;X-A=2:2"); S("NickName", "other");
        })));
        Dictionary<string, string> rows = Cards(book).Single().Rows;
        Assert.Equal(("TEL;TYPE=work;X-A=1:1", "TEL;TYPE=work;X-A=2:2"), (rows["Phone details"], rows["Phone details 2"]));
        Assert.Equal(("Annie", "other"), (rows["NickName"], rows["NickName 2"]));
    }

    [Fact]
    public void A_value_that_was_removed_in_Outlook_stays_away()
    {
        var back = There("FN:A\r\nBDAY;VALUE=DATE:--0229\r\nTEL;TYPE=work;X-OLD=1:1", null, c => { c.Birthday = null; c.BusinessPhone = null; });
        Assert.Equal(["FN:A"], back.Lines);
    }

    // ---- (b) Contacts that Outlook made ----

    [Fact]
    public void The_standard_fields_of_Outlook_have_their_lines()
    {
        List<string> card = OutlookCard((f, pc) =>
        {
            void T(int id, string text) => pc.SetStringProperty((PropertyID)id, text);
            void N(int id, string text) => pc.SetStringProperty(A(f, id), text);
            T(0x3001, "Ann Lee"); T(0x3A06, "Ann"); T(0x3A11, "Lee"); T(0x3A16, "Example; Ltd"); T(0x3A18, "Sales"); T(0x3A17, "Head"); T(0x3A46, "Engineer");
            T(0x3A08, "+45 1"); T(0x3A1A, "+45 2"); T(0x3A2E, "+45 3"); T(0x3A2C, "+45 4"); T(0x1000, "a\r\nb");
            N(0x8080, "Ann Lee (ann@example.com)"); N(0x8082, "SMTP"); N(0x8083, "ann@example.com"); N(0x8084, "ann@example.com");
            N(0x8090, "/o=x/cn=ann"); N(0x8092, "EX"); N(0x8093, "/o=x/cn=ann"); N(0x8094, "ann@example.org");
            N(0x8045, "Main St 1"); N(0x8046, "Town"); N(0x8048, "1000"); N(0x801B, "Main St 1\r\n1000 Town"); pc.SetInt32Property(A(f, 0x8022), 2); T(0x3A29, "Main St 1"); T(0x3A15, "Main St 1\r\n1000 Town");
            N(0x802B, "https://example.com"); N(0x8005, "Lee, Ann"); pc.SetInt32Property(A(f, 0x8006), 0x8017); pc.SetInt32Property(C(f, 0x8506), 0);
        });
        Assert.Equal([
            "FN:Ann Lee", "N:Lee;Ann;;;", "ORG:Example\\; Ltd;Sales", "TITLE:Head", "ROLE:Engineer", "EMAIL;PREF=1:ann@example.com", "EMAIL:ann@example.org", "TEL;VALUE=TEXT;TYPE=work:+45 1", "TEL;VALUE=TEXT;TYPE=x-primary:+45 2",
            "TEL;VALUE=TEXT;TYPE=x-assistant:+45 3", "TEL;VALUE=TEXT;TYPE=x-telex:+45 4", "ADR;TYPE=work:;;Main St 1;Town;;1000;", "URL;TYPE=work:https://example.com", "NOTE:a\\nb"], card.Where(l => !l.StartsWith("X-CONTINUMAIL-", StringComparison.Ordinal)));
        Assert.Equal("", string.Join("\n", _report));      // the rest follows from these
    }

    [Theory]
    // midnight in Copenhagen in winter and summer, in New York, in UTC, and what MS-OXOCNTC allows
    [InlineData("1980-02-28T23:00:00", null, "19800229", false)]
    [InlineData("1980-07-14T22:00:00", null, "19800715", false)]
    [InlineData("1980-02-29T05:00:00", null, "19800229", false)]
    [InlineData("1980-02-29T00:00:00", null, "19800229", false)]
    [InlineData("1980-02-29T11:59:00", null, "19800229", false)]
    [InlineData("1980-02-28T11:00:00", null, "19800228", true)]                     // Auckland, or an island 11 hours west
    [InlineData("1980-02-28T11:00:00", "1980-02-29T00:00:00", "19800229", false)]    // the plain day says which one
    [InlineData("1980-02-28T23:00:00", "1980-02-29T00:00:00", "19800229", false)]
    [InlineData("1980-02-28T23:00:00", "1999-01-01T00:00:00", "19800229", true)]
    [InlineData("4501-01-01T00:00:00", null, null, false)]
    [InlineData(null, "1980-02-29T00:00:00", "19800229", false)]
    public void A_birthday_is_the_day_that_was_typed(string? instant, string? plain, string? day, bool unclear)
    {
        static DateTime? At(string? text) => text is null ? null : DateTime.Parse(text, null, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);
        Assert.Equal(day, ContactDay.Of(At(instant), At(plain), out bool doubt)?.ToString("yyyyMMdd"));
        Assert.Equal(unclear, doubt);
    }

    [Fact]
    public void What_Thunderbird_has_no_place_for_is_kept_and_counted_by_its_kind()
    {
        List<string> card = OutlookCard((f, pc) =>
        {
            pc.SetStringProperty(PropertyID.PidTagDisplayName, "Ann");
            pc.SetStringProperty(A(f, 0x8005), "The boss");
            pc.SetInt32Property((PropertyID)0x0036, 2);
            pc.SetStringProperty((PropertyID)0x3A19, "Room 5");
            pc.SetStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(f, 2, "Shoe size"), "44");
            pc.SetStringProperty((PropertyID)0x3A48, "Bo");
            pc.SetExternalProperty((PropertyID)0x3A16, PropertyTypeName.PtypString, Utf16("a\0b\ud800c\u0007"));
        });
        Assert.Contains("ORG:ab\uFFFDc", card);
        Assert.Contains("RELATED;TYPE=spouse;VALUE=TEXT:Bo", card);
        Assert.Equal<string>([
            "contact-values-internal 1 contact(s) with control characters in a text, which is shown without them. They are kept", "contact-values-kept 1 contact(s) with a value that Thunderbird has no place for: field of its own",
            "contact-values-kept 1 contact(s) with a value that Thunderbird has no place for: file as",
            "contact-values-kept 1 contact(s) with a value that Thunderbird has no place for: private", "contact-values-not-shown 1 contact(s) with a value that is in the card, but that Thunderbird does not show: spouse"], _report.Order(StringComparer.Ordinal));
        MeetingValue[] kept = card.Where(l => l.StartsWith("X-CONTINUMAIL-VALUE:", StringComparison.Ordinal)).Select(l => MeetingValue.Parse(l)!).ToArray();
        Assert.Contains(kept, k => k.Name == "Shoe size" && Encoding.Unicode.GetString(k.Data) == "44");
        Assert.Contains(kept, k => k.Id == 0x3A16 && k.Data.SequenceEqual(Utf16("a\0b\ud800c\u0007")));
        Assert.Contains(card, l => l.StartsWith("X-CONTINUMAIL-SEAL:", StringComparison.Ordinal));
    }

    // What Outlook 16 stored in a contact with a name, an e-mail address, a fax number, an address, a birthday and a note.
    private static readonly (string Key, object Value)[] OfOutlook16 =
    [
        ("3001", "Dr. Bo Karl Berg Jr."), ("3A45", "Dr."), ("3A06", "Bo"), ("3A44", "Karl"), ("3A11", "Berg"), ("3A05", "Jr."), ("0037", "\u0001\u0001Bo Karl Berg Jr."), ("0070", "Bo"), ("3A0A", "B.K.B."), ("A8005", "Berg, Bo Karl"), ("A8006", 0x8017),
        ("A8080", "Bo Karl Berg Jr. (bo@example.com)"), ("A8082", "SMTP"), ("A8083", "bo@example.com"), ("A8084", "bo@example.com"), ("A8085", ReplyRecipientEntries.BuildOneOffEntryId("Bo Karl Berg Jr. (bo@example.com)", "bo@example.com")),
        ("3A24", "+45 51"), ("A80C2", "FAX"), ("A80C3", "Bo Karl Berg Jr.@+45 51"), ("A80C4", "Bo Karl Berg Jr."), ("A80C5", FaxEntry("Bo Karl Berg Jr.", "Bo Karl Berg Jr.@+45 51")), ("A80B2", "FAX"),
        ("A8045", "Work Street 1"), ("A8046", "Aarhus"), ("A8048", "8000"), ("A8049", "Denmark"), ("A804A", "PB 9"), ("A80DB", "DK"), ("A801B", "Work Street 1\r\nAarhus\r\n8000"), ("A8022", 2),
        ("3A29", "Work Street 1"), ("3A27", "Aarhus"), ("3A2A", "8000"), ("3A26", "Denmark"), ("3A2B", "PB 9"), ("A80DD", "DK"), ("3A15", "Work Street 1\r\nAarhus\r\n8000"),
        ("3A42", new DateTime(1980, 2, 28, 23, 0, 0, DateTimeKind.Utc)), ("A80DE", new DateTime(1980, 2, 29, 0, 0, 0, DateTimeKind.Utc)), ("A804D", Convert.FromHexString("00000000CDCCBD57F7B91F488F3681F98097127624ED2000")),
        ("1009", Rtf("{\\rtf1\\ansi Line 1\\par\\par Line 3\\par }")), ("3FD9", "Line 1\r\n\r\nLine 3"), ("6619", "Line 1\r\n\r\nLine 3"),
        ("0042", "Unknown"), ("0C1A", "Unknown"), ("0064", "UNKNOWN"), ("0C1E", "UNKNOWN"), ("0065", "Unknown"), ("0C1F", "Unknown"), ("003B", "UNKNOWN:UNKNOWN\0"u8.ToArray()), ("0C1D", "UNKNOWN:UNKNOWN\0"u8.ToArray()), ("0002", true),
        ("1080", 512), ("3FF1", 2057), ("A8023", 256), ("A8026", Numbers(0x8017, 0x8037, 0x3A16)), ("A8027", Numbers(0x8080, 0x8090, 0x80A0)), ("A8028", Numbers(0, 4)), ("A8029", 17), ("C8510", 81), ("C8552", 1620625), ("C8554", "16.0"),
        ("0E06", new DateTime(2026, 12, 26, 11, 0, 0, DateTimeKind.Utc)), ("C85BF", new DateTime(2026, 12, 26, 11, 0, 0, DateTimeKind.Utc)),
    ];
    private static byte[] Rtf(string text) => [.. BitConverter.GetBytes(text.Length + 12), .. BitConverter.GetBytes(text.Length), .. "MELA"u8, 0, 0, 0, 0, .. Encoding.ASCII.GetBytes(text)];
    private static byte[] FaxEntry(string name, string address) => [0, 0, 0, 0, .. Convert.FromHexString("812B1FA4BEA310199D6E00DD010F5402"), 0, 0, 0, 0x80, .. Encoding.Unicode.GetBytes($"{name}\0FAX\0{address}\0")];
    private static int[] Numbers(params int[] all) => all;

    private static void Store(PSTFile f, PropertyContext pc, string key, object value)
    {
        PropertyID id = key[0] is 'A' or 'C' && key.Length == 5 ? key[0] == 'A' ? A(f, Convert.ToInt32(key[1..], 16)) : C(f, Convert.ToInt32(key[1..], 16)) : (PropertyID)Convert.ToInt32(key, 16);
        switch (value)
        {
            case string text: pc.SetExternalProperty(id, PropertyTypeName.PtypString, Utf16(text)); break;
            case int number: pc.SetInt32Property(id, number); break;
            case bool yes: pc.SetBooleanProperty(id, yes); break;
            case DateTime time: pc.SetDateTimeProperty(id, time); break;
            case byte[] data: pc.SetBytesProperty(id, data); break;
            case int[] numbers: pc.SetExternalProperty(id, (PropertyTypeName)0x1003, numbers.SelectMany(BitConverter.GetBytes).ToArray()); break;
        }
    }

    [Fact]
    public void What_Outlook_16_adds_by_itself_is_in_the_card_and_not_reported()
    {
        List<string> card = OutlookCard((f, pc) => { foreach (var (key, value) in OfOutlook16) Store(f, pc, key, value); });
        Assert.Equal("", string.Join("\n", _report));
        Assert.Contains("NOTE:Line 1\\n\\nLine 3", card);        // the last line has an end, and no line after it
        HashSet<int> kept = card.Select(MeetingValue.Parse).OfType<MeetingValue>().Select(k => k.Id).ToHashSet();
        // Every one that the lines of the card do not have
        Assert.All(new[] { 0x0037, 0x0070, 0x3A0A, 0x8005, 0x8006, 0x8080, 0x80C2, 0x80C3, 0x80C4, 0x80C5, 0x80B2, 0x80DB, 0x80DD, 0x801B, 0x804D, 0x1009, 0x3FD9, 0x6619, 0x0042, 0x0C1D, 0x0002, 0x3FF1, 0x8023, 0x8026, 0x8027, 0x8028, 0x8029, 0x8510, 0x8552, 0x8554, 0x85BF },
            id => Assert.Contains(id, kept));
    }

    [Theory]
    [InlineData("0C1A", "Ann Lee", "sender")]
    [InlineData("3FD9", "Line 2", "other values of Outlook")]
    [InlineData("3A0A", "BB", "initials")]
    [InlineData("A80DB", "SE", "country code")]
    [InlineData("A80DD", "NO", "country code")]
    [InlineData("A80C3", "Bo Karl Berg Jr.@+45 52", "name or number for faxes")]
    [InlineData("A80C4", "Bo at work", "name or number for faxes")]
    [InlineData("A80B3", "Bo Karl Berg Jr.@+45 51", "name or number for faxes")]     // there is no such number in 3A23
    [InlineData("A8080", "Bo the great (bo@example.com)", "name of an e-mail address")]
    [InlineData("A801B", "Work Street 1\r\nAarhus\r\n8000\r\nSweden", "whole address as text")]
    [InlineData("0037", "Another window", "title of the window")]
    [InlineData("A804D", "a text", "other values of Outlook")]
    [InlineData("A8027", "a text", "other values of Outlook")]
    [InlineData("3A10", "17", "employee number")]
    [InlineData("3A72", "17", "other values of Outlook")]
    public void The_same_places_with_something_to_say_are_reported(string key, string value, string kind)
    {
        List<string> card = OutlookCard((f, pc) => { foreach (var (k, v) in OfOutlook16.Where(o => o.Key != key).Append((key, value))) Store(f, pc, k, v); });
        // Nobody misses what Outlook does not show either.
        Assert.Equal([kind is "other values of Outlook" or "title of the window" or "sender" or "country code" ? "contact-values-internal 1 contact(s) with internal values that Outlook does not show either. They are kept"
            : "contact-values-kept 1 contact(s) with a value that Thunderbird has no place for: " + kind], _report);
        Assert.Contains(card, l => MeetingValue.Parse(l) is { } k && k.Id == Convert.ToInt32(key.TrimStart('A'), 16));
    }

    [Fact]
    public void An_address_as_text_is_kept_when_it_says_more_than_its_parts()
    {
        List<string> card = OutlookCard((f, pc) =>
        {
            pc.SetStringProperty(A(f, 0x8045), "Main Street 1\r\n\r\n Yard"); pc.SetStringProperty(A(f, 0x801B), "Main Street 1\r\n\r\n Yard\r\nring twice");
        });
        Assert.Contains("ADR;TYPE=work:;;Main Street 1\\n\\n Yard;;;;", card);
        Assert.Contains(card, l => MeetingValue.Parse(l) is { Id: 0x801B });
        Assert.Equal(["contact-values-kept"], Codes);
    }

    [Fact]
    public void An_address_for_letters_that_is_not_the_chosen_one_is_kept()
    {
        List<string> card = OutlookCard((f, pc) =>
        {
            pc.SetStringProperty(A(f, 0x8045), "Work Street"); pc.SetStringProperty((PropertyID)0x3A63, "Other Street");
            pc.SetInt32Property(A(f, 0x8022), 3); pc.SetStringProperty((PropertyID)0x3A15, "Work Street");
        });
        Assert.Contains(card, l => MeetingValue.Parse(l) is { Id: 0x3A15 });
        Assert.Equal(["contact-values-kept"], Codes);
    }

    [Fact]
    public void Notes_that_say_something_else_with_a_format_are_kept()
    {
        byte[] rtf = Encoding.ASCII.GetBytes("{\\rtf1\\ansi other}"), packed = [.. BitConverter.GetBytes(rtf.Length + 12), .. BitConverter.GetBytes(rtf.Length), .. "MELA"u8, 0, 0, 0, 0, .. rtf];
        List<string> Card(string plain) => OutlookCard((_, pc) => { pc.SetStringProperty((PropertyID)0x1000, plain); pc.SetBytesProperty((PropertyID)0x1009, packed); });
        Assert.Contains("NOTE:other", Card("other"));
        Assert.Empty(_report);
        Assert.Contains(Card("text"), l => MeetingValue.Parse(l) is { Id: 0x1009 });
        Assert.Equal(["contact-values-kept"], Codes);
    }

    [Fact]
    public void Texts_of_one_byte_and_very_long_ones_are_whole()
    {
        string notes = string.Concat(Enumerable.Range(0, 60_000).Select(i => $"{i} æ😀,;\r\n")).Trim();
        List<string> card = OutlookCard((_, pc) =>
        {
            pc.SetInt32Property((PropertyID)0x3FFD, 1252);
            pc.SetExternalProperty((PropertyID)0x3A16, (PropertyTypeName)0x1E, [0x42, 0xF8, 0x80]);
            pc.SetExternalProperty((PropertyID)0x1000, PropertyTypeName.PtypString, Utf16(notes));
        });
        Assert.Contains("ORG:Bø€", card);
        Assert.Equal(notes.Replace("\r\n", "\n"), Mail2Pst.Core.Contacts.VCardText.Unescape(card.Single(l => l.StartsWith("NOTE:", StringComparison.Ordinal))[5..]).Replace("\r\n", "\n"));
        Assert.Empty(_report);
    }

    [Fact]
    public void A_group_with_another_file_as_keeps_it()
    {
        Export(Pst((file, folder) => Outlook(file, folder, pc => { pc.SetStringProperty(A(file, 0x8053), "Team"); pc.SetStringProperty(A(file, 0x8005), "My team"); }, "IPM.DistList")));
        Assert.Equal(["group-values-kept 1 contact group(s) with a value that Thunderbird has no place for: file as"], _report);
    }

    [Fact]
    public void The_name_of_an_address_is_kept_also_when_it_is_another_address()
    {
        List<string> card = OutlookCard((f, pc) =>
        {
            pc.SetStringProperty(A(f, 0x8080), "b@example.com"); pc.SetStringProperty(A(f, 0x8082), "SMTP"); pc.SetStringProperty(A(f, 0x8083), "a@example.com");
            pc.SetStringProperty(A(f, 0x8092), "SMTP"); pc.SetStringProperty(A(f, 0x8093), "b@example.com");
        });
        Assert.Contains(card, l => MeetingValue.Parse(l) is { Id: 0x8080 });
        Assert.Equal(["contact-values-kept"], Codes);
    }

    [Fact]
    public void An_address_in_Exchange_that_nobody_knows_is_not_shown_as_an_e_mail_address()
    {
        List<string> card = OutlookCard((f, pc) =>
        {
            pc.SetStringProperty(PropertyID.PidTagDisplayName, "Ann");
            pc.SetStringProperty(A(f, 0x8082), "EX"); pc.SetStringProperty(A(f, 0x8083), "/o=x/cn=ann");
            pc.SetStringProperty(A(f, 0x8092), "FAX"); pc.SetStringProperty(A(f, 0x8093), "Ann@+45 1");
        });
        Assert.DoesNotContain(card, l => l.StartsWith("EMAIL", StringComparison.Ordinal));
        Assert.Equal(["contact-address-unresolved", "contact-values-internal", "contact-values-kept"], Codes);
    }

    [Fact]
    public void Files_are_kept_up_to_a_size_and_then_reported()
    {
        string pst = Pst((file, folder) =>
        {
            ContactMessage item = ContactMessage.CreateNewContact(file, folder.NodeID);
            item.PC.SetStringProperty(PropertyID.PidTagDisplayName, "Ann");
            foreach (var (name, size) in new[] { ("a;b.txt", 5), ("big.bin", 2000), ("last.bin", 995) }) new AttachmentWriter().Write(file, item, new AttachmentSpec(name, "text/plain", AttachmentContent.FromBytes(new byte[size])));
            item.SaveChanges();
            folder.AddMessage(item);
        });
        // One that does not fit takes no room from those after it.
        string book = Export(pst, 1000);
        List<string> files = Cards(book).Single().Lines.Where(l => l.StartsWith("X-CONTINUMAIL-FILE", StringComparison.Ordinal)).ToList();
        Assert.Equal(["X-CONTINUMAIL-FILE;X-NAME=a%3Bb.txt;X-TYPE=text%2Fplain:AAAAAAA=", "X-CONTINUMAIL-FILE;X-NAME=last.bin;X-TYPE=text%2Fplain:" + Convert.ToBase64String(new byte[995])], files);
        Assert.Equal(["contact-file-omitted", "contact-values-kept"], Codes);
        Assert.Contains(_report, r => r.StartsWith("contact-file-omitted 1 file(s)", StringComparison.Ordinal));
        Assert.True(Holds(pst, book, 1000));
        Assert.False(Holds(pst, book, 3000));       // the check misses a file that should be there

        Assert.True(Holds(pst, Export(pst, 3000), 3000));
        Assert.Equal(["contact-values-kept"], Codes);
    }

    private static bool Holds(string pst, string book, long mostFiles)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        try { return ContactReadback.Holds(file, file.TopOfPersonalFolders.FindChildFolder("Contacts"), null, book, null, default, mostFiles); }
        finally { file.CloseFile(); }
    }

    /// <summary>The lines are cut and joined without copies of their parts. The rule itself is short.</summary>
    [Fact]
    public void Lines_are_folded_at_75_bytes_and_joined_again()
    {
        var random = new Random(7);
        string[] signs = ["a", "=", ":", "\u00e6", "\u20ac", "\ud83d\ude00", " ", "\t", "bcdefghijklmnopqrstuvwxyz0123456789"];
        for (int run = 0; run < 300; run++)
        {
            string[] lines = Enumerable.Range(0, 3).Select(i => $"X-CONTINUMAIL-{(i == 1 ? "FILE;X-NAME=a" : "OTHER")}:" + string.Concat(Enumerable.Range(0, random.Next(60)).Select(_ => signs[random.Next(signs.Length)])) + "z").ToArray();
            var wanted = new StringBuilder("BEGIN:VCARD\r\nVERSION:4.0\r\n");
            foreach (string line in lines.Append("UID:u"))
            {
                int bytes = 0;
                foreach (Rune sign in line.EnumerateRunes())
                {
                    if (bytes + sign.Utf8SequenceLength > 75) { wanted.Append("\r\n "); bytes = 1; }
                    wanted.Append(sign); bytes += sign.Utf8SequenceLength;
                }
                wanted.Append("\r\n");
            }
            string card = VCardWriter.With("BEGIN:VCARD\r\nVERSION:4.0\r\nEND:VCARD\r\n", lines, "u");
            Assert.Equal(wanted.Append("END:VCARD\r\n").ToString(), card);
            foreach (string end in new[] { "\r\n", "\n", "\r" })
                Assert.Equal(["VERSION:4.0", .. lines, "UID:u"], VCardText.Parse(card.Replace("\r\n", end))!.Select(l => l.Raw));
            Assert.Equal(["VERSION:4.0", lines[0], lines[2], "UID:u"], VCardText.Parse(KeptValues.WithoutFiles(card))!.Select(l => l.Raw));
        }
    }

    [Fact]
    public void Other_items_are_left_out_and_a_contact_without_any_value_stays()
    {
        string book = Export(Pst((file, folder) => { Outlook(file, folder, _ => { }); Outlook(file, folder, _ => { }, "IPM.StickyNote"); Outlook(file, folder, _ => { }, "IPM.Contact.Club"); }));
        Assert.Equal(2, Cards(book).Count);
        Assert.Equal(["contact-values-kept", "item-class-unsupported"], Codes);
    }

    [Fact]
    public void A_UID_stays_the_same_and_no_two_are_alike()
    {
        string pst = Pst((file, folder) =>
        {
            var w = new ContactWriter();
            foreach (string? uid in new[] { "one", "one", null, null, "bad\nuid" }) w.WriteContact(file, folder, new() { DisplayName = "A", Uid = uid });
        });
        string[] first = Cards(Export(pst)).Select(c => c.Uid).ToArray();
        Assert.Equal("one", first[0]);
        Assert.Equal(5, first.Distinct().Count());
        Assert.Equal(first, Cards(Export(pst)).Select(c => c.Uid));
    }

    // ---- (c) Groups ----

    private static byte[] Join(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
    private static byte[] Wrap(byte kind, byte[] entry) => Join(new byte[4], Convert.FromHexString("C091ADD3519DCF11A4A900AA0047FAA4"), [kind], entry);
    private static byte[] List(params byte[][] values)
    {
        int at = 4 + 4 * values.Length;
        return Join([BitConverter.GetBytes(values.Length), .. values.Select(v => { byte[] o = BitConverter.GetBytes(at); at += v.Length; return o; }), .. values]);
    }
    private static byte[] Entry(PSTFile file, MessageObject item) => Join(new byte[4], PSTNode.GetPSTNode(file, new NodeID(0x21)).PC.GetBytesProperty(PropertyID.PidTagRecordKey), BitConverter.GetBytes(item.NodeID.Value));
    private static byte[] Address(string name, string address) => ReplyRecipientEntries.BuildOneOffEntryId(name, address);

    private static ContactMessage Group(PSTFile file, PSTFolder folder, string name, (byte[] Entry, byte[] OneOff)[] members, int? checksum = null, bool stream = false) => Outlook(file, folder, pc =>
    {
        pc.SetStringProperty(A(file, 0x8053), name);
        byte[][] entries = members.Select(m => m.Entry).ToArray();
        if (stream)
        {
            byte[] Size(byte[] b) => BitConverter.GetBytes(b.Length);
            pc.SetBytesProperty(A(file, 0x8064), Join([[1, 0, 0, 0], new byte[8], BitConverter.GetBytes(members.Length), new byte[12], .. members.SelectMany(m => new[] { Size(m.Entry), m.Entry, Size(m.OneOff), m.OneOff, new byte[4] }), new byte[8]]));
            entries = [];
        }
        pc.SetExternalProperty(A(file, 0x8055), (PropertyTypeName)0x1102, List(entries));
        pc.SetExternalProperty(A(file, 0x8054), (PropertyTypeName)0x1102, List(stream ? [] : members.Select(m => m.OneOff).ToArray()));
        pc.SetInt32Property(A(file, 0x804C), checksum ?? ContactWriter.Checksum(entries));
    }, "IPM.DistList");

    private static string[] Members(string book, string list) => Query(book, $"SELECT p.value FROM lists l JOIN list_cards c ON c.list = l.uid JOIN properties p ON p.card = c.card AND p.name = 'DisplayName' WHERE l.name = '{list}' ORDER BY c.rowid").Select(r => r[0]).ToArray();

    private static ContactMessage Contact(PSTFile file, PSTFolder folder, string name, params string[] mails) => Outlook(file, folder, pc =>
    {
        pc.SetStringProperty(PropertyID.PidTagDisplayName, name);
        for (int i = 0; i < mails.Length; i++) { pc.SetStringProperty(A(file, 0x8082 + 16 * i), "SMTP"); pc.SetStringProperty(A(file, 0x8083 + 16 * i), mails[i]); }
    });

    [Fact]
    public void A_group_of_the_import_comes_back()
    {
        ContactRecord ann = new() { DisplayName = "Ann", Emails = { "a@example.com" } }, bo = new() { DisplayName = "Bo" };
        var group = new ContactGroup { Name = "Team; one", Nickname = "crew", Description = "a\r\nb", Uid = "g1" };
        group.Members.AddRange([bo, ann]);
        string book = Export(Pst((file, folder) => { var w = new ContactWriter(); w.WriteContact(file, folder, ann); w.WriteContact(file, folder, bo); w.WriteGroup(file, folder, group); }));
        Assert.Equal(["g1", "Team, one", "crew", "a b"], Query(book, "SELECT * FROM lists").Single());      // else Thunderbird would not find the list
        Assert.Equal(["Bo", "Ann"], Members(book, "Team, one"));
        Assert.Equal(2, Cards(book).Count);
        Assert.Equal(["group-name-changed", "group-notes-changed"], Codes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_kind_of_member_is_in_the_list_in_its_order(bool stream)
    {
        string book = Export(Pst((file, folder) =>
        {
            ContactMessage ann = Contact(file, folder, "Ann", "a@example.com", "second@example.com");
            ContactMessage inner = Group(file, folder, "Inner", [(Wrap(0xB5, Address("Cy", "c@example.com")), Address("Cy", "c@example.com"))]);
            byte[] Bare(string n) => Address(n, n.ToLowerInvariant() + "@example.com");
            Group(file, folder, "Outer", [
                (Bare("Zoe"), Bare("Zoe")), (Wrap(0xC3, Entry(file, ann)), Address("Ann", "a@example.com")), (Wrap(0xD3, Entry(file, ann)), Address("Ann 2", "second@example.com")),
                (Wrap(0xB4, Entry(file, inner)), Address("Inner", "")), (Wrap(0xC3, Entry(file, ann)), Address("Ann", "a@example.com"))], stream: stream);
        }));
        Assert.Equal(["Zoe", "Ann", "Ann 2", "Inner"], Members(book, "Outer"));
        Assert.Equal(["Cy"], Members(book, "Inner"));
        Assert.Equal(5, Cards(book).Count);
        Assert.Equal("", string.Join("\n", _report.Where(r => r.Contains("-kept"))));
        Assert.Equal(["group-link-card", "group-member-own-card", "group-member-twice"], Codes);
    }

    /// <summary>A card of its own has everything that the group says about a member. When the group has no address that can be written to, something is missing.</summary>
    [Theory]
    [InlineData("SMTP", "zoe@example.com", "group-member-own-card Destination")]
    [InlineData("FAX", "Zoe@+45 1", "group-member-own-card Destination,group-member-unresolved Converter")]
    [InlineData("EX", "/o=X/ou=Y/cn=Recipients/cn=zoe", "group-member-own-card Destination,group-member-unresolved Converter")]
    public void A_member_that_is_no_contact_gets_a_card_with_all_of_it(string type, string address, string said)
    {
        byte[] zoe = [0, 0, 0, 0, .. Convert.FromHexString("812B1FA4BEA310199D6E00DD010F5402"), 0, 0, 1, 0x80, .. Encoding.Unicode.GetBytes($"Zoe\0{type}\0{address}\0")];
        string book = Export(Pst((file, folder) => Group(file, folder, "G", [(zoe, zoe)])));
        Assert.Equal(["Zoe"], Members(book, "G"));
        Assert.Equal(type == "SMTP", Assert.Single(Cards(book)).Lines.Exists(l => l.StartsWith("EMAIL") && l.EndsWith(":" + address)));
        Assert.Equal(said, string.Join(",", _origins.Where(o => o.StartsWith("group-member")).Distinct().Order(StringComparer.Ordinal)));
    }

    [Fact]
    public void With_a_wrong_checksum_the_addresses_count()
    {
        string book = Export(Pst((file, folder) => Group(file, folder, "G", [(Wrap(0xB5, Address("Old", "o@example.com")), Address("New", "n@example.com"))], checksum: 5)));
        Assert.Equal(["New"], Members(book, "G"));
        Assert.Contains("group-checksum-mismatch", Codes);
    }

    [Fact]
    public void Groups_that_hold_each_other_come_to_an_end()
    {
        string book = Export(Pst((file, folder) =>
        {
            ContactMessage a = Outlook(file, folder, _ => { }, "IPM.DistList"), b = Group(file, folder, "B", [(Wrap(0xB4, Entry(file, a)), Address("A", "")), (Wrap(0xB5, Address("Cy", "c@example.com")), Address("Cy", "c@example.com"))]);
            a.PC.SetStringProperty(A(file, 0x8053), "A");
            byte[] entry = Wrap(0xB4, Entry(file, b));
            a.PC.SetExternalProperty(A(file, 0x8055), (PropertyTypeName)0x1102, List(entry));
            a.SaveChanges();
        }));
        Assert.Equal(["B"], Members(book, "A"));
        Assert.Equal(["A", "Cy"], Members(book, "B"));
        Assert.Equal(["group-link-card", "group-member-own-card"], Codes);
    }

    [Theory]
    [InlineData("www.example.com", true)]
    [InlineData("http://", true)]
    [InlineData("https://www.example.com", false)]
    [InlineData("file://server/ann.html", false)]
    public void A_web_page_that_Thunderbird_does_not_show_is_said(string page, bool said)
    {
        List<string> card = OutlookCard((file, pc) => pc.SetStringProperty((PropertyID)0x3A50, page));
        Assert.Contains($"URL;TYPE=home:{page}", card);
        Assert.Equal(said, _report.Contains("contact-values-not-shown 1 contact(s) with a value that is in the card, but that Thunderbird does not show: web page without http:// or https://"));
    }

    [Fact]
    public void A_company_with_a_semicolon_stays_one_after_Thunderbird_saved_the_card()
    {
        // When there is only one part, Thunderbird writes the semicolon in it as the one between two parts.
        List<string> card = OutlookCard((file, pc) => pc.SetStringProperty(PropertyID.PidTagCompanyName, "Lee; Sons"));
        Assert.Contains("ORG:Lee\\; Sons;", card);
    }

    [Fact]
    public void A_damaged_item_costs_only_itself()
    {
        string book = Export(Pst((file, folder) =>
        {
            Outlook(file, folder, pc => { pc.SetStringProperty(A(file, 0x8053), "Bad"); pc.SetExternalProperty(A(file, 0x8055), (PropertyTypeName)0x1102, [9, 0, 0, 0, 1]); }, "IPM.DistList");
            Contact(file, folder, "Ann", "a@example.com");
        }));
        Assert.Single(Cards(book));
        Assert.Equal(["contact-group-unreadable"], Codes);
        book = Export(Pst((file, folder) =>
        {
            Outlook(file, folder, pc => { pc.SetStringProperty(PropertyID.PidTagDisplayName, "Bad"); pc.SetExternalProperty((PropertyID)0x3A70, (PropertyTypeName)0x1102, [9, 0, 0, 0, 1]); });
            Contact(file, folder, "Ann", "a@example.com");
        }));
        Assert.Contains("FN:Ann", Assert.Single(Cards(book)).Lines);
        Assert.Equal(["contact-unreadable"], Codes);
    }

    [Fact]
    public void The_preferences_name_the_book()
    {
        Assert.Equal(["user_pref(\"ldap_2.servers.b1.description\", \"A \\\"b\\\"\");", "user_pref(\"ldap_2.servers.b1.dirType\", 101);", "user_pref(\"ldap_2.servers.b1.filename\", \"abook-1.sqlite\");"], ContactExport.Preferences("b1", "A \"b\"", "abook-1.sqlite"));
        Assert.Throws<ArgumentException>(() => ContactExport.Preferences("pab", "x", "a.sqlite").ToList());
        Assert.Throws<ArgumentException>(() => ContactExport.Preferences("b", "x", "a b.sqlite").ToList());
    }
}
