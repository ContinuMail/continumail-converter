// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using MimeKit;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>Attachments go from the PST to the mbox file in pieces, also when they are larger than the memory.</summary>
public class ExportMemoryTests
{
    // Bytes that repeat nowhere, so that a block in the wrong place is noticed.
    private sealed class Noise(long length, int seed) : Stream
    {
        private readonly Random _random = new(seed);
        private long _position;
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            buffer = buffer[..(int)Math.Min(buffer.Length, length - _position)];
            _random.NextBytes(buffer);
            _position += buffer.Length;
            return buffer.Length;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static byte[] Bytes(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static string Pst(string folder, params MailMessage[] mails) => Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" },
        mails.Select(m => new PlannedMessage { TargetFolderPath = new[] { "Inbox" }, Message = m }), folder, new ConversionReport()));

    // Around the sizes where the PST stores data in another way: in the heap, in one block, in a list of blocks and in a list of lists.
    [Fact]
    public void StreamedAttachment_BytesAreIdentical()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            const int block = 8176, list = 1021 * block;
            int[] sizes = [1, 3580, 3581, block, block + 1, 2 * block, list - 1, list, list + 1, 2 * list, 20_000_003];
            byte[][] files = sizes.Select((size, i) => Bytes(size, i)).ToArray();
            var mail = new MailMessage { Subject = "Files", TextBody = "See files" };
            mail.Attachments.AddRange(files.Select((f, i) => new MailAttachment { FileName = $"{i}.bin", MimeType = "application/pdf", Content = AttachmentContent.FromBytes(f) }));
            string output = Path.Combine(dir.FullName, "out");
            ExportReport report = new PstExportRunner().Run(Pst(dir.FullName, mail, new MailMessage { Subject = "Next" }), output, false);
            Assert.Equal(RunOutcome.Complete, report.Outcome);

