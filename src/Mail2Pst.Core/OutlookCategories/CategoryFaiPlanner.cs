// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Msf;
using Mail2Pst.Core.Reverse;

namespace Mail2Pst.Core.OutlookCategories;

/// <summary>
/// Computes the Outlook colour plan (mail tags from prefs.js + calendar/task category colours) and the
/// master-list XML bytes to bake as the CategoryList FAI. Single source of truth shared by the converter's
/// per-store bake and the CLI's <c>done</c>-event colour summary. Pure except for reading the profile's
/// prefs.js; Outlook-free.
/// </summary>
public static class CategoryFaiPlanner
{
    /// <summary>The colour candidate plan (would-add / skipped-*) for the profile + category names.
    /// Mail-tag colours come from prefs.js (when present); calendar/task category names are ALWAYS
    /// resolved to a colour (a prefs override if present, else the Thunderbird hash colour), so they
    /// bake even with no profile. Returns empty only when there is genuinely nothing to colour — no
    /// prefs.js AND no category names.</summary>
    public static IReadOnlyList<CategoryCandidate> BuildPlan(string? profilePath, IReadOnlyList<string> categoryNames, IReadOnlyList<TagEntry>? exported = null)
    {
        ArgumentNullException.ThrowIfNull(categoryNames);

        TagSettings settings = Settings(profilePath, exported);
        // Nothing real to colour: no mail-tag source and no calendar/task categories.
        if (!settings.HasPrefs && categoryNames.Count == 0 && exported is null or []) return Array.Empty<CategoryCandidate>();
        // Always resolve calendar/task names — the resolver hashes a default colour when there is no
        // override, so categories are coloured even without a profile.
        return CategoryColorPlan.Build(settings.Names, settings.Colours, CalendarCategoryColorResolver.Resolve(categoryNames, settings.Overrides), settings.Unused);
    }

    /// <summary>What the profile and our own table say about tags. Every key of the settings is in small letters.</summary>
    internal sealed record TagSettings(bool HasPrefs, IReadOnlyDictionary<string, string> Names, IReadOnlyDictionary<string, string> Colours,
        IReadOnlySet<string>? Unused, IReadOnlyDictionary<string, string> Overrides)
    {
        /// <summary>The colour that Thunderbird shows for this key. Null when neither the settings nor our table can tell:
        /// the user may have given the standard tags other colours.</summary>
        internal CategoryCandidate? ForKey(string key, string name)
        {
            string small = key.ToLowerInvariant();
            if (!HasPrefs && !Names.ContainsKey(small) && !Colours.ContainsKey(small)) return null;
            return CategoryColorPlan.MakeCandidate(name, Colours.GetValueOrDefault(small) ?? MsfTagDefaults.BuiltinColors.GetValueOrDefault(key));
        }

        internal IEnumerable<CategoryCandidate> ForCalendar(IEnumerable<string> names) =>
            CalendarCategoryColorResolver.Resolve(names, Overrides).Select(c => CategoryColorPlan.MakeCandidate(c.Key, c.Value));
    }

    internal static TagSettings Settings(string? profilePath, IReadOnlyList<TagEntry>? exported)
    {
        // Read prefs.js if the profile has one; otherwise proceed with empty mail-tag inputs so
        // calendar/task category names still resolve to hash colours.
        string? content = TryReadPrefs(profilePath);
        bool hasPrefs = content is not null;

        var tagNames = new Dictionary<string, string>(hasPrefs ? PrefsTagReader.ParseText(content!) : Empty, StringComparer.Ordinal);
        var tagColors = new Dictionary<string, string>(hasPrefs ? PrefsTagReader.ParseColors(content!) : Empty, StringComparer.Ordinal);
        // An exported tag counts where the settings do not know its key, which they have in small letters.
        foreach (TagEntry tag in exported ?? [])
        {
            string key = tag.Key.ToLowerInvariant();
            if (tagNames.ContainsKey(key) || tagColors.ContainsKey(key)) continue;
            tagNames[key] = tag.Name;
            if (tag.Hex is { } colour) tagColors[key] = colour;
        }
        // What an export of ours writes for a category without a colour is not a colour.
        foreach (string key in tagColors.Where(c => TagTable.IsNoColour(c.Key, c.Value)).Select(c => c.Key).ToList()) tagColors.Remove(key);
        // Thunderbird's own tag of the same name has a colour, but an export of ours never uses that tag.
        HashSet<string>? unused = null;
        if (!hasPrefs || PrefsAccountReader.ParseText(content!) is { Count: 1 } accounts && ThunderbirdProfileWriter.IsExport(accounts.Values.Single().Host))
        {
            var ours = tagNames.Where(t => TagTable.Decode(t.Key) is not null).Select(t => t.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
            unused = [.. MsfTagDefaults.BuiltinLabels.Where(l => ours.Contains(l.Value) && !tagNames.ContainsKey(l.Key) && !tagColors.ContainsKey(l.Key)).Select(l => l.Key)];
        }
        IReadOnlyDictionary<string, string> overrides = hasPrefs
            ? CalendarCategoryOverrideReader.ParseText(content!) : Empty;

        return new(hasPrefs, tagNames, tagColors, unused, overrides);
    }

    private static readonly IReadOnlyDictionary<string, string> Empty =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    // Returns prefs.js contents, or null when there is no profile / no prefs.js / it is unreadable.
    private static string? TryReadPrefs(string? profilePath)
    {
        if (string.IsNullOrEmpty(profilePath)) return null;
        string prefsPath = Path.Combine(profilePath, "prefs.js");
        if (!File.Exists(prefsPath)) return null;
        try { return File.ReadAllText(prefsPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The CategoryList master-list XML bytes for the plan's would-add entries, or
    /// <c>null</c> when there is nothing to bake (no profile, or no coloured category).</summary>
    public static byte[]? BuildXmlBytes(string? profilePath, IReadOnlyList<string> categoryNames, IReadOnlyList<TagEntry>? exported = null)
    {
        return XmlFor(BuildPlan(profilePath, categoryNames, exported));
    }

    internal static byte[]? XmlFor(IEnumerable<CategoryCandidate> plan)
    {
        var additions = new List<(string Name, int OutlookColor)>();
        foreach (CategoryCandidate c in plan)
            if (c.Action == "would-add" && c.OutlookColor is int color)
                additions.Add((TagIdentity.Shown(c.Name), color));
        if (additions.Count == 0) return null;
        string xml = CategoryListXml.Append(string.Empty, additions);
        return Encoding.UTF8.GetBytes(xml);
    }
}
