// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Parsing.Mbox;
using Mail2Pst.Core.Reverse;

namespace Mail2Pst.Core.Discovery;

/// <summary>
/// Reconstructs a nested mail-folder tree (Thunderbird <name> + sibling <name>.sbd/ layout, or a
/// flat directory of .mbox files) into a list of sources each carrying an explicit nested
/// TargetFolderPath. Parse-free: filesystem reads only (a small prefix per file for the content
/// sniff). Raw display names are preserved, but synthesized TargetFolderPath segments are sanitized
/// to valid PST folder names, with a warning emitted when a segment changes.
/// </summary>
public static partial class MailTreeDiscovery
{
    private static readonly HashSet<string> MetadataExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".msf", ".dat", ".sqlite", ".sqlite-wal", ".sqlite-shm" };
    // Thunderbird writes these beside the mail, and does not show them as folders either.
    private static readonly HashSet<string> OwnFiles = new(StringComparer.OrdinalIgnoreCase)
        { "filterlog.html", "junklog.html", "mailfilt.log", "filters.js", "feeds.rdf", "feeditems.rdf", "feeds.json", "feeditems.json",
          "rules.dat", "sort.dat", "hostinfo.dat", "panacea.dat", "training.dat", "traits.dat", "global-messages-db.sqlite",
          "parent.lock", "prefs.js", "Thumbs.db", "ehthumbs.db", "desktop.ini" };     // Windows writes these in any folder

    // A number is added while Thunderbird writes the file again, and stays when it was stopped.
    [GeneratedRegex(@"^(popstate|msgFilterRules|rulesbackup|virtualFolders)(-\d+)?\.dat$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OwnNumberedFile();

    private static bool IsOwnFile(string name) => OwnFiles.Contains(name) || OwnNumberedFile().IsMatch(name);

    internal const string PlaceFileUnreadable = "place-file-unreadable";

    private sealed class Ctx
    {
        public readonly List<DiscoveredSource> Sources = new();
        public readonly List<DiscoveryWarning> Warnings = new();
        public readonly List<DiscoverySkipped> Skipped = new();
        public bool SawSbd;
        public int MetadataCount;
        public int PairedMsf, UnpairedMbox, OrphanMsf;
        public string Root = "";
        public IReadOnlyDictionary<string, FolderNameEntry>? Names;
        public bool IsAccount;
        /// <summary>Any folder of the user, which the settings name. It can have documents beside the mail.</summary>
        public bool IsPlace;
        /// <summary>Files there that are neither mail nor in the list of Thunderbird, and those that nobody could open. Their names are private.</summary>
        public int LeftOut, Locked;
        /// <summary>Folders of other accounts, which are read on their own.</summary>
        public IReadOnlySet<string> Others = new HashSet<string>();
        /// <summary>The links that are followed at this moment, because one can lead to a folder above it.</summary>
        public readonly HashSet<string> Open = new(StringComparer.OrdinalIgnoreCase);
    }

    public static DiscoveryResult Discover(string rootDir, IReadOnlyList<string>? pathPrefix = null, bool isAccount = false, bool isPlace = false, IReadOnlySet<string>? others = null)
    {
        var ctx = new Ctx { Root = rootDir, Names = FolderNameTable.Read(Path.Combine(rootDir, FolderNameTable.FileName)), IsAccount = isAccount, IsPlace = isPlace };
        if (others is not null) ctx.Others = others;

        // Root enumeration failure propagates (caller treats as fatal). Sub-directory failures
        // are caught inside Walk and recorded.
        string[] rootEntries = Directory.GetFileSystemEntries(rootDir);
        // Someone can choose one folder of mail in place of the folder that holds all of them.
        string own = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDir));
        if (!isAccount && Parsing.MaildirStore.Is(own) && Path.GetDirectoryName(own) is { } above)
        {
            // Its index and the folders in it lie beside it.
            ProcessEntries(above, [own, .. new[] { own + ".msf", own + ".sbd" }.Where(Path.Exists)], pathPrefix ?? Array.Empty<string>(), ctx);
        }
        else ProcessEntries(rootDir, rootEntries, pathPrefix ?? Array.Empty<string>(), ctx);
        RestorePlaces(ctx);

        if (ctx.Locked > 0)
            ctx.Warnings.Add(new(PlaceFileUnreadable, rootDir, null, null, null, null, "A file beside the mail of this account could not be opened, so nobody can tell whether it is mail. Close the program that uses it and scan again."));
        // Among the documents of the user, other files are no news.
        if (ctx.LeftOut > 0 && ctx.IsAccount)
            ctx.Warnings.Add(new("place-files-left-out", rootDir, null, null, null, null, "Beside the mail of this account are other files. They do not look like mail of Thunderbird, so they were left out."));

        if (ctx.MetadataCount > 0)
            ctx.Skipped.Add(new DiscoverySkipped("metadata-files-skipped", rootDir,
                $"Skipped {ctx.MetadataCount} Thunderbird metadata/index files."));

        AddDuplicateWarnings(ctx);
        AddInvalidNameWarnings(ctx);

        string layout = ComputeLayout(ctx);
        return new DiscoveryResult(rootDir, layout, ctx.Sources, ctx.Warnings, ctx.Skipped,
            new DiscoveryPairingSummary(ctx.PairedMsf, ctx.UnpairedMbox, ctx.OrphanMsf));
    }

    // An export of ours puts a folder that lies too deep beside the one it was in, and mail outside all folders in one.
    // They go back when they are still the ones that we wrote. What the user moved has another file, and stays.
    private static void RestorePlaces(Ctx ctx)
    {
        if (ctx.Names is null || !ctx.Names.Values.Any(e => e.Parent is not null || e.IsTop)) return;
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < ctx.Sources.Count; i++) index.TryAdd(Path.GetRelativePath(ctx.Root, ctx.Sources[i].Path).Replace(Path.DirectorySeparatorChar, '/'), i);
        var open = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in index.Keys) Place(file);

        IReadOnlyList<string> Place(string file)
        {
            DiscoveredSource source = ctx.Sources[index[file]];
            if (ctx.Names.GetValueOrDefault(file) is not { } known || known.Parent is null && !known.IsTop || !open.Add(file)) return source.TargetFolderPath;
            string leaf = source.TargetFolderPath[^1];
            bool named = FolderSegment.Name(leaf) == known.Name;
            if (known.IsTop ? named && Same() : index.ContainsKey(known.Parent!) && (named || Same()))
                ctx.Sources[index[file]] = source = source with { TargetFolderPath = known.IsTop ? [.. source.TargetFolderPath.SkipLast(1), FolderSegment.InFolderAbove(leaf)] : [.. Place(known.Parent!), leaf] };
            return source.TargetFolderPath;

            bool Same()
            {
                try { return known.FirstMail is { } mail && FolderNameTable.FirstMailOf(source.Path) == mail; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
            }
        }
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
            ctx.Sources.Add(new DiscoveredSource(dir, FolderWithoutMail.Unreadable, prefix, prefix.Count > 0 ? FolderSegment.Name(prefix[^1]) : Path.GetFileName(dir), 0, null) { State = FolderState.Unreadable });
            return;
        }
        ProcessEntries(dir, entries, prefix, ctx);
    }

    private static void ProcessEntries(string dir, string[] entries, IReadOnlyList<string> prefix, Ctx ctx)
    {
        Array.Sort(entries, (a, b) => string.Compare(a, b, StringComparison.OrdinalIgnoreCase));

        // Pre-pass: classify this directory's .msf entries. ONLY a normal, readable, non-reparse,
        // non-directory .msf FILE is eligible to pair (so the conversion never gets a dangerous/invalid MsfPath). A
        // .msf that is a symlink/directory/unreadable is fully handled here — and the main loop below skips
        // ALL .msf-named entries — so each is processed exactly once.
        var msfByBase = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // base -> full .msf path
        var mailNamedMsf = new HashSet<string>(StringComparer.OrdinalIgnoreCase);     // folders of the user with such a name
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
            if (Links.Is(e, a))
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
            if (IsMailNamedLikeAnIndex(e)) { mailNamedMsf.Add(n); continue; }
            msfByBase[n[..^4]] = e; // a normal .msf file — eligible to pair
        }
        var segments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);     // by file name
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = entries.Select(e => Path.GetFileName(e)).Select(n => n.EndsWith(".sbd", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // The folder of a file "x" and the folders in "x.sbd" have one name.
        string SegmentOf(string file, string fallback)
        {
            if (segments.TryGetValue(file, out string? known)) return known;
            string? real = RealName(dir, file, msfByBase.GetValueOrDefault(file), prefix, ctx);
            string name = real ?? fallback;
            string segment = Writing.OriginalFolderNames.Shown(name);
            if (segment != name)
                ctx.Warnings.Add(new DiscoveryWarning("invalid-folder-name", Path.Combine(dir, file), [.. prefix, segment], name, prefix.Count, null,
                    "A folder name has characters that a PST folder cannot have. Outlook shows it without them. The exact name is kept in the PST, unless folders are put together or the index of the folder is missing."));
            // Only an index can give two folders one name. It must not matter which file comes first, so a name from an
            // index also gets a number when another file has it as its own. Two files that differ in capitals or in
            // ".mbox" are left as they were.
            bool indexed = real is not null && segment != fallback;
            bool another = indexed && files.Any(f => !f.Equals(file, StringComparison.OrdinalIgnoreCase) &&
                (f.Equals(segment, StringComparison.OrdinalIgnoreCase) || f.Equals(segment + ".mbox", StringComparison.OrdinalIgnoreCase) || f.Equals(segment + ".mbx", StringComparison.OrdinalIgnoreCase)));
            if (!used.Add(segment) && indexed || another)
                for (int n = 2; ; n++)
                    if (used.Add(FolderSegment.Numbered(segment, n))) { segment = FolderSegment.Numbered(segment, n); break; }
            return segments[file] = segment;
        }
        var pairedBases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = entries.Select(e => Path.GetFileName(e)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var withoutMail = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string item in entries)
        {
            string entry = item, name = Path.GetFileName(entry);
            string? link = null;

            // .msf entries were fully classified by the pre-pass — skip every .msf-named entry here.
            if (name.EndsWith(".msf", StringComparison.OrdinalIgnoreCase) && !name.StartsWith(".", StringComparison.Ordinal) && !mailNamedMsf.Contains(name))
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

            // Beside mail, a document of the user is nobody's business. Only its own index or mail in it makes it a folder.
            bool document = ctx.IsPlace && !msfByBase.ContainsKey(name) && FileType().IsMatch(Path.GetExtension(name)) && Path.GetExtension(name).ToLowerInvariant() is not (".sbd" or ".mbox" or ".mbx");

            // 1) A link FIRST. Thunderbird follows it, and so do we, unless it leads nowhere or to a folder that it is in.
            if (Links.Is(entry, attr) && !Follow(ref entry, attr, out link))
            {
                if (document) continue;
                // Windows keeps hidden links such as "My Music" in the documents, and they can lead nowhere.
                if (ctx.IsPlace && !msfByBase.ContainsKey(name) && attr.HasFlag(FileAttributes.Hidden | FileAttributes.System)) continue;
                // Thunderbird shows a folder here.
                if (!name.StartsWith(".", StringComparison.Ordinal) && !IsOwnFile(name) && !MetadataExtensions.Contains(Path.GetExtension(name))
                    && (ctx.IsAccount || msfByBase.ContainsKey(name) || name.EndsWith(".sbd", StringComparison.OrdinalIgnoreCase)))
                {
                    AddWithoutMail(entry, name.EndsWith(".sbd", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name, FolderWithoutMail.Link, FolderState.Moved, null);
                    ctx.Sources[^1] = ctx.Sources[^1] with { Place = link };
                }
                ctx.Skipped.Add(new DiscoverySkipped("symlink-skipped", entry, "Symlink/reparse-point not followed."));
                ctx.Warnings.Add(new DiscoveryWarning("symlink-skipped", entry, null, null, null, null,
                    "Symlink/reparse-point skipped."));
                continue;
            }

            if ((attr & FileAttributes.Directory) != 0)
            {
                if (ctx.Others.Contains(entry) || link is not null && ctx.Others.Contains(link)) { if (link is not null) ctx.Open.Remove(link); continue; }
                if (name.EndsWith(".sbd", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.SawSbd = true;
                    Walk(entry, [.. prefix, SegmentOf(name[..^4], Display(name[..^4]))], ctx);
                    if (link is not null) ctx.Open.Remove(link);
                }
                else if (Parsing.MaildirStore.Is(entry))
                {
                    // Any folder of the user can have one called "cur" in it.
                    if (ctx.IsPlace && !msfByBase.ContainsKey(name) && !Parsing.MaildirStore.IsCertain(entry)) ctx.LeftOut++;
                    else AddMaildir(entry, name);
                }
                // Thunderbird makes an empty one for a saved search, and ".mozmsgs" with copies for the search of Windows.
                else if (!IsEmptyDirectory(entry) && !name.EndsWith(".mozmsgs", StringComparison.OrdinalIgnoreCase))
                {
                    ctx.Skipped.Add(new DiscoverySkipped("unexpected-subdirectory", entry, "Not a .sbd directory."));
                    ctx.Warnings.Add(new DiscoveryWarning("unexpected-subdirectory", entry, null, null, null, null,
                        "Unexpected non-.sbd subdirectory skipped."));
                }
                continue;
            }

            // File (non-.msf).
            string ext = Path.GetExtension(name);
            // A user folder can itself be called e.g. Backup.dat. Only mail in it tells.
            bool metadata = (MetadataExtensions.Contains(ext) || IsOwnFile(name)) && !mailNamedMsf.Contains(name);
            if (name.StartsWith(".", StringComparison.Ordinal))
            {
                ctx.MetadataCount++;
                continue;
            }

            long size;
            bool isMbox;
            try
            {
                size = new FileInfo(entry).Length;
                // Any document can quote a mail. Behind other text it counts only where the file must be a folder.
                bool folder = msfByBase.ContainsKey(name) || ext.Equals(".mbox", StringComparison.OrdinalIgnoreCase) || ext.Equals(".mbx", StringComparison.OrdinalIgnoreCase)
                    || (ctx.IsAccount || msfByBase.Count > 0) && (metadata || !FileType().IsMatch(ext));
                bool own = IsOfThunderbird(entry, name);
                isMbox = SniffIsMbox(entry, size, folder && !own);
                if (ctx.IsPlace && !metadata && !msfByBase.ContainsKey(name))
                {
                    // Nothing in an empty file tells whose it is. Only a name of Thunderbird or folders in it do.
                    if (size == 0 && !document && ctx.IsAccount && !MboxFolderNameSanitizer.IsStandard(name) && !names.Contains(name + ".sbd")) { ctx.LeftOut++; continue; }
                    if (size == 0 ? document || !ctx.IsAccount : document && !isMbox) continue;
                }
                // Thunderbird shows any other file with such an ending as a folder, so it is named when it cannot be read.
                if (metadata && (size == 0 || !isMbox && own))
                {
                    ctx.MetadataCount++;
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (ctx.IsPlace && !msfByBase.ContainsKey(name))
                {
                    // A folder of the user can be called "Receipts.pdf", so the ending proves nothing. Only Office makes files like "~$Letter.docx".
                    if (!IsOwnFile(name) && !name.StartsWith("~$", StringComparison.Ordinal)) ctx.Locked++;
                    continue;
                }
                ctx.Skipped.Add(new DiscoverySkipped("unreadable", entry, ex.Message));
                ctx.Warnings.Add(new DiscoveryWarning("unreadable", entry, null, null, null, null,
                    $"Could not read file: {ex.Message}"));
                if (!metadata) AddWithoutMail(entry, name, FolderWithoutMail.Unreadable, FolderState.Unreadable, null);
                continue;
            }

            if (!isMbox && ctx.IsPlace && !msfByBase.ContainsKey(name))
            {
                ctx.LeftOut++;
                continue;
            }
            if (!isMbox && !names.Contains(name + ".sbd") && ForeignFile.IsCertain(entry, size, msfByBase.GetValueOrDefault(name)))
            {
                pairedBases.Add(name);
                ctx.Warnings.Add(new DiscoveryWarning(ForeignFile.Code, entry, null, null, null, null, "A file beside the mail is no mail file, so it was left out."));
                continue;
            }
            if (!isMbox)
            {
                ctx.Skipped.Add(new DiscoverySkipped("not-mbox", entry, "Not a recognized mbox file."));
                ctx.Warnings.Add(new DiscoveryWarning("not-mbox", entry, null, null, null, null,
                    $"File '{name}' is not a recognized mbox store. Check its format in Thunderbird."));
                // Thunderbird shows every file of an account as a folder. Elsewhere it can be any document, unless it has an index.
                if (ctx.IsAccount || msfByBase.ContainsKey(name)) AddWithoutMail(entry, name, FolderWithoutMail.NotMbox, FolderState.Unsupported, null);
                continue;
            }

            string leaf = SegmentOf(name, Display(name));
            var targetPath = new List<string>(prefix) { leaf };

            // Pair this ACCEPTED mbox with its sibling <name>.msf, if present.
            string? msfPath = null;
            if (msfByBase.TryGetValue(name, out string? mp)) { msfPath = mp; pairedBases.Add(name); ctx.PairedMsf++; }
            else ctx.UnpairedMbox++;

            // Only a file without mail needs its index here. Reading it takes time in a large folder.
            Msf.MsfFolderSummary? index = size > 0 || msfPath is null ? null : Msf.MsfFolderSummary.Read(msfPath);
            // Older versions make an empty file for a saved search, and so does our export.
            if (index is { IsSearch: true })
            {
                if (!IsUnifiedView(dir)) AddWithoutMail(msfPath!, name, FolderWithoutMail.Search, FolderState.Unsupported, null);
                continue;
            }
            bool neverOpened = index is { NeverOpened: true };
            int? listed = size == 0 && msfPath is null ? 0 : neverOpened ? null : index?.Mails;
            ctx.Sources.Add(new DiscoveredSource(entry, "mbox", targetPath, FolderSegment.Name(leaf), size, msfPath)
            {
                State = size > 0 ? FolderState.Ok : neverOpened ? FolderState.NotOpened : listed > 0 ? FolderState.IndexOnly : FolderState.Empty,
                ListedMessages = listed,
            });
        }

        // Orphan .msf: a .msf whose base was not an accepted mbox in this directory.
        foreach (var kv in msfByBase)
        {
            if (pairedBases.Contains(kv.Key)) continue;
            ctx.OrphanMsf++;
            if (!withoutMail.Contains(kv.Key))
            {
                Msf.MsfFolderSummary? index = Msf.MsfFolderSummary.Read(kv.Value);
                if (index is { IsSearch: true })
                {
                    // Thunderbird makes the searches of its unified view itself.
                    if (!IsUnifiedView(dir))
                        AddWithoutMail(kv.Value, kv.Key, FolderWithoutMail.Search, FolderState.Unsupported, null);
                    continue;
                }
                // Thunderbird makes the file of a server folder with its first mail. A local folder has one, but without mail it is no loss.
                bool neverOpened = index is { NeverOpened: true }, empty = !neverOpened && (index is { Mails: 0, OnServer: true } || index is { SaysEmpty: true });
                AddWithoutMail(kv.Value, kv.Key, FolderWithoutMail.Index,
                    neverOpened ? FolderState.NotOpened : empty ? FolderState.Empty : FolderState.IndexOnly, neverOpened ? null : index?.Mails);
                if (!neverOpened && !empty) ctx.Warnings.Add(new DiscoveryWarning("orphan-msf", kv.Value, null, null, null, null,
                    $"Found the index '{Path.GetFileName(kv.Value)}' without a readable matching mbox. " +
                    "Check the folder's Local Directory in Thunderbird. An index alone contains no message bodies."));
            }
            ctx.Skipped.Add(new DiscoverySkipped("orphan-msf", kv.Value, "No paired mbox for this .msf summary file."));
        }

        // Thunderbird shows the full name of a file. Exported files often end in ".mbox", which is no part of the name,
        // unless the folder without it is there as well.
        string Display(string name) => name.EndsWith(".mbox", StringComparison.OrdinalIgnoreCase) && name.Length > 5 && !names.Contains(name[..^5]) && !names.Contains(name[..^5] + ".msf")
            ? name[..^5] : name;

        bool Follow(ref string entry, FileAttributes attr, out string? target)
        {
            target = Links.Target(entry);
            if (target is null) return false;
            bool isFile = (attr & FileAttributes.Directory) == 0;
            // The size of a link to a file is 0, so the file itself is the source.
            if (isFile) { if (!File.Exists(target)) return false; entry = target; return true; }
            if (!Directory.Exists(target) || (entry + Path.DirectorySeparatorChar).StartsWith(target + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
            return !entry.EndsWith(".sbd", StringComparison.OrdinalIgnoreCase) || ctx.Open.Add(target);
        }

        void AddMaildir(string folder, string name)
        {
            int count, notRead;
            long size;
            try { (count, size, notRead) = (Parsing.MaildirStore.Files(folder).Count, Parsing.MaildirStore.Size(folder), Parsing.MaildirStore.NotRead(folder)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ctx.Skipped.Add(new DiscoverySkipped("unreadable", folder, ex.Message));
                ctx.Warnings.Add(new DiscoveryWarning("unreadable", folder, null, null, null, null, $"Could not read directory: {ex.Message}"));
                AddWithoutMail(folder, name, FolderWithoutMail.Unreadable, FolderState.Unreadable, null);
                return;
            }
            string leaf = SegmentOf(name, Display(name));
            string? index = msfByBase.GetValueOrDefault(name);
            if (index is not null) { pairedBases.Add(name); ctx.PairedMsf++; } else ctx.UnpairedMbox++;
            Msf.MsfFolderSummary? summary = count > 0 || index is null ? null : Msf.MsfFolderSummary.Read(index);
            bool neverOpened = summary is { NeverOpened: true };
            ctx.Sources.Add(new DiscoveredSource(folder, Parsing.MaildirStore.Type, [.. prefix, leaf], FolderSegment.Name(leaf), size, index)
            {
                State = count > 0 ? FolderState.Ok : neverOpened ? FolderState.NotOpened : summary is { Mails: > 0 } ? FolderState.IndexOnly : notRead > 0 ? FolderState.NotRead : FolderState.Empty,
                ListedMessages = count > 0 || neverOpened ? null : summary?.Mails ?? 0,
            });
        }

        void AddWithoutMail(string path, string file, string type, FolderState state, int? listed)
        {
            string leaf = SegmentOf(file, Display(file));
            withoutMail.Add(file);
            ctx.Sources.Add(new DiscoveredSource(path, type, [.. prefix, leaf], FolderSegment.Name(leaf), 0, null) { State = state, ListedMessages = listed });
        }
    }

    // Such as ".eml" and ".pdf", but not the end of "Mails.2019" or "J. Smith".
    [GeneratedRegex(@"^\.(?=\d*[A-Za-z])[A-Za-z0-9]{1,5}$", RegexOptions.CultureInvariant)]
    private static partial Regex FileType();

    private static bool IsMailNamedLikeAnIndex(string path)
    {
        // An empty file is a folder when it has an index of its own.
        try { return new FileInfo(path) is var file && (file.Length > 0 ? SniffIsMbox(path, file.Length, false) : File.Exists(path + ".msf")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool IsUnifiedView(string dir) => dir.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains("smart mailboxes", StringComparer.OrdinalIgnoreCase);

    private static bool IsEmptyDirectory(string folder)
    {
        try { return !Directory.EnumerateFileSystemEntries(folder).Any(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The name of a folder whose file has another one, or null.</summary>
    private static string? RealName(string dir, string file, string? msfPath, IReadOnlyList<string> prefix, Ctx ctx)
    {
        // The index of these can hold their name in the language of the user, but other parts know them by this one.
        if (MboxFolderNameSanitizer.IsStandard(file)) return null;
        bool readable = false;
        string? name = msfPath is null ? null : Msf.MsfFolderName.Read(msfPath, file, out readable);
        string path = Path.Combine(dir, file);
        FolderNameEntry? known = ctx.Names?.GetValueOrDefault(Path.GetRelativePath(ctx.Root, path).Replace(Path.DirectorySeparatorChar, '/'));
        if (known is { } listed && listed.Name == file && (listed.IsTop || listed.Parent is not null) && !file.EndsWith(".mbox", StringComparison.OrdinalIgnoreCase)) known = null;      // only for its place
        // Thunderbird makes a lost index again with the name of the file, or with none.
        if (name is not null && (known is null || name == known.Name || !name.Equals(file, StringComparison.OrdinalIgnoreCase))) return name;
        if (known is null && !Msf.MsfFolderName.MayBeHashed(file)) return null;
        string? first = null;
        try { first = FolderNameTable.FirstMailOf(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        bool same = known?.FirstMail is { } mail && mail == first;
        if (name is not null && !same) return name;        // another folder, with a name of its own
        bool proven = same && name is null;
        ctx.Warnings.Add(proven
            ? new("folder-name-recovered", path, [.. prefix, known!.Name], null, null, null, "The index of a folder is missing or has no name. The name was taken from the table that the export made.")
            : known is null && !Msf.MsfFolderName.IsLikelyHashed(file)
                ? new("folder-name-may-differ", path, [.. prefix, file], file, prefix.Count, null, "Thunderbird may show another name for this folder, but its index is missing or has no name.")
                : new("folder-name-unverified", path, [.. prefix, file], file, prefix.Count, null, "The index of a folder is missing or has no name of its own, so the real name is not known. The name of the file is used."));
        return proven ? known!.Name : null;
    }

    /// <summary>A file of Thunderbird by its exact name or its first bytes. A database can have mail inside.</summary>
    private static bool IsOfThunderbird(string path, string name)
    {
        if (IsOwnFile(name)) return true;
        if (name.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) || name.EndsWith("-shm", StringComparison.OrdinalIgnoreCase)) return File.Exists(path[..^4]);      // of the database beside it
        using FileStream file = OpenShared(path);
        Span<byte> first = stackalloc byte[16];
        first = first[..file.ReadAtLeast(first, first.Length, throwOnEndOfStream: false)];
        return first.StartsWith("SQLite format 3"u8) || first.StartsWith("// <!-- <mdb:mor"u8);
    }

    // Word and others let everybody read a file that they have open.
    private static FileStream OpenShared(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <param name="search">A mailbox with a damaged start counts too.</param>
    private static bool SniffIsMbox(string path, long size, bool search)
    {
        if (size == 0) return true; // exactly 0 bytes = empty folder

        using FileStream fs = OpenShared(path);
        MboxShape shape = MboxShape.Read(fs, search);   // the same rule that finds the mail during conversion
        return shape.Start >= 0 || shape.StartIsDamaged;
    }

    /// <summary>An unreadable directory with the folders inside a folder. It has the name of that folder, and is no second one.</summary>
    internal static bool IsDirectoryOfChildren(DiscoveredSource source) => source.Type is FolderWithoutMail.Unreadable or FolderWithoutMail.Link && source.Path.EndsWith(".sbd", StringComparison.OrdinalIgnoreCase);

    private static void AddDuplicateWarnings(Ctx ctx)
    {
        var groups = ctx.Sources.Where(s => !IsDirectoryOfChildren(s))
            .GroupBy(s => string.Join('\0', s.TargetFolderPath), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1);

        foreach (var g in groups)
        {
            var first = g.First();
            ctx.Warnings.Add(new DiscoveryWarning(
                "duplicate-target-folder-path", first.Path, first.TargetFolderPath, null, null,
                g.Select(s => s.Path).ToList(),
                "Several folders have the same name and place."));
        }
    }

    private static void AddInvalidNameWarnings(Ctx ctx)
    {
        foreach (DiscoveredSource s in ctx.Sources)
            for (int i = 0; i < s.TargetFolderPath.Count; i++)
            {
                try { FolderNameValidator.ValidateSegment(s.TargetFolderPath[i]); }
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
        var mail = ctx.Sources.Where(s => !FolderWithoutMail.Is(s.Type)).ToList();
        if (mail.Count == 0) return "empty";
        bool allRootMbox = mail.All(s =>
            s.TargetFolderPath.Count == 1 && s.Path.EndsWith(".mbox", StringComparison.OrdinalIgnoreCase));
        return allRootMbox ? "flat-mbox" : "mixed";
    }
}
