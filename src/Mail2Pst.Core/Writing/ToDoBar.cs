// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using PSTFileFormat;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// What Outlook 16 writes when "Display reminders and tasks from this folder in the To-Do Bar" is ticked for a PST. Without
/// it no reminder of an opened PST rings, and nothing in it is in the To-Do List. It is a setting on the top folder and three
/// search folders with their rows. The criteria are those of [MS-OXOSFLD] 3.1.4.1, in the bytes that Outlook gave them.
/// </summary>
internal static class ToDoBar
{
    private const uint Root = 0x122, Top = 0x8022, Store = 0x21, DefaultSearch = 0x2223;
    private const uint ManagementQueue = 0x1E1, SearchQueue = 0xEC1, ActiveSearches = 0x201, SearchedFolders = 0x261;
    private const PropertyID Settings = PropertyID.PidTagExtendedFolderFlags, RemindersOfStore = (PropertyID)0x36D5, OthersOfStore = (PropertyID)0x36D9;
    private const PropertyID DeletedItemsOfStore = (PropertyID)0x35E3;
    private static readonly byte[] Ticked = [1, 4, 0, 0, 0x10, 0];

    private const uint Class = 0x001A001F, Flags = 0x0E070003, FlagStatus = 0x10900003, FlagIcon = 0x10950003, ToDoItem = 0x0E2B0003,
        ParentEntry = 0x0E090102, SwappedStore = 0x0E2C0102;

    // ---- the criteria ----------------------------------------------------------------------------------

    private enum Kind : uint { And = 0, Or = 1, Not = 2, Content = 3, Property = 4, Bits = 6, Exists = 8 }
    private const uint Prefix = 2, IgnoreCase = 0x10000, Greater = 2, Equal = 4, Different = 5, Clear = 0, Set = 1;
    private sealed record Term(Kind Kind, uint How, uint Tag, object? Value, params Term[] Parts);

    private static Term And(params Term[] parts) => new(Kind.And, 0, 0, null, parts);
    private static Term Or(params Term[] parts) => new(Kind.Or, 0, 0, null, parts);
    private static Term Not(Term part) => new(Kind.Not, 0, 0, null, part);
    private static Term Exists(uint tag) => new(Kind.Exists, 0, tag, null);
    private static Term Is(uint tag, uint how, object value) => new(Kind.Property, how, tag, value);
    private static Term Bits(uint tag, uint how, int mask) => new(Kind.Bits, how, tag, mask);
    private static Term OfClass(uint how, string value) => new(Kind.Content, how, Class, value);

    /// <param name="Setting">PidTagExtendedFolderFlags of the search folder.</param>
    private sealed record Search(string Name, string Class, byte[] Setting, Term Criteria);

    /// <param name="named">The tag of a named property in this file. 0 when the file does not have it, so no item does.</param>
    private static Search[] Searches(byte[] deletedItems, Func<int, Guid, uint, uint> named)
    {
        uint reminderSet = named(0x8503, PropertySetGuid.PSETID_Common, 0xB), recurring = named(0x8223, PropertySetGuid.PSETID_Appointment, 0xB),
            taskStatus = named(0x8101, PropertySetGuid.PSETID_Task, 3), accepted = named(0x8108, PropertySetGuid.PSETID_Task, 0xB), state = named(0x8113, PropertySetGuid.PSETID_Task, 3);
        Term notDeleted = And(Is(ParentEntry, Different, deletedItems));
        return
        [
            new("Reminders", "Outlook.Reminder", [1, 4, 0, 0, 0, 1], And(notDeleted, And(
                Not(And(Exists(Class), OfClass(Prefix, "IPM.Schedule"))),
                Bits(Flags, Clear, 4),
                Or(Is(reminderSet, Equal, true), And(Exists(recurring), Is(recurring, Equal, true)))))),
            new("To-Do Search", "IPF.Task", [1, 4, 0, 0, 0x40, 0, 5, 4, 0, 0, 0x0C, 0], And(
                And(Not(OfClass(Prefix | IgnoreCase, "IPM.Appointment")), Not(OfClass(Prefix | IgnoreCase, "IPM.Activity")), Not(OfClass(Prefix | IgnoreCase, "IPM.StickyNote"))),
                And(notDeleted, Or(
                    Or(
                        And(Or(Not(Exists(FlagIcon)), Is(FlagIcon, Equal, 0)), Exists(FlagStatus), Is(FlagStatus, Equal, 1)),
                        And(Is(taskStatus, Equal, 2), Exists(taskStatus))),
                    And(Exists(ToDoItem), Bits(ToDoItem, Set, 1)),
                    And(Exists(FlagIcon), Is(FlagIcon, Greater, 0)),
                    And(Not(And(Is(accepted, Different, true), Is(state, Equal, 2))), Or(OfClass(Prefix | IgnoreCase, "IPM.Task."), OfClass(IgnoreCase, "IPM.Task"))))))),
            new("Tracked Mail Processing", "IPF.Note", [1, 4, 0, 0, 0x40, 0], And(notDeleted, And(Exists(SwappedStore), Bits(Flags, Clear, 0xC)))),
        ];
    }

