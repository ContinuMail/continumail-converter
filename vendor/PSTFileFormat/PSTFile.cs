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
using System.Runtime.CompilerServices;
using System.Text;
using Utilities;

[assembly: InternalsVisibleTo("Mail2Pst.Core.Tests")]

namespace PSTFileFormat
{
    public partial class PSTFile
    {
        private PSTHeader m_header;
        private BlockBTree m_blockBTree;
        private NodeBTree m_nodeBTree;
        private KeyValuePairList<ulong, int> m_offsetsToFree = new KeyValuePairList<ulong, int>();
        private SearchManagementQueue m_searchManagementQueue;
        private SearchDomainObject m_searchDomainObject;
        private PropertyNameToIDMap m_map;
        private bool m_isSavingChanges = false;

        /// <summary>ContinuMail addition: see <see cref="PSTFolder.GetHierarchyTable"/>. By the ID of the folder, only while changes are saved.</summary>
        internal Dictionary<uint, TableContext> HierarchyTables = new Dictionary<uint, TableContext>();

        /// <summary>
        /// In-memory AMap page cache used by AllocationHelper to avoid re-reading and
        /// re-scanning AMap pages from disk on every allocation/free. Populated lazily
        /// on first use. AMapMaxFreeGeneral[i] / AMapMaxFreeAligned[i] hold the exact
        /// max-contiguous-free-bytes for AMapCache[i] (general, and starting on a
        /// 512-byte-aligned boundary, respectively).
        /// </summary>
        internal Dictionary<int, AllocationMapPage> AMapCache;
        internal List<int> AMapMaxFreeGeneral;
        internal List<int> AMapMaxFreeAligned;
        // ContinuMail modification: the largest value of each AMapGroup entries of the two lists above.
        internal const int AMapGroup = 512;
        internal List<int> AMapGroupFreeGeneral;
        internal List<int> AMapGroupFreeAligned;
        // ContinuMail modification: the free bytes of each page, as last counted, and the pages changed since they were written.
        internal List<int> AMapFree;
        internal SortedSet<int> AMapChanged;

        /// <summary>Measurement-only. AMap cache residency (one AllocationMapPage per ~254 KB of file,
        /// pinned by the #34/free-space design) + the AMapMaxFree* index list lengths. Read-only.</summary>
        internal (int pageCount, long bytes, int maxFreeGeneral, int maxFreeAligned) AMapResidencyForTest()
        {
            int pages = AMapCache?.Count ?? 0;
            int g = AMapMaxFreeGeneral?.Count ?? 0;
            int a = AMapMaxFreeAligned?.Count ?? 0;
            return (pages, (long)pages * 512, g, a);
        }

        private WriterCompatibilityMode m_writerCompatibilityMode;
        
        FileStream m_stream;

        public PSTFile(string path) : this(path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2003RTM)
        { 
        }

        public PSTFile(string path, FileAccess fileAccess) : this(path, fileAccess, WriterCompatibilityMode.Outlook2003RTM)
        { 
        }

        public PSTFile(string path, FileAccess fileAccess, WriterCompatibilityMode writerCompatibilityMode)
        {
            m_stream = new FileStream(path, FileMode.Open, fileAccess);
            // ContinuMail fix (2026-12-27): nobody can close a file whose constructor failed.
            try
            {
                m_header = PSTHeader.ReadFromStream(m_stream, writerCompatibilityMode);
            }
            catch
            {
                m_stream.Dispose();
                throw;
            }
            m_writerCompatibilityMode = writerCompatibilityMode;
        }

        public void CloseFile()
        {
            if (m_stream != null)
            {
                m_stream.Close();
            }
        }

        ~PSTFile()
        {
            CloseFile();
        }

        public BlockBTreeEntry FindBlockEntryByBlockID(ulong blockID)
        {
            return this.BlockBTree.FindBlockEntryByBlockID(blockID);
        }

        public NodeBTreeEntry FindNodeEntryByNodeID(uint nodeID)
        {
            return this.NodeBTree.FindNodeEntryByNodeID(nodeID);
        }

        public Nullable<ulong> FindBlockIDByNodeID(uint nodeID)
        {
            NodeBTreeEntry entry = FindNodeEntryByNodeID(nodeID);
            if (entry == null)
            {
                return null;
            }
            else
            {
                return entry.bidData.Value;
            }
        }

        public Block FindBlockByBlockID(BlockID blockID)
        {
            return FindBlockByBlockID(blockID.LookupValue);
        }

        public Block FindBlockByBlockID(ulong blockID)
        {
            BlockBTreeEntry entry = FindBlockEntryByBlockID(blockID);
            if (entry != null)
            {
                return Block.ReadFromStream(m_stream, entry.BREF, entry.cb, Header.bCryptMethod);
            }
            else
            {
                return null;
            }
        }

