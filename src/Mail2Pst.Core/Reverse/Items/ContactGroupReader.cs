// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Contacts;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>
/// Contact groups (MS-OXOCNTC 2.2.2). A list of Thunderbird has cards of its own address book as members, and no lists. So a
/// member that is no contact of the folder gets a card. A group in a group gets one that Thunderbird takes for its list, see
/// <see cref="GroupIndex"/>. When that is not certain, it is replaced by its members.
/// </summary>
internal sealed class ContactGroupReader(ContactItemReader.Context context, List<ExportedContact> contacts, ISet<string> uids)
{
    private const int MaxDepth = 16, MaxMembers = 100_000;
    private static readonly byte[] Wrapped = Convert.FromHexString("C091ADD3519DCF11A4A900AA0047FAA4"), Plain = Convert.FromHexString("812B1FA4BEA310199D6E00DD010F5402");
    // The list has the members. The entries here name the contacts by their numbers in this PST.
    private static readonly HashSet<string> Members = ["A8054", "A8055", "A804C", "A8064", "S:" + ContactWriter.UidName];
    // The list has them too. What they say beyond it is found below.
    private static readonly HashSet<string> Names = ["3001", "0037", "0070", "1000", "1009", "A8005", "A8053"];

    internal sealed record Person(string Name, string Type, string Address);
    private sealed record Member(byte[] Entry, byte[]? OneOff);

