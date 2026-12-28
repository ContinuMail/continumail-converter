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
    [InlineData("// copied")]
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
        Assert.Equal(["removed-account-folder", "removed-account-folder"], Warnings(found));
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
}
