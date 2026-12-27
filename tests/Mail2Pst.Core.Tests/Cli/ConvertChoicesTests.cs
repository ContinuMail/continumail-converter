// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Mail2Pst.Core.Parsing.Mime;
using PSTFileFormat;
using Xunit;
using static Mail2Pst.Core.Tests.Cli.ExportCommandE2ETests;

namespace Mail2Pst.Core.Tests.Cli;

/// <summary>What the options of `convert` change in the PST.</summary>
public sealed class ConvertChoicesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static string Mail(string status, string subject) =>
        $"From - Mon Jan  1 10:00:00 2024\r\nX-Mozilla-Status: {status}\r\nFrom: a@example.org\r\nTo: b@example.org\r\nDate: Mon, 01 Jan 2024 10:00:00 +0000\r\n" +
        $"Subject: {subject}\r\nMessage-ID: <{subject}@example.org>\r\n\r\nBody\r\n\r\n";

    /// <summary>The subjects in the PST, how many mails have an original, and what the first event says about deleted mail.</summary>
    private async Task<(string Subjects, int Originals, string? Said)> Convert(bool config, params string[] options)
    {
        string local = Directory.CreateDirectory(Path.Combine(_dir, "profile", "Mail", "Local Folders")).FullName, file = Path.Combine(_dir, "c.json");
        File.WriteAllText(Path.Combine(local, "Inbox"), Mail("0001", "Kept") + Mail("0009", "Deleted"));
        File.WriteAllText(file, """{ "keepOriginals": true, "dropExpunged": false, "outputs": [ { "name": "A" } ] }""");
        var run = await RunCliAsync(["convert", "--profile", Path.Combine(_dir, "profile"), "--output", Path.Combine(_dir, Guid.NewGuid().ToString("N")), .. config ? new[] { "--config", file } : [], .. options]);
        Assert.True(run.exit == 0, run.stdout + run.stderr);
        var pst = new PSTFile(Events(run.stdout).Last().GetProperty("outputs")[0].GetString()!);
        try
        {
            PSTFolder inbox = pst.TopOfPersonalFolders.FindChildFolder("Local Folders")?.FindChildFolder("Inbox") ?? pst.TopOfPersonalFolders.FindChildFolder("Inbox");
            var mails = Enumerable.Range(0, inbox.MessageCount).Select(i => inbox.GetMessage(i)).ToList();
            return (string.Join(",", mails.Select(m => m.Subject).Order()), mails.Count(m => m.PC.GetBytesProperty(KeptSource.Property) is not null),
                Events(run.stdout)[0].GetProperty("deletedMail").GetString());
        }
        finally { pst.CloseFile(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachOptionChangesOnlyItsOwnPart(bool config)
    {
        Assert.Equal(("Deleted,Kept", 2, "included"), await Convert(config));
        Assert.Equal(("Deleted,Kept", 0, "included"), await Convert(config, "--no-originals"));
        Assert.Equal(("Kept", 1, "excluded"), await Convert(config, "--no-deleted-mail"));
        Assert.Equal(("Kept", 0, "excluded"), await Convert(config, "--no-originals", "--no-deleted-mail"));
    }

    [Fact]
    public async Task HelpNamesEveryOption()
    {
        var run = await RunCliAsync("convert");
        Assert.Equal(1, run.exit);
        Assert.All(["--no-originals", "--no-deleted-mail", "--no-saved-searches", "--no-todo-bar", "--no-contacts", "--no-appointments", "--no-tasks", "--detached-files-from"],
            (string option) => Assert.Contains("  " + option + " ", run.stderr));
    }
}
