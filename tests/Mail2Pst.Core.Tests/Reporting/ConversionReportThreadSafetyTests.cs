// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Xunit;

namespace Mail2Pst.Core.Tests.Reporting;

public class ConversionReportThreadSafetyTests
{
    private static readonly SourceReference Source = new() { SourcePath = "x.mbox", Identifier = "msg" };

    // Reproduces the race: one thread records warnings/skips (mutating the
    // backing lists) while another reads the report (ToJson / enumeration).
    // With unlocked reads this throws "Collection was modified"; the report
    // must expose locked snapshots so concurrent reads never throw.
    //
    // The reader works only while the writer does: afterwards nothing can clash. Each round starts with an empty
    // report, so the lists stay small.
    [Fact]
    public async Task ConcurrentRecordAndRead_DoesNotThrow()
    {
        Exception? captured = null;
        int overlapping = 0;
        for (int round = 0; round < 20 && captured is null; round++)
        {
            var report = new ConversionReport();
            using var started = new ManualResetEventSlim();
            using var read = new ManualResetEventSlim();
            var writer = Task.Run(() =>
            {
                for (int n = 0; n < 10_000 || (!read.IsSet && n < 500_000); n++)   // on a busy computer the first look takes longer than the rest
                {
                    report.RecordWarning(Source, "w");
                    report.RecordSkipped(Source, "s");
                    if (n == 0) started.Set();
                }
            });
            started.Wait();
            try
            {
                do
                {
                    _ = report.ToJson();
                    _ = report.ToSummary();
                    foreach (var _ in report.Warnings) { }
                    foreach (var _ in report.Skipped) { }
                    if (!writer.IsCompleted) overlapping++;
                    read.Set();
                } while (!writer.IsCompleted);
            }
            catch (Exception ex) { captured = ex; read.Set(); }
            await writer;
        }

        Assert.True(overlapping > 0, "The reader never ran beside the writer.");
        Assert.Null(captured);
    }
}
