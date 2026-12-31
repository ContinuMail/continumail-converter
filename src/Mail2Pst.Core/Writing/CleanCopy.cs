// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reporting;
using PSTFileFormat;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// A copy of a PST to give away. It has every item as it is now, and neither the originals that the import kept nor
/// anything that was edited or deleted since. Outlook leaves such content in the free space of the file, where
/// anybody can read it. The PST itself is only read.
/// </summary>
internal static class CleanCopy
{
    /// <param name="Mails">Mails that had an original or another private value, also attached ones.</param>
    /// <param name="Wiped">Bytes that belonged to nothing and were not empty.</param>
    internal sealed record Result(int Mails, long Wiped);

    private const int ChangesAtOnce = 200;

    /// <summary>For tests: changes the finished copy before it is compared.</summary>
    internal static Action<string>? BeforeComparing { get; set; }

    /// <summary>Files that a run for this target left behind when it was killed. They are the whole PST, and nobody deletes them.</summary>
    internal static IReadOnlyList<string> Leftovers(string target)
    {
        target = Path.GetFullPath(target);
        string start = Path.GetFileName(target) + ".partial-";
        return Path.GetDirectoryName(target) is not { } folder || !Directory.Exists(folder) ? [] :
            [.. Directory.EnumerateFiles(folder, "*.partial-*").Where(f => Path.GetFileName(f) is var name && name.StartsWith(start, StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParseExact(name[start.Length..], "N", out _)).Order(StringComparer.Ordinal)];
    }

    internal static Result Make(string source, string target, CancellationToken token = default)
    {
        source = Path.GetFullPath(source);
        target = Path.GetFullPath(target);
        if (File.Exists(target) || Directory.Exists(target)) throw new IOException("The file for the copy is already there. Choose another name.").Shown();
        string partial = $"{target}.partial-{Guid.NewGuid():N}";
        try
        {
            // Outlook must not write to it while it is read.
            using (var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var head = new byte[12];
                if (from.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < head.Length || !head.AsSpan().StartsWith("!BDN"u8) || head[10] != 23) throw Reverse.PstMailReader.NoPst();
                from.Position = 0;
                using (var to = new FileStream(partial, FileMode.CreateNew)) from.CopyToAsync(to, 1 << 20, token).GetAwaiter().GetResult();
                DropLost(partial, token);
                int mails = Remove(partial, token);
                RemoveSearchNotes(partial, token);
                long wiped = Wipe(partial, token);
                BeforeComparing?.Invoke(partial);
                Compare(source, partial, token);
                File.Move(partial, target);
                return new(mails, wiped);
            }
        }
        catch (Exception error)
        {
            try { File.Delete(partial); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (error is InsufficientExecutionStackException) throw new InvalidDataException("The PST file is damaged.", error).Shown();
            throw;
        }
    }

    // ---- the private values ----------------------------------------------------------------------------

    // By number and type. Outlook has a number of its own at the first.
    private static bool IsPrivate(PropertyContextRecord value, Named names) => names.Item is { } item && value.wPropId == (PropertyID)item || (value.wPropId, value.wPropType) is
        (KeptSource.Property, PropertyTypeName.PtypBinary) or (BodyLayout.Property, PropertyTypeName.PtypString) or
        (MeetingWriter.Rest, PropertyTypeName.PtypString) or (NullCharacters.Property, PropertyTypeName.PtypString) or (Reverse.OriginalKey.Property, PropertyTypeName.PtypBinary);

    private static int Remove(string path, CancellationToken token)
    {
        List<uint> mails, searches;
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Read))
        {
            List<uint> nodes = [.. Nodes(file)];
            mails = nodes.FindAll(IsMail);
            searches = nodes.FindAll(id => TypeOf(id) == NodeTypeName.NID_TYPE_SEARCH_CONTENTS_TABLE);
        }
        int changed = 0;
        if (mails.Count == 0) return 0;
        // Everything in one go: to open the file and its tables again for some mails at a time takes longer the larger it is.
        Change(path, pst =>
        {
            Named names = NamesOf(pst);
            var sizes = new Dictionary<uint, int>();
            var folders = new HashSet<uint>();
            int saved = 0;
            foreach (uint id in mails)
            {
                token.ThrowIfCancellationRequested();
                if (!Needs(pst.GetMessage(new NodeID(id)), names)) continue;
                MessageObject mail = pst.GetMessage(new NodeID(id));
                changed += Remove(mail, names);
                sizes[id] = SizeOf(mail);
                folders.Add(pst.FindNodeEntryByNodeID(id).nidParent.Value);
                Saved();
            }
            foreach (uint folder in folders) SetSizes(pst.GetFolder(folder).GetContentsTableNodeID());
            // A search folder has rows of its own for the same mails.
            foreach (uint search in searches) SetSizes(new NodeID(search));

            void SetSizes(NodeID table)
            {
                token.ThrowIfCancellationRequested();
                if (pst.GetNode(table).NamedTableContext is not { RowCount: > 0 } rows || !rows.ContainsPropertyColumn(PropertyID.PidTagMessageSize, PropertyTypeName.PtypInteger32)) return;
                bool any = false;
                for (int row = 0; row < rows.RowCount; row++)
                {
                    if (!sizes.TryGetValue(rows.GetRowID(row), out int size)) continue;
                    rows.SetInt32Property(row, PropertyID.PidTagMessageSize, size);
                    any = true;
                }
                if (!any) return;
                rows.SaveChanges(table);
                Saved();
            }

            // What was changed waits in memory for this, and the space of the old blocks can be used again after it.
            void Saved() { if (++saved % ChangesAtOnce == 0) pst.CommitChanges(); }
        });
        return changed;
    }

