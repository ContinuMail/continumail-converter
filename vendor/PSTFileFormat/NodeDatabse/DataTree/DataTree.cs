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
using System.Text;
using Utilities;

namespace PSTFileFormat
{
    public class DataTree : BufferedBlockStore
    {
        private bCryptMethodName m_bCryptMethod;
        private Block m_rootBlock; // can be DataBlock, XBlock or XXBlock (or null [if we deleted the data tree])
        
        /// <summary>
        /// Create new data tree
        /// </summary>
        public DataTree(PSTFile file) : base(file)
        {
            m_bCryptMethod = file.Header.bCryptMethod;
            m_rootBlock = new DataBlock(m_bCryptMethod);
            AddBlock(m_rootBlock);
        }

        // Data tree root is either a single data block, or an XBlock / XXBlock
        public DataTree(PSTFile file, Block rootBlock) : base(file)
        {
            m_bCryptMethod = file.Header.bCryptMethod;
            m_rootBlock = rootBlock;
        }

        public bool IsDataBlockPendingWrite(int dataBlockIndex)
        {
            if (m_rootBlock is DataBlock)
            {
                return IsBlockPendingWrite(m_rootBlock);
            }
            else if (m_rootBlock is XBlock)
            {
                BlockID blockID = ((XBlock)m_rootBlock).rgbid[dataBlockIndex];
                return IsBlockPendingWrite(blockID);
            }
            else // XXBlock
            {
                int xBlockIndex = dataBlockIndex / XBlock.MaximumNumberOfDataBlocks;
                int dataBlockIndexInXBlock = dataBlockIndex % XBlock.MaximumNumberOfDataBlocks;

                XXBlock rootBlock = (XXBlock)m_rootBlock;
                XBlock xBlock = (XBlock)PeekBlock(rootBlock.rgbid[xBlockIndex]);     // ContinuMail modification: a copy for each block took seconds
                BlockID blockID = xBlock.rgbid[dataBlockIndexInXBlock];
                return IsBlockPendingWrite(blockID);
            }
        }

        public DataBlock GetDataBlock(int dataBlockIndex)
        {
            // We do not want to return the reference
            return (DataBlock)PeekDataBlock(dataBlockIndex).Clone();
        }

        /// <summary>ContinuMail addition: the block in the tree itself, for code that only reads it. The caller must not change it.</summary>
        internal DataBlock PeekDataBlock(int dataBlockIndex)
        {
            if (m_rootBlock == null)
            {
                throw new Exception("Data tree root block is null");
            }
            else if (m_rootBlock is DataBlock)
            {
                if (dataBlockIndex == 0)
                {
                    return (DataBlock)m_rootBlock;
                }
                else
                {
                    throw new ArgumentException("Data tree root block is a data block, data block index must be 0");
                }
            }
            else if (m_rootBlock is XBlock)
            {
                XBlock rootBlock = (XBlock)m_rootBlock;
                if (dataBlockIndex < rootBlock.rgbid.Count)
                {
                    return (DataBlock)PeekBlock(rootBlock.rgbid[dataBlockIndex]);
                }
                else
                {
                    throw new ArgumentException("Invalid data block index");
                }
            }
            else // XXBlock
            {
                // We assume that all XBlocks are completely filled except the last one.
                int xBlockIndex = dataBlockIndex / XBlock.MaximumNumberOfDataBlocks;
                int dataBlockIndexInXBlock = dataBlockIndex % XBlock.MaximumNumberOfDataBlocks;

                XXBlock rootBlock = (XXBlock)m_rootBlock;
                if (xBlockIndex < rootBlock.NumberOfXBlocks)
                {
                    XBlock xBlock = (XBlock)PeekBlock(rootBlock.rgbid[xBlockIndex]);
                    if (dataBlockIndexInXBlock < xBlock.NumberOfDataBlocks)
                    {
                        return (DataBlock)PeekBlock(xBlock.rgbid[dataBlockIndexInXBlock]);
                    }
                    else
                    {
                        throw new ArgumentException("Invalid data block index");
                    }
                }
                else
                {
                    throw new ArgumentException("Invalid XBlock index");
                }
            }
        }

