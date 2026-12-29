// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using Mail2Pst.Core;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;
using Mail2Pst.Core.Mork;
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
            Add(file, folder, $"{name} {i}", type == FolderItemTypeName.Note ? "IPM.Note" : "IPM.StickyNote");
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

        Assert.Equal(("notes-left-out", 3), Assert.Single(report.Issues.Select(i => (i.Code, i.Count))));
        Assert.Equal(RunOutcome.SourceIncomplete, report.Outcome);
    }

    /// <summary>Who takes some of the mail folders has chosen. Then the calendar is no loss, but the report still names it.</summary>
    [Fact]
    public void SelectingSomeFolders_FinishesWithoutTheCalendar()
    {
        string pst = Pst(f => { Folder(f, "Inbox", 1); Folder(f, "Other", 1); Folder(f, "Calendar", 3, FolderItemTypeName.Appointment); });
        var one = PstMailReader.InspectFolders(pst).Where(f => f.Path[^1] == "Inbox").Select(f => f.Id).ToHashSet();

        ExportReport report = Run(pst, one);

        Assert.Equal(("notes-left-out", IssueOrigin.Notice), Assert.Single(report.Issues.Select(i => (i.Code, i.Origin))));
        Assert.Equal(RunOutcome.Complete, report.Outcome);
        Assert.Single(report.MboxFiles);
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    public void EmptyFoldersLeftOut_AreCounted(bool include, int count)
    {
        string pst = Pst(f => { Folder(f, "Full", 1); Folder(f, "Empty", 0); Folder(f, "Also empty", 0); });
        ExportReport report = new PstExportRunner().Run(pst, Path.Combine(_dir.FullName, "out"), include);
        Assert.Equal(RunOutcome.Complete, report.Outcome);
        Assert.Equal(count, report.Issues.Where(i => i.Code == "empty-folders-omitted").Sum(i => i.Count));
    }

    // Thunderbird on Windows stops the whole import at the first path above 259 characters.
    [Theory]
    [InlineData(20, false)]
    [InlineData(230, true)]
    public void PlaceThatIsTooLongForAnImport_IsReported(int length, bool reported)
    {
        string output = _dir.FullName;
        while (output.Length < length) output = Path.Combine(output, new string('d', 40));
        ExportReport report = new PstExportRunner().Run(Pst(f => Folder(f, "Inbox", 1)), output == _dir.FullName ? Path.Combine(output, "out") : output, false);
        Assert.Equal(RunOutcome.Complete, report.Outcome);
        Assert.Equal(reported && OperatingSystem.IsWindows(), report.Issues.Any(i => i.Code == "export-path-too-long"));
    }

    [Fact]
    public void ChangedNames_StandInTheIndexAndTheTable()
    {
        string[] names = ["Q1/Q2: plan?", "CON", ".hidden", "#Projects", "Old~", "rules.dat", "a@example.com?"];
        ExportReport report = Run(Pst(f => { foreach (string name in names.Append("budget.dat")) Folder(f, name, 1); }));
        Assert.Equal(RunOutcome.Complete, report.Outcome);
        Assert.Equal(("folder-name-after-opening", IssueOrigin.Notice), (Assert.Single(report.Issues).Code, report.Issues[0].Origin));
        string mail = ThunderbirdProfileWriter.MailRoot(report.OutputRoot);
        Assert.Equal(names.Order(StringComparer.Ordinal), Directory.GetFiles(mail, "*.msf").Select(NameIn).Order(StringComparer.Ordinal));
        var table = FolderNameTable.Read(Path.Combine(mail, FolderNameTable.FileName))!;
        Assert.Equal(names.Order(StringComparer.Ordinal), table.Values.Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.All(table.Values, t => Assert.Equal((t.Name, t.FirstMail), (NameIn(Path.Combine(mail, t.File + ".msf")), FolderNameTable.FirstMailOf(Path.Combine(mail, t.File)))));
        Assert.All(report.Warnings, w => Assert.DoesNotContain("Projects", w));

        using var json = JsonDocument.Parse(report.ToJson());
        var folders = json.RootElement.GetProperty("folders").EnumerateArray()
            .Select(f => (f.GetProperty("source").GetString(), f.GetProperty("file").GetString(), f.GetProperty("renamed").GetBoolean())).ToList();
        Assert.Equal(8, folders.Count);
        Assert.Contains(("Q1/Q2: plan?", "Mail/ContinuMail/Q1 Q2_ plan_", true), folders);
        Assert.Contains(("#Projects", "Mail/ContinuMail/_Projects", true), folders);
        Assert.Contains(("budget.dat", "Mail/ContinuMail/budget.dat", false), folders);
        Assert.Contains(folders, f => f.Item1 == "[address]");
        Assert.All(folders, f => Assert.True(File.Exists(Path.Combine(report.OutputRoot, f.Item2!))));
    }

    [Fact]
    public void TwoFoldersWithOneName_AreTwoFiles()
    {
        ExportReport report = Run(Pst(f => { Folder(f, "Projects", 1); Folder(f, "Projects", 2); }));
        Assert.Equal(new[] { 1, 2 }, report.MboxFiles.Select(m => new Mail2Pst.Core.Parsing.MboxParser().Parse(m).Count()));
        Assert.Equal("folder-name-after-opening", Assert.Single(report.Issues).Code);
        Assert.Equal("Projects", NameIn(report.MboxFiles[1] + ".msf"));
    }

    private static string NameIn(string index) =>
        MorkReader.ParseSharedReadWrite(index).TryGetSingleTable("ns:msg:db:row:scope:dbfolderinfo:all", "ns:msg:db:table:kind:dbfolderinfo", out MorkTable info)
            ? info.Rows["1"].Cells["folderName"] : "";

    /// <summary>Thunderbird imports the output as an account of its own. Named as Local Folders it would delete the indexes.</summary>
    [Fact]
    public void Prefs_DoNotNameALocalFoldersAccount()
    {
        ExportReport report = Run(Pst(f => Folder(f, "Inbox", 1)));
        string prefs = File.ReadAllText(Path.Combine(report.OutputRoot, "prefs.js"));
        Assert.DoesNotContain("localfoldersserver", prefs);
        Assert.Contains("user_pref(\"mail.server.server1.directory-rel\", \"[ProfD]Mail/ContinuMail\");", prefs);
        Assert.Equal([Path.Combine(report.OutputRoot, "Mail"), Path.Combine(report.OutputRoot, "prefs.js")], Directory.GetFileSystemEntries(report.OutputRoot).Order(StringComparer.Ordinal));
        Assert.Equal("Inbox", Path.GetFileName(Assert.Single(Directory.GetFileSystemEntries(ThunderbirdProfileWriter.MailRoot(report.OutputRoot)))));      // no index and no table when they add nothing
    }

    [Fact]
    public void FirstMail_IsTheSameAfterReadingAndMarking()
    {
        string file = Path.Combine(_dir.FullName, "mail");
        string Hash(string text) { File.WriteAllText(file, text); return FolderNameTable.FirstMailOf(file)!; }
        string known = Hash("From - Tue Dec 23 10:00:00 2026\r\nX-Mozilla-Status: 0000\r\nX-Mozilla-Keys:     \r\nSubject: a\r\n\r\nX-Mozilla-Status: text\r\n\r\nFrom - b\r\nSubject: b\r\n");
        Assert.Equal(known, Hash("From - Wed Dec 24 10:00:00 2026\r\nX-Mozilla-Status: 0001\r\nX-Mozilla-Keys: $label1\r\nSubject: a\r\n\r\nX-Mozilla-Status: text\r\n\r\n"));
        Assert.NotEqual(known, Hash("From - Tue Dec 23 10:00:00 2026\r\nSubject: a\r\n\r\nother\r\n\r\n"));
        File.WriteAllText(file, "");
        Assert.Null(FolderNameTable.FirstMailOf(file));
    }

    [Fact]
    public void FolderNames_ComeBackTheSame()
    {
        string[] names = ["C#", "Q1/Q2: plan?", "CON", " .hidden. ", "Projects", "Projects", "projects", "x\\y)$z", new string('n', 200), "Kunde <a@example.com>", "Inbox (2)"];
        ExportReport exported = Run(Pst(f =>
        {
            for (int i = 0; i < names.Length; i++)
            {
                PSTFolder folder = f.TopOfPersonalFolders.CreateChildFolder(names[i], FolderItemTypeName.Note);
                Add(f, folder, "mail " + i);
                PSTFolder inner = folder.CreateChildFolder("In;ner", FolderItemTypeName.Note);
                Add(f, inner, "inner " + i);
                inner.SaveChanges();
                folder.SaveChanges();
            }
        }));
        var report = new Mail2Pst.Core.ConversionRunner().Run(Mail2Pst.Core.Discovery.ConfigFromDiscovery.Build(Mail2Pst.Core.Discovery.MailProfileDiscovery.Discover(exported.OutputRoot)),
            Path.Combine(_dir.FullName, "back"));
        Assert.Equal(RunOutcome.Complete, report.Outcome);
        var file = new PSTFile(Assert.Single(report.WrittenFiles()), FileAccess.Read);
        try
        {
            var found = file.TopOfPersonalFolders.GetChildFolders().Where(f => f.MessageCount > 0).Select(f => (Name: f.DisplayName, Mail: f.GetMessage(0).Subject,
                Inner: Assert.Single(f.GetChildFolders()) is var i ? (i.DisplayName, i.GetMessage(0).Subject) : default)).OrderBy(f => f.Mail, StringComparer.Ordinal);
            Assert.Equal(names.Select((n, i) => (n, "mail " + i, ("In;ner", "inner " + i))).OrderBy(f => f.Item2, StringComparer.Ordinal), found);
        }
        finally { file.CloseFile(); }
    }

    /// <summary>In a second part the numbered folder can be made first. The other one must not take it for its own.</summary>
    [Fact]
    public void SameName_StaysApartInEveryPart()
    {
        PlannedMessage Mail(string folder, string subject) => new()
        {
            TargetFolderPath = [folder],
            Message = new MailMessage { Subject = subject, Attachments = { new() { FileName = "a", MimeType = "application/octet-stream", Content = AttachmentContent.FromBytes(new byte[900_000]) } } },
        };
        string second = FolderSegment.Numbered("Projects", 2);
        var mail = Enumerable.Range(0, 12).SelectMany(_ => new[] { Mail(second, "two"), Mail("Projects", "one") }).Append(Mail(second, "two")).ToArray();
        var parts = new PstWriter().WritePlan(new PstOutputPlan { Name = "Split", MaxSizeBytes = 3 << 20 }, mail, _dir.FullName, new ConversionReport()).ToList();
        Assert.True(parts.Count > 2);
        int read = 0;
        foreach (string part in parts)
        {
            var file = new PSTFile(part, FileAccess.Read);
            try
            {
                foreach (PSTFolder folder in file.TopOfPersonalFolders.GetChildFolders().Where(f => f.MessageCount > 0))
                {
                    Assert.Equal("Projects", folder.DisplayName);
                    Assert.Single(Enumerable.Range(0, folder.MessageCount).Select(i => folder.GetMessage(i).Subject).Distinct());
                    read += folder.MessageCount;
                }
            }
            finally { file.CloseFile(); }
        }
        Assert.Equal(mail.Length, read);
    }

    // The two reports about the folder and its first mail say nothing about the mail that is missing.
    [Fact]
    public void MissingMail_IsReportedBesideOtherReportsOfTheFolder()
    {
        string pst = Pst(f =>
        {
            PSTFolder folder = f.TopOfPersonalFolders.CreateChildFolder("#Projects", FolderItemTypeName.Note);
            Add(f, folder, "Meeting", "IPM.Schedule.Meeting.Request");
            Add(f, folder, "Task", "IPM.Task");
            folder.SaveChanges();
        });
        var runner = new PstExportRunner
        {
            BeforeReadback = _ =>       // stands in for a mail that the reader did not see
            {
                var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
                file.BeginSavingChanges();
                PSTFolder folder = file.TopOfPersonalFolders.FindChildFolder("#Projects");
                Add(file, folder, "Unseen");
                folder.SaveChanges();
                file.EndSavingChanges();
                file.CloseFile();
            },
        };
        ExportReport report = runner.Run(pst, Path.Combine(_dir.FullName, "out"), false);
        Assert.Contains(report.Issues, i => i.Code == "folder-name-after-opening");
        Assert.Contains(report.Issues, i => i.Code == "special-item-partial");
        Assert.Contains(report.Issues, i => i.Code == "readback-mismatch");
    }

    // The name of the folder above changes the place of the mail as well, also when it holds none itself.
    [Fact]
    public void RenamedParent_IsReported()
    {
        ExportReport report = Run(Pst(f =>
        {
            PSTFolder parent = Folder(f, "#Year", 0);
            PSTFolder child = parent.CreateChildFolder("North", FolderItemTypeName.Note);
            Add(f, child, "a");
            child.SaveChanges();
            parent.SaveChanges();
        }));
        Assert.Equal("folder-name-after-opening", Assert.Single(report.Issues).Code);
        Assert.Equal("#Year", NameIn(report.MboxFiles.Single(m => m.EndsWith("_Year", StringComparison.Ordinal)) + ".msf"));
        Assert.EndsWith(Path.Combine("_Year.sbd", "North"), report.MboxFiles.Single(m => m.EndsWith("North", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MailInAContactFolder_IsExported(bool select)
    {
        string pst = Pst(f =>
        {
            PSTFolder contacts = f.TopOfPersonalFolders.CreateChildFolder("Contacts", FolderItemTypeName.Contact);
            Add(f, contacts, "Yellow", "IPM.StickyNote");
            Add(f, contacts, "Mail");
            contacts.SaveChanges();
        });
        var offered = PstMailReader.InspectFolders(pst);
        Assert.Equal(2, Assert.Single(offered).Count);
        ExportReport report = Run(pst, select ? offered.Select(f => f.Id).ToHashSet() : null);
        Assert.Equal((1, 1), (report.MessagesExported, report.SkippedCount));
        Assert.Equal(("notes-left-out", IssueOrigin.Unsupported), Assert.Single(report.Issues.Select(i => (i.Code, i.Origin))));
    }

    // The preview offers a folder with mail whatever its type, so this one was left out on purpose.
    [Fact]
    public void MailInAContactFolder_CanBeLeftOut()
    {
        string pst = Pst(f =>
        {
            Folder(f, "Inbox", 1);
            PSTFolder contacts = f.TopOfPersonalFolders.CreateChildFolder("Contacts", FolderItemTypeName.Contact);
            Add(f, contacts, "Mail");
            contacts.SaveChanges();
        });
        ExportReport report = Run(pst, PstMailReader.InspectFolders(pst).Where(f => f.Path[^1] == "Inbox").Select(f => f.Id).ToHashSet());
        Assert.Empty(report.Issues);
        Assert.Equal(1, report.MessagesExported);
    }

    // The top of a PST has no name and Thunderbird keeps no mail there, so the mail gets a folder of its own.
    [Fact]
    public void RootMail_IsReported()
    {
        ExportReport report = Run(Pst(f => { PSTFolder top = f.TopOfPersonalFolders; Add(f, top, "root"); top.SaveChanges(); }));
        Assert.Equal(1, report.MessagesExported);
        Assert.Equal(("folder-renamed", IssueOrigin.Destination), (Assert.Single(report.Issues).Code, report.Issues[0].Origin));
        Assert.Equal(("(top of the PST)", "Mail/ContinuMail/Root Mail", true), Assert.Single(report.Folders) is var f ? (f.Source, f.File, f.Renamed) : default);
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
            Add(f, folder, "Yellow", "IPM.StickyNote");
            folder.SaveChanges();
        });
        ExportReport report = Run(pst);
        using JsonDocument json = JsonDocument.Parse(report.ToJson());
        Assert.Equal("[address] old", Assert.Single(json.RootElement.GetProperty("sources").EnumerateArray()).GetProperty("name").GetString());
    }

    // Beside the top folder that Outlook shows, under the root of the file.
    private static PSTFolder Beside(PSTFile file, string name)
    {
        PSTFolder folder = PSTFolder.CreateNewFolder(file, name, FolderItemTypeName.Note, file.RootFolder.NodeID);
        PSTFolder root = file.RootFolder;
        TableContext table = root.GetHierarchyTable();
        table.AddRow(folder.NodeID.Value);
        table.SetStringProperty(table.RowCount - 1, PropertyID.PidTagDisplayName, name);
        table.SetBooleanProperty(table.RowCount - 1, PropertyID.PidTagSubfolders, false);
        table.SetInt32Property(table.RowCount - 1, PropertyID.PidTagContentCount, 0);
        table.SetInt32Property(table.RowCount - 1, PropertyID.PidTagContentUnreadCount, 0);
        table.SetInt32Property(table.RowCount - 1, PropertyID.PidTagLtpRowId, (int)folder.NodeID.Value);
        table.SetInt32Property(table.RowCount - 1, PropertyID.PidTagLtpRowVer, (int)file.Header.AllocateNextUniqueID());
        table.SaveChanges(root.GetHierarchyTableNodeID());
        return folder;
    }

    [Theory]
    [InlineData("Sync Issues")]
    [InlineData("Inbox")]      // Outlook shows another folder with this name
    public void Mail_beside_the_folders_that_Outlook_shows_comes_along_and_is_named(string name)
    {
        ExportReport report = Run(Pst(file =>
        {
            Folder(file, "Inbox", 2);
            PSTFolder beside = Beside(file, name);
            Add(file, beside, "Hidden from view");
            beside.SaveChanges();
        }));
        Assert.Equal(3, report.MessagesExported);
        Assert.Equal(RunOutcome.Complete, report.Outcome);
        Assert.Equal(1, Assert.Single(report.IssueSummary, i => i.Code == "folder-outside-outlook").Count);
    }

    /// <summary>No folder lists it, so only the tree of all nodes knows it.</summary>
    [Fact]
    public void A_folder_that_no_folder_lists_comes_along_with_its_place_below_it()
    {
        ExportReport report = Run(Pst(file =>
        {
            Folder(file, "Inbox", 2);
            PSTFolder lost = PSTFolder.CreateNewFolder(file, "Lost", FolderItemTypeName.Note, new NodeID(0x7FFFE2));
            Note note = Note.CreateNewNote(file, lost.NodeID);
            note.Subject = "Still here";
            note.PC.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.Note");
            note.SaveChanges();
            TableContext table = lost.GetContentsTable();
            table.AddRow(note.NodeID.Value);
            table.SetInt32Property(table.RowCount - 1, PropertyID.PidTagLtpRowId, (int)note.NodeID.Value);
            table.SetStringProperty(table.RowCount - 1, PropertyID.PidTagMessageClass, "IPM.Note");
            table.SaveChanges(lost.GetContentsTableNodeID());
        }));
        Assert.Equal(3, report.MessagesExported);
        Assert.Contains(report.MboxFiles, f => Path.GetFileName(f) == "Lost");
        Assert.Contains(report.IssueSummary, i => i.Code == "folder-outside-outlook");
    }

    [Theory]
    [InlineData(true, "attachment-list-missing")]
    [InlineData(false, "recipient-list-missing")]
    public void A_mail_that_lost_its_list_of_files_or_people_is_reported(bool files, string code)
    {
        string pst = Pst(file =>
        {
            PSTFolder folder = Folder(file, "Inbox", 0);
            Note note = Note.CreateNewNote(file, folder.NodeID);
            note.Subject = "Charts";
            note.PC.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.Note");
            note.PC.SetStringProperty(PropertyID.PidTagDisplayTo, "Bo Lind");
            note.AddRecipient(new MessageRecipient("Bo Lind", "bo@example.org", false, RecipientType.To));
            note.CreateAttachmentTableIfNotExist();
            AttachmentObject attachment = AttachmentObject.CreateNewAttachmentObject(file, note.SubnodeBTree);
            attachment.PC.SetStringProperty(PropertyID.PidTagAttachLongFilename, "chart.bin");
            attachment.PC.SetInt32Property(PropertyID.PidTagAttachMethod, 1);
            attachment.PC.SetBytesProperty(PropertyID.PidTagAttachData, new byte[100]);
            attachment.SaveChanges(note.SubnodeBTree);
            note.AddAttachment(attachment);
            note.SaveChanges();
            folder.AddMessage(note);
            folder.SaveChanges();
            note.SubnodeBTree.DeleteSubnodeEntry(new NodeID((uint)(files ? InternalNodeName.NID_ATTACHMENT_TABLE : InternalNodeName.NID_RECIPIENT_TABLE)));
            note.SubnodeBTree.SaveChanges();
            file.NodeBTree.UpdateNodeEntry(note.NodeID, note.DataTree, note.SubnodeBTree);
        });
        ExportReport report = Run(pst);
        Assert.Equal(1, report.MessagesExported);
        Assert.Contains(report.Issues, i => i.Code == code && i.Origin == IssueOrigin.Source);
        Assert.NotEqual(RunOutcome.Complete, report.Outcome);
    }

    [Fact]
    public void A_folder_of_programs_beside_the_visible_ones_is_no_loss()
    {
        ExportReport report = Run(Pst(file =>
        {
            Folder(file, "Inbox", 1);
            Beside(file, "Empty");
            PSTFolder settings = Beside(file, "Settings");
            Add(file, settings, "x", "IPM.Configuration.Test");
            settings.SaveChanges();
        }));
        Assert.Equal(1, report.MessagesExported);
        Assert.Empty(report.Issues);
        Assert.Equal(RunOutcome.Complete, report.Outcome);
    }

    [Fact]
    public void The_file_says_which_folder_is_the_top()
    {
        ExportReport report = Run(Pst(file =>
        {
            PSTFolder top = Beside(file, "My mailbox");
            PSTFolder inbox = top.CreateChildFolder("Inbox", FolderItemTypeName.Note);
            Add(file, inbox, "In the real top");
            inbox.SaveChanges();
            PSTNode store = PSTNode.GetPSTNode(file, new NodeID(0x21));
            byte[] id = [0, 0, 0, 0, .. store.PC.GetBytesProperty(PropertyID.PidTagRecordKey), .. BitConverter.GetBytes(top.NodeID.Value)];
            store.PC.SetBytesProperty((PropertyID)0x35E0, id);
            store.SaveChanges();
        }));
        Assert.Equal(1, report.MessagesExported);
        Assert.Empty(report.Issues);
        Assert.Equal("Inbox", Path.GetFileName(Assert.Single(report.MboxFiles)));
    }
}
