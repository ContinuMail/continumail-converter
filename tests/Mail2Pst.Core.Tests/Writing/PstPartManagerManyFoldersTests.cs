// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Writing;

public class PstPartManagerManyFoldersTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    // For each new folder the names of all folders beside it were read from the file.
    [Fact]
    public void ANewFolder_DoesNotReadTheNamesOfAllOthers()
    {
        Make("warm", 50);
        long one = Make("one", 300), four = Make("four", 1200);
        Assert.True(four < 10 * one, $"{one / 300} bytes for each of 300 folders, {four / 1200} for each of 1,200");
    }

    // The template has a folder of its own, and a path that was used before leads to the same folder.
    [Fact]
    public void AFolderThatIsThere_IsUsedAgain()
    {
        var parts = Parts("a");
        parts.Begin([.. new[] { "A/B", "A/C", "a/B", "A", "A/B/D" }.Select(p => new FolderToPrecreate(p.Split('/'), FolderItemTypeName.Note))]);
        parts.Finish();
        parts.Close();
        var file = new PSTFile(Path.Combine(_dir, "a.pst"), FileAccess.Read);
        try
        {
            string[] Names(PSTFolder folder) => [.. folder.GetChildFolders().Select(f => f.DisplayName)];
            PSTFolder top = file.TopOfPersonalFolders;
            Assert.Equal(["A", "a"], Names(top).Where(n => n is "A" or "a"));
            Assert.Equal(["B", "C"], Names(top.FindChildFolder("A")));
            Assert.Equal(["D"], Names(top.FindChildFolder("A").FindChildFolder("B")));
            Assert.Equal(["B"], Names(top.FindChildFolder("a")));
            Assert.Equal(Names(top).Length, Names(top).Distinct().Count());
        }
        finally { file.CloseFile(); }
    }

    private PstPartManager Parts(string name) => new(name, _dir, long.MaxValue, 500, (_, _, _) => { }, (_, _, _) => { });

    private long Make(string name, int count)
    {
        var parts = Parts(name);
        long before = GC.GetAllocatedBytesForCurrentThread();
        parts.Begin([.. Enumerable.Range(0, count).Select(i => new FolderToPrecreate(["Folder " + i], FolderItemTypeName.Note))]);
        long used = GC.GetAllocatedBytesForCurrentThread() - before;
        parts.Finish();
        parts.Close();
        return used;
    }
}
