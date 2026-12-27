// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.PSTFileFormat;

public class BufferedBTreePageStoreResidencyTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"m2p-page-{Guid.NewGuid():N}.pst");
    private global::PSTFileFormat.PSTFile? _file;
    public void Dispose() { try { _file?.CloseFile(); } catch { } try { File.Delete(_path); } catch { } }

    [Fact]
    public void PageResidency_OnFreshStore_BlockBtreeHasPages_Bytes512Each()
    {
        global::PSTFileFormat.PSTFile.CreateEmptyStore(_path);
        _file = new global::PSTFileFormat.PSTFile(_path, FileAccess.Read, WriterCompatibilityMode.Outlook2007RTM);
        // Look something up, so that pages are read. The property alone reads none, and 0 * 512 == 0 proves nothing.
        Assert.NotNull(_file.TopOfPersonalFolders.DisplayName);
        var (count, bytes, _) = _file.BlockBTree.PageBufferResidencyForTest();
        Assert.True(count > 0);
        Assert.Equal(count * 512L, bytes);
    }

    // A PST of 50 GB has hundreds of thousands of index pages. Letting them go must change nothing in the file.
    [Fact]
    public void FewPagesInMemory_GiveTheSameFile()
    {
        global::PSTFileFormat.PSTFile.CreateEmptyStore(_path);
        byte[] empty = File.ReadAllBytes(_path);
        byte[] all = Write(int.MaxValue, out int most);
        byte[] few = Write(8, out int least);
        Assert.True(most > 200, $"{most}");
        Assert.True(least < 8, $"{least}");
        Assert.True(all.AsSpan().SequenceEqual(few));

        _file = new global::PSTFileFormat.PSTFile(_path, FileAccess.Read, WriterCompatibilityMode.Outlook2007RTM);
        _file.BlockBTree.MostPages = 8;
        for (int i = 0; i < Entries; i++)
        {
            Assert.Equal(i % 8000 + 1, _file.FindBlockEntryByBlockID(Id(i)).cb);
            Assert.True(_file.BlockBTree.PageBufferResidencyForTest().count <= 8);
        }

        byte[] Write(int limit, out int count)
        {
            File.WriteAllBytes(_path, empty);
            var file = new global::PSTFileFormat.PSTFile(_path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            file.BlockBTree.MostPages = file.NodeBTree.MostPages = limit;
            for (int i = 0; i < Entries;)
            {
                file.BeginSavingChanges();
                for (int n = 0; n < 50; n++, i++) file.BlockBTree.InsertBlockEntry(new BlockID(Id(i)), 0x5000 + 64 * i, i % 8000 + 1);
                // An older page is changed again after it was let go.
                file.BlockBTree.UpdateBlockEntry(new BlockID(Id(i / 2)), 3);
                file.EndSavingChanges();
            }
            count = file.BlockBTree.PageBufferResidencyForTest().count;
            file.CloseFile();
            return File.ReadAllBytes(_path);
        }
    }

    private const int Entries = 5000;
    private static ulong Id(int i) => 0x100000UL + 4UL * (ulong)((i * 7919L) % Entries);     // not in order
}