    /// <summary>Whether something in this result is still to come: a reminder that is on, or what is not finished.</summary>
    private static bool IsOpen(int search, PropertyContext pc, Func<int, Guid, uint, uint> named) => search switch
    {
        0 => Value(pc, named(0x8503, PropertySetGuid.PSETID_Common, 0xB), []) is true,
        1 => Value(pc, FlagStatus, []) is not 1 && Value(pc, named(0x8101, PropertySetGuid.PSETID_Task, 3), []) is not 2,
        _ => false,
    };

    private static object? Value(PropertyContext pc, uint tag, byte[] parent) => tag == ParentEntry ? parent : tag == 0 ? null : (tag & 0xFFFF) switch
    {
        3 => pc.GetInt32Property((PropertyID)(tag >> 16)),
        0xB => pc.GetBooleanProperty((PropertyID)(tag >> 16)),
        0x1F => pc.GetStringProperty((PropertyID)(tag >> 16)),
        _ => pc.GetRecordByPropertyID((PropertyID)(tag >> 16)),
    };

    // A comparison with a value that is not there is never true.
    private static bool Matches(Term term, PropertyContext pc, byte[] parent)
    {
        if (term.Kind == Kind.And) return term.Parts.All(p => Matches(p, pc, parent));
        if (term.Kind == Kind.Or) return term.Parts.Any(p => Matches(p, pc, parent));
        if (term.Kind == Kind.Not) return !Matches(term.Parts[0], pc, parent);
        if (Value(pc, term.Tag, parent) is not { } value) return false;
        return term.Kind switch
        {
            Kind.Exists => true,
            Kind.Bits => ((int)value & (int)term.Value!) != 0 == (term.How == Set),
            Kind.Content => (term.How & IgnoreCase) != 0 ? Text(StringComparison.OrdinalIgnoreCase) : Text(StringComparison.Ordinal),
            _ => term.How == Greater ? (int)value > (int)term.Value! : (value is byte[] a ? a.AsSpan().SequenceEqual((byte[])term.Value!) : value.Equals(term.Value)) == (term.How == Equal),
        };
        bool Text(StringComparison how) => (term.How & Prefix) != 0 ? ((string)value).StartsWith((string)term.Value!, how) : ((string)value).Equals((string)term.Value!, how);
    }

    /// <summary>The form of the criteria in a file: 16 bytes for each term, with places instead of pointers. The values to compare with are properties beside it.</summary>
    private static (byte[] Terms, List<object> Values) Serialize(Term criteria)
    {
        var terms = new List<uint>([0, 0, 0, 0]);
        var values = new List<object>();
        Place(criteria, 0);
        return (terms.SelectMany(BitConverter.GetBytes).ToArray(), values);

        void Place(Term term, int at)
        {
            terms[at] = (uint)term.Kind;
            if (term.Parts.Length > 0)
            {
                int first = terms.Count;
                terms.AddRange(new uint[4 * term.Parts.Length]);
                terms[at + 1] = term.Kind == Kind.Not ? 0 : (uint)term.Parts.Length;
                terms[at + 2] = 4 * (uint)first;
                for (int i = 0; i < term.Parts.Length; i++) Place(term.Parts[i], first + 4 * i);
                return;
            }
            (terms[at + 1], terms[at + 2]) = (term.How, term.Tag);
            if (term.Kind == Kind.Exists) return;
            terms[at + 3] = term.Kind == Kind.Bits ? (uint)(int)term.Value! : term.Tag;
            if (term.Kind != Kind.Bits) values.Add(term.Value!);
        }
    }

