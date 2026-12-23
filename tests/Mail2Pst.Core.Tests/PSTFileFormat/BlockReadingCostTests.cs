// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using global::PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.PSTFileFormat;

/// <summary>Every 8 KB of mail passes through here several times. Copies that nobody needs slow all threads down.</summary>
public class BlockReadingCostTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static byte[] Noise(int length)
    {
        var data = new byte[length];
        new Random(7).NextBytes(data);
        return data;
    }

    [Fact]
    public void ReadingData_DoesNotCopyItManyTimes()
    {
        byte[] data = Noise(12_000_000);   // more than one list of blocks
        string path = Path.Combine(_dir, "a.pst");
        PSTFile.CreateEmptyStore(path);
        var pst = new PSTFile(path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        pst.BeginSavingChanges();
        var tree = new DataTree(pst);
        tree.AppendData(data);
        Assert.True(data.AsSpan().SequenceEqual(tree.GetData()), "unsaved");
        tree.SaveChanges();
        ulong root = tree.RootBlock.BlockID.Value;
        pst.EndSavingChanges();
        pst.CloseFile();

        pst = new PSTFile(path, FileAccess.Read);
        try
        {
            DataTree Open() => new(pst, pst.FindBlockByBlockID(root));
            Assert.True(data.AsSpan().SequenceEqual(Open().GetData()));   // also warms up
            long before = GC.GetAllocatedBytesForCurrentThread();
            byte[] all = Open().GetData();
            double whole = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)data.Length;
            using Stream stream = Open().OpenRead();
            var buffer = new byte[81920];
            before = GC.GetAllocatedBytesForCurrentThread();
            while (stream.Read(buffer, 0, buffer.Length) > 0) { }
            double pieces = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)data.Length;
            Assert.True(whole < 2.3 && pieces < 1.3, $"{whole:0.0} and {pieces:0.0} times the size");
        }
        finally { pst.CloseFile(); }
    }
}
