// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using MimeKit;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>Attachments without a type or a name, links to files elsewhere, embedded objects and attached mails.</summary>
public sealed class OddAttachmentTests : IDisposable
{
    private const PropertyID LongPath = (PropertyID)0x370D, ShortPath = (PropertyID)0x3708, FlagStatus = (PropertyID)0x1090;
    private const string Link = "X-Mozilla-External-Attachment-URL";
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
    public void Dispose() => _dir.Delete(true);

    internal delegate void Build(PSTFile file, Note note);

    private (ExportReport Report, MimeMessage Mail) Export(Build build)
    {
        string pst = Path.Combine(_dir.FullName, Guid.NewGuid().ToString("N") + ".pst");
        WriteMail(pst, build);
        ExportReport report = new PstExportRunner().Run(pst, pst + ".out", false);
        using var stream = new MemoryStream(File.ReadAllBytes(Assert.Single(report.MboxFiles)));
        return (report, new MimeParser(stream, MimeFormat.Mbox).ParseMessage());
    }

    internal static void WriteMail(string pst, Build build)
    {
        PSTFile.CreateEmptyStore(pst);
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        file.BeginSavingChanges();
        PSTFolder folder = file.TopOfPersonalFolders.CreateChildFolder("Inbox", FolderItemTypeName.Note);
        Note note = NewNote(file, folder, "Outer");
        note.CreateSubnodeBTreeIfNotExist();
        build(file, note);
        note.SaveChanges();
        folder.AddMessage(note);
        folder.SaveChanges();
        file.EndSavingChanges();
        file.CloseFile();
    }

    private static Note NewNote(PSTFile file, PSTFolder folder, string subject)
    {
        Note note = Note.CreateNewNote(file, folder.NodeID);
        note.Subject = subject;
        note.PC.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.Note");
        note.SentRepresentingName = note.SenderName = "Me";
        note.SentRepresentingAddressType = note.SenderAddressType = "SMTP";
        note.SentRepresentingEmailAddress = note.SenderEmailAddress = "me@example.com";
        note.PC.SetStringProperty(PropertyID.PidTagBody, "See attached");
        return note;
    }

    internal static void Attach(PSTFile file, Note note, byte[]? data, Action<PropertyContext> set, int method = 1)
    {
        var att = AttachmentObject.CreateNewAttachmentObject(file, note.SubnodeBTree);
        att.PC.SetInt32Property(PropertyID.PidTagAttachMethod, method);
        if (data is not null) att.PC.SetBytesProperty(PropertyID.PidTagAttachData, data);
        set(att.PC);
        att.SaveChanges(note.SubnodeBTree);
        note.AddAttachment(att);
    }

    internal static void AttachObject(PSTFile file, Note note, byte[] data, string shown, Action<PropertyContext>? set = null)
    {
        var att = AttachmentObject.CreateNewAttachmentObject(file, note.SubnodeBTree);
        att.PC.SetInt32Property(PropertyID.PidTagAttachMethod, 6);
        att.PC.SetStringProperty(PropertyID.PidTagDisplayName, shown);
        att.CreateSubnodeBTreeIfNotExist();
        var id = file.Header.AllocateNextNodeID((NodeTypeName)9);
        var tree = new DataTree(file);
        tree.AppendData(data);
        tree.SaveChanges();
        att.SubnodeBTree.InsertSubnodeEntry(id, tree, null);
        att.PC.SetObjectProperty(PropertyID.PidTagAttachData, id, data.Length);
        set?.Invoke(att.PC);
        att.SaveChanges(note.SubnodeBTree);
        note.AddAttachment(att);
    }

