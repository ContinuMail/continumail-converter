// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Mail2Pst.Core.Reverse;

/// <summary>
/// Coerces a PST folder name into a filesystem-safe Thunderbird mbox file/dir base name. Path separators and
/// control characters become spaces, leading and trailing dots and spaces go, and other characters that Windows
/// forbids (<c>: * ? " &lt; &gt; |</c>) or Thunderbird cannot find again (<c># ;</c>) become '_'. A reserved device name gets a '_' in front. A name that reduces to
/// nothing falls back to <c>"Folder"</c>. A name too long for Thunderbird is cut and given a short hash.
/// </summary>
public static partial class MboxFolderNameSanitizer
{
    private const string Fallback = "Folder";

    // Thunderbird knows these folders by the name of the file, and shows its own name for them.
    private static readonly HashSet<string> Standard = new(StringComparer.OrdinalIgnoreCase)
        { "Inbox", "Sent", "Drafts", "Templates", "Trash", "Archives", "Junk", "Unsent Messages", "Outbox" };

    public static string ToFileName(string? folderName) => Visible(Shorten(Clean(folderName), MaxLength));

    internal static bool IsStandard(string file) => Standard.Contains(file);

    /// <summary>The safe name before any shortening.</summary>
    internal static string Clean(string? folderName)
    {
        var sb = new StringBuilder(folderName);
        for (int i = 0; i < sb.Length; i++)
            if (sb[i] is '/' or '\\' or < ' ') sb[i] = ' ';
            else if (sb[i] is ':' or '*' or '?' or '"' or '<' or '>' or '|' or '#' or ';') sb[i] = '_';     // the last two as for MaxLength
        string result = Escape().Replace(sb.ToString(), "_").Trim().Trim('.').Trim();
        return result.Length == 0 ? Fallback : Reserved().IsMatch(result) ? "_" + result : result;
    }

    /// <summary>Thunderbird looks for the mail of a folder with a longer name in a file with another name
    /// (NS_MsgHashIfNecessary), so that folder would be empty.</summary>
    internal const int MaxLength = 55;

    /// <summary>Cuts a longer name and adds a hash of the whole name, so the result is stable and distinct.</summary>
    internal static string Shorten(string name, int maxLength)
    {
        if (name.Length <= maxLength) return name;
        string hash = "~" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..8];
        var kept = new StringBuilder();
        foreach (Rune r in name.EnumerateRunes())
        {
            if (kept.Length + r.Utf16SequenceLength + hash.Length > maxLength) break;
            kept.Append(r.ToString());
        }
        return kept.ToString().TrimEnd(' ', '.') + hash;
    }

    /// <summary>A few letters for a folder that lies very deep. Its real name is in the index. The letters cannot form a
    /// name that Windows reserves.</summary>
    /// <param name="taken">How many names are used beside it. Two letters are enough for some hundreds.</param>
    internal static string Tiny(string name, uint node, int length, int attempt, int taken)
    {
        for (double room = Math.Pow(26, length); room < 3.0 * taken; room *= 26) length++;
        const string letters = "bcdfghjkmpqrstvwxyz2345678";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(name + "\0" + node + "\0" + attempt));
        return string.Concat(hash.Take(length).Select(b => letters[b % letters.Length]));
    }

    [GeneratedRegex(@"^(con|prn|aux|nul|conin\$|conout\$|com[1-9¹²³]|lpt[1-9¹²³]) *(\..*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Reserved();

    // Thunderbird would show "a%20b" as "a b".
    [GeneratedRegex("%(?=[0-9A-Fa-f]{2})")]
    private static partial Regex Escape();

    // Thunderbird does not show a file with one of these names or endings as a folder
    // (nsMsgLocalStoreUtils::nsShouldIgnoreFile), so its mail would seem to be lost.
    private static readonly HashSet<string> Ignored = new(StringComparer.OrdinalIgnoreCase)
    {
        "msgfilterrules.dat", "rules.dat", "filterlog.html", "junklog.html", "rulesbackup.dat", "popstate.dat", "sort.dat", "mailfilt.log", "filters.js",
        "feeds.json", "feeds.json.tmp", "feeds.json.backup", "feeds.json.corrupt", "feeditems.json", "feeditems.json.tmp", "feeditems.json.backup",
        "feeditems.json.corrupt", "feeds.rdf", "feeditems.rdf",
    };
    private static readonly string[] IgnoredEndings = [".snm", ".toc", ".mozmsgs", ".sbd", ".msf"];

    internal static string WithSuffix(string name, string suffix) => Shorten(name, MaxLength - suffix.Length) + suffix;

    /// <summary>The name with as little added as Thunderbird needs to show the folder.</summary>
    internal static string Visible(string name)
    {
        if (Ignored.Contains(name) || IgnoredEndings.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
            return WithSuffix(name, " (mail)");
        if (name.StartsWith("feeditems_error", StringComparison.OrdinalIgnoreCase)) name = "_" + Shorten(name, MaxLength - 1);
        return name[^1] == '~' ? WithSuffix(name, "_") : name;
    }
}
