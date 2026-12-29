// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.IO;
using System.Linq;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Vendor;

/// <summary>Looking up what lies below an item. A reader does it several times for each mail.</summary>
public class SubnodeLookupTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"m2p-subnode-{Guid.NewGuid():N}.pst");
    private readonly PSTFile _file;

    public SubnodeLookupTests()
    {
        PSTFile.CreateEmptyStore(_path);
        _file = new PSTFile(_path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        _file.BeginSavingChanges();
    }

    public void Dispose() { _file.CloseFile(); File.Delete(_path); }

    private SubnodeBTree Tree(int count)
    {
        var tree = new SubnodeBTree(_file);
        for (uint i = 1; i <= count; i++) tree.InsertSubnodeEntry(new NodeID(i * 32 + 5), null, null);
        return tree;
    }

    [Theory]
    [InlineData(300)]    // one block
    [InlineData(900)]    // a list above three
    public void An_entry_that_is_changed_by_the_caller_does_not_change_the_tree(int count)
    {
        SubnodeBTree tree = Tree(count);
        foreach (uint i in new[] { 1, count / 2, count }.Select(i => (uint)i * 32 + 5))
        {
            SubnodeLeafEntry entry = tree.GetLeafEntry(i);
            Assert.Equal((i, 0UL, 0UL), (entry.nid.Value, entry.bidData.Value, entry.bidSub.Value));
            entry.bidData = new BlockID(4711);
            tree.FindLeafBlock(i).rgentries.Clear();
            Assert.Equal(0UL, tree.GetLeafEntry(i).bidData.Value);
        }
        Assert.Null(tree.GetLeafEntry(7));
        Assert.Null(tree.GetLeafEntry((uint)count * 32 + 37));
    }

    [Fact]
    public void A_lookup_does_not_copy_the_other_entries()
    {
        SubnodeBTree tree = Tree(300);
        tree.GetLeafEntry(37);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) tree.GetLeafEntry(37);
        long each = (GC.GetAllocatedBytesForCurrentThread() - before) / 100;
        Assert.True(each < 1_000, $"{each} bytes for each lookup");
    }
}
