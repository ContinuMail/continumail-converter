// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.IO;
using System.Text.RegularExpressions;

namespace Mail2Pst.Core.Discovery;

/// <summary>
/// Windows gives a program from the Microsoft Store a private folder for what it writes to AppData, and does not tell it so. Thunderbird
/// then has its profile in "AppData\Local\Packages\(name)\LocalCache\Roaming\Thunderbird", and believes that it is in
/// "AppData\Roaming\Thunderbird". Every place in its settings, also a relative one, is written from there.
/// </summary>
internal static class StoreApp
{
    private static readonly Regex Private = new(@"^(?<data>.+[\\/])Local[\\/]Packages[\\/][^\\/]+[\\/]LocalCache[\\/](?=(Roaming|Local)([\\/]|$))",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>Where the program believes that this path is.</summary>
    public static string SeenAs(string path) => Private.Match(path) is { Success: true } m ? m.Groups["data"].Value + path[m.Length..] : path;

    /// <summary>Where a place in the settings of this profile really is.</summary>
    public static string Real(string place, string? profile)
    {
        if (profile is null || Private.Match(profile) is not { Success: true } m) return place;
        string data = m.Groups["data"].Value.Replace('\\', '/'), plain = place.Replace('\\', '/');
        if (!plain.StartsWith(data, System.StringComparison.OrdinalIgnoreCase) || Private.IsMatch(place)) return place;
        string own = m.Value + place[data.Length..];
        return Path.Exists(own) ? own : place;      // a folder that was there before stays where it was
    }
}
