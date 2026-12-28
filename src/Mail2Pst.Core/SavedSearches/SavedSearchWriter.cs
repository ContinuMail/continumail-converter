// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Msf;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;
using PSTFileFormat;

namespace Mail2Pst.Core.SavedSearches;

internal sealed record SearchScope(string Uri, uint? Folder);
internal sealed record SearchTag(string Name, string? Color, string? Id = null);
internal sealed record NativeSearch(Guid Id, string Hash);
internal sealed record SearchNote(int V, string Name, uint? Parent, string[] Place, string Terms, bool Online,
    SearchScope[] Scope, Dictionary<string, SearchTag> Tags, NativeSearch? Native, string? Address);

internal sealed class SavedSearchWriter
{
    internal const string NoteClass = "IPM.Configuration.ContinuMailSavedSearch";
    internal const string OutlookClass = "IPM.Microsoft.WunderBar.SFInfo";
    internal const PropertyID SearchId = (PropertyID)0x6842, Definition = (PropertyID)0x6845;
    private readonly List<(string Name, string[] Place, SavedSearch Search)> _searches = [];
    private readonly List<List<string>> _expected = [];
    private sealed record Made(Guid Id, string Name, SearchTerms Terms, Dictionary<string, SearchTag> Tags, string[] Paths);
    private readonly List<Made> _made = [];     // only the first file has search folders of Outlook
    private readonly PstOutputPlan _plan;
    private readonly Dictionary<string, (string Path, string Source)> _targets;
    private readonly ILookup<string, string?> _into;
    // Mail for which Thunderbird and Outlook answer differently: by folder, the attributes that this is about.
    private readonly Dictionary<string, HashSet<string>> _doubts = new(StringComparer.OrdinalIgnoreCase);
    // The criteria with text that each folder must be asked about. An answer is kept for each, never the text of a mail.
    private readonly Dictionary<string, List<(SearchTerm Term, string About)>> _texts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _junkMoved = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> _lost = [], _kept = [];

    private SavedSearchWriter(PstOutputPlan plan, SearchFolders folders)
    {
        _plan = plan;
        _targets = folders.Targets(plan, out _into);
    }

    /// <summary>Must be told of every mail that was written.</summary>
    internal void Seen(PlannedMessage planned)
    {
        MailMessage mail = planned.Message;
        string path = FolderPathKey.Join(planned.TargetFolderPath);
        if (mail.NotShown) Doubt(Everything);
        if (mail.ReadStateSource == ReadStateSource.None) Doubt("status,read");
        if (mail.ShownImportance != mail.Importance) Doubt("priority");
        foreach (string name in mail.Categories)       // such as a label of Gmail
            if (!mail.TagKeys.Exists(t => t.Name == name)) Doubt("tag," + name.ToUpperInvariant());
        if (_texts.TryGetValue(path, out var texts))
        {
            var searched = new TextSearch(mail);
            foreach (var (term, about) in texts)
                if (!(_doubts.TryGetValue(path, out var known) && known.Contains(about)) && !searched.IsCertain(term)) Doubt(about);
        }
        if (planned.MovedFrom is not { } from) return;
        Doubt(Everything);
        _junkMoved.Add(FolderPathKey.Join(from));

        void Doubt(string about)
        {
            if (!_doubts.TryGetValue(path, out var known)) _doubts[path] = known = [];
            known.Add(about);
        }
    }

    private const string Everything = "";
    private static string About(SearchTerm term) => $"text,{term.Attribute},{term.Operator},{term.Value}";

