// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using Mail2Pst.TestSupport;
using Microsoft.Data.Sqlite;
using MimeKit;
using PSTFileFormat;
using Xunit;
using static Mail2Pst.Integration.Tests.Reverse.FileInTextTests;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>
/// The way back to Outlook of a mail in Outlook's own format. The export keeps the original after the last part, where no
/// mail program shows it, and the import takes it only when the seal of the export shows that both are as they were.
/// </summary>
public sealed class OriginalFormatTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(_dir, true); }

    private sealed record StoredFile(int? Method, string? Name, string? Shown, int? Position, byte[]? Icon, byte[] Content, string? Id);
    private sealed record Stored(byte[]? Rtf, byte[]? Html, string? Plain, int? Native, StoredFile[] Files);

    private string Export(OddAttachmentTests.Build build, string? code = null)
    {
        string pst = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".pst");
        OddAttachmentTests.WriteMail(pst, build);
        return ExportOf(pst, code);
    }

    private string ExportOf(string pst, string? code = null)
    {
        string name = Path.GetFileNameWithoutExtension(pst);
        ExportReport report = new PstExportRunner().Run(pst, Path.Combine(_dir, name + "-out"), false);
        if (code is not null)
        {
            Assert.Contains(code, report.Issues.Select(i => i.Code));
            Assert.DoesNotContain(report.Issues, i => i.Code is MboxReadback.Mismatch or MboxReadback.Changed or MboxReadback.Omitted or MboxReadback.Added or MboxReadback.Unverified);
        }
        return report.StagedIn is { } staged ? Path.Combine(staged, name + "-out") : report.OutputRoot;
    }

    private static string Mbox(string root) => Path.Combine(ThunderbirdProfileWriter.MailRoot(root), "Inbox");

    private (string Pst, string[] Codes) Import(string root)
    {
        ConversionReport report = new ConversionRunner().Run(ConfigFromDiscovery.Build(MailProfileDiscovery.Discover(root), new() { ProfilePath = root }), Directory.CreateDirectory(Path.Combine(_dir, Guid.NewGuid().ToString("N"))).FullName);
        return (Assert.Single(report.WrittenFiles()), report.Issues.Select(i => i.Code).Distinct().ToArray());
    }

    private static Stored Read(string pst)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            Stored? found = null;
            void Visit(PSTFolder folder)
            {
                for (int i = 0; i < folder.MessageCount; i++)
                {
                    MessageObject mail = folder.GetMessage(i);
                    found = new(mail.PC.GetBytesProperty(PropertyID.PidTagRtfCompressed), mail.PC.GetBytesProperty(PropertyID.PidTagHtml), mail.PC.GetStringProperty(PropertyID.PidTagBody), mail.PC.GetInt32Property((PropertyID)0x1016),
                        Enumerable.Range(0, mail.AttachmentCount).Select(n => File(mail.GetAttachmentObject(n))).ToArray());
                }
                foreach (PSTFolder child in folder.GetChildFolders()) Visit(child);
            }
            Visit(file.TopOfPersonalFolders);
            return found!;
        }
        finally { file.CloseFile(); }

        static StoredFile File(AttachmentObject a)
        {
            byte[] content;
            if (a.PC.GetRecordByPropertyID(PropertyID.PidTagAttachData)!.wPropType == PropertyTypeName.PtypObject)
            {
                using var all = new MemoryStream();
                using Stream s = a.AttachedNode.DataTree.OpenRead();
                s.CopyTo(all);
                content = all.ToArray();
            }
            else content = a.PC.GetBytesProperty(PropertyID.PidTagAttachData);
            return new(a.PC.GetInt32Property(PropertyID.PidTagAttachMethod), a.PC.GetStringProperty(PropertyID.PidTagAttachLongFilename), a.PC.GetStringProperty(PropertyID.PidTagDisplayName),
                a.PC.GetInt32Property(PropertyID.PidTagRenderingPosition), a.PC.GetBytesProperty(PropertyID.PidTagAttachRendering), content, a.PC.GetStringProperty(PropertyID.PidTagAttachContentId));
        }
    }

    private static IEnumerable<MessageObject> AllMail(PSTFolder folder) =>
        Enumerable.Range(0, folder.MessageCount).Select(folder.GetMessage).Concat(folder.GetChildFolders().SelectMany(AllMail));

    private static byte[]? ReadRtf(string pst)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        try { return AllMail(file.TopOfPersonalFolders).Single().PC.GetBytesProperty(PropertyID.PidTagRtfCompressed); }
        finally { file.CloseFile(); }
    }

    private static readonly string Picture = @"{\pict\pngblip\picw2\pich2\picwgoal30\pichgoal30 " + Convert.ToHexString(PngOf()) + "}";
    private static byte[] PngOf() => Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    [Fact]
    public void FormattedMail_ComesBackAsItWas()
    {
        byte[] rtf = Rtf(@"one {\b two} " + Place + @" three\par " + Place);
        string root = Export((file, note) =>
        {
            note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, rtf);
            note.PC.SetStringProperty(PropertyID.PidTagBody, "one two   three\r\n ");
            FileInTextTests.Attach(file, note, new("b.txt", 40, Drawing(7), Shown: "b.txt"));
            FileInTextTests.Attach(file, note, new("beside.txt", -1, Shown: "beside.txt"));
            FileInTextTests.Attach(file, note, new("a.txt", 9, Drawing(8), Data: [9, 9], Shown: "A~1.TXT"));
        });
        var (pst, codes) = Import(root);
        Assert.Empty(codes);
        Stored mail = Read(pst);
        Assert.Equal(rtf, mail.Rtf);
        Assert.Null(mail.Html);
        Assert.Null(mail.Native);
        Assert.Equal("one two   three\r\n ", mail.Plain);
        Assert.Equal([("b.txt", 40), ("beside.txt", -1), ("a.txt", 9)], mail.Files.Select(f => (f.Name!, f.Position!.Value)));
        Assert.Equal(Drawing(7), mail.Files[0].Icon);
        Assert.Equal(Drawing(8), mail.Files[2].Icon);
        Assert.Equal([9, 9], mail.Files[2].Content);
        Assert.Equal("A~1.TXT", mail.Files[2].Shown);
        // And once more the same.
        Assert.Equal(Mail(root), Mail(ExportOf(pst)));

        // Boundaries and the seal belong to the PST.
        static string Mail(string root) => Regex.Replace(File.ReadAllText(Mbox(root)), "=-[A-Za-z0-9+/]{22}==|(?<=Original: 1\\s+)[0-9A-F]{64}", "own");
    }

    // An unchanged mail goes out with the seal of the first PST. The key of that one must go along every time.
    [Fact]
    public void RepeatedConversions_KeepTheOriginal()
    {
        byte[] rtf = Rtf(@"one {\b two} " + Place);
        string root = Export((file, note) =>
        {
            note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, rtf);
            note.PC.SetStringProperty(PropertyID.PidTagBody, "one two  \r\n ");
            FileInTextTests.Attach(file, note, new("b.txt", 40, Drawing(7), Shown: "b.txt"));
        });
        for (int round = 0; round < 3; round++)
        {
            var (pst, codes) = Import(root);
            Assert.Empty(codes);
            Assert.Equal(rtf, Read(pst).Rtf);
            ExportReport report = new PstExportRunner().Run(pst, Path.Combine(_dir, "round" + round), false);
            Assert.Empty(report.Issues);
            Assert.Equal(1, report.OriginalsReturned);
            root = report.OutputRoot;
        }
    }

    // The picture is in the text, so it is no file of its own.
    [Fact]
    public void PictureInTheFormattedText_IsStoredOnce()
    {
        byte[] rtf = Rtf("one " + Picture + " two");
        var (pst, codes) = Import(Export((file, note) => { note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, rtf); FileInTextTests.Attach(file, note, new("beside.txt", -1)); }));
        Assert.Empty(codes);
        Stored mail = Read(pst);
        Assert.Equal(rtf, mail.Rtf);
        Assert.Equal("beside.txt", Assert.Single(mail.Files).Name);
    }

    [Fact]
    public void Objects_ComeBackWhole()
    {
        byte[] paint = CompoundFileWriter.Write(OddAttachmentTests.Paint, ("\u0001Ole10Native", OddAttachmentTests.Sized(OddAttachmentTests.Bitmap())), ("\u0002OlePres000", Presentation(Drawing(1), 1, 1058, 529)));
        byte[] package = CompoundFileWriter.Write(OddAttachmentTests.Package, ("\u0001Ole10Native", OddAttachmentTests.PackageStream([5, 6], "n.txt", "n.txt")), ("\u0002OlePres000", Presentation(Drawing(1), 4, 1000, 900)));
        byte[] chart = CompoundFileWriter.Write(new Guid("00020803-0000-0000-C000-000000000046"), ("Workbook", new byte[900]));
        var (pst, codes) = Import(Export((file, note) =>
        {
            note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Rtf("x " + Place + Place + Place));
            OddAttachmentTests.AttachObject(file, note, package, "OLE Package", pc => pc.SetInt32Property(PropertyID.PidTagRenderingPosition, 2));
            OddAttachmentTests.AttachObject(file, note, paint, "PBrush", pc => pc.SetInt32Property(PropertyID.PidTagRenderingPosition, 3));
            OddAttachmentTests.AttachObject(file, note, chart, "Chart", pc => pc.SetInt32Property(PropertyID.PidTagRenderingPosition, 4));
        }));
        Assert.Empty(codes);
        Stored mail = Read(pst);
        Assert.NotNull(mail.Rtf);
        Assert.All(mail.Files, f => Assert.Equal((6, null, null), (f.Method, f.Name, f.Id)));
        Assert.Equal([("OLE Package", 2), ("PBrush", 3), ("Chart", 4)], mail.Files.OrderBy(f => f.Position).Select(f => (f.Shown!, f.Position!.Value)));
        Assert.Equal([package, paint, chart], mail.Files.OrderBy(f => f.Position).Select(f => f.Content));
    }

    [Fact]
    public void AttachedMailInTheText_KeepsItsPlace()
    {
        var (pst, codes) = Import(Export((file, note) =>
        {
            note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Rtf("see " + Place));
            OddAttachmentTests.AttachMail(file, note, "Offer", pc => { pc.SetStringProperty(PropertyID.PidTagDisplayName, "Offer (2 KB)"); pc.SetInt32Property(PropertyID.PidTagRenderingPosition, 4); pc.SetBytesProperty(PropertyID.PidTagAttachRendering, Drawing(9)); });
        }));
        Assert.Empty(codes);
        Stored mail = Read(pst);
        Assert.NotNull(mail.Rtf);
        StoredFile file = Assert.Single(mail.Files);
        Assert.Equal(("Offer (2 KB)", 4), (file.Shown, file.Position));
        Assert.Equal(Drawing(9), file.Icon);
    }

    /// <summary>Whatever was changed in between counts. Then the mail comes in as the HTML mail that it is now.</summary>
    [Theory]
    [InlineData("the text", "two", "TWO")]
    [InlineData("the name of a file", "a.txt", "z.txt")]
    [InlineData("the icon", "data:image/png;base64,iVBORw0KGgo", "data:image/png;base64,iVBORw0KGgp")]
    [InlineData("another version", "ContinuMail-Original: 1", "ContinuMail-Original: 2")]
    [InlineData("damage", "ContinuMail-Original: 1\r\n", "ContinuMail-Original: 1\r\nAAAA")]
    public void EditedMail_CountsAsItIsNow(string name, string from, string to)
    {
        Assert.NotEmpty(name);
        string root = Export((file, note) =>
        {
            note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Rtf(@"one {\b two} " + Place));
            FileInTextTests.Attach(file, note, new("a.txt", 9));
        });
        string all = File.ReadAllText(Mbox(root), Encoding.Latin1);
        int text = all.IndexOf("Content-Type: text/html", StringComparison.Ordinal), after = all.IndexOf("ContinuMail-Original", StringComparison.Ordinal);
        Assert.InRange(after, text, all.Length);
        int start = from.StartsWith("ContinuMail") ? after : text;
        string html = Encoding.Latin1.GetString(Readable(all[start..]));
        Assert.Contains(from, html);
        File.WriteAllText(Mbox(root), all[..start] + new Regex(Regex.Escape(from)).Replace(html, to, 1), Encoding.Latin1);
        var (pst, codes) = Import(root);
        Assert.Equal(["original-format-not-used"], codes);
        Stored mail = Read(pst);
        Assert.Null(mail.Rtf);
        Assert.Contains("one", Encoding.UTF8.GetString(mail.Html!));
        Assert.Equal((-1, null), (mail.Files.Single().Position, mail.Files.Single().Icon));

        // The HTML is written without long lines being broken here, or else nothing could be replaced in it.
        static byte[] Readable(string part) => Encoding.Latin1.GetBytes(part.Contains("quoted-printable") && part.IndexOf("quoted-printable", StringComparison.Ordinal) < 200 ? part.Replace("=\r\n", "").Replace("=\n", "") : part);
    }

    // When Thunderbird deletes a file, it leaves out what follows the last part.
    [Fact]
    public void WithoutTheOriginal_NothingIsSaid()
    {
        string root = Export((file, note) => { note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Rtf(@"one {\b two} " + Place)); FileInTextTests.Attach(file, note, new("a.txt", 9)); });
        string all = File.ReadAllText(Mbox(root), Encoding.Latin1);
        File.WriteAllText(Mbox(root), all[..all.IndexOf("ContinuMail-Original", StringComparison.Ordinal)] + "\n", Encoding.Latin1);
        var (pst, codes) = Import(root);
        Assert.Empty(codes);
        Assert.NotNull(Read(pst).Html);
    }

    /// <summary>A mail can come from anybody. What Outlook would show must be what the mail shows here.</summary>
    [Fact]
    public void OriginalOfAnotherMail_IsNotUsed()
    {
        string One(string text) => Export((file, note) => note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Rtf(@"{\b " + text + "}")));
        string mine = One("harmless"), other = One("something else");
        string a = File.ReadAllText(Mbox(mine), Encoding.Latin1), b = File.ReadAllText(Mbox(other), Encoding.Latin1);
        File.WriteAllText(Mbox(mine), a[..a.IndexOf("ContinuMail-Original", StringComparison.Ordinal)] + b[b.IndexOf("ContinuMail-Original", StringComparison.Ordinal)..], Encoding.Latin1);
        var (pst, codes) = Import(mine);
        Assert.Equal(["original-format-not-used"], codes);
        Assert.Contains("harmless", Encoding.UTF8.GetString(Read(pst).Html!));
    }

    /// <summary>Only the export knows its key, and a sender cannot put a file beside the mail.</summary>
    [Theory]
    [InlineData("another key")]
    [InlineData("no key")]
    public void OriginalWithoutProofOfItsOrigin_IsNotUsed(string what)
    {
        string root = Export((file, note) => note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Rtf(@"{\b Pay account 111}")));
        string key = Path.Combine(ThunderbirdProfileWriter.MailRoot(root), OriginalKey.FileName);
        Assert.True(File.Exists(key));
        if (what == "no key") File.Delete(key);
        else
        {
            string all = File.ReadAllText(Mbox(root), Encoding.Latin1);
            using MimeMessage mail = new MimeParser(new MemoryStream(Encoding.Latin1.GetBytes(all)), MimeFormat.Mbox).ParseMessage();
            // It shows the same text, but Outlook would show a text box too.
            var forged = new OriginalFormat(Rtf(@"{\b Pay account 111}{\shp{\*\shpinst{\sp{\sn shapeType}{\sv 202}}{\shptxt \pard\plain PAY ACCOUNT 999\par}}}"), null, []);
            Multipart body = Assert.IsAssignableFrom<Multipart>(mail.Body);
            Assert.True(forged.AddTo(body, new byte[32], long.MaxValue));
            File.WriteAllText(Mbox(root), all[..all.IndexOf("ContinuMail-Original", StringComparison.Ordinal)] + body.Epilogue + "\n", Encoding.Latin1);
        }
        var (pst, codes) = Import(root);
        Assert.Equal(["original-format-not-used"], codes);
        Assert.Null(Read(pst).Rtf);
    }

    // The import of Thunderbird copies the whole folder of the account, also into its local folders. The user can move the mail from there.
    [Theory]
    [InlineData("Mail/cmexport.sbd/Inbox", "Mail/cmexport.sbd")]
    [InlineData("Mail/Local Folders/Import.sbd/old.sbd/Inbox", "Mail/Local Folders/Import.sbd/old.sbd")]
    [InlineData("Mail/Local Folders/Moved", "Mail/cmexport")]
    [InlineData("ImapMail/imap.example.com/Archive.sbd/2026", "Mail/cmexport")]
    [InlineData("ImapMail/imap.example.com/Archive.sbd/2026", "Mail/Local Folders/Import.sbd/old.sbd")]
    public void KeyIsFound_WhereThunderbirdPutsIt(string mail, string key)
    {
        string root = Export((file, note) => note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Rtf(@"{\b two}")));
        string profile = Path.Combine(_dir, "profile"), to = Path.Combine(profile, mail), at = Path.Combine(profile, key, OriginalKey.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        Directory.CreateDirectory(Path.GetDirectoryName(at)!);
        File.Copy(Mbox(root), to);
        File.Copy(Path.Combine(ThunderbirdProfileWriter.MailRoot(root), OriginalKey.FileName), at);
        MailMessage read = new MboxParser().Parse(to).Single().Message!;
        Assert.Equal(Rtf(@"{\b two}"), read.Original?.Rtf);
    }

    /// <summary>None of these names says that somebody changed the mail.</summary>
    [Theory]
    [InlineData("mail")]
    [InlineData("link")]
    [InlineData("chart")]
    [InlineData("package")]
    public void NamesThatDifferInThePst_AreNoChange(string kind)
    {
        byte[] rtf = Rtf(@"{\b x} " + Place);
        byte[] chart = CompoundFileWriter.Write(new Guid("00020803-0000-0000-C000-000000000046"), ("Workbook", new byte[900]));
        byte[] package = CompoundFileWriter.Write(OddAttachmentTests.Package, ("\u0001Ole10Native", OddAttachmentTests.PackageStream([5, 6], "Pr\u00FCfung.txt", null)), ("\u0002OlePres000", Presentation(Drawing(1), 4, 1000, 900)));
        var (pst, codes) = Import(Export((file, note) =>
        {
            note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, rtf);
            note.PC.SetInt32Property((PropertyID)0x3FFD, 1252);
            void Set(PropertyContext pc)
            {
                pc.SetStringProperty(PropertyID.PidTagAttachLongFilename, "Offer.msg");
                pc.SetStringProperty(PropertyID.PidTagDisplayName, "Offer (2 KB)");
                pc.SetInt32Property(PropertyID.PidTagRenderingPosition, 3);
                pc.SetBytesProperty(PropertyID.PidTagAttachRendering, Drawing(9));
            }
            if (kind == "mail") OddAttachmentTests.AttachMail(file, note, "Offer", Set);
            else if (kind == "link") OddAttachmentTests.Attach(file, note, null, pc => { Set(pc); pc.SetStringProperty(PropertyID.PidTagAttachLongPathname, "https://example.com/a.docx"); }, 7);
            else OddAttachmentTests.AttachObject(file, note, kind == "chart" ? chart : package, "Object", pc => pc.SetInt32Property(PropertyID.PidTagRenderingPosition, 3));
        }));
        Assert.Empty(codes);
        Assert.Equal(rtf, ReadRtf(pst));
    }

    [Fact]
    public void RenamedObject_CountsAsItIsNow()
    {
        byte[] package = CompoundFileWriter.Write(OddAttachmentTests.Package, ("\u0001Ole10Native", OddAttachmentTests.PackageStream([5, 6], "evil.exe", "evil.exe")), ("\u0002OlePres000", Presentation(Drawing(1), 4, 1000, 900)));
        string root = Export((file, note) => { note.PC.SetBytesProperty(PropertyID.PidTagHtml, "<p>text</p>"u8.ToArray()); OddAttachmentTests.AttachObject(file, note, package, "OLE Package"); });
        File.WriteAllText(Mbox(root), File.ReadAllText(Mbox(root), Encoding.Latin1).Replace("evil.exe", "report.pdf"), Encoding.Latin1);
        var (pst, codes) = Import(root);
        Assert.Equal(["original-format-not-used"], codes);
        Assert.Equal((1, "report.pdf"), (Read(pst).Files.Single().Method, Read(pst).Files.Single().Name));
    }

    // Outlook gives the places in the text to the files by their order. With one file less, each file would get the place of another.
    [Fact]
    public void MailThatLostAFile_KeepsNoOriginal()
    {
        string pst = Path.Combine(_dir, "lost.pst");
        OddAttachmentTests.WriteMail(pst, (file, note) =>
        {
            note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Rtf(@"{\b contract} " + Place + " invoice " + Place));
            OddAttachmentTests.Attach(file, note, null, pc => { pc.SetStringProperty(PropertyID.PidTagAttachLongFilename, "contract.txt"); pc.SetInt32Property(PropertyID.PidTagRenderingPosition, 3); });
            FileInTextTests.Attach(file, note, new("invoice.txt", 9));
        });
        ExportReport report = new PstExportRunner().Run(pst, pst + "-out", false);
        Assert.Contains("original-format-omitted", report.Issues.Select(i => i.Code));
        Assert.DoesNotContain("ContinuMail-Original", File.ReadAllText(Assert.Single(report.MboxFiles)));
    }

    [Fact]
    public void HiddenFile_IsHiddenAgain()
    {
        var (pst, codes) = Import(Export((file, note) =>
        {
            note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Rtf(@"{\b x}"));
            FileInTextTests.Attach(file, note, new("a.txt", -1, Hidden: true));
            FileInTextTests.Attach(file, note, new("b.txt", -1));
        }));
        Assert.Empty(codes);
        var read = new PSTFile(pst, FileAccess.Read);
        try
        {
            MessageObject mail = AllMail(read.TopOfPersonalFolders).Single();
            Assert.Equal([true, null], Enumerable.Range(0, 2).Select(i => mail.GetAttachmentObject(i).PC.GetBooleanProperty(PropertyID.PidTagAttachmentHidden)));
        }
        finally { read.CloseFile(); }
    }

    // A mail with nothing but a text box has no text that could be shown, and only one part.
    [Fact]
    public void FormattedMailWithoutText_ComesBackToo()
    {
        byte[] rtf = Rtf(@"{\shp{\*\shpinst{\sp{\sn shapeType}{\sv 202}}{\shptxt \pard\plain Box\par}}}");
        string root = Export((file, note) => { note.PC.RemoveProperty(PropertyID.PidTagBody); note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, rtf); });
        var (pst, codes) = Import(root);
        Assert.Empty(codes);
        Assert.Equal(rtf, Read(pst).Rtf);
    }

    // The PST is split by the size that is counted before.
    [Fact]
    public void OriginalThatPacksWell_CountsInFull()
    {
        string root = Export((file, note) => note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Rtf(@"{\b x}{\*\junk " + new string('a', 900_000) + "}")));
        Assert.InRange(new FileInfo(Mbox(root)).Length, 1, 100_000);
        Assert.InRange(PstWriter.EstimateMessageSize(new MboxParser(measureOnly: true).Parse(Mbox(root)).Single().Message!), 900_000, 2_000_000);
        Assert.InRange(new MboxParser(measureOnly: true).ScanRange(Mbox(root), 0, new FileInfo(Mbox(root)).Length, null).Messages.Single().EstimatedBytes, 900_000, 2_000_000);
    }

    [Fact]
    public void ObjectBesideHtml_ComesBackWhole()
    {
        byte[] chart = CompoundFileWriter.Write(new Guid("00020803-0000-0000-C000-000000000046"), ("Workbook", new byte[900]));
        byte[] package = CompoundFileWriter.Write(OddAttachmentTests.Package, ("\u0001Ole10Native", OddAttachmentTests.PackageStream([5, 6], "n.txt", "n.txt")));
        var (pst, codes) = Import(Export((file, note) =>
        {
            note.PC.SetBytesProperty(PropertyID.PidTagHtml, "<p>text</p>"u8.ToArray());
            OddAttachmentTests.AttachObject(file, note, chart, "Chart");
            OddAttachmentTests.AttachObject(file, note, package, "OLE Package");
        }));
        Assert.Empty(codes);
        Stored mail = Read(pst);
        Assert.Equal("<p>text</p>", Encoding.UTF8.GetString(mail.Html!).TrimEnd());
        Assert.Null(mail.Rtf);
        Assert.Equal([(6, "Chart"), (6, "OLE Package")], mail.Files.Select(f => (f.Method!.Value, f.Shown!)));
        Assert.Equal([chart, package], mail.Files.Select(f => f.Content));
    }

    // The tasks of flagged mails find their mail by its content, and Thunderbird knows a task that it already has by the same.
    [Fact]
    public void SamePst_GivesTheSameFilesEveryTime()
    {
        string pst = Path.Combine(_dir, "same.pst"), again = Path.Combine(_dir, "again", "same.pst");
        OddAttachmentTests.WriteMail(pst, (file, note) =>
        {
            note.PC.SetStringProperty(PropertyID.PidTagBody, "text");
            note.PC.SetBytesProperty(PropertyID.PidTagHtml, "<p>text <img src=\"cid:a@b\"></p>"u8.ToArray());
            FileInTextTests.Attach(file, note, new("a.txt", -1));
            OddAttachmentTests.Attach(file, note, PngOf(), pc => { pc.SetStringProperty(PropertyID.PidTagAttachContentId, "a@b"); pc.SetStringProperty(PropertyID.PidTagAttachMimeTag, "image/png"); });
            OddAttachmentTests.AttachMail(file, note, "Inner", _ => { }, pc => pc.SetBytesProperty(PropertyID.PidTagHtml, "<p>text</p>"u8.ToArray()));
        });
        Directory.CreateDirectory(Path.Combine(_dir, "again"));
        File.Copy(pst, again);
        string first = File.ReadAllText(Mbox(ExportOf(pst)));
        new PstExportRunner().Run(again, again + "-out", false);
        Assert.Equal(first, File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(_dir, "again"), "Inbox", SearchOption.AllDirectories))));
        string[] boundaries = Regex.Matches(first, "boundary=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(4, boundaries.Length);
        Assert.Equal(4, boundaries.Distinct().Count());
    }

    private const string Web = "<html><body><p>HTML <i>t\u00E9xt</i></p></body></html>";
    private static byte[] Raw(string kind) => kind switch
    {
        "rich" => Rtf(@"RTF {\b text}"),
        "text" => FileInTextTests.Packed(@"{\rtf1\ansi\ansicpg1252\fromtext \deff0{\fonttbl{\f0\fmodern Courier New;}}\uc1\pard\plain\deftab360 \f0\fs20 RTF text\par}"),
        _ => FileInTextTests.Packed(@"{\rtf1\ansi\ansicpg1252\fromhtml1 \deff0{\fonttbl{\f0 Arial;}}{\*\htmltag64 <p>}\htmlrtf {\htmlrtf0 RTF text{\*\htmltag72 </p>}\htmlrtf }\htmlrtf0}"),
    };

    /// <summary>What Outlook 16 shows of a mail that holds several texts.</summary>
    [Theory]
    [InlineData("rich", true, null, "RTF text")]
    [InlineData("rich", true, 2, "RTF text")]
    [InlineData("rich", true, 1, "PLAIN text")]
    [InlineData("rich", true, 3, "HTML t\u00E9xt")]
    [InlineData("html", true, null, "RTF text")]
    [InlineData("html", true, 1, "PLAIN text")]
    [InlineData("html", true, 3, "HTML t\u00E9xt")]
    [InlineData("text", true, null, "RTF text")]
    [InlineData("text", true, 1, "PLAIN text")]
    [InlineData("text", true, 3, "HTML t\u00E9xt")]
    [InlineData("none", true, 1, "PLAIN text")]
    [InlineData("rich", false, 1, "PLAIN text")]
    [InlineData("text", false, null, "RTF text")]
    [InlineData("text", false, 1, "PLAIN text")]
    public void TextsThatDiffer_ShowAsInOutlookAndAllComeBack(string rtf, bool web, int? native, string shown)
    {
        byte[]? packed = rtf == "none" ? null : Raw(rtf), html = web ? System.Text.Encoding.Latin1.GetBytes(Web) : null;
        string root = Export((file, note) =>
        {
            note.PC.SetStringProperty(PropertyID.PidTagBody, "PLAIN text");
            if (packed is not null) note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, packed);
            if (html is not null) note.PC.SetBytesProperty(PropertyID.PidTagHtml, html);
            note.PC.SetInt32Property((PropertyID)0x3FDE, 1252);
            if (native is { } kind) note.PC.SetInt32Property((PropertyID)0x1016, kind);
            FileInTextTests.Attach(file, note, new("a.txt", 3, Drawing(7), Shown: "a.txt"));
        }, "rtf-out-of-date");
        MimeKit.MimeMessage mail = MimeKit.MimeMessage.Load(new MemoryStream(File.ReadAllBytes(Mbox(root)).AsSpan(File.ReadAllText(Mbox(root)).IndexOf('\n') + 1).ToArray()));
        Assert.Equal(shown, Regex.Replace(mail.HtmlBody is { } h ? System.Net.WebUtility.HtmlDecode(Regex.Replace(h, "<style.*?</style>|<[^>]+>", "", RegexOptions.Singleline)) : Assert.IsType<string>(mail.TextBody), @"\s+", " ").Trim());

        var (pst, codes) = Import(root);
        Assert.Empty(codes);
        Stored back = Read(pst);
        Assert.Equal(packed, back.Rtf);
        Assert.Equal(html, back.Html);
        Assert.Equal(("PLAIN text", native), (back.Plain, back.Native));
        Assert.Equal(1252, PageOf(pst));
        Assert.Equal(packed is null ? -1 : 3, Assert.Single(back.Files).Position);

        // Whoever changes the mail gets the changed one.
        File.WriteAllText(Mbox(root), File.ReadAllText(Mbox(root)).Replace(shown[^2..], "xx"));
        (pst, codes) = Import(root);
        Assert.Contains("original-format-not-used", codes);
    }

    [Fact]
    public void MissingCodePage_StaysMissing()
    {
        byte[] html = System.Text.Encoding.Latin1.GetBytes(Web);
        string root = Export((file, note) =>
        {
            note.PC.SetStringProperty(PropertyID.PidTagBody, "PLAIN text");
            note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Raw("rich"));
            note.PC.SetBytesProperty(PropertyID.PidTagHtml, html);
            note.PC.RemoveProperty((PropertyID)0x3FDE);
            note.PC.SetInt32Property((PropertyID)0x1016, 3);
        }, "rtf-out-of-date");
        var (pst, _) = Import(root);
        Assert.Equal(html, Read(pst).Html);
        Assert.Null(PageOf(pst));
    }

    private static int? PageOf(string pst)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        try { return AllMail(file.TopOfPersonalFolders).Single().PC.GetInt32Property((PropertyID)0x3FDE); }
        finally { file.CloseFile(); }
    }

    [Theory]
    [InlineData("html")]
    [InlineData("text")]
    public void TextsThatSayTheSame_NeedNoOriginal(string rtf)
    {
        string root = Export((file, note) =>
        {
            note.PC.SetStringProperty(PropertyID.PidTagBody, "RTF text");
            note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Raw(rtf));
            note.PC.SetBytesProperty(PropertyID.PidTagHtml, "<p>RTF <i>text</i></p>"u8.ToArray());
        });
        Assert.Contains("<i>text</i>", File.ReadAllText(Mbox(root)));
        Assert.DoesNotContain("ContinuMail-Original", File.ReadAllText(Mbox(root)));
    }

    // Outlook shows nothing or the plain text then. A reader would miss the text that is there.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RtfWithoutAnyText_DoesNotHideTheHtml(bool broken)
    {
        string root = Export((file, note) =>
        {
            note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, broken ? [1, 2, 3, 4, 5] : Rtf(@"\par"));
            note.PC.SetBytesProperty(PropertyID.PidTagHtml, "<p>HTML <i>text</i></p>"u8.ToArray());
        }, broken ? "rtf-body-omitted" : "rtf-out-of-date");
        Assert.Contains("<i>text</i>", File.ReadAllText(Mbox(root)));
        var (pst, _) = Import(root);
        Assert.Equal(broken ? [1, 2, 3, 4, 5] : Rtf(@"\par"), Read(pst).Rtf);
    }

    // The PST names the plain text, but it is blank or missing. Outlook shows nothing when it is blank.
    [Theory]
    [InlineData("rich", " ", true)]
    [InlineData("none", " ", true)]
    [InlineData("rich", null, false)]
    public void PlainTextThatIsNamedButBlank_ComesBackSo(string rtf, string? plain, bool reported)
    {
        byte[]? packed = rtf == "none" ? null : Raw(rtf), html = rtf == "none" ? "<p>HTML <i>text</i></p>"u8.ToArray() : null;
        string root = Export((file, note) =>
        {
            if (plain is null) note.PC.RemoveProperty(PropertyID.PidTagBody); else note.PC.SetStringProperty(PropertyID.PidTagBody, plain);
            if (packed is not null) note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, packed);
            if (html is not null) note.PC.SetBytesProperty(PropertyID.PidTagHtml, html);
            note.PC.SetInt32Property((PropertyID)0x1016, 1);
        }, reported ? "rtf-out-of-date" : null);
        Assert.Contains("text", File.ReadAllText(Mbox(root)));
        var (pst, codes) = Import(root);
        Assert.Empty(codes);
        Stored back = Read(pst);
        Assert.Equal((plain, 1), (back.Plain, back.Native));
        Assert.Equal(packed, back.Rtf);
        Assert.Equal(html, back.Html);
    }

    // It stays a file of its own in Outlook too, so the original could not be put back.
    [Fact]
    public void AttachedMail_HasNoOriginalInside()
    {
        string root = Export((file, note) => OddAttachmentTests.AttachMail(file, note, "Inner", _ => { }, pc => { pc.RemoveProperty(PropertyID.PidTagBody); pc.SetBytesProperty(PropertyID.PidTagRtfCompressed, Rtf(@"{\b bold}")); }));
        Assert.Contains("bold", File.ReadAllText(Mbox(root)));
        Assert.DoesNotContain("ContinuMail-Original", File.ReadAllText(Mbox(root)));
    }

    // A mail without files or formatting needs nothing.
    [Fact]
    public void OrdinaryMail_HasNothingAfterIt()
    {
        string root = Export((file, note) => { note.PC.SetBytesProperty(PropertyID.PidTagHtml, "<p>text</p>"u8.ToArray()); FileInTextTests.Attach(file, note, new("a.txt", -1)); });
        Assert.DoesNotContain("ContinuMail-Original", File.ReadAllText(Mbox(root)));
    }

    [Fact]
    public void OriginalThatIsTooLarge_IsReported()
    {
        string pst = Path.Combine(_dir, "large.pst");
        OddAttachmentTests.WriteMail(pst, (file, note) =>
        {
            note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Rtf(@"{\b text}"));
            OddAttachmentTests.AttachObject(file, note, CompoundFileWriter.Write(new Guid("00020803-0000-0000-C000-000000000046"), ("Workbook", new byte[900])), "Chart");
        });
        ExportReport report = new PstExportRunner { MostOriginalBytes = 500 }.Run(pst, pst + ".out", false);
        Assert.Equal(["object-not-openable", "original-format-omitted"], report.Issues.Select(i => i.Code).Order());
        Assert.DoesNotContain("ContinuMail-Original", File.ReadAllText(Assert.Single(report.MboxFiles)));
    }
}
