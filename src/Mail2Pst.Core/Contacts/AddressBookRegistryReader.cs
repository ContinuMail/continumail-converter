// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Msf;   // PrefsJsEscape

namespace Mail2Pst.Core.Contacts;

/// <summary>Reads what prefs.js says about the address books: <c>ldap_2.servers.&lt;key&gt;.{filename,description,carddav.url,uri}</c>.
/// Line by line, without running any JavaScript. A missing file gives nothing.</summary>
public static class AddressBookRegistryReader
{
    /// <summary>One address book as Thunderbird lists it. An LDAP directory has no file.</summary>
    public sealed record Entry(string FileName, string? Name, string? CardDavUrl, string? Uri);

    public static IReadOnlyList<Entry> Read(string prefsJsPath)
    {
        try { return Parse(File.ReadAllText(prefsJsPath)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<Entry>(); }
    }

    public static IReadOnlyList<Entry> Parse(string content)
    {
        var servers = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (string raw in content.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None))
            if (Line.Match(raw) is { Success: true } m && PrefsJsEscape.TryUnescape(m.Groups["val"].Value, out string val))
            {
                if (!servers.TryGetValue(m.Groups["key"].Value, out var values)) servers[m.Groups["key"].Value] = values = new(StringComparer.Ordinal);
                values[m.Groups["sub"].Value] = val;
            }
        var entries = new List<Entry>();
        foreach (var s in servers.Values)
            entries.Add(new(Path.GetFileName(s.GetValueOrDefault("filename") ?? ""), s.GetValueOrDefault("description"), s.GetValueOrDefault("carddav.url"), s.GetValueOrDefault("uri")));
        return entries;
    }

    private static readonly Regex Line = new(
        "^\\s*user_pref\\s*\\(\\s*\"ldap_2\\.servers\\.(?<key>[^.\"]+)\\.(?<sub>[^\"]+)\"\\s*,\\s*\"(?<val>(?:\\\\.|[^\"\\\\])*)\"\\s*\\)\\s*;?\\s*$",
        RegexOptions.CultureInvariant);
}
