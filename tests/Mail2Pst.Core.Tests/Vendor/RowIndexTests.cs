// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Vendor;

/// <summary>The index from the ID of a row to its place. A row is nearly always added with an ID after all others.</summary>
public class RowIndexTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"m2p-rows-{Guid.NewGuid():N}.pst");
    private readonly PSTFile _file;

    public RowIndexTests()
    {
        PSTFile.CreateEmptyStore(_path);
        _file = new PSTFile(_path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        _file.BeginSavingChanges();
    }

    public void Dispose() { _file.CloseFile(); File.Delete(_path); }

    private TableContext Table() => _file.TopOfPersonalFolders.CreateChildFolder("Folder", FolderItemTypeName.Note).GetContentsTable();

    // Every list of the index and every leaf, from the first to the last, with the bytes as they are in the heap.
    private static List<string> Tree(HeapOnNode heap, HeapID header)
    {
        var result = new List<string>();
        var top = new BTreeOnHeapHeader(heap.GetHeapItem(header));
        void Walk(HeapID id, int level)
        {
            byte[] bytes = heap.GetHeapItem(id);
            if (level > 0)
            {
                // The heap IDs differ between two heaps, the keys do not.
                result.Add($"{level}: " + string.Join(' ', Enumerable.Range(0, bytes.Length / 8).Select(i => BitConverter.ToUInt32(bytes, 8 * i))));
                for (int at = 0; at < bytes.Length; at += 8) Walk(new HeapID(bytes, at + 4), level - 1);
            }
            else result.Add("0: " + Convert.ToHexString(bytes));
        }
        if (!top.hidRoot.IsEmpty) Walk(top.hidRoot, top.bIdxLevels);
        return result;
    }

    private static HeapID IndexOf(TableContext table) => new TableContextInfo(table.Heap.GetHeapItem(table.Heap.HeapHeader.hidUserRoot)).hidRowIndex;

    [Theory]
    [InlineData(0)]      // only growing
    [InlineData(3)]      // every third one belongs somewhere before
    [InlineData(500)]
    public void The_index_is_the_one_that_the_general_way_makes(int everyOther)
    {
        TableContext table = Table(), general = _file.TopOfPersonalFolders.CreateChildFolder("Other", FolderItemTypeName.Note).GetContentsTable();
        var random = new Random(4);
        var used = new HashSet<uint>();
        uint next = 1_000_000;
        for (int i = 0; i < 3000; i++)
        {
            uint id = everyOther > 0 && i % everyOther == everyOther - 1 ? (uint)random.Next(1, (int)next) : next += (uint)random.Next(1, 90);
            if (!used.Add(id)) continue;
            int row = table.AddRow(id);
            new BTreeOnHeap<TableContextRowID>(general.Heap, IndexOf(general)).AddRecord(new TableContextRowID(id, (uint)row));
            if (i % 250 == 0) { table.Heap.FlushToDataTree(); general.Heap.FlushToDataTree(); }
        }
        List<string> tree = Tree(table.Heap, IndexOf(table));
        Assert.True(tree.Count > 8, "the index has only one leaf");
        Assert.Equal(Tree(general.Heap, IndexOf(general)), tree);
    }

    // An ID that is there already is no error. The general way puts the new entry before the old one.
    [Theory]
    [InlineData(20)]
    [InlineData(1000)]     // more than one leaf
    public void An_ID_that_is_given_twice_goes_where_the_general_way_puts_it(int rows)
    {
        TableContext table = Table(), general = _file.TopOfPersonalFolders.CreateChildFolder("Other", FolderItemTypeName.Note).GetContentsTable();
        foreach (uint id in Enumerable.Range(1, rows).Append(rows).Append(rows + 1).Select(i => (uint)i * 32))
        {
            int row = table.AddRow(id);
            new BTreeOnHeap<TableContextRowID>(general.Heap, IndexOf(general)).AddRecord(new TableContextRowID(id, (uint)row));
        }
        Assert.Equal(rows + 2, table.RowCount);
        Assert.Equal(Tree(general.Heap, IndexOf(general)), Tree(table.Heap, IndexOf(table)));
    }

    [Fact]
    public void A_new_row_does_not_read_all_rows_of_the_last_leaf()
    {
        TableContext table = Table();
        for (uint i = 1; i <= 2000; i++) table.AddRow(i * 32);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (uint i = 2001; i <= 2200; i++) table.AddRow(i * 32);
        long each = (GC.GetAllocatedBytesForCurrentThread() - before) / 200;
        Assert.True(each < 35_000, $"{each} bytes for each row");
    }
}
