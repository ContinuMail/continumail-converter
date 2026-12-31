// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Mail2Pst.Core.Parsing;

/// <summary>
/// A folder in which every mail is a file of its own. Thunderbird keeps them in "cur" and calls them
/// "seconds.MmicrosecondsPprocessQnumber.host.eml". Everything that it knows about a mail is in its index, by that name.
/// Other programs also have "new", for mail that nobody has seen. In "tmp" are files that were never finished.
/// </summary>
internal static partial class MaildirStore
{
    public const string Type = "maildir";
    private const string Seen = "cur", Fresh = "new", Unfinished = "tmp";

    /// <param name="Listed">The name that an index has for it. Null in "new", which Thunderbird does not read.</param>
    public readonly record struct MailFile(string Path, string? Listed);

    /// <summary>An archive or a copy can lose empty folders, so "cur" or "new" is enough when nothing else is there, or an index is.</summary>
    public static bool Is(string folder)
    {
        bool Has(params string[] parts) => Directory.Exists(Path.Combine([folder, .. parts]));
        // An account can have folders with these names. Then "cur" is one of them, and has parts of its own.
        if (Has(Seen, Seen) && (Has(Seen, Unfinished) || Has(Seen, Fresh) || File.Exists(Path.Combine(folder, Seen + ".msf")))) return false;
        if (Has(Seen) && (Has(Unfinished) || Has(Fresh) || File.Exists(folder + ".msf"))) return true;
        return (Has(Seen) || Has(Fresh)) &&
            Directory.EnumerateFileSystemEntries(folder).Select(e => Path.GetFileName(e)).All(name => name is Seen or Fresh or Unfinished || IsOfTheSystem(name));
    }

    /// <summary>Whether a mail program made it: it has more than one of its parts, or files with names that only such a program gives.</summary>
    public static bool IsCertain(string folder)
    {
        try
        {
            return new[] { Seen, Fresh, Unfinished }.Count(p => Directory.Exists(Path.Combine(folder, p))) > 1
                || In(folder, Seen).Concat(In(folder, Fresh)).Any(f => f.Extension.Equals(".eml", StringComparison.OrdinalIgnoreCase) || Delivered().IsMatch(f.Name));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }       // reading it says what is wrong
    }

    // The second in which it was delivered.
    [GeneratedRegex(@"^\d{9,11}\.", RegexOptions.CultureInvariant)]
    private static partial Regex Delivered();

    /// <summary>The mail files in the order in which they were delivered.</summary>
    public static List<MailFile> Files(string folder)
    {
        // It was there when the folder was found. Without it nobody can say that there is no mail.
        if (!Directory.Exists(Path.Combine(folder, Seen)) && !Directory.Exists(Path.Combine(folder, Fresh))) throw new DirectoryNotFoundException("The folder with the mail files is not there.");
        return In(folder, Seen).Select(f => (File: new MailFile(f.FullName, f.Name), Order: OrderOf(f.Name)))
            .Concat(In(folder, Fresh).Select(f => (File: new MailFile(f.FullName, null), Order: OrderOf(f.Name))))
            .OrderBy(f => f.Order.Seconds).ThenBy(f => f.Order.Part).ThenBy(f => f.Order.Number).ThenBy(f => Path.GetFileName(f.File.Path), StringComparer.Ordinal)
            .Select(f => f.File).ToList();
    }

    /// <summary>The file that an index has under this name, or null.</summary>
    public static string? PathOf(string folder, string name) => In(folder, Seen).FirstOrDefault(f => f.Name == name)?.FullName;

    public static long Size(string folder) => In(folder, Seen).Concat(In(folder, Fresh)).Sum(f => f.Length);

    /// <summary>Files in the folder that are not where a mail belongs, and links, which are not followed.</summary>
    public static int NotRead(string folder)
    {
        int count = 0;
        foreach (FileSystemInfo entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
        {
            if (entry is not DirectoryInfo part) { if (!IsOfTheSystem(entry.Name)) count++; }
            else if (IsLink(part)) count++;
            else if (part.Name is Seen or Fresh)
                count += part.EnumerateFileSystemInfos().Sum(e => IsLink(e) ? 1 : e is DirectoryInfo below ? Below(below) : 0);
            else count += Below(part);
        }
        return count;

        static int Below(DirectoryInfo part)
        {
            int count = 0;
            var open = new Stack<DirectoryInfo>([part]);
            while (open.TryPop(out DirectoryInfo? next))
                foreach (FileSystemInfo entry in next.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
                    if (entry is DirectoryInfo below && !IsLink(below)) open.Push(below);
                    else if (!IsOfTheSystem(entry.Name)) count++;
            return count;
        }
    }

    private static IEnumerable<FileInfo> In(string folder, string part)
    {
        var place = new DirectoryInfo(Path.Combine(folder, part));
        return !place.Exists || IsLink(place) ? [] : place.EnumerateFiles("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }).Where(f => !IsLink(f) && !IsOfTheSystem(f.Name));
    }

    private static bool IsLink(FileSystemInfo entry) => Discovery.Links.Is(entry);

    // Windows and macOS write these into any folder.
    private static bool IsOfTheSystem(string name) => name is "Thumbs.db" or "ehthumbs.db" or "desktop.ini" or ".DS_Store" || name.StartsWith("._", StringComparison.Ordinal);

    private static (long Seconds, long Part, long Number) OrderOf(string name)
    {
        Match m = NameForm().Match(name);
        return m.Success ? (Of(m.Groups[1]), Of(m.Groups[2]), Of(m.Groups[3])) : (long.MaxValue, 0, 0);
        static long Of(Group g) => g.Success && long.TryParse(g.ValueSpan, out long n) ? n : 0;
    }

    [GeneratedRegex(@"^([0-9]{1,18})\.(?:M([0-9]{1,18}))?(?:P[0-9]+)?(?:Q([0-9]{1,18}))?", RegexOptions.CultureInvariant)]
    private static partial Regex NameForm();
}
