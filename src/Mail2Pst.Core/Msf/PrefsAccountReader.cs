// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using Mail2Pst.Core.Discovery;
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
    /// <summary>Only its settings are left. Thunderbird does not show it.</summary>
    internal bool IsRemoved { get; init; }
    internal string? Name { get; init; }
    internal string? UserName { get; init; }
    internal string? Type { get; init; }
    /// <summary>The directory as the settings give it, for the user to read. Null when the profile is not known.</summary>
    internal string? Place { get; init; }
    /// <summary>The account that gets the new mail of this one.</summary>
    internal string? DeliversTo { get; init; }
    /// <summary>The other accounts that the settings give the same directory.</summary>
    internal IReadOnlyList<PrefsAccount> Sharers { get; init; } = [];

    /// <summary>Whether both are for one person. An account can be in two profiles, and one without an address cannot give a wrong one.</summary>
    internal bool IsSameUser(PrefsAccount other) =>
        Email is null && other.Email is null
        || Email is not null && Email.Equals(other.Email, StringComparison.OrdinalIgnoreCase)
        || Host is { Length: > 0 } && UserName is { Length: > 0 } && Host.Equals(other.Host, StringComparison.OrdinalIgnoreCase) && UserName.Equals(other.UserName, StringComparison.OrdinalIgnoreCase);
}

/// <summary>How far the settings can be trusted. A part that is lost can be the one that says where mail is.</summary>
internal enum SettingsState { Fine, Missing, Unreadable, Damaged }

/// <summary>
/// Reads Thunderbird account identity from prefs.js: maps each mail-server storage directory
/// (normalized "&lt;store&gt;/&lt;name&gt;") to its resolved email + host. Line-oriented, does NOT run JS.
/// </summary>
public static class PrefsAccountReader
{
    private static readonly Regex Pref = new(
        "^\\s*user_pref\\s*\\(\\s*\"(?<key>[^\"]+)\"\\s*,\\s*\"(?<val>(?:\\\\.|[^\"\\\\])*)\"\\s*\\)\\s*;?\\s*$",
        RegexOptions.CultureInvariant);

