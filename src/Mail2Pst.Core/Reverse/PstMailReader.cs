// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reporting;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse;

public sealed record PstFolderInfo(uint Id, IReadOnlyList<string> Path, int? Count)
{
    /// <summary>With groups.</summary>
    public int Contacts { get; init; }
    public int Appointments { get; init; }
    public int Tasks { get; init; }

    /// <summary>This folder and the ones it is in, from the top.</summary>
    internal IReadOnlyList<PlannedFolder> Nodes { get; init; } = [];
}

/// <summary>
/// Streams mail messages from a PST for the reverse (PST→Thunderbird) export — one message alive at a
/// time, so a large PST is never fully materialized. Based on the Integration.Tests PstReader.
/// Failure policy: damage costs only the part that is damaged, and is reported via onWarning or onSkipped.
/// Failures that are not damage (a failing disk, out of memory, cancellation; see
/// <see cref="MimeReconstructor.IsDamage"/>) and a fatal open/root-walk failure propagate.
/// </summary>
public static partial class PstMailReader
{
    /// <summary>IDs that this PST gave to properties known by name. Null when it does not use them.</summary>
    private sealed record NamedProperties(ushort? Keywords, ushort? Forwarded, FlagNames Flag, ushort? Reply, ushort? Draft, ushort? UnknownRead, ushort? Tags, ushort? Priority)
    {
        internal string? Store { get; init; }
        internal required Lazy<DirectoryAddresses> Directory { get; init; }
        internal ushort? MadeUpName { get; init; }
        internal ushort? Authors { get; init; }
        internal ushort? ReplyIsAuthors { get; init; }
        internal ushort? ReplyIsShortened { get; init; }
    }

    private sealed record FlagNames(PropertyID? Start, PropertyID? Due, PropertyID? Done, PropertyID? Text, PropertyID? Title,
        PropertyID? ReminderSet, PropertyID? Reminder, PropertyID? Signal, PropertyID? Place, PropertyID? PlaceWithin, PropertyID? Times);

    /// <summary>Lazy: the PST stays open while iterating. Attachment OpenRead must be called during iteration.</summary>
    public static IEnumerable<PstMailItem> EnumerateMessages(
        string pstPath, Action<string>? onWarning = null, Action<ExportSkip>? onSkipped = null,
        IReadOnlySet<uint>? selected = null, CancellationToken token = default) =>
        EnumerateMessages(pstPath, new(() => DirectoryAddresses.Of(pstPath, token)), onWarning, onSkipped, selected, token);

    internal static IEnumerable<PstMailItem> EnumerateMessages(
        string pstPath, Lazy<DirectoryAddresses> directory, Action<string>? onWarning, Action<ExportSkip>? onSkipped,
        IReadOnlySet<uint>? selected, CancellationToken token, IReadOnlyDictionary<uint, PstItemFolder>? items = null)
    {
        var pst = new PSTFile(pstPath, FileAccess.Read);            // fatal on failure -> propagate
        try
        {
            ValidateStore(pst);
            NamedProperties names = NamesOf(pst, directory, onWarning);
            var walk = new FolderWalk(onWarning);
            var total = new ExportTotal();
            foreach (var (child, rootName) in TopFolders(pst, walk, onWarning))
                foreach (PstMailItem item in EnumerateFolder(child, new List<string>(), names, onWarning, onSkipped, selected, walk, total, token, rootName, items))
                    yield return item;
        }
        finally { pst.CloseFile(); }
    }

