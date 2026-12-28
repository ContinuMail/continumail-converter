// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System.Linq;
using System.IO;
using System;
using Mail2Pst.Core.Msf;
using Xunit;

namespace Mail2Pst.Core.Tests.Msf;

public class PrefsAccountReaderTests
{
    private const string Prefs = @"
user_pref(""mail.server.server1.directory-rel"", ""[ProfD]ImapMail/imap.example.com"");
user_pref(""mail.server.server1.hostname"", ""imap.example.com"");
user_pref(""mail.server.server1.type"", ""imap"");
user_pref(""mail.server.server1.userName"", ""alice@example.com"");
user_pref(""mail.account.account1.server"", ""server1"");
user_pref(""mail.account.account1.identities"", ""id1"");
user_pref(""mail.identity.id1.useremail"", ""alice@example.com"");
user_pref(""mail.server.server2.directory-rel"", ""[ProfD]Mail/Local Folders"");
user_pref(""mail.server.server2.type"", ""none"");
";

    /// <summary>The address of a login is one of the user, also when no identity has it. That of a shared calendar is not.</summary>
    [Fact]
    public void OwnAddresses_AreThoseOfIdentitiesAndLogins()
    {
        string dir = System.IO.Directory.CreateTempSubdirectory().FullName;
        try
        {
            System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "prefs.js"), """
                user_pref("mail.identity.id1.useremail", "me@example.org");
                user_pref("mail.server.server1.userName", "login@example.com");
                user_pref("mail.server.server2.userName", "nobody");
                user_pref("calendar.registry.5c0e.username", "calendar@example.net");
                user_pref("calendar.registry.5c0e.name", "colleague@example.net");
                user_pref("calendar.registry.5c0e.uri", "https://example.com/colleague@example.net/");
                """);
            Assert.Equal(["calendar@example.net", "login@example.com", "me@example.org"], System.Linq.Enumerable.Order(PrefsAccountReader.OwnAddresses(dir)));
        }
        finally { System.IO.Directory.Delete(dir, true); }
    }

    [Fact]
    public void ParseText_ResolvesIdentityEmail()
    {
        var map = PrefsAccountReader.ParseText(Prefs);
        var a = map["imapmail/imap.example.com"];
        Assert.Equal("alice@example.com", a.Email);
        Assert.Equal("imap.example.com", a.Host);
        Assert.Equal(AddressResolution.Identity, a.Resolution);
    }

    [Fact]
    public void ParseText_LocalFolders_IsLocalNotFailure()
    {
        var map = PrefsAccountReader.ParseText(Prefs);
        var a = map["mail/local folders"];
        Assert.Null(a.Email);
        Assert.Equal(AddressResolution.LocalFolders, a.Resolution);
    }

    [Fact]
    public void ParseText_AbsoluteDirectory_AndImapNoIdentity_IsNotFound()
    {
        var map = PrefsAccountReader.ParseText(
            "user_pref(\"mail.server.server1.directory\", \"C:\\\\x\\\\ImapMail\\\\imap.other.test\");\n" +
            "user_pref(\"mail.server.server1.type\", \"imap\");\n" +
            "user_pref(\"mail.server.server1.hostname\", \"imap.other.test\");\n");
        Assert.True(map.ContainsKey("imapmail/imap.other.test"));
        Assert.Equal(AddressResolution.NotFound, map["imapmail/imap.other.test"].Resolution); // imap, no identity
    }

    [Fact]
    public void ParseText_UnescapesIdentityEmail()
    {
        var map = PrefsAccountReader.ParseText(
            "user_pref(\"mail.server.server1.directory-rel\", \"[ProfD]ImapMail/x\");\n" +
            "user_pref(\"mail.server.server1.type\", \"imap\");\n" +
            "user_pref(\"mail.account.account1.server\", \"server1\");\n" +
            "user_pref(\"mail.account.account1.identities\", \"id1\");\n" +
            "user_pref(\"mail.identity.id1.useremail\", \"al\\u00e6ce@example.com\");\n");
        Assert.Equal("alæce@example.com", map["imapmail/x"].Email);
    }

    /// <summary>For mail on another drive Thunderbird writes a relative path that leads nowhere, and uses the other setting itself.</summary>
    [Theory]
    [InlineData("[ProfD]../../../../D:/TB/Mail/pop.example.com", "D:\\TB\\Mail\\pop.example.com", @"D:\TB\Mail\pop.example.com")]
    [InlineData("[ProfD]../../../../D:/TB/Mail/pop.example.com", null, "D:/TB/Mail/pop.example.com")]
    [InlineData("[ProfD]UPnas/mail/pop.example.com", "\\\\nas\\mail\\pop.example.com", @"\\nas\mail\pop.example.com")]
    [InlineData("[ProfD]UPnas/mail/pop.example.com", null, @"\\nas\mail\pop.example.com")]
    [InlineData("[ProfD]../Moved/pop.example.com", "E:\\Old\\pop.example.com", "Moved")]
    public void The_place_of_moved_mail_is_the_one_of_Thunderbird(string relative, string? absolute, string expected)
    {
        if (relative.Contains("UP") && !OperatingSystem.IsWindows()) return;      // only Windows has places without a common root
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string profile = Directory.CreateDirectory(Path.Combine(root, "Profile")).FullName, prefs = Path.Combine(profile, "prefs.js");
            relative = relative.Replace("UP", string.Concat(Enumerable.Repeat("../", profile.Split('\\').Length)));
            string[] lines = [.. absolute is null ? Array.Empty<string>() : [$"user_pref(\"mail.server.server1.directory\", \"{absolute.Replace("\\", "\\\\")}\");"],
                $"user_pref(\"mail.server.server1.directory-rel\", \"{relative}\");", "user_pref(\"mail.server.server1.type\", \"pop3\");"];
            if (expected == "Moved") expected = Path.Combine(root, "Moved", "pop.example.com");
            foreach (var order in new[] { lines, lines.Reverse().ToArray() })
            {
                File.WriteAllLines(prefs, order);
                Assert.Equal(expected, Assert.Single(PrefsAccountReader.Read(prefs)).Value.Place);
            }
        }
        finally { Directory.Delete(root, true); }
    }
}
