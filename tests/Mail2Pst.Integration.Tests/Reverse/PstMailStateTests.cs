// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using Mail2Pst.Core;
using Mail2Pst.Core.Discovery;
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
    public void ClearingReplyAndDraftAfterImportKeepsThemCleared()
    {
        var mail = new Mail2Pst.Core.Models.MailMessage
        {
            IsDraft = true, TextBody = "Body", ReplyTo = { new() { Email = "old@example.org" } },
            TransportHeaders = "Reply-To: old@example.org\r\nX-Mozilla-Draft-Info: internal/draft\r\n",
        };
        var writer = new Mail2Pst.Core.Writing.PstWriter();
        string pst = Assert.Single(writer.WritePlan(new Mail2Pst.Core.Mapping.PstOutputPlan { Name = "A" },
            [new() { Message = mail, TargetFolderPath = ["Inbox"] }], _dir, new ConversionReport()));
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            file.BeginSavingChanges();
            var row = file.TopOfPersonalFolders.FindChildFolder("Inbox").GetMessage(0);
            row.PC.RemoveProperty((PropertyID)0x004F);
            row.PC.RemoveProperty((PropertyID)0x0050);
            row.PC.SetInt32Property((PropertyID)0x0E07, 1);
            row.SaveChanges();
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
        var (report, text) = Export(pst);
        Assert.DoesNotContain("Reply-To:", text);
        Assert.DoesNotContain("X-Mozilla-Draft-Info:", text);
        Assert.Contains(report.Issues, i => i.Code == "stored-value-unverified");
        Assert.DoesNotContain(report.Issues, i => i.Code is "address-changed" or "content-changed");
        // Our own marks prove that somebody removed them, so the export has everything that the PST has.
        Assert.All(report.Issues, i => Assert.Equal(IssueOrigin.Notice, i.Origin));
    }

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
        Assert.Equal("cmtag_53tar", Line(text, "X-Mozilla-Keys"));
        Assert.Equal(["tag-without-colour"], report.Issues.Select(i => i.Code));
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
        Assert.Equal(1, report.FollowUpTasks);
        Assert.Equal(RunOutcome.CompleteWithLimitations, report.Outcome);
        Assert.Equal(kind == "completed" ? "0001" : "0005", Line(text, "X-Mozilla-Status"));   // the star itself is kept
    }

    /// <summary>Outlook 16 counts a red flag as marked for follow-up, and a star not.</summary>
    [Theory]
    [InlineData(true, RunOutcome.CompleteWithLimitations)]
    [InlineData(false, RunOutcome.Complete)]
    public void RedFlagWithTheUsualText_IsMoreThanAStar(bool red, RunOutcome expected)
    {
        var (report, _) = Export(Pst((file, note) =>
        {
            note.PC.SetInt32Property(PropertyID.PidTagFlagStatus, 2);
            note.PC.SetBooleanProperty(Numeric(file, (PropertyLongID)0x8503, PropertySetGuid.PSETID_Common), false);
            if (!red) return;
            note.PC.SetInt32Property(PropertyID.PidTagFollowupIcon, 6);
            note.PC.SetStringProperty(Numeric(file, (PropertyLongID)0x8530, PropertySetGuid.PSETID_Common), "Follow up");
        }));
        Assert.Equal(expected, report.Outcome);
    }

    [Theory]
    [InlineData(102, true, "1003")]
    [InlineData(102, false, "0003")]
    [InlineData(103, false, "0003")]     // Reply All
    [InlineData(103, true, "1003")]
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

    /// <summary>
    /// Thunderbird keeps the two requests of a draft in this line only (getXMozillaDraftInfo in its MimeMessageUtils.sys.mjs), and
    /// writes no Disposition-Notification-To before the mail is sent. A draft that says receipt=0 is sent without the request.
    /// </summary>
    [Theory]
    [InlineData(true, true, "receipt=1; DSN=1;")]
    [InlineData(true, false, "receipt=1; DSN=0;")]
    [InlineData(false, true, "receipt=0; DSN=1;")]
    [InlineData(false, false, "receipt=0; DSN=0;")]
    [InlineData(null, null, "receipt=0; DSN=0;")]
    public void RequestsOfADraft_AreExported(bool? read, bool? delivered, string expected)
    {
        var (report, text) = Export(Pst((_, note) =>
        {
            if (read is { } r) note.PC.SetBooleanProperty(PropertyID.PidTagReadReceiptRequested, r);
            if (delivered is { } d) note.PC.SetBooleanProperty((PropertyID)0x0023, d);
            note.PC.SetInt32Property(PropertyID.PidTagMessageFlags, 1 | 8);
        }));
        Assert.Empty(report.Issues);
        Assert.Contains(expected, Line(text, "X-Mozilla-Draft-Info"));
    }

    /// <summary>A draft of Thunderbird asks in Outlook too. What the user sets there counts.</summary>
    [Theory]
    [InlineData("receipt=1; DSN=1", null, null, "receipt=1; DSN=1")]
    [InlineData("receipt=2; DSN=0", null, null, "receipt=2; DSN=0")]
    [InlineData("receipt=2; DSN=1", false, null, "receipt=0; DSN=1")]
    [InlineData("receipt=1; DSN=1", null, false, "receipt=1; DSN=0")]
    [InlineData("receipt=0; DSN=0", true, true, "receipt=1; DSN=1")]
    [InlineData("receipt=0; DSN=0", null, null, "receipt=0; DSN=0")]
    public void RequestsOfADraftFromThunderbird_AreInOutlook_AndComeBack(string said, bool? read, bool? delivered, string expected)
    {
        foreach (bool originals in new[] { true, false })
        {
            string profile = Path.Combine(_dir, $"p{originals}"), box = Path.Combine(Directory.CreateDirectory(Path.Combine(profile, "Mail", "Local Folders")).FullName, "Drafts");
            string mail = $"X-Mozilla-Draft-Info: internal/draft; vcard=0; {said}; uuencode=0; attachmentreminder=1; deliveryformat=4\nFrom: a@example.com\nTo: b@example.com\nMessage-ID: <m@example.com>\nDate: Thu, 01 Jan 2026 00:00:00 +0000\nSubject: s\nMIME-Version: 1.0\nContent-Type: text/plain; charset=UTF-8\nContent-Transfer-Encoding: 7bit\n\ntext\n";
            File.WriteAllText(box, $"From - Thu Jan 01 00:00:00 2026\nX-Mozilla-Status: 0001\nX-Mozilla-Status2: 00000000\n{mail}\n");
            var forward = new ConversionRunner().Run(ConfigFromDiscovery.Build(MailProfileDiscovery.Discover(profile), new() { ProfilePath = profile, KeepOriginals = originals }), Directory.CreateDirectory(Path.Combine(_dir, $"o{originals}")).FullName);
            Assert.Empty(forward.Issues);
            string pst = Assert.Single(forward.WrittenFiles());
            (bool?, bool?) stored = default;
            Edit(pst, pc =>
            {
                stored = (pc.GetBooleanProperty(PropertyID.PidTagReadReceiptRequested), pc.GetBooleanProperty((PropertyID)0x0023));
                if (read is { } r) pc.SetBooleanProperty(PropertyID.PidTagReadReceiptRequested, r);
                if (delivered is { } d) pc.SetBooleanProperty((PropertyID)0x0023, d);
            });
            Assert.Equal((said.Contains("receipt=0") ? null : true, said.Contains("DSN=0") ? null : true), stored);
            var back = new PstExportRunner().Run(pst, pst + "-out", false);
            Assert.Empty(back.Issues);
            string text = File.ReadAllText(back.MboxFiles.Single(f => Path.GetFileName(f) == "Drafts")).Replace("\r\n", "\n");
            // Outlook adds the field only for a request that was made there.
            Assert.Contains(said, mail);
            Assert.Contains(mail.Replace(said, expected)[..mail.IndexOf("From:", StringComparison.Ordinal)], text);
            if (said == expected) Assert.Contains(mail, text);
            Assert.Equal(said.StartsWith("receipt=0") && read == true, text.Contains("Disposition-Notification-To"));
        }
    }

    [Fact]
    public void CodePageOfAnotherType_IsReported()
    {
        var (report, text) = Export(Pst((_, note) => note.PC.SetStringProperty((PropertyID)0x3FFD, "1252")));
        Assert.Contains(report.Issues, i => i.Code == "message-codepage-invalid");
        Assert.Contains("Subject: Mail", text);
    }

    [Fact]
    public void FoldersBelowTheLastLevel_AreReported()
    {
        string pst = Path.Combine(_dir, "deep.pst");
        PSTFile.CreateEmptyStore(pst);
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            file.BeginSavingChanges();
            PSTFolder folder = file.TopOfPersonalFolders;
            for (int level = 0; level < 258; level++) folder = folder.CreateChildFolder("f", FolderItemTypeName.Note);
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
        var report = new PstExportRunner().Run(pst, pst + "-out", true);
        Assert.Contains(report.Issues, i => i.Code == "folder-depth-limit");
        Assert.Equal(RunOutcome.Incomplete, report.Outcome);
    }

    /// <summary>A third form of the text has no place in Outlook. After an edit there it is an old version, so it does not come back.</summary>
    [Fact]
    public void OldVersionOfAnEditedText_IsLeftOutAndReported()
    {
        string profile = Path.Combine(_dir, "alt"), box = Path.Combine(Directory.CreateDirectory(Path.Combine(profile, "Mail", "Local Folders")).FullName, "Mails");
        File.WriteAllText(box, "From - Thu Jan 01 00:00:00 2026\nX-Mozilla-Status: 0001\nX-Mozilla-Status2: 00000000\nFrom: a@example.com\nTo: b@example.com\nMessage-ID: <m@example.com>\nDate: Thu, 01 Jan 2026 00:00:00 +0000\nSubject: s\nMIME-Version: 1.0\nContent-Type: multipart/alternative; boundary=b\n\n--b\nContent-Type: text/plain\n\nold text\n--b\nContent-Type: text/x-amp-html\n\n<p>old text</p>\n--b\nContent-Type: text/html\n\n<p>old text</p>\n--b--\n\n");
        var forward = new ConversionRunner().Run(ConfigFromDiscovery.Build(MailProfileDiscovery.Discover(profile), new() { ProfilePath = profile }), Directory.CreateDirectory(Path.Combine(_dir, "alt-out")).FullName);
        string pst = Assert.Single(forward.WrittenFiles());
        Edit(pst, pc => { pc.SetStringProperty(PropertyID.PidTagBody, "new text"); pc.SetBytesProperty(PropertyID.PidTagHtml, "<p>new text</p>"u8.ToArray()); });
        var back = new PstExportRunner().Run(pst, pst + "-out", false);
        Assert.Contains(back.Issues, i => i.Code == "alternative-omitted");
        string text = string.Concat(back.MboxFiles.Select(File.ReadAllText));
        Assert.Contains("new text", text);
        Assert.DoesNotContain("old text", text);
    }

    [Fact]
    public void ValuesThatSayNothing_AreNotReported()
    {
        var (report, _) = Export(Pst((file, note) =>
        {
            PropertyID Common(int id) => Numeric(file, (PropertyLongID)id, PropertySetGuid.PSETID_Common);
            note.PC.SetBytesProperty(Common(0x8520), OutlookValueRoundTripTests.Verbs());
            note.PC.SetStringProperty(Common(0x8535), "");
            note.PC.SetBooleanProperty((PropertyID)0x0023, false);
            note.PC.SetBytesProperty(Common(0x8540), Mail2Pst.Core.Writing.UserFieldWriter.Definition(["Case number"]));    // a field without a value
        }));
        Assert.Empty(report.Issues);
        Assert.Equal(RunOutcome.Complete, report.Outcome);
    }

    private static void Edit(string pst, Action<PropertyContext> change)
    {
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            file.BeginSavingChanges();
            Visit(file.TopOfPersonalFolders);
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }

        void Visit(PSTFolder folder)
        {
            for (int i = 0; i < folder.MessageCount; i++)
            {
                MessageObject mail = folder.GetMessage(i);
                change(mail.PC);
                mail.SaveChanges();
            }
            foreach (PSTFolder child in folder.GetChildFolders()) Visit(child);
        }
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
