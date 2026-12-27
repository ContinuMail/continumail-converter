// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Reverse;
using Xunit;

namespace Mail2Pst.Core.Tests.Discovery;

public class MsfFolderNameTests : IDisposable
{
    private const string Mail = "From - Tue Dec 23 10:00:00 2026\r\nSubject: a\r\n\r\nx\r\n\r\n";
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private string Folder(string file, string? name = null, string mail = Mail)
    {
        string path = Path.Combine(_dir, file.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, mail);
        if (name is not null) File.WriteAllBytes(path + ".msf", MsfIndexWriter.Build(name));
        return path;
    }

    private void Table(params (string File, string Name)[] folders) => FolderNameTable.Write(Path.Combine(_dir, FolderNameTable.FileName),
        folders.Select(f => new FolderNameEntry(f.File, f.Name, FolderNameTable.FirstMailOf(Path.Combine(_dir, f.File)))));

    private string[] Names(DiscoveryResult found) => found.Sources.Select(s => string.Join(" > ", s.TargetFolderPath)).Order(StringComparer.Ordinal).ToArray();

    [Theory]
    [InlineData("C#")]
    [InlineData("Q1/Q2")]
    [InlineData("CON")]
    [InlineData(" a ")]
    [InlineData("Kunde <a@example.com>")]
    public void Index_GivesTheRealName(string name)
    {
        Folder("C62d93f6b", name);
        DiscoveryResult found = MailTreeDiscovery.Discover(_dir);
        Assert.Equal([name], Names(found));
        Assert.Empty(found.Warnings);
        Assert.Equal(name, found.Sources[0].DisplayName);
        FolderNameValidator.ValidatePath(found.Sources[0].TargetFolderPath);
    }

