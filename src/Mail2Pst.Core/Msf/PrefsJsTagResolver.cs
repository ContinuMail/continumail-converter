// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Reverse;

namespace Mail2Pst.Core.Msf;

/// <summary>
/// Resolves .msf tag keys to category names using prefs.js display-names layered over the built-in
/// defaults. Per keyword: drop NonJunk; else prefs name; else built-in $labelN; else the key verbatim.
/// Dedupe ordinal, first occurrence wins (same contract as DefaultMsfTagResolver when prefs is empty).
/// </summary>
public sealed class PrefsJsTagResolver : IMsfTagResolver
{
    private readonly Dictionary<string, string> _prefs;

    public PrefsJsTagResolver(IReadOnlyDictionary<string, string> prefsNames)
    {
        ArgumentNullException.ThrowIfNull(prefsNames);
        _prefs = new Dictionary<string, string>(prefsNames, StringComparer.Ordinal); // defensive ordinal copy
    }

    public IReadOnlyList<string> Resolve(IReadOnlyList<string> keywords)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string kw in keywords)
        {
            if (MsfTagDefaults.Filtered.Contains(kw)) continue;
            // A name given in the settings is newer than the one in the key.
            string? name = InSettings(kw) ?? (MsfTagDefaults.IsState(kw) ? null : TagTable.Decode(kw) ?? MsfTagDefaults.BuiltinLabels.GetValueOrDefault(kw) ?? Written(kw));
            if (name is not null && seen.Add(name)) result.Add(name);
        }
        return result;
    }

    public TagDoubt DoubtOf(IReadOnlyList<string> keywords) => keywords.Select(kw =>
        InSettings(kw) is not null || MsfTagDefaults.Filtered.Contains(kw) || MsfTagDefaults.IsState(kw) || MsfTagDefaults.IsJunk(kw) || TagTable.Decode(kw) is not null ? TagDoubt.None
        : MsfTagDefaults.BuiltinLabels.ContainsKey(kw) ? TagDoubt.Standard : TagDoubt.Unknown).DefaultIfEmpty().Max();

    public bool LeavesOut(IReadOnlyList<string> keywords) => keywords.Any(kw => MsfTagDefaults.IsState(kw) && !MsfTagDefaults.Filtered.Contains(kw) && InSettings(kw) is null);

    // The settings have every key in small letters.
    private string? InSettings(string key) => _prefs.GetValueOrDefault(key) ?? _prefs.GetValueOrDefault(key.ToLowerInvariant());

    /// <summary>
    /// Thunderbird makes a key from the name in small letters, with "=" and two digits for each byte that a mail server
    /// may not accept. This gives those letters back. Whether some were capitals, or the user later gave the tag
    /// another name, only the settings say. A key of any other form is left as it is.
    /// </summary>
    private static string Written(string key)
    {
        if (!key.Contains('=')) return key;
        var bytes = new List<byte>(key.Length);
        for (int i = 0; i < key.Length; i++)
        {
            if (key[i] > 0x7E) return key;
            if (key[i] != '=') { bytes.Add((byte)key[i]); continue; }
            if (i + 2 >= key.Length || !IsSmallHex(key[i + 1]) || !IsSmallHex(key[i + 2])) return key;
            byte b = Convert.ToByte(key.Substring(i + 1, 2), 16);
            if (b < ' ' || char.IsAsciiLetterOrDigit((char)b)) return key;
            bytes.Add(b);
            i += 2;
        }
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes.ToArray()); }
        catch (DecoderFallbackException) { return key; }
    }

    private static bool IsSmallHex(char c) => c is >= '0' and <= '9' or >= 'a' and <= 'f';
}
