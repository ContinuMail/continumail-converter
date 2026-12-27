// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Mail2Pst.Core.Models;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// The same as <see cref="NullCharacters"/> for contacts, lists, tasks and appointments: what follows a NUL would be out of
/// sight in Outlook. The text goes without it, and stands in a user-defined field as it was, with \0 for a NUL and \\ for a backslash.
/// Every text of a record is covered, so a new property cannot be forgotten.
/// </summary>
internal static class NullInItems
{
    internal const string FieldName = "Text with NUL characters", Code = "control-characters-hidden",
        Message = "A text has NUL characters that Outlook cannot show. It is complete without them, and stands in a user-defined field as it was.";

    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> Properties = new();

    // These are not stored. They only name the item in the report.
    private static bool Counts(PropertyInfo p) => p.CanRead && p.GetIndexParameters().Length == 0 && p.Name is not (nameof(ContactRecord.SourceCardId) or nameof(ContactGroup.SourceId))
        && (p.PropertyType == typeof(string) ? p.CanWrite : typeof(IEnumerable).IsAssignableFrom(p.PropertyType) || IsRecord(p.PropertyType)) && p.PropertyType != typeof(byte[]);

    private static bool IsRecord(Type type) => type.IsClass && type.Namespace == typeof(ContactRecord).Namespace;

    /// <summary>True when the item had any.</summary>
    internal static bool TakeOut(object item)
    {
        var originals = new List<string>();
        Clean(item, originals);
        if (originals.Count == 0) return false;
        var fields = originals.Distinct().Select(text => new UserField(FieldName, text.Replace("\\", "\\\\").Replace("\0", "\\0")));
        switch (item)
        {
            case ContactRecord c: c.UserFields = [.. c.UserFields, .. fields]; break;
            case ContactGroup g: g.UserFields = [.. g.UserFields, .. fields]; break;
            case TaskRecord t: t.UserFields = [.. t.UserFields, .. fields]; break;
            case AppointmentRecord a: a.UserFields = [.. a.UserFields, .. fields]; break;
            default: throw new ArgumentException("No place for the texts.", nameof(item));
        }
        return true;
    }

    private static void Clean(object item, List<string> originals)
    {
        // The members of a list are contacts of their own.
        foreach (PropertyInfo p in Properties.GetOrAdd(item.GetType(), t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(Counts).ToArray()))
        {
            if (item is ContactGroup && p.Name == nameof(ContactGroup.Members)) continue;
            switch (p.GetValue(item))
            {
                case null: break;
                case string text: if (text.Contains('\0')) p.SetValue(item, Without(text, originals)); break;
                case IDictionary map:
                    foreach (object key in map.Keys.Cast<object>().ToList()) if (map[key] is string value && value.Contains('\0')) map[key] = Without(value, originals);
                    break;
                case IEnumerable list: Clean(list, changed => p.SetValue(item, changed), originals); break;
                case { } part: Clean(part, originals); break;
            }
        }
    }

    private static void Clean(IEnumerable list, Action<object> replace, List<string> originals)
    {
        if (list is not IList { Count: > 0 } items) return;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is string text)
            {
                if (!text.Contains('\0')) continue;
                string clean = Without(text, originals);
                if (!items.IsReadOnly) { items[i] = clean; continue; }
                Array copy = Array.CreateInstance(typeof(string), items.Count);
                items.CopyTo(copy, 0);
                copy.SetValue(clean, i);
                items = copy;
                replace(copy);
            }
            else if (items[i] is { } part && IsRecord(part.GetType())) Clean(part, originals);
        }
    }

    private static string Without(string text, List<string> originals)
    {
        originals.Add(text);
        return text.Replace("\0", "");
    }
}
