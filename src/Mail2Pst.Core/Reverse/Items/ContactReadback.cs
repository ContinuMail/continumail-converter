// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Contacts;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;
using Microsoft.Data.Sqlite;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>
/// Whether a finished address book holds the contacts and groups of its folder. The book is read as the import reads it and the
/// PST is read anew. What a card shows must be what Outlook has, and with the values beside the card every stored value must
/// come back as it is. Nothing of the writing is used.
/// </summary>
internal static class ContactReadback
{
    /// <param name="rows">As in <see cref="ContactExport.Write"/>.</param>
    /// <param name="sqlitePath">It is missing when the folder has nothing to carry.</param>
    /// <param name="groupsOfAll">Those of all folders of the export. Null when this folder is all of it.</param>
    /// <param name="books">All address books of the export. A group can have one of another folder in it.</param>
    /// <param name="inNotes">As in <see cref="ContactItemReader"/>.</param>
    /// <returns>False when anything is missing, is another one, or cannot be read. What the export reports as lost is not looked for.</returns>
    internal static bool Holds(PSTFile file, PSTFolder folder, IReadOnlySet<int>? rows, string sqlitePath, Lazy<DirectoryAddresses>? directory, CancellationToken token, long mostFiles = ContactItemReader.MostFiles, GroupIndex? groupsOfAll = null, IReadOnlyList<string>? books = null, bool inNotes = false)
    {
        try
        {
            groupsOfAll ??= new GroupIndex(file, [(folder, rows)], directory);
            // The members of a group can be contacts, plain addresses, and those of other groups. So this one part is read as the export reads it.
            List<ExportedContact> anew = ContactItemReader.Read(file, folder, (_, _, _, _) => { }, directory, new HashSet<string>(StringComparer.Ordinal), rows, mostFiles, groupsOfAll, inNotes);
            List<MessageObject> items = Items(file, folder, rows, token);
            ILookup<bool, MessageObject> kinds = items.ToLookup(i => i.PC.GetStringProperty(PropertyID.PidTagMessageClass)!.StartsWith("IPM.DistList", StringComparison.OrdinalIgnoreCase));
            List<MessageObject> people = [.. kinds[false]], teams = [.. kinds[true]];
            if (!File.Exists(sqlitePath)) return items.Count == 0;
            if (!IsWhole(sqlitePath, out int cards, out int lists)) return false;

            List<ContactReadResult> results = new SqliteAddressBookReader().Read(new AddressBook { Path = sqlitePath }).ToList();
            if (results.Exists(r => !r.Success || r.Warnings.Classified().Any(w => w.Code is "contact-values-outdated" or ItemInventory.Code or "vcard-parse-fallback"))) return false;
            List<ContactRecord> contacts = results.Select(r => r.Contact).OfType<ContactRecord>().Where(c => !c.IsLink).ToList();
            List<ContactGroup> groups = results.Select(r => r.Group).OfType<ContactGroup>().ToList();
            int own = groups.SelectMany(g => g.Members).Except(contacts, ReferenceEqualityComparer.Instance).Count();
            if (contacts.Count != people.Count || groups.Count != teams.Count || cards != contacts.Count + own || lists != groups.Count) return false;

            Dictionary<uint, List<string>> notes = anew.Where(i => i.Contact is not null && i.NodeId != 0).ToDictionary(i => i.NodeId, i => i.Kept.ToList());
            Dictionary<ushort, string> names = ContactValues.Names(file);
            for (int i = 0; i < people.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var v = new ContactValues(people[i], names);
                if (!Shows(v, contacts[i], directory) || !notes.TryGetValue(people[i].NodeID.Value, out List<string>? lines) || !NoteLines.Hold(v, contacts[i].NoteLines, lines) || !HasFiles(people[i], contacts[i], mostFiles) || !ComesBack(v, ItemReadback.Expected(contacts[i]), contacts[i].OfOutlook, contacts[i])) return false;
            }
            List<ContactGroup> wanted = anew.Select(i => i.Group).OfType<ContactGroup>().ToList();
            List<ContactRecord> known = anew.Where(i => i.Contact is not null && i.NodeId != 0).Select(i => i.Contact!).ToList();
            if (wanted.Count != teams.Count) return false;
            List<(string Name, string About)> all = (books ?? [sqlitePath]).SelectMany(ListsOf).ToList();
            // Thunderbird finds each list, and never another one.
            if (!all.TrueForAll(l => ListAddress.IsFound(l.Name, l.About)) || all.Select(l => $"{l.Name}\n{(l.About.Length == 0 ? l.Name : l.About)}").Distinct(StringComparer.OrdinalIgnoreCase).Count() != all.Count) return false;
            for (int i = 0; i < teams.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var v = new ContactValues(teams[i], names);
                if (!Shows(v, groups[i], groupsOfAll.ListOf(teams[i].NodeID.Value, v)) || !HasMembers(v, groups[i], contacts, wanted[i], known) || !HasLinks(file, folder, names, groups[i], wanted[i], all, groupsOfAll) || !ComesBack(v, ItemReadback.Expected(groups[i]), groups[i].OfOutlook, null)) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or FormatException or InvalidOperationException or ArgumentException || MimeReconstructor.IsDamage(ex)) { return false; }
    }

    /// <summary>The contacts and groups in their order. A damaged one is not in the book, and the export says so.</summary>
    private static List<MessageObject> Items(PSTFile file, PSTFolder folder, IReadOnlySet<int>? rows, CancellationToken token)
    {
        var found = new List<MessageObject>();
        int count = folder.GetContentsTable()?.RowCount ?? 0;
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (rows?.Contains(i) == false) continue;
            try
            {
                MessageObject item = folder.GetMessage(i);
                StoredText.Prepare(item, folder);
                if (ContactItemReader.IsContactClass(item.PC.GetStringProperty(PropertyID.PidTagMessageClass) ?? "")) found.Add(item);
            }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { }
        }
        return found;
    }

