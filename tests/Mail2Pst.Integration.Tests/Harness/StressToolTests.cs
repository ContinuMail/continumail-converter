// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

using Mail2Pst.Fuzz;
using Xunit;

namespace Mail2Pst.Integration.Tests.Harness;

/// <summary>
/// The stress and fuzz tools in tools/ are release evidence. These tests make sure that they cannot
/// report success for work that was not done. The sources are linked into this project.
/// </summary>
public sealed class StressToolTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly CampaignId Id = new("build-a", 5, Now.AddHours(1));
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("stress-tool-");

    public void Dispose() => _dir.Delete(true);

    [Theory]
    [InlineData(3, 0, "deadline", 0)]
    [InlineData(3, 0, "case limit", 0)]
    [InlineData(3, 0, "operator", 0)]
    [InlineData(0, 0, "deadline", 1)]
    [InlineData(0, 0, "operator", 1)]
    [InlineData(3, 1, "deadline", 1)]
    [InlineData(3, 0, "disk guard", 1)]
    [InlineData(3, 0, "failure limit", 1)]
    public void Campaign_SucceedsOnlyWithFinishedWork(int passed, int failed, string reason, int exit) =>
        Assert.Equal(exit, Campaign.ExitCode(passed, failed, reason));

    [Fact]
    public void Campaign_ExpiredDeadline_DoesNotStart()
    {
        Assert.NotNull(Campaign.Refusal(_dir.FullName, Id with { Deadline = Now }, Now));
        Assert.Null(Campaign.Refusal(_dir.FullName, Id, Now));
    }

    [Fact]
    public void Campaign_ResumesOnlyTheSameBuildAndDeadline()
    {
        Campaign.Register(_dir.FullName, Id);
        Assert.Null(Campaign.Refusal(_dir.FullName, Id, Now));
        Assert.Null(Campaign.Refusal(_dir.FullName, Id, Now.AddHours(2)));   // its own deadline has passed: the stored result counts
        Assert.NotNull(Campaign.Refusal(_dir.FullName, Id with { Build = "build-b" }, Now));
        Assert.NotNull(Campaign.Refusal(_dir.FullName, Id with { Deadline = Now.AddHours(3) }, Now));
    }

    [Fact]
    public void Campaign_ResultOfAnUnknownBuild_IsNotReused()
    {
        File.WriteAllText(Path.Combine(_dir.FullName, "finished.json"), "{\"failed\":0}");
        Assert.NotNull(Campaign.Refusal(_dir.FullName, Id, Now));
    }

    [Fact]
    public void Mbox_InputThatCannotBeWritten_IsNotCountedAsTested() =>
        Assert.Throws<FuzzSetupException>(() => FuzzTargets.RunMbox([1, 2, 3], Path.Combine(_dir.FullName, "missing")));

    [Fact]
    public void Replay_CountsOnlyInputsThatReachedTheParser()
    {
        string one = Path.Combine(_dir.FullName, "1"), two = Path.Combine(_dir.FullName, "2");
        File.WriteAllText(one, "a"); File.WriteAllText(two, "b");
        var output = new StringWriter(); var error = new StringWriter();

        Assert.Equal(0, Replay.Run([one, two], _ => { }, output, error));
        Assert.StartsWith("2 inputs", output.ToString());

        output = new StringWriter();
        Assert.Equal(2, Replay.Run([one, two], b => { if (b[0] == 'b') throw new FuzzSetupException("disk full", new IOException()); }, output, error));
        Assert.StartsWith("1 inputs", output.ToString());

        Assert.Equal(1, Replay.Run([one], _ => throw new InvalidOperationException(), output, error));
        Assert.Equal(2, Replay.Run([], _ => { }, output, error));
        Assert.Equal(2, Replay.Run([Path.Combine(_dir.FullName, "gone")], _ => { }, output, error));
    }

    [Fact]
    public void Case_ComparesTheWholeFolderPath()
    {
        string root = _dir.FullName;
        Assert.Equal(["Archive", "Label"], SyntheticCase.FolderOf(root, Path.Combine(root, "Archive.sbd", "Label")));
        Assert.Equal(["Projects", "Label"], SyntheticCase.FolderOf(root, Path.Combine(root, "Projects.sbd", "Label")));
    }

    [Fact]
    public void Case_RunsAndReportsItsMessages() =>
        Assert.InRange(SyntheticCase.Run(1_000_000, _dir.FullName, _ => { }), 2, 9);
}