        public void UpdateDataBlock(int dataBlockIndex, byte[] blockData)
        {
            if (m_rootBlock == null)
            {
                throw new Exception("Data tree root block is null");
            }
            else if (m_rootBlock is DataBlock)
            {
                if (dataBlockIndex == 0)
                {
                    ((DataBlock)m_rootBlock).Data = blockData;
                    UpdateBlock(m_rootBlock);
                }
                else
                {
                    throw new ArgumentException("Data tree root block is a data block, data block index must be 0");
                }
            }
            else if (m_rootBlock is XBlock)
            {
                XBlock rootBlock = (XBlock)m_rootBlock;
                if (dataBlockIndex < rootBlock.rgbid.Count)
                {
                    ulong currentBlockID = rootBlock.rgbid[dataBlockIndex].Value;
                    int currentDataLength = ((DataBlock)PeekBlock(rootBlock.rgbid[dataBlockIndex])).Data.Length;

                    DataBlock block = new DataBlock(m_bCryptMethod);
                    block.Data = blockData;
                    block.BlockID = new BlockID(currentBlockID);

                    UpdateBlock(block);

                    if (block.BlockID.Value != currentBlockID)
                    {
                        // A new block has been written instead of the old one,
                        // update the root block
                        rootBlock.rgbid[dataBlockIndex] = block.BlockID;
                    }
                    // Update the total length
                    uint totalLength = (uint)(rootBlock.lcbTotal + blockData.Length - currentDataLength);
                    rootBlock.lcbTotal = totalLength;
                    UpdateBlock(rootBlock);
                }
                else
                {
                    throw new ArgumentException("Invalid data block index");
                }
            }
            else // XXBlock
            {
                int xBlockIndex = dataBlockIndex / XBlock.MaximumNumberOfDataBlocks;
                int dataBlockIndexInXBlock = dataBlockIndex % XBlock.MaximumNumberOfDataBlocks;

                XXBlock rootBlock = (XXBlock)m_rootBlock;
                
                if (xBlockIndex < rootBlock.NumberOfXBlocks)
                {
                    XBlock xBlock = (XBlock)GetBlock(rootBlock.rgbid[xBlockIndex]);
                    if (dataBlockIndexInXBlock < xBlock.NumberOfDataBlocks)
                    {
                        ulong currentBlockID = xBlock.rgbid[dataBlockIndexInXBlock].Value;
                        int currentDataLength = ((DataBlock)PeekBlock(xBlock.rgbid[dataBlockIndexInXBlock])).Data.Length;

                        DataBlock block = new DataBlock(m_bCryptMethod);
                        block.Data = blockData;
                        block.BlockID = new BlockID(currentBlockID);

                        UpdateBlock(block);

                        if (block.BlockID.Value != currentBlockID)
                        {
                            // A new block has been written instead of the old one,
                            // update the root block
                            xBlock.rgbid[dataBlockIndexInXBlock] = block.BlockID;
                        }
                        // Update the total length
                        uint xBlockTotalLength = (uint)(xBlock.lcbTotal + blockData.Length - currentDataLength);
                        xBlock.lcbTotal = xBlockTotalLength;
                        
                        ulong currentXBlockID = rootBlock.rgbid[xBlockIndex].Value;
                        UpdateBlock(xBlock);
                        if (xBlock.BlockID.Value != currentXBlockID)
                        {
                            rootBlock.rgbid[xBlockIndex] = xBlock.BlockID;
                        }

                        uint totalLength = (uint)(rootBlock.lcbTotal + blockData.Length - currentDataLength);
                        rootBlock.lcbTotal = totalLength;
                        UpdateBlock(rootBlock);
                    }
                    else
                    {
                        throw new ArgumentException("Invalid data block index");
                    }
                }
                else
                {
                    throw new ArgumentException("Invalid XBlock index");
                }
            }
        }

        /// <summary>
        /// ContinuMail addition: the same as GetDataBlock, a change of these bytes and UpdateDataBlock. A block that is not in the file yet
        /// is changed where it is, and not copied twice.
        /// </summary>
        internal void OverwriteInDataBlock(int dataBlockIndex, int offset, byte[] bytes, int length)
        {
            if (IsInPlace(dataBlockIndex))
            {
                Array.Copy(bytes, 0, PeekDataBlock(dataBlockIndex).Data, offset, length);
                return;
            }
            DataBlock block = GetDataBlock(dataBlockIndex);
            Array.Copy(bytes, 0, block.Data, offset, length);
            UpdateDataBlock(dataBlockIndex, block.Data);
        }

