// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Scanning;
using Mail2Pst.TestSupport;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace Mail2Pst.Core.Tests.Discovery;

/// <summary>
/// Issue 121: the first thing that somebody sees is the list of folders. Mail that Thunderbird keeps in another place is
/// found, only mail is taken from there, and no account shows zero without a reason.
/// </summary>
public sealed class MovedMailTests : IDisposable
{
    private const string Mail = "From - Tue Dec 23 10:00:00 2026\r\nFrom: bo@example.org\r\nSubject: a\r\n\r\nx\r\n";
    private readonly string _dir = Directory.CreateTempSubdirectory("cm-moved-").FullName;
    private readonly System.Collections.Generic.List<string> _links = [];
    public void Dispose()
    {
        // Links go first, so that nothing behind them is touched.
        foreach (string link in _links.AsEnumerable().Reverse()) Directory.Delete(link);
        Directory.Delete(_dir, true);
    }

    private string At(string file) => Path.Combine(_dir, file.Replace('/', Path.DirectorySeparatorChar));
    private void Write(string file, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(file))!);
        File.WriteAllText(At(file), text);
    }
    private DiscoveryResult Find(string profile) => MailProfileDiscovery.Discover(FolderStateProfiles.Write(profile, At("profile")));
    private static string[] WithMail(DiscoveryResult found) => found.Sources.Where(s => s.State == FolderState.Ok).Select(s => string.Join('/', s.TargetFolderPath.Select(FolderSegment.Name))).Order(StringComparer.Ordinal).ToArray();
    private void Junction(string link, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(link))!);
        Directory.CreateDirectory(At(target));
        using var made = Process.Start(new ProcessStartInfo("cmd", ["/c", "mklink", "/J", At(link), At(target)]) { RedirectStandardOutput = true })!;
        made.StandardOutput.ReadToEnd();
        made.WaitForExit();
        Assert.Equal(0, made.ExitCode);
        _links.Add(At(link));
    }

    /// <summary>As the real program from the Microsoft Store wrote it (162.0): every place is written from where it believes that its profile is.</summary>
    [Theory]
    [InlineData("AppData/Roaming/Thunderbird/Profiles/p")]
    [InlineData("AppData/Local/Packages/MozillaThunderbird.MozillaThunderbirdRelease_h5892qc0xkpca/LocalCache/Roaming/Thunderbird/Profiles/p")]
    public void StoreVersion_MovedMailIsFound(string profile)
    {
        string root = profile[..^"Thunderbird/Profiles/p".Length], seen = At("AppData/Roaming/").Replace("\\", "\\\\");
        Write(profile + "/Mail/first.example.com/Inbox", Mail);
        Write(profile + "/Mail/fourth.example.com/Inbox", Mail);
        Write("moved/second/Inbox", Mail);
        Write(root + "cm-mail/third/Inbox", Mail);
        string slash = Path.DirectorySeparatorChar == '\\' ? "\\\\" : "/";
        Write(profile + "/prefs.js", string.Concat(new (string Name, string? Relative, string? Absolute)[] { ("first", "[ProfD]Mail/first.example.com", null), ("second", "[ProfD]../../../../../moved/second", null), ("third", "[ProfD]../../../cm-mail/third", null), ("fourth", null, seen + string.Join(slash, "Thunderbird", "Profiles", "p", "Mail", "fourth.example.com")) }
            .Select(a => $"user_pref(\"mail.server.{a.Name}.type\", \"pop3\");\nuser_pref(\"mail.server.{a.Name}.hostname\", \"{a.Name}.example.com\");\n"
                + (a.Relative is null ? $"user_pref(\"mail.server.{a.Name}.directory\", \"{a.Absolute}\");\n" : $"user_pref(\"mail.server.{a.Name}.directory-rel\", \"{a.Relative}\");\n"))));
        DiscoveryResult found = MailProfileDiscovery.Discover(At(profile));
        Assert.Equal(["first.example.com/Inbox", "fourth.example.com/Inbox", "second/Inbox", "third/Inbox"], WithMail(found));
        Assert.Empty(found.AccountNotes);
        Assert.Empty(found.Warnings);
        Assert.Equal(["first.example.com", "fourth.example.com", "second.example.com", "third.example.com"], found.Accounts.Select(a => a.Host).Order());

        // The list of profiles can name the place in the same way.
        Write(root + "Thunderbird/profiles.ini", $"[Profile0]\nIsRelative=0\nPath={At("AppData/Roaming/Thunderbird/Profiles/p")}\n");
        Assert.Equal(4, WithMail(MailProfileDiscovery.Discover(At(root + "Thunderbird"))).Length);
    }

    /// <summary>The folder Documents of Windows has links that nobody may open, and here also one that leads nowhere.</summary>
    [Fact]
    public void DocumentsOfWindows_ItsLinksAreNoReasonForAWarning()
    {
        if (!OperatingSystem.IsWindows()) return;     // no other system has these links
        Write("profile/prefs.js", "user_pref(\"mail.server.s.type\", \"pop3\");\nuser_pref(\"mail.server.s.hostname\", \"pop.example.com\");\nuser_pref(\"mail.server.s.directory-rel\", \"[ProfD]../Documents\");\n");
        Write("Documents/Inbox", Mail);
        Junction("Documents/My Music", "Music");
        Junction("Documents/My Videos", "Videos");
        Directory.Delete(At("Videos"));
        void Rights(string change) { using var p = Process.Start(new ProcessStartInfo("icacls", $"\"{At("Documents/My Music")}\" {change} /L") { RedirectStandardOutput = true, UseShellExecute = false })!; p.StandardOutput.ReadToEnd(); p.WaitForExit(); Assert.Equal(0, p.ExitCode); }
        Rights("/deny *S-1-1-0:(RD)");
        try
        {
            DiscoveryResult found = MailProfileDiscovery.Discover(At("profile"));
            Assert.Equal(["Documents/Inbox"], WithMail(found));
            Assert.Empty(found.Warnings);
            Assert.Empty(found.Skipped);
        }
        finally { Rights("/remove:d *S-1-1-0"); }
    }

    [Fact]
    public void LinkThatLeadsThroughAnotherLink_IsTheSameFolder()
    {
        Write("real/a/Inbox", Mail);
        if (OperatingSystem.IsWindows()) { Junction("way", "real"); Junction("b", "way/a"); }
        else { Directory.CreateSymbolicLink(At("way"), At("real")); Directory.CreateSymbolicLink(At("b"), At("way/a")); _links.Add(At("way")); _links.Add(At("b")); }
        var known = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(Links.Physical(Path.GetFullPath(At("real/a/Inbox")), known), Links.Physical(Path.GetFullPath(At("b/Inbox")), known));
    }

    [Fact]
    public void NoteOfAMovedAccount_IsAtItsOwnOldFolder()
    {
        string Server(string id, string type) => $"user_pref(\"mail.server.{id}.type\", \"{type}\");\nuser_pref(\"mail.server.{id}.hostname\", \"mail.example.com\");\nuser_pref(\"mail.server.{id}.directory-rel\", \"[ProfD]../away/{type}\");\n";
        Write("profile/prefs.js", Server("one", "pop3") + Server("two", "imap"));
        foreach (string type in new[] { "pop3", "imap" }) Write($"away/{type}/Inbox", Mail);
        foreach (string store in new[] { "Mail", "ImapMail" }) Write($"profile/{store}/mail.example.com/Inbox", "");
        DiscoveryResult found = MailProfileDiscovery.Discover(At("profile"));
        Assert.Equal([(At("profile/Mail/mail.example.com"), "pop3"), (At("profile/ImapMail/mail.example.com"), "imap")], found.AccountNotes.Select(n => (n.AccountId!, Path.GetFileName(n.Place!))));
    }

    [Theory]
    [InlineData("moved", "Local Folders/Inbox", "pop.example.com/Inbox")]
    [InlineData("moved-local", "Local Folders/Inbox", "Local Folders/Work", "Local Folders/Work/2025")]
    [InlineData("moved-all", "Local Folders/Work")]
    [InlineData("moved-other-type", "Local Folders/Inbox", "mail.example.com/Inbox")]
    [InlineData("moved-inside", "Local Folders/Inbox", "pop.example.com/Inbox")]
    [InlineData("moved-deeper", "Local Folders/Inbox", "pop.example.com/Inbox")]
    public void MovedMail_IsFound(string profile, params string[] folders)
    {
        DiscoveryResult found = Find(profile);
        Assert.Equal(folders, WithMail(found));
        Assert.Empty(found.Warnings);
        Assert.DoesNotContain(found.AccountNotes, n => n.Result != PlaceResult.Read);
    }

    [Fact]
    public void OnlyMail_IsTakenFromAFolderWithOtherFiles()
    {
        DiscoveryResult found = Find("moved-documents");
        Assert.Equal(["Local Folders/Inbox", "documents/Inbox"], WithMail(found));
        Assert.Equal(2, found.Sources.Count);
        Assert.Empty(found.Warnings);       // which would name the other files
        Assert.DoesNotContain(found.Skipped, s => s.Path.StartsWith(At("documents")) && s.Code != "metadata-files-skipped");
    }

    [Fact]
    public void PlaceThatIsNotThere_IsSaid()
    {
        AccountNote note = Assert.Single(Find("moved-away").AccountNotes);
        Assert.Equal((FolderState.Moved, PlaceResult.NotFound, At("nowhere/pop.example.com")), (note.State, note.Result, note.Place));
        Assert.NotNull(note.AccountId);     // the old folder, which shows zero
    }

    [Theory]
    [InlineData("no-settings", "settings-missing")]
    [InlineData("damaged-settings", "settings-damaged")]
    public void EmptyAccountWithoutSettings_HasAReason(string profile, string code) =>
        Assert.Contains(Find(profile).Warnings, w => w.Code == code);

    [Fact]
    public void ProfileWithoutSettings_IsNamed_AndAChosenMailFolderIsNot()
    {
        Write("Mail/Local Folders/Inbox", Mail);
        Assert.Equal("settings-missing", Assert.Single(MailProfileDiscovery.Discover(_dir).Warnings).Code);
        Assert.Empty(MailProfileDiscovery.Discover(At("Mail")).Warnings);
    }

    [Theory]
    [InlineData("Profiles", "Profiles/abc.default/")]
    [InlineData("Thunderbird", "Thunderbird/Profiles/abc.default/")]
    [InlineData("", "Thunderbird/Profiles/abc.default/")]
    [InlineData("Portable", "Portable/Data/profile/")]
    public void FolderAboveAProfile_FindsIt(string chosen, string profile)
    {
        Write(profile + "Mail/Local Folders/Inbox", Mail);
        Write(profile + "prefs.js", "");
        Write("Thunderbird/profiles.ini", "[Profile0]\r\nName=a\r\nIsRelative=1\r\nPath=Profiles/abc.default\r\n");
        Directory.CreateDirectory(At(Path.GetDirectoryName(profile.TrimEnd('/')) + "/xyz.default"));      // Thunderbird makes an empty one too
        DiscoveryResult found = MailProfileDiscovery.Discover(At(chosen));
        Assert.Equal(At(profile.TrimEnd('/')), found.Root);
        Assert.Equal(["Local Folders/Inbox"], WithMail(found));
    }

    [Fact]
    public void SeveralProfiles_AreNamed_AndNoneIsTaken()
    {
        foreach (string name in new[] { "a", "b" }) Write($"Profiles/{name}/Mail/Local Folders/Inbox", Mail);
        Write("profiles.ini", "[Profile0]\r\nIsRelative=0\r\nPath=" + At("other/c") + "\r\n");
        DiscoveryResult found = MailProfileDiscovery.Discover(_dir);
        Assert.Equal([At("other/c"), At("Profiles/a"), At("Profiles/b")], found.Profiles);
        Assert.Empty(found.Sources);
    }

    [Fact]
    public void CacheOfAProfile_IsNamed()
    {
        Write("Profiles/abc.default/cache2/entries/AB", "x");
        Assert.All(new[] { "", "Profiles", "Profiles/abc.default" }, f => Assert.Equal("cache-folder", Assert.Single(MailProfileDiscovery.Discover(At(f)).Warnings).Code));
    }

    [Fact]
    public void LinksAreFollowed_ButNeverInACircle()
    {
        if (!OperatingSystem.IsWindows()) return;
        Write("p/Mail/Local Folders/Work", "");
        Write("away/2025", Mail);
        Junction("p/Mail/Local Folders/Work.sbd", "away");
        Junction("away/2025.sbd", "away");
        Junction("p/Mail/Local Folders/Up.sbd", "p/Mail");
        DiscoveryResult found = MailProfileDiscovery.Discover(At("p"));
        Assert.Equal(["Local Folders/Work/2025"], WithMail(found));
        Assert.All(found.Sources.Where(s => s.Type == "link"), s => Assert.Equal(FolderState.Moved, s.State));
        Assert.Equal(2, found.Sources.Count(s => s.Type == "link"));
    }

    [Fact]
    public void PlaceBehindALink_IsReadOnce()
    {
        if (!OperatingSystem.IsWindows()) return;
        FolderStateProfiles.Write("moved", At("profile"));
        Directory.Delete(At("profile/Mail/pop.example.com"), true);
        Junction("profile/Mail/pop.example.com", "elsewhere/pop.example.com");
        Assert.Equal(["Local Folders/Inbox", "pop.example.com/Inbox"], WithMail(MailProfileDiscovery.Discover(At("profile"))));
    }

    [Fact]
    public void LinkToNowhere_IsSaid()
    {
        if (!OperatingSystem.IsWindows()) return;
        Write("Mail/Local Folders/Work", Mail);
        Junction("Mail/pop.example.com", "gone");
        Junction("Mail/Local Folders/Work.sbd", "gone too");
        Directory.Delete(At("gone"));
        Directory.Delete(At("gone too"));
        DiscoveryResult found = MailProfileDiscovery.Discover(_dir);
        AccountNote note = Assert.Single(found.AccountNotes);
        Assert.Equal(("pop.example.com", PlaceResult.NotFound, At("gone")), (note.Name, note.Result, note.Place));
        Assert.Equal((FolderState.Moved, At("gone too")), Assert.Single(found.Sources, s => s.Type == "link") is var link ? (link.State, link.Place) : default);
    }

    // Windows marks the files of OneDrive, and those that a server stores once for many, in the way it marks a link. This file has
    // such a mark of an unknown program, so it cannot be opened, but it must be named and not pass for a link.
    [Fact]
    public void FileThatIsStoredInAnotherWay_IsNoLink()
    {
        if (!OperatingSystem.IsWindows()) return;
        Write("Mail/Local Folders/Inbox", "");
        using (SafeFileHandle file = CreateFileW(At("Mail/Local Folders/Inbox"), 0x40000000, 0, 0, 3, 0x02200000, 0))
        {
            byte[] mark = [0x34, 0x12, 0, 0, 0, 0, 0, 0, .. Guid.NewGuid().ToByteArray()];
            Assert.True(DeviceIoControl(file, 0x900A4, mark, mark.Length, 0, 0, out _, 0), Marshal.GetLastPInvokeErrorMessage());
        }
        Assert.True((File.GetAttributes(At("Mail/Local Folders/Inbox")) & FileAttributes.ReparsePoint) != 0);
        DiscoveryResult found = MailProfileDiscovery.Discover(_dir);
        Assert.DoesNotContain(found.Skipped, s => s.Code == "symlink-skipped");
        Assert.NotEqual("link", Assert.Single(found.Sources).Type);
    }

    [Fact]
    public void OneBadFile_DoesNotEndTheScan()
    {
        Write("good", Mail);
        Write("held", Mail);
        ScanReport report;
        using (new FileStream(At("held"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => new ScanRunner().Scan([At("good"), At("held")], "mbox"));
            report = new ScanRunner().Scan([At("held"), At("good"), At("gone")], "mbox", keepGoing: true);
        }
        Assert.Equal([(true, 0), (false, 1), (true, 0)], report.Sources.Select(s => (s.Failed, s.Messages)));
        Assert.Equal(1, report.Totals.Messages);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, byte[] input, int length, nint output, int outputLength, out int returned, nint overlapped);
}
