// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Msf;
using Mail2Pst.Core.Reporting;

namespace Mail2Pst.Core.Parsing;

/// <summary>
/// The source types for a folder of Thunderbird that has no mail file which can be read. The folder is made in the PST
/// all the same, and the run reports what is missing in it.
/// </summary>
internal sealed class FolderWithoutMail : IMailSourceParser
{
    /// <summary>Only the index is there. The path is that of the index.</summary>
    public const string Index = "index";
    /// <summary>A saved search. It gets no folder.</summary>
    public const string Search = "search";
    public const string NotMbox = "not-mbox", Unreadable = "unreadable";
    /// <summary>A link to a place that is not there.</summary>
    public const string Link = "link";

    public static readonly string[] Types = [Index, Search, NotMbox, Unreadable, Link];
    public static bool Is(string type) => Types.Contains(type, StringComparer.OrdinalIgnoreCase);

    public IEnumerable<ParseResult> Parse(string path, Action<long>? onBytesRead = null) => [];
    public int CountMessages(string path) => 0;

    /// <summary>Reports what is missing. False when the folder is really empty.</summary>
    /// <param name="taken">So many of its mails came from other folders.</param>
    public static bool Report(string type, string path, ConversionReport report, int taken = 0)
    {
        switch (type.ToLowerInvariant())
        {
            case Index:
                MsfFolderSummary? index = MsfFolderSummary.Read(path);
                if (index is { Mails: > 0 }) { report.RecordMissingMail(path, index.Mails - taken, CanDownload(path, index), index.Stored > 0); return true; }
                if (index is { NeverOpened: true }) { ReportNotOpened(path, report); return true; }
                // Thunderbird makes the file of a server folder with its first mail. A local folder always has one.
                if (index is { OnServer: true }) return false;
                if (index is { SaysEmpty: true }) { report.RecordCount(path, "empty-folder-file-missing", IssueOrigin.Notice, 1); return true; }
                report.RecordSourceSkipped(path, "The mail file of a folder is missing, and its index does not say whether it had mail.", "profile-orphan-msf");
                return true;
            case NotMbox:
                report.RecordSourceSkipped(path, "A file in a mail folder does not begin with a mail. It was not converted.", "profile-not-mbox");
                return true;
            case Link:
                report.RecordCount(path, "profile-symlink-skipped", IssueOrigin.Unavailable, 1);      // such as a drive that is not connected
                return true;
            default:
                report.RecordSourceSkipped(path, "A folder could not be read. It was not converted.", "profile-unreadable");
                return true;
        }
    }

    /// <summary>Nobody knows whether mail is missing, so this does not pass for an empty folder.</summary>
    public static void ReportNotOpened(string path, ConversionReport report, string code = ConversionReport.FolderNotOpened)
    {
        // Without an index nobody knows what the folder had. With one, it was only never opened.
        if (OldFolderOf(path, mayHaveMail: code == ConversionReport.FolderNotOpened) is { } old) report.RecordOldFolder(path, old, 0);
        else report.RecordCount(path, code, OriginOfMissing(path), 1);
    }

    /// <summary>
    /// The folder of an account that the user removed. Thunderbird leaves the folder and forgets the account, so nobody expects more
    /// mail from it than there is. Null wherever that is not certain, because then mail can be missing.
    /// </summary>
    /// <param name="mayHaveMail">Also when some of its mail is on this computer. Only for mail that was never here.</param>
    internal static string? OldFolderOf(string path, bool mayHaveMail)
    {
        for (string? at = Path.GetDirectoryName(Path.GetFullPath(path)); at is not null; at = Path.GetDirectoryName(at))
            if (Path.GetDirectoryName(at) is { } store && Path.GetFileName(store).Equals("ImapMail", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(store) is { } profile)
                return PrefsAccountReader.HasForgotten(Path.Combine(profile, "prefs.js"), at) && (mayHaveMail || IsWithoutMail(at)) ? at : null;
        return null;
    }

    private static bool IsWithoutMail(string folder)
    {
        var open = new Stack<string>([folder]);
        try
        {
            while (open.TryPop(out string? next))
                foreach (FileSystemInfo entry in new DirectoryInfo(next).EnumerateFileSystemInfos())
                {
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
                    if (entry is DirectoryInfo) open.Push(entry.FullName);
                    // The index, the filters and their log.
                    else if (entry is FileInfo { Length: > 0 } && entry.Extension.ToLowerInvariant() is not (".msf" or ".dat" or ".html")) return false;
                }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>For a folder in the list, before anything is converted.</summary>
    internal static bool IsOfRemovedAccount(DiscoveredSource s) => s.State switch
    {
        FolderState.NotOpened => OldFolderOf(s.Path, true) is not null,
        FolderState.IndexOnly => OldFolderOf(s.Path, MsfFolderSummary.Read(s.MsfPath ?? s.Path) is { Stored: 0 }) is not null,
        _ => false,
    };

    /// <summary>Whether a mail server can still give the mail. A local folder had all of its mail, and lost it.</summary>
    public static bool CanDownload(string path, MsfFolderSummary? index) => IsInServerStore(path) || IsInNewsStore(path) || index is { OnServer: true };

    /// <summary>Whether Thunderbird keeps mail of an IMAP account in this place.</summary>
    public static bool IsInServerStore(string path) =>
        Path.GetFullPath(path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).SkipLast(1)
            .LastOrDefault(d => d.Equals("Mail", StringComparison.OrdinalIgnoreCase) || d.Equals("ImapMail", StringComparison.OrdinalIgnoreCase)) is { Length: 8 };

    /// <summary>Whether the folder is a newsgroup: "News/server/group" in a profile. A mail folder can be called News too.</summary>
    public static bool IsInNewsStore(string path) =>
        Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(path))) is { } store && Path.GetFileName(store).Equals("News", StringComparison.OrdinalIgnoreCase)
        && Path.GetDirectoryName(store) is { } profile && File.Exists(Path.Combine(profile, "prefs.js"));

    /// <summary>Thunderbird keeps only the list of a newsgroup, unless the user asks for more. What others wrote there is no mail that the user lost.</summary>
    internal static IssueOrigin OriginOfMissing(string path) => IsInNewsStore(path) ? IssueOrigin.Notice : IssueOrigin.Unavailable;
}
