// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Discovery;
using Xunit;

namespace Mail2Pst.Core.Tests.Discovery;

public class MailProfileDiscoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "m2p-prof-" + Guid.NewGuid());
    public MailProfileDiscoveryTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }
    private void Touch(string rel)
    {
        string p = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, Array.Empty<byte>());
    }
    private string[] Path2(DiscoveredSource s) => s.TargetFolderPath.ToArray();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AbsoluteLocation_ChecksProfilePrefixEvenWithStandardStoreSuffix(bool redirected)
    {
        Touch("Mail/Local Folders/Inbox");
        string root = (redirected ? _root + "-backup" : _root).Replace('\\', '/');
        File.WriteAllText(Path.Combine(_root, "prefs.js"), $$"""
            user_pref("mail.server.server1.type", "none");
            user_pref("mail.server.server1.directory", "{{root}}/Mail/Local Folders");
            """);
        var result = MailProfileDiscovery.Discover(_root);
        Assert.Equal(redirected, result.AccountNotes.Any(n => n is { State: FolderState.Moved, Result: PlaceResult.NotFound }));
    }

    [Fact]
    public void PopAndLocalFolders_ReportsMovedPlaceAndUnpairedSummary()
    {
        Touch("Mail/pop.example/Inbox");
        Touch("Mail/Local Folders/Archives");
        Touch("Mail/Local Folders/Archives.sbd/Work.msf");
        File.WriteAllText(Path.Combine(_root, "prefs.js"), """
            user_pref("mail.server.server1.type", "pop3");
            user_pref("mail.server.server1.directory-rel", "[ProfD]Mail/pop.example");
            user_pref("mail.server.server2.type", "none");
            user_pref("mail.server.server2.directory-rel", "[ProfD]../PrivateStorage/Local");
            """);
        var result = MailProfileDiscovery.Discover(_root);
        Assert.Equal(["index", "mbox", "mbox"], result.Sources.Select(s => s.Type).Order());
        Assert.EndsWith("Local", Assert.Single(result.AccountNotes).Place);
        Assert.DoesNotContain(result.Warnings, w => w.Message.Contains("PrivateStorage"));      // the message goes into the report
        Assert.Contains(result.Warnings, w => w.Code == "orphan-msf" && w.Message.Contains("Work"));
    }

    [Fact]
    public void MaildirWithIndex_IsOneFolder()
    {
        Touch("Mail/pop.example/Inbox.msf");
        Touch("Mail/pop.example/Inbox/cur/message");
        Directory.CreateDirectory(Path.Combine(_root, "Mail/pop.example/Inbox/tmp"));
        File.WriteAllText(Path.Combine(_root, "prefs.js"), "user_pref(\"mail.shell.checkDefaultClient\", false);\n");
        var result = MailProfileDiscovery.Discover(_root);
        DiscoveredSource inbox = Assert.Single(result.Sources);
        Assert.Equal(("maildir", FolderState.Ok, true), (inbox.Type, inbox.State, inbox.MsfPath is not null));
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void ProfileRoot_WalksAccounts_PrefixesAccountName_AndPairs()
    {
        Touch("Mail/Local Folders/Inbox");  Touch("Mail/Local Folders/Inbox.msf");
        Touch("Mail/Local Folders/Inbox.sbd/Work"); Touch("Mail/Local Folders/Inbox.sbd/Work.msf");
        Touch("ImapMail/imap.x/INBOX");     Touch("ImapMail/imap.x/INBOX.msf");

        DiscoveryResult r = MailProfileDiscovery.Discover(_root);

        Assert.Equal("thunderbird-profile", r.Layout);
        Assert.Contains(r.Sources, s => Path2(s).SequenceEqual(new[] { "Local Folders", "Inbox" }) && s.MsfPath != null);
        // Inbox.sbd/Work is a CHILD of Inbox (the .sbd rule), so the path nests under Inbox.
        Assert.Contains(r.Sources, s => Path2(s).SequenceEqual(new[] { "Local Folders", "Inbox", "Work" }) && s.MsfPath != null);
        Assert.Contains(r.Sources, s => Path2(s).SequenceEqual(new[] { "imap.x", "INBOX" }) && s.MsfPath != null);
        Assert.Equal(3, r.Pairing.PairedMsfCount);
    }

    [Fact]
    public void StoreRootInput_NamedMail_EnumeratesAccounts()
    {
        Touch("Mail/Local Folders/Inbox");
        DiscoveryResult r = MailProfileDiscovery.Discover(Path.Combine(_root, "Mail"));
        Assert.Equal("thunderbird-store-root", r.Layout);
        Assert.Contains(r.Sources, s => Path2(s).SequenceEqual(new[] { "Local Folders", "Inbox" }));
    }

    [Fact]
    public void SingleAccountDir_NoPrefix_TodaysBehaviour()
    {
        Touch("Inbox"); Touch("Inbox.msf");
        DiscoveryResult r = MailProfileDiscovery.Discover(_root);
        Assert.Equal(new[] { "Inbox" }, Path2(r.Sources.Single())); // no account prefix
    }

    [Fact]
    public void LooseFileUnderStore_IsSkippedWithWarning()
    {
        Touch("Mail/Local Folders/Inbox");
        Touch("Mail/loose.txt"); // a file directly under Mail/
        DiscoveryResult r = MailProfileDiscovery.Discover(_root);
        Assert.Contains(r.Skipped, k => k.Path.EndsWith("loose.txt", StringComparison.Ordinal));
    }

    [Fact]
    public void AccountsOfOneServer_StayApart()
    {
        // A POP and an IMAP account of one server have a directory with the same name.
        Touch("Mail/Dup/Inbox");
        Touch("ImapMail/Dup/Inbox");
        DiscoveryResult r = MailProfileDiscovery.Discover(_root);
        Assert.DoesNotContain(r.Warnings, w => w.Code == "duplicate-target-folder-path");
        Assert.Equal(2, r.Sources.Select(s => string.Join('/', s.TargetFolderPath)).Distinct().Count());
        Assert.All(r.Sources, s => Assert.Equal("Dup", FolderSegment.Name(s.TargetFolderPath[0])));
    }
}
