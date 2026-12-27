// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Vendor;

/// <summary>What a row costs in a table with many rows. Bytes are counted, not time.</summary>
public class LargeTableTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"m2p-table-{Guid.NewGuid():N}.pst");
    private PSTFile? _file;

    public void Dispose() { try { _file?.CloseFile(); } catch { } File.Delete(_path); }

    private PSTFile Create()
    {
        PSTFile.CreateEmptyStore(_path);
        _file = new PSTFile(_path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        _file.BeginSavingChanges();
        return _file;
    }

    private PSTFile Reopen()
    {
        _file!.EndSavingChanges();
        _file.CloseFile();
        return _file = new PSTFile(_path, FileAccess.Read);
    }

    private static Note WithRecipients(PSTFile file, NodeID parent, int count)
    {
        Note note = Note.CreateNewNote(file, parent);
        note.AddRecipients(Enumerable.Range(0, count).Select(i => new MessageRecipient($"Person {i}", $"p{i}@example.com", false)).ToList());
        note.SaveChanges();
        return note;
    }

    private static long Bytes(Action work)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        work();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [Fact]
    public void A_new_row_does_not_copy_the_rows_before_it_for_every_cell()
    {
        PSTFile file = Create();
        Note note = WithRecipients(file, file.TopOfPersonalFolders.NodeID, 400);
        long each = Bytes(() => { for (int i = 0; i < 100; i++) note.RecipientsTable.AddRecipient(file, $"More {i}", $"m{i}@example.com", false); }) / 100;
        Assert.True(each < 130_000, $"{each} bytes for each row");
    }

    [Fact]
    public void Reading_a_cell_does_not_copy_a_block_of_rows()
    {
        PSTFile file = Create();
        NodeID id = WithRecipients(file, file.TopOfPersonalFolders.NodeID, 400).NodeID;
        RecipientsTable table = Reopen().GetMessage(id).RecipientsTable;
        Assert.Equal("Person 399", table.GetStringProperty(399, PropertyID.PidTagDisplayName));
        Assert.Equal("Person 0", table.GetStringProperty(0, PropertyID.PidTagDisplayName));
        long each = Bytes(() => { for (int i = 0; i < 400; i++) Assert.Equal(1, table.GetInt32Property(i, PropertyID.PidTagRecipientType)); }) / 400;
        Assert.True(each < 2_000, $"{each} bytes for each cell");
    }

    // The old search went through the list. Deleting puts the last row in the place of the deleted one.
    [Fact]
    public void The_row_of_an_ID_is_right_after_every_change()
    {
        PSTFile file = Create();
        RecipientsTable table = WithRecipients(file, file.TopOfPersonalFolders.NodeID, 60).RecipientsTable;
        var random = new Random(1);
        uint next = 1000;
        for (int step = 0; step < 300; step++)
        {
            uint gone = 0;
            if (random.Next(5) < 2) table.AddRow(next++);
            else if (table.RowCount > 0)
            {
                int row = random.Next(table.RowCount);
                gone = table.GetRowID(row);
                table.DeleteRow(row);
            }
            if (gone != 0) Assert.Equal(-1, table.GetRowIndex(gone));
            for (int row = 0; row < table.RowCount; row++) Assert.Equal(row, table.GetRowIndex(table.GetRowID(row)));
        }
        Assert.Equal(-1, table.GetRowIndex(next));
    }

    [Fact]
    public void A_row_that_was_left_open_is_stored_and_the_others_stay()
    {
        PSTFile file = Create();
        Note note = WithRecipients(file, file.TopOfPersonalFolders.NodeID, 50);
        RecipientsTable table = note.RecipientsTable;
        Assert.True(table.OpenRow(7));
        Assert.False(table.OpenRow(7));
        table.SetStringProperty(7, PropertyID.PidTagDisplayName, "Changed");
        Assert.Equal("Changed", table.GetStringProperty(7, PropertyID.PidTagDisplayName));
        table.SetStringProperty(8, PropertyID.PidTagDisplayName, "Next");
        note.SaveChanges();

        table = Reopen().GetMessage(note.NodeID).RecipientsTable;
        Assert.Equal(["Person 6", "Changed", "Next", "Person 9"], Enumerable.Range(6, 4).Select(i => table.GetStringProperty(i, PropertyID.PidTagDisplayName)));
    }

    // GetRowIndex gives -1 for an ID that is not there. No row is open then.
    [Fact]
    public void A_row_that_is_not_there_is_an_error_of_the_argument()
    {
        PSTFile file = Create();
        RecipientsTable table = WithRecipients(file, file.TopOfPersonalFolders.NodeID, 3).RecipientsTable;
        Assert.ThrowsAny<ArgumentException>(() => table.GetRowBytes(-1));
    }
}