    private readonly Dictionary<uint, ContactRecord> _byNode = contacts.Where(c => c.Contact is not null).ToDictionary(c => c.NodeId, c => c.Contact!);
    private readonly HashSet<ContactRecord> _first = contacts.Where(c => c.IsFirstMail).Select(c => c.Contact!).ToHashSet<ContactRecord>(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(string, string), ContactRecord> _own = [];
    private readonly List<ExportedContact> _cards = [];
    private readonly Dictionary<uint, MessageObject> _groups = [];
    private readonly Dictionary<uint, ContactRecord?> _links = [];
    private bool _trying;

    public List<ExportedContact> Read(List<(uint Node, MessageObject Item)> groups, Action<Exception, string, string> failed)
    {
        var found = new List<ExportedContact>();
        foreach (var (node, item) in groups) _groups[node] = item;
        foreach (var (node, item) in groups)
            try { found.Add(Group(node, item)); }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { failed(ex, "contact-group-unreadable", $"A contact group could not be read ({ex.GetType().Name})."); }
        return [.. found, .. _cards];
    }

    /// <summary>Fails when the group cannot be read. Those in it do not count.</summary>
    public void Try(uint node, MessageObject item)
    {
        _trying = true;
        Group(node, item);
    }

    internal static string? NameOf(ContactValues v) => (v.Text("A8053") ?? v.Text("3001") ?? v.Text("0037") ?? v.Text("A8005")) is { Length: > 0 } name ? name : null;

    private ExportedContact Group(uint node, MessageObject item)
    {
        context.Tally.Next();
        var v = new ContactValues(item, context.Names);
        string? name = NameOf(v), notes = Notes(v);
        GroupIndex.Listed list = context.Groups.ListOf(node, v);
        bool unnamed = name is null || list.IsUnnamed;
        if (unnamed) context.Tally.Add("contact-group-unnamed", "contact group(s) without a name got one, because Thunderbird needs it");
        var group = new ContactGroup { Name = list.Name, Description = list.Description };
        Tell(list, notes, unnamed);
        foreach (string key in v.Keys.Where(k => k.StartsWith(ContactValues.Field, StringComparison.Ordinal)))
            if (key[ContactValues.Field.Length..] == "Nickname") group.Nickname = v.Text(key);
            else if (key.StartsWith(ContactValues.Field + "Member without address", StringComparison.Ordinal)) context.Tally.Add("group-member-missing", "member(s) of contact groups had neither a name nor an address, so nothing says who they are");
            else if (v.Text(key) is { } text) group.UserFields.Add(new(key[ContactValues.Field.Length..], text));

        var seen = new HashSet<ContactRecord>(ReferenceEqualityComparer.Instance);
        foreach (ContactRecord? member in AllMembers(v, new HashSet<uint> { node }, 0))
            if (member is null) context.Tally.Add("group-member-missing", "member(s) of contact groups are contacts that are no longer in the PST, and nothing says who they are");
            else if (seen.Add(member)) group.Members.Add(member);
            else context.Tally.Add("group-member-twice", "member(s) were in a contact group more than once, and are now once in it", Reporting.IssueOrigin.Notice);

        var exported = new ExportedContact { NodeId = node, Group = group, Uid = ContactItemReader.UidOf(v, item, context, uids), Book = context.Book };
        group.Uid = exported.Uid;
        var kinds = new HashSet<(string Kind, string Key)>();
        var told = new List<string>();
        // Thunderbird has one kind of line end.
        List<string> expected = ItemReadback.Expected(new ContactGroup { Name = group.Name, Nickname = group.Nickname, Description = group.Description?.Replace("\r\n", "\n") });
        ILookup<string, string> made = ContactAccount.Made(expected);
        HashSet<string> more = Raw(v, name ?? list.Name).ToHashSet(StringComparer.Ordinal);
        foreach (string key in v.Keys.Where(k => !Members.Contains(k) && !ContactAccount.IsTechnical(k) && !k.StartsWith(ContactValues.Field, StringComparison.Ordinal)))
        {
            bool blank = ContactAccount.IsBlank(v, key);
            if (ContactAccount.IsExact(v, key, made) || blank && !made.Contains(key)) continue;
            if (key == "3007" && v.Raw("S:" + ContactWriter.UidName) is not null && !v.Keys.Contains("0E06") || key == "C8540" && ItemReadback.FieldNames(v.Bytes(key)!).All(n => ("S:" + n).StartsWith(ContactValues.Field, StringComparison.Ordinal))) continue;
            if (v.Whole(key) is { } whole) exported.Kept.Add(whole.ToLine());
            if (ContactAccount.SaysNothing(v, key)) continue;
            if (more.Contains(key) || !Names.Contains(key) && !ContactAccount.IsQuiet(key) && OutlookOwnValues.Reason(key, k => v.Keys.Contains(k) ? v.Whole(k) : null, notes) is null)
            {
                kinds.Add((ContactAccount.KindOf(key), key));
                told.Add(key);
            }
            else if (notes != list.Description && key is "1000" or "1009") told.Add(key);      // a description of the user takes its place, and the import says so
        }
        if (v.Raw("001A") is { } kind && !kind.Equals("IPM.DistList", StringComparison.OrdinalIgnoreCase) && v.Whole("001A") is { } form)
        {
            exported.Kept.Add(form.ToLine());
            kinds.Add(("form of its own", "001A"));
            told.Add("001A");
        }
        exported.Kept.AddRange(ContactAccount.Absent(v, expected, exported.Kept).ToList());
        if (exported.Kept.Count > 0) exported.Kept.Add(KeptValues.SealOf(KeptValues.OwnerOf(context.Book, exported.Uid), exported.Kept, told, expected));
        ContactAccount.Report(v, context.Tally, "contact group", kinds);
        if (item.AttachmentCount > 0) context.Tally.Add("contact-file-omitted", "contact group(s) with attached files, which were left out");
        return exported;
    }

    /// <summary>With some texts Thunderbird would not find the list when the user writes to it, so they are changed as little as possible.</summary>
    private void Tell(GroupIndex.Listed list, string? notes, bool unnamed)
    {
        const string why = "because Thunderbird would not find the list with it when you write to it";
        if (!unnamed && list.Title is { Changes.Length: > 0 } name) context.Tally.Add("group-name-changed", $"contact group(s) with a small change in the name, {why}: {name.Changes}", Reporting.IssueOrigin.Notice);
        if (list.Title.IsCut) context.Tally.Add("group-name-cut", $"contact group(s) whose name was cut at the end, {why}");
        if (list.Number > 1) context.Tally.Add("group-name-numbered", "contact group(s) with a number after the name, because Thunderbird would send mail for this list to another list or person of the same name", Reporting.IssueOrigin.Notice);
        if (list.Notes is null) { if (notes is not null) context.Tally.Add("group-notes-changed", "contact group(s) whose notes have nothing that can be seen, and are left out", Reporting.IssueOrigin.Notice); return; }
        if (list.Notes.Changes.Length > 0) context.Tally.Add("group-notes-changed", $"contact group(s) with a small change in the notes, {why}: {list.Notes.Changes}", Reporting.IssueOrigin.Notice);
        if (list.Notes.IsCut) context.Tally.Add("group-notes-cut", $"contact group(s) whose notes were cut at the end, {why}");
    }

    internal static string? Notes(ContactValues v)
    {
        if (v.Text("1000") is { } text) return text;
        return v.Bytes("1009") is { Length: > 0 } packed && RtfBodyConverter.Convert(packed, null) is { } rtf ? ContactValues.Clean(ContactItemReader.WithoutLastEnd(RtfBodyConverter.TextIn(rtf))) : null;
    }

    // The values that the list has in another form.
    private static IEnumerable<string> Raw(ContactValues v, string name)
    {
        foreach (string key in new[] { "A8053", "3001", "1000" }) if (v.Raw(key) is { } raw && ContactValues.Clean(raw) is var clean && (clean != raw && !string.IsNullOrWhiteSpace(raw) || key == "3001" && clean != name)) yield return key;
        foreach (string key in new[] { "A8005", "0037", "0070" }) if (v.Text(key) is { } listed && listed.Trim() != name.Trim()) yield return key;
        if (v.Bytes("1009") is { Length: > 0 } packed && (RtfBodyConverter.Convert(packed, null) is not { } rtf || rtf.Formatted || rtf.Pictures.Count > 0 || rtf.Lost.Count > 0 || v.Text("1000") is { } text && !StoredText.SameText(text, rtf))) yield return "1009";
    }

    /// <summary>In their order. Null for one that nothing says anything about.</summary>
    private IEnumerable<ContactRecord?> AllMembers(ContactValues v, HashSet<uint> above, int depth)
    {
        foreach (Member member in Entries(v))
        {
            byte[] entry = member.Entry;
            int kind = 0, which = 0;
            if (entry.Length > 21 && entry.AsSpan(4, 16).SequenceEqual(Wrapped)) (kind, which, entry) = (entry[20] & 0x0F, entry[20] >> 4 & 7, entry[21..]);
            Person? person = OneOff(member.OneOff) ?? OneOff(entry);
            uint node = kind is 3 or 4 && entry.Length >= 24 && context.Store is { } store && entry.AsSpan(4, 16).SequenceEqual(store) ? BitConverter.ToUInt32(entry, 20) : 0;
            if (kind == 4)
            {
                if (_trying || depth > 0 && above.Contains(node)) continue;       // the members of this one are here already
                if (node != 0 && Link(node) is { } link) { yield return link; continue; }
                context.Tally.Add("group-in-group", "contact group(s) in another one were replaced by their members, because the inner one is no list of this export or a card cannot link it");
                if (node == 0 || Nested(node) is not { } inner) { context.Tally.Add("group-member-unresolved", "contact group(s) in another one are not in the PST"); if (person is not null) yield return Own(person); continue; }
                if (depth >= MaxDepth || !above.Add(node)) continue;        // a group that holds itself
                List<ContactRecord?> deep = [];
                try { deep.AddRange(AllMembers(new ContactValues(inner, context.Names), above, depth + 1)); }
                catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { deep = [null]; }      // it costs only itself
                foreach (ContactRecord? deeper in deep) yield return deeper;
                above.Remove(node);
                continue;
            }
            // Thunderbird writes to the first address of a card. The member can be another one.
            if (kind == 3 && node != 0 && _byNode.TryGetValue(node, out ContactRecord? card) && (which == 4 && (card.Emails.Count == 0 && person is not { Type: "SMTP" } || _first.Contains(card)) || person is null || person.Address.Length == 0 || card.Emails.FirstOrDefault()?.Equals(person.Address, StringComparison.OrdinalIgnoreCase) == true)) { yield return card; continue; }
            if (person is null && DirectoryAddresses.NameIn(entry) is { } directoryName) person = new("", "EX", directoryName);
            yield return person is null ? null : Own(person);
        }
    }

    /// <summary>The card that Thunderbird takes for the list of a group. All groups of the folder share it.</summary>
    private ContactRecord? Link(uint node)
    {
        if (_links.TryGetValue(node, out ContactRecord? known)) return known;
        if (context.Groups.Of(node) is not { } list) return _links[node] = null;
        var card = new ContactRecord { DisplayName = list.Name, Emails = { list.Address }, InnerNode = node };
        Add(card, $"group/{node}", KeptValues.LinkOf);
        context.Tally.Add("group-link-card", "contact group(s) in another one are linked by a card of their own with the name of the inner list. Keep the name and the description of that list in Thunderbird, or the link breaks", Reporting.IssueOrigin.Notice);
        return _links[node] = card;
    }

    /// <summary>A card that only a list needs.</summary>
    private void Add(ContactRecord card, string what, Func<string, IEnumerable<string>, string> mark)
    {
        string uid = ContactItemReader.Made(Encoding.UTF8.GetBytes($"{Convert.ToHexString(context.Store ?? [])}/{context.Folder.NodeID.Value}/{what}"));
        for (int i = 0; !uids.Add(uid); i++) uid = ContactItemReader.Made(Encoding.UTF8.GetBytes($"{uid}/{i}"));
        card.Uid = uid;
        var exported = new ExportedContact { NodeId = 0, Contact = card, Uid = uid, Book = context.Book };
        exported.Kept.Add(mark(KeptValues.OwnerOf(context.Book, uid), ItemReadback.Expected(KeptValues.Again(card).Back)));
        _cards.Add(exported);
    }

    private MessageObject? Nested(uint node)
    {
        if (_groups.TryGetValue(node, out MessageObject? here)) return here;
        try
        {
            var item = MessageObject.GetMessage(context.File, new NodeID(node));
            if (item is null) return null;
            StoredText.Prepare(item, context.Folder);
            return item.PC.GetStringProperty(PropertyID.PidTagMessageClass)?.StartsWith("IPM.DistList", StringComparison.OrdinalIgnoreCase) == true ? item : null;
        }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return null; }
    }