    internal static void AttachMail(PSTFile file, Note note, string? subject, Action<PropertyContext> set, Action<PropertyContext>? inside = null)
    {
        var att = AttachmentObject.CreateNewAttachmentObject(file, note.SubnodeBTree);
        att.PC.SetInt32Property(PropertyID.PidTagAttachMethod, (int)AttachMethod.EmbeddedMessage);
        att.CreateSubnodeBTreeIfNotExist();
        var inner = ModifiedAppointmentInstance.CreateNewModifiedInstance(file, att.SubnodeBTree);
        inner.PC.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.Note");
        if (subject is not null) inner.PC.SetStringProperty(PropertyID.PidTagSubject, subject);
        inner.PC.SetStringProperty(PropertyID.PidTagBody, "Inner body");
        inner.PC.SetStringProperty(PropertyID.PidTagSenderEmailAddress, "inner@example.com");
        inside?.Invoke(inner.PC);
        inner.SaveChanges(att.SubnodeBTree);
        att.PC.SetObjectProperty(PropertyID.PidTagAttachData, inner.SubnodeID, inner.DataTree.TotalDataLength);
        set(att.PC);
        att.SaveChanges(note.SubnodeBTree);
        note.AddAttachment(att);
    }

    private static string[] Codes(ExportReport report) => report.Issues.Select(i => i.Code).Distinct().ToArray();
    private static byte[] Bytes(MimeEntity part)
    {
        using var data = new MemoryStream();
        ((MimePart)part).Content?.DecodeTo(data);
        return data.ToArray();
    }

    // ---- types and names -------------------------------------------------------------------------------

    [Theory]
    [InlineData("a.pdf", "application/pdf")]
    [InlineData("b.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document")]
    [InlineData("c.JPG", "image/jpeg")]
    [InlineData("no extension", "application/octet-stream")]
    [InlineData("d.unknownkind", "application/octet-stream")]
    [InlineData("mail.eml", "application/octet-stream")]   // a mail under its own type may not be written as base64
    public void TypeMissing_IsTakenFromTheName(string name, string type)
    {
        var (report, mail) = Export((file, note) => Attach(file, note, [1, 2, 3], pc => pc.SetStringProperty(PropertyID.PidTagAttachLongFilename, name)));
        Assert.Empty(Codes(report));
        var part = Assert.IsAssignableFrom<MimePart>(Assert.Single(mail.Attachments));
        Assert.Equal((type, name), (part.ContentType.MimeType, part.FileName));
        Assert.Equal([1, 2, 3], Bytes(part));
    }

    /// <summary>A dot may stand on both sides of the slash (RFC 2045 5.1). The library reads such a type as no type.</summary>
    [Fact]
    public void TypeWithADot_StaysAsItIs()
    {
        var (report, mail) = Export((file, note) => Attach(file, note, [1, 2, 3], pc =>
        {
            pc.SetStringProperty(PropertyID.PidTagAttachLongFilename, "a.pdf");
            pc.SetStringProperty(PropertyID.PidTagAttachMimeTag, "a.pdf/octet-stream");
        }));
        Assert.Empty(Codes(report));
        MimeEntity part = Assert.Single(mail.Attachments);
        Assert.StartsWith("a.pdf/octet-stream;", part.Headers[HeaderId.ContentType]);
        Assert.Equal(("a.pdf", "010203"), (part.ContentDisposition.FileName, Convert.ToHexString(Bytes(part))));
    }

    [Fact]
    public void TypeInvalid_IsReported()
    {
        var (report, mail) = Export((file, note) => Attach(file, note, [1], pc =>
        {
            pc.SetStringProperty(PropertyID.PidTagAttachLongFilename, "a.pdf");
            pc.SetStringProperty(PropertyID.PidTagAttachMimeTag, "not a type");
        }));
        Assert.Equal(["attachment-type-fallback"], Codes(report));
        Assert.Equal("application/octet-stream", Assert.Single(mail.Attachments).ContentType.MimeType);
    }

    [Fact]
    public void ShortNameIsUsed()
    {
        var (report, mail) = Export((file, note) => Attach(file, note, [1], pc =>
        {
            pc.SetStringProperty(PropertyID.PidTagAttachLongFilename, "");
            pc.SetStringProperty(PropertyID.PidTagAttachFilename, "SHORT~1.TXT");
        }));
        Assert.Empty(Codes(report));
        Assert.Equal("SHORT~1.TXT", Assert.Single(mail.Attachments).ContentDisposition.FileName);
    }

