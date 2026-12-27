// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Msf;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Reverse.Items;
using Mail2Pst.Core.Writing;

namespace Mail2Pst.Core.Reverse;

/// <summary>
/// Makes the output a small Thunderbird profile, which Thunderbird imports by itself as an account of its own. It must
/// not be named as the account for Local Folders: Thunderbird then adds the mail to that of the user and deletes every
/// index, and with them the names of the folders.
/// </summary>
internal static partial class ThunderbirdProfileWriter
{
    private const string HostPrefix = "cmexport-";
    private const string Directory = "ContinuMail";

    /// <summary>The place of the mail in the output.</summary>
    public static string MailRoot(string output) => Path.Combine(output, "Mail", Directory);

    /// <summary>Whether the account of this host came from an export of ours.</summary>
    public static bool IsExport(string? host) => host?.StartsWith(HostPrefix, StringComparison.OrdinalIgnoreCase) == true;

    public static string NewHost() => HostPrefix + Guid.NewGuid().ToString("N")[..8];

    /// <param name="final">Where the output will be. Thunderbird opens a calendar there and does not copy it.</param>
    public static void Write(string output, string accountName, IReadOnlyList<TagEntry>? tags = null, string? host = null, ItemExport? items = null, string? final = null)
    {
        // Every export needs a host of its own. Thunderbird drops an account whose type, host and user another one has,
        // without a word and only at the next start, so the mail of a second PST would be copied but never shown.
        host ??= NewHost();
        var prefs = new StringBuilder();
        void Pref(string name, string value) => prefs.Append("user_pref(").Append(PrefsJsEscape.Quote(name)).Append(", ").Append(PrefsJsEscape.Quote(value)).Append(");\n");
        Pref("mail.accountmanager.accounts", "account1");
        Pref("mail.account.account1.server", "server1");
        Pref("mail.server.server1.type", "none");
        Pref("mail.server.server1.hostname", host);
        Pref("mail.server.server1.userName", "nobody");
        Pref("mail.server.server1.name", string.IsNullOrWhiteSpace(accountName) ? "Outlook mail" : accountName);
        Pref("mail.server.server1.directory-rel", "[ProfD]Mail/" + Directory);
        Pref("mail.server.server1.storeContractID", "@mozilla.org/msgstore/berkeleystore;1");
        // Thunderbird leaves a tag alone that the user already has under the same key.
        foreach (TagEntry tag in tags ?? [])
        {
            Pref($"mailnews.tags.{tag.Key}.tag", tag.Name);
            Pref($"mailnews.tags.{tag.Key}.color", tag.Hex is { } hex ? hex == TagTable.NoColour ? hex.ToLowerInvariant() : hex : TagTable.NoColour);
        }
        void Raw(string name, string value) => prefs.Append("user_pref(").Append(PrefsJsEscape.Quote(name)).Append(", ").Append(value).Append(");\n");
        foreach (ExportedStore book in items?.Books ?? [])
        {
            foreach (string line in ContactExport.Preferences(book.Key, book.Name, book.File)) prefs.Append(line).Append('\n');
            if (book.Off) Raw($"ldap_2.servers.{book.Key}.enable_autocomplete", "false");
        }
        foreach (ExportedStore calendar in items?.CalendarFiles ?? [])
        {
            string start = $"calendar.registry.{calendar.Key}.";
            Pref(start + "type", "ics");
            Pref(start + "uri", Address(final ?? output, calendar.File));
            Pref(start + "name", calendar.Name);
            if (calendar.Colour is { } colour) Pref(start + "color", colour);
            if (calendar.Off) Raw(start + "disabled", "true");
            else Raw(start + "calendar-main-in-composite", "true");
        }
        if (items?.CalendarFiles is { Count: > 0 } all) Pref("calendar.list.sortOrder", string.Join(' ', all.Select(c => c.Key)));
        using var file = new FileStream(Path.Combine(output, "prefs.js"), FileMode.CreateNew);
        file.Write(new UTF8Encoding(false).GetBytes(prefs.ToString()));
    }

    // Uri takes "%41" in the name of a folder for an "A". A network drive has five slashes, as Gecko writes it.
    internal static string Address(string output, string file)
    {
        string path = Path.GetFullPath(output).Replace(Path.DirectorySeparatorChar, '/').TrimEnd('/') + "/" + file;
        string drive = path.Length > 2 && path[1] == ':' ? path[..2] : "";
        return "file://" + (drive.Length > 0 ? "/" + drive : path.StartsWith("//", StringComparison.Ordinal) ? "/" : "") + string.Join('/', path[drive.Length..].Split('/').Select(Uri.EscapeDataString));
    }

    /// <summary>Lets the calendars be found when the output is not where it was going to be.</summary>
    /// <param name="final">Where it is from now on.</param>
    public static void Relocate(string output, string final)
    {
        string path = Path.Combine(output, "prefs.js");
        if (!File.Exists(path)) return;
        string[] lines = File.ReadAllLines(path);
        bool changed = false;
        for (int i = 0; i < lines.Length; i++)
        {
            Match line = CalendarAddress().Match(lines[i]);
            if (!line.Success) continue;
            lines[i] = line.Groups[1].Value + PrefsJsEscape.Quote(Address(final, ItemExport.Calendars + "/" + Uri.UnescapeDataString(line.Groups[2].Value))) + ");";
            changed = true;
        }
        if (!changed) return;
        string temp = path + ".new";
        File.WriteAllText(temp, string.Join('\n', lines) + "\n", new UTF8Encoding(false));
        TransientFileRetry.Run(() => File.Move(temp, path, overwrite: true));
    }

    [GeneratedRegex("^(user_pref\\(\"calendar\\.registry\\.[^.\"]+\\.uri\", )\"file:[^\"]*/([^/\"]+)\"\\);$")] private static partial Regex CalendarAddress();
}