    // ---- what the file has to hold ---------------------------------------------------------------------

    /// <param name="Parent">The folder that the item is in.</param>
    internal readonly record struct Item(uint Parent, uint Id);

    /// <summary>What an item that was looked at belongs to.</summary>
    internal readonly record struct Hit(Item Item, int Search, bool Open, bool Unread);

    /// <summary>Tells for every item of one file in which of the three folders it belongs.</summary>
    internal sealed class Judge(PSTFile file)
    {
        private readonly byte[] _store = StoreKey(file);
        private readonly Search[] _searches = Searches(DeletedItems(file), Known(file));
        internal List<Hit> Hits { get; } = [];

        internal void Look(uint folder, uint id, PropertyContext pc)
        {
            byte[] parent = EntryId(_store, folder);
            for (int i = 0; i < _searches.Length; i++)
                if (Matches(_searches[i].Criteria, pc, parent)) Hits.Add(new(new(folder, id), i, IsOpen(i, pc, Known(file)), (pc.GetInt32Property(PropertyID.PidTagMessageFlags) & 1) == 0));
        }
    }

    private static Func<int, Guid, uint, uint> Known(PSTFile file) => (id, set, type) => file.NameToIDMap.GetIDFromName(new PropertyName((PropertyLongID)id, set)) is { } known ? (uint)known << 16 | type : 0;
    private static Func<int, Guid, uint, uint> Made(PSTFile file) => (id, set, type) => (uint)file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, set)) << 16 | type;

    private static byte[] StoreKey(PSTFile file) => file.GetNode(Store).PC.GetBytesProperty(PropertyID.PidTagRecordKey);
    private static byte[] DeletedItems(PSTFile file) => file.GetNode(Store).PC.GetBytesProperty(DeletedItemsOfStore);
    private static byte[] EntryId(byte[] store, uint node) => [0, 0, 0, 0, .. store, .. BitConverter.GetBytes(node)];

    private static Dictionary<PropertyID, object> OfFolder(Search search, int rows, int unread)
    {
        var values = new Dictionary<PropertyID, object>
        {
            [PropertyID.PidTagDisplayName] = search.Name, [PropertyID.PidTagComment] = "", [PropertyID.PidTagContentCount] = rows, [PropertyID.PidTagContentUnreadCount] = unread,
            [PropertyID.PidTagSubfolders] = false, [PropertyID.PidTagContainerClass] = search.Class, [Settings] = search.Setting,
        };
        if (rows > 0) (values[PropertyID.PidTagPstHiddenCount], values[PropertyID.PidTagPstHiddenUnread]) = (0, 0);     // hidden items in it, as Outlook counts them
        return values;
    }

    /// <param name="folders">All that are searched, the top one first.</param>
    private static Dictionary<PropertyID, object> OfCriteria(Search search, IEnumerable<uint> folders)
    {
        var (terms, constants) = Serialize(search.Criteria);
        var values = new Dictionary<PropertyID, object>
        {
            [(PropertyID)0x6608] = terms, [(PropertyID)0x6609] = Numbers([Top]), [(PropertyID)0x660A] = Numbers(folders),
            [(PropertyID)0x660B] = 5, [(PropertyID)0x660C] = (0x8001 + constants.Count) << 16,
        };
        for (int i = 0; i < constants.Count; i++) values[(PropertyID)(0x8001 + i)] = constants[i];
        return values;
    }

    private static byte[] Others(byte[] store, uint toDo, uint tracked) =>
        [4, 0x80, 0x1C, 0, 1, 0, 0x18, 0, .. EntryId(store, toDo), 2, 0x80, 0x1C, 0, 1, 0, 0x18, 0, .. EntryId(store, tracked), 0, 0, 0, 0];

    private static byte[] Numbers(IEnumerable<uint> nodes) => nodes.SelectMany(BitConverter.GetBytes).ToArray();

    // In the order in which Outlook goes through them: the last folder first, each with all that is in it.
    private static List<uint> Folders(PSTFile file)
    {
        var found = new List<uint>();
        var todo = new Stack<uint>([Top]);
        while (todo.TryPop(out uint folder))
        {
            found.Add(folder);
            foreach (PSTFolder child in file.GetFolder(folder).GetChildFolders()) todo.Push(child.NodeID.Value);
        }
        return found;
    }

    private static uint Beside(uint search, NodeTypeName type) => new NodeID(type, search >> 5).Value;

    // ---- writing ---------------------------------------------------------------------------------------

    /// <summary>Call this last, when every folder and item of the file is saved.</summary>
    /// <param name="items">Those that can belong to one of the folders, in the order in which they were written.</param>
    /// <returns>False when the file has nothing to remind of and nothing to do. Then it stays as it is.</returns>
    internal static bool Write(PSTFile file, PSTFolder top, IEnumerable<Item> items)
    {
        var judge = new Judge(file);
        foreach (Item item in items) judge.Look(item.Parent, item.Id, file.GetMessage(new NodeID(item.Id)).PC);
        if (!judge.Hits.Exists(h => h.Open)) return false;

        byte[] store = StoreKey(file);
        List<uint> folders = Folders(file);
        var hits = judge.Hits.ToLookup(h => (h.Search, h.Item.Parent), h => h.Item);
        var made = new List<uint>();
        TableContext list = file.RootFolder.GetHierarchyTable();
        foreach (var (search, number) in Searches(DeletedItems(file), Made(file)).Select((s, i) => (s, i)))
        {
            NodeID id = file.Header.AllocateNextNodeID(NodeTypeName.NID_TYPE_SEARCH_FOLDER);
            made.Add(id.Value);
            foreach (NodeTypeName type in new[] { NodeTypeName.NID_TYPE_SEARCH_UPDATE_QUEUE, NodeTypeName.NID_TYPE_SEARCH_CRITERIA_OBJECT, NodeTypeName.NID_TYPE_SEARCH_CONTENTS_TABLE })
                file.Header.EnsureNodeIndexAtLeast(type, id.nidIndex);

            var rows = folders.SelectMany(f => hits[(number, f)]).ToList();
            Dictionary<PropertyID, object> values = OfFolder(search, rows.Count, judge.Hits.Count(h => h.Search == number && h.Unread));
            Insert(id, values, new NodeID(Root));
            file.NodeBTree.InsertNodeEntry(new NodeID(Beside(id.Value, NodeTypeName.NID_TYPE_SEARCH_UPDATE_QUEUE)), null, null, new NodeID(0));
            Insert(new NodeID(Beside(id.Value, NodeTypeName.NID_TYPE_SEARCH_CRITERIA_OBJECT)), OfCriteria(search, folders), new NodeID(0));

            PSTNode template = file.GetNode(InternalNodeName.NID_SEARCH_CONTENTS_TABLE_TEMPLATE);
            var contents = new NodeID(Beside(id.Value, NodeTypeName.NID_TYPE_SEARCH_CONTENTS_TABLE));
            file.NodeBTree.InsertNodeEntry(contents, template.DataTree, null, new NodeID(0));
            file.BlockBTree.IncrementBlockEntryReferenceCount(template.DataTree.RootBlock.BlockID);
            if (rows.Count > 0) Fill(contents, rows);

            int row = list.AddRow(id.Value);
            foreach (var (property, value) in values)
                if (property is not (PropertyID.PidTagComment or Settings)) SetCell(list, row, property, value);
            list.SetInt32Property(row, PropertyID.PidTagLtpRowId, (int)id.Value);
            list.SetInt32Property(row, PropertyID.PidTagLtpRowVer, (int)file.Header.AllocateNextUniqueID());
        }
        list.SaveChanges(file.RootFolder.GetHierarchyTableNodeID());

        PSTNode root = file.GetNode(Root);
        root.PC.SetBytesProperty(RemindersOfStore, EntryId(store, made[0]));
        root.PC.SetBytesProperty(OthersOfStore, Others(store, made[1], made[2]));
        root.SaveChanges();
        top.PC.SetBytesProperty(Settings, Ticked);
        top.SaveChanges();
        // The queues of a new file ask for a search and a folder to be taken in. Both are in these lists.
        SetData(ManagementQueue, []);
        SetData(SearchQueue, []);
        SetData(ActiveSearches, Numbers([DefaultSearch, .. made]));
        SetData(SearchedFolders, Numbers(folders.Order()));
        return true;

        void Insert(NodeID id, Dictionary<PropertyID, object> values, NodeID parent)
        {
            PropertyContext pc = PropertyContext.CreateNewPropertyContext(file);
            foreach (var (property, value) in values)
                switch (value)
                {
                    case bool yes: pc.SetBooleanProperty(property, yes); break;
                    case int number: pc.SetInt32Property(property, number); break;
                    case string text: pc.SetStringProperty(property, text); break;
                    default: pc.SetBytesProperty(property, (byte[])value); break;
                }
            pc.SaveChanges();
            file.NodeBTree.InsertNodeEntry(id, pc.DataTree, pc.SubnodeBTree, parent);
        }

        void Fill(NodeID contents, List<Item> rows)
        {
            TableContext table = file.GetNode(contents).NamedTableContext;
            var names = new Dictionary<uint, string>();
            foreach (Item item in rows)
            {
                MessageObject message = file.GetMessage(new NodeID(item.Id));
                if (TableContextHelper.MoveLongValuesToSubnodes(message.PC, table)) message.SaveChanges();
                int row = table.AddRow(item.Id);
                TableContextHelper.CopyProperties(message.PC, table, row);
                if (!names.TryGetValue(item.Parent, out string? name)) names[item.Parent] = name = file.GetFolder(item.Parent).DisplayName;
                table.SetStringProperty(row, ParentName, name);
                table.SetInt32Property(row, ParentNode, (int)item.Parent);
                table.SetInt32Property(row, PropertyID.PidTagLtpRowId, (int)item.Id);
                table.SetInt32Property(row, PropertyID.PidTagLtpRowVer, (int)file.Header.AllocateNextUniqueID());
            }
            table.SaveChanges(contents);
        }

        void SetData(uint id, byte[] data)
        {
            PSTNode node = file.GetNode(id);
            node.DataTree?.Delete();
            node.DataTree = null;
            if (data.Length > 0)
            {
                node.DataTree = new DataTree(file);
                node.DataTree.AppendData(data);
            }
            node.SaveChanges();
        }
    }

    private const PropertyID ParentName = (PropertyID)0x0E05, ParentNode = (PropertyID)0x67F1;

    private static void SetCell(TableContext table, int row, PropertyID property, object value)
    {
        if (value is bool yes) table.SetBooleanProperty(row, property, yes);
        else if (value is int number) table.SetInt32Property(row, property, number);
        else table.SetStringProperty(row, property, (string)value);
    }

    // ---- the check of a finished file ------------------------------------------------------------------

    /// <param name="hits">For every item in the file.</param>
    /// <param name="wanted">False when the user left this out. Then none of it may be there.</param>
    internal static bool IsRight(PSTFile file, IReadOnlyCollection<Hit> hits, bool wanted)
    {
        PropertyContext root = file.GetNode(Root).PC, top = file.GetNode(Top).PC;
        TableContext list = file.RootFolder.GetHierarchyTable();
        var made = Enumerable.Range(0, list.RowCount).Select(list.GetRowID).Where(id => (NodeTypeName)(id & 0x1F) == NodeTypeName.NID_TYPE_SEARCH_FOLDER && id != DefaultSearch).ToList();
        if (!wanted || !hits.Any(h => h.Open))
            return made.Count == 0 && root.GetRecordByPropertyID(RemindersOfStore) is null && root.GetRecordByPropertyID(OthersOfStore) is null
                && top.GetRecordByPropertyID(Settings) is null && Data(ActiveSearches).Length == 0 && Data(SearchedFolders).Length == 0;

        byte[] store = StoreKey(file);
        List<uint> folders = Folders(file);
        Search[] searches = Searches(DeletedItems(file), Known(file));
        if (made.Count != searches.Length || !Same(root.GetBytesProperty(RemindersOfStore), EntryId(store, made[0])) || !Same(root.GetBytesProperty(OthersOfStore), Others(store, made[1], made[2]))
            || !Same(top.GetBytesProperty(Settings), Ticked) || Data(ManagementQueue).Length != 0 || Data(SearchQueue).Length != 0
            || !Same(Data(ActiveSearches), Numbers([DefaultSearch, .. made])) || !Same(Data(SearchedFolders), Numbers(folders.Order()))) return false;
        for (int i = 0; i < searches.Length; i++)
        {
            var items = hits.Where(h => h.Search == i).ToDictionary(h => h.Item.Id, h => h.Item.Parent);
            Dictionary<PropertyID, object> values = OfFolder(searches[i], items.Count, hits.Count(h => h.Search == i && h.Unread));
            if (file.FindNodeEntryByNodeID(made[i]).nidParent.Value != Root || !Holds(made[i], values)
                || !Holds(Beside(made[i], NodeTypeName.NID_TYPE_SEARCH_CRITERIA_OBJECT), OfCriteria(searches[i], folders))
                || file.GetNode(Beside(made[i], NodeTypeName.NID_TYPE_SEARCH_UPDATE_QUEUE)) is not { DataTree: null }
                || file.GetNode(Beside(made[i], NodeTypeName.NID_TYPE_SEARCH_CONTENTS_TABLE))?.NamedTableContext is not { } table || table.RowCount != items.Count) return false;

            int own = list.GetRowIndex(made[i]);
            values.Remove(PropertyID.PidTagComment);
            values.Remove(Settings);
            values[PropertyID.PidTagLtpRowId] = (int)made[i];
            if (!RowHolds(list, own, values)) return false;

            for (int row = 0; row < table.RowCount; row++)
            {
                uint id = table.GetRowID(row);
                if (!items.Remove(id, out uint parent) || table.GetRowIndex(id) != row) return false;
                PropertyContext item = file.GetMessage(new NodeID(id)).PC;
                values = new() { [ParentName] = file.GetFolder(parent).DisplayName, [ParentNode] = (int)parent, [PropertyID.PidTagLtpRowId] = (int)id };
                foreach (TableColumnDescriptor column in table.Columns)
                    if (item.GetRecordByPropertyID(column.PropertyID) is { } record && record.wPropType == column.PropertyType) values.TryAdd(column.PropertyID, Read(item, record));
                if (!RowHolds(table, row, values)) return false;
            }
        }
        return true;

        byte[] Data(uint node) => file.GetNode(node)?.DataTree?.GetData() ?? [];

        bool Holds(uint node, Dictionary<PropertyID, object> values)
        {
            if (file.GetNode(node)?.PC is not { } pc) return false;
            var stored = pc.GetAllProperties();
            return stored.Count == values.Count && stored.TrueForAll(r => values.TryGetValue(r.wPropId, out object? value) && Same(Read(pc, r), value));
        }
    }

    // Everything in the row, except its version, which is a number that only has to be there.
    internal static bool RowHolds(TableContext table, int row, Dictionary<PropertyID, object> values)
    {
        int found = 0;
        for (int i = 0; i < table.ColumnCount; i++)
        {
            TableColumnDescriptor column = table.Columns[i];
            if (!table.IsCellInUse(row, column.PropertyID, column.PropertyType))
            {
                if (column.PropertyID == PropertyID.PidTagLtpRowVer) return false;
                continue;
            }
            if (column.PropertyID == PropertyID.PidTagLtpRowVer) continue;
            object? stored = column.PropertyType switch
            {
                PropertyTypeName.PtypBoolean => table.GetBooleanProperty(row, i),
                PropertyTypeName.PtypInteger32 => table.GetInt32Property(row, i),
                PropertyTypeName.PtypTime => table.GetDateTimeProperty(row, i),
                PropertyTypeName.PtypString => table.GetStringProperty(row, i),
                _ => table.GetBytesProperty(row, i),
            };
            if (!values.TryGetValue(column.PropertyID, out object? value) || !Same(stored, value)) return false;
            found++;
        }
        return found == values.Count;
    }

    internal static object Read(PropertyContext pc, PropertyContextRecord record) => record.wPropType switch
    {
        PropertyTypeName.PtypBoolean => pc.GetBooleanProperty(record.wPropId)!,
        PropertyTypeName.PtypInteger32 => pc.GetInt32Property(record.wPropId)!,
        PropertyTypeName.PtypTime => pc.GetDateTimeProperty(record.wPropId)!,
        PropertyTypeName.PtypString => pc.GetStringProperty(record.wPropId) ?? "",
        _ => pc.GetBytesProperty(record.wPropId) ?? [],
    };

    internal static bool Same(object? a, object? b) => a is byte[] x && b is byte[] y ? x.AsSpan().SequenceEqual(y) : Equals(a, b);
}
