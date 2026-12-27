// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using PSTFileFormat;
using Xunit;
using static Mail2Pst.Core.Tests.Cli.ExportCommandE2ETests;

namespace Mail2Pst.Core.Tests.Cli;

public sealed class AcceptCommandE2ETests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    public void Dispose() => _root.Delete(true);
    private string At(params string[] path) => Path.Combine(path.Prepend(_root.FullName).ToArray());

    private static string Mbox(int count)
    {
        var text = new StringBuilder();
        for (int i = 0; i < count; i++)
            text.Append("From a@example.com Mon Jan  1 10:00:00 2024\r\nFrom: a@example.com\r\nDate: Mon, 01 Jan 2024 10:00:00 +0000\r\n")
                .Append("Subject: ").Append(i).Append("\r\n\r\n").Append('x', 400).Append("\r\n\r\n");
        return text.ToString();
    }

    private string[] ConvertArgs(int messages)
    {
        File.WriteAllText(At("in.mbox"), Mbox(messages));
        File.WriteAllText(At("config.json"), JsonSerializer.Serialize(new { outputs = new[] { new { name = "Mail", maxSizeMB = 1000,
            sources = new[] { new { type = "mbox", path = At("in.mbox") } } } } }));
        return new[] { "convert", "--config", At("config.json"), "--output", At("out") };
    }

    private string DamagedPst()
    {
        string pst = At("damaged.pst");
        PSTFile.CreateEmptyStore(pst);
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        int offset = 0;
        try
        {
            file.BeginSavingChanges();
            var folder = file.TopOfPersonalFolders.CreateChildFolder("Inbox", FolderItemTypeName.Note);
            foreach (string subject in new[] { "Lost", "Kept" })
            {
                var note = Note.CreateNewNote(file, folder.NodeID);
                note.Subject = subject;
                note.PC.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.Note");
                note.SaveChanges();
                folder.AddMessage(note);
                if (subject == "Lost") offset = 1;
            }
            folder.SaveChanges();
            file.EndSavingChanges();
            var lost = ((MailFolder)PSTFolder.GetFolder(file, folder.NodeID)).GetNote(0);
            offset = checked((int)file.FindBlockEntryByBlockID(lost.DataTree.RootBlock.BlockID.LookupValue).BREF.ib);
        }
        finally { file.CloseFile(); }
        byte[] bytes = File.ReadAllBytes(pst);
        bytes[offset] ^= 1;
        File.WriteAllBytes(pst, bytes);
        return pst;
    }

    [Fact]
    public async Task DamagedSource_IsHeldBack_UntilAccepted()
    {
        var run = await RunCliAsync("export", "--input", DamagedPst(), "--output", At("mail"));
        Assert.Equal(3, run.exit);
        JsonElement last = Events(run.stdout).Last();
        string partial = last.GetProperty("partial").GetString()!;
        Assert.False(Directory.Exists(At("mail")));
        Assert.Empty(last.GetProperty("outputs").EnumerateArray());
        Assert.True(File.Exists(Path.Combine(partial, "mail", "Mail", "ContinuMail", "Inbox")));

        var accept = await RunCliAsync("accept", "--partial", partial);
        Assert.Equal(0, accept.exit);
        JsonElement accepted = Assert.Single(Events(accept.stdout));
        Assert.Equal("accepted", accepted.GetProperty("type").GetString());
        Assert.Equal(At("mail (partial)"), Assert.Single(accepted.GetProperty("outputs").EnumerateArray()).GetString());
        Assert.Contains("Subject: Kept", File.ReadAllText(At("mail (partial)", "Mail", "ContinuMail", "Inbox")));
        Assert.False(Directory.Exists(partial));
        using var report = JsonDocument.Parse(File.ReadAllText(last.GetProperty("report").GetString()!));
        Assert.True(report.RootElement.GetProperty("acceptedPartial").GetBoolean());
        Assert.Equal("source-damaged", report.RootElement.GetProperty("outcome").GetString());

        accept = await RunCliAsync("accept", "--partial", partial);
        Assert.Equal(1, accept.exit);
        Assert.NotEqual("", accept.stderr);
    }

    [Fact]
    public async Task ExistingReports_AreKept()
    {
        Directory.CreateDirectory(At("out"));
        File.WriteAllText(At("out", "conversion-report.json"), "original");
        File.WriteAllText(At("out", "conversion-report-2.txt"), "original");
        var run = await RunCliAsync(ConvertArgs(1));
        Assert.Equal(0, run.exit);
        Assert.Equal(At("out", "conversion-report-3.json"), Events(run.stdout).Last().GetProperty("report").GetString());
        Assert.True(File.Exists(At("out", "conversion-report-3.txt")));
        Assert.Equal("original", File.ReadAllText(At("out", "conversion-report.json")));
        Assert.Equal("original", File.ReadAllText(At("out", "conversion-report-2.txt")));
        Assert.False(File.Exists(At("out", "conversion-report-2.json")));
    }

    private static void KillAtFirstProgress(string[] args)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardInput = true, UseShellExecute = false,
            WorkingDirectory = CliE2EProcess.RepoRoot() };
        start.ArgumentList.Add(CliE2EProcess.CliDllPath());
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using Process process = Process.Start(start)!;
        while (process.StandardOutput.ReadLine() is { } line)
            if (line.Contains("\"type\":\"progress\""))
            {
                process.Kill();
                process.WaitForExit();
                return;
            }
        Assert.Fail("no progress event before the run ended");
    }

    [Fact]
    public async Task KilledDuringConvert_LeavesNoFinalName()
    {
        string[] args = ConvertArgs(2000);
        KillAtFirstProgress(args);
        Assert.Empty(Directory.GetFiles(At("out")));
        string leftover = Assert.Single(Directory.GetDirectories(At("out")));
        Assert.Contains("Running", File.ReadAllText(Path.Combine(leftover, "state.json")));

        ConvertArgs(1);
        var retry = await RunCliAsync(args);
        Assert.Equal(0, retry.exit);
        Assert.Equal(leftover, Assert.Single(Events(retry.stdout).Last().GetProperty("leftovers").EnumerateArray()).GetString());
        Assert.True(File.Exists(Path.Combine(leftover, "state.json")));
        Assert.True(File.Exists(At("out", "Mail.pst")));
    }

    [Fact]
    public async Task KilledDuringExport_LeavesNoFinalName()
    {
        Assert.Equal(0, (await RunCliAsync(ConvertArgs(2000))).exit);
        string[] args = { "export", "--input", At("out", "Mail.pst"), "--output", At("mail") };
        KillAtFirstProgress(args);
        Assert.False(Directory.Exists(At("mail")));
        string leftover = Assert.Single(Directory.GetDirectories(_root.FullName, "mail.partial-*"));
        Assert.Contains("Running", File.ReadAllText(Path.Combine(leftover, "state.json")));

        var retry = await RunCliAsync(args);
        Assert.Equal(leftover, Assert.Single(Events(retry.stdout).Last().GetProperty("leftovers").EnumerateArray()).GetString());
        Assert.True(File.Exists(At("mail", "Mail", "ContinuMail", "in")));
    }

    [Fact]
    public async Task ReportCannotBeSaved_StillNamesTheWithheldFolder()
    {
        if (!OperatingSystem.IsWindows()) return;
        string[] args = ConvertArgs(1);
        // One header is over the reader's limit, so the output is withheld.
        File.AppendAllText(At("in.mbox"), "From a@example.com Mon Jan  1 10:00:00 2024\r\nX-Long: " + new string('a', 17_000_000) + "\r\n\r\nx\r\n");
        var folder = Directory.CreateDirectory(At("out"));
        var security = folder.GetAccessControl();
        var rule = new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!,
            System.Security.AccessControl.FileSystemRights.CreateFiles, System.Security.AccessControl.AccessControlType.Deny);
        security.AddAccessRule(rule);   // files directly in this folder only, not in new subfolders
        folder.SetAccessControl(security);
        try
        {
            var run = await RunCliAsync(args);
            Assert.Equal(1, run.exit);
            JsonElement last = Events(run.stdout).Last();
            Assert.Equal(Assert.Single(Directory.GetDirectories(At("out"))), last.GetProperty("partial").GetString());
        }
        finally { security.RemoveAccessRule(rule); folder.SetAccessControl(security); }
    }

    [Fact]
    public async Task Accept_WithoutAFolder_ExplainsItself()
    {
        var run = await RunCliAsync("accept");
        Assert.Equal(1, run.exit);
        Assert.Contains("--partial", run.stderr);
    }
}
