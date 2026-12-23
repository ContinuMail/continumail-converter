// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests;

public class PartialReadTests
{
    // A network drive may answer a read with fewer bytes than asked for. The rest must be fetched, not taken as zeros.
    private sealed class Trickle(Stream inner) : Stream
    {
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, Math.Min(count, 7));
        public override int Read(Span<byte> buffer) => inner.Read(buffer[..Math.Min(buffer.Length, 7)]);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override long Length => inner.Length;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public void HeaderAndIndexPage_AreReadInFull()
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName() + ".pst");
        try
        {
            PSTFile.CreateEmptyStore(path);
            using var whole = new MemoryStream(File.ReadAllBytes(path));
            using var slow = new Trickle(new MemoryStream(whole.ToArray()));

            PSTHeader expected = PSTHeader.ReadFromStream(whole, WriterCompatibilityMode.Outlook2007RTM);
            PSTHeader actual = PSTHeader.ReadFromStream(slow, WriterCompatibilityMode.Outlook2007RTM);
            Assert.Equal(expected.root.BREFNBT.bid.Value, actual.root.BREFNBT.bid.Value);
            Assert.Equal(expected.root.BREFNBT.ib, actual.root.BREFNBT.ib);

            BTreePage page = BTreePage.ReadFromStream(slow, expected.root.BREFNBT);
            Assert.Equal(BTreePage.ReadFromStream(whole, expected.root.BREFNBT).BlockID.Value, page.BlockID.Value);
        }
        finally { File.Delete(path); }
    }
}