    private static NamedProperties NamesOf(PSTFile pst, Lazy<DirectoryAddresses> directory, Action<string>? onWarning)
    {
        var names = new NamedProperties(
            Optional(() => PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, "Keywords"), "the list of category names", onWarning),
            Optional(() => PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, Writing.PstWriter.ForwardedMarker), "the forwarded marker", onWarning),
            new(Numeric(0x8104, PropertySetGuid.PSETID_Task), Numeric(0x8105, PropertySetGuid.PSETID_Task), Numeric(0x810F, PropertySetGuid.PSETID_Task),
                Numeric(0x8530, PropertySetGuid.PSETID_Common), Numeric(0x85A4, PropertySetGuid.PSETID_Common),
                Numeric(0x8503, PropertySetGuid.PSETID_Common), Numeric(0x8502, PropertySetGuid.PSETID_Common), Numeric(0x8560, PropertySetGuid.PSETID_Common),
                Numeric(0x85A0, PropertySetGuid.PSETID_Common), Numeric(0x85A1, PropertySetGuid.PSETID_Common),
                (PropertyID?)Optional(() => PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, FollowUpTime.PropertyName), "the times of the flags", onWarning)),
            Optional(() => PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, Writing.PstWriter.ReplyMarker), "the reply marker", onWarning),
            Optional(() => PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, Writing.PstWriter.DraftMarker), "the draft marker", onWarning),
            Optional(() => PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, Writing.PstWriter.UnknownReadMarker), "the read state marker", onWarning),
            Optional(() => PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, TagIdentity.PropertyName), "the tags of the mail", onWarning),
            Optional(() => PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, Writing.PstWriter.PriorityMarker), "the priority marker", onWarning))
        {
            Directory = directory,
            Store = StoreOf(pst),
            Authors = Optional(() => PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, Writing.AuthorsMark.PropertyName), "the mark of the authors", onWarning),
            ReplyIsAuthors = Optional(() => PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, Writing.AuthorsMark.ReplyName), "the mark of the replies", onWarning),
            ReplyIsShortened = Optional(() => PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, Writing.AuthorsMark.ShortenedName), "the mark of the replies", onWarning),
            MadeUpName = Optional(() => PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, Writing.AttachmentWriter.MadeUpName), "the marker of file names", onWarning),
        };
        return names;
        PropertyID? Numeric(int id, Guid set) =>
            Optional(() => pst.NameToIDMap.GetIDFromName(new PropertyName((PropertyLongID)id, set)), "the list of named properties", onWarning);
    }

    /// <summary>
    /// The STRUCTURE AUTHORITY for the reverse export: walks the whole tree from TopOfPersonalFolders and
    /// returns every mail folder's path INCLUDING empty ones (which <see cref="EnumerateMessages"/> never
    /// yields). Recurses THROUGH non-mail containers so their mail descendants are returned with their full
    /// path (the container itself is not a mail folder and is not returned; MboxTreePlanner synthesizes it as
    /// a structural parent). Reads no messages and does NOT modify the store. A fatal open/root-walk failure
    /// propagates; a corrupt child-walk is reported via <paramref name="onWarning"/> and that subtree stops.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<string>> EnumerateFolders(string pstPath, Action<string>? onWarning = null)
        => InspectFolders(pstPath, onWarning, countMessages: false).Select(f => f.Path).ToList();

    public static IReadOnlyList<PstFolderInfo> InspectFolders(string pstPath, Action<string>? onWarning = null,
        bool countMessages = true, CancellationToken token = default, IReadOnlyDictionary<uint, PstItemFolder>? items = null)
    {
        var pst = new PSTFile(pstPath, FileAccess.Read);          // fatal on failure -> propagate
        try
        {
            ValidateStore(pst);
            var result = new List<PstFolderInfo>();
            var walk = new FolderWalk(onWarning);
            foreach (var (child, rootName) in TopFolders(pst, walk, onWarning))
                CollectFolders(child, new List<string>(), [], result, onWarning, countMessages, walk, token, rootName, items);
            return result;
        }
        finally { pst.CloseFile(); }
    }

    /// <summary>
    /// The colours in Outlook's list of categories, by name. Outlook keeps the list as a hidden item in the calendar.
    /// Damaged folders are not reported here, because the export has done so already.
    /// </summary>
    internal static IReadOnlyDictionary<string, int> CategoryColours(string pstPath, Action<string>? onWarning, Dictionary<string, string>? originals = null, HashSet<string>? shared = null)
    {
        var colours = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var pst = new PSTFile(pstPath, FileAccess.Read);
        try
        {
            var walk = new FolderWalk(null);
            // Damage is let through only for the top level, when it has no path. By now all mail is written.
            string[] below = [TopName];
            var folders = new Queue<PSTFolder>(walk.Children(pst.TopOfPersonalFolders, below));
            while (folders.TryDequeue(out PSTFolder? folder))
            {
                foreach (PSTFolder child in walk.Children(folder, below)) folders.Enqueue(child);
                if (ContainerClass(folder)?.StartsWith("IPF.Appointment", StringComparison.OrdinalIgnoreCase) != true) continue;
                int count = Optional(() => folder.AssociatedMessageCount, "the colours of the categories", onWarning);
                for (int i = 0; i < count; i++)
                {
                    var here = Optional(() => ReadColours(folder.GetAssociatedMessage(i)), "the colours of the categories", onWarning);
                    if (here is null) continue;
                    // The calendar nearest to the top is Outlook's own.
                    var added = here.Where(c => colours.TryAdd(c.Key, c.Value)).ToDictionary(StringComparer.OrdinalIgnoreCase);
                    if (originals is null || added.Count == 0) continue;
                    string? stored = Optional(() => PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, OriginalColours.PropertyName) is { } id
                        ? folder.GetAssociatedMessage(i).PC.GetStringProperty((PropertyID)id) : null, "the colours of the categories", onWarning);
                    foreach (var (name, hex) in OriginalColours.Read(stored, added)) originals.TryAdd(name, hex);
                    shared?.UnionWith(OriginalColours.Shared(stored, added));
                }
            }
        }
        finally { pst.CloseFile(); }
        return colours;
    }

    private static IReadOnlyDictionary<string, int>? ReadColours(MessageObject item) =>
        string.Equals(item.PC.GetStringProperty(PropertyID.PidTagMessageClass), CategoryListFaiWriter.CategoryListMessageClass, StringComparison.OrdinalIgnoreCase) &&
        item.PC.GetBytesProperty(PropertyID.PidTagRoamingXmlStream) is { } xml ? CategoryListXml.ReadNameToColourIndex(Encoding.UTF8.GetString(xml), withoutColour: true) : null;

    /// <summary>The number that a PST gets by chance when it is made.</summary>
    internal static string? StoreOf(PSTFile pst) =>
        Optional(() => PSTNode.GetPSTNode(pst, new NodeID(0x21)).PC.GetBytesProperty(PropertyID.PidTagRecordKey), "the key of the file", null) is { Length: >= 16 } key &&
        key.AsSpan().ContainsAnyExcept((byte)0) ? Convert.ToHexString(key) : null;

    private static void ValidateStore(PSTFile pst)
    {
        if (pst.Header == null || pst.Header.wVerClient != (int)PSTHeader.ClientVersion.PersonalFolders)
            throw NoPst();
    }

    internal static Exception NoPst() => new InvalidDataException("ContinuMail cannot open this file. It can be an OST file, a PST from Outlook 2002 or older, or no PST at all. If Outlook can open the mailbox, export it there to a new PST file and choose that one.").Shown();

    /// <summary>What reports call the place above all folders, which has no name of its own.</summary>
    internal const string TopName = "(top of the PST)";

    // The IPM root can contain messages as well as folders. Give only those
    // messages a separate name, without adding a level to every existing path.
    private static IEnumerable<(PSTFolder Folder, string? RootName)> TopFolders(PSTFile pst, FolderWalk walk, Action<string>? warn)
    {
        var root = pst.TopOfPersonalFolders;
        var children = walk.Children(root, new List<string>());
        if (RowCount(root, warn) > 0)
        {
            string name = "Root Mail";
            int suffix = 2;
            while (children.Any(f => string.Equals(FolderName(f), name, StringComparison.OrdinalIgnoreCase)))
                name = $"Root Mail ({suffix++})";
            yield return (root, name);
        }
        foreach (var child in children) yield return (child, null);
        foreach (var beside in OutsideFolders(pst, warn))
        {
            if (!walk.IsNew(beside)) continue;
            warn?.Locate(FolderKey(beside), null, FolderName(beside));
            warn?.Report("folder-outside-outlook", $"Folder '{FolderName(beside)}' lies outside the folders that Outlook shows. It is exported too.", IssueOrigin.Notice);
            yield return (beside, null);
        }
    }

    /// <summary>
    /// The folders that no way leads to from the top folder that Outlook shows, if they or a folder in them hold something of the user.
    /// They stand beside the top folder, or damage took them out of the lists. Outlook and other programs keep folders of their own there. Those are no loss.
    /// </summary>
    internal static IReadOnlyList<PSTFolder> OutsideFolders(PSTFile pst, Action<string>? warn)
    {
        var shown = new HashSet<uint> { (uint)InternalNodeName.NID_ROOT_FOLDER };
        Visit(pst.TopOfPersonalFolders.NodeID.Value, null);
        var outside = new Dictionary<uint, uint>();
        foreach (var (id, parent) in pst.NodesOfType(NodeTypeName.NID_TYPE_NORMAL_FOLDER, Damaged))
            if (!shown.Contains(id)) outside.TryAdd(id, parent);
        var result = new List<PSTFolder>();
        // A folder in another of them comes with it. In a ring each is in another, so those are taken as they come.
        foreach (uint id in outside.Keys.Where(k => !outside.ContainsKey(outside[k])).Concat(outside.Keys).ToList())
        {
            if (shown.Contains(id)) continue;
            bool holds = false;
            PSTFolder? folder = Visit(id, f => holds |= HoldsSomething(f));
            if (holds && folder is not null) result.Add(folder);
        }
        return result;

        PSTFolder? Visit(uint first, Action<PSTFolder>? look)
        {
            PSTFolder? found = null;
            var waiting = new Stack<uint>([first]);
            while (waiting.TryPop(out uint id))
            {
                if (!shown.Add(id)) continue;
                try
                {
                    if (pst.GetNode(new NodeID(id)) is not { } node) continue;
                    var folder = new PSTFolder(node);
                    if (id == first) found = folder;
                    look?.Invoke(folder);
                    TableContext? table = folder.GetHierarchyTable();
                    for (int i = 0; i < (table?.RowCount ?? 0); i++)
                        if (new NodeID(table!.GetRowID(i)) is { nidType: NodeTypeName.NID_TYPE_NORMAL_FOLDER } child) waiting.Push(child.Value);
                }
                catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { }      // the walk reports it
            }
            return found;
        }

        void Damaged(Exception ex) =>
            warn?.ReadFailure(ex, "subfolders-unreadable", $"could not read the list of everything in the PST, so a lost folder may be missing ({ex.GetType().Name}).");
    }

    /// <summary>True as well if damage hides whether the item has it. That damage has a report of its own.</summary>
    private static bool HasPart(MessageObject item, uint id)
    {
        try { return item.SubnodeBTree?.GetLeafEntry(id) is not null; }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return true; }
    }

    /// <summary>The attachments that the mail holds, whether its list has them or not.</summary>
    private static int StoredFiles(MessageObject item) =>
        item.SubnodeBTree?.GetLeafBlocks().Sum(b => b.rgentries.Count(e => e.nid.nidType == NodeTypeName.NID_TYPE_ATTACHMENT)) ?? 0;

    private static bool HoldsSomething(PSTFolder folder)
    {
        if (HoldsMail(folder)) return true;
        for (int i = 0; i < (RowCount(folder, null) ?? 0); i++)
        {
            if (KindAt(folder, i) != ItemKind.None) return true;
            try { if (HasNoPlace(folder.GetMessage(i).PC.GetStringProperty(PropertyID.PidTagMessageClass))) return true; }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return true; }     // the walk reports it
        }
        return false;
    }

    // Opens subfolders one at a time, so an unreadable folder does not cost its neighbours. A damaged
    // hierarchy can also list a folder inside itself, which would otherwise never end.
    private sealed class FolderWalk(Action<string>? warn)
    {
        private const int MaxDepth = 256;
        private readonly HashSet<uint> _seen = new();

        /// <summary>False for a folder that the PST also lists elsewhere.</summary>
        public bool IsNew(PSTFolder folder) => _seen.Add(folder.NodeID.Value);

        public List<PSTFolder> Children(PSTFolder folder, IReadOnlyList<string> path)
        {
            _seen.Add(folder.NodeID.Value);
            string where = path.Count == 0 ? "the top level" : $"'{FolderPathDisplay.Join(path)}'";
            var result = new List<PSTFolder>();
            TableContext? table;
            int rows;
            try
            {
                table = folder.GetHierarchyTable();
                rows = table?.RowCount ?? 0;
            }
            catch (Exception ex) when (path.Count > 0 && MimeReconstructor.IsDamage(ex))
            {
                warn?.ReadFailure(ex, "subfolders-unreadable", $"could not read subfolders of {where}: {ex.GetType().Name}: {ex.Message}");
                return result;
            }
            if (rows > 0 && path.Count >= MaxDepth)
            {
                warn?.Report("folder-depth-limit", $"Skipped the subfolders of {where}: nested more than {MaxDepth} levels deep.");
                return result;
            }
            for (int i = 0; i < rows; i++)
            {
                try
                {
                    var id = new NodeID(table!.GetRowID(i));
                    if (id.nidType != NodeTypeName.NID_TYPE_NORMAL_FOLDER) continue;
                    if (!_seen.Add(id.Value))
                    {
                        warn?.Report("duplicate-folder-skipped", $"Skipped a folder in {where}: the PST lists it more than once.");
                        continue;
                    }
                    result.Add(Open(folder.File, id));
                }
                catch (Exception ex) when (MimeReconstructor.IsDamage(ex))
                {
                    warn?.ReadFailure(ex, "folder-unreadable", $"Skipped unreadable folder {i + 1} in {where} and everything in it ({ex.GetType().Name}).");
                }
            }
            return result;
        }

        private PSTFolder Open(PSTFile file, NodeID id)
        {
            PSTNode node = file.GetNode(id) ?? throw new InvalidDataException("missing folder node");
            // Without its property list the folder itself is unreadable. Its class and name are optional.
            node.PC.GetRecordByPropertyID(PropertyID.PidTagContainerClass);
            PSTFolder folder;
            try { folder = PSTFolder.GetFolder(node); }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex))
            {
                folder = new PSTFolder(node);
                warn?.ReadFailure(ex, "folder-type-unreadable", $"Folder '{FolderName(folder)}' has an unreadable folder type. Its emails are still exported.");
            }
            try { _ = folder.DisplayName; }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { warn?.ReadFailure(ex, "folder-name-unreadable", $"A folder has an unreadable name. Using '{FolderName(folder)}'."); }
            return folder;
        }
    }

    private static string FolderName(PSTFolder folder)
    {
        try { return folder.DisplayName; }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return $"Folder {folder.NodeID.Value}"; }
    }

    private static string? ContainerClass(PSTFolder folder) =>
        Optional(() => folder.PC.GetStringProperty(PropertyID.PidTagContainerClass), "", null);

    private static int? RowCount(PSTFolder folder, Action<string>? warn)
    {
        try { return folder.GetContentsTable()?.RowCount ?? 0; }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex))
        {
            warn?.ReadFailure(ex, "folder-count-unreadable", $"Cannot read contents count for '{FolderName(folder)}' ({ex.GetType().Name}).");
            return null;
        }
    }

    /// <summary>How many items of the folder become contacts, appointments or tasks.</summary>
    private static int Taken(PSTFolder folder, IReadOnlyDictionary<uint, PstItemFolder>? items) =>
        items?.GetValueOrDefault(folder.NodeID.Value) is { } own ? own.ContactRows.Count + own.CalendarRows.Count : 0;

    /// <summary>The user may keep an export in which only these are missing.</summary>
    internal const string NotesLeftOut = "notes-left-out";

    /// <summary>A note or a journal entry. Thunderbird has nothing like them.</summary>
    private static bool HasNoPlace(string? messageClass) => messageClass is not null && (IsClass(messageClass, "IPM.StickyNote") || IsClass(messageClass, "IPM.Activity"));

    /// <summary>Says what a folder without mail has beside contacts, appointments and tasks. An item that cannot be read is not taken for a note.</summary>
    private static void ReportOthers(PSTFolder folder, IReadOnlyList<string> path, Action<string>? onWarning, IReadOnlyDictionary<uint, PstItemFolder>? items)
    {
        PstItemFolder? own = items?.GetValueOrDefault(folder.NodeID.Value);
        int rows = RowCount(folder, onWarning) ?? 0, notes = 0, others = 0;
        for (int i = 0; i < rows; i++)
        {
            if (own?.Holds(i) == true) continue;
            string? kind = null;
            try { kind = folder.GetMessage(i).PC.GetStringProperty(PropertyID.PidTagMessageClass); }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { }
            if (HasNoPlace(kind)) notes++;
            else others++;
        }
        if (notes > 0) onWarning?.Report(NotesLeftOut, $"Folder '{FolderPathDisplay.Join(path)}' has {notes} note(s) or journal entries. Thunderbird has no place for them.", IssueOrigin.Unsupported, notes);
        if (others > 0) onWarning?.Report("non-mail-folder-excluded", $"Folder '{FolderPathDisplay.Join(path)}' is not a mail folder. Skipping {others} item(s).");
    }

    private static bool CanContainMail(PSTFolder folder, string? rootName)
    {
        if (rootName != null || folder is MailFolder) return true;
        var type = ContainerClass(folder);
        if (string.IsNullOrWhiteSpace(type)) return RowCount(folder, null) > 0;
        return IsImapFolder(folder) || type.Equals("IPF.Note", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("IPF.Note.", StringComparison.OrdinalIgnoreCase) || HoldsMail(folder);
    }

    /// <summary>Mail can be moved to a folder of any type, such as the contacts.</summary>
    internal static bool HoldsMail(PSTFolder folder)
    {
        try
        {
            TableContext? items = folder.GetContentsTable();
            for (int i = 0; i < (items?.RowCount ?? 0); i++)
            {
                try { if (items!.GetStringProperty(i, PropertyID.PidTagMessageClass) is { Length: > 0 } type && !IsUnsupportedClass(type, false)) return true; }
                catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { }      // the folder is reported as left out
            }
        }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { }
        return false;
    }

    // The import puts its folders for contacts, calendars and tasks into a folder for mail with one of these names. Thunderbird had none.
    private static bool IsMadeByTheImport(PSTFolder folder, IReadOnlyList<string> path, List<PSTFolder> children) =>
        path.Count == 1 && path[0] switch { "Contacts" => "IPF.Contact", "Calendars" => "IPF.Appointment", "Tasks" => "IPF.Task", _ => null } is { } type &&
        children.Count > 0 && RowCount(folder, null) == 0 && ContainerClass(folder) == "IPF.Note" && children.TrueForAll(c => ContainerClass(c) == type);

    // Outlook's IMAP accounts can store their mail folders under this class.
    private static bool IsImapFolder(PSTFolder folder) =>
        string.Equals(ContainerClass(folder), "IPF.Imap", StringComparison.OrdinalIgnoreCase);

    private static void CollectFolders(
        PSTFolder folder, List<string> parentPath, IReadOnlyList<PlannedFolder> above, List<PstFolderInfo> acc, Action<string>? onWarning,
        bool countMessages, FolderWalk walk, CancellationToken token, string? rootName = null, IReadOnlyDictionary<uint, PstItemFolder>? items = null)
    {
        token.ThrowIfCancellationRequested();
        var path = new List<string>(parentPath) { rootName ?? FolderName(folder) };
        IReadOnlyList<PlannedFolder> nodes = [.. above, new(folder.NodeID.Value, above.Count == 0 ? null : above[^1].NodeId, path[^1], rootName != null)];
        onWarning?.Locate(FolderKey(folder), null, FolderPathDisplay.Join(path));
        List<PSTFolder> children = rootName is null ? walk.Children(folder, path) : [];
        if (IsMadeByTheImport(folder, path, children)) { }
        else if (CanContainMail(folder, rootName))
        {
            int? count = countMessages ? RowCount(folder, onWarning) : null;
            if (count.HasValue) CheckCachedCount(folder, count.Value, onWarning);
            if (count > 0) count -= Taken(folder, items);
            acc.Add(new PstFolderInfo(folder.NodeID.Value, path, count) { Nodes = nodes });
        }
        else if (countMessages) ReportOthers(folder, path, onWarning, items);
        foreach (PSTFolder c in children)
            CollectFolders(c, path, nodes, acc, onWarning, countMessages, walk, token, null, items);
    }

    /// <summary>
    /// Reports a per-message read failure. When <paramref name="onSkipped"/> is supplied (the export runner),
    /// records a STRUCTURED skip ONLY — it is NOT also emitted as a warning, so a skip is not double-counted.
    /// When <paramref name="onSkipped"/> is null (legacy 2-arg callers such as ReadAllForTests), the
    /// human-readable warning is emitted instead. Reason carries the exception type name + message.
    /// </summary>
    internal static void ReportMessageReadFailure(
        IReadOnlyList<string> path, int index, Exception ex, Action<string>? onWarning, Action<ExportSkip>? onSkipped,
        string code = "message-unreadable")
    {
        string display = string.Join(" / ", path);
        string reason = $"{ex.GetType().Name}: {ex.Message}";
        if (onSkipped is not null)
            onSkipped.ReadFailure(ex, code, new ExportSkip(display, index, reason));
        else
            onWarning?.ReadFailure(ex, code, $"skipped message {index} in '{display}': {reason}");
    }

    private static bool IsClass(string value, string type) =>
        value.Equals(type, StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith(type + ".", StringComparison.OrdinalIgnoreCase);

    private static bool IsNonMailClass(string value) =>
        IsClass(value, "IPM.Contact") || IsClass(value, "IPM.Appointment") ||
        IsClass(value, "IPM.Task") || IsClass(value, "IPM.DistList") ||
        IsClass(value, "IPM.StickyNote") || IsClass(value, "IPM.Activity");

    // A mail folder keeps everything except known non-mail items. Elsewhere only mail
    // classes are kept: notes, meeting messages, posts and delivery reports.
    internal static bool IsUnsupportedClass(string value, bool mailFolder) =>
        IsNonMailClass(value) || (!mailFolder && !IsClass(value, "IPM.Note") &&
        !IsClass(value, "IPM.Schedule") && !IsClass(value, "IPM.Post") && !IsClass(value, "REPORT"));

    private static void CheckCachedCount(PSTFolder folder, int rows, Action<string>? warn)
    {
        if (warn == null) return;
        int? cached;
        try { cached = folder.PC.GetInt32Property(PropertyID.PidTagContentCount); }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { cached = null; }
        // More promised than listed can mean lost messages. Nothing here proves the count is merely old.
        if (cached > rows)
            warn.Report("folder-count-mismatch", $"Folder '{FolderName(folder)}' says it holds {cached} messages but lists {rows}. Some may be missing.");
        else if (cached != rows)
            warn.Report("folder-count-recovered", $"Folder '{FolderName(folder)}' has a missing or stale message count. Using {rows} contents rows.", IssueOrigin.Notice);
    }

    private static string FolderKey(PSTFolder folder) =>
        folder.NodeID.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static IEnumerable<PstMailItem> EnumerateFolder(
        PSTFolder folder, List<string> parentPath, NamedProperties names, Action<string>? onWarning,
        Action<ExportSkip>? onSkipped, IReadOnlySet<uint>? selected, FolderWalk walk, ExportTotal total,
        CancellationToken token, string? rootName = null, IReadOnlyDictionary<uint, PstItemFolder>? items = null)
    {
        token.ThrowIfCancellationRequested();
        var path = new List<string>(parentPath) { rootName ?? FolderName(folder) };

        string folderKey = FolderKey(folder);
        onWarning?.Locate(folderKey, null, FolderPathDisplay.Join(path));
        bool mail = CanContainMail(folder, rootName);
        if (mail && (selected == null || selected.Contains(folder.NodeID.Value)))
        {
            int? rows = RowCount(folder, onWarning);
            if (rows.HasValue) CheckCachedCount(folder, rows.Value, onWarning);
            int count = rows ?? 0;
            var mf = folder as MailFolder ?? new MailFolder(folder);
            bool mailFolder = rootName == null && (folder is MailFolder || IsImapFolder(folder));
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (items?.GetValueOrDefault(folder.NodeID.Value)?.Holds(i) == true) continue;
                onWarning?.Locate(folderKey, i);
                PstMailMessage? msg = null;
                var budget = new ReadBudget(folder.File.BaseStream.Length, total, onWarning, token);
                try
                {
                    var note = mf.GetNote(i);
                    StoredText.Prepare(note, mf);
                    if (Optional(() => note.MessageClass, "", null) is { Length: > 0 } cls &&
                        IsUnsupportedClass(cls, mailFolder))
                    {
                        if (HasNoPlace(cls)) onSkipped?.Report(NotesLeftOut, new ExportSkip(string.Join(" / ", path), i, "Thunderbird has no place for this item."), IssueOrigin.Unsupported);
                        if (!HasNoPlace(cls) || onSkipped is null)
                            ReportMessageReadFailure(path, i, new InvalidDataException("Unsupported item class in a mixed folder."),
                                onWarning, onSkipped, "item-class-unsupported");
                        continue;
                    }
                    msg = ReadNote(note, mf, names, budget.Warnings.Add, budget);
                }
                catch (Exception ex) when (MimeReconstructor.IsDamage(ex))   // bad message: structured skip or legacy warn
                {
                    ReportMessageReadFailure(path, i, ex, onWarning, onSkipped);
                }
                if (msg is not null)
                    yield return new PstMailItem(path, msg, folder.NodeID.Value);                  // yield OUTSIDE the try/catch
                budget.Warnings.Finish();
            }
        }
        // Also with a selection: the preview offers only mail folders, so the user did not leave these out.
        else if (!mail) ReportOthers(folder, path, onWarning, items);
        onWarning?.Locate(null, null);
        if (rootName != null) yield break;

        foreach (PSTFolder c in walk.Children(folder, path))
            foreach (PstMailItem item in EnumerateFolder(c, path, names, onWarning, onSkipped, selected, walk, total, token, null, items))
                yield return item;
    }

    private static DateTimeOffset? ReadDeliveryTime(MessageObject note, Action<string>? warn)
    {
        try
        {
            // GetDateTimeProperty decodes FILETIME in UTC.
            return note.PC.GetDateTimeProperty(PropertyID.PidTagMessageDeliveryTime);
        }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex))
        {
            warn?.ReadFailure(ex, "delivery-time-invalid", "Invalid PST delivery time. Ignoring the delivery property.");
            return null;
        }
    }

    private static int? ReadMessageCodepage(MessageObject note, MailFolder folder, Action<string>? warn)
    {
        // PR_MESSAGE_CODEPAGE is separate from the HTML body's Internet code page.
        const PropertyID codepage = (PropertyID)0x3FFD;
        try
        {
            int? page = note.PC.GetInt32Property(codepage);
            return page == 0 ? folder.PC.GetInt32Property(codepage) : page;
        }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex))
        {
            warn?.Report("message-codepage-invalid", "Unexpected message code page property type.");
            return null;
        }
    }

    internal static byte[]? EntryId(TableContext recipients, int row) =>
        recipients.ContainsPropertyColumn(PropertyID.PidTagEntryId, PropertyTypeName.PtypBinary) ? recipients.GetBytesProperty(row, PropertyID.PidTagEntryId) : null;

    internal static byte[]? SearchKey(TableContext recipients, int row) =>
        recipients.ContainsPropertyColumn((PropertyID)0x300B, PropertyTypeName.PtypBinary) ? recipients.GetBytesProperty(row, (PropertyID)0x300B) : null;

    private static byte[]? ReadReplyEntries(MessageObject note, Action<string>? warn)
    {
        try { return note.PC.GetBytesProperty((PropertyID)0x004F); }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex))
        {
            warn?.Report("reply-entries-invalid", "Unexpected Reply-To property type. Checking transport headers.");
            return null;
        }
    }

    internal static bool IsMailbox([NotNullWhen(true)] string? address) =>
        address is not null && address.Contains('@') && !address.StartsWith("/o=", StringComparison.OrdinalIgnoreCase) &&
        MimeKit.MailboxAddress.TryParse(address, out var parsed) && parsed.Address == address;

    /// <summary>The place of a person in the directory of Exchange.</summary>
    internal static bool IsDirectoryName(string? address) => address?.StartsWith("/o=", StringComparison.OrdinalIgnoreCase) == true;

    // Mail from the system itself, such as MAILER-DAEMON or root, has no domain.
    internal static bool IsAddress([NotNullWhen(true)] string? address) => IsMailbox(address) || IsLocalName(address);

    internal static bool IsLocalName([NotNullWhen(true)] string? address) =>
        address is not null && System.Text.RegularExpressions.Regex.IsMatch(address, @"^[A-Za-z0-9!#$%&'*+=?^_`{|}~.-]+\z");

    // Under another address type the same text is a directory name or a fax number. "EX:NAME" is how MAPI writes both together.
    private static string? WithType(string? address, string? type) =>
        IsLocalName(address) && !string.IsNullOrWhiteSpace(type) && !type.Equals("SMTP", StringComparison.OrdinalIgnoreCase)
            ? $"{type}:{address}" : address;

    /// <summary>TEST ONLY. Materializes all folders/messages (attachment bytes still lazy via OpenRead,
    /// which must be read during the underlying enumeration — so tests that assert attachment payload
    /// should use EnumerateMessages directly, not this helper).</summary>
    public static IReadOnlyList<PstMailFolder> ReadAllForTests(string pstPath, Action<string>? onWarning = null)
    {
        var byKey = new Dictionary<string, (List<string> Path, List<PstMailMessage> Msgs)>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (PstMailItem item in EnumerateMessages(pstPath, onWarning))
        {
            string key = FolderPathKey.Join(item.FolderPath);
            if (!byKey.TryGetValue(key, out var entry))
            {
                entry = (new List<string>(item.FolderPath), new List<PstMailMessage>());
                byKey[key] = entry; order.Add(key);
            }
            entry.Msgs.Add(item.Message);
        }
        var result = new List<PstMailFolder>();
        foreach (string k in order) result.Add(new PstMailFolder(byKey[k].Path, byKey[k].Msgs));
        return result;
    }
}
