// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using System.Linq;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.PSTFileFormat;

/// <summary>The allocation pages are written when the header says that they are valid, not for every block.</summary>
public class AllocationPagesTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"m2p-pages-{Guid.NewGuid():N}.pst");
    public void Dispose() => File.Delete(_path);

    private PSTFile Open() => new(_path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);

    // What the file says must be what is allocated, also in the FMap page (part 128 and later) and after space was freed.
    [Fact]
    public void AfterSaving_TheFileHasEveryAllocation()
    {
        PSTFile.CreateEmptyStore(_path);
        PSTFile file = Open();
        var random = new Random(3);
        var kept = new System.Collections.Generic.List<(long At, int Length)>();
        for (int round = 0; round < 6; round++)
        {
            file.BeginSavingChanges();
            for (int i = 0; i < 1000; i++)
            {
                int length = random.Next(4) == 0 ? 64 * random.Next(1, 129) : 8192;
                kept.Add((AllocationHelper.AllocateSpaceForBlock(file, length), length));
                if (random.Next(5) != 0) continue;
                int at = random.Next(kept.Count);
                AllocationHelper.FreeAllocation(file, kept[at].At, kept[at].Length);
                kept.RemoveAt(at);
            }
            file.EndSavingChanges();
            Check();
            if (round % 2 == 0) continue;
            file.CloseFile();       // the next round reads the pages again
            file = Open();
        }
        file.CloseFile();

        void Check()
        {
            int parts = file.Header.root.NumberOfAllocationMapPages;
            long free = 0;
            for (int part = 0; part < parts; part++)
            {
                AllocationMapPage page = AllocationMapPage.ReadAllocationMapPage(file, part);
                Assert.Equal(PSTCRCCalculation.ComputeCRC(page.GetBytes(page.BlockID.Value), 496), page.pageTrailer.dwCRC);
                free += page.GetFreeByteCount();
                int most = Math.Min(255, page.GetMaxContiguousSpace() / 64), index = FreeMapPage.GetFreeMapPageIndex(part);
                Assert.Equal(most, index < 0 ? file.Header.rgbFM[part] : FreeMapPage.ReadFreeMapPage(file, index).rgbFMapBits[FreeMapPage.GetFreeMapEntryIndex(part)]);
            }
            Assert.Equal((ulong)free, file.Header.root.cbAMapFree);
            foreach (var (at, length) in kept)
            {
                long inside = at - AllocationMapPage.FirstPageOffset;
                AllocationMapPage page = file.AMapCache[(int)(inside / AllocationMapPage.MapppedLength)];
                for (int unit = (int)(inside % AllocationMapPage.MapppedLength) / 64, end = unit + length / 64; unit < end; unit++)
                    Assert.NotEqual(0, page.rgbAMapBits[unit / 8] & (0x80 >> unit % 8));
            }
        }
    }

    // One page for each 248 KB of the file was in memory. Now only those with free space are.
    [Fact]
    public void PagesWithoutFreeSpace_TakeNoMemory()
    {
        PSTFile.CreateEmptyStore(_path);
        PSTFile file = Open();
        file.BeginSavingChanges();
        long first = 0;
        while (file.Header.root.NumberOfAllocationMapPages < 40) first = AllocationHelper.AllocateSpaceForBlock(file, 64);
        file.EndSavingChanges();
        Assert.True(file.AMapCache.Values.Distinct().Count() <= 3);

        // The page that gets free space becomes its own again, and the others do not change.
        file.BeginSavingChanges();
        long middle = AllocationMapPage.FirstPageOffset + 20L * AllocationMapPage.MapppedLength + 4096;
        AllocationHelper.FreeAllocation(file, middle, 64);
        Assert.Equal(0, file.AMapMaxFreeGeneral[19]);
        Assert.Equal(middle, AllocationHelper.AllocateSpaceForBlock(file, 64));
        Assert.True(AllocationHelper.AllocateSpaceForBlock(file, 64) > first);
        file.EndSavingChanges();
        file.CloseFile();
    }

    // 1,300 parts in three groups. Every place must be the first one that a look at all pages finds.
    [Fact]
    public void TheSearchByGroups_FindsTheFirstPlace()
    {
        PSTFile.CreateEmptyStore(_path);
        PSTFile file = Open();
        file.BeginSavingChanges();
        while (file.Header.root.NumberOfAllocationMapPages < 1300) AllocationHelper.AllocateSpaceForBlock(file, 8192);
        var random = new Random(9);
        for (int i = 0; i < 4000; i++)
        {
            if (random.Next(3) == 0)
            {
                long at = AllocationMapPage.FirstPageOffset + (long)random.Next(1300) * AllocationMapPage.MapppedLength + 2048 + 64 * random.Next(3700);
                AllocationHelper.FreeAllocation(file, at, 64 * random.Next(1, 30));
                continue;
            }
            bool page = random.Next(3) == 0;
            int length = page ? 512 : 64 * random.Next(1, 129), part = 0;
            var free = page ? file.AMapMaxFreeAligned : file.AMapMaxFreeGeneral;
            while (part < free.Count && free[part] < length) part++;
            long found = page ? AllocationHelper.AllocateSpaceForPage(file) : AllocationHelper.AllocateSpaceForBlock(file, length);
            Assert.Equal(part, (found - AllocationMapPage.FirstPageOffset) / AllocationMapPage.MapppedLength);
        }
        for (int part = 0; part < file.AMapCache.Count; part++)
        {
            Assert.Equal(file.AMapCache[part].GetMaxContiguousSpace(), file.AMapMaxFreeGeneral[part]);
            Assert.Equal(file.AMapCache[part].GetMaxAlignedContiguousSpace(), file.AMapMaxFreeAligned[part]);
        }
        file.CloseFile();
    }
}