    private static readonly Regex Upwards = new(@"^\[ProfD\](?<up>(\.\./)+)(?<rest>.*)$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The place on another drive or computer, or null. Windows has no relative path to one. Thunderbird writes "[ProfD]../../../D:/Mail",
    /// with more steps up than there are, cannot follow it, and takes the absolute path.
    /// </summary>
    private static string? OtherDrive(string value, string? profileRoot)
    {
        if (Upwards.Match(value) is not { Success: true } m) return null;
        string rest = m.Groups["rest"].Value;
        if (rest.Length > 1 && char.IsAsciiLetter(rest[0]) && rest[1] == ':') return rest;
        return OperatingSystem.IsWindows() && profileRoot is not null && m.Groups["up"].Length / 3 >= profileRoot.Split('\\', StringSplitOptions.RemoveEmptyEntries).Length
            ? @"\\" + rest.Replace('/', '\\') : null;
    }

    private static readonly Regex AddedVersion = new("^\\s*user_pref\\s*\\(\\s*\"mailnews\\.append_preconfig_accounts\\.version\"\\s*,\\s*(-?\\d+)\\s*\\)", RegexOptions.CultureInvariant);

    // A line of the settings that is whole.
    private static readonly Regex Whole = new(
        "^\\s*user_pref\\s*\\(\\s*\"(?:\\\\.|[^\"\\\\])+\"\\s*,\\s*(?:\"(?:\\\\.|[^\"\\\\])*\"|-?\\d+|true|false)\\s*\\)\\s*;?\\s*$",
        RegexOptions.CultureInvariant);

    public static IReadOnlyDictionary<string, PrefsAccount> Read(string prefsJsPath) => Read(prefsJsPath, out _);

    internal static IReadOnlyDictionary<string, PrefsAccount> Read(string prefsJsPath, out SettingsState state)
    {
        state = SettingsState.Fine;
        try { return ParseText(ReadText(prefsJsPath), Path.GetDirectoryName(Path.GetFullPath(prefsJsPath)), out state); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            state = ex is FileNotFoundException or DirectoryNotFoundException ? SettingsState.Missing : SettingsState.Unreadable;
            return new Dictionary<string, PrefsAccount>(StringComparer.Ordinal);
        }
    }

    // Another program can have the file open to write to it.
    private static string ReadText(string path)
    {
        using var file = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        return file.ReadToEnd();
    }

    private static string[] Lines(string content) => content.Split(["\r\n", "\r", "\n"], StringSplitOptions.None);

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
            foreach (string line in Lines(ReadText(Path.Combine(profile, "prefs.js"))))
                if (Pref.Match(line) is { Success: true } m && m.Groups["key"].Value.Split('.') is ["mail", "identity", _, "useremail"] or ["mail", "server", _, "userName"] or ["calendar", "registry", _, "username"] && PrefsJsEscape.TryUnescape(m.Groups["val"].Value, out string address) && address.Contains('@')) own.Add(address.Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return own;
    }

    /// <summary>
    /// Whether no account of these settings uses the folder. False when that is not certain: the settings are damaged, there is no
    /// list of accounts, or it names one whose place is not known.
    /// </summary>
    internal static bool HasForgotten(string prefsJsPath, string folder)
    {
        IReadOnlyDictionary<string, PrefsAccount> accounts = Read(prefsJsPath, out SettingsState state);
        if (state != SettingsState.Fine) return false;
        IReadOnlyDictionary<string, string> texts = Texts(prefsJsPath);
        string[] listed = new[] { "accounts", "appendaccounts" }.SelectMany(k => texts.GetValueOrDefault("mail.accountmanager." + k, "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToArray();
        if (!texts.ContainsKey("mail.accountmanager.accounts") || listed.Length == 0 || !accounts.Values.Any(a => !a.IsRemoved)) return false;
        if (listed.Any(id => !texts.TryGetValue($"mail.account.{id}.server", out string? server)
            || !texts.ContainsKey($"mail.server.{server}.directory-rel") && !texts.ContainsKey($"mail.server.{server}.directory"))) return false;
        var links = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string own = Links.Physical(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), links);
        foreach (PrefsAccount account in accounts.Values.Where(a => !a.IsRemoved))
        {
            if (Discovery.MailProfileDiscovery.FullPlace(account) is not { } place) return false;
            string at = Links.Physical(Path.TrimEndingDirectorySeparator(place), links);
            if ((own + Path.DirectorySeparatorChar).StartsWith(at + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || (at + Path.DirectorySeparatorChar).StartsWith(own + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    /// <summary>The folder that has the settings. Somebody can choose the folder with the mail in it, "Mail" or "ImapMail", in place of the profile.</summary>
    internal static string? FolderOfSettings(string? chosen)
    {
        if (string.IsNullOrWhiteSpace(chosen) || File.Exists(Path.Combine(chosen, "prefs.js"))) return chosen;
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(chosen));
        return Path.GetFileName(full).ToLowerInvariant() is "mail" or "imapmail" && Path.GetDirectoryName(full) is { } above && File.Exists(Path.Combine(above, "prefs.js")) ? above : chosen;
    }

    /// <summary>All settings that are a text.</summary>
    internal static IReadOnlyDictionary<string, string> Texts(string prefsJsPath)
    {
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (string line in Lines(ReadText(prefsJsPath)))
                if (Pref.Match(line) is { Success: true } m && PrefsJsEscape.TryUnescape(m.Groups["val"].Value, out string value)) texts[m.Groups["key"].Value] = value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return texts;
    }

    public static IReadOnlyDictionary<string, PrefsAccount> ParseText(string content) => ParseText(content, null, out _);

    private static IReadOnlyDictionary<string, PrefsAccount> ParseText(string content, string? profileRoot, out SettingsState state)
    {
        bool damaged = !content.Contains("user_pref", StringComparison.Ordinal);     // Thunderbird always writes settings
        string last = "";
        var srvDir = new Dictionary<string, string>();   // serverId -> normalized store/name
        var srvHost = new Dictionary<string, string>();
        var srvUser = new Dictionary<string, string>();
        var srvType = new Dictionary<string, string>();
        var srvName = new Dictionary<string, string>();
        var srvPlace = new Dictionary<string, string?>();
        var srvAbsolute = new Dictionary<string, string>();
        var srvRelative = new Dictionary<string, string>();
        var srvDeferred = new Dictionary<string, string>();   // serverId -> accountId
        var acctServer = new Dictionary<string, string>(); // accountId -> serverId
        var hasMore = new HashSet<string>();     // accounts with a line other than the one with their server
        string? listed = null, added = null;
        bool tookThemOver = false;
        var acctIdents = new Dictionary<string, string>(); // accountId -> "id1,id2"
        var identMail = new Dictionary<string, string>();  // identId -> email

        foreach (string line in Lines(content))
        {
            if (!string.IsNullOrWhiteSpace(line)) last = line;
            damaged |= CanBeOfALostAccount(line);
            Match m = Pref.Match(line);
            if (!m.Success)
            {
                if (AddedVersion.Match(line) is { Success: true } v) tookThemOver = !int.TryParse(v.Groups[1].ValueSpan, out int number) || number > 1;
                continue;
            }
            string key = m.Groups["key"].Value;
            if (!PrefsJsEscape.TryUnescape(m.Groups["val"].Value, out string val)) { damaged |= IsOfAnAccount(line); continue; } // bad escape -> skip line
            string[] p = key.Split('.');
            if (p.Length == 4 && p[0] == "mail" && p[1] == "server")
            {
                string id = p[2];
                switch (p[3])
                {
                    case "directory-rel": srvDir[id] = NormalizeRel(val); srvRelative[id] = val; break;
                    case "directory": srvAbsolute[id] = val; if (!srvDir.ContainsKey(id)) { srvDir[id] = NormalizeAbs(StoreApp.Real(val, profileRoot), profileRoot); srvPlace[id] = val; } break;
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
                else hasMore.Add(p[2]);
                if (p[3] == "identities") acctIdents[p[2]] = val;
            }
            else if (key == "mail.accountmanager.accounts") listed = val;
            else if (key == "mail.accountmanager.appendaccounts") added = val;
            else if (p.Length == 4 && p[0] == "mail" && p[1] == "identity" && p[3] == "useremail")
            {
                identMail[p[2]] = val;
            }
        }

        // A file that ends too early lost everything after it.
        damaged |= last.TrimStart() is { Length: > 0 } end && end[0] is not ('/' or '*' or '#') && !Whole.IsMatch(last);
        // Thunderbird shows the accounts in its list, in that order, and one for each server. Without the list, all count.
        // It adds the ones of an administrator once. Then it raises the version, and only its own list counts.
        string[] lost = (listed ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(id => !acctServer.ContainsKey(id)).ToArray();
        if (added is not null && !tookThemOver) listed += "," + added;
        var shown = new Dictionary<string, string>();
        foreach (string id in (listed ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (acctServer.TryGetValue(id, out string? of) && !shown.ContainsValue(of)) shown.TryAdd(id, of);
        bool isListed = listed is not null && acctServer.Count > 0;
        if (isListed) acctServer = shown;
        // What is left of an account that was removed has no account.
        bool IsUsed(string srv) => !isListed && acctServer.Count == 0 || acctServer.ContainsValue(srv);
        damaged |= srvDir.Keys.Any(srv => string.IsNullOrEmpty(srvType.GetValueOrDefault(srv)) && IsUsed(srv));
        // Thunderbird writes the place of each account in its list. Chat has no mail.
        damaged |= acctServer.Values.Any(srv => srvType.GetValueOrDefault(srv) is not "im" && !srvDir.ContainsKey(srv));
        // An account in the list without its server. When nothing else is left of it, a server that no account has can be the one.
        damaged |= lost.Any(hasMore.Contains) || lost.Length > 0 && srvDir.Keys.Any(srv => srvType.GetValueOrDefault(srv) is not "im" && !IsUsed(srv));
        state = damaged ? SettingsState.Damaged : SettingsState.Fine;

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

        var used = new HashSet<string>(StringComparer.Ordinal);
        string? seen = profileRoot is null ? null : StoreApp.SeenAs(profileRoot);
        foreach (var (srv, relative) in srvRelative)
            srvPlace[srv] = OtherDrive(relative, seen) is { } other ? srvAbsolute.GetValueOrDefault(srv) ?? other : PlaceOf(relative, seen);
        foreach (string srv in srvPlace.Keys.ToList())
            if (srvPlace[srv] is { } place) srvPlace[srv] = StoreApp.Real(place, profileRoot);
        if (profileRoot is not null)
            foreach (var (srv, relative) in srvRelative)
                if (Upwards.IsMatch(relative) && OtherDrive(relative, seen) is null && srvPlace[srv] is { } usual) srvPlace[srv] = NearestPlace(relative, usual, srvAbsolute.GetValueOrDefault(srv), profileRoot);

        string? ShownName(string srv) => new[] { srvName.GetValueOrDefault(srv), srvEmail.GetValueOrDefault(srv), srvHost.GetValueOrDefault(srv) }.FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));

        var result = new Dictionary<string, PrefsAccount>(StringComparer.Ordinal);
        foreach (var (srv, dirKey) in srvDir.OrderBy(s => IsUsed(s.Key)))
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
            IReadOnlyList<PrefsAccount> sharers = IsUsed(srv) && result.TryGetValue(dirKey, out PrefsAccount? before) && used.Contains(dirKey) ? [before with { Sharers = [] }, .. before.Sharers] : [];
            if (IsUsed(srv)) used.Add(dirKey);
            result[dirKey] = new PrefsAccount(email, host, res)
            {
                IsMailStore = !string.IsNullOrEmpty(type) && type is not "im",      // add-ons have types of their own; "im" is chat
                Sharers = sharers,
                IsRemoved = !IsUsed(srv),
                Name = srvName.GetValueOrDefault(srv), Type = type, UserName = srvUser.GetValueOrDefault(srv), Place = srvPlace.GetValueOrDefault(srv),
                DeliversTo = srvDeferred.TryGetValue(srv, out string? account) && acctServer.TryGetValue(account, out string? target) && target != srv ? ShownName(target) : null,
            };
        }
        return result;
    }

    // The name of a setting, when all of it can be read.
    private static readonly Regex Named = new("^\\s*user_pref\\s*\\(\\s*\"[^\"\\p{C}\uFFFD]+\"\\s*,", RegexOptions.CultureInvariant);

    /// <summary>A line that is damaged, unless it still says that it is about something else. Without its name it can be the one with the place of the mail.</summary>
    private static bool CanBeOfALostAccount(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || line.TrimStart()[0] is '/' or '*' or '#') return false;
        return !Named.IsMatch(line) || IsOfAnAccount(line) && (!Whole.IsMatch(line) || line.Contains('\0'));
    }

    private static bool IsOfAnAccount(string line) => line.TrimStart().StartsWith("user_pref", StringComparison.Ordinal)
        && (line.Contains("\"mail.server.", StringComparison.Ordinal) || line.Contains("\"mail.account.", StringComparison.Ordinal) || line.Contains("\"mail.identity.", StringComparison.Ordinal));

    /// <summary>
    /// The way up from the profile leads elsewhere when somebody opens the profile through a link, or copied it to another depth.
    /// Then it counts from where the profile really is, or the full path does, which Thunderbird writes at the same time.
    /// </summary>
    private static string NearestPlace(string relative, string usual, string? absolute, string profileRoot)
    {
        var links = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string real = Discovery.Links.Physical(Path.TrimEndingDirectorySeparator(profileRoot), links);
        string? behind = real.Equals(Path.TrimEndingDirectorySeparator(profileRoot), StringComparison.OrdinalIgnoreCase) || PlaceOf(relative, StoreApp.SeenAs(real)) is not { } way ? null : StoreApp.Real(way, real);
        string? full = absolute is null ? null : StoreApp.Real(absolute, real);
        if (behind is not null && full is not null && (Plain(behind) == Plain(full) || Path.IsPathFullyQualified(full) && Plain(Discovery.Links.Physical(behind, links)) == Plain(Discovery.Links.Physical(Path.GetFullPath(full), links))) && Directory.Exists(behind)) return behind;
        return new[] { usual, behind, full }.FirstOrDefault(Directory.Exists) ?? usual;

        static string Plain(string path) => path.Replace('\\', '/').TrimEnd('/').ToUpperInvariant();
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
