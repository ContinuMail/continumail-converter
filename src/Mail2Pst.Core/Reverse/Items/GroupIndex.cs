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
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>
/// The contact groups of a whole export, with the texts of their lists. Thunderbird takes a member for a list when the name of its
/// card is that of the list and its address the description, or the name again without one. Letter case does not count, and it
/// takes the first such list in all address books (ResolveMailList in nsMsgCompose.cpp). So no two lists may say the same.
/// </summary>
internal sealed class GroupIndex(PSTFile file, IEnumerable<(PSTFolder Folder, IReadOnlySet<int>? Rows)> folders, Lazy<DirectoryAddresses>? directory)
{
    /// <summary>The texts of a list, and what the export changed in them.</summary>
    internal sealed record Listed(ListAddress.Text Title, ListAddress.Text? Notes, int Number)
    {
        public string Name => Title.Value;
        /// <summary>The group has no name that can be seen.</summary>
        public bool IsUnnamed => Title.Changes.Length > 0 && Name == ListAddress.Unnamed + (Number > 1 ? $" ({Number})" : "");
        public string? Description => Notes?.Value;
        /// <summary>What Thunderbird writes as the address of the list.</summary>
        public string Address => Description ?? Name;
        internal string Key => KeyOf(Name, Address);
    }
    private sealed record Found(uint Node, PSTFolder Folder, string Name, string? Notes);

    private readonly List<Found> _groups = [];
    private readonly Dictionary<uint, Listed> _lists = [];
    private readonly Dictionary<uint, Listed?> _certain = [];
    private bool _read;

    private static string KeyOf(string name, string address) => $"{name}\n{address}".ToUpperInvariant();

    /// <summary>What the list of a group says.</summary>
    public Listed ListOf(uint node, ContactValues v)
    {
        if (!_read) ReadAll();
        return _lists.TryGetValue(node, out Listed? list) ? list : Nearest(ContactGroupReader.NameOf(v), ContactGroupReader.Notes(v));
    }

    /// <summary>What a card must say to be this group. Null when the group is no list of the export, or when a card cannot say it.</summary>
    public Listed? Of(uint node)
    {
        if (!_read) ReadAll();
        if (_certain.TryGetValue(node, out Listed? known)) return known;
        Listed? list = _lists.TryGetValue(node, out Listed? one) && IsKept(one) && IsExported(node, _groups.Find(g => g.Node == node)!.Folder) ? one : null;
        return _certain[node] = list;
    }

    private static Listed Nearest(string? name, string? notes, int number = 1)
    {
        ListAddress.Text? description = ListAddress.Description(name ?? ListAddress.Unnamed, notes);
        return new(ListAddress.Name(name ?? ListAddress.Unnamed, description?.Value, number), description, number);
    }

    private void ReadAll()
    {
        _read = true;
        Dictionary<ushort, string> names = ContactValues.Names(file);
        foreach (var (item, folder) in Items(ContactItemReader.IsGroupClass))
            try
            {
                var v = new ContactValues(item, names);
                _groups.Add(new(item.NodeID.Value, folder, ContactGroupReader.NameOf(v) ?? ListAddress.Unnamed, ContactGroupReader.Notes(v)));
            }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { }              // it is no list in the export either
        List<(Found Group, Listed List)> all = _groups.ConvertAll(g => (g, Nearest(g.Name, g.Notes)));
        HashSet<string> taken = TakenByContacts(all.ConvertAll(a => a.List), names);
        // A number must not make the name of another list.
        var used = _groups.Select(g => g.Name).Concat(all.Select(a => a.List.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // One that keeps its own name comes before one that only got the same.
        foreach (var (group, list) in all.OrderBy(a => a.List.Title.Changes.Length > 0 || a.List.Title.IsCut))
        {
            Listed one = list;
            for (int number = 2; taken.Contains(one.Key) || number > 2 && used.Contains(one.Name); number++) one = Nearest(group.Name, group.Notes, number);
            taken.Add(one.Key);
            used.Add(one.Name);
            _lists[group.Node] = one;
        }
    }

    /// <summary>A person whose name and address are those of a list with an address as its description. Thunderbird would write to the list instead.</summary>
    private HashSet<string> TakenByContacts(List<Listed> lists, Dictionary<ushort, string> names)
    {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> asked = lists.Where(l => l.Address.Contains('@')).Select(l => l.Key).ToHashSet(StringComparer.Ordinal);
        if (asked.Count == 0) return taken;
        foreach (var (item, _) in Items(ContactItemReader.IsContactClass))
            try
            {
                var v = new ContactValues(item, names);
                IEnumerable<(string?, string?)> said = from name in new[] { "3001", "A8005", "0037", "A8080", "A8090", "A80A0" } from mail in new[] { "A8083", "A8084", "A8093", "A8094", "A80A3", "A80A4" } select (v.Text(name), v.Text(mail));
                foreach (var (name, mail) in said.Concat(ContactValues.Many(v.Bytes("A8054")).Select(ContactGroupReader.OneOff).Select(p => (p?.Name, p?.Address))))
                    if (name is not null && mail is not null && KeyOf(name, mail) is var key && asked.Contains(key)) taken.Add(key);
            }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { }
        return taken;
    }

    private IEnumerable<(MessageObject Item, PSTFolder Folder)> Items(Func<string, bool> isAsked)
    {
        foreach (var (folder, rows) in folders)
        {
            int count;
            try { count = folder.GetContentsTable()?.RowCount ?? 0; }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { continue; }        // it has no address book
            for (int i = 0; i < count; i++)
            {
                if (rows?.Contains(i) == false) continue;
                MessageObject? item = null;
                try
                {
                    item = folder.GetMessage(i);
                    if (isAsked(item.PC.GetStringProperty(PropertyID.PidTagMessageClass) ?? "")) StoredText.Prepare(item, folder); else item = null;
                }
                catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { item = null; }
                if (item is not null) yield return (item, folder);
            }
        }
    }

    /// <summary>A vCard can have both texts without any change.</summary>
    private static bool IsKept(Listed list)
    {
        var card = new ContactRecord { DisplayName = list.Name, Emails = { list.Address } };
        List<VCardLine> lines = VCardText.Parse(VCardWriter.Make(card).Text)!;
        bool Is(string name, string text) => lines.Where(l => l.Name == name).ToList() is [var one] && one.Text.Replace("\r\n", "\n") == text;
        return Is("FN", list.Name) && Is("EMAIL", list.Address);
    }

    private bool IsExported(uint node, PSTFolder folder)
    {
        try
        {
            MessageObject item = MessageObject.GetMessage(file, new NodeID(node));
            StoredText.Prepare(item, folder);
            var context = new ContactItemReader.Context(file, folder, directory ?? new(() => new DirectoryAddresses()), new((_, _, _, _) => { }), this);
            new ContactGroupReader(context, [], new HashSet<string>(StringComparer.Ordinal)).Try(node, item);
            return true;
        }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return false; }
    }
}
