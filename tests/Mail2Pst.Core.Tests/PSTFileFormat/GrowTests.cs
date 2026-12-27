// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.PSTFileFormat;

public class GrowTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"m2p-grow-{Guid.NewGuid():N}.pst");
    public void Dispose() => File.Delete(_path);

    private void Fill(int parts)
    {
        var file = new PSTFile(_path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        file.BeginSavingChanges();
        while (file.Header.root.NumberOfAllocationMapPages < parts) AllocationHelper.AllocateSpaceForBlock(file, 8192);
        file.EndSavingChanges();
        file.CloseFile();
    }

    // 130 parts: the file then has its first FMap page, in part 128.
    [Fact]
    public void NewParts_HaveTheirPagesAndZeros()
    {
        PSTFile.CreateEmptyStore(_path);
        Fill(130);
        byte[] all = File.ReadAllBytes(_path);
        Assert.Equal(AllocationMapPage.FirstPageOffset + 130L * AllocationMapPage.MapppedLength, all.Length);
        for (int part = 1; part < 130; part++)
        {
            int at = AllocationMapPage.FirstPageOffset + part * AllocationMapPage.MapppedLength;
            int pages = part % 8 != 0 ? 1 : part == 128 ? 3 : 2;
            for (int page = 0; page < pages; page++)
            {
                byte type = all[at + page * 512 + PageTrailer.OffsetFromPageStart];
                Assert.Equal((byte)(page == 0 ? PageTypeName.ptypeAMap : page == 1 ? PageTypeName.ptypePMap : PageTypeName.ptypeFMap), type);
            }
            // Nothing was written to the blocks here.
            Assert.Equal(-1, all.AsSpan(at + pages * 512, AllocationMapPage.MapppedLength - pages * 512).IndexOfAnyExcept((byte)0));
        }
    }

    // Outlook looks for an allocation page only at its fixed place.
    [Fact]
    public void AFileWithBytesAtItsEnd_GetsTheNextPageAtItsPlace()
    {
        PSTFile.CreateEmptyStore(_path);
        using (var end = new FileStream(_path, FileMode.Append)) end.Write(new byte[100]);
        Fill(3);
        var file = new PSTFile(_path, FileAccess.Read);
        Assert.Equal((ulong)(AllocationMapPage.FirstPageOffset + 2 * AllocationMapPage.MapppedLength), file.Header.root.ibAMapLast);
        Assert.Equal((ulong)file.BaseStream.Length, file.Header.root.ibFileEOF);
        for (int part = 0; part < 3; part++)
        {
            AllocationMapPage page = AllocationMapPage.ReadAllocationMapPage(file, part);
            Assert.Equal(PageTypeName.ptypeAMap, page.pageTrailer.ptype);
            Assert.Equal((ulong)(AllocationMapPage.FirstPageOffset + part * AllocationMapPage.MapppedLength), page.BlockID.Value);
        }
        file.CloseFile();
    }
}
