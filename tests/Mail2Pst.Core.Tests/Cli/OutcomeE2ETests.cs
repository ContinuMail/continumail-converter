// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using PSTFileFormat;
using Xunit;
using static Mail2Pst.Core.Tests.Cli.ExportCommandE2ETests;

namespace Mail2Pst.Core.Tests.Cli;

public sealed class OutcomeE2ETests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    public void Dispose() => root.Delete(true);

    private async Task<JsonElement> ConvertMailbox(int exit, string extra = "", string? omission = null, string? calendar = null)
    {
        var profile = root.CreateSubdirectory("SentinelParent").CreateSubdirectory("profile");
        var account = profile.CreateSubdirectory("Mail").CreateSubdirectory("Local Folders");
        File.WriteAllText(Path.Combine(account.FullName, "SentinelFolder"),
            "From a@example.org Mon Jan  1 10:00:00 2024\r\nFrom: a@example.org\r\nTo: b@example.org\r\n" +
            "Date: Mon, 01 Jan 2024 10:00:00 +0000\r\nSubject: Private\r\n" + extra +
            "Message-ID: <a@example.org>\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nBody\r\n");
        if (calendar != null) File.WriteAllText(Path.Combine(profile.CreateSubdirectory("calendar-data").FullName, calendar), "SentinelInvalidDatabase");
        if (omission == "unexpected-subdirectory") account.CreateSubdirectory("Unexpected.msf");
        if (omission == "unexpected-file-in-store-root")
            File.WriteAllText(Path.Combine(account.Parent!.FullName, "SentinelEntry"), "unexpected");
        var run = await RunCliAsync("convert", "--profile", profile.FullName, "--output", Path.Combine(root.FullName, "out"));
        Assert.Equal(exit, run.exit);
        Assert.DoesNotContain("Sentinel", run.stdout + run.stderr);
        return Terminal(run.stdout, exit == 0 ? "complete" : "incomplete");
    }

    [Theory]
    [InlineData("local.sqlite")]
    [InlineData("cache.sqlite")]
    public async Task Convert_UnreadableCalendar_PreservesMailAndReportsOmission(string store)
    {
        var last = await ConvertMailbox(4, calendar: store);
        Assert.Equal(1, last.GetProperty("converted").GetInt32());
        Assert.Contains(last.GetProperty("issues").EnumerateArray(),
            issue => issue.GetProperty("code").GetString() == "profile-calendar-reader-warning");
    }

    [Theory]
    [InlineData("convert", "--config")]
    [InlineData("convert", "--profile")]
    [InlineData("export", "--input")]
    public async Task MissingInput_IsPrivate(string command, string flag)
    {
        var run = await RunCliAsync(command, flag, Path.Combine(root.FullName, "SentinelMissing"), "--output", root.FullName);
        Assert.Equal(1, run.exit);
        Assert.DoesNotContain("Sentinel", run.stdout + run.stderr);
    }

    [Fact]
    public async Task Convert_OutputCreationFailure_HidesExceptionDetails()
    {
        string blocked = Path.Combine(root.FullName, "SentinelBlocked");
        File.WriteAllText(blocked, "");
        var run = await RunCliAsync("convert", "--config", "fixtures/sample-config.json", "--output", blocked);
        Assert.Equal(1, run.exit);
        Assert.Contains("Failed to create output directory", run.stdout);
        Assert.DoesNotContain("Sentinel", run.stdout + run.stderr);
    }
    [Fact]
    public async Task Convert_ReportFailure_ListsFinishedParts()
    {
        root.CreateSubdirectory("conversion-report.json");
        var run = await RunCliAsync("convert", "--config", "fixtures/sample-config.json", "--output", root.FullName);
        Assert.Equal(1, run.exit);
        var error = Events(run.stdout).Last();
        Assert.Equal("error", error.GetProperty("type").GetString());
        var output = Assert.Single(error.GetProperty("outputs").EnumerateArray());
        Assert.True(File.Exists(output.GetString()));
    }

    private static JsonElement Terminal(string stdout, string outcome)
    {
        var events = Events(stdout);
        var last = Assert.Single(events, e => e.GetProperty("type").GetString() is "done" or "incomplete");
        Assert.Equal(events.Last(), last);
        Assert.Equal(outcome == "complete" ? "done" : "incomplete", last.GetProperty("type").GetString());
        Assert.Equal(outcome, last.GetProperty("outcome").GetString());
        Assert.True(File.Exists(last.GetProperty("report").GetString()));
        foreach (var issue in last.GetProperty("issues").EnumerateArray())
        {
            Assert.Equal(3, issue.EnumerateObject().Count());
            Assert.Matches("^[a-z0-9-]+$", issue.GetProperty("code").GetString());
            Assert.True(issue.GetProperty("count").GetInt32() > 0);
            Assert.Equal(outcome == "source-damaged" ? "source" : "converter", issue.GetProperty("origin").GetString());
        }
        return last;
    }

    [Fact]
    public async Task Convert_CleanMailbox_Exits0WithOutcomeComplete()
    {
        var last = await ConvertMailbox(0);
        Assert.Equal(1, last.GetProperty("converted").GetInt32());
        Assert.Empty(last.GetProperty("issues").EnumerateArray());
    }

    [Fact]
    public async Task Convert_MessageOverOurHeaderLimit_Exits4AndEmitsIncomplete()
    {
        var last = await ConvertMailbox(4, "X-Test: " + new string('a', 70000) + "\r\n");
        Assert.NotEmpty(last.GetProperty("issues").EnumerateArray());
    }

    [Theory]
    [InlineData("unexpected-subdirectory")]
    [InlineData("unexpected-file-in-store-root")]
    public async Task Convert_ProfileWithSkippedEntry_Exits4(string code)
    {
        var last = await ConvertMailbox(4, omission: code);
        Assert.Equal(1, last.GetProperty("converted").GetInt32());
        Assert.Equal(1, last.GetProperty("sourcesSkipped").GetInt32());
        var issue = Assert.Single(last.GetProperty("issues").EnumerateArray());
        Assert.Equal("profile-" + code, issue.GetProperty("code").GetString());
        Assert.Equal(1, issue.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Export_WithOneSkippedMessage_Exits3()
    {
        // Damage only the message data block, leaving the folder and contents table readable.
        string pst = Path.Combine(root.FullName, "SentinelInput.pst");
        PSTFile.CreateEmptyStore(pst);
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        int offset;
        try
        {
            file.BeginSavingChanges();
            var folder = file.TopOfPersonalFolders.CreateChildFolder("SentinelFolder", FolderItemTypeName.Note);
            var note = Note.CreateNewNote(file, folder.NodeID);
            note.Subject = "Private";
            note.PC.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.Note");
            note.SaveChanges();
            folder.AddMessage(note);
            folder.SaveChanges();
            file.EndSavingChanges();
            offset = checked((int)file.FindBlockEntryByBlockID(note.DataTree.RootBlock.BlockID.LookupValue).BREF.ib);
        }
        finally { file.CloseFile(); }
        byte[] bytes = File.ReadAllBytes(pst);
        bytes[offset] ^= 1;
        File.WriteAllBytes(pst, bytes);
        var run = await RunCliAsync("export", "--input", pst, "--output", Path.Combine(root.FullName, "out"));
        var events = Events(run.stdout);
        Assert.Equal(1, events.Last().GetProperty("skipped").GetInt32());
        Assert.Equal(3, run.exit);
        Assert.DoesNotContain("Sentinel", run.stdout + run.stderr);
        Assert.NotEmpty(Terminal(run.stdout, "source-damaged").GetProperty("issues").EnumerateArray());
    }
}
