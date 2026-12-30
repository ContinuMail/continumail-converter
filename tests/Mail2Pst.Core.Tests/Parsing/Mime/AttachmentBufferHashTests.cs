// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Security.Cryptography;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing.Mime;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing.Mime;

public class AttachmentBufferHashTests
{
    [Theory]
    [InlineData(0, 0, 100)]
    [InlineData(0, 500, 100)]
    [InlineData(1000, 1000, 1)]
    [InlineData(1000, 1000, 333)]
    [InlineData(1000, 1000, 1000)]
    [InlineData(1000, 5000, 999)]
    [InlineData(1000, 200_000, 81_920)]
    public void TheHashIsOfAllThatWasWritten(int threshold, int size, int piece)
    {
        var data = new byte[size];
        new Random(size).NextBytes(data);
        using var buffer = new AttachmentBuffer(threshold, () => Path.Combine(Path.GetTempPath(), $"mail2pst-test-{Guid.NewGuid()}"));
        foreach (byte[] some in System.Linq.Enumerable.Chunk(data, piece)) buffer.Write(some);
        using AttachmentContent content = buffer.Complete();
        Assert.True(content.IsTempFileBacked);
        Assert.Equal(SHA256.HashData(data), content.Sha256);
        Assert.Equal(data, content.ReadAllBytes());
    }

    // It stays in memory, where nothing can change it.
    [Fact]
    public void ASmallFileHasNone()
    {
        using var buffer = new AttachmentBuffer(1000, () => throw new InvalidOperationException());
        buffer.Write(new byte[999]);
        using AttachmentContent content = buffer.Complete();
        Assert.Null(content.Sha256);
    }
}
