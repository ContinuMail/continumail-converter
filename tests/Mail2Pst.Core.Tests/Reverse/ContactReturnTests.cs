// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Contacts;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse.Items;
using Mail2Pst.Core.Writing;
using Microsoft.Data.Sqlite;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

/// <summary>From Outlook to an address book of Thunderbird and back to Outlook, with and without a change in Thunderbird.</summary>
public sealed partial class ContactReturnTests : IDisposable
{
    private readonly List<string> _lost = [];
    private readonly string _dir = Directory.CreateTempSubdirectory("m2p-return-").FullName;
    private readonly List<ForwardWarning> _said = [];
    public void Dispose() => Directory.Delete(_dir, true);

    // Made anew for every item: keys, sizes, and where it is.
    private static readonly HashSet<string> Made = ["0071", "300B", "0E07", "0E08", "0E13", "0E20", "3008", "6604", "67F2", "67F3", "S:ContinuMailUid"];

    // ---- Tools ----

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

    private static PropertyID Id(PSTFile file, string key) => key[0] is 'A' or 'C' && key.Length == 5
        ? file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)Convert.ToInt32(key[1..], 16), key[0] == 'A' ? PropertySetGuid.PSETID_Address : PropertySetGuid.PSETID_Common))
        : key.StartsWith("S:", StringComparison.Ordinal) ? (PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, key[2..]) : (PropertyID)Convert.ToInt32(key, 16);

    private static void Set(PSTFile file, PropertyContext pc, params (string Key, object Value)[] values)
    {
        foreach (var (key, value) in values)
        {
            PropertyID id = Id(file, key);
            switch (value)
            {
                case string text: pc.SetExternalProperty(id, PropertyTypeName.PtypString, Encoding.Unicode.GetBytes(text)); break;
                case char[] odd: pc.SetExternalProperty(id, PropertyTypeName.PtypString, System.Runtime.InteropServices.MemoryMarshal.AsBytes(odd.AsSpan()).ToArray()); break;
                case int number: pc.SetInt32Property(id, number); break;
                case bool yes: pc.SetBooleanProperty(id, yes); break;
                case DateTime time: pc.SetDateTimeProperty(id, time); break;
                case byte[] data: pc.SetBytesProperty(id, data); break;
                case int[] numbers: pc.SetExternalProperty(id, (PropertyTypeName)0x1003, numbers.SelectMany(BitConverter.GetBytes).ToArray()); break;
                case string[] texts: pc.SetMultiStringProperty(id, texts); break;
            }
        }
    }

    private static ContactMessage Item(PSTFile file, PSTFolder folder, string kind, params (string Key, object Value)[] values)
    {
        ContactMessage item = ContactMessage.CreateNewContact(file, folder.NodeID);
        item.PC.SetStringProperty(PropertyID.PidTagMessageClass, kind);
        Set(file, item.PC, [("1080", 512), .. values]);
        item.SaveChanges();
        folder.AddMessage(item);
        return item;
    }
    private string Contact(params (string Key, object Value)[] values) => Pst((f, folder) => Item(f, folder, "IPM.Contact", values));

    private string Export(string pst)
    {
        string book = Path.Combine(_dir, $"{Guid.NewGuid():N}.sqlite");
        var file = new PSTFile(pst, FileAccess.Read);
        try { ContactExport.Write(file, file.TopOfPersonalFolders.FindChildFolder("Contacts"), book, (code, _, _, _) => _lost.Add(code), null, new HashSet<string>()); }
        finally { file.CloseFile(); }
        return book;
    }

    /// <summary>The import, with the same reader and the same writer.</summary>
    private string Import(string book)
    {
        _said.Clear();
        List<ContactReadResult> results = new SqliteAddressBookReader().Read(new AddressBook { Path = book, DisplayName = "b" }).ToList();
        Assert.All(results, r => Assert.True(r.Success, r.Error));
        foreach (ContactReadResult r in results) _said.AddRange(r.Warnings.Classified());
        PlannedContact[] plan = [.. results.Where(r => r.Contact is not null).Select(r => new PlannedContact { TargetFolderPath = ["Contacts"], Contact = r.Contact! }), .. results.Where(r => r.Group is not null).Select(r => new PlannedContact { TargetFolderPath = ["Contacts"], Group = r.Group })];
        var writer = new PstWriter(); var report = new ConversionReport();
        string pst = Assert.Single(writer.WritePlan(new PstOutputPlan { Name = $"{Guid.NewGuid():N}", ToDoBar = true }, [], plan, [], [], [], [], [], _dir, report));
        // The check that every conversion makes of its own result
        PstReadback.Compare([pst], writer.Expected, report, default, writer.ExpectedCategories, true, writer.ExpectedViews);
        Assert.Empty(report.Issues);
        return pst;
    }

    /// <summary>Every stored value of each item, as bytes, and its files.</summary>
    private static List<SortedDictionary<string, string>> Values(string pst)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            PSTFolder folder = file.TopOfPersonalFolders.FindChildFolder("Contacts");
            file.NameToIDMap.GetIDFromName(new PropertyName("x", Guid.Empty));
            var names = file.NameToIDMap.m_map.ToDictionary(n => (ushort)n.Value, n => n.Key.PropertySetGuid == PropertySetGuid.PS_PUBLIC_STRINGS ? "S:" + n.Key.PropertyStringName
                : (n.Key.PropertySetGuid == PropertySetGuid.PSETID_Address ? "A" : n.Key.PropertySetGuid == PropertySetGuid.PSETID_Common ? "C" : n.Key.PropertySetGuid + ":") + (n.Key.IsStringIdentifier ? n.Key.PropertyStringName : ((uint)n.Key.PropertyLongID).ToString("X4")));
            var found = new List<SortedDictionary<string, string>>();
            for (int i = 0; i < folder.MessageCount; i++)
            {
                MessageObject item = folder.GetMessage(i);
                var all = new SortedDictionary<string, string>(StringComparer.Ordinal);
                foreach (PropertyContextRecord r in item.PC.GetAllProperties())
                {
                    string key = (ushort)r.wPropId >= 0x8000 ? names[(ushort)r.wPropId] : ((ushort)r.wPropId).ToString("X4");
                    if (Made.Contains(key)) continue;
                    all[key] = $"{(int)r.wPropType:X4} " + (r.wPropType is PropertyTypeName.PtypInteger32 or PropertyTypeName.PtypBoolean or PropertyTypeName.PtypInteger16 ? r.dwValueHnid.ToString() : Convert.ToHexString(item.PC.GetExternalRecordData(r) ?? []));
                }
                for (int n = 0; n < item.AttachmentCount; n++)
                {
                    PropertyContext a = item.GetAttachmentObject(n).PC;
                    all[$"file {n}"] = $"{a.GetStringProperty(PropertyID.PidTagAttachLongFilename)} {a.GetStringProperty(PropertyID.PidTagAttachMimeTag)} {a.GetDateTimeProperty(PropertyID.PidTagCreationTime):s} {a.GetDateTimeProperty(PropertyID.PidTagLastModificationTime):s} {Convert.ToHexString(a.GetBytesProperty(PropertyID.PidTagAttachData))}";
                }
                found.Add(all);
            }
            return found;
        }
        finally { file.CloseFile(); }
    }

    private static string Text(SortedDictionary<string, string> item, string key) => item.TryGetValue(key, out string? v) ? Encoding.Unicode.GetString(Convert.FromHexString(v[5..])) : "";
    private static string Same(string pst) => string.Join("\n---\n", Values(pst).Select(i => string.Join("\n", i.Select(v => $"{v.Key}={v.Value}"))));

    private static void Run(string book, string sql, params string[] values)
    {
        using var db = new SqliteConnection($"Data Source={book};Pooling=False");
        db.Open();
        using SqliteCommand command = db.CreateCommand();
        command.CommandText = sql;
        for (int i = 0; i < values.Length; i++) command.Parameters.AddWithValue($"${i}", values[i]);
        command.ExecuteNonQuery();
    }
    private static List<string> Column(string book, string sql)
    {
        using var db = new SqliteConnection($"Data Source={book};Mode=ReadOnly;Pooling=False");
        db.Open();
        using SqliteCommand command = db.CreateCommand();
        command.CommandText = sql;
        using SqliteDataReader r = command.ExecuteReader();
        var all = new List<string>();
        while (r.Read()) all.Add(r.GetString(0));
        return all;
    }

    /// <summary>The user changes a line of the only card in Thunderbird.</summary>
    private static void Edit(string book, string pattern, string with)
    {
        string card = Column(book, "SELECT value FROM properties WHERE name='_vCard'").Single().Replace("\r\n ", ""), changed = Regex.Replace(card, pattern, with, RegexOptions.Multiline);
        Assert.NotEqual(card, changed);
        Run(book, "UPDATE properties SET value=$0 WHERE name='_vCard'", changed);
    }

    private static byte[] Rtf(string text) => [.. BitConverter.GetBytes(text.Length + 12), .. BitConverter.GetBytes(text.Length), .. "MELA"u8, 0, 0, 0, 0, .. Encoding.ASCII.GetBytes(text)];
    private static readonly (string, object)[] Bo =
    [
        ("3001", "Dr. Bo Berg"), ("3A45", "Dr."), ("3A06", "Bo"), ("3A11", "Berg"), ("0037", "\u0001\u0001Bo Berg"), ("0070", "Bo"), ("3A0A", "B.B."), ("A8005", "Berg, Bo"), ("A8006", 0x8017), ("3A16", "Example"),
        ("A8080", "Bo Berg (bo@example.com)"), ("A8082", "SMTP"), ("A8083", "bo@example.com"), ("A8084", "bo@example.com"), ("A8085", ReplyRecipientEntries.BuildOneOffEntryId("Bo Berg (bo@example.com)", "bo@example.com")),
        ("A8028", new[] { 0 }), ("A8029", 1), ("3A08", "+45 1"), ("3A24", "+45 51"), ("A80C2", "FAX"), ("A80C3", "Bo Berg@+45 51"), ("A80C4", "Bo Berg"),
        ("3A5D", "Home Street 1"), ("3A59", "Aarhus"), ("3A5A", "Denmark"), ("A801A", "Home Street 1\r\nAarhus"), ("A80DA", "DK"),
        ("3A42", new DateTime(1980, 2, 28, 23, 0, 0, DateTimeKind.Utc)), ("A80DE", new DateTime(1980, 2, 29, 0, 0, 0, DateTimeKind.Utc)),
        ("1009", Rtf("{\\rtf1\\ansi {\\b Line} 1\\par }")), ("3FD9", "Line 1"), ("0042", "Unknown"), ("0C1D", "UNKNOWN:UNKNOWN\0"u8.ToArray()), ("0002", true), ("1080", 512), ("3FF1", 2057),
        ("0E06", new DateTime(2026, 12, 26, 11, 0, 0, DateTimeKind.Utc)), ("3007", new DateTime(2026, 12, 25, 11, 0, 0, DateTimeKind.Utc)),
        ("3A19", "Room 5"), ("3A43", "Chess"), ("3A47", "Kim"), ("0036", 2), ("C8506", true), ("1090", 2), ("0E2B", 9), ("C8503", true), ("3FDE", 20127), ("0026", 1), ("S:Own", "mine"), ("S:Keywords", new[] { "Red", "red" }), ("3A58", new[] { " Ida " }),
    ];

    // ---- Nobody changed it ----

    [Fact]
    public void A_contact_comes_back_with_every_value()
    {
        string pst = Contact(Bo), back = Import(Export(pst));
        Assert.Equal(Same(pst), Same(back));
        Assert.Empty(_said);
        Assert.Equal(Same(pst), Same(Import(Export(back))));      // and once more
    }

    public static TheoryData<string, (string, object)[]> Odd => new()
    {
        { "only hobbies", [("3A43", "Chess")] },
        { "only the second address", [("3001", "A"), ("A8092", "SMTP"), ("A8093", "b@example.com"), ("A8028", new[] { 1 }), ("A8029", 2)] },
        { "Exchange", [("3001", "A"), ("A8082", "EX"), ("A8083", "/o=Example/ou=Group/cn=Recipients/cn=a"), ("A8084", "a@example.com")] },
        { "half a character", [("3001", new[] { 'A', '\uD800', 'b' }), ("3A08", "1\u00012")] },
        { "a form of its own", [("001A", "IPM.Contact.Club"), ("3001", "A")] },
        { "no address for letters", [("3001", "A"), ("3A5D", "Street 1"), ("A8022", 0)] },
        { "another address for letters", [("3001", "A"), ("3A5D", "Street 1"), ("A8045", "Work 2"), ("A8022", 1), ("3A15", "Street 1"), ("3A29", "Street 1")] },
        { "how the name is read", [("3001", "A"), ("3A06", "A"), ("A802C", "an")] },
        { "only the plain day", [("3001", "A"), ("A80DF", new DateTime(1980, 2, 29, 0, 0, 0, DateTimeKind.Utc))] },
        { "a day without a year", [("3001", "A"), ("A80DE", new DateTime(1604, 2, 29, 0, 0, 0, DateTimeKind.Utc))] },
        { "only the second phone", [("3001", "A"), ("3A1B", "2")] },
        { "only a third phone of the import", [("3001", "A"), ("S:ContinuMailUid", "u"), ("S:Thunderbird: Business phone 3", "3"), ("C8540", UserFieldWriter.Definition(["Thunderbird: Business phone 3"]))] },
        { "one page", [("3001", "A"), ("3A51", "https://example.com")] },
        { "two days", [("3001", "A"), ("3A42", new DateTime(1980, 2, 20, 23, 0, 0, DateTimeKind.Utc)), ("A80DE", new DateTime(1980, 2, 29, 0, 0, 0, DateTimeKind.Utc))] },
        { "no birthday", [("3001", "A"), ("3A42", new DateTime(4501, 1, 1, 0, 0, 0, DateTimeKind.Utc))] },
        { "a further address of the import, and another field with the same text", [("3001", "Ann"), ("A8093", "a@example.com"), ("A8092", "SMTP"), ("S:Thunderbird: E-mail 4", "b"), ("A802C", "b")] },
        { "a second number that is the other one too", [("3001", "Ann"), ("3A1B", "1"), ("3A1F", "2"), ("S:Thunderbird: Business phone 3", "2")] },
        { "blanks around it", [("3001", " A "), ("3A19", " "), ("1000", "one\n two \r\n")] },
    };

    [Theory]
    [MemberData(nameof(Odd))]
    public void An_odd_one_comes_back_as_well(string what, (string, object)[] values)
    {
        string pst = Contact(values), back = Import(Export(pst));
        Assert.True(Values(pst)[0].Where(v => !Blank(v.Value)).SequenceEqual(Values(back)[0].Where(v => !Blank(v.Value))), $"{what}\n{Same(pst)}\n--- and back\n{Same(back)}");
        Assert.Empty(_said);
        static bool Blank(string value) => value.Length == 5 || value is "0003 0" or "000B 0" || value.StartsWith("001F ", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(Encoding.Unicode.GetString(Convert.FromHexString(value[5..]))) || value == "0040 0040DDA35745B30C";
    }

    /// <summary>The text for an envelope, which other programs write beside an address.</summary>
    [Theory]
    [InlineData("ADR;TYPE=home;LABEL=\"Main St 1, Town\":;;Main St 1;Town;;1000;Denmark")]
    [InlineData("ADR;LABEL=\"Ann Bo\\nMain St 1\\n1000 Town\";TYPE=work:;;Main St 1;Town;;1000;Denmark")]
    [InlineData("ADR;TYPE=work;LABEL=Main St 1:;Flat 2;Main St 1;Town;;1000;Denmark")]
    [InlineData("ADR;LABEL=\"Main St 1^nTown\":;;Main St 1;Town;;;")]
    [InlineData("ADR;TYPE=\"home\";LABEL=\"Main St 1\":;;Main St 1;Town;;;")]
    [InlineData("ADR;TYPE=\"work,pref\";LABEL=\"Main St 1\":;;Main St 1;Town;;;")]
    public void The_label_of_an_address_comes_back(string line)
    {
        string first = Export(Contact(("3001", "Ann Bo")));
        Run(first, "UPDATE properties SET value=$0 WHERE name='_vCard'", "BEGIN:VCARD\r\nVERSION:4.0\r\nFN:Ann Bo\r\n" + line + "\r\nEND:VCARD\r\n");
        string pst = Import(first), book = Export(pst);
        Assert.Empty(_lost);
        Assert.Contains("Main St 1", Card(book));
        Assert.True(Holds(pst, book), Card(book));
        static string Again(string values) => Regex.Replace(values, "(?m)^(3007|S:Thunderbird: Address details)=.*$", "");     // when it was made, and quotes that say nothing
        Assert.Equal(Again(Same(pst)), Again(Same(Import(book))));
    }

    [Fact]
    public void Another_label_or_address_is_still_found()
    {
        const string Line = "ADR;LABEL=\"Main St 1\":;;Main \"A\" 1;Town;;;";
        static string Form(string value) => ContactAccount.Field(ContactValues.Field + "Address details", value);
        Assert.Equal(Form(Line), Form(Line.Replace("\"Main St 1\"", "Main St 1")));
        Assert.All([Line.Replace("St 1\"", "St 2\""), Line.Replace("\"A\"", "A"), Line.Replace("LABEL", "TYPE"), "ADR;LABEL=\"a;b\":;", "ADR;LABEL=\"a,b\":;"], other => Assert.NotEqual(Form(Line), Form(other)));
        Assert.NotEqual(Form("ADR;LABEL=\"a;TYPE=b\":;"), Form("ADR;LABEL=a;TYPE=b:;"));
        Assert.NotEqual(Form("NOTE:x;a=\"b\":c"), Form("NOTE:x;a=b:c"));
    }

    [Fact]
    public void An_attached_file_and_a_field_of_Outlook_come_back()
    {
        byte[] definition = UserFieldWriter.Definition(["Shoe size"]);
        string pst = Pst((f, folder) =>
        {
            ContactMessage item = ContactMessage.CreateNewContact(f, folder.NodeID);
            Set(f, item.PC, ("1080", 512), ("3001", "A"), ("S:Shoe size", "43"), ("C8540", definition));
            new AttachmentWriter().Write(f, item, new AttachmentSpec("a;b æ.bin", "application/x-own", AttachmentContent.FromBytes([1, 2, 3])) { Created = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc), Modified = new DateTime(2021, 1, 2, 3, 4, 5, DateTimeKind.Utc) });
            item.SaveChanges();
            folder.AddMessage(item);
        });
        string book = Export(pst);
        Assert.Equal(Same(pst), Same(Import(book)));
        Assert.Empty(_said);
        Edit(book, "^X-CONTINUMAIL-(VALUE|SEAL|FILE)(.*?):", "x-continumail-$1$2;VALUE=unknown:");       // another program can write a line that way
        Assert.Equal(Same(pst), Same(Import(book)));
        // A field that the import adds stands beside it
        Edit(book, "^END:VCARD", "X-NEW:x\r\nEND:VCARD");
        SortedDictionary<string, string> back = Values(Import(book)).Single();
        Assert.Equal(["Shoe size", "Thunderbird: X-NEW"], ItemReadback.FieldNames(Convert.FromHexString(back["C8540"][5..])));
        Assert.Equal("43", Text(back, "S:Shoe size"));
        Assert.Equal("x", Text(back, "S:Thunderbird: X-NEW"));
        Assert.Equal(["values-in-user-fields"], _said.Select(w => w.Code));
    }

    // ---- Somebody changed it in Thunderbird ----

    [Theory]
    [InlineData("^TEL;VALUE=TEXT;TYPE=work:.*$", "TEL;VALUE=TEXT;TYPE=work:+45 2", "3A08", "+45 2", "", "3A19 A8005 A80C3 1009 A80DA A8080 3A42")]
    [InlineData("^N:.*$", "N:Holm;Bo;;Dr.;", "3A11", "Holm", "A8005 0037 A8080 A80C3", "3A19 3A43 3A47 1009 A80DA 3A42 S:Own")]
    [InlineData("^EMAIL.*$", "EMAIL;PREF=1:new@example.com", "A8083", "new@example.com", "A8080 A8085", "3A19 A8005 1009")]
    [InlineData("^NOTE:.*$", "NOTE:New", "1000", "New", "1009 3FD9", "3A19 A8005 A8080")]
    [InlineData("^ADR;TYPE=home.*$", "ADR;TYPE=home:;;New Street;Aarhus;;;Sweden", "3A5D", "New Street", "A801A A80DA", "3A19 A8005 A8080 1009")]
    [InlineData("^TEL;VALUE=TEXT;TYPE=work,fax:.*$", "TEL;VALUE=TEXT;TYPE=work,fax:9", "3A24", "9", "A80C3", "3A19 A8005 A8080 1009")]
    [InlineData("^BDAY.*$", "BDAY;VALUE=DATE:19810301", "3A42", null, "3A42 A80DE", "3A19 A8005 A8080 1009")]
    [InlineData("^CATEGORIES.*$", "CATEGORIES:Blue", "S:Keywords", null, "S:Keywords", "3A19 A8005 A8080 1009 3A58")]
    public void A_change_in_Thunderbird_wins_and_the_other_values_stay(string line, string with, string key, string? value, string gone, string stay)
    {
        string pst = Contact(Bo), book = Export(pst);
        Edit(book, line, with);
        SortedDictionary<string, string> before = Values(pst).Single(), after = Values(Import(book)).Single();
        if (value is not null) Assert.Equal(value, Text(after, key));
        foreach (string k in gone.Split(' ', StringSplitOptions.RemoveEmptyEntries)) Assert.NotEqual(before[k], after.GetValueOrDefault(k));
        foreach (string k in stay.Split(' ')) Assert.Equal(before[k], after.GetValueOrDefault(k));
    }

    /// <summary>A program that does not know Outlook reads the standard line, and what it writes there wins.</summary>
    [Fact]
    public void Hobbies_are_a_line_of_the_card()
    {
        string book = Export(Contact(Bo));
        Edit(book, "^HOBBY:Chess", "HOBBY:Golf");
        Assert.Equal("Golf", Text(Values(Import(book)).Single(), "3A43"));
        Edit(book, "^HOBBY:.*\r\n", "");
        Assert.False(Values(Import(book)).Single().ContainsKey("3A43"));
    }

    [Theory]
    [InlineData("3A1B", "TEL;VALUE=TEXT;TYPE=work:9")]
    [InlineData("S:Thunderbird: Business phone 3", "NOTE:x")]
    [InlineData("S:Thunderbird: Business phone 3", "TEL;VALUE=TEXT;TYPE=work:9")]
    public void Nothing_is_lost_when_a_new_value_takes_a_place(string key, string line)
    {
        string book = Export(Contact(("3001", "A"), (key, "1")));
        Edit(book, "^FN:A", "FN:A\r\n" + line);
        SortedDictionary<string, string> back = Values(Import(book)).Single();
        foreach (string value in new[] { "1", line.Split(':')[1] }) Assert.Contains(back.Keys, k => back[k].StartsWith("001F ", StringComparison.Ordinal) && Text(back, k) == value);
    }

    [Fact]
    public void What_is_not_used_is_reported_by_its_kind()
    {
        string book = Export(Contact(Bo));
        Edit(book, "^NOTE:.*$", "NOTE:New");
        Import(book);
        Assert.Equal("contact-values-outdated", string.Join("\n", _said.Select(w => w.Code)));
        ForwardWarning said = _said[0];
        Assert.Equal(("contact-values-outdated", IssueOrigin.Notice), (said.Code, said.Origin));
        Assert.EndsWith(": formatted notes", said.Message);       // and nothing about the preview, which follows from the note
        Assert.DoesNotContain("Bo", said.Message);
    }

    // Two values that Thunderbird has a place for, although no vCard property has their name
    private string Office(params (string Key, object Value)[] more) => Contact([("3001", "Ann"), ("3A08", "1"), ("3A19", "Room 4"), .. more]);
    private static string Card(string book) => Column(book, "SELECT value FROM properties WHERE name='_vCard'").Single().Replace("\r\n ", "");

    [Fact]
    public void The_office_is_a_line_of_the_work_address()
    {
        string pst = Office(("A8045", "Main St 1"), ("A8046", "Town"), ("A801B", "Main St 1\r\nTown")), book = Export(pst);
        Assert.Contains("ADR;TYPE=work:;Room 4;Main St 1;Town;;;\r\n", Card(book));
        Assert.Equal(Same(pst), Same(Import(book)));
        // The form of Thunderbird puts it below the street, also when somebody changed something else (adr.mjs, 162).
        Edit(book, "^ADR.*$", "ADR;TYPE=work:;;Main St 1,Room 4;Town;;;");
        Assert.Equal(Same(pst), Same(Import(book)));
        Assert.Empty(_said);
        Edit(book, "^ADR.*$", "ADR;TYPE=work:;;New St 1,Room 4;Town;;;");
        SortedDictionary<string, string> back = Values(Import(book)).Single();
        Assert.Equal(("New St 1\r\nRoom 4", false), (Text(back, "A8045"), back.ContainsKey("3A19")));
        Assert.Contains(_said, w => w.Code == "contact-values-outdated" && w.Message.Contains("office"));

        pst = Office();
        Assert.Contains("ADR;TYPE=work:;Room 4;;;;;\r\n", Card(book = Export(pst)));
        Assert.Equal(Same(pst), Same(Import(book)));
        pst = Office(("A801B", "Main St 1\r\nTown"));       // the address is only a text
        Assert.Equal(Same(pst), Same(Import(Export(pst))));
    }

    [Fact]
    public void What_the_form_of_Thunderbird_writes_in_another_way_comes_back()
    {
        // adr.mjs, org.mjs and nickname.mjs of 162 do this to every card that somebody opens for a change and saves
        string pst = Office(("3A4F", "Bo, Bobby"), ("3A16", "Example"), ("3A18", "Sales; North"), ("A8045", "Main St 1\r\nFloor 2"), ("A8046", "Town"), ("A804A", "PB 9"), ("3A5D", "Home St 1"), ("3A5E", "7")), book = Export(pst);
        void Form(string street, string town) => Edit(book, "^ADR;TYPE=work.*$", $"ADR;TYPE=work:;;PB 9,{street},Floor 2,Room 4;{town};;;");
        Edit(book, "^NICKNAME.*$", "NICKNAME:Bo\\,Bobby");
        Edit(book, "^ORG.*$", "ORG:Example;Sales\\, North");
        Edit(book, "^ADR;TYPE=home.*$", "ADR;TYPE=home:;;7,Home St 1;;;;");
        Form("Main St 1", "Town");
        Assert.Equal(Same(pst), Same(Import(book)));
        Assert.Empty(_said);
        // Another town, and the parts of the street are still the same
        Form("Main St 1", "City");
        SortedDictionary<string, string> back = Values(Import(book)).Single();
        Assert.Equal(("PB 9", "Main St 1\r\nFloor 2", "City", "Room 4"), (Text(back, "A804A"), Text(back, "A8045"), Text(back, "A8046"), Text(back, "3A19")));
        // Another street, and nobody can say what is what
        Form("New St 1", "Town");
        back = Values(Import(book)).Single();
        Assert.Equal(("", "PB 9\r\nNew St 1\r\nFloor 2\r\nRoom 4", ""), (Text(back, "A804A"), Text(back, "A8045"), Text(back, "3A19")));
        Assert.Equal(("7", "Home St 1", "Bo, Bobby"), (Text(back, "3A5E"), Text(back, "3A5D"), Text(back, "3A4F")));
        Edit(book, "^NICKNAME.*$", "NICKNAME:Bobby");
        Assert.Equal("Bobby", Text(Values(Import(book)).Single(), "3A4F"));
    }

    [Fact]
    public void An_address_with_the_same_text_as_another_one_keeps_its_parts()
    {
        string pst = Contact(("3001", "Ann"), ("3A5E", "7"), ("A8045", "7"));       // a box at home, and a street at work
        string book = Export(pst);
        Assert.Equal(Same(pst), Same(Import(book)));
        Edit(book, "^ADR;TYPE=home.*$", "ADR;TYPE=home:;;7;;;;");        // by the form
        Assert.Equal(Same(pst), Same(Import(book)));
        pst = Contact(("3001", "Ann"), ("3A5E", "7"), ("3A5A", "Denmark"), ("S:Thunderbird: Home address 2", "7"), ("C8540", UserFieldWriter.Definition(["Thunderbird: Home address 2"])));
        Assert.Equal(Same(pst), Same(Import(Export(pst))));
    }

    [Theory]
    [InlineData("A802B", "http://example.com/")]
    [InlineData("3A00", "ann")]
    public void A_whole_address_of_an_FTP_site_is_a_web_page(string key, string value)
    {
        string pst = Office((key, value), ("3A4C", "ftp://ftp.example.com/ann")), book = Export(pst);
        Assert.Contains("URL:ftp://ftp.example.com/ann\r\n", Card(book));
        Assert.Equal(Same(pst), Same(Import(book)));
        Edit(book, "^FN:Ann", "FN:Ann\r\nURL;TYPE=work:https://example.org/");
        SortedDictionary<string, string> back = Values(Import(book)).Single();
        Assert.Equal(("ftp://ftp.example.com/ann", "https://example.org/"), (Text(back, "3A4C"), Text(back, "A802B")));
        Edit(book, "^URL:ftp.*\r\n", "");
        Assert.DoesNotContain("3A4C", Values(Import(book)).Single().Keys);
        Assert.Contains(_said, w => w.Code == "contact-values-outdated" && w.Message.Contains("FTP site"));
    }

    [Fact]
    public void Each_folder_has_a_mark_of_its_own() => Assert.NotEqual(KeptValues.BookOf([1], 0x8082), KeptValues.BookOf([1], 0x80A2));

    [Fact]
    public void A_name_of_an_FTP_site_is_not_shown_as_a_web_page()
    {
        string pst = Office(("3A4C", "ftp.example.com")), book = Export(pst);        // Thunderbird shows only whole addresses (aboutAddressBook.js, 162)
        Assert.DoesNotContain("URL", Card(book));
        Assert.Equal(Same(pst), Same(Import(book)));
    }

    [Fact]
    public void A_line_that_would_damage_the_PST_is_not_used()
    {
        MeetingValue Text(int id, string text) => new(Guid.Empty, id, null, PropertyTypeName.PtypString, Encoding.Unicode.GetBytes(text));
        KeptValues.Found Found(MeetingValue value)
        {
            string[] lines = [value.ToLine()];
            return KeptValues.Take("o", [.. lines, KeptValues.SealOf("o", lines, [], [])], [], true);
        }
        Assert.Single(Found(Text(0x3A19, "Room 4")).Values);
        MeetingValue[] bad = [new(Guid.Empty, 0x0FFF, null, PropertyTypeName.PtypBinary, [1, 2]), Text(0x001A, "IPM.Note"), new(Guid.Empty, 0x3A58, null, (PropertyTypeName)0x101F, [9, 0, 0, 0, 1])];     // the key of the item, a mail, and nine texts that are not there
        Assert.All(bad, value => { Assert.Empty(Found(value).Values); Assert.Single(Found(value).Unused); });
    }

    [Fact]
    public void Another_person_gets_nothing_of_the_first_one()
    {
        string book = Export(Contact(Bo));
        Edit(book, "^(FN|N|EMAIL|TEL|ADR|ORG|BDAY|HOBBY)\\b.*\r\n", "");
        Edit(book, "^NOTE", "FN:Eva\r\nN:Lund;Eva;;;\r\nEMAIL;PREF=1:eva@example.com\r\nNOTE");
        SortedDictionary<string, string> back = Values(Import(book)).Single();
        Assert.Equal("Eva", Text(back, "3001"));
        Assert.All(new[] { "3A19", "3A43", "3A47", "S:Own", "1009", "0E06" }, k => Assert.False(back.ContainsKey(k), k));
        Assert.Contains(_said, w => w is { Code: "contact-values-not-used", Origin: IssueOrigin.Converter } && w.Message.Contains("referred by") && w.Message.Contains("office"));
    }

    [Theory]
    [InlineData("another book")]
    [InlineData("a copy")]
    [InlineData("a damaged line")]
    public void Values_that_are_not_of_this_card_are_not_used(string how)
    {
        string book = Export(Contact(Bo));
        string card = Column(book, "SELECT value FROM properties WHERE name='_vCard'").Single();
        if (how == "another book") { string other = Export(Contact(("3001", "Eva"))); Run(other, "DELETE FROM properties"); Run(other, "INSERT INTO properties SELECT $0, '_vCard', $1", Column(book, "SELECT DISTINCT card FROM properties").Single(), card); book = other; }
        if (how == "a copy") Run(book, "UPDATE properties SET card='another-uid'");
        if (how == "a damaged line") Edit(book, "^X-CONTINUMAIL-VALUE:0{32}/3A47.*\r\n", "");
        SortedDictionary<string, string> back = Values(Import(book)).Single();
        Assert.Equal("Dr. Bo Berg", Text(back, "3001"));
        Assert.DoesNotContain(back.Keys, k => k is "3A19" or "3A47" or "S:Own" || k.Contains("CONTINUMAIL"));
        Assert.Contains(_said, w => w.Code == "contact-values-not-used" && w.Message.Contains("office"));
    }

    // ---- Groups ----

    private static byte[] Many(params byte[][] values)
    {
        int at = 4 + 4 * values.Length;
        return [.. BitConverter.GetBytes(values.Length), .. values.SelectMany(v => { byte[] b = BitConverter.GetBytes(at); at += v.Length; return b; }), .. values.SelectMany(v => v)];
    }
    private static byte[] OneOffMember(byte[] entry) => [0, 0, 0, 0, .. Convert.FromHexString("C091ADD3519DCF11A4A900AA0047FAA4"), 0xB5, .. entry];

    /// <summary>A group with two people who are no contacts.</summary>
    private string Team() => Pst((f, folder) =>
    {
        ContactMessage item = ContactMessage.CreateNewContact(f, folder.NodeID);
        byte[][] people = [ReplyRecipientEntries.BuildOneOffEntryId("Ann", "ann@example.com"), ReplyRecipientEntries.BuildOneOffEntryId("Bo", "bo@example.com")], members = people.Select(OneOffMember).ToArray();
        Set(f, item.PC, ("001A", "IPM.DistList"), ("3001", "Team"), ("A8053", "Team"), ("A8005", "My team"), ("A8006", -1), ("1080", 514), ("0037", "Team"), ("0070", "Team"), ("0036", 2), ("3A43", "Chess"), ("1090", 2), ("0E2B", 9), ("1000", "Text"), ("3FD9", "Text"),
            ("A804C", ContactWriter.Checksum(members)), ("0E06", new DateTime(2026, 12, 26, 11, 0, 0, DateTimeKind.Utc)));
        item.PC.SetExternalProperty(Id(f, "A8055"), (PropertyTypeName)0x1102, Many(members));
        item.PC.SetExternalProperty(Id(f, "A8054"), (PropertyTypeName)0x1102, Many(people));
        item.SaveChanges();
        folder.AddMessage(item);
    });

    [Fact]
    public void A_group_comes_back_with_every_value_and_its_members_are_no_contacts()
    {
        string pst = Team(), book = Export(pst), back = Import(book);
        Assert.Equal(Same(pst), Same(back));
        Assert.Equal(1, AddressBookContactCounter.TryCount(new DiscoveredAddressBook { Path = book, Format = "thunderbird-sqlite" }));
        Assert.Empty(_said);
    }

    /// <summary>The check of the result follows the link of a member to its contact, and finds there what Outlook had and not what the card shows.</summary>
    [Theory]
    [InlineData("SMTP", "ann@example.com", true)]
    [InlineData("SMTP", "ann@example.com", false)]
    [InlineData("NOTES", "ann@example.com", true)]
    [InlineData("NOTES", "ann@example.com", false)]
    [InlineData("EX", "/o=Example/cn=Recipients/cn=ann", true)]
    [InlineData("EX", "/o=Example/cn=Recipients/cn=ann", false)]
    [InlineData(null, null, true)]
    [InlineData(null, null, false)]
    public void A_member_who_is_a_contact_keeps_its_link(string? type, string? address, bool named)
    {
        string pst = Pst((f, folder) =>
        {
            ContactMessage ann = Item(f, folder, "IPM.Contact", [.. named ? new (string, object)[] { ("3001", "Ann") } : [("3A06", "Ann"), ("3A11", "Lee\u0001")], ("A8005", "The boss"), .. type is null ? [] : new (string, object)[] { ("A8080", "Ann"), ("A8082", type), ("A8083", address!), ("A8084", "ann.other@example.com") }]);
            byte[] store = PSTNode.GetPSTNode(f, new NodeID(0x21)).PC.GetBytesProperty(PropertyID.PidTagRecordKey);
            byte[] member = OneOffMember([0, 0, 0, 0, .. store, .. BitConverter.GetBytes(ann.NodeID.Value)]);
            member[20] = 0xC3;
            ContactMessage team = ContactMessage.CreateNewContact(f, folder.NodeID);
            Set(f, team.PC, ("001A", "IPM.DistList"), ("3001", "Team"), ("A8053", "Team"), ("1080", 514), ("A804C", ContactWriter.Checksum([member])));
            team.PC.SetExternalProperty(Id(f, "A8055"), (PropertyTypeName)0x1102, Many(member));
            team.PC.SetExternalProperty(Id(f, "A8054"), (PropertyTypeName)0x1102, Many(ReplyRecipientEntries.BuildOneOffEntryId(named ? "Ann" : "Ann Lee", type == "SMTP" ? address! : "")));
            team.SaveChanges();
            folder.AddMessage(team);
        });
        Assert.Equal("The boss", Text(Values(Import(Export(pst)))[0], "A8005"));
    }

    [Fact]
    public void A_group_with_little_comes_back()
    {
        string pst = Pst((f, folder) => Item(f, folder, "IPM.DistList", ("1080", 514), ("A8053", "Team")));
        Assert.Equal(Same(pst), Same(Import(Export(pst))));
    }

    [Fact]
    public void A_member_that_somebody_changed_is_a_contact()
    {
        string book = Export(Team());
        string uid = Column(book, "SELECT card FROM properties WHERE name='DisplayName' AND value='Ann'").Single();
        Run(book, "UPDATE properties SET value=replace(value, 'END:VCARD', 'TEL:1' || char(13) || char(10) || 'END:VCARD') WHERE name='_vCard' AND card=$0", uid);
        List<SortedDictionary<string, string>> back = Values(Import(book));
        Assert.Equal(2, back.Count);
        Assert.Equal(("Ann", "1"), (Text(back[0], "3001"), Text(back[0], "3A1F")));
        Assert.DoesNotContain(back[0].Keys, k => k.Contains("MEMBER"));
    }

    [Fact]
    public void A_member_that_is_in_no_group_any_more_is_a_contact()
    {
        string book = Export(Team());
        Run(book, "DELETE FROM list_cards WHERE card=(SELECT card FROM properties WHERE name='DisplayName' AND value='Ann')");
        List<SortedDictionary<string, string>> back = Values(Import(book));
        Assert.Equal(["Ann", "Team"], back.Select(b => Text(b, "3001")));
    }

    [Fact]
    public void A_new_name_of_a_group_wins()
    {
        string book = Export(Team());
        Run(book, "UPDATE lists SET name='Club', description='New'");
        SortedDictionary<string, string> back = Values(Import(book)).Single();
        Assert.All(new[] { "3001", "A8053", "A8005" }, k => Assert.Equal("Club", Text(back, k)));
        Assert.Equal(("New", "Chess", "0003 2"), (Text(back, "1000"), Text(back, "3A43"), back["0036"]));
        Assert.False(back.ContainsKey("3FD9"));
        Assert.Equal(["contact-values-outdated"], _said.Select(w => w.Code));
    }

    [Fact]
    public void Values_of_a_group_are_not_used_for_another_one()
    {
        string book = Export(Team());
        Run(book, "UPDATE lists SET uid='other'"); Run(book, "UPDATE list_cards SET list='other'"); Run(book, "UPDATE continumail_group_values SET list='other'");
        SortedDictionary<string, string> back = Values(Import(book)).Single();
        Assert.False(back.ContainsKey("3A43"));
        Assert.Equal(["contact-values-not-used"], _said.Select(w => w.Code));
    }

    [Fact]
    public void A_group_with_a_form_of_its_own_keeps_it()
    {
        string pst = Pst((f, folder) => Item(f, folder, "IPM.DistList.Club", ("1080", 514), ("A8053", "Team"), ("3001", "Team")));
        string back = Import(Export(pst));
        Assert.Equal("IPM.DistList.Club", Class(back));

        static string? Class(string path)
        {
            var file = new PSTFile(path, FileAccess.Read);
            try { return file.TopOfPersonalFolders.FindChildFolder("Contacts").GetMessage(0).PC.GetStringProperty(PropertyID.PidTagMessageClass); }
            finally { file.CloseFile(); }
        }
    }

    /// <summary>The first address of the contact is one of Notes, which Thunderbird cannot write to. The list must not write to the second one instead.</summary>
    [Theory]
    [InlineData("SMTP", "ann@example.com", "ann@example.com", false, true)]
    [InlineData("NOTES", "Ann/Example", "", true, true)]
    [InlineData("SMTP", "ann@example.com", "ann@example.com", false, false)]
    [InlineData("NOTES", "Ann/Example", "", false, false)]
    public void A_member_is_written_to_where_Outlook_writes(string type, string address, string mail, bool reported, bool second)
    {
        string pst = Pst((f, folder) =>
        {
            ContactMessage ann = Item(f, folder, "IPM.Contact", ("3001", "Ann"), ("A8082", "NOTES"), ("A8083", "Ann/Example"), ("A8092", "SMTP"), ("A8093", second ? "home@example.com" : ""));
            byte[] member = OneOffMember([0, 0, 0, 0, .. PSTNode.GetPSTNode(f, new NodeID(0x21)).PC.GetBytesProperty(PropertyID.PidTagRecordKey), .. BitConverter.GetBytes(ann.NodeID.Value)]);
            member[20] = 0xC3;
            byte[] plain = [0, 0, 0, 0, .. Convert.FromHexString("812B1FA4BEA310199D6E00DD010F5402"), 0, 0, 1, 0x80, .. Encoding.Unicode.GetBytes($"Ann\0{type}\0{address}\0")];
            ContactMessage team = ContactMessage.CreateNewContact(f, folder.NodeID);
            Set(f, team.PC, ("001A", "IPM.DistList"), ("3001", "Team"), ("A8053", "Team"), ("1080", 514), ("A804C", ContactWriter.Checksum([member])));
            team.PC.SetExternalProperty(Id(f, "A8055"), (PropertyTypeName)0x1102, Many(member));
            team.PC.SetExternalProperty(Id(f, "A8054"), (PropertyTypeName)0x1102, Many(plain));
            team.SaveChanges();
            folder.AddMessage(team);
        });
        string book = Export(pst);
        Assert.Equal(mail, Column(book, "SELECT COALESCE((SELECT value FROM properties p WHERE p.card = l.card AND name = 'PrimaryEmail'), '') FROM list_cards l").Single());
        Assert.Equal(reported, _lost.Contains("group-member-unresolved"));
        Assert.True(Holds(pst, book));
    }

    /// <summary>Thunderbird has an empty line in the list for a contact with no name, company and address. Outlook lists it by a text of its own.</summary>
    [Theory]
    [InlineData("+45 7", null, true)]
    [InlineData("Plumber", null, true)]
    [InlineData(null, null, false)]
    [InlineData("+45 7", "3A16", false)]
    public void A_contact_that_only_Outlook_has_a_name_for_is_reported(string? listed, string? named, bool reported)
    {
        string pst = Contact([("3A1C", "+45 7"), .. listed is null ? [] : new (string, object)[] { ("A8005", listed) }, .. named is null ? [] : new (string, object)[] { (named, "Example") }]);
        string book = Export(pst);
        Assert.Equal(reported, _lost.Contains("contact-values-not-shown"));
        Assert.DoesNotContain("FN:", Card(book));       // no name is made up
        Assert.Equal(Same(pst), Same(Import(book)));
        Assert.True(Holds(pst, book));
    }

    /// <summary>The kind of an address is in a field with its original line, and that line can say another order than Outlook has now.</summary>
    [Theory]
    [InlineData("EMAIL;TYPE=HOME:a@example.com", "EMAIL;TYPE=WORK:b@example.com")]
    [InlineData("EMAIL;PREF=1;TYPE=HOME:a@example.com", "EMAIL;TYPE=WORK:b@example.com")]
    [InlineData("EMAIL;PREF=1;TYPE=HOME:a@example.com", "EMAIL;PREF=2;TYPE=WORK:b@example.com")]
    [InlineData("EMAIL;TYPE=HOME:a@example.com", "EMAIL:b@example.com")]
    public void Addresses_that_changed_places_in_Outlook_do_not_hold_the_book_back(params string[] lines)
    {
        ContactRecord contact = new Core.Contacts.VCardContactMapper().Map(Core.Contacts.VCardText.Parse($"BEGIN:VCARD\r\nVERSION:4.0\r\nFN:A\r\n{string.Join("\r\n", lines)}\r\nEND:VCARD")!, "c1", []);
        contact.Emails.Reverse();
        string pst = Pst((f, folder) => new ContactWriter().WriteContact(f, folder, contact)), book = Export(pst);
        Assert.Equal(["b@example.com", "a@example.com"], new SqliteAddressBookReader().Read(new AddressBook { Path = book, DisplayName = "b" }).Single().Contact!.Emails);
        Assert.True(Holds(pst, book));
    }

    /// <summary>A card with a file of this size is read from the address book by itself.</summary>
    [Fact]
    public void A_large_file_of_a_contact_comes_back_with_the_same_bytes()
    {
        byte[] large = new byte[1_300_001], small = [1, 2, 3];
        new Random(5).NextBytes(large);
        string pst = Pst((f, folder) =>
        {
            foreach (var (name, files) in new[] { ("Ann", new[] { small, large }), ("Bo", new[] { small }) })
            {
                ContactMessage item = ContactMessage.CreateNewContact(f, folder.NodeID);
                item.PC.SetStringProperty(PropertyID.PidTagDisplayName, name);
                for (int i = 0; i < files.Length; i++) new AttachmentWriter().Write(f, item, new AttachmentSpec($"{i}.bin", "application/octet-stream", AttachmentContent.FromBytes(files[i])));
                item.SaveChanges();
                folder.AddMessage(item);
            }
        });
        string book = Export(pst);
        Assert.True(Holds(pst, book));
        List<ContactRecord> back = new SqliteAddressBookReader().Read(new AddressBook { Path = book, DisplayName = "b" }).Select(r => r.Contact!).ToList();
        Assert.Equal(["Ann", "Bo"], back.Select(c => c.DisplayName));
        Assert.Equal([small, large], back[0].FilesOfOutlook.Select(f => f.Content.ReadAllBytes()));
        Assert.Equal([small], back[1].FilesOfOutlook.Select(f => f.Content.ReadAllBytes()));
        Import(book);
        Assert.Empty(_said);
    }

    // ---- The check of the finished book ----

    private static bool Holds(string pst, string book)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        try { return ContactReadback.Holds(file, file.TopOfPersonalFolders.FindChildFolder("Contacts"), null, book, null, default); }
        finally { file.CloseFile(); }
    }

    /// <summary>Two contacts, one with every kind of value, and a group with one of them and one other person.</summary>
    private string Everyone() => Pst((f, folder) =>
    {
        Item(f, folder, "IPM.Contact", Bo);
        ContactMessage ann = Item(f, folder, "IPM.Contact", ("3001", "Ann Lee"), ("3A06", "Ann"), ("3A11", "Lee"), ("A8082", "SMTP"), ("A8083", "ann@example.com"), ("3A1C", "+45 7"), ("1000", "First\r\nSecond"));
        byte[] store = PSTNode.GetPSTNode(f, new NodeID(0x21)).PC.GetBytesProperty(PropertyID.PidTagRecordKey), other = ReplyRecipientEntries.BuildOneOffEntryId("Ida", "ida@example.com");
        byte[] member = OneOffMember([0, 0, 0, 0, .. store, .. BitConverter.GetBytes(ann.NodeID.Value)]);
        member[20] = 0xC3;
        ContactMessage team = ContactMessage.CreateNewContact(f, folder.NodeID);
        Set(f, team.PC, ("001A", "IPM.DistList"), ("3001", "Team"), ("A8053", "Team"), ("1080", 514), ("1000", "About us"), ("A804C", ContactWriter.Checksum([member, OneOffMember(other)])));
        team.PC.SetExternalProperty(Id(f, "A8055"), (PropertyTypeName)0x1102, Many(member, OneOffMember(other)));
        team.PC.SetExternalProperty(Id(f, "A8054"), (PropertyTypeName)0x1102, Many(ReplyRecipientEntries.BuildOneOffEntryId("Ann Lee", "ann@example.com"), other));
        team.SaveChanges();
        folder.AddMessage(team);
    });

    [Fact]
    public void A_finished_book_holds()
    {
        string pst = Everyone();
        Assert.True(Holds(pst, Export(pst)));
        string empty = Pst((_, _) => { });
        Assert.True(Holds(empty, Export(empty)));
        Assert.False(Holds(pst, Path.Combine(_dir, "none.sqlite")));
    }

    private const string Ann = "(SELECT card FROM properties WHERE name='PrimaryEmail' AND value='ann@example.com')";
    [Theory]
    [InlineData("a card is missing", "DELETE FROM properties WHERE card=" + Ann)]
    [InlineData("a card is there twice", "INSERT INTO properties SELECT 'x', name, value FROM properties WHERE card=" + Ann)]
    [InlineData("two cards changed places", "UPDATE properties SET card = CASE card WHEN " + Ann + " THEN (SELECT card FROM properties ORDER BY rowid LIMIT 1) ELSE " + Ann + " END WHERE card IN (" + Ann + ", (SELECT card FROM properties ORDER BY rowid LIMIT 1))")]
    [InlineData("two cards changed places with their UIDs", "UPDATE properties SET rowid = rowid + 1000 WHERE card = (SELECT card FROM properties ORDER BY rowid LIMIT 1)")]
    [InlineData("a letter of the name", "UPDATE properties SET value = replace(value, 'FN:Ann Lee', 'FN:Ann Lea') WHERE name = '_vCard'")]
    [InlineData("a letter of the notes", "UPDATE properties SET value = replace(value, 'Second', 'second') WHERE name = '_vCard'")]
    [InlineData("a number", "UPDATE properties SET value = replace(value, '+45 7', '+45 1') WHERE name = '_vCard'")]
    [InlineData("the type of a number", "UPDATE properties SET value = replace(value, 'TYPE=cell', 'TYPE=home') WHERE name = '_vCard'")]
    [InlineData("how a number is written", "UPDATE properties SET value = replace(value, 'VALUE=TEXT', 'VALUE=TEFT') WHERE name = '_vCard'")]
    [InlineData("a birthday", "UPDATE properties SET value = replace(value, 'BDAY;VALUE=DATE:1', 'BDAY;VALUE=DATE:2') WHERE name = '_vCard'")]
    [InlineData("a category", "UPDATE properties SET value = replace(value, 'CATEGORIES:R', 'CATEGORIES:r') WHERE name = '_vCard'")]
    [InlineData("an address", "UPDATE properties SET value = replace(value, 'ann@example.com', 'anne@example.com') WHERE name = '_vCard'")]
    [InlineData("the name in the list of Thunderbird", "UPDATE properties SET value = 'Anne Lee' WHERE name = 'DisplayName' AND value = 'Ann Lee'")]
    [InlineData("a UID", "UPDATE properties SET value = replace(value, 'UID:', 'UID:x') WHERE name = '_vCard'")]
    [InlineData("a value of Outlook", "UPDATE properties SET value = replace(value, 'X-CONTINUMAIL-VALUE:0', 'X-CONTINUMAIL-VALUE:1') WHERE name = '_vCard'")]
    [InlineData("a member is missing", "DELETE FROM list_cards WHERE card=" + Ann)]
    [InlineData("another member", "UPDATE list_cards SET card = (SELECT card FROM properties ORDER BY rowid LIMIT 1) WHERE card=" + Ann)]
    [InlineData("the order of the members", "UPDATE list_cards SET rowid = rowid + 10 WHERE card=" + Ann)]
    [InlineData("the name of a group", "UPDATE lists SET name = 'Teem'")]
    [InlineData("the text of a group", "UPDATE lists SET description = 'About'")]
    [InlineData("a group is missing", "DELETE FROM lists")]
    [InlineData("the values of a group", "DELETE FROM continumail_group_values")]
    [InlineData("the mark of the book", "DELETE FROM continumail_book")]
    public void A_fault_in_a_finished_book_is_found(string what, string sql)
    {
        string pst = Everyone(), book = Export(pst);
        var before = Column(book, "SELECT card || name || value FROM properties").Concat(Column(book, "SELECT list || card FROM list_cards")).Concat(Column(book, "SELECT name || description FROM lists"));
        Run(book, sql);
        if (!sql.Contains("continumail_") ) Assert.NotEqual(before, Column(book, "SELECT card || name || value FROM properties").Concat(Column(book, "SELECT list || card FROM list_cards")).Concat(Column(book, "SELECT name || description FROM lists")));
        Assert.False(Holds(pst, book), what);
    }

    [Fact]
    public void A_book_that_is_cut_off_or_of_another_folder_does_not_hold()
    {
        string pst = Everyone(), book = Export(pst);
        byte[] all = File.ReadAllBytes(book);
        foreach (int length in new[] { 0, 100, all.Length / 2, all.Length - 4096 })
        {
            File.WriteAllBytes(book, all[..length]);
            Assert.False(Holds(pst, book), $"{length} of {all.Length}");
        }
        Assert.False(Holds(pst, Export(Team())));
    }
}
