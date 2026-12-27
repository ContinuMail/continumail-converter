// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Mail2Pst.TestSupport;
using Xunit;
using static Mail2Pst.Core.Tests.Cli.ExportCommandE2ETests;

namespace Mail2Pst.Core.Tests.Cli;

/// <summary>Who has mail that Thunderbird did not download can keep the rest. It never passes for complete.</summary>
public sealed class PartialConversionE2ETests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cm-part-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private string Profile(string name) => FolderStateProfiles.Write(name, Path.Combine(_dir, "profile"));
    private static (int, int, int) Unavailable(JsonElement e) => e.GetProperty("unavailable") is var u
        ? (u.GetProperty("messages").GetInt32(), u.GetProperty("foldersUnknown").GetInt32(), u.GetProperty("accountsUnknown").GetInt32()) : default;
    private static string[] Strings(JsonElement e, string name) => e.GetProperty(name).EnumerateArray().Select(p => p.GetString()!).ToArray();

    private async Task<(int Exit, JsonElement Last)> Convert(string profile)
    {
        var run = await RunCliAsync("convert", "--profile", profile, "--output", Path.Combine(_dir, "out"));
        return (run.exit, Events(run.stdout).Last());
    }

    [Fact]
    public async Task MailThatWasNotDownloaded_LeavesAPartThatTheUserCanKeep()
    {
        var run = await Convert(Profile("no-file"));
        Assert.Equal((4, "incomplete", "incomplete"), (run.Exit, run.Last.GetProperty("type").GetString(), run.Last.GetProperty("outcome").GetString()));
        Assert.Empty(Strings(run.Last, "outputs"));
        Assert.Equal((47, 0, 0), Unavailable(run.Last));
        Assert.Equal(0, run.Last.GetProperty("conversionErrors").GetInt32());
        Assert.Equal("unavailable", run.Last.GetProperty("issues").EnumerateArray().Single(i => i.GetProperty("code").GetString() == "mail-not-on-this-computer").GetProperty("origin").GetString());
        string partial = Assert.Single(Strings(run.Last, "partials"));
        Assert.Equal([partial], Strings(run.Last, "acceptablePartials"));

        var accept = await RunCliAsync("accept", "--partial", partial);
        Assert.Equal(0, accept.exit);
        string kept = Assert.Single(Strings(Assert.Single(Events(accept.stdout)), "outputs"));
        Assert.EndsWith(" (partial).pst", kept);
        Assert.True(File.Exists(kept));
        string reportPath = run.Last.GetProperty("report").GetString()!;
        using var report = JsonDocument.Parse(File.ReadAllText(reportPath));
        Assert.Equal("incomplete", report.RootElement.GetProperty("outcome").GetString());
        Assert.True(report.RootElement.GetProperty("acceptedPartial").GetBoolean());
        Assert.Equal((47, 0, 0), Unavailable(report.RootElement));
        string text = File.ReadAllText(Path.ChangeExtension(reportPath, ".txt"));
        Assert.Contains("Messages not on this computer: 47", text);
        Assert.Contains("Synchronization & Storage", text);
    }

    [Theory]
    [InlineData("no-folder", 0, 1)]
    [InlineData("never-opened", 1, 0)]
    public async Task UnknownContent_IsNotGivenANumberOfMails(string kind, int folders, int accounts)
    {
        string profile = Profile(kind == "never-opened" ? "same-names" : kind);
        if (kind == "never-opened")
        {
            string account = Path.Combine(profile, "ImapMail", "imap.example.com");
            Directory.CreateDirectory(account);
            File.WriteAllText(Path.Combine(account, "Old.msf"), FolderStateProfiles.Index(0, opened: false));
        }
        var run = await Convert(profile);
        Assert.Equal(4, run.Exit);
        Assert.Equal((0, folders, accounts), Unavailable(run.Last));
        Assert.Single(Strings(run.Last, "acceptablePartials"));
        string text = File.ReadAllText(Path.ChangeExtension(run.Last.GetProperty("report").GetString()!, ".txt"));
        Assert.Contains("unknown", text);
        Assert.DoesNotContain("Messages not on this computer: 0", text);
    }

    /// <summary>Owner, 25 December 2026: such mail cannot be downloaded again. The user is told so, and decides.</summary>
    [Theory]
    [InlineData("Mail", "no file")]
    [InlineData("Mail", "cut off")]
    [InlineData("ImapMail", "no file")]
    [InlineData("ImapMail", "cut off")]
    public async Task MailMissingFromALocalFolder_IsCountedApartAndTheUserDecides(string store, string state)
    {
        string profile = Profile("same-names"), folder = Directory.CreateDirectory(Path.Combine(profile, store, store == "Mail" ? "Local Folders" : "imap.example.com")).FullName;
        File.WriteAllText(Path.Combine(folder, "Old.msf"), FolderStateProfiles.Index(5));
        if (state == "cut off") File.WriteAllText(Path.Combine(folder, "Old"), "");
        var run = await Convert(profile);
        Assert.Equal(4, run.Exit);
        var issue = run.Last.GetProperty("issues").EnumerateArray().Single(i => i.GetProperty("code").GetString() == "mail-not-on-this-computer");
        bool local = store == "Mail";
        Assert.Equal((5, "unavailable"), (issue.GetProperty("count").GetInt32(), issue.GetProperty("origin").GetString()));
        Assert.Equal((local ? 0 : 5, 0, 0), Unavailable(run.Last));
        Assert.Equal(local ? 5 : 0, run.Last.GetProperty("unavailable").GetProperty("lostLocally").GetInt32());
        Assert.Empty(Strings(run.Last, "outputs"));        // nothing is kept until the user says so
        Assert.Equal(0, run.Last.GetProperty("conversionErrors").GetInt32());        // the converter did nothing wrong
        string partial = Assert.Single(Strings(run.Last, "acceptablePartials"));
        string text = File.ReadAllText(Path.ChangeExtension(run.Last.GetProperty("report").GetString()!, ".txt"));
        Assert.Equal(local, text.Contains("Messages missing from local folders: 5"));
        Assert.Equal(!local, text.Contains("Synchronization & Storage"));
        var accept = await RunCliAsync("accept", "--partial", partial);
        Assert.Equal(0, accept.exit);
        Assert.EndsWith(" (partial).pst", Assert.Single(Strings(Assert.Single(Events(accept.stdout)), "outputs")));
    }

    [Fact]
    public async Task ConversionError_BesideMissingMail_CannotBeKept()
    {
        string profile = Profile("no-file");
        File.AppendAllText(Path.Combine(profile, "Mail", "Local Folders", "Inbox"), "From - Tue Dec 01 10:00:00 2026\r\nX-Long: " + new string('a', 17_000_000) + "\r\n\r\nx\r\n");
        var run = await Convert(profile);
        Assert.Equal(4, run.Exit);
        Assert.Equal((47, 0, 0), Unavailable(run.Last));
        Assert.True(run.Last.GetProperty("conversionErrors").GetInt32() > 0);
        Assert.Empty(Strings(run.Last, "acceptablePartials"));
        var accept = await RunCliAsync("accept", "--partial", Assert.Single(Strings(run.Last, "partials")));
        Assert.Equal(1, accept.exit);
    }

    [Fact]
    public async Task WhereNothingIsMissing_TheCountsAreZero()
    {
        var run = await Convert(Profile("same-names"));
        Assert.Equal((0, "complete"), (run.Exit, run.Last.GetProperty("outcome").GetString()));
        Assert.Equal((0, 0, 0), Unavailable(run.Last));
        Assert.Equal(0, run.Last.GetProperty("conversionErrors").GetInt32());
    }
}
