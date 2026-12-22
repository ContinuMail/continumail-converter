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
            Attach(file, note, new byte[1]); // the reader refuses a message with no sub-nodes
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
    private static JsonDocument BuildAndDump(Func<PSTFile, PSTFolder, Note> build)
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
            return Dump(pst);
        }
        finally { dir.Delete(true); }
    }

    private static Note NewNote(PSTFile file, PSTFolder folder, string subject, string? body = null, string? html = null)
    {
        Note note = Note.CreateNewNote(file, folder.NodeID);
        note.Subject = subject;
        note.PC.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.Note");
        if (body is not null) note.PC.SetStringProperty(PropertyID.PidTagBody, body);
        if (html is not null) note.PC.SetBytesProperty(PropertyID.PidTagHtml, Encoding.ASCII.GetBytes(html));
        note.CreateSubnodeBTreeIfNotExist();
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