    private void Add(string name, string[] place, SavedSearch search)
    {
        _searches.Add((name, place, search));
        if (search.Online || SearchTerms.Parse(search.Terms)?.Terms.Where(TextSearch.IsMeasured).DistinctBy(About).ToList() is not { Count: > 0 and <= TextSearch.MostTexts } terms) return;
        foreach (string path in search.Folders.Where(_targets.ContainsKey).Select(uri => _targets[uri].Path).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!_texts.TryGetValue(path, out var known)) _texts[path] = known = [];
            known.AddRange(terms.Select(t => (t, About(t))).Where(t => !known.Exists(k => k.About == t.Item2)));
        }
    }

    internal static void Prepare(ConversionConfig config, List<PstOutputPlan> plans)
    {
        if (plans.Count == 0) return;
        var sources = config.Outputs.SelectMany((o, i) => (o.Sources ?? [])
            .Where(s => s.Type.Equals(Parsing.FolderWithoutMail.Search, StringComparison.OrdinalIgnoreCase))
            .Select(s => (Source: s, Plan: plans[i]))).ToList();
        string? path = config.ProfilePath is null ? null : Path.Combine(config.ProfilePath, SavedSearch.ListName);
        if (sources.Count == 0 && (path is null || !File.Exists(path))) return;
        var folders = new SearchFolders(config.ProfilePath);
        bool valid = true;
        var list = path is null ? [] : SavedSearch.ReadList(path, out valid);
        if (!valid)
        {
            if (config.IncludeSavedSearches) Missing(plans[0]); else Excluded(plans[0]);
            return;
        }
        var entries = list.ToLookup(s => s.Address);
        var seen = new HashSet<string>();
        foreach (var (source, plan) in sources)
        {
            string? address = folders.Address(source);
            if (address is not null) seen.Add(address);
            if (!config.IncludeSavedSearches) { Excluded(plan); continue; }
            var matching = entries[address];
            var search = matching.Any() ? matching.Count() == 1 ? matching.First() : null : SavedSearch.Read(source.Path);
            if (search is null || string.IsNullOrWhiteSpace(search.Terms) || search.Folders.Count == 0)
            {
                Missing(plan);
                continue;
            }
            string[] target = source.TargetFolderPath?.ToArray() ?? [source.TargetFolder ?? Path.GetFileNameWithoutExtension(source.Path)];
            plan.Searches ??= new(plan, folders);
            plan.Searches.Add(FolderSegment.Name(target[^1]), target[..^1], search with { Address = address });
        }
        var left = list.Where(s => !seen.Contains(s.Address!) && !SearchFolders.IsUnifiedView(s.Address)).ToList();
        var there = left.Count == 0 ? [] : Offered(config.ProfilePath!, folders);
        foreach (var entry in left)       // one that was offered and is not here was left out by the user
            if (config.IncludeSavedSearches && !there.Contains(entry.Address)) Missing(plans[0]); else Excluded(plans[0]);

        static HashSet<string?> Offered(string profile, SearchFolders folders)
        {
            try
            {
                return new[] { "Mail", "ImapMail" }.Select(d => Path.Combine(profile, d)).Where(Directory.Exists).SelectMany(Directory.EnumerateDirectories)
                    .Concat(folders.Places.Select(p => p.Folder).Where(Directory.Exists)).Distinct(StringComparer.OrdinalIgnoreCase)
                    .SelectMany(Indexes).Where(f => SavedSearch.Read(f) is not null)
                    .Select(f => folders.Address(new() { Path = f, Type = Parsing.FolderWithoutMail.Search })).ToHashSet();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        }

        // Only in the folders of Thunderbird. An account can be in a folder that has other things too.
        static IEnumerable<string> Indexes(string folder)
        {
            var options = new EnumerationOptions();      // skips what cannot be opened
            return Directory.EnumerateFiles(folder, "*.msf", options).Concat(Directory.EnumerateDirectories(folder, "*.sbd", options).SelectMany(Indexes));
        }

        static void Missing(PstOutputPlan plan) => plan.PlanningWarnings.Warn("saved-search-not-converted", "A saved search could not be converted.");
        static void Excluded(PstOutputPlan plan) => plan.PlanningWarnings.Warn("saved-searches-excluded", "Saved searches were excluded by choice.", IssueOrigin.Notice);
    }

    internal static string Hash(string name, byte[] definition)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.Unicode.GetBytes(name + "\0"));
        hash.AppendData(definition);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static byte[] Store(PSTFile file) => PSTNode.GetPSTNode(file, new NodeID(0x21)).PC.GetBytesProperty(PropertyID.PidTagRecordKey);
    internal static ushort? Keywords(PSTFile file) => PropertyNameToIDMap.ResolveStringNamedProperty(file, 2, "Keywords");

    internal void Write(PSTFile file, PSTFolder top, Dictionary<string, PSTFolder> folders, bool first, bool split, ConversionReport report)
    {
        var expected = new List<string>();
        if (first) { _expected.Clear(); _made.Clear(); }
        _expected.Add(expected);
        PSTFolder? root = null;
        int tag = 0x2E500000;
        var names = _searches.ToLookup(s => s.Name, StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < _searches.Count; index++)
        {
            var (name, place, search) = _searches[index];
            // Several folders can become one. That is the same scope only when the search has all of them.
            var scope = search.Folders.Select(uri => new SearchScope(uri, _targets.TryGetValue(uri, out var target) && _into[target.Path].All(u => search.Folders.Contains(u))
                ? folders.GetValueOrDefault(target.Path)?.NodeID.Value : null)).ToArray();
            var paths = search.Folders.Where(_targets.ContainsKey).Select(uri => _targets[uri].Path).ToList();
            var terms = SearchTerms.Parse(search.Terms);
            var tags = new Dictionary<string, SearchTag>();
            var alone = new HashSet<string>();
            string? source = search.Folders.Where(_targets.ContainsKey).Select(uri => _targets[uri].Source).FirstOrDefault();
            foreach (string key in terms?.Terms.Where(t => t is { Attribute: "tag", Value.Length: > 0 }).Select(t => t.Value).Distinct() ?? [])
                if (source is not null && _plan.PartCategories?.OfSearch(source, key) is { } found)
                {
                    tags[key] = new(found.Tag.Name, found.Tag.Hex, found.Tag.Id);
                    if (found.Alone && !Doubted("tag," + found.Tag.Name.ToUpperInvariant())) alone.Add(key);
                }
            bool Doubted(string about) => paths.Exists(p => _doubts.TryGetValue(p, out var known) && known.Contains(about));
            bool Unsure(SearchTerm term) => term.Attribute == "priority" && Doubted("priority") || term is { Attribute: "status", Value: "read" } && Doubted("status,read");
            // Not asked, or not certain for every mail.
            bool Certain(SearchTerm term) => paths.TrueForAll(p => _texts.TryGetValue(p, out var asked) && asked.Exists(a => a.About == About(term))) && !Doubted(About(term));
            uint? parent = place.Length == 0 ? top.NodeID.Value : folders.GetValueOrDefault(FolderPathKey.Join(place))?.NodeID.Value;

            // Then no export of this file could give the search back.
            if (parent is null || scope.Any(s => s.Folder is null) || (terms is null ? search.Terms.Contains("tag,", StringComparison.Ordinal) : terms.Terms.Any(t => t is { Attribute: "tag", Value.Length: > 0 } && !tags.ContainsKey(t.Value))))
                _lost.Add(index);
            NativeSearch? native = null;
            if (first && !split && !_lost.Contains(index) && !search.Online && names[name].Count() == 1
                && terms is not null && terms.Terms.Count > 0 && !Doubted(Everything) && !paths.Exists(_junkMoved.Contains) && !terms.Terms.Any(Unsure))
            {
                ushort keywords = tags.Count == 0 ? (ushort)0 : PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, "Keywords");
                if (OutlookSearch.Translate(terms, key => alone.Contains(key) ? tags[key].Name : null, keywords, Certain) is { } restriction)
                {
                    root ??= PSTFolder.GetFolder(file, new NodeID(0x8042));
                    byte[] definition = OutlookSearch.Build(Store(file), scope.Select(s => s.Folder!.Value).Distinct().ToArray(), restriction);
                    native = new(Guid.NewGuid(), Hash(name, definition));
                    WriteNative(file, root, name, native.Id, definition, tag++);
                    expected.Add(native.Id + native.Hash);
                    _made.Add(new(native.Id, name, terms, tags, paths.ToArray()));
                }
            }
            if (native is null) _kept.Add(index);
            if (!split)
            {
                if (_lost.Contains(index)) report.RecordCount("", "saved-search-not-restorable", IssueOrigin.Converter, 1);
                else if (_kept.Contains(index)) report.RecordCount("", "saved-search-kept", IssueOrigin.Destination, 1);
                if (paths.Exists(_junkMoved.Contains)) report.RecordCount("", "saved-search-junk-moved", IssueOrigin.Notice, 1);
            }

            var note = new SearchNote(1, name, parent, place.Select(FolderSegment.Name).ToArray(), search.Terms, search.Online, scope, tags, native, search.Address);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(note, JsonSerializerOptions.Web);
            var message = MessageObject.CreateNewAssociatedMessage(file, FolderItemTypeName.Note, top.NodeID);
            message.PC.SetStringProperty(PropertyID.PidTagMessageClass, NoteClass);
            message.PC.SetStringProperty(PropertyID.PidTagSubject, NoteClass);
            message.PC.SetBytesProperty(PropertyID.PidTagRoamingXmlStream, bytes);
            message.SaveChanges();
            top.AddAssociatedMessage(message);
            expected.Add(Hash(NoteClass, bytes));
        }
    }

    private static void WriteNative(PSTFile file, PSTFolder root, string name, Guid id, byte[] definition, int tag)
    {
        var message = MessageObject.CreateNewAssociatedMessage(file, FolderItemTypeName.Note, root.NodeID);
        var pc = message.PC;
        pc.SetStringProperty(PropertyID.PidTagMessageClass, OutlookClass);
        pc.SetStringProperty(PropertyID.PidTagSubject, name);
        pc.SetStringProperty((PropertyID)0x3001, name);
        // Last used now, and to be filled at once: MS-OXOSRCH 2.2.1.2.4 and 2.2.1.2.5, in minutes since 1601.
        int now = (int)(DateTime.UtcNow - new DateTime(1601, 1, 1)).TotalMinutes;
        pc.SetInt32Property((PropertyID)0x6834, now);
        pc.SetInt32Property((PropertyID)0x683A, now);
        pc.SetInt32Property((PropertyID)0x6841, 1);
        pc.SetBytesProperty(SearchId, id.ToByteArray());
        pc.SetBytesProperty(Definition, definition);
        pc.SetInt32Property((PropertyID)0x6846, 0x48);
        pc.SetInt32Property((PropertyID)0x6847, tag);
        pc.SetInt32Property((PropertyID)0x6848, 0);
        message.SaveChanges();
        root.AddAssociatedMessage(message);
    }

    internal void Compare(IReadOnlyList<string> files, ConversionReport report)
    {
        for (int part = 0; part < files.Count; part++)
        {
            var file = new PSTFile(files[part], FileAccess.Read);
            try
            {
                var actual = new List<string>();
                foreach (var pc in Messages(file.TopOfPersonalFolders, NoteClass))
                    actual.Add(Hash(pc.GetStringProperty(PropertyID.PidTagSubject), pc.GetBytesProperty(PropertyID.PidTagRoamingXmlStream)));
                var native = Native(file);
                foreach (var pc in native.SelectMany(n => n))
                    actual.Add(new Guid(pc.GetBytesProperty(SearchId)) + Hash(pc.GetStringProperty(PropertyID.PidTagSubject), pc.GetBytesProperty(Definition)));
                if (!actual.Order(StringComparer.Ordinal).SequenceEqual(_expected[part].Order(StringComparer.Ordinal)) || part == 0 && _made.Count > 0 && FolderNames(file) is var names && !_made.TrueForAll(m => Finds(file, native[m.Id].FirstOrDefault(), names, m.Name, m.Terms, key => m.Tags[key].Name, m.Paths)))
                    report.RecordCount("", "readback-mismatch", IssueOrigin.Converter, 1);
            }
            finally { file.CloseFile(); }
        }
    }

    // Whether the search folder in the file finds what the search of Thunderbird finds, in the same folders.
    internal static bool Finds(PSTFile file, Guid id, string name, SearchTerms terms, Func<string, string> tag, string[] paths) =>
        Finds(file, Native(file)[id].FirstOrDefault(), FolderNames(file), name, terms, tag, paths);

    private static ILookup<Guid, PropertyContext> Native(PSTFile file) =>
        Messages(PSTFolder.GetFolder(file, new NodeID(0x8042)), OutlookClass).ToLookup(m => new Guid(m.GetBytesProperty(SearchId)));

    private static bool Finds(PSTFile file, PropertyContext? pc, Dictionary<uint, string> names, string name, SearchTerms terms, Func<string, string> tag, string[] paths)
    {
        if (pc is null || pc.GetStringProperty(PropertyID.PidTagSubject) != name
            || pc.GetDateTimeProperty(PropertyID.PidTagCreationTime) is not { } made || !Then(0x6834) || !Then(0x683A)
            || SearchCheck.Folders(pc.GetBytesProperty(Definition), Store(file), Keywords(file), terms, tag) is not { } folders) return false;
        return folders.Select(f => names.GetValueOrDefault(f, "\0")).Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(
            paths.Distinct(StringComparer.OrdinalIgnoreCase).Select(p => FolderPathKey.Join(p.Split('\0').Select(FolderSegment.Name).ToArray())).Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);

        // Minutes since 1601, and the search folder was made in that minute.
        bool Then(int id) => pc.GetInt32Property((PropertyID)id) is { } minutes && Math.Abs((made - new DateTime(1601, 1, 1)).TotalMinutes - minutes) < 2;
    }

    private static Dictionary<uint, string> FolderNames(PSTFile file)
    {
        var names = new Dictionary<uint, string>();
        Walk(file.TopOfPersonalFolders, []);
        return names;

        void Walk(PSTFolder folder, string[] path)
        {
            foreach (PSTFolder child in folder.GetChildFolders())
            {
                string[] own = [.. path, child.DisplayName];
                names[child.NodeID.Value] = FolderPathKey.Join(own);
                Walk(child, own);
            }
        }
    }

    /// <summary>The hidden records of this class, and those that do not say which class they have.</summary>
    internal static IEnumerable<PropertyContext> Messages(PSTFolder folder, string type)
    {
        for (int i = 0; i < folder.AssociatedMessageCount; i++)
            if (folder.GetAssociatedMessage(i).PC is var pc && (Class(pc) ?? type) == type) yield return pc;

        static string? Class(PropertyContext pc)
        {
            try { return pc.GetStringProperty(PropertyID.PidTagMessageClass); }
            catch (Exception ex) when (Reverse.MimeReconstructor.IsDamage(ex)) { return null; }
        }
    }
}