    // ---- links -----------------------------------------------------------------------------------------

    // Thunderbird 162 opens the file behind this field. It shows message/external-body as a small text file.
    [Theory]
    [InlineData(7, "https://example.com/doc/Plan%20A.docx?web=1&x=2", "https://example.com/doc/Plan%20A.docx?web=1&x=2")]
    [InlineData(2, @"C:\share\my note.docx", "file:///C:/share/my%20note.docx")]
    [InlineData(4, @"\\server\share\søg#1.docx", "file://///server/share/s%C3%B8g%231.docx")]
    [InlineData(2, @"C:\a#b %41.txt", "file:///C:/a%23b%20%2541.txt")]
    [InlineData(7, "https://blåbær.example.com/x", "https://xn--blbr-roah.example.com/x")]
    [InlineData(2, @"\\møller\a\note.txt", "file://///m%C3%B8ller/a/note.txt")]
    [InlineData(1, @"C:\share\note.txt", "file:///C:/share/note.txt")]   // as our own import writes it
    public void LinkedFile_KeepsItsLink(int method, string path, string link)
    {
        var (report, mail) = Export((file, note) => Attach(file, note, null, pc =>
        {
            pc.SetStringProperty(PropertyID.PidTagAttachLongFilename, "Plan A.docx");
            pc.SetStringProperty(LongPath, path);
        }, method));
        // Thunderbird 162 opens web links only in feeds, and servers only when they are on its list.
        Assert.Equal(path[1] == ':' ? [] : ["attachment-link-not-openable"], Codes(report));
        var part = Assert.IsAssignableFrom<MimePart>(Assert.Single(mail.Attachments));
        Assert.Equal("Plan A.docx", part.FileName);
        Assert.Equal(link, part.Headers[Link]);
        Assert.Empty(Bytes(part));
    }

    [Fact]
    public void LongLink_StaysWhole()
    {
        string link = "https://example.com/" + string.Join("/", Enumerable.Repeat("folder-with-a-long-name", 60));
        var (report, mail) = Export((file, note) => Attach(file, note, null, pc =>
        {
            pc.SetStringProperty(PropertyID.PidTagAttachLongFilename, "a.txt");
            pc.SetStringProperty(LongPath, link);
        }, 7));
        Assert.Equal(["attachment-link-not-openable"], Codes(report));
        MimeEntity part = Assert.Single(mail.Attachments);
        Assert.Equal(link, part.Headers[Link]);
        // Thunderbird reads this field as it is written, without decoding it.
        Assert.Equal(link, Encoding.ASCII.GetString(part.Headers.Single(h => h.Field == Link).RawValue).Trim());
    }

