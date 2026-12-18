// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Parsing.Mbox;

namespace Mail2Pst.Core.Discovery;

/// <summary>
/// Reconstructs a nested mail-folder tree (Thunderbird <name> + sibling <name>.sbd/ layout, or a
/// flat directory of .mbox files) into a list of sources each carrying an explicit nested
/// TargetFolderPath. Parse-free: filesystem reads only (a small prefix per file for the content
/// sniff). Raw display names are preserved, but synthesized TargetFolderPath segments are sanitized
/// to valid PST folder names, with a warning emitted when a segment changes.
/// </summary>
public static class MailTreeDiscovery
{
    private static readonly HashSet<string> MetadataExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".msf", ".dat", ".sqlite", ".sqlite-wal", ".sqlite-shm" };

    private sealed class Ctx
    {
        public readonly List<DiscoveredSource> Sources = new();
        public readonly List<DiscoveryWarning> Warnings = new();
        public readonly List<DiscoverySkipped> Skipped = new();
        public bool SawSbd;
        public int MetadataCount;
        public int PairedMsf, UnpairedMbox, OrphanMsf;
    }

    public static DiscoveryResult Discover(string rootDir, IReadOnlyList<string>? pathPrefix = null)
    {
        var ctx = new Ctx();

        // Root enumeration failure propagates (caller treats as fatal). Sub-directory failures
        // are caught inside Walk and recorded.
        string[] rootEntries = Directory.GetFileSystemEntries(rootDir);
        ProcessEntries(rootDir, rootEntries, pathPrefix ?? Array.Empty<string>(), ctx);

        if (ctx.MetadataCount > 0)
            ctx.Skipped.Add(new DiscoverySkipped("metadata-files-skipped", rootDir,
                $"Skipped {ctx.MetadataCount} Thunderbird metadata/index files."));

        AddDuplicateWarnings(ctx);
        AddInvalidNameWarnings(ctx);

        string layout = ComputeLayout(ctx);
        return new DiscoveryResult(rootDir, layout, ctx.Sources, ctx.Warnings, ctx.Skipped,
            new DiscoveryPairingSummary(ctx.PairedMsf, ctx.UnpairedMbox, ctx.OrphanMsf));
    }

    private static void Walk(string dir, IReadOnlyList<string> prefix, Ctx ctx)
    {
        string[] entries;
        try { entries = Directory.GetFileSystemEntries(dir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ctx.Skipped.Add(new DiscoverySkipped("unreadable", dir, ex.Message));
            ctx.Warnings.Add(new DiscoveryWarning("unreadable", dir, null, null, null, null,
                $"Could not read directory: {ex.Message}"));
            return;
        }
        ProcessEntries(dir, entries, prefix, ctx);
    }

    private static void ProcessEntries(string dir, string[] entries, IReadOnlyList<string> prefix, Ctx ctx)
    {
        Array.Sort(entries, (a, b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase));

        // Pre-pass: classify this directory's .msf entries. ONLY a normal, readable, non-reparse,
        // non-directory .msf FILE is eligible to pair (so SP4b never gets a dangerous/invalid MsfPath). A
        // .msf that is a symlink/directory/unreadable is fully handled here — and the main loop below skips
        // ALL .msf-named entries — so each is processed exactly once.
        var msfByBase = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // base -> full .msf path
        foreach (string e in entries)
        {
            string n = Path.GetFileName(e);
            if (!n.EndsWith(".msf", StringComparison.OrdinalIgnoreCase) || n.StartsWith(".", StringComparison.Ordinal))
                continue;
            FileAttributes a;
            try { a = File.GetAttributes(e); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ctx.Skipped.Add(new DiscoverySkipped("unreadable", e, ex.Message));
                ctx.Warnings.Add(new DiscoveryWarning("unreadable", e, null, null, null, null, $"Could not read entry: {ex.Message}"));
                continue;
            }
            if ((a & FileAttributes.ReparsePoint) != 0)
            {
                ctx.Skipped.Add(new DiscoverySkipped("symlink-skipped", e, "Symlink/reparse-point not followed."));
                ctx.Warnings.Add(new DiscoveryWarning("symlink-skipped", e, null, null, null, null, "Symlink/reparse-point skipped."));
                continue;
            }
            if ((a & FileAttributes.Directory) != 0)
            {
                ctx.Skipped.Add(new DiscoverySkipped("unexpected-subdirectory", e, "Directory named .msf is not a summary file."));
                ctx.Warnings.Add(new DiscoveryWarning("unexpected-subdirectory", e, null, null, null, null, "Directory named .msf skipped."));
                continue;
            }
            msfByBase[n[..^4]] = e; // a normal .msf file — eligible to pair
        }
        var maildirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pairedBases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string entry in entries)
        {
            string name = Path.GetFileName(entry);

            // .msf entries were fully classified by the pre-pass — skip every .msf-named entry here.
            if (name.EndsWith(".msf", StringComparison.OrdinalIgnoreCase) && !name.StartsWith(".", StringComparison.Ordinal))
                continue;

            FileAttributes attr;
            try { attr = File.GetAttributes(entry); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ctx.Skipped.Add(new DiscoverySkipped("unreadable", entry, ex.Message));
                ctx.Warnings.Add(new DiscoveryWarning("unreadable", entry, null, null, null, null,
                    $"Could not read entry: {ex.Message}"));
                continue;
            }

            // 1) Symlink / reparse-point FIRST — never followed, never classified further.
            if ((attr & FileAttributes.ReparsePoint) != 0)
            {
                ctx.Skipped.Add(new DiscoverySkipped("symlink-skipped", entry, "Symlink/reparse-point not followed."));
                ctx.Warnings.Add(new DiscoveryWarning("symlink-skipped", entry, null, null, null, null,
                    "Symlink/reparse-point skipped."));
                continue;
            }

            if ((attr & FileAttributes.Directory) != 0)
            {
                if (name.EndsWith(".sbd", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.SawSbd = true;
                    string rawSegment = name[..^4]; // strip ".sbd"
                    string segment = FolderNameValidator.Sanitize(rawSegment, "Folder");
                    var childPrefix = new List<string>(prefix) { segment };
                    if (!string.Equals(segment, rawSegment, StringComparison.Ordinal))
                        ctx.Warnings.Add(new DiscoveryWarning("invalid-folder-name", entry,
                            childPrefix, rawSegment, prefix.Count, null,
                            $"Folder name '{rawSegment}' is not a valid PST folder name; using '{segment}'."));
                    Walk(entry, childPrefix, ctx);
                }
                else if (Directory.Exists(Path.Combine(entry, "cur")) &&
                         (Directory.Exists(Path.Combine(entry, "tmp")) || Directory.Exists(Path.Combine(entry, "new"))))
                {
                    maildirs.Add(name);
                    string reason = $"Folder '{name}' looks like Maildir storage. Export this folder as mbox in Thunderbird and select the exported file.";
                    ctx.Skipped.Add(new DiscoverySkipped("maildir", entry, reason));
                    ctx.Warnings.Add(new DiscoveryWarning("maildir", entry, null, null, null, null, reason));
                }
                else
                {
                    ctx.Skipped.Add(new DiscoverySkipped("unexpected-subdirectory", entry, "Not a .sbd directory."));
                    ctx.Warnings.Add(new DiscoveryWarning("unexpected-subdirectory", entry, null, null, null, null,
                        "Unexpected non-.sbd subdirectory skipped."));
                }
                continue;
            }

            // File (non-.msf).
            string ext = Path.GetExtension(name);
            // A user folder can itself be called e.g. Backup.dat. Only probe a
            // metadata-like name when Thunderbird also supplied a matching index.
            bool metadata = MetadataExtensions.Contains(ext);
            if (name.StartsWith(".", StringComparison.Ordinal) || (metadata && !msfByBase.ContainsKey(name)))
            {
                ctx.MetadataCount++;
                continue;
            }

            long size;
            bool isMbox;
            try
            {
                size = new FileInfo(entry).Length;
                isMbox = SniffIsMbox(entry, size);
                if (metadata && (size == 0 || !isMbox))
                {
                    ctx.MetadataCount++;
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ctx.Skipped.Add(new DiscoverySkipped("unreadable", entry, ex.Message));
                ctx.Warnings.Add(new DiscoveryWarning("unreadable", entry, null, null, null, null,
                    $"Could not read file: {ex.Message}"));
                continue;
            }

            if (!isMbox)
            {
                ctx.Skipped.Add(new DiscoverySkipped("not-mbox", entry, "Not a recognized mbox file."));
                ctx.Warnings.Add(new DiscoveryWarning("not-mbox", entry, null, null, null, null,
                    $"File '{name}' is not a recognized mbox store. Check its format in Thunderbird."));
                continue;
            }

            string display = name.EndsWith(".mbox", StringComparison.OrdinalIgnoreCase) ? name[..^5] : name;
            string leaf = FolderNameValidator.Sanitize(display, "Folder");
            var targetPath = new List<string>(prefix) { leaf };
            if (!string.Equals(leaf, display, StringComparison.Ordinal))
                ctx.Warnings.Add(new DiscoveryWarning("invalid-folder-name", entry,
                    targetPath, display, prefix.Count, null,
                    $"Folder name '{display}' is not a valid PST folder name; using '{leaf}'."));

            // Pair this ACCEPTED mbox with its sibling <name>.msf, if present.
            string? msfPath = null;
            if (msfByBase.TryGetValue(name, out string? mp)) { msfPath = mp; pairedBases.Add(name); ctx.PairedMsf++; }
            else ctx.UnpairedMbox++;

            ctx.Sources.Add(new DiscoveredSource(entry, "mbox", targetPath, display, size, msfPath));
        }

        // Orphan .msf: a .msf whose base was not an accepted mbox in this directory.
        foreach (var kv in msfByBase)
        {
            if (pairedBases.Contains(kv.Key)) continue;
            ctx.OrphanMsf++;
            if (!maildirs.Contains(kv.Key))
                ctx.Warnings.Add(new DiscoveryWarning("orphan-msf", kv.Value, null, null, null, null,
                    $"Found the index '{Path.GetFileName(kv.Value)}' without a readable matching mbox. " +
                    "Check the folder's Local Directory in Thunderbird. An index alone contains no message bodies."));
            ctx.Skipped.Add(new DiscoverySkipped("orphan-msf", kv.Value, "No paired mbox for this .msf summary file."));
        }
    }

    private static bool SniffIsMbox(string path, long size)
    {
        if (size == 0) return true; // exactly 0 bytes = empty folder

        using FileStream fs = File.OpenRead(path);
        int cap = (int)Math.Min(MboxPostmark.SniffPrefixBytes, size);
        byte[] buffer = new byte[cap];
        int read = fs.ReadAtLeast(buffer, cap, throwOnEndOfStream: false);
        return MboxPostmark.FirstEnvelopeOffset(buffer.AsSpan(0, read)) >= 0;
    }

    private static void AddDuplicateWarnings(Ctx ctx)
    {
        var groups = ctx.Sources
            .GroupBy(s => string.Join('\0', s.TargetFolderPath), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1);

        foreach (var g in groups)
        {
            var first = g.First();
            ctx.Warnings.Add(new DiscoveryWarning(
                "duplicate-target-folder-path", first.Path, first.TargetFolderPath, null, null,
                g.Select(s => s.Path).ToList(),
                $"Multiple sources map to target folder {string.Join(" / ", first.TargetFolderPath)}."));
        }
    }

    private static void AddInvalidNameWarnings(Ctx ctx)
    {
        foreach (DiscoveredSource s in ctx.Sources)
            for (int i = 0; i < s.TargetFolderPath.Count; i++)
            {
                try { FolderNameValidator.Validate(s.TargetFolderPath[i]); }
                catch (ConfigValidationException ex)
                {
                    ctx.Warnings.Add(new DiscoveryWarning(
                        "invalid-folder-name", s.Path, s.TargetFolderPath, s.TargetFolderPath[i], i, null, ex.Message));
                }
            }
    }

    private static string ComputeLayout(Ctx ctx)
    {
        if (ctx.SawSbd) return "thunderbird";
        if (ctx.Sources.Count == 0) return "empty";
        bool allRootMbox = ctx.Sources.All(s =>
            s.TargetFolderPath.Count == 1 && s.Path.EndsWith(".mbox", StringComparison.OrdinalIgnoreCase));
        return allRootMbox ? "flat-mbox" : "mixed";
    }
}