    /// <summary>The file is not damaged, each card has one vCard with its own UID, and Thunderbird's copies of the names say the same.</summary>
    private static bool IsWhole(string path, out int cards, out int lists)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        List<string[]> Rows(string sql)
        {
            using SqliteCommand command = db.CreateCommand();
            command.CommandText = sql;
            using SqliteDataReader r = command.ExecuteReader();
            var rows = new List<string[]>();
            while (r.Read()) rows.Add([.. Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "" : KeptValues.WithoutFiles(r.GetString(i)))]);      // the files are compared by themselves
            return rows;
        }
        cards = lists = 0;
        if (Rows("PRAGMA integrity_check") is not [["ok"]] || Rows("PRAGMA user_version") is not [["4"]]) return false;
        List<IGrouping<string, string[]>> all = Rows("SELECT card, name, value FROM properties ORDER BY rowid").GroupBy(r => r[0]).ToList();
        cards = all.Count;
        List<string> named = Rows("SELECT uid FROM lists").ConvertAll(r => r[0]);
        lists = named.Count;
        HashSet<string> ofCards = all.Select(c => c.Key).ToHashSet(StringComparer.Ordinal), ofLists = named.ToHashSet(StringComparer.Ordinal);
        if (ofCards.Contains("") || ofLists.Contains("") || ofLists.Count != lists || ofCards.Overlaps(ofLists)) return false;
        if (Rows("SELECT list, card FROM list_cards").Any(r => !ofLists.Contains(r[0]) || !ofCards.Contains(r[1]))) return false;
        foreach (var card in all)
        {
            if (card.Select(r => r[1]).Distinct(StringComparer.Ordinal).Count() != card.Count()) return false;
            Dictionary<string, string> values = card.ToDictionary(r => r[1], r => r[2], StringComparer.Ordinal);
            if (!values.TryGetValue("_vCard", out string? text) || VCardText.Parse(text) is not { } lines || lines.Where(l => l.Name == "UID").ToList() is not [{ } uid] || uid.Text != card.Key || lines.Find(l => l.Name == "VERSION")?.Text != "4.0") return false;
            if (lines.SelectMany(l => l.Values("VALUE")).Any(kind => kind.ToUpperInvariant() is not ("TEXT" or "DATE" or "URI"))) return false;
            string One(string name, int which = 0) => lines.Where(l => l.Name == name).ElementAtOrDefault(which)?.Value ?? "";
            static string List(string text) => Words(string.Join(' ', VCardText.Split(text, ',').Select(VCardText.Unescape)));
            string Copy(string name) => Words(values.GetValueOrDefault(name) ?? "");
            List<string> parts = VCardText.Split(One("N"), ';');
            if (Copy("DisplayName") != Words(VCardText.Unescape(One("FN"))) || Copy("LastName") != List(parts[0]) || Copy("FirstName") != List(parts.ElementAtOrDefault(1) ?? "") || Copy("NickName") != List(One("NICKNAME"))
                || Copy("PrimaryEmail") != Words(VCardText.Unescape(One("EMAIL"))) || Copy("SecondEmail") != Words(VCardText.Unescape(One("EMAIL", 1)))) return false;
        }
        return true;
    }

    private static string Words(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>A text as a card can have it.</summary>
    private static string Form(string? text) => (ContactValues.Clean(text) ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();
    private static bool Same(string? stored, string? shown) => Form(stored) == Form(shown);

    /// <summary>What Thunderbird shows, against what Outlook shows.</summary>
    private static bool Shows(ContactValues v, ContactRecord c, Lazy<DirectoryAddresses>? directory)
    {
        (string Key, string? Shown)[] texts =
        [
            ("3001", c.DisplayName), ("3A45", c.NamePrefix), ("3A06", c.GivenName), ("3A44", c.MiddleName), ("3A11", c.Surname), ("3A05", c.NameSuffix), ("3A4F", c.Nickname),
            ("3A16", c.CompanyName), ("3A17", c.JobTitle), ("3A18", c.Department), ("3A46", c.Profession),
            ("3A1C", c.MobilePhone), ("3A21", c.PagerNumber), ("3A24", c.BusinessFax), ("3A25", c.HomeFax), ("3A23", c.OtherFax),
            ("3A50", c.PersonalHomePage), ("A8062", c.InstantMessaging), ("3A0C", c.Language), ("A804F", c.Custom[0]), ("A8050", c.Custom[1]), ("A8051", c.Custom[2]), ("A8052", c.Custom[3]), ("3A19", c.BusinessAddress?.Extended),
        ];
        // Another value than the one of Outlook is there only when the item has it in a field of the import.
        HashSet<string> noted = v.Keys.Where(k => k.StartsWith(ContactValues.Field, StringComparison.Ordinal)).Select(k => Form(v.Raw(k))).ToHashSet(StringComparer.Ordinal);
        bool Is(string? stored, string? shown) => Form(stored).Length == 0 && noted.Contains(Form(shown)) || Same(stored, shown);
        if (!texts.All(t => Is(v.Raw(t.Key), t.Shown)) || !Is(v.Text("A802B") ?? v.Text("3A51") ?? (KeptValues.IsWholeAddress(v.Text("3A4C") ?? "") ? v.Raw("3A4C") : null), c.Webpage)) return false;
        // A card has the numbers of a kind in their order, and no first and second place.
        static IEnumerable<string> There(params string?[] numbers) => numbers.Select(Form).Where(n => n.Length > 0);
        bool AreThere(IEnumerable<string> stored, IEnumerable<string> shown) => shown.Take(stored.Count()).SequenceEqual(stored) && shown.Skip(stored.Count()).All(noted.Contains);
        if (!AreThere(There(v.Raw("3A08"), v.Raw("3A1B")), There(c.BusinessPhone, c.BusinessPhone2)) || !AreThere(There(v.Raw("3A09"), v.Raw("3A2F")), There(c.HomePhone, c.HomePhone2))) return false;
        foreach (int place in new[] { 0x3A57, 0x3A1E, 0x3A2D, 0x3A4B, 0x3A2E, 0x3A02, 0x3A1D, 0x3A2C, 0x3A1A, 0x3A48, 0x3A4E, 0x3A30, 0x3A43, 0x802C, 0x802D, 0x80D8 })
            if (!Is(v.Raw((place >= 0x8000 ? "A" : "") + place.ToString("X4")), c.Places.GetValueOrDefault(place))) return false;
        // The import shows one of the numbers that have only a field as the other phone too. It can be another one the next time, or be there once.
        bool IsNoted(string? number) => noted.Contains(Form(number)) && c.UserFields.Select(f => f.Value).Concat(c.Places.Values).Concat([c.BusinessPhone, c.BusinessPhone2, c.HomePhone, c.HomePhone2, c.MobilePhone, c.PagerNumber, c.BusinessFax, c.HomeFax, c.OtherFax]).Any(n => Same(n, number));
        if (!Is(v.Raw("3A1F"), c.OtherPhone) && !(IsNoted(v.Raw("3A1F")) && (Form(c.OtherPhone).Length == 0 || noted.Contains(Form(c.OtherPhone))))) return false;
        if (!IsAddress(c.HomeAddress, "A801A", "3A5D", "3A59", "3A5C", "3A5B", "3A5A", "3A5E") || !IsAddress(c.BusinessAddress, "A801B", "A8045", "A8046", "A8047", "A8048", "A8049", "A804A")
            || !IsAddress(c.OtherAddress, "A801C", "3A63", "3A5F", "3A62", "3A61", "3A60", "3A64")) return false;
        if (!IsDay("3A42", "A80DE", c.Birthday) || !IsDay("3A41", "A80DF", c.Anniversary)) return false;
        if ((v.Number("3A4D") is 1 or 2 ? v.Number("3A4D") : null) != c.Gender) return false;
        // To Outlook "Red" and "red" are one category, so the import takes the first.
        if (!TagIdentity.Divide(v.Texts("S:Keywords").ToList()).Categories.Select(Form).Distinct(StringComparer.OrdinalIgnoreCase).SequenceEqual(c.Categories.Select(Form)) || !v.Texts("3A58").Select(Form).SequenceEqual(c.Children.Select(Form))) return false;
        if (v.Time("3008") is { } changed && changed > DateTime.UnixEpoch && (c.ModifiedUtc is not { } then || changed.Ticks / TimeSpan.TicksPerSecond != then.Ticks / TimeSpan.TicksPerSecond)) return false;
        return HasNotes(v, c.Notes) && AreThere(Mails(), c.Emails.Select(Form));

        bool IsAddress(PostalAddress? a, string whole, params string[] keys)
        {
            string?[] shown = [a?.City, a?.State, a?.PostalCode, a?.Country, a?.PoBox];
            string street = Form(v.Raw(keys[0]));
            if (keys.Append(whole).All(k => Form(v.Raw(k)).Length == 0)) return shown.Append(a?.Street).All(p => Form(p).Length == 0 || noted.Any(n => n.Contains(Form(p), StringComparison.Ordinal)));
            if (keys.All(k => Form(v.Raw(k)).Length == 0)) return Same(v.Raw(whole), a?.Street) && shown.All(string.IsNullOrEmpty);
            // The import puts the second part of an address in front of the street, and has it in a field too.
            return (street == Form(a?.Street) || noted.Contains(Form(a?.Extended)) && street == Form($"{Form(a?.Extended)}\n{a?.Street}")) && keys.Skip(1).Zip(shown).All(p => Same(v.Raw(p.First), p.Second));
        }

        bool IsDay(string instant, string plain, DateTimeOffset? shown) => ContactDay.Of(v.Time(instant), v.Time(plain), out _) == shown?.DateTime.Date;

        IEnumerable<string> Mails()
        {
            foreach (string block in new[] { "A808", "A809", "A80A" })
            {
                string? type = v.Text(block + "2"), address = v.Text(block + "3"), smtp = v.Text(block + "4");
                byte[]? entry = v.Bytes(block + "5");
                bool exchange = type?.Equals("EX", StringComparison.OrdinalIgnoreCase) == true, internet = type is null || type.Equals("SMTP", StringComparison.OrdinalIgnoreCase);
                if (!exchange && !internet || address is null && smtp is null && entry is null) continue;       // Thunderbird has only internet addresses, and the report says so
                string? found = internet && address is not null && !DirectoryAddresses.IsDirectoryName(address) ? address
                    : PstMailReader.IsMailbox(smtp) ? smtp
                    : internet && address is null ? ContactGroupReader.OneOff(entry) is { Type: "SMTP", Address.Length: > 0 } typed ? typed.Address : null
                    : DirectoryAddresses.Resolve(directory ?? new(() => new DirectoryAddresses()), address, () => entry, () => null).Address;
                if (found is not null) yield return Form(found);
            }
        }
    }

    // The three texts can say different things, and then the one that Outlook shows counts.
    private static bool HasNotes(ContactValues v, string? shown)
    {
        List<string> texts = [Form(v.Raw("1000"))];
        if (v.Bytes("1009") is { Length: > 0 } packed && RtfBodyConverter.Convert(packed, null) is { } rtf) texts.Add(Form(RtfBodyConverter.TextIn(rtf)));
        if (v.Bytes("1013") is { Length: > 0 } page) texts.Add(Form(RtfBodyConverter.TextIn(new RtfBody(v.Has("1013", PropertyTypeName.PtypBinary) ? Encoding.UTF8.GetString(page) : v.Text("1013") ?? "", null, true))));
        texts.RemoveAll(t => t.Length == 0);
        return texts.Count == 0 ? Form(shown).Length == 0 : texts.Contains(Form(shown));
    }

    private static bool HasFiles(MessageObject item, ContactRecord c, long most)
    {
        var there = c.FilesOfOutlook.Select(f => { using Stream s = f.Content.OpenRead(); return Convert.ToHexString(SHA256.HashData(s)); }).ToList();
        if (c.Photo is { } photo) there.Insert(0, Convert.ToHexString(SHA256.HashData(photo.Bytes)));
        long size = 0;
        bool pictured = false;
        for (int i = 0; i < item.AttachmentCount; i++)
        {
            PropertyContext a = item.GetAttachmentObject(i).PC;
            if (ContactItemReader.LengthOf(a) is not { } length) continue;     // reported as left out
            string name = a.GetStringProperty(PropertyID.PidTagAttachLongFilename) ?? a.GetStringProperty((PropertyID)0x3704) ?? "";
            bool picture = !pictured && length > 0 && (a.GetBooleanProperty(PropertyID.PidTagAttachmentContactPhoto) == true || name.StartsWith("ContactPicture.", StringComparison.OrdinalIgnoreCase));
            if (picture) pictured = true;
            else if (size + length > most) continue;                 // this too
            else size += length;
            using Stream content = a.OpenExternalRecordData(a.GetRecordByPropertyID(PropertyID.PidTagAttachData));
            if (picture && c.Photo is null || !there.Remove(Convert.ToHexString(SHA256.HashData(content)))) return false;
        }
        return there.Count == 0;
    }

    /// <summary>The list has the texts of the rule, and by themselves they still have each word of the group in its order.</summary>
    private static bool Shows(ContactValues v, ContactGroup g, GroupIndex.Listed listed)
    {
        string? name = new[] { "A8053", "3001", "0037", "A8005" }.Select(v.Text).FirstOrDefault(t => !string.IsNullOrEmpty(t)), notes = ContactGroupReader.Notes(v);
        string shown = g.Description ?? "", own = listed.Number > 1 ? g.Name[..^$" ({listed.Number})".Length] : g.Name;
        return g.Name == listed.Name && shown == (listed.Description ?? "") && (HasWords(name ?? own, own, listed.Title.IsCut) || own == ListAddress.Unnamed && HasWords(name ?? "", "", false)) && HasWords(notes ?? "", shown, listed.Notes?.IsCut == true)
            && (ListAddress.IsFound(name ?? "", notes) && listed.Number == 1 ? g.Name == name && Form(shown) == Form(notes) : true) && Same(v.Raw(ContactValues.Field + "Nickname"), g.Nickname);
    }

    private static bool HasWords(string text, string shown, bool isCut)
    {
        // An @ can have become " at ", and signs can have become others.
        static string Words(string t) => string.Concat(t.Replace("@", " at ", StringComparison.Ordinal).EnumerateRunes().Where(r => Rune.IsLetterOrDigit(r) || Rune.GetUnicodeCategory(r) is System.Globalization.UnicodeCategory.MathSymbol or System.Globalization.UnicodeCategory.CurrencySymbol or System.Globalization.UnicodeCategory.OtherSymbol && r.Value is not ('<' or '>' or 0x2800)));
        string all = Words(text), there = Words(shown);
        return isCut ? all.StartsWith(there, StringComparison.Ordinal) && shown.EndsWith('\u2026') : all == there;
    }

    private static bool HasMembers(ContactValues v, ContactGroup g, List<ContactRecord> contacts, ContactGroup wanted, List<ContactRecord> known)
    {
        static string Said(ContactRecord c) => $"{Words(ContactWriter.MemberName(c))}\n{Form(c.Emails.FirstOrDefault())}";
        if (!g.Members.Select(m => (contacts.IndexOf(m), Said(m))).SequenceEqual(wanted.Members.Select(m => (known.IndexOf(m), Said(m))))) return false;
        // Read once more in the simplest way: each internet address beside a member is the one of a card in the list.
        if (v.Bytes("A8064") is { Length: > 0 }) return true;
        var mails = g.Members.SelectMany(m => m.Emails).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ContactValues.Many(v.Bytes("A8054")).Select(ContactGroupReader.OneOff).All(p => p is not { Type: "SMTP" } || !PstMailReader.IsMailbox(p.Address) || mails.Contains(p.Address));
    }

    private static List<(string Name, string About)> ListsOf(string path)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        using SqliteCommand command = db.CreateCommand();
        command.CommandText = "SELECT name, description FROM lists";
        using SqliteDataReader r = command.ExecuteReader();
        var lists = new List<(string, string)>();
        while (r.Read()) lists.Add((r.IsDBNull(0) ? "" : r.GetString(0), r.IsDBNull(1) ? "" : r.GetString(1)));
        return lists;
    }

    /// <summary>
    /// Thunderbird takes the card of a group in a group for one list of the export, and for no other one, and this list says what
    /// the group of the link says in the PST.
    /// </summary>
    private static bool HasLinks(PSTFile file, PSTFolder folder, Dictionary<ushort, string> names, ContactGroup g, ContactGroup wanted, List<(string Name, string About)> lists, GroupIndex index)
    {
        for (int i = 0; i < g.Members.Count; i++)
        {
            uint node = wanted.Members[i].InnerNode;
            if (g.Members[i].IsLink != (node != 0)) return false;
            if (node == 0) continue;
            if (g.Members[i].AsMember is not { } says) return false;
            var found = lists.Where(l => l.Name.Equals(says.Name, StringComparison.OrdinalIgnoreCase) && (l.About.Length == 0 ? l.Name : l.About).Equals(says.Address, StringComparison.OrdinalIgnoreCase)).ToList();
            if (found is not [var one]) return false;
            MessageObject inner = MessageObject.GetMessage(file, new NodeID(node));
            StoredText.Prepare(inner, folder);
            var v = new ContactValues(inner, names);
            if (!Shows(v, new ContactGroup { Name = one.Name, Description = one.About, Nickname = v.Raw(ContactValues.Field + "Nickname") }, index.ListOf(node, v))) return false;
        }
        return true;
    }

    // The members have a check of their own.
    private static readonly HashSet<string> OfMembers = ["A8054", "A8055", "A804C", "A8064"];

    /// <summary>With the values beside the card, an import gives back each stored value, and no other ones.</summary>
    /// <param name="expected">What the import makes of the card.</param>
    /// <param name="own">The values that it takes from beside the card.</param>
    private static bool ComesBack(ContactValues v, List<string> expected, List<MeetingValue> own, ContactRecord? c)
    {
        ILookup<string, string> made = ContactAccount.Made(expected);
        Dictionary<string, MeetingValue> taken = own.ToDictionary(KeptValues.KeyOf, StringComparer.Ordinal);
        const string uid = "S:" + ContactWriter.UidName;
        bool imported = v.Keys.Contains(uid);
        // The import can give one of its fields another number.
        static IEnumerable<string> Lines(string? text) => (text ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        bool IsField(string key) => key.StartsWith(ContactValues.Field, StringComparison.Ordinal);
        HashSet<string> fields = v.Keys.Where(IsField).SelectMany(k => Lines(v.Raw(k)).Append(v.Raw(k) ?? "").Select(t => ContactAccount.Field(k, t))).ToHashSet(StringComparer.Ordinal), back = expected.Where(IsField).Select(l => ContactAccount.Field(l[..l.IndexOf('=')], l[(l.IndexOf('=') + 1)..])).ToHashSet(StringComparer.Ordinal);
        foreach (string key in v.Keys)
        {
            if (ContactAccount.IsTechnical(key) && key != "001A" || key == uid || OfMembers.Contains(key) || (taken.TryGetValue(key, out MeetingValue? one) ? v.Whole(key)?.ToLine() == one.ToLine() : ContactAccount.IsExact(v, key, made)) || ContactAccount.IsBlank(v, key) && !made.Contains(key)) continue;
            if (key == "001A" ? v.Raw(key) is "IPM.Contact" or "IPM.DistList" : v.Whole(key) is null) continue;     // the second is reported as omitted
            if (IsField(key) && (back.Contains(ContactAccount.Field(key, v.Raw(key) ?? "")) || Lines(v.Raw(key)).All(part => back.Contains(ContactAccount.Field(key, part)))) || key == "C8540" && ItemReadback.FieldNames(v.Bytes(key)!).All(n => IsField("S:" + n))) continue;
            if (imported && (key == "3007" && !v.Keys.Contains("0E06") || key == "3A1F" && c?.UserFields.Exists(f => Same(f.Value, v.Raw(key))) == true)) continue;
            return false;
        }
        return expected.TrueForAll(l => l.IndexOf('=') is var at && l[..at] is var key && (v.Keys.Contains(key) || key == uid || l == "0037=" || OfMembers.Contains(key) || ContactAccount.IsUsual(key) || KeptValues.Absent(key) is null
            || IsField(key) && fields.Contains(ContactAccount.Field(key, l[(at + 1)..]))));
    }
}