        // UpdateDataBlock would give no block another ID: this one and all above it wait to be written.
        private bool IsInPlace(int dataBlockIndex)
        {
            if (m_rootBlock == null || !IsBlockPendingWrite(m_rootBlock) || !IsDataBlockPendingWrite(dataBlockIndex))
            {
                return false;
            }
            return !(m_rootBlock is XXBlock) || IsBlockPendingWrite(((XXBlock)m_rootBlock).rgbid[dataBlockIndex / XBlock.MaximumNumberOfDataBlocks]);
        }

        public void AddDataBlock(byte[] blockData)
        {
            // http://social.msdn.microsoft.com/Forums/en-US/os_binaryfile/thread/a5f9c653-40f5-4638-85d3-00c54607d984/
            // We must completely fill the previous block in order for Outlook 2003 to read the next block
            // This is true for both the Subnode containing the rows of a Table Context
            // and for the DataTree containing the heap items of a Table Context.

            // Emphasis: The block that must be filled is the one preceding the block that was added.
            if (DataBlockCount > 0)
            {
                ZeroFillBlock(DataBlockCount - 1);
            }

            DataBlock block = new DataBlock(m_bCryptMethod);
            block.Data = blockData;
            AddBlock(block);

            // update the root
            if (m_rootBlock == null)
            {
                m_rootBlock = block;
            }
            else if (m_rootBlock is DataBlock)
            {
                DataBlock firstDataBlock = (DataBlock)m_rootBlock;
                
                // Create an XBlock:
                XBlock rootBlock = new XBlock();
                rootBlock.rgbid.Add(firstDataBlock.BlockID);
                rootBlock.rgbid.Add(block.BlockID);
                rootBlock.lcbTotal = (uint)(firstDataBlock.Data.Length + blockData.Length);
                AddBlock(rootBlock);
                m_rootBlock = rootBlock;

                // Note: the reference from the node to the rootblock will be updated later
            }
            else if (m_rootBlock is XBlock)
            {
                XBlock rootBlock = (XBlock)m_rootBlock;
                if (rootBlock.NumberOfDataBlocks < XBlock.MaximumNumberOfDataBlocks)
                {
                    rootBlock.rgbid.Add(block.BlockID);
                    rootBlock.lcbTotal += (uint)blockData.Length;
                    UpdateBlock(rootBlock);
                }
                else // We need to create a new XXBlock
                {
                    // Create an XBlock:
                    XBlock xBlock = new XBlock();
                    xBlock.rgbid.Add(block.BlockID);
                    xBlock.lcbTotal = (uint)blockData.Length;
                    AddBlock(xBlock);

                    // Create an XXBlock
                    XXBlock newRootBlock = new XXBlock();
                    newRootBlock.rgbid.Add(rootBlock.BlockID);
                    newRootBlock.rgbid.Add(xBlock.BlockID);
                    newRootBlock.lcbTotal = rootBlock.lcbTotal + xBlock.lcbTotal;
                    AddBlock(newRootBlock);
                    m_rootBlock = newRootBlock;

                    // Note: the reference from the node to the rootblock will be updated later
                }
            }
            else // XXBlock
            {
                XXBlock rootBlock = (XXBlock)m_rootBlock;

                int lastXBlockIndex = rootBlock.NumberOfXBlocks - 1;
                BlockID lastXBlockID = rootBlock.rgbid[lastXBlockIndex];
                XBlock lastXBlock = (XBlock)GetBlock(lastXBlockID);

                if (lastXBlock.NumberOfDataBlocks < XBlock.MaximumNumberOfDataBlocks)
                {
                    lastXBlock.rgbid.Add(block.BlockID);
                    lastXBlock.lcbTotal += (uint)blockData.Length;
                    UpdateBlock(lastXBlock);
                    rootBlock.rgbid[lastXBlockIndex] = lastXBlock.BlockID;

                    rootBlock.lcbTotal += (uint)blockData.Length;
                    UpdateBlock(rootBlock);
                }
                else if (rootBlock.NumberOfXBlocks < XXBlock.MaximumNumberOfXBlocks)
                {
                    // Create an XBlock:
                    XBlock xBlock = new XBlock();
                    xBlock.rgbid.Add(block.BlockID);
                    xBlock.lcbTotal = (uint)blockData.Length;
                    AddBlock(xBlock);

                    rootBlock.rgbid.Add(xBlock.BlockID);
                    rootBlock.lcbTotal += (uint)blockData.Length;
                    UpdateBlock(rootBlock);
                }
                else
                {
                    throw new Exception("Data Tree is full");
                }
            }
        }