    private static HashSet<uint> SearchNotes(PSTFile file, CancellationToken token)
    {
        var ids = new HashSet<uint>();
        var folder = file.TopOfPersonalFolders;
        var table = folder.GetAssociatedContentsTable();
        for (int row = 0; row < (table?.RowCount ?? 0); row++)
        {
            token.ThrowIfCancellationRequested();
            uint id = table!.GetRowID(row);
            var pc = file.GetMessage(new NodeID(id)).PC;
            if (pc.GetStringProperty(PropertyID.PidTagMessageClass) != SavedSearches.SavedSearchWriter.NoteClass) continue;
            if (TypeOf(id) != NodeTypeName.NID_TYPE_ASSOC_MESSAGE || file.FindNodeEntryByNodeID(id).nidParent.Value != folder.NodeID.Value
                || !ids.Add(id)) throw Different();
        }
        return ids;
    }

    private static void RemoveSearchNotes(string path, CancellationToken token)
    {
        var source = new PSTFile(path, FileAccess.Read);
        HashSet<uint> notes;
        try { notes = SearchNotes(source, token); }
        finally { source.CloseFile(); }
        if (notes.Count == 0) return;
        Change(path, file =>
        {
            var top = file.TopOfPersonalFolders;
            var table = top.GetAssociatedContentsTable();
            for (int row = table.RowCount - 1; row >= 0; row--)
            {
                token.ThrowIfCancellationRequested();
                uint id = table.GetRowID(row);
                if (!notes.Contains(id)) continue;
                table.DeleteRow(row);
                file.GetNode(id).Delete();
            }
            table.SaveChanges(top.GetAssociatedContentsTableNodeID());
        });
        DropLost(path, token);
    }

