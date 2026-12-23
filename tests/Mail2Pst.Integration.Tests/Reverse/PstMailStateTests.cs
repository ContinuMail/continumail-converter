// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>Message properties read from a real PST file and followed into the exported mbox.</summary>
public sealed class PstMailStateTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private string Pst(Action<PSTFile, Note> edit)
    {
        string pst = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".pst");
        PSTFile.CreateEmptyStore(pst);
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            file.BeginSavingChanges();
            PSTFolder folder = file.TopOfPersonalFolders.CreateChildFolder("Inbox", FolderItemTypeName.Note);
            Note note = Note.CreateNewNote(file, folder.NodeID);
            note.Subject = "Mail";
            note.PC.SetStringProperty(PropertyID.PidTagSentRepresentingEmailAddress, "mona@example.com");
            edit(file, note);
            note.SaveChanges();
            folder.AddMessage(note);
            folder.SaveChanges();
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
        return pst;
    }

    private static PstMailMessage Read(string pst) => Assert.Single(PstMailReader.EnumerateMessages(pst)).Message;

    private (ExportReport Report, string Text) Export(string pst)
    {
        var report = new PstExportRunner().Run(pst, pst + "-out", false);
        return (report, File.ReadAllText(Assert.Single(report.MboxFiles)));
    }

    private static PropertyID Named(PSTFile file, string name) =>
        (PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, name);

    [Fact]
    public void EmptyHtml_StaysHtml()
    {
        string pst = Pst((_, note) => note.PC.SetBytesProperty(PropertyID.PidTagHtml, Array.Empty<byte>()));
        Assert.Empty(Read(pst).HtmlBody!);
        Assert.Contains("Content-Type: text/html", Export(pst).Text);
    }

    [Theory]
    [InlineData(true, true, "0005", "")]
    [InlineData(false, true, "0001", "Star")]
    [InlineData(true, false, "0001", "")]   // the star was removed in Outlook, which leaves the marker behind
    public void Star_NeedsBothTheMarkerAndTheCategory(bool marker, bool category, string status, string keys)
    {
        string pst = Pst((file, note) =>
        {
            if (marker) note.PC.SetBooleanProperty(Named(file, "ContinuMailStar"), true);
            if (category) note.PC.SetMultiStringProperty(Named(file, "Keywords"), new[] { "Star" }.ToList());
        });
        string[] lines = Export(pst).Text.Split("\r\n");
        Assert.Contains("X-Mozilla-Status: " + status, lines);
        Assert.Equal("X-Mozilla-Keys: " + keys, Assert.Single(lines, l => l.StartsWith("X-Mozilla-Keys:", StringComparison.Ordinal)).TrimEnd() + (keys == "" ? " " : ""));
    }

    [Fact]
    public void SenderImportanceAndSensitivity_AreRead()
    {
        string pst = Pst((_, note) =>
        {
            note.PC.SetStringProperty(PropertyID.PidTagSenderEmailAddress, "sam@example.com");
            note.PC.SetStringProperty(PropertyID.PidTagSenderName, "Sam");
            note.PC.SetInt32Property(PropertyID.PidTagImportance, 2);
            note.PC.SetInt32Property(PropertyID.PidTagSensitivity, 2);
        });
        string text = Export(pst).Text;
        Assert.Contains("From: mona@example.com\r\n", text);
        Assert.Contains("Sender: Sam <sam@example.com>\r\n", text);
        Assert.Contains("Importance: high\r\n", text);
        Assert.Contains("Sensitivity: Private\r\n", text);
    }

    [Fact]
    public void FollowUpFlag_IsReportedAsOmitted()
    {
        var (report, _) = Export(Pst((_, note) => note.PC.SetInt32Property(PropertyID.PidTagFlagStatus, 2)));
        Assert.Equal("follow-up-omitted", Assert.Single(report.Issues).Code);
        Assert.Equal(RunOutcome.Incomplete, report.Outcome);
    }

    [Fact]
    public void NoDate_UsesTheEpochOnlyInTheSeparatorLine()
    {
        string pst = Pst((_, note) =>
        {
            note.PC.RemoveProperty(PropertyID.PidTagClientSubmitTime);
            note.PC.RemoveProperty(PropertyID.PidTagMessageDeliveryTime);
        });
        string text = Export(pst).Text;
        Assert.StartsWith("From - Thu Jan 01 00:00:00 1970\r\n", text);
        Assert.DoesNotContain("\r\nDate:", text);
    }

    [Fact]
    public void UnwrittenAttachment_IsAnIssue()
    {
        var (report, text) = Export(Pst((file, note) =>
        {
            note.CreateSubnodeBTreeIfNotExist();
            var link = AttachmentObject.CreateNewAttachmentObject(file, note.SubnodeBTree);
            link.PC.SetInt32Property(PropertyID.PidTagAttachMethod, 7);   // a link to a file on the web, without content
            link.PC.SetStringProperty(PropertyID.PidTagAttachLongFilename, "cloud.docx");
            link.SaveChanges(note.SubnodeBTree);
            note.AddAttachment(link);
        }));
        Assert.Equal("attachment-data-missing", Assert.Single(report.Issues).Code);
        Assert.NotEqual(RunOutcome.Complete, report.Outcome);
        Assert.Contains("Subject: Mail", text);
    }
}
