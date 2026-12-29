// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Mail2Pst.Core.OutlookCategories;

/// <summary>
/// The colours that tags had in Thunderbird, beside Outlook's list of categories. Outlook has 25 colours and shows the
/// nearest one. Its own list always counts: an original is only used while the category still has that nearest colour.
/// </summary>
internal static class OriginalColours
{
    internal const string PropertyName = "ContinuMailTagColours";

    internal static bool Differs(CategoryCandidate category) =>
        category is { Hex: { } hex, OutlookColor: { } colour } && !string.Equals(hex, OlCategoryColorMap.Hex(colour), StringComparison.OrdinalIgnoreCase);

    // No category can have such a name, so older versions leave the entry alone.
    private const char SharedMark = '\u0001';

    /// <param name="shared">Names of several tags with other colours. The list has the colour of one, which is no choice of the user.</param>
    internal static string? Write(IEnumerable<CategoryCandidate> categories, IReadOnlySet<string> shared)
    {
        var originals = Of(categories, shared);
        return originals.Count == 0 ? null : JsonSerializer.Serialize(originals);
    }

    internal static Dictionary<string, string> Of(IEnumerable<CategoryCandidate> categories, IReadOnlySet<string> shared)
    {
        var coloured = categories.Where(c => c is { Action: "would-add", OutlookColor: not null }).ToList();
        return coloured.Where(Differs).Select(c => (c.Name, Hex: c.Hex!.StartsWith('#') ? c.Hex : "#" + c.Hex))
            .Concat(coloured.Where(c => shared.Contains(c.Name)).Select(c => (Name: SharedMark + c.Name, Hex: OlCategoryColorMap.Hex(c.OutlookColor!.Value)))).ToDictionary(c => c.Name, c => c.Hex);
    }

    /// <summary>The names whose colour in Outlook is still the one that we chose among those of several tags.</summary>
    internal static IEnumerable<string> Shared(string? stored, IReadOnlyDictionary<string, int> colours) =>
        Stored(stored).Where(o => o.Key is [SharedMark, ..] && o.Value is ['#', ..] && OlCategoryColorMap.TryNearestIndex(o.Value, out int ours) && colours.TryGetValue(o.Key[1..], out int now) && now == ours).Select(o => o.Key[1..]);

    internal static IEnumerable<KeyValuePair<string, string>> Read(string? stored, IReadOnlyDictionary<string, int> colours)
    {
        foreach (var (name, hex) in Stored(stored))
            if (hex is ['#', ..] && OlCategoryColorMap.TryNearestIndex(hex, out int nearest) && colours.TryGetValue(name, out int now) && now == nearest)
                yield return new(name, hex);
    }

    private static Dictionary<string, string?> Stored(string? stored)
    {
        try { return stored is null ? [] : JsonSerializer.Deserialize<Dictionary<string, string?>>(stored) ?? []; }
        catch (JsonException) { return []; }
    }
}
