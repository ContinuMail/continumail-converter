// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Mail2Pst.Core.Writing;
using Xunit;

namespace Mail2Pst.Core.Tests.Writing;

public sealed class StagedOutputTests : IDisposable
{
    private readonly string _dest = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dest, true);

    private string Dest(string name) => Path.Combine(_dest, name);

    /// <summary>Thunderbird opens a calendar of an export where it is, so its address follows the folder, also back when the name is taken.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Accept_LetsTheCalendarsBeFound(bool taken)
    {
        StagedOutput staged = Staged();
        string profile = Path.Combine(staged.DirectoryPath, "Mail");
        Directory.CreateDirectory(Path.Combine(profile, "Calendars"));
        File.WriteAllText(Path.Combine(profile, "Calendars", "Work.ics"), "x");
        File.WriteAllText(Path.Combine(profile, "prefs.js"), "user_pref(\"a\", \"file:///x/y.ics\");\nuser_pref(\"calendar.registry.c1.uri\", \"file:///x/Calendars/Work.ics\");\n");
        Mail2Pst.Core.Reverse.ThunderbirdProfileWriter.Relocate(profile, profile);
        File.WriteAllText(Dest("conversion-report.json"), "{\"outcome\":\"source-damaged\",\"partials\":[{\"folder\":" + JsonSerializer.Serialize(staged.DirectoryPath) + "}]}");
        staged.SetState(StagedState.AwaitingAcceptance);
        staged.SetReport(Dest("conversion-report.json"));
        if (taken) File.WriteAllText(Dest("Mail (partial)"), "original");

        if (taken) Assert.ThrowsAny<IOException>(() => StagedOutput.Accept(staged.DirectoryPath));
        else profile = Assert.Single(StagedOutput.Accept(staged.DirectoryPath));

        string[] lines = File.ReadAllLines(Path.Combine(profile, "prefs.js"));
        Assert.Equal("user_pref(\"a\", \"file:///x/y.ics\");", lines[0]);
        Assert.Equal(Path.Combine(profile, "Calendars", "Work.ics"), new Uri(lines[1].Split('"')[3]).LocalPath);
        Assert.True(File.Exists(new Uri(lines[1].Split('"')[3]).LocalPath));
    }

    private StagedOutput Staged(params string[] files)
    {
        StagedOutput staged = StagedOutput.Create(_dest, "Mail");
        foreach (string file in files) File.WriteAllText(Path.Combine(staged.DirectoryPath, file), "new " + file);
        return staged;
    }

    private StagedOutput Damaged(params string[] files)
    {
        StagedOutput staged = Staged(files);
        File.WriteAllText(Dest("conversion-report.json"), "{\"outcome\":\"source-damaged\",\"issues\":[{\"code\":\"lost\"}],\"partials\":[{\"folder\":" +
            JsonSerializer.Serialize(staged.DirectoryPath) + "}]}");
        staged.SetState(StagedState.AwaitingAcceptance);
        staged.SetReport(Dest("conversion-report.json"));
        return staged;
    }

    [Fact]
    public void Create_MakesAUniqueRunningFolderInTheDestination()
    {
        StagedOutput a = Staged(), b = Staged();
        Assert.NotEqual(a.DirectoryPath, b.DirectoryPath);
        Assert.Matches(@"^Mail\.partial-[0-9a-f]{32}$", Path.GetFileName(a.DirectoryPath));
        Assert.Equal(_dest, Path.GetDirectoryName(a.DirectoryPath));
        Assert.Contains("Running", File.ReadAllText(Path.Combine(a.DirectoryPath, "state.json")));
    }

    [Fact]
    public void Publish_MovesEverythingAndRemovesTheFolder()
    {
        StagedOutput staged = Staged("Mail-1.pst", "Mail-2.pst");
        Assert.Equal(new[] { Dest("Mail-1.pst"), Dest("Mail-2.pst") }, staged.Publish(new[] { "Mail-1.pst", "Mail-2.pst" }));
        Assert.Equal("new Mail-2.pst", File.ReadAllText(Dest("Mail-2.pst")));
        Assert.False(Directory.Exists(staged.DirectoryPath));
    }

    [Fact]
    public void Publish_DoesNotReplaceExistingFile()
    {
        StagedOutput staged = Staged("Mail.pst");
        File.WriteAllText(Dest("Mail.pst"), "original");
        Assert.ThrowsAny<IOException>(() => staged.Publish(new[] { "Mail.pst" }));
        Assert.Equal("original", File.ReadAllText(Dest("Mail.pst")));
        Assert.True(File.Exists(Path.Combine(staged.DirectoryPath, "Mail.pst")));
    }

    [Fact]
    public void Publish_SecondMoveFails_FirstIsUndone()
    {
        StagedOutput staged = Staged("Mail-1.pst", "Mail-2.pst");
        File.WriteAllText(Dest("Mail-2.pst"), "original");
        Assert.ThrowsAny<IOException>(() => staged.Publish(new[] { "Mail-1.pst", "Mail-2.pst" }));
        Assert.False(File.Exists(Dest("Mail-1.pst")));
        Assert.Equal("original", File.ReadAllText(Dest("Mail-2.pst")));
        Assert.Equal("new Mail-1.pst", File.ReadAllText(Path.Combine(staged.DirectoryPath, "Mail-1.pst")));
    }

    [Fact]
    public void Leftover_IsReportedAndKept_OnRetry()
    {
        StagedOutput old = Staged("Mail.pst");
        Directory.CreateDirectory(Dest("Holiday.partial-pictures"));   // not one of ours
        Assert.Equal(new[] { old.DirectoryPath }, StagedOutput.FindLeftovers(_dest));
        Assert.Empty(StagedOutput.FindLeftovers(_dest, "Other"));
        Assert.Empty(StagedOutput.FindLeftovers(Dest("missing")));

        StagedOutput retry = Staged("Mail.pst");
        retry.Publish(new[] { "Mail.pst" });
        Assert.Equal("new Mail.pst", File.ReadAllText(Path.Combine(old.DirectoryPath, "Mail.pst")));
    }

    [Theory]
    [InlineData(StagedState.Running)]
    [InlineData(StagedState.Withheld)]
    public void Accept_RefusesRunningAndWithheld(StagedState state)
    {
        StagedOutput staged = Damaged("Mail.pst");
        staged.SetState(state);
        Assert.Throws<InvalidOperationException>(() => StagedOutput.Accept(staged.DirectoryPath));
        Assert.True(File.Exists(Path.Combine(staged.DirectoryPath, "Mail.pst")));
        Assert.Empty(Directory.GetFiles(_dest, "*.pst"));
    }

    [Fact]
    public void Accept_KeepsPartialNameOutcomeAndMissingItems()
    {
        StagedOutput staged = Damaged("Mail-1.pst", "Mail-2.pst");
        var published = StagedOutput.Accept(staged.DirectoryPath + Path.DirectorySeparatorChar);
        Assert.Equal(new[] { Dest("Mail (partial)-1.pst"), Dest("Mail (partial)-2.pst") }, published.Order(StringComparer.Ordinal));
        Assert.False(Directory.Exists(staged.DirectoryPath));
        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(Dest("conversion-report.json")));
        Assert.True(json.RootElement.GetProperty("acceptedPartial").GetBoolean());
        Assert.True(json.RootElement.GetProperty("acceptedAt").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddMinutes(-5));
        Assert.Equal("source-damaged", json.RootElement.GetProperty("outcome").GetString());
        Assert.Equal("lost", Assert.Single(json.RootElement.GetProperty("issues").EnumerateArray()).GetProperty("code").GetString());
    }

    [Fact]
    public void Accept_Twice_SecondIsRefused_NothingLost()
    {
        StagedOutput staged = Damaged("Mail.pst");
        StagedOutput.Accept(staged.DirectoryPath);
        string report = File.ReadAllText(Dest("conversion-report.json"));
        Assert.Throws<InvalidOperationException>(() => StagedOutput.Accept(staged.DirectoryPath));
        Assert.Equal("new Mail.pst", File.ReadAllText(Dest("Mail (partial).pst")));
        Assert.Equal(report, File.ReadAllText(Dest("conversion-report.json")));
    }

    [Fact]
    public void Accept_FinalNameTaken_KeepsPartial()
    {
        StagedOutput staged = Damaged("Mail.pst");
        File.WriteAllText(Dest("Mail (partial).pst"), "original");
        Assert.ThrowsAny<IOException>(() => StagedOutput.Accept(staged.DirectoryPath));
        Assert.Equal("original", File.ReadAllText(Dest("Mail (partial).pst")));
        Assert.Equal("new Mail.pst", File.ReadAllText(Path.Combine(staged.DirectoryPath, "Mail.pst")));
        Assert.DoesNotContain("acceptedPartial", File.ReadAllText(Dest("conversion-report.json")));
        File.Delete(Dest("Mail (partial).pst"));
        Assert.Single(StagedOutput.Accept(staged.DirectoryPath));   // still acceptable afterwards
    }

    [Fact]
    public void Accept_WithoutItsReport_IsRefused()
    {
        StagedOutput staged = Damaged("Mail.pst");
        File.Delete(Dest("conversion-report.json"));
        Assert.Throws<InvalidOperationException>(() => StagedOutput.Accept(staged.DirectoryPath));
        Assert.True(File.Exists(Path.Combine(staged.DirectoryPath, "Mail.pst")));
    }

    [Fact]
    public void Accept_WithTheReportOfAnotherRun_IsRefused()
    {
        StagedOutput staged = Damaged("Mail.pst");
        const string other = "{\"outcome\":\"complete\",\"partials\":[]}";
        File.WriteAllText(Dest("conversion-report.json"), other);
        Assert.Throws<InvalidOperationException>(() => StagedOutput.Accept(staged.DirectoryPath));
        Assert.Equal(other, File.ReadAllText(Dest("conversion-report.json")));
        Assert.True(File.Exists(Path.Combine(staged.DirectoryPath, "Mail.pst")));
    }

    [Fact]
    public void Accept_FileAddedOrRemovedSinceTheRun_IsRefused()
    {
        StagedOutput staged = Damaged("Mail-1.pst", "Mail-2.pst");
        File.Delete(Path.Combine(staged.DirectoryPath, "Mail-2.pst"));
        Assert.Throws<InvalidOperationException>(() => StagedOutput.Accept(staged.DirectoryPath));
        Assert.Empty(Directory.GetFiles(_dest, "*.pst"));
    }

    [Fact]
    public void Accept_AnyOtherFolder_IsRefused()
    {
        string other = Directory.CreateDirectory(Dest("Pictures")).FullName;
        Assert.Throws<InvalidOperationException>(() => StagedOutput.Accept(other));
        Assert.True(Directory.Exists(other));
    }
}
