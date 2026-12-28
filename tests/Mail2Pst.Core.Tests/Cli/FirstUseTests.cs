// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;
using static Mail2Pst.Core.Tests.Cli.ExportCommandE2ETests;

namespace Mail2Pst.Core.Tests.Cli;

/// <summary>What goes wrong for somebody who uses the program for the first time: files in use, files that change, leftovers of old accounts and names that are taken.</summary>
public sealed class FirstUseTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cm-first-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private string At(string file) => Path.Combine(_dir, file.Replace('/', Path.DirectorySeparatorChar));
    private string Write(string file, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(file))!);
        File.WriteAllText(At(file), text);
        return At(file);
    }
    private string Box(string file, params string[] subjects) => Write(file, string.Concat(subjects.Select(s =>
        $"From - Tue Dec 23 10:00:00 2026\r\nFrom: bo@example.org\r\nDate: Wed, 23 Dec 2026 10:00:00 +0000\r\nMessage-ID: <{s}@example.org>\r\nSubject: {s}\r\n\r\nx\r\n\r\n")));
    private static string Server(int n, string place) =>
        $"user_pref(\"mail.server.server{n}.type\", \"pop3\");\nuser_pref(\"mail.server.server{n}.hostname\", \"mx.example.com\");\n"
        + $"user_pref(\"mail.server.server{n}.userName\", \"u{n}@example.com\");\nuser_pref(\"mail.server.server{n}.directory-rel\", \"[ProfD]{place}\");\n";
    private static string Account(int n) => $"user_pref(\"mail.account.account{n}.server\", \"server{n}\");\n";
    private const string OnlyTheFirst = "user_pref(\"mail.accountmanager.accounts\", \"account1\");\n";

    private async Task<(int Exit, string Text, JsonElement Last)> Convert(object config, string output = "out")
    {
        string file = Write("config.json", JsonSerializer.Serialize(config));
        return Read(await RunCliAsync("convert", "--config", file, "--output", At(output)));
    }
    private async Task<(int Exit, string Text, JsonElement Last)> ConvertProfile() => Read(await RunCliAsync("convert", "--profile", At("p"), "--output", At("out")));
    private static (int, string, JsonElement) Read((int exit, string stdout, string stderr) run) =>
        (run.exit, run.stdout + run.stderr, JsonDocument.Parse(run.stdout.Trim().Split('\n')[^1]).RootElement);
    private static string[] Issues(JsonElement last) => last.GetProperty("issues").EnumerateArray().Select(i => i.GetProperty("code").GetString() + "=" + i.GetProperty("origin").GetString()).ToArray();
    private async Task<JsonElement> Discover() => JsonDocument.Parse((await RunCliAsync("discover", "--input", At("p"))).stdout).RootElement;
    private static string[] Warnings(JsonElement found) => found.GetProperty("warnings").EnumerateArray().Select(w => w.GetProperty("code").GetString()!).ToArray();
    private static object Group(string name, params object[] sources) => new { name, folderMapping = "mirror", sources };

    // --- mail that changes between the list and the conversion

    private async Task<(int Exit, string Text, JsonElement Last)> ChangeAfterTheScan(Action change)
    {
        string box = Box("Inbox", "one", "two");
        JsonElement seen = JsonDocument.Parse((await RunCliAsync("scan", "--input", box)).stdout).RootElement.GetProperty("sources")[0];
        change();
        return await Convert(new { outputs = new[] { Group("A", new { path = box, type = "mbox", scanned = new {
            bytes = seen.GetProperty("sourceBytes").GetInt64(), modified = seen.GetProperty("modified").GetString(), messages = seen.GetProperty("messages").GetInt32() } }) } });
    }

    [Fact]
    public async Task Unchanged_SaysNothing()
    {
        var run = await ChangeAfterTheScan(() => { });
        Assert.Equal(0, run.Exit);
        Assert.DoesNotContain("source-", string.Join(" ", Issues(run.Last)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task FewerMailsThanInTheList_IsNotComplete(int left)
    {
        var run = await ChangeAfterTheScan(() => Box("Inbox", new[] { "one" }.Take(left).ToArray()));
        Assert.Equal(4, run.Exit);
        Assert.Contains("source-lost-mail=unavailable", Issues(run.Last));
    }

    [Theory]
    [InlineData("source-lost-mail", "one")]
    [InlineData("source-changed", "one", "two", "three")]
    public async Task ChangeAfterTheScan_NamesTheFolder(string code, params string[] now)
    {
        await ChangeAfterTheScan(() => Box("Inbox", now));
        using var report = JsonDocument.Parse(File.ReadAllText(Directory.GetFiles(_dir, "conversion-report.json", SearchOption.AllDirectories).Single()));
        string reference = report.RootElement.GetProperty("issues").EnumerateArray().Single(i => i.GetProperty("code").GetString() == code).GetProperty("sourceReference").GetString()!;
        Assert.EndsWith("Inbox", report.RootElement.GetProperty("sources").EnumerateArray().Single(s => s.GetProperty("reference").GetString() == reference).GetProperty("name").GetString());
    }

    [Fact]
    public async Task OtherMailOfTheSameSize_IsSaid()
    {
        var run = await ChangeAfterTheScan(() => { Box("Inbox", "one", "six"); File.SetLastWriteTimeUtc(At("Inbox"), DateTime.UtcNow.AddMinutes(1)); });
        Assert.Equal(0, run.Exit);
        Assert.Contains("source-changed=notice", Issues(run.Last));
    }

    [Fact]
    public async Task NewMail_IsConverted_AndSaid()
    {
        var run = await ChangeAfterTheScan(() => Box("Inbox", "one", "two", "three"));
        Assert.Equal(0, run.Exit);
        Assert.Equal(3, run.Last.GetProperty("converted").GetInt32());
        Assert.Contains("source-changed=notice", Issues(run.Last));
    }

    // --- accounts

    [Fact]
    public async Task LockedFileBesideMovedMail_IsSaid_WithoutItsName()
    {
        if (!OperatingSystem.IsWindows()) return;
        Box("X/Inbox", "one"); Box("X/Receipts.txt", "two");
        Write("p/prefs.js", Server(1, "../X"));
        using var locked = new FileStream(At("X/Receipts.txt"), FileMode.Open, FileAccess.Read, FileShare.None);
        JsonElement found = await Discover();
        Assert.Contains("place-file-unreadable", Warnings(found));
        var run = await ConvertProfile();
        Assert.Equal(4, run.Exit);
        Assert.Contains("profile-place-file-unreadable=unavailable", Issues(run.Last));
        Assert.DoesNotContain("Receipts", found.ToString() + run.Text + File.ReadAllText(At("out/conversion-report.json")));
    }

    [Fact]
    public async Task OnlyMailboxOfAPlaceIsLocked_DoesNotPassForAPlaceWithoutMail()
    {
        if (!OperatingSystem.IsWindows()) return;
        Box("X/Inbox", "one");
        Write("p/prefs.js", Server(1, "../X"));
        using var locked = new FileStream(At("X/Inbox"), FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Contains("custom-mail-location", Warnings(await Discover()));
    }

    [Fact]
    public async Task FilesBesideMovedMail_AreNeverNamed()
    {
        Box("X/Inbox", "one"); Write("X/msgFilterRules.dat", "version=9");
        foreach (string file in new[] { "Personal", "Private.keynote", "Bank.statement", "Salary.txt", "Backup.dat" }) Write("X/" + file, "private");
        Write("p/prefs.js", Server(1, "../X"));
        JsonElement found = await Discover();
        var run = await ConvertProfile();
        string all = found + run.Text + File.ReadAllText(At("out/conversion-report.json"));
        foreach (string name in new[] { "Personal", "keynote", "statement", "Salary", "Backup" }) Assert.DoesNotContain(name, all);
        Assert.Equal(0, run.Exit);
        Assert.Contains("profile-place-files-left-out=notice", Issues(run.Last));
    }

    [Fact]
    public async Task UnreadableFolderThatThunderbirdLists_KeepsItsName()
    {
        Box("X/Inbox", "one"); Write("X/Damaged", "nothing"); Write("X/Damaged.msf", "x");
        Write("p/prefs.js", Server(1, "../X"));
        Assert.Contains("Damaged", (await Discover()).GetProperty("sources").ToString());
    }

    [Fact]
    public async Task PlaceOfARemovedAccount_IsNotRead_ButSaid()
    {
        Box("X/Inbox", "one"); Box("Y/Inbox", "stale");
        Write("p/prefs.js", Server(1, "../X") + Server(2, "../Y") + Account(1) + OnlyTheFirst);
        JsonElement found = await Discover();
        Assert.Contains("removed-account-folder", Warnings(found));
        Assert.Empty(found.GetProperty("accountNotes").EnumerateArray());
        var run = await ConvertProfile();
        Assert.Equal((0, 1), (run.Exit, run.Last.GetProperty("converted").GetInt32()));
    }

    [Fact]
    public async Task AccountThatIsNotInTheList_TakesNoAddressAway()
    {
        Box("X/Inbox", "one");
        Write("p/prefs.js", Server(1, "../X") + Server(2, "../X") + Account(1) + Account(2) + OnlyTheFirst);
        JsonElement found = await Discover();
        Assert.Equal("u1@example.com", found.GetProperty("accounts")[0].GetProperty("email").GetString());
        Assert.DoesNotContain("account-folder-shared", Warnings(found));
    }

    [Theory]
    [InlineData("user_pref(\"mail.shell.checkDefaultClient\", false);\n")]
    [InlineData(null)]
    public async Task StoreWithSettingsBesideIt_IsRead(string? settings)
    {
        Box("Mail/a/Inbox", "one");
        Write("Mail/prefs.js", settings ?? Server(1, "Mail/a"));
        JsonElement found = JsonDocument.Parse((await RunCliAsync("discover", "--input", At("Mail"))).stdout).RootElement;
        Assert.Equal("Inbox", found.GetProperty("sources")[0].GetProperty("targetFolderPath")[1].GetString());
        Assert.Empty(Warnings(found));
    }

    // --- names of the results

    private string Large(string file) => Write(file, string.Concat(Enumerable.Range(0, 4).Select(i =>
        $"From - Tue Dec 23 10:00:00 2026\r\nFrom: bo@example.org\r\nDate: Wed, 23 Dec 2026 10:00:00 +0000\r\nMessage-ID: <{i}@example.org>\r\nSubject: {i}\r\n\r\n{string.Concat(Enumerable.Repeat(new string('x', 70) + "\r\n", 6000))}\r\n")));

    [Fact]
    public async Task PartsOfOnePst_DoNotTakeTheNameOfAnother()
    {
        object Limited(string name, string path) => new { name, folderMapping = "mirror", maxSizeMB = 1, sources = new[] { new { path, type = "mbox" } } };
        var run = await Convert(new { outputs = new[] { Limited("mx.example.com", Large("Inbox")), Limited("mx.example.com-1", Box("Sent", "two")) } });
        Assert.Equal(0, run.Exit);
        string[] names = Directory.GetFiles(At("out"), "*.pst").Select(f => Path.GetFileName(f)).ToArray();
        Assert.Contains("mx.example.com-1.pst", names);
        Assert.Contains("mx.example.com-part1.pst", names);
        Assert.Contains("mx.example.com-part2.pst", names);
        Assert.DoesNotContain("mx.example.com-2.pst", names);
    }

    [Fact]
    public async Task SourceTwiceInOnePst_IsRefused()
    {
        string box = Box("Inbox", "one");
        var run = await Convert(new { outputs = new[] { Group("A", new { path = box, type = "mbox", targetFolder = "a" }, new { path = At("./Inbox"), type = "mbox", targetFolder = "b" }) } });
        Assert.Equal(1, run.Exit);
        Assert.Contains("more than once", run.Text);
        Assert.Empty(Directory.GetFiles(At("out"), "*.pst"));
    }

    [Fact]
    public async Task ArchiveOfTheUser_IsNotCalledAnEarlierResult()
    {
        Write("out/A-2024.pst", "mine");
        var run = await Convert(new { outputs = new[] { Group("A", new { path = Box("Inbox", "one"), type = "mbox" }) } });
        Assert.Equal(1, run.Exit);
        Assert.Contains("A-2024.pst", run.Text);
        Assert.Contains("another name", run.Text);
        Assert.DoesNotContain("previous run", run.Text);
        Assert.DoesNotContain("Remove", run.Text);
    }

    [Fact]
    public async Task FolderWithTheNameOfThePst_IsSaidBeforeTheWork()
    {
        Directory.CreateDirectory(At("out/A.pst"));
        var run = await Convert(new { outputs = new[] { Group("A", new { path = Box("Inbox", "one"), type = "mbox" }) } });
        Assert.Equal(1, run.Exit);
        Assert.Contains("another name", run.Text);
        Assert.Equal([At("out/A.pst")], Directory.GetFileSystemEntries(At("out")));
    }

    // --- what the repairs above missed at first

    private static string Mail(string subject) => $"From: bo@example.org\r\nDate: Wed, 23 Dec 2026 10:00:00 +0000\r\nMessage-ID: <{subject}@example.org>\r\nSubject: {subject}\r\n\r\nx\r\n";
    private async Task<JsonElement> DiscoverIn(string folder) => JsonDocument.Parse((await RunCliAsync("discover", "--input", At(folder))).stdout).RootElement;
    private static string[] Names(JsonElement found) => found.GetProperty("sources").EnumerateArray().Select(s => string.Join('/', s.GetProperty("targetFolderPath").EnumerateArray().Select(p => p.GetString()))).Order().ToArray();
    private static JsonElement First(string scan) => JsonDocument.Parse(scan).RootElement.GetProperty("sources")[0];

    // What the app passes on from the scan.
    private static object Scanned(string path, string type, JsonElement seen) => new { path, type, scanned = new {
        bytes = seen.GetProperty("sourceBytes").GetInt64(), modified = seen.GetProperty("modified").GetString(), messages = seen.GetProperty("messages").GetInt32(),
        deleted = seen.TryGetProperty("deleted", out JsonElement d) ? d.GetInt32() : (int?)null } };

    [Theory]
    [InlineData("new", "new")]
    [InlineData("cur", "new")]
    public async Task MailFileThatIsGone_IsNotComplete_WhateverFoldersAreLeft(string before, string after)
    {
        Write($"Box/{before}/1.eml", Mail("one")); Write($"Box/{before}/2.eml", Mail("two"));
        JsonElement seen = First((await RunCliAsync("scan", "--input-list", Write("list.txt", At("Box") + "\n"), "--keep-going")).stdout);
        Assert.Equal(2, seen.GetProperty("messages").GetInt32());
        Directory.Delete(At($"Box/{before}"), true);
        Write($"Box/{after}/1.eml", Mail("one"));
        var run = await Convert(new { outputs = new[] { Group("A", Scanned(At("Box"), "maildir", seen)) } });
        Assert.Equal(4, run.Exit);
        Assert.Contains("source-lost-mail=unavailable", Issues(run.Last));
    }

    [Theory]
    [InlineData(true, false, 0)]        // only the deleted mail is gone, and nobody wanted it
    [InlineData(false, false, 4)]
    [InlineData(true, true, 4)]         // the other one is gone
    public async Task CompactedAfterTheScan_CountsWhatWasAskedFor(bool withoutDeleted, bool lost, int exit)
    {
        string deleted = Box("Deleted", "two") is var file ? File.ReadAllText(file).Replace("From: ", "X-Mozilla-Status: 0008\r\nFrom: ") : "";
        string live = File.ReadAllText(Box("Inbox", "one"));
        File.AppendAllText(At("Inbox"), deleted);
        JsonElement seen = First((await RunCliAsync("scan", "--input", At("Inbox"))).stdout);
        File.WriteAllText(At("Inbox"), lost ? deleted : live);
        var run = await Convert(new { dropExpunged = withoutDeleted, outputs = new[] { Group("A", Scanned(At("Inbox"), "mbox", seen)) } });
        Assert.Equal(exit, run.Exit);
        Assert.Equal(exit == 4, Issues(run.Last).Contains("source-lost-mail=unavailable"));
    }

    [Theory]
    [InlineData("Receipts.docx")]
    [InlineData("Receipts.pdf")]
    [InlineData("Old.pst")]
    public async Task LockedMailWithTheNameOfADocument_IsSaid(string name)
    {
        if (!OperatingSystem.IsWindows()) return;
        Box("X/Inbox", "one"); Write("X/msgFilterRules.dat", "version=9"); Box("X/" + name, "two");
        Write("p/prefs.js", Server(1, "../X"));
        using (new FileStream(At("X/" + name), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            JsonElement found = await Discover();
            Assert.Contains("place-file-unreadable", Warnings(found));
            Assert.DoesNotContain(name, found.ToString());
        }
        Assert.Contains(Names(await Discover()), n => n.EndsWith(name));
    }

    [Fact]
    public async Task DocumentThatIsOpenInWord_IsNoReasonToDoubt()
    {
        if (!OperatingSystem.IsWindows()) return;
        Box("X/Inbox", "one"); Write("X/Letter.docx", "private"); Write("X/~$Letter.docx", "me");
        Write("p/prefs.js", Server(1, "../X"));
        using var open = new FileStream(At("X/Letter.docx"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        using var owner = new FileStream(At("X/~$Letter.docx"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Empty(Warnings(await Discover()));
    }

    [Fact]
    public async Task StoreWithSettingsForAnotherPlace_HasAllMail()
    {
        Box("Mail/a/Inbox", "one"); Box("Mail/b/Inbox", "two"); Box("Y/Inbox", "three");
        Write("Mail/prefs.js", Server(1, "Mail/a") + Server(2, "../Y"));
        Assert.Equal(["Y/Inbox", "a/Inbox", "b/Inbox"], Names(await DiscoverIn("Mail")).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("Mail")]
    [InlineData("Normal")]
    public async Task ProfileWithEmptyFolders_IsNotReplacedByABackupInIt(string profile)
    {
        Write(profile + "/Mail/a/Inbox", ""); Box(profile + "/Backup/Inbox", "old");
        Write(profile + "/prefs.js", Server(1, "Mail/a"));
        JsonElement found = await DiscoverIn(profile);
        Assert.Equal(["a/Inbox"], Names(found));
        Assert.Equal("u1@example.com", found.GetProperty("accounts")[0].GetProperty("email").GetString());
    }

    private const string Added = "user_pref(\"mail.accountmanager.appendaccounts\", \"account2\");\n";

    [Theory]
    [InlineData("", 2)]
    [InlineData("user_pref(\"mailnews.append_preconfig_accounts.version\", 1);\n", 2)]
    [InlineData("user_pref(\"mailnews.append_preconfig_accounts.version\", 2);\n", 1)]       // Thunderbird took them over once, and the user removed one since
    public async Task AccountsOfAnAdministrator_CountUntilThunderbirdTookThemOver(string version, int accounts)
    {
        Box("X/Inbox", "one"); Box("Y/Inbox", "two");
        Write("p/prefs.js", Server(1, "../X") + Server(2, "../Y") + Account(1) + Account(2) + OnlyTheFirst + Added + version);
        JsonElement found = await Discover();
        Assert.Equal(accounts, found.GetProperty("accounts").GetArrayLength());
        Assert.Equal(accounts == 1, Warnings(found).Contains("removed-account-folder"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("account9")]
    public async Task ListWithoutAKnownAccount_BringsNoOldOneBack(string list)
    {
        Box("X/Inbox", "one"); Box("Y/Inbox", "two");
        Write("p/prefs.js", Server(1, "../X") + Server(2, "../Y") + Account(1) + Account(2) + $"user_pref(\"mail.accountmanager.accounts\", \"{list}\");\n");
        JsonElement found = await Discover();
        Assert.Empty(found.GetProperty("sources").EnumerateArray());
        Assert.Equal(["removed-account-folder", "removed-account-folder"], Warnings(found).Where(w => w != "settings-damaged"));
        Assert.Equal(list.Length > 0, Warnings(found).Contains("settings-damaged"));      // it can be one of the two
        var run = await RunCliAsync("convert", "--profile", At("p"), "--output", At("out"));
        Assert.Equal(1, run.exit);
        Assert.Contains("choose that folder itself", run.stderr);
        Assert.Contains(At("X"), run.stderr);
    }

    [Fact]
    public async Task CalendarFile_BelongsToNoAccount_WhateverItsFolderIsCalled()
    {
        Box("X/Inbox", "one");
        string ics = Write("u1@example.com/family.ics", "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:a\r\nSUMMARY:x\r\nDTSTART:20270310T090000Z\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n");
        Write("p/prefs.js", Server(1, "../X") + "user_pref(\"calendar.registry.c1.name\", \"Family\");\nuser_pref(\"calendar.registry.c1.type\", \"ics\");\n"
            + $"user_pref(\"calendar.registry.c1.uri\", \"{new Uri(ics).AbsoluteUri}\");\n");
        JsonElement calendar = Assert.Single((await Discover()).GetProperty("calendars").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, calendar.GetProperty("accountId").ValueKind);
    }

    [Theory]
    [InlineData("Archive", "Archive-1", "Archive-part1", "Archive-part")]
    [InlineData("archive-PART", "Archive", "ARCHIVE-1", "Archive-part2")]
    public async Task PartsOfTwoPsts_NeverHaveOneName(params string[] names)
    {
        object Limited(string name) => new { name, folderMapping = "mirror", maxSizeMB = 1, sources = new[] { new { type = "mbox",
            path = name.EndsWith("Archive", StringComparison.OrdinalIgnoreCase) || name.EndsWith("part", StringComparison.OrdinalIgnoreCase) ? Large("f-" + name) : Box("f-" + name, "x") } } };
        var run = await Convert(new { outputs = names.Select(Limited).ToArray() });
        Assert.Equal(0, run.Exit);
        Assert.Equal(run.Last.GetProperty("outputs").GetArrayLength(), Directory.GetFiles(At("out"), "*.pst").Length);
    }

    [Fact]
    public async Task EmptyFilesAndFoldersOfOthers_AreNotNamed_AndNotCounted()
    {
        Box("X/Inbox", "one"); Write("X/msgFilterRules.dat", "version=9"); Write("X/Sent", ""); Box("X/Work.sbd/Sub", "two"); Write("X/Work", "");
        foreach (string file in new[] { "Payroll", "Private.keynote", "Salary.txt", "Secret.sbd/Bonus" }) Write("X/" + file, "");
        Write("X/Project/cur/Budget.txt", "From: a@example.org\r\nSubject: note\r\n\r\nprivate\r\n");
        Write("p/prefs.js", Server(1, "../X"));
        JsonElement found = await Discover();
        Assert.Equal(["X/Inbox", "X/Sent", "X/Work", "X/Work/Sub"], Names(found));
        var run = await ConvertProfile();
        string all = found + run.Text + File.ReadAllText(At("out/conversion-report.json"));
        foreach (string name in new[] { "Payroll", "keynote", "Salary", "Bonus", "Project", "Budget" }) Assert.DoesNotContain(name, all);
        Assert.DoesNotMatch(@"\d+ other files", all);
        Assert.Equal((0, 2), (run.Exit, run.Last.GetProperty("converted").GetInt32()));
    }

    [Theory]
    [InlineData("1700000000.M1P1Q1.host.eml")]
    [InlineData("1700000000.M1P1Q1.host:2,S")]
    public async Task FolderWithTheMailFilesOfAProgram_IsStillRead(string file)
    {
        if (OperatingSystem.IsWindows() && file.Contains(':')) file = file.Replace(':', '!');
        Box("X/Inbox", "one"); Write("X/Old/cur/" + file, Mail("two"));
        Write("p/prefs.js", Server(1, "../X"));
        Assert.Contains("X/Old", Names(await Discover()));
    }

    [Theory]
    [InlineData("p/out")]
    [InlineData("X/out")]
    [InlineData("X")]
    public async Task ResultInsideTheChosenProfileOrItsMovedMail_IsRefused(string place)
    {
        Box("X/Inbox", "one");
        Write("p/prefs.js", Server(1, "../X"));
        string[] before = Directory.GetFileSystemEntries(_dir, "*", SearchOption.AllDirectories);
        var run = Read(await RunCliAsync("convert", "--profile", At("p"), "--output", At(place)));
        Assert.Equal(1, run.Item1);
        Assert.Contains("Choose a folder outside it", run.Item2);
        Assert.Equal(before, Directory.GetFileSystemEntries(_dir, "*", SearchOption.AllDirectories));
        // The app sends a config.
        var app = await Convert(new { profilePath = At("p"), outputs = new[] { Group("A", new { path = At("X/Inbox"), type = "mbox" }) } }, place);
        Assert.Equal(1, app.Exit);
    }

    [Fact]
    public async Task ResultInAProfileWithoutMailOfItsOwn_IsRefused_ByEveryCommand()
    {
        Box("X/Inbox", "one");
        Write("p/prefs.js", Server(1, "../X"));
        Assert.Equal(0, (await ConvertProfile()).Exit);
        Assert.Contains("outside it", (await RunCliAsync("export", "--input", At("out/p.pst"), "--output", At("p/back"))).stderr);
        Assert.Contains("outside it", (await RunCliAsync("clean-copy", "--input", At("out/p.pst"), "--output", At("p/clean.pst"))).stderr);
    }

    [Fact]
    public async Task ProjectWithSettingsOfItsOwn_IsNoProfile()
    {
        Write("Project/prefs.js", "// unrelated"); Directory.CreateDirectory(At("Project/Mail"));
        var run = await Convert(new { outputs = new[] { Group("A", new { path = Box("Inbox", "one"), type = "mbox" }) } }, "Project/out");
        Assert.Equal(0, run.Exit);
    }

    [Fact]
    public async Task AccountRemovedAfterTheChoice_IsNotOfferedAgain()
    {
        Box("X/Inbox", "one"); Box("Y/Inbox", "two");
        Write("p/prefs.js", Server(1, "../X") + Server(2, "../Y") + Account(1) + OnlyTheFirst);
        object With(params string[] boxes) => new { profilePath = At("p"), outputs = new[] { Group("A", boxes.Select(b => (object)new { path = At(b), type = "mbox", targetFolderPath = new[] { b[..1], "Inbox" } }).ToArray()) } };
        Assert.DoesNotContain("profile-removed-account-folder=notice", Issues((await Convert(With("X/Inbox", "Y/Inbox"))).Last));
        Assert.Contains("profile-removed-account-folder=notice", Issues((await Convert(With("X/Inbox"), "out2")).Last));
    }

    [Fact]
    public async Task A_folder_with_only_the_tags_of_a_profile_can_hold_the_result()
    {
        Write("p/prefs.js", "user_pref(\"mailnews.tags.$label1.tag\", \"Work\");\n");
        var config = new { profilePath = At("p"), outputs = new[] { new { name = "A", folderMapping = "mirror", sources = new[] { new { path = Box("p/box.mbox", "a"), type = "mbox" } } } } };
        Assert.Equal(0, (await Convert(config, "p/out")).Exit);
        Write("p/prefs.js", OnlyTheFirst + Account(1) + Server(1, "../far"));
        var refused = await Convert(config, "p/out2");
        Assert.Equal(1, refused.Exit);
        Assert.Contains("is inside", refused.Text);
        var same = await Convert(config, "p");
        Assert.Equal(1, same.Exit);
        Assert.DoesNotContain("is inside", same.Text);
        Assert.Contains("Thunderbird keeps mail in", same.Text);
    }

    // The folder of a mail server that is still there after its account was removed. Thunderbird leaves it, and forgets the account.
    private void WithAnOldFolder(string settings, int listed, bool opened = true)
    {
        Box("p/Mail/pop.example.com/Inbox", "one");
        Write("p/ImapMail/imap.example.com/INBOX.msf", global::Mail2Pst.TestSupport.FolderStateProfiles.Index(listed, opened: opened));
        Write("p/prefs.js", settings);
    }
    private static string InStore(int n, string type, string place) => Server(n, place).Replace("pop3", type) + Account(n);
    private static readonly string One = InStore(1, "pop3", "Mail/pop.example.com");

    private async Task<(int Exit, Dictionary<string, (string Origin, int Count)> Issues)> Whole(bool app)
    {
        (int Exit, string Text, JsonElement Last) run;
        if (app)
        {
            var found = await Discover();
            run = await Convert(new { profilePath = At("p"), outputs = new[] { new { name = "A", folderMapping = "mirror", sources = found.GetProperty("sources").EnumerateArray().Select(x =>
                new { path = x.GetProperty("path").GetString(), type = x.GetProperty("type").GetString(), msfPath = x.GetProperty("msfPath").GetString(), targetFolderPath = x.GetProperty("targetFolderPath").EnumerateArray().Select(n => n.GetString()).ToArray() }).ToArray() } } });
        }
        else run = Read(await RunCliAsync("convert", "--profile", At("p"), "--output", At("out")));
        return (run.Exit, run.Last.GetProperty("issues").EnumerateArray().ToDictionary(x => x.GetProperty("code").GetString()!, x => (x.GetProperty("origin").GetString()!, x.GetProperty("count").GetInt32())));
    }

    [Theory]
    [InlineData(false, 0, false, "removed-account-folder-not-here", 1)]
    [InlineData(true, 0, false, "removed-account-folder-not-here", 1)]
    [InlineData(false, 3, true, "removed-account-mail-not-here", 3)]
    [InlineData(true, 3, true, "removed-account-mail-not-here", 3)]
    public async Task OldFolderOfARemovedAccount_WithoutMail_IsOnlyANote(bool app, int listed, bool opened, string code, int count)
    {
        WithAnOldFolder(OnlyTheFirst + One, listed, opened);
        var run = await Whole(app);
        Assert.Equal((0, ("notice", count)), (run.Exit, run.Issues[code]));
        Assert.DoesNotContain("folder-not-opened", run.Issues.Keys);
        Assert.DoesNotContain("mail-not-on-this-computer", run.Issues.Keys);
        string report = File.ReadAllText(At("out/conversion-report.txt"));
        Assert.Contains(At("p/ImapMail/imap.example.com"), report);
        Assert.DoesNotContain("Synchronization", report);
        Assert.True((await Discover()).GetProperty("sources").EnumerateArray().Single(x => x.GetProperty("type").GetString() == "index").GetProperty("removedAccount").GetBoolean());
    }

    /// <summary>Without the file nothing is known to be wrong. An empty one lost what it said.</summary>
    [Theory]
    [InlineData(false, null, 0, "profile-settings-missing", "notice")]
    [InlineData(true, null, 0, "profile-settings-missing", "notice")]
    [InlineData(false, "", 4, "profile-settings-damaged", "unavailable")]
    [InlineData(true, "", 4, "profile-settings-damaged", "unavailable")]
    public async Task MailInAProfileWithoutSettings_IsConverted_AndTheReportSaysSo(bool app, string? settings, int exit, string code, string origin)
    {
        Box("p/Mail/Local Folders/Inbox", "one");
        if (settings is not null) Write("p/prefs.js", settings);
        var run = await Whole(app);
        Assert.Equal((exit, (origin, 1)), (run.Exit, run.Issues[code]));
    }

    [Fact]
    public async Task OldFolder_WhoseSettingsAreStillThere_IsOnlyANote()
    {
        WithAnOldFolder(OnlyTheFirst + One + InStore(2, "imap", "ImapMail/imap.example.com"), 3);
        Assert.Equal(0, (await Whole(false)).Exit);
    }

    [Theory]
    [InlineData("in use")]
    [InlineData("in use, other capitals")]
    [InlineData("in use by an account of another name")]
    [InlineData("damaged mail file")]
    [InlineData("no list")]
    [InlineData("list without accounts")]
    [InlineData("damaged settings")]
    [InlineData("damaged line of the account")]
    [InlineData("account without settings")]
    [InlineData("account without a place")]
    [InlineData("no settings")]
    [InlineData("local folder")]
    public async Task OldFolder_WhereMailCanBeMissing_IsStillReported(string why)
    {
        const string both = "user_pref(\"mail.accountmanager.accounts\", \"account1,account2\");\n";
        WithAnOldFolder(why switch
        {
            "in use" => both + One + InStore(2, "imap", "ImapMail/imap.example.com"),
            "in use, other capitals" => both + One + InStore(2, "imap", "imapmail/IMAP.example.com"),
            "in use by an account of another name" => both + One + InStore(2, "owl", "ImapMail/imap.example.com"),
            "no list" => One,
            "list without accounts" => "user_pref(\"mail.accountmanager.accounts\", \"\");\n" + One,
            "damaged settings" => OnlyTheFirst + One + "user_pref(\"mail.server.server2.direc",
            "damaged line of the account" => both + One + InStore(2, "imap", "ImapMail/imap.example.com").Replace("user_pref(\"mail.account.", "user_pref(mail.account."),
            "account without settings" => both + One,
            "account without a place" => both + One + Account(2) + "user_pref(\"mail.server.server2.type\", \"imap\");\n",
            _ => OnlyTheFirst + One,
        }, 3);
        if (why == "no settings") File.Delete(At("p/prefs.js"));
        if (why == "damaged mail file") Write("p/ImapMail/imap.example.com/Archive", "\0\0\0 no mail");
        if (why == "local folder") { Directory.CreateDirectory(At("p/Mail/old.example.com")); File.Move(At("p/ImapMail/imap.example.com/INBOX.msf"), At("p/Mail/old.example.com/Inbox.msf")); }
        var run = await Whole(false);
        Assert.Equal(4, run.Exit);
        if (why != "damaged mail file") Assert.Contains("mail-not-on-this-computer", run.Issues.Keys);
    }

    private void Link(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(At(link), At(target)); return; }
        using var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd", ["/c", "mklink", "/J", At(link), At(target)]) { RedirectStandardOutput = true })!;
        made.WaitForExit();
        Assert.Equal(0, made.ExitCode);
    }

    /// <summary>The settings have both forms of the place. The relative one counts from where the profile really is.</summary>
    [Theory]
    [InlineData("link", "far")]
    [InlineData("link", "wrong")]
    [InlineData("copy", "far")]
    [InlineData("copy", "both")]
    public async Task MovedMail_OfAProfileAtAnotherDepth_IsFound(string how, string mail)
    {
        Box("deep/er/p/Mail/Local Folders/Work", "here");
        Box("deep/X/Inbox", "moved");
        Write("deep/er/p/prefs.js", OnlyTheFirst + InStore(1, "pop3", "../../X") + $"user_pref(\"mail.server.server1.directory\", \"{At("deep/X").Replace("\\", "\\\\")}\");\n");
        // "a/p" and "../../X" lead to this one. Thunderbird uses it for a copy, and the link has nothing to do with it.
        if (mail is "wrong" or "both") Box("X/Inbox", "other");
        Directory.CreateDirectory(At("a"));
        if (how == "link") Link("a/p", "deep/er/p");
        else { Directory.CreateDirectory(At("a/p/Mail/Local Folders")); File.Copy(At("deep/er/p/prefs.js"), At("a/p/prefs.js")); File.Copy(At("deep/er/p/Mail/Local Folders/Work"), At("a/p/Mail/Local Folders/Work")); }
        var found = await DiscoverIn("a/p");
        string expected = mail == "both" ? At("X/Inbox") : At("deep/X/Inbox");
        // On a Mac the folder for temporary files is behind a link.
        string Real(string path) => Mail2Pst.Core.Discovery.Links.Physical(Path.GetFullPath(path), []);
        Assert.Contains(found.GetProperty("sources").EnumerateArray(), x => string.Equals(Real(x.GetProperty("path").GetString()!), Real(expected), StringComparison.OrdinalIgnoreCase));
        Assert.Empty(found.GetProperty("accountNotes").EnumerateArray());
        Assert.Equal(0, Read(await RunCliAsync("convert", "--profile", At("a/p"), "--output", At("out"))).Item1);
        if (how == "link") Directory.Delete(At("a/p"));
    }

    [Fact]
    public async Task MovedMail_ThatIsNowhere_IsStillReported()
    {
        Box("p/Mail/Local Folders/Work", "here");
        Write("p/prefs.js", OnlyTheFirst + InStore(1, "pop3", "../X") + $"user_pref(\"mail.server.server1.directory\", \"{At("gone").Replace("\\", "\\\\")}\");\n");
        Assert.Equal(4, Read(await RunCliAsync("convert", "--profile", At("p"), "--output", At("out"))).Item1);
    }

    /// <summary>Windows keeps hidden links such as "My Music" in the documents. A link of the user can lead to mail on a drive that is not connected.</summary>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 4)]
    public async Task DeadLinkBesideMovedMail_CountsUnlessWindowsMadeIt(bool ofWindows, int exit)
    {
        if (!OperatingSystem.IsWindows()) return;
        Box("Docs/Inbox", "one");
        Write("Docs/msgFilterRules.dat", "");
        Directory.CreateDirectory(At("away"));
        Link("Docs/My Music", "away");
        Directory.Delete(At("away"));
        if (ofWindows) File.SetAttributes(At("Docs/My Music"), File.GetAttributes(At("Docs/My Music")) | FileAttributes.Hidden | FileAttributes.System);
        Write("p/prefs.js", OnlyTheFirst + InStore(1, "pop3", "../Docs"));
        var run = Read(await RunCliAsync("convert", "--profile", At("p"), "--output", At("out")));
        Directory.Delete(At("Docs/My Music"));
        Assert.Equal((exit, !ofWindows), (run.Item1, Issues(run.Item3).Contains("profile-symlink-skipped=unavailable")));
    }

    // With the domain that the index of these tests has.
    private void Listed(string folder, string id) { string box = Box("p/ImapMail/imap.example.com/" + folder, id); File.WriteAllText(box, File.ReadAllText(box).Replace($"<{id}@example.org>", $"<{id}@example.com>")); }

    /// <summary>The rest was never downloaded, and nobody can download it now.</summary>
    [Theory]
    [InlineData("another folder", false)]
    [InlineData("another folder", true)]
    [InlineData("the same folder", false)]
    [InlineData("the same folder", true)]
    [InlineData("a folder never opened", false)]
    [InlineData("a folder never opened", true)]
    public async Task OldFolderOfARemovedAccount_WithSomeMail_IsConverted_WithANote(string missing, bool app)
    {
        WithAnOldFolder(OnlyTheFirst + One, missing == "a folder never opened" ? 0 : 3, missing != "a folder never opened");
        Listed(missing == "the same folder" ? "INBOX" : "Archive", missing == "the same folder" ? "m1" : "old1");
        if (missing != "the same folder") Write("p/ImapMail/imap.example.com/Archive.msf", global::Mail2Pst.TestSupport.FolderStateProfiles.Index(1, offline: 1, id: "old"));
        var run = await Whole(app);
        Assert.Equal(0, run.Exit);
        Assert.Equal("notice", run.Issues[missing == "a folder never opened" ? "removed-account-folder-not-here" : "removed-account-mail-not-here"].Origin);
        Assert.Contains(At("p/ImapMail/imap.example.com"), File.ReadAllText(At("out/conversion-report.txt")));
    }

    /// <summary>The index says that this mail was here once. Then it was lost, and not left on the server.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OldFolderOfARemovedAccount_ThatLostItsMail_IsStillReported(bool sameFolder)
    {
        WithAnOldFolder(OnlyTheFirst + One, 0);
        Write("p/ImapMail/imap.example.com/INBOX.msf", global::Mail2Pst.TestSupport.FolderStateProfiles.Index(3, offline: 3));
        Listed(sameFolder ? "INBOX" : "Archive", "m1");
        var run = await Whole(false);
        Assert.Equal((4, "unavailable"), (run.Exit, run.Issues["mail-not-on-this-computer"].Origin));
    }

    private const string Zip = "PK\u0003\u0004\u0014\0\0\0rest";

    [Theory]
    [InlineData("backup.zip", Zip, false)]
    [InlineData("backup.zip", Zip, true)]
    [InlineData("Offer.PDF", "%PDF-1.7\nrest", false)]
    [InlineData("notes.txt", "Call Bo on Monday.\r\nBuy milk.\r\n", false)]
    [InlineData("notes.txt", "Call Bo on Monday.\r\nBuy milk.\r\n", true)]
    [InlineData("list.csv", "a;b\r\n1;2\r\n", false)]
    public async Task FileOfTheUserBesideTheMail_IsOnlyANote(string name, string text, bool app)
    {
        foreach (bool index in new[] { false, true })
            foreach (string folder in new[] { "Mail/pop.example.com/", "Mail/" })
            {
                foreach (string old in new[] { "p", "out" }) if (Directory.Exists(At(old))) Directory.Delete(At(old), true);
                Box("p/Mail/pop.example.com/Inbox", "one");
                Write("p/prefs.js", OnlyTheFirst + One);
                Write("p/" + folder + name, text);
                // Thunderbird takes the file for a folder, and writes an index for it.
                if (index && folder != "Mail/") Write("p/" + folder + name + ".msf", global::Mail2Pst.TestSupport.FolderStateProfiles.Index(0, flags: 4));
                var run = await Whole(app);
                Assert.Equal((0, ("notice", 1)), (run.Exit, run.Issues["profile-foreign-file"]));
                Assert.Single((await Discover()).GetProperty("sources").EnumerateArray());
            }
    }

    [Theory]
    [InlineData("backup.zip", "\0\0\0\0damaged", null)]                  // the ending proves nothing
    [InlineData("backup", Zip, null)]
    [InlineData("notes.txt", "x\r\nFrom - Tue Dec 23 10:00:00 2026\r\nSubject: a\r\n\r\nb\r\n", null)]
    [InlineData("notes.txt", "ect: a\r\nMessage-ID: <a@example.org>\r\n\r\nb\r\n", null)]
    [InlineData("notes.txt", "text\0\0\0", null)]
    [InlineData("notes.txt", "The end of a mail.\r\n", 2)]                  // Thunderbird lists mail in it
    [InlineData("backup.zip", Zip, 2)]
    [InlineData("Archive", "The end of a mail.\r\n", null)]
    public async Task FileThatCanBeDamagedMail_IsStillReported(string name, string text, int? listed)
    {
        Box("p/Mail/pop.example.com/Inbox", "one");
        Write("p/prefs.js", OnlyTheFirst + One);
        Write("p/Mail/pop.example.com/" + name, text);
        if (listed is { } mails) Write("p/Mail/pop.example.com/" + name + ".msf", global::Mail2Pst.TestSupport.FolderStateProfiles.Index(mails));
        var run = await Whole(false);
        Assert.Equal(4, run.Exit);
        Assert.Contains("profile-not-mbox", run.Issues.Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LooseFileBesideTheAccounts_IsNamedByTheAppToo(bool app)
    {
        Box("p/Mail/pop.example.com/Inbox", "one");
        Write("p/prefs.js", OnlyTheFirst + One);
        Box("p/Mail/Old", "lost");
        Assert.Contains("profile-unexpected-file-in-store-root", (await Whole(app)).Issues.Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalFolderThatListsNoMail_WithoutItsFile_IsOnlyANote(bool app)
    {
        Box("p/Mail/pop.example.com/Inbox", "one");
        Write("p/prefs.js", OnlyTheFirst + One);
        Write("p/Mail/pop.example.com/Old.msf", global::Mail2Pst.TestSupport.FolderStateProfiles.Index(0));
        var run = await Whole(app);
        Assert.Equal((0, ("notice", 1)), (run.Exit, run.Issues["empty-folder-file-missing"]));
    }

    [Theory]
    [InlineData("cut off")]
    [InlineData("another number")]
    public async Task LocalFolderWithoutItsFile_IsStillReported_WhenItsIndexIsNotClear(string how)
    {
        Box("p/Mail/pop.example.com/Inbox", "one");
        Write("p/prefs.js", OnlyTheFirst + One);
        string index = global::Mail2Pst.TestSupport.FolderStateProfiles.Index(0);
        Write("p/Mail/pop.example.com/Old.msf", how == "cut off" ? index[..60] : index.Replace("(^8A=0)", "(^8A=5)"));
        var run = await Whole(false);
        Assert.Equal((4, "converter"), (run.Exit, run.Issues["profile-orphan-msf"].Origin));
    }

    private static string Online(string id, string name) => $"user_pref(\"calendar.registry.{id}.type\", \"caldav\");\nuser_pref(\"calendar.registry.{id}.uri\", \"https://cal.example.com/{id}\");\nuser_pref(\"calendar.registry.{id}.name\", \"{name}\");\n";

    /// <summary>Thunderbird shows the calendar, so the result must not pass for a complete one. It is no fault of the run either.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CalendarThatIsOnlyOnline_IsAKnownLimitation(bool app)
    {
        Box("p/Mail/pop.example.com/Inbox", "one");
        Write("p/prefs.js", OnlyTheFirst + One + Online("aaaa", "Secret work") + Online("bbbb", "Holidays"));
        var run = await Whole(app);
        Assert.Equal((0, ("destination", 2)), (run.Exit, run.Issues["profile-calendar-not-in-profile"]));
        Assert.DoesNotContain("Secret", File.ReadAllText(At("out/conversion-report.txt")) + File.ReadAllText(At("out/conversion-report.json")));
        var warnings = (await Discover()).GetProperty("warnings").EnumerateArray().Where(w => w.GetProperty("code").GetString() == "calendar-not-in-profile").ToList();
        Assert.Equal(["Holidays", "Secret work"], warnings.Select(w => w.GetProperty("segment").GetString()).Order(StringComparer.Ordinal));
        Assert.All(warnings, w => Assert.DoesNotContain("aaaa", w.GetProperty("message").GetString()));
    }

    /// <summary>A calendar in a file is nowhere else. Its file is gone, or on a drive that is not connected.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CalendarWhoseFileIsNotThere_MakesTheResultPartial(bool app)
    {
        Box("p/Mail/pop.example.com/Inbox", "one");
        Write("p/prefs.js", OnlyTheFirst + One + Online("aaaa", "Secret work").Replace("caldav", "ics").Replace("https://cal.example.com/aaaa", "file:///C:/no/such/folder/secret.ics"));
        var run = await Whole(app);
        Assert.Equal((4, ("unavailable", 1)), (run.Exit, run.Issues["profile-calendar-file-not-read"]));
        Assert.DoesNotContain("ecret", File.ReadAllText(At("out/conversion-report.txt")) + File.ReadAllText(At("out/conversion-report.json")));
    }

    [Fact]
    public async Task CalendarThatIsOnlyOnline_IsNotNamed_WhenCalendarsAreLeftOut()
    {
        Box("p/Mail/pop.example.com/Inbox", "one");
        Write("p/prefs.js", OnlyTheFirst + One + Online("aaaa", "Work"));
        var run = Read(await RunCliAsync("convert", "--profile", At("p"), "--output", At("out"), "--no-appointments", "--no-tasks"));
        Assert.DoesNotContain("calendar", string.Join(" ", Issues(run.Item3)));
    }

    /// <summary>Somebody can choose the folder with the mail in place of the profile above it, which has the names of the tags.</summary>
    [Theory]
    [InlineData("p")]
    [InlineData("p/Mail")]
    public async Task TagsHaveTheirNames_WhenTheFolderWithTheMailIsChosen(string chosen)
    {
        File.WriteAllText(Box("p/Mail/pop.example.com/Inbox", "one"), File.ReadAllText(At("p/Mail/pop.example.com/Inbox")).Replace("Subject:", "X-Mozilla-Keys: proj\r\nSubject:"));
        Write("p/prefs.js", OnlyTheFirst + One + "user_pref(\"mailnews.tags.proj.tag\", \"Project X\");\nuser_pref(\"mailnews.tags.proj.color\", \"#FF0000\");\n");
        var run = Read(await RunCliAsync("convert", "--profile", At(chosen), "--output", At("out")));
        Assert.Equal((0, ""), (run.Item1, string.Join(" ", Issues(run.Item3).Where(x => x.StartsWith("category-name")))));
    }

    [Fact]
    public async Task TwoOldFoldersOfOneServer_HaveANoteEach()
    {
        foreach (string n in new[] { "", "-2" }) Box("p/Mail/mx.example.com" + n + "/Inbox", "old" + n);
        Box("X/Inbox", "a"); Box("Y/Inbox", "b");
        Write("p/prefs.js", "user_pref(\"mail.accountmanager.accounts\", \"account1,account2\");\n" + InStore(1, "pop3", "../X") + InStore(2, "pop3", "../Y"));
        var notes = (await Discover()).GetProperty("accountNotes").EnumerateArray().ToList();
        Assert.Equal([At("p/Mail/mx.example.com"), At("p/Mail/mx.example.com-2")], notes.Select(n => n.GetProperty("accountId").GetString()).Order(StringComparer.Ordinal));
    }
}
