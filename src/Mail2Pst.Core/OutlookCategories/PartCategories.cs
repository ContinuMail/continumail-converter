// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mail2Pst.Core.Msf;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;

namespace Mail2Pst.Core.OutlookCategories;

/// <summary>What Outlook's list in one finished PST must hold: the names with their numbers 1 to 25, and the colours that differ from those.</summary>
internal sealed record ExpectedCategories(IReadOnlyDictionary<string, int> Colours, IReadOnlyDictionary<string, string> Originals);

/// <summary>
/// The colours for the current physical PST: those of the categories that its items have, and with
/// <paramref name="all"/> those of every other category too.
/// </summary>
internal sealed class PartCategories(string? profile, ConversionReport report, bool all = false)
{
    private sealed record Definitions(CategoryFaiPlanner.TagSettings Settings, IReadOnlyDictionary<string, CategoryCandidate> ByName)
    {
        /// <summary>Every tag that Thunderbird can show, by name.</summary>
        internal IReadOnlyDictionary<string, List<(string Key, string Name)>> Tags { get; } =
            Settings.Names.Select(t => (t.Key, Name: t.Value))
                .Concat(MsfTagDefaults.BuiltinLabels.Where(l => !Settings.Names.ContainsKey(l.Key.ToLowerInvariant()) && Settings.Unused?.Contains(l.Key) != true).Select(l => (l.Key, Name: l.Value)))
                .GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
    }

