// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Buffers.Binary;
using System.Text;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

[Collection("Alone")]
public sealed class CleanCopyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static readonly string Long = string.Join(' ', Enumerable.Repeat("SECRET plan", 900));

    private string Pst(params string[] mails) => Pst(_ => { }, mails);

    private string Pst(Action<MailMessage> change, params string[] mails)
    {
        var plan = new PstOutputPlan { Name = "A", ToDoBar = true };
        var messages = mails.Select((m, i) =>
        {
            string path = Path.Combine(_dir, "source" + i);
            File.WriteAllText(path, "From - Mon Jan 01 00:00:00 2024\nX-Mozilla-Status: 0001\n" + m + "\n", Encoding.Latin1);
            return new PlannedMessage { TargetFolderPath = ["Inbox"], Message = Assert.Single(new MboxParser(keepOriginals: true).Parse(path)).Message! };
        }).ToList();
        messages.ForEach(m => change(m.Message));
        return Assert.Single(new PstWriter().WritePlan(plan, messages, _dir, new ConversionReport()));
    }

    private static void Edit(string pst, Action<Note> change)
    {
        var file = new PSTFile(pst, FileAccess.ReadWrite);
        try
        {
            file.BeginSavingChanges();
            Note note = Note.GetNote(file, file.TopOfPersonalFolders.FindChildFolder("Inbox").GetMessage(0).NodeID);
            change(note);
            note.SaveChanges();
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
    }

    // Every byte of the file, with the simple coding of a PST taken off.
    private static bool Has(string pst, string text)
    {
        byte[] all = File.ReadAllBytes(pst);
        PSTEncryptionUtils.CryptPermute(all, all.Length, false);
        return all.AsSpan().IndexOf(Encoding.Unicode.GetBytes(text)) >= 0;
    }

    private static string Mail(string text) => "From: a@example.com\nTo: b@example.org\nSubject: s\nX-Odd:kept\nMessage-ID: <1@example.com>\nContent-Type: multipart/mixed; boundary=m\n\n--m\nContent-Type: text/plain\n\n" + text +
        "\n--m\nContent-Type: message/rfc822\n\nFrom: c@example.net\nSubject: inner\nMessage-ID: <2@example.net>\nX-Odd:inside\n\ninner text\n--m\nContent-Type: application/octet-stream; name=f.bin\nContent-Disposition: attachment; filename=f.bin\nContent-Transfer-Encoding: base64\n\n" +
        Convert.ToBase64String(Enumerable.Range(0, 60).Select(i => (byte)i).ToArray()) + "\n--m--\n";

    // The mail that is attached to a mail is that mail itself.
    internal static void MakeLoop(string pst, int row = 0, bool ownValues = false)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        long at; int size, entry = -1; ulong data, sub;
        try
        {
            MessageObject mail = file.TopOfPersonalFolders.FindChildFolder("Inbox").GetMessage(row);
            data = mail.DataTree.RootBlock.BlockID.Value; sub = mail.SubnodeBTree.RootBlock.BlockID.Value;
            AttachmentObject found = Enumerable.Range(0, mail.AttachmentCount).Select(mail.GetAttachmentObject).First(a => a.OpenMailNode() is not null);
            var leaf = (SubnodeLeafBlock)found.SubnodeBTree.RootBlock;
            entry = leaf.rgentries.FindIndex(e => e.nid.Value == found.AttachedNode.SubnodeID.Value);
            var block = file.FindBlockEntryByBlockID(leaf.BlockID.LookupValue);
            at = (long)block.BREF.ib; size = block.cb;
        }
        finally { file.CloseFile(); }
        byte[] all = File.ReadAllBytes(pst);
        Span<byte> bytes = all.AsSpan((int)at, size);
        if (!ownValues) BinaryPrimitives.WriteUInt64LittleEndian(bytes[(8 + entry * 24 + 8)..], data);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes[(8 + entry * 24 + 16)..], sub);
        BinaryPrimitives.WriteUInt32LittleEndian(all.AsSpan((int)at + Block.GetTotalBlockLength(size) - 12), PSTCRCCalculation.ComputeCRC(bytes.ToArray(), size));
        File.WriteAllBytes(pst, all);
    }

    [Fact]
    public void Copy_HasNoOriginalAndNothingThatWasEdited()
    {
        string pst = Pst(Mail(Long), Mail("second"));
        Edit(pst, note => note.Body = "Public plan");
        byte[] before = File.ReadAllBytes(pst);
        Assert.True(Has(pst, "SECRET plan"));

        string copy = Path.Combine(_dir, "copy.pst");
        CleanCopy.Result result = CleanCopy.Make(pst, copy);

        Assert.Equal(4, result.Mails);
        Assert.True(result.Wiped > 0);
        Assert.Equal(before, File.ReadAllBytes(pst));
        Assert.False(Has(copy, "SECRET plan"));
        Assert.True(Has(copy, "Public plan"));
        var file = new PSTFile(copy, FileAccess.Read);
        try
        {
            for (int i = 0; i < 2; i++)
            {
                MessageObject mail = file.TopOfPersonalFolders.FindChildFolder("Inbox").GetMessage(i);
                foreach (MessageObject at in new[] { mail, mail.GetAttachmentObject(0).OpenMessage() })
                    Assert.DoesNotContain(at.PC.GetAllProperties(), p => (int)p.wPropId is >= 0x6610 and <= 0x661F);
            }
        }
        finally { file.CloseFile(); }

        ExportReport report = new PstExportRunner().Run(copy, Path.Combine(_dir, "out"), false);
        Assert.Empty(report.Issues);
        Assert.Equal(0, report.OriginalsReturned);
        string text = File.ReadAllText(Assert.Single(report.MboxFiles));
        Assert.Contains("Public plan", text);
        Assert.Contains("inner text", text);
        Assert.Contains("second", text);
    }

    // Its rows repeat the size of the mail.
    [Fact]
    public void ToDoListOfTheCopy_HasTheSizesOfTheCopy()
    {
        string pst = Pst(m => m.FollowUp = new(2, 6, "Follow up", null, null, null, null, null, null, null) { ToDo = true }, Mail(Long));
        string copy = Path.Combine(_dir, "copy.pst");
        CleanCopy.Make(pst, copy);
        (int Before, int After) sizes = (Size(pst), Size(copy));
        Assert.True(sizes.After < sizes.Before);

        static int Size(string path)
        {
            var file = new PSTFile(path, FileAccess.Read);
            try
            {
                var rows = file.GetNode(0x80050u).TableContext;
                Assert.Equal(1, rows.RowCount);
                int size = file.GetMessage(new NodeID(rows.GetRowID(0))).PC.GetInt32Property(PropertyID.PidTagMessageSize)!.Value;
                Assert.Equal(size, rows.GetInt32Property(0, PropertyID.PidTagMessageSize));
                return size;
            }
            finally { file.CloseFile(); }
        }
    }

    [Fact]
    public void RemovedTag_IsNotInTheCopy()
    {
        string pst = Pst(Mail("x"));
        ushort Id(PSTFile file, string name) => PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, name);
        Edit(pst, note =>
        {
            note.PC.SetMultiStringProperty((PropertyID)Id(note.File, "Keywords"), ["Left"]);
            note.PC.SetStringProperty((PropertyID)Id(note.File, TagIdentity.PropertyName), TagIdentity.Write([new("Left", null, "#FF0000"), new("Divorce", null, null)])!);
        });
        string copy = Path.Combine(_dir, "copy.pst");
        CleanCopy.Make(pst, copy);
        Assert.False(Has(copy, "Divorce"));
        Assert.True(Has(copy, "#FF0000"));
    }

    // Outlook leaves blocks in its table that no item leads to any more.
    [Fact]
    public void BlocksWithoutAnItem_AreGone()
    {
        string pst = Pst(Mail("x")), copy = Path.Combine(_dir, "copy.pst");
        var file = new PSTFile(pst, FileAccess.ReadWrite);
        try
        {
            file.BeginSavingChanges();
            var lost = new DataTree(file);
            lost.AppendData(Encoding.Unicode.GetBytes(string.Concat(Enumerable.Repeat("LOST text ", 2000))));
            lost.SaveChanges();
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
        Assert.True(Has(pst, "LOST text"));
        CleanCopy.Make(pst, copy);
        Assert.False(Has(copy, "LOST text"));
    }

    // Outlook lets a copy of a mail use the same blocks. The other one must stay whole when one is changed.
    [Fact]
    public void MailsThatShareTheirBlocks_StayWhole()
    {
        string pst = Pst(Mail(Long), Mail("second")), copy = Path.Combine(_dir, "copy.pst");
        var file = new PSTFile(pst, FileAccess.ReadWrite);
        try
        {
            file.BeginSavingChanges();
            MessageObject mail = file.TopOfPersonalFolders.FindChildFolder("Inbox").GetMessage(0);
            NodeBTreeEntry entry = file.FindNodeEntryByNodeID(mail.NodeID.Value);
            file.BlockBTree.IncrementBlockEntryReferenceCount(entry.bidData);
            file.BlockBTree.IncrementBlockEntryReferenceCount(entry.bidSub);
            file.NodeBTree.InsertNodeEntry(file.Header.AllocateNextNodeID(NodeTypeName.NID_TYPE_NORMAL_MESSAGE), mail.DataTree, mail.SubnodeBTree, entry.nidParent);
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
        Assert.Equal(6, CleanCopy.Make(pst, copy).Mails);
    }

    [Fact]
    public void CopyThatIsNotTheSame_IsNotKept()
    {
        string pst = Pst(Mail("x")), copy = Path.Combine(_dir, "copy.pst");
        CleanCopy.BeforeComparing = path => Edit(path, note => note.PC.SetStringProperty(PropertyID.PidTagSubject, "other"));
        try { Assert.Contains("not the same", Assert.Throws<InvalidDataException>(() => CleanCopy.Make(pst, copy)).Message); }
        finally { CleanCopy.BeforeComparing = null; }
        Assert.Empty(Directory.GetFiles(_dir, "copy*"));
    }

    [Fact]
    public void FileThatIsThere_IsNotReplaced()
    {
        string pst = Pst(Mail("x"));
        byte[] before = File.ReadAllBytes(pst);
        Assert.Throws<IOException>(() => CleanCopy.Make(pst, pst));
        Assert.Equal(before, File.ReadAllBytes(pst));
    }

    // A run that was killed leaves a file with everything in it, in the folder from which the user gives the copy away.
    [Fact]
    public void WhatAKilledRunLeft_IsNamed()
    {
        string pst = Pst(Mail("x")), copy = Path.Combine(_dir, "copy.pst"), left = copy + ".partial-" + new string('a', 32);
        File.WriteAllText(left, "old");
        File.WriteAllText(copy + ".partial-notes", "of the user");
        File.WriteAllText(Path.Combine(_dir, "other.pst.partial-" + new string('b', 32)), "of another copy");
        Assert.Equal([left], CleanCopy.Leftovers(copy));
        CleanCopy.Make(pst, copy);
        Assert.Equal([left], CleanCopy.Leftovers(copy));      // it is named and never deleted
    }

    [Theory]
    [InlineData(14)]
    [InlineData(36)]
    public void AnotherKindOfFile_IsNamedAsThat(byte version)
    {
        string pst = Pst(Mail("x")), copy = Path.Combine(_dir, "copy.pst");
        byte[] bytes = File.ReadAllBytes(pst);
        bytes[10] = version;
        File.WriteAllBytes(pst, bytes);
        Assert.Contains("PST from Outlook 2002 or older", Assert.Throws<InvalidDataException>(() => CleanCopy.Make(pst, copy)).Message);
        Assert.Empty(Directory.GetFiles(_dir, "copy*"));
    }

    // Two folders and the To-Do List, and more mails than are saved at once. Every row has the size of its mail.
    [Fact]
    public void ManyMails_AreCleanedWithTheRowsOfAllTheirTables()
    {
        var plan = new PstOutputPlan { Name = "A", ToDoBar = true };
        string path = Path.Combine(_dir, "source"), copy = Path.Combine(_dir, "copy.pst");
        File.WriteAllText(path, string.Concat(Enumerable.Range(0, 450).Select(i => $"From - Mon Jan 01 00:00:00 2024\nX-Mozilla-Status: 0001\nFrom: a@example.com\nSubject: s{i}\nX-Odd:kept\nMessage-ID: <{i}@example.com>\n\n{new string('x', i % 90)}\n\n")));
        List<PlannedMessage> mails = new MboxParser(keepOriginals: true).Parse(path).Select((m, i) => new PlannedMessage { TargetFolderPath = [i % 3 == 0 ? "One" : "Two"], Message = m.Message! }).ToList();
        for (int i = 0; i < mails.Count; i += 5) mails[i].Message.FollowUp = new(2, 6, "Follow up", null, null, null, null, null, null, null) { ToDo = true };
        string pst = Assert.Single(new PstWriter().WritePlan(plan, mails, _dir, new ConversionReport()));

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(450, CleanCopy.Make(pst, copy).Mails);
        Assert.InRange((GC.GetAllocatedBytesForCurrentThread() - before) / 450, 1, 2_000_000);     // 3.5 MB for each small mail before

        var file = new PSTFile(copy, FileAccess.Read);
        try
        {
            int rows = 0;
            foreach (TableContext table in new[] { "One", "Two" }.Select(n => (TableContext)file.TopOfPersonalFolders.FindChildFolder(n).GetContentsTable()).Append(file.GetNode(0x80050u).TableContext))
                for (int row = 0; row < table.RowCount; row++, rows++)
                {
                    PropertyContext mail = file.GetMessage(new NodeID(table.GetRowID(row))).PC;
                    Assert.Equal(mail.GetInt32Property(PropertyID.PidTagMessageSize), table.GetInt32Property(row, PropertyID.PidTagMessageSize));
                    Assert.Null(mail.GetRecordByPropertyID((PropertyID)0x6610));
                }
            Assert.Equal(450 + 90, rows);
        }
        finally { file.CloseFile(); }
    }

    [Fact]
    public void Cancelled_LeavesNothing()
    {
        string pst = Pst(Mail("x"));
        Assert.ThrowsAny<OperationCanceledException>(() => CleanCopy.Make(pst, Path.Combine(_dir, "copy.pst"), new CancellationToken(true)));
        Assert.Empty(Directory.GetFiles(_dir, "copy*"));
    }
}
