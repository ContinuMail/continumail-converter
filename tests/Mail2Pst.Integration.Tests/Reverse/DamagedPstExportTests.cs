// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using MimeKit;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>Exports small synthetic PSTs that are damaged, unusual or crafted, and reads the mbox back.</summary>
[Collection("Alone")]
public class DamagedPstExportTests
{
    private sealed class Store(PSTFile file, PSTFolder folder)
    {
        private readonly HashSet<Note> _saved = new(ReferenceEqualityComparer.Instance);
        public PSTFolder Folder => folder;
        public PSTFile File => file;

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

    private static Result Export(Action<Store> build, Action<string>? damage = null, Action<IReadOnlyList<string>>? measure = null)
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
            if (measure is not null)
            {
                measure(report.MboxFiles);
                return new Result(report, messages);
            }
            foreach (string mbox in report.MboxFiles)
            {
                var bytes = new MemoryStream(File.ReadAllBytes(mbox));
                if (bytes.Length == 0) continue;
                // Stored headers are exported whole, also when they are larger than the library reads by default.
                var parser = new MimeParser(new ParserOptions { MaxHeaderLength = 1 << 20 }, bytes, MimeFormat.Mbox);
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

    internal static byte[] UncompressedRtf(string rtf)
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
        Assert.Equal("good body", r.Get("Good").TextBody?.Trim());
        MimeMessage? damaged = embedded
            ? Assert.IsType<MessagePart>(Assert.Single(r.Get("Outer").Attachments)).Message : r.Get("Damaged");
        Assert.NotNull(damaged);
        Assert.Equal("kept body", damaged.TextBody?.Trim());
        Assert.Equal("kept.pdf", Assert.Single(damaged.Attachments.Cast<MimePart>()).FileName);
        Assert.Contains("lost.pdf", Assert.Single(r.Report.Warnings));
        Assert.Equal("attachment-data-omitted-checksum", Assert.Single(r.Report.Issues).Code);
        Assert.Equal(3, r.Report.ExitCode);
        Assert.Contains("'Inbox'", r.Report.Warnings[0]);
        Assert.Empty(r.Report.Skipped);
    }

    [Theory]
    [InlineData("IPM.Appointment")]     // without a time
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
        // The user may keep it.
        Assert.Equal(RunOutcome.SourceIncomplete, r.Report.Outcome);
        // Keep the text that an email can hold.
        Assert.Equal("notes", Assert.IsType<MessagePart>(Assert.Single(r.Get("Outer").Attachments)).Message?.TextBody?.Trim());
    }

    private static string FileOf(Result r, string name)
    {
        MimePart file = Assert.IsAssignableFrom<MimePart>(Assert.Single(r.Get("Outer").Attachments));
        Assert.Equal(name, file.FileName);
        using var bytes = new MemoryStream();
        Assert.NotNull(file.Content);
        file.Content.DecodeTo(bytes);
        return System.Text.Encoding.UTF8.GetString(bytes.ToArray()).Replace("\r\n ", "");
    }

    [Fact]
    public void AttachedContact_IsACardFile()
    {
        var r = Export(s =>
        {
            Note outer = s.New("Outer"), jane = s.New("Jane Bak\u00F8r", "IPM.Contact", "notes");
            jane.PC.SetStringProperty(PropertyID.PidTagDisplayName, "Jane Bak\u00F8r");
            jane.PC.SetStringProperty((PropertyID)0x3A08, "+45 12345678");
            s.Embed(outer, jane, "Jane Bak\u00F8r");
            s.Add(outer);
        });
        string card = FileOf(r, "Jane Bak\u00F8r.vcf");
        Assert.StartsWith("BEGIN:VCARD", card);
        Assert.Contains("FN:Jane Bak\u00F8r", card);
        Assert.Contains("+45 12345678", card);
        Assert.Contains("NOTE:notes", card);
        Assert.Empty(r.Report.Issues);
        Assert.Equal(RunOutcome.Complete, r.Report.Outcome);
    }

    [Fact]
    public void AttachedTask_IsACalendarFile()
    {
        var r = Export(s =>
        {
            Note outer = s.New("Outer");
            s.Embed(outer, s.New("Paint", "IPM.Task", "notes"), "Paint");
            s.Add(outer);
        });
        string file = FileOf(r, "Paint.ics");
        Assert.Contains("SUMMARY:Paint", file);
        Assert.Contains("DESCRIPTION:notes", file);
        Assert.DoesNotContain("Inbox", file);
        Assert.NotEqual(RunOutcome.Incomplete, r.Report.Outcome);
    }

