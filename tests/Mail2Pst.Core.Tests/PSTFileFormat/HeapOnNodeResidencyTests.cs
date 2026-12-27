// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.PSTFileFormat;

public class HeapOnNodeResidencyTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"m2p-hon-{Guid.NewGuid():N}.pst");
    private global::PSTFileFormat.PSTFile? _file;
    public void Dispose() { try { _file?.CloseFile(); } catch { } try { File.Delete(_path); } catch { } }

    [Fact]
    public void HeapResidency_AfterAllocations_ReportsDecodedCacheAndIndexCounts()
    {
        global::PSTFileFormat.PSTFile.CreateEmptyStore(_path);
        _file = new global::PSTFileFormat.PSTFile(_path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        _file.BeginSavingChanges();
        var heap = HeapOnNode.CreateNewHeap(_file);
        heap.AddItemToHeap(new byte[100]);
        heap.AddItemToHeap(new byte[200]);

        var (bufferCount, decodedBytes, freeIdx, blockAvail) = heap.HeapResidencyForTest();
        Assert.True(bufferCount >= 1);
        Assert.True(decodedBytes >= 300);
        Assert.True(freeIdx >= 0);
        Assert.True(blockAvail >= 0);
    }

    // There is one map for each 128 blocks, and each save wrote all of them again.
    [Fact]
    public void A_map_that_stays_the_same_is_not_written_again()
    {
        global::PSTFileFormat.PSTFile.CreateEmptyStore(_path);
        _file = new global::PSTFileFormat.PSTFile(_path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        _file.BeginSavingChanges();
        var heap = HeapOnNode.CreateNewHeap(_file);
        for (int i = 0; i < 2000; i++) heap.AddItemToHeap(new byte[3580]);
        heap.SaveChanges();
        heap.AddItemToHeap(new byte[10]);
        heap.SaveChanges();
        long before = heap.DataTree.BlockReallocationsForTest;
        heap.AddItemToHeap(new byte[10]);
        heap.SaveChanges();
        Assert.InRange(heap.DataTree.BlockReallocationsForTest - before, 1, 6);      // 8 maps in 1,000 blocks
    }

    // The contents table of a folder with 100,000 mails has about 5,000 blocks. All of them stayed in memory.
    [Fact]
    public void A_large_heap_does_not_stay_in_memory()
    {
        global::PSTFileFormat.PSTFile.CreateEmptyStore(_path);
        _file = new global::PSTFileFormat.PSTFile(_path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        _file.BeginSavingChanges();
        var heap = HeapOnNode.CreateNewHeap(_file);
        var ids = new System.Collections.Generic.List<HeapID>();
        for (int i = 0; i < 1200; i++) ids.Add(heap.AddItemToHeap(Item(i)));
        heap.SaveChanges();
        int blocks = heap.DataTree.DataBlockCount;
        Assert.True(blocks > 500, $"{blocks} blocks");
        Assert.InRange(heap.HeapResidencyForTest().bufferCount, 1, HeapOnNode.MostBlocksInMemory);

        // It can still be changed.
        heap.RemoveItemFromHeap(ids[3]);
        ids[3] = heap.AddItemToHeap(Item(3));
        ids[700] = heap.ReplaceHeapItem(ids[700], Item(700));
        ids.Add(heap.AddItemToHeap(Item(1200)));
        heap.SaveChanges();
        var id = new NodeID(0x2000 << 5 | (uint)NodeTypeName.NID_TYPE_LTP);
        _file.NodeBTree.InsertNodeEntry(id, heap.DataTree, null, new NodeID(0));
        _file.EndSavingChanges();
        _file.CloseFile();

        _file = new global::PSTFileFormat.PSTFile(_path, FileAccess.Read);
        heap = _file.GetNode(id).Heap;
        for (int i = 0; i < ids.Count; i++)
        {
            Assert.Equal(Item(i), heap.GetHeapItem(ids[i]));
            Assert.InRange(heap.HeapResidencyForTest().bufferCount, 1, HeapOnNode.MostBlocksInMemory);
        }

        static byte[] Item(int i)
        {
            var item = new byte[3000];
            new Random(i).NextBytes(item);
            return item;
        }
    }
}
