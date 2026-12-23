// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>A loss the exporter can see must decide the outcome and say what kind of loss it was, and where.</summary>
public sealed class ExportLossReportingTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
    public void Dispose() => _dir.Delete(true);

    private static void Add(PSTFile file, PSTFolder folder, string subject, string cls = "IPM.Note")
    {
        Note note = Note.CreateNewNote(file, folder.NodeID);
        note.Subject = subject;
        note.PC.SetStringProperty(PropertyID.PidTagMessageClass, cls);
        note.SaveChanges();
        folder.AddMessage(note);
    }

    private string Pst(Action<PSTFile> build)
    {
        string pst = Path.Combine(_dir.FullName, "t.pst");
        PSTFile.CreateEmptyStore(pst);
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            file.BeginSavingChanges();
            build(file);
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
        return pst;
    }

    private static PSTFolder Folder(PSTFile file, string name, int messages, FolderItemTypeName type = FolderItemTypeName.Note)
    {
        PSTFolder folder = file.TopOfPersonalFolders.CreateChildFolder(name, type);
        for (int i = 0; i < messages; i++)
            Add(file, folder, $"{name} {i}", type == FolderItemTypeName.Note ? "IPM.Note" : "IPM.Appointment");
        folder.SaveChanges();
        return folder;
    }

    private ExportReport Run(string pst, IReadOnlySet<uint>? selected = null) =>
        new PstExportRunner().Run(pst, Path.Combine(_dir.FullName, "out"), false, selected: selected);

    [Fact]
    public void SelectingEveryOfferedFolder_StillReportsTheCalendar()
    {
        string pst = Pst(f => { Folder(f, "Inbox", 1); Folder(f, "Calendar", 3, FolderItemTypeName.Appointment); });
        var offered = PstMailReader.InspectFolders(pst).Select(f => f.Id).ToHashSet();

        ExportReport report = Run(pst, offered);

        Assert.Equal("non-mail-folder-excluded", Assert.Single(report.Issues).Code);
        Assert.Equal(RunOutcome.Incomplete, report.Outcome);
    }

    [Theory]
    [InlineData(3, RunOutcome.Incomplete, "folder-count-mismatch")]   // one message is unaccounted for
    [InlineData(1, RunOutcome.Complete, "folder-count-recovered")]    // we exported more than promised
    public void WrongMessageCount_IsOnlyHarmlessWhenNothingCanBeMissing(int stored, RunOutcome outcome, string code)
    {
        string pst = Pst(f =>
        {
            PSTFolder inbox = Folder(f, "Inbox", 2);
            inbox.PC.SetInt32Property(PropertyID.PidTagContentCount, stored);
            inbox.SaveChanges();
        });

        ExportReport report = Run(pst);

        Assert.Equal(2, report.MessagesExported);
        Assert.Equal(code, Assert.Single(report.Issues).Code);
        Assert.Equal(outcome, report.Outcome);
    }

    [Fact]
    public void UnreadableFolderContents_SaysAWholeFolderIsMissingAndWhichOne()
    {
        int offset = 0;
        string pst = Pst(f => { Folder(f, "Readable", 1); Folder(f, "Lost", 5); });
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            PSTFolder lost = file.TopOfPersonalFolders.FindChildFolder("Lost");
            PSTNode table = file.GetNode(new NodeID(NodeTypeName.NID_TYPE_CONTENTS_TABLE, lost.NodeID.nidIndex));
            offset = checked((int)file.FindBlockEntryByBlockID(table.DataTree.RootBlock.BlockID.LookupValue).BREF.ib);
        }
        finally { file.CloseFile(); }
        byte[] bytes = File.ReadAllBytes(pst);
        bytes[offset + 20] ^= 0x55;
        File.WriteAllBytes(pst, bytes);

        ExportReport report = Run(pst);

        Assert.Equal(1, report.MessagesExported);
        FidelityIssue issue = Assert.Single(report.Issues);   // no "recovered" notice beside it
        Assert.Equal("folder-count-unreadable-checksum", issue.Code);
        Assert.Equal(IssueOrigin.Source, issue.Origin);
        using JsonDocument json = JsonDocument.Parse(report.ToJson());
        Assert.Equal(1, json.RootElement.GetProperty("foldersUnreadable").GetInt32());
        JsonElement source = Assert.Single(json.RootElement.GetProperty("sources").EnumerateArray());
        Assert.Equal(issue.SourceReference, source.GetProperty("reference").GetString());
        Assert.Equal("Lost", source.GetProperty("name").GetString());
        Assert.Contains($"{issue.SourceReference}: Lost", report.ToSummary());
        Assert.Contains("Folders unreadable: 1", report.ToSummary());
    }

    [Fact]
    public void FolderNamedAfterAnAddress_IsNotSpelledOutInTheSourceList()
    {
        string pst = Pst(f =>
        {
            PSTFolder folder = Folder(f, "secret@example.com old", 0);
            Add(f, folder, "Contact", "IPM.Contact");
            folder.SaveChanges();
        });
        ExportReport report = Run(pst);
        using JsonDocument json = JsonDocument.Parse(report.ToJson());
        Assert.Equal("[address] old", Assert.Single(json.RootElement.GetProperty("sources").EnumerateArray()).GetProperty("name").GetString());
    }
}
