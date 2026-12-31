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
using Mail2Pst.Core.Parsing;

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
    // Other folders can have this name too, so it counts only in a profile.
    private const string NewsStore = "News";

    /// <summary>
    /// Finds the mail in a profile or folder. Mail that the settings of Thunderbird place somewhere else, or that a link in
    /// a mail folder leads to, is found too. No other place is opened, and there only mail counts.
    /// </summary>
    public static DiscoveryResult Discover(string path)
    {
        path = Path.GetFullPath(path);
        DiscoveryResult found = DiscoverPlace(path);
        // Somebody can have put the settings beside the folders of the accounts. A profile can also be called "Mail", so the mail decides.
        string plain = Path.TrimEndingDirectorySeparator(path);
        if (!StoreNames.Contains(Path.GetFileName(plain), StringComparer.OrdinalIgnoreCase) || !File.Exists(Path.Combine(path, "prefs.js"))) return found;
        // A profile has stores or a key file of its own. Mail in another place alone proves nothing, because a copy has these settings too.
        bool isProfile = StoreNames.Any(s => Directory.Exists(Path.Combine(path, s))) || File.Exists(Path.Combine(path, "key4.db")) || File.Exists(Path.Combine(path, "times.json"));
        if (isProfile && found.Sources.Count > 0) return found;
        string? above = Path.GetDirectoryName(plain);
        DiscoveryResult store = DiscoverStores(path, [plain], "thunderbird-store-root", above is not null && File.Exists(Path.Combine(above, "prefs.js")) ? above : path);
        return store.Sources.Any(s => s.State == FolderState.Ok) ? store : found;
    }

    private static DiscoveryResult DiscoverPlace(string path)
    {
        // A folder with a file for every mail can have the name of a store, and an account can have such a folder.
        if (MaildirStore.Is(Path.TrimEndingDirectorySeparator(path))) return MailTreeDiscovery.Discover(path);
        string ownName = new DirectoryInfo(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).Name;

        // 1) Store-root: the input directory itself is named Mail/ImapMail.
        //    A profile can have that name too, but only a profile has settings in it.
        if (!File.Exists(Path.Combine(path, "prefs.js")) && (StoreNames.Contains(ownName, StringComparer.OrdinalIgnoreCase)
            || ownName.Equals(NewsStore, StringComparison.OrdinalIgnoreCase) && Directory.GetParent(path) is { } above && File.Exists(Path.Combine(above.FullName, "prefs.js"))))
        {
            string? storeRootPrefs = Directory.GetParent(path)?.FullName;
            return DiscoverStores(path, new[] { path }, "thunderbird-store-root", storeRootPrefs);
        }

        // 2) Profile: contains Mail and/or ImapMail child directories.
        var stores = StoreNames
            .Select(s => Path.Combine(path, s))
            .Where(s => Directory.Exists(s) && !MaildirStore.Is(s))
            .ToList();
        string news = Path.Combine(path, NewsStore);
        if ((stores.Count > 0 || File.Exists(Path.Combine(path, "prefs.js"))) && Directory.Exists(news) && !MaildirStore.Is(news)) stores.Add(news);
        if (stores.Count > 0)
            return DiscoverStores(path, stores, "thunderbird-profile", path);

        // Preserve standalone exports even if they sit next to a copied prefs.js.
        var tree = MailTreeDiscovery.Discover(path);
        string settings = Path.Combine(path, "prefs.js");
        bool hasSettings = File.Exists(settings);
        IReadOnlyDictionary<string, PrefsAccount> known = hasSettings ? PrefsAccountReader.Read(settings, out _) : new Dictionary<string, PrefsAccount>();
        // All mail can be somewhere else. Then only the settings know of it, and an empty file here says nothing.
        if (known.Values.Any(a => a.IsMailStore && !a.IsRemoved) && (tree.Sources.All(s => s.State == FolderState.Empty)
            || known.Values.Any(a => !a.IsRemoved && FullPlace(a)?.Equals(Path.TrimEndingDirectorySeparator(path), StringComparison.OrdinalIgnoreCase) == true)))
            return DiscoverStores(path, [], "thunderbird-profile", path);
        if (tree.Sources.Count == 0)
        {
            if (hasSettings) return DiscoverStores(path, [], "thunderbird-profile", path) is var said && (said.Warnings.Count > 0 || said.Calendars.Count > 0 || said.AddressBooks.Count > 0) ? said : tree;
            IReadOnlyList<string> profiles = ProfilesBelow.In(path);
            if (profiles.Count == 1 && profiles[0].StartsWith(Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return Discover(profiles[0]);
            if (profiles.Count > 0) return tree with { Profiles = profiles, Warnings = [], Skipped = [] };
            if (ProfilesBelow.IsCache(path))
                return tree with { Warnings = [new("cache-folder", path, null, null, null, null, "This is the cache of Thunderbird, which has no mail. The profile with the mail has the same name and is in another folder, usually AppData\\Roaming\\Thunderbird\\Profiles.")] };
        }
        if (known.Any(a => !a.Value.IsRemoved && IsCustomMailLocation(a)))
            return tree with { Warnings = tree.Warnings.Append(CustomLocationWarning(path, "was not read, because this folder has mail of its own")).ToList() };
        return tree;
    }

    private static bool IsCustomMailLocation(KeyValuePair<string, PrefsAccount> pref)
    {
        string[] parts = pref.Key.Split('/');
        return pref.Value.IsMailStore &&
            (parts.Length != 2 || parts[0] is not ("mail" or "imapmail" or "news") || parts[1] is "" or "." or "..");
    }

    private static DiscoveryWarning CustomLocationWarning(string root, string why = "could not be read") =>
        new DiscoveryWarning("custom-mail-location", root, null, null, null, null,
            $"Thunderbird keeps the mail of an account in another folder that {why}. " +
            "Check the account's Local Directory in Thunderbird and use Select folder tree to scan that location separately.");

    private static DiscoveryResult DiscoverStores(string root, IReadOnlyList<string> stores, string layout, string? prefsRoot)
    {
        // Track each source's ORIGIN (the account directory it came from) so the cross-account dedupe
        // can require >1 distinct origin — two same-named account dirs collide on path AND first segment,
        // so a first-segment check would miss them.
        var indexed = new List<(DiscoveredSource Source, string OriginKey)>();
        var warnings = new List<DiscoveryWarning>();
        var skipped = new List<DiscoverySkipped>();
        var notes = new List<AccountNote>();
        int paired = 0, unpaired = 0, orphan = 0;
        SettingsState settings = SettingsState.Fine;
        var prefs = string.IsNullOrEmpty(prefsRoot)
            ? new Dictionary<string, PrefsAccount>()
            : PrefsAccountReader.Read(Path.Combine(prefsRoot, "prefs.js"), out settings);
        if (settings is SettingsState.Unreadable or SettingsState.Damaged)
            warnings.Add(settings == SettingsState.Unreadable
                ? new("settings-unreadable", prefsRoot!, null, null, null, null, "The settings file of this profile (prefs.js) could not be read. If Thunderbird keeps mail in another place, that mail is not in this list. Close Thunderbird and scan again.")
                : new("settings-damaged", prefsRoot!, null, null, null, null, "A part of the settings file of this profile (prefs.js) is damaged. If Thunderbird keeps mail in another place, that mail may not be in this list."));
        // Thunderbird does not show these, so neither do we. Whoever wants that old mail can choose the folder itself.
        var gone = prefs.Where(p => p.Value.IsRemoved && IsCustomMailLocation(p)).ToList();
        if (gone.Count > 0) prefs = prefs.Except(gone).ToDictionary(StringComparer.Ordinal);
        // Our own export has one account, which stands for the PST and not for a folder in it.
        bool isExport = layout == "thunderbird-profile" && prefs.Count == 1 && Reverse.ThunderbirdProfileWriter.IsExport(prefs.Values.Single().Host);

        // The names of all directories count from the start, because the order must not matter.
        var accountNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string store in stores)
            try { accountNames.UnionWith(Directory.GetDirectories(store).Select(d => Path.GetFileName(d))); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }      // reported below
        var linked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);      // what was read through a link, and that link
        // One account can have its place in the folder of another. Each is read on its own, so that the order does not matter.
        var places = prefs.Where(IsCustomMailLocation).Select(p => FullPlace(p.Value)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var claims = new Dictionary<string, List<PrefsAccount>>(StringComparer.OrdinalIgnoreCase);     // by the folder of the account
        var physical = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var origins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);      // by the file itself
        var readBefore = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var given = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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

                // Thunderbird follows a link, and so do we, unless it leads nowhere or to a folder that it is in.
                if (Links.Is(entry, attr))
                {
                    string? target = Links.Target(entry);
                    bool isFolder = (attr & FileAttributes.Directory) != 0;
                    if (isFolder && target is not null && IsThere(target) && !IsInside(target, entry)) linked[Path.TrimEndingDirectorySeparator(target)] = entry;
                    else
                    {
                        if (isFolder) notes.Add(new(FolderState.Moved, Path.GetFileName(entry), null, target) { Result = PlaceResult.NotFound });
                        else
                        {
                            skipped.Add(new DiscoverySkipped("symlink-skipped", entry, "Symlink/reparse-point not followed."));
                            warnings.Add(new DiscoveryWarning("symlink-skipped", entry, null, null, null, null, "Symlink/reparse-point skipped."));
                        }
                        continue;
                    }
                }

                if ((attr & FileAttributes.Directory) == 0)
                {
                    if (Path.GetFileName(entry).Equals("prefs.js", StringComparison.OrdinalIgnoreCase)) continue;
                    // The index that Thunderbird keeps for the account itself. It has no mail.
                    if (Path.GetExtension(entry).Equals(".msf", StringComparison.OrdinalIgnoreCase) && Directory.Exists(entry[..^4])) continue;
                    // The numbers of the messages that were read in each newsgroup.
                    if (Path.GetFileName(store).Equals(NewsStore, StringComparison.OrdinalIgnoreCase)
                        && (Path.GetExtension(entry).Equals(".rc", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(entry).StartsWith("newsrc", StringComparison.OrdinalIgnoreCase))) continue;
                    // Loose file directly under Mail/ or ImapMail/ — accounts are directories only.
                    if (IsForeign(entry))
                    {
                        warnings.Add(new DiscoveryWarning(ForeignFile.Code, entry, null, null, null, null, "A file beside the mail is no mail file, so it was left out."));
                        continue;
                    }
                    skipped.Add(new DiscoverySkipped("unexpected-file-in-store-root", entry, "Not an account directory."));
                    warnings.Add(new DiscoveryWarning("unexpected-file-in-store-root", entry, null, null, null, null,
                        "Unexpected file directly under a mail store; skipped."));
                    continue;
                }

                string account = Path.GetFileName(entry);
                // The directory of an account of ours has a name that nobody has seen.
                if (prefs.GetValueOrDefault($"{Path.GetFileName(store)}/{account}".ToLowerInvariant()) is { Name: { } shown } known
                    && Reverse.ThunderbirdProfileWriter.IsExport(known.Host) && !string.IsNullOrWhiteSpace(shown) && !shown.Any(char.IsControl))
                {
                    account = shown;
                    for (int n = 2; !accountNames.Add(account); n++) account = FolderSegment.Numbered(shown, n);
                }
                // A POP and an IMAP account of one server have the same name, each in a store of its own.
                else if (!given.Add(account))
                    for (int n = 2; !accountNames.Add(account); n++) account = FolderSegment.Numbered(Path.GetFileName(entry), n);
                DiscoveryResult acct;
                try { acct = MailTreeDiscovery.Discover(entry, isExport ? null : new[] { account }, isAccount: true, others: places); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    skipped.Add(new DiscoverySkipped("unreadable", entry, ex.Message));
                    warnings.Add(new DiscoveryWarning("unreadable", entry, null, null, null, null,
                        $"Could not read account: {ex.Message}"));
                    indexed.Add((new DiscoveredSource(entry, Parsing.FolderWithoutMail.Unreadable, [account], account, 0, null, entry) { State = FolderState.Unreadable }, entry));
                    continue;
                }

                Add(acct.Sources, entry, prefs.GetValueOrDefault($"{Path.GetFileName(store)}/{Path.GetFileName(entry)}".ToLowerInvariant()));
                warnings.AddRange(acct.Warnings);
                skipped.AddRange(acct.Skipped);
                paired += acct.Pairing.PairedMsfCount;
                unpaired += acct.Pairing.UnpairedMboxCount;
                orphan += acct.Pairing.OrphanMsfCount;
            }
        }

        var moved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);      // the places that were read
        var results = new Dictionary<string, PlaceResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var pref in prefs.Where(IsCustomMailLocation))
        {
            if (FullPlace(pref.Value) is not { } place) continue;
            if (!results.ContainsKey(place)) results[place] = ReadPlace(place, pref.Value);
            else if (moved.Contains(place)) Claim(place, pref.Value);
        }
        foreach (string old in gone.Select(p => FullPlace(p.Value)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
            if (!results.ContainsKey(old) && !indexed.Any(x => x.OriginKey.Equals(old, StringComparison.OrdinalIgnoreCase)) && IsThere(old))
                warnings.Add(new("removed-account-folder", old, null, null, null, null, "The settings still name the folder of an account that Thunderbird does not show anymore. It is not in this list. To convert old mail in it, choose that folder itself."));
        // A folder that only has the folder of another account in it.
        foreach (string place in results.Where(r => r.Value == PlaceResult.NotFound).Select(r => r.Key).ToList())
            if (indexed.Any(x => IsInside(place, x.Source.Path))) results[place] = PlaceResult.Read;
        foreach (string origin in claims.Keys.Concat(linked.Values).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
            foreach (PrefsAccount other in OwnersInAnotherProfile(Links.Physical(origin, physical))) Claim(origin, other);
        foreach (string origin in claims.Keys.Where(o => IsShared(o) && indexed.Any(x => x.OriginKey.Equals(o, StringComparison.OrdinalIgnoreCase))))
            warnings.Add(new("account-folder-shared", origin, null, null, null, null, "The settings of Thunderbird give this folder to more than one account. Its mail is converted once, without the address of one of them."));

        AddCrossAccountDuplicateWarnings(indexed, warnings);

        var sources = indexed.Select(x => x.Source).ToList();

        if (layout == "thunderbird-profile" && prefs.Any(p => IsCustomMailLocation(p) && (FullPlace(p.Value) is not { } at || results[at] == PlaceResult.Unreadable)))
            warnings.Add(CustomLocationWarning(root));

        var accounts = indexed
            .Select(x => x.OriginKey)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(dir =>
            {
                string seg = Path.GetFileName(dir);
                string? store = Path.GetFileName(Path.GetDirectoryName(dir));
                string key = ((store ?? "") + "/" + seg).ToLowerInvariant();
                PrefsAccount? pa = claims.GetValueOrDefault(dir)?[0] ?? (prefs.TryGetValue(key, out var v) ? v : null);
                if (IsShared(dir)) pa = pa! with { Email = null, Resolution = AddressResolution.NotFound };      // never the address of somebody else
                AddressResolution fallback = IsLocalFolders(store, seg)
                    ? AddressResolution.LocalFolders
                    : AddressResolution.NotFound;
                return new Account(dir, Reverse.ThunderbirdProfileWriter.IsExport(pa?.Host) && !string.IsNullOrWhiteSpace(pa!.Name) ? pa.Name : seg, dir, store, pa?.Email, pa?.Host, pa?.Resolution ?? fallback);
            })
            .ToList();

        notes.AddRange(NotesOn(prefs, accounts.Where(a => !moved.Contains(a.Id)).ToList(), results).Where(n => n.Note.State != FolderState.NoFolder || !WasLeftOut(n.Key)).Select(n => n.Note));

        // Without the settings nothing says whether there is mail in another place. A zero needs a reason too.
        if (settings == SettingsState.Missing && layout == "thunderbird-profile"
            || !string.IsNullOrEmpty(prefsRoot) && prefs.Count == 0 && settings is SettingsState.Fine or SettingsState.Missing && sources.GroupBy(s => s.AccountId).Any(a => a.All(s => s.State == FolderState.Empty)))
            warnings.Add(new("settings-missing", prefsRoot!, null, null, null, null,
                "The settings file of this profile (prefs.js) is missing or names no account. If Thunderbird keeps mail in another place, that mail is not in this list."));

        PlaceResult ReadPlace(string place, PrefsAccount account)
        {
            // Another account can have a folder in it, or it can be in the folder of another account.
            string at = linked.GetValueOrDefault(place) ?? place;
            if (indexed.Any(x => x.OriginKey.Equals(at, StringComparison.OrdinalIgnoreCase))) { Claim(at, account); return PlaceResult.Read; }
            if (!IsThere(place)) return PlaceResult.NotFound;
            string name = Path.GetFileName(place) is { Length: > 0 } leaf ? leaf : account.Name ?? account.Host ?? "Mail", segment = name;
            for (int n = 2; !accountNames.Add(segment); n++) segment = FolderSegment.Numbered(name, n);
            DiscoveryResult found;
            // Somebody can choose any folder in Thunderbird, such as the one with all documents. There only mail counts.
            bool own = IsAccountFolder(place);
            try { found = MailTreeDiscovery.Discover(place, [segment], own, isPlace: true, others: places.Where(p => !p.Equals(place, StringComparison.OrdinalIgnoreCase)).Concat(claims.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return PlaceResult.Unreadable; }
            // Where the walk above came past it, it is no folder that was left out.
            warnings.RemoveAll(w => w.Path.Equals(place, StringComparison.OrdinalIgnoreCase));
            skipped.RemoveAll(s => s.Path.Equals(place, StringComparison.OrdinalIgnoreCase));
            if (found.Sources.Count == 0) return found.Warnings.Any(w => w.Code == MailTreeDiscovery.PlaceFileUnreadable) ? PlaceResult.Unreadable : PlaceResult.NotFound;
            moved.Add(place);
            Add(found.Sources, place, account);
            // Other folders there belong to the user, and are not named.
            warnings.AddRange(found.Warnings.Where(w => w.Code != "unexpected-subdirectory" && (own || w.Code is not ("not-mbox" or "symlink-skipped"))));
            skipped.AddRange(found.Skipped.Where(s => s.Code != "unexpected-subdirectory" && (own || s.Code is not ("not-mbox" or "symlink-skipped"))));
            paired += found.Pairing.PairedMsfCount;
            unpaired += found.Pairing.UnpairedMboxCount;
            orphan += found.Pairing.OrphanMsfCount;
            return PlaceResult.Read;
        }

        void Add(IEnumerable<DiscoveredSource> found, string origin, PrefsAccount? account)
        {
            bool any = false;
            var twice = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DiscoveredSource s in found)
            {
                // Two links can lead to one file.
                string file = Links.Physical(s.Path, physical);
                if (!origins.TryAdd(file, origin)) { twice.Add(origins[file]); continue; }
                indexed.Add((s with { AccountId = origin }, origin));
                any = true;
            }
            if (any && account is not null) Claim(origin, account);
            if (twice.Count == 0) return;
            warnings.Add(new("folder-read-once", origin, null, null, null, null, "A link leads to a folder that is in the list already. Its mail is converted once."));
            if (any) return;
            readBefore.Add($"{Path.GetFileName(Path.GetDirectoryName(origin))}/{Path.GetFileName(origin)}");
            if (account is not null) foreach (string other in twice) Claim(other, account);
        }
        void Claim(string origin, PrefsAccount account)
        {
            if (!claims.TryGetValue(origin, out var all)) claims[origin] = all = [];
            all.Add(account);
            all.AddRange(account.Sharers);
        }
        bool IsShared(string origin) => claims.TryGetValue(origin, out var all) && all.Any(a => !a.IsSameUser(all[0]));

        // The settings can lead into another profile, such as the one that this is a copy of. That one knows whose mail it is.
        IEnumerable<PrefsAccount> OwnersInAnotherProfile(string place)
        {
            string? own = string.IsNullOrEmpty(prefsRoot) ? null : Links.Physical(Path.TrimEndingDirectorySeparator(Path.GetFullPath(prefsRoot)), physical);
            for (string? above = Path.GetDirectoryName(place); above is not null; above = Path.GetDirectoryName(above))
            {
                if (above.Equals(own, StringComparison.OrdinalIgnoreCase)) return [];
                string file = Path.Combine(above, "prefs.js");
                if (File.Exists(file)) return PrefsAccountReader.Read(file).Values.Where(a => a.IsMailStore && !a.IsRemoved && FullPlace(a)?.Equals(place, StringComparison.OrdinalIgnoreCase) == true).ToList();
            }
            return [];
        }

        // A place that is there and was not read, such as a link, must not pass for one that is not there.
        bool WasLeftOut(string key)
        {
            if (string.IsNullOrEmpty(prefsRoot) || key.Split('/') is not [var store, var leaf]) return false;
            if (readBefore.Contains(key)) return true;
            string? parent = Below(prefsRoot, store), place = parent is null ? null : Below(parent, leaf);
            if (notes.Any(n => n.State == FolderState.Moved && n.AccountId is null && n.Name.Equals(leaf, StringComparison.OrdinalIgnoreCase))) return true;
            if (parent is null) return false;
            if (!stores.Any(s => Path.GetFullPath(s).Equals(Path.GetFullPath(parent), StringComparison.OrdinalIgnoreCase))) return true;
            return skipped.Any(s => s.Path.Equals(parent, StringComparison.OrdinalIgnoreCase) || place is not null
                && (s.Path + Path.DirectorySeparatorChar).StartsWith(place + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        }
        static string? Below(string folder, string name)
        {
            try { return Directory.EnumerateDirectories(folder).FirstOrDefault(d => Path.GetFileName(d).Equals(name, StringComparison.OrdinalIgnoreCase)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }

        var addressBooks = DiscoverAddressBooks(prefsRoot ?? root, accounts, out var abWarnings);
        warnings.AddRange(abWarnings);

        var calendarResult = DiscoverCalendars(prefsRoot ?? root, accounts);
        warnings.AddRange(calendarResult.Warnings);

        return new DiscoveryResult(root, layout, sources, warnings, skipped,
            new DiscoveryPairingSummary(paired, unpaired, orphan))
        {
            Accounts = accounts,
            AccountNotes = notes,
            AddressBooks = addressBooks,
            Calendars = calendarResult.Calendars,
        };
    }

    /// <summary>What the settings say about accounts whose folders here do not show their mail. </summary>
    private static IEnumerable<(string Key, AccountNote Note)> NotesOn(IReadOnlyDictionary<string, PrefsAccount> prefs, IReadOnlyList<Account> accounts, IReadOnlyDictionary<string, PlaceResult> results)
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);      // each old folder explains one account
        static string KeyOf(Account a) => $"{a.Store}/{Path.GetFileName(a.AccountPath)}".ToLowerInvariant();
        foreach (var (key, account) in prefs.Where(p => !p.Value.IsRemoved))
        {
            string name = account.Email ?? account.Name ?? account.Host ?? key;
            string? id = accounts.FirstOrDefault(a => KeyOf(a) == key)?.Id;
            if (IsCustomMailLocation(new(key, account)))
            {
                // Thunderbird names the directory after the server, with a number when there is one already.
                string? store = account.Type switch { "imap" => "ImapMail", "nntp" => NewsStore, "pop3" or "none" or "rss" => "Mail", _ => null };
                id = account.Host is not { Length: > 0 } host ? null : accounts.Where(a => !taken.Contains(a.Id) && !prefs.ContainsKey(KeyOf(a)) && (store is null || store.Equals(a.Store, StringComparison.OrdinalIgnoreCase)))
                    .FirstOrDefault(a => Path.GetFileName(a.AccountPath) is var leaf && (leaf.Equals(host, StringComparison.OrdinalIgnoreCase)
                        || leaf.StartsWith(host + "-", StringComparison.OrdinalIgnoreCase) && leaf[(host.Length + 1)..].All(char.IsAsciiDigit)))?.Id;
                if (id is not null) taken.Add(id);
                PlaceResult result = FullPlace(account) is { } place ? results.GetValueOrDefault(place) : PlaceResult.Unknown;
                // Once it was read, only an old folder needs an explanation.
                if (result != PlaceResult.Read || id is not null) yield return (key, new(FolderState.Moved, name, id, account.Place) { Result = result });
            }
            else if (account.DeliversTo is { } target) yield return (key, new(FolderState.DeliversElsewhere, name, id, target));
            else if (id is null && account.IsMailStore && account.Type is not ("none" or "rss" or "nntp")) yield return (key, new(FolderState.NoFolder, name, null, null));
        }
    }

    // Windows can look for a computer that is switched off for a long time.
    private static bool IsThere(string place)
    {
        var look = System.Threading.Tasks.Task.Run(() => Directory.Exists(place));
        return look.Wait(TimeSpan.FromSeconds(15)) && look.Result;
    }

    private static bool IsForeign(string file)
    {
        try { return ForeignFile.IsCertain(file, new FileInfo(file).Length, null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Whether Thunderbird has written its own files there. Then every other file is a folder that it shows.</summary>
    private static bool IsAccountFolder(string place)
    {
        try { return Directory.EnumerateFiles(place).Any(f => Path.GetExtension(f).Equals(".msf", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(f).ToLowerInvariant() is "msgfilterrules.dat" or "popstate.dat"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static string? FullPlace(PrefsAccount account)
    {
        try { return account.Place is { Length: > 0 } place && Path.IsPathFullyQualified(place) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(place)) : null; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    private static bool IsInside(string folder, string place) =>
        place.StartsWith(Path.TrimEndingDirectorySeparator(folder) + (Path.EndsInDirectorySeparator(folder) && folder.Length == 3 ? "" : Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

    internal const string StoreReadFailed = "calendar-store-read-failed";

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

        // One that another program holds must not keep the mail from being converted.
        var failed = new HashSet<string>(StringComparer.Ordinal);
        CalendarReadResult Read(string store)
        {
            try { return IcsCalendarReader.For(store).Read(store); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                failed.Add(store);
                result.Warnings.Add(new DiscoveryWarning(StoreReadFailed, store, null, null, null, null, "A calendar file could not be read, so its calendars were not converted."));
                return new CalendarReadResult();
            }
        }

        if (File.Exists(localPath))
        {
            CalendarReadResult localResult = Read(localPath);
            foreach (string w in localResult.Warnings)
                result.Warnings.Add(new DiscoveryWarning("calendar-reader-warning", localPath, null, null, null, null, w));
            foreach (RawCalendarRead cal in localResult.Calendars)
                localData[cal.CalId] = cal;
        }

        if (File.Exists(cachePath))
        {
            CalendarReadResult cacheResult = Read(cachePath);
            foreach (string w in cacheResult.Warnings)
                result.Warnings.Add(new DiscoveryWarning("calendar-reader-warning", cachePath, null, null, null, null, w));
            foreach (RawCalendarRead cal in cacheResult.Calendars)
                cacheData[cal.CalId] = cal;
        }

        // A calendar can be a file of its own. When Thunderbird also keeps a copy in the profile, it shows that one.
        var files = new Dictionary<string, (string Path, RawCalendarRead? Read)>(StringComparer.Ordinal);
        foreach (CalendarRegistryEntry entry in registry.Values.Where(e => e.CalendarType.Equals("ics", StringComparison.OrdinalIgnoreCase) && !localData.ContainsKey(e.CalId) && !cacheData.ContainsKey(e.CalId)))
        {
            string? file = CalendarFile(entry.Uri, profileDir, out string name);
            if (file is null && name.Length > 0 && Path.Combine(profileDir, "Calendars", name) is var beside && File.Exists(beside))
            {
                // A profile that was copied to another place can have it in the folder where the export puts calendars. Another calendar can have a file of that name too.
                beside = Path.GetFullPath(beside);
                if (!registry.Values.Any(e => e.CalId != entry.CalId && (CalendarFile(e.Uri, profileDir, out string its)?.Equals(beside, StringComparison.OrdinalIgnoreCase) == true || its.Equals(name, StringComparison.OrdinalIgnoreCase))))
                {
                    file = beside;
                    result.Warnings.Add(new DiscoveryWarning("calendar-file-moved", file, null, null, null, null, $"The file of calendar {entry.CalId} is not at its address. The one with the same name in the profile was used."));
                }
            }
            if (file is not null)
            {
                CalendarReadResult read = Read(file);
                foreach (string w in read.Warnings)
                    result.Warnings.Add(new DiscoveryWarning("calendar-reader-warning", file, null, null, null, null, w));
                files[entry.CalId] = (file, read.Calendars.FirstOrDefault());
            }
        }

        // A calendar without entries has no rows. It is still a calendar of the user.
        foreach (CalendarRegistryEntry entry in registry.Values.Where(e => !localData.ContainsKey(e.CalId) && !cacheData.ContainsKey(e.CalId) && !files.ContainsKey(e.CalId)))
        {
            bool storage = entry.CalendarType.Equals("storage", StringComparison.OrdinalIgnoreCase);
            if (!storage && !entry.Cached) continue;     // reported below
            string store = storage ? localPath : cachePath;
            if (failed.Contains(store)) continue;        // nobody knows what is in it
            bool there = File.Exists(store);
            // A calendar of a server can be empty, or was never loaded. Nobody knows which.
            if (!storage || !there)
                result.Warnings.Add(new DiscoveryWarning("calendar-nothing-stored", prefsPath, null, null, null, null, $"Calendar {entry.CalId} has no entries in the profile."));
            if (there) (storage ? localData : cacheData)[entry.CalId] = new RawCalendarRead { CalId = entry.CalId };
        }

        // Union all cal_ids that have rows, and the empty ones.
        var allCalIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in localData.Keys) allCalIds.Add(id);
        foreach (string id in cacheData.Keys) allCalIds.Add(id);
        foreach (var (id, file) in files) if (file.Read is not null) allCalIds.Add(id);

        // Thunderbird reads such a calendar from its server or file each time, and keeps no copy in the profile.
        foreach (CalendarRegistryEntry entry in registry.Values.Where(e => !allCalIds.Contains(e.CalId) && !files.ContainsKey(e.CalId) && !e.Cached && !e.CalendarType.Equals("storage", StringComparison.OrdinalIgnoreCase)))
            result.Warnings.Add(IsOnline(entry.Uri)
                ? new DiscoveryWarning("calendar-not-in-profile", prefsPath, null, entry.DisplayName, null, null, "A calendar is not stored in the Thunderbird profile, so it was not converted.")
                : new DiscoveryWarning("calendar-file-not-read", prefsPath, null, null, null, null, "The file of a calendar is missing, or on a drive or network that was not read, so the calendar was not converted."));

        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
            else if (files.TryGetValue(calId, out var own))
            {
                chosenKind = "file"; chosenPath = own.Path; chosenRead = own.Read!;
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

            string folderLeaf = FolderSegment.Unique(displayName, displayName.Length > 0 ? Writing.OriginalFolderNames.Calendar : "Calendar " + calId[..Math.Min(8, calId.Length)], folders);
            if (entry?.RemindersOff == true && (chosenRead.EventGroups.Any(g => g.HasReminders) || chosenRead.TodoGroups.Any(g => g.HasReminders)))
                result.Warnings.Add(new DiscoveryWarning("calendar-reminders-off", chosenPath, null, null, null, null, $"Calendar {calId} does not remind in Thunderbird. Its reminders are in the PST."));

            string? calUri = registry.TryGetValue(calId, out CalendarRegistryEntry? uriEntry) ? uriEntry.Uri : null;
            // The folder of a file can have any name, also an address. It says nothing about the owner.
            AccountMatch match = calUri?.StartsWith("file:", StringComparison.OrdinalIgnoreCase) == true ? default : PimAccountMatcher.Match(calUri, accounts);
            if (match.Ambiguous)
                result.Warnings.Add(new DiscoveryWarning("calendar-ambiguous-account", chosenPath,
                    null, null, null, null,
                    $"Calendar {calId} matched more than one account; treated as local (Local Folders)."));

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

    /// <summary>
    /// The file of a calendar with this address, when it is on this computer. Null when it is not there, and for an address on the network,
    /// which is not even tried.
    /// </summary>
    /// <param name="name">Of the file. Empty for an address on the network.</param>
    private static bool IsOnline(string address) => Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) && !uri.IsFile && !uri.Scheme.StartsWith("moz-", StringComparison.Ordinal);

    private static string? CalendarFile(string address, string profile, out string name)
    {
        name = "";
        if (!Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) || !uri.OriginalString.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || !uri.IsFile || uri.IsUnc || uri.Host.Length > 0) return null;
        string path = uri.LocalPath;
        if (path.TrimStart('/').StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)) return null;
        bool drive = path.Length > 2 && path[1] == ':';
        if (OperatingSystem.IsWindows() && !drive) return null;
        bool there = !OperatingSystem.IsWindows() || new DriveInfo(path[..1]).DriveType is not DriveType.Network;     // a mapped drive is the network too
        name = path[(path.LastIndexOfAny(['/', '\\']) + 1)..];
        if (there) path = StoreApp.Real(path, Path.GetFullPath(profile));
        return there && File.Exists(path) ? Path.GetFullPath(path) : null;
    }

    /// <summary>The address books of a profile, with the names that the user gave them.</summary>
    public static List<DiscoveredAddressBook> DiscoverAddressBooks(string profileDir, IReadOnlyList<Account> accounts, out List<DiscoveryWarning> warnings)
    {
        warnings = new List<DiscoveryWarning>();
        string prefs = Path.Combine(profileDir, "prefs.js");
        IReadOnlyList<AddressBookRegistryReader.Entry> entries = AddressBookRegistryReader.Read(prefs);
        var books = new List<DiscoveredAddressBook>();
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<string> listed = entries.Where(e => e.FileName.Length > 0 && e.Uri?.StartsWith("ldap", StringComparison.OrdinalIgnoreCase) != true).Select(e => e.FileName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (string _ in listed.Where(f => !File.Exists(Path.Combine(profileDir, f))))
            warnings.Add(new DiscoveryWarning("addressbook-file-missing", prefs, null, null, null, null, "Thunderbird lists an address book whose file is not in the profile."));
        foreach (DiscoveredAddressBook book in Books(profileDir, listed).OrderBy(b => b.Path, StringComparer.OrdinalIgnoreCase))
        {
            string file = Path.GetFileName(book.Path);
            var entry = entries.FirstOrDefault(e => e.FileName.Equals(file, StringComparison.OrdinalIgnoreCase));
            if (entry?.Name is { } name && !string.IsNullOrWhiteSpace(name) && !name.StartsWith("chrome:", StringComparison.OrdinalIgnoreCase)) book.DisplayName = name;
            book.DefaultFolderPath = new[] { "Contacts", FolderSegment.Unique(book.DisplayName, Writing.OriginalFolderNames.Book, folders) };
            if (!string.IsNullOrEmpty(entry?.CardDavUrl))
            {
                AccountMatch m = PimAccountMatcher.Match(entry.CardDavUrl, accounts);
                book.AccountId = m.AccountId;
                if (m.Ambiguous)
                    warnings.Add(new DiscoveryWarning("addressbook-ambiguous-account", book.Path, null, null, null, null, "An address book matched more than one account; treated as local (Local Folders)."));
            }
            books.Add(book);
        }
        foreach (var _ in entries.Where(e => e.Uri?.StartsWith("ldap", StringComparison.OrdinalIgnoreCase) == true))
            warnings.Add(new DiscoveryWarning("addressbook-not-in-profile", prefs, null, null, null, null, "A directory on a server is not in the profile, so it was not converted."));
        return books;
    }

    public static IEnumerable<DiscoveredAddressBook> DiscoverAddressBooks(string profileDir) =>
        Books(profileDir, AddressBookRegistryReader.Read(Path.Combine(profileDir, "prefs.js")).Where(e => e.Uri?.StartsWith("ldap", StringComparison.OrdinalIgnoreCase) != true).Select(e => e.FileName).ToList());

    /// <param name="listed">The files in Thunderbird's own list. A book that was imported long ago can have any name.</param>
    private static IEnumerable<DiscoveredAddressBook> Books(string profileDir, IReadOnlyList<string> listed)
    {
        if (!Directory.Exists(profileDir)) yield break;
        foreach (string sqlite in Directory.EnumerateFiles(profileDir, "*.sqlite"))
        {
            string name = Path.GetFileName(sqlite);
            if (name is "abook.sqlite" or "history.sqlite" || name.StartsWith("abook", StringComparison.OrdinalIgnoreCase) || listed.Contains(name, StringComparer.OrdinalIgnoreCase))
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
        var groups = indexed.Where(x => !MailTreeDiscovery.IsDirectoryOfChildren(x.Source))
            .GroupBy(x => string.Join('\0', x.Source.TargetFolderPath), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1
                     && g.Select(x => x.OriginKey).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1);

        foreach (var g in groups)
        {
            DiscoveredSource first = g.First().Source;
            warnings.Add(new DiscoveryWarning("duplicate-target-folder-path", first.Path,
                first.TargetFolderPath, null, null, g.Select(x => x.Source.Path).ToList(),
                "Several folders have the same name and place."));
        }
    }
}
