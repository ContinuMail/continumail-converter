// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Scanning;
using Mail2Pst.Core.Writing;

namespace Mail2Pst.Core.Parsing;

/// <summary>Reads the mail of a <see cref="MaildirStore"/>. Each file goes through the reader for mbox, without its quoting.</summary>
internal sealed class MaildirParser(MboxParser reader) : IMailSourceParser
{
    public IEnumerable<ParseResult> Parse(string path, Action<long>? onBytesRead = null)
    {
        var context = new MboxParser.FolderContext(path);
        long done = 0;
        int number = 0;
        foreach (MaildirStore.MailFile file in MaildirStore.Files(path))
        {
            // The name of a file has the name of the computer in it, so it is in no report.
            ParseResult result = reader.ParseFile(file.Path, new SourceReference { SourcePath = path, Identifier = $"message #{++number}" }, context, out long size);
            if (result.Message is { } mail) mail.StoreName = file.Listed;
            onBytesRead?.Invoke(done += size);
            yield return result;
        }
    }

    /// <summary>The same as <see cref="MboxParser.ReadExact"/> for the file with this name.</summary>
    internal ParseResult? ReadExact(string folder, string name, long octets, SourceReference sourceRef, MboxParser.FolderContext context)
    {
        if (Path.GetFileName(name) != name || MaildirStore.PathOf(folder, name) is not { } path) return null;
        using (FileStream file = File.OpenRead(path))
            if (MboxParser.OctetsOf(file) != octets) return null;
        ParseResult result = reader.ParseFile(path, sourceRef, context, out _);
        return result.Success ? result : null;
    }

    internal static MaildirParser ForScan => (MaildirParser)ParserRegistry.GetForScan(MaildirStore.Type);

    /// <summary>The same as <see cref="MboxParser.ScanRange"/> for some of the files.</summary>
    /// <param name="context">One for the whole folder: it reads every file to know the language of the labels.</param>
    internal RangeScanResult ScanFiles(MboxParser.FolderContext context, string path, List<MaildirStore.MailFile> files, int from, int to, Action<long> onBytesRead)
    {
        var messages = new List<RangeMessage>();
        for (int i = from; i < to; i++)
        {
            ParseResult result = reader.ParseFile(files[i].Path, new SourceReference { SourcePath = path }, context, out long size);
            onBytesRead(size);
            if (result.Message is not { } mail) { messages.Add(new(0, null, result.Error, [])); continue; }
            foreach (MailAttachment attachment in mail.OwnedFiles) attachment.Content.Dispose();
            messages.Add(new(PstWriter.EstimateMessageSize(mail), mail.Date ?? mail.ReceivedDate, null, result.Warnings ?? []));
        }
        return new RangeScanResult(from, messages);
    }

    public int CountMessages(string path) => MaildirStore.Files(path).Count;
}
