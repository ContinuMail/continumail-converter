// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Vendor;

public class ManyFoldersTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"m2p-folders-{Guid.NewGuid():N}.pst");
    public void Dispose() => File.Delete(_path);

    // To make or save one folder read the table of all folders beside it, so twice as many took nearly four times the work.
    [Fact]
    public void AFolder_CostsTheSameWithManyBesideIt()
    {
        Make(50);
        long one = Make(300), four = Make(1200);
        Assert.True(four < 6 * one, $"{one / 300} bytes for each of 300 folders, {four / 1200} for each of 1,200");

        var file = new PSTFile(_path, FileAccess.Read);
        try
        {
            TableContext rows = file.TopOfPersonalFolders.GetHierarchyTable();
            List<PSTFolder> folders = file.TopOfPersonalFolders.GetChildFolders();
            Assert.Equal(Enumerable.Range(0, 1200).Select(i => "Folder " + i), folders.Select(f => f.DisplayName).Where(n => n.StartsWith("Folder ")));
            for (int row = 0; row < rows.RowCount; row++)
            {
                Assert.Equal(folders[row].DisplayName, rows.GetStringProperty(row, PropertyID.PidTagDisplayName));
                Assert.Equal(folders[row].DisplayName is "Folder 7" or "Folder 1100", rows.GetBooleanProperty(row, PropertyID.PidTagSubfolders));
            }
            Assert.NotNull(folders.Single(f => f.DisplayName == "Folder 7").FindChildFolder("Inside"));
        }
        finally { file.CloseFile(); }
    }

    private long Make(int count)
    {
        File.Delete(_path);
        PSTFile.CreateEmptyStore(_path);
        var file = new PSTFile(_path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            file.BeginSavingChanges();
            PSTFolder top = file.TopOfPersonalFolders;
            var made = new List<PSTFolder>();
            for (int i = 0; i < count; i++)
            {
                made.Add(top.CreateChildFolder("Folder " + i, FolderItemTypeName.Note));
                if (i % 500 != 499) continue;
                file.EndSavingChanges();      // the table is read again after this
                file.BeginSavingChanges();
            }
            foreach (int i in new[] { 7, 1100 }.Where(i => i < count)) made[i].CreateChildFolder("Inside", FolderItemTypeName.Note);
            foreach (PSTFolder folder in made) folder.SaveChanges();
            file.EndSavingChanges();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
        finally { file.CloseFile(); }
    }
}
