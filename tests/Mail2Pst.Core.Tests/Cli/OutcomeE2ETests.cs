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

    private const string Mail = "From a@example.org Mon Jan  1 10:00:00 2024\r\nFrom: a@example.org\r\n" +
        "Date: Mon, 01 Jan 2024 10:00:00 +0000\r\nSubject: Private\r\n\r\nBody\r\n";

    private async Task<JsonElement> ConvertMailbox(int exit, string extra = "", string? omission = null, string? calendar = null)
    {
        var profile = root.CreateSubdirectory("SentinelParent").CreateSubdirectory("profile");
        var account = profile.CreateSubdirectory("Mail").CreateSubdirectory("Local Folders");
        File.WriteAllText(Path.Combine(account.FullName, "KnownFolder"),
            "From a@example.org Mon Jan  1 10:00:00 2024\r\nFrom: a@example.org\r\nTo: b@example.org\r\n" +
            "Date: Mon, 01 Jan 2024 10:00:00 +0000\r\nSubject: Private\r\n" + extra +
            "Message-ID: <a@example.org>\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nBody\r\n");
        if (calendar != null) File.WriteAllText(Path.Combine(profile.CreateSubdirectory("calendar-data").FullName, calendar), "SentinelInvalidDatabase");
        if (omission == "unexpected-subdirectory") account.CreateSubdirectory("Unexpected.msf");
        if (omission == "unexpected-file-in-store-root")
            File.WriteAllText(Path.Combine(account.Parent!.FullName, "SentinelEntry"), "unexpected");
        var run = await RunCliAsync("convert", "--profile", profile.FullName, "--output", Path.Combine(root.FullName, "out"));
        Assert.Equal(exit, run.exit);
        AssertProblemsArePrivate(run.stdout, run.stderr);
        var last = Terminal(run.stdout, exit == 0 ? "complete" : "incomplete");
        if (last.GetProperty("converted").GetInt32() > 0)
            Assert.Contains(Events(run.stdout), e => e.GetProperty("type").GetString() == "progress"
                && e.GetProperty("currentFolder").GetString() == "Local Folders / KnownFolder");
        return last;
    }

    // Live progress names the folder being written, and "started" repeats the caller's own argument.
    // Problem events and saved reports may name a mail folder, but no other name from the mailbox.
    private static void AssertProblemsArePrivate(string stdout, string stderr)
    {
        var events = Events(stdout);
        Assert.All(events.Where(e => e.GetProperty("type").GetString() is not ("started" or "progress")),
            e => Assert.DoesNotContain("Sentinel", e.GetRawText()));
        Assert.DoesNotContain("Sentinel", stderr);
        string report = events.Last().GetProperty("report").GetString()!;
        Assert.DoesNotContain("Sentinel", File.ReadAllText(report) + File.ReadAllText(Path.ChangeExtension(report, ".txt")));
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
    public async Task MissingInput_NamesThePathTheCallerGave(string command, string flag)
    {
        string missing = Path.Combine(root.FullName, "missing");
        var run = await RunCliAsync(command, flag, missing, "--output", root.FullName);
        Assert.Equal(1, run.exit);
        Assert.Contains(missing, run.stderr);
    }

    [Fact]
    public async Task Convert_UnknownOption_IsNamed()
    {
        var run = await RunCliAsync("convert", "--no-such-option", "--output", root.FullName);
        Assert.Equal(1, run.exit);
        Assert.Contains("--no-such-option", run.stderr);
    }

    [Fact]
    public async Task Convert_TwoAccountsMergedIntoOneFolder_IsIncomplete()
    {
        var profile = root.CreateSubdirectory("profile");
        foreach (string store in new[] { "Mail", "ImapMail" })
            File.WriteAllText(Path.Combine(profile.CreateSubdirectory(store).CreateSubdirectory("mail.example.com").FullName, "Inbox"), Mail);
        var run = await RunCliAsync("convert", "--profile", profile.FullName, "--output", Path.Combine(root.FullName, "out"));
        Assert.Equal(4, run.exit);
        Assert.Equal("profile-duplicate-target-folder-path",
            Assert.Single(Terminal(run.stdout, "incomplete").GetProperty("issues").EnumerateArray()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Convert_RenamedFolder_IsIncomplete()
    {
        var profile = root.CreateSubdirectory("profile");
        File.WriteAllText(Path.Combine(profile.CreateSubdirectory("Mail").CreateSubdirectory("Local Folders").FullName, " Spaced"), Mail);
        var run = await RunCliAsync("convert", "--profile", profile.FullName, "--output", Path.Combine(root.FullName, "out"));
        Assert.Equal(4, run.exit);
        Assert.Contains(Terminal(run.stdout, "incomplete").GetProperty("issues").EnumerateArray(),
            i => i.GetProperty("code").GetString() == "profile-invalid-folder-name");
    }

    [Fact]
    public async Task Convert_SkippedMessage_ReportNamesItsFolder()
    {
        var last = await ConvertMailbox(4, "X-Test: " + new string('a', 70000) + "\r\n");
        using var report = JsonDocument.Parse(File.ReadAllText(last.GetProperty("report").GetString()!));
        var issue = Assert.Single(report.RootElement.GetProperty("issues").EnumerateArray());
        var source = Assert.Single(report.RootElement.GetProperty("sources").EnumerateArray());
        Assert.Equal(issue.GetProperty("sourceReference").GetString(), source.GetProperty("reference").GetString());
        Assert.Equal("Local Folders / KnownFolder", source.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Export_ExpectedUserErrors_AreExplained()
    {
        string pst = Path.Combine(root.FullName, "in.pst"), full = root.CreateSubdirectory("full").FullName;
        PSTFile.CreateEmptyStore(pst);
        File.WriteAllText(Path.Combine(full, "keep.txt"), "");
        var run = await RunCliAsync("export", "--input", pst, "--output", full);
        Assert.Equal(1, run.exit);
        Assert.Contains("not empty", run.stderr);
        Assert.Contains("not empty", Events(run.stdout).Last().GetProperty("message").GetString());

        string selection = Path.Combine(root.FullName, "selection.json");
        File.WriteAllText(selection, "{\"stamp\":\"old\",\"ids\":[1]}");
        run = await RunCliAsync("export", "--input", pst, "--output", Path.Combine(root.FullName, "out"), "--selection", selection);
        Assert.Equal(1, run.exit);
        Assert.Contains("Preview it again", run.stderr);

        using (new FileStream(pst, FileMode.Open, FileAccess.Read, FileShare.None))
            run = await RunCliAsync("export", "--input", pst, "--output", Path.Combine(root.FullName, "out"));
        Assert.Equal(1, run.exit);
        Assert.Contains("open in another program", run.stderr);
    }

    [Fact]
    public async Task Convert_InvalidConfig_ExplainsWhatIsWrong()
    {
        string config = Path.Combine(root.FullName, "config.json");
        File.WriteAllText(config, "{\"outputs\":[]}");
        var run = await RunCliAsync("convert", "--config", config, "--output", Path.Combine(root.FullName, "out"));
        Assert.Equal(1, run.exit);
        Assert.Contains("at least one output group is required", run.stdout);
        Assert.Contains("at least one output group is required", run.stderr);
    }

    [Fact]
    public async Task Convert_OutputCreationFailure_NamesTheOutputPath()
    {
        string blocked = Path.Combine(root.FullName, "blocked");
        File.WriteAllText(blocked, "");
        var run = await RunCliAsync("convert", "--config", "fixtures/sample-config.json", "--output", blocked);
        Assert.Equal(1, run.exit);
        Assert.Contains("Failed to create output directory", run.stderr);
        Assert.Contains(blocked, run.stderr);
    }

    // A server folder that was never downloaded has an index and no mail file. No local mail is missing.
    // For a local folder the same thing means that the mail itself is gone or stored elsewhere.
    [Theory]
    [InlineData("ImapMail", 0)]
    [InlineData("Mail", 4)]
    public async Task Convert_IndexWithoutMail_IsALossOnlyForALocalFolder(string store, int exit)
    {
        var profile = root.CreateSubdirectory("profile");
        var account = profile.CreateSubdirectory(store).CreateSubdirectory("mail.example.com").FullName;
        File.WriteAllText(Path.Combine(account, "Inbox"), Mail);
        File.WriteAllText(Path.Combine(account, "Archive.msf"), "// <!-- <mdb:mork:z v=\"1.4\"/> -->");
        var run = await RunCliAsync("convert", "--profile", profile.FullName, "--output", Path.Combine(root.FullName, "out"));
        Assert.Equal(exit, run.exit);
        var issue = Assert.Single(Events(run.stdout).Last().GetProperty("issues").EnumerateArray(),
            i => i.GetProperty("code").GetString() == "profile-orphan-msf");
        Assert.Equal(exit == 0 ? "notice" : "converter", issue.GetProperty("origin").GetString(), ignoreCase: true);
        Assert.Equal(1, issue.GetProperty("count").GetInt32());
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
            var folder = file.TopOfPersonalFolders.CreateChildFolder("KnownFolder", FolderItemTypeName.Note);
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
        AssertProblemsArePrivate(run.stdout, run.stderr);
        var skipped = Assert.Single(events, e => e.GetProperty("type").GetString() == "skipped");
        Assert.Equal("message-unreadable-checksum", skipped.GetProperty("reason").GetString());
        Assert.Equal("KnownFolder", skipped.GetProperty("folderPath").GetString());
        Assert.NotEmpty(Terminal(run.stdout, "source-damaged").GetProperty("issues").EnumerateArray());
    }
}
