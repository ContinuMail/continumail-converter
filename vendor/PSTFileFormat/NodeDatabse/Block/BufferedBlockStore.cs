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
using System.Text;
using Utilities;

namespace PSTFileFormat
{
    public class BufferedBlockStore
    {
        private PSTFile m_file;
        
        // We use the block buffer to store cached and modified blocks
        // besides caching, the main purpose of this buffer is to store the modifications to the blocks,
        // this way they could be written to the PST file later in a single transaction.
        private Dictionary<ulong, Block> m_blockBuffer = new Dictionary<ulong, Block>();

        // The NDB is immutable, we allocate blocks for both new blocks and modified blocks,
        // for modified blocks, we unallocate the original blocks (using m_blocksToFree).
        private HashSet<ulong> m_blocksToWrite = new HashSet<ulong>();
        private List<ulong> m_blocksToFree = new List<ulong>();

        // Spike instrumentation: counts BID reallocations (the non-pending UpdateBlock branch).
        private long m_blockReallocationsForTest = 0;

        protected BufferedBlockStore(PSTFile file)
        {
            m_file = file;
        }

        protected Block GetBlock(BlockID blockID)
        {
            return GetBlock(blockID.Value);
        }

        /// <summary>
        /// Will get a block from the buffer,
        /// A cloned copy of the block will be returned
        /// </summary>
        protected Block GetBlock(ulong blockID)
        {
            if (m_blockBuffer.ContainsKey(blockID))
            {
                return m_blockBuffer[blockID].Clone();
            }
            else
            {
                Block block = m_file.FindBlockByBlockID(blockID);
                m_blockBuffer.Add(blockID, block);
                return block.Clone();
            }
        }

        // ContinuMail modification: the block in the buffer itself. The caller must not change it.
        protected Block PeekBlock(BlockID blockID)
        {
            Block block;
            if (!m_blockBuffer.TryGetValue(blockID.Value, out block))
            {
                block = m_file.FindBlockByBlockID(blockID.Value);
                m_blockBuffer.Add(blockID.Value, block);
            }
            return block;
        }

        // ContinuMail modification: for callers that only read. The block may be the one in the buffer,
        // so they must not change it. A block that is not in the buffer is not added.
        protected Block GetBlockForReading(ulong blockID)
        {
            Block block;
            return m_blockBuffer.TryGetValue(blockID, out block) ? block : m_file.FindBlockByBlockID(blockID);
        }

        protected bool IsBlockPendingWrite(Block block)
        {
            return IsBlockPendingWrite(block.BlockID);
        }

        protected bool IsBlockPendingWrite(BlockID blockID)
        {
            return m_blocksToWrite.Contains(blockID.Value);
        }

        /// <param name="block">BlockID might be updated</param>
        public void UpdateBlock(Block block)
        {
            if (block.TotalLength > Block.MaximumLength)
            {
                throw new Exception("Invalid block length");
            }

            if (IsBlockPendingWrite(block))
            {
                // the block we wish to replace is already pending write
                // we just need to update the buffer:
                m_blockBuffer[block.BlockID.Value] = block;
            }
            else
            {
                // we need to mark the old block for freeing, and add the new block to the buffer
                DeleteBlock(block);
                m_blockReallocationsForTest++;
                bool isInternal = block.BlockID.Internal;
                block.BlockID = m_file.Header.AllocateNextBlockID();
                block.BlockID.Internal = isInternal;
                m_blockBuffer.Add(block.BlockID.Value, block);
                m_blocksToWrite.Add(block.BlockID.Value);
            }
        }

        /// <summary>
        /// [ContinuMail 2026] Outlook lets a copy of an item use the same blocks, and counts what points to each. A block that is
        /// shared is never changed: the changed one takes its place here, and both then point to what is below. So that is counted
        /// before anything below is changed or deleted.
        /// </summary>
        /// <returns>True when the caller has to replace the block (<see cref="UpdateBlock"/>).</returns>
        protected bool CountBelowIfShared(Block block, IEnumerable<BlockID> below)
        {
            if (IsBlockPendingWrite(block) || !(m_file.FindBlockEntryByBlockID(block.BlockID.LookupValue) is BlockBTreeEntry entry) || entry.cRef <= 2)
            {
                return false;
            }
            foreach (BlockID blockID in below)
            {
                if (blockID.Value != 0)
                {
                    m_file.BlockBTree.IncrementBlockEntryReferenceCount(blockID);
                }
            }
            return true;
        }

