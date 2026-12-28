// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Mail2Pst.Core.Discovery;

/// <summary>Finds the profiles when somebody chose a folder above them, such as "Thunderbird" or "Profiles".</summary>
internal static class ProfilesBelow
{
    // Where Thunderbird and its portable edition keep profiles, seen from the folders above.
    private static readonly string[] Places = ["", "Profiles", "Thunderbird", Path.Combine("Thunderbird", "Profiles"), "Data"];

    public static IReadOnlyList<string> In(string folder)
    {
        var found = Places.SelectMany(p => Below(Path.Combine(folder, p))).Where(IsProfile).ToList();
        foreach (string place in new[] { folder, Path.Combine(folder, "Thunderbird") }) found.AddRange(Listed(place));
        return found.Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p))).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Whether it holds the cache that Thunderbird keeps under the name of the profile in another place.</summary>
    public static bool IsCache(string folder) => new[] { "", "Profiles", Path.Combine("Thunderbird", "Profiles") }
        .SelectMany(p => p.Length == 0 ? [folder] : Below(Path.Combine(folder, p))).Concat(Below(folder))
        .Any(f => !File.Exists(Path.Combine(f, "prefs.js")) && (Directory.Exists(Path.Combine(f, "cache2")) || Directory.Exists(Path.Combine(f, "startupCache"))));

    private static bool IsProfile(string folder) =>
        File.Exists(Path.Combine(folder, "prefs.js")) || new[] { "Mail", "ImapMail" }.Select(s => Path.Combine(folder, s)).Any(s => Below(s).Any() && !Parsing.MaildirStore.Is(s));

    private static IEnumerable<string> Below(string folder)
    {
        try { return new DirectoryInfo(folder) is { Exists: true } there ? there.GetDirectories().Where(d => !Links.Is(d)).Select(d => d.FullName).ToList() : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    // A profile can lie anywhere. Then this is the only place that says where. It is named, and not opened.
    private static IEnumerable<string> Listed(string folder)
    {
        string[] lines;
        try { lines = File.ReadAllLines(Path.Combine(folder, "profiles.ini")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        return lines.Select(l => l.Trim()).Where(l => l.StartsWith("Path=", StringComparison.OrdinalIgnoreCase)).Select(l => l[5..].Trim())
            .Where(p => Path.IsPathFullyQualified(p) && p.IndexOfAny(Path.GetInvalidPathChars()) < 0).Select(p => StoreApp.Real(p, Path.GetFullPath(folder)));
    }
}
