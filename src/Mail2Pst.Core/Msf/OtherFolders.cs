// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Mork;
using Mail2Pst.Core.Parsing;

namespace Mail2Pst.Core.Msf;

/// <summary>
/// Finds a mail that a folder lists and does not have in another folder of the same account. Gmail shows one mail in several
/// folders and gives it one ID in all of them, X-GM-MSGID. Thunderbird gets that ID from the server, never from the mail, and opens
/// such a mail in the same way. The ID alone is not enough here, because Thunderbird can copy it to the row of another mail:
/// <list type="bullet">
/// <item>every row in the account with the ID agrees on Message-ID, date, subject, sender and size;</item>
/// <item>the folder lists the ID once, and no placeholder of an unfinished copy is used;</item>
/// <item>the bytes in the other folder are exactly as many as the server announced here, and have the same Message-ID.</item>
/// </list>
/// Other servers give no such ID. A Message-ID is no proof: a mailing list, an edited draft or spam can use one again.
/// </summary>
internal sealed class OtherFolders(bool keepOriginals)
{
    private sealed record Folder(string Index, string Path, bool IsMaildir)
    {
        private readonly Lazy<MboxParser.FolderContext> _context = new(() => new(Path));
        public MboxParser.FolderContext Context => _context.Value;
    }

    private readonly record struct Copy(int Folder, UInt128? Identity, bool Stored, long? Place, string? Name);

    private sealed class Account
    {
        public List<Folder> Folders { get; } = [];
        public Dictionary<ulong, List<Copy>> ById { get; } = [];
        /// <summary>The Message-IDs of the mail that is stored, each with the first two folders that have it.</summary>
        public Dictionary<string, (int First, int Second)> Stored { get; } = new(StringComparer.Ordinal);
    }

    private readonly Dictionary<string, Account> _accounts = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>The mails of these rows that are proven to be in another folder, each with its row.</summary>
    public IEnumerable<ParseResult> Take(string index, string source, IReadOnlyList<MsfMessage> rows)
    {
        if (!rows.Any(r => r.ServerId is not null)) yield break;
        Account account = AccountOf(index);
        int here = IndexOf(account, index);
        if (here < 0) yield break;
        foreach (MsfMessage row in rows)
        {
            if (row is not { ServerId: { } id, Identity: { } identity, Size: > 0 } || !account.ById.TryGetValue(id, out List<Copy>? copies)) continue;
            // A placeholder is in no list, so a row that is one is not found here.
            if (copies.Exists(c => c.Identity != identity) || copies.Count(c => c.Folder == here) != 1) continue;
            foreach (Copy copy in copies.Where(c => c.Folder != here && c.Stored))
                if (Read(account.Folders[copy.Folder], copy, row, source) is { } mail) { yield return mail; break; }
        }
    }

    private ParseResult? Read(Folder folder, Copy copy, MsfMessage row, string source)
    {
        // Its warnings belong to the folder that lists the mail, and it has no number in the file of that folder.
        var reference = new SourceReference { SourcePath = source, Identifier = "(other folder)" };
        ParseResult? result = null;
        try
        {
            IMailSourceParser parser = ParserRegistry.Get(folder.IsMaildir ? MaildirStore.Type : "mbox", keepOriginals);
            result = parser is MaildirParser files ? copy.Name is { } name ? files.ReadExact(folder.Path, name, row.Size!.Value, reference, folder.Context) : null
                : copy.Place is { } place ? ((MboxParser)parser).ReadExact(folder.Path, place, row.Size!.Value, reference, folder.Context) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }     // it stays missing, and is reported as that
        if (result?.Message is not { } mail) return null;
        if (MessageIdNormalizer.NormalizeForJoin(mail.MessageId) != MessageIdNormalizer.NormalizeForJoin(row.MessageId))
        {
            foreach (MailAttachment file in mail.OwnedFiles) file.Content.Dispose();
            return null;
        }
        mail.ListedBy = row;
        return result;
    }

    /// <summary>Whether another folder of the account has a mail with this Message-ID. That says nothing about its content.</summary>
    public bool HasMessageId(string index, string id)
    {
        Account account = AccountOf(index);
        return account.Stored.TryGetValue(id, out var folders) && (folders.First != IndexOf(account, index) || folders.Second >= 0);
    }

    private static int IndexOf(Account account, string index) =>
        account.Folders.FindIndex(f => string.Equals(f.Index, Path.GetFullPath(index), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));

    private Account AccountOf(string index)
    {
        string root = Path.GetDirectoryName(Path.GetFullPath(index))!;
        while (root.EndsWith(".sbd", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(root) is { } above) root = above;
        if (_accounts.TryGetValue(root, out Account? account)) return account;
        _accounts[root] = account = new();
        foreach (string file in IndexesIn(root))
        {
            string path = file[..^4];
            bool maildir = Directory.Exists(path) && MaildirStore.Is(path);
            int number = account.Folders.Count;
            account.Folders.Add(new(file, path, maildir));
            bool hasFile = maildir || File.Exists(path), onServer = FolderWithoutMail.IsInServerStore(file);
            try
            {
                foreach (MsfMessage row in MsfMessageReader.Read(MorkReader.ParseSharedReadWrite(file)).Messages)
                {
                    // Only folders of a server mark the mail that is stored. Others have all of it.
                    bool stored = hasFile && !row.IsExpunged && (!onServer || (row.RawFlags & MsfMessageFlags.Offline) != 0);
                    if (stored && MessageIdNormalizer.NormalizeForJoin(row.MessageId) is { } id && (!account.Stored.TryGetValue(id, out var known) || known.First != number && known.Second < 0))
                        account.Stored[id] = account.Stored.ContainsKey(id) ? (known.First, number) : (number, -1);
                    if (row.ServerId is not { } serverId || row.IsPlaceholder) continue;
                    if (!account.ById.TryGetValue(serverId, out List<Copy>? copies)) account.ById[serverId] = copies = new(2);
                    copies.Add(new(number, row.Identity, stored && (row.RawFlags & MsfMessageFlags.Offline) != 0, maildir ? null : row.LiveOffset, maildir ? row.StoreName : null));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MorkFormatException) { }      // its own folder reports it
        }
        return account;
    }

    // Only where Thunderbird keeps folders, so a file that the user put somewhere does not start a search of the disk.
    private static IEnumerable<string> IndexesIn(string root)
    {
        var open = new Stack<string>([root]);
        while (open.TryPop(out string? folder))
        {
            string[] files, below;
            try
            {
                files = Directory.GetFiles(folder, "*.msf");
                below = new DirectoryInfo(folder).GetDirectories("*.sbd").Where(d => (d.Attributes & FileAttributes.ReparsePoint) == 0).Select(d => d.FullName).ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (string file in files.Where(f => f.EndsWith(".msf", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal)) yield return file;
            foreach (string next in below) open.Push(next);
        }
    }
}
