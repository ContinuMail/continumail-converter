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

    internal static string? Write(IEnumerable<CategoryCandidate> categories)
    {
        var originals = Of(categories);
        return originals.Count == 0 ? null : JsonSerializer.Serialize(originals);
    }

    internal static Dictionary<string, string> Of(IEnumerable<CategoryCandidate> categories) =>
        categories.Where(c => c.Action == "would-add" && Differs(c)).ToDictionary(c => c.Name, c => c.Hex!.StartsWith('#') ? c.Hex : "#" + c.Hex);

    internal static IEnumerable<KeyValuePair<string, string>> Read(string? stored, IReadOnlyDictionary<string, int> colours)
    {
        Dictionary<string, string?>? originals;
        try { originals = stored is null ? null : JsonSerializer.Deserialize<Dictionary<string, string?>>(stored); }
        catch (JsonException) { yield break; }
        foreach (var (name, hex) in originals ?? [])
            if (hex is ['#', ..] && OlCategoryColorMap.TryNearestIndex(hex, out int nearest) && colours.TryGetValue(name, out int now) && now == nearest)
                yield return new(name, hex);
    }
}
