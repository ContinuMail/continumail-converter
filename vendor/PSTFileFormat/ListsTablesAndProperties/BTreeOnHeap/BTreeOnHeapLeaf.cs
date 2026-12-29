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
    // Represents BTree node with PC or TCRowID records
    public class BTreeOnHeapLeaf<T> where T : BTreeOnHeapDataRecord, new()
    {
        private static readonly int s_recordLength = new T().RecordLength;

        public List<T> Records = new List<T>();

        // These fields helps us during updates:
        public BTreeOnHeapIndex Index; // The parent of this leaf
        public HeapID HeapID;

        public BTreeOnHeapLeaf()
        { 
        }

        public BTreeOnHeapLeaf(byte[] heapItemBytes) 
        { 
            int offset = 0;

            while (offset < heapItemBytes.Length)
            {
                T record = BTreeOnHeapDataRecord.CreateInstance<T>(heapItemBytes, offset);
                Records.Add(record);
                offset += record.RecordLength;
            }
        }

        public byte[] GetBytes()
        {
            int recordLength = s_recordLength;
            int length = Records.Count * recordLength;
            byte[] buffer = new byte[length];
            int offset = 0;
            foreach (T record in Records)
            {
                record.WriteBytes(buffer, offset);
                offset += recordLength;
            }

            return buffer;
        }

        // ContinuMail addition: a message has about 60 properties, and each change of one wrote all the others again. These give the same
        // bytes as GetBytes after the change. The heap item has the other records as they are, because each change goes to it at once.
        internal static byte[] InsertBytes(byte[] item, int index, T record)
        {
            int at = index * s_recordLength;
            byte[] result = new byte[item.Length + s_recordLength];
            Array.Copy(item, 0, result, 0, at);
            record.WriteBytes(result, at);
            Array.Copy(item, at, result, at + s_recordLength, item.Length - at);
            return result;
        }

        internal static byte[] RemoveBytes(byte[] item, int index)
        {
            int at = index * s_recordLength;
            byte[] result = new byte[item.Length - s_recordLength];
            Array.Copy(item, 0, result, 0, at);
            Array.Copy(item, at + s_recordLength, result, at, result.Length - at);
            return result;
        }

        internal static byte[] ReplaceBytes(byte[] item, int index, T record)
        {
            byte[] result = (byte[])item.Clone();
            record.WriteBytes(result, index * s_recordLength);
            return result;
        }

        public int GetSortedInsertIndex(T recordToInsert)
        {
            int insertIndex = 0;
            while (insertIndex < Records.Count && recordToInsert.CompareTo(Records[insertIndex]) > 0)
            {
                insertIndex++;
            }
            return insertIndex;
        }

        public int InsertSorted(T recordToInsert)
        {
            int insertIndex = GetSortedInsertIndex(recordToInsert);
            Records.Insert(insertIndex, recordToInsert);
            return insertIndex;
        }

        public int GetIndexOfRecord(byte[] key)
        {
            for (int index = 0; index < Records.Count; index++)
            {
                if (Records[index].IsKeyEquals(key))
                {
                    return index;
                }
            }
            return -1;
        }

        /// <returns>Index of record that was removed</returns>
        public int RemoveRecord(byte[] key)
        {
            int index = GetIndexOfRecord(key);
            if (index >= 0)
            {
                Records.RemoveAt(index);
            }
            return index;
        }

        public BTreeOnHeapLeaf<T> Split()
        {
            int newNodeStartIndex = Records.Count / 2;
            BTreeOnHeapLeaf<T> newNode = new BTreeOnHeapLeaf<T>();
            newNode.Index = Index;
            // Heap ID will be given when the item will be added
            for (int index = newNodeStartIndex; index < Records.Count; index++)
            {
                newNode.Records.Add(Records[index]);
            }

            Records.RemoveRange(newNodeStartIndex, Records.Count - newNodeStartIndex);
            return newNode;
        }

        public int MaximumNumberOfRecords
        {
            get
            {
                return HeapOnNode.MaximumAllocationLength / s_recordLength;
            }
        }

        public byte[] NodeKey
        {
            get
            {
                return Records[0].Key;
            }
        }
    }
}
