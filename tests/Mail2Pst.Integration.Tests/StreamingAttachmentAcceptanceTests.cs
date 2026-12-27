// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using Xunit;

namespace Mail2Pst.Integration.Tests;

[Trait("Category", "IndependentValidation")]
public class StreamingAttachmentAcceptanceTests
{
    private static readonly TimeSpan ValidatorTimeout = TimeSpan.FromSeconds(60);

    // Run as here, without --dump, pst-validate reads structural metadata (opened, folder paths,
    // message counts) but NOT PidTagAttachData, so this test does not verify the payload bytes.
    // PstMailReaderTests.Read_StreamedAttachment_RecoversPayloadBytes compares them for the same size, but
    // writes and reads with the same vendored DataTree/block machinery, so an encoding bug that is the
    // same on both sides could pass both tests. The on-disk *encoding* is that of the byte[] path for
    // large attachments; only the *order* in which blocks are built and evicted differs when streaming.
    [SkippableFact]
    public void StreamedLargeAttachment_PstValidatesClean_WithIndependentReader()
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null,
            "Set MAIL2PST_PST_VALIDATOR to the built pst-validate exe to run the independent-reader gate.");

        // 9 MB > 8,347,696 B XXBlock boundary — exercises the full XXBlock streaming machinery.
        // StreamingThresholdBytes is lowered to 1 B so streaming triggers without needing a 16+ MB
        // fixture (avoids slow test; the threshold is internal and accessible via InternalsVisibleTo).
        const int attachmentSize = 9_000_000;
        byte[] payload = new byte[attachmentSize];
        for (int i = 0; i < attachmentSize; i++) payload[i] = (byte)((i * 31 + 7) & 0xFF);

        using var content = AttachmentContent.FromBytes(payload);
        var msg = new MailMessage
        {
            MessageId = "<stream-accept-gate@test>",
            Subject = "Streaming acceptance gate — XXBlock attachment",
            Attachments = new List<MailAttachment>
            {
                new()
                {
                    FileName = "large.bin",
                    MimeType = "application/octet-stream",
                    Content = content,
                },
            },
        };

        string outDir = Path.Combine(Path.GetTempPath(), "m2p-stream-accept-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outDir);
        try
        {
            var plan = new PstOutputPlan
            {
                Name = "StreamAccept",
                MaxSizeBytes = 100L * 1024 * 1024,
                IncludeEmptyFolders = false,
            };
            PlannedMessage[] planned =
            [
                new() { Message = msg, TargetFolderPath = new[] { "Inbox" } },
            ];
            var report = new ConversionReport();
            var writer = new PstWriter();
            writer.StreamingThresholdBytes = 1;   // force streaming path for this <16 MB fixture

            List<string> outputs = writer.WritePlan(plan, planned, outDir, report);
            Assert.NotEmpty(outputs);

            // --- independent structural validation ---
            ValidatorResult r = PstValidatorRunner.Run(outputs[0], ValidatorTimeout);
            Assert.True(r.Opened,
                $"pst-validate could not open output PST: " +
                string.Join("; ", r.Errors.Select(e => $"{e.Stage}:{e.Message}")));
            Assert.Empty(r.Errors);

            // The single message must appear somewhere in the store.
            long total = r.Folders.Sum(f => f.MessageCount);
            Assert.Equal(1L, total);

            // PidTagAttachData payload bytes are NOT independently verified here (see the comment
            // above the test).
            // Structural integrity (AMap, NDB open, folder/message counts) is confirmed above.
        }
        finally
        {
            Directory.Delete(outDir, recursive: true);
        }
    }
}
