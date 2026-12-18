// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Contacts;
using Mail2Pst.Core.Msf;

namespace Mail2Pst.Core.Discovery;

/// <summary>
/// Profile-aware orchestrator over <see cref="MailTreeDiscovery"/>. Auto-classifies the input
/// (Thunderbird store-root / profile / single account tree), walks each account directory with the
/// account name as the top folder segment, and merges the results with a cross-account duplicate pass.
/// Parse-free; pairs mbox with sibling .msf via path existence only (no .msf parsing).
/// </summary>
public static class MailProfileDiscovery
{
    private static readonly string[] StoreNames = { "Mail", "ImapMail" };

    public static DiscoveryResult Discover(string path)
    {
        string ownName = new DirectoryInfo(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).Name;

        // 1) Store-root: the input directory itself is named Mail/ImapMail.
        if (StoreNames.Contains(ownName, StringComparer.OrdinalIgnoreCase))
        {
            string? storeRootPrefs = Directory.GetParent(path)?.FullName;
            return DiscoverStores(path, new[] { path }, "thunderbird-store-root", storeRootPrefs);
        }

        // 2) Profile: contains Mail and/or ImapMail child directories.
        var stores = StoreNames
            .Select(s => Path.Combine(path, s))
            .Where(Directory.Exists)
            .ToList();
        if (stores.Count > 0)
            return DiscoverStores(path, stores, "thunderbird-profile", path);

        // Preserve standalone exports even if they sit next to a copied prefs.js.
        var tree = MailTreeDiscovery.Discover(path);
        if (File.Exists(Path.Combine(path, "prefs.js")) &&
            PrefsAccountReader.Read(Path.Combine(path, "prefs.js")).Any(IsCustomMailLocation))
            return tree with { Warnings = tree.Warnings.Append(CustomLocationWarning(path)).ToList() };
        return tree;
    }

    // Treat paths from prefs.js as hints only. Never follow them outside the selected tree.
    private static bool IsCustomMailLocation(KeyValuePair<string, PrefsAccount> pref)
    {
        string[] parts = pref.Key.Split('/');
        return pref.Value.IsMailStore &&
            (parts.Length != 2 || parts[0] is not ("mail" or "imapmail") || parts[1] is "" or "." or "..");
    }

    private static DiscoveryWarning CustomLocationWarning(string root) =>
        new DiscoveryWarning("custom-mail-location", root, null, null, null, null,
            "Thunderbird lists a custom mail location outside the usual Mail and ImapMail folders. " +
            "Check the account's Local Directory in Thunderbird and use Select folder tree to scan that location separately.");

    private static DiscoveryResult DiscoverStores(string root, IReadOnlyList<string> stores, string layout, string? prefsRoot)
    {
        // Track each source's ORIGIN (the account directory it came from) so the cross-account dedupe
        // can require >1 distinct origin — two same-named account dirs collide on path AND first segment,
        // so a first-segment check would miss them.
        var indexed = new List<(DiscoveredSource Source, string OriginKey)>();
        var warnings = new List<DiscoveryWarning>();
        var skipped = new List<DiscoverySkipped>();
        int paired = 0, unpaired = 0, orphan = 0;

        foreach (string store in stores)
        {
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(store); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                skipped.Add(new DiscoverySkipped("unreadable", store, ex.Message));
                warnings.Add(new DiscoveryWarning("unreadable", store, null, null, null, null,
                    $"Could not read store: {ex.Message}"));
                continue;
            }

            foreach (string entry in entries.OrderBy(e => e, StringComparer.OrdinalIgnoreCase))
            {
                FileAttributes attr;
                try { attr = File.GetAttributes(entry); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    skipped.Add(new DiscoverySkipped("unreadable", entry, ex.Message)); continue;
                }

                // Never follow symlinks/reparse points (mirrors MailTreeDiscovery's policy).
                if ((attr & FileAttributes.ReparsePoint) != 0)
                {
                    skipped.Add(new DiscoverySkipped("symlink-skipped", entry, "Symlink/reparse-point not followed."));
                    warnings.Add(new DiscoveryWarning("symlink-skipped", entry, null, null, null, null,
                        "Symlink/reparse-point skipped."));
                    continue;
                }

                if ((attr & FileAttributes.Directory) == 0)
                {
                    // Loose file directly under Mail/ or ImapMail/ — accounts are directories only.
                    skipped.Add(new DiscoverySkipped("unexpected-file-in-store-root", entry, "Not an account directory."));
                    warnings.Add(new DiscoveryWarning("unexpected-file-in-store-root", entry, null, null, null, null,
                        "Unexpected file directly under a mail store; skipped."));
                    continue;
                }

                string account = Path.GetFileName(entry);
                DiscoveryResult acct;
                try { acct = MailTreeDiscovery.Discover(entry, new[] { account }); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    skipped.Add(new DiscoverySkipped("unreadable", entry, ex.Message));
                    warnings.Add(new DiscoveryWarning("unreadable", entry, null, null, null, null,
                        $"Could not read account: {ex.Message}"));
                    continue;
                }

                foreach (DiscoveredSource s in acct.Sources)
                    indexed.Add((s with { AccountId = entry }, entry)); // OriginKey = account dir path
                warnings.AddRange(acct.Warnings);
                skipped.AddRange(acct.Skipped);
                paired += acct.Pairing.PairedMsfCount;
                unpaired += acct.Pairing.UnpairedMboxCount;
                orphan += acct.Pairing.OrphanMsfCount;
            }
        }

