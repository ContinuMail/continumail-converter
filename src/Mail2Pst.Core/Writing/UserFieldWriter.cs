// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Models;
using PSTFileFormat;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// Writes user-defined fields as Outlook 16 does: a named text in PS_PUBLIC_STRINGS for each value, and one stream
/// that tells Outlook which fields the item has (PidLidPropertyDefinitionStream, MS-OXOCFG 2.2.7.1.3).
/// </summary>
internal static class UserFieldWriter
{
    private const int MaxName = 60;
    internal const string Prefix = "Thunderbird: ";   // Outlook refuses the names of its own fields, and there are hundreds
    private static readonly Guid Common = new("00062008-0000-0000-C000-000000000046");

    public static void Write(PSTFile file, PropertyContext pc, IReadOnlyList<UserField> fields)
    {
        if (fields.Count == 0) return;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<string> names = fields.Select(f => NameOf(f.Name, used)).ToList();
        for (int i = 0; i < names.Count; i++)
            pc.SetStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, names[i]), fields[i].Value);
        pc.SetBytesProperty(file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x8540, Common)), Definition(names));
    }

    /// <summary>The fields that Outlook had, and behind them those that are new.</summary>
    public static void Add(PSTFile file, PropertyContext pc, byte[] kept)
    {
        PropertyID id = file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x8540, Common));
        if (pc.GetBytesProperty(id) is { } own)
        {
            HashSet<string> there = [.. ItemReadback.FieldNames(kept)];
            List<string> more = ItemReadback.FieldNames(own).Where(n => !there.Contains(n)).ToList();
            kept = [.. kept[..2], .. BitConverter.GetBytes(BitConverter.ToInt32(kept, 2) + more.Count), .. kept[6..], .. Definition(more)[6..]];
        }
        pc.SetBytesProperty(id, kept);
    }

    internal const int MaxNames = 500, MaxAlike = 10;

    /// <summary>
    /// Each new name makes the list of names in the PST longer, and that list is written again every time. So many fields
    /// with one name become one field, and when the PST has enough names the rest of the values share a field.
    /// </summary>
    /// <param name="known">The names that the PST has. New ones are added.</param>
    internal static List<UserField> Fit(IReadOnlyList<UserField> fields, HashSet<string> known)
    {
        var fitting = new List<UserField>(); var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var rest = new StringBuilder();
        foreach (UserField f in Join(fields))
        {
            string name = NameOf(f.Name, used);
            if (known.Contains(name) || known.Count < MaxNames) { known.Add(name); fitting.Add(f); }
            else rest.Append(rest.Length > 0 ? "\r\n" : "").Append(f.Name).Append(": ").Append(f.Value);
        }
        if (rest.Length > 0) fitting.Add(new("More values", rest.ToString()));
        return fitting;
    }

    internal static List<UserField> Join(IReadOnlyList<UserField> fields)
    {
        var many = fields.GroupBy(f => f.Name).Where(g => g.Count() > MaxAlike).ToDictionary(g => g.Key, g => string.Join("\r\n", g.Select(f => f.Value)));
        return fields.Where(f => !many.ContainsKey(f.Name)).Concat(many.Select(m => new UserField(m.Key, m.Value))).ToList();
    }

    internal static byte[] Definition(IReadOnlyList<string> names)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write((ushort)0x0103); w.Write(names.Count);
        foreach (string name in names)
        {
            byte[] ansi = Encoding.Latin1.GetBytes(name), unicode = Encoding.Unicode.GetBytes(name);
            w.Write(0x45); w.Write((ushort)8); w.Write(0);                     // a text that the user defined
            w.Write((ushort)name.Length); w.Write(unicode);
            w.Write((byte)ansi.Length); w.Write(ansi);
            w.Write(0); w.Write(0);                                            // no formula, rule, message or error; a plain field
            w.Write(1 + unicode.Length); w.Write((byte)name.Length); w.Write(unicode); w.Write(0);
        }
        return stream.ToArray();
    }

    /// <summary>Outlook refuses [ ] _ and # in the name of a field, and two fields with one name.</summary>
    internal static string NameOf(string name, HashSet<string> used)
    {
        name = string.Join(' ', string.Concat(name.Select(c => c is '[' or ']' or '_' or '#' || char.IsControl(c) ? ' ' : c)).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (name.Length > MaxName) name = name[..MaxName].Trim();
        name = Prefix + (name.Length == 0 ? "Field" : name);
        string free = name;
        for (int i = 2; !used.Add(free); i++) free = $"{name} {i}";
        return free;
    }
}
