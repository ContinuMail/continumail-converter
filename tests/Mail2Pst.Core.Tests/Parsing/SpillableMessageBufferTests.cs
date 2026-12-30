// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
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
}
