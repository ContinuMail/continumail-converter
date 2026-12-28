// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Parsing;
using Xunit;
using static Mail2Pst.Core.Tests.Cli.ExportCommandE2ETests;

namespace Mail2Pst.Core.Tests.Cli;

/// <summary>A mailbox file that does not begin with a mail, but has mail further on.</summary>
public sealed class DamagedMailboxStartTests : IDisposable
{
    private const string Damaged = "mailbox-start-damaged";
    private readonly string _dir = Directory.CreateTempSubdirectory("cm-start-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static string Mail(int i, string? first = null, string text = "") =>
        (first ?? $"From - Tue Mar 05 10:59:0{i} 2024\r\n") + $"X-Mozilla-Status: 0001\r\nFrom: Anna <anna@example.com>\r\nTo: Bo <bo@example.org>\r\nSubject: Mail {i}\r\n" +
        $"Date: Tue, 05 Mar 2024 10:59:0{i} +0100\r\nMessage-ID: <m{i}@example.com>\r\n\r\nText {i}\r\n{text}\r\n";

    private static string Rest => Mail(2) + Mail(3);

    /// <summary>The file, how many of its mails are whole, and whether something in it is lost.</summary>
    private static (string File, int Whole, bool Lost) Case(string name) => name switch
    {
        "damaged-word" => (Mail(1, "Fro# - Tue Mar 05 10:59:01 2024\r\n") + Rest, 3, false),
        "missing-line" => (Mail(1, "") + Rest, 3, false),
        "junk-before" => ("\u0001\u0002garbage\r\n" + Mail(1) + Rest, 3, true),
        "junk-and-empty-line" => ("garbage\r\n\r\n" + Mail(1) + Rest, 3, true),
        "zeros-before" => (new string('\0', 4096) + Mail(1) + Rest, 3, true),
        "rest-of-a-text" => ("rest of a text\r\n\r\n" + Rest, 2, true),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    private string Write(string relative, string content)
    {
        string path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, Encoding.Latin1);
        return path;
    }

    private async Task<(int Exit, string Outcome, int Converted, string[] Issues)> Convert(params string[] arguments)
    {
        var run = await RunCliAsync(["convert", .. arguments, "--output", Path.Combine(_dir, "out-" + Guid.NewGuid().ToString("N"))]);
        JsonElement last = JsonDocument.Parse(run.stdout.Trim().Split('\n')[^1]).RootElement;
        return (run.exit, last.GetProperty("outcome").GetString()!, last.GetProperty("converted").GetInt32(),
            [.. last.GetProperty("issues").EnumerateArray().Select(i => i.GetProperty("code").GetString()!)]);
    }

    [Theory]
    [InlineData("damaged-word")]
    [InlineData("missing-line")]
    [InlineData("junk-before")]
    [InlineData("junk-and-empty-line")]
    [InlineData("zeros-before")]
    [InlineData("rest-of-a-text")]
    public async Task TheOtherMailsAreConverted_AndTheDamageIsReported(string name)
    {
        var (file, whole, lost) = Case(name);
        string path = Write("p/Mail/Local Folders/Archive", file);
        string config = Write("c.json", JsonSerializer.Serialize(new { outputs = new[] { new { name = "x", sources = new[] { new { type = "mbox", path, targetFolderPath = new[] { "Archive" } } } } } }));
        foreach (var run in new[] { await Convert("--profile", Path.Combine(_dir, "p")), await Convert("--config", config) })
        {
            Assert.Equal(whole, run.Converted);
            Assert.Contains(Damaged, run.Issues);
            Assert.DoesNotContain("profile-not-mbox", run.Issues);
            Assert.NotEqual("complete", run.Outcome);
            if (lost) Assert.Equal((4, "incomplete"), (run.Exit, run.Outcome));
        }
    }

    // The name looks like a file of Thunderbird's own, so the whole folder was left out without a word.
    [Theory]
    [InlineData("Backup.dat")]
    [InlineData("Old.sqlite")]
    public async Task AFolderNamedLikeAFileOfThunderbird_IsNotLostInSilence(string name)
    {
        Write("p/Mail/Local Folders/Inbox", Mail(5));
        Write("p/Mail/Local Folders/" + name, Case("damaged-word").File);
        var run = await Convert("--profile", Path.Combine(_dir, "p"));
        Assert.Equal(4, run.Converted);
        Assert.Contains(Damaged, run.Issues);
    }

    [Theory]
    [InlineData("popstate.dat", "# POP3 State File\r\n# This is a generated file!  Do not edit.\r\n\r\n*pop.example.com alice\r\n")]
    [InlineData("msgFilterRules.dat", "version=\"9\"\r\nlogging=\"no\"\r\nname=\"From \"\r\n")]
    [InlineData("other.sqlite", "SQLite format 3\0\r\n\r\nFrom - Tue Mar 05 10:59:01 2024\r\nSubject: a\r\n\r\nx\r\n")]
    [InlineData("other.sqlite-wal", "x\r\n\r\nFrom - Tue Mar 05 10:59:01 2024\r\nSubject: a\r\n\r\nx\r\n")]
    public void FilesOfThunderbird_AreStillNoFolders(string name, string content)
    {
        Write("Mail/Local Folders/Inbox", "");
        if (name.EndsWith("-wal", StringComparison.Ordinal)) Write("Mail/Local Folders/" + name[..^4], "SQLite format 3\0");
        Write("Mail/Local Folders/" + name, content);
        Assert.Equal(["Inbox"], MailProfileDiscovery.Discover(_dir).Sources.Select(s => s.DisplayName));
    }

    // Somebody's document can quote a mail. In a folder that is no profile it is not taken for a mailbox.
    [Theory]
    [InlineData("Notes.txt")]
    [InlineData("Letter.eml")]
    public void ADocumentWithAQuotedMail_IsNoMailbox(string name)
    {
        Write("Inbox", Mail(1));
        Write(name, "See this:\r\n\r\n" + Mail(2));
        Assert.Equal(["Inbox"], MailTreeDiscovery.Discover(_dir).Sources.Select(s => s.DisplayName));
    }

    [Theory]
    [InlineData("just some text\r\n\r\nFrom the call: we agreed\r\nNote: later\r\n")]
    [InlineData("just some text\r\n\r\nFrom - Tue Mar 05 10:59:01 2024\r\nno field here\r\n")]
    [InlineData("just some text\r\n\r\nFrom - Tue Mar 05 10:59:01 2024\r\nOther: no mail has only this\r\n\r\n")]
    public void WithoutACertainMail_TheFileStaysUnread(string content)
    {
        Write("Mail/Local Folders/Strange", content);
        Assert.Equal("not-mbox", Assert.Single(MailProfileDiscovery.Discover(_dir).Sources).Type);
    }

    // Thunderbird shows such a file as a folder. Without a certain mail nothing is converted, but it is named.
    [Theory]
    [InlineData("one-mail")]
    [InlineData("all-marks")]
    [InlineData("zeros")]
    [InlineData("utf-16")]
    [InlineData("cr-only")]
    public async Task AFolderNamedLikeAFileOfThunderbird_IsReportedWhenItCannotBeRead(string damage)
    {
        const string bad = "Fro# - Tue Mar 05 10:59:01 2024\r\n";
        string content = damage switch
        {
            "one-mail" => Mail(1, bad),
            "all-marks" => Mail(1, bad) + Mail(2, bad),
            "zeros" => new string('\0', 5000),
            "utf-16" => "\u00FF\u00FE" + string.Concat((Mail(1) + Mail(2)).Select(c => c + "\0")),
            _ => "ab\ncd\r\r" + (Mail(1) + Mail(2)).Replace("\r\n", "\r"),
        };
        Write("p/Mail/Local Folders/Inbox", Mail(5));
        Write("p/Mail/Local Folders/Backup.dat", content);
        var run = await Convert("--profile", Path.Combine(_dir, "p"));
        Assert.Equal((4, "incomplete", 1), (run.Exit, run.Outcome, run.Converted));
        Assert.Contains("profile-not-mbox", run.Issues);
    }

    [Fact]
    public async Task OutsideAnAccount_SuchAFileIsReportedToo()
    {
        Write("loose/Inbox", Mail(5));
        Write("loose/b.dat", Mail(1, "Fro# - Tue Mar 05 10:59:01 2024\r\n") + Mail(2));
        var run = await Convert("--profile", Path.Combine(_dir, "loose"));
        Assert.Equal((4, "incomplete", 1), (run.Exit, run.Outcome, run.Converted));
        Assert.Contains("profile-not-mbox", run.Issues);
    }

    [Theory]
    [InlineData("popstate-1.dat")]
    [InlineData("rulesbackup-2.dat")]
    [InlineData("virtualFolders.dat")]
    [InlineData("hostinfo.dat")]
    public async Task AFileOfThunderbird_IsNotReported(string name)
    {
        Write("p/Mail/Local Folders/Inbox", Mail(5));
        Write("p/Mail/Local Folders/" + name, "# made by Thunderbird\r\n");
        var run = await Convert("--profile", Path.Combine(_dir, "p"));
        Assert.Equal((0, "complete", 1), (run.Exit, run.Outcome, run.Converted));
    }

    // A document can quote a mail. Taking the quote for a mail would cut the document and make a mail that never was.
    [Theory]
    [InlineData("Letter.eml", "", 4)]
    [InlineData("Notes.txt", "My notes\r\n\r\n", 4)]
    [InlineData("Doc.pdf", "%PDF-1.4\r\nstream\r\n\r\n", 0)]      // its start leaves no doubt
    public async Task ADocumentInAnAccount_IsNotCutAtAQuotedMail(string name, string before, int exit)
    {
        Write("p/Mail/Local Folders/Inbox", Mail(5));
        Write("p/Mail/Local Folders/" + name, before + Mail(1, "", "\r\nSee this:\r\n\r\n" + Mail(8) + "after\r\n"));
        var run = await Convert("--profile", Path.Combine(_dir, "p"));
        Assert.Equal((exit, 1), (run.Exit, run.Converted));
        Assert.Contains(exit == 0 ? "profile-foreign-file" : "profile-not-mbox", run.Issues);
    }

    [Fact]
    public async Task ATextWithoutExtensionOutsideAnAccount_IsNoMailbox()
    {
        Write("loose/Inbox", Mail(5));
        Write("loose/README", "How it looks:\r\n\r\n" + Mail(8) + "end\r\n");
        var run = await Convert("--profile", Path.Combine(_dir, "loose"));
        Assert.Equal((4, "incomplete", 1), (run.Exit, run.Outcome, run.Converted));
    }

    // A dot in the name of a folder makes no document of it.
    [Theory]
    [InlineData("Mails.2019")]
    [InlineData("J. Smith")]
    [InlineData("Old.mbx")]
    public void AFolderWithADotInItsName_IsFound(string name)
    {
        Write("Mail/Local Folders/" + name, Case("damaged-word").File);
        Assert.Equal("mbox", Assert.Single(MailProfileDiscovery.Discover(_dir).Sources).Type);
    }

    // The first certain mark can be a damaged one of Thunderbird. It shows what kind the marks are as well.
    [Fact]
    public void ADamagedMarkOfThunderbird_TellsTheKindToo()
    {
        string file = Mail(1, "Fro# - Tue Mar 05 10:59:01 2024\r\n") + Mail(2, "From - Tue Mxx 05 10:59:02 2024\r\n", "\r\nFrom the call: we agreed\r\nNote: later\r\n") + Mail(3);
        Assert.Equal(3, new MboxParser().CountMessages(Write("Archive", file)));
    }

    [Fact]
    public async Task ManyEmptyLinesBeforeTheFirstMail_AreNoDamage()
    {
        string path = Write("Archive", string.Concat(Enumerable.Repeat("\r\n", 600 * 1024)) + Mail(1) + Rest);
        string config = Write("c.json", JsonSerializer.Serialize(new { outputs = new[] { new { name = "x", sources = new[] { new { type = "mbox", path, targetFolderPath = new[] { "Archive" } } } } } }));
        var run = await Convert("--config", config);
        Assert.Equal((0, "complete", 3), (run.Exit, run.Outcome, run.Converted));
    }

    // The search looked 128 KB ahead at every such line: 2 seconds for each MB.
    [Fact]
    public void ManyMarksWithoutAMail_AreReadOnce()
    {
        string path = Write("Mail/Local Folders/Archive", "xx\r\n" + string.Concat(Enumerable.Repeat("From - Mon Jan  1 00:00:00 2020\n", 20 * 1024 * 1024 / 32)));
        var time = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("not-mbox", Assert.Single(MailProfileDiscovery.Discover(_dir).Sources).Type);
        Assert.True(time.Elapsed < TimeSpan.FromSeconds(12), $"{time.Elapsed} for {new FileInfo(path).Length} bytes");     // it was 36
    }

    // The rule for a whole file counts behind the damage too: the marks are known, so other lines with "From " are text.
    [Fact]
    public void NoBoundaryIsInvented_BehindTheDamage()
    {
        string file = "garbage\r\n\r\n" + Mail(1, text: "\r\nFrom the call: we agreed\r\nNote: later\r\n") + Rest;
        string path = Write("Archive", file);
        var parser = new MboxParser();
        long[] expected = [.. new[] { 1, 2, 3 }.Select(i => (long)file.IndexOf($"From - Tue Mar 05 10:59:0{i}", StringComparison.Ordinal))];
        Assert.Equal([0, .. expected], parser.ScanMessageStartOffsets(path));
        Assert.Equal(4, parser.CountMessages(path));
    }

    [Fact]
    public async Task AWholeMailbox_HasNoSuchNote()
    {
        Write("p/Mail/Local Folders/Archive", Mail(1) + Rest);
        Write("p/prefs.js", "user_pref(\"mail.shell.checkDefaultClient\", false);\n");
        var run = await Convert("--profile", Path.Combine(_dir, "p"));
        Assert.Equal((0, "complete", 3), (run.Exit, run.Outcome, run.Converted));
        Assert.Empty(run.Issues);
    }
}
