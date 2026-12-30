// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.IO;
using System.Linq;
using System.Reflection;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Vendor;

/// <summary>What a reader asks for again in a file that is only read. The answer stays the same, only the work is done once.</summary>
public class ReadOnceTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"m2p-once-{Guid.NewGuid():N}.pst");
    private PSTFile? _file;

    public void Dispose() { _file?.CloseFile(); File.Delete(_path); }

    // One mail in a file that is only read then.
    private MessageObject Stored(int recipients, params (PropertyID Id, string Text)[] texts)
    {
        PSTFile.CreateEmptyStore(_path);
        var file = new PSTFile(_path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        NodeID id;
        try
        {
            file.BeginSavingChanges();
            Note note = Note.CreateNewNote(file, file.TopOfPersonalFolders.NodeID);
            note.AddRecipients(Enumerable.Range(0, recipients).Select(i => new MessageRecipient($"Person {i}", $"p{i}@example.com", false)).ToList());
            foreach ((PropertyID key, string text) in texts) note.PC.SetStringProperty(key, text);
            note.SaveChanges();
            id = note.NodeID;
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
        _file = new PSTFile(_path, FileAccess.Read);
        return _file.GetMessage(id);
    }

    private static long Each(Action work)
    {
        work();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 50; i++) work();
        return (GC.GetAllocatedBytesForCurrentThread() - before) / 50;
    }

    [Fact]
    public void A_table_that_is_not_there_is_looked_up_once()
    {
        MessageObject mail = Stored(0, (PropertyID.PidTagBody, new string('b', 9000)));
        Assert.NotNull(mail.SubnodeBTree);
        Assert.Equal((0, 0), (mail.RecipientCount, mail.AttachmentCount));
        long each = Each(() => _ = mail.RecipientCount + mail.AttachmentCount);
        Assert.Equal((0, 0), (mail.RecipientCount, mail.AttachmentCount));
        Assert.Null(mail.GetRecipient(0));
        Assert.True(each == 0, $"{each} bytes for each question");
    }

    [Theory]
    [InlineData(3)]      // rows in the heap
    [InlineData(400)]    // rows in blocks of their own
    public void The_cells_of_a_row_do_not_copy_the_row_each(int recipients)
    {
        RecipientsTable table = Stored(recipients).RecipientsTable;
        long each = Each(() => { for (int i = 0; i < 10; i++) table.GetInt32Property(1, PropertyID.PidTagRecipientType); }) / 10;
        foreach (int row in new[] { 0, 1, recipients - 1, 0 })
        {
            Assert.Equal($"Person {row}", table.GetStringProperty(row, PropertyID.PidTagDisplayName));
            Assert.Equal(row + 1, table.GetInt32Property(row, PropertyID.PidTagLtpRowId));
        }
        Assert.ThrowsAny<ArgumentException>(() => table.GetInt32Property(recipients, PropertyID.PidTagRecipientType));
        Assert.Equal(1, table.GetInt32Property(0, PropertyID.PidTagLtpRowId));
        Assert.True(each < 100, $"{each} bytes for each cell");
    }

    // Counts how often the place of a block is read.
    private sealed class Counting(string path) : FileStream(path, FileMode.Open, FileAccess.Read)
    {
        public long Place;
        public int Count;
        public override int Read(Span<byte> buffer) { byte[] bytes = new byte[buffer.Length]; int n = Read(bytes, 0, bytes.Length); bytes.AsSpan(0, n).CopyTo(buffer); return n; }
        public override int Read(byte[] buffer, int offset, int count) { if (Position == Place) Count++; return base.Read(buffer, offset, count); }
    }

    // The check after writing must not read a block less often because a row is kept. A large heap is not kept as a whole.
    // Our own tables have their rows in blocks of their own before the heap is that large, so other items fill the heap here.
    [Fact]
    public void Keeping_a_row_does_not_save_a_reading_of_its_block()
    {
        PSTFile.CreateEmptyStore(_path);
        var file = new PSTFile(_path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        NodeID id;
        HeapID[] others;
        try
        {
            file.BeginSavingChanges();
            Note note = Note.CreateNewNote(file, file.TopOfPersonalFolders.NodeID);
            note.AddRecipients(Enumerable.Range(0, 5).Select(i => new MessageRecipient($"Person {i}", $"p{i}@example.com", false)).ToList());
            others = Enumerable.Range(0, 200).Select(_ => note.RecipientsTable.Heap.AddItemToHeap(new byte[3500])).ToArray();
            note.SaveChanges();
            id = note.NodeID;
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }

        int Readings(bool rowEachTime)
        {
            _file = new PSTFile(_path, FileAccess.Read);
            const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance;
            FieldInfo stream = typeof(PSTFile).GetField("m_stream", hidden)!;
            ((FileStream)stream.GetValue(_file)!).Dispose();
            var counting = new Counting(_path);
            stream.SetValue(_file, counting);
            RecipientsTable table = _file.GetMessage(id).RecipientsTable;
            HeapOrNodeID rows = ((TableContextInfo)typeof(TableContext).GetField("m_tcInfo", hidden)!.GetValue(table)!).hnidRows;
            Assert.False(table.Heap.StaysInMemory, "the heap is too small for this test");
            Assert.True(rows.IsHeapID, "the rows are not in the heap");
            counting.Place = (long)_file.FindBlockEntryByBlockID(((XBlock)table.Heap.DataTree.RootBlock).rgbid[rows.HeapID.hidBlockIndex].LookupValue).BREF.ib;
            foreach (PropertyID number in new[] { PropertyID.PidTagRecipientType, PropertyID.PidTagObjectType, PropertyID.PidTagLtpRowId })
            {
                if (rowEachTime) table.GetRowBytes(1);
                Assert.NotNull(table.GetInt32Property(1, number));
                foreach (HeapID other in others.Where(o => o.hidBlockIndex != rows.HeapID.hidBlockIndex)) Assert.Equal(3500, table.Heap.GetHeapItem(other).Length);
            }
            _file.CloseFile();
            return counting.Count;
        }
        int before = Readings(true);
        Assert.True(before >= 2, $"the block of the rows was read only {before} times");
        Assert.Equal(before, Readings(false));
    }
}
