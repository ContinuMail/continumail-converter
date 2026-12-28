// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Discovery;
using Xunit;

namespace Mail2Pst.Core.Tests.Discovery;

/// <summary>
/// Accounts whose places overlap, settings that cannot be trusted, and files that are no mail. Every mail is found once,
/// it never gets the address of somebody else, and what is not sure is said.
/// </summary>
public sealed class SharedPlacesTests : IDisposable
{
    private const string Mail = "From - Tue Dec 23 10:00:00 2026\r\nFrom: bo@example.org\r\nSubject: a\r\n\r\nx\r\n";
    private readonly string _dir = Directory.CreateTempSubdirectory("cm-shared-").FullName;
    private string? _link;
    public void Dispose()
    {
        if (_link is not null) Directory.Delete(_link);      // first, so that nothing behind it is touched
        Directory.Delete(_dir, true);
    }

    private string At(string file) => Path.Combine(_dir, file.Replace('/', Path.DirectorySeparatorChar));
    private void Write(string file, string text = Mail)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(file))!);
        File.WriteAllText(At(file), text);
    }
    private static string Server(int n, string place, string type = "pop3") =>
        $"user_pref(\"mail.server.server{n}.type\", \"{type}\");\nuser_pref(\"mail.server.server{n}.hostname\", \"mx.example.com\");\n"
        + $"user_pref(\"mail.server.server{n}.userName\", \"u{n}@example.com\");\nuser_pref(\"mail.server.server{n}.directory-rel\", \"[ProfD]{place}\");\n";
    private DiscoveryResult Find(string profile = "p") => MailProfileDiscovery.Discover(At(profile));
    /// <summary>Each file with mail, and the address of its account.</summary>
    private string[] Owners(DiscoveryResult found) => found.Sources.Where(s => s.State == FolderState.Ok)
        .Select(s => Path.GetRelativePath(_dir, s.Path).Replace('\\', '/') + "=" + found.Accounts.Single(a => a.Id == s.AccountId).Email).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void ProfileAsThePlace_ItsOwnMailIsFoundToo()
    {
        Write("p/Mail/a/Inbox"); Write("p/Direct"); Write("p/parent.lock", "");
        Write("p/prefs.js", Server(1, ""));
        Assert.Equal(["p/Direct=u1@example.com", "p/Mail/a/Inbox="], Owners(Find()));
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public void AccountInsideAnother_KeepsItsMail_InAnyOrder(int first, int second)
    {
        Write("X/Inbox"); Write("X/Sub"); Write("X/Sub.sbd/Inbox");
        string Of(int n) => Server(n, n == 1 ? "../X" : "../X/Sub.sbd");
        Write("p/prefs.js", Of(first) + Of(second));
        Assert.Equal(["X/Inbox=u1@example.com", "X/Sub.sbd/Inbox=u2@example.com", "X/Sub=u1@example.com"], Owners(Find()));
    }

    [Fact]
    public void AccountInsideAStandardFolder_KeepsItsMail()
    {
        Write("p/Mail/a/Inbox"); Write("p/Mail/a/Sub.sbd/Inbox");
        Write("p/prefs.js", Server(1, "Mail/a") + Server(2, "Mail/a/Sub.sbd"));
        Assert.Equal(["p/Mail/a/Inbox=u1@example.com", "p/Mail/a/Sub.sbd/Inbox=u2@example.com"], Owners(Find()));
    }

    [Theory]
    [InlineData(1, 2, "../X")]
    [InlineData(2, 1, "../X")]
    [InlineData(1, 2, "Mail/mx.example.com")]
    [InlineData(2, 1, "Mail/mx.example.com")]
    public void FolderOfTwoAccounts_IsReadOnce_AndHasNoOwner(int first, int second, string place)
    {
        Write(place[0] == '.' ? "X/Inbox" : "p/" + place + "/Inbox");
        Write("p/prefs.js", Server(first, place) + Server(second, place));
        DiscoveryResult found = Find();
        Assert.EndsWith("Inbox=", Assert.Single(Owners(found)));
        Assert.Contains(found.Warnings, w => w.Code == "account-folder-shared");
    }

    [Fact]
    public void ServerThatNoAccountUses_ClaimsNothing()
    {
        Write("X/Inbox");
        Write("p/prefs.js", Server(1, "../X") + Server(2, "../X") + "user_pref(\"mail.account.account1.server\", \"server1\");\n");
        DiscoveryResult found = Find();
        Assert.Equal(["X/Inbox=u1@example.com"], Owners(found));
        Assert.Empty(found.Warnings);
    }

    [Theory]
    [InlineData(2, "B/Mail/b/Inbox=", true)]
    [InlineData(1, "B/Mail/b/Inbox=u1@example.com", false)]      // one account in two profiles, which is no conflict
    public void PlaceInAnotherProfile_GetsNoAddressThatIsNotSure(int owner, string expected, bool said)
    {
        Write("B/Mail/b/Inbox"); Write("B/prefs.js", Server(owner, "Mail/b"));
        Write("p/prefs.js", Server(1, "../B/Mail/b"));
        DiscoveryResult found = Find();
        Assert.Equal([expected], Owners(found));
        Assert.Equal(said, found.Warnings.Any(w => w.Code == "account-folder-shared"));
    }

    [Fact]
    public void SettingsThatAreHeld_AreNamed_AndOnlySharedOnesAreRead()
    {
        Write("p/Mail/a/Inbox"); Write("X/Inbox");
        Write("p/prefs.js", Server(1, "Mail/a") + Server(2, "../X"));
        using (new FileStream(At("p/prefs.js"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            DiscoveryResult found = Find();
            Assert.Single(Owners(found));
            Assert.Contains(found.Warnings, w => w.Code == "settings-unreadable");
        }
        // Thunderbird lets others read while it writes.
        using (new FileStream(At("p/prefs.js"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)) Assert.Equal(2, Owners(Find()).Length);
    }

    [Theory]
    [InlineData("\"pop3\"", "\"pop3")]                               // a quote is missing
    [InlineData("user_pref(\"mail.server.server2.type\", \"pop3\");\n", "")]
    [InlineData("server2.directory-rel\", \"[ProfD]../X\");\n", "server2.direc")]       // the file ends too early
    [InlineData("user_pref(\"mail.server.server2.directory-rel\", \"[ProfD]../X\");", "\0\0\0\0\0\0\0\0")]       // the line has only zero bytes
    [InlineData("user_pref(\"mail.server.server2.directory-rel\"", "user_pref(mail.server.server2.directory-rel\"")]
    [InlineData("user_pref(\"mail.server.server2.directory-rel\"", "user_pre\0(\"mail.server.server2.directory-rel\"")]
    [InlineData("user_pref(\"mail.server.server2.directory-rel\"", "user_pref(\"mail.ser\0er.server2.directory-rel\"")]
    [InlineData("[ProfD]../X", "[ProfD]\0\0\0\0")]
    public void DamagedSettings_AreNamed(string good, string bad)
    {
        Write("p/Mail/a/Inbox"); Write("X/Inbox");
        string second = Server(2, "../X");
        Assert.Contains(good, second);
        Write("p/prefs.js", "// Mozilla User Preferences\nuser_pref(\"mail.server.server1.port\", 993);\nuser_pref(\"mail.server.server1.ssl\", true);\n" + Server(1, "Mail/a") + second);
        Assert.DoesNotContain(Find().Warnings, w => w.Code == "settings-damaged");
        Write("p/prefs.js", Server(1, "Mail/a") + second.Replace(good, bad) + (bad.EndsWith("direc") ? "" : "user_pref(\"mail.shell.checkDefaultClient\", false);\n"));
        Assert.Contains(Find().Warnings, w => w.Code == "settings-damaged");
    }

    /// <summary>The line with the place is gone, or has another name now. Only an account that Thunderbird shows and that has mail needs one.</summary>
    [Theory]
    [InlineData("account1,account2", "pop3", true)]
    [InlineData("account1,account2", "imap", true)]
    [InlineData("account1,account2", "im", false)]
    [InlineData("account1", "pop3", false)]
    public void AnAccountWithoutAPlace_IsNamed(string list, string type, bool said)
    {
        Write("p/Mail/a/Inbox"); Write("X/Inbox");
        string second = Server(2, "../X", type) + "user_pref(\"mail.account.account1.server\", \"server1\");\nuser_pref(\"mail.account.account2.server\", \"server2\");\n";
        Write("p/prefs.js", $"user_pref(\"mail.accountmanager.accounts\", \"{list}\");\n" + Server(1, "Mail/a") + second);
        Assert.DoesNotContain(Find().Warnings, w => w.Code == "settings-damaged");
        Write("p/prefs.js", $"user_pref(\"mail.accountmanager.accounts\", \"{list}\");\n" + Server(1, "Mail/a") + second.Replace("server2.directory-rel", "server2.dirextory-rel"));
        Assert.Equal(said, Find().Warnings.Any(w => w.Code == "settings-damaged"));
    }

    /// <summary>The lines of a server are beside each other in the file, so one damaged part can take them all.</summary>
    [Theory]
    [InlineData("account1,account2", true)]
    [InlineData("account1", false)]
    public void AnAccountWhoseServerIsGone_IsNamed(string list, bool said)
    {
        Write("p/Mail/a/Inbox"); Write("X/Inbox");
        Write("p/prefs.js", $"user_pref(\"mail.accountmanager.accounts\", \"{list}\");\n" + Server(1, "Mail/a") + "user_pref(\"mail.account.account1.server\", \"server1\");\nuser_pref(\"mail.account.account2.server\", \"server2\");\n");
        Assert.Equal(said, Find().Warnings.Any(w => w.Code == "settings-damaged"));
    }

    /// <summary>An account in the list that lost its own line. A name in the list with nothing behind it says something only when there is a server that no account has.</summary>
    [Theory]
    [InlineData("user_pref(\"mail.account.account2.identities\", \"id2\");\n", true, true)]
    [InlineData("user_pref(\"mail.account.account2.identities\", \"id2\");\n", false, true)]
    [InlineData("", true, true)]
    [InlineData("", false, false)]
    public void AnAccountWithoutItsOwnLine_IsNamed(string left, bool server, bool said)
    {
        Write("p/Mail/a/Inbox"); Write("X/Inbox");
        string start = "user_pref(\"mail.accountmanager.accounts\", \"account1,account2\");\n" + Server(1, "Mail/a") + "user_pref(\"mail.account.account1.server\", \"server1\");\n";
        Write("p/prefs.js", start + Server(2, "../X") + "user_pref(\"mail.account.account2.server\", \"server2\");\n" + left);
        Assert.DoesNotContain(Find().Warnings, w => w.Code == "settings-damaged");
        Write("p/prefs.js", start + (server ? Server(2, "../X") : "") + left);
        Assert.Equal(said, Find().Warnings.Any(w => w.Code == "settings-damaged"));
    }

    /// <summary>Thunderbird always writes settings, so a file without any lost them.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("\r\n \n")]
    [InlineData("// Mozilla User Preferences\n\n// If you make changes to this file while the application is running,\n")]
    public void SettingsWithNothingInThem_AreDamaged(string text)
    {
        Write("p/Mail/a/Inbox"); Write("p/prefs.js", text);
        Assert.Contains(Find().Warnings, w => w.Code == "settings-damaged");
    }

    /// <summary>A line that names another setting says nothing about mail, and neither do comments.</summary>
    [Fact]
    public void DamageElsewhereInTheSettings_IsNotNamed()
    {
        Write("p/Mail/a/Inbox"); Write("X/Inbox");
        Write("p/prefs.js", "# Mozilla User Preferences\n\n/* Do not edit this file.\n *\n * It is made by the program.\n */\n\nuser_pref(\"font.name\", \"a);\n" + Server(1, "Mail/a") + Server(2, "../X"));
        DiscoveryResult found = Find();
        Assert.DoesNotContain(found.Warnings, w => w.Code == "settings-damaged");
        Assert.Equal(2, Owners(found).Length);
    }

    [Theory]
    [InlineData("msgFilterRules.dat", "version=\"9\"\n", "text")]
    [InlineData("Inbox.msf", "", "text")]
    [InlineData("msgFilterRules.dat", "version=\"9\"\n", "")]
    [InlineData("Other.txt", "text", "")]
    public void DocumentBesideMail_IsNeverNamed(string beside, string content, string document)
    {
        Write("X/Inbox"); Write("X/" + beside, content); Write("X/Salary.txt", document);
        Write("p/prefs.js", Server(1, "../X"));
        DiscoveryResult found = Find();
        Assert.Equal(["X/Inbox=u1@example.com"], Owners(found));
        Assert.DoesNotContain("Salary", string.Join('\n', [.. found.Sources.Select(s => s.Path), .. found.Warnings.Select(w => w.Path + w.Message), .. found.Skipped.Select(s => s.Path)]));
    }

    [Fact]
    public void EmptyDocument_IsNoMovedMail()
    {
        Write("p/Mail/mx.example.com/Inbox"); Write("X/Salary.txt", "");
        Write("p/prefs.js", Server(1, "../X"));
        Assert.Equal(PlaceResult.NotFound, Assert.Single(Find().AccountNotes).Result);
    }

    [Theory]
    [InlineData("parent.lock")]
    [InlineData("notes.txt")]
    [InlineData("Empty")]
    public void EmptyFileInAProfile_DoesNotHideItsAccounts(string file)
    {
        Write("X/Inbox"); Write("p/" + file, "");
        Write("p/prefs.js", Server(1, "../X"));
        Assert.Equal(["X/Inbox=u1@example.com"], Owners(Find()));
    }

    [Fact]
    public void ProfileWithTheNameOfAStore_IsAProfile()
    {
        Write("Mail/Mail/a/Inbox"); Write("X/Inbox");
        Write("Mail/prefs.js", Server(1, "../X"));
        Assert.Equal(["Mail/Mail/a/Inbox=", "X/Inbox=u1@example.com"], Owners(Find("Mail")));
    }

    [Theory]
    [InlineData("a", "b")]
    [InlineData("b", "a")]
    public void LinkToTheAccountBesideIt_IsReadOnce(string link, string folder)
    {
        Write($"p/Mail/{folder}/Inbox");
        Write("p/prefs.js", Server(1, "Mail/a") + Server(2, "Mail/b"));
        if (!OperatingSystem.IsWindows()) Directory.CreateSymbolicLink(At("p/Mail/" + link), At("p/Mail/" + folder));
        else using (var made = Process.Start(new ProcessStartInfo("cmd", ["/c", "mklink", "/J", At("p/Mail/" + link), At("p/Mail/" + folder)]) { RedirectStandardOutput = true })!)
        {
            made.StandardOutput.ReadToEnd(); made.WaitForExit();
            Assert.Equal(0, made.ExitCode);
        }
        _link = At("p/Mail/" + link);
        DiscoveryResult found = Find();
        Assert.Single(found.Sources);
        Assert.Contains(found.Warnings, w => w.Code == "account-folder-shared");
        Assert.DoesNotContain(found.AccountNotes, n => n.State == FolderState.NoFolder);
    }
}