        /// <param name="block">will be assigned a new BlockID</param>
        public void AddBlock(Block block)
        {
            if (block.TotalLength > Block.MaximumLength)
            {
                throw new Exception("Invalid block length");
            }

            block.BlockID = m_file.Header.AllocateNextBlockID();
            block.BlockID.Internal = !(block is DataBlock);
            m_blockBuffer.Add(block.BlockID.Value, block);
            m_blocksToWrite.Add(block.BlockID.Value);
        }

        public void DeleteBlock(Block block)
        {
            ulong blockID = block.BlockID.Value;
            
            if (m_blockBuffer.ContainsKey(blockID))
            {
                // remove the old block from the cache
                m_blockBuffer.Remove(blockID);
            }

            // no need to free a block that has not been written yet
            if (IsBlockPendingWrite(block))
            {
                m_blocksToWrite.Remove(blockID);
            }
            else
            {
                m_blocksToFree.Add(blockID);
            }
        }

        /// <summary>
        /// The caller must update its reference to point to the new root
        /// </summary>
        public virtual void SaveChanges()
        {
            foreach (ulong blockID in m_blocksToWrite)
            {
                Block block = m_blockBuffer[blockID];
                long offset = AllocationHelper.AllocateSpaceForBlock(m_file, block.TotalLength);
                block.WriteToStream(m_file.BaseStream, offset);
                m_file.BlockBTree.InsertBlockEntry(block.BlockID, offset, block.DataLength);
            }

            foreach (ulong blockID in m_blocksToFree)
            {
                BlockBTreeEntry entry = m_file.FindBlockEntryByBlockID(blockID);
                entry.cRef--;
                // Any leaf BBT entry that points to a BID holds a reference count to it.
                if (entry.cRef == 1)
                {
                    // we can mark the allocation to be freed and delete the entry,
                    // We should not free the allocation until the BBT is committed.
                    m_file.MarkAllocationToBeFreed(entry.BREF.ib, Block.GetTotalBlockLength(entry.cb));
                    m_file.BlockBTree.DeleteBlockEntry(entry.BREF.bid);
                }
                else
                {
                    m_file.BlockBTree.UpdateBlockEntry(entry.BREF.bid, entry.cRef);
                }
            }
            
            m_blocksToWrite.Clear();
            m_blocksToFree.Clear();

            // ContinuMail modification: every block is in the file now. The contents table of a large folder is not kept in memory.
            if (m_blockBuffer.Count > MostBlocksAfterSaving)
            {
                foreach (KeyValuePair<ulong, Block> entry in m_blockBuffer)
                {
                    if (entry.Value is DataBlock)
                    {
                        m_blockBuffer.Remove(entry.Key);
                    }
                }
            }
        }

        private const int MostBlocksAfterSaving = 64;

        /// <summary>
        /// Streaming-flush primitive [R2:M1]: persist the given leaf blocks (write bytes + insert the
        /// in-memory BBT entry) and remove ONLY their BIDs from the pending set, leaving the spine and
        /// every other pending block untouched. Unlike SaveChanges() this does NO rescan/zero-fill and
        /// does NOT clear m_blocksToWrite wholesale. Caller guarantees each BID is a full leaf DataBlock.
        /// </summary>
        public void PersistLeafBlocks(IEnumerable<ulong> leafBlockIDs)
        {
            foreach (ulong blockID in leafBlockIDs)
            {
                if (!m_blocksToWrite.Contains(blockID))
                {
                    continue; // already persisted in a prior batch
                }
                Block block = m_blockBuffer[blockID];
                System.Diagnostics.Debug.Assert(
                    block is DataBlock dbl && dbl.DataLength == DataBlock.MaximumDataLength,
                    "PersistLeafBlocks requires full (8176 B) leaf DataBlocks — partial/interior block would violate the zero-fill invariant [A1]");
                long offset = AllocationHelper.AllocateSpaceForBlock(m_file, block.TotalLength);
                block.WriteToStream(m_file.BaseStream, offset);
                m_file.BlockBTree.InsertBlockEntry(block.BlockID, offset, block.DataLength);
                m_blocksToWrite.Remove(blockID);
            }
        }

