// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse.Items;
using Mail2Pst.Core.Writing;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse;

/// <param name="Key">The name that the settings use for it.</param>
/// <param name="File">Below the exported folder.</param>
/// <param name="Off">It was deleted in Outlook: no reminders, and no proposals for recipients.</param>
internal sealed record ExportedStore(string Key, string Name, string File, bool Off, string? Colour = null);

/// <summary>Contacts, appointments and tasks of a PST, as files that the exported profile names.</summary>
internal sealed class ItemExport
{
    internal const string Calendars = "Calendars";

    internal const string CalendarHelp = "Thunderbird opens the calendars where they are, in the folder \"Calendars\" of this export, so keep that folder. " +
        "To move them into a calendar of your own, import the .ics files into it.";

    /// <summary>For tests: changes a finished calendar before it is read again.</summary>
    internal static AsyncLocal<Action<string>?> BeforeReading { get; } = new();

    internal List<ExportedStore> Books { get; } = [];
    internal List<ExportedStore> CalendarFiles { get; } = [];
    internal int Contacts { get; private set; }
    internal int Appointments { get; private set; }
    internal int Tasks { get; private set; }

    /// <param name="report">Gets the folder, a code, a text, the origin and the number of items.</param>
    /// <param name="inNotes">As in <see cref="ContactItemReader"/>.</param>
    internal static ItemExport Write(string pstPath, string output, IReadOnlyList<PstItemFolder> folders, Lazy<DirectoryAddresses> directory,
        Action<PstItemFolder, string, string, IssueOrigin, int> report, CancellationToken token, bool inNotes = false)
    {
        var result = new ItemExport();
        if (folders.Count == 0) return result;
        var pst = new PSTFile(pstPath, FileAccess.Read);
        try
        {
            Dictionary<uint, string> exact = OriginalFolderNames.Read(pstPath);
            ushort? colour = PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, CalendarColours.PropertyName);
            var uids = new HashSet<string>(StringComparer.Ordinal);
            HashSet<string> bookNames = new(StringComparer.OrdinalIgnoreCase), calendarNames = new(StringComparer.OrdinalIgnoreCase), files = new(StringComparer.OrdinalIgnoreCase);
            List<(PstItemFolder Source, PSTFolder Folder)> people = folders.Where(HasPeople).Select(f => (f, PSTFolder.GetFolder(pst, new NodeID(f.Id)))).ToList();
            var groups = new GroupIndex(pst, people.Select(p => (p.Folder, (IReadOnlySet<int>?)p.Source.ContactRows)), directory);
            var finished = new List<(PstItemFolder Source, PSTFolder Folder, string Path)>();
            // Tasks come last, so that a calendar with events keeps its name when a list of tasks has the same.
            foreach (PstItemFolder source in folders.OrderBy(f => f.Appointments + f.Contacts == 0))
            {
                token.ThrowIfCancellationRequested();
                PSTFolder folder = PSTFolder.GetFolder(pst, new NodeID(source.Id));
                if (HasPeople(source))
                {
                    int number = result.Books.Count + 1;
                    string file = $"abook-{number}.sqlite";
                    var done = ContactExport.Write(pst, folder, Path.Combine(output, file), (code, text, origin, items) => report(source, code, text, origin, items), directory, uids, source.ContactRows, groups: groups, inNotes: inNotes);
                    if (source.Empty != PstMailReader.ItemKind.None) AddressBookWriter.Write(Path.Combine(output, file), []);
                    if (File.Exists(Path.Combine(output, file))) BeforeReading.Value?.Invoke(Path.Combine(output, file));
                    finished.Add((source, folder, Path.Combine(output, file)));
                    result.Contacts += done.Contacts + done.Groups;
                    if (File.Exists(Path.Combine(output, file))) result.Books.Add(new($"ContinuMail{number}", Unique(NameOf(Exact(source)), bookNames, ""), file, source.Deleted));
                }
                if (source.CalendarRows.Count > 0 || source.Empty is PstMailReader.ItemKind.Appointment or PstMailReader.ItemKind.Task)
                {
                    Directory.CreateDirectory(Path.Combine(output, Calendars));
                    string name = Unique(NameOf(Exact(source)), calendarNames, source.Appointments == 0 && source.Empty != PstMailReader.ItemKind.Appointment ? " (tasks)" : "");
                    string leaf = MboxFolderNameSanitizer.ToFileName(name), file = leaf + ".ics";
                    for (int i = 2; !files.Add(file); i++) file = MboxFolderNameSanitizer.WithSuffix(leaf, $" ({i})") + ".ics";
                    string path = Path.Combine(output, Calendars, file);
                    CalendarExport written = CalendarItems.Export(pst, folder, path, (text, code, origin, items) => report(source, code, text, origin, items), directory, token: token, rows: source.CalendarRows);
                    if (source.Empty != PstMailReader.ItemKind.None)
                        using (var target = new FileStream(path, FileMode.CreateNew)) CalendarItemWriter.File(target, folder.DisplayName ?? "", [], Stream.Null);
                    if (File.Exists(path)) BeforeReading.Value?.Invoke(path);
                    if (!CalendarReadback.Holds(pst, folder, source.CalendarRows, path, written.Said, token, directory))
                        report(source, "readback-mismatch", "The calendar file is not what the PST says.", IssueOrigin.Converter, 1);
                    result.Appointments += written.Events;
                    result.Tasks += written.Tasks;
                    if (File.Exists(path)) result.CalendarFiles.Add(new(Guid.NewGuid().ToString(), name, Calendars + "/" + file, source.Deleted, colour is { } id ? ColourOf(folder, id) : null));
                }
            }
            PstItemFolder Exact(PstItemFolder source) => exact.TryGetValue(source.Id, out string? own) ? source with { Path = [.. source.Path.SkipLast(1), own] } : source;

            // A group can have one of another address book in it, so all of them must be there.
            string[] books = [.. finished.Select(w => w.Path).Where(File.Exists)];
            foreach (var (source, folder, path) in finished)
                if (!ContactReadback.Holds(pst, folder, source.ContactRows, path, directory, token, groupsOfAll: groups, books: books, inNotes: inNotes))
                    report(source, "readback-mismatch", "The address book is not what the PST says.", IssueOrigin.Converter, 1);
            if (result.CalendarFiles.Count == 0 && Directory.Exists(Path.Combine(output, Calendars))) Directory.Delete(Path.Combine(output, Calendars));
            return result;
        }
        finally { pst.CloseFile(); }
    }

    private static bool HasPeople(PstItemFolder folder) => folder.ContactRows.Count > 0 || folder.Empty == PstMailReader.ItemKind.Contact;

    // The import makes these folders itself, and puts one with such a name into them again.
    private static string NameOf(PstItemFolder folder) =>
        string.Join(" / ", folder.Path.Count == 2 && (folder.Path[0] is "Calendars" or "Contacts" or "Tasks") ? folder.Path.Skip(1) : folder.Path);

    private static string Unique(string name, HashSet<string> taken, string kind)
    {
        if (taken.Add(name)) return name;
        name += kind;
        if (kind.Length > 0 && taken.Add(name)) return name;
        for (int i = 2; ; i++)
            if (taken.Add($"{name} ({i})")) return $"{name} ({i})";
    }

    private static string? ColourOf(PSTFolder folder, ushort id)
    {
        try { return folder.PC.GetStringProperty((PropertyID)id) is { Length: > 0 } text ? text : null; }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return null; }
    }
}