    private static void CompareSearchTable(TableContext before, TableContext after, HashSet<uint> removed)
    {
        if (before.RowCount != after.RowCount + removed.Count ||
            !before.Columns.Select(c => (c.PropertyID, c.PropertyType)).SequenceEqual(after.Columns.Select(c => (c.PropertyID, c.PropertyType)))) throw Different();
        for (int row = 0; row < before.RowCount; row++)
        {
            uint id = before.GetRowID(row);
            if (removed.Contains(id)) continue;
            int now = after.GetRowIndex(id);
            if (now < 0 || after.GetRowID(now) != id) throw Different();
            for (int column = 0; column < before.ColumnCount; column++)
            {
                byte[]? a = before.GetPropertyValue(row, column), b = after.GetPropertyValue(now, column);
                if ((a is null) != (b is null) || !a.AsSpan().SequenceEqual(b)) throw Different();
            }
        }
    }

    private static int SizeOf(MessageObject mail) => mail.PC.GetInt32Property(PropertyID.PidTagMessageSize) ?? 0;

    private static void SetSize(TableContext rows, uint id, PropertyID column, int size)
    {
        if (rows.GetRowIndex(id) is >= 0 and var row && rows.ContainsPropertyColumn(column, PropertyTypeName.PtypInteger32)) rows.SetInt32Property(row, column, size);
    }