            using var mbox = File.OpenRead(Path.Combine(ThunderbirdProfileWriter.MailRoot(output), "Inbox"));
            var parser = new MimeParser(mbox, MimeFormat.Mbox);
            MimeMessage message = parser.ParseMessage();
            var written = message.BodyParts.OfType<MimePart>().Where(p => p.FileName is not null).Select(p =>
            {
                var bytes = new MemoryStream();
                Assert.NotNull(p.Content);
                p.Content.DecodeTo(bytes);
                return Convert.ToHexString(SHA256.HashData(bytes.ToArray()));
            });
            Assert.Equal(files.Select(f => Convert.ToHexString(SHA256.HashData(f))), written);
            Assert.Equal("Next", parser.ParseMessage().Subject);
        }
        finally { dir.Delete(true); }
    }

    // A damaged block must be found before the mail is in the file, or its other files are lost too.
    [Fact]
    public void LargeAttachmentWithADamagedBlock_IsLeftOutAlone()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            byte[] large = Bytes(20_000_000, 1);
            string pst = Pst(dir.FullName, new MailMessage
            {
                Subject = "Files", TextBody = "See files",
                Attachments =
                {
                    new() { FileName = "large.bin", MimeType = "application/pdf", Content = AttachmentContent.FromBytes(large) },
                    new() { FileName = "small.bin", MimeType = "application/pdf", Content = AttachmentContent.FromBytes([1, 2, 3]) },
                },
            }, new MailMessage { Subject = "Next" });
            Damage(pst);

            ExportReport report = new PstExportRunner().Run(pst, Path.Combine(dir.FullName, "out"), false);

            Assert.Equal(new[] { "attachment-data-omitted-checksum" }, report.Issues.Select(i => i.Code));
            using var mbox = File.OpenRead(report.MboxFiles.Single(f => Path.GetFileName(f) == "Inbox"));
            var parser = new MimeParser(mbox, MimeFormat.Mbox);
            Assert.Equal("small.bin", Assert.Single(parser.ParseMessage().BodyParts.OfType<MimePart>(), p => p.FileName is not null).FileName);
            Assert.Equal("Next", parser.ParseMessage().Subject);
        }
        finally { dir.Delete(true); }

        // Changes one bit far inside the large file. The checksum of its block is then wrong.
        static void Damage(string path)
        {
            long offset = 0;
            var file = new PSTFile(path, FileAccess.Read);
            try
            {
                DataTree tree = Data(file);
                offset = (long)file.FindBlockEntryByBlockID(tree.GetDataBlock(2000).BlockID.LookupValue).BREF.ib;
            }
            finally { file.CloseFile(); }
            using var raw = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
            raw.Position = offset + 100;
            int value = raw.ReadByte();
            raw.Position--;
            raw.WriteByte((byte)(value ^ 1));
        }
    }

    // The data of the first file of the first mail.
    private static DataTree Data(PSTFile file)
    {
        PropertyContext pc = file.TopOfPersonalFolders.GetChildFolders().First(f => f.DisplayName == "Inbox").GetMessage(0).GetAttachmentObject(0).PC;
        return pc.SubnodeBTree.GetSubnode(pc.GetRecordByPropertyID(PropertyID.PidTagAttachData).HeapOrNodeID.NodeID).DataTree;
    }

    [Theory]
    [InlineData(5_000)]
    [InlineData(100_000)]
    [InlineData(9_000_000)]
    public void AnyPlaceInAStoredFile_CanBeRead(int size)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            byte[] data = Bytes(size, 3);
            string pst = Pst(dir.FullName, new MailMessage { Attachments = { new() { FileName = "a.bin", MimeType = "application/pdf", Content = AttachmentContent.FromBytes(data) } } });
            var file = new PSTFile(pst, FileAccess.Read);
            try
            {
                using DataTreeStream stream = Data(file).OpenRead();
                Assert.Equal(size, stream.Length);
                foreach (int at in new[] { 0, size - 1, 1, size / 2, 8175, 8176, 0, size }.Where(a => a <= size))
                {
                    var part = new byte[Math.Min(20_000, size - at)];
                    stream.Seek(at, SeekOrigin.Begin);
                    stream.ReadExactly(part);
                    Assert.True(data.AsSpan(at, part.Length).SequenceEqual(part), $"at {at}");
                }
                Assert.Equal(-1, stream.ReadByte());
                Assert.True(data.AsSpan().SequenceEqual(Data(file).GetData()));
            }
            finally { file.CloseFile(); }
        }
        finally { dir.Delete(true); }
    }

    [SkippableTheory]
    [InlineData(100)]
    [InlineData(300)]
    public void TwoLargeAttachments_PeakMemoryStaysBounded(int megabytes)
    {
        Skip.If(Environment.GetEnvironmentVariable("MAIL2PST_RUN_SLOW_MEMORY_TEST") != "1", "Set MAIL2PST_RUN_SLOW_MEMORY_TEST=1 to run the slow memory test.");
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            long size = megabytes * 1_000_000L;
            var mail = new MailMessage { Subject = "Files", TextBody = "See files" };
            for (int i = 0; i < 2; i++)
            {
                string source = Path.Combine(dir.FullName, i + ".bin");
                using (var file = File.Create(source)) new Noise(size, i).CopyTo(file);
                mail.Attachments.Add(new MailAttachment { FileName = i + ".bin", MimeType = "application/pdf", Content = AttachmentContent.FromExistingFile(source) });
            }
            string pst = Pst(dir.FullName, mail), output = Path.Combine(dir.FullName, "out");

            using var cli = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Mail2Pst.Cli.exe" : "Mail2Pst.Cli"),
                ["export", "--input", pst, "--output", output]) { RedirectStandardOutput = true })!;
            long peak = 0;
            var drain = cli.StandardOutput.ReadToEndAsync();
            while (!cli.WaitForExit(100))
            {
                cli.Refresh();
                try { peak = Math.Max(peak, cli.PeakWorkingSet64); }
                catch (InvalidOperationException) { }   // it ended just now
            }
            Assert.True(cli.ExitCode == 0, drain.Result);
            Assert.InRange(new FileInfo(Path.Combine(ThunderbirdProfileWriter.MailRoot(output), "Inbox")).Length, 2 * size * 4 / 3, long.MaxValue);
            Assert.InRange(peak / 1_000_000, 1, 400);
        }
        finally { dir.Delete(true); }
    }
}