    // Made by Thunderbird 162. Only the addresses were changed.
    [Fact]
    public void NativeHashedFolder_GetsItsRealName()
    {
        string file = Folder("C62d93f6b");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "msf-folder-name", "thunderbird-hashed-folder.msf"), file + ".msf");
        Assert.Equal(["C#"], Names(MailTreeDiscovery.Discover(_dir)));
    }

    [Fact]
    public void FoldersInside_GetTheNameOfTheOneAround()
    {
        Folder("C62d93f6b", "C#");
        Folder("C62d93f6b.sbd/x", "a;b");
        Assert.Equal(["C#", "C# > a;b"], Names(MailTreeDiscovery.Discover(_dir)));
    }

    [Fact]
    public void SameNameOnTwoFolders_KeepsBoth()
    {
        Folder("Dup"); Folder("Dup (2)", "Dup"); Folder("Dup.sbd/In"); Folder("Dup (2).sbd/In"); Folder("other", "dup");
        DiscoveryResult found = MailTreeDiscovery.Discover(_dir);
        Assert.Equal(5, Names(found).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(["Dup", "Dup", "Dup > In", "Dup > In", "dup"], found.Sources.Select(s => string.Join(" > ", s.TargetFolderPath.Select(FolderSegment.Name))).Order(StringComparer.Ordinal));
        Assert.Equal("Dup", found.Sources.Single(s => s.Path.EndsWith("Dup", StringComparison.Ordinal)).TargetFolderPath[0]);
        Assert.Empty(found.Warnings);
        Assert.All(found.Sources, s => FolderNameValidator.ValidatePath(s.TargetFolderPath));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("garbage")]
    public void LostIndex_UsesTheTableAndSaysSo(string? index)
    {
        string file = Folder("C_");
        if (index is not null) File.WriteAllText(file + ".msf", index);
        Table(("C_", "C#"));
        DiscoveryResult found = MailTreeDiscovery.Discover(_dir);
        Assert.Equal(["C#"], Names(found));
        Assert.Equal("folder-name-recovered", Assert.Single(found.Warnings).Code);
    }

    /// <summary>The user's own name is newer than the table.</summary>
    [Fact]
    public void RenamedInThunderbird_TheNewNameWins()
    {
        Folder("C_");
        Table(("C_", "C#"));
        File.WriteAllBytes(Path.Combine(_dir, "C_.msf"), MsfIndexWriter.Build("Mine"));
        Assert.Equal(["Mine"], Names(MailTreeDiscovery.Discover(_dir)));
    }

    /// <summary>A new folder of the user can get the file name of one that was removed.</summary>
    [Fact]
    public void TableOfAnotherFolder_IsNotUsed()
    {
        Folder("C_");
        Table(("C_", "C#"));
        Folder("C_", mail: "From - Tue Dec 23 10:00:00 2026\r\nSubject: another\r\n\r\nx\r\n\r\n");
        DiscoveryResult found = MailTreeDiscovery.Discover(_dir);
        Assert.Equal(["C_"], Names(found));
        Assert.Equal("folder-name-unverified", Assert.Single(found.Warnings).Code);
    }

    /// <summary>Eight digits can be a number of the user, so they are only mentioned.</summary>
    [Fact]
    public void HashedNameWithoutIndex_IsReported()
    {
        Folder("C62d93f6b"); Folder("Invoice 20261223"); Folder("Ordre 10023456"); Folder("deadbeef");
        DiscoveryResult found = MailTreeDiscovery.Discover(_dir);
        Assert.Equal(["C62d93f6b", "Invoice 20261223", "Ordre 10023456", "deadbeef"], Names(found));
        Assert.Equal(["folder-name-may-differ:Ordre 10023456", "folder-name-may-differ:deadbeef", "folder-name-unverified:C62d93f6b"],
            found.Warnings.Select(w => w.Code + ":" + Path.GetFileName(w.Path)).Order(StringComparer.Ordinal));
    }

    /// <summary>The order of the files must not matter: a folder without an index can come after the one whose index has its name.</summary>
    [Theory]
    [InlineData("bcdf")]
    [InlineData("zzz")]
    public void SameNameAsAPlainFolder_KeepsBoth(string file)
    {
        Folder("Projects"); Folder(file, "Projects"); Folder(file + ".sbd/In"); Folder("Projects.sbd/In");
        DiscoveryResult found = MailTreeDiscovery.Discover(_dir);
        Assert.Equal(4, Names(found).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Empty(found.Warnings);
        string Of(string f) => found.Sources.Single(s => s.Path == Path.Combine(_dir, f.Replace('/', Path.DirectorySeparatorChar))).TargetFolderPath[0];
        Assert.Equal(Of(file), Of(file + ".sbd/In"));
    }

    /// <summary>Thunderbird adds changes at the end of an index. The last name counts.</summary>
    [Fact]
    public void NameAddedToTheIndexLater_Counts()
    {
        string file = Folder("Plain", "Plain");
        File.AppendAllText(file + ".msf", "@$${1{@\n<(A0=New name)>\n[1:^84(^88^A0)]\n@$$}1}@\n");
        Assert.Equal(["New name"], Names(MailTreeDiscovery.Discover(_dir)));
    }

    /// <summary>Thunderbird makes a lost index again without the name, so the name of the file shows. The user did not choose that.</summary>
    [Fact]
    public void IndexMadeAgainWithoutTheName_UsesTheTable()
    {
        string file = Folder("C_", "C#");
        string index = File.ReadAllText(file + ".msf");
        Assert.Contains("(^88^92)", index);
        File.WriteAllText(file + ".msf", index.Replace("(^88^92)", ""));
        Table(("C_", "C#"));
        DiscoveryResult found = MailTreeDiscovery.Discover(_dir);
        Assert.Equal(["C#"], Names(found));
        Assert.Equal("folder-name-recovered", Assert.Single(found.Warnings).Code);
    }

    /// <summary>Here the user may have chosen the name of the file, so nothing is restored, but it is said.</summary>
    [Fact]
    public void IndexWithTheNameOfTheFile_IsReportedWhenTheTableHasAnother()
    {
        Folder("C_", "C_");
        Table(("C_", "C#"));
        DiscoveryResult found = MailTreeDiscovery.Discover(_dir);
        Assert.Equal(["C_"], Names(found));
        Assert.Equal("folder-name-unverified", Assert.Single(found.Warnings).Code);
    }

    [Fact]
    public void NameOfSpaces_IsReported()
    {
        Folder("a", "   ");
        DiscoveryResult found = MailTreeDiscovery.Discover(_dir);
        Assert.Equal(["Folder"], Names(found));
        Assert.Equal("invalid-folder-name", Assert.Single(found.Warnings).Code);
    }

    [Fact]
    public void Messages_HaveNoFolderNames()
    {
        Folder("a", "Kunde\t<a@example.com>"); Folder("Foo"); Folder("Foo.mbox");
        DiscoveryResult found = MailTreeDiscovery.Discover(_dir);
        Assert.Equal(["invalid-folder-name"], found.Warnings.Select(w => w.Code));
        Assert.All(found.Warnings, w => Assert.DoesNotMatch("Kunde|Foo", w.Message));
    }

    [Fact]
    public void FirstMailAboveTheLimit_IsStillKnownAfterMarking()
    {
        string file = Path.Combine(_dir, "big"), body = new('x', 3 << 20);
        File.WriteAllText(file, "From - a\r\nX-Mozilla-Keys: \r\nSubject: a\r\n\r\n" + body);
        string? before = FolderNameTable.FirstMailOf(file);
        File.WriteAllText(file, "From - a\r\nX-Mozilla-Keys: one two three four\r\nSubject: a\r\n\r\n" + body);
        Assert.Equal(before, FolderNameTable.FirstMailOf(file));
    }

    [Fact]
    public void AccountWithTheNameOfAnotherDirectory_StaysApart()
    {
        foreach (string d in new[] { "cmexport-0a1b2c3d", "Local Folders" })
        {
            Directory.CreateDirectory(Path.Combine(_dir, "Mail", d));
            File.WriteAllText(Path.Combine(_dir, "Mail", d, "Archive"), Mail);
        }
        File.WriteAllText(Path.Combine(_dir, "prefs.js"), """
            user_pref("mail.server.server1.directory-rel", "[ProfD]Mail/Local Folders");
            user_pref("mail.server.server1.hostname", "Local Folders");
            user_pref("mail.server.server1.type", "none");
            user_pref("mail.server.server2.directory-rel", "[ProfD]Mail/cmexport-0a1b2c3d");
            user_pref("mail.server.server2.hostname", "cmexport-0a1b2c3d");
            user_pref("mail.server.server2.name", "Local Folders");
            user_pref("mail.server.server2.type", "none");
            """);
        DiscoveryResult found = MailProfileDiscovery.Discover(_dir);
        Assert.Equal(2, Names(found).Distinct().Count());
        Assert.Empty(found.Warnings);
    }

    /// <summary>Thunderbird can hold a name in the language of the user there, but the folder is still the inbox.</summary>
    [Fact]
    public void StandardFolder_KeepsItsName()
    {
        Folder("Inbox", "Indbakke");
        Assert.Equal(["Inbox"], Names(MailTreeDiscovery.Discover(_dir)));
    }

    [Fact]
    public void ExportOfOurs_HasNoAccountAboveItsFolders()
    {
        Directory.CreateDirectory(ThunderbirdProfileWriter.MailRoot(_dir));
        ThunderbirdProfileWriter.Write(_dir, "backup");
        File.WriteAllText(Path.Combine(ThunderbirdProfileWriter.MailRoot(_dir), "Inbox"), Mail);
        DiscoveryResult found = MailProfileDiscovery.Discover(_dir);
        Assert.Equal(["Inbox"], Names(found));
        Assert.Equal("thunderbird-profile", found.Layout);
    }

    /// <summary>Thunderbird names the directory after the host, which nobody has seen. The user knows the name of the account.</summary>
    [Fact]
    public void ExportOfOurs_InAProfile_HasTheNameOfItsAccount()
    {
        string account = Path.Combine(_dir, "Mail", "cmexport-0a1b2c3d");
        Directory.CreateDirectory(account);
        Directory.CreateDirectory(Path.Combine(_dir, "Mail", "Local Folders"));
        File.WriteAllText(Path.Combine(account, "Inbox"), Mail);
        File.WriteAllText(Path.Combine(_dir, "Mail", "Local Folders", "Inbox"), Mail);
        File.WriteAllText(Path.Combine(_dir, "prefs.js"), """
            user_pref("mail.server.server1.directory-rel", "[ProfD]Mail/Local Folders");
            user_pref("mail.server.server1.hostname", "Local Folders");
            user_pref("mail.server.server1.type", "none");
            user_pref("mail.server.server2.directory-rel", "[ProfD]Mail/cmexport-0a1b2c3d");
            user_pref("mail.server.server2.hostname", "cmexport-0a1b2c3d");
            user_pref("mail.server.server2.name", "Work 2024/25");
            user_pref("mail.server.server2.type", "none");
            """);
        DiscoveryResult found = MailProfileDiscovery.Discover(_dir);
        Assert.Equal(["Local Folders > Inbox", "Work 2024/25 > Inbox"], Names(found));
        Assert.Contains("Work 2024/25", found.Accounts.Select(a => a.FolderSegment));
    }

    [Fact]
    public void TwoExportsOfOnePst_StayApart()
    {
        var prefs = new StringBuilder();
        foreach (string id in new[] { "0a1b2c3d", "4e5f6071" })
        {
            string account = Directory.CreateDirectory(Path.Combine(_dir, "Mail", "cmexport-" + id)).FullName;
            File.WriteAllText(Path.Combine(account, "Inbox"), Mail);
            foreach (var (key, value) in new[] { ("directory-rel", "[ProfD]Mail/cmexport-" + id), ("hostname", "cmexport-" + id), ("name", "backup"), ("type", "none") })
                prefs.Append($"user_pref(\"mail.server.s{id}.{key}\", \"{value}\");\n");
        }
        File.WriteAllText(Path.Combine(_dir, "prefs.js"), prefs.ToString());
        DiscoveryResult found = MailProfileDiscovery.Discover(_dir);
        Assert.Equal(2, Names(found).Distinct().Count());
        Assert.All(found.Sources, s => Assert.Equal("backup", FolderSegment.Name(s.TargetFolderPath[0])));
    }

    /// <summary>Thunderbird silently drops an account whose type, host and user another one has, and its mail is then not seen.</summary>
    [Fact]
    public void EveryExport_HasAHostOfItsOwn()
    {
        string[] hosts = [.. new[] { "a", "b" }.Select(name =>
        {
            string output = Directory.CreateDirectory(Path.Combine(_dir, name)).FullName;
            ThunderbirdProfileWriter.Write(output, "same");
            return Assert.Single(Mail2Pst.Core.Msf.PrefsAccountReader.Read(Path.Combine(output, "prefs.js"))).Value.Host!;
        })];
        Assert.NotEqual(hosts[0], hosts[1]);
        Assert.All(hosts, h => Assert.StartsWith("cmexport-", h));
    }
}
