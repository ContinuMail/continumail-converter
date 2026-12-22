// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests;

/// <summary>
/// <c>pst-validate --dump</c> on structures the converter's mail path does not write, so the dump's
/// own cargo tests cannot make them: attached messages (attach method 5), a zero-byte attachment, a
/// property of a type the reader does not know, and a damaged named property map. Each was a silent
/// loss or a failure in outlook-pst 1.2.0 as published; see vendor/outlook-pst-MODIFICATIONS.md.
/// Requires MAIL2PST_PST_VALIDATOR.
/// </summary>
[Trait("Category", "IndependentValidation")]
public class PstDumpReaderTests
{
    private const string SkipReason =
        "Set MAIL2PST_PST_VALIDATOR to the built pst-validate exe to run the independent-reader gate.";

    [SkippableFact]
    public void Dump_NestsAttachedMessages_WithSubjectBodyHtmlAndAttachments()
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, SkipReason);

        using JsonDocument dump = BuildAndDump((file, folder) =>
        {
            Note inner = NewNote(file, folder, "Inner", "Inner body", "<p>inner HTML</p>");
            Attach(file, inner, Encoding.ASCII.GetBytes("innermost bytes"));
            inner.SaveChanges();
            Note middle = NewNote(file, folder, "Middle", "Middle body", "<p>middle HTML</p>");
            Attach(file, middle, Encoding.ASCII.GetBytes("middle bytes"));
            Embed(file, middle, inner);
            middle.SaveChanges();
            Note outer = NewNote(file, folder, "Outer", "Outer body", "<p>outer HTML</p>");
            Embed(file, outer, middle);
            return outer;
        });

        Assert.Equal(0, dump.RootElement.GetProperty("unverified").GetInt32());
        JsonElement message = OnlyMessage(dump);
        JsonElement toMiddle = Assert.Single(message.GetProperty("attachments").EnumerateArray());
        Assert.Equal(5, toMiddle.GetProperty("method").GetInt32());
        JsonElement middleMessage = toMiddle.GetProperty("message");
        AssertMessage(middleMessage, "Middle", "Middle body", "<p>middle HTML</p>");
        var attachments = middleMessage.GetProperty("attachments").EnumerateArray().ToList();
        Assert.Equal(2, attachments.Count);
        AssertContent(attachments.Single(a => a.GetProperty("method").GetInt32() == 1), "middle bytes");
        JsonElement innerMessage = attachments.Single(a => a.GetProperty("method").GetInt32() == 5)
            .GetProperty("message");
        AssertMessage(innerMessage, "Inner", "Inner body", "<p>inner HTML</p>");
        AssertContent(Assert.Single(innerMessage.GetProperty("attachments").EnumerateArray()), "innermost bytes");
    }

    [SkippableFact]
    public void Dump_ReadsZeroByteAttachment()
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, SkipReason);

        using JsonDocument dump = BuildAndDump((file, folder) =>
        {
            Note note = NewNote(file, folder, "Empty");
            Attach(file, note, Array.Empty<byte>());
            return note;
        });

        Assert.Equal(0, dump.RootElement.GetProperty("unverified").GetInt32());
        AssertContent(Assert.Single(OnlyMessage(dump).GetProperty("attachments").EnumerateArray()), "");
    }

    [SkippableFact]
    public void Dump_ReportsAndCountsAttachmentItCannotOpen()
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, SkipReason);

        using JsonDocument dump = BuildAndDump((file, folder) =>
        {
            Note note = NewNote(file, folder, "Damaged");
            // Claims to be an attached message but holds plain bytes.
            Attach(file, note, Encoding.ASCII.GetBytes("not a message object"), AttachMethod.EmbeddedMessage);
            return note;
        });

        JsonElement attached = Assert.Single(OnlyMessage(dump).GetProperty("attachments").EnumerateArray());
        Assert.Equal(5, attached.GetProperty("method").GetInt32()); // from the table row
        Assert.NotEmpty(attached.GetProperty("error").GetString()!);
        Assert.Equal(JsonValueKind.Null, attached.GetProperty("message").ValueKind);
        Assert.Equal(1, dump.RootElement.GetProperty("unverified").GetInt32());
    }

    [SkippableFact]
    public void Dump_ShowsUnknownPropertyType_AndKeepsTheLaterProperties()
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, SkipReason);

        using JsonDocument dump = BuildAndDump((file, folder) =>
        {
            Note note = NewNote(file, folder, "Later", "Still here");
            // PtypServerId: a real MAPI type outside the reader's list, on an ID below the others.
            note.PC.SetExternalProperty((PropertyID)0x0002, (PropertyTypeName)0x00FB, new byte[] { 1, 2, 3 });
            return note;
        });

        JsonElement props = OnlyMessage(dump).GetProperty("props");
        Assert.Contains("0x00FB", props.GetProperty("0x0002").GetProperty("error").GetString());
        Assert.EndsWith("Later", props.GetProperty("0x0037").GetString());
        Assert.Equal("Still here", props.GetProperty("0x1000").GetString());
        Assert.Equal(1, dump.RootElement.GetProperty("unverified").GetInt32());
    }

    [SkippableFact]
    public void Dump_ReportsDamagedNamedPropertyRecord()
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, SkipReason);

        using JsonDocument dump = BuildAndDump((file, folder) =>
        {
            Note note = NewNote(file, folder, "Named"); // first: the writer reads the map too
            PSTNode map = file.GetNode((uint)InternalNodeName.NID_NAME_TO_ID_MAP);
            byte[] entries = map.PC.GetBytesProperty(PropertyID.PidTagNameidStreamEntry);
            // Half a record: the end of the stream is not the end of the last whole record.
            map.PC.SetBytesProperty(PropertyID.PidTagNameidStreamEntry, entries.Concat(new byte[4]).ToArray());
            map.SaveChanges();
            return note;
        });

        JsonElement error = Assert.Single(dump.RootElement.GetProperty("errors").EnumerateArray());
        Assert.Equal("named_properties", error.GetProperty("stage").GetString());
        Assert.True(dump.RootElement.GetProperty("unverified").GetInt32() >= 1);
    }

    [SkippableTheory]
    [InlineData("hierarchy_table", false)]
    [InlineData("contents_table", false)]
    [InlineData("associated_table", false)]
    [InlineData("hierarchy_table", true)]
    public void Dump_ReportsUnreadableFolderTable(string stage, bool root)
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, SkipReason);

        using JsonDocument dump = BuildAndDump((file, folder) => NewNote(file, folder, "Kept"), pst =>
            FlipByte(pst, file => FolderTableBlock(file, stage, root)));

        Assert.Contains(dump.RootElement.GetProperty("errors").EnumerateArray(),
            e => e.GetProperty("stage").GetString() == stage);
        Assert.True(dump.RootElement.GetProperty("unverified").GetInt32() >= 1);
    }

    [SkippableFact]
    public void Dump_ReportsUnreadableHasSubfoldersFlag()
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, SkipReason);

        using JsonDocument dump = BuildAndDump((file, folder) =>
        {
            folder.PC.RemoveProperty(PropertyID.PidTagSubfolders);
            folder.PC.SaveChanges(folder.NodeID);
            return NewNote(file, folder, "Kept");
        });

        Assert.Contains(dump.RootElement.GetProperty("errors").EnumerateArray(),
            e => e.GetProperty("error").GetString()!.Contains("has-subfolders"));
    }

    [SkippableFact]
    public void Dump_ReportsAMultiBlockValueThatIsShorterThanItDeclares()
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, SkipReason);

        using JsonDocument dump = BuildAndDump((file, folder) =>
        {
            Note note = NewNote(file, folder, "Short");
            Attach(file, note, new byte[20000]);
            return note;
        }, pst =>
        {
            int offset, size;
            var file = new PSTFile(pst, FileAccess.Read);
            try
            {
                var inbox = (MailFolder)file.TopOfPersonalFolders.FindChildFolder("Inbox");
                AttachmentObject att = inbox.GetNote(0).GetAttachmentObject(0);
                NodeID value = att.PC.GetRecordByPropertyID(PropertyID.PidTagAttachData).HeapOrNodeID.NodeID;
                var entry = file.FindBlockEntryByBlockID(
                    att.SubnodeBTree.GetSubnode(value).DataTree.RootBlock.BlockID.LookupValue);
                (offset, size) = ((int)entry.BREF.ib, (int)entry.cb);
            }
            finally { file.CloseFile(); }
            // The XBLOCK's total length, with the checksum repaired: only the content is wrong.
            byte[] bytes = File.ReadAllBytes(pst);
            BitConverter.GetBytes(20001u).CopyTo(bytes, offset + 4);
            BitConverter.GetBytes(PSTCRCCalculation.ComputeCRC(bytes[offset..(offset + size)], size))
                .CopyTo(bytes, offset + Block.GetTotalBlockLength(size) - 12);
            File.WriteAllBytes(pst, bytes);
        });

        Assert.True(dump.RootElement.GetProperty("unverified").GetInt32() >= 1);
        Assert.Contains("declares 20001", OnlyMessage(dump).GetRawText());
    }

    [SkippableFact]
    public void Dump_KeepsTheClassOfAMessageItCannotOpen()
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, SkipReason);

        using JsonDocument dump = BuildAndDump((file, folder) => NewNote(file, folder, "Broken"), pst =>
            FlipByte(pst, file =>
            {
                var inbox = (MailFolder)file.TopOfPersonalFolders.FindChildFolder("Inbox");
                return file.FindNodeEntryByNodeID(inbox.GetNote(0).NodeID.Value).bidData;
            }));

        JsonElement message = OnlyMessage(dump);
        Assert.Equal("IPM.Note", message.GetProperty("class").GetString());
        Assert.NotEmpty(message.GetProperty("error").GetString()!);
    }

    [SkippableFact]
    public void Dump_ReadsAMessageWithoutSubNodeTree_AndNotesIt()
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, SkipReason);

        using JsonDocument dump = BuildAndDump((file, folder) =>
        {
            Note note = Note.CreateNewNote(file, folder.NodeID);
            note.Subject = "Bare";
            note.PC.SetStringProperty(PropertyID.PidTagBody, "Bare body");
            return note;
        });

        JsonElement message = OnlyMessage(dump);
        AssertNotice(message, "Missing Sub-Node Tree on message");
        Assert.EndsWith("Bare", message.GetProperty("props").GetProperty("0x0037").GetString());
        Assert.Equal("Bare body", message.GetProperty("props").GetProperty("0x1000").GetString());
        Assert.Equal(0, dump.RootElement.GetProperty("unverified").GetInt32());
    }

    [SkippableFact]
    public void Dump_NotesMissingRecipientTable_AndReadsTheRest()
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, SkipReason);

        using JsonDocument dump = BuildAndDump((file, folder) =>
        {
            Note note = NewNote(file, folder, "Nobody", "body", recipient: false);
            Attach(file, note, Encoding.ASCII.GetBytes("kept"));
            return note;
        });

        JsonElement message = OnlyMessage(dump);
        AssertNotice(message, "the message has no recipient table");
        Assert.Equal("body", message.GetProperty("props").GetProperty("0x1000").GetString());
        AssertContent(Assert.Single(message.GetProperty("attachments").EnumerateArray()), "kept");
        Assert.Equal(0, dump.RootElement.GetProperty("unverified").GetInt32());
    }

    [SkippableFact]
    public void Dump_ReportsAttachmentWithNoRowInTheTable()
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, SkipReason);

        using JsonDocument dump = BuildAndDump((file, folder) =>
        {
            Note note = NewNote(file, folder, "Orphan");
            Attach(file, note, new byte[] { 1 });
            var lost = AttachmentObject.CreateNewAttachmentObject(file, note.SubnodeBTree);
            lost.PC.SetInt32Property(PropertyID.PidTagAttachMethod, (int)AttachMethod.ByValue);
            lost.SaveChanges(note.SubnodeBTree); // saved, never added to the table
            return note;
        });

        Assert.Contains("no row", OnlyMessage(dump).GetProperty("error").GetString());
        Assert.Equal(1, dump.RootElement.GetProperty("unverified").GetInt32());
    }

    [SkippableFact]
    public void Dump_ReportsTwoNamedEntriesClaimingOneId()
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, SkipReason);

        using JsonDocument dump = BuildAndDump((file, folder) =>
        {
            Note note = NewNote(file, folder, "Named"); // first: the writer reads the map too
            PSTNode map = file.GetNode((uint)InternalNodeName.NID_NAME_TO_ID_MAP);
            byte[] entries = map.PC.GetBytesProperty(PropertyID.PidTagNameidStreamEntry);
            map.PC.SetBytesProperty(PropertyID.PidTagNameidStreamEntry, entries.Concat(entries.Take(8)).ToArray());
            map.SaveChanges();
            return note;
        });

        Assert.Contains(dump.RootElement.GetProperty("errors").EnumerateArray(),
            e => e.GetProperty("error").GetString()!.Contains("claim"));
    }

    [SkippableFact]
    public void Dump_DoesNotPassAnAttachmentObjectItDidNotRead()
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, SkipReason);

        using JsonDocument dump = BuildAndDump((file, folder) =>
        {
            Note note = NewNote(file, folder, "Unread");
            var att = AttachmentObject.CreateNewAttachmentObject(file, note.SubnodeBTree);
            att.PC.SetInt32Property(PropertyID.PidTagAttachMethod, 0); // afNone: nothing opens the object
            att.PC.SetObjectProperty(PropertyID.PidTagAttachData, new NodeID(0x8004), 10);
            att.SaveChanges(note.SubnodeBTree);
            note.AddAttachment(att);
            return note;
        });

        JsonElement attachment = Assert.Single(OnlyMessage(dump).GetProperty("attachments").EnumerateArray());
        Assert.True(attachment.GetProperty("props").GetProperty("0x3701").TryGetProperty("error", out _));
        Assert.Equal(1, dump.RootElement.GetProperty("unverified").GetInt32());
    }

    [SkippableTheory]
    [InlineData("hierarchy_table", false)]
    [InlineData("hierarchy_table", true)]
    [InlineData("contents_table", true)]
    [InlineData("associated_table", false)]
    public void Validate_ReportsUnreadableFolderTable(string stage, bool root)
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, SkipReason);

        ValidatorResult result = BuildAndRead((file, folder) => NewNote(file, folder, "Kept"),
            pst => FlipByte(pst, file => FolderTableBlock(file, stage, root)), Validate);

        Assert.False(result.Opened);
        Assert.Contains(result.Errors, e => e.Stage == stage);
    }

    [SkippableFact]
    public void Validate_ReportsUnreadableHasSubfoldersFlag()
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, SkipReason);

        ValidatorResult result = BuildAndRead((file, folder) =>
        {
            folder.PC.RemoveProperty(PropertyID.PidTagSubfolders);
            folder.PC.SaveChanges(folder.NodeID);
            return NewNote(file, folder, "Kept");
        }, null, Validate);

        Assert.False(result.Opened);
        Assert.Contains(result.Errors, e => e.Message.Contains("has-subfolders"));
    }

    [SkippableFact]
    public void Validate_AcceptsASoundStore()
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, SkipReason);

        ValidatorResult result = BuildAndRead((file, folder) => NewNote(file, folder, "Kept"), null, Validate);

        Assert.True(result.Opened);
        Assert.Empty(result.Errors);
    }

    [SkippableFact]
    public void Dump_ReportsAMultiBlockTableCellThatIsShorterThanItDeclares()
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, SkipReason);

        using JsonDocument dump = BuildAndDump((file, folder) =>
        {
            Note note = NewNote(file, folder, "Cell", recipient: false);
            note.AddRecipient(new MessageRecipient("R", new string('a', 10000), false));
            return note;
        }, pst =>
        {
            // Every XBLOCK of the 20000-byte address cells, with its checksum repaired.
            byte[] bytes = File.ReadAllBytes(pst);
            int changed = 0;
            for (int offset = 0; offset + 64 <= bytes.Length; offset += 64)
            {
                if (bytes[offset] != 1 || bytes[offset + 1] != 1 || BitConverter.ToUInt32(bytes, offset + 4) != 20000)
                    continue;
                int size = 8 + 8 * BitConverter.ToUInt16(bytes, offset + 2);
                BitConverter.GetBytes(20001u).CopyTo(bytes, offset + 4);
                BitConverter.GetBytes(PSTCRCCalculation.ComputeCRC(bytes[offset..(offset + size)], size))
                    .CopyTo(bytes, offset + Block.GetTotalBlockLength(size) - 12);
                changed++;
            }
            Assert.NotEqual(0, changed);
            File.WriteAllBytes(pst, bytes);
        });

        Assert.Contains("declares 20001", OnlyMessage(dump).GetProperty("recipients").GetRawText());
        Assert.True(dump.RootElement.GetProperty("unverified").GetInt32() >= 1);
    }

    // Too long for the heap, so the message gets a sub-node tree without any table in it.
    private static readonly string LongBody = new('b', 5000);

    private const string LostAttachments = "the message says it has attachments, but none can be found";
    private const string LostRecipients = "the message names recipients, but has no recipient table";

    [SkippableTheory]
    [InlineData(0x0E07, "no tree")]
    [InlineData(0x0E1B, "no tree")]
    [InlineData(0x0E07, "no table")]
    [InlineData(0x0E1B, "no table")]
    [InlineData(0x0E07, "empty table")]
    public void Dump_ReportsAttachmentsTheMessageSaysItHas_ButCannotBeFound(int flag, string shape)
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, SkipReason);

        using JsonDocument dump = BuildAndDump((file, folder) =>
        {
            Note note = shape == "no tree" ? Bare(file, folder) : NewNote(file, folder, "Lost");
            if (shape == "empty table") note.CreateAttachmentTableIfNotExist();
            ClaimAttachments(note, flag);
            return note;
        });

        JsonElement message = OnlyMessage(dump);
        Assert.Equal(LostAttachments, message.GetProperty("error").GetString());
        Assert.Equal(1, dump.RootElement.GetProperty("unverified").GetInt32());
    }

    [SkippableFact]
    public void Dump_ReportsLostAttachmentsOfAnAttachedMessage()
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, SkipReason);

        using JsonDocument dump = BuildAndDump((file, folder) =>
        {
            Note outer = NewNote(file, folder, "Outer");
            Note inner = NewNote(file, folder, "Inner");
            ClaimAttachments(inner, 0x0E07);
            inner.SaveChanges();
            Embed(file, outer, inner);
            return outer;
        });

        JsonElement inner = Assert.Single(OnlyMessage(dump).GetProperty("attachments").EnumerateArray())
            .GetProperty("message");
        Assert.Equal(LostAttachments, inner.GetProperty("error").GetString());
        Assert.Equal(1, dump.RootElement.GetProperty("unverified").GetInt32());
    }

    [SkippableTheory]
    [InlineData(0x0E04)]
    [InlineData(0x0E03)]
    [InlineData(0x0E02)]
    public void Dump_ReportsNamedRecipientsWithoutARecipientTable(int property)
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, SkipReason);

        using JsonDocument dump = BuildAndDump((file, folder) =>
        {
            Note note = NewNote(file, folder, "Unaddressed", LongBody, recipient: false);
            note.PC.SetStringProperty((PropertyID)property, "R");
            return note;
        });

        JsonElement message = OnlyMessage(dump);
        Assert.Equal(LostRecipients, message.GetProperty("error").GetString());
        Assert.False(message.TryGetProperty("notices", out _), message.GetRawText());
        Assert.Equal(1, dump.RootElement.GetProperty("unverified").GetInt32());
    }

    [SkippableFact]
    public void Dump_OnlyNotesAbsentStructures_WhenTheMessageClaimsNothing()
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null, SkipReason);

        using JsonDocument dump = BuildAndDump((file, folder) =>
        {
            Note note = NewNote(file, folder, "Plain", LongBody, recipient: false);
            note.PC.SetStringProperty(PropertyID.PidTagDisplayTo, "");
            note.PC.SetBooleanProperty((PropertyID)0x0E1B, false);
            return note;
        });

        AssertNotice(OnlyMessage(dump), "the message has no recipient table");
        Assert.Equal(0, dump.RootElement.GetProperty("unverified").GetInt32());
    }

    private static Note Bare(PSTFile file, PSTFolder folder)
    {
        Note note = Note.CreateNewNote(file, folder.NodeID);
        note.Subject = "Bare";
        return note;
    }

    private static void ClaimAttachments(Note note, int flag)
    {
        if (flag == 0x0E07)
            note.PC.SetInt32Property(PropertyID.PidTagMessageFlags, 0x10);
        else
            note.PC.SetBooleanProperty((PropertyID)flag, true);
    }

    private static void AssertNotice(JsonElement message, string text)
    {
        Assert.False(message.TryGetProperty("error", out _), message.GetRawText());
        Assert.Equal(text, Assert.Single(message.GetProperty("notices").EnumerateArray()).GetString());
    }

    private static BlockID FolderTableBlock(PSTFile file, string stage, bool root)
    {
        PSTFolder folder = root ? file.TopOfPersonalFolders : file.TopOfPersonalFolders.FindChildFolder("Inbox");
        uint type = stage switch
        {
            "hierarchy_table" => (uint)NodeTypeName.NID_TYPE_HIERARCHY_TABLE,
            "contents_table" => (uint)NodeTypeName.NID_TYPE_CONTENTS_TABLE,
            _ => (uint)NodeTypeName.NID_TYPE_ASSOC_CONTENTS_TABLE,
        };
        return file.FindNodeEntryByNodeID((folder.NodeID.Value & ~0x1Fu) | type).bidData;
    }

    private static ValidatorResult Validate(string pst) => PstValidatorRunner.Run(pst, TimeSpan.FromSeconds(60));

    /// <summary>Flips one byte in the data block <paramref name="pick"/> names, so its checksum fails.</summary>
    private static void FlipByte(string pst, Func<PSTFile, BlockID> pick)
    {
        int offset;
        var file = new PSTFile(pst, FileAccess.Read);
        try { offset = (int)file.FindBlockEntryByBlockID(pick(file).LookupValue).BREF.ib; }
        finally { file.CloseFile(); }
        byte[] bytes = File.ReadAllBytes(pst);
        bytes[offset + 10] ^= 0x55;
        File.WriteAllBytes(pst, bytes);
    }

    private static JsonElement OnlyMessage(JsonDocument dump) =>
        Assert.Single(dump.RootElement.GetProperty("messages").EnumerateArray());

    private static void AssertMessage(JsonElement message, string subject, string body, string html)
    {
        JsonElement props = message.GetProperty("props");
        Assert.EndsWith(subject, props.GetProperty("0x0037").GetString());
        Assert.Equal(body, props.GetProperty("0x1000").GetString());
        Assert.Equal(Encoding.ASCII.GetBytes(html), props.GetProperty("0x1013").GetProperty("base64").GetBytesFromBase64());
    }

    private static void AssertContent(JsonElement attachment, string content)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(content);
        Assert.Equal(bytes.Length, attachment.GetProperty("size").GetInt32());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            attachment.GetProperty("sha256").GetString());
    }

    /// <summary>Builds a PST holding the one message <paramref name="build"/> returns, and dumps it.</summary>
    private static JsonDocument BuildAndDump(Func<PSTFile, PSTFolder, Note> build,
        Action<string>? damage = null) => BuildAndRead(build, damage, Dump);

    private static T BuildAndRead<T>(Func<PSTFile, PSTFolder, Note> build, Action<string>? damage, Func<string, T> read)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string pst = Path.Combine(dir.FullName, "dump.pst");
            PSTFile.CreateEmptyStore(pst);
            var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            try
            {
                file.BeginSavingChanges();
                PSTFolder folder = file.TopOfPersonalFolders.CreateChildFolder("Inbox", FolderItemTypeName.Note);
                Note note = build(file, folder);
                note.SaveChanges();
                folder.AddMessage(note);
                folder.SaveChanges();
                file.EndSavingChanges();
            }
            finally { file.CloseFile(); }
            damage?.Invoke(pst);
            return read(pst);
        }
        finally { dir.Delete(true); }
    }

    private static Note NewNote(PSTFile file, PSTFolder folder, string subject, string? body = null, string? html = null,
        bool recipient = true)
    {
        Note note = Note.CreateNewNote(file, folder.NodeID);
        note.Subject = subject;
        note.PC.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.Note");
        if (body is not null) note.PC.SetStringProperty(PropertyID.PidTagBody, body);
        if (html is not null) note.PC.SetBytesProperty(PropertyID.PidTagHtml, Encoding.ASCII.GetBytes(html));
        note.CreateSubnodeBTreeIfNotExist();
        if (recipient) note.AddRecipient(new MessageRecipient("R", "r@example.com", false));
        return note;
    }

    private static void Attach(PSTFile file, Note note, byte[] data, AttachMethod claimed = AttachMethod.ByValue)
    {
        var att = AttachmentObject.CreateNewAttachmentObject(file, note.SubnodeBTree);
        att.PC.SetInt32Property(PropertyID.PidTagAttachMethod, (int)claimed);
        att.PC.SetBytesProperty(PropertyID.PidTagAttachData, data);
        att.SaveChanges(note.SubnodeBTree);
        note.AddAttachment(att);
    }

    /// <summary><paramref name="inner"/> must already be saved.</summary>
    private static void Embed(PSTFile file, Note outer, Note inner)
    {
        var att = AttachmentObject.CreateNewAttachmentObject(file, outer.SubnodeBTree);
        att.PC.SetInt32Property(PropertyID.PidTagAttachMethod, (int)AttachMethod.EmbeddedMessage);
        att.CreateSubnodeBTreeIfNotExist();
        var id = file.Header.AllocateNextNodeID(NodeTypeName.NID_TYPE_NORMAL_MESSAGE);
        att.SubnodeBTree.InsertSubnodeEntry(id, inner.DataTree, inner.SubnodeBTree);
        att.PC.SetObjectProperty(PropertyID.PidTagAttachData, id, inner.DataTree.TotalDataLength);
        att.SaveChanges(outer.SubnodeBTree);
        outer.AddAttachment(att);
    }

    private static JsonDocument Dump(string pst)
    {
        var start = new ProcessStartInfo(PstValidatorRunner.ValidatorPath!)
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add("--dump");
        start.ArgumentList.Add(pst);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("pst-validate --dump timed out");
        }
        Assert.Equal(0, process.ExitCode);
        return JsonDocument.Parse(stdout.GetAwaiter().GetResult());
    }
}
