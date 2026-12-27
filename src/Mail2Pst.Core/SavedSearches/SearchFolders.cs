// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Msf;

namespace Mail2Pst.Core.SavedSearches;

/// <summary>Match Thunderbird addresses only to selected source folders. Never open a path from an address.</summary>
internal sealed class SearchFolders(string? profile)
{
    private readonly IReadOnlyDictionary<string, PrefsAccount>? _accounts = profile is null ? null
        : PrefsAccountReader.Read(Path.Combine(profile, "prefs.js"));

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
        string[] parts = Path.GetRelativePath(profile, source.Path).Replace(Path.DirectorySeparatorChar, '/').Split('/');
        if (parts.Length < 3 || !_accounts.TryGetValue($"{parts[0]}/{parts[1]}".ToLowerInvariant(), out var account)
            || account.Host is not { Length: > 0 } host || account.UserName is not { Length: > 0 } user) return null;
        string? scheme = account.Type switch { "imap" => "imap", "none" or "pop3" or "rss" => "mailbox", _ => null };
        if (scheme is null) return null;
        var path = new List<string>();
        for (int i = 2; i < parts.Length - 1; i++)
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
