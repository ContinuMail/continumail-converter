// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Progress;
using Mail2Pst.Core.Reporting;
using Xunit;

namespace Mail2Pst.Core.Tests;

/// <summary>A file has its final name only when it is complete, verified and nothing is known to be missing.</summary>
public sealed class ConversionRunnerStagingTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private string Out => Path.Combine(_dir, "out");
    public ConversionRunnerStagingTests() => Directory.CreateDirectory(Out);
    public void Dispose() => Directory.Delete(_dir, true);

    private OutputGroupConfig Group(string name, int messages, int bodySize = 10, string header = "", int maxSizeMB = 100)
    {
        var mbox = new StringBuilder();
        for (int i = 0; i < messages; i++)
            mbox.Append("From a@example.com Mon Jan  1 10:00:00 2024\r\nFrom: a@example.com\r\nDate: Mon, 01 Jan 2024 10:00:00 +0000\r\n")
                .Append("Subject: ").Append(i).Append("\r\n").Append(header).Append("\r\n").Append('x', bodySize).Append("\r\n\r\n");
        string path = Path.Combine(_dir, name + ".mbox");
        File.WriteAllText(path, mbox.ToString());
        return new() { Name = name, MaxSizeMB = maxSizeMB, Sources = { new SourceConfig { Type = "mbox", Path = path } } };
    }

    private ConversionReport Run(Action<ConversionProgressEvent>? onProgress = null, CancellationToken token = default, params OutputGroupConfig[] groups) =>
        new ConversionRunner(1, 1).Run(new ConversionConfig { Outputs = groups.ToList() }, Out, onProgress, token);

    private string[] Final() => Directory.GetFiles(Out).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).ToArray();
    private string[] Partial(string name) => Directory.GetDirectories(Out, name + ".partial-*");
    private const string TooLong = "X-Test: ";

    [Fact]
    public void CompleteOutput_IsPublished_AndIncompleteOneWithheld()
    {
        ConversionReport report = Run(null, default,
            Group("Bad", 1, header: TooLong + new string('a', 17_000_000) + "\r\n"), Group("Good", 1));
        Assert.Equal(RunOutcome.Incomplete, report.Outcome);
        Assert.Equal(new[] { "Good.pst" }, Final());
        Assert.Equal(new[] { Path.Combine(Out, "Good.pst") }, report.OutputFiles);
        string partial = Assert.Single(Partial("Bad"));
        Assert.Empty(Partial("Good"));
        Assert.True(File.Exists(Path.Combine(partial, "Bad.pst")));
        Assert.Contains("Withheld", File.ReadAllText(Path.Combine(partial, "state.json")));
        Assert.Contains(Path.GetFileName(partial), report.ToSummary());
    }

    [Fact]
    public void NoFinalNameExists_WhileWriting()
    {
        bool seen = false;
        Run(e => { if (e is ProgressEvent) { seen = true; Assert.Empty(Final()); } }, default, Group("Mail", 3));
        Assert.True(seen);
        Assert.Equal(new[] { "Mail.pst" }, Final());
        Assert.Empty(Partial("Mail"));
    }

    private bool PartStarted(string name) => Partial("Mail").Any(d => File.Exists(Path.Combine(d, name)));

    [Fact]
    public void CancelledSplitRun_KeepsCompletedPartsInPartialFolder()
    {
        using var cancel = new CancellationTokenSource();
        ConversionReport report = Run(e => { if (e is ProgressEvent && PartStarted("Mail-2.pst")) cancel.Cancel(); }, cancel.Token,
            Group("Mail", 12, bodySize: 300_000, maxSizeMB: 1));
        Assert.True(report.Cancelled);
        Assert.Empty(Final());
        Assert.Empty(report.OutputFiles);
        string partial = Assert.Single(Partial("Mail"));
        Assert.Equal(new[] { "Mail-1.pst", "state.json" }, Directory.GetFiles(partial).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Contains("Withheld", File.ReadAllText(Path.Combine(partial, "state.json")));
    }

    [Fact]
    public void CancelledRun_WithNothingComplete_LeavesNoFolder()
    {
        using var cancel = new CancellationTokenSource();
        Run(e => { if (e is ProgressEvent) cancel.Cancel(); }, cancel.Token, Group("Mail", 5));
        Assert.Empty(Directory.GetFileSystemEntries(Out));
    }

    [Fact]
    public void SecondOutputFails_FirstStaysPublished()
    {
        string taken = Path.Combine(Out, "Second.pst");
        var ex = Assert.ThrowsAny<IOException>(() => Run(e =>
        {
            if (e is ProgressEvent && Partial("Second").Length > 0) File.WriteAllText(taken, "original");
        }, default, Group("First", 1), Group("Second", 1)));
        Assert.Equal(new[] { Path.Combine(Out, "First.pst") }, (string[]?)ex.Data["CompletedOutputs"]);
        Assert.Equal("original", File.ReadAllText(taken));
        Assert.True(File.Exists(Path.Combine(Assert.Single(Partial("Second")), "Second.pst")));
    }

    [Fact]
    public void VerificationFailure_NothingPublished()
    {
        // Damage the closed first part while the second is being written.
        var ex = Assert.Throws<InvalidDataException>(() => Run(e =>
        {
            if (e is ProgressEvent && PartStarted("Mail-2.pst"))
                File.WriteAllBytes(Path.Combine(Partial("Mail")[0], "Mail-1.pst"), new byte[10]);
        }, default, Group("Mail", 12, bodySize: 300_000, maxSizeMB: 1)));
        Assert.Empty(Final());
        Assert.Empty((string[])ex.Data["CompletedOutputs"]!);
        Assert.NotEmpty((string[])ex.Data["UnverifiedOutputs"]!);
        Assert.Contains("Withheld", File.ReadAllText(Path.Combine(Assert.Single(Partial("Mail")), "state.json")));
    }

    [Fact]
    public void ExistingFinalName_IsRefusedBeforeAnythingIsWritten()
    {
        File.WriteAllText(Path.Combine(Out, "Second-1.pst"), "original");
        Assert.Throws<ConfigValidationException>(() => Run(null, default, Group("First", 1), Group("Second", 1)));
        Assert.Equal(new[] { "Second-1.pst" }, Final());
        Assert.Empty(Directory.GetDirectories(Out));
    }
}