        public void BeginSavingChanges()
        {
            if (!Header.root.IsAllocationMapValid)
            {
                throw new InvalidAllocationMapException();
            }

            // We want to make sure outlook will rebuild the allocation map if the operation does not complete successfully
            AllocationHelper.InvalidateAllocationMap(this);
            m_isSavingChanges = true;
        }

        public void CommitChanges()
        {
            // We must save changes to the SMQ before committing the BBT / NBT
            if (m_searchManagementQueue != null)
            {
                m_searchManagementQueue.SaveChanges();
            }

            this.BlockBTree.SaveChanges();
            this.NodeBTree.SaveChanges();

            // Only after we saved changes to the BBT, we may free blocks,
            // this is to prevent blocks that are referenced by the BBT to be freed prematurely (before changes are committed)
            foreach (KeyValuePair<ulong, int> offsetToFree in m_offsetsToFree)
            {
                ulong offset = offsetToFree.Key;
                int length = offsetToFree.Value;
                AllocationHelper.FreeAllocation(this, (long)offset, length);
            }
            m_offsetsToFree.Clear();

            UpdateBlockBTreeRootReference();
            UpdateNodeBTreeRootReference();
        }

        public void EndSavingChanges()
        {
            CommitChanges();
            HierarchyTables.Clear();

            AllocationHelper.ValidateAllocationMap(this);
            m_isSavingChanges = false;
        }

        public void UpdateBlockBTreeRootReference()
        {
            // update header
            if (BlockBTree.RootPage.BlockID.Value != Header.root.BREFBBT.bid.Value)
            {
                Header.root.BREFBBT.bid = BlockBTree.RootPage.BlockID;
                Header.root.BREFBBT.ib = BlockBTree.RootPage.Offset;
                Header.AllocateNextUniqueID();
                Header.WriteToStream(BaseStream, m_writerCompatibilityMode);
            }
        }

        public void UpdateNodeBTreeRootReference()
        {
            // update header
            if (NodeBTree.RootPage.BlockID.Value != Header.root.BREFNBT.bid.Value)
            {
                Header.root.BREFNBT.bid = NodeBTree.RootPage.BlockID;
                Header.root.BREFNBT.ib = NodeBTree.RootPage.Offset;
                Header.WriteToStream(BaseStream, m_writerCompatibilityMode);
            }
        }

        public void MarkAllocationToBeFreed(ulong offset, int length)
        {
            m_offsetsToFree.Add(offset, length);
        }

        public PSTNode GetNode(InternalNodeName nodeName)
        {
            return GetNode((uint)nodeName);
        }

        public PSTNode GetNode(uint nodeID)
        {
            return GetNode(new NodeID(nodeID));
        }

        public PSTNode GetNode(NodeID nodeID)
        {
            PSTNode node = PSTNode.GetPSTNode(this, nodeID);
            return node;
        }

        public PSTFolder GetFolder(uint nodeID)
        {
            return GetFolder(new NodeID(nodeID));
        }

        public PSTFolder GetFolder(NodeID nodeID)
        {
            PSTFolder folder = PSTFolder.GetFolder(this, nodeID);
            return folder;
        }

        public MessageObject GetMessage(NodeID nodeID)
        {
            MessageObject message = MessageObject.GetMessage(this, nodeID);
            return message;
        }

        public PropertyNameToIDMap NameToIDMap
        {
            get
            {
                if (m_map == null)
                {
                    m_map = new PropertyNameToIDMap(this);
                }
                return m_map;
            }
        }

        public SearchManagementQueue SearchManagementQueue
        {
            get
            {
                if (m_searchManagementQueue == null)
                {
                    m_searchManagementQueue = new SearchManagementQueue(this);
                }
                return m_searchManagementQueue;
            }
        }

        public SearchDomainObject SearchDomainObject
        {
            get
            {
                if (m_searchDomainObject == null)
                {
                    m_searchDomainObject = new SearchDomainObject(this);
                }
                return m_searchDomainObject;
            }
        }

        public PSTFolder RootFolder
        {
            get
            {
                NodeID rootFolderNodeID = new NodeID((uint)InternalNodeName.NID_ROOT_FOLDER);
                PSTFolder rootFolder = PSTFolder.GetFolder(this, rootFolderNodeID);
                return rootFolder;
            }
        }

        public PSTFolder TopOfPersonalFolders
        {
            get
            {
                NodeID topFolderNodeID;
                if (m_header.wVerClient == (int)PSTHeader.ClientVersion.PersonalFolders)
                {
                    topFolderNodeID = StatedTopFolder() ?? new NodeID((uint)InternalNodeName.NID_TOP_OF_PERSONAL_FOLDERS);
                }
                else // OST file
                {
                    topFolderNodeID = new NodeID((uint)InternalNodeName.OST_NID_TOP_OF_PERSONAL_FOLDERS);
                }
                PSTFolder topFolder = PSTFolder.GetFolder(this, topFolderNodeID);
                return topFolder;
            }
        }