        AddCrossAccountDuplicateWarnings(indexed, warnings);

        var sources = indexed.Select(x => x.Source).ToList();

        var prefs = string.IsNullOrEmpty(prefsRoot)
            ? new Dictionary<string, PrefsAccount>()
            : PrefsAccountReader.Read(Path.Combine(prefsRoot, "prefs.js"));

        if (layout == "thunderbird-profile" && prefs.Any(IsCustomMailLocation))
            warnings.Add(CustomLocationWarning(root));

        var accounts = indexed
            .Select(x => x.OriginKey)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(dir =>
            {
                string seg = Path.GetFileName(dir);
                string? store = Path.GetFileName(Path.GetDirectoryName(dir));
                string key = ((store ?? "") + "/" + seg).ToLowerInvariant();
                PrefsAccount? pa = prefs.TryGetValue(key, out var v) ? v : null;
                AddressResolution fallback = IsLocalFolders(store, seg)
                    ? AddressResolution.LocalFolders
                    : AddressResolution.NotFound;
                return new Account(dir, seg, dir, store, pa?.Email, pa?.Host, pa?.Resolution ?? fallback);
            })
            .ToList();

        var cardDavByFile = string.IsNullOrEmpty(prefsRoot)
            ? new Dictionary<string, string>()
            : (IReadOnlyDictionary<string, string>)AddressBookRegistryReader
                .ReadFilenameToCardDavUrl(Path.Combine(prefsRoot, "prefs.js"));
        var addressBooks = DiscoverAddressBooks(prefsRoot ?? root, accounts, cardDavByFile, out var abWarnings);
        warnings.AddRange(abWarnings);

        var calendarResult = DiscoverCalendars(prefsRoot ?? root, accounts);
        warnings.AddRange(calendarResult.Warnings);

