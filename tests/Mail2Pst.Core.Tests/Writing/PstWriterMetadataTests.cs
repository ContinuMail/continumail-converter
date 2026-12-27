// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Writing;

public class PstWriterMetadataTests
{

    private const int MsgFlagRead = 0x0001;
    private const int FollowupFlagged = 2;
    private const int FollowupIconRed = 6;
    private const int LastVerbReply = 102;
    private const int LastVerbForward = 104;

    // Writes a single MailMessage into a temp PST and returns the Note for
    // assertion. Caller is responsible for calling pst.CloseFile() and
    // Directory.Delete(tempDir, true) in a finally block.
    private static (Note note, PSTFile pst, string tempDir) WriteAndReadNote(MailMessage message)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "mail2pst-tests-" + Guid.NewGuid());
        Directory.CreateDirectory(tempDir);

        var plan = new PstOutputPlan { Name = "Test", MaxSizeBytes = 100L * 1024 * 1024 };
        var planned = new List<PlannedMessage>
        {
            new() { TargetFolderPath = new[] { "Inbox" }, Message = message }
        };

        var writer = new PstWriter();
        List<string> outputFiles = writer.WritePlan(plan, planned, tempDir, new ConversionReport());

        var pst = new PSTFile(outputFiles[0], FileAccess.Read);
        PSTFolder root = pst.TopOfPersonalFolders;
        var inbox = (MailFolder)root.FindChildFolder("Inbox")!;
        Note note = inbox.GetNote(0);

        return (note, pst, tempDir);
    }

    private static MailMessage MinimalMessage() => new()
    {
        Subject = "Test",
        From = new MailAddress { Name = "Alice", Email = "alice@example.com" },
        To = new List<MailAddress> { new() { Email = "bob@example.com" } },
        TextBody = "body",
        Source = new SourceReference { SourcePath = "test.mbox", Identifier = "msg#1" },
    };

    // --- Threading MAPI property tests ---

    [Fact]
    public void Write_MessageIdSet_PidTagInternetMessageIdWritten()
    {
        var message = MinimalMessage();
        message.MessageId = "<msg@example.com>";

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal("<msg@example.com>", note.PC.GetStringProperty(PropertyID.PidTagInternetMessageId));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_InReplyToSet_PidTagInReplyToIdWritten()
    {
        var message = MinimalMessage();
        message.InReplyTo = "<orig@example.com>";

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal("<orig@example.com>", note.PC.GetStringProperty((PropertyID)0x1042));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_ReferencesSet_PidTagInternetReferencesWritten()
    {
        var message = MinimalMessage();
        message.References = "<a@example.com> <b@example.com>";

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal("<a@example.com> <b@example.com>", note.PC.GetStringProperty((PropertyID)0x1039));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    // --- Sender (From) tests ---

    [Fact]
    public void Write_FromWithEmptyEmail_DoesNotWriteBogusSmtpSender()
    {
        var message = MinimalMessage();
        // Malformed "From: <>" — empty email, no display name.
        message.From = new MailAddress { Name = null, Email = string.Empty };

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            // No crash, and no "SMTP" address type claimed for a non-existent address.
            Assert.True(string.IsNullOrEmpty(note.PC.GetStringProperty(PropertyID.PidTagSenderEmailAddress)));
            Assert.True(string.IsNullOrEmpty(note.PC.GetStringProperty(PropertyID.PidTagSenderAddressType)));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    // --- Message flag tests ---

    [Fact]
    public void Write_IsReadTrue_PidTagMessageFlagsHasReadBit()
    {
        var message = MinimalMessage();
        message.IsRead = true;

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            int flags = note.PC.GetInt32Property(PropertyID.PidTagMessageFlags)!.Value;
            Assert.NotEqual(0, flags & 0x0001);
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_IsReadFalse_PidTagMessageFlagsLacksReadBit()
    {
        var message = MinimalMessage();
        message.IsRead = false;

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            int flags = note.PC.GetInt32Property(PropertyID.PidTagMessageFlags)!.Value;
            Assert.Equal(0, flags & 0x0001);
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_MessageWithAttachment_PidTagMessageFlagsHasAttachBit()
    {
        var message = MinimalMessage();
        message.Attachments = new List<MailAttachment>
        {
            new() { FileName = "a.txt", MimeType = "text/plain", Content = AttachmentContent.FromBytes(new byte[] { 1 }) },
        };

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            int flags = note.PC.GetInt32Property(PropertyID.PidTagMessageFlags)!.Value;
            Assert.NotEqual(0, flags & 0x0010);
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_MessageWithoutAttachment_PidTagMessageFlagsLacksAttachBit()
    {
        var message = MinimalMessage();
        // Attachments defaults to empty list

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            int flags = note.PC.GetInt32Property(PropertyID.PidTagMessageFlags)!.Value;
            Assert.Equal(0, flags & 0x0010);
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_IsReadTrueWithAttachment_BothFlagBitsSet()
    {
        var message = MinimalMessage();
        message.IsRead = true;
        message.Attachments = new List<MailAttachment>
        {
            new() { FileName = "b.txt", MimeType = "text/plain", Content = AttachmentContent.FromBytes(new byte[] { 2 }) },
        };

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            int flags = note.PC.GetInt32Property(PropertyID.PidTagMessageFlags)!.Value;
            Assert.NotEqual(0, flags & 0x0001); // MSGFLAG_READ
            Assert.NotEqual(0, flags & 0x0010); // MSGFLAG_HASATTACH
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    // --- Importance MAPI property tests ---

    [Fact]
    public void Write_ImportanceHigh_PidTagImportanceAndPriorityCorrect()
    {
        var message = MinimalMessage();
        message.Importance = MailImportance.High;

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal(2, note.PC.GetInt32Property(PropertyID.PidTagImportance));
            Assert.Equal(1, note.PC.GetInt32Property(PropertyID.PidTagPriority));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_ImportanceLow_PidTagImportanceAndPriorityCorrect()
    {
        var message = MinimalMessage();
        message.Importance = MailImportance.Low;

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal(0, note.PC.GetInt32Property(PropertyID.PidTagImportance));
            Assert.Equal(-1, note.PC.GetInt32Property(PropertyID.PidTagPriority));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_ImportanceNormal_PidTagImportanceAndPriorityCorrect()
    {
        var message = MinimalMessage();
        // Importance defaults to Normal

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal(1, note.PC.GetInt32Property(PropertyID.PidTagImportance));
            Assert.Equal(0, note.PC.GetInt32Property(PropertyID.PidTagPriority));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    // --- Conversation topic / normalized subject tests ---

    [Fact]
    public void Write_SubjectWithRePrefix_ConversationTopicStripsPrefix()
    {
        var message = MinimalMessage();
        message.Subject = "Re: Hello World";

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal("Hello World", note.PC.GetStringProperty(PropertyID.PidTagConversationTopic));
            Assert.Equal("Hello World", note.PC.GetStringProperty((PropertyID)0x0E1D));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_SubjectWithFwdAndRePrefix_ConversationTopicStripsAllPrefixes()
    {
        var message = MinimalMessage();
        message.Subject = "Fwd: Re: Hello World";

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            // Outlook shows prefix + normalized subject, so the second prefix must stay in the latter.
            Assert.Equal("Fwd: ", note.SubjectPrefix);
            Assert.Equal("Hello World", note.PC.GetStringProperty(PropertyID.PidTagConversationTopic));
            Assert.Equal("Re: Hello World", note.PC.GetStringProperty((PropertyID)0x0E1D));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_SubjectWithMultiplePrefixes_ConversationTopicStripsAllPrefixes()
    {
        var message = MinimalMessage();
        message.Subject = "FWD: FW: Re: Hello World";

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal("Hello World", note.PC.GetStringProperty(PropertyID.PidTagConversationTopic));
            Assert.Equal("FW: Re: Hello World", note.PC.GetStringProperty((PropertyID)0x0E1D));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_SubjectNoPrefix_ConversationTopicEqualsSubject()
    {
        var message = MinimalMessage();
        message.Subject = "Hello World";

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal("Hello World", note.PC.GetStringProperty(PropertyID.PidTagConversationTopic));
            Assert.Equal("Hello World", note.PC.GetStringProperty((PropertyID)0x0E1D));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_NullSubject_ConversationTopicIsEmptyString()
    {
        var message = MinimalMessage();
        message.Subject = null;

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal(string.Empty, note.PC.GetStringProperty(PropertyID.PidTagConversationTopic));
            Assert.Equal(string.Empty, note.PC.GetStringProperty((PropertyID)0x0E1D));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_SubjectWithPaddingWhitespaceAroundPrefix_ConversationTopicStripsCorrectly()
    {
        // The topic groups replies and is trimmed. The subject itself keeps every space.
        var message = MinimalMessage();
        message.Subject = "  RE:   Hello World  ";

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal("Hello World", note.PC.GetStringProperty(PropertyID.PidTagConversationTopic));
            Assert.Equal(message.Subject, note.PC.GetStringProperty((PropertyID)0x0E1D));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    // --- Recipient To/Cc/Bcc type fidelity tests ---

    private static Dictionary<string, int> RecipientTypesByEmail(Note note)
    {
        var result = new Dictionary<string, int>();
        for (int i = 0; i < note.RecipientCount; i++)
        {
            string email = note.RecipientsTable.GetStringProperty(i, PropertyID.PidTagEmailAddress);
            int type = note.RecipientsTable.GetInt32Property(i, PropertyID.PidTagRecipientType)!.Value;
            result[email] = type;
        }
        return result;
    }

    [Fact]
    public void Write_ToCcBcc_EachRecipientGetsCorrectPidTagRecipientType()
    {
        var message = MinimalMessage();
        message.To = new List<MailAddress> { new() { Email = "to@example.com" } };
        message.Cc = new List<MailAddress> { new() { Email = "cc@example.com" } };
        message.Bcc = new List<MailAddress> { new() { Email = "bcc@example.com" } };

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Dictionary<string, int> types = RecipientTypesByEmail(note);
            Assert.Equal((int)RecipientType.To, types["to@example.com"]);
            Assert.Equal((int)RecipientType.Cc, types["cc@example.com"]);
            Assert.Equal((int)RecipientType.Bcc, types["bcc@example.com"]);
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_ToCcBcc_DisplayColumnsGroupedByType()
    {
        var message = MinimalMessage();
        message.To = new List<MailAddress> { new() { Name = "Tom", Email = "to@example.com" } };
        message.Cc = new List<MailAddress> { new() { Name = "Carol", Email = "cc@example.com" } };
        message.Bcc = new List<MailAddress> { new() { Name = "Ben", Email = "bcc@example.com" } };

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal("Tom", note.PC.GetStringProperty(PropertyID.PidTagDisplayTo));
            Assert.Equal("Carol", note.PC.GetStringProperty(PropertyID.PidTagDisplayCc));
            Assert.Equal("Ben", note.PC.GetStringProperty(PropertyID.PidTagDisplayBcc));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    // --- Inline (CID) attachment / phantom-paperclip tests ---

    private static MailAttachment InlineAttachment(string fileName, string contentId) => new()
    {
        FileName = fileName,
        MimeType = "image/png",
        ContentId = contentId,
        IsInline = true,
        Content = AttachmentContent.FromBytes(new byte[] { 1, 2, 3 }),
    };

    private static MailAttachment RealAttachment(string fileName) => new()
    {
        FileName = fileName,
        MimeType = "application/pdf",
        IsInline = false,
        Content = AttachmentContent.FromBytes(new byte[] { 4, 5, 6 }),
    };

    [Fact]
    public void Write_InlineOnlyAttachment_HasAttachFlagSet_AndIsMarkedLikeOutlookDoes()
    {
        // Policy change (2026-07-07, owner-approved, scanpst root-cause follow-up): scanpst
        // requires MSGFLAG_HASATTACH whenever a message carries ANY attachment object — inline
        // included — and validates the contents-table row against it ("Message flags missing
        // MSGFLAG_HASATTACH" → RepairRequired). Outlook 16.0.20625 marks such a picture with
        // PidTagAttachFlags 5 and does not write PidTagAttachmentHidden.
        var message = MinimalMessage();
        message.Attachments = new List<MailAttachment> { InlineAttachment("logo.png", "logo1") };

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            int flags = note.PC.GetInt32Property(PropertyID.PidTagMessageFlags)!.Value;
            Assert.NotEqual(0, flags & 0x0010); // MSGFLAG_HASATTACH set (scanpst requirement)
            var att = note.GetAttachmentObject(0);
            Assert.Equal(5, att.PC.GetInt32Property(PropertyID.PidTagAttachFlags));
            Assert.Null(att.PC.GetBooleanProperty(PropertyID.PidTagAttachmentHidden));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_MixedInlineAndRealAttachment_HasAttachFlag_OnlyInlineIsMarked()
    {
        var message = MinimalMessage();
        message.Attachments = new List<MailAttachment>
        {
            InlineAttachment("logo.png", "logo1"),
            RealAttachment("report.pdf"),
        };

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            int flags = note.PC.GetInt32Property(PropertyID.PidTagMessageFlags)!.Value;
            Assert.NotEqual(0, flags & 0x0010); // a real attachment is present -> HASATTACH set

            // Identify by Content-Id rather than index so the test is order-independent.
            for (int i = 0; i < note.AttachmentCount; i++)
            {
                var att = note.GetAttachmentObject(i);
                string cid = att.PC.GetStringProperty(PropertyID.PidTagAttachContentId);
                Assert.Equal(string.IsNullOrEmpty(cid) ? null : 5, att.PC.GetInt32Property(PropertyID.PidTagAttachFlags));
                Assert.Null(att.PC.GetBooleanProperty(PropertyID.PidTagAttachmentHidden));
            }
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    // --- Follow-up flag and last-verb (X-Mozilla-Status) tests ---

    // Outlook 16.0.20625 shows FlagStatus 2 alone as a flag, creates no To-Do entry (IsMarkedAsTask is
    // false) and keeps it through a copy. See the native results, 22 December 2026.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Star_IsANativeFlag_AndNoCategory(bool tagNamedStar)
    {
        var message = MinimalMessage();
        message.IsFlagged = true;
        if (tagNamedStar) message.Categories.Add("star");

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal(FollowupFlagged, note.PC.GetInt32Property(PropertyID.PidTagFlagStatus));
            Assert.Null(note.PC.GetInt32Property(PropertyID.PidTagFollowupIcon));
            Assert.Null(note.PC.GetInt32Property((PropertyID)0x0E2B));   // PidTagToDoItemFlags
            var keywords = PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, "Keywords");
            var stored = keywords is { } id && note.PC.GetRecordByPropertyID((PropertyID)id) is { } record
                ? PropertyContext.DeserializeMultiString(note.PC.GetExternalRecordData(record)) : new List<string>();
            Assert.Equal(tagNamedStar ? new[] { "star" } : Array.Empty<string>(), stored);
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_NotFlagged_NoFlagStatus()
    {
        var message = MinimalMessage(); // IsFlagged defaults false

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Null(note.PC.GetInt32Property(PropertyID.PidTagFlagStatus));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_UnreadAndFlagged_KeepsBoth()
    {
        var message = MinimalMessage();
        message.IsRead = false;
        message.IsFlagged = true;

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            int flags = note.PC.GetInt32Property(PropertyID.PidTagMessageFlags)!.Value;
            Assert.Equal(0, flags & MsgFlagRead);                                     // MSGFLAG_READ clear
            Assert.Equal(FollowupFlagged, note.PC.GetInt32Property(PropertyID.PidTagFlagStatus));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Replied_HasNoInventedTime()
    {
        var message = MinimalMessage();
        message.IsReplied = true;

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal(LastVerbReply, note.PC.GetInt32Property(PropertyID.PidTagLastVerbExecuted));
            Assert.Null(note.PC.GetDateTimeProperty(PropertyID.PidTagLastVerbExecutionTime));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_Forwarded_LastVerbIsForward()
    {
        var message = MinimalMessage();
        message.IsForwarded = true;

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal(LastVerbForward, note.PC.GetInt32Property(PropertyID.PidTagLastVerbExecuted));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_RepliedAndForwarded_PrefersReplyVerb()
    {
        // Single-valued PidTagLastVerbExecuted -> documented precedence: reply (102) wins.
        var message = MinimalMessage();
        message.IsReplied = true;
        message.IsForwarded = true;

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal(LastVerbReply, note.PC.GetInt32Property(PropertyID.PidTagLastVerbExecuted));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    // Outlook's list shows the arrow by this number. In real mailboxes all answered mails have 261 and all forwarded ones 262.
    [Theory]
    [InlineData(false, false, -1)]
    [InlineData(true, false, 261)]
    [InlineData(false, true, 262)]
    [InlineData(true, true, 261)]
    public void Icon_IsThatOfTheLastAction(bool replied, bool forwarded, int icon)
    {
        var message = MinimalMessage();
        (message.IsReplied, message.IsForwarded) = (replied, forwarded);
        var (note, pst, tempDir) = WriteAndReadNote(message);
        try { Assert.Equal(icon, note.PC.GetInt32Property(PropertyID.PidTagIconIndex)); }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_NoVerb_NoLastVerbExecuted()
    {
        var message = MinimalMessage(); // not replied, not forwarded

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Null(note.PC.GetInt32Property(PropertyID.PidTagLastVerbExecuted));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    // --- Original header block (PidTagTransportMessageHeaders, 0x007D) ---

    [Fact]
    public void Write_TransportHeadersSet_PidTagTransportMessageHeadersWritten()
    {
        var message = MinimalMessage();
        // Long enough that the value cannot sit inline in the property heap.
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < 200; i++)
            sb.Append("Received: from hop").Append(i).Append(".example.net by mail.example.com; Mon, 01 Jan 2024 00:00:00 +0000\r\n");
        sb.Append("Subject: Test\r\n");
        message.TransportHeaders = sb.ToString();

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal(message.TransportHeaders, note.PC.GetStringProperty((PropertyID)0x007D));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_TransportHeadersAbsent_PropertyNotWritten()
    {
        var message = MinimalMessage();

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Null(note.PC.GetStringProperty((PropertyID)0x007D));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    // --- Reply-To (PidTagReplyRecipientNames 0x0050, PidTagReplyRecipientEntries 0x004F) ---

    [Fact]
    public void Write_ReplyToSet_ReplyRecipientPropertiesWritten()
    {
        var message = MinimalMessage();
        message.ReplyTo = new List<MailAddress>
        {
            new() { Name = "Support Desk", Email = "support@example.com" },
            new() { Email = "other@example.org" },
        };

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal("Support Desk; other@example.org", note.PC.GetStringProperty((PropertyID)0x0050));
            Assert.Equal(
                ReplyRecipientEntries.BuildFlatEntryList(message.ReplyTo),
                note.PC.GetBytesProperty((PropertyID)0x004F));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_ReplyToAbsent_ReplyRecipientPropertiesNotWritten()
    {
        var message = MinimalMessage();

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Null(note.PC.GetStringProperty((PropertyID)0x0050));
            Assert.Null(note.PC.GetBytesProperty((PropertyID)0x004F));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    // --- Sent vs received time (PidTagClientSubmitTime / PidTagMessageDeliveryTime) ---

    private static readonly DateTimeOffset SentAt = new(2024, 1, 1, 6, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ReceivedAt = new(2024, 1, 1, 6, 3, 20, TimeSpan.Zero);

    [Fact]
    public void Write_DateAndReceivedDate_SubmitAndDeliveryTimesDiffer()
    {
        var message = MinimalMessage();
        message.Date = SentAt;
        message.ReceivedDate = ReceivedAt;

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal(SentAt.UtcDateTime, note.PC.GetDateTimeProperty(PropertyID.PidTagClientSubmitTime));
            Assert.Equal(ReceivedAt.UtcDateTime, note.PC.GetDateTimeProperty(PropertyID.PidTagMessageDeliveryTime));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void Write_NoReceivedDate_DeliveryTimeFallsBackToDate()
    {
        var message = MinimalMessage();
        message.Date = SentAt;

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal(SentAt.UtcDateTime, note.PC.GetDateTimeProperty(PropertyID.PidTagClientSubmitTime));
            Assert.Equal(SentAt.UtcDateTime, note.PC.GetDateTimeProperty(PropertyID.PidTagMessageDeliveryTime));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void OnlyReceived_LeavesSubmitTimeAbsent()
    {
        var message = MinimalMessage();
        message.ReceivedDate = ReceivedAt;

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Null(note.PC.GetDateTimeProperty(PropertyID.PidTagClientSubmitTime));
            Assert.Equal(ReceivedAt.UtcDateTime, note.PC.GetDateTimeProperty(PropertyID.PidTagMessageDeliveryTime));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Theory]
    [InlineData(false)]   // the mail has no date
    [InlineData(true)]    // a draft: its Date header is when it was saved, not when it was sent
    public void NoDate_LeavesBothTimesAbsent(bool draft)
    {
        var message = MinimalMessage();
        message.IsDraft = draft;
        if (draft) message.Date = SentAt;

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Null(note.PC.GetDateTimeProperty(PropertyID.PidTagClientSubmitTime));
            Assert.Null(note.PC.GetDateTimeProperty(PropertyID.PidTagMessageDeliveryTime));
            Assert.Equal(draft ? 8 : 0, note.PC.GetInt32Property(PropertyID.PidTagMessageFlags)!.Value & 8);   // MSGFLAG_UNSENT
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    // --- Sender, marks and code page ---

    [Fact]
    public void SenderAndAuthor_AreStoredApart()
    {
        var message = MinimalMessage();
        message.Sender = new MailAddress { Name = "Sam", Email = "sam@example.com" };

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal("Sam", note.PC.GetStringProperty(PropertyID.PidTagSenderName));
            Assert.Equal("sam@example.com", note.PC.GetStringProperty(PropertyID.PidTagSenderEmailAddress));
            Assert.Equal("Alice", note.PC.GetStringProperty(PropertyID.PidTagSentRepresentingName));
            Assert.Equal("alice@example.com", note.PC.GetStringProperty(PropertyID.PidTagSentRepresentingEmailAddress));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Fact]
    public void SensitivityReceiptAndThread_AreStored()
    {
        var message = MinimalMessage();
        message.Sensitivity = 2;
        message.ReadReceiptRequested = true;
        message.ThreadTopic = "Budget";
        message.ThreadIndex = new byte[22];
        message.ThreadIndex[0] = 1;

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal(2, note.PC.GetInt32Property(PropertyID.PidTagSensitivity));
            Assert.True(note.PC.GetBooleanProperty(PropertyID.PidTagReadReceiptRequested));
            Assert.Equal("Budget", note.PC.GetStringProperty(PropertyID.PidTagConversationTopic));
            Assert.Equal(message.ThreadIndex, note.PC.GetBytesProperty(PropertyID.PidTagConversationIndex));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    [Theory]
    [InlineData("body", null)]
    [InlineData(null, "<p>x</p>")]
    [InlineData(null, "")]
    public void Bodies_AreStoredAsTheyAre(string? text, string? html)
    {
        var message = MinimalMessage();
        message.TextBody = text;
        message.HtmlBody = html;

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            Assert.Equal(65001, note.PC.GetInt32Property(PropertyID.PidTagInternetCodepage));
            Assert.Equal(text is not null, note.PC.GetRecordByPropertyID(PropertyID.PidTagBody) is not null);
            Assert.Equal(html is not null, note.PC.GetRecordByPropertyID(PropertyID.PidTagHtml) is not null);
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }

    // --- Addresses without a display name fall back to the address ---

    [Fact]
    public void Write_AddressesWithoutNames_DisplayFieldsShowTheAddresses()
    {
        var message = MinimalMessage();
        message.From = new MailAddress { Email = "sender@example.com" };
        message.To = new List<MailAddress>
        {
            new() { Email = "first@example.com" },
            new() { Name = "Named Person", Email = "named@example.com" },
            new() { Email = "third@example.com" },
        };

        var (note, pst, tempDir) = WriteAndReadNote(message);
        try
        {
            // No empty slots ("first; ; third") and no empty line: scanpst rebuilds PidTagDisplayTo
            // from the recipient table and reports any difference as an inconsistency.
            Assert.Equal("first@example.com; Named Person; third@example.com", note.PC.GetStringProperty(PropertyID.PidTagDisplayTo));
            Assert.Equal("sender@example.com", note.PC.GetStringProperty(PropertyID.PidTagSenderName));
        }
        finally { pst.CloseFile(); Directory.Delete(tempDir, true); }
    }
}
