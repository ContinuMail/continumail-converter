// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests;

/// <summary>
/// <c>pst-validate --dump</c> on attached messages (attach method 5), which the converter's mail path
/// does not write, so the dump's own cargo tests cannot make them. outlook-pst 1.2.0 cannot open them
/// (no PtypObject support; see the tool's README), so the dump has to say so and never pass them.
/// If a crate upgrade breaks this test, nest the message under <c>message</c> instead.
/// Requires MAIL2PST_PST_VALIDATOR.
/// </summary>
[Trait("Category", "IndependentValidation")]
public class PstDumpEmbeddedMessageTests
{
    [SkippableFact]
    public void Dump_ReportsAndCountsAttachedMessageItCannotOpen()
    {
        Skip.If(PstValidatorRunner.ValidatorPath is null,
            "Set MAIL2PST_PST_VALIDATOR to the built pst-validate exe to run the independent-reader gate.");

        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string pst = Path.Combine(dir.FullName, "embedded.pst");
            Build(pst);

            using JsonDocument dump = Dump(pst);

            JsonElement outer = Assert.Single(dump.RootElement.GetProperty("messages").EnumerateArray());
            JsonElement attached = Assert.Single(outer.GetProperty("attachments").EnumerateArray());
            Assert.Equal(5, attached.GetProperty("method").GetInt32());
            Assert.NotEmpty(attached.GetProperty("error").GetString()!);
            Assert.Equal(JsonValueKind.Null, attached.GetProperty("message").ValueKind);
            Assert.Equal(1, dump.RootElement.GetProperty("unverified").GetInt32());
        }
        finally { dir.Delete(true); }
    }

    private static void Build(string pst)
    {
        PSTFile.CreateEmptyStore(pst);
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            file.BeginSavingChanges();
            PSTFolder folder = file.TopOfPersonalFolders.CreateChildFolder("Inbox", FolderItemTypeName.Note);

            Note inner = NewNote(file, folder, "Inner");
            inner.SaveChanges();

            Note outer = NewNote(file, folder, "Outer");
            var att = AttachmentObject.CreateNewAttachmentObject(file, outer.SubnodeBTree);
            att.PC.SetInt32Property(PropertyID.PidTagAttachMethod, (int)AttachMethod.EmbeddedMessage);
            att.CreateSubnodeBTreeIfNotExist();
            var id = file.Header.AllocateNextNodeID(NodeTypeName.NID_TYPE_NORMAL_MESSAGE);
            att.SubnodeBTree.InsertSubnodeEntry(id, inner.DataTree, inner.SubnodeBTree);
            att.PC.SetObjectProperty(PropertyID.PidTagAttachData, id, inner.DataTree.TotalDataLength);
            att.SaveChanges(outer.SubnodeBTree);
            outer.AddAttachment(att);
            outer.SaveChanges();
            folder.AddMessage(outer);

            folder.SaveChanges();
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
    }

    private static Note NewNote(PSTFile file, PSTFolder folder, string subject)
    {
        Note note = Note.CreateNewNote(file, folder.NodeID);
        note.Subject = subject;
        note.PC.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.Note");
        note.CreateSubnodeBTreeIfNotExist();
        return note;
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
