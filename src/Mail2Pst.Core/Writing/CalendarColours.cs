// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Reporting;
using PSTFileFormat;

namespace Mail2Pst.Core.Writing;

/// <summary>The colours that calendars have in Thunderbird. Outlook gives a calendar a colour of its own, so they stay with the
/// folder as a value that only we read.</summary>
internal sealed class CalendarColours
{
    internal const string PropertyName = "ContinuMailCalendarColor";

    private readonly Dictionary<string, string?> _ofFolder = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Key, string Calendar)> _calendars = [];

    /// <param name="colour">As the settings have it. Null for a calendar without one.</param>
    public void Add(IReadOnlyList<string> path, string calendar, string? colour)
    {
        string key = FolderPathKey.Join(path);
        // Two calendars in one folder have no colour together.
        if (!_ofFolder.TryAdd(key, colour) && _ofFolder[key] != colour) _ofFolder[key] = null;
        _calendars.Add((key, calendar));
    }

    /// <summary>How many calendars have their colour in the PST.</summary>
    public int Count => _calendars.Where(c => _ofFolder[c.Key] is not null).Select(c => c.Calendar).Distinct().Count();

    public void Write(PSTFile file, PSTFolder folder, string key)
    {
        if (_ofFolder.GetValueOrDefault(key) is not { } colour) return;
        folder.PC.SetStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, PropertyName), colour);
        folder.SaveChanges();
    }

    /// <summary>Looks in the finished files. Two folders can have one name, and a part need not have every folder.</summary>
    public void Compare(IReadOnlyList<string> files, ConversionReport report)
    {
        if (_ofFolder.Values.All(c => c is null)) return;
        ILookup<string, string?> expected = _ofFolder.ToLookup(f => FolderPathKey.Join(f.Key.Split('\0').Select(FolderSegment.Name).ToArray()), f => f.Value, StringComparer.OrdinalIgnoreCase);
        List<string?> missing = _ofFolder.Values.Where(c => c is not null).ToList();
        bool same = true;
        foreach (string path in files)
        {
            var file = new PSTFile(path);
            try
            {
                ushort? id = PropertyNameToIDMap.ResolveStringNamedProperty(file, 2, PropertyName);
                var found = new List<(string Path, string? Colour)>();
                Visit(file.TopOfPersonalFolders, []);
                foreach (var folders in found.GroupBy(f => f.Path, f => f.Colour, StringComparer.OrdinalIgnoreCase))
                {
                    List<string?> left = expected[folders.Key].ToList();
                    foreach (string? colour in folders) same &= left.Remove(colour) || (colour is null && left.Count == 0);
                }
                found.ForEach(f => missing.Remove(f.Colour));

                void Visit(PSTFolder folder, string[] above)
                {
                    foreach (PSTFolder child in folder.GetChildFolders())
                    {
                        string[] own = [.. above, child.DisplayName];
                        found.Add((FolderPathKey.Join(own), id is null ? null : child.PC.GetStringProperty((PropertyID)id)));
                        Visit(child, own);
                    }
                }
            }
            finally { file.CloseFile(); }
        }
        if (!same || missing.Count > 0) report.RecordCount("", "readback-mismatch", IssueOrigin.Converter, 1);
    }
}
