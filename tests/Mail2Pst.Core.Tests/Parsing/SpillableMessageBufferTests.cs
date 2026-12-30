// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Reflection;
using System.Text;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Parsing.Mbox;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing;

public class SpillableMessageBufferTests
{
    [Fact]
    public void BelowThreshold_StaysInMemory_RoundTrips()
    {
        using var buf = new SpillableMessageBuffer(thresholdBytes: 1024);
        buf.Write(Encoding.ASCII.GetBytes("hello"));
        Assert.False(buf.SpilledToDisk);
        using var s = buf.OpenRead();
        Assert.Equal("hello", new StreamReader(s).ReadToEnd());
    }

    [Fact]
    public void AboveThreshold_SpillsToTemp_RoundTrips_AndDeletesOnDispose()
    {
        string tempPath;
        using (var buf = new SpillableMessageBuffer(thresholdBytes: 4))
        {
            buf.Write(Encoding.ASCII.GetBytes("abcdefghij")); // 10 > 4 -> spill
            Assert.True(buf.SpilledToDisk);
            tempPath = buf.TempPathForTest!;
            Assert.True(File.Exists(tempPath));
            using var s = buf.OpenRead();
            Assert.Equal("abcdefghij", new StreamReader(s).ReadToEnd());
        }
        Assert.False(File.Exists(tempPath)); // deleted on Dispose
    }

    // A disk that is full from now on. The last bytes of a file are only written when it is closed.
    private sealed class FullDisk(string path) : FileStream(path, FileMode.Open, FileAccess.Write)
    {
        private static IOException Full => new("full", unchecked((int)0x80070070));
        public override void Write(System.ReadOnlySpan<byte> bytes) => throw Full;
        public override void Flush() => throw Full;
        protected override void Dispose(bool disposing) { base.Dispose(disposing); if (disposing) throw Full; }
    }