    [Fact]
    public void ShortPath_IsUsedWithoutALongOne()
    {
        var (report, mail) = Export((file, note) => Attach(file, note, [], pc =>
        {
            pc.SetStringProperty(PropertyID.PidTagAttachFilename, "NOTE.TXT");
            pc.SetStringProperty(ShortPath, @"C:\NOTE.TXT");
        }, 4));
        Assert.Empty(Codes(report));
        Assert.Equal("file:///C:/NOTE.TXT", Assert.Single(mail.Attachments).Headers[Link]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("note.txt")]
    [InlineData("javascript:alert(1)")]
    [InlineData(@"\\?\C:\note.txt")]
    public void LinkThatLeadsNowhere_IsReported(string? path)
    {
        var (report, mail) = Export((file, note) => Attach(file, note, null, pc =>
        {
            pc.SetStringProperty(PropertyID.PidTagAttachLongFilename, "note.txt");
            if (path is not null) pc.SetStringProperty(LongPath, path);
        }, 7));
        Assert.Equal(["attachment-data-missing"], Codes(report));
        Assert.Empty(mail.Attachments);
    }

    // A path beside the bytes says only where the file once was.
    [Fact]
    public void PathOfAStoredFile_IsNoLink()
    {
        var (report, mail) = Export((file, note) => Attach(file, note, [1, 2], pc =>
        {
            pc.SetStringProperty(PropertyID.PidTagAttachLongFilename, "note.txt");
            pc.SetStringProperty(LongPath, @"C:\share\note.txt");
        }));
        Assert.Empty(Codes(report));
        MimeEntity part = Assert.Single(mail.Attachments);
        Assert.Null(part.Headers[Link]);
        Assert.Equal([1, 2], Bytes(part));
    }

    // ---- embedded objects ------------------------------------------------------------------------------

    internal static readonly Guid Package = new("0003000C-0000-0000-C000-000000000046"), Paint = new("0003000A-0000-0000-C000-000000000046"),
        Word = new("F4754C9B-64F5-4B40-8AF4-679732AC0607");

    internal static byte[] PackageStream(byte[] data, string label, string? wide, short kind = 3)
    {
        using var s = new MemoryStream();
        using var w = new BinaryWriter(s, Encoding.Latin1);
        void Z(string t) { w.Write(Encoding.Latin1.GetBytes(t)); w.Write((byte)0); }
        void W(string t) { w.Write(t.Length); w.Write(Encoding.Unicode.GetBytes(t)); }
        w.Write(0); w.Write((short)2); Z(label); Z(@"C:\share\" + label); w.Write((short)0); w.Write(kind);
        string temp = @"C:\temp\" + label;
        w.Write(temp.Length + 1); Z(temp); w.Write(data.Length); w.Write(data);
        if (wide is not null) { W(@"C:\temp\" + wide); W(wide); W(@"C:\share\" + wide); }
        s.Position = 0; w.Write((int)s.Length - 4);
        return s.ToArray();
    }

    internal static byte[] Sized(byte[] data) => [.. BitConverter.GetBytes(data.Length), .. data];

    internal static byte[] Bitmap()
    {
        byte[] data = new byte[5000];
        new Random(1).NextBytes(data);
        data[0] = (byte)'B'; data[1] = (byte)'M';
        BitConverter.GetBytes(data.Length).CopyTo(data, 2);
        return data;
    }

    private static byte[] WordFile(string type = "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml")
    {
        using var s = new MemoryStream();
        using (var zip = new ZipArchive(s, ZipArchiveMode.Create, true))
            foreach (var (name, text) in new[] { ("[Content_Types].xml", $"<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Override PartName=\"/word/document.xml\" ContentType=\"{type}\"/></Types>"), ("word/document.xml", "<x/>") })
                using (var w = new StreamWriter(zip.CreateEntry(name).Open())) w.Write(text);
        return s.ToArray();
    }

    [Theory]
    [InlineData("note.txt", "note.txt", "note.txt")]
    [InlineData("s?g.txt", "søg.txt", "søg.txt")]
    [InlineData("old.txt", null, "old.txt")]
    public void OleObject_KeepsItsFile(string label, string? wide, string name)
    {
        byte[] data = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("a note\r\n", 900)));
        var (report, mail) = Export((file, note) => AttachObject(file, note, CompoundFile.Write(Package, ("\u0001CompObj", [1, 2]), ("\u0001Ole10Native", PackageStream(data, label, wide))), "OLE Package"));
        Assert.Empty(Codes(report));
        MimeEntity part = Assert.Single(mail.Attachments);
        Assert.Equal((name, "text/plain"), (part.ContentDisposition.FileName, part.ContentType.MimeType));
        Assert.Equal(data, Bytes(part));
    }

    // Paint leaves some empty bytes after the picture.
    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public void OleObject_KeepsItsPicture(int filler)
    {
        var (report, mail) = Export((file, note) => AttachObject(file, note, CompoundFile.Write(Paint, ("\u0001Ole10Native", Sized([.. Bitmap(), .. new byte[filler]]))), "PBrush"));
        Assert.Empty(Codes(report));
        MimeEntity part = Assert.Single(mail.Attachments);
        Assert.Equal("image/bmp", part.ContentType.MimeType);
        Assert.Null(part.ContentDisposition.FileName);
        Assert.Equal(Bitmap(), Bytes(part));
    }

    [Theory]
    [InlineData("application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml", "application/vnd.openxmlformats-officedocument.wordprocessingml.document")]
    [InlineData("application/vnd.ms-word.document.macroEnabled.main+xml", "application/vnd.ms-word.document.macroEnabled")]
    public void OleObject_KeepsItsOfficeDocument(string stored, string type)
    {
        byte[] data = WordFile(stored);
        var (report, mail) = Export((file, note) => AttachObject(file, note, CompoundFile.Write(Word, ("Package", data)), "Document"));
        Assert.Empty(Codes(report));
        MimeEntity part = Assert.Single(mail.Attachments);
        Assert.Equal(type, part.ContentType.MimeType, true);
        Assert.StartsWith("Document.doc", part.ContentDisposition.FileName);     // Windows opens a saved file by its ending
        Assert.Equal(data, Bytes(part));
    }

    public static TheoryData<string, byte[]> ClosedObjects => new()
    {
        { "other program", CompoundFile.Write(Guid.NewGuid(), ("\u0001Ole10Native", Sized([1, 2, 3]))) },
        { "no content", CompoundFile.Write(Package, ("\u0001CompObj", [1])) },
        { "link", CompoundFile.Write(Package, ("\u0001Ole10Native", PackageStream([1], "a.txt", null, 1))) },
        { "cut off", CompoundFile.Write(Package, ("\u0001Ole10Native", PackageStream(new byte[900], "a.txt", null)[..400])) },
        { "no picture", CompoundFile.Write(Paint, ("\u0001Ole10Native", Sized([1, 2, 3]))) },
        { "cut off picture", CompoundFile.Write(Paint, ("\u0001Ole10Native", Sized(Bitmap()[..4999]))) },
        { "more than a picture", CompoundFile.Write(Paint, ("\u0001Ole10Native", Sized([.. Bitmap(), 0, 1]))) },
        { "no zip", CompoundFile.Write(Word, ("Package", [1, 2, 3])) },
    };

    /// <summary>The whole object is kept, so nothing is lost. But no mail program opens it.</summary>
    [Theory]
    [MemberData(nameof(ClosedObjects))]
    public void ObjectWithoutACompleteFile_IsKeptWhole(string name, byte[] data)
    {
        Assert.NotEmpty(name);
        var (report, mail) = Export((file, note) => AttachObject(file, note, data, "Object"));
        Assert.Equal(["object-not-openable"], Codes(report));
        MimeEntity part = Assert.Single(mail.Attachments);
        Assert.Equal(("application/x-ole-storage", "Object"), (part.ContentType.MimeType, part.ContentDisposition.FileName));
        Assert.Equal(data, Bytes(part));
    }

    public static TheoryData<string, byte[]> UnusableObjects => new()
    {
        { "no compound file", [1, 2, 3] },
        { "half a compound file", CompoundFile.Write(Package, ("\u0001Ole10Native", PackageStream(new byte[9000], "a.txt", null)))[..4096] },
    };

    [Theory]
    [MemberData(nameof(UnusableObjects))]
    public void ObjectThatCannotBeRead_IsReported(string name, byte[] data)
    {
        Assert.NotEmpty(name);
        var (report, mail) = Export((file, note) => AttachObject(file, note, data, "Object"));
        Assert.Equal(["attachment-method-unsupported"], Codes(report));
        Assert.Contains("embedded object", Assert.Single(report.Warnings));
        Assert.Empty(mail.Attachments);
    }

    // ---- attached mails --------------------------------------------------------------------------------

    [Fact]
    public void AttachedMail_KeepsItsContentId()
    {
        var (report, mail) = Export((file, note) => AttachMail(file, note, "Offer", pc =>
        {
            pc.SetStringProperty(PropertyID.PidTagAttachContentId, "offer@example.com");
            pc.SetStringProperty(PropertyID.PidTagAttachContentLocation, "https://example.com/offer");
        }));
        Assert.Empty(Codes(report));
        MimeEntity part = Assert.IsType<MessagePart>(Assert.Single(mail.Attachments));
        Assert.Equal(("offer@example.com", "https://example.com/offer"), (part.ContentId, part.ContentLocation.OriginalString));
    }

    // Without a file name, Outlook shows the subject and the size. Neither is a name.
    [Theory]
    [InlineData("Original offer (377 bytes)", null, null)]
    [InlineData("Original offer (4 KB)", null, null)]
    [InlineData("Original offer.eml (377 bytes)", null, "Original offer.eml")]
    [InlineData("Original offer", "Original offer.msg", "Original offer.eml")]
    [InlineData("Original offer (377 bytes)", "RE_ offer.msg", "RE_ offer.eml")]
    [InlineData("", null, null)]
    [InlineData(null, null, null)]
    [InlineData("Other (3 pages)", null, "Other (3 pages).eml")]
    public void AttachedMail_KeepsItsOwnName(string? shown, string? file, string? name)
    {
        var (report, mail) = Export((pst, note) => AttachMail(pst, note, "Original offer", pc =>
        {
            if (shown is not null) pc.SetStringProperty(PropertyID.PidTagDisplayName, shown);
            if (file is not null) pc.SetStringProperty(PropertyID.PidTagAttachLongFilename, file);
        }));
        Assert.Empty(Codes(report));
        Assert.Equal(name, Assert.IsType<MessagePart>(Assert.Single(mail.Attachments)).ContentDisposition.FileName);
    }

    // The subject itself may end like a size.
    [Fact]
    public void SubjectThatEndsLikeASize_IsKept()
    {
        var (_, mail) = Export((pst, note) => AttachMail(pst, note, "Disk (4 KB)", pc => pc.SetStringProperty(PropertyID.PidTagDisplayName, "Disk (4 KB)")));
        Assert.Equal("Disk (4 KB).eml", Assert.Single(mail.Attachments).ContentDisposition.FileName);
    }

    [Theory]
    [InlineData((int)FlagStatus, 2, "0004")]
    [InlineData(0x1081, 102, "0002")]
    [InlineData(0x1081, 104, "1000")]
    public void FlaggedAttachedMail_KeepsItsState(int property, int value, string status)
    {
        var (report, mail) = Export((file, note) => AttachMail(file, note, "Offer", _ => { }, pc => pc.SetInt32Property((PropertyID)property, value)));
        // Thunderbird uses these fields when the user puts the attached mail in a folder, but does not show them before.
        Assert.Equal(["attached-state-not-shown"], Codes(report));
        Assert.Equal(RunOutcome.CompleteWithLimitations, report.Outcome);
        MimeMessage inner = Assert.IsType<MessagePart>(Assert.Single(mail.Attachments)).Message;
        Assert.Equal(["X-Mozilla-Status", "X-Mozilla-Status2"], inner.Headers.Take(2).Select(h => h.Field));
        Assert.Equal(status, inner.Headers["X-Mozilla-Status"]);
        Assert.Null(inner.Headers["X-Mozilla-Keys"]);
    }

    // Outlook does not show either whether an attached mail was read, so nothing visible is missing.
    [Theory]
    [InlineData(0, "0000")]
    [InlineData(1, "0001")]
    public void UnreadAttachedMail_StaysUnread(int flags, string status)
    {
        var (report, mail) = Export((file, note) => AttachMail(file, note, "Offer", _ => { }, pc => pc.SetInt32Property(PropertyID.PidTagMessageFlags, flags)));
        Assert.Empty(Codes(report));
        Assert.Equal(status, Assert.IsType<MessagePart>(Assert.Single(mail.Attachments)).Message.Headers["X-Mozilla-Status"]);
    }
}

/// <summary>Writes the small part of [MS-CFB] that an embedded object needs, laid out as Outlook writes it.</summary>
internal static class CompoundFile
{
    private const uint End = 0xFFFFFFFE, Free = 0xFFFFFFFF;

    public static byte[] Write(Guid program, params (string Name, byte[] Data)[] streams)
    {
        var small = new MemoryStream();
        var smallTable = new List<uint>();
        var body = new List<byte[]>();
        var table = new List<uint>();
        uint Add(byte[] data)
        {
            if (data.Length == 0) return End;
            uint first = (uint)body.Count;
            for (int at = 0; at < data.Length; at += 512)
            {
                var sector = new byte[512];
                data.AsSpan(at, Math.Min(512, data.Length - at)).CopyTo(sector);
                body.Add(sector);
                table.Add(at + 512 < data.Length ? (uint)body.Count : End);
            }
            return first;
        }
        var starts = new List<uint>();
        foreach (var (_, data) in streams)
        {
            if (data.Length >= 4096) { starts.Add(Add(data)); continue; }
            starts.Add(data.Length == 0 ? End : (uint)smallTable.Count);
            for (int at = 0; at < data.Length; at += 64)
            {
                var piece = new byte[64];
                data.AsSpan(at, Math.Min(64, data.Length - at)).CopyTo(piece);
                small.Write(piece);
                smallTable.Add(at + 64 < data.Length ? (uint)smallTable.Count + 1 : End);
            }
        }
        uint smallStart = Add(small.ToArray());
        uint smallTableStart = Add(Pad(smallTable));
        var folder = new MemoryStream();
        Entry("Root Entry", 5, streams.Length > 0 ? 1 : Free, Free, program, smallStart, small.Length);
        for (int i = 0; i < streams.Length; i++)
            Entry(streams[i].Name, 2, Free, i + 1 < streams.Length ? (uint)i + 2 : Free, Guid.Empty, starts[i], streams[i].Data.Length);
        while (folder.Length % 512 != 0) folder.Write(new byte[128]);
        uint folderStart = Add(folder.ToArray());
        uint tableStart = (uint)body.Count;
        table.Add(0xFFFFFFFD);
        body.Add(Pad(table));
        Assert.Equal(512, body[^1].Length);

        var header = new byte[512];
        new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.CopyTo(header, 0);
        void Put(int at, uint value) => BitConverter.GetBytes(value).CopyTo(header, at);
        Put(24, 0x0003003E); Put(28, 0x0009FFFE); header[32] = 6;
        Put(44, 1); Put(48, folderStart); Put(56, 4096); Put(60, smallTableStart); Put(64, smallTable.Count > 0 ? 1u : 0); Put(68, End);
        for (int at = 76; at < 512; at += 4) Put(at, Free);
        Put(76, tableStart);
        return [.. header, .. body.SelectMany(b => b)];

        static byte[] Pad(List<uint> list)
        {
            if (list.Count == 0) return [];
            while (list.Count % 128 != 0) list.Add(Free);
            return list.SelectMany(BitConverter.GetBytes).ToArray();
        }
        void Entry(string name, byte type, uint child, uint right, Guid id, uint start, long size)
        {
            var e = new byte[128];
            Encoding.Unicode.GetBytes(name).CopyTo(e, 0);
            BitConverter.GetBytes((short)(2 * name.Length + 2)).CopyTo(e, 64);
            e[66] = type; e[67] = 1;
            BitConverter.GetBytes(Free).CopyTo(e, 68); BitConverter.GetBytes(right).CopyTo(e, 72); BitConverter.GetBytes(child).CopyTo(e, 76);
            id.ToByteArray().CopyTo(e, 80);
            BitConverter.GetBytes(start).CopyTo(e, 116); BitConverter.GetBytes(size).CopyTo(e, 120);
            folder.Write(e);
        }
    }
}