    private readonly Dictionary<string, Definitions> _bySource = new(StringComparer.Ordinal);
    // Outlook takes two names that differ only in capitals for one category.
    private readonly Dictionary<string, CategoryCandidate> _used = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _conflicts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _near = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _calendar = [];
    private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);     // what Outlook shows, and the first whole name
    private Dictionary<string, string?>? _planned;      // the colours of the calendar and task categories of this run, which are all known before the first mail is written

    internal void Register(IEnumerable<string> sources, TagTable? table)
    {
        var definitions = new Definitions(CategoryFaiPlanner.Settings(profile, table?.Entries),
            CategoryFaiPlanner.BuildPlan(profile, [], table?.Entries).ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase));
        foreach (string source in sources) _bySource[source] = definitions;
        // Thunderbird always has its own five tags. Only what the user made is missed.
        report.DefinedColours.UnionWith(definitions.ByName.Values.Where(c => c.Action == "would-add" &&
            !MsfTagDefaults.BuiltinLabels.Any(b => b.Value == c.Name && MsfTagDefaults.BuiltinColors[b.Key] == c.Hex)).Select(c => TagIdentity.Shown(c.Name)));
    }

    /// <summary>
    /// Notes which tags the mail has, where Outlook cannot tell them from others: another tag has the same name, or a
    /// name that differs only in capitals and another colour, or the calendar has the name in another colour. A name that Outlook can split is noted too. Must be done before the mail is written.
    /// </summary>
    internal void Identify(MailMessage mail)
    {
        mail.Tags = [];
        var tags = new List<TagIdentity>();
        _bySource.TryGetValue(mail.Source.SourcePath, out var own);
        if (mail.TagKeys.Count > 0 && own is not null) Twins(mail, own, tags);
        // Outlook gets another name, or its list has no place for the colour of this one.
        foreach (string name in mail.Categories)
            if ((Unsupported(name) || mail.Categories.Exists(c => (c != name || TagIdentity.Shown(name) != name) && TagIdentity.Shown(c) == TagIdentity.Shown(name))) && !tags.Exists(t => t.Name == name))
                tags.Add(new(name, null, own is not null && mail.TagKeys.Find(t => t.Name == name) is { Key: { } key } ? Colour(own, key, name) : null));
        mail.Tags = tags;
        foreach (MailMessage attached in mail.AttachedMails) Identify(attached);
    }

    private static string? Colour(Definitions d, string key, string name) => d.Settings.ForKey(key, name)?.Hex is { } hex ? hex.StartsWith('#') ? hex : "#" + hex : null;

    /// <summary>
    /// The tag of a saved search. Null when the settings do not name the key. Alone means that no other tag of the
    /// profile has the name, so that in Outlook the category says the same.
    /// </summary>
    internal (TagIdentity Tag, bool Alone)? OfSearch(string source, string key)
    {
        if (!_bySource.TryGetValue(source, out var own)) return null;
        var same = own.Tags.Values.FirstOrDefault(t => t.Exists(o => o.Key.Equals(key, StringComparison.OrdinalIgnoreCase)));
        if (same is null) return null;
        string name = same.First(o => o.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Name;
        TagIdentity? noted = Twin(own, key, name);
        return (noted ?? new(name, null, Colour(own, key, name)), same.Count == 1 && noted?.Id is null && !Unsupported(name) && TagIdentity.Shown(name) == name);
    }

    private void Twins(MailMessage mail, Definitions own, List<TagIdentity> tags)
    {
        foreach (var (name, key) in mail.TagKeys)
            if (Twin(own, key, name) is { } tag) tags.Add(tag);
    }

    /// <summary>What a mail with this tag notes about it. Null when the name tells enough.</summary>
    private TagIdentity? Twin(Definitions own, string key, string name)
    {
        _planned ??= CategoryFaiPlanner.Settings(profile, null).ForCalendar(report.CalendarCategoryNames).DistinctBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(c => c.Name, c => c.Hex, StringComparer.OrdinalIgnoreCase);
        string? hex = Colour(own, key, name);
        bool calendar = hex is not null && _planned.TryGetValue(name, out string? there) && !SameColour(there?.TrimStart('#'), hex.TrimStart('#'));
        var others = _bySource.Values.Distinct().SelectMany(d => Same(d, name).Select(o => (o.Key, o.Name, Hex: Colour(d, o.Key, o.Name))))
            .Where(o => !SameKey(o.Key, key) || !SameColour(o.Hex, hex)).ToList();
        bool twin = others.Exists(o => o.Name == name);
        if (!twin && !calendar && !others.Exists(o => !SameColour(o.Hex, hex))) return null;
        // An export of ours has such a part already. Without one, the key and the colour make it.
        string? id = !twin ? null : TagTable.IdOf(key) is { } ours && !others.Exists(o => SameKey(o.Key, key)) ? ours
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{key.ToLowerInvariant()}\n{hex}")))[..8];
        return new(name, id, hex);

        static bool SameKey(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
        static bool SameColour(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        static IEnumerable<(string Key, string Name)> Same(Definitions d, string name) => d.Tags.TryGetValue(name, out var same) ? same : [];
    }

    internal void Add(MailMessage mail)
    {
        foreach (MailMessage attached in mail.AttachedMails) Add(attached);
        foreach (string name in mail.Categories) Check(name);
        if (mail.Categories.Count == 0 || !_bySource.TryGetValue(mail.Source.SourcePath, out var definitions)) return;
        foreach (var (name, key) in mail.TagKeys)
            if (definitions.Settings.ForKey(key, name) is { } shown) Include(shown);
        foreach (string name in mail.Categories)   // such as a Gmail label, which has no key
            if (!mail.TagKeys.Exists(t => t.Name == name) && definitions.ByName.TryGetValue(name, out var candidate)) Include(candidate);
    }

    /// <summary>Thunderbird shows no colour for the category of a contact.</summary>
    internal void AddContact(IEnumerable<string> names) { foreach (string name in names) Check(name); }

    internal void AddCalendar(IEnumerable<string> names)
    {
        foreach (string name in names)
        {
            Check(name);
            _calendar.Add(name);
        }
    }

    // One with a control character has no place in Outlook's list.
    private void Check(string name)
    {
        // Two names that begin alike would be one category when a long one is shortened, and nobody could tell them apart.
        bool alike = !_names.TryAdd(TagIdentity.Shown(name), name) && _names[TagIdentity.Shown(name)] is var other && other != name && (TagIdentity.IsLong(name) || TagIdentity.IsLong(other));
        if (Unsupported(name) || alike) report.UnsupportedCategories.Add(name);
        else if (TagIdentity.IsLong(name)) report.ShortenedCategories.Add(name);
        else if (TagIdentity.Shown(name) != name) report.ChangedCategories.Add(name);
    }

    private static bool Unsupported(string name) => !CategoryListXml.CanHold(name);

    private static CategoryCandidate Shown(CategoryCandidate candidate) => candidate with { Name = TagIdentity.Shown(candidate.Name) };

    private void Include(CategoryCandidate candidate)
    {
        candidate = Shown(candidate);
        if (!_used.TryGetValue(candidate.Name, out var old)) _used[candidate.Name] = candidate;
        else if (old.OutlookColor != candidate.OutlookColor)
        {
            // Outlook has one colour for both. It is the one of the first, and rather a colour than none.
            _conflicts.Add(candidate.Name);
            if (old.OutlookColor is null) _used[candidate.Name] = candidate;
        }
        else if (!string.Equals(old.Hex, candidate.Hex, StringComparison.OrdinalIgnoreCase)) _near.Add(candidate.Name);    // Outlook shows both alike, but only the first colour can be kept
    }

    internal (byte[] Xml, string? Originals, ExpectedCategories Expected)? FinishPart()
    {
        if (_calendar.Count > 0)
            foreach (var candidate in CategoryFaiPlanner.Settings(profile, null).ForCalendar(_calendar).Select(Shown))
            {
                // Thunderbird shows a calendar category in some colour always, and Outlook has one for both.
                if (_used.TryGetValue(candidate.Name, out var mail) && mail.OutlookColor is null && !_conflicts.Contains(candidate.Name)) _used.Remove(candidate.Name);
                Include(candidate);
            }
        report.RecordCount("", "category-color-conflict", IssueOrigin.Destination, _conflicts.Union(_near, _near.Comparer).Count());
        if (all)
            foreach (var candidate in CategoryFaiPlanner.BuildPlan(profile, report.CalendarCategoryNames, report.ExportedTags).Select(Shown)) _used.TryAdd(candidate.Name, candidate);
        report.UsedColours.UnionWith(_used.Values);
        report.OutputColours.UnionWith(_used.Values);
        (byte[], string?, ExpectedCategories)? finished = CategoryFaiPlanner.XmlFor(_used.Values) is { } xml ? (xml, OriginalColours.Write(_used.Values, _conflicts), new(
            _used.Values.Where(c => c is { Action: "would-add", OutlookColor: not null }).ToDictionary(c => c.Name, c => c.OutlookColor!.Value, StringComparer.Ordinal), OriginalColours.Of(_used.Values, _conflicts))) : null;
        _conflicts.Clear();
        _near.Clear();
        _used.Clear();
        _calendar.Clear();
        return finished;
    }
}
