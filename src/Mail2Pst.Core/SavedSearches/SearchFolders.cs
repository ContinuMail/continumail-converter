// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Msf;

namespace Mail2Pst.Core.SavedSearches;

/// <summary>Match Thunderbird addresses only to selected source folders. Never open a path from an address.</summary>
internal sealed class SearchFolders(string? profile)
{
    private readonly IReadOnlyDictionary<string, PrefsAccount>? _accounts = profile is null ? null
        : PrefsAccountReader.Read(Path.Combine(profile, "prefs.js"));
    private List<(string Folder, PrefsAccount Account)>? _places;

    /// <summary>The folder of each account. It can be anywhere. A folder inside another one comes first.</summary>
    internal IReadOnlyList<(string Folder, PrefsAccount Account)> Places => _places ??= (_accounts ?? new Dictionary<string, PrefsAccount>())
        .Select(a => (Folder: a.Key.StartsWith("../", StringComparison.Ordinal) ? MailProfileDiscovery.FullPlace(a.Value) : MailProfileDiscovery.FullPlace(a.Value) ?? Path.Combine(Path.GetFullPath(profile!), a.Key.Replace('/', Path.DirectorySeparatorChar)), a.Value))
        .Where(a => a.Folder is not null).Select(a => (a.Folder!, a.Value)).OrderByDescending(a => a.Item1.Length).ToList();

    internal static string Encode(string segment)
    {
        var text = new StringBuilder();
        foreach (byte b in Encoding.UTF8.GetBytes(segment))
            if (char.IsAsciiLetterOrDigit((char)b) || (char)b is '+' or '-' or '.' or '_') text.Append((char)b);
            else text.Append('%').Append(b.ToString("X2"));
        return text.ToString();
    }

    internal string? Address(SourceConfig source)
    {
        if (_accounts is null || profile is null) return null;
        string file = Path.GetFullPath(source.Path);
        var (folder, account) = Places.FirstOrDefault(p => file.StartsWith(Path.TrimEndingDirectorySeparator(p.Folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        if (account is null) return null;
        string[] parts = Path.GetRelativePath(folder, file).Split(Path.DirectorySeparatorChar);
        if (account.Host is not { Length: > 0 } host || account.UserName is not { Length: > 0 } user) return null;
        string? scheme = account.Type switch { "imap" => "imap", "none" or "pop3" or "rss" => "mailbox", _ => null };
        if (scheme is null) return null;
        var path = new List<string>();
        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (!parts[i].EndsWith(".sbd", StringComparison.OrdinalIgnoreCase)) return null;
            path.Add(Encode(parts[i][..^4]));
        }
        string leaf = parts[^1];
        if (leaf.EndsWith(".msf", StringComparison.OrdinalIgnoreCase) && source.Type == Parsing.FolderWithoutMail.Search)
            leaf = leaf[..^4];
        path.Add(Encode(leaf));
        return $"{scheme}://{Encode(user)}@{Encode(host)}/{string.Join('/', path)}";
    }

    /// <summary>The searches that Thunderbird makes itself for its unified view. It writes them into the list of the user's own.</summary>
    internal static bool IsUnifiedView(string? address) => address?.StartsWith("mailbox://nobody@smart%20mailboxes/", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>The folder of the PST for each address, and the file that it is.</summary>
    internal Dictionary<string, (string Path, string Source)> Targets(PstOutputPlan plan, out ILookup<string, string?> into)
    {
        var mappings = plan.SourceMappings.Select(m => (Uri: Address(m.Source), Path: FolderPathKey.Join(m.TargetFolderPath), Source: m.Source.Path)).ToList();
        into = mappings.ToLookup(m => m.Path, m => m.Uri, StringComparer.OrdinalIgnoreCase);
        return mappings.Where(m => m.Uri is not null).GroupBy(m => m.Uri!).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => (g.First().Path, g.First().Source));
    }
}