        /// <summary>
        /// Residency-only eviction [§4]. Evicts blockID from m_blockBuffer iff ALL hold:
        /// (1) present in the buffer; (2) not pending; (4/6) a leaf DataBlock; (3) BBT-indexed;
        /// (5/7) the owner's live-spine policy approves (caller passes the CURRENT live BID + fullness).
        /// The GetBlock clone contract makes this logically safe (callers never alias the cached block).
        /// </summary>
        public bool TryEvictLeaf(ulong blockID, Func<ulong, bool> isFullAndEvictable)
        {
            if (!m_blockBuffer.ContainsKey(blockID)) return false;          // cond 1
            if (m_blocksToWrite.Contains(blockID)) return false;            // cond 2 (pending)
            if (!(m_blockBuffer[blockID] is DataBlock)) return false;       // cond 4/6 (leaf only)
            if (m_file.FindBlockEntryByBlockID(blockID) == null) return false; // cond 3 (BBT-indexed)
            // cond 7b: leaf is full. cond 7a (live-spine identity) is the CALLER's job — it must pass the
            // current rgbid[index] BID, re-read each batch, never a remembered/cached BID. [R3]
            if (!isFullAndEvictable(blockID)) return false;
            m_blockBuffer.Remove(blockID);
            return true;
        }

        /// <summary>Read a persisted data leaf by BID WITHOUT re-adding it to m_blockBuffer [A12].</summary>
        public byte[] ReadDataLeafWithoutCaching(ulong blockID)
        {
            DataBlock block = (DataBlock)m_file.FindBlockByBlockID(blockID);
            return block.Data;
        }

        // Spike instrumentation: current resident block count.
        public int BufferedBlockCountForTest
        {
            get { return m_blockBuffer.Count; }
        }

        // Spike instrumentation: pending (unwritten) block count. A strictly stronger [C1] gate than a
        // per-leaf walk — it also catches a pending spine block — and allocation-free. [R3]
        public int PendingWriteCountForTest
        {
            get { return m_blocksToWrite.Count; }
        }

        public PSTFile File
        {
            get
            {
                return m_file;
            }
        }

        public long BlockReallocationsForTest
        {
            get { return m_blockReallocationsForTest; }
        }

        /// <summary>
        /// Measurement-only [§7]. Sums residency of m_blockBuffer WITHOUT mutating it: total payload bytes,
        /// pending bytes (BID still in m_blocksToWrite), and "evictable" bytes — buffered FULL leaf DataBlocks
        /// that pass a non-mutating mirror of the §4 safe-eviction predicate (present, not pending, BBT-indexed,
        /// a full 8176 B DataBlock, and not the live root BID). Read-only: never evicts.
        /// </summary>
        internal (int count, long payload, long pending, long evictable) BlockBufferResidencyForTest(ulong? liveRootBid)
        {
            int count = 0;
            long payload = 0, pending = 0, evictable = 0;
            foreach (var kv in m_blockBuffer)
            {
                ulong bid = kv.Key;
                Block block = kv.Value;
                count++;
                long bytes = block.DataLength;
                payload += bytes;
                bool isPending = m_blocksToWrite.Contains(bid);
                if (isPending) { pending += bytes; continue; }
                bool isFullLeaf = block is DataBlock db && db.DataLength == DataBlock.MaximumDataLength;
                bool isRoot = liveRootBid.HasValue && bid == liveRootBid.Value;
                bool bbtIndexed = m_file.FindBlockEntryByBlockID(bid) != null;
                if (isFullLeaf && bbtIndexed && !isRoot) evictable += bytes;
            }
            return (count, payload, pending, evictable);
        }
    }
}
