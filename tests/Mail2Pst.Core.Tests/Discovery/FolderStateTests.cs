// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Mail2Pst.Core.Discovery;
using Mail2Pst.TestSupport;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace Mail2Pst.Core.Tests.Discovery;

/// <summary>Issue 121: a folder shows zero only when its file was read and is empty. Everything else has a state of its own.</summary>
public sealed class FolderStateTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cm-state-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private DiscoveryResult Find(string profile) => MailProfileDiscovery.Discover(FolderStateProfiles.Write(profile, Path.Combine(_dir, "profile")));
    private static DiscoveredSource At(DiscoveryResult found, string folder) => Assert.Single(found.Sources, s => string.Join('/', s.TargetFolderPath) == folder);
    private void Write(string file, string text)
    {
        string path = Path.Combine(_dir, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [Fact]
    public void EmptyFileWithFilledIndex_IsNotShownAsZero()
    {
        DiscoveryResult found = Find("empty-file");
        DiscoveredSource inbox = At(found, "imap.example.com/INBOX"), drafts = At(found, "imap.example.com/Drafts");
        Assert.Equal((FolderState.IndexOnly, 120), (inbox.State, inbox.ListedMessages));
        Assert.Equal((FolderState.Empty, 0), (drafts.State, drafts.ListedMessages));
        Assert.Equal(FolderState.Ok, At(found, "Local Folders/Inbox").State);
        Assert.All(found.Sources, s => Assert.Equal("mbox", s.Type));
    }

    [Fact]
    public void IndexWithoutAFile_IsAFolderOfItsOwn()
    {
        DiscoveryResult found = Find("no-file");
        DiscoveredSource archive = At(found, "imap.example.com/Archive"), year = At(found, "imap.example.com/Archive/2025"), drafts = At(found, "imap.example.com/Drafts");
        Assert.Equal(("index", FolderState.IndexOnly, 40), (archive.Type, archive.State, archive.ListedMessages));
        Assert.Equal((FolderState.IndexOnly, 7), (year.State, year.ListedMessages));
        Assert.Equal(("index", FolderState.Empty, 0), (drafts.Type, drafts.State, drafts.ListedMessages));
        Assert.EndsWith("Archive.msf", archive.Path);
        Assert.DoesNotContain(found.Warnings, w => w.Path == drafts.Path);      // an empty server folder needs no file
        Assert.Equal(FolderState.Ok, At(found, "imap.example.com/INBOX").State);
    }

    [Fact]
    public void DamagedIndexWithoutAFile_IsNotCalledEmpty()
    {
        Write("Work.msf", "[1(^88=1)");
        DiscoveredSource work = Assert.Single(MailTreeDiscovery.Discover(_dir).Sources);
        Assert.Equal((FolderState.IndexOnly, null), (work.State, work.ListedMessages));
    }

    [Fact]
    public void MovedAccount_SaysWhere_AndBelongsToTheOldFolder()
    {
        DiscoveryResult found = Find("moved");
        AccountNote note = Assert.Single(found.AccountNotes);
        Assert.Equal((FolderState.Moved, "alice@example.com", PlaceResult.Read), (note.State, note.Name, note.Result));
        string place = Path.Combine(_dir, "elsewhere", "pop.example.com"), old = Path.Combine(_dir, "profile", "Mail", "pop.example.com");
        Assert.Equal((place, old), (note.Place, note.AccountId));
        Assert.Equal([FolderState.Ok, FolderState.Empty], new[] { place, old }.Select(a => Assert.Single(found.Sources, s => s.AccountId == a).State));
        Assert.Equal("alice@example.com", Assert.Single(found.Accounts, a => a.Id == place).Email);
        Assert.Empty(found.Warnings);
    }

    [Fact]
    public void PopAccountUsingLocalFolders_SaysWhere()
    {
        DiscoveryResult found = Find("delivers-elsewhere");
        AccountNote note = Assert.Single(found.AccountNotes);
        Assert.Equal((FolderState.DeliversElsewhere, "alice@example.com", "Local Folders"), (note.State, note.Name, note.Place));
        Assert.Equal(At(found, "pop.example.com/Inbox").AccountId, note.AccountId);
    }

    [Fact]
    public void AccountWithoutAFolder_IsShown()
    {
        DiscoveryResult found = Find("no-folder");
        AccountNote note = Assert.Single(found.AccountNotes);
        Assert.Equal((FolderState.NoFolder, "alice@example.com", null, null), (note.State, note.Name, note.Place, note.AccountId));
        Assert.DoesNotContain(found.Accounts, a => a.Email == "alice@example.com");
    }

    [Fact]
    public void SameNames_StayApart_AndKeepTheirChildren()
    {
        DiscoveryResult found = Find("same-names");
        At(found, "Local Folders/Inbox");
        At(found, "Local Folders/Inbox.mbox");
        At(found, "Local Folders/Archive");
        At(found, "Local Folders/Archive/2025");
        Assert.DoesNotContain(found.Warnings, w => w.Code == "duplicate-target-folder-path");
    }

    [Fact]
    public void WhatCannotBeRead_IsAFolderWithAReason()
    {
        DiscoveryResult found = Find("unsupported");
        Assert.Equal(("mbox", FolderState.Ok), (At(found, "Local Folders/Research.msf").Type, At(found, "Local Folders/Research.msf").State));
        DiscoveredSource strange = At(found, "Local Folders/Strange"), letters = At(found, "Local Folders/Letters");
        Assert.Equal(("not-mbox", FolderState.Unsupported, null), (strange.Type, strange.State, strange.ListedMessages));
        Assert.Equal(("maildir", FolderState.Ok, null), (letters.Type, letters.State, letters.ListedMessages));
    }

    [Fact]
    public void LockedFile_IsUnreadable_NotEmpty()
    {
        Write("Mail/Local Folders/Inbox", "From - Tue Dec 23 10:00:00 2026\r\nSubject: a\r\n\r\nx\r\n");
        using (new FileStream(Path.Combine(_dir, "Mail/Local Folders/Inbox"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            DiscoveredSource inbox = Assert.Single(MailProfileDiscovery.Discover(_dir).Sources);
            Assert.Equal(("unreadable", FolderState.Unreadable, null), (inbox.Type, inbox.State, inbox.ListedMessages));
        }
    }

    [Fact]
    public void UnreadableAccount_IsShown()
    {
        if (!OperatingSystem.IsWindows()) return;
        Write("Mail/Local Folders/Inbox", "");
        Write("Mail/pop.example.com/Inbox", "");
        string account = Path.Combine(_dir, "Mail", "pop.example.com");
        // Without sharing, as a program that works on the folder may open it. A denied right is no use here: some shells pass on one that overrides it.
        using (SafeFileHandle held = CreateFileW(account, 0x80000000, 0, 0, 3, 0x02000000, 0))
        {
            Assert.False(held.IsInvalid);
            DiscoveryResult found = MailProfileDiscovery.Discover(_dir);
            DiscoveredSource closed = At(found, "pop.example.com");
            Assert.Equal(("unreadable", FolderState.Unreadable, account), (closed.Type, closed.State, closed.AccountId));
            Assert.Contains(found.Accounts, a => a.Id == account);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [Fact]
    public void LinkedFolder_IsRead()
    {
        if (!OperatingSystem.IsWindows()) return;
        Write("away/Inbox", "");
        Write("Mail/Local Folders/Inbox", "");
        Run("cmd", "/c", "mklink", "/J", Path.Combine(_dir, "Mail", "pop.example.com"), Path.Combine(_dir, "away"));
        try
        {
            DiscoveryResult found = MailProfileDiscovery.Discover(_dir);
            At(found, "pop.example.com/Inbox");
            Assert.Equal(2, found.Sources.Count);
            Assert.Empty(found.AccountNotes);
            Assert.DoesNotContain(found.Warnings, w => w.Code == "symlink-skipped");
        }
        finally { Directory.Delete(Path.Combine(_dir, "Mail", "pop.example.com")); }
    }

    // The settings name an account in that place. The link shows where it is, so nobody may say that it is not on this computer.
    [Fact]
    public void LinkedAccount_IsNotCalledMissing()
    {
        if (!OperatingSystem.IsWindows()) return;
        FolderStateProfiles.Write("no-folder", _dir);
        Write("away/INBOX", "");
        Directory.CreateDirectory(Path.Combine(_dir, "ImapMail"));
        string link = Path.Combine(_dir, "ImapMail", "imap.example.com");
        Run("cmd", "/c", "mklink", "/J", link, Path.Combine(_dir, "away"));
        try { Assert.Empty(MailProfileDiscovery.Discover(_dir).AccountNotes); }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void AccountInTheOtherStore_IsNotCalledMissing()
    {
        string profile = FolderStateProfiles.Write("no-file", _dir);
        Assert.Empty(MailProfileDiscovery.Discover(Path.Combine(profile, "Mail")).AccountNotes);
    }

    // After a power cut an index can be empty or full of zeros. It says nothing about the folder.
    [Theory]
    [InlineData("")]
    [InlineData("no index at all")]
    [InlineData("\0\0\0\0\0\0\0\0")]
    public void IndexWithoutContent_SaysNothing(string text)
    {
        Write("ImapMail/imap.example.com/Work.msf", text);
        DiscoveredSource work = Assert.Single(MailProfileDiscovery.Discover(_dir).Sources);
        Assert.Equal((FolderState.IndexOnly, null), (work.State, work.ListedMessages));
    }

    // A server folder outside ImapMail, as when an account was moved. The index says what it is.
    [Fact]
    public void ServerFolderInAnyPlace_IsKnownByItsIndex()
    {
        Write("Work.msf", FolderStateProfiles.Index(0, opened: false));
        Assert.Equal(FolderState.NotOpened, Assert.Single(MailTreeDiscovery.Discover(_dir).Sources).State);
        Write("ImapMail/p/Mail/Local Folders/Old.msf", FolderStateProfiles.Index(0).Replace("(^8A=0)", "(^8A=5)"));       // a whole profile below a folder of that name
        Assert.Equal(FolderState.IndexOnly, Assert.Single(MailProfileDiscovery.Discover(Path.Combine(_dir, "ImapMail", "p")).Sources).State);
    }

    [Fact]
    public void EmptyFolderNamedLikeAnIndex_IsOneFolder()
    {
        Write("Mail/Local Folders/Notes.msf", "");
        Write("Mail/Local Folders/Notes.msf.msf", FolderStateProfiles.Index(0));
        DiscoveredSource notes = Assert.Single(MailProfileDiscovery.Discover(_dir).Sources);
        Assert.Equal(("mbox", "Notes.msf", FolderState.Empty), (notes.Type, notes.DisplayName, notes.State));
    }

    // In a folder that somebody chose there can be any file. In a profile Thunderbird shows every file as a folder.
    [Fact]
    public void OtherFilesInAFolderTree_AreNamed_ButAreNoFolders()
    {
        Write("Inbox", "");
        Write("Bill.pdf", "%PDF-1.7");
        Write("Broken", "no mail");
        Write("Broken.msf", FolderStateProfiles.Index(3));
        DiscoveryResult found = MailTreeDiscovery.Discover(_dir);
        Assert.Equal(["Broken", "Inbox"], found.Sources.Select(s => s.DisplayName).Order());
        Assert.Contains(found.Warnings, w => w.Code == "foreign-file" && w.Path.EndsWith("Bill.pdf"));
    }

    // Thunderbird writes these beside the mail and does not show them as folders.
    [Theory]
    [InlineData("Thumbs.db")]
    [InlineData("desktop.ini")]
    [InlineData("filterlog.html")]
    [InlineData("junklog.html")]
    [InlineData("feeds.json")]
    [InlineData("feeditems.json")]
    public void FilesOfThunderbirdItself_AreNoFolders(string name)
    {
        Write("Mail/Local Folders/Inbox", "");
        Write("Mail/Local Folders/" + name, "<html>");
        DiscoveryResult found = MailProfileDiscovery.Discover(_dir);
        Assert.Single(found.Sources);
        Assert.DoesNotContain(found.Warnings, w => w.Code == "not-mbox");
    }

    // As Thunderbird 162 and ESR 153 write them: a folder that they know from the list of the server and never opened has
    // no UIDValidity. Its index is empty, and the server can have any amount of mail in it.
    [Theory]
    [InlineData(0x82014, false, FolderState.NotOpened)]
    [InlineData(0x82014, true, FolderState.Empty)]
    [InlineData(0x1082014, false, FolderState.Empty)]      // only a container, such as [Gmail]
    [InlineData(0x40000000, false, FolderState.Empty)]     // made on this computer, not on the server
    public void ServerFolderThatWasNeverOpened_IsNotCalledEmpty(int flags, bool opened, FolderState expected)
    {
        Write("ImapMail/imap.example.com/Old.msf", FolderStateProfiles.Index(0, opened: opened, flags: flags));
        Write("ImapMail/imap.example.com/New.msf", FolderStateProfiles.Index(0, opened: opened, flags: flags));
        Write("ImapMail/imap.example.com/New", "");
        Assert.All(MailProfileDiscovery.Discover(_dir).Sources, s => Assert.Equal((expected, expected == FolderState.Empty ? 0 : null), (s.State, s.ListedMessages)));
    }

    [Fact]
    public void LocalIndexWithoutAFile_IsEmptyOnlyWhenItSaysSo()
    {
        Write("Mail/Local Folders/Old.msf", FolderStateProfiles.Index(0));
        DiscoveredSource old = Assert.Single(MailProfileDiscovery.Discover(_dir).Sources);
        Assert.Equal((FolderState.Empty, 0), (old.State, old.ListedMessages));
        Write("Mail/Local Folders/Old.msf", FolderStateProfiles.Index(0).Replace("(^8A=0)", "(^8A=5)"));      // no row, but a number
        old = Assert.Single(MailProfileDiscovery.Discover(_dir).Sources);
        Assert.Equal((FolderState.IndexOnly, 0), (old.State, old.ListedMessages));
    }

    [Fact]
    public void FilesOfEveryProfile_AreNoReasonForAWarning()
    {
        Write("ImapMail/imap.example.com.msf", FolderStateProfiles.Index(0));       // the index of the account itself
        Write("ImapMail/imap.example.com/INBOX", "");
        Write("ImapMail/other.msf", FolderStateProfiles.Index(0));                  // no such account
        Write("Mail/Local Folders/Unread.msf", FolderStateProfiles.Index(0, search: true));
        Write("ImapMail/imap.example.com/INBOX.mozmsgs/1.wdseml", "x");              // copies for the search of Windows
        Directory.CreateDirectory(Path.Combine(_dir, "Mail", "Local Folders", "Unread"));      // Thunderbird makes it for a search
        DiscoveryWarning warning = Assert.Single(MailProfileDiscovery.Discover(_dir).Warnings, w => w.Code != "settings-missing");
        Assert.EndsWith("other.msf", warning.Path);
    }

    [Fact]
    public void SavedSearch_IsNoFolderWithLostMail()
    {
        Write("Mail/Local Folders/Unread.msf", FolderStateProfiles.Index(0, search: true));
        Write("Mail/smart mailboxes/tags.sbd/Work.msf", FolderStateProfiles.Index(0, search: true));
        Write("Mail/smart mailboxes/Inbox.msf", FolderStateProfiles.Index(0, search: true));      // the unified view, which Thunderbird makes itself
        DiscoveredSource search = Assert.Single(MailProfileDiscovery.Discover(_dir).Sources);
        Assert.Equal(("search", FolderState.Unsupported), (search.Type, search.State));
    }

    private static void Run(string program, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
}
