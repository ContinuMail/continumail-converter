// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mail2Pst.Core.OutlookCategories;

/// <summary>
/// Which tag of Thunderbird a category of a mail was. Thunderbird tells tags apart by a key, so two can have one name.
/// Outlook tells categories apart by their name, and not by capitals. Such mail therefore notes its tags in a property.
/// The categories of the mail always count: a note about a name that the mail no longer has is not used.
/// </summary>
/// <param name="Id">Tells tags with exactly the same name apart. Null when the name does.</param>
/// <param name="Hex">Null when the tag had no colour, or when the settings do not say.</param>
internal sealed partial record TagIdentity(string Name, string? Id, string? Hex)
{
    internal const string PropertyName = "ContinuMailTags";

    [GeneratedRegex("^[0-9a-f]{8}$")] internal static partial Regex IdForm();
    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")] private static partial Regex HexForm();

    /// <summary>
    /// The name that Outlook gets. It makes two categories of a name with a comma or semicolon as soon as somebody changes the
    /// categories of the item, and its list has no colour for one. Of the characters that look the same, these two stay in one
    /// piece in Outlook 16 and get their colour. A name of more than 255 letters gets no colour, so its end is left out. The exact name is noted at the item.
    /// </summary>
    internal static string Shown(string name)
    {
        if (IsLong(name)) name = name[..(char.IsHighSurrogate(name[Longest - 2]) ? Longest - 2 : Longest - 1)] + '\u2026';
        return name.IndexOfAny(Separators) < 0 ? name : string.Concat(name.Select(c => !Separators.Contains(c) ? c : c == ',' ? '\u201a' : '\u037e'));
    }
    internal static bool IsLong(string name) => name.Length > Longest;
    private const int Longest = 255;
    private static readonly char[] Separators = [',', ';', '\u061b', '\ufe54', '\uff1b'];

    /// <summary>What a mail gets: another name only where the exact one is noted.</summary>
    internal static IReadOnlyList<string> Stored(IReadOnlyList<string> categories, IReadOnlyList<TagIdentity> tags) =>
        tags.Count == 0 ? categories : categories.Select(c => tags.Any(t => t.Name == c) ? Shown(c) : c).Distinct().ToList();

    /// <summary>The categories with the exact names that were noted. A category that somebody took away or renamed is not one of them.</summary>
    internal static IReadOnlyList<string> Exact(IReadOnlyList<string> categories, IReadOnlyList<TagIdentity> tags)
    {
        if (!tags.Any(t => Shown(t.Name) != t.Name)) return categories;
        return categories.SelectMany(c => tags.Select(t => t.Name).Distinct().Where(n => Shown(n) == c).DefaultIfEmpty(c)).ToList();
    }

    /// <summary>
    /// What an item that is no mail gets for these names: its categories, and a field with the exact name where Outlook gets another one.
    /// Two names can be one in Outlook, "a, b" and one that has the other character by itself. Then both are in a field.
    /// </summary>
    internal static (IEnumerable<string> Categories, IEnumerable<string> Fields) Divide(IReadOnlyList<string> names)
    {
        var changed = names.Where(n => Shown(n) != n).Distinct().ToList();
        if (changed.Count == 0) return (names, []);
        var made = changed.Select(Shown).ToHashSet();
        var seen = new HashSet<string>();
        return (names.Select(Shown).Where(n => !made.Contains(n) || seen.Add(n)), changed.Concat(names.Where(made.Contains).Distinct()));
    }

    internal static IReadOnlyList<string> Exact(IReadOnlyList<string> categories, IEnumerable<Models.UserField> fields) =>
        Exact(categories, fields.Where(f => f.Name == "Category" && Shown(f.Value) != f.Value).Select(f => f.Value).ToList());

    /// <summary>The same for an item that is no mail, which has the exact name in a field.</summary>
    internal static List<string> Exact(IReadOnlyList<string> categories, IEnumerable<string> fields)
    {
        List<string> noted = fields.Where(f => Shown(f) != f).ToList();
        return categories.SelectMany(c => noted.Where(n => Shown(n) == c).DefaultIfEmpty(c))
            .Concat(fields.Where(f => Shown(f) == f && (categories.Contains(f) || !noted.Exists(n => Shown(n) == f)))).ToList();
    }

    internal static string? Write(IReadOnlyList<TagIdentity> tags) =>
        tags.Count == 0 ? null : JsonSerializer.Serialize(tags.Select(t => new[] { t.Name, t.Id, t.Hex }));

    internal static IReadOnlyList<TagIdentity> Read(string? stored)
    {
        if (stored is null) return [];
        try
        {
            string?[][]? rows = JsonSerializer.Deserialize<string?[][]>(stored);
            if (rows is null || rows.Any(r => r is not [not null, _, _] || r[1] is { } id && !IdForm().IsMatch(id) || r[2] is { } hex && !HexForm().IsMatch(hex))) return [];
            return rows.Select(r => new TagIdentity(r[0]!, r[1], r[2])).ToList();
        }
        catch (JsonException) { return []; }
    }
}
