// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Reverse;

namespace Mail2Pst.Core.Tests.Reverse;

/// <summary>Lets a test name folders by their path. In a PST they have a number, as two can have one name.</summary>
internal static class PathTree
{
    private static readonly ConcurrentDictionary<string, uint> Ids = new();
    private static int _last;

    internal static uint Id(IEnumerable<string> path) => Ids.GetOrAdd(string.Join('\0', path), _ => (uint)System.Threading.Interlocked.Increment(ref _last));

    internal static IReadOnlyList<PlannedFolder> Of(IEnumerable<IReadOnlyList<string>> paths) => paths
        .SelectMany(p => Enumerable.Range(1, p.Count).Select(n => p.Take(n).ToArray()))
        .Select(p => new PlannedFolder(Id(p), p.Length == 1 ? null : Id(p[..^1]), p[^1])).Distinct().ToList();

    internal static MboxFolderPlan At(this MboxTreePlan plan, params string[] path) => plan[Id(path)];

    internal static MboxTreeWriteResult Write(this MboxTreeWriter writer, IEnumerable<PstMailItem> items, IEnumerable<IReadOnlyList<string>> folders,
        string root, bool includeEmpty, Action<string>? onWarning = null) =>
        writer.Write(items.Select(i => i with { FolderId = Id(i.FolderPath) }), Of(folders), root, includeEmpty, onWarning);
}