        public void DeleteLastDataBlock()
        {
            if (m_rootBlock == null)
            {
                return;
            }
            else if (m_rootBlock is DataBlock)
            {
                DeleteBlock(m_rootBlock);
                m_rootBlock = null;
            }
            else if (m_rootBlock is XBlock)
            {
                XBlock rootBlock = (XBlock)m_rootBlock;
                int dataBlockIndex = rootBlock.rgbid.Count - 1;
                ulong currentBlockID = rootBlock.rgbid[dataBlockIndex].Value;
                DataBlock dataBlock = (DataBlock)GetBlock(currentBlockID);
                int currentDataLength = dataBlock.Data.Length;

                DeleteBlock(dataBlock);

                rootBlock.rgbid.RemoveAt(dataBlockIndex);
                // Update the total length
                uint totalLength = (uint)(rootBlock.lcbTotal - currentDataLength);
                rootBlock.lcbTotal = totalLength;
                UpdateBlock(rootBlock);
            }
            else // XXBlock
            {
                XXBlock rootBlock = (XXBlock)m_rootBlock;

                BlockID lastXBlockID = rootBlock.rgbid[rootBlock.NumberOfXBlocks - 1];
                XBlock lastXBlock = (XBlock)GetBlock(lastXBlockID);
                if (lastXBlock.NumberOfDataBlocks > 1)
                {
                    int dataBlockIndexInXBlock = lastXBlock.NumberOfDataBlocks - 1;
                    ulong currentBlockID = lastXBlock.rgbid[dataBlockIndexInXBlock].Value;
                    DataBlock dataBlock = (DataBlock)GetBlock(currentBlockID);
                    int currentDataLength = dataBlock.Data.Length;
                    
                    DeleteBlock(dataBlock);

                    lastXBlock.rgbid.RemoveAt(dataBlockIndexInXBlock);
                    // Update the total length
                    uint xBlockTotalLength = (uint)(lastXBlock.lcbTotal - currentDataLength);
                    lastXBlock.lcbTotal = xBlockTotalLength;
                    UpdateBlock(lastXBlock);
                    // Copy-on-write can change the ID of a previously saved child.
                    rootBlock.rgbid[rootBlock.NumberOfXBlocks - 1] = lastXBlock.BlockID;

                    uint totalLength = (uint)(rootBlock.lcbTotal - currentDataLength);
                    rootBlock.lcbTotal = totalLength;
                    UpdateBlock(rootBlock);
                }
                else if (lastXBlock.NumberOfDataBlocks == 1)
                {
                    ulong currentBlockID = lastXBlock.rgbid[0].Value;
                    DataBlock dataBlock = (DataBlock)GetBlock(currentBlockID);
                    int currentDataLength = dataBlock.Data.Length;

                    DeleteBlock(dataBlock);
                    DeleteBlock(lastXBlock);

                    int lastXBlockIndex = rootBlock.rgbid.Count - 1;
                    rootBlock.rgbid.RemoveAt(lastXBlockIndex);
                    rootBlock.lcbTotal = (uint)(rootBlock.lcbTotal - currentDataLength);
                    UpdateBlock(rootBlock);
                }
            }
        }

        public void ZeroFillBlock(int blockIndex)
        {
            DataBlock block = PeekDataBlock(blockIndex);
            if (block.DataLength < DataBlock.MaximumDataLength)
            {
                byte[] temp = new byte[DataBlock.MaximumDataLength];
                Array.Copy(block.Data, temp, block.Data.Length);
                UpdateDataBlock(blockIndex, temp);
            }
        }

        /// <summary>
        /// ContinuMail modification: the zero-fill SaveChanges performs, exposed so a caller that
        /// must record the tree's on-disk length before saving (PidTagMessageSize) can bring the
        /// tree to that length first. Idempotent; SaveChanges still calls it.
        /// </summary>
        public void ZeroFillPendingBlocks()
        {
            // A data block could have been modified (heap item was removed) and a block that was 
            // supposed to be zero-filled may have become non-zero filled.
            // We must make sure that all blocks that are pending write (except the last block) are zero filled
            int lastIndexExclusive = DataBlockCount - 1;   // DataBlockCount clones the last XBlock for XXBlock trees — read once
            for (int blockIndex = 0; blockIndex < lastIndexExclusive; blockIndex++)
            {
                if (IsDataBlockPendingWrite(blockIndex))
                {
                    ZeroFillBlock(blockIndex);
                }
            }
        }

