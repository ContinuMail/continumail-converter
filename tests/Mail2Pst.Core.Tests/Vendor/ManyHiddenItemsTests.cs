// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Vendor;

public class ManyHiddenItemsTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"m2p-hidden-{Guid.NewGuid():N}.pst");
    public void Dispose() => File.Delete(_path);

    // For each hidden item, such as a saved search, the table of all of them was read again.
    [Fact]
    public void ToReadAHiddenItem_CostsTheSameWithManyBesideIt()
    {
        Read(20);
        long one = Read(150), four = Read(600);
        Assert.True(four < 6 * one, $"{one / 150} bytes for each of 150 items, {four / 600} for each of 600");
    }

    private long Read(int count)
    {
        File.Delete(_path);
        PSTFile.CreateEmptyStore(_path);
        var file = new PSTFile(_path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            file.BeginSavingChanges();
            PSTFolder top = file.TopOfPersonalFolders;
            for (int i = 0; i < count; i++)
            {
                MessageObject item = MessageObject.CreateNewAssociatedMessage(file, FolderItemTypeName.Note, top.NodeID);
                item.PC.SetStringProperty(PropertyID.PidTagSubject, $"Item {i} " + new string('x', 100));
                item.SaveChanges();
                top.AddAssociatedMessage(item);
            }
            // The table is not kept in a file that is written, so the new items are there at once.
            Assert.Equal(count, top.AssociatedMessageCount);
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }

        file = new PSTFile(_path, FileAccess.Read);
        try
        {
            PSTFolder top = file.TopOfPersonalFolders;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < top.AssociatedMessageCount; i++)
                Assert.StartsWith($"Item {i} ", top.GetAssociatedMessage(i).PC.GetStringProperty(PropertyID.PidTagSubject));
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
        finally { file.CloseFile(); }
    }
}
