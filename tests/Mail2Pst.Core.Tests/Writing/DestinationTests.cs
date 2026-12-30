// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Mail2Pst.Core.Writing;
using Xunit;
using static Mail2Pst.Core.Tests.Cli.ExportCommandE2ETests;

namespace Mail2Pst.Core.Tests.Writing;

/// <summary>What is wrong with the place for the result is said before the work starts, and with the next step.</summary>
public sealed class DestinationTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cm-dest-").FullName;
    public void Dispose()
    {
        Destination.Look.Value = null;
        Directory.Delete(_dir, true);
    }

    private string Profile()
    {
        string profile = Path.Combine(_dir, "profile");
        Directory.CreateDirectory(Path.Combine(profile, "Mail", "a"));
        File.WriteAllText(Path.Combine(profile, "prefs.js"), "user_pref(\"mail.shell.checkDefaultClient\", false);\n");
        File.WriteAllText(Path.Combine(profile, "Mail", "a", "Inbox"), "From - Tue Dec 23 10:00:00 2026\r\nFrom: bo@example.org\r\nSubject: a\r\n\r\nx\r\n");
        return profile;
    }

    [Theory]
    [InlineData("")]
    [InlineData("out")]
    [InlineData("Mail/a/new/out")]
    public async Task InsideAProfile_IsRefused_AndNothingIsAdded(string place)
    {
        string profile = Profile();
        string[] before = Directory.GetFileSystemEntries(profile, "*", SearchOption.AllDirectories);
        var run = await RunCliAsync("convert", "--profile", profile, "--output", Path.Combine(profile, place));
        Assert.Equal(1, run.exit);
        Assert.Contains("Choose a folder outside it", run.stderr);
        Assert.Equal(before, Directory.GetFileSystemEntries(profile, "*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("out ")]
    [InlineData("out.")]
    public async Task NameThatWindowsShortens_IsOnePlaceForAllFiles(string name)
    {
        if (!OperatingSystem.IsWindows()) return;
        var run = await RunCliAsync("convert", "--profile", Profile(), "--output", _dir + "\\" + name);
        Assert.Equal(0, run.exit);
        Assert.Equal(["conversion-report.json", "conversion-report.txt", "profile.pst"], Directory.GetFiles(Path.Combine(_dir, "out")).Select(f => Path.GetFileName(f)).Order());
    }

    [Fact]
    public void DriveThatIsNotThere_IsSaid()
    {
        if (!OperatingSystem.IsWindows()) return;
        char free = "ZYXWVUTSRQ".First(c => !Directory.Exists(c + ":\\"));
        Assert.Contains("Connect it", Assert.ThrowsAny<IOException>(() => Destination.Check(free + @":\out", 0)).Message);
    }

    [Fact]
    public void Space_IsRefusedOnlyWhenItIsCertainlyTooLittle()
    {
        Destination.Look.Value = _ => new("NTFS", 3L << 30);
        Assert.Contains("3 GB free, and at least 4 GB needed", Assert.ThrowsAny<IOException>(() => Destination.Check(Path.Combine(_dir, "new", "out"), 4L << 30)).Message);
        Assert.Equal(Path.Combine(_dir, "out"), Destination.Check(Path.Combine(_dir, "out"), 3L << 30));
        Assert.Equal(Path.Combine(_dir, "out"), Destination.Check(Path.Combine(_dir, "out"), 0));
        Destination.Look.Value = _ => null;       // nobody can tell
        Destination.Check(_dir, long.MaxValue);
    }

    [Theory]
    [InlineData("FAT32", true)]
    [InlineData("exFAT", false)]
    [InlineData("NTFS", false)]
    public void FullDisk_NamesTheLimitOfTheDrive(string format, bool limited)
    {
        Destination.Look.Value = _ => new(format, 1);
        Assert.Equal(limited, Destination.IsFat(_dir));
        var full = new IOException("x", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28);
        string text = Destination.Explain(full, _dir, "Failed.");
        Assert.Contains("disk is full", text);
        Assert.Equal(limited, text.Contains("FAT32"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("new/A.pst")]
    public void AFolderWithoutTheRightToWrite_IsNamed(string below)
    {
        string closed = Directory.CreateDirectory(Path.Combine(_dir, "closed")).FullName, path = Path.Combine(closed, below);
        var denied = new UnauthorizedAccessException();
        // Another file was refused, so the place for the result is not to blame.
        Assert.DoesNotContain(closed, Destination.Explain(denied, path, "Failed."));
        Close(closed, true);
        try
        {
            if (!OperatingSystem.IsWindows() && Environment.UserName == "root") return;
            Assert.Equal($"Failed. There is no permission to write in “{closed}”. Choose another folder.", Destination.Explain(denied, path, "Failed."));
        }
        finally { Close(closed, false); }
        Assert.Empty(Directory.GetFileSystemEntries(closed));
    }

    internal static void Close(string folder, bool close)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute | (close ? 0 : UnixFileMode.UserWrite));
            return;
        }
        using var icacls = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("icacls",
            close ? [folder, "/deny", "*S-1-1-0:(WD,AD)"] : [folder, "/remove:d", "*S-1-1-0"]) { CreateNoWindow = true, RedirectStandardOutput = true })!;
        icacls.StandardOutput.ReadToEnd();
        icacls.WaitForExit();
        Assert.Equal(0, icacls.ExitCode);
    }

    [Fact]
    public void ThisDisk_CanBeRead()
    {
        Assert.ThrowsAny<IOException>(() => Destination.Check(_dir, long.MaxValue));
        Assert.False(Destination.IsFat(_dir));
    }

    /// <summary>Other programs have a file "prefs.js" too. Settings of Thunderbird that are damaged still count.</summary>
    [Theory]
    [InlineData("export const colour = 'red';\n", false)]
    [InlineData("", false)]
    [InlineData("user_pref(\"mail.accountmanager.accounts\", \"acc", true)]
    public void SettingsOfAnotherProgram_AreNoProfile(string text, bool refused)
    {
        string project = Directory.CreateDirectory(Path.Combine(_dir, "project")).FullName;
        File.WriteAllText(Path.Combine(project, "prefs.js"), text);
        Exception? error = Record.Exception(() => Destination.Check(Path.Combine(project, "out"), 0));
        Assert.Equal(refused, error is IOException);
    }
}
