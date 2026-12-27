// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Contacts;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Msf;
using Mail2Pst.Core.Reporting;
using PSTFileFormat;

namespace Mail2Pst.Core.Writing;

/// <summary>The exact names of folders, address books and calendars that have control characters in Thunderbird, or nothing but spaces. Outlook gets the nearest name
/// that can be read, and the exact one stays with the folder as a value that only we read.</summary>
internal sealed class OriginalFolderNames
{
    internal const string PropertyName = "ContinuMailFolderName";

    private readonly Dictionary<string, string?> _ofFolder = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(string File, string Key)> _seen = [];
    private readonly List<string> _written = [];     // one for each part of a divided PST

    /// <summary>The name as Outlook gets it.</summary>
    internal static string Shown(string name)
    {
        string shown = new([.. name.Select(c => c < ' ' ? ' ' : c)]);
        return string.IsNullOrWhiteSpace(shown) ? "Folder" : shown;
    }

    /// <summary>What the folder of an address book with a name of blanks gets.</summary>
    internal const string Book = "Address book";

    /// <summary>What the folder of a calendar with a name of blanks gets.</summary>
    internal const string Calendar = "Calendar";

    private static bool Fits(string name, string? shown) => Shown(name) == shown || shown is Book or Calendar && Shown(name) == "Folder";

    private readonly List<(string Key, string Calendar)> _calendars = [];

    /// <param name="name">As the settings of Thunderbird have it.</param>
    public void AddCalendar(IReadOnlyList<string> path, string calendar, string? name)
    {
        string shown = FolderSegment.Name(path[^1]), key = FolderPathKey.Join(path);
        string? exact = !string.IsNullOrEmpty(name) && name != shown && Fits(name, shown) ? name : null;
        if (!_ofFolder.TryAdd(key, exact) && _ofFolder[key] != exact) _ofFolder[key] = null;
        _calendars.Add((key, calendar));
    }

    /// <summary>How many calendars have another name in Outlook, and keep their own one.</summary>
    public int Calendars => _calendars.Where(c => _ofFolder[c.Key] is not null).Select(c => c.Calendar).Distinct().Count();

    /// <summary>The name of an address book, from the settings of the profile that it is in.</summary>
    /// <returns>Whether Outlook shows another name.</returns>
    public bool AddBook(IReadOnlyList<string> path, string file)
    {
        file = Path.GetFullPath(file);
        string shown = FolderSegment.Name(path[^1]);
        string? name = !shown.Contains(' ') && shown != "Folder" ? null
            : AddressBookRegistryReader.Read(Path.Combine(Path.GetDirectoryName(file)!, "prefs.js")).FirstOrDefault(e => e.FileName.Equals(Path.GetFileName(file), StringComparison.OrdinalIgnoreCase))?.Name;
        string? exact = name is not null && name != shown && Fits(name, shown) ? name : null;
        string key = FolderPathKey.Join(path);
        if (!_ofFolder.TryAdd(key, exact) && _ofFolder[key] != exact) _ofFolder[key] = null;
        return _ofFolder[key] is not null;
    }

    /// <param name="index">The index of the folder. Without one, the file has the name.</param>
    public void Add(IReadOnlyList<string> path, string file, string? index) => Add(path, file, index, above: false);

    private void Add(IReadOnlyList<string> path, string file, string? index, bool above)
    {
        if (!_seen.Add((Path.GetFullPath(file), FolderPathKey.Join(path)))) return;
        // The folder above can be left out of the conversion, and is made for this one.
        if (path.Count > 1 && Path.GetDirectoryName(Path.GetFullPath(file)) is { } directory && directory.EndsWith(".sbd", StringComparison.OrdinalIgnoreCase))
            Add([.. path.SkipLast(1)], directory[..^4], directory[..^4] + ".msf", above: true);
        string shown = FolderSegment.Name(path[^1]);
        // Only such a name can come from another one. An index can be large, so no other is read.
        if (!shown.Contains(' ') && shown != "Folder") return;
        file = Path.GetFileName(file);
        string name = (string.IsNullOrWhiteSpace(index) ? null : MsfFolderName.Read(index, file, out _)) ?? file;
        string? exact = name != shown && Shown(name) == shown ? name : null;
        if (above && exact is null) return;     // the user can have put the folder below another one
        string key = FolderPathKey.Join(path);
        // Two folders that the user put into one have no name together.
        if (!_ofFolder.TryAdd(key, exact) && _ofFolder[key] != exact) _ofFolder[key] = null;
    }

    /// <summary>Whether a run with this config keeps the exact name of a folder that discovery had to change. A failed readback is reported by the run.</summary>
    internal static bool AreKept(ConversionConfig config, DiscoveryWarning changed)
    {
        bool kept = false;
        foreach (var output in config.Outputs)
        {
            var names = new OriginalFolderNames();
            foreach (SourceConfig source in output.Sources) if (source.TargetFolderPath is { Count: > 0 } path) names.Add(path, source.Path, source.MsfPath);
            foreach (string key in names._seen.Where(s => s.File.Equals(Path.GetFullPath(changed.Path), StringComparison.OrdinalIgnoreCase)
                && FolderSegment.Name(s.Key[(s.Key.LastIndexOf('\0') + 1)..]) == Shown(changed.Segment ?? "")).Select(s => s.Key))
            {
                if (names._ofFolder.GetValueOrDefault(key) != changed.Segment) return false;
                kept = true;
            }
        }
        return kept;
    }

    public void Write(PSTFile file, PSTFolder folder, string key)
    {
        if (_ofFolder.GetValueOrDefault(key) is not { } name) return;
        folder.PC.SetStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, PropertyName), name);
        folder.SaveChanges();
        _written.Add(name);
    }

    /// <summary>Looks in the finished files for every name that was written.</summary>
    public void Compare(IReadOnlyList<string> files, ConversionReport report)
    {
        if (_written.Count == 0) return;
        if (!files.SelectMany(f => Read(f).Values).Order(StringComparer.Ordinal).SequenceEqual(_written.Order(StringComparer.Ordinal))) report.RecordCount("", "readback-mismatch", IssueOrigin.Converter, 1);
    }

    /// <summary>The exact names by the number of the folder. A folder with a new name in Outlook has none.</summary>
    internal static Dictionary<uint, string> Read(string pst)
    {
        var names = new Dictionary<uint, string>();
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            if (PropertyNameToIDMap.ResolveStringNamedProperty(file, 2, PropertyName) is not { } id) return names;
            var waiting = new Stack<PSTFolder>([file.TopOfPersonalFolders]);
            var seen = new HashSet<uint>();
            while (waiting.TryPop(out PSTFolder? folder))
            {
                if (!seen.Add(folder.NodeID.Value)) continue;
                try
                {
                    if (folder.PC.GetStringProperty((PropertyID)id) is { } name && Fits(name, folder.DisplayName)) names[folder.NodeID.Value] = name;
                    foreach (PSTFolder child in folder.GetChildFolders()) waiting.Push(child);
                }
                catch (Exception ex) when (Reverse.MimeReconstructor.IsDamage(ex)) { }      // reported by those who read the mail
            }
        }
        finally { file.CloseFile(); }
        return names;
    }
}