    /// <summary>A damaged PST can have an item in itself. Each one inside is read and checked, so the work must not double with every step.</summary>
    [Theory]
    [InlineData("IPM.Task")]
    [InlineData("IPM.Contact")]
    public void ItemsInItems_ComeToAnEnd(string cls)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var r = Export(s =>
        {
            Note inner = s.New("Level 0", cls, "notes");
            for (int i = 1; i <= 30; i++)
            {
                Note around = s.New("Level " + i, cls, "notes");
                s.Embed(around, inner, "Level " + (i - 1));
                inner = around;
            }
            Note outer = s.New("Outer");
            s.Embed(outer, inner, "Level 30");
            s.Add(outer);
        });
        Assert.Single(r.Get("Outer").Attachments);
        Assert.NotEmpty(r.Report.Issues);       // the deepest are not in it
        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 20);
    }

    [Fact]
    public void AttachedItemsWithoutAnId_AreNotTheSameOne()
    {
        var r = Export(s =>
        {
            foreach (string name in new[] { "One", "Two" })
            {
                Note outer = s.New("Outer " + name);
                s.Embed(outer, s.New(name, "IPM.Task"), name);
                s.Add(outer);
            }
        });
        Assert.Equal(2, r.Messages.Select(m => { using var b = new MemoryStream(); var file = (MimePart)m.Attachments.Single(); Assert.NotNull(file.Content); file.Content.DecodeTo(b); return System.Text.Encoding.UTF8.GetString(b.ToArray()).Split("\r\n").Single(l => l.StartsWith("UID:")); }).Distinct().Count());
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
        Assert.Equal("important", Assert.IsType<MessagePart>(Assert.Single(r.Get("Outer").Attachments)).Message?.TextBody?.Trim());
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
        Assert.Equal("outer body", r.Get("Outer").TextBody?.Trim());
        Assert.Equal("important", Assert.IsType<MessagePart>(Assert.Single(r.Get("Outer").Attachments)).Message?.TextBody?.Trim());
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
        MimeMessage? mail = Assert.IsType<MessagePart>(Assert.Single(r.Get("Outer").Attachments)).Message;
        Assert.NotNull(mail);
        Assert.Equal("inner body", mail.TextBody?.Trim());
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

    private static string[] Codes(Result r) => r.Report.Issues.Select(i => i.Code).ToArray();

    private static Result Body(string rtf, string? plain, Action<PropertyContext> change) => Export(s =>
    {
        Note note = s.New("RTF", body: plain);
        note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, UncompressedRtf(rtf));
        change(note.PC);
        s.Add(note);
    });

    [Fact]
    public void RtfBesidePlainText_KeepsFormatting()
    {
        Result r = Rtf(UncompressedRtf(@"{\rtf1\ansi\pard {\b Bold} text}"), "Bold text");
        MimeMessage mail = r.Get("RTF");
        Assert.Equal("Bold text", mail.TextBody?.TrimEnd());
        Assert.Contains("<span style=\"font-weight:bold\">Bold</span> text", mail.HtmlBody);
        Assert.Equal(["text/plain", "text/html"], mail.BodyParts.Select(p => p.ContentType.MimeType));
        Assert.Empty(r.Report.Issues);
    }

    [Fact]
    public void HtmlInRtf_KeepsTheLink()
    {
        Result r = Rtf(UncompressedRtf(@"{\rtf1\ansi\fromhtml1 {\*\htmltag <a href=""https://example.com/pay"">}here{\*\htmltag </a>}}"), "here");
        Assert.Contains("<a href=\"https://example.com/pay\">here</a>", r.Get("RTF").HtmlBody);
        Assert.Equal("here", r.Get("RTF").TextBody?.TrimEnd());
        Assert.Empty(r.Report.Issues);
    }

    // The text alone says everything, so there is nothing to add to it.
    [Theory]
    [InlineData(@"{\rtf1\ansi\fromtext\pard Bold text}", "Bold text", null, null)]
    [InlineData(@"{\rtf1\ansi\pard Bold text\par}", "Bold text", null, null)]
    [InlineData(@"{\rtf1\ansi\pard {\b Bold} text\par}", "Bold text", 1, null)]        // PidTagNativeBody: plain text
    public void StoredPlainText_IsUnchanged(string rtf, string plain, int? native, bool? inSync)
    {
        Result r = Body(rtf, plain, pc =>
        {
            if (native is { } n) pc.SetInt32Property((PropertyID)0x1016, n);
            if (inSync is { } known) pc.SetBooleanProperty((PropertyID)0x0E1F, known);
        });
        Assert.Equal(plain, r.Get("RTF").TextBody?.TrimEnd());
        Assert.Null(r.Get("RTF").HtmlBody);
        Assert.Empty(r.Report.Issues);
    }

    [Theory]
    [InlineData(@"{\rtf1\ansi\pard same text\par}", 2, null)]
    [InlineData(@"{\rtf1\ansi\pard {\b same} text\par}", null, false)]
    public void RtfThatCounts_IsUsed(string rtf, int? native, bool? inSync)
    {
        Result r = Body(rtf, "same text", pc =>
        {
            if (native is { } n) pc.SetInt32Property((PropertyID)0x1016, n);
            if (inSync is { } known) pc.SetBooleanProperty((PropertyID)0x0E1F, known);
        });
        Assert.NotNull(r.Get("RTF").HtmlBody);
        Assert.Empty(r.Report.Issues);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("a text")]
    public void RtfFeatureOutsideTheList_IsReported(string? plain)
    {
        Result r = Rtf(UncompressedRtf(@"{\rtf1\ansi\pard a {\outl text}}"), plain);
        Assert.Contains("a text", r.Get("RTF").HtmlBody);
        Assert.Equal(["rtf-body-converted"], Codes(r));
    }

    [Fact]
    public void UnreadableRtfBesidePlainText_IsReported()
    {
        Result r = Rtf([1, 2, 3], "text");
        Assert.Equal("text", r.Get("RTF").TextBody?.TrimEnd());
        Assert.Equal(["rtf-body-omitted"], Codes(r));
    }

    [Fact]
    public void PictureInRtf_StaysInTheText()
    {
        byte[] png = Convert.FromHexString("89504e470d0a1a0a0000000d49484452");
        Result r = Export(s =>
        {
            Note note = s.New("RTF", body: "ab");
            note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, UncompressedRtf($@"{{\rtf1\ansi\pard a{{\pict\pngblip\picwgoal100\pichgoal100 {Convert.ToHexString(png)}}}b}}"));
            s.Attach(note, "real.pdf", [1, 2]);
            s.Add(note);
        });
        MimeMessage mail = r.Get("RTF");
        MimePart picture = Assert.Single(mail.BodyParts.OfType<MimePart>(), p => p.ContentType.IsMimeType("image", "png"));
        Assert.Contains($"src=\"cid:{picture.ContentId}\"", mail.HtmlBody);
        Assert.Null(picture.FileName);
        Assert.Equal("real.pdf", Assert.Single(mail.Attachments).ContentDisposition?.FileName);
        using var data = new MemoryStream();
        Assert.NotNull(picture.Content);
        picture.Content.DecodeTo(data);
        Assert.Equal(png, data.ToArray());
        Assert.Empty(r.Report.Issues);
    }

    [Theory]
    [InlineData(null, null, null)]       // only <meta charset>
    [InlineData(20127, null, null)]
    [InlineData(null, 1252, "none")]     // only the page of the message
    [InlineData(20127, 1252, "none")]
    [InlineData(65000, null, "utf7")]
    [InlineData(null, 1252, "utf8")]     // whole letters in UTF-8 are no accident
    public void HtmlCodePage_IsFound(int? stated, int? message, string? kind)
    {
        const string meta = "<meta charset=windows-1252>";
        byte[] html = kind switch
        {
            "utf7" => Encoding.ASCII.GetBytes("<p>Bl+AOU-b+AOY-r</p>"),
            "utf8" => Encoding.UTF8.GetBytes("<p>Blåbær</p>"),
            _ => Encoding.Latin1.GetBytes((kind is null ? meta : "") + "<p>Blåbær</p>"),
        };
        Result r = Export(s =>
        {
            Note note = s.New("HTML");
            note.PC.SetBytesProperty(PropertyID.PidTagHtml, html);
            note.PC.RemoveProperty(PropertyID.PidTagInternetCodepage);   // a new note has one
            if (stated is { } page) note.PC.SetInt32Property(PropertyID.PidTagInternetCodepage, page);
            note.PC.RemoveProperty((PropertyID)0x3FFD);
            if (message is { } own) note.PC.SetInt32Property((PropertyID)0x3FFD, own);
            s.Add(note);
        });
        Assert.Contains("<p>Blåbær</p>", r.Get("HTML").HtmlBody);
        Assert.Empty(r.Report.Issues);
    }

    [Fact]
    public void HtmlInNoKnownCodePage_KeepsItsBytes()
    {
        byte[] html = [.. "<p>"u8, 0xC3, 0x28, 0x81, .. "</p>"u8];
        Result r = Export(s =>
        {
            Note note = s.New("HTML");
            note.PC.SetBytesProperty(PropertyID.PidTagHtml, html);
            note.PC.SetInt32Property(PropertyID.PidTagInternetCodepage, 65001);
            s.Add(note);
        });
        var part = Assert.IsType<TextPart>(r.Get("HTML").Body);
        using var data = new MemoryStream();
        Assert.NotNull(part.Content);
        part.Content.DecodeTo(data);
        Assert.Equal((Convert.ToHexString(html), "utf-8"), (Convert.ToHexString(data.ToArray()), part.ContentType.Charset));
        // Outlook and Thunderbird show the same letters as damaged. The PST has nothing better.
        Assert.Equal(("html-decoding-fallback", IssueOrigin.Source), (Assert.Single(r.Report.Issues).Code, r.Report.Issues[0].Origin));
    }

    /// <summary>The HTML or the message names a character set that we do not know, so another program can perhaps read it. One that was tried says nothing more.</summary>
    [Theory]
    [InlineData("x-unheard-of", null, IssueOrigin.Converter)]
    [InlineData(null, 4711, IssueOrigin.Converter)]
    [InlineData("utf-8", 1252, IssueOrigin.Source)]
    [InlineData("shift_jis", null, IssueOrigin.Source)]
    public void HtmlThatFitsNothing_IsOurLossWhenItNamesWhatWeDoNotKnow(string? inHtml, int? message, IssueOrigin origin)
    {
        byte[] html = [.. System.Text.Encoding.ASCII.GetBytes(inHtml is null ? "<p>" : $"<meta charset=\"{inHtml}\"><p>"), 0xC3, 0x28, 0x81, .. "</p>"u8];
        Result r = Export(s =>
        {
            Note note = s.New("HTML");
            note.PC.SetBytesProperty(PropertyID.PidTagHtml, html);
            note.PC.SetInt32Property(PropertyID.PidTagInternetCodepage, 65001);
            note.PC.RemoveProperty((PropertyID)0x3FFD);
            if (message is { } page) note.PC.SetInt32Property((PropertyID)0x3FFD, page);
            s.Add(note);
        });
        Assert.Equal(origin, Assert.Single(r.Report.Issues, i => i.Code == "html-decoding-fallback").Origin);
    }

    /// <summary>Another statement about the letters exists, or none. Then the damage can be ours.</summary>
    [Theory]
    [InlineData(65001, "text/html; charset=x-unheard-of")]
    [InlineData(4711, null)]
    public void HtmlThatFitsNothing_IsOurLossWhenMoreIsSaid(int page, string? type)
    {
        byte[] html = [.. "<p>"u8, 0xC3, 0x28, 0x81, .. "</p>"u8];
        Result r = Export(s =>
        {
            Note note = s.New("HTML");
            note.PC.SetBytesProperty(PropertyID.PidTagHtml, html);
            note.PC.SetInt32Property(PropertyID.PidTagInternetCodepage, page);
            note.PC.RemoveProperty((PropertyID)0x3FFD);
            if (type is not null) note.PC.SetStringProperty(PropertyID.PidTagTransportMessageHeaders, $"Subject: HTML\r\nContent-Type: {type}\r\n");
            s.Add(note);
        });
        Assert.Contains(r.Report.Issues, i => i.Code == "html-decoding-fallback" && i.Origin == IssueOrigin.Converter);
    }

    [Theory]
    [InlineData(1251, null)]
    [InlineData(0, 1251)]      // the page of the folder
    [InlineData(null, 1251)]
    [InlineData(65001, 1251)]  // the bytes do not fit the first
    public void EightBitText_IsRead(int? message, int? folder)
    {
        Encoding cyrillic = CodePagesEncodingProvider.Instance.GetEncoding(1251)!;
        Result r = Export(s =>
        {
            void Set(PropertyContext pc, PropertyID id, string text)
            {
                pc.RemoveProperty(id);
                pc.SetExternalProperty(id, PropertyTypeName.PtypString8, cyrillic.GetBytes(text));
            }
            if (folder is { } page) s.Folder.PC.SetInt32Property((PropertyID)0x3FFD, page);
            Note note = s.New("x");
            note.PC.DecodeString8 = cyrillic.GetString;   // the folder keeps a copy of some texts
            Set(note.PC, PropertyID.PidTagSubject, "Привет");
            Set(note.PC, PropertyID.PidTagBody, "Мир");
            Set(note.PC, PropertyID.PidTagMessageClass, "IPM.Note");
            note.PC.RemoveProperty((PropertyID)0x3FFD);
            if (message is { } own) note.PC.SetInt32Property((PropertyID)0x3FFD, own);
            s.Attach(note, "x", [1], pc => Set(pc, PropertyID.PidTagAttachLongFilename, "Файл.pdf"));
            s.Add(note);
        });
        MimeMessage mail = r.Get("Привет");
        Assert.Equal("Мир", mail.TextBody?.TrimEnd());
        Assert.Equal("Файл.pdf", Assert.Single(mail.Attachments).ContentDisposition?.FileName);
        Assert.Empty(r.Report.Issues);
    }

    [Fact]
    public void EightBitTextWithoutAFittingPage_IsReported()
    {
        Result r = Export(s =>
        {
            Note note = s.New("x");
            note.PC.SetExternalProperty(PropertyID.PidTagBody, PropertyTypeName.PtypString8, [0xC3, 0x28]);
            note.PC.SetInt32Property((PropertyID)0x3FFD, 65001);
            s.Add(note);
        });
        Assert.Contains("property-unreadable", Codes(r));
    }

    [Theory]
    [InlineData(0x1090, 2)]     // PidTagFlagStatus
    [InlineData(0x1081, 102)]   // PidTagLastVerbExecuted
    public void StateOfAnAttachedEmail_IsReported(int property, int value)
    {
        Result One(bool set) => Export(s =>
        {
            Note outer = s.New("Outer", body: "a"), inner = s.New("Inner", body: "b");
            if (set) inner.PC.SetInt32Property((PropertyID)property, value);
            s.Embed(outer, inner, "Inner");
            s.Add(outer);
        });
        Assert.Empty(Codes(One(false)));
        Assert.Equal(new[] { "attached-state-not-shown" }, Codes(One(true)));
    }

    // Who did not get the mail and when the meeting is are in properties of their own. An mbox mail made from the text alone lacks them.
    [Theory]
    [InlineData("REPORT.IPM.Note.NDR", null)]
    [InlineData("report.IPM.Schedule.Meeting.Request.DR", null)]
    [InlineData("IPM.Schedule.Meeting.Request", null)]
    [InlineData("IPM.Schedule.Meeting.Resp.Pos", "Yes")]
    public void ReportsAndMeetings_SayWhatTheyLose(string type, string? body)
    {
        var r = Export(s =>
        {
            s.Add(s.New("Special", type, body));
            Note outer = s.New("Outer", body: "a");
            s.Embed(outer, s.New("Inner", type, body), "Inner");
            s.Add(outer);
            s.Add(s.New("Post", "IPM.Post", "text"));
        });
        Assert.Equal(RunOutcome.Incomplete, r.Report.Outcome);
        Assert.Equal(new[] { ("special-item-partial", 1), ("special-item-partial", 2) }, r.Report.Issues.Select(i => (i.Code, int.Parse(i.ItemReference!.Split('/', ':', '#')[^1]))));
        Assert.Equal(body ?? "", r.Get("Special").TextBody?.TrimEnd());
        Assert.DoesNotContain(r.Report.Warnings, w => w.Contains("Special") || w.Contains("Inner"));
    }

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
    [InlineData(@"{\rtf1\ansi\fromhtml1 {\*\htmltag64 <stylesheet>real</stylesheet>}}", true)]
    [InlineData(@"{\rtf1\ansi\fromhtml1 {\*\htmltag64 <STYLE type=a>x</stylesheet>y</style >}}", false)]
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

    // ---- Crafted or damaged structures. Checksums are valid, so only the content itself is wrong. ----

    private static T Read<T>(string pst, string subject, Func<PSTFile, Note, T> pick)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            var inbox = (MailFolder)file.TopOfPersonalFolders.FindChildFolder("Inbox");
            for (int i = 0; i < inbox.MessageCount; i++)
                if (inbox.GetNote(i) is var note && note.Subject == subject) return pick(file, note);
            throw new InvalidOperationException("Message not found.");
        }
        finally { file.CloseFile(); }
    }

    private static BlockBTreeEntry Entry(PSTFile file, ulong bid) => file.FindBlockEntryByBlockID(new BlockID(bid).LookupValue);

    [Fact]
    public void UnsupportedItemInMailFolder_IsIncomplete()
    {
        var r = Export(s => s.Add(s.New("Yellow", "IPM.StickyNote")));
        Assert.Single(r.Report.Skipped);
        Assert.Equal(4, r.Report.ExitCode);
        Assert.Equal("notes-left-out", Assert.Single(r.Report.Issues).Code);
    }

    [Fact]
    public void MessageBlockChecksumMismatch_SkipsOnlyDamagedMessage()
    {
        var r = Export(s =>
        {
            s.Add(s.New("Bad"));
            s.Add(s.New("Good"));
        }, pst =>
        {
            int offset = Read(pst, "Bad", (f, n) => (int)Entry(f, n.DataTree.RootBlock.BlockID.Value).BREF.ib);
            byte[] bytes = File.ReadAllBytes(pst);
            bytes[offset + 20] ^= 0x55; // Leave the original block CRC intact.
            File.WriteAllBytes(pst, bytes);
        });

        Assert.Equal("Good", Assert.Single(r.Messages).Subject);
        Assert.Contains("InvalidChecksumException", Assert.Single(r.Report.Skipped).Reason);
        Assert.Empty(r.Report.Warnings);
        Assert.Equal(3, r.Report.ExitCode);
        Assert.Equal("message-unreadable-checksum", r.Report.Issues[0].Code);
    }

    private static ulong DataBlockOf(Note note)
    {
        AttachmentObject att = note.GetAttachmentObject(0);
        return att.SubnodeBTree.GetSubnode(att.PC.GetRecordByPropertyID(PropertyID.PidTagAttachData).HeapOrNodeID.NodeID).DataTree.RootBlock.BlockID.Value;
    }

    private static ulong PropertyBlockOf(Note note, PropertyID id) =>
        note.SubnodeBTree.GetSubnode(note.PC.GetRecordByPropertyID(id).HeapOrNodeID.NodeID).DataTree.RootBlock.BlockID.Value;

    private static ulong TableBlockOf(Note note, InternalNodeName table) =>
        note.SubnodeBTree.GetSubnode((uint)table).DataTree.RootBlock.BlockID.Value;

    // Sets the declared total length of a multi-block value and repairs the checksum.
    private static void SetTotalLength(string pst, Func<Note, ulong> pick, uint length)
    {
        var (offset, size) = Read(pst, "Bad", (f, n) => { var e = Entry(f, pick(n)); return ((int)e.BREF.ib, (int)e.cb); });
        byte[] bytes = File.ReadAllBytes(pst);
        BitConverter.GetBytes(length).CopyTo(bytes, offset + 4);
        BitConverter.GetBytes(PSTCRCCalculation.ComputeCRC(bytes[offset..(offset + size)], size))
            .CopyTo(bytes, offset + Block.GetTotalBlockLength(size) - 12);
        File.WriteAllBytes(pst, bytes);
    }

    // Points a block somewhere else in every block index page and repairs the page checksums.
    private static void SetOffset(string pst, Func<Note, ulong> pick, ulong offset)
    {
        ulong bid = Read(pst, "Bad", (_, n) => pick(n)) & ~1UL;
        byte[] b = File.ReadAllBytes(pst);
        int changed = 0;
        for (int page = 0; page + 512 <= b.Length; page += 512)
        {
            if (b[page + 496] != 0x80 || b[page + 497] != 0x80 || b[page + 491] != 0) continue;
            for (int e = 0; e < b[page + 488]; e++)
                if ((BitConverter.ToUInt64(b, page + e * 24) & ~1UL) == bid)
                {
                    BitConverter.GetBytes(offset).CopyTo(b, page + e * 24 + 8);
                    changed++;
                }
            BitConverter.GetBytes(PSTCRCCalculation.ComputeCRC(b[page..(page + 512)], 496)).CopyTo(b, page + 500);
        }
        Assert.NotEqual(0, changed);
        File.WriteAllBytes(pst, b);
    }

    private static void GoodAndBad(Store s, int size)
    {
        s.Add(s.New("Good", body: "good body"));
        Note bad = s.New("Bad", body: "kept body");
        s.Attach(bad, "lost.pdf", new byte[size]);
        s.Attach(bad, "kept.pdf", new byte[] { 1, 2, 3 });
        s.Add(bad);
    }

    private static void AssertOnlyTheAttachmentIsLost(Result r)
    {
        Assert.Empty(r.Report.Skipped);
        Assert.Equal("good body", r.Get("Good").TextBody?.Trim());
        Assert.Equal("kept body", r.Get("Bad").TextBody?.Trim());
        Assert.Equal("kept.pdf", Assert.Single(r.Get("Bad").Attachments.Cast<MimePart>()).FileName);
        Assert.Single(r.Report.Warnings);
    }

    [Theory]
    [InlineData(0x7FFFFFFFu)]
    [InlineData(0xFFFFFFFFu)]
    [InlineData(0x10000000u)]
    [InlineData(60100u)]
    [InlineData(100u)]
    public void FalseAttachmentLength_LosesOnlyThatAttachment(uint length) =>
        AssertOnlyTheAttachmentIsLost(Export(s => GoodAndBad(s, 60000), pst => SetTotalLength(pst, DataBlockOf, length)));

    [Theory]
    [InlineData(1UL << 63)]
    [InlineData(1UL << 62)]
    [InlineData(1UL << 45)]
    [InlineData(0x7FFFFFFFFFFFF000UL)]
    [InlineData(0x7FFFFFFFFFFFFFC0UL)]
    public void FalseBlockOffset_LosesOnlyThatAttachment(ulong offset) =>
        AssertOnlyTheAttachmentIsLost(Export(s => GoodAndBad(s, 5000), pst => SetOffset(pst, DataBlockOf, offset)));

    // H1 of the fuzzer: one such mail stopped the export of all others. It is no edit either.
    [Theory]
    [InlineData("file")]
    [InlineData("recipients")]
    [InlineData("file inside")]
    public void DamageUnderAKeptOriginal_CostsNoOtherMail(string what)
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string data = System.Convert.ToBase64String(Enumerable.Range(0, 30_000).Select(i => (byte)(i * 7 % 251)).ToArray());
            string Mail(string subject) => $"From: a@example.com\nTo: b@example.com\nSubject: {subject}\nMessage-ID: <{subject}@example.com>\nMIME-Version: 1.0\nContent-Type: multipart/mixed; boundary=m\n\n--m\nContent-Type: text/plain\n\nkept body\n" +
                $"--m\nContent-Type: application/pdf; name=lost.pdf\nContent-Disposition: attachment; filename=lost.pdf\nContent-Transfer-Encoding: base64\n\n{data}\n--m--\n";
            string bad = what == "file inside" ? "From: a@example.com\nTo: b@example.com\nSubject: Bad\nMIME-Version: 1.0\nContent-Type: multipart/mixed; boundary=o\n\n--o\nContent-Type: text/plain\n\nkept body\n--o\nContent-Type: message/rfc822\n\n" + Mail("inner") + "\n--o--\n" : Mail("Bad");
            string source = Path.Combine(dir, "source");
            File.WriteAllText(source, string.Concat(new[] { Mail("One"), bad, Mail("Three") }.Select(m => "From - Mon Jan 01 00:00:00 2024\n" + m + "\n")));
            string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" },
                new MboxParser(keepOriginals: true).Parse(source).Select(p => new PlannedMessage { TargetFolderPath = ["Inbox"], Message = p.Message! }), dir, new ConversionReport()));
            SetOffset(pst, n => what switch
            {
                "recipients" => TableBlockOf(n, InternalNodeName.NID_RECIPIENT_TABLE),
                "file" => DataBlockOf(n),
                _ => n.GetAttachmentObject(0).OpenMessage() is var inner && inner.GetAttachmentObject(0) is var file ? file.SubnodeBTree.GetSubnode(file.PC.GetRecordByPropertyID(PropertyID.PidTagAttachData).HeapOrNodeID.NodeID).DataTree.RootBlock.BlockID.Value : 0,
            }, 0x4400);

            ExportReport report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
            string text = File.ReadAllText(Assert.Single(report.MboxFiles));
            Assert.Contains("Subject: One", text);
            Assert.Contains("Subject: Three", text);
            Assert.Equal((2, 0), (report.OriginalsReturned, report.ChangedSinceImport));
            Assert.NotEqual(0, report.ExitCode);
            if (what != "recipients" || text.Contains("Subject: Bad")) { Assert.Equal(1, report.OriginalsDamaged); Assert.Contains("original-damaged", report.Issues.Select(i => i.Code)); Assert.Contains("kept body", text); }
        }
        finally { Directory.Delete(dir, true); }
    }

    // The mail around it was edited in Outlook, so its own original does not count any more. That of the mail inside does.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DamageUnderTheOriginalOfAnAttachedMail_IsSaidAfterAnEditOutside(bool damaged)
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string data = System.Convert.ToBase64String(Enumerable.Range(0, 30_000).Select(i => (byte)(i * 7 % 251)).ToArray());
            string source = Path.Combine(dir, "source");
            File.WriteAllText(source, "From - Mon Jan 01 00:00:00 2024\nFrom: a@example.com\nSubject: Bad\nMIME-Version: 1.0\nContent-Type: multipart/mixed; boundary=o\n\n--o\nContent-Type: text/plain\n\nouter body\n--o\nContent-Type: message/rfc822\n\n" +
                "From: c@example.com\nSubject: Inner\nMIME-Version: 1.0\nContent-Type: multipart/mixed; boundary=m\n\n--m\nContent-Type: text/plain\n\nkept body\n" +
                $"--m\nContent-Type: application/pdf; name=lost.pdf\nContent-Disposition: attachment; filename=lost.pdf\nContent-Transfer-Encoding: base64\n\n{data}\n--m--\n\n--o--\n\n");
            string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" },
                new MboxParser(keepOriginals: true).Parse(source).Select(p => new PlannedMessage { TargetFolderPath = ["Inbox"], Message = p.Message! }), dir, new ConversionReport()));
            var file = new PSTFile(pst, FileAccess.ReadWrite);
            try
            {
                file.BeginSavingChanges();
                Note note = Note.GetNote(file, file.TopOfPersonalFolders.FindChildFolder("Inbox").GetMessage(0).NodeID);
                note.PC.SetStringProperty(PropertyID.PidTagBody, "edited in Outlook");
                note.SaveChanges();
                file.EndSavingChanges();
            }
            finally { file.CloseFile(); }
            if (damaged) SetOffset(pst, n => n.GetAttachmentObject(0).OpenMessage() is var inner && inner.GetAttachmentObject(0) is var lost ? lost.SubnodeBTree.GetSubnode(lost.PC.GetRecordByPropertyID(PropertyID.PidTagAttachData).HeapOrNodeID.NodeID).DataTree.RootBlock.BlockID.Value : 0, 0x4400);

            ExportReport report = new PstExportRunner().Run(pst, Path.Combine(dir, "out"), false);
            string text = File.ReadAllText(Assert.Single(report.MboxFiles));
            Assert.Contains("edited in Outlook", text);
            Assert.Contains("kept body", text);
            Assert.Equal(damaged ? (0, 0, 1) : (0, 1, 0), (report.OriginalsReturned, report.ChangedSinceImport, report.OriginalsDamaged));
            Assert.Equal(damaged, report.Issues.Any(i => i.Code == "original-damaged"));
            Assert.Equal(damaged, report.ExitCode != 0);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void FalseBodyLength_KeepsTheMessage()
    {
        var r = Export(s =>
        {
            Note bad = s.New("Bad", body: "kept body");
            bad.PC.SetBytesProperty(PropertyID.PidTagHtml, new byte[20000]);
            s.Add(bad);
        }, pst => SetTotalLength(pst, n => PropertyBlockOf(n, PropertyID.PidTagHtml), 0x7FFFFFFF));
        Assert.Equal("kept body", r.Get("Bad").TextBody?.Trim());
        Assert.Contains("HTML", Assert.Single(r.Report.Warnings));
    }

    [Theory]
    [InlineData("html", "HTML")]
    [InlineData("plain", "text body")]
    [InlineData("transport", "headers")]
    [InlineData("recipients", "recipients")]
    [InlineData("attachments", "attachments")]
    public void DamagedPart_KeepsTheRestOfTheMessage(string part, string named)
    {
        var r = Export(s =>
        {
            Note bad = s.New("Bad", body: new string('p', 5000));
            bad.PC.SetBytesProperty(PropertyID.PidTagHtml, Encoding.UTF8.GetBytes("<p>" + new string('h', 6000)));
            bad.PC.SetStringProperty(PropertyID.PidTagTransportMessageHeaders, "X-Test: " + new string('t', 4000));
            bad.AddRecipient(new MessageRecipient("R", "r@example.com", false));
            s.Attach(bad, "a.pdf", new byte[10]);
            s.Add(bad);
        }, pst =>
        {
            int offset = Read(pst, "Bad", (f, n) => (int)Entry(f, part switch
            {
                "html" => PropertyBlockOf(n, PropertyID.PidTagHtml),
                "plain" => PropertyBlockOf(n, PropertyID.PidTagBody),
                "transport" => PropertyBlockOf(n, PropertyID.PidTagTransportMessageHeaders),
                "attachments" => TableBlockOf(n, InternalNodeName.NID_ATTACHMENT_TABLE),
                _ => TableBlockOf(n, InternalNodeName.NID_RECIPIENT_TABLE),
            }).BREF.ib);
            byte[] bytes = File.ReadAllBytes(pst);
            bytes[offset + 20] ^= 0x55;
            File.WriteAllBytes(pst, bytes);
        });
        Assert.Empty(r.Report.Skipped);
        MimeMessage m = r.Get("Bad");
        Assert.Contains(named, Assert.Single(r.Report.Warnings));
        Assert.Equal(part != "html", m.HtmlBody is not null);
        Assert.Equal(part != "plain", m.TextBody is not null);
        Assert.Equal(part != "recipients", m.To.Count > 0);
        Assert.Equal(part != "attachments", m.Attachments.Any());
    }

    [Theory]
    [InlineData(PropertyID.PidTagInternetCodepage)]
    [InlineData(PropertyID.PidTagTransportMessageHeaders)]
    [InlineData(PropertyID.PidTagLastVerbExecuted)]
    [InlineData(PropertyID.PidTagMessageClass)]
    [InlineData(PropertyID.PidTagInReplyToId)]
    public void MistypedMessageProperty_KeepsTheMessage(PropertyID id)
    {
        var r = Export(s =>
        {
            // Adding the message reads its properties for the table row, so damage them afterwards.
            Note bad = s.New("Bad", body: "kept body");
            s.Add(bad);
            bad.PC.RemoveProperty(id);
            if (id is PropertyID.PidTagInternetCodepage or PropertyID.PidTagLastVerbExecuted) bad.PC.SetStringProperty(id, "x");
            else bad.PC.SetInt32Property(id, 5);
            bad.SaveChanges();
        });
        Assert.Equal("kept body", r.Get("Bad").TextBody?.Trim());
        Assert.NotEmpty(r.Report.Warnings);
        Assert.Empty(r.Report.Skipped);
    }

    [Fact]
    public void HtmlStoredAsText_IsExported()
    {
        var r = Export(s =>
        {
            Note note = s.New("Bad");
            note.PC.RemoveProperty(PropertyID.PidTagHtml);
            note.PC.SetStringProperty(PropertyID.PidTagHtml, "<p>bl\u00e5b\u00e6r</p>");
            s.Add(note);
        });
        Assert.Contains("bl\u00e5b\u00e6r", r.Get("Bad").HtmlBody);
        Assert.Empty(r.Report.Warnings);
    }

    [Theory]
    [InlineData(PropertyID.PidTagContainerClass, false)]
    [InlineData(PropertyID.PidTagContainerClass, true)]
    [InlineData(PropertyID.PidTagDisplayName, false)]
    [InlineData(PropertyID.PidTagDisplayName, true)]
    public void MistypedFolderProperty_LosesNoMail(PropertyID id, bool nested)
    {
        var r = Export(s =>
        {
            s.Add(s.New("In inbox"));
            PSTFolder parent = nested ? s.Folder : s.File.TopOfPersonalFolders;
            foreach (string name in new[] { "One", "Two" })
            {
                PSTFolder child = parent.CreateChildFolder(name, FolderItemTypeName.Note);
                new Store(s.File, child).Add(new Store(s.File, child).New("In " + name));
                if (name == "One") { child.PC.RemoveProperty(id); child.PC.SetInt32Property(id, 1); }
                child.SaveChanges();
            }
        });
        Assert.Equal(new[] { "In One", "In Two", "In inbox" }, r.Messages.Select(m => m.Subject).Order(StringComparer.Ordinal));
        Assert.Single(r.Report.Warnings, w => w.Contains("older", StringComparison.OrdinalIgnoreCase) && w.Contains("unreadable"));
    }

    [Fact]
    public void FolderListedInsideItself_IsVisitedOnce()
    {
        var r = Export(s =>
        {
            s.Add(s.New("A"));
            TableContext children = s.Folder.GetHierarchyTable();
            children.AddRow(s.Folder.NodeID.Value);
            children.SaveChanges(s.Folder.GetHierarchyTableNodeID());
        });
        r.Get("A");
        Assert.Single(r.Report.Warnings);
    }

    [Fact]
    public void AttachmentSharedByAttachedEmails_IsKeptInEach()
    {
        var data = new byte[1_000_000];
        new Random(1).NextBytes(data);
        var r = Export(s =>
        {
            Note inner = s.New("inner", body: "x");
            s.Attach(inner, "big.pdf", data);
            Note top = s.New("top");
            for (int i = 0; i < 4; i++) s.Embed(top, inner, "i" + i);
            s.Add(top);
        });
        Assert.Empty(r.Report.Warnings);
        var copies = r.Get("top").Attachments.Cast<MessagePart>().Select(p => { Assert.NotNull(p.Message); return (MimePart)Assert.Single(p.Message.Attachments); }).ToList();
        Assert.Equal(4, copies.Count);
        foreach (MimePart copy in copies)
        {
            using var ms = new MemoryStream();
            Assert.NotNull(copy.Content);
            copy.Content.DecodeTo(ms);
            Assert.Equal(data, ms.ToArray());
        }
    }

    [Theory]
    [InlineData("attachment")]
    [InlineData("header")]
    [InlineData("rows")]
    public void ContentSharedByManyAttachedEmails_StopsAtALimit(string kind)
    {
        long before = GC.GetTotalAllocatedBytes();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var r = Export(s =>
        {
            Note inner = s.New("inner", body: "x");
            if (kind == "attachment") s.Attach(inner, "big.pdf", new byte[500_000]);
            if (kind == "header") inner.PC.SetStringProperty(PropertyID.PidTagTransportMessageHeaders, "X-A: " + new string('t', 400_000));
            if (kind == "rows")
                for (int i = 0; i < 300; i++) s.Attach(inner, "a", new byte[] { 1 }, pc => pc.RemoveProperty(PropertyID.PidTagAttachData));
            Note mid = s.New("mid"), top = s.New("top");
            for (int i = 0; i < 50; i++) s.Embed(mid, inner, "i");
            for (int i = 0; i < 20; i++) s.Embed(top, mid, "m");
            s.Add(top);
            s.Add(s.New("Next"));
        });
        r.Get("top");
        r.Get("Next");
        Assert.Single(r.Report.Warnings, w => w.Contains("limit"));
        Assert.DoesNotContain(r.Report.Warnings, w => w.Contains("unreadable data"));
        Assert.True(r.Report.Warnings.Count < 1100, $"{r.Report.Warnings.Count} warnings.");
        if (kind == "rows") Assert.Contains(r.Report.Warnings, w => w.Contains("more warnings"));
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(20), $"Took {timer.Elapsed}.");
        Assert.True(GC.GetTotalAllocatedBytes() - before < 6L << 30);
    }

    [Fact]
    public void ReadErrorInABody_StopsTheExport()
    {
        if (!OperatingSystem.IsWindows()) return;   // byte-range locks do not block reads elsewhere
        FileStream? held = null;
        try
        {
            Assert.ThrowsAny<IOException>(() => Export(s =>
            {
                Note bad = s.New("Bad", body: "x");
                bad.PC.SetBytesProperty(PropertyID.PidTagHtml, new byte[60000]);
                s.Add(bad);
            }, pst =>
            {
                // Another program's byte-range lock makes Windows fail the read, like a failing drive.
                long offset = Read(pst, "Bad", (f, n) => (long)Entry(f, PropertyBlockOf(n, PropertyID.PidTagHtml)).BREF.ib);
                held = new FileStream(pst, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();   // the test ended above
                held.Lock(offset, 8);
            }));
        }
        finally { held?.Dispose(); }
    }

    [Theory]
    [InlineData(@"{\rtf1\ansi\pard {\pict\pngblip 89504e47}}")]
    [InlineData(@"{\rtf1\ansi\fromhtml1 {\*\htmltag64 <v:imagedata src=""a.png"">}}")]
    [InlineData(@"{\rtf1\ansi\fromhtml1 {\*\htmltag64 <input value=""Yes"">}}")]
    public void BlankPlainBodyNextToAPicture_IsNotDroppedSilently(string rtf)
    {
        var r = Rtf(UncompressedRtf(rtf), " \r\n");
        Assert.True(r.Get("RTF").HtmlBody is not null || r.Report.Warnings.Count > 0);
    }

    [Fact]
    public void ManyUnclosedStyleTags_DoNotStallTheExport()
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        string tags = string.Concat(Enumerable.Repeat("<style>", 800_000));
        Rtf(UncompressedRtf(@"{\rtf1\ansi\fromhtml1 {\*\htmltag64 " + tags + "}}"), " \r\n").Get("RTF");
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(10), $"Took {timer.Elapsed}.");
    }

    // Rewrites the row index of a table: its header holds key size, entry size, level count and root.
    private static void SetRowIndex(TableContext table, string kind)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance;
        var info = (TableContextInfo)typeof(TableContext).GetField("m_tcInfo", hidden)!.GetValue(table)!;
        HeapOnNode heap = table.Heap;
        byte[] header = heap.GetHeapItem(info.hidRowIndex);
        if (kind == "no sizes") { header[1] = 0; header[2] = 0; }
        else
        {
            byte[] index = new byte[8 * (kind == "repeated" ? 300 : 1)];
            HeapID id = heap.AddItemToHeap(index);
            HeapID next = kind == "itself" ? id : new HeapID(header, 4);
            for (int at = 0; at < index.Length; at += 8) BitConverter.GetBytes(next.Value).CopyTo(index, at + 4);
            Assert.Equal(id.Value, heap.ReplaceHeapItem(id, index).Value);
            header[3] = kind == "itself" ? (byte)255 : (byte)1;
            BitConverter.GetBytes(id.Value).CopyTo(header, 4);
        }
        heap.ReplaceHeapItem(info.hidRowIndex, header);
    }

    [Theory]
    [InlineData("no sizes")]
    [InlineData("itself")]
    [InlineData("repeated")]
    public async Task CraftedRowIndex_LosesOnlyThatTable(string kind)
    {
        Task<Result> run = Task.Run(() => Export(s =>
        {
            Note bad = s.New("Bad", body: "kept body");
            s.Attach(bad, "a.pdf", new byte[] { 1 });
            bad.AddRecipient(new MessageRecipient("R", "r@example.com", false));
            s.Add(bad);
            SetRowIndex(bad.AttachmentTable, kind);
            bad.SaveChanges();
        }));
        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(20))));
        Result r = await run;
        Assert.Equal("kept body", r.Get("Bad").TextBody?.Trim());
        Assert.Single(r.Get("Bad").To);
        Assert.Empty(r.Get("Bad").Attachments);
        Assert.Contains("attachments", Assert.Single(r.Report.Warnings));
    }

    [Fact]
    public void FolderWithADamagedName_KeepsItsMail()
    {
        var r = Export(s =>
        {
            s.Add(s.New("A"));
            s.Folder.PC.SetStringProperty(PropertyID.PidTagDisplayName, new string('n', 5000));
        }, pst =>
        {
            int offset;
            var file = new PSTFile(pst, FileAccess.Read);
            try
            {
                PSTFolder folder = file.TopOfPersonalFolders.GetChildFolders().Single(f => f.MessageCount == 1);
                offset = (int)Entry(file, folder.SubnodeBTree.GetSubnode(folder.PC.GetRecordByPropertyID(PropertyID.PidTagDisplayName)
                    .HeapOrNodeID.NodeID).DataTree.RootBlock.BlockID.Value).BREF.ib;
            }
            finally { file.CloseFile(); }
            byte[] bytes = File.ReadAllBytes(pst);
            bytes[offset + 20] ^= 0x55;
            File.WriteAllBytes(pst, bytes);
        });
        r.Get("A");
        Assert.Contains("name", Assert.Single(r.Report.Warnings));
    }

    [Theory]
    [InlineData(252, 1)]
    [InlineData(255, 1)]
    [InlineData(300, 3)]
    [InlineData(200, 200)]
    public void LongFolderNames_AreKeptBesideAShorterFileName(int length, int depth)
    {
        var r = Export(s =>
        {
            PSTFolder folder = s.File.TopOfPersonalFolders;
            for (int i = 0; i < depth; i++) folder = folder.CreateChildFolder(new string((char)('a' + i % 26), length), FolderItemTypeName.Note);
            var deepest = new Store(s.File, folder);
            deepest.Add(deepest.New("Deep"));
            folder.SaveChanges();
        });
        r.Get("Deep");
        // About twenty levels fit in a Thunderbird profile, with file names of two letters.
        Assert.Equal(depth, r.Report.Folders.Count(f => f.Renamed));
        Assert.Equal(Math.Max(0, depth - 20), r.Report.Issues.Count(i => i.Code == "folder-path-too-long"));
        Assert.Equal(depth > 20 ? RunOutcome.Incomplete : RunOutcome.Complete, r.Report.Outcome);
        // The last one depends on how long the path of the temporary folder is.
        Assert.All(r.Report.Issues, i => Assert.Contains((i.Code, i.Origin), new[] { ("empty-folders-omitted", IssueOrigin.Notice), ("folder-name-after-opening", IssueOrigin.Notice), ("folder-path-too-long", IssueOrigin.Converter), ("export-path-too-long", IssueOrigin.Notice) }));
    }

    [Theory]
    [InlineData(50, false)]
    [InlineData(100, true)]
    public void ContentSharedByManyMessages_StopsAtALimitForTheExport(int count, bool limited)
    {
        var data = new byte[1_000_000];
        new Random(1).NextBytes(data);
        long size = 0;
        var r = Export(s =>
        {
            Note inner = s.New("inner", body: "x");
            s.Attach(inner, "big.pdf", data);
            for (int i = 0; i < count; i++)
            {
                Note top = s.New("top " + i, body: "body " + i);
                for (int j = 0; j < 4; j++) s.Embed(top, inner, "i");
                s.Add(top);
            }
        }, measure: files => size = files.Sum(f => new FileInfo(f).Length));
        Assert.Equal(count, r.Report.MessagesExported);
        Assert.Equal(limited, r.Report.Warnings.Any(w => w.Contains("limit")));
        Assert.True(size < 480_000_000, $"{size} bytes written.");
    }

    [Fact]
    public void ManyWarningsFromOneMessage_AreCounted()
    {
        var r = Export(s =>
        {
            Note many = s.New("Many");
            for (int i = 0; i < 1500; i++) s.Attach(many, "a" + i, new byte[] { 1 }, pc => pc.SetStringProperty(PropertyID.PidTagAttachMimeTag, "no type"));
            s.Add(many);
        });
        Assert.Equal(1500, r.Get("Many").Attachments.Count());
        Assert.Equal(1001, r.Report.Warnings.Count);
        Assert.Contains("500 more", r.Report.Warnings[^1]);
    }

    [Fact]
    public void TooManyAttachedEmails_StopAtALimit()
    {
        var r = Export(s =>
        {
            Note inner = s.New("inner"), mid = s.New("mid"), top = s.New("top");
            for (int i = 0; i < 101; i++) s.Embed(mid, inner, "i");
            for (int i = 0; i < 100; i++) s.Embed(top, mid, "m");
            s.Add(top);
        });
        static int Count(MimeMessage? m) { Assert.NotNull(m); return m.Attachments.OfType<MessagePart>().Sum(p => 1 + Count(p.Message)); }
        Assert.Equal(10_000, Count(r.Get("top")));
        Assert.Contains("limit", Assert.Single(r.Report.Warnings));
    }

    [Theory]
    [InlineData(16, false)]
    [InlineData(17, true)]
    public void MailsInsideMails_BelowTheLastLevel_AreReported(int depth, bool reported)
    {
        var r = Export(s =>
        {
            Note current = s.New("leaf");
            for (int i = 0; i < depth; i++) { Note outer = s.New("Level " + i); s.Embed(outer, current, "n"); current = outer; }
            s.Add(current);
        });
        Assert.Equal(reported, r.Report.Issues.Any(i => i.Code == "embedded-depth-limit"));
        Assert.Equal(reported, r.Report.Outcome == RunOutcome.Incomplete);
    }

    // [MS-OXRTFCP] LZFu with literals only: a zero control byte before every eight bytes.
    private static byte[] LiteralRtf(string rtf)
    {
        var data = new MemoryStream();
        for (int i = 0; i < rtf.Length; i++)
        {
            if (i % 8 == 0) data.WriteByte(0);
            data.WriteByte((byte)rtf[i]);
        }
        byte[] body = data.ToArray(), all = new byte[16 + body.Length];
        BitConverter.GetBytes(body.Length + 12).CopyTo(all, 0);
        BitConverter.GetBytes(rtf.Length).CopyTo(all, 4);
        "LZFu"u8.CopyTo(all.AsSpan(8));
        body.CopyTo(all, 16);
        return all;
    }

    [Fact]
    public void LargeCompressedRtf_IsConvertedQuickly()
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var r = Rtf(LiteralRtf(@"{\rtf1\ansi\pard first {\pict\pngblip " + new string('0', 4_000_000) + "} last}"));
        Assert.Contains("first", r.Get("RTF").TextBody);
        Assert.Contains("last", r.Get("RTF").TextBody);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(8), $"Took {timer.Elapsed}.");
    }

    [Fact]
    public void RtfSharedByAttachedEmails_CountsTheConvertedSize()
    {
        var r = Export(s =>
        {
            Note inner = s.New("inner"), top = s.New("top");
            inner.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, UncompressedRtf(@"{\rtf1\ansi\pard " + new string('<', 1_000_000) + "}"));
            for (int i = 0; i < 60; i++) s.Embed(top, inner, "i");
            s.Add(top);
            s.Add(s.New("Next"));
        });
        r.Get("Next");
        Assert.InRange(r.Get("top").Attachments.Count(), 1, 20);
        Assert.Single(r.Report.Warnings, w => w.Contains("limit"));
    }

    [Fact]
    public void SharedContentInSomeMessages_CostsOtherMessagesNothing()
    {
        MimeMessage? ordinary = null;
        var r = Export(s =>
        {
            Note inner = s.New("inner");
            s.Attach(inner, "big.pdf", new byte[1_000_000]);
            for (int i = 0; i < 5; i++)
            {
                Note top = s.New("crafted");
                for (int j = 0; j < 80; j++) s.Embed(top, inner, "i");
                s.Add(top);
            }
            var second = new Store(s.File, s.File.TopOfPersonalFolders.CreateChildFolder("Second", FolderItemTypeName.Note));
            Note note = second.New("Ordinary", body: "body");
            note.AddRecipient(new MessageRecipient("R", "r@example.com", false));
            second.Attach(note, "a.pdf", new byte[] { 1, 2, 3 });
            second.Add(note);
            second.Folder.SaveChanges();
        }, measure: files => ordinary = MimeMessage.Load(new MemoryStream(
            File.ReadAllBytes(files.Single(f => Path.GetFileName(f) == "Second")).SkipWhile(b => b != '\n').Skip(1).ToArray())));
        Assert.Equal(5, r.Report.Warnings.Count(w => w.Contains("limit")));
        Assert.Equal(5, r.Report.Warnings.Count);
        Assert.Single(ordinary!.To);
        Assert.Single(ordinary.Attachments);
    }
}
