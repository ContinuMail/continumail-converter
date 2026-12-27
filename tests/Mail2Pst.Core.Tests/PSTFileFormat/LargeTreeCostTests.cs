// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.PSTFileFormat;

/// <summary>A tree over 8.3 MB has a second level of lists. The contents table of a large folder is such a tree.</summary>
public class LargeTreeCostTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"m2p-tree-{Guid.NewGuid():N}.pst");
    public void Dispose() => File.Delete(_path);

    // It is saved every 500 mails. Copying a list of 1,021 IDs for each of its blocks made that 41 KB for each block.
    [Fact]
    public void SavingOneChange_DoesNotCopyTheListsForEachBlock()
    {
        const int blocks = 2500;
        PSTFile.CreateEmptyStore(_path);
        var file = new PSTFile(_path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        file.BeginSavingChanges();
        var tree = new DataTree(file);
        tree.UpdateDataBlock(0, new byte[DataBlock.MaximumDataLength]);
        for (int i = 1; i < blocks; i++) tree.AddDataBlock(new byte[DataBlock.MaximumDataLength]);
        tree.SaveChanges();

        long before = GC.GetAllocatedBytesForCurrentThread();
        byte[] last = tree.GetDataBlock(blocks - 1).Data;
        last[5] = 7;
        tree.UpdateDataBlock(blocks - 1, last);
        tree.SaveChanges();
        long used = GC.GetAllocatedBytesForCurrentThread() - before;
        file.NodeBTree.InsertNodeEntry(new NodeID(0x200001), tree, null, new NodeID(0));
        file.EndSavingChanges();
        file.CloseFile();
        Assert.True(used < 1_000_000, $"{used}");

        file = new PSTFile(_path, FileAccess.Read);
        byte[] data = file.GetNode(0x200001).DataTree.GetData();
        file.CloseFile();
        Assert.Equal(blocks * DataBlock.MaximumDataLength, data.Length);
        Assert.Equal((blocks - 1) * DataBlock.MaximumDataLength + 5, data.AsSpan().IndexOfAnyExcept((byte)0));
    }
}
