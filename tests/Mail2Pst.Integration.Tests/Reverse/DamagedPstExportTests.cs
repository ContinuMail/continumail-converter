// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Reverse;
using MimeKit;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>Exports small synthetic PSTs that are damaged, unusual or crafted, and reads the mbox back.</summary>
public class DamagedPstExportTests
{
    private sealed class Store(PSTFile file, PSTFolder folder)
    {
        private readonly HashSet<Note> _saved = new(ReferenceEqualityComparer.Instance);
        public PSTFolder Folder => folder;

        public Note New(string subject, string cls = "IPM.Note", string? body = null)
        {
            Note note = Note.CreateNewNote(file, folder.NodeID);
            note.Subject = subject;
            note.PC.SetStringProperty(PropertyID.PidTagMessageClass, cls);
            if (body is not null) note.PC.SetStringProperty(PropertyID.PidTagBody, body);
            note.CreateSubnodeBTreeIfNotExist();
            return note;
        }

        public void Add(Note note)
        {
            note.SaveChanges();
            folder.AddMessage(note);
        }

        public void Attach(Note note, string name, byte[] data, Action<PropertyContext>? change = null)
        {
            var att = AttachmentObject.CreateNewAttachmentObject(file, note.SubnodeBTree);
            att.PC.SetStringProperty(PropertyID.PidTagAttachLongFilename, name);
            att.PC.SetStringProperty(PropertyID.PidTagAttachMimeTag, "application/pdf");
            att.PC.SetInt32Property(PropertyID.PidTagAttachMethod, (int)AttachMethod.ByValue);
            att.PC.SetBytesProperty(PropertyID.PidTagAttachData, data);
            Finish(note, att, change);
        }

        public void Embed(Note outer, Note inner, string name, Action<PropertyContext>? change = null)
        {
            if (!_saved.Contains(inner)) inner.SaveChanges();
            _saved.Add(inner);
            var att = AttachmentObject.CreateNewAttachmentObject(file, outer.SubnodeBTree);
            att.PC.SetInt32Property(PropertyID.PidTagAttachMethod, (int)AttachMethod.EmbeddedMessage);
            att.PC.SetStringProperty(PropertyID.PidTagDisplayName, name);
            att.CreateSubnodeBTreeIfNotExist();
            var id = file.Header.AllocateNextNodeID(NodeTypeName.NID_TYPE_NORMAL_MESSAGE);
            att.SubnodeBTree.InsertSubnodeEntry(id, inner.DataTree, inner.SubnodeBTree);
            att.PC.SetObjectProperty(PropertyID.PidTagAttachData, id, inner.DataTree.TotalDataLength);
            Finish(outer, att, change);
        }

        // AddAttachment reads the properties for the table row, so damage them afterwards.
        private static void Finish(Note note, AttachmentObject att, Action<PropertyContext>? change)
        {
            att.SaveChanges(note.SubnodeBTree);
            note.AddAttachment(att);
            if (change is null) return;
            change(att.PC);
            att.SaveChanges(note.SubnodeBTree);
        }
    }

    private sealed record Result(ExportReport Report, List<MimeMessage> Messages)
    {
        public MimeMessage Get(string subject) => Assert.Single(Messages, m => m.Subject == subject);
    }

    private static Result Export(Action<Store> build, Action<string>? damage = null)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string pst = Path.Combine(dir.FullName, "t.pst");
            PSTFile.CreateEmptyStore(pst);
            var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            try
            {
                file.BeginSavingChanges();
                PSTFolder folder = file.TopOfPersonalFolders.CreateChildFolder("Inbox", FolderItemTypeName.Note);
                build(new Store(file, folder));
                folder.SaveChanges();
                file.EndSavingChanges();
            }
            finally { file.CloseFile(); }
            damage?.Invoke(pst);

