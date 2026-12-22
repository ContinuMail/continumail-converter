// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Writing;

public class PstWriterCloseFailureTests
{
    // Buffered bytes are written when the file closes, so a full disk can first show up there.
    private sealed class FailsOnClose(string path) : FileStream(path, FileMode.Open, FileAccess.ReadWrite)
    {
        private bool _failed;
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (!disposing || _failed) return;
            _failed = true;
            throw new IOException("disk full at close");
        }
    }

    private sealed class Writer(Action<int> onWrite, int failingPartFrom = 1) : PstWriter
    {
        private int _count;
        internal override void WriteMessageCore(PSTFile file, PSTFolder folder, MailMessage message)
        {
            if (++_count == failingPartFrom)
            {
                FieldInfo field = typeof(PSTFile).GetField("m_stream", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var stream = (FileStream)field.GetValue(file)!;
                long position = stream.Position;
                stream.Dispose();
                field.SetValue(file, new FailsOnClose(stream.Name) { Position = position });
            }
            onWrite(_count);
            base.WriteMessageCore(file, folder, message);
        }
    }

    [Theory]
    [InlineData("success")]
    [InlineData("fault")]
    [InlineData("cancel")]
    public void FailedClose_RemovesThePstAndTempFiles_AndKeepsTheOriginalOutcome(string outcome)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var cancel = new CancellationTokenSource();
            var temps = Enumerable.Range(0, 20).Select(i => Path.Combine(dir.FullName, $"{i}.tmp")).ToList();
            temps.ForEach(t => File.WriteAllText(t, "x"));
            IEnumerable<PlannedMessage> Messages() => temps.Select((t, i) => new PlannedMessage
            {
                TargetFolderPath = new[] { "Inbox" },
                Message = new MailMessage
                {
                    MessageId = $"<{i}@example.com>", Subject = "s", TextBody = "b",
                    Attachments = new List<MailAttachment> { new() { FileName = "a", MimeType = "a/b", Content = AttachmentContent.FromTempFile(t, 1) } },
                    Source = new SourceReference { SourcePath = "x", Identifier = $"{i}" },
                },
            });
            var writer = new Writer(n =>
            {
                if (n != 3) return;
                if (outcome == "fault") throw new InvalidOperationException("original fault");
                if (outcome == "cancel") cancel.Cancel();
            });

            var report = new ConversionReport();
            Exception? error = Record.Exception(() => writer.WritePlan(
                new PstOutputPlan { Name = "Out", MaxSizeBytes = long.MaxValue }, Messages(), dir.FullName, report, cancellationToken: cancel.Token));

            if (outcome == "cancel") Assert.IsAssignableFrom<OperationCanceledException>(error);
            else Assert.Equal(outcome == "fault" ? "original fault" : "disk full at close", error?.Message);
            Assert.False(File.Exists(Path.Combine(dir.FullName, "Out.pst")));
            Assert.Equal(outcome == "cancel" ? 1 : 0, report.DeletedFiles.Count);
            // Messages the parser never reached still own no temp file, so count only queued ones.
            Assert.True(temps.Count(File.Exists) == 0, "Temporary attachments were left behind.");
        }
        finally { dir.Delete(true); }
    }

    // The third message is in part 1 and the ninth in part 2.
    [Theory]
    [InlineData(3, new string[0])]
    [InlineData(9, new[] { "Out-1.pst" })]
    public void FailedCloseWhileSplitting_KeepsOnlyCompletedParts(int failingPartFrom, string[] kept)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            IEnumerable<PlannedMessage> Messages() => Enumerable.Range(0, 20).Select(i =>
            {
                string temp = Path.Combine(dir.FullName, $"{i}.tmp");
                File.WriteAllBytes(temp, new byte[200_000]);
                return new PlannedMessage
                {
                    TargetFolderPath = new[] { "Inbox" },
                    Message = new MailMessage
                    {
                        MessageId = $"<{i}@example.com>", Subject = "s", TextBody = "b",
                        Attachments = new List<MailAttachment> { new() { FileName = "a", MimeType = "a/b", Content = AttachmentContent.FromTempFile(temp, 200_000) } },
                        Source = new SourceReference { SourcePath = "x", Identifier = $"{i}" },
                    },
                };
            });
            Exception? error = Record.Exception(() => new Writer(_ => { }, failingPartFrom).WritePlan(
                new PstOutputPlan { Name = "Out", MaxSizeBytes = 1_300_000 }, Messages(), dir.FullName, new ConversionReport()));
            Assert.Equal("disk full at close", error?.Message);
            Assert.Equal(kept, Directory.GetFiles(dir.FullName, "*.pst").Select(Path.GetFileName));
            Assert.Empty(Directory.GetFiles(dir.FullName, "*.tmp"));
        }
        finally { dir.Delete(true); }
    }
}
