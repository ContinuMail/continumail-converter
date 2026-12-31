// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Reverse;
using Mail2Pst.TestSupport;
using MimeKit;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>
/// Files that stand inside a formatted mail. Outlook draws an icon with the name, at the place that \objattph marks in
/// the RTF, in the order of PidTagRenderingPosition (seen in Outlook 16).
/// </summary>
public sealed class FileInTextTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
    public void Dispose() => _dir.Delete(true);

    private const PropertyID Position = (PropertyID)0x370B, Icon = (PropertyID)0x3709;
    internal const string Place = @"{\pard\plain\f0\fs22 {{\objattph  {\f0\cf0}}}}";

    /// <summary>MELA: RTF that is not compressed.</summary>
    internal static byte[] Rtf(string body)
    {
        return Packed(@"{\rtf1\ansi\deff0{\fonttbl{\f0\fswiss Calibri;}}\pard\plain\f0\fs22 " + body + "}");
    }

    internal static byte[] Packed(string text)
    {
        byte[] rtf = Encoding.Latin1.GetBytes(text), data = new byte[16 + rtf.Length];
        BitConverter.GetBytes(rtf.Length + 12).CopyTo(data, 0);
        BitConverter.GetBytes(rtf.Length).CopyTo(data, 4);
        Encoding.ASCII.GetBytes("MELA").CopyTo(data, 8);
        rtf.CopyTo(data, 16);
        return data;
    }

    /// <summary>The drawing that Outlook 16 stores: a mask of black and white, then the colours. Here 2 x 2, with one empty corner.</summary>
    internal static byte[] Drawing(byte red, uint first = 0x008800C6, byte corner = 0, ushort extra = 0, byte[]? data = null)
    {
        byte[] mask = Blit(first, 1, 4, [0, 0, 0, 0, 255, 255, 255, 0], [0, 0, 0, 0, 0, 0, 0, 0, 0x00, 0, 0, 0, 0x80, 0, 0, 0]);
        byte[] colours = Blit(0x00660046, 24, 2, [], [1, 2, 3, 4, 5, 6, 0, 0, corner, corner, corner, 0, 0, red, 0, 0]);
        var records = new List<byte[]> { Record(0x0209, [0, 0, 0, 0]), Record(0x0201, [255, 255, 255, 0]) };
        if (extra != 0) records.Add(Record(extra, data ?? [0, 0]));
        records.AddRange([mask, colours, Record(0, [])]);
        return [1, 0, 9, 0, 0, 3, .. BitConverter.GetBytes((18 + records.Sum(r => r.Length)) / 2), 0, 0, .. BitConverter.GetBytes(records.Max(r => r.Length) / 2), 0, 0, .. records.SelectMany(r => r)];

        static byte[] Record(ushort kind, byte[] data) => [.. BitConverter.GetBytes((6 + data.Length) / 2), .. BitConverter.GetBytes(kind), .. data];
        static byte[] Blit(uint how, short bits, int height, byte[] palette, byte[] data)
        {
            byte[] places = [.. new short[] { 2, 2, 0, 0, 2, 2, 0, 0 }.SelectMany(BitConverter.GetBytes)];
            return Record(0x0B41, [.. BitConverter.GetBytes(how), .. places, .. BitConverter.GetBytes(40), .. BitConverter.GetBytes(2), .. BitConverter.GetBytes(height), 1, 0, .. BitConverter.GetBytes(bits), .. new byte[24], .. palette, .. data]);
        }
    }

    internal sealed record Item(string? Name, int Position, byte[]? Icon = null, bool Hidden = false, string? Shown = null, byte[]? Data = null);

    private static readonly byte[] Bytes = [1, 2, 3];

    private (ExportReport Report, MimeMessage Mail) Export(string body, params Item[] files) => Export((file, note) =>
    {
        note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Rtf(body));
        foreach (Item item in files) Attach(file, note, item);
    });

    internal static void Attach(PSTFile file, Note note, Item item) => OddAttachmentTests.Attach(file, note, item.Data ?? Bytes, pc =>
    {
        if (item.Name is not null) pc.SetStringProperty(PropertyID.PidTagAttachLongFilename, item.Name);
        if (item.Shown is not null) pc.SetStringProperty(PropertyID.PidTagDisplayName, item.Shown);
        pc.SetInt32Property(Position, item.Position);
        if (item.Hidden) pc.SetBooleanProperty(PropertyID.PidTagAttachmentHidden, true);
        pc.SetBytesProperty(Icon, item.Icon ?? Drawing(200));
    });

    private (ExportReport Report, MimeMessage Mail) Export(Action<PSTFile, Note> build)
    {
        string pst = Path.Combine(_dir.FullName, Guid.NewGuid().ToString("N") + ".pst");
        OddAttachmentTests.WriteMail(pst, (file, note) => { note.PC.RemoveProperty(PropertyID.PidTagBody); build(file, note); });
        ExportReport report = new PstExportRunner().Run(pst, pst + ".out", false);
        using var stream = new MemoryStream(File.ReadAllBytes(Assert.Single(report.MboxFiles)));
        return (report, new MimeParser(stream, MimeFormat.Mbox).ParseMessage());
    }

    private static string[] Codes(ExportReport report) => report.Issues.Select(i => i.Code).Distinct().ToArray();
    private static string Html(MimeMessage mail)
    {
        Assert.NotNull(mail.HtmlBody);
        return mail.HtmlBody.ReplaceLineEndings("");
    }
    private static string Seen(MimeMessage mail) => Regex.Replace(Regex.Replace(Html(mail), "<img[^>]*>", "*"), "<[^>]+>", "");

    [Fact]
    public void FileInTheText_ShowsItsIconAndNameAtItsPlace()
    {
        var (report, mail) = Export("before " + Place + " after", new Item("a & b.txt", 7));
        Assert.Empty(Codes(report));
        Assert.Equal("before *a &amp; b.txt after", Seen(mail));
        Match icon = Assert.Single(Regex.Matches(Html(mail), "<img src=\"data:image/png;base64,([^\"]+)\" width=\"2\" height=\"2\" alt=\"\">"));
        // Left to right, from the top: red, green, blue and how much of it is seen.
        Assert.Equal([0, 0, 0, 0, 200, 0, 0, 255, 3, 2, 1, 255, 6, 5, 4, 255], Pixels(Convert.FromBase64String(icon.Groups[1].Value)));
        Assert.DoesNotContain("href", Html(mail));      // Thunderbird 162 hides a file that a link in the text leads to, and leaves it out when forwarding
    }

    // Eight bits for each of red, green, blue and alpha, without a filter.
    private static byte[] Pixels(byte[] png)
    {
        Assert.Equal([0x89, 0x50, 0x4E, 0x47, 13, 10, 26, 10], png[..8]);
        int width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)), height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20));
        Assert.Equal([8, 6, 0, 0, 0], png[24..29]);
        int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(33));
        Assert.Equal("IDAT", Encoding.ASCII.GetString(png, 37, 4));
        using var zlib = new System.IO.Compression.ZLibStream(new MemoryStream(png, 41, length), System.IO.Compression.CompressionMode.Decompress);
        var raw = new MemoryStream();
        zlib.CopyTo(raw);
        byte[] rows = raw.ToArray();
        Assert.Equal(height * (1 + 4 * width), rows.Length);
        return Enumerable.Range(0, height).SelectMany(y => { Assert.Equal(0, rows[y * (1 + 4 * width)]); return rows.Skip(y * (1 + 4 * width) + 1).Take(4 * width); }).ToArray();
    }

    [Fact]
    public void FileInTheText_IsStoredOnceAndListed()
    {
        var (_, mail) = Export("before " + Place, new Item("a.txt", 7));
        MimeEntity part = Assert.Single(mail.Attachments);
        Assert.Equal(("a.txt", "attachment"), (part.ContentDisposition?.FileName, part.ContentDisposition?.Disposition));
        Assert.Equal(3, mail.BodyParts.Count());     // text, HTML and the file
    }

    // Only the order of the numbers counts: Word measures them in a text of its own.
    [Fact]
    public void TwoFilesInTheText_KeepTheirOrder()
    {
        var (report, mail) = Export("a " + Place + @" b\par c " + Place + " d", new Item("second.txt", 59), new Item("last.txt", -1), new Item("first.txt", 28));
        Assert.Empty(Codes(report));
        Assert.Equal("a *first.txt b c *second.txt d", Seen(mail).Replace("bc", "b c"));
        Assert.Equal(["second.txt", "last.txt", "first.txt"], mail.Attachments.Select(a => a.ContentDisposition?.FileName));
    }

    [Fact]
    public void AttachedMailInTheText_ShowsItsName()
    {
        var (report, mail) = Export((file, note) =>
        {
            note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Rtf("see " + Place + " there"));
            OddAttachmentTests.AttachMail(file, note, "Offer", pc => { pc.SetStringProperty(PropertyID.PidTagDisplayName, "Offer"); pc.SetInt32Property(Position, 4); pc.SetBytesProperty(Icon, Drawing(9)); });
        });
        Assert.Empty(Codes(report));
        Assert.Equal("see *Offer there", Seen(mail));
    }

    [Theory]
    [InlineData("nobody at the place", 1, 0)]
    [InlineData("more places", 2, 1)]
    [InlineData("more files", 1, 2)]
    public void PlacesThatDoNotFitTheFiles_AreReported(string name, int places, int files)
    {
        Assert.NotEmpty(name);
        var (report, mail) = Export("x " + string.Concat(Enumerable.Repeat(Place + " y ", places)), Enumerable.Range(0, files).Select(i => new Item($"f{i}.txt", i + 1)).ToArray());
        Assert.Equal(["rtf-body-converted"], Codes(report));
        Assert.DoesNotContain("*", Seen(mail));
        Assert.Equal(files, mail.Attachments.Count());
    }

    /// <summary>The import writes a blank plain text beside the original of such a mail.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("\r\n")]
    public void OnlyAFileInTheText_IsShownWhateverThePlainText(string? plain)
    {
        var (report, mail) = Export((file, note) =>
        {
            if (plain is not null) note.PC.SetStringProperty(PropertyID.PidTagBody, plain);
            note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Rtf(Place));
            Attach(file, note, new Item("a.txt", 0));
        });
        Assert.Empty(Codes(report));
        Assert.Equal("*a.txt", Seen(mail).Trim());
    }

    [Fact]
    public void HiddenFileInTheText_IsReported()
    {
        var (report, mail) = Export("x " + Place, new Item("a.txt", 2, Hidden: true));
        Assert.Contains("rtf-body-converted", Codes(report));
        Assert.Contains("a.txt", mail.ToString());
    }

    public static TheoryData<string, byte[]> OtherDrawings => new()
    {
        { "another way to mix", Drawing(1, 0x00CC0020) },
        { "colour where nothing is", Drawing(1, corner: 9) },
        { "something else drawn", Drawing(1, extra: 0x0416) },
        { "cut off", Drawing(1)[..60] },
        { "nothing", [] },
    };

    /// <summary>The name still stands at the place.</summary>
    [Theory]
    [MemberData(nameof(OtherDrawings))]
    public void IconThatCannotBeTakenOver_IsReported(string name, byte[] drawing)
    {
        Assert.NotEmpty(name);
        var (report, mail) = Export("x " + Place + " y", new Item("a.txt", 2, drawing));
        Assert.Equal(["rtf-body-converted"], Codes(report));
        Assert.Equal("x a.txt y", Seen(mail));
    }

    // ---- objects ----------------------------------------------------------------------------------------

    internal static byte[] Presentation(byte[] drawing, int aspect, int width, int height) =>
        [.. new[] { -1, 3, 4, aspect, -1, 32, 0, width, height, drawing.Length }.SelectMany(BitConverter.GetBytes), .. drawing];

    private (ExportReport Report, MimeMessage Mail) ExportObject(byte[] data, string shown) => Export((file, note) =>
    {
        note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Rtf("before " + Place + " after"));
        OddAttachmentTests.AttachObject(file, note, data, shown, pc => pc.SetInt32Property(Position, 7));
    });

    [Fact]
    public void PaintPictureInTheText_IsShownThere()
    {
        byte[] picture = OddAttachmentTests.Bitmap();
        var (report, mail) = ExportObject(CompoundFileWriter.Write(OddAttachmentTests.Paint, ("\u0001Ole10Native", OddAttachmentTests.Sized(picture)), ("\u0002OlePres000", Presentation(Drawing(1), 1, 1058, 529))), "PBrush");
        Assert.Empty(Codes(report));
        string id = Regex.Match(Html(mail), "before <img src=\"cid:([^\"]+)\" style=\"width:30pt;height:15pt\"> after").Groups[1].Value;
        MimePart part = Assert.IsType<MimePart>(mail.BodyParts.Single(p => p.ContentId == id));
        Assert.Equal(("image/bmp", "inline"), (part.ContentType.MimeType, part.ContentDisposition?.Disposition));
        using var data = new MemoryStream();
        Assert.NotNull(part.Content);
        part.Content.DecodeTo(data);
        Assert.Equal(picture, data.ToArray());
    }

    /// <summary>As Outlook 16 stores a picture that was pasted as a bitmap: the file, and its size beside it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PastedBitmapInTheText_IsShownThere(bool whole)
    {
        byte[] picture = OddAttachmentTests.Bitmap(), size = [.. new[] { 1, 1058, 529 }.SelectMany(BitConverter.GetBytes)];
        var (report, mail) = ExportObject(CompoundFileWriter.Write(new Guid("00000316-0000-0000-C000-000000000046"), ("CONTENTS", whole ? picture : picture[..^1]), ("\u0003MailStream", size)), "Picture (Device Independent Bitmap)");
        Assert.Equal(!whole, Codes(report).Contains("object-not-openable"));
        if (!whole) return;
        Assert.Empty(Codes(report));
        string id = Regex.Match(Html(mail), "before <img src=\"cid:([^\"]+)\" style=\"width:30pt;height:15pt\"> after").Groups[1].Value;
        MimePart part = Assert.IsType<MimePart>(mail.BodyParts.Single(p => p.ContentId == id));
        using var data = new MemoryStream();
        Assert.NotNull(part.Content);
        part.Content.DecodeTo(data);
        Assert.Equal("image/bmp", part.ContentType.MimeType);
        Assert.Equal(picture, data.ToArray());
    }

    [Fact]
    public void DroppedFileInTheText_ShowsItsIconAndName()
    {
        var (report, mail) = ExportObject(CompoundFileWriter.Write(OddAttachmentTests.Package, ("\u0001Ole10Native", OddAttachmentTests.PackageStream(Bytes, "note.txt", "note.txt")), ("\u0002OlePres000", Presentation(Drawing(1), 4, 1000, 900))), "OLE Package");
        Assert.Empty(Codes(report));
        Assert.Equal("before *note.txt after", Seen(mail));
    }

    /// <summary>Outlook shows the words that are drawn, whatever the name of the file is.</summary>
    [Theory]
    [InlineData("Invoice.pdf", "evil.exe", "before *Invoice.pdf after")]
    [InlineData("a long name.txt", "a long name.txt", "before *a long name.txt after")]
    [InlineData("a long|name.txt", "a long name.txt", "before *a long name.txt after")]        // on two lines
    [InlineData("Pr\u00FCfung.txt", "Pr\u00FCfung.txt", "before *Pr\u00FCfung.txt after")]
    [InlineData("Pr?fung.txt", "Pr\u00FCfung.txt", "before *Pr\u00FCfung.txt after")]
    public void NameInTheDrawing_IsTheOneShown(string drawn, string name, string seen)
    {
        byte[] drawing = Drawing(1, extra: 0x0A32, data: Words(drawn.Split('|')[0]));
        if (drawn.Split('|') is [_, var second]) drawing = [.. drawing[..^6], .. BitConverter.GetBytes((6 + Words(second).Length) / 2), 0x32, 0x0A, .. Words(second), .. drawing[^6..]];
        var (report, mail) = ExportObject(CompoundFileWriter.Write(OddAttachmentTests.Package, ("\u0001Ole10Native", OddAttachmentTests.PackageStream(Bytes, name, name)), ("\u0002OlePres000", Presentation(drawing, 4, 1000, 900))), "OLE Package");
        Assert.Empty(Codes(report));
        Assert.Equal(seen, System.Net.WebUtility.HtmlDecode(Seen(mail)));
        Assert.Equal(name, Assert.Single(mail.Attachments).ContentDisposition?.FileName);

        static byte[] Words(string text) => [0, 0, 0, 0, .. BitConverter.GetBytes((short)text.Length), 0, 0, .. System.Text.Encoding.Latin1.GetBytes(text), .. new byte[text.Length % 2]];
    }

    // Nobody can say which letters these are.
    [Fact]
    public void NameInTheDrawingThatCannotBeRead_IsReported()
    {
        byte[] words = [0, 0, 0, 0, 4, 0, 0, 0, 0x83, 0x65, 0x83, 0x58];
        var (report, mail) = ExportObject(CompoundFileWriter.Write(OddAttachmentTests.Package, ("\u0001Ole10Native", OddAttachmentTests.PackageStream(Bytes, "evil.exe", "evil.exe")), ("\u0002OlePres000", Presentation(Drawing(1, extra: 0x0A32, data: words), 4, 1000, 900))), "OLE Package");
        Assert.Equal(["rtf-body-converted"], Codes(report));
        Assert.Equal("before  after", Seen(mail));
    }

    // Every command paints four million points here, and a mail can have many such drawings.
    [Fact]
    public void DrawingThatTakesForever_IsLeftOut()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (report, _) = ExportObject(Chart(Vector(Enumerable.Repeat(Record(0x061D, 0x0021, 0x00F0, 0x7FFF, 0x7FFF, 0, 0), 3000).ToArray()), 52_000, 52_000), "Microsoft Graph Chart");
        Assert.Equal(["object-not-openable", "rtf-body-converted"], Codes(report).Order());
        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 8);
    }

    [SkippableFact]
    public void ManyLargeDrawings_AreNotAllShown()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows can draw a metafile");
        var (report, mail) = Export((file, note) =>
        {
            note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Rtf(string.Concat(Enumerable.Repeat(Place, 30))));
            for (int i = 0; i < 30; i++)
            {
                int at = i;
                OddAttachmentTests.AttachObject(file, note, Chart(Vector(), 52_000, 52_000), "Chart", pc => pc.SetInt32Property(Position, at));
            }
        });
        Assert.Equal(["object-not-openable", "rtf-body-converted"], Codes(report).Order());
        Assert.Equal(30, mail.Attachments.Count());
    }

    /// <summary>A red field in the left half.</summary>
    private static byte[] Vector(params byte[][] more)
    {
        byte[][] records = [Record(0x020B, 0, 0), Record(0x020C, 10, 20), Record(0x02FC, 0, 0x00FF, 0, 0), Record(0x012D, 0), Record(0x061D, 0x0021, 0x00F0, 10, 10, 0, 0), .. more, Record(0)];
        return [1, 0, 9, 0, 0, 3, .. BitConverter.GetBytes((18 + records.Sum(r => r.Length)) / 2), 1, 0, .. BitConverter.GetBytes(records.Max(r => r.Length) / 2), 0, 0, .. records.SelectMany(r => r)];
    }

    private static byte[] Record(ushort kind, params int[] words) => [.. BitConverter.GetBytes(3 + words.Length), .. BitConverter.GetBytes(kind), .. words.SelectMany(w => BitConverter.GetBytes((ushort)w))];
    private static byte[] Chart(byte[] drawing, int width = 1058, int height = 529) =>
        CompoundFileWriter.Write(new Guid("00020803-0000-0000-C000-000000000046"), ("Workbook", new byte[900]), ("\u0002OlePres000", Presentation(drawing, 1, width, height)));

    // Windows itself draws it, as it does for Outlook.
    [SkippableFact]
    public void DrawingOfAnotherProgram_IsShown()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows can draw a metafile");
        var (report, mail) = ExportObject(Chart(Vector(Record(0x0626, 15, 0))), "Microsoft Graph Chart");
        Assert.Equal(["object-not-openable"], Codes(report));      // it is a file that Thunderbird has no program for
        Match drawn = Regex.Match(Html(mail), "before <img src=\"data:image/png;base64,([^\"]+)\" width=\"40\" height=\"20\" alt=\"Microsoft Graph Chart\"> after");
        byte[] pixels = Pixels(Convert.FromBase64String(drawn.Groups[1].Value));
        for (int i = 0; i < 40 * 20; i++) Assert.Equal(i % 40 < 20 ? [255, 0, 0, 255] : new byte[] { 255, 255, 255, 255 }, pixels[(4 * i)..(4 * i + 4)]);
    }

    // The name is part of the drawing.
    [SkippableFact]
    public void DocumentShownAsAnIcon_IsShownAsThat()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Only Windows can draw a metafile");
        var (report, mail) = ExportObject(CompoundFileWriter.Write(new Guid("00020820-0000-0000-C000-000000000046"), ("Workbook", new byte[900]), ("\u0002OlePres000", Presentation(Vector(), 4, 1058, 529))), "Worksheet");
        Assert.Equal(["workbook-window-hidden"], Codes(report));
        Assert.Matches("before <img src=\"data:image/png;base64,[^\"]+\" width=\"40\" height=\"20\" alt=\"Worksheet\"> after", Html(mail));
    }

    public static TheoryData<string, byte[]> DrawingsNotTaken => new()
    {
        { "a command for a printer", Chart(Vector(Record(0x0626, 9, 0))) },
        { "a record beyond the end", Chart([.. Vector()[..^6], 0xFF, 0, 0, 0, 0x1D, 6]) },
        { "no end", Chart(Vector()[..^6]) },
        { "too large", Chart(Vector(), 1 << 19, 1 << 19) },
        { "no size", Chart(Vector(), 0) },
    };

    [Theory]
    [MemberData(nameof(DrawingsNotTaken))]
    public void DrawingThatCannotBeShown_IsReported(string name, byte[] chart)
    {
        Assert.NotEmpty(name);
        var (report, mail) = ExportObject(chart, "Microsoft Graph Chart");
        Assert.Equal(["object-not-openable", "rtf-body-converted"], Codes(report).Order());
        Assert.Equal("before  after", Seen(mail));
        MimeEntity part = Assert.Single(mail.Attachments);
        Assert.Equal(("application/x-ole-storage", "Microsoft Graph Chart"), (part.ContentType.MimeType, part.ContentDisposition?.FileName));
        using var data = new MemoryStream();
        var file = (MimePart)part;
        Assert.NotNull(file.Content);
        file.Content.DecodeTo(data);
        Assert.Equal(chart, data.ToArray());
    }

    /// <summary>What Word, Excel and PowerPoint 97 to 2003 keep in a mail is the document itself.</summary>
    [Theory]
    [InlineData("00020906-0000-0000-C000-000000000046", "WordDocument", "application/msword", ".doc")]
    [InlineData("00020820-0000-0000-C000-000000000046", "Workbook", "application/vnd.ms-excel", ".xls")]
    [InlineData("64818D10-4F9B-11CF-86EA-00AA00B929E8", "PowerPoint Document", "application/vnd.ms-powerpoint", ".ppt")]
    public void OldOfficeObject_IsADocument(string program, string stream, string type, string ending)
    {
        byte[] document = CompoundFileWriter.Write(new Guid(program), (stream, new byte[900]));
        var (report, mail) = Export((file, note) => OddAttachmentTests.AttachObject(file, note, document, "Document"));
        Assert.Equal(ending == ".xls" ? ["workbook-window-hidden"] : [], Codes(report));
        MimeEntity part = Assert.Single(mail.Attachments);
        Assert.Equal((type, "Document" + ending), (part.ContentType.MimeType, part.ContentDisposition?.FileName));
        using var data = new MemoryStream();
        var file = (MimePart)part;
        Assert.NotNull(file.Content);
        file.Content.DecodeTo(data);
        Assert.Equal(document, data.ToArray());
    }

    // ---- formatted text that is out of step ------------------------------------------------------------

    // Outlook 16 shows the plain text when PidTagNativeBody says so, and otherwise the RTF. PidTagRtfInSync changes
    // nothing.
    [Theory]
    [InlineData(false, null, "new text", false)]
    [InlineData(false, 2, "new text", false)]
    [InlineData(null, null, "new text", false)]
    [InlineData(true, null, "new text", false)]
    [InlineData(false, null, "old text", false)]
    [InlineData(null, 1, "new text", true)]
    [InlineData(true, 1, "new text", true)]
    public void OutdatedRtf_IsReported(bool? inSync, int? native, string plain, bool reported)
    {
        var (report, mail) = Export((file, note) =>
        {
            note.PC.SetStringProperty(PropertyID.PidTagBody, plain);
            note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Rtf(@"old {\b text}"));
            if (inSync is { } value) note.PC.SetBooleanProperty((PropertyID)0x0E1F, value);
            if (native is { } kind) note.PC.SetInt32Property((PropertyID)0x1016, kind);
        });
        Assert.Equal(reported ? ["rtf-out-of-date"] : [], Codes(report));
        Assert.Equal(!reported, mail.HtmlBody is not null);
        if (!reported) Assert.Equal("old text", Seen(mail));
        Assert.Equal(plain, mail.TextBody?.TrimEnd());
    }

    /// <summary>A sign can change everything. Without other formatting, Outlook shows the RTF.</summary>
    [Theory]
    [InlineData("Pay 1.50 now", "Pay 15.0 now")]
    [InlineData("Total -100 kr", "Total 100 kr")]
    [InlineData("$100", "\u20AC100")]
    public void TextThatDiffersOnlyInSigns_IsNotTheSame(string plain, string shown)
    {
        string rtf = shown.Replace("\u20AC", "\\'80");
        var (report, mail) = Export((file, note) => { note.PC.SetStringProperty(PropertyID.PidTagBody, plain); note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Rtf(rtf)); });
        Assert.Empty(Codes(report));
        Assert.Equal(shown, System.Net.WebUtility.HtmlDecode(Seen(mail)));
        (report, mail) = Export((file, note) => { note.PC.SetStringProperty(PropertyID.PidTagBody, plain); note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Rtf(rtf)); note.PC.SetInt32Property((PropertyID)0x1016, 1); });
        Assert.Equal(["rtf-out-of-date"], Codes(report));
        Assert.Null(mail.HtmlBody);
    }

    [Fact]
    public void ImpossibleLineHeight_DoesNotCostTheMail()
    {
        var (report, mail) = Export(@"\sl-2147483648 {\b x}");
        Assert.DoesNotContain("message-unreadable", Codes(report));
        Assert.Equal("x", Seen(mail));
    }

    [Theory]
    [InlineData(null, "old text")]
    [InlineData(1, null)]
    public void OtherWordsWithoutFormatting_AreNotLost(int? native, string? shown)
    {
        var (report, mail) = Export((file, note) =>
        {
            note.PC.SetStringProperty(PropertyID.PidTagBody, "new text");
            note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Rtf("old text"));
            if (native is { } kind) note.PC.SetInt32Property((PropertyID)0x1016, kind);
        });
        Assert.Equal(shown is null ? ["rtf-out-of-date"] : [], Codes(report));
        Assert.Equal(shown, mail.HtmlBody is null ? null : Seen(mail));
        Assert.Equal("new text", mail.TextBody?.TrimEnd());
    }
}