        /// <summary>
        /// [ContinuMail 2026] The nodes of one kind with their parents, from the tree of all nodes and not from the lists of the folders.
        /// Reads page by page and keeps none. A page that cannot be read is given to <paramref name="onDamage"/>, and its neighbours are still read.
        /// </summary>
        public IEnumerable<KeyValuePair<uint, uint>> NodesOfType(NodeTypeName type, Action<Exception> onDamage)
        {
            Stack<KeyValuePair<BlockRef, int>> waiting = new Stack<KeyValuePair<BlockRef, int>>();
            waiting.Push(new KeyValuePair<BlockRef, int>(m_header.root.BREFNBT, -1));
            while (waiting.Count > 0)
            {
                KeyValuePair<BlockRef, int> next = waiting.Pop();
                BTreePage page;
                try
                {
                    page = BTreePage.ReadFromStream(m_stream, next.Key);
                    if (next.Value >= 0 && page.cLevel != next.Value) throw new InvalidDataException("Invalid page level");
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException || ex is ObjectDisposedException || (ex is IOException && !(ex is EndOfStreamException))))
                {
                    onDamage(ex);
                    continue;
                }
                if (page is BTreeIndexPage index)
                {
                    // Every level is one lower than the one above, so a page that lists itself ends too.
                    for (int i = index.IndexEntryList.Count - 1; i >= 0; i--) waiting.Push(new KeyValuePair<BlockRef, int>(index.IndexEntryList[i].BREF, page.cLevel - 1));
                }
                else if (page is NodeBTreeLeafPage leaf)
                {
                    foreach (NodeBTreeEntry entry in leaf.NodeEntryList)
                        if (entry.nid.nidType == type) yield return new KeyValuePair<uint, uint>(entry.nid.Value, entry.nidParent.Value);
                }
            }
        }

        // PidTagIpmSubTreeEntryId of the message store ([MS-PST] 2.4.3.1). Outlook always uses the same node, other programs need not.
        private NodeID StatedTopFolder()
        {
            try
            {
                byte[] id = PSTNode.GetPSTNode(this, new NodeID((uint)InternalNodeName.NID_MESSAGE_STORE)).PC.GetBytesProperty((PropertyID)0x35E0);
                if (id == null || id.Length != 24) return null;
                NodeID stated = new NodeID(BitConverter.ToUInt32(id, 20));
                return stated.nidType == NodeTypeName.NID_TYPE_NORMAL_FOLDER && GetNode(stated) != null ? stated : null;
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is IOException || ex is ArgumentException || ex is InvalidOperationException || ex is NullReferenceException || ex is IndexOutOfRangeException || ex is KeyNotFoundException || ex is OverflowException)
            {
                return null;    // the usual node, whose own damage is reported
            }
        }

        public PSTHeader Header
        {
            get
            {
                return m_header;
            }
        }

        public Stream BaseStream
        {
            get
            {
                return m_stream;
            }
        }
        
        public BlockBTree BlockBTree
        {
            get
            {
                if (m_blockBTree == null)
                {
                    BTreePage blockBTreeRootPage = BTreePage.ReadFromStream(m_stream, m_header.root.BREFBBT);
                    m_blockBTree = new BlockBTree(this, blockBTreeRootPage);
                }
                return m_blockBTree;
            }
        }
        
        public NodeBTree NodeBTree
        {
            get
            {
                if (m_nodeBTree == null)
                {
                    BTreePage nodeBTreeRootPage = BTreePage.ReadFromStream(m_stream, m_header.root.BREFNBT);
                    m_nodeBTree = new NodeBTree(this, nodeBTreeRootPage);
                }
                return m_nodeBTree;
            }
        }

        public bool IsSavingChanges
        {
            get
            {
                return m_isSavingChanges;
            }
        }

        public WriterCompatibilityMode WriterCompatibilityMode
        {
            get
            {
                return m_writerCompatibilityMode;
            }
        }

        public static WriterCompatibilityMode AutoDetectPSTWriter(PSTFile file)
        {
            if (file.Header.root.fAMapValid > 0)
            {
                if (file.Header.root.fAMapValid == RootStructure.VALID_AMAP1)
                {
                    return WriterCompatibilityMode.Outlook2003RTM;
                }
                else if (file.Header.root.fAMapValid == RootStructure.VALID_AMAP2)
                {
                    return WriterCompatibilityMode.Outlook2007RTM;
                    // check if DList exist
                }
            }

            // default to Outlook2003
            return WriterCompatibilityMode.Outlook2003RTM;
        }
    }
}
