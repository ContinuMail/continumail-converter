// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using Xunit;

namespace Mail2Pst.Core.Tests.Writing;

/// <summary>Mail that waits to be written is limited by its size, not only by its number.</summary>
public class PstWriterQueueTests
{
    private static PlannedMessage Mail(int size) => new()
    {
        TargetFolderPath = new[] { "Inbox" },
        Message = new MailMessage { Attachments = { new() { FileName = "a", MimeType = "application/pdf", Content = AttachmentContent.FromBytes(new byte[size]) } } },
    };

    [Theory]
    [InlineData(20_000_000, 1, 6)]
    [InlineData(70_000_000, 1, 3)]      // larger than the limit: still written, one by one
    [InlineData(1_000, 10, 34)]          // small mail is limited by its number
    public void WaitingMail_IsLimitedBySize(int size, int from, int to)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var report = new ConversionReport();
            int most = 0, count = size > 64 << 20 ? 5 : size > 1_000_000 ? 12 : 400;
            IEnumerable<PlannedMessage> Mails()
            {
                for (int i = 0; i < count; i++)
                {
                    most = Math.Max(most, i + 1 - report.ConvertedCount);
                    yield return Mail(size);
                }
            }
            new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, Mails(), dir.FullName, report);
            Assert.Equal(count, report.ConvertedCount);
            Assert.InRange(most, from, to);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public async Task CancelWhileWaitingForSpace_Ends()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var cancel = new CancellationTokenSource();
            IEnumerable<PlannedMessage> Mails()
            {
                for (int i = 0; i < 1000; i++)
                {
                    if (i == 5) cancel.Cancel();
                    yield return Mail(20_000_000);
                }
            }
            Task run = Task.Run(() => new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, Mails(), dir.FullName, new ConversionReport(), cancellationToken: cancel.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(30)));
        }
        finally { dir.Delete(true); }
    }
}
