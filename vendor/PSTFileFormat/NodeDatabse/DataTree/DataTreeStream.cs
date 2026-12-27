/* ContinuMail addition to the vendored PSTFileFormat library, under the license of the library.
 *
 * You can redistribute this program and/or modify it under the terms of
 * the GNU Lesser Public License as published by the Free Software Foundation,
 * either version 3 of the License, or (at your option) any later version.
 */
using System;
using System.IO;

namespace PSTFileFormat
{
    /// <summary>
    /// Reads the bytes of a data tree block by block. Only the current block is in memory.
    /// Finds the same damage as DataTree.GetData, but only when it gets there.
    /// </summary>
    public class DataTreeStream : Stream
    {
        private readonly DataTree m_tree;
        private readonly int m_blockCount;
        private readonly long m_length;
        private int m_nextBlock = 0;
        private byte[] m_block = new byte[0];
        private long m_blockStart = 0;
        private long m_position = 0;

        internal DataTreeStream(DataTree tree)
        {
            m_tree = tree;
            m_blockCount = tree.DataBlockCount;
            m_length = tree.CheckedDataLength(m_blockCount);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0)
            {
                return 0;
            }
            if (m_position < m_blockStart)
            {
                m_nextBlock = 0;
                m_blockStart = 0;
                m_block = new byte[0];
            }
            // At the end this also visits blocks that are left. They must be empty.
            while (m_position >= m_blockStart + m_block.Length)
            {
                long start = m_blockStart + m_block.Length;
                if (m_nextBlock == m_blockCount)
                {
                    if (start != m_length)
                    {
                        throw new InvalidDataException("Invalid data tree length");
                    }
                    return 0;
                }
                byte[] block = m_tree.ReadDataBlockWithoutCaching(m_nextBlock);
                if (block.Length > m_length - start)
                {
                    throw new InvalidDataException("Invalid data tree length");
                }
                m_nextBlock++;
                m_blockStart = start;
                m_block = block;
            }
            int at = (int)(m_position - m_blockStart);
            int read = Math.Min(count, m_block.Length - at);
            Array.Copy(m_block, at, buffer, offset, read);
            m_position += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            Position = offset + (origin == SeekOrigin.Current ? m_position : origin == SeekOrigin.End ? m_length : 0);
            return m_position;
        }

        public override long Position
        {
            get { return m_position; }
            set
            {
                if (value < 0)
                {
                    throw new ArgumentOutOfRangeException("value");
                }
                m_position = value;
            }
        }

        public override long Length { get { return m_length; } }
        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return true; } }
        public override bool CanWrite { get { return false; } }
        public override void Flush() { }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
    }
}
