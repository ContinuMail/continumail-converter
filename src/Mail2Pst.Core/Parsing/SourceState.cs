// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;

namespace Mail2Pst.Core.Parsing;

/// <summary>The size and time of a mail store, which show that somebody else wrote to it. Thunderbird can be open, and a backup can be running.</summary>
internal sealed record SourceState(long Bytes, DateTime Modified)
{
    /// <summary>Null when there is no such store, or nobody can tell.</summary>
    internal static SourceState? Of(string path)
    {
        try
        {
            if (File.Exists(path)) return new FileInfo(path) is var file ? new(file.Length, file.LastWriteTimeUtc) : null;
            // Mail that is a file of its own changes the time of the folder that it is in.
            var parts = new[] { "cur", "new" }.Select(p => Path.Combine(path, p)).Where(Directory.Exists).ToList();
            return parts.Count == 0 ? null : new(MaildirStore.Size(path), parts.Max(Directory.GetLastWriteTimeUtc));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
