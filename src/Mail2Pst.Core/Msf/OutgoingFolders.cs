// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Parsing;

namespace Mail2Pst.Core.Msf;

/// <summary>
/// The folders for which Thunderbird shows the recipient: Sent, Drafts, Templates and Outbox, and those below them
/// (FolderUtils.OUTGOING_FOLDER_FLAGS, nsMsgDBFolder::IsSpecialFolder). Thunderbird marks them itself. The marks are in its list
/// of folders and in the index of each folder, and when it starts it adds those of the settings and of some fixed names.
/// </summary>
internal sealed partial class OutgoingFolders
{
    private const long SentMail = 0x200, Drafts = 0x400, Queue = 0x800, Inbox = 0x1000, Templates = 0x400000, Outgoing = SentMail | Drafts | Queue | Templates;
    private static readonly StringComparison PathCase = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly string? _profile;
    private readonly IReadOnlyDictionary<string, PrefsAccount> _accounts = new Dictionary<string, PrefsAccount>();
    private readonly Dictionary<string, long> _listed = new(StringComparer.FromComparison(PathCase)), _known = new(StringComparer.FromComparison(PathCase));
    private readonly List<(string Scheme, string User, string Host, string[] Path)> _chosen = [];

    public OutgoingFolders(string? profile)
    {
        if (string.IsNullOrWhiteSpace(profile)) return;
        _profile = Path.GetFullPath(profile);
        // The folder with the mail can be chosen in place of the profile.
        if (!File.Exists(Path.Combine(_profile, "prefs.js")) && Path.GetDirectoryName(_profile.TrimEnd(Path.DirectorySeparatorChar)) is { } above && File.Exists(Path.Combine(above, "prefs.js"))) _profile = above;
        string prefs = Path.Combine(_profile, "prefs.js");
        _accounts = PrefsAccountReader.Read(prefs);
        ReadChosen(PrefsAccountReader.Texts(prefs));
        ReadList(Path.Combine(_profile, "folderCache.json"));
    }

    public bool Has(SourceConfig source)
    {
        if (source.Path.Length == 0) return false;
        string file = Path.GetFullPath(source.Path);
        if (source.Type.Equals(FolderWithoutMail.Index, StringComparison.OrdinalIgnoreCase) && file.EndsWith(".msf", StringComparison.OrdinalIgnoreCase)) file = file[..^4];
        string? index = source.MsfPath;
        // The nearest folder with one of the marks decides. The Inbox stays an Inbox, also when sent mail is kept there.
        for (; ; index = null)
        {
            if (!_known.TryGetValue(file, out long flags)) _known[file] = flags = FlagsOf(file, index ?? file + ".msf");
            if ((flags & Outgoing) != 0) return (flags & Inbox) == 0;
            if (Path.GetDirectoryName(file) is not { } above || !above.EndsWith(".sbd", StringComparison.OrdinalIgnoreCase)) return false;
            file = above[..^4];
        }
    }

    private long FlagsOf(string file, string index)
    {
        long flags = 0;
        if (AccountOf(file, out string[] path) is { } account)
        {
            if (path.Length == 1) flags = ByName(account.Type, path[0]);
            if (IsChosen(account, file, path)) flags |= SentMail;
        }
        if (Listed(file + ".msf") is { } listed) return flags | listed;
        // To read an index can take seconds.
        return flags != 0 ? flags : MsfFolderSummary.Flags(index) ?? 0;
    }

    // SetFlagsOnDefaultMailboxes of each kind of account, and nsMsgDBFolder::AddSubfolder.
    private static long ByName(string? type, string name) => (type, name.ToLowerInvariant()) switch
    {
        ("none" or "pop3" or "rss" or "imap", "inbox") => Inbox,
        ("none" or "pop3" or "rss", "unsent messages") => Queue,
        ("none" or "pop3", "sent") => SentMail,
        ("none" or "pop3", "drafts") => Drafts,
        ("none" or "pop3", "templates") => Templates,
        _ => 0,
    };

    // The account in whose directory the file is, and the names from there to the file.
    private PrefsAccount? AccountOf(string file, out string[] path)
    {
        var names = new List<string> { Path.GetFileName(file) };
        string? directory = Path.GetDirectoryName(file);
        for (; directory is not null && directory.EndsWith(".sbd", StringComparison.OrdinalIgnoreCase); directory = Path.GetDirectoryName(directory)) names.Insert(0, Path.GetFileName(directory)[..^4]);
        path = [.. names];
        if (_profile is null || directory is null) return null;
        string Key(string place) => place.Replace('\\', '/').Trim('/').ToLowerInvariant();
        return _accounts.GetValueOrDefault(Key(Path.GetRelativePath(_profile, directory))) ?? _accounts.GetValueOrDefault("../" + directory.Replace('\\', '/').ToLowerInvariant());
    }

