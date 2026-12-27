// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Mail2Pst.Core.Reverse;

/// <summary>A folder of the PST. Two folders can have one name, so the number tells which it is.</summary>
/// <param name="ParentId">Null at the top.</param>
/// <param name="IsTop">The top of the PST itself, which has no name. The given one was made for its mail.</param>
public sealed record PlannedFolder(uint NodeId, uint? ParentId, string Name, bool IsTop = false);

/// <summary>The on-disk plan for one PST mail folder.</summary>
/// <param name="MboxFilePath">Absolute path of the (extensionless) mbox file for this folder.</param>
/// <param name="SbdDirPath">Absolute path of the <c>Name.sbd/</c> child directory, or null for a leaf.</param>
/// <param name="Renamed">True when the file has another name than the folder.</param>
/// <param name="Moved">True when it lay too deep for Thunderbird and is now beside a folder that it was in.</param>
public sealed record MboxFolderPlan(uint NodeId, string MboxFilePath, string? SbdDirPath, bool Renamed, bool Moved = false)
{
    /// <summary>True when this folder has at least one folder in it.</summary>
    public bool IsStructuralParent => SbdDirPath is not null;
    /// <summary>True when it has folders in the PST, also when they are now beside it.</summary>
    internal bool HasFolders { get; init; }
}

/// <summary>The planned folders, in the order of the PST.</summary>
public sealed class MboxTreePlan(IReadOnlyList<MboxFolderPlan> folders)
{
    private readonly Dictionary<uint, MboxFolderPlan> _byId = folders.ToDictionary(f => f.NodeId);

    public IReadOnlyList<MboxFolderPlan> Folders => folders;
    public MboxFolderPlan this[uint nodeId] => _byId[nodeId];
}

/// <summary>
/// Turns the folders of a PST into an on-disk <see cref="MboxTreePlan"/>: the Thunderbird <c>.sbd</c> layout, with
/// names that the file system allows and Thunderbird shows, and a number where two would be the same. Pure: computes
/// paths only, touches no disk.
/// </summary>
public static class MboxTreePlanner
{
    // Thunderbird on Windows cannot open a path above 259 characters. One such file stops the import of the whole account,
    // and in a profile it hides every folder beside it.
    // The profile in its standard place takes up to 92, with a user name of 20 characters. "Mail\cmexport-12345678-1\" is
    // the folder of the account there, and the index file adds ".msf".
    private const int MaxPath = 259 - 92 - 25 - 4;
    private const int Room = MaxPath - 14;                    // for " (mail)" or a number at two levels
    private const int HashOnly = 9;
    private static readonly int Sbd = ".sbd/".Length;

    /// <summary>Equal names are one file on some system: Windows ignores case, and macOS also how an accent is written.</summary>
    private sealed class OneFile : IEqualityComparer<string>
    {
        public bool Equals(string? a, string? b) => Form(a) == Form(b);
        public int GetHashCode(string name) => Form(name)!.GetHashCode();

        // Some letters have a great or a small form only when the accent is apart from them, others only when it is not.
        private static string? Form(string? name)
        {
            string? upper = name?.ToUpperInvariant();
            try { return upper?.Normalize(System.Text.NormalizationForm.FormD).ToUpperInvariant(); }
            catch (ArgumentException) { return upper; }      // half a character
        }
    }

    /// <param name="folders">Every folder comes after the one it is in.</param>
    public static MboxTreePlan Plan(IReadOnlyList<PlannedFolder> folders, string outputRoot, CancellationToken token = default)
    {
        var parents = folders.Select(f => f.ParentId).OfType<uint>().ToHashSet();
        // As many levels as fit with file names of two letters. Many folders at one place can need longer names.
        for (int levels = (MaxPath - 2) / (2 + Sbd) + 1; ; levels--)
        {
            var (fitting, moved) = Within(levels, folders);
            var plans = Files(fitting, outputRoot, token, out bool tooLong);
            if (!tooLong || levels == 1) return new MboxTreePlan(plans.Select(p => p with { Moved = moved.Contains(p.NodeId), HasFolders = parents.Contains(p.NodeId) }).ToList());
        }
    }

    /// <summary>A free path for one more file in a directory of the tree that is already written. Null when none is short enough.</summary>
    internal static string? PlaceBeside(string outputRoot, string directory, string name)
    {
        string below = Path.GetRelativePath(outputRoot, directory);
        int room = Math.Min(MaxPath - (below == "." ? 0 : below.Length + 1), MboxFolderNameSanitizer.MaxLength);
        if (room < 2 * HashOnly) return null;
        var taken = Directory.Exists(directory) ? Directory.EnumerateFileSystemEntries(directory).Select(e => Path.GetFileName(e)!).ToHashSet(new OneFile()) : [];
        for (int n = 1; ; n++)
        {
            string suffix = n == 1 ? "" : $" ({n})";
            string file = MboxFolderNameSanitizer.Visible(MboxFolderNameSanitizer.Shorten(MboxFolderNameSanitizer.Clean(name), room - suffix.Length)) + suffix;
            // Thunderbird gives a file with the name of a standard folder the role of that folder.
            if (!MboxFolderNameSanitizer.IsStandard(file) && !new[] { "", ".msf", ".sbd" }.Any(end => taken.Contains(file + end))) return Path.Combine(directory, file);
        }
    }

