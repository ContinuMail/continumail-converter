// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Msf;
using Mail2Pst.TestSupport;
using Xunit;
using static Mail2Pst.TestSupport.OutgoingProfile;

namespace Mail2Pst.Core.Tests.Msf;

/// <summary>Which folders Thunderbird treats as outgoing: FolderUtils.OUTGOING_FOLDER_FLAGS and nsMsgDBFolder::IsSpecialFolder.</summary>
public sealed class OutgoingFoldersTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cm-outgoing-").FullName;
    private readonly OutgoingProfile _profile;
    public OutgoingFoldersTests() => _profile = new OutgoingProfile(Path.Combine(_dir, "profile")).Accounts();
    public void Dispose() => Directory.Delete(_dir, true);

    private bool Has(string file, bool profile = true, string type = "mbox", string? msf = null, string? root = null) =>
        new OutgoingFolders(profile ? root ?? _profile.Root : null).Has(new SourceConfig { Path = _profile.At(file), Type = type, MsfPath = msf });

    [Theory]
    [InlineData(SentMail, true)]
    [InlineData(Drafts, true)]
    [InlineData(Queue, true)]
    [InlineData(Templates, true)]
    [InlineData(Mailbox, false)]
    [InlineData(Inbox, false)]
    [InlineData(0x4000, false)]              // Archive
    [InlineData(0x100, false)]               // Trash
    [InlineData(SentMail | Inbox, false)]    // Thunderbird's own exception
    public void TheFlagsDecide(int flags, bool outgoing)
    {
        _profile.Folder(Imap + "/Sendt post", flags).Folder(Imap + "/Cached", Mailbox, flags).Finish();
        Assert.Equal(outgoing, Has(Imap + "/Sendt post"));
        Assert.Equal(outgoing, Has(Imap + "/Sendt post", profile: false));
        Assert.Equal(outgoing, Has(Imap + "/Cached"));
        Assert.False(Has(Imap + "/Cached", profile: false));
    }

    [Fact]
    public void TheListOfFoldersCountsBeforeTheIndex()
    {
        _profile.Folder(Imap + "/Old", SentMail, Mailbox).Finish();
        Assert.False(Has(Imap + "/Old"));
    }

    [Theory]
    [InlineData(Local, "Sent", true)]
    [InlineData(Local, "sent", true)]
    [InlineData(Local, "Drafts", true)]
    [InlineData(Local, "Templates", true)]
    [InlineData(Local, "Unsent Messages", true)]
    [InlineData(Local, "Inbox", false)]
    [InlineData(Local, "Archives", false)]
    [InlineData(Local, "Sendt post", false)]
    [InlineData(Local, "Sent Items", false)]
    [InlineData(Local, "Work.sbd/Sent", false)]
    [InlineData(Local, "Sent.sbd/2025", true)]
    [InlineData(Local, "Sent.sbd/2025.sbd/May", true)]
    [InlineData(Local, "Inbox.sbd/Sent", false)]
    [InlineData(Pop, "Sent", true)]
    [InlineData(Pop, "Unsent Messages", true)]
    [InlineData(Imap, "Sent", false)]        // only the server or the settings can say that
    [InlineData(Imap, "Drafts", false)]
    [InlineData("Mail/Feeds", "Sent", false)]
    [InlineData("Mail/Unknown", "Sent", false)]
    public void ANameCountsWhereThunderbirdGivesTheFolderItsUseByName(string account, string file, bool outgoing)
    {
        _profile.Account(4, "rss", "Mail/Feeds", "Feeds", "nobody").Folder(account + "/" + file).Finish();
        Assert.Equal(outgoing, Has(account + "/" + file));
        Assert.False(Has(account + "/" + file, profile: false));
    }

    [Theory]
    [InlineData("fcc_folder")]
    [InlineData("draft_folder")]
    [InlineData("stationery_folder")]
    public void TheSettingsOfAnIdentityDecide(string pref)
    {
        _profile.Pref("mail.identity.id2." + pref, OfImap + "Mine/Afsendt%20%26%20%C3%A6gte")
            .Folder(Imap + "/Mine.sbd/Afsendt & ægte").Folder(Imap + "/Mine.sbd/Afsendt").Folder(Imap + "/Mine")
            .Folder(Imap + "/Mine.sbd/Afsendt & ægte.sbd/2025").Folder(Local + "/Mine.sbd/Afsendt & ægte").Finish();
        Assert.True(Has(Imap + "/Mine.sbd/Afsendt & ægte"));
        Assert.True(Has(Imap + "/Mine.sbd/Afsendt & ægte.sbd/2025"));
        Assert.False(Has(Imap + "/Mine.sbd/Afsendt"));
        Assert.False(Has(Imap + "/Mine"));
        Assert.False(Has(Local + "/Mine.sbd/Afsendt & ægte"));
    }

    [Fact]
    public void AnotherAccountCanHoldTheSentMail()
    {
        _profile.Pref("mail.identity.id2.fcc_folder", "mailbox://nobody@Local%20Folders/From%20work").Folder(Local + "/From work").Finish();
        Assert.True(Has(Local + "/From work"));
    }

    [Fact]
    public void OnlyTheAccountInTheAddressIsMeant()
    {
        _profile.Account(5, "imap", "ImapMail/imap.example-1.com", "imap.example.com", "carl@example.com").Account(6, "pop3", "Mail/imap.example.com", "imap.example.com", "alice@example.com")
            .Pref("mail.identity.id2.fcc_folder", OfImap + "Mine")
            .Folder(Imap + "/Mine").Folder("ImapMail/imap.example-1.com/Mine").Folder("Mail/imap.example.com/Mine").Finish();
        Assert.True(Has(Imap + "/Mine"));
        Assert.False(Has("ImapMail/imap.example-1.com/Mine"));
        Assert.False(Has("Mail/imap.example.com/Mine"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnAccountOutsideTheProfileCounts(bool relative)
    {
        string place = Path.Combine(_dir, "elsewhere");
        _profile.Account(5, "pop3", "../elsewhere", "pop.example.net", "carl@example.net");
        if (!relative) _profile.Account(6, "pop3", "../other", "pop.example.net", "eva@example.net").Pref("mail.server.server7.type", "pop3").Pref("mail.server.server7.directory", place + "2");
        _profile.Folder("../elsewhere/Sent").Folder("../elsewhere/Work").Folder("../elsewhere2/Sent").Finish();
        Assert.True(Has("../elsewhere/Sent"));
        Assert.False(Has("../elsewhere/Work"));
        Assert.Equal(!relative, Has("../elsewhere2/Sent"));
    }

    [Theory]
    [InlineData("account1,account2", true)]
    [InlineData("account1", false)]
    public void OnlyIdentitiesOfAccountsThatAreInUseCount(string accounts, bool outgoing)
    {
        _profile.Pref("mail.accountmanager.accounts", accounts).Pref("mail.identity.id2.fcc_folder", OfImap + "Mine")
            .Pref("mail.identity.id9.fcc_folder", OfImap + "Left").Folder(Imap + "/Mine").Folder(Imap + "/Left").Finish();
        Assert.Equal(outgoing, Has(Imap + "/Mine"));
        Assert.False(Has(Imap + "/Left"));
    }

    [Theory]
    [InlineData("Gesendete%20Entw%C3%BCrfe")]
    [InlineData("Gesendete%20Entw%26APw-rfe")]
    public void AFolderOfAServerCanHaveTheNameOfTheProtocol(string address)
    {
        _profile.Pref("mail.identity.id2.fcc_folder", OfImap + address)
            .Folder(Imap + "/Gesendete Entw&APw-rfe").Folder(Local + "/Gesendete Entw&APw-rfe").Finish();
        Assert.True(Has(Imap + "/Gesendete Entw&APw-rfe"));
        Assert.False(Has(Local + "/Gesendete Entw&APw-rfe"));
    }

    [Fact]
    public void AFileWithANumberForItsNameIsFoundByTheNameInItsIndex()
    {
        _profile.Pref("mail.identity.id2.fcc_folder", OfImap + "Out%3A%20all")
            .Folder(Imap + "/Out1a2b3c4d", Mailbox, name: "Out: all").Folder(Imap + "/Out1a2b3c4e", Mailbox, name: "Out: some").Finish();
        Assert.True(Has(Imap + "/Out1a2b3c4d"));
        Assert.False(Has(Imap + "/Out1a2b3c4e"));
    }

    [Fact]
    public void TheInboxOfAServerIsWrittenInAnyCase()
    {
        _profile.Pref("mail.identity.id2.fcc_folder", OfImap + "INBOX/Mine").Folder(Imap + "/Inbox.sbd/Mine").Finish();
        Assert.True(Has(Imap + "/Inbox.sbd/Mine"));
    }

    [Fact]
    public void TheListOfACopiedProfileStillCounts()
    {
        _profile.Folder(Imap + "/A").Folder(Imap + "/B").Folder(Imap + "/C")
            .Cache("/srv/old/ImapMail/imap.example.com/A.msf", SentMail)
            .Cache(@"C:\old\ImapMail\imap.example.com\B.msf", SentMail).Cache("/other/ImapMail/imap.example.com/B.msf", Mailbox)
            .Cache("/old/ImapMail/else.example.com/C.msf", SentMail).Finish();
        Assert.True(Has(Imap + "/A"));
        Assert.False(Has(Imap + "/B"));      // the two disagree
        Assert.False(Has(Imap + "/C"));
    }

    [Fact]
    public void AFolderWithoutAMailFileAndItsParentDecideByTheirIndex()
    {
        _profile.Folder(Imap + "/Gesendet", SentMail).Folder(Imap + "/Gesendet.sbd/2024", Mailbox).Finish();
        File.Delete(_profile.At(Imap + "/Gesendet.sbd/2024"));
        Assert.True(Has(Imap + "/Gesendet.sbd/2024.msf", profile: false, type: "index"));
    }

    [Fact]
    public void AnIndexGivenInTheConfigCounts()
    {
        _profile.Folder(Imap + "/A").Folder(Imap + "/B", SentMail).Finish();
        Assert.True(Has(Imap + "/A", profile: false, msf: _profile.At(Imap + "/B.msf")));
    }

    [Fact]
    public void TheMailFolderOfAProfileIsEnough()
    {
        _profile.Folder(Local + "/Sent").Folder(Local + "/Work").Finish();
        Assert.True(Has(Local + "/Sent", root: _profile.At("Mail")));
        Assert.False(Has(Local + "/Work", root: _profile.At("Mail")));
    }

    [Theory]
    [InlineData("folderCache.json", "{ not json")]
    [InlineData("folderCache.json", "[]")]
    [InlineData("folderCache.json", "{\"a\": 1, \"b\": {\"flags\": \"x\"}, \"c\": {}}")]
    [InlineData("Mail/Local Folders/Work.msf", "// damaged")]
    [InlineData("prefs.js", "user_pref(\"mail.identity.id2.fcc_folder\", \"imap://%\");\nuser_pref(")]
    public void WhatCannotBeReadSaysNothing(string file, string content)
    {
        _profile.Folder(Local + "/Work", SentMail).Finish();
        File.WriteAllText(_profile.At(file), content);
        Assert.Equal(!file.EndsWith("msf"), Has(Local + "/Work"));
    }
}
