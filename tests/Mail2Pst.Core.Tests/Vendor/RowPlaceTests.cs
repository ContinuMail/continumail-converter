// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.IO;
using System.Linq;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Vendor;

/// <summary>
/// Outlook keeps the rows of a table in its heap up to about 1,000 bytes. When it deletes a row from a larger one that is
/// still in the heap, it moves the rows and leaves the deleted one there. The folder then shows a mail that is gone.
/// </summary>
public class RowPlaceTests
{
    [Theory]
    [InlineData(3)]
    [InlineData(10)]
    [InlineData(20)]
    [InlineData(60)]
    public void Rows_AreWhereOutlookHasThem(int count)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var mails = Enumerable.Range(0, count).Select(i => new PlannedMessage
            {
                TargetFolderPath = ["Inbox"],
                Message = new MailMessage { Subject = $"m{i}", To = Enumerable.Range(0, i).Select(n => new MailAddress { Email = $"p{n}@example.com" }).ToList() },
            }).ToArray();
            string path = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, mails, dir.FullName, new ConversionReport()));
            var file = new PSTFile(path, FileAccess.Read);
            try
            {
                PSTFolder inbox = file.TopOfPersonalFolders.FindChildFolder("Inbox");
                PSTNode node = file.GetNode(new NodeID((inbox.NodeID.Value & ~0x1Fu) | (uint)NodeTypeName.NID_TYPE_CONTENTS_TABLE));
                Check(new TableContext(new HeapOnNode(node.DataTree), node.SubnodeBTree), count);
                for (int i = 1; i < count; i++) Check(inbox.GetMessage(i).RecipientsTable, i);
            }
            finally { file.CloseFile(); }
        }
        finally { dir.Delete(true); }

        static void Check(TableContext table, int rows)
        {
            Assert.Equal(rows, table.RowCount);
            Assert.True(table.AreRowsInHeap ? rows * table.RowLength <= 1008 : rows * table.RowLength > 1, $"{rows} rows of {table.RowLength} bytes in the heap");
        }
    }
}
