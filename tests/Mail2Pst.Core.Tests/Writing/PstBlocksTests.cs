// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Writing;

/// <summary>
/// The comparison of the mails does not read every block of the finished file, for example not the rows of the list of mails in a folder.
/// So every block and page is read once more, and one wrong bit in any of them stops the run.
/// </summary>
public sealed class PstBlocksTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly FieldInfo Stream = typeof(PSTFile).GetField("m_stream", Hidden)!;

    private sealed record Part(string What, long At, int Length, bool Page);

    // Found with the library, not with the code under test.
    private static List<Part> Parts(string pst)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            RootStructure root = file.Header.root;
            var parts = new List<Part> { new("list of densities", DensityListPage.FirstPageOffset, 512, true) };
            for (int i = 0; i < root.NumberOfAllocationMapPages; i++)
            {
                parts.Add(new("map", AllocationMapPage.FirstPageOffset + (long)i * AllocationMapPage.MapppedLength, 512, true));
                if (i % 8 == 0) parts.Add(new("map of pages", PMapPage.FirstPageOffset + (long)i * AllocationMapPage.MapppedLength, 512, true));
            }
            Walk(root.BREFNBT);
            Walk(root.BREFBBT);
            return parts;

            void Walk(BlockRef at)
            {
                parts.Add(new("page of a tree", (long)at.ib, 512, true));
                BTreePage page = BTreePage.ReadFromStream(file.BaseStream, at);
                if (page is BTreeIndexPage index) foreach (BTreeIndexEntry entry in index.IndexEntryList) Walk(entry.BREF);
                if (page is BlockBTreeLeafPage leaf) foreach (BlockBTreeEntry block in leaf.BlockEntryList) parts.Add(new("block", (long)block.BREF.ib, block.cb, false));
            }
        }
        finally { file.CloseFile(); }
    }

    private static void Flip(string path, long at, int bit)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        Flip(file, at, bit);
    }

    private static void Flip(FileStream file, long at, int bit)
    {
        file.Position = at;
        int was = file.ReadByte();
        file.Position = at;
        file.WriteByte((byte)(was ^ 1 << bit));
    }

    private static void Check(string path) => PstBlocks.Check([path], CancellationToken.None);

    [Fact]
    public void One_wrong_bit_is_found_in_every_block_page_and_map_and_in_the_header()
    {
        Assert.Null(Run("good", null));
        string pst = Path.Combine(_dir, "good", "Mail.pst");
        Check(pst);
        List<Part> parts = Parts(pst);
        Assert.True(parts.Count(p => !p.Page) > 200);
        var random = new Random(7);
        var missed = new List<string>();
        // One opening for all: a virus scanner looks at each file that was changed and closed.
        using var file = new FileStream(pst, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, bufferSize: 0);
        foreach (Part part in parts)
        {
            int trailer = part.Page ? 496 : Block.GetTotalBlockLength(part.Length) - 16;
            // The data, and each value of the end: for a page its kind twice, then as in a block (length,) signature, checksum and ID.
            // Readers must ignore the lowest bit of the ID of a block.
            foreach (int at in new[] { 0, random.Next(part.Page ? 496 : part.Length), (part.Page ? 496 : part.Length) - 1, trailer, trailer + 1, trailer + 2, trailer + 5, trailer + 9, trailer + 15 })
                Try(part.What, part.At + at, random.Next(8));
        }
        // The two checksums of the header, what they are for, and the zeros at its end.
        for (int at = 4; at < PSTHeader.HeaderLength; at++) Try("header", at, random.Next(8));
        Assert.Empty(missed);
        PstBlocks.Check(file, CancellationToken.None);

        void Try(string what, long at, int bit)
        {
            Flip(file, at, bit);
            if (Record.Exception(() => PstBlocks.Check(file, CancellationToken.None)) is not InvalidChecksumException) missed.Add($"{what}, byte {at:X}");
            Flip(file, at, bit);
        }
    }

    // No checksum covers the first four bytes, but nothing can open such a file.
    [Fact]
    public void A_file_with_a_wrong_beginning_is_not_published()
    {
        Assert.StartsWith("Failed to open output PST", Run("bad", pst => Flip(pst, 1, 3))?.Message);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "bad"), "*.pst"));
    }

    // The first of these maps comes at 32.5 MB. LargeStoreFPMapTests has the one that comes at 2 GB.
    [Fact]
    public void One_wrong_bit_is_found_in_the_map_of_free_space()
    {
        string pst = Path.Combine(_dir, "large.pst");
        PSTFile.CreateEmptyStore(pst);
        var large = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            large.BeginSavingChanges();
            while (large.BaseStream.Length < FreeMapPage.FirstPageOffset + 512) AllocationHelper.AllocateSpaceForBlock(large, 8192);
            large.EndSavingChanges();
        }
        finally { large.CloseFile(); }
        using var file = new FileStream(pst, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, bufferSize: 0);
        PstBlocks.Check(file, CancellationToken.None);
        for (int at = 0; at < 512; at += at < 490 ? 49 : 1)
            for (int bit = 0; bit < 8; bit++)
            {
                Flip(file, FreeMapPage.FirstPageOffset + at, bit);
                Assert.Throws<InvalidChecksumException>(() => PstBlocks.Check(file, CancellationToken.None));
                Flip(file, FreeMapPage.FirstPageOffset + at, bit);
            }
        PstBlocks.Check(file, CancellationToken.None);
    }

    // The map of the file says which space is taken. Nothing that is taken may be left unread.
    [Fact]
    public void All_space_that_is_taken_belongs_to_a_block_or_a_page()
    {
        Assert.Null(Run("good", null));
        string pst = Path.Combine(_dir, "good", "Mail.pst");
        byte[] data = File.ReadAllBytes(pst);
        var known = Parts(pst).SelectMany(p => Enumerable.Range(0, (p.Page ? 512 : Block.GetTotalBlockLength(p.Length)) / 64).Select(n => p.At + n * 64)).ToHashSet();
        for (long map = AllocationMapPage.FirstPageOffset; map < data.Length; map += AllocationMapPage.MapppedLength)
            for (int slot = 0; slot < 496 * 8; slot++)
                if ((data[map + slot / 8] & 0x80 >> slot % 8) != 0) Assert.Contains(map + slot * 64L, known);
    }

    [Fact]
    public void A_file_that_ends_early_is_damaged()
    {
        Assert.Null(Run("good", null));
        string pst = Path.Combine(_dir, "good", "Mail.pst");
        long length = new FileInfo(pst).Length;
        foreach (long less in new[] { length - 1, length / 2, 0x4400, 564, 563, 0 })
        {
            using (var file = new FileStream(pst, FileMode.Open, FileAccess.ReadWrite)) file.SetLength(less);
            Assert.IsType<InvalidChecksumException>(Record.Exception(() => Check(pst)));
        }
    }

    [Fact]
    public void Cancelling_stops_the_reading()
    {
        Assert.Null(Run("good", null));
        Assert.Throws<OperationCanceledException>(() => PstBlocks.Check([Path.Combine(_dir, "good", "Mail.pst")], new CancellationToken(true)));
    }

    private static string Text(Exception? error) => Mail2Pst.Core.Reporting.UserMessage.ForError(error!, "Conversion failed.");

    // A block that the comparison of the mails reads, and one that it does not: the user gets the same.
    [Fact]
    public void The_error_is_the_same_as_for_a_damaged_mail()
    {
        Exception? mail = Run("mail", pst => Flip(pst, Find(pst, "text of a mail"), 3)), rows = Run("rows", pst => Flip(pst, Find(pst, "rows of a folder"), 3));
        Assert.Contains("PstReadback", mail!.StackTrace);
        Assert.Contains("PstBlocks", rows!.StackTrace);
        Assert.Equal("Conversion failed. The PST file is damaged (checksum mismatch).", Text(mail));
        Assert.Equal(Text(mail), Text(rows));
        Assert.Equal(Directory.GetDirectories(Path.Combine(_dir, "mail")).Length, Directory.GetDirectories(Path.Combine(_dir, "rows")).Length);
    }

    // The damage comes when a part is closed, or in a part that was finished long before, when the last one is closed.
    [Theory]
    [InlineData(-1, -1)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(12, 12)]
    [InlineData(1, 12)]
    [InlineData(2, 12)]
    public void Every_part_of_a_split_output_is_read(int damaged, int when)
    {
        int closed = 0;
        Exception? error = Run("split", pst =>
        {
            if (++closed != when) return;
            string[] parts = [.. Directory.GetFiles(Path.GetDirectoryName(pst)!, "*.pst").Order()];
            Assert.Equal(when, parts.Length);
            Flip(parts[damaged - 1], Find(parts[damaged - 1], "empty table of recipients"), 3);
        }, large: 12);
        Assert.Equal(12, closed);      // one mail in each
        string output = Path.Combine(_dir, "split");
        if (when < 0) Assert.Null(error);
        else Assert.Contains("PstBlocks", Assert.IsType<InvalidChecksumException>(error).StackTrace);
        Assert.Equal(when < 0 ? 12 : 0, Directory.GetFiles(output, "*.pst").Length);
    }

    // These three are read by nothing else.
    [Theory]
    [InlineData("rows of a folder")]
    [InlineData("rows of the attachments of a mail")]
    [InlineData("empty table of recipients")]
    public void A_run_does_not_publish_a_damaged_block(string what)
    {
        Exception? error = Run("bad", pst => Flip(pst, Find(pst, what), 3));
        Assert.IsType<InvalidChecksumException>(error);
        Assert.False(File.Exists(Path.Combine(_dir, "bad", "Mail.pst")));
        Assert.Single(Directory.GetDirectories(Path.Combine(_dir, "bad")));
    }

    private static long Find(string pst, string what)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            if (what == "empty table of recipients") return (long)file.FindBlockEntryByBlockID(file.GetNode(InternalNodeName.NID_RECIPIENT_TABLE).DataTree.RootBlock.BlockID.LookupValue).BREF.ib;
            if (what == "text of a mail")
            {
                MessageObject letter = file.GetMessage(new NodeID(file.TopOfPersonalFolders.FindChildFolder("Box").GetContentsTable().GetRowID(0)));
                Block text = letter.SubnodeBTree.GetSubnode(letter.PC.GetRecordByPropertyID(PropertyID.PidTagBody).HeapOrNodeID.NodeID).DataTree.RootBlock;
                return (long)file.FindBlockEntryByBlockID(text.BlockID.LookupValue).BREF.ib;
            }
            TableContext table = file.TopOfPersonalFolders.FindChildFolder("Box").GetContentsTable();
            if (what != "rows of a folder")
            {
                MessageObject mail = file.GetMessage(new NodeID(table.GetRowID(2)));
                Subnode list = mail.SubnodeBTree.GetSubnode((uint)InternalNodeName.NID_ATTACHMENT_TABLE);
                table = new TableContext(list.Heap, list.SubnodeBTree);
            }
            _ = table.GetRowBytes(0);
            var rows = (Subnode)typeof(TableContext).GetField("m_subnodeRows", Hidden)!.GetValue(table)!;
            Block first = rows.DataTree.RootBlock;
            return (long)file.FindBlockEntryByBlockID((first is XBlock parts ? parts.rgbid[0] : first.BlockID).LookupValue).BREF.ib;
        }
        finally { file.CloseFile(); }
    }

    // Changes the file at the moment when the writer has closed it.
    private sealed class Spoilt(string path, Action<string> spoil) : FileStream(path, FileMode.Open, FileAccess.ReadWrite)
    {
        private bool _done;
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && !_done) { _done = true; spoil(Name); }
        }
    }

    private sealed class Writer(Action<string> spoil) : PstWriter(1, 1)
    {
        internal override void WriteMessageCore(PSTFile file, PSTFolder folder, MailMessage message)
        {
            if (Stream.GetValue(file) is FileStream old and not Spoilt)      // each part is another file
            {
                long position = old.Position;
                old.Dispose();
                Stream.SetValue(file, new Spoilt(old.Name, spoil) { Position = position });
            }
            base.WriteMessageCore(file, folder, message);
        }
    }

    private Exception? Run(string name, Action<string>? spoil, int large = 0)
    {
        var mbox = new StringBuilder();
        for (int i = 0; i < (large > 0 ? large : 60); i++)
        {
            mbox.Append("From a@example.com Mon Jan  1 10:00:00 2024\r\nFrom: a@example.com\r\nTo: b@example.com\r\nDate: Mon, 01 Jan 2024 10:00:00 +0000\r\n")
                .Append("Subject: ").Append(i).Append("\r\n");
            if (i == 2) mbox.Append("MIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n--b\r\n");
            mbox.Append("\r\n").Append(string.Join("\r\n", Enumerable.Repeat(new string('x', 70), large > 0 ? 4200 : i == 1 ? 1000 : i == 0 ? 40 : 1))).Append("\r\n");
            for (int n = 0; i == 2 && n < 13; n++) mbox.Append($"--b\r\nContent-Type: application/x-a; name={n}.bin\r\nContent-Disposition: attachment; filename={n}.bin\r\n\r\n{n}\r\n");
            if (i == 2) mbox.Append("--b--\r\n");
            mbox.Append("\r\n");
        }
        string source = Path.Combine(_dir, "Mail.mbox"), output = Path.Combine(_dir, name);
        File.WriteAllText(source, mbox.ToString());
        Directory.CreateDirectory(output);
        var runner = new ConversionRunner(1, 1);
        if (spoil is not null) typeof(ConversionRunner).GetField("_writer", Hidden)!.SetValue(runner, new Writer(spoil));
        var group = new OutputGroupConfig { Name = "Mail", MaxSizeMB = large > 0 ? 1 : null, Sources = { new SourceConfig { Type = "mbox", Path = source, TargetFolderPath = ["Box"] } } };
        return Record.Exception(() => runner.Run(new ConversionConfig { Outputs = { group } }, output));
    }
}