    // ---- the settings of the identities -----------------------------------------------------------------

    // nsMsgAccountManager::SetSpecialFolders. The "picker" settings only matter there when the folder does not exist.
    private void ReadChosen(IReadOnlyDictionary<string, string> prefs)
    {
        static string[] List(string? value) => value?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
        string[] accounts = prefs.TryGetValue("mail.accountmanager.accounts", out string? used) ? List(used)
            : [.. prefs.Keys.Select(k => k.Split('.')).Where(k => k is ["mail", "account", _, "identities"]).Select(k => k[2])];
        foreach (string identity in accounts.SelectMany(a => List(prefs.GetValueOrDefault($"mail.account.{a}.identities"))))
            foreach (string folder in new[] { "fcc_folder", "draft_folder", "stationery_folder" })
                if (prefs.TryGetValue($"mail.identity.{identity}.{folder}", out string? address) && Address().Match(address) is { Success: true } m)
                    _chosen.Add((m.Groups[1].Value, Uri.UnescapeDataString(m.Groups[2].Value), Uri.UnescapeDataString(m.Groups[3].Value), m.Groups[4].Value.Split('/').Select(Uri.UnescapeDataString).ToArray()));
    }

    [GeneratedRegex("^([a-z]+)://([^/@]*)@([^/]*)/(.+)$")]
    private static partial Regex Address();

    private bool IsChosen(PrefsAccount account, string file, string[] path)
    {
        string? scheme = account.Type is "none" or "pop3" or "rss" ? "mailbox" : account.Type;
        bool server = scheme == "imap";
        return _chosen.Exists(c => c.Scheme == scheme && c.User == account.UserName && string.Equals(c.Host, account.Host, StringComparison.OrdinalIgnoreCase)
            && c.Path.Length == path.Length && Enumerable.Range(0, path.Length).All(i => Is(c.Path[i], i)));

        bool Is(string name, int level)
        {
            if (name == path[level] || server && (level == 0 && name.Equals("INBOX", StringComparison.OrdinalIgnoreCase) && path[level].Equals(name, StringComparison.OrdinalIgnoreCase) || FromServer(name) == FromServer(path[level]))) return true;
            if (!MsfFolderName.MayBeHashed(path[level])) return false;
            string at = file;
            for (int i = path.Length - 1; i > level; i--) at = Path.GetDirectoryName(at)![..^4];
            return MsfFolderName.Read(at + ".msf", path[level], out _) == name;
        }
    }

    // The names of IMAP (RFC 3501, 5.1.3), which older versions of Thunderbird also used for the files.
    private static string FromServer(string name) => Shifted().Replace(name, m =>
    {
        if (m.Groups[1].Length == 0) return "&";
        string text = m.Groups[1].Value.Replace(',', '/');
        try { return Encoding.BigEndianUnicode.GetString(Convert.FromBase64String(text.PadRight((text.Length + 3) / 4 * 4, '='))); }
        catch (FormatException) { return m.Value; }
    });

    [GeneratedRegex("&([A-Za-z0-9+,]*)-")]
    private static partial Regex Shifted();

    // ---- Thunderbird's list of folders ------------------------------------------------------------------

    private void ReadList(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using JsonDocument list = JsonDocument.Parse(stream);
            if (list.RootElement.ValueKind != JsonValueKind.Object) return;
            foreach (JsonProperty folder in list.RootElement.EnumerateObject())
                if (folder.Value.ValueKind == JsonValueKind.Object && folder.Value.TryGetProperty("flags", out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long flags))
                    _listed[folder.Name.Replace('\\', '/')] = flags;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    private long? Listed(string index)
    {
        if (_listed.TryGetValue(index.Replace('\\', '/'), out long flags)) return flags;
        // The list has whole paths, so those of a copied profile are of another place.
        string inside = Path.GetRelativePath(_profile ?? "/", index).Replace('\\', '/');
        if (_listed.Count == 0 || inside.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(inside)) return null;
        long[] same = _listed.Where(l => l.Key.EndsWith("/" + inside, PathCase)).Select(l => l.Value).Distinct().ToArray();
        return same.Length == 1 ? same[0] : null;
    }
}
