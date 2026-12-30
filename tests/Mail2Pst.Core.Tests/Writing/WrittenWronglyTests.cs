// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Writing;

/// <summary>
/// One bit of one block or page is wrong on its way to the disk. When it is found decides what the user gets: a fault that stops the
/// writing leaves nothing behind, and one that the check after writing finds leaves a partial folder.
/// </summary>
public sealed class WrittenWronglyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly FieldInfo Stream = typeof(PSTFile).GetField("m_stream", Hidden)!;

    // A block and a page both end with their ID.
    private sealed class Spoils(string path, ulong id, bool page) : FileStream(path, FileMode.Open, FileAccess.ReadWrite)
    {
        public int Spoilt;
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count >= 64 && count == 512 == page && BitConverter.ToUInt64(buffer, offset + count - 8) == id)
            {
                buffer = (byte[])buffer.Clone();
                buffer[offset + 20] ^= 1;
                Spoilt++;
            }
            base.Write(buffer, offset, count);
        }
    }

    private sealed class Writer(ulong id, bool page) : PstWriter(1, 1)
    {
        public Spoils? Disk;
        public int LaterBadFrom;
        private int _mails;
        internal override void WriteMessageCore(PSTFile file, PSTFolder folder, MailMessage message)
        {
            if (Disk is null)
            {
                var old = (FileStream)Stream.GetValue(file)!;
                long position = old.Position;
                old.Dispose();
                Stream.SetValue(file, Disk = new Spoils(old.Name, id, page) { Position = position });
            }
            if (++_mails == LaterBadFrom)
            {
                ulong table = file.GetNode(InternalNodeName.NID_RECIPIENT_TABLE).DataTree.RootBlock.BlockID.LookupValue;
                long back = Disk.Position, place = (long)file.FindBlockEntryByBlockID(table).BREF.ib;
                Disk.Position = place;
                int was = Disk.ReadByte();
                Disk.Position = place;
                Disk.WriteByte((byte)(was ^ 1));
                Disk.Position = back;
            }
            base.WriteMessageCore(file, folder, message);
        }
    }

    private string Run(string name, Writer writer)
    {
        var mbox = new StringBuilder();
        for (int i = 0; i < 40; i++)
            mbox.Append("From a@example.com Mon Jan  1 10:00:00 2024\r\nFrom: a@example.com\r\nTo: b@example.com\r\nDate: Mon, 01 Jan 2024 10:00:00 +0000\r\n")
                .Append("Subject: ").Append(i).Append("\r\n\r\n").Append(string.Join("\r\n", Enumerable.Repeat(new string('x', 70), i == 1 ? 1000 : i == 0 ? 40 : 1))).Append("\r\n\r\n");
        string source = Path.Combine(_dir, "Mail.mbox"), output = Path.Combine(_dir, name);
        File.WriteAllText(source, mbox.ToString());
        Directory.CreateDirectory(output);
        var runner = new ConversionRunner(1, 1);
        typeof(ConversionRunner).GetField("_writer", Hidden)!.SetValue(runner, writer);
        var group = new OutputGroupConfig { Name = "Mail", Sources = { new SourceConfig { Type = "mbox", Path = source, TargetFolderPath = ["Box"] } } };
        Exception? error = Record.Exception(() => runner.Run(new ConversionConfig { Outputs = { group } }, output));
        return $"{(error is null ? "no error" : error.GetType().Name)}, {(File.Exists(Path.Combine(output, "Mail.pst")) ? "published" : "not published")}, {(Directory.GetDirectories(output).Length > 0 ? "partial folder" : "nothing left")}";
    }

    // The IDs are given out in the same order in every run, so those of a good PST are also those of the next.
    private static (ulong Id, bool Page) Find(string pst, string what)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            PSTFolder folder = file.TopOfPersonalFolders.FindChildFolder("Box");
            MessageObject Mail(int mail) => file.GetMessage(new NodeID(folder.GetContentsTable().GetRowID(mail)));
            DataTree Body(int mail) { MessageObject m = Mail(mail); return m.SubnodeBTree.GetSubnode(m.PC.GetRecordByPropertyID(PropertyID.PidTagBody).HeapOrNodeID.NodeID).DataTree; }
            switch (what)
            {
                case "value of one block": return (Assert.IsType<DataBlock>(Body(0).RootBlock).BlockID.Value, false);
                case "block of a large value": return (Assert.IsType<XBlock>(Body(1).RootBlock).rgbid[3].Value, false);
                case "list of a large value": return (Assert.IsType<XBlock>(Body(1).RootBlock).BlockID.Value, false);
                case "recipients of a mail": return (Assert.IsType<DataBlock>(Mail(0).SubnodeBTree.GetSubnode((uint)InternalNodeName.NID_RECIPIENT_TABLE).DataTree.RootBlock).BlockID.Value, false);
                case "index of blocks": return (file.BlockBTree.RootPage.BlockID.Value, true);
                case "index of nodes": return (file.NodeBTree.RootPage.BlockID.Value, true);
                default:
                    TableContext table = folder.GetContentsTable();
                    _ = table.GetRowBytes(0);
                    var rows = (Subnode)typeof(TableContext).GetField("m_subnodeRows", Hidden)!.GetValue(table)!;
                    return (rows.DataTree.RootBlock.BlockID.Value, false);
            }
        }
        finally { file.CloseFile(); }
    }

    // What the program does today, also where it could do better.
    [Theory]
    [InlineData("value of one block", "InvalidChecksumException, not published, nothing left")]
    [InlineData("block of a large value", "InvalidChecksumException, not published, nothing left")]
    [InlineData("list of a large value", "InvalidChecksumException, not published, nothing left")]
    [InlineData("recipients of a mail", "InvalidChecksumException, not published, nothing left")]      // only the reading for the size of the mail finds it so early
    [InlineData("index of blocks", "InvalidDataException, not published, partial folder")]
    [InlineData("index of nodes", "InvalidDataException, not published, partial folder")]
    [InlineData("rows of a folder", "InvalidChecksumException, not published, partial folder")]      // only the reading of every block finds it
    public void A_wrong_bit_is_found_when_it_was_found_before(string what, string expected)
    {
        Assert.Equal("no error, published, nothing left", Run("good", new Writer(ulong.MaxValue, false)));
        (ulong id, bool page) = Find(Path.Combine(_dir, "good", "Mail.pst"), what);
        var writer = new Writer(id, page);
        string result = Run("bad", writer);
        Assert.Equal(1, writer.Disk!.Spoilt);
        Assert.Equal(expected, result);
    }

    // Every mail starts from the same empty table. The check does not read its block, so only the next use can find the fault.
    [Fact]
    public void A_block_that_goes_bad_after_its_first_use_is_found_at_the_next()
    {
        Assert.Equal("InvalidChecksumException, not published, nothing left", Run("later", new Writer(ulong.MaxValue, false) { LaterBadFrom = 10 }));
    }
}