        public override void SaveChanges()
        {
            ZeroFillPendingBlocks();
            
            base.SaveChanges();
        }

        // ContinuMail modification: read a large data tree without holding it in memory.
        /// <summary>
        /// The bytes of the data tree, read from the file block by block. The file must stay open.
        /// </summary>
        public DataTreeStream OpenRead()
        {
            return new DataTreeStream(this);
        }

        internal int CheckedDataLength(int blockCount)
        {
            int length = TotalDataLength;
            if (length > (long)blockCount * DataBlock.MaximumDataLength ||
                (!File.BaseStream.CanWrite && length > File.BaseStream.Length))
            {
                throw new System.IO.InvalidDataException("Invalid data tree length");
            }
            return length;
        }

        private int m_lastXBlockIndex = -1;
        private XBlock m_lastXBlock;

        // The caller must not change the result.
        internal byte[] ReadDataBlockWithoutCaching(int dataBlockIndex)
        {
            if (m_rootBlock is DataBlock && dataBlockIndex == 0)
            {
                return ((DataBlock)m_rootBlock).Data;
            }
            if (!(m_rootBlock is XBlock) && !(m_rootBlock is XXBlock))
            {
                return GetDataBlock(dataBlockIndex).Data;
            }
            XBlock list = m_rootBlock as XBlock;
            if (list == null)
            {
                int xBlockIndex = dataBlockIndex / XBlock.MaximumNumberOfDataBlocks;
                if (xBlockIndex != m_lastXBlockIndex)
                {
                    m_lastXBlock = (XBlock)GetBlockForReading(((XXBlock)m_rootBlock).rgbid[xBlockIndex].Value);
                    m_lastXBlockIndex = xBlockIndex;
                }
                list = m_lastXBlock;
                dataBlockIndex %= XBlock.MaximumNumberOfDataBlocks;
            }
            DataBlock block = GetBlockForReading(list.rgbid[dataBlockIndex].Value) as DataBlock;
            if (block == null)
            {
                throw new System.IO.InvalidDataException("Missing data block");
            }
            return block.Data;
        }

        /// <summary>
        /// Return the bytes of the entire data tree
        /// </summary>
        public byte[] GetData()
        {
            // ContinuMail modification: the declared length comes from the file. Check it before allocating,
            // and never return a buffer padded with bytes that no block supplied.
            int blockCount = DataBlockCount;
            int length = CheckedDataLength(blockCount);
            byte[] result = GC.AllocateUninitializedArray<byte>(length);      // it is returned only when every byte was read
            int bytesCopied = 0;
            m_lastXBlockIndex = -1;   // the tree may have changed since the last read
            for (int blockIndex = 0; blockIndex < blockCount; blockIndex++)
            {
                byte[] blockData = ReadDataBlockWithoutCaching(blockIndex);
                if (blockData.Length > length - bytesCopied)
                {
                    throw new System.IO.InvalidDataException("Invalid data tree length");
                }
                Array.Copy(blockData, 0, result, bytesCopied, blockData.Length);
                bytesCopied += blockData.Length;
            }
            if (bytesCopied != length)
            {
                throw new System.IO.InvalidDataException("Invalid data tree length");
            }
            return result;
        }

        /// <summary>[ContinuMail 2026] Has to be called before a tree is changed that another node may use.</summary>
        internal void Unshare()
        {
            if (m_rootBlock is XBlock single && CountBelowIfShared(single, single.rgbid))
            {
                UpdateBlock(m_rootBlock);
            }
            else if (m_rootBlock is XXBlock root)
            {
                bool changed = CountBelowIfShared(root, root.rgbid);
                for (int index = 0; index < root.rgbid.Count; index++)
                {
                    XBlock below = (XBlock)GetBlock(root.rgbid[index]);
                    if (CountBelowIfShared(below, below.rgbid))
                    {
                        UpdateBlock(below);
                        root.rgbid[index] = below.BlockID;
                        changed = true;
                    }
                }
                if (changed)
                {
                    UpdateBlock(m_rootBlock);
                }
            }
        }