    /// <summary>The contact that says the same, or a card of its own.</summary>
    private ContactRecord Own(Person person)
    {
        string address = person.Address;
        if (person.Type.Equals("EX", StringComparison.OrdinalIgnoreCase) || DirectoryAddresses.IsDirectoryName(address))
        {
            address = DirectoryAddresses.Resolve(context.Directory, address, () => null, () => null).Address ?? "";
            if (address.Length == 0) context.Tally.Add("group-member-unresolved", "member(s) of contact groups are names in Exchange, and nothing in the PST says the e-mail address");
        }
        else if (address.Length > 0 && !person.Type.Equals("SMTP", StringComparison.OrdinalIgnoreCase))
        {
            context.Tally.Add("group-member-unresolved", "member(s) of contact groups have an address of another kind, such as a fax number");
            address = "";
        }
        string name = person.Name;
        if (_own.TryGetValue((name, address.ToLowerInvariant()), out ContactRecord? known)) return known;
        List<ContactRecord> same = _byNode.Values.Where(c => address.Length > 0 && c.Emails.FirstOrDefault()?.Equals(address, StringComparison.OrdinalIgnoreCase) == true && ContactWriter.MemberName(c) == name).Take(2).ToList();
        if (same.Count == 1) return _own[(name, address.ToLowerInvariant())] = same[0];

        var card = new ContactRecord { DisplayName = ContactValues.Clean(name) ?? (address.Length > 0 ? null : ContactValues.Clean(person.Address)) };
        if (address.Length > 0) card.Emails.Add(address);
        Add(card, $"{name}/{person.Address}", KeptValues.MemberOf);
        context.Tally.Add("group-member-own-card", "member(s) of contact groups are no contacts of the folder, so each got a card of its own", Reporting.IssueOrigin.Destination);
        return _own[(name, address.ToLowerInvariant())] = card;
    }

