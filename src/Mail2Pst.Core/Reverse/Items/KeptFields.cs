// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Writing;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>The fields in which the import kept what Outlook has no place for. One that is not taken stays a value that is left over.</summary>
internal sealed partial class KeptFields
{
    /// <param name="Property">The value in the PST that holds it.</param>
    /// <param name="Day">The date of a series that it is about.</param>
    internal sealed record Field(string Property, string Name, string? Day, string Value);

    private readonly ItemValues _values;
    private readonly List<Field> _all;          // of the item
    private readonly List<Field> _fields;       // of the item, or of one of its dates
    private readonly HashSet<Field> _taken;     // by reference: two fields can be alike
    private readonly HashSet<Field> _used = new(ReferenceEqualityComparer.Instance);     // here. Another date can need them too.

    private KeptFields(ItemValues values, List<Field> all, List<Field> fields, HashSet<Field> taken) => (_values, _all, _fields, _taken) = (values, all, fields, taken);

    [GeneratedRegex(@"^(.+?) on (\d{4}-\d\d-\d\d)\z")] private static partial Regex Dated();
    [GeneratedRegex(@"^(.+) (\d{1,3})\z")] private static partial Regex Numbered();
    [GeneratedRegex(@"^([A-Z][A-Za-z -]{1,60}|X-[A-Za-z0-9 -]+)( on \d{4}-\d\d-\d\d)?: ")] private static partial Regex Listed();

    internal static KeptFields Of(ItemValues values)
    {
        const string start = "S:" + UserFieldWriter.Prefix;
        List<string> keys = values.Keys.Where(k => k.StartsWith(start, StringComparison.Ordinal)).ToList();
        if (keys.Count > 0 && values.Has("C8540"))
            try
            {
                // In the order in which they were written.
                List<string> order = ItemReadback.FieldNames(values.Bytes("C8540")!).Select(n => "S:" + n).ToList();
                keys = keys.OrderBy(k => order.IndexOf(k) is >= 0 and var at ? at : int.MaxValue).ThenBy(k => k, StringComparer.Ordinal).ToList();
            }
            catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException) { }
        HashSet<string> names = keys.Select(k => k[start.Length..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fields = new List<Field>();
        foreach (string key in keys)
        {
            if (values.Text(key, see: true) is not { } value) continue;
            string name = key[start.Length..];
            if (Numbered().Match(name) is { Success: true } again && names.Contains(again.Groups[1].Value)) name = again.Groups[1].Value;
            if (name != "More values") { Add(key, name, value); continue; }
            // "Name: value" in lines. A line without a name goes on with the value before it.
            string? last = null; string text = "";
            foreach (string line in value.Split("\r\n"))
            {
                if (Listed().Match(line) is { Success: true } found) { if (last is not null) Add(key, last, text); (last, text) = (found.Value[..^2], line[found.Length..]); }
                else text += (text.Length > 0 ? "\r\n" : "") + line;
                if (last is null) Add(key, name, line);     // nobody knows what it is, so the value stays one that is left over
            }
            if (last is not null) Add(key, last, text);
        }
        return new(values, fields, fields, new(ReferenceEqualityComparer.Instance));

        void Add(string key, string name, string value)
        {
            Match dated = Dated().Match(name);
            fields.Add(dated.Success ? new(key, dated.Groups[1].Value, dated.Groups[2].Value, value) : new(key, name, null, value));
        }
    }

    internal IEnumerable<Field> Left => _fields.Where(f => !_used.Contains(f));
    internal IReadOnlyList<Field> See(string name) => _fields.FindAll(f => f.Name == name);
    internal bool Has(string name) => See(name).Count > 0;

    internal void Take(params IEnumerable<Field> fields)
    {
        foreach (Field field in fields)
        {
            _taken.Add(field);
            _used.Add(field);
            if (_all.Where(f => f.Property == field.Property).All(_taken.Contains)) _values.Tell(field.Property);
        }
    }

    internal string? First(string name) { if (See(name) is not [var field, ..]) return null; Take(field); return field.Value; }

    /// <summary>The fields that are about the whole item.</summary>
    internal KeptFields Whole() => new(_values, _all, _fields.FindAll(f => f.Day is null), _taken);

    /// <summary>The fields of one changed date: its own, and those of the series that it does not have in another way.</summary>
    internal KeptFields OnDay(DateTime day)
    {
        string text = $"{day:yyyy-MM-dd}";
        List<Field> own = _all.FindAll(f => f.Day == text);
        return new(_values, _all, [.. own, .. _all.Where(f => f.Day is null && !own.Exists(o => o.Name == f.Name))], _taken);
    }

    /// <summary>Whether the date itself has this field.</summary>
    internal bool IsOwn(string name) => _fields.Exists(f => f.Name == name && f.Day is not null);

    internal static string? KeyOf(string name, ItemMark? mark)
    {
        if (mark?.Keys.FirstOrDefault(k => k.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase)) is { } known) return known[(name.Length + 1)..].ToUpperInvariant();
        string key = CalendarExtras.KeyOf(name);
        return key is "URL" or "COMMENT" or "CONTACT" or "GEO" or "RESOURCES" || key.StartsWith("X-", StringComparison.Ordinal) && !key.Contains(' ') ? key : null;
    }
}