        public void Delete()
        {
            // ContinuMail modification: another node may use the same tree (a long value of a table row and its object do).
            // The blocks below the root are counted once, for the root, so only the count of the root goes down.
            if (m_rootBlock != null && !IsBlockPendingWrite(m_rootBlock))
            {
                BlockBTreeEntry entry = File.FindBlockEntryByBlockID(m_rootBlock.BlockID.LookupValue);
                if (entry != null && entry.cRef > 2)
                {
                    DeleteBlock(m_rootBlock);
                    m_rootBlock = null;
                    base.SaveChanges();
                    return;
                }
            }

            int dataBlockCount = DataBlockCount;
            while (dataBlockCount > 0)
            {
                DeleteLastDataBlock();
                dataBlockCount--;
            }

            // m_rootBlock could be null at this point
            if (m_rootBlock is XBlock || m_rootBlock is XXBlock)
            {
                DeleteBlock(m_rootBlock);
                m_rootBlock = null;
            }
            base.SaveChanges();
        }

        public void AppendDataToBlock(int blockIndex, byte[] data)
        { 
            DataBlock block = GetDataBlock(blockIndex);
            byte[] temp = new byte[block.DataLength + data.Length];
            Array.Copy(block.Data, temp, block.DataLength);
            Array.Copy(data, 0, temp, block.DataLength, data.Length);
            block.Data = temp;
            UpdateDataBlock(blockIndex, block.Data);
        }

        /// <summary>
        /// Write data across multiple blocks (if necessary)
        /// </summary>
        public void AppendData(byte[] data)
        {
            int offset = 0;

            if (this.DataBlockCount > 0)
            {
                // handle first block
                int blockIndex = this.DataBlockCount - 1;
                DataBlock block = GetDataBlock(blockIndex);
                int availableLength = DataBlock.MaximumDataLength - block.DataLength;
                if (availableLength > 0)
                {
                    int currentWriteLength = Math.Min(availableLength, data.Length);
                    byte[] buffer = new byte[currentWriteLength];
                    Array.Copy(data, buffer, currentWriteLength);
                    AppendDataToBlock(blockIndex, buffer);
                    offset += currentWriteLength;
                }
            }

            while (offset < data.Length)
            {
                int leftToWrite = data.Length - offset;
                int currentBlockLength = Math.Min(leftToWrite, DataBlock.MaximumDataLength);
                byte[] buffer = new byte[currentBlockLength];
                Array.Copy(data, offset, buffer, 0, buffer.Length);
                AddDataBlock(buffer);
                offset += currentBlockLength;
            }
        }

        /// <summary>
        /// Streaming append: write `length` bytes from `stream` across leaf blocks, persisting
        /// and evicting older full leaves in byte-batches so resident memory is independent of `length`.
        /// Ends with one explicit spine SaveChanges(). Never partial-persists an interior block.
        /// </summary>
        public void AppendData(Stream stream, long length)
        {
            AppendData(stream, length, System.Threading.CancellationToken.None);
        }

        /// <summary>
        /// Cancellation-aware streaming append. Checks the token at the top of each leaf iteration
        /// (every ≤8176 B); an OCE propagates before the final spine SaveChanges(), leaving the tree
        /// partial+pending for the caller to discard with the part.
        /// </summary>
        public void AppendData(Stream stream, long length, System.Threading.CancellationToken cancellationToken)
        {
            if (m_bCryptMethod != bCryptMethodName.NDB_CRYPT_PERMUTE)   // the only encoding that streaming is made for
            {
                throw new NotSupportedException("Streaming attachment write requires NDB_CRYPT_PERMUTE");
            }
            if (length == 0)
            {
                return;   // zero-length: leave the tree empty, caller must not write a subnode entry
            }
            // Precondition: a freshly created DataTree (single empty root DataBlock).
            System.Diagnostics.Debug.Assert(DataBlockCount == 1, "AppendData(Stream,long) requires a fresh DataTree");

            const int LeafSize = DataBlock.MaximumDataLength;          // 8176
            const long BatchBytes = 8L * 1024 * 1024;                 // 8 MB starting batch

            long remaining = length;
            long bytesSinceFlush = 0;
            int lowWaterIndex = 0;                                     // first not-yet-evicted leaf
            bool first = true;

            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();

                int toRead = (int)Math.Min((long)LeafSize, remaining);
                byte[] leaf = new byte[toRead];                       // one fresh buffer per leaf
                ReadExactly(stream, leaf, toRead);

                if (first)
                {
                    UpdateDataBlock(0, leaf);                          // fill the initial empty root DataBlock
                    first = false;
                }
                else
                {
                    AddDataBlock(leaf);                               // zero-fills prior tail, grows the spine
                }

                remaining -= toRead;
                bytesSinceFlush += toRead;

                if (bytesSinceFlush >= BatchBytes)
                {
                    FlushAndEvictBatch(ref lowWaterIndex);
                    bytesSinceFlush = 0;
                }
            }

