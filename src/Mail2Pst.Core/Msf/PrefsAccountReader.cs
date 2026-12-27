// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Mail2Pst.Core.Msf;

public enum AddressResolution { Identity, Server, LocalFolders, NotFound }

public sealed record PrefsAccount(string? Email, string? Host, AddressResolution Resolution)
{
    internal bool IsMailStore { get; init; }
    internal string? Name { get; init; }
    internal string? UserName { get; init; }
    internal string? Type { get; init; }
    /// <summary>The directory as the settings give it, for the user to read. Null when the profile is not known.</summary>
    internal string? Place { get; init; }
    /// <summary>The account that gets the new mail of this one.</summary>
    internal string? DeliversTo { get; init; }
}

/// <summary>
/// Reads Thunderbird account identity from prefs.js: maps each mail-server storage directory
/// (normalized "&lt;store&gt;/&lt;name&gt;") to its resolved email + host. Line-oriented, does NOT run JS.
/// </summary>
public static class PrefsAccountReader
{
    private static readonly Regex Pref = new(
        "^\\s*user_pref\\s*\\(\\s*\"(?<key>[^\"]+)\"\\s*,\\s*\"(?<val>(?:\\\\.|[^\"\\\\])*)\"\\s*\\)\\s*;?\\s*$",
        RegexOptions.CultureInvariant);

    public static IReadOnlyDictionary<string, PrefsAccount> Read(string prefsJsPath)
    {
        try { return ParseText(File.ReadAllText(prefsJsPath), Path.GetDirectoryName(Path.GetFullPath(prefsJsPath))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return new Dictionary<string, PrefsAccount>(StringComparer.Ordinal); }
    }

    /// <summary>
    /// The addresses of the user: those of all identities, and those that the user logs in with at a mail server or a calendar.
    /// A calendar of an account that has another address in its identity names its owner by the login.
    /// </summary>
    internal static IReadOnlySet<string> OwnAddresses(string? profile)
    {
        var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(profile)) return own;
        try
        {
            foreach (string line in File.ReadLines(Path.Combine(profile, "prefs.js")))
                if (Pref.Match(line) is { Success: true } m && m.Groups["key"].Value.Split('.') is ["mail", "identity", _, "useremail"] or ["mail", "server", _, "userName"] or ["calendar", "registry", _, "username"] && PrefsJsEscape.TryUnescape(m.Groups["val"].Value, out string address) && address.Contains('@')) own.Add(address.Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return own;
    }

    /// <summary>All settings that are a text.</summary>
    internal static IReadOnlyDictionary<string, string> Texts(string prefsJsPath)
    {
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (string line in File.ReadLines(prefsJsPath))
                if (Pref.Match(line) is { Success: true } m && PrefsJsEscape.TryUnescape(m.Groups["val"].Value, out string value)) texts[m.Groups["key"].Value] = value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return texts;
    }

    public static IReadOnlyDictionary<string, PrefsAccount> ParseText(string content) => ParseText(content, null);

    private static IReadOnlyDictionary<string, PrefsAccount> ParseText(string content, string? profileRoot)
    {
        var srvDir = new Dictionary<string, string>();   // serverId -> normalized store/name
        var srvHost = new Dictionary<string, string>();
        var srvUser = new Dictionary<string, string>();
        var srvType = new Dictionary<string, string>();
        var srvName = new Dictionary<string, string>();
        var srvPlace = new Dictionary<string, string?>();
        var srvDeferred = new Dictionary<string, string>();   // serverId -> accountId
        var acctServer = new Dictionary<string, string>(); // accountId -> serverId
        var acctIdents = new Dictionary<string, string>(); // accountId -> "id1,id2"
        var identMail = new Dictionary<string, string>();  // identId -> email

        foreach (string line in content.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None))
        {
            Match m = Pref.Match(line);
            if (!m.Success) continue;
            string key = m.Groups["key"].Value;
            if (!PrefsJsEscape.TryUnescape(m.Groups["val"].Value, out string val)) continue; // bad escape -> skip line
            string[] p = key.Split('.');
            if (p.Length == 4 && p[0] == "mail" && p[1] == "server")
            {
                string id = p[2];
                switch (p[3])
                {
                    case "directory-rel": srvDir[id] = NormalizeRel(val); srvPlace[id] = PlaceOf(val, profileRoot); break;
                    case "directory": if (!srvDir.ContainsKey(id)) { srvDir[id] = NormalizeAbs(val, profileRoot); srvPlace[id] = val; } break;
                    case "deferred_to_account": srvDeferred[id] = val; break;
                    case "hostname": srvHost[id] = val; break;
                    case "userName": srvUser[id] = val; break;
                    case "type": srvType[id] = val; break;
                    case "name": srvName[id] = val; break;
                }
            }
            else if (p.Length == 4 && p[0] == "mail" && p[1] == "account")
            {
                if (p[3] == "server") acctServer[p[2]] = val;
                else if (p[3] == "identities") acctIdents[p[2]] = val;
            }
            else if (p.Length == 4 && p[0] == "mail" && p[1] == "identity" && p[3] == "useremail")
            {
                identMail[p[2]] = val;
            }
        }

        // server -> first identity email (via the account that references it)
        var srvEmail = new Dictionary<string, string>();
        foreach (var (acct, srv) in acctServer)
        {
            if (!acctIdents.TryGetValue(acct, out string? ids)) continue;
            foreach (string idRaw in ids.Split(','))
            {
                string id = idRaw.Trim();
                if (id.Length > 0 && identMail.TryGetValue(id, out string? email) && email.Length > 0)
                { srvEmail[srv] = email; break; }
            }
        }

        string? ShownName(string srv) => new[] { srvName.GetValueOrDefault(srv), srvEmail.GetValueOrDefault(srv), srvHost.GetValueOrDefault(srv) }.FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));

