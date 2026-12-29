// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Mail2Pst.Core.Reverse.Items;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse;

/// <summary>A folder of a PST that holds contacts, groups, appointments or tasks. Its class does not matter: Outlook lets a user put any item anywhere.</summary>
public sealed record PstItemFolder(uint Id, IReadOnlyList<string> Path, int Contacts, int Appointments, int Tasks)
{
    /// <summary>In Deleted Items, or below it.</summary>
    public bool Deleted { get; init; }
    /// <summary>What the folder is for, when nothing at all is in it.</summary>
    internal PstMailReader.ItemKind Empty { get; init; }
    internal IReadOnlySet<int> ContactRows { get; init; } = new HashSet<int>();
    internal IReadOnlySet<int> CalendarRows { get; init; } = new HashSet<int>();
    internal bool Holds(int row) => ContactRows.Contains(row) || CalendarRows.Contains(row);
}

public static partial class PstMailReader
{
    /// <summary>Everything that an export offers, in the order of the PST. <c>Count</c> is that of the mail.</summary>
    public static IReadOnlyList<PstFolderInfo> InspectAllFolders(string pstPath, Action<string>? onWarning = null, CancellationToken token = default)
    {
        var items = InspectItemFolders(pstPath, token).ToDictionary(f => f.Id);
        List<PstFolderInfo> all = InspectFolders(pstPath, onWarning, token: token, items: items).Select(f => items.Remove(f.Id, out PstItemFolder? own) ? With(f, own) : f).ToList();
        all.AddRange(items.Values.Select(f => With(new(f.Id, f.Path, 0), f)));
        return all;

        static PstFolderInfo With(PstFolderInfo folder, PstItemFolder items) => folder with { Contacts = items.Contacts, Appointments = items.Appointments, Tasks = items.Tasks };
    }

    internal enum ItemKind { None, Contact, Appointment, Task }

    internal static ItemKind KindOf(string? messageClass) =>
        messageClass is null ? ItemKind.None
        : ContactItemReader.IsContactClass(messageClass) ? ItemKind.Contact
        : IsClass(messageClass, "IPM.Appointment") ? ItemKind.Appointment
        : IsClass(messageClass, "IPM.Task") ? ItemKind.Task : ItemKind.None;

    /// <summary>Folders that cannot be read are left out. The reading of the mail reports them.</summary>
    public static IReadOnlyList<PstItemFolder> InspectItemFolders(string pstPath, CancellationToken token = default)
    {
        var pst = new PSTFile(pstPath, FileAccess.Read);
        try
        {
            ValidateStore(pst);
            var result = new List<PstItemFolder>();
            var walk = new FolderWalk(null);
            uint? bin = Optional(() => PSTNode.GetPSTNode(pst, new NodeID(0x21)).PC.GetBytesProperty((PropertyID)0x35E3), "", null) is { Length: 24 } id ? BitConverter.ToUInt32(id, 20) : null;
            PSTFolder root = pst.TopOfPersonalFolders;
            Add(root, [TopName], false);
            foreach (PSTFolder child in walk.Children(root, [])) Walk(child, [], false);
            foreach (PSTFolder beside in OutsideFolders(pst, null)) if (walk.IsNew(beside)) Walk(beside, [], false);
            return result;

            void Walk(PSTFolder folder, IReadOnlyList<string> above, bool deleted)
            {
                token.ThrowIfCancellationRequested();
                string[] path = [.. above, FolderName(folder)];
                deleted |= folder.NodeID.Value == bin;
                Add(folder, path, deleted);
                foreach (PSTFolder child in walk.Children(folder, path)) Walk(child, path, deleted);
            }

            void Add(PSTFolder folder, IReadOnlyList<string> path, bool deleted)
            {
                var kinds = new int[4];
                HashSet<int> contacts = [], calendar = [];
                int? rows = RowCount(folder, null);
                for (int i = 0; i < (rows ?? 0); i++)
                {
                    ItemKind kind = KindAt(folder, i);
                    kinds[(int)kind]++;
                    if (kind == ItemKind.Contact) contacts.Add(i);
                    else if (kind != ItemKind.None) calendar.Add(i);
                }
                if (contacts.Count + calendar.Count > 0) result.Add(new(folder.NodeID.Value, path, kinds[(int)ItemKind.Contact], kinds[(int)ItemKind.Appointment], kinds[(int)ItemKind.Task]) { Deleted = deleted, ContactRows = contacts, CalendarRows = calendar });
                else if (rows == 0 && EmptyKind(folder, path) is not ItemKind.None and var kind) result.Add(new(folder.NodeID.Value, path, 0, 0, 0) { Deleted = deleted, Empty = kind });
            }
        }
        finally { pst.CloseFile(); }
    }

    /// <summary>None for a folder that is no contacts, calendar or tasks folder of the user, or that cannot be read. Programs have hidden ones, and some with a longer class.</summary>
    private static ItemKind EmptyKind(PSTFolder folder, IReadOnlyList<string> path)
    {
        ItemKind kind = ContainerClass(folder)?.ToUpperInvariant() switch { "IPF.CONTACT" => ItemKind.Contact, "IPF.APPOINTMENT" => ItemKind.Appointment, "IPF.TASK" => ItemKind.Task, _ => ItemKind.None };
        if (kind == ItemKind.None || Optional(() => folder.PC.GetBooleanProperty((PropertyID)0x10F4), "", null) == true) return ItemKind.None;
        if (path.Count > 1) return kind;
        // The import makes this one for the colours of the tags.
        return path[0] == "Calendar" && Optional(() => folder.AssociatedMessageCount == 1 && ReadColours(folder.GetAssociatedMessage(0)) is not null, "", null) ? ItemKind.None : kind;
    }

    // The list of the folder has the class too, and opening every mail for it would take as long as reading all mail.
    // Where the two differ, the one who reads the item reports it.
    private static ItemKind KindAt(PSTFolder folder, int row)
    {
        try { if (folder.GetContentsTable().GetStringProperty(row, PropertyID.PidTagMessageClass) is { Length: > 0 } listed) return KindOf(listed); }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { }
        try { return KindOf(folder.GetMessage(row).PC.GetStringProperty(PropertyID.PidTagMessageClass)); }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return ItemKind.None; }
    }
}
