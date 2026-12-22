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

    private async Task<JsonElement> ConvertMailbox(int exit, string extra = "", bool omit = false)
    {
        var profile = root.CreateSubdirectory("profile");
        File.WriteAllText(Path.Combine(profile.FullName, "Inbox"),
            "From a@example.org Mon Jan  1 10:00:00 2024\r\nFrom: a@example.org\r\nTo: b@example.org\r\n" +
            "Date: Mon, 01 Jan 2024 10:00:00 +0000\r\nSubject: Private\r\n" + extra +
            "Message-ID: <a@example.org>\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nBody\r\n");
        if (omit) profile.CreateSubdirectory("Unexpected.msf");
        var run = await RunCliAsync("convert", "--profile", profile.FullName, "--output", Path.Combine(root.FullName, "out"));
        Assert.Equal(exit, run.exit);
        return Terminal(run.stdout, exit == 0 ? "complete" : "incomplete");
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

    [Fact]
    public async Task Convert_ProfileWithSkippedDirectory_Exits4()
    {
        var last = await ConvertMailbox(4, omit: true);
        Assert.Equal(1, last.GetProperty("converted").GetInt32());
        var issue = Assert.Single(last.GetProperty("issues").EnumerateArray());
        Assert.Equal("profile-unexpected-subdirectory", issue.GetProperty("code").GetString());
        Assert.Equal(1, issue.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Export_WithOneSkippedMessage_Exits3()
    {
        // Damage only the message data block, leaving the folder and contents table readable.
        string pst = Path.Combine(root.FullName, "damaged.pst");
        PSTFile.CreateEmptyStore(pst);
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        int offset;
        try
        {
            file.BeginSavingChanges();
            var folder = file.TopOfPersonalFolders.CreateChildFolder("Inbox", FolderItemTypeName.Note);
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
        Assert.NotEmpty(Terminal(run.stdout, "source-damaged").GetProperty("issues").EnumerateArray());
    }
}