        var result = new Dictionary<string, PrefsAccount>(StringComparer.Ordinal);
        foreach (var (srv, dirKey) in srvDir)
        {
            srvHost.TryGetValue(srv, out string? host);
            srvType.TryGetValue(srv, out string? type);
            string? email = null;
            AddressResolution res;
            if (string.Equals(type, "none", StringComparison.Ordinal))
            {
                res = AddressResolution.LocalFolders;
            }
            else if (srvEmail.TryGetValue(srv, out string? idEmail))
            {
                email = idEmail; res = AddressResolution.Identity;
            }
            else if (srvUser.TryGetValue(srv, out string? user) && user.Contains('@'))
            {
                email = user; res = AddressResolution.Server;
            }
            else { res = AddressResolution.NotFound; }
            result[dirKey] = new PrefsAccount(email, host, res) 
            {
                IsMailStore = type is "pop3" or "imap" or "none" or "ews" or "rss" or "nntp", Name = srvName.GetValueOrDefault(srv), Type = type, UserName = srvUser.GetValueOrDefault(srv), Place = srvPlace.GetValueOrDefault(srv),
                DeliversTo = srvDeferred.TryGetValue(srv, out string? account) && acctServer.TryGetValue(account, out string? target) && target != srv ? ShownName(target) : null,
            };
        }
        return result;
    }

    private static string? PlaceOf(string value, string? profileRoot)
    {
        if (profileRoot is null) return null;
        if (!value.StartsWith("[ProfD]", StringComparison.Ordinal)) return value;
        try { return Path.GetFullPath(Path.Combine(profileRoot, value["[ProfD]".Length..])); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return value; }
    }

    // "[ProfD]ImapMail/imap.example.com" -> "imapmail/imap.example.com"
    private static string NormalizeRel(string v)
    {
        int b = v.IndexOf(']');
        string rel = b >= 0 ? v[(b + 1)..] : v;
        return rel.Replace('\\', '/').Trim('/').ToLowerInvariant();
    }

    // "C:\...\ImapMail\imap.example.com" -> last two segments "imapmail/imap.example.com"
    private static string NormalizeAbs(string v, string? profileRoot)
    {
        // A redirected account can also end in Mail/Local Folders. Only match the
        // selected profile, without accessing any filesystem path from prefs.js.
        if (profileRoot != null)
        {
            string prefix = profileRoot.Replace('\\', '/').TrimEnd('/') + "/";
            string path = v.Replace('\\', '/').TrimEnd('/');
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return path.StartsWith(prefix, comparison)
                ? path[prefix.Length..].ToLowerInvariant()
                : "../" + path.ToLowerInvariant();
        }

        string[] seg = v.Replace('\\', '/').TrimEnd('/').Split('/');
        return seg.Length >= 2
            ? (seg[^2] + "/" + seg[^1]).ToLowerInvariant()
            : v.Replace('\\', '/').ToLowerInvariant();
    }
}
