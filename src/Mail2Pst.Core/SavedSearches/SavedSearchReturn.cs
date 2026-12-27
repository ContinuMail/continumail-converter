// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using PSTFileFormat;
using static Mail2Pst.Core.SavedSearches.SavedSearchWriter;

namespace Mail2Pst.Core.SavedSearches;

internal sealed record WrittenSearch(string FileName, string Terms, string[] Scope, bool Online)
{
    internal bool Matches() => new FileInfo(FileName) is { Exists: true, Length: 0 }
        && SavedSearch.Read(FileName + ".msf") is { } actual && actual.Terms == Terms
        && actual.Online == Online && actual.Folders.SequenceEqual(Scope);
}

internal static class SavedSearchReturn
{
    private sealed record Current(Guid? Id, string? Name, byte[]? Bytes);

    internal static List<WrittenSearch> Export(string path, string mailRoot, string host, IReadOnlyList<MboxFolderPlan> folders,
        TagTable tags, Action<string, string, IssueOrigin> issue, CancellationToken token)
    {
        var written = new List<WrittenSearch>();
        var file = new PSTFile(path, FileAccess.Read);
        try
        {
            var top = file.TopOfPersonalFolders;
            var root = PSTFolder.GetFolder(file, new NodeID(0x8042));
            var current = new List<Current>();
            if (root is not null)
                foreach (var pc in Messages(root, OutlookClass))
                {
                    token.ThrowIfCancellationRequested();
                    Guid? id = null;
                    try
                    {
                        id = pc.GetBytesProperty(SearchId) is { Length: 16 } bytes ? new Guid(bytes) : null;
                        current.Add(new(id, pc.GetStringProperty(PropertyID.PidTagSubject), pc.GetBytesProperty(Definition)));
                    }
                    catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { current.Add(new(id, null, null)); }
                }
            var byId = current.ToLookup(c => c.Id);
            var used = new HashSet<Guid>();
            var paths = folders.ToDictionary(f => f.NodeId, f => f.MboxFilePath);
            foreach (var pc in Messages(top, NoteClass))
            {
                token.ThrowIfCancellationRequested();
                SearchNote? note;
                try { note = pc.GetBytesProperty(PropertyID.PidTagRoamingXmlStream) is { } bytes ? JsonSerializer.Deserialize<SearchNote>(bytes, JsonSerializerOptions.Web) : null; }
                catch (Exception ex) when (ex is JsonException || MimeReconstructor.IsDamage(ex)) { note = null; }
                if (note is not { V: 1, Name.Length: > 0, Terms.Length: > 0, Scope.Length: > 0, Tags: not null, Place: not null }
                    || note.Scope.Any(s => s is null) || note.Tags.Values.Any(t => string.IsNullOrEmpty(t?.Name) || t.Id is { } tagId && !OutlookCategories.TagIdentity.IdForm().IsMatch(tagId)))
                { Failed(); continue; }

                string name = note.Name;
                if (note.Native is { } link)
                {
                    if (!used.Add(link.Id) || byId[link.Id].Count() > 1) { Failed(); continue; }
                    if (byId[link.Id].SingleOrDefault() is not { } item) continue; // deleted in Outlook
                    if (item.Name is not { Length: > 0 } || item.Bytes is null) { Failed(); continue; }
                    name = item.Name;
                    if (Hash(note.Name, OutlookSearch.Plain(item.Bytes, Store(file))) != link.Hash)
                    {
                        Translate(item, note.Parent, note.Terms);
                        continue;
                    }
                }

                bool unknown = false;
                string terms = SearchTerms.WithTags(note.Terms, key =>
                {
                    if (note.Tags.TryGetValue(key, out var tag) && tags.KeyFor(tag.Name, new(tag.Name, tag.Id, tag.Color)) is { } translated)
                        return translated;
                    unknown = true;
                    return null;
                });
                if (unknown || note.Terms.Any(char.IsControl) || SearchTerms.Parse(note.Terms) is null && note.Terms.Contains("tag,", StringComparison.Ordinal) || note.Scope.Any(s => !s.Folder.HasValue)) { Failed(); continue; }
                Save(name, note.Parent, terms, note.Scope.Select(s => s.Folder!.Value), note.Online, false);
            }
            foreach (var item in current)
                if (item.Id is not { } id || !used.Contains(id)) Translate(item, top.NodeID.Value, null);
            return written;

            void Translate(Current item, uint? parent, string? was)
            {
                bool own = was is null;       // made in Outlook
                if (item.Name is not { Length: > 0 } || item.Bytes is null ||
                    OutlookSearch.Parse(item.Bytes, Store(file)) is not { } search) { Failed(own); return; }
                bool unknown = false;
                string? terms = OutlookSearch.Back(search.Restriction, Keywords(file), name =>
                {
                    if (tags.KeyFor(name) is { } key) return key;
                    unknown = true;
                    return "";
                }, was);
                if (terms is null || unknown) { Failed(own); return; }
                Save(item.Name, parent, terms, search.WithSubfolders ? WithSubfolders(search.Folders) : search.Folders, false, own);
            }

            // Thunderbird has no such choice, so the folders of today are named one by one. Outlook also searches the
            // deleted items below. A folder that could never be exported holds no mail.
            List<uint> WithSubfolders(IReadOnlyList<uint> folders)
            {
                var all = new List<uint>();
                var seen = new HashSet<uint>();
                var open = new Stack<uint>(folders.Reverse());
                while (open.TryPop(out uint id))
                {
                    token.ThrowIfCancellationRequested();
                    if (!seen.Add(id)) continue;
                    if (PSTFolder.GetFolder(file, new NodeID(id)) is not { } folder) { all.Add(id); continue; }
                    if (paths.ContainsKey(id) || (folder.MessageCount > 0 && MboxReadback.IsOffered(folder))) all.Add(id);
                    foreach (var child in Enumerable.Reverse(folder.GetChildFolders())) open.Push(child.NodeID.Value);
                }
                return all;
            }

            void Save(string name, uint? parent, string terms, IEnumerable<uint> ids, bool online, bool own)
            {
                token.ThrowIfCancellationRequested();
                // Only paths allocated by the export can become a parent or a scope. Never follow stored addresses.
                string? directory = parent == top.NodeID.Value ? mailRoot :
                    parent is { } p && paths.TryGetValue(p, out string? above) ? above + ".sbd" : null;
                var scope = new List<string>();
                foreach (uint id in ids.Distinct())
                {
                    if (!paths.TryGetValue(id, out string? target)) { Failed(own); return; }
                    var parts = Path.GetRelativePath(mailRoot, target).Split(Path.DirectorySeparatorChar);
                    for (int i = 0; i < parts.Length - 1; i++) parts[i] = parts[i][..^4];
                    scope.Add($"mailbox://nobody@{host}/" + string.Join('/', parts.Select(SearchFolders.Encode)));
                }
                if (directory is null || scope.Count == 0 || name.Contains('\0')) { Failed(own); return; }
                if (MboxTreePlanner.PlaceBeside(mailRoot, directory, name) is not { } output) { Failed(own); return; }
                Directory.CreateDirectory(directory);
                using (new FileStream(output, FileMode.CreateNew)) { }
                using (var index = new FileStream(output + ".msf", FileMode.CreateNew))
                    index.Write(MsfIndexWriter.Search(name, terms, string.Join('|', scope), online));
                written.Add(new(output, terms, scope.ToArray(), online));
            }
        }
        finally { file.CloseFile(); }

        void Failed(bool own = false) => issue("A search could not be transferred with its current definition and folders.",
            own ? "outlook-search-not-exported" : "saved-search-changed", IssueOrigin.Converter);
    }
}
