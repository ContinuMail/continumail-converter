// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;
using PstBlock = PSTFileFormat.Block;

namespace Mail2Pst.Core.Tests.Writing;

/// <summary>
/// ScanPST compares a value over 2,048 bytes in the row of a folder with the one in the message by block number, so
/// both must use one block. Its reference count says so, and deleting one side must leave the other.
/// </summary>
public sealed class PstWriterSubjectTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("m2p-subject-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static MailMessage Mail(string subject) => new()
    {
        Subject = subject,
        From = new MailAddress { Name = "Alice", Email = "alice@example.com" },
        To = { new MailAddress { Email = "bob@example.com" } },
        TextBody = "body of " + subject.Length,
        Source = new SourceReference { SourcePath = "test.mbox", Identifier = "msg#" + subject.Length },
    };

    private static string Text(int length) => string.Concat(Enumerable.Range(0, length / 6 + 1).Select(i => $"{i:00000} "))[..(length - 1)] + "E";

    private string Write(ConversionReport report, params MailMessage[] mails) => new PstWriter().WritePlan(
        new PstOutputPlan { Name = "Test" + Guid.NewGuid().ToString("N")[..6], MaxSizeBytes = 100L * 1024 * 1024 },
        mails.Select(m => new PlannedMessage { TargetFolderPath = ["Inbox"], Message = m }).ToList(), _dir, report)[0];

    private static T Open<T>(string path, Func<PSTFile, PSTFolder, T> read)
    {
        var pst = new PSTFile(path, FileAccess.Read);
        try { return read(pst, pst.TopOfPersonalFolders.FindChildFolder("Inbox")!); }
        finally { pst.CloseFile(); }
    }

    private static void Change(string path, Action<PSTFile, PSTFolder> change)
    {
        var pst = new PSTFile(path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try { pst.BeginSavingChanges(); var folder = pst.TopOfPersonalFolders.FindChildFolder("Inbox")!; change(pst, folder); folder.SaveChanges(); pst.EndSavingChanges(); }
        finally { pst.CloseFile(); }
    }

    private static string? Cell(TableContext table, int row, PropertyID id) => table.GetStringProperty(row, id);

    // The block behind a value, and how many use it. Null when the value is in the heap.
    private static (ulong Block, int Count)? Block(PSTFile pst, HeapOrNodeID value, SubnodeBTree nodes)
    {
        if (value.IsHeapID) return null;
        BlockID id = nodes.GetSubnode(value.NodeID).DataTree.RootBlock.BlockID;
        return (id.LookupValue, pst.BlockBTree.FindBlockEntryByBlockID(id.LookupValue).cRef);
    }

    private static (ulong, int)? OfRow(PSTFile pst, TableContext table, int row, PropertyID id) =>
        Block(pst, new HeapOrNodeID(table.GetInternalCellBytes(row, table.GetColumnIndexByPropertyTag(id, PropertyTypeName.PtypString))), table.SubnodeBTree);

    private static (ulong, int)? OfMail(PSTFile pst, MessageObject mail, PropertyID id) => Block(pst, mail.PC.GetRecordByPropertyID(id).HeapOrNodeID, mail.SubnodeBTree);

    public static TheoryData<string> Subjects()
    {
        var all = new TheoryData<string>();
        foreach (int n in new[] { 1, 252, 253, 254, 255, 256, 1018, 1019, 1020, 1021, 1022, 1023, 1024, 1025, 1788, 1789, 1790, 1791, 3479, 4088, 4089, 10_000, 70_000 }) all.Add(Text(n));
        foreach (int n in new[] { 252, 253, 1019, 1020, 1023, 4087 }) all.Add(Text(n) + "\U0001F600 end");
        all.Add("Re: " + Text(2000));
        return all;
    }

    [Theory, MemberData(nameof(Subjects))]
    public void Subject_IsKeptInFull(string subject)
    {
        var report = new ConversionReport();
        string path = Write(report, Mail("before"), Mail(subject), Mail("after"));
        string title = subject.StartsWith("Re: ") ? subject[4..] : subject;
        // With a longer topic Outlook refuses to copy the mail, and drops it without a word when it is attached to another.
        string topic = title.Length <= 4088 ? title : title[..(char.IsHighSurrogate(title[4087]) ? 4087 : 4088)];

        // Outlook shows 253 characters. That is said, and nothing is taken from the text.
        Assert.Equal(subject.Length > 253 ? new[] { "subject-shown-shortened" } : [], report.Issues.Select(i => i.Code));
        Assert.All(report.Issues, i => Assert.Equal(Mail2Pst.Core.Reporting.IssueOrigin.Destination, i.Origin));   // a known limitation
        Open(path, (pst, folder) =>
        {
            TableContext table = folder.GetContentsTable();
            MessageObject mail = folder.GetMessage(1);
            Assert.Equal(subject, mail.Subject);
            Assert.Equal(topic, mail.ConversationTopic);
            Assert.Equal(title, mail.PC.GetStringProperty((PropertyID)0x0E1D));
            Assert.Equal(mail.PC.GetStringProperty(PropertyID.PidTagSubject), Cell(table, 1, PropertyID.PidTagSubject));
            Assert.Equal(topic, Cell(table, 1, PropertyID.PidTagConversationTopic));
            foreach (PropertyID id in new[] { PropertyID.PidTagSubject, PropertyID.PidTagConversationTopic })
            {
                (ulong, int)? row = OfRow(pst, table, 1, id), own = OfMail(pst, mail, id);
                Assert.Equal(own, row);
                Assert.Equal(mail.PC.GetStringProperty(id).Length > 1020 ? 3 : 0, row?.Item2 ?? 0);
            }
            Assert.Equal("before", folder.GetMessage(0).Subject);
            Assert.Equal("after", folder.GetMessage(2).Subject);
            return 0;
        });
    }

    [Fact]
    public void OtherLongValuesOfTheRow_ShareTheirBlockToo()
    {
        MailMessage mail = Mail("many");
        for (int i = 0; i < 200; i++) mail.To.Add(new MailAddress { Name = $"Person number {i}", Email = $"p{i}@example.com" });
        mail.MessageId = "<" + new string('m', 1500) + "@example.com>";
        string path = Write(new ConversionReport(), mail);

        Open(path, (pst, folder) =>
        {
            TableContext table = folder.GetContentsTable();
            foreach (PropertyID id in new[] { PropertyID.PidTagDisplayTo, PropertyID.PidTagInternetMessageId })
            {
                Assert.Equal(3, OfRow(pst, table, 0, id)?.Item2);
                Assert.Equal(OfMail(pst, folder.GetMessage(0), id), OfRow(pst, table, 0, id));
            }
            return 0;
        });
    }

    [Theory, InlineData(1015), InlineData(1021), InlineData(5000)]
    public void ALongFileName_SharesItsBlockWithTheListOfFiles(int length)
    {
        MailMessage mail = Mail("file");
        string name = new string('f', length - 4) + ".txt";
        mail.Attachments.Add(new MailAttachment { FileName = name, MimeType = "text/plain", Content = AttachmentContent.FromBytes("text"u8.ToArray()) });
        string path = Write(new ConversionReport(), mail);

        Open(path, (pst, folder) =>
        {
            MessageObject stored = folder.GetMessage(0);
            AttachmentObject file = stored.GetAttachmentObject(0);
            Assert.Equal(name, file.PC.GetStringProperty(PropertyID.PidTagAttachLongFilename));
            Assert.Equal(name, Cell(stored.AttachmentTable, 0, PropertyID.PidTagAttachLongFilename));
            (ulong, int)? row = OfRow(pst, stored.AttachmentTable, 0, PropertyID.PidTagAttachLongFilename);
            Assert.Equal(Block(pst, file.PC.GetRecordByPropertyID(PropertyID.PidTagAttachLongFilename).HeapOrNodeID, file.SubnodeBTree), row);
            Assert.Equal(length > 1020 ? 3 : null, row?.Item2);
            return 0;
        });
        Change(path, (pst, folder) => folder.DeleteMessage(folder.GetMessage(0)));
        Assert.Equal(0, Open(path, (pst, folder) => folder.MessageCount));
    }

    [Theory, InlineData(1500), InlineData(3000), InlineData(10_000), InlineData(5_000_000)]
    public void DeletingOneSide_KeepsTheOther(int length)
    {
        string subject = Text(length), path = Write(new ConversionReport(), Mail(subject), Mail("after"));
        List<ulong> blocks = [];

        Change(path, (pst, folder) =>
        {
            blocks = Leaves(pst, folder.GetMessage(0));
            folder.RemoveMessage(folder.GetMessage(0));
        });
        Open(path, (pst, folder) =>
        {
            Assert.Equal(1, folder.MessageCount);
            Assert.All(blocks, b => Assert.Equal(2, pst.BlockBTree.FindBlockEntryByBlockID(b).cRef));
            return 0;
        });
    }

    [Theory, InlineData(1500), InlineData(10_000)]
    public void DeletingTheMail_FreesTheSharedBlocks(int length)
    {
        string path = Write(new ConversionReport(), Mail(Text(length)), Mail("after"));
        List<ulong> blocks = [];

        Change(path, (pst, folder) => { MessageObject mail = folder.GetMessage(0); blocks = Leaves(pst, mail); folder.DeleteMessage(mail); });
        Open(path, (pst, folder) =>
        {
            Assert.All(blocks, b => Assert.Null(pst.BlockBTree.FindBlockEntryByBlockID(b)));
            Assert.Equal("after", folder.GetMessage(0).Subject);
            Assert.Equal("after", folder.GetMessage(0).ConversationTopic);
            return 0;
        });
    }

    [Theory, InlineData(1500, 1400), InlineData(10_000, 9000), InlineData(10_000, 20), InlineData(1500, 20)]
    public void ANewSubject_ReachesBothSides(int before, int after)
    {
        string path = Write(new ConversionReport(), Mail(Text(before)), Mail("after")), subject = Text(after).Replace('0', 'x');

        Change(path, (pst, folder) =>
        {
            MessageObject mail = folder.GetMessage(0);
            mail.Subject = subject;
            mail.SaveChanges();
            // The row still shows the old text, in full, until it is updated.
            Assert.Equal(Text(before), Cell(folder.GetContentsTable(), 0, PropertyID.PidTagSubject)![2..]);
            folder.UpdateMessage(mail);
            folder.UpdateMessage(mail);     // a second time changes nothing
        });
        Open(path, (pst, folder) =>
        {
            TableContext table = folder.GetContentsTable();
            Assert.Equal(subject, folder.GetMessage(0).Subject);
            Assert.Equal(subject, Cell(table, 0, PropertyID.PidTagSubject)![2..]);
            Assert.Equal(MessageObject.TopicOf(subject), folder.GetMessage(0).ConversationTopic);
            Assert.Equal(MessageObject.TopicOf(subject), Cell(table, 0, PropertyID.PidTagConversationTopic));
            foreach (PropertyID id in new[] { PropertyID.PidTagSubject, PropertyID.PidTagConversationTopic })
                Assert.Equal(OfMail(pst, folder.GetMessage(0), id), OfRow(pst, table, 0, id));
            Assert.Equal(after > 1018 ? 3 : null, OfRow(pst, table, 0, PropertyID.PidTagSubject)?.Item2);
            return 0;
        });
    }

    // Every block of the topic: the root and, for a long text, the blocks below it.
    private static List<ulong> Leaves(PSTFile pst, MessageObject mail)
    {
        DataTree tree = mail.SubnodeBTree.GetSubnode(mail.PC.GetRecordByPropertyID(PropertyID.PidTagConversationTopic).HeapOrNodeID.NodeID).DataTree;
        var all = new List<ulong>();
        void Visit(PstBlock block)
        {
            all.Add(block.BlockID.LookupValue);
            foreach (BlockID below in (block as XBlock)?.rgbid ?? (block as XXBlock)?.rgbid ?? []) Visit(pst.FindBlockByBlockID(below.LookupValue));
        }
        Visit(tree.RootBlock);
        return all;
    }

    [Fact]
    public void RepeatedReplyMarks_DoNotTakeMoreTimeThanTheirLength()
    {
        string subject = string.Concat(Enumerable.Repeat("Re: ", 400_000)) + "x";
        var watch = System.Diagnostics.Stopwatch.StartNew();

        string path = Write(new ConversionReport(), Mail(subject));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"{watch.Elapsed}");   // copying the rest for each mark takes minutes
        Assert.Equal("x", Open(path, (_, folder) => folder.GetMessage(0).PC.GetStringProperty(PropertyID.PidTagConversationTopic)));
    }

    // The tree of a folder has room for 510 blocks. New values come at the end, so a full block must stay full.
    [Fact]
    public void ManyLongSubjectsInOneFolder_FillTheBlocks_AndEachKeyIsRightAfterDeleting()
    {
        string text = Text(1100);
        string path = Write(new ConversionReport(), Enumerable.Range(0, 600).Select(i => Mail(text + i)).ToArray());
        Assert.Equal([340, 340, 340, 181], Leaves(path).Select(l => l.Count));   // subject and topic of each mail, and the rows

        Change(path, (_, folder) => { for (int i = 0; i < 200; i++) folder.DeleteMessage(folder.GetMessage(0)); });

        Assert.Equal(801, Leaves(path).Sum(l => l.Count));
        Assert.All(Leaves(path), l => Assert.Equal(l.First, l.Key));
        Open(path, (_, folder) =>
        {
            var table = folder.GetContentsTable();
            for (int i = 0; i < 400; i++) Assert.Equal(folder.GetMessage(i).SubjectRaw, Cell(table, i, PropertyID.PidTagSubject));
            Assert.Equal(400, Enumerable.Range(0, 400).Select(i => folder.GetMessage(i).SubjectRaw).Distinct().Count());
            return 0;
        });

        static List<(int Count, uint First, uint Key)> Leaves(string path) => Open(path, (pst, folder) =>
            ((SubnodeIntermediateBlock)folder.GetContentsTable().SubnodeBTree.RootBlock).rgentries.Select(e =>
            {
                var leaf = (SubnodeLeafBlock)pst.FindBlockByBlockID(e.bid);
                return (leaf.rgentries.Count, leaf.rgentries[0].nid.Value, e.nid.Value);
            }).ToList());
    }

    [Fact]
    public void EstimatedSize_CountsEveryCopyOfTheSubject() =>
        Assert.True(PstWriter.EstimateMessageSize(Mail(Text(100_000))) >= 600_000);   // subject, subject without its mark, topic
}