    private List<Member> Entries(ContactValues v)
    {
        // A long group has a stream, and then the other three values do not count.
        if (v.Bytes("A8064") is { Length: > 0 } stream) return Stream(stream);
        List<byte[]> members = ContactValues.Many(v.Bytes("A8055")), plain = ContactValues.Many(v.Bytes("A8054"));
        if (members.Count == 0 && plain.Count == 0) return [];
        // Another program changed the plain addresses and not the members. Outlook then goes by the addresses.
        bool agree = v.Number("A804C") is not { } sum || sum == ContactWriter.Checksum(members);
        if (!agree && plain.Count > 0)
        {
            context.Tally.Add("group-checksum-mismatch", "contact group(s) whose two lists of members do not agree. The one with the addresses was used, as in Outlook", Reporting.IssueOrigin.Notice);
            return plain.Select(p => new Member(p, p)).ToList();
        }
        return members.Select((m, i) => new Member(m, plain.Count == members.Count ? plain[i] : null)).ToList();
    }

    // MS-OXOCNTC 2.2.2.2.4: seven numbers, and for each member three pieces with their lengths.
    private static List<Member> Stream(byte[] data)
    {
        using var r = new BinaryReader(new MemoryStream(data));
        if (r.ReadUInt16() != 1) throw new InvalidDataException("A contact group is written in an unknown way.");
        r.ReadUInt16(); r.ReadUInt32(); r.ReadUInt32();
        uint count = r.ReadUInt32();
        if (count > MaxMembers) throw new InvalidDataException("A contact group is damaged.");
        r.ReadUInt32(); r.ReadUInt32(); r.ReadUInt32();
        var found = new List<Member>();
        for (uint i = 0; i < count; i++)
        {
            byte[] entry = Piece(), plain = Piece(); Piece();
            found.Add(new(entry, plain.Length == 0 ? null : plain));
        }
        return found;

        byte[] Piece()
        {
            uint length = r.ReadUInt32();
            return length <= data.Length - r.BaseStream.Position ? r.ReadBytes((int)length) : throw new EndOfStreamException("A contact group is cut off.");
        }
    }

    /// <summary>MS-OXCDATA 2.2.5.1: flags, the mark of a plain address, version, flags, and name, type and address.</summary>
    internal static Person? OneOff(byte[]? entry)
    {
        if (entry is null || entry.Length < 24) return null;
        if (entry.Length > 45 && entry.AsSpan(4, 16).SequenceEqual(Wrapped)) return OneOff(entry[21..]);
        if (!entry.AsSpan(4, 16).SequenceEqual(Plain)) return null;
        bool unicode = (BitConverter.ToUInt16(entry, 22) & 0x8000) != 0;
        string[] parts = (unicode ? Encoding.Unicode : Encoding.Latin1).GetString(entry, 24, entry.Length - 24).Split('\0');
        return parts.Length < 3 ? null : new(parts[0], parts[1].Length == 0 ? "SMTP" : parts[1], parts[2]);
    }
}