    // Also what lies below.
    private static void Unshare(Subnode node, SubnodeBTree above)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        node.Unshare();
        foreach (SubnodeLeafEntry entry in Under(node)) Unshare(node.SubnodeBTree.GetSubnode(entry.nid), node.SubnodeBTree);
        node.SaveChanges(above);
    }

    private static bool Needs(MessageObject mail, Named names)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();     // in a damaged file a mail can be attached to itself
        return HasOwn(mail.PC, names) || Files(mail).Any(f => f.OpenMailNode() is { } inner && Needs(inner, names));
    }

    private static bool HasOwn(PropertyContext pc, Named names) =>
        pc.GetAllProperties().Exists(r => IsPrivate(r, names)) || names.Tags is { } id && pc.GetStringProperty((PropertyID)id) is { } noted && Current(pc, noted) != noted;

    /// <returns>How many mails had something, this one and those in it.</returns>
    private static int Remove(MessageObject mail, Named names)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        mail.Unshare();
        int changed = HasOwn(mail.PC, names) ? 1 : 0;
        PropertyContext pc = mail.PC;
        foreach (PropertyContextRecord value in pc.GetAllProperties().Where(r => IsPrivate(r, names)).ToList())
        {
            pc.RemoveProperty(value.wPropId);
        }
        if (names.Tags is { } id && pc.GetStringProperty((PropertyID)id) is { } noted && Current(pc, noted) is var current && current != noted)
        {
            if (current is null) pc.RemoveProperty((PropertyID)id); else pc.SetStringProperty((PropertyID)id, current);
        }
        List<AttachmentObject> files = Files(mail).Where(f => f.OpenMailNode() is { } found && Needs(found, names)).ToList();
        if (files.Count > 0 && mail.SubnodeBTree.GetSubnode((uint)InternalNodeName.NID_ATTACHMENT_TABLE) is { } table) Unshare(table, mail.SubnodeBTree);
        foreach (AttachmentObject file in files)
        {
            file.Unshare();
            MessageObject inner = file.OpenMailNode();
            changed += Remove(inner, names);
            file.StoreMessage(inner);
            file.SaveChanges(mail.SubnodeBTree);
            if (mail.AttachmentTable is { } rows) SetSize(rows, file.SubnodeID.Value, PropertyID.PidTagAttachSize, file.PC.GetInt32Property(PropertyID.PidTagAttachSize) ?? 0);
        }
        mail.SaveSmaller();
        return changed;
    }

    // A tag that was taken away in Outlook is still in the note of the import.
    private static string? Current(PropertyContext pc, string noted)
    {
        IReadOnlyList<string> categories = PropertyNameToIDMap.ResolveStringNamedProperty(pc.File, 2, "Keywords") is { } id &&
            pc.GetRecordByPropertyID((PropertyID)id) is { } words ? Reverse.StoredText.Names(pc, words, pc.GetExternalRecordData(words)) : [];
        IReadOnlyList<TagIdentity> tags = TagIdentity.Read(noted);
        categories = TagIdentity.Exact(categories, tags);
        List<TagIdentity> left = tags.Where(t => categories.Contains(t.Name)).ToList();
        return left.Count == tags.Count && tags.Count > 0 ? noted : TagIdentity.Write(left);
    }

    /// <param name="Item">What the import knows about an event or a task of Thunderbird, such as people who are not in it any more.</param>
    private readonly record struct Named(ushort? Tags, ushort? Item);
    private static Named NamesOf(PSTFile pst) => new(PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, TagIdentity.PropertyName), PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, ItemMark.PropertyName));

    private static NodeTypeName TypeOf(uint node) => (NodeTypeName)(node & 0x1F);
    private static bool IsMail(uint node) => TypeOf(node) == NodeTypeName.NID_TYPE_NORMAL_MESSAGE;

    private static IEnumerable<SubnodeLeafEntry> Under(Node node) =>
        node.SubnodeBTree?.RootBlock is null ? [] : node.SubnodeBTree.GetLeafBlocks().SelectMany(b => b.rgentries).ToList();

    private static IEnumerable<AttachmentObject> Files(Node mail) => Under(mail)
        .Where(e => e.nid.nidType == NodeTypeName.NID_TYPE_ATTACHMENT).Select(e => new AttachmentObject(mail.SubnodeBTree.GetSubnode(e.nid)));

    // ---- the space ([MS-PST] 2.2.2) --------------------------------------------------------------------

    private const int Page = 512;
    private const long First = AllocationMapPage.FirstPageOffset;

    private static InvalidDataException Damaged() => new InvalidDataException("The PST file is damaged.").Shown();

    // The leaves of a tree of pages, and where its pages are.
    private static IEnumerable<byte[]> Leaves(FileStream file, int root, PageTypeName type, List<long>? pages)
    {
        var start = new byte[8];
        file.Position = root;
        file.ReadExactly(start);
        var todo = new Stack<long>([BinaryPrimitives.ReadInt64LittleEndian(start)]);
        var seen = new HashSet<long>();
        while (todo.TryPop(out long at))
        {
            // In a damaged file a page can be below itself, or below many others.
            if (at < First || at > file.Length - Page || !seen.Add(at)) throw Damaged();
            var page = new byte[Page];
            file.Position = at;
            file.ReadExactly(page);
            if (page[496] != (byte)type || page[497] != (byte)type) throw Damaged();
            pages?.Add(at);
            for (int i = 0, size = page[490]; i < page[488]; i++)
                if (page[491] > 0) todo.Push(BinaryPrimitives.ReadInt64LittleEndian(page.AsSpan(i * size + 16)));
                else yield return page[(i * size)..((i + 1) * size)];
        }
    }

    private const int NodeRoot = 180 + 36 + 8, BlockRoot = 180 + 52 + 8;

    private static IEnumerable<uint> Nodes(FileStream file, List<long>? pages = null) =>
        Leaves(file, NodeRoot, PageTypeName.ptypeNBT, pages).Select(n => BinaryPrimitives.ReadUInt32LittleEndian(n));

    private const int NodeRef = 8;

    // Outlook leaves blocks in the table of the file that no node leads to. Most count 0 or 1.
    private static void DropLost(string path, CancellationToken token)
    {
        var table = new Dictionary<ulong, (long At, int Size)>();
        var lost = new List<(ulong Id, long At, int Whole, bool Shared)>();
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Read))
        {
            foreach (byte[] block in Leaves(file, BlockRoot, PageTypeName.ptypeBBT, null))
            {
                long at = BinaryPrimitives.ReadInt64LittleEndian(block.AsSpan(8));
                int size = BinaryPrimitives.ReadUInt16LittleEndian(block.AsSpan(16));
                if (at < First || at > file.Length - Block.GetTotalBlockLength(size)) throw Damaged();
                table[BinaryPrimitives.ReadUInt64LittleEndian(block) & ~1UL] = (at, size);
            }
            var seen = new HashSet<ulong>();
            var todo = new Stack<ulong>();
            var tops = new List<ulong>();                   // the subnodes of each node
            var lists = new Dictionary<ulong, ulong[]>();   // lists of subnodes that lead to other lists
            void Lead(ReadOnlySpan<byte> id) { if ((BinaryPrimitives.ReadUInt64LittleEndian(id) & ~1UL) is not 0 and var to) todo.Push(to); }
            foreach (byte[] node in Leaves(file, NodeRoot, PageTypeName.ptypeNBT, null))
            {
                Lead(node.AsSpan(NodeRef));
                Lead(node.AsSpan(NodeRef + 8));
                tops.Add(BinaryPrimitives.ReadUInt64LittleEndian(node.AsSpan(NodeRef + 8)) & ~1UL);
            }
            while (todo.TryPop(out ulong id))
            {
                token.ThrowIfCancellationRequested();
                if (!table.TryGetValue(id, out var block)) throw Damaged();
                if (!seen.Add(id) || (id & 2) == 0) continue;     // only these lead to others (2.2.2.8.3)
                var data = new byte[block.Size];
                file.Position = block.At;
                file.ReadExactly(data);
                int count = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(2));
                for (int i = 0; i < count; i++)
                    if (data[0] == (byte)BlockType.XBlock) Lead(data.AsSpan(8 + i * 8));
                    else if (data[1] > 0) Lead(data.AsSpan(8 + i * 16 + 8));
                    else
                    {
                        Lead(data.AsSpan(8 + i * 24 + 8));
                        Lead(data.AsSpan(8 + i * 24 + 16));
                    }
                if (data[0] == (byte)BlockType.XBlock) continue;
                int step = data[1] > 0 ? 16 : 24;
                ulong[] below = [.. Enumerable.Range(0, count).Select(i => BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(i * step + step)) & ~1UL).Where(b => b != 0)];
                if (below.Length > 0) lists[id] = below;
            }
            CheckLists(tops, lists);
            // Its place could belong to another block by now.
            long end = 0;
            ulong last = 0;
            foreach (var (id, (at, size)) in table.OrderBy(b => b.Value.At))
            {
                bool shared = at < end;
                if (shared && lost.Count > 0 && lost[^1].Id == last) lost[^1] = lost[^1] with { Shared = true };
                int whole = Block.GetTotalBlockLength(size);
                if (!seen.Contains(id)) lost.Add((id, at, whole, shared));
                if (at + whole > end) (end, last) = (at + whole, id);
            }
        }
        if (lost.Count == 0) return;
        Change(path, pst =>
        {
            foreach (var (id, at, whole, shared) in lost)
            {
                pst.BlockBTree.DeleteBlockEntry(new BlockID(id));
                if (!shared) pst.MarkAllocationToBeFreed((ulong)at, whole);
            }
        });
    }

    private const int MostLists = 1_000_000;

    /// <summary>
    /// Everything after this goes down each way there is from a node to what is below it. In a damaged file a list of subnodes can lead
    /// back to itself, or a few lists can be tied so that there are more ways than anyone can wait for.
    /// </summary>
    private static void CheckLists(List<ulong> tops, Dictionary<ulong, ulong[]> lists)
    {
        var ways = new Dictionary<ulong, long>();
        foreach (ulong top in tops) if (Ways(top) > MostLists) throw Damaged();

        long Ways(ulong id)
        {
            if (!lists.TryGetValue(id, out ulong[]? below)) return 1;
            if (ways.TryGetValue(id, out long known)) return known > 0 ? known : throw Damaged();
            RuntimeHelpers.EnsureSufficientExecutionStack();
            ways[id] = 0;       // not known yet: who comes here again has gone round
            long sum = 1;
            foreach (ulong next in below) sum = Math.Min(sum + Ways(next), MostLists + 1L);
            return ways[id] = sum;
        }
    }

    private static void Change(string path, Action<PSTFile> change)
    {
        var pst = new PSTFile(path, FileAccess.ReadWrite);
        try
        {
            pst.BeginSavingChanges();
            change(pst);
            pst.EndSavingChanges();
        }
        catch (InvalidAllocationMapException)
        {
            throw new InvalidDataException("Outlook did not close this PST in order. Open it in Outlook, close Outlook, and try again.").Shown();
        }
        finally { pst.CloseFile(); }
    }

    /// <summary>
    /// Overwrites everything that nothing in the file points to. The map of the file does not count for that: what it
    /// calls free is left alone when something points to it.
    /// </summary>
    private static long Wipe(string path, CancellationToken token)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        var pages = new List<long>();
        _ = Nodes(file, pages).Count();
        var used = new List<(long Start, long End)> { (0, First) };
        foreach (byte[] block in Leaves(file, BlockRoot, PageTypeName.ptypeBBT, pages))
        {
            long at = BinaryPrimitives.ReadInt64LittleEndian(block.AsSpan(8));
            int size = BinaryPrimitives.ReadUInt16LittleEndian(block.AsSpan(16)), whole = Block.GetTotalBlockLength(size);
            used.Add((at, at + size));
            used.Add((at + whole - BlockTrailer.Length, at + whole));
        }
        used.AddRange(pages.Select(p => (p, p + Page)));
        foreach (var (first, step) in new (long, long)[] { (First, AllocationMapPage.MapppedLength), (PMapPage.FirstPageOffset, PMapPage.MapppedLength),
            (FreeMapPage.FirstPageOffset, FreeMapPage.MapppedLength), (FPMapPage.FirstPageOffset, FPMapPage.MapppedLength) })
            for (long at = first; at < file.Length; at += step) used.Add((at, at + Page));
        used.Add((file.Length, file.Length));
        used.Sort();

        long wiped = 0, end = 0;
        var buffer = new byte[1 << 16];
        foreach (var (start, stop) in used)
        {
            token.ThrowIfCancellationRequested();
            for (long at = end; at < start; at += buffer.Length)
            {
                Span<byte> rest = buffer.AsSpan(0, (int)Math.Min(buffer.Length, start - at));
                file.Position = at;
                file.ReadExactly(rest);
                if (!rest.ContainsAnyExcept((byte)0)) continue;
                wiped += rest.Length;
                rest.Clear();
                file.Position = at;
                file.Write(rest);
            }
            end = Math.Max(end, stop);
        }
        file.Flush(flushToDisk: true);
        return wiped;
    }

    // ---- the check -------------------------------------------------------------------------------------

    // Everything but the private values must be there as before, and those must be gone.
    private static void Compare(string source, string copy, CancellationToken token)
    {
        PSTFile a = new(source, FileAccess.Read), b = new(copy, FileAccess.Read);
        try
        {
            var removed = SearchNotes(a, token);
            if (SearchNotes(b, token).Count != 0) throw Different();
            uint table = a.TopOfPersonalFolders.GetAssociatedContentsTableNodeID().Value;
            List<uint> nodes;
            using (FileStream one = new(source, FileMode.Open, FileAccess.Read, FileShare.Read), two = new(copy, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                nodes = [.. Nodes(one).Where(id => !removed.Contains(id)).Order()];
                if (!nodes.SequenceEqual(Nodes(two).Order())) throw Different();
            }
            Named names = NamesOf(a);
            foreach (uint id in nodes)
            {
                token.ThrowIfCancellationRequested();
                if (removed.Count != 0 && id == table)
                    CompareSearchTable(a.TopOfPersonalFolders.GetAssociatedContentsTable(), b.TopOfPersonalFolders.GetAssociatedContentsTable(), removed);
                else if (IsMail(id)) CompareMail(a.GetMessage(new NodeID(id)), b.GetMessage(new NodeID(id)), names);
                else if (TypeOf(id) is not (NodeTypeName.NID_TYPE_CONTENTS_TABLE or NodeTypeName.NID_TYPE_SEARCH_CONTENTS_TABLE)) Compare(a.GetNode(id), b.GetNode(id));
                else Compare(a.GetNode(id), b.GetNode(id), PropertyID.PidTagMessageSize, mail => SizeOf(b.GetMessage(new NodeID(mail))));
            }
        }
        finally
        {
            a.CloseFile();
            b.CloseFile();
        }
    }

    private static InvalidDataException Different() => new InvalidDataException("The copy was not the same as the PST, so it was not kept.").Shown();

    private static void CompareMail(MessageObject a, MessageObject b, Named names)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (!Needs(a, names))
        {
            Compare(a, b);
            return;
        }
        if (Needs(b, names)) throw Different();
        var sizes = new Dictionary<PropertyID, int>
        {
            [PropertyID.PidTagMessageSize] = b.DataTree.TotalDataLength + (b.SubnodeBTree?.GetDataLengthOfAllSubnodes() ?? 0),
            [PropertyID.MessageTotalAttachmentSize] = b.GetTotalSizeOfAllAttachments(),
        };
        HashSet<uint> gone = CompareValues(a.PC, b.PC, sizes, names);
        CompareUnder(a, b, gone, (entry, one, two) =>
        {
            if (entry.Value == (uint)InternalNodeName.NID_ATTACHMENT_TABLE)
                Compare(one, two, PropertyID.PidTagAttachSize, file => new AttachmentObject(b.SubnodeBTree!.GetSubnode(file)).PC.GetInt32Property(PropertyID.PidTagAttachSize) ?? 0);
            else if (entry.nidType == NodeTypeName.NID_TYPE_ATTACHMENT && new AttachmentObject(one).OpenMailNode() is { } inner && Needs(inner, names)) CompareFile(new(one), new(two), inner, names);
            else Compare(one, two);
        });
    }

    private static void CompareFile(AttachmentObject a, AttachmentObject b, MessageObject inner, Named names)
    {
        MessageObject now = b.OpenMailNode() ?? throw Different();
        if (now.NodeID.Value != inner.NodeID.Value || b.PC.GetObjectRecordProperty(PropertyID.PidTagAttachData).ulSize != (uint)SizeOf(now)) throw Different();
        CompareValues(a.PC, b.PC, new() { [PropertyID.PidTagAttachSize] = b.PC.GetTotalLengthOfAllProperties() + SizeOf(now) }, new(), data: true);
        CompareUnder(a, b, [], (entry, one, two) =>
        {
            if (entry.Value == inner.NodeID.Value) CompareMail(inner, now, names); else Compare(one, two);
        });
    }

    /// <param name="sizes">What the sizes have to be now. They are only there when they were before.</param>
    /// <param name="data">The object of an attachment is compared elsewhere.</param>
    /// <returns>The nodes of the values that are gone.</returns>
    private static HashSet<uint> CompareValues(PropertyContext a, PropertyContext b, Dictionary<PropertyID, int> sizes, Named names, bool data = false)
    {
        var gone = new HashSet<uint>();
        Dictionary<PropertyID, PropertyContextRecord> now = b.GetAllProperties().ToDictionary(r => r.wPropId);
        foreach (PropertyContextRecord before in a.GetAllProperties())
        {
            bool note = names.Tags is { } id && before.wPropId == (PropertyID)id;
            if ((note || IsPrivate(before, names)) && before.IsExternal && !before.HeapOrNodeID.IsEmpty && !before.IsHeapID) gone.Add(before.NodeID.Value);
            bool there = now.Remove(before.wPropId, out PropertyContextRecord? after);
            bool same = IsPrivate(before, names) ? !there
                : note ? Current(a, a.GetStringProperty(before.wPropId)) == (there ? b.GetStringProperty(before.wPropId) : null)
                : sizes.TryGetValue(before.wPropId, out int size) ? there && b.GetInt32Property(before.wPropId) == size
                : there && (data && before.wPropId == PropertyID.PidTagAttachData || SameValue(a, before, b, after!));
            if (!same) throw Different();
        }
        // The size of a mail is the only value that can be new.
        if (now.Keys.Any(k => k != PropertyID.PidTagMessageSize || !sizes.ContainsKey(k))) throw Different();
        return gone;
    }

    private static void CompareUnder(Node a, Node b, HashSet<uint> gone, Action<NodeID, Subnode, Subnode> compare)
    {
        HashSet<uint> now = Under(b).Select(e => e.nid.Value).ToHashSet();
        foreach (SubnodeLeafEntry entry in Under(a))
        {
            bool there = now.Remove(entry.nid.Value);
            if (gone.Contains(entry.nid.Value)) continue;
            if (!there) throw Different();
            compare(entry.nid, a.SubnodeBTree.GetSubnode(entry.nid), b.SubnodeBTree.GetSubnode(entry.nid));
        }
        if (now.Except(gone).Any()) throw Different();
    }

    /// <param name="size">The column of a table that can have another number, if it is the one that <paramref name="now"/> gives for the row.</param>
    private static void Compare(Node a, Node b, PropertyID? size = null, Func<uint, int>? now = null)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        uint rows = 0;
        if (!Same(a.DataTree?.OpenRead(), b.DataTree?.OpenRead()) || size is not null && a.TableContext is { AreRowsInHeap: false })
        {
            if (size is not { } column || a.TableContext is not { } one || b.TableContext is not { } two) throw Different();
            rows = one.RowsNode;
            CompareRows(one, two, column, now!);
        }
        CompareUnder(a, b, rows == 0 ? [] : [rows], (_, x, y) => Compare(x, y));
    }

    private static void CompareRows(TableContext a, TableContext b, PropertyID size, Func<uint, int> now)
    {
        if (a.RowCount != b.RowCount || a.RowsNode != b.RowsNode || !a.Columns.Select(c => (c.PropertyID, c.PropertyType)).SequenceEqual(b.Columns.Select(c => (c.PropertyID, c.PropertyType)))) throw Different();
        for (int row = 0; row < a.RowCount; row++)
        {
            uint id = a.GetRowID(row);
            if (id != b.GetRowID(row)) throw Different();
            for (int column = 0; column < a.ColumnCount; column++)
            {
                byte[]? one = a.GetPropertyValue(row, column), two = b.GetPropertyValue(row, column);
                if (one.AsSpan().SequenceEqual(two) && one is null == two is null) continue;
                if (a.Columns[column].PropertyID != size || two is null || BinaryPrimitives.ReadInt32LittleEndian(two) != now(id)) throw Different();
            }
        }
    }

    private static bool SameValue(PropertyContext a, PropertyContextRecord one, PropertyContext b, PropertyContextRecord two)
    {
        if (one.wPropType != two.wPropType || one.IsExternal != two.IsExternal) return false;
        if (!one.IsExternal) return one.dwValueHnid == two.dwValueHnid;
        if (one.HeapOrNodeID.IsEmpty || two.HeapOrNodeID.IsEmpty) return one.HeapOrNodeID.IsEmpty == two.HeapOrNodeID.IsEmpty;
        return Same(a.OpenExternalRecordData(one), b.OpenExternalRecordData(two));
    }

    private static bool Same(Stream? a, Stream? b)
    {
        using (a)
        using (b)
        {
            if (a is null || b is null) return a is null && b is null;
            if (a.Length != b.Length) return false;
            if (a.Length == 0) return true;
            // Nearly every node is small.
            byte[] one = new byte[Math.Min(1 << 16, a.Length)], two = new byte[one.Length];
            for (int read; (read = a.ReadAtLeast(one, one.Length, throwOnEndOfStream: false)) > 0;)
                if (b.ReadAtLeast(two.AsSpan(0, read), read, throwOnEndOfStream: false) != read || !one.AsSpan(0, read).SequenceEqual(two.AsSpan(0, read))) return false;
            return true;
        }
    }
}
