// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Mail2Pst.TestSupport;
using PSTFileFormat;
using Xunit;
using static Mail2Pst.Core.Tests.Cli.ExportCommandE2ETests;

namespace Mail2Pst.Core.Tests.Cli;

/// <summary>Issue 121: what a run says about folders whose mail is not on this computer or cannot be read.</summary>
public sealed class FolderStateE2ETests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cm-state-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private string Profile(string name) => FolderStateProfiles.Write(name, Path.Combine(_dir, "profile"));

    /// <summary>The same run from the command line and as the app starts it, with a config that names every folder.</summary>
    private async Task<(int Exit, Dictionary<string, int> Issues, string[] Folders)> Convert(string profile, bool app, string? only = null)
    {
        string output = Path.Combine(_dir, app ? "app" : "cli");
        string[] args = ["convert", "--profile", profile, "--output", output];
        if (app)
        {
            var sources = (await Discover(profile)).GetProperty("sources").EnumerateArray().Where(s => only is null || s.GetProperty("targetFolderPath")[0].GetString() == only).Select(s => new
            {
                path = s.GetProperty("path").GetString(), type = s.GetProperty("type").GetString(), msfPath = s.GetProperty("msfPath").GetString(),
                targetFolderPath = s.GetProperty("targetFolderPath").EnumerateArray().Select(p => p.GetString()).ToArray(),
            }).ToArray();
            string config = Path.Combine(_dir, "config.json");
            File.WriteAllText(config, JsonSerializer.Serialize(new { profilePath = profile, outputs = new[] { new { name = "Out", folderMapping = "mirror", includeEmptyFolders = true, sources } } }));
            args = ["convert", "--config", config, "--output", output];
        }
        var run = await RunCliAsync(args);
        JsonElement last = Events(run.stdout).Last();
        Assert.True(last.TryGetProperty("outputs", out _), $"Exit {run.exit}: {run.stdout} {run.stderr}");
        string pst = last.GetProperty("outputs").EnumerateArray().Select(o => o.GetString()!).SingleOrDefault()
            ?? Assert.Single(Directory.GetFiles(last.GetProperty("partial").GetString()!, "*.pst"));      // withheld, because mail is missing
        var file = new PSTFile(pst);
        try
        {
            return (run.exit, last.GetProperty("issues").EnumerateArray().ToDictionary(i => i.GetProperty("code").GetString()!, i => i.GetProperty("count").GetInt32()),
                Folders(file.TopOfPersonalFolders, "").Order(StringComparer.Ordinal).ToArray());
        }
        finally { file.CloseFile(); }
    }

    private static IEnumerable<string> Folders(PSTFolder folder, string above) =>
        folder.GetChildFolders().SelectMany(f => Folders(f, above + f.DisplayName + "/").Prepend(above + f.DisplayName));

    private static async Task<JsonElement> Discover(string profile)
    {
        var run = await RunCliAsync("discover", "--input", profile);
        Assert.Equal(0, run.exit);
        return JsonDocument.Parse(run.stdout).RootElement;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FoldersWithoutAFile_AreKept_AndTheirMailIsReported(bool app)
    {
        var run = await Convert(Profile("no-file"), app);
        Assert.Equal((4, 47), (run.Exit, run.Issues.GetValueOrDefault("mail-not-on-this-computer")));
        Assert.DoesNotContain("profile-orphan-msf", run.Issues.Keys);
        Assert.Subset(run.Folders.ToHashSet(), new HashSet<string> { "imap.example.com/Archive", "imap.example.com/Archive/2025", "imap.example.com/Drafts", "imap.example.com/INBOX" });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyFileWithFilledIndex_IsReported(bool app)
    {
        var run = await Convert(Profile("empty-file"), app);
        Assert.Equal((4, 120), (run.Exit, run.Issues.GetValueOrDefault("mail-not-on-this-computer")));
        Assert.Contains("imap.example.com/Drafts", run.Folders);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FoldersThatCannotBeRead_AreReportedOnce(bool app)
    {
        var run = await Convert(Profile("unsupported"), app);
        Assert.Equal((4, 1, 1), (run.Exit, run.Issues.GetValueOrDefault("maildir-file-not-read"), run.Issues.GetValueOrDefault("profile-not-mbox")));
        Assert.Subset(run.Folders.ToHashSet(), new HashSet<string> { "Local Folders/Letters", "Local Folders/Strange", "Local Folders/Research.msf" });
    }

    /// <summary>The profile that Thunderbird made, with folders of both kinds.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FoldersWithAFileForEveryMail_AreConverted(bool app)
    {
        string profile = Path.Combine(_dir, "profile");
        System.IO.Compression.ZipFile.ExtractToDirectory(Path.Combine(AppContext.BaseDirectory, "fixtures", "thunderbird-maildir", "profile.zip"), profile);
        var run = await Convert(profile, app);
        // The profile has no name for one of the tags.
        Assert.Equal(["category-color-approximated", "category-name-unverified"], run.Issues.Keys.Order(StringComparer.Ordinal));
        string[] folders = ["Archive", "Backup.dat", "Case", "Empty", "With mail and sub", "With mail and sub/Below", "With mail and sub/Below/Deeper", "cur", "Ærø & Ål"];
        Assert.Subset(run.Folders.ToHashSet(), folders.Select(f => "maria.example.com/" + f).ToHashSet());
        Assert.Contains("Local Folders/Old box", run.Folders);
    }

    /// <summary>One mail is gone, and a file is there that the index does not know. Then nothing says what became of the first.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMissingMail_IsReported_AlsoBesideAnUnlistedOne(bool app)
    {
        string profile = Path.Combine(_dir, "profile");
        System.IO.Compression.ZipFile.ExtractToDirectory(Path.Combine(AppContext.BaseDirectory, "fixtures", "thunderbird-maildir", "profile.zip"), profile);
        string archive = Path.Combine(profile, "Mail", "maria.example.com", "Archive", "cur");
        File.Delete(Directory.GetFiles(archive).Single(f => f.Contains("Q19.")));       // it has no Message-ID
        File.WriteAllText(Path.Combine(archive, "1900000000.eml"), "From: a@example.com\r\nSubject: new\r\nMessage-ID: <new@example.com>\r\n\r\nText\r\n");
        var run = await Convert(profile, app);
        Assert.Equal((4, 1, 1), (run.Exit, run.Issues.GetValueOrDefault("mail-not-on-this-computer"), run.Issues.GetValueOrDefault("unindexed-mail-kept")));
    }

    /// <summary>Stars and tags are only in the index. Without it nobody can know that there were any.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFolderWithoutItsIndex_IsNamed(bool app)
    {
        string profile = Path.Combine(_dir, "profile");
        System.IO.Compression.ZipFile.ExtractToDirectory(Path.Combine(AppContext.BaseDirectory, "fixtures", "thunderbird-maildir", "profile.zip"), profile);
        foreach (string index in new[] { "Archive.msf", "Empty.msf" }) File.Delete(Path.Combine(profile, "Mail", "maria.example.com", index));
        var run = await Convert(profile, app);
        Assert.Equal(1, run.Issues.GetValueOrDefault("folder-index-missing"));      // the empty one has nothing to lose
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OldFolderOfAMovedAccount_DoesNotPassForTheAccount(bool app)
    {
        var run = await Convert(Profile("moved-away"), app);
        Assert.Equal((4, 1), (run.Exit, run.Issues.GetValueOrDefault("profile-account-not-on-this-computer")));
    }

    [Fact]
    public async Task AFolderWithSomeOfItsMail_ReportsTheRest()
    {
        string profile = Profile("no-file"), inbox = Path.Combine(profile, "ImapMail", "imap.example.com", "INBOX.msf");
        File.WriteAllText(inbox, FolderStateProfiles.Index(5, offline: 2));      // two of the five are in the file
        var run = await Convert(profile, false);
        Assert.Equal(47 + 3, run.Issues.GetValueOrDefault("mail-not-on-this-computer"));
    }

    // A file that was cut off. The index says that Thunderbird stored all of them here.
    [Theory]
    [InlineData("Mail/Local Folders/Inbox")]
    [InlineData("ImapMail/imap.example.com/INBOX")]
    public async Task MailCutOffFromAFile_IsReported(string file)
    {
        string profile = Profile("same-names"), path = Path.Combine(profile, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Mails(3));
        File.WriteAllText(path + ".msf", FolderStateProfiles.Index(100, offline: 100));
        var run = await Convert(profile, false);
        Assert.Equal((4, 97), (run.Exit, run.Issues.GetValueOrDefault("mail-not-on-this-computer")));
        File.WriteAllText(path + ".msf", FolderStateProfiles.Index(3, offline: 3));
        Directory.Delete(Path.Combine(_dir, "cli"), true);
        Assert.Equal(0, (await Convert(profile, false)).Exit);
    }

    // The user takes the way that the app names: Select folder tree.
    [Fact]
    public async Task MovedServerAccount_IsCheckedToo()
    {
        string folder = Path.Combine(_dir, "Post", "imap.example.com");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "INBOX"), Mails(2));
        File.WriteAllText(Path.Combine(folder, "INBOX.msf"), FolderStateProfiles.Index(50, offline: 2));
        Assert.Equal(48, (await Convert(folder, true)).Issues.GetValueOrDefault("mail-not-on-this-computer"));
    }

    // One ID twice in the index and once in the file is one mail too few. Without an ID only the number can be compared.
    [Fact]
    public async Task MailsAreCounted_NotOnlyTheirIds()
    {
        string profile = Profile("same-names"), path = Path.Combine(profile, "Mail", "Local Folders", "Inbox");
        File.WriteAllText(path, Mails(2).Replace("m2@example.com", "m1@example.com") + "From - Tue Dec 01 10:00:00 2026\r\nSubject: No ID\r\nDate: 01 Dec 2026 10:00:00 +0000\r\n\r\nx\r\n\r\n");
        string index = FolderStateProfiles.Index(4).Replace("m2@example.com", "m1@example.com").Replace("m3@example.com", "md5:0123456789abcdef").Replace("m4@example.com", "m1@example.com");
        File.WriteAllText(path + ".msf", index);
        Assert.Equal(1, (await Convert(profile, false)).Issues.GetValueOrDefault("mail-not-on-this-computer"));
    }

    // Thunderbird 162 wrote two rows for each mail after an import, with the same ID and the same place in the file.
    [Fact]
    public async Task OneMailThatIsListedTwice_IsNotMissing()
    {
        string profile = Profile("same-names"), path = Path.Combine(profile, "Mail", "Local Folders", "Inbox"), mails = Mails(2);
        File.WriteAllText(path, mails);
        int second = mails.LastIndexOf("From - ", StringComparison.Ordinal);
        string twice = FolderStateProfiles.Index(4, place: i => i % 2 == 1 ? 0 : second).Replace("m3@example.com", "m1@example.com").Replace("m4@example.com", "m2@example.com");
        File.WriteAllText(path + ".msf", twice);
        Assert.DoesNotContain("mail-not-on-this-computer", (await Convert(profile, false)).Issues.Keys);
    }

    [Theory]
    [InlineData("no-folder", "profile-account-not-on-this-computer", false)]
    [InlineData("no-folder", "profile-account-not-on-this-computer", true)]
    [InlineData("moved-away", "profile-account-not-on-this-computer", false)]
    [InlineData("moved-away", "profile-account-not-on-this-computer", true)]
    [InlineData("inside", "profile-unexpected-subdirectory", true)]
    [InlineData("link", "profile-account-not-on-this-computer", false)]
    [InlineData("link", "profile-account-not-on-this-computer", true)]
    public async Task AccountThatWasNotRead_IsInTheReport(string name, string code, bool app)
    {
        if (name == "link" && !OperatingSystem.IsWindows()) return;
        string profile = Profile(name is "inside" or "link" ? "delivers-elsewhere" : name), pop = Path.Combine(profile, "Mail", "pop.example.com");
        if (name != "no-folder") Directory.Delete(pop, true);
        if (name == "inside")
        {
            Directory.CreateDirectory(Path.Combine(profile, "Mail", "sub", "pop.example.com"));
            File.WriteAllText(Path.Combine(profile, "Mail", "sub", "pop.example.com", "Inbox"), Mails(1));
        }
        if (name == "link")
        {
            Directory.CreateDirectory(Path.Combine(_dir, "away"));
            using var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd", ["/c", "mklink", "/J", pop, Path.Combine(_dir, "away")]) { RedirectStandardOutput = true })!;
            made.WaitForExit();
            Directory.Delete(Path.Combine(_dir, "away"));      // a drive that is not connected
        }
        try
        {
            var run = await Convert(profile, app);
            Assert.Equal((4, 1), (run.Exit, run.Issues.GetValueOrDefault(code)));
        }
        finally { if (name == "link") Directory.Delete(pop); }
    }

    // Who takes only one account does not ask for the others. The report names them all the same.
    [Fact]
    public async Task AccountThatWasNotRead_DoesNotSpoilTheRunOfAnother()
    {
        string profile = Profile("no-folder");
        Directory.CreateDirectory(Path.Combine(profile, "Mail", "pop.example.com"));
        File.WriteAllText(Path.Combine(profile, "Mail", "pop.example.com", "Inbox"), Mails(1));
        var run = await Convert(profile, true, only: "pop.example.com");
        Assert.Equal((0, 1), (run.Exit, run.Issues.GetValueOrDefault("profile-account-not-on-this-computer")));
    }

    private static string Mails(int count) => string.Concat(Enumerable.Range(1, count).Select(i =>
        $"From - Tue Dec 01 10:00:00 2026\r\nMessage-ID: <m{i}@example.com>\r\nX-Mozilla-Status: 0001\r\nDate: 01 Dec 2026 10:00:00 +0000\r\nFrom: bo@example.org\r\nSubject: Mail {i}\r\n\r\nText\r\n\r\n"));

    [Theory]
    [InlineData("moved", "pop.example.com/Inbox", false)]
    [InlineData("moved", "pop.example.com/Inbox", true)]
    [InlineData("moved-local", "Local Folders/Work/2025", false)]
    [InlineData("moved-local", "Local Folders/Work/2025", true)]
    [InlineData("moved-all", "Local Folders/Work", false)]
    [InlineData("moved-documents", "documents/Inbox", false)]
    [InlineData("moved-documents", "documents/Inbox", true)]
    [InlineData("moved-inside", "pop.example.com/Inbox", true)]
    [InlineData("moved-deeper", "pop.example.com/Inbox", true)]
    public async Task MovedMail_IsConverted_AndTheRunIsComplete(string profile, string folder, bool app)
    {
        var run = await Convert(Profile(profile), app);
        Assert.True(run.Exit == 0, string.Join(", ", run.Issues));
        Assert.Contains(folder, run.Folders);
        Assert.DoesNotContain(run.Folders, f => f.Contains("Taxes") || f.Contains("Diary") || f.Contains("Photos"));
    }

    [Theory]
    [InlineData("delivers-elsewhere")]
    [InlineData("same-names")]
    public async Task WhereAllMailIsThere_TheRunIsComplete(string profile) => Assert.Equal(0, (await Convert(Profile(profile), false)).Exit);

    [Theory, InlineData(false), InlineData(true)]
    public async Task ServerFolderThatWasNeverOpened_IsReported(bool app)
    {
        string profile = Profile("no-file"), account = Path.Combine(profile, "ImapMail", "imap.example.com");
        foreach (string name in Directory.GetFiles(account, "*.msf", SearchOption.AllDirectories)) File.Delete(name);
        File.WriteAllText(Path.Combine(account, "Old.msf"), FolderStateProfiles.Index(0, opened: false));
        File.WriteAllText(Path.Combine(account, "New.msf"), FolderStateProfiles.Index(0, opened: false));
        File.WriteAllText(Path.Combine(account, "New"), "");
        var run = await Convert(profile, app);
        Assert.Equal((4, 2), (run.Exit, run.Issues["folder-not-opened"]));
        Assert.Contains(run.Folders, f => f.EndsWith("Old"));
    }

    [Fact]
    public async Task SavedSearch_IsReported_ButMakesNoFolder()
    {
        string profile = Profile("same-names");
        File.WriteAllText(Path.Combine(profile, "Mail", "Local Folders", "Unread.msf"), FolderStateProfiles.Index(0, search: true));
        var run = await Convert(profile, false);
        Assert.Equal((4, 1), (run.Exit, run.Issues.GetValueOrDefault("saved-search-not-converted")));
        Assert.DoesNotContain("Local Folders/Unread", run.Folders);
    }

    [Fact]
    public async Task Discover_SaysTheState()
    {
        JsonElement found = await Discover(Profile("no-file"));
        JsonElement archive = found.GetProperty("sources").EnumerateArray().Single(s => s.GetProperty("displayName").GetString() == "Archive");
        Assert.Equal(("index-only", 40), (archive.GetProperty("state").GetString(), archive.GetProperty("listedMessages").GetInt32()));
        Directory.Delete(Path.Combine(_dir, "profile"), true);
        JsonElement note = Assert.Single((await Discover(Profile("delivers-elsewhere"))).GetProperty("accountNotes").EnumerateArray());
        Assert.Equal(("delivers-elsewhere", "alice@example.com", "Local Folders"), (note.GetProperty("state").GetString(), note.GetProperty("name").GetString(), note.GetProperty("place").GetString()));
    }
}
