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

    private static string Line(string text, string name) => Assert.Single(text.Split("\r\n"), l => l.StartsWith(name + ":", StringComparison.Ordinal))[(name.Length + 1)..].Trim();

    [Theory]
    [InlineData(true, "0005")]
    [InlineData(false, "0001")]   // the category is a tag that is only named "Star"
    public void PlainFlag_IsAStar(bool flag, string status)
    {
        var (report, text) = Export(Pst((file, note) =>
        {
            if (flag) note.PC.SetInt32Property(PropertyID.PidTagFlagStatus, 2);
            note.PC.SetMultiStringProperty(Named(file, "Keywords"), new[] { "Star" }.ToList());
        }));
        Assert.Equal(status, Line(text, "X-Mozilla-Status"));
        Assert.Equal("Star", Line(text, "X-Mozilla-Keys"));
        Assert.Equal(RunOutcome.Complete, report.Outcome);
    }

    private static PropertyID Numeric(PSTFile file, PropertyLongID id, Guid set) => file.NameToIDMap.ObtainIDFromName(new PropertyName(id, set));

    [Theory]
    [InlineData("due")]
    [InlineData("start")]
    [InlineData("reminder")]
    [InlineData("completed")]
    [InlineData("text")]
    [InlineData("colour")]
    public void FlagThatIsMoreThanAStar_IsReported(string kind)
    {
        var (report, text) = Export(Pst((file, note) =>
        {
            note.PC.SetInt32Property(PropertyID.PidTagFlagStatus, kind == "completed" ? 1 : 2);
            var when = new DateTime(2024, 3, 5, 0, 0, 0, DateTimeKind.Utc);
            if (kind == "due") note.PC.SetDateTimeProperty(Numeric(file, (PropertyLongID)0x8105, PropertySetGuid.PSETID_Task), when);
            if (kind == "start") note.PC.SetDateTimeProperty(Numeric(file, (PropertyLongID)0x8104, PropertySetGuid.PSETID_Task), when);
            if (kind == "reminder") note.PC.SetBooleanProperty(Numeric(file, (PropertyLongID)0x8503, PropertySetGuid.PSETID_Common), true);
            if (kind == "text") note.PC.SetStringProperty(Numeric(file, (PropertyLongID)0x8530, PropertySetGuid.PSETID_Common), "Call back");
            if (kind == "colour") note.PC.SetInt32Property(PropertyID.PidTagFollowupIcon, 3);
        }));
        Assert.Equal("follow-up-omitted", Assert.Single(report.Issues).Code);
        Assert.Equal(RunOutcome.Incomplete, report.Outcome);
        Assert.Equal(kind == "completed" ? "0001" : "0005", Line(text, "X-Mozilla-Status"));   // the star itself is kept
    }

    [Fact]
    public void DefaultFlagTextAndColour_AreNoLoss()
    {
        var (report, _) = Export(Pst((file, note) =>
        {
            note.PC.SetInt32Property(PropertyID.PidTagFlagStatus, 2);
            note.PC.SetInt32Property(PropertyID.PidTagFollowupIcon, 6);
            note.PC.SetBooleanProperty(Numeric(file, (PropertyLongID)0x8503, PropertySetGuid.PSETID_Common), false);
            note.PC.SetStringProperty(Numeric(file, (PropertyLongID)0x8530, PropertySetGuid.PSETID_Common), "Follow up");
        }));
        Assert.Equal(RunOutcome.Complete, report.Outcome);
    }

    [Theory]
    [InlineData(102, true, "1003")]
    [InlineData(102, false, "0003")]
    [InlineData(104, false, "1001")]
    public void RepliedAndForwarded_AreBothRead(int verb, bool marker, string status)
    {
        string pst = Pst((file, note) =>
        {
            note.PC.SetInt32Property(PropertyID.PidTagLastVerbExecuted, verb);
            if (marker) note.PC.SetBooleanProperty(Named(file, "ContinuMailForwarded"), true);
        });
        Assert.Equal(status, Line(Export(pst).Text, "X-Mozilla-Status"));
    }

    [Fact]
    public void ReceiptRequestAndDraft_AreExported()
    {
        var (_, text) = Export(Pst((_, note) =>
        {
            note.PC.SetBooleanProperty(PropertyID.PidTagReadReceiptRequested, true);
            note.PC.SetInt32Property(PropertyID.PidTagMessageFlags, 1 | 8);
        }));
        Assert.Equal("mona@example.com", Line(text, "Disposition-Notification-To"));
        Assert.StartsWith("internal/draft", Line(text, "X-Mozilla-Draft-Info"));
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