        return new DiscoveryResult(root, layout, sources, warnings, skipped,
            new DiscoveryPairingSummary(paired, unpaired, orphan))
        {
            Accounts = accounts,
            AddressBooks = addressBooks,
            Calendars = calendarResult.Calendars,
        };
    }

    /// <summary>
    /// Discovers calendars for a Thunderbird profile directory.  Joins the prefs.js registry
    /// (a hint for name/type/visibility) with actual per-cal_id row counts read from
    /// <c>calendar-data/local.sqlite</c> and <c>calendar-data/cache.sqlite</c>.  Unregistered
    /// cal_ids that have rows get a synthesized display name and a warning.  Skips
    /// <c>deleted.sqlite</c>.
    /// </summary>
    public static CalendarDiscoveryResult DiscoverCalendars(string profileDir,
        IReadOnlyList<Account>? accounts = null)
    {
        accounts ??= Array.Empty<Account>();
        var result = new CalendarDiscoveryResult();

        // Registry: cal_id -> entry (name, type, visibility). Missing file -> empty.
        string prefsPath = Path.Combine(profileDir, "prefs.js");
        var registry = CalendarRegistryReader.Read(prefsPath)
            .ToDictionary(e => e.CalId, StringComparer.Ordinal);

        // Read each store that exists; skip deleted.sqlite.
        string calDataDir = Path.Combine(profileDir, "calendar-data");
        string localPath  = Path.Combine(calDataDir, "local.sqlite");
        string cachePath  = Path.Combine(calDataDir, "cache.sqlite");

        var localData = new Dictionary<string, RawCalendarRead>(StringComparer.Ordinal);
        var cacheData = new Dictionary<string, RawCalendarRead>(StringComparer.Ordinal);

        var reader = new SqliteCalendarReader();

        if (File.Exists(localPath))
        {
            CalendarReadResult localResult = reader.Read(localPath);
            foreach (string w in localResult.Warnings)
                result.Warnings.Add(new DiscoveryWarning("calendar-reader-warning", localPath, null, null, null, null, w));
            foreach (RawCalendarRead cal in localResult.Calendars)
                localData[cal.CalId] = cal;
        }

        if (File.Exists(cachePath))
        {
            CalendarReadResult cacheResult = reader.Read(cachePath);
            foreach (string w in cacheResult.Warnings)
                result.Warnings.Add(new DiscoveryWarning("calendar-reader-warning", cachePath, null, null, null, null, w));
            foreach (RawCalendarRead cal in cacheResult.Calendars)
                cacheData[cal.CalId] = cal;
        }

        // Union all cal_ids that actually have rows.
        var allCalIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in localData.Keys) allCalIds.Add(id);
        foreach (string id in cacheData.Keys) allCalIds.Add(id);

        foreach (string calId in allCalIds)
        {
            bool inLocal = localData.ContainsKey(calId);
            bool inCache = cacheData.ContainsKey(calId);

            // Both-stores rule: pick the store the registry expects; warn that the other is ignored.
            string chosenKind;
            string chosenPath;
            RawCalendarRead chosenRead;

            if (inLocal && inCache)
            {
                // type=="storage" -> local; anything else (caldav, ics, …) -> cache.
                bool preferLocal = !registry.TryGetValue(calId, out CalendarRegistryEntry? reg)
                    || string.Equals(reg.CalendarType, "storage", StringComparison.OrdinalIgnoreCase);
                if (preferLocal)
                {
                    chosenKind = "local"; chosenPath = localPath; chosenRead = localData[calId];
                    result.Warnings.Add(new DiscoveryWarning("calendar-both-stores-ignored", cachePath,
                        null, null, null, null,
                        $"Calendar {calId} found in both local and cache stores; cache store ignored."));
                }
                else
                {
                    chosenKind = "cache"; chosenPath = cachePath; chosenRead = cacheData[calId];
                    result.Warnings.Add(new DiscoveryWarning("calendar-both-stores-ignored", localPath,
                        null, null, null, null,
                        $"Calendar {calId} found in both local and cache stores; local store ignored."));
                }
            }
            else if (inLocal)
            {
                chosenKind = "local"; chosenPath = localPath; chosenRead = localData[calId];
            }
            else
            {
                chosenKind = "cache"; chosenPath = cachePath; chosenRead = cacheData[calId];
            }

            // Name / type / visibility from registry, or synthesize for unregistered cal_ids.
            string displayName;
            string calendarType;
            bool visible;
            if (registry.TryGetValue(calId, out CalendarRegistryEntry? entry))
            {
                displayName  = entry.DisplayName;
                calendarType = entry.CalendarType;
                visible      = entry.VisibleInThunderbird;
            }
            else
            {
                displayName  = "Calendar " + calId[..Math.Min(8, calId.Length)];
                calendarType = "";
                visible      = false;
                result.Warnings.Add(new DiscoveryWarning("unregistered-calendar", chosenPath,
                    null, null, null, null,
                    $"Unregistered calendar {calId} imported from {chosenKind} store."));
            }

            int eventCount = chosenRead.EventGroups.Count;
            int taskCount  = chosenRead.TodoGroups.Count;

            // Sanitize the raw registry name into a valid PST folder segment (it may contain '/',
            // control chars, etc.). DisplayName keeps the real name for the UI; only the synthesized
            // folder leaf is coerced, so an odd calendar name can't fail ConfigValidator and abort the
            // whole conversion (pre-merge review #9).
            string folderLeaf = FolderNameValidator.Sanitize(
                displayName, "Calendar " + calId[..Math.Min(8, calId.Length)]);

            string? calUri = registry.TryGetValue(calId, out CalendarRegistryEntry? uriEntry) ? uriEntry.Uri : null;
            AccountMatch match = PimAccountMatcher.Match(calUri, accounts);
            if (match.Ambiguous)
                result.Warnings.Add(new DiscoveryWarning("calendar-ambiguous-account", chosenPath,
                    null, null, null, null,
                    $"Calendar {displayName} matched more than one account; treated as local (Local Folders)."));

            result.Calendars.Add(new DiscoveredCalendarSource
            {
                CalId                    = calId,
                DisplayName              = displayName,
                StoreKind                = chosenKind,
                StorePath                = chosenPath,
                CalendarType             = calendarType,
                IsVisibleInThunderbird   = visible,
                EventCount               = eventCount,
                TaskCount                = taskCount,
                DefaultCalendarFolderPath = new[] { "Calendars", folderLeaf },
                DefaultTaskFolderPath    = taskCount > 0
                    ? new[] { "Tasks", folderLeaf }
                    : Array.Empty<string>(),
                AccountId                = match.AccountId,
            });
        }

        return result;
    }

    public static List<DiscoveredAddressBook> DiscoverAddressBooks(
        string profileDir,
        IReadOnlyList<Account> accounts,
        IReadOnlyDictionary<string, string> cardDavByFile,
        out List<DiscoveryWarning> warnings)
    {
        warnings = new List<DiscoveryWarning>();
        var books = new List<DiscoveredAddressBook>();
        foreach (DiscoveredAddressBook book in DiscoverAddressBooks(profileDir)) // existing enumerator
        {
            string file = Path.GetFileName(book.Path);
            if (cardDavByFile.TryGetValue(file, out string? url))
            {
                AccountMatch m = PimAccountMatcher.Match(url, accounts);
                book.AccountId = m.AccountId;
                if (m.Ambiguous)
                    warnings.Add(new DiscoveryWarning("addressbook-ambiguous-account", book.Path,
                        null, null, null, null,
                        $"Address book {book.DisplayName} matched more than one account; treated as local (Local Folders)."));
            }
            books.Add(book);
        }
        return books;
    }

    public static IEnumerable<DiscoveredAddressBook> DiscoverAddressBooks(string profileDir)
    {
        if (!Directory.Exists(profileDir)) yield break;
        foreach (string sqlite in Directory.EnumerateFiles(profileDir, "*.sqlite"))
        {
            string name = Path.GetFileName(sqlite);
            if (name is "abook.sqlite" or "history.sqlite" || name.StartsWith("abook", StringComparison.OrdinalIgnoreCase))
            {
                var book = new DiscoveredAddressBook
                {
                    DisplayName = FriendlyBookName(name), Path = sqlite, Format = "thunderbird-sqlite",
                };
                book.ContactCount = AddressBookContactCounter.TryCount(book);
                yield return book;
            }
        }
        foreach (string mab in Directory.EnumerateFiles(profileDir, "*.mab"))
        {
            var book = new DiscoveredAddressBook
            {
                DisplayName = FriendlyBookName(Path.GetFileName(mab)), Path = mab, Format = "thunderbird-mab",
            };
            book.ContactCount = AddressBookContactCounter.TryCount(book); // null for mab
            yield return book;
        }
    }

    private static string FriendlyBookName(string fileName) => fileName switch
    {
        "abook.sqlite" or "abook.mab" => "Personal Address Book",
        "history.sqlite" or "history.mab" => "Collected Addresses",
        _ => Path.GetFileNameWithoutExtension(fileName),
    };

    private static bool IsLocalFolders(string? store, string segment) =>
        string.Equals(store, "Mail", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(segment, "Local Folders", StringComparison.OrdinalIgnoreCase);

    // Emit a duplicate-target-folder-path warning ONLY for groups whose sources come from >1 distinct
    // ORIGIN (account dir). Same-account duplicates were already warned by MailTreeDiscovery's per-tree
    // pass, so they are not re-emitted here.
    private static void AddCrossAccountDuplicateWarnings(
        List<(DiscoveredSource Source, string OriginKey)> indexed, List<DiscoveryWarning> warnings)
    {
        var groups = indexed
            .GroupBy(x => string.Join('\0', x.Source.TargetFolderPath), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1
                     && g.Select(x => x.OriginKey).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1);

        foreach (var g in groups)
        {
            DiscoveredSource first = g.First().Source;
            warnings.Add(new DiscoveryWarning("duplicate-target-folder-path", first.Path,
                first.TargetFolderPath, null, null, g.Select(x => x.Source.Path).ToList(),
                $"Multiple sources map to target folder {string.Join(" / ", first.TargetFolderPath)}."));
        }
    }
}