            // Drain: one final flush+evict so end-state residency is just tail + preceding + spine,
            // making writer-side residency independent of attachment size.
            FlushAndEvictBatch(ref lowWaterIndex);

            // Final, explicit local spine flush — persists the spine + the unflushed tail leaf.
            // (Caller inserts the subnode entry AFTER this, reading RootBlock.BlockID at that instant.)
            SaveChanges();
        }

        // Persist the FULL leaves (0..count-2) not yet persisted; evict old full leaves up to count-3,
        // keeping the preceding block (count-2) and the partial tail (count-1) resident.
        private void FlushAndEvictBatch(ref int lowWaterIndex)
        {
            int count = DataBlockCount;                               // hoisted (XXBlock getter clones)
            int highestFull = count - 2;                              // count-1 tail is partial
            if (highestFull < lowWaterIndex) return;

            var fullLeaves = new List<ulong>();
            for (int i = lowWaterIndex; i <= highestFull; i++)
            {
                fullLeaves.Add(PeekDataBlock(i).BlockID.Value);
            }
            PersistLeafBlocks(fullLeaves);

            int highestEvictable = count - 3;                         // keep preceding + tail
            for (int i = lowWaterIndex; i <= highestEvictable; i++)
            {
                DataBlock leaf = PeekDataBlock(i);                    // live spine identity, re-read each batch
                ulong liveBid = leaf.BlockID.Value;
                bool full = leaf.DataLength == DataBlock.MaximumDataLength;
                // liveBid is re-read from the live spine each batch (never a remembered BID); the lambda only carries fullness.
                if (TryEvictLeaf(liveBid, _ => full))
                {
                    lowWaterIndex = i + 1;
                }
                else
                {
                    break;                                           // stop at first non-evictable; preserves order
                }
            }
        }

        private static void ReadExactly(Stream stream, byte[] buffer, int count)
        {
            int read = 0;
            while (read < count)
            {
                int n = stream.Read(buffer, read, count - read);
                if (n <= 0) throw new EndOfStreamException("Attachment stream ended before declared length");
                read += n;
            }
        }

        public void Clear()
        {
            // delete extra blocks
            for (int index = 0; index < DataBlockCount; index++)
            {
                DeleteLastDataBlock();
            }
        }

        public Block RootBlock
        {
            get
            {
                return m_rootBlock;
            }
        }

        // For tests: is the current spine/root block still pending write?
        public bool IsRootPendingWriteForTest()
        {
            return m_rootBlock != null && IsBlockPendingWrite(m_rootBlock);
        }

        public int DataBlockCount
        {
            get
            {
                if (m_rootBlock == null)
                {
                    return 0;
                }
                else if (m_rootBlock is DataBlock)
                {
                    return 1;
                }
                else if (m_rootBlock is XBlock)
                {
                    return ((XBlock)m_rootBlock).NumberOfDataBlocks;
                }
                else // XXBlock
                {
                    XXBlock rootBlock = (XXBlock)m_rootBlock;
                    BlockID lastXBlockID = rootBlock.rgbid[rootBlock.NumberOfXBlocks - 1];
                    XBlock lastXBlock = (XBlock)PeekBlock(lastXBlockID);

                    return (rootBlock.NumberOfXBlocks - 1) * XBlock.MaximumNumberOfDataBlocks + lastXBlock.NumberOfDataBlocks;
                }
            }
        }

        public int TotalDataLength
        {
            get
            {
                if (m_rootBlock == null)
                {
                    return 0;
                }
                else if (m_rootBlock is DataBlock)
                {
                    return ((DataBlock)m_rootBlock).Data.Length;
                }
                else if (m_rootBlock is XBlock)
                {
                    return checked((int)((XBlock)m_rootBlock).lcbTotal);
                }
                else // XXBlock
                {
                    return checked((int)((XXBlock)m_rootBlock).lcbTotal);
                }
            }
        }
    }
}