    [Theory]
    [InlineData("write")]
    [InlineData("read")]
    [InlineData("leave")]
    public void AFullDisk_IsSaidAndLeavesNoFile(string when)
    {
        var buffer = new SpillableMessageBuffer(4);
        buffer.Write("abcdefghij"u8);
        string path = buffer.TempPathForTest!;
        FieldInfo file = typeof(SpillableMessageBuffer).GetField("_writeFile", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((FileStream)file.GetValue(buffer)!).Dispose();
        file.SetValue(buffer, new FullDisk(path));
        if (when != "leave")
        {
            var error = Assert.Throws<RawMessageSpillException>(() => { if (when == "write") buffer.Write("k"u8); else buffer.OpenRead().Dispose(); });
            Assert.Equal(unchecked((int)0x80070070), error.InnerException!.HResult);
        }
        buffer.Dispose();
        Assert.False(File.Exists(path));
    }

    private static byte[] Data(int size, string end)
    {
        var data = new byte[size];
        new Random(size).NextBytes(data);
        byte[] last = Encoding.ASCII.GetBytes(end);
        if (size >= last.Length) last.CopyTo(data, size - last.Length);
        return data;
    }

    private static byte[] All(SpillableMessageBuffer buffer)
    {
        using Stream stream = buffer.OpenRead();
        using var all = new MemoryStream();
        stream.CopyTo(all);
        return all.ToArray();
    }

    // Just below, at and above the size at which it goes to disk, in pieces of every kind, with every end that can be taken away.
    [Theory]
    [InlineData("")]
    [InlineData("a\r\n")]
    [InlineData("\r\n\r\n")]
    [InlineData("\n\n")]
    [InlineData("\n\r\n")]
    public void Verify_FindsNothingInAGoodFile(string end)
    {
        foreach (int size in new[] { 0, 1, 4, 5, 999, 1000, 1001, 1002, 1003, 1004, 1005, 3000 })
            foreach (int piece in new[] { 1, 2, 3, 4, 5, 7, 999, 1000, 1001, 5000 })
                foreach (bool separator in new[] { false, true })
                {
                    byte[] data = Data(size, end);
                    using var buffer = new SpillableMessageBuffer(1000, verified: true);
                    foreach (byte[] some in System.Linq.Enumerable.Chunk(data, piece)) buffer.Write(some);
                    Assert.Equal(size > 1000, buffer.SpilledToDisk);
                    if (separator) { buffer.RemoveSeparator(); buffer.RemoveSeparator(); }
                    byte[] there = All(buffer);
                    Assert.Equal(data[..there.Length], there);
                    buffer.Verify();
                    buffer.Verify();
                    Assert.Equal(there, All(buffer));
                }
    }

    [Theory]
    [InlineData(500, 0)]        // back to a place that was in memory
    [InlineData(1500, 0)]
    [InlineData(1500, 1)]
    [InlineData(1500, 3)]
    [InlineData(1500, 700)]
    public void Verify_AfterReturn(int kept, int more)
    {
        byte[] first = Data(kept, "a\r\n"), last = Data(more, "");
        using var buffer = new SpillableMessageBuffer(1000, verified: true);
        buffer.Write(first);
        var mark = buffer.Mark();
        buffer.Write(Data(2000, "b"));
        buffer.Return(mark);
        buffer.Write(last);
        buffer.RemoveSeparator();
        Assert.Equal([.. first, .. last], All(buffer));
        buffer.Verify();
    }

    // The file is compared in pieces of 64 KB. The end of a piece can be the end of the file, and damage can be on both sides of it.
    [Theory]
    [InlineData(65_535)]
    [InlineData(65_536)]
    [InlineData(65_537)]
    [InlineData(131_072)]
    [InlineData(200_000)]
    public void Verify_ReadsEveryPiece(int size)
    {
        foreach (int at in new[] { -1, 0, 65_534, 65_535, 65_536, 131_071, 131_072, size - 1 })
        {
            if (at >= size) continue;
            using var buffer = new SpillableMessageBuffer(1000, verified: true);
            buffer.Write(Data(size, ""));
            buffer.OpenRead().Dispose();
            if (at < 0) { buffer.Verify(); continue; }
            using (var file = new FileStream(buffer.TempPathForTest!, FileMode.Open, FileAccess.ReadWrite))
            {
                file.Position = at;
                int old = file.ReadByte();
                file.Position = at;
                file.WriteByte((byte)(old ^ 1));
            }
            Assert.True(Assert.Throws<RawMessageSpillException>(buffer.Verify).Damaged);
        }
    }

    [Fact]
    public void Verify_WithAReaderThatIsStillOpen()
    {
        using var buffer = new SpillableMessageBuffer(10, verified: true);
        buffer.Write(Data(100, ""));
        using Stream one = buffer.OpenRead(), two = buffer.OpenRead();
        one.ReadByte();
        buffer.Verify();
        Assert.Equal(99, one.Read(new byte[100]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(50)]
    [InlineData(95)]
    [InlineData(96)]
    [InlineData(99)]
    [InlineData(-1)]       // one byte is missing
    [InlineData(100)]      // one byte too many
    [InlineData(-100)]     // empty
    public void Verify_FindsDamage(int at)
    {
        foreach (bool verified in new[] { true, false })
        {
            using var buffer = new SpillableMessageBuffer(10, verified);
            buffer.Write(Data(100, "ab"));
            buffer.OpenRead().Dispose();
            using (var file = new FileStream(buffer.TempPathForTest!, FileMode.Open, FileAccess.ReadWrite))
                if (at < 0) file.SetLength(100 + at);
                else
                {
                    file.Position = at;
                    int old = file.ReadByte();
                    file.Position = at;
                    file.WriteByte((byte)(old ^ 1));
                }
            if (verified) Assert.True(Assert.Throws<RawMessageSpillException>(buffer.Verify).Damaged);
            else buffer.Verify();       // nobody asked for the hash
        }
    }

    /// <summary>The last bytes are written at the end, and the folder can have been closed to us by then.</summary>
    private sealed class NoAccess(string path) : FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Delete)
    {
        protected override void Dispose(bool disposing) { base.Dispose(disposing); if (disposing) throw new UnauthorizedAccessException(); }
    }

    [Theory]
    [InlineData("read")]
    [InlineData("leave")]
    public void NoAccessAtTheEnd_IsSaidAndLeavesNoFile(string when)
    {
        var buffer = new SpillableMessageBuffer(4);
        buffer.Write("abcdefghij"u8);
        string path = buffer.TempPathForTest!;
        FieldInfo file = typeof(SpillableMessageBuffer).GetField("_writeFile", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((FileStream)file.GetValue(buffer)!).Dispose();
        file.SetValue(buffer, new NoAccess(path));
        if (when == "read") Assert.IsType<UnauthorizedAccessException>(Assert.Throws<RawMessageSpillException>(() => buffer.OpenRead().Dispose()).InnerException);
        buffer.Dispose();
        Assert.False(File.Exists(path));
    }
}
