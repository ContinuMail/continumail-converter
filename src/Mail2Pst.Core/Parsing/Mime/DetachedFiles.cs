// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using Mail2Pst.Core.Models;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>
/// Puts files that were detached in Thunderbird back into their mail. Only files in one folder that the user has named:
/// the address is a line in a mail, so any sender can write one that leads to a private file.
/// </summary>
internal sealed class DetachedFiles(string folder)
{
    private readonly string _folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    /// <returns>What was reported about each link that is a file now.</returns>
    internal List<string?> AddTo(MailMessage mail)
    {
        List<string?> added = [];
        // The arrangement has the note that stood in place of the file. Everything else in it still holds.
        BodyLayout.Node? tree = BodyLayout.TreeOf(mail.Layout);
        foreach (var (index, file) in mail.Attachments.Index())
        {
            if (file.Link is not { } link || Find(link) is not { } path) continue;
            bool found = true;
            BodyLayout.Node? with = tree is null ? null : WithFile(tree);
            if (!found) continue;   // it stays a link
            try
            {
                using var buffer = new AttachmentBuffer(4L << 20, () => Path.Combine(Path.GetTempPath(), $"mail2pst-{Guid.NewGuid()}"));
                using (FileStream source = Open(path)) Copy(source, buffer);
                file.Content = buffer.Complete();
            }
            catch (AttachmentSourceException) { continue; }   // it stays a link
            file.Link = null;
            tree = with;
            added.Add(file.LinkWarning);

            BodyLayout.Node WithFile(BodyLayout.Node node)
            {
                switch (node)
                {
                    case BodyLayout.Group group: return group with { Parts = group.Parts.Select(WithFile).ToList() };
                    case BodyLayout.File { Original: { } note } one when one.Index == index:
                        return new BodyLayout.File(index, Unnamed: one.Unnamed) { Fields = PartFields.Of(PartFields.Load(note), top: false, file: true) };
                    case BodyLayout.Exact copy when index >= copy.First && index < copy.First + (long)copy.Count:
                        BodyLayout.Exact? whole = ProtectedMail.WithFile(copy, index, link);
                        found &= whole is not null;
                        return whole ?? copy;
                    default: return node;
                }
            }
        }
        if (added.Count > 0) mail.Kept = null;      // the mail has more than its original now
        if (added.Count > 0) mail.Layout = tree is null ? null : BodyMapper.NoteFor(mail.TextBody, mail.HtmlBody, mail.Attachments, tree);
        return added;
    }

    /// <summary>The file on this disk that the link leads to, or null.</summary>
    internal string? Find(string link)
    {
        if (Reverse.PstMailReader.LinkTo(link) is not { } address || !Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) || !uri.IsFile || uri.IsUnc || uri.Query.Length + uri.Fragment.Length > 0) return null;
        try
        {
            string path = Path.GetFullPath(uri.LocalPath), inside = Path.GetRelativePath(_folder, path);
            if (inside is "." or ".." || Path.IsPathRooted(inside) || inside.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || inside.Contains(':')) return null;
            // A link in the file system can lead out of the folder, and a file in the cloud would be fetched.
            string at = _folder;
            foreach (string name in inside.Split(Path.DirectorySeparatorChar))
            {
                at = Path.Combine(at, name);
                if ((File.GetAttributes(at) & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0) return null;
            }
            return File.Exists(path) ? path : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { return null; }
    }

    private static FileStream Open(string path)
    {
        try { return new(path, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new AttachmentSourceException(ex); }
    }

    // Trouble with the file is not the same as trouble with our own temporary one.
    private static void Copy(FileStream source, Stream target)
    {
        var block = new byte[81920];
        while (true)
        {
            int read;
            try { read = source.Read(block); }
            catch (IOException ex) { throw new AttachmentSourceException(ex); }
            if (read == 0) return;
            target.Write(block.AsSpan(0, read));
        }
    }
}