    // A folder below the last level goes beside the one it was in.
    private static (IReadOnlyList<PlannedFolder> Folders, HashSet<uint> Moved) Within(int levels, IReadOnlyList<PlannedFolder> folders)
    {
        var level = new Dictionary<uint, int>();
        var moved = new HashSet<uint>();
        var above = new Dictionary<uint, uint?>();
        var result = new List<PlannedFolder>(folders.Count);
        foreach (PlannedFolder folder in folders)
        {
            uint? parent = folder.ParentId;
            if (parent is { } p && level[p] == levels)
            {
                parent = above[p];
                moved.Add(folder.NodeId);
            }
            above[folder.NodeId] = parent;
            level[folder.NodeId] = parent is { } q ? level[q] + 1 : 1;
            result.Add(folder with { ParentId = parent });
        }
        return (result, moved);
    }

    private static List<MboxFolderPlan> Files(IReadOnlyList<PlannedFolder> folders, string outputRoot, CancellationToken token, out bool tooLong)
    {
        tooLong = false;
        var parents = folders.Where(f => f.ParentId is not null).Select(f => f.ParentId!.Value).ToHashSet();
        var below = new Dictionary<uint, (int Length, int Levels)>();       // the longest path and the most levels inside a folder
        foreach (PlannedFolder folder in folders.Reverse())
        {
            if (folder.ParentId is not { } parent) continue;
            var (inside, levels) = below.GetValueOrDefault(folder.NodeId);
            var known = below.GetValueOrDefault(parent);
            below[parent] = (Math.Max(known.Length, Sbd + MboxFolderNameSanitizer.Clean(folder.Name).Length + inside), Math.Max(known.Levels, levels + 1));
        }
        var used = new Dictionary<uint, HashSet<string>>();      // names in a folder
        var top = new HashSet<string>(new OneFile());
        var next = new Dictionary<uint, Dictionary<string, int>>();      // the number for the next equal name in a folder, 0 is the top
        var depth = new Dictionary<uint, int>();                  // characters of the path so far
        var plans = new Dictionary<uint, MboxFolderPlan>();
        foreach (PlannedFolder folder in folders)
        {
            token.ThrowIfCancellationRequested();
            HashSet<string> taken = folder.ParentId is { } p ? used[p] : top;
            string directory = folder.ParentId is { } q ? plans[q].SbdDirPath! : outputRoot;
            int length = folder.ParentId is { } r ? depth[r] : 0;
            bool isParent = parents.Contains(folder.NodeId);

            // When the folders in this one would not fit with their names, each level gets an equal share of the room.
            string name = MboxFolderNameSanitizer.Clean(folder.Name);
            var (longest, depthBelow) = below.GetValueOrDefault(folder.NodeId);
            int room = Room - length;
            int share = name.Length + longest > room ? room / (depthBelow + 1) - (isParent ? Sbd : 0) : MboxFolderNameSanitizer.MaxLength;
            Func<int, string> numbered;
            bool tiny = share < HashOnly && name.Length > share;
            if (tiny)
            {
                int few = Math.Clamp((MaxPath - length + Sbd) / (depthBelow + 1) - Sbd, 2, HashOnly);
                numbered = n => MboxFolderNameSanitizer.Tiny(folder.Name, folder.NodeId, few, n, taken.Count);
            }
            else
            {
                name = MboxFolderNameSanitizer.Visible(MboxFolderNameSanitizer.Shorten(name, Math.Min(Math.Max(HashOnly, share), MboxFolderNameSanitizer.MaxLength)));
                numbered = n => MboxFolderNameSanitizer.WithSuffix(name, $" ({n})");
                if (!Taken(name)) numbered = _ => name;
            }
            // Only the real inbox may be in a file "Inbox". Thunderbird and the way back go by that name.
            bool Taken(string file) => (file != folder.Name && MboxFolderNameSanitizer.IsStandard(file)) || taken.Contains(file) || (isParent && taken.Contains(file + ".sbd"));
            if (!next.TryGetValue(folder.ParentId ?? 0, out var numbers)) next[folder.ParentId ?? 0] = numbers = new(new OneFile());
            int n = tiny ? 2 : numbers.GetValueOrDefault(name, 2);
            string candidate = numbered(n);
            // A folder with others in it occupies both its file and its directory.
            while (Taken(candidate)) candidate = numbered(++n);
            if (!tiny && candidate != name) numbers[name] = n + 1;
            taken.Add(candidate);
            if (isParent)
            {
                taken.Add(candidate + ".sbd");
                used[folder.NodeId] = new(new OneFile());
                depth[folder.NodeId] = length + candidate.Length + Sbd;
            }
            plans.Add(folder.NodeId, new(folder.NodeId, Path.Combine(directory, candidate), isParent ? Path.Combine(directory, candidate + ".sbd") : null, folder.IsTop || candidate != folder.Name));
            tooLong |= length + candidate.Length > MaxPath;
        }
        return folders.Select(f => plans[f.NodeId]).ToList();
    }
}
