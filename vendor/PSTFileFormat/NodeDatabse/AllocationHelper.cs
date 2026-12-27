/* Copyright (C) 2012-2016 ROM Knowledgeware. All rights reserved.
 *
 * You can redistribute this program and/or modify it under the terms of
 * the GNU Lesser Public License as published by the Free Software Foundation,
 * either version 3 of the License, or (at your option) any later version.
 *
 * Maintainer: Tal Aloni <tal@kmrom.com>
 */
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PSTFileFormat
{
    public class AllocationHelper
    {
        public const int MaxAllocationLength = 8192;

        /// <summary>
        /// Caller must call ValidateAllocationMap() when done
        /// </summary>
        public static long AllocateSpaceForPage(PSTFile file)
        {
            return AllocateSpace(file, Page.Length, true);
        }

        /// <summary>
        /// Caller must call ValidateAllocationMap() when done
        /// </summary>
        public static long AllocateSpaceForBlock(PSTFile file, int allocationLength)
        {
            return AllocateSpace(file, allocationLength, false);
        }

        /// <returns>Offset of space allocated</returns>
        private static long AllocateSpace(PSTFile file, int allocationLength, bool pageAligned)
        {
            if (allocationLength > MaxAllocationLength)
            {
                throw new Exception("Invalid allocation length requested");
            }

            EnsureAMapCache(file);

            AllocationMapPage targetPage;
            int targetPageIndex;
            int targetPageStartOffset;
            while (true)
            {
                targetPageIndex = FindFirstPageWithSpace(file, allocationLength, pageAligned);
                if (targetPageIndex < 0)
                {
                    // no space was found within existing pages
                    targetPageIndex = file.AMapCache.Count;
                    GrowPST(file, targetPageIndex);
                }

                targetPage = file.AMapCache[targetPageIndex];
                targetPageStartOffset = targetPage.FindContiguousSpace(allocationLength, pageAligned);
                if (targetPageStartOffset > 0) // 0 is allocated to the AMAP itself and is not a valid value
                {
                    break;
                }

                // The free-space index reported room on this page but FindContiguousSpace
                // disagrees. This should not happen if the index is kept in sync (see
                // docs/superpowers/specs/2026-06-13-allocationhelper-amap-cache-design.md);
                // refresh this page's entries and retry from scratch. FindContiguousSpace
                // remains the final authority on placement, not the index.
                RefreshFreeSpaceIndex(file, targetPageIndex);
            }

            targetPage.AllocateSpace(targetPageStartOffset, allocationLength);
            RefreshFreeSpaceIndex(file, targetPageIndex);

            file.Header.root.cbAMapFree -= (uint)allocationLength;

            //InvalidatePMap(file);
            //InvalidateDList(file);
            return AllocationMapPage.FirstPageOffset + (long)targetPageIndex * AllocationMapPage.MapppedLength + targetPageStartOffset;
        }

        /// <summary>
        /// Returns the index of the first AMap page whose cached free-space index reports
        /// enough contiguous space for <paramref name="allocationLength"/>, or -1 if none
        /// of the currently-known pages can satisfy the request (caller must grow the file).
        /// </summary>
        private static int FindFirstPageWithSpace(PSTFile file, int allocationLength, bool pageAligned)
        {
            List<int> maxFree = pageAligned ? file.AMapMaxFreeAligned : file.AMapMaxFreeGeneral;
            // ContinuMail modification: a PST of 50 GB has 200,000 of these pages. First the group is searched, then the page in it.
            int group = CollectionsMarshal.AsSpan(pageAligned ? file.AMapGroupFreeAligned : file.AMapGroupFreeGeneral).IndexOfAnyInRange(allocationLength, int.MaxValue);
            return group < 0 ? -1 : group * PSTFile.AMapGroup + Group(maxFree, group).IndexOfAnyInRange(allocationLength, int.MaxValue);
        }

        private static ReadOnlySpan<int> Group(List<int> values, int group)
        {
            int start = group * PSTFile.AMapGroup;
            return CollectionsMarshal.AsSpan(values).Slice(start, Math.Min(PSTFile.AMapGroup, values.Count - start));
        }

        private static void SetFree(PSTFile file, int pageIndex, AllocationMapPage page)
        {
            SetFree(file.AMapGroupFreeGeneral, file.AMapMaxFreeGeneral, pageIndex, page.GetMaxContiguousSpace());
            SetFree(file.AMapGroupFreeAligned, file.AMapMaxFreeAligned, pageIndex, page.GetMaxAlignedContiguousSpace());
        }

        private static void SetFree(List<int> groups, List<int> values, int pageIndex, int value)
        {
            int group = pageIndex / PSTFile.AMapGroup, old = -1;
            if (pageIndex == values.Count)
            {
                values.Add(value);
            }
            else
            {
                old = values[pageIndex];
                values[pageIndex] = value;
            }
            if (group == groups.Count)
            {
                groups.Add(value);
            }
            else if (value >= groups[group])
            {
                groups[group] = value;
            }
            else if (old == groups[group])      // it may have been the only one with so much
            {
                int most = 0;
                foreach (int other in Group(values, group))
                {
                    most = Math.Max(most, other);
                }
                groups[group] = most;
            }
        }

        /// <summary>
        /// Recomputes the free-space index entries for a single AMap page from its
        /// current (cached, in-memory) bitmap.
        /// </summary>
        private static void RefreshFreeSpaceIndex(PSTFile file, int pageIndex)
        {
            AllocationMapPage page = file.AMapCache[pageIndex];
            SetFree(file, pageIndex, page);
            file.AMapChanged.Add(pageIndex);
        }

        // ContinuMail modification: a changed page is written once, before the header says that the pages are valid, and not
        // for every block. Until then the header says that they are not, and Outlook would make them again.
        private static void WriteChangedPages(PSTFile file)
        {
            FreeMapPage fmap = null;
            int fmapPageIndex = -1;
            foreach (int pageIndex in file.AMapChanged)
            {
                AllocationMapPage page = file.AMapCache[pageIndex];
                page.WriteAllocationMapPage(file, pageIndex);
                file.AMapFree[pageIndex] = page.GetFreeByteCount();
                if (file.AMapFree[pageIndex] == 0)
                {
                    file.AMapCache[pageIndex] = AllocationMapPage.Full;
                }

                byte fMax = (byte)Math.Min(255, file.AMapMaxFreeGeneral[pageIndex] / 64);
                int index = FreeMapPage.GetFreeMapPageIndex(pageIndex);
                if (index < 0)
                {
                    file.Header.rgbFM[FreeMapPage.GetFreeMapEntryIndex(pageIndex)] = fMax;
                    continue;
                }
                if (index != fmapPageIndex)
                {
                    fmap?.WriteFreeMapPage(file, fmapPageIndex);
                    fmap = FreeMapPage.ReadFreeMapPage(file, index);
                    fmapPageIndex = index;
                }
                fmap.rgbFMapBits[FreeMapPage.GetFreeMapEntryIndex(pageIndex)] = fMax;
            }
            fmap?.WriteFreeMapPage(file, fmapPageIndex);
            file.AMapChanged.Clear();
        }

        /// <summary>
        /// Lazily populates the in-memory AMap page cache and free-space index the first
        /// time this PSTFile is used for allocation/free. Subsequent calls extend the
        /// cache only if the file grew without going through this class, which should not
        /// normally happen (see docs/superpowers/specs/2026-06-13-allocationhelper-amap-cache-design.md).
        /// </summary>
        private static void EnsureAMapCache(PSTFile file)
        {
            if (file.AMapCache == null)
            {
                file.AMapCache = new Dictionary<int, AllocationMapPage>();
                file.AMapMaxFreeGeneral = new List<int>();
                file.AMapMaxFreeAligned = new List<int>();
                file.AMapGroupFreeGeneral = new List<int>();
                file.AMapGroupFreeAligned = new List<int>();
                file.AMapFree = new List<int>();
                file.AMapChanged = new SortedSet<int>();
            }

            int numberOfPages = file.Header.root.NumberOfAllocationMapPages;
            // ContinuMail fix (2026-12-27): the header of a damaged file can name millions of maps that are not there.
            if (file.AMapCache.Count < numberOfPages &&
                AllocationMapPage.FirstPageOffset + (numberOfPages - 1L) * AllocationMapPage.MapppedLength + Page.Length > file.BaseStream.Length)
            {
                throw new System.IO.InvalidDataException("The last allocation map is outside the file");
            }
            for (int index = file.AMapCache.Count; index < numberOfPages; index++)
            {
                AllocationMapPage page = AllocationMapPage.ReadAllocationMapPage(file, index);
                // ContinuMail fix (2026-12-27): the first eight bits are the map itself and always set ([MS-PST] 2.2.2.7.2.1).
                // AllocateSpace cannot use that place, and looked for another one without end.
                if (page.rgbAMapBits[0] != 0xFF)
                {
                    throw new System.IO.InvalidDataException("An allocation map says that its own page is free");
                }
                int free = page.GetFreeByteCount();
                file.AMapCache[index] = free == 0 ? AllocationMapPage.Full : page;
                file.AMapFree.Add(free);
                SetFree(file, index, page);
            }
        }

        /*
        private static void InvalidatePMap(PSTFile file)
        {
            file.BaseStream.Seek(PMapPage.FirstPageOffset, SeekOrigin.Begin);
            PMapPage pmap = PMapPage.GetFilledPMapPage();
            byte[] buffer = pmap.GetBytes(PMapPage.FirstPageOffset);
            file.BaseStream.Write(buffer, 0, buffer.Length);
        }

        private static void InvalidateDList(PSTFile file)
        {
            file.BaseStream.Seek(DensityListPage.FirstPageOffset, SeekOrigin.Begin);
            byte[] buffer = new byte[Page.Length];
            file.BaseStream.Write(buffer, 0, buffer.Length);
        }*/

        private static AllocationMapPage GrowPST(PSTFile file, int newPageIndex)
        {
            // The PST file MUST grow at integer multiples of the number of bytes mapped by an AMap
            // ContinuMail fix (2026-12-27): from the number of the map, not from the length of the file. A file with more bytes behind it
            // got its maps in places where no reader looks ([MS-PST] 2.2.2.7.2).
            ulong oldLength = (ulong)AllocationMapPage.FirstPageOffset + (ulong)newPageIndex * AllocationMapPage.MapppedLength;
            ulong newLength = oldLength + AllocationMapPage.MapppedLength;
            AllocationMapPage amap = new AllocationMapPage();
            int freeSpaceInAMap = AllocationMapPage.MapppedLength - 512;
            byte[] buffer = new byte[3 * Page.Length];
            if (newPageIndex % 8 == 0)
            {
                // We need to write a PMap for backward compatibility
                PMapPage pmap = PMapPage.GetFilledPMapPage();
                ulong pmapOffset = PMapPage.FirstPageOffset + (ulong)(newPageIndex / 8) * PMapPage.MapppedLength;
                Array.Copy(pmap.GetBytes(pmapOffset), 0, buffer, 512, Page.Length);

                // Allocate the PMap out of the AMap
                amap.AllocateSpace(512, 512);
                freeSpaceInAMap -= 512;

                if (newPageIndex >= 128 && FreeMapPage.GetFreeMapEntryIndex(newPageIndex) == 0)
                {
                    // We need to write an FMap for backward compatibility
                    FreeMapPage fmap = new FreeMapPage();
                    fmap.rgbFMapBits[0] = 255;
                    int fmapPageIndex = FreeMapPage.GetFreeMapPageIndex(newPageIndex);
                    ulong fmapOffset = FreeMapPage.FirstPageOffset + (ulong)fmapPageIndex * FreeMapPage.MapppedLength;
                    Array.Copy(fmap.GetBytes(fmapOffset), 0, buffer, 1024, Page.Length);

                    // Allocate the FMap out of the AMap
                    amap.AllocateSpace(1024, 512);
                    freeSpaceInAMap -= 512;
                }

                // FPMap page will always follow an FMap page
                if (newPageIndex >= (128 * 64) && FPMapPage.GetFPMapEntryIndex(newPageIndex) == 0)
                {
                    // We need to write a FPMap for backward compatibility
                    FPMapPage fpmap = new FPMapPage();
                    int fpmapPageIndex = FPMapPage.GetFPMapPageIndex(newPageIndex);
                    ulong fpmapOffset = FPMapPage.FirstPageOffset + (ulong)fpmapPageIndex * FPMapPage.MapppedLength;
                    // ContinuMail fix (2026-07-08): FMap is always absent at an FPMap interval, so the
                    // FPMap packs into the +1024 slot (matching FPMapPage.FirstPageOffset), not +1536.
                    Array.Copy(fpmap.GetBytes(fpmapOffset), 0, buffer, 1024, Page.Length);

                    // Allocate the FPMap out of the AMap
                    amap.AllocateSpace(1024, 512);
                    freeSpaceInAMap -= 512;
                }
            }
            Array.Copy(amap.GetBytes(oldLength), 0, buffer, 0, AllocationMapPage.Length);
            // ContinuMail modification: the file gets its new length, and only the pages above are written. The rest reads as
            // zeros. Writing them made every byte of the file be written twice.
            if (file.BaseStream.Length < (long)newLength)
            {
                file.BaseStream.SetLength((long)newLength);
            }
            file.BaseStream.Seek((long)oldLength, SeekOrigin.Begin);
            file.BaseStream.Write(buffer, 0, buffer.Length);
            file.Header.root.ibFileEOF = newLength;
            file.Header.root.ibAMapLast = oldLength;
            file.Header.root.cbAMapFree += (ulong)freeSpaceInAMap;
            // ContinuMail: mark the newly-grown AMap's header free-map entry as present/free
            // (rgbFM[i]=0xFF for every AMap that exists), matching a scanpst-perfected store.
            // WriteChangedPages refines it after the first allocation; FMap pages cover indices >= 128.
            if (newPageIndex < 128) { file.Header.rgbFM[newPageIndex] = 0xFF; }
            file.Header.WriteToStream(file.BaseStream, file.WriterCompatibilityMode);

            file.AMapCache[newPageIndex] = amap;
            file.AMapFree.Add(freeSpaceInAMap);
            SetFree(file, newPageIndex, amap);

            return amap;
        }

        public static void FreePageAllocation(PSTFile file, long offset)
        {
            FreeAllocation(file, offset, Page.Length);
        }

        /// <param name="offset">Within the PST file</param>
        public static void FreeAllocation(PSTFile file, long offset, int allocationLength)
        {
            EnsureAMapCache(file);

            int numberOfPages = file.Header.root.NumberOfAllocationMapPages;

            if (offset < AllocationMapPage.FirstPageOffset)
            {
                throw new ArgumentException("Allocation offset to free cannot be before the first AMAP");
            }

            int pageIndex = (int)((offset - AllocationMapPage.FirstPageOffset) / AllocationMapPage.MapppedLength);
            if (pageIndex >= numberOfPages)
            {
                throw new ArgumentException("Allocation offset to free cannot be after the area mapped by the last AMAP");
            }

            AllocationMapPage page = file.AMapCache[pageIndex];
            if (page == AllocationMapPage.Full)
            {
                file.AMapCache[pageIndex] = page = AllocationMapPage.NewFull();
            }
            int pageStartOffset = (int)((offset - AllocationMapPage.FirstPageOffset) % AllocationMapPage.MapppedLength);
            if (pageStartOffset < AllocationMapPage.Length)
            {
                throw new ArgumentException("Allocation offset to free cannot be within the AMAP page");
            }
            page.FreeAllocatedSpace(pageStartOffset, allocationLength);

            RefreshFreeSpaceIndex(file, pageIndex);

            file.Header.root.cbAMapFree += (uint)allocationLength;
        }

        public static void InvalidateAllocationMap(PSTFile file)
        {
            file.Header.root.IsAllocationMapValid = false;
            file.Header.WriteToStream(file.BaseStream, file.WriterCompatibilityMode);
        }

        public static void ValidateAllocationMap(PSTFile file)
        {
            // ContinuMail (2026-07-08): reconcile the running cbAMapFree counter with the actual
            // AMap bitmaps before finalizing. The incremental -=/+= bookkeeping in
            // AllocateSpace/GrowPST accumulates drift over the millions of allocations a large
            // store performs, which scanpst flags as "Computed cbAMapFree of X, but header has Y".
            // Recomputing from the true bitmaps makes the header exact regardless of per-op drift.
            EnsureAMapCache(file);
            WriteChangedPages(file);
            ulong totalFree = 0;
            foreach (int free in file.AMapFree)
            {
                totalFree += (ulong)free;
            }
            file.Header.root.cbAMapFree = totalFree;

            file.Header.root.IsAllocationMapValid = true;
            file.Header.WriteToStream(file.BaseStream, file.WriterCompatibilityMode);
        }
    }
}
