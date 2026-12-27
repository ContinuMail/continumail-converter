// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>Thunderbird cannot show every place that a PST has. What was put elsewhere goes back to where it was.</summary>
public sealed class FolderPlaceRoundTripTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
    public void Dispose() => _dir.Delete(true);

    private static void Add(PSTFile file, PSTFolder folder, string subject)
    {
        Note note = Note.CreateNewNote(file, folder.NodeID);
        note.Subject = subject;
        note.PC.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.Note");
        note.SaveChanges();
        folder.AddMessage(note);
    }

    private string Mail => ThunderbirdProfileWriter.MailRoot(Path.Combine(_dir.FullName, "out"));

    private string[] Export(Action<PSTFile> build)
    {
        string pst = Path.Combine(_dir.FullName, "t.pst");
        PSTFile.CreateEmptyStore(pst);
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        file.BeginSavingChanges();
        build(file);
        file.EndSavingChanges();
        file.CloseFile();
        ExportReport report = new PstExportRunner().Run(pst, Path.Combine(_dir.FullName, "out"), true);
        if (report.StagedIn is { } staged) Directory.Move(Path.Combine(staged, "out"), Path.Combine(_dir.FullName, "out"));
        return Tree(pst);
    }

    private string[] Import(params string[] prefix)
    {
        var config = ConfigFromDiscovery.Build(MailTreeDiscovery.Discover(Mail, prefix));
        var report = new ConversionRunner().Run(config, Directory.CreateDirectory(Path.Combine(_dir.FullName, Guid.NewGuid().ToString("N"))).FullName);
        Assert.Equal(RunOutcome.Complete, report.Outcome);
        return Tree(Assert.Single(report.OutputFiles));
    }

    // Every folder with its mail, without the empty ones that each new PST has.
    private static string[] Tree(string pst)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            var found = new List<string>();
            void Visit(PSTFolder folder, string path)
            {
                string mail = string.Join(",", Enumerable.Range(0, folder.MessageCount).Select(i => folder.GetMessage(i).PC.GetStringProperty(PropertyID.PidTagSubject).TrimStart('\u0001')));
                if (path is not ("/Deleted Items" or "/Search Folders") || mail.Length > 0) found.Add(path + ":" + mail);
                foreach (PSTFolder child in folder.GetChildFolders()) Visit(child, path + "/" + child.DisplayName);
            }
            Visit(file.TopOfPersonalFolders, "");
            return found.Order(StringComparer.Ordinal).ToArray();
        }
        finally { file.CloseFile(); }
    }

    private static PSTFolder Deep(PSTFile file, int levels, Func<int, string> name, Func<int, bool> mail)
    {
        PSTFolder folder = file.TopOfPersonalFolders;
        for (int i = 1; i <= levels; i++)
        {
            folder = folder.CreateChildFolder(name(i), FolderItemTypeName.Note);
            if (mail(i)) Add(file, folder, $"m{i}");
            folder.SaveChanges();
        }
        return folder;
    }

    [Theory]
    [InlineData(27, "Level {0}")]
    [InlineData(27, "Same")]
    [InlineData(60, "Q/{0}: a rather long name")]
    public void DeepFolders_GoBackToTheirPlace(int levels, string name)
    {
        string[] before = Export(f =>
        {
            PSTFolder last = Deep(f, levels, i => string.Format(name, i), i => i % 3 != 0);
            foreach (string twin in new[] { "Twin", "Twin" })
            {
                PSTFolder child = last.CreateChildFolder(twin, FolderItemTypeName.Note);
                Add(f, child, "t");
                child.SaveChanges();
            }
        });
        Assert.Equal(levels + 3, before.Length);
        Assert.Equal(before, Import());
        Assert.Equal(before.Select(p => "/Account" + p).Append(":").Order(StringComparer.Ordinal), Import("Account"));
    }

    [Fact]
    public void MailAtTheTop_GoesBackToTheTop()
    {
        string[] before = Export(f =>
        {
            PSTFolder top = f.TopOfPersonalFolders;
            Add(f, top, "a"); Add(f, top, "b");
            top.SaveChanges();
            Deep(f, 1, _ => "Root Mail", _ => true);
        });
        Assert.Equal(["/Root Mail:m1", ":a,b"], before);
        Assert.Equal(before, Import());
        Assert.Equal(["/Account/Root Mail:m1", "/Account:a,b", ":"], Import("Account"));
    }

    // Where the user has put something counts more than where it was.
    [Fact]
    public void WhatTheUserMovedOrReplaced_StaysThere()
    {
        Export(f =>
        {
            PSTFolder top = f.TopOfPersonalFolders;
            Add(f, top, "a");
            top.SaveChanges();
            Deep(f, 22, i => $"L{i}", _ => true);
        });
        var deep = Directory.GetFiles(Mail, "*", SearchOption.AllDirectories).Where(p => !p.EndsWith(".msf", StringComparison.Ordinal)).ToDictionary(p => MailIn(p) ?? p);
        File.Move(deep["m22"], Path.Combine(Mail, "Moved"));
        File.Delete(deep["m22"] + ".msf");
        File.WriteAllText(deep["a"], File.ReadAllText(deep["a"]).Replace("Subject: a", "Subject: new"));
        string[] after = Import();
        Assert.Contains("/Moved:m22", after);
        Assert.Contains("/Root Mail:new", after);
        Assert.Contains(after, p => p.EndsWith("/L20/L21:m21", StringComparison.Ordinal));
        Assert.Contains(":", after);
    }

    private static string? MailIn(string path) => File.ReadLines(path).FirstOrDefault(l => l.StartsWith("Subject: ", StringComparison.Ordinal))?[9..];

    // A folder that was moved away takes the place with it: what lay in it stays where Thunderbird shows it.
    [Fact]
    public void FolderWhoseParentIsGone_StaysWhereItIs()
    {
        Export(f => Deep(f, 21, i => $"L{i}", _ => true));
        var files = Directory.GetFiles(Mail, "*", SearchOption.AllDirectories).Where(p => !p.EndsWith(".msf", StringComparison.Ordinal)).ToDictionary(p => MailIn(p) ?? p);
        File.Delete(files["m20"]);
        File.Delete(files["m20"] + ".msf");
        Assert.Contains(Import(), p => p.EndsWith("/L19/L21:m21", StringComparison.Ordinal));
    }
}