            var report = new PstExportRunner().Run(pst, Path.Combine(dir.FullName, "out"), false);
            var messages = new List<MimeMessage>();
            foreach (string mbox in report.MboxFiles)
            {
                var bytes = new MemoryStream(File.ReadAllBytes(mbox));
                if (bytes.Length == 0) continue;
                var parser = new MimeParser(bytes, MimeFormat.Mbox);
                while (!parser.IsEndOfStream) messages.Add(parser.ParseMessage());
            }
            return new Result(report, messages);
        }
        finally { dir.Delete(true); }
    }

    private static void WrongType(PropertyContext pc, PropertyID id)
    {
        pc.RemoveProperty(id);
        if (id is PropertyID.PidTagAttachMethod or PropertyID.PidTagRtfCompressed) pc.SetStringProperty(id, "5");
        else pc.SetInt32Property(id, 5);
    }

    private static byte[] UncompressedRtf(string rtf)
    {
        byte[] text = Encoding.Latin1.GetBytes(rtf), data = new byte[16 + text.Length];
        BitConverter.GetBytes(text.Length + 12).CopyTo(data, 0);
        BitConverter.GetBytes(text.Length).CopyTo(data, 4);
        "MELA"u8.CopyTo(data.AsSpan(8));
        text.CopyTo(data, 16);
        return data;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DamagedDataBlock_LosesOnlyThatAttachment(bool embedded)
    {
        var data = new byte[60000];
        new Random(5).NextBytes(data);
        var r = Export(s =>
        {
            s.Add(s.New("Good", body: "good body"));
            Note bad = s.New("Damaged", body: "kept body");
            s.Attach(bad, "lost.pdf", data);
            s.Attach(bad, "kept.pdf", new byte[] { 1, 2, 3 });
            if (embedded)
            {
                Note outer = s.New("Outer", body: "outer body");
                s.Embed(outer, bad, "Damaged");
                s.Add(outer);
            }
            else s.Add(bad);
        }, pst =>
        {
            // The only high-entropy run in the file is the attachment. Damage its middle block.
            byte[] bytes = File.ReadAllBytes(pst);
            int start = Enumerable.Range(0, (bytes.Length - 4096) / 512).Select(i => i * 512)
                .First(i => bytes.AsSpan(i, 4096).ToArray().Distinct().Count() == 256);
            for (int i = 0; i < 64; i++) bytes[start + 16384 + i] ^= 0x55;
            File.WriteAllBytes(pst, bytes);
        });

        Assert.Equal(2, r.Messages.Count);
        Assert.Equal("good body", r.Get("Good").TextBody.Trim());
        MimeMessage damaged = embedded
            ? Assert.IsType<MessagePart>(Assert.Single(r.Get("Outer").Attachments)).Message : r.Get("Damaged");
        Assert.Equal("kept body", damaged.TextBody.Trim());
        Assert.Equal("kept.pdf", Assert.Single(damaged.Attachments.Cast<MimePart>()).FileName);
        Assert.Contains("lost.pdf", Assert.Single(r.Report.Warnings));
        Assert.Contains("'Inbox'", r.Report.Warnings[0]);
        Assert.Empty(r.Report.Skipped);
    }

    [Theory]
    [InlineData("IPM.Contact")]
    [InlineData("IPM.Appointment")]
    [InlineData("IPM.Task")]
    [InlineData("IPM.DistList")]
    [InlineData("IPM.StickyNote")]
    [InlineData("IPM.Activity")]
    [InlineData("IPM.TaskRequest")]
    public void AttachedOutlookItem_WarnsThatFieldsAreMissing(string cls)
    {
        var r = Export(s =>
        {
            Note outer = s.New("Outer");
            s.Embed(outer, s.New("Jane", cls, "notes"), "Jane");
            s.Add(outer);
        });
        Assert.Contains(cls, Assert.Single(r.Report.Warnings));
        // Keep the text that an email can hold.
        Assert.Equal("notes", Assert.IsType<MessagePart>(Assert.Single(r.Get("Outer").Attachments)).Message.TextBody.Trim());
    }

    [Fact]
    public void AttachedEmailMarkedAsException_IsStillExported()
    {
        var r = Export(s =>
        {
            Note outer = s.New("Outer");
            s.Embed(outer, s.New("Real", body: "important"), "Real",
                pc => pc.SetInt32Property(PropertyID.PidTagAttachmentFlags, (int)AttachmentFlags.afException));
            s.Add(outer);
        });
        Assert.Equal("important", Assert.IsType<MessagePart>(Assert.Single(r.Get("Outer").Attachments)).Message.TextBody.Trim());
    }

    [Theory]
    [InlineData(PropertyID.PidTagAttachMethod)]
    [InlineData(PropertyID.PidTagDisplayName)]
    [InlineData(PropertyID.PidTagAttachmentFlags)]
    public void AttachedEmailWithAMistypedProperty_IsStillExported(PropertyID id)
    {
        var r = Export(s =>
        {
            Note outer = s.New("Outer", body: "outer body");
            s.Embed(outer, s.New("Real", body: "important"), "Real", pc => {
                if (id == PropertyID.PidTagAttachmentFlags) { pc.RemoveProperty(id); pc.SetStringProperty(id, "x"); }
                else WrongType(pc, id); });
            s.Add(outer);
        });
        Assert.Equal("outer body", r.Get("Outer").TextBody.Trim());
        Assert.Equal("important", Assert.IsType<MessagePart>(Assert.Single(r.Get("Outer").Attachments)).Message.TextBody.Trim());
    }

    [Theory]
    [InlineData(PropertyID.PidTagAttachMimeTag)]
    [InlineData(PropertyID.PidTagAttachContentId)]
    [InlineData(PropertyID.PidTagAttachContentLocation)]
    [InlineData(PropertyID.PidTagAttachmentHidden)]
    public void FileWithAMistypedProperty_KeepsItsDataAndTheEmail(PropertyID id)
    {
        var r = Export(s =>
        {
            Note outer = s.New("Outer");
            Note inner = s.New("Inner", body: "inner body");
            s.Attach(inner, "a.pdf", new byte[] { 65, 66 }, pc => WrongType(pc, id));
            s.Embed(outer, inner, "Inner");
            s.Add(outer);
        });
        MimeMessage mail = Assert.IsType<MessagePart>(Assert.Single(r.Get("Outer").Attachments)).Message;
        Assert.Equal("inner body", mail.TextBody.Trim());
        Assert.Equal("a.pdf", Assert.Single(mail.Attachments.Cast<MimePart>()).FileName);
        Assert.NotEmpty(r.Report.Warnings);
    }

    [Theory]
    [InlineData(2, 14)]
    [InlineData(4, 8)]
    public void SharedNestedEmails_StopAtALimitWithOneWarning(int breadth, int depth)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var r = Export(s =>
        {
            Note current = s.New("leaf", body: new string('x', 3000));
            for (int level = 0; level < depth; level++)
            {
                Note outer = s.New("Level " + level);
                for (int i = 0; i < breadth; i++) s.Embed(outer, current, "n");
                current = outer;
            }
            s.Add(current);
            s.Add(s.New("Next"));
        });
        Assert.Single(r.Report.Warnings, w => w.Contains("limit"));
        r.Get("Next");
        r.Get("Level " + (depth - 1));
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(20), $"Took {timer.Elapsed}.");
    }

    [Fact]
    public void ManyDistinctAttachedEmails_AreAllExported()
    {
        var r = Export(s =>
        {
            Note outer = s.New("Outer");
            for (int i = 0; i < 300; i++) s.Embed(outer, s.New("Mail " + i, body: "body " + i), "Mail " + i);
            s.Add(outer);
        });
        Assert.Empty(r.Report.Warnings);
        Assert.Equal(300, r.Get("Outer").Attachments.Count());
    }

    [Fact]
    public void ImapFolderClass_IsExportedAsMail()
    {
        var r = Export(s =>
        {
            s.Folder.PC.SetStringProperty(PropertyID.PidTagContainerClass, "IPF.Imap");
            s.Add(s.New("Imap mail"));
            s.Add(s.New("Sharing", "IPM.Sharing"));
        });
        Assert.Equal(new[] { "Imap mail", "Sharing" }, r.Messages.Select(m => m.Subject));
        Assert.Empty(r.Report.Skipped);
        Assert.Empty(r.Report.Warnings);
    }

    private static Result Rtf(byte[] rtf, string? plain = null) => Export(s =>
    {
        Note note = s.New("RTF", body: plain);
        note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, rtf);
        s.Add(note);
    });

    [Fact]
    public void EncapsulatedRtfWithoutHtml_FallsBackToTheRtfText()
    {
        var r = Rtf(UncompressedRtf(@"{\rtf1\ansi\fromhtml1 \htmlrtf all of the text}"));
        Assert.Contains("all of the text", r.Get("RTF").TextBody);
        Assert.NotEmpty(r.Report.Warnings);
    }

    [Fact]
    public void TruncatedUncompressedRtf_KeepsTextAndWarns()
    {
        var r = Rtf(UncompressedRtf(@"{\rtf1\ansi\fromhtml1 {\*\htmltag64 <p>}hello world and a lot more text}")[..70]);
        Assert.Contains("hello", r.Get("RTF").HtmlBody);
        Assert.Contains(r.Report.Warnings, w => w.Contains("truncated"));
    }

    [Theory]
    [InlineData(@"{\rtf1\ansi\fromhtml1 {\*\htmltag64 <p>}real content}", true)]
    [InlineData(@"{\rtf1\ansi\fromhtml1 {\*\htmltag64 <img src=""https://example.com/x.png"">}}", true)]
    [InlineData(@"{\rtf1\ansi\fromhtml1 {\*\htmltag64 <p>&nbsp;</p>}}", false)]
    [InlineData(@"{\rtf1\ansi\pard real content}", true)]
    [InlineData(@"{\rtf1\ansi\pard\par }", false)]
    public void WhitespacePlainBody_UsesTheRtfOnlyWhenItHasContent(string rtf, bool used)
    {
        var r = Rtf(UncompressedRtf(rtf), " \r\n");
        Assert.Equal(used, r.Get("RTF").HtmlBody is not null);
        if (!used) Assert.Empty(r.Report.Warnings);
    }

    [Fact]
    public void MistypedRtf_KeepsTheMessageAndWarns()
    {
        var r = Export(s =>
        {
            Note note = s.New("RTF");
            note.PC.SetStringProperty(PropertyID.PidTagRtfCompressed, "x");
            s.Add(note);
        });
        r.Get("RTF");
        Assert.Contains(r.Report.Warnings, w => w.Contains("RTF"));
        Assert.Empty(r.Report.Skipped);
    }
}
