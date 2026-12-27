// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Reverse.Items;
using Mail2Pst.Core.Writing;
using Microsoft.Data.Sqlite;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

/// <summary>
/// A contact group in another one. <see cref="Expand"/> does what Thunderbird does when it writes to a list, and the PST is read
/// by its bytes, so neither side is judged with the code that made it.
/// </summary>
public sealed class GroupLinkTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("group-links-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    /// <param name="Members">A name of another group with @ before it, or a person.</param>
    private sealed record Team(string Name, string Notes, params string[] Members) { public string Folder { get; init; } = "Contacts"; }

    // ---- As Outlook has them ----

    private static byte[] Join(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
    private static readonly byte[] Wrapped = Convert.FromHexString("C091ADD3519DCF11A4A900AA0047FAA4");
    private static byte[] List(byte[][] values)
    {
        int at = 4 + 4 * values.Length;
        return Join([BitConverter.GetBytes(values.Length), .. values.Select(v => { byte[] o = BitConverter.GetBytes(at); at += v.Length; return o; }), .. values]);
    }

    private string Outlook(params Team[] teams)
    {
        string path = Path.Combine(_dir, $"{Guid.NewGuid():N}.pst");
        PSTFile.CreateEmptyStore(path);
        var file = new PSTFile(path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            file.BeginSavingChanges();
            PropertyID A(int id) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, PropertySetGuid.PSETID_Address));
            Dictionary<string, PSTFolder> folders = teams.Select(t => t.Folder).Distinct().ToDictionary(n => n, n => file.TopOfPersonalFolders.CreateChildFolder(n, FolderItemTypeName.Contact));
            byte[] store = PSTNode.GetPSTNode(file, new NodeID(0x21)).PC.GetBytesProperty(PropertyID.PidTagRecordKey);
            // All must be there before one can name another.
            List<ContactMessage> items = teams.Select(t => ContactMessage.CreateNewContact(file, folders[t.Folder].NodeID)).ToList();
            for (int i = 0; i < teams.Length; i++)
            {
                PropertyContext pc = items[i].PC;
                pc.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.DistList");
                pc.SetStringProperty(PropertyID.PidTagDisplayName, teams[i].Name);
                pc.SetStringProperty(A(0x8053), teams[i].Name);
                if (teams[i].Notes.Length > 0) pc.SetStringProperty(PropertyID.PidTagBody, teams[i].Notes);
                var members = teams[i].Members.Select(m => m[0] == '@'
                    ? (Entry: Join(new byte[4], Wrapped, [0xB4], new byte[4], store, BitConverter.GetBytes(items[Array.FindIndex(teams, t => t.Name == m[1..])].NodeID.Value)), One: ReplyRecipientEntries.BuildOneOffEntryId(m[1..], "Unknown", "UNKNOWN"))
                    : (Entry: Join(new byte[4], Wrapped, [0xB5], ReplyRecipientEntries.BuildOneOffEntryId(m, m.ToLowerInvariant() + "@example.com")), One: ReplyRecipientEntries.BuildOneOffEntryId(m, m.ToLowerInvariant() + "@example.com"))).ToArray();
                byte[][] entries = members.Select(m => m.Entry).ToArray();
                pc.SetExternalProperty(A(0x8055), (PropertyTypeName)0x1102, List(entries));
                pc.SetExternalProperty(A(0x8054), (PropertyTypeName)0x1102, List(members.Select(m => m.One).ToArray()));
                pc.SetInt32Property(A(0x804C), ContactWriter.Checksum(entries));
                items[i].SaveChanges();
                folders[teams[i].Folder].AddMessage(items[i]);
            }
            foreach (PSTFolder folder in folders.Values) folder.SaveChanges();
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
        return path;
    }

    /// <summary>Each group of a PST with its members in their order, read from the stored entries. A group in it is "@" and the name that the message of its entry has.</summary>
    private static Dictionary<string, string> Groups(string pst)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            PropertyID A(int id) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, PropertySetGuid.PSETID_Address));
            byte[] store = PSTNode.GetPSTNode(file, new NodeID(0x21)).PC.GetBytesProperty(PropertyID.PidTagRecordKey);
            var found = new Dictionary<string, string>();
            var open = new Stack<PSTFolder>([file.TopOfPersonalFolders]);
            while (open.TryPop(out PSTFolder? folder))
            {
                foreach (PSTFolder child in folder.GetChildFolders()) open.Push(child);
                for (int i = 0; i < folder.MessageCount; i++)
                {
                    PropertyContext pc = folder.GetMessage(i).PC;
                    if (pc.GetStringProperty(PropertyID.PidTagMessageClass) != "IPM.DistList") continue;
                    List<byte[]> members = pc.GetRecordByPropertyID(A(0x8055)) is null ? [] : ContactValues.Many(pc.GetExternalRecordData(pc.GetRecordByPropertyID(A(0x8055)))), plain = members.Count == 0 ? [] : ContactValues.Many(pc.GetExternalRecordData(pc.GetRecordByPropertyID(A(0x8054))));
                    if (members.Count > 0) Assert.Equal(unchecked((int)ItemReadback.Crc(members.SelectMany(m => m))), pc.GetInt32Property(A(0x804C)));
                    Assert.Equal(members.Count, plain.Count);
                    found.Add(pc.GetStringProperty(PropertyID.PidTagDisplayName), string.Join(", ", members.Zip(plain, Said)));

                    string Said(byte[] entry, byte[] beside)
                    {
                        ContactGroupReader.Person one = ContactGroupReader.OneOff(beside)!;
                        if (entry.Length < 21 || entry[20] != 0xB4) return one.Name;
                        Assert.Equal(45, entry.Length);
                        Assert.Equal(Join(new byte[4], Wrapped, [0xB4], new byte[4], store), entry[..41]);
                        PropertyContext inner = MessageObject.GetMessage(file, new NodeID(BitConverter.ToUInt32(entry, 41))).PC;
                        Assert.Equal("IPM.DistList", inner.GetStringProperty(PropertyID.PidTagMessageClass));
                        string name = inner.GetStringProperty(PropertyID.PidTagDisplayName);
                        Assert.Equal((name, "UNKNOWN", "Unknown"), (one.Name, one.Type, one.Address));
                        return "@" + name;
                    }
                }
            }
            return found;
        }
        finally { file.CloseFile(); }
    }

    private static List<string> People(string pst)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            static IEnumerable<PSTFolder> All(PSTFolder folder) => folder.GetChildFolders().SelectMany(All).Prepend(folder);
            return All(file.TopOfPersonalFolders).SelectMany(f => Enumerable.Range(0, f.MessageCount).Select(i => f.GetMessage(i).PC)).Where(pc => pc.GetStringProperty(PropertyID.PidTagMessageClass) == "IPM.Contact")
                .Select(pc => pc.GetStringProperty(PropertyID.PidTagDisplayName)).ToList();
        }
        finally { file.CloseFile(); }
    }

    // ---- As Thunderbird has them ----

    private readonly List<string> _codes = [], _messages = [];

    /// <summary>The whole export. The result is the profile.</summary>
    private string Export(string pst)
    {
        string profile = Path.Combine(_dir, $"{Guid.NewGuid():N}");
        _messages.Clear();
        ExportReport report = new PstExportRunner().Run(pst, profile, true, onWarning: _messages.Add);
        _codes.Clear();
        _codes.AddRange(report.IssueSummary.Select(i => i.Code).Distinct().Order());
        return Written(profile);
    }

    /// <summary>With anything to report, such as a member without a contact, the folder has a longer name.</summary>
    private string Written(string profile) => Assert.Single(Directory.GetDirectories(_dir, Path.GetFileName(profile) + "*"));

    private static List<string> Books(string profile) => Directory.GetFiles(profile, "abook-*.sqlite", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList();

    private static List<string[]> Query(string book, string sql)
    {
        using var db = new SqliteConnection($"Data Source={book};Pooling=False");
        db.Open();
        using SqliteCommand command = db.CreateCommand();
        command.CommandText = sql;
        using SqliteDataReader r = command.ExecuteReader();
        var rows = new List<string[]>();
        while (r.Read()) rows.Add([.. Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "" : r.GetValue(i).ToString()!)]);
        return rows;
    }

    /// <summary>ResolveMailList of nsMsgCompose.cpp: the people that a mail to the list goes to.</summary>
    private static string Expand(List<string> books, string name, string? about = null)
    {
        var lists = books.SelectMany(b => Query(b, "SELECT uid, name, description FROM lists").Select(l => (Book: b, Uid: l[0], Name: l[1], About: l[2]))).ToList();
        var done = new HashSet<string>(); var people = new List<string>();
        Resolve(lists.Find(l => l.Name == name && (about is null || l.About == about)));
        return string.Join(", ", people);

        void Resolve((string Book, string Uid, string Name, string About) list)
        {
            if (!done.Add(list.Uid)) return;
            foreach (string[] card in Query(list.Book, $"SELECT (SELECT value FROM properties WHERE card = c.card AND name = 'DisplayName'), (SELECT value FROM properties WHERE card = c.card AND name = 'PrimaryEmail') FROM list_cards c WHERE list = '{list.Uid}' ORDER BY rowid"))
            {
                int at = lists.FindIndex(l => l.Name.Equals(card[0], StringComparison.OrdinalIgnoreCase) && (l.About.Length == 0 ? l.Name : l.About).Equals(card[1], StringComparison.OrdinalIgnoreCase));
                if (at >= 0) Resolve(lists[at]);
                else if (!people.Contains(card[0])) people.Add(card[0]);
            }
        }
    }

    private static string Cards(string profile) => string.Join(", ", Books(profile).SelectMany(b => Query(b, "SELECT value FROM properties WHERE name = 'DisplayName'")).Select(r => r[0]).Order(StringComparer.Ordinal));

    /// <summary>The whole conversion of the address books of a profile.</summary>
    /// <param name="apart">Each address book goes to a PST of its own.</param>
    private List<string> Import(string profile, int? megabytes = null, bool apart = false)
    {
        List<string> books = Books(profile);
        var config = new ConversionConfig { ProfilePath = profile };
        for (int i = 0; i < (apart ? books.Count : 1); i++)
        {
            var output = new OutputGroupConfig { Name = $"Out{i}", MaxSizeMB = megabytes };
            foreach (string book in apart ? [books[i]] : books) output.Contacts.Add(new ContactSourceConfig { Path = book, Format = "thunderbird-sqlite", TargetFolderPath = ["Contacts", Path.GetFileNameWithoutExtension(book)] });
            config.Outputs.Add(output);
        }
        string to = Directory.CreateDirectory(Path.Combine(_dir, $"{Guid.NewGuid():N}")).FullName;
        ConversionReport report = new ConversionRunner().Run(config, to);
        _codes.Clear();
        _codes.AddRange(report.IssueSummary.Select(i => i.Code).Distinct().Order());
        return Directory.GetFiles(to, "*.pst", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToList();
    }

    private static void Change(string book, string sql) => Query(book, sql + " RETURNING 1");
    private static string Shown(Dictionary<string, string> groups) => string.Join("; ", groups.OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key}: {g.Value}"));

    // ---- There and back and there ----

    public static TheoryData<string, string, string, string> Kinds => new()
    {
        { "plain", "Inner: Ann, Ben; Outer: Cy, @Inner", "Cy, Ann, Ben", "" },
        { "with description", "Inner: Ann, Ben; Outer: Cy, @Inner", "Cy, Ann, Ben", "A note" },
        { "description of several lines", "Inner: Ann; Outer: @Inner, Cy", "Ann, Cy", "One, two; \\three\\n\r\n\r\n  four: \"five\" <six@example.com>\r\n" + new string('x', 300) + "\u00e6\ud83d\ude00" },
        { "three levels", "Deep: Dan; Inner: Ann, @Deep; Outer: Cy, @Inner", "Cy, Ann, Dan", "" },
        { "a ring", "Inner: Ann, @Outer; Outer: Cy, @Inner", "Cy, Ann", "" },
        { "a ring with description", "Inner: Ann, @Outer; Outer: Cy, @Inner", "Cy, Ann", "A note" },
        { "itself", "Outer: Cy, @Outer", "Cy", "" },
        { "an empty one", "Inner: ; Outer: @Inner, Cy", "Cy", "" },
        { "shared", "Inner: Ann; Other: @Inner, Bo; Outer: @Inner, @Other", "Ann, Bo", "" },
    };

    private static Team[] Teams(string all, string notes) => all.Split("; ").Select(t => t.Split(": ")).Select(t => new Team(t[0], notes, t[1].Split(", ", StringSplitOptions.RemoveEmptyEntries))).ToArray();

    [Theory]
    [MemberData(nameof(Kinds))]
    public void A_group_in_a_group_stays_linked(string kind, string teams, string people, string notes)
    {
        _ = kind;
        string pst = Outlook(Teams(teams, notes));
        Assert.Equal(teams, Shown(Groups(pst)));
        for (int round = 0; round < 2; round++)
        {
            string profile = Export(pst);
            Assert.Equal(people, Expand(Books(profile), "Outer"));
            Assert.Equal(Groups(pst).Count, Core.Discovery.MailProfileDiscovery.DiscoverAddressBooks(Path.GetDirectoryName(Books(profile).Single())!).Single().ContactCount);     // the app counts no card that becomes no contact
            Assert.Contains("group-link-card", _codes);
            Assert.DoesNotContain("group-in-group", _codes);
            Assert.DoesNotContain("readback-mismatch", _codes);
            pst = Assert.Single(Import(profile));
            Assert.Equal("", string.Join(" ", _codes));
            Assert.Equal(teams, Shown(Groups(pst)));
            Assert.Empty(People(pst));       // neither the persons, who are only in the groups, nor the cards of the links
        }
    }

    [Fact]
    public void Letters_that_a_vCard_writes_in_another_way_are_the_same_again()
    {
        foreach (string name in new[] { "Sales, EU", "a;b\\c\\nd", "The \"A\" team <x>", "Bestyrelse \u00d8", " x ", "End ", new string('w', 200), "team@example.org", "mailto:x" })
        {
            string profile = Export(Outlook(new(name, "", "Ann"), new("Outer", "", "@" + name)));
            Assert.Equal(_codes.Contains("group-link-card"), !_codes.Contains("group-in-group"));
            Assert.Equal("Ann", Expand(Books(profile), "Outer"));
            Assert.Equal("Ann", Expand(Books(profile), Query(Books(profile).Single(), "SELECT name FROM lists WHERE name <> 'Outer'").Single()[0]));
            string pst = Assert.Single(Import(profile));
            Assert.Empty(_codes);
            Assert.Empty(People(pst));
            Assert.Contains(Groups(pst)["Outer"], new[] { "@" + name, "Ann" });
        }
    }

    [Fact]
    public void A_group_of_another_folder_is_linked()
    {
        string profile = Export(Outlook(new("Outer", "", "Cy", "@Inner"), new("Inner", "", "Ann", "@Outer") { Folder = "More" }));
        Assert.Equal(2, Books(profile).Count);
        Assert.Equal("Cy, Ann", Expand(Books(profile), "Outer"));
        Assert.DoesNotContain("readback-mismatch", _codes);
        Assert.Equal("Inner: Ann, @Outer; Outer: Cy, @Inner", Shown(Groups(Assert.Single(Import(profile)))));
        Assert.Empty(_codes);
        // In PST files of their own they cannot name each other.
        List<string> apart = Import(profile, apart: true);
        Assert.Equal(["group-link-lost"], _codes);
        Assert.Equal(["Inner: Ann, Cy", "Outer: Cy, Ann"], apart.Select(p => Shown(Groups(p))).Order(StringComparer.Ordinal));
        Assert.All(apart, p => Assert.Empty(People(p)));
    }

    [Fact]
    public void A_group_of_a_folder_that_is_not_exported_is_not_linked()
    {
        string pst = Outlook(new("Outer", "", "Cy", "@Inner"), new("Inner", "", "Ann", "@Outer", "@Third") { Folder = "More" }, new("Third", "", "Bo", "@Inner") { Folder = "More" });
        uint folder;
        var file = new PSTFile(pst, FileAccess.Read);
        try { folder = file.TopOfPersonalFolders.FindChildFolder("Contacts").NodeID.Value; } finally { file.CloseFile(); }
        string profile = Path.Combine(_dir, "part");
        ExportReport report = new PstExportRunner().Run(pst, profile, true, selected: new HashSet<uint> { folder });
        Assert.Contains(report.IssueSummary, i => i.Code == "group-in-group");
        Assert.Equal("Cy, Ann, Bo", Expand(Books(Written(profile)), "Outer"));
        Assert.Equal("Ann, Bo, Cy", Cards(Written(profile)));       // none for the group itself
    }

    /// <summary>The check of a finished export sees a card that is there but leads to another list, or to none.</summary>
    [Theory]
    [InlineData("UPDATE lists SET name = CASE name WHEN 'Inner' THEN 'Third' WHEN 'Third' THEN 'Inner' ELSE name END")]
    [InlineData("UPDATE lists SET name = 'inner' WHERE name = 'Third'")]
    [InlineData("UPDATE lists SET description = 'x' WHERE name = 'Inner'")]
    [InlineData("DELETE FROM list_cards WHERE card = (SELECT card FROM properties WHERE name = 'DisplayName' AND value = 'Inner')")]
    [InlineData("UPDATE properties SET value = replace(value, 'X-CONTINUMAIL-GROUP:', 'X-CONTINUMAIL-GROUP:0') WHERE name = '_vCard'")]
    public void A_link_to_another_list_is_found(string fault)
    {
        string pst = Outlook(new("Inner", "", "Ann"), new("Third", "", "Ann"), new("Outer", "", "Cy", "@Inner")), book = Path.Combine(_dir, "check.sqlite");
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            PSTFolder folder = file.TopOfPersonalFolders.FindChildFolder("Contacts");
            ContactExport.Write(file, folder, book, (_, _, _, _) => { }, null, new HashSet<string>());
            Assert.True(ContactReadback.Holds(file, folder, null, book, null, default));
            Change(book, fault);
            Assert.False(ContactReadback.Holds(file, folder, null, book, null, default));
        }
        finally { file.CloseFile(); }
    }

    // ---- A list that Thunderbird finds again when the user picks it ----

    private static string Long(int length) => string.Concat(Enumerable.Repeat("word ", length / 5 + 1))[..length].TrimEnd() + "x";

    /// <summary>Measured in the write window of Thunderbird 162 and 153 ESR, and what their parser does with several at once.</summary>
    public static TheoryData<string, string, string> ChangedNotes => new()
    {
        { "aa;bb", "aa,bb", "semicolons" }, { "aa ; bb", "aa , bb", "semicolons" }, { "aa<bb", "aa(bb", "angle brackets" }, { "<b>", "(b)", "angle brackets" }, { "aa>", "aa)", "angle brackets" },
        { "aa @ bb", "aa at bb", "@" }, { "aa bb@", "aa bb at", "@" }, { "a@b, c", "a at b, c", "@" }, { "Write to x@example.com", "Write to x at example.com", "@" },
        { "First\r\nsecond", "First second", "line breaks" }, { "Ann\nBen\r\nCy", "Ann, Ben, Cy", "line breaks" }, { "All of us\n\nFrom 2024", "All of us. From 2024", "line breaks" }, { "Hello:\r\n- one\r\n- two\r\n", "Hello: - one - two", "line breaks" }, { "Done.\nNext", "Done. Next", "line breaks" },
        { "a\u2028b", "a b", "line breaks" }, { "a\tb", "a b", "blanks" }, { "a\u00a0b", "a b", "blanks" }, { " aa", "aa", "blanks" }, { "aa ", "aa", "blanks" }, { "a  b", "a b", "blanks" }, { "a\u200bb", "ab", "invisible characters" },
        { "\"a\"", "'a'", "quotation marks" }, { "a \"b\", c", "a 'b', c", "quotation marks" }, { "=?utf-8?q?a?=", "= ?utf-8?q?a?=", "encoded words" }, { "a; <b@c>\n\"D\"", "a, (b at c) 'D'", "line breaks, semicolons, angle brackets, quotation marks, @" },
    };

    [Theory]
    [MemberData(nameof(ChangedNotes))]
    public void Notes_with_which_Thunderbird_would_not_find_the_list_are_changed_as_little_as_possible(string notes, string shown, string what)
    {
        string pst = Outlook(new("Inner", notes, "Ann"), new("Outer", "", "Cy", "@Inner"));
        for (int round = 0; round < 2; round++)
        {
            string profile = Export(pst), book = Books(profile).Single();
            Assert.Equal(shown, Query(book, "SELECT description FROM lists WHERE name = 'Inner'").Single()[0]);
            Assert.Equal(["group-link-card", "group-member-own-card", "group-notes-changed"], _codes);
            Assert.Contains(_messages, m => m.TrimEnd('.').EndsWith(": " + what, StringComparison.Ordinal));
            Assert.DoesNotContain(_messages, m => m.Contains(notes, StringComparison.Ordinal) && notes.Length > 3);
            Assert.Equal("Cy, Ann", Expand([book], "Outer"));      // the link goes by the list as it is now
            pst = Assert.Single(Import(profile));
            Assert.Empty(_codes);
            Assert.Equal(notes, NotesOf(pst, "Inner"));
            Assert.Equal("Inner: Ann; Outer: Cy, @Inner", Shown(Groups(pst)));
        }
    }

    public static TheoryData<string> GoodNotes => new(["A note", "2024 05 01", "x@example.com", "@home", "x@example.com is ours", "Say \"hi\" to", "A (b) c", "A [b] c", "One, two: three", "All of us. From 2024 on", "a\\b", "\u6f22\u5b57", "a\u0308b", "\ud83d\ude00", "\ud83d\udc68\u200d\ud83d\udc69\u200d\ud83d\udc67", "-", "What?=", Long(700), new string('\u6f22', 250)]);

    [Theory]
    [MemberData(nameof(GoodNotes))]
    public void Notes_that_Thunderbird_can_find_stay_as_they_are(string notes)
    {
        string profile = Export(Outlook(new Team("Inner", notes, "Ann")));
        Assert.Equal(notes, Query(Books(profile).Single(), "SELECT description FROM lists").Single()[0]);
        Assert.Equal(["group-member-own-card"], _codes);
        Assert.Equal(notes, NotesOf(Assert.Single(Import(profile)), "Inner"));
    }

    /// <summary>Thunderbird counts characters, so three bytes for one of them cost nothing.</summary>
    [Fact]
    public void The_length_of_notes_is_counted_in_characters()
    {
        string Notes(string name, string notes) => Query(Books(Export(Outlook(new Team(name, notes, "Ann")))).Single(), "SELECT description FROM lists").Single()[0];
        string chinese = new('\u6f22', 900), faces = string.Concat(Enumerable.Repeat("\ud83d\ude00", 450));
        Assert.Equal(chinese[..790], Notes("AB", chinese[..790]));
        Assert.DoesNotContain("group-notes-cut", _codes);
        foreach (string name in new[] { "AB", "ABC" })      // the end falls between two characters, and within one
            foreach (string notes in new[] { chinese, faces })
            {
                string shown = Notes(name, notes);
                Assert.Contains("group-notes-cut", _codes);
                Assert.InRange((name + shown).Length, 780, 800);
                Assert.StartsWith(shown[..^1], notes);
                Assert.False(char.IsHighSurrogate(shown[^2]));
            }
    }

    [Fact]
    public void Long_notes_are_cut_at_a_word_and_come_back_whole()
    {
        foreach (string notes in new[] { Long(900), "a; " + Long(3000), new string('\u6f22', 900), string.Concat(Enumerable.Repeat("\ud83d\ude00", 900)) })
        {
            string profile = Export(Outlook(new Team("Inner", notes, "Ann"))), shown = Query(Books(profile).Single(), "SELECT description FROM lists").Single()[0];
            Assert.InRange(("Inner" + shown).Length, 780, 800);
            Assert.EndsWith("\u2026", shown);
            Assert.StartsWith(shown[..^1].Replace("a,", "a;"), notes);
            Assert.True(notes[0] is not ('w' or 'a') || shown.EndsWith(" word\u2026", StringComparison.Ordinal));
            Assert.Contains("group-notes-cut", _codes);
            Assert.Equal(notes[0] == 'a', _codes.Contains("group-notes-changed"));
            Assert.DoesNotContain("readback-mismatch", _codes);
            Assert.Equal(notes, NotesOf(Assert.Single(Import(profile)), "Inner"));
        }
    }

    [Theory]
    [InlineData("\u200b", "", "Contact group", "")]
    [InlineData("Team", "\u200b", "Team", "")]
    public void A_text_of_which_nothing_can_be_seen_is_left_out_and_comes_back(string name, string notes, string shown, string about)
    {
        string profile = Export(Outlook(new Team(name, notes, "Ann")));
        Assert.Equal([shown, about], Query(Books(profile).Single(), "SELECT name, description FROM lists").Single());
        Assert.Equal(name == "Team" ? ["group-member-own-card", "group-notes-changed"] : ["contact-group-unnamed", "group-member-own-card"], _codes);
        Assert.Equal(notes, NotesOf(Assert.Single(Import(profile)), name));
    }

    [Fact]
    public void Of_a_text_that_is_cut_only_the_part_that_is_there_counts()
    {
        foreach (string notes in new[] { Long(760) + new string('!', 100), Long(900) + "; <b>" })
        {
            string profile = Export(Outlook(new Team("Inner", notes, "Ann")));
            Assert.Equal(["group-member-own-card", "group-notes-cut"], _codes);
            Assert.Equal(notes, NotesOf(Assert.Single(Import(profile)), "Inner"));
        }
    }

    [Fact]
    public void What_the_user_writes_later_wins_over_the_text_of_Outlook()
    {
        string profile = Export(Outlook(new Team("In;ner", "a; b", "Ann"))), book = Books(profile).Single();
        Change(book, "UPDATE lists SET description = 'Mine'");
        string pst = Assert.Single(Import(profile));
        Assert.Equal("Mine", NotesOf(pst, "In;ner"));      // the name was not touched
        Assert.Equal(["contact-values-outdated"], _codes);
        Change(book, "UPDATE lists SET name = 'New'");
        Assert.Equal("Mine", NotesOf(Assert.Single(Import(profile)), "New"));
    }

    /// <summary>Beside a description Thunderbird finds some names that it does not find alone.</summary>
    [Theory]
    [InlineData("Q\"bb", "Q'bb", "Q\"bb")]
    [InlineData("Q <bb", "Q (bb", "Q <bb")]
    [InlineData("Q>bb", "Q)bb", "Q>bb")]
    [InlineData("Q @ bb", "Q at bb", "Q @ bb")]
    [InlineData("Q x@example.com", "Q x at example.com", "Q x@example.com")]
    [InlineData("a;b", "a,b", "a,b")]
    [InlineData("a\\b", "a/b", "a/b")]
    [InlineData("\"Quoted\"", "'Quoted'", "'Quoted'")]
    [InlineData("<b>", "(b)", "(b)")]
    [InlineData("a, b <c", "a, b (c", "a, b (c")]
    [InlineData("a\u00a0b", "a b", "a b")]
    [InlineData("a  b", "a b", "a b")]
    [InlineData("Sales, EU: (all)", "Sales, EU: (all)", "Sales, EU: (all)")]
    [InlineData("Bestyrelse \u00d8", "Bestyrelse \u00d8", "Bestyrelse \u00d8")]
    [InlineData("team@example.org", "team@example.org", "team@example.org")]
    public void A_name_is_changed_only_when_Thunderbird_does_not_find_the_list(string name, string alone, string noted)
    {
        foreach (var (notes, shown) in new[] { ("", alone), ("A note", noted) })
        {
            string profile = Export(Outlook(new(name, notes, "Ann"), new("Outer", "", "@" + name)));
            Assert.Equal([shown, notes], Query(Books(profile).Single(), "SELECT name, description FROM lists WHERE name <> 'Outer'").Single());
            Assert.Equal(shown != name, _codes.Contains("group-name-changed"));
            Assert.DoesNotContain("readback-mismatch", _codes);
            Assert.DoesNotContain("group-in-group", _codes);
            Assert.Equal("Ann", Expand(Books(profile), "Outer"));
            string pst = Assert.Single(Import(profile));
            Assert.Equal(notes, NotesOf(pst, name));
            Assert.Equal("@" + name, Groups(pst)["Outer"]);
        }
    }

    [Fact]
    public void A_name_that_is_too_long_is_cut_and_comes_back_whole()
    {
        string name = "a, " + Long(450), profile = Export(Outlook(new Team(name, "", "Ann")));
        Assert.InRange(Query(Books(profile).Single(), "SELECT name FROM lists").Single()[0].Length, 380, 400);
        Assert.Contains("group-name-cut", _codes);
        Assert.Equal("", NotesOf(Assert.Single(Import(profile)), name));
    }

    [Fact]
    public void Long_notes_are_cut_before_a_long_name_is()
    {
        foreach (string name in new[] { "a, " + Long(450), "Bestyrelse \u00d8 " + Long(500), Long(700), "a; (b) " + Long(600), new string('\u6f22', 200) })
        {
            string profile = Export(Outlook(new Team(name, Long(900), "Ann")));
            string[] list = Query(Books(profile).Single(), "SELECT name, description FROM lists").Single();
            Assert.Equal(name.Replace(';', ','), list[0]);
            Assert.InRange((list[0] + list[1]).Length, 780, 800);
            Assert.Equal(name[1] == ';' ? ["group-member-own-card", "group-name-changed", "group-notes-cut"] : ["group-member-own-card", "group-notes-cut"], _codes);
        }
    }

    [Theory]
    [InlineData("Bestyrelse \u00d8 og Co")]
    [InlineData("A/B - it's")]
    public void A_long_name_without_notes_stays_when_Thunderbird_does_not_quote_it(string start)
    {
        string name = start + " " + Long(600), profile = Export(Outlook(new Team(name, "", "Ann")));
        Assert.Equal(name, Query(Books(profile).Single(), "SELECT name FROM lists").Single()[0]);
        Assert.Equal(["group-member-own-card"], _codes);
    }

    /// <summary>Thunderbird compares the description too.</summary>
    [Fact]
    public void Groups_with_one_name_and_other_notes_are_linked_without_a_number()
    {
        string pst = Outlook(new("Team", "One", "Ann"), new("Outer", "", "Cy", "@Team"), new("Team", "Two", "Zoe") { Folder = "More" });
        string profile = Export(pst);
        Assert.Equal("Cy, Ann", Expand(Books(profile), "Outer"));
        Assert.Equal(["group-link-card", "group-member-own-card"], _codes);
        string back = Assert.Single(Import(profile));
        Assert.Empty(_codes);
        Assert.Equal(["Outer", "Team", "Team"], NamesOf(back));
        Assert.Equal("Cy, Ann", Expand(Books(Export(back)), "Outer"));
    }

    /// <summary>Thunderbird takes the first of them, so a mail to the second would go to the wrong people.</summary>
    [Fact]
    public void A_list_that_Thunderbird_would_take_for_another_one_gets_a_number()
    {
        foreach (var (names, wanted) in new (string[], string[])[]
        {
            (["Team|", "TEAM|"], ["Team", "TEAM (2)"]), (["Team|", "Team|", "Team|"], ["Team", "Team (2)", "Team (3)"]), (["Team|", "Team|", "Team (2)|"], ["Team", "Team (3)", "Team (2)"]),
            (["Team|One", "Team|one"], ["Team", "Team (2)"]), (["Team|One", "Team|Two"], ["Team", "Team"]), (["Team|", "Team|Two"], ["Team", "Team"]), (["Team|", "Team|team"], ["Team", "Team (2)"]),
            (["a;b|", "a,b|"], ["a,b (2)", "a,b"]), (["Team|a;b", "Team|a,b"], ["Team", "Team (2)"]),
        })
        {
            string pst = Outlook(names.Select((n, i) => new Team(n.Split('|')[0], n.Split('|')[1], $"P{i}") { Folder = $"F{i}" }).ToArray()), profile = Export(pst);
            Assert.Equal(wanted, Books(profile).SelectMany(b => Query(b, "SELECT name FROM lists")).Select(l => l[0]));
            Assert.Equal(wanted.Any(w => w.Contains(" (", StringComparison.Ordinal) && !names.Contains(w + "|")), _codes.Contains("group-name-numbered"));
            Assert.DoesNotContain("readback-mismatch", _codes);
            string back = Assert.Single(Import(profile));
            Assert.Empty(_codes);
            Assert.Equal(names.Select(n => n.Split('|')[0]).Order(StringComparer.Ordinal), NamesOf(back));       // the numbers are only for Thunderbird
        }
    }

    [Fact]
    public void Of_two_groups_with_one_name_each_is_linked()
    {
        string pst = Outlook(new("Inner", "", "Ann"), new("Outer", "", "Cy", "@Inner"), new("INNER", "", "Zoe") { Folder = "More" }, new("Second", "", "Bo", "@INNER") { Folder = "More" });
        string profile = Export(pst);
        Assert.Equal("Cy, Ann", Expand(Books(profile), "Outer"));
        Assert.Equal("Bo, Zoe", Expand(Books(profile), "Second"));
        Assert.Equal(["group-link-card", "group-member-own-card", "group-name-numbered"], _codes);
        Assert.Equal(Shown(Groups(pst)), Shown(Groups(Assert.Single(Import(profile)))));
    }

    /// <summary>A person of the group can have the name and the address that the list has.</summary>
    [Fact]
    public void A_list_that_Thunderbird_would_take_for_a_person_gets_a_number()
    {
        string profile = Export(Outlook(new("Ann", "ann@example.com", "Ann", "Bo"), new("Bo", "team@example.com", "Bo")));
        Assert.Equal(["Ann (2)", "Bo"], Query(Books(profile).Single(), "SELECT name FROM lists").Select(l => l[0]));
        Assert.Equal("Ann, Bo", Expand(Books(profile), "Ann (2)"));
        Assert.DoesNotContain("readback-mismatch", _codes);
    }

    [Theory]
    [InlineData("a; b c", "UPDATE lists SET description = 'a; b c' WHERE name = 'Inner'")]     // the list is not found
    [InlineData("a; b c", "UPDATE lists SET description = 'a, b' WHERE name = 'Inner'")]       // a word is lost
    [InlineData("a; b c", "UPDATE lists SET description = 'a, b d' WHERE name = 'Inner'")]
    [InlineData("a; b c", "UPDATE lists SET description = 'a. b c' WHERE name = 'Inner'")]     // another change than ours
    [InlineData("a; b c", "UPDATE lists SET description = '' WHERE name = 'Inner'")]
    [InlineData("a; b c", "DELETE FROM continumail_group_values WHERE value LIKE 'X-CONTINUMAIL-VALUE:%'")]
    [InlineData("A note", "UPDATE lists SET description = 'A  note' WHERE name = 'Inner'")]
    [InlineData("A note", "UPDATE lists SET name = 'Innner' WHERE name = 'Inner'")]
    [InlineData("", "UPDATE lists SET name = 'INNER' WHERE name = 'Inner (2)'")]                // two that Thunderbird cannot tell apart
    public void The_check_of_an_export_finds_a_wrong_text_of_a_list(string notes, string fault)
    {
        string pst = Outlook(new("Inner", notes, "Ann"), new(notes.Length == 0 ? "Inner" : "Third", "", "Zoe")), book = Path.Combine(_dir, $"{Guid.NewGuid():N}.sqlite");
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            PSTFolder folder = file.TopOfPersonalFolders.FindChildFolder("Contacts");
            ContactExport.Write(file, folder, book, (_, _, _, _) => { }, null, new HashSet<string>());
            Assert.True(ContactReadback.Holds(file, folder, null, book, null, default));
            Change(book, fault);
            Assert.False(ContactReadback.Holds(file, folder, null, book, null, default));
        }
        finally { file.CloseFile(); }
    }

    private static List<string> NamesOf(string pst)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            static IEnumerable<PSTFolder> All(PSTFolder folder) => folder.GetChildFolders().SelectMany(All).Prepend(folder);
            return All(file.TopOfPersonalFolders).SelectMany(f => Enumerable.Range(0, f.MessageCount).Select(i => f.GetMessage(i).PC)).Where(pc => pc.GetStringProperty(PropertyID.PidTagMessageClass) == "IPM.DistList").Select(pc => pc.GetStringProperty(PropertyID.PidTagDisplayName)).Order(StringComparer.Ordinal).ToList();
        }
        finally { file.CloseFile(); }
    }

    private static string NotesOf(string pst, string name)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            static IEnumerable<PSTFolder> All(PSTFolder folder) => folder.GetChildFolders().SelectMany(All).Prepend(folder);
            return All(file.TopOfPersonalFolders).SelectMany(f => Enumerable.Range(0, f.MessageCount).Select(i => f.GetMessage(i).PC)).Single(pc => pc.GetStringProperty(PropertyID.PidTagMessageClass) == "IPM.DistList" && pc.GetStringProperty(PropertyID.PidTagDisplayName) == name).GetStringProperty(PropertyID.PidTagBody) ?? "";
        }
        finally { file.CloseFile(); }
    }

    // ---- What a user changes in Thunderbird ----

    [Fact]
    public void A_changed_member_of_the_inner_list_is_one_of_the_outer_list_too()
    {
        string profile = Export(Outlook(Teams("Inner: Ann, Ben; Outer: Cy, @Inner", ""))), book = Books(profile).Single();
        Change(book, "DELETE FROM list_cards WHERE card = (SELECT card FROM properties WHERE name = 'DisplayName' AND value = 'Ben')");
        string pst = Assert.Single(Import(profile));
        Assert.Equal("Inner: Ann; Outer: Cy, @Inner", Shown(Groups(pst)));
        Assert.Equal(["Ben"], People(pst));      // nothing else would have the person
        Assert.Equal("Cy, Ann", Expand(Books(Export(pst)), "Outer"));
    }

    [Theory]
    [InlineData("UPDATE lists SET name = 'Renamed' WHERE name = 'Inner'")]
    [InlineData("UPDATE lists SET description = 'New' WHERE name = 'Inner'")]
    [InlineData("DELETE FROM lists WHERE name = 'Inner'")]
    public void A_card_that_no_longer_fits_stays_a_member_and_is_said(string change)
    {
        string profile = Export(Outlook(Teams("Inner: Ann, Ben; Outer: Cy, @Inner", ""))), book = Books(profile).Single();
        Change(book, change);
        Assert.Equal("Cy, Inner", Expand(Books(profile), "Outer"));
        string pst = Assert.Single(Import(profile));
        Assert.Contains("group-link-broken", _codes);
        Assert.Equal("Cy, Inner", Groups(pst)["Outer"]);
        Assert.DoesNotContain("Inner", People(pst));     // the user has no such contact
        Assert.Equal("Cy, Inner", Expand(Books(Export(pst)), "Outer"));
    }

    [Fact]
    public void A_list_and_its_card_that_both_got_the_new_name_are_linked()
    {
        string profile = Export(Outlook(Teams("Inner: Ann; Outer: Cy, @Inner", ""))), book = Books(profile).Single();
        Change(book, "UPDATE lists SET name = 'New' WHERE name = 'Inner'");
        Change(book, "UPDATE properties SET value = replace(value, 'Inner', 'New') WHERE card = (SELECT card FROM properties WHERE name = 'DisplayName' AND value = 'Inner')");
        string pst = Assert.Single(Import(profile));
        Assert.Equal("New: Ann; Outer: Cy, @New", Shown(Groups(pst)));
        Assert.Empty(People(pst));       // it says nothing beside the link
    }

    [Fact]
    public void A_link_that_was_taken_out_of_its_list_is_no_contact_and_is_said()
    {
        string profile = Export(Outlook(Teams("Inner: Ann; Outer: Cy, @Inner", ""))), book = Books(profile).Single();
        Change(book, "DELETE FROM list_cards WHERE card = (SELECT card FROM properties WHERE name = 'DisplayName' AND value = 'Inner')");
        string pst = Assert.Single(Import(profile));
        Assert.Equal("Inner: Ann; Outer: Cy", Shown(Groups(pst)));
        Assert.Empty(People(pst));
        Assert.Equal(["group-link-removed"], _codes);
    }

    /// <summary>It looks like a contact that nobody needs. Without it a mail to the outer list goes to fewer people.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]        // the place in the list is still there
    public void A_link_whose_card_was_deleted_is_said(bool place)
    {
        string profile = Export(Outlook(Teams("Inner: Ann; Outer: Cy, @Inner; Other: @Inner", ""))), book = Books(profile).Single(), card = Query(book, "SELECT card FROM properties WHERE name = 'DisplayName' AND value = 'Inner'").Single()[0];
        if (place) Change(book, $"DELETE FROM list_cards WHERE card = '{card}'");
        Change(book, $"DELETE FROM properties WHERE card = '{card}'");
        string pst = Assert.Single(Import(profile));
        Assert.Equal("Inner: Ann; Other: ; Outer: Cy", Shown(Groups(pst)));
        Assert.Empty(People(pst));
        Assert.Equal(["group-link-removed"], _codes);
    }

    /// <summary>What the user put into it is not lost, whether it still fits a list or not.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_link_card_that_a_user_made_a_contact_of_is_one(bool fits)
    {
        string profile = Export(Outlook(Teams("Inner: Ann; Outer: Cy, @Inner", ""))), book = Books(profile).Single();
        const string card = "card = (SELECT card FROM properties WHERE name = 'DisplayName' AND value = 'Inner')";
        Change(book, $"UPDATE properties SET value = {(fits ? "replace(value, 'END:VCARD', 'NOTE:Mine' || char(13) || char(10) || 'END:VCARD')" : "replace(value, ':Inner', ':bo@example.com')")} WHERE name = '_vCard' AND {card}");
        string pst = Assert.Single(Import(profile));
        Assert.Equal([fits ? "Inner" : "bo@example.com"], People(pst));
        Assert.Equal(fits ? "Cy, @Inner" : "Cy, bo@example.com", Groups(pst)["Outer"]);
        Assert.Equal(!fits, _codes.Contains("group-link-broken"));
    }

    /// <summary>In one address book the first of two lists counts, as in Thunderbird. Between two books that is not known.</summary>
    [Fact]
    public void A_second_list_with_the_name_does_not_take_the_place_of_the_first()
    {
        string profile = Export(Outlook(new("Inner", "", "Ann"), new("Outer", "", "Cy", "@Inner"), new("Third", "", "Zoe"), new("Far", "", "Eve") { Folder = "More" }));
        Change(Books(profile)[0], "UPDATE lists SET name = 'inner' WHERE name = 'Third'");
        Assert.Equal("Cy, Ann", Expand(Books(profile), "Outer"));
        Assert.Equal("Cy, @Inner", Groups(Assert.Single(Import(profile)))["Outer"]);
        Change(Books(profile)[1], "UPDATE lists SET name = 'INNER' WHERE name = 'Far'");
        string pst = Assert.Single(Import(profile));
        Assert.Contains("group-link-lost", _codes);
        Assert.Equal("Cy, Inner", Groups(pst)["Outer"]);
        Assert.DoesNotContain("Inner", People(pst));
    }

    /// <summary>Whoever made the card, a mail goes to the people of the list. The card itself is one of the user, so it stays.</summary>
    [Fact]
    public void A_card_of_the_user_that_Thunderbird_takes_for_a_list_is_a_link_and_a_contact()
    {
        string profile = Export(Outlook(Teams("Inner: Ann; Outer: Cy, @Inner", "A note"))), book = Books(profile).Single();
        Change(book, "UPDATE properties SET value = replace(value, 'X-CONTINUMAIL-', 'X-OTHER-') WHERE name = '_vCard'");
        string pst = Assert.Single(Import(profile));
        Assert.Equal("Inner: Ann; Outer: Cy, @Inner", Shown(Groups(pst)));
        Assert.Contains("Inner", People(pst));
    }

    // ---- Several PST files ----

    [Theory]
    [InlineData(true, "Inner: Ann, @Outer; Outer: Cy, @Inner")]      // room for both together
    [InlineData(false, "Inner: Ann, Cy; Outer: Cy, Ann")]             // each has a file of its own
    public void Linked_groups_stay_in_one_part_or_are_replaced(bool room, string wanted)
    {
        ContactRecord ann = new() { DisplayName = "Ann", Emails = { "ann@example.com" } }, cy = new() { DisplayName = "Cy", Emails = { "cy@example.com" } };
        ContactGroup inner = new() { Name = "Inner", Uid = "i" }, outer = new() { Name = "Outer", Uid = "o" };
        inner.Members.AddRange([ann, new() { DisplayName = "Outer", Emails = { "Outer" }, Inner = outer }]);
        outer.Members.AddRange([cy, new() { DisplayName = "Inner", Emails = { "Inner" }, Inner = inner }]);
        long empty = PSTFile.EmptyStoreSizeBytes;
        var plan = new PstOutputPlan { Name = "Split", MaxSizeBytes = room ? empty + 6000 : empty + 2700 };
        PlannedContact Of(ContactGroup g) => new() { TargetFolderPath = ["Contacts"], Group = g };
        // Before them there is as much as one part can have.
        PlannedContact[] all = [new() { TargetFolderPath = ["Contacts"], Contact = ann }, new() { TargetFolderPath = ["Contacts"], Contact = cy }, Of(inner), Of(outer)];
        var writer = new PstWriter(); var report = new ConversionReport();
        List<string> parts = writer.WritePlan(plan, [], all, [], [], [], [], [], _dir, report).ToList();
        PstReadback.Compare(parts, writer.Expected, report, default, writer.ExpectedCategories, false, writer.ExpectedViews);
        Assert.Equal(wanted, string.Join("; ", parts.Select(p => Shown(Groups(p))).Where(t => t.Length > 0).Order(StringComparer.Ordinal)));
        Assert.Equal(room ? [] : ["group-link-lost"], report.IssueSummary.Select(i => i.Code).Distinct());
    }
}
