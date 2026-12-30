// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using MimeKit;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

/// <summary>Thunderbird finds a picture only when its Content-ID or Content-Location is spelled as in the HTML source
/// (seen in Thunderbird 162).</summary>
public sealed class EscapedLinksTests
{
    private const string Mark = "X-ContinuMail-Added";

    private static MailAttachment Picture(string id, byte fill = 1, string? location = null) => new()
    { FileName = $"p{fill}.png", MimeType = "image/png", ContentId = id, ContentLocation = location, IsInline = true, Content = AttachmentContent.FromBytes([fill, 2, 3]) };

    // Writes a PST, exports it and returns the mail as it is in the mailbox file.
    private static (string Text, MimeMessage Mail, string[] Codes) Export(string html, params MailAttachment[] files)
    {
        var mail = new MailMessage { HtmlBody = html };
        mail.Attachments.AddRange(files);
        return Export(mail);
    }

    private static (string Text, MimeMessage Mail, string[] Codes) Export(MailMessage mail)
    {
        mail.ReadStateSource = ReadStateSource.Header;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, [new() { TargetFolderPath = ["Inbox"], Message = mail }], dir.FullName, new ConversionReport()));
            string output = Path.Combine(dir.FullName, "out");
            ExportReport report = new PstExportRunner().Run(pst, output, false);
            string root = Directory.Exists(output) ? output : Path.Combine(report.StagedIn!, "out");
            string text = File.ReadAllText(Directory.GetFiles(root, "Inbox", SearchOption.AllDirectories).Single());
            return (text, Load(text), report.Issues.Select(i => i.Code).ToArray());
        }
        finally { dir.Delete(true); }
    }

    private static MimeMessage Load(string text) => MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(text[(text.IndexOf('\n') + 1)..])));

    private static MailMessage Import(MimeMessage mime) => new MimeMessageMapper().Map(mime, new SourceReference(), []);

    private static MimePart Part(MimeMessage mime, int index = 0) => mime.BodyParts.OfType<MimePart>().Where(p => p.ContentType.IsMimeType("image", "*")).ElementAt(index);

    [Theory]
    [InlineData("cid:x%40y", "x@y", "cid:x%40y")]
    [InlineData("CID:x%40y", "x@y", "cid:x%40y")]
    [InlineData("cid:x@y&amp;z", "x@y&z", "cid:x@y&amp;z")]
    [InlineData("cid:%C3%A6%40y", "æ@y", "cid:%C3%A6%40y")]
    public void EscapedPicture_GetsItsLocation(string link, string id, string location)
    {
        var (text, mime, codes) = Export($"<p>a</p><img src=\"{link}\">", Picture(id));
        Assert.Contains($"\r\nContent-Location: {location}\r\n", text);
        Assert.NotNull(Part(mime).Headers[Mark]);
        Assert.Empty(codes);
    }

    /// <summary>A mail from Thunderbird is rebuilt from its stored arrangement, which is another way through the export.</summary>
    [Fact]
    public void MailWithItsArrangement_GetsTheLocation()
    {
        var related = new MultipartRelated { new TextPart("html") { Text = "<img src=\"cid:x@y&amp;z\">" }, new MimePart("image", "png") { ContentId = "x@y&z", FileName = "a.png", ContentDisposition = new("inline"), Content = new MimeContent(new MemoryStream([1])) } };
        MailMessage mail = Import(new MimeMessage { Body = related });
        Assert.NotNull(mail.Layout);
        Assert.Equal("cid:x@y&amp;z", Part(Export(mail).Mail).Headers["Content-Location"]);
    }

    [Fact]
    public void LongLink_StaysOnOneLine()
    {
        string id = new string('a', 120);
        Assert.Contains($"\r\nContent-Location: cid:{id}%40y\r\n", Export($"<img src='cid:{id}%40y'>", Picture(id + "@y")).Text);
        string far = "http://example.com/" + id;
        Assert.Contains($"\r\nContent-Location: {far}\r\n", Export($"<img src='{far}'>", Picture("x@y", 1, far)).Text);
    }

    [Theory]
    [InlineData("<img src=\"cid:x@y\">", "x@y")]            // Thunderbird finds it already
    [InlineData("<img src=\"cid:x%40y\">", "x%40y")]        // the ID really has a percent sign
    [InlineData("<img src=\"cid:other%40y\">", "x@y")]
    public void LinkThatFitsAsWritten_AddsNothing(string html, string id)
    {
        var (text, _, codes) = Export(html, Picture(id));
        Assert.DoesNotContain(Mark, text);
        Assert.DoesNotContain("Content-Location", text);
        Assert.Empty(codes);
    }

    // The last part of a mail that shows a picture under one more link.
    private static void IsCopy(MimeMessage mime, int count, byte fill, string link)
    {
        var parts = mime.BodyParts.OfType<MimePart>().Where(p => p.ContentType.IsMimeType("image", "*")).ToList();
        Assert.Equal(count, parts.Count);
        MimePart copy = parts[^1];
        Assert.Null(copy.ContentId);
        Assert.Equal(link, EscapedLinks.LocationOf(copy));
        Assert.StartsWith("copy; ", copy.Headers[Mark]);
        using var content = new MemoryStream();
        Assert.NotNull(copy.Content);
        copy.Content.DecodeTo(content);
        Assert.Equal([fill, 2, 3], content.ToArray());
    }

    [Fact]
    public void ExistingLocation_IsNotChanged()
    {
        var (_, mime, codes) = Export("<img src=\"cid:x%40y\">", Picture("x@y", 1, "http://example.com/a.gif"));
        Assert.Equal("http://example.com/a.gif", Part(mime).ContentLocation?.OriginalString);
        Assert.Null(Part(mime).Headers[Mark]);
        IsCopy(mime, 2, 1, "cid:x%40y");
        Assert.Empty(codes);
    }

    [Fact]
    public void TwoSpellings_BothAreShown()
    {
        var (_, mime, codes) = Export("<img src=\"cid:x%40y\"><img src=\"cid:%78@y\">", Picture("x@y"));
        Assert.Equal("cid:x%40y", Part(mime).ContentLocation?.OriginalString);
        IsCopy(mime, 2, 1, "cid:%78@y");
        Assert.Empty(codes);
    }

    /// <summary>Outlook shows neither of them, so nothing is lost.</summary>
    [Fact]
    public void TwoPartsFitTheEscapedLink_NothingIsAdded()
    {
        var (text, _, codes) = Export("<img src=\"cid:x%40y\">", Picture("x@y"), Picture("x@y", 9));
        Assert.DoesNotContain(Mark, text);
        Assert.Empty(codes);
    }

    /// <summary>Outlook shows the first file that fits, in any case of the letters. Thunderbird shows the last exact one.</summary>
    [Theory]
    [InlineData("cid:x@y", "x@y", "x@y", null)]
    [InlineData("cid:X@Y", "x@y", "X@Y", null)]
    [InlineData("http://example.com/a", "x@y", "z@y", "http://example.com/a")]
    public void TwoPicturesUnderOneLink_TheOneOfOutlookIsShown(string link, string first, string second, string? location)
    {
        var (_, mime, codes) = Export($"<img src=\"{link}\">", Picture(first, 1, location), Picture(second, 9, location));
        IsCopy(mime, 3, 1, link);
        Assert.Empty(codes);
        var warnings = new ForwardWarnings();
        new MimeMessageMapper().Map(Export($"<img src=\"{link}\">", Picture(first, 1, location), Picture(second, 9, location)).Mail, new SourceReference(), warnings);
        Assert.Empty(warnings.Classified());
        Assert.Equal([first, second], Import(mime).Attachments.Select(a => a.ContentId));
    }

    [Fact]
    public void SamePictureTwice_NeedsNoCopy() => Assert.DoesNotContain(Mark, Export("<img src=\"cid:x@y\">", Picture("x@y"), Picture("x@y")).Text);

    [Theory]
    [InlineData("a b@y", "cid:A b@y")]
    [InlineData("æ@y", "cid:Æ@y")]
    public void LinkWithOddLetters_IsWrittenAsItIs(string id, string written)
    {
        var (text, _, codes) = Export($"<img src=\"{written}\">", Picture(id));
        Assert.Contains($"\r\nContent-Location: {written}\r\n", text);
        Assert.Empty(codes);
    }

    [Fact]
    public void AddedCopy_DoesNotReachThePst()
    {
        MailMessage back = Import(Export("<img src=\"cid:x%40y\">", Picture("x@y", 1, "http://example.com/a.gif")).Mail);
        MailAttachment file = Assert.Single(back.Attachments);
        Assert.Equal(("x@y", "http://example.com/a.gif"), (file.ContentId, file.ContentLocation));
        IsCopy(Export(back).Mail, 2, 1, "cid:x%40y");   // again, and only one
    }

    /// <summary>The user took the first picture out, or changed the copy.</summary>
    [Fact]
    public void CopyThatIsTheOnlyOneLeft_IsKept()
    {
        MimeMessage mime = Export("<img src=\"cid:x%40y\">", Picture("x@y", 1, "http://example.com/a.gif")).Mail;
        Assert.IsAssignableFrom<Multipart>(mime.Body).Remove(Part(mime));
        Assert.Single(Import(mime).Attachments);

        mime = Export("<img src=\"cid:x%40y\">", Picture("x@y", 1, "http://example.com/a.gif")).Mail;
        Part(mime, 1).Content = new MimeContent(new MemoryStream([7]));
        Assert.Equal(2, Import(mime).Attachments.Count);
    }

    /// <summary>MimeKit gives "ab@y" for the first, and the link then leads to nothing.</summary>
    [Theory]
    [InlineData("a b@y")]
    [InlineData("æ@y")]
    [InlineData("image 1.png")]
    public void OddId_IsKeptBothWays(string id)
    {
        var (text, mime, codes) = Export($"<img src=\"cid:{id}\">", Picture(id));
        Assert.Contains($"\r\nContent-ID: <{id}>\r\n", text);
        Assert.DoesNotContain(Mark, text);
        Assert.Empty(codes);
        Assert.Equal(id, Assert.Single(Import(mime).Attachments).ContentId);
        MimeMessage encoded = Load(text.Replace($"<{id}>", "=?utf-8?b?" + Convert.ToBase64String(Encoding.UTF8.GetBytes($"<{id}>")) + "?="));
        Assert.Equal(id, Assert.Single(Import(encoded).Attachments).ContentId);
    }

    /// <summary>What Thunderbird shows and Outlook does not, or not the same.</summary>
    [Theory]
    [InlineData("<img src=\"cid:x@y\">", "x@y", "x@y", null, 0)]     // written in the other order
    [InlineData("<img src=\"cid:X@Y\">", "x@y", "X@Y", null, 0)]
    [InlineData("<img src=\"cid:x@y\"><img src=\"cid:X@Y\">", "x@y", "X@Y", null, 1)]     // Outlook shows one of them twice
    [InlineData("<img src=\"cid:x%40y\">", "x@y", "z@y", "cid:x%40y", 1)]
    [InlineData("<img src=\"cid:a b@y\">", "a b@y", "z@y", null, 1)]
    [InlineData("<img src=\"cid:x@y\">", "x@y", "z@y", null, 0)]
    [InlineData("<img src=\"cid:x%40y\">", "x@y", "z@y", null, 0)]     // neither shows it
    [InlineData("<img src=\"http://example.com/a\">", "x@y", "z@y", "http://example.com/a", 0)]
    public void PictureThatOutlookShowsInAnotherWay_IsReported(string html, string first, string second, string? location, int count)
    {
        MimePart File(byte fill) => new("image", "png") { ContentDisposition = new("inline") { FileName = "a.png" }, Content = new MimeContent(new MemoryStream([fill])) };
        MimePart With(MimePart part, string id) { EscapedLinks.SetId(part, id); return part; }
        var mime = new MimeMessage { Body = new MultipartRelated { new TextPart("html") { Text = html }, With(File(1), first), With(File(2), second) } };
        if (location is not null) Part(mime).Headers.Add(EscapedLinks.Raw("Content-Location", location));
        var warnings = new ForwardWarnings();
        new MimeMessageMapper().Map(mime, new SourceReference(), warnings);
        Assert.Equal(count, warnings.Classified().Count(w => w.Code == "inline-picture-not-shown"));
    }

    /// <summary>Outlook 16 shows the first file with the ID, and Thunderbird the last one of the mail.</summary>
    [Theory]
    [InlineData("<img src=\"cid:x@y\">", "x@y", null, "4,2,3,1,5")]
    [InlineData("<p>no picture</p>", "x@y", null, "1,2,3,4,5")]
    [InlineData("<img src=\"cid:z@y\">", "x@y", null, "1,2,3,4,5")]
    [InlineData("<img src=\"http://example.com/a\">", null, "http://example.com/a", "4,2,3,1,5")]
    public void ThePictureThatThunderbirdShows_IsTheFirstInThePst(string html, string? id, string? location, string order)
    {
        MimePart File(byte fill, string? own, string? place)
        {
            var part = new MimePart("image", "png") { ContentId = own, ContentDisposition = new("inline") { FileName = $"{fill}.png" }, Content = new MimeContent(new MemoryStream([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, fill])) };
            if (place is not null) part.Headers.Add(EscapedLinks.Raw("Content-Location", place));
            return part;
        }
        var mime = new MimeMessage { Body = new MultipartRelated { new TextPart("html") { Text = html }, File(1, id, location), File(2, "z@y", null), File(3, id, location), File(4, id, location), File(5, "w@y", null) } };
        mime.From.Add(new MailboxAddress("Anna", "anna@example.com")); mime.To.Add(new MailboxAddress("Bo", "bo@example.com"));
        MailMessage mail = Import(mime);
        Assert.Equal(order, string.Join(",", mail.Attachments.Select(a => a.FileName![..1])));
        Assert.Equal(html.Contains("z@y") ? "2" : html.Contains("img") ? "4" : "", string.Concat(mail.Attachments.Where(a => a.IsInline).Select(a => a.FileName![..1])));
        // Thunderbird gets them in the order of the mail, and shows the same one.
        var (_, back, codes) = Export(mail);
        Assert.Equal("1,2,3,4,5", string.Join(",", back.BodyParts.OfType<MimePart>().Where(p => p.ContentType.IsMimeType("image", "*")).Select(p => p.FileName?[..1])));
        Assert.Empty(codes);
    }

    /// <summary>A mail from Thunderbird goes back as it was, and shows there what it showed before.</summary>
    [Fact]
    public void MailWithItsArrangement_GetsNoCopy()
    {
        MimePart File(byte fill) => new("image", "png") { ContentId = "x@y", FileName = "a.png", ContentDisposition = new("attachment"), Content = new MimeContent(new MemoryStream([fill])) };
        MailMessage mail = Import(new MimeMessage { Body = new MultipartRelated { new TextPart("html") { Text = "<img src=\"cid:x@y\">" }, File(1), File(2) } });
        Assert.NotNull(mail.Layout);
        Assert.DoesNotContain(Mark, Export(mail).Text);
    }

    [Fact]
    public void TwoPictures_GetTheirOwn()
    {
        var (_, mime, codes) = Export("<img src=\"cid:x%40y\"><img src=\"cid:z%40y\">", Picture("x@y"), Picture("z@y", 9));
        Assert.Equal("cid:x%40y", Part(mime).ContentLocation?.OriginalString);
        Assert.Equal("cid:z%40y", Part(mime, 1).ContentLocation?.OriginalString);
        Assert.Empty(codes);
    }

    [Fact]
    public void AddedLocation_DoesNotReachThePst()
    {
        MailAttachment file = Assert.Single(Import(Export("<img src=\"cid:x%40y\">", Picture("x@y")).Mail).Attachments);
        Assert.Null(file.ContentLocation);
        Assert.Equal("x@y", file.ContentId);
        Assert.False(file.IsInline);   // Outlook does not find a link that is written like this, so the file must stay in the list
    }

    public static TheoryData<Action<MimeMessage>> Edits() => new()
    {
        m => Part(m).Headers.Remove(Mark),                                                       // a genuine header can look the same
        m => Part(m).Content = new MimeContent(new MemoryStream([7, 7])),                         // another picture under the old mark
        m => Part(m).ContentId = "new@y",
        m => Part(m).Headers[Mark] = "content-location; sha256=" + new string('0', 64),
        m => Part(m).Headers[Mark] = "something else",
    };

    [Theory]
    [MemberData(nameof(Edits))]
    public void WithoutAFittingMark_TheLocationIsKept(Action<MimeMessage> edit)
    {
        MimeMessage mime = Export("<img src=\"cid:x%40y\">", Picture("x@y")).Mail;
        edit(mime);
        Assert.Equal("cid:x%40y", Assert.Single(Import(mime).Attachments).ContentLocation);
    }

    [Fact]
    public void ChangedLocationWithOldMark_IsKept()
    {
        MimeMessage mime = Export("<img src=\"cid:x%40y\">", Picture("x@y")).Mail;
        Part(mime).Headers["Content-Location"] = "http://example.com/new.png";
        Assert.Equal("http://example.com/new.png", Assert.Single(Import(mime).Attachments).ContentLocation);
    }

    [Fact]
    public void MarkCopiedToAnotherPart_KeepsTheLocation()
    {
        MimeMessage mime = Export("<img src=\"cid:x%40y\"><img src=\"cid:z@y\">", Picture("x@y"), Picture("z@y", 9)).Mail;
        string? mark = Part(mime).Headers[Mark];
        Assert.NotNull(mark);
        Part(mime, 1).Headers.Add(Mark, mark);
        Part(mime, 1).Headers.Add("Content-Location", "cid:x%40y");
        Assert.Equal([null, "cid:x%40y"], Import(mime).Attachments.Select(a => a.ContentLocation));
    }

    [Theory]
    [InlineData("http://example.com/a%20b.png")]
    [InlineData("cid:x%40y")]
    [InlineData("a%2Fb.png")]
    [InlineData("cid:%C3%A6%40y")]
    [InlineData("http://example.com/a b.png")]
    [InlineData("http://example.com/å.png")]
    [InlineData("not // a : good <address>")]
    public void GenuineLocation_IsKeptAsWritten(string location)
    {
        var mime = new MimeMessage { Body = new MultipartRelated { new TextPart("html") { Text = "<p>a</p>" }, new MimePart("image", "png") { ContentId = "x@y", Content = new MimeContent(new MemoryStream([1])) } } };
        Part(mime).Headers.Add("Content-Location", location);
        mime.From.Add(new MailboxAddress("Anna", "anna@example.com"));
        MailMessage mail = Import(mime);
        Assert.Equal(location, Assert.Single(mail.Attachments).ContentLocation);
        var (text, _, codes) = Export(mail);
        Assert.Contains($"\r\nContent-Location: {location}\r\n", text);
        Assert.Empty(codes);
    }

    private static string Spelling(string id, int n) => string.Concat(id.Select((c, i) => (n >> i & 1) != 0 ? char.ToUpperInvariant(c) : c));

    [Fact]
    public void ManySpellingsOfOnePicture_DoNotFillTheDisk()
    {
        MailAttachment picture = Picture("abcdefghijkl@x"); picture.Content = AttachmentContent.FromBytes(new byte[300_000]);
        var (text, _, codes) = Export(string.Concat(Enumerable.Range(0, 100).Select(n => $"<img src=\"cid:{Spelling("abcdefghijkl", n)}@x\">")), picture);
        Assert.InRange(text.Length, 300_000, 3_000_000);
        Assert.Contains("inline-picture-not-shown", codes);
    }

    [Fact]
    public void ManyLinksAndParts_AreReadQuickly()
    {
        var related = new MultipartRelated { new TextPart("html") { Text = string.Concat(Enumerable.Range(0, 16_000).Select(n => $"<img src=\"cid:n{n}\">")) } };
        for (int i = 0; i < 4_000; i++) related.Add(new MimePart("image", "png") { ContentId = $"p{i}@x", Content = new MimeContent(new MemoryStream([1])) });
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(0, EscapedLinks.OtherInOutlook(related));
        Assert.Equal(0, EscapedLinks.Add(related));   // they lead to nothing in Outlook either
        EscapedLinks.RemoveCopies(related);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 5);
    }

    /// <summary>A copy goes only when its picture is still shown without it. Anybody can write the mark.</summary>
    [Theory]
    [InlineData("foo.png", "foo.png", true)]
    [InlineData("cid:Other", "cid:Other", true)]
    [InlineData("cid:P@X", "cid:P@X", false)]
    public void ForgedCopy_IsNotLost(string link, string place, bool stays)
    {
        MimePart One(string? id) => new("image", "png") { ContentId = id, Content = new MimeContent(new MemoryStream([1, 2])) };
        MimePart copy = One(null);
        copy.Headers.Add("Content-Location", place);
        string hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData([.. Encoding.UTF8.GetBytes($"\n{place}\n"), 1, 2]));
        copy.Headers.Add(Mark, "copy; sha256=" + hash);
        var related = new MultipartRelated { new TextPart("html") { Text = $"<img src=\"{link}\">" }, One("p@x"), copy };
        EscapedLinks.RemoveCopies(related);
        Assert.Equal(stays, related.Contains(copy));
    }

    [Fact]
    public void FoldedLocation_IsOneAddress()
    {
        var mime = MimeMessage.Load(new MemoryStream(Encoding.ASCII.GetBytes("Content-Type: multipart/related; boundary=b\r\n\r\n--b\r\nContent-Type: text/html\r\n\r\nx\r\n--b\r\nContent-Type: image/png\r\nContent-Location:\r\n http://example.com/\r\n a.png\r\n\r\nx\r\n--b--\r\n")));
        Assert.Equal("http://example.com/a.png", Assert.Single(Import(mime).Attachments).ContentLocation);
    }

    [Theory]
    [InlineData("signed")]
    [InlineData("encrypted")]
    public void ProtectedMail_IsNotChanged(string kind)
    {
        var inside = new MultipartRelated { new TextPart("html") { Text = "<img src=\"cid:x%40y\">" }, new MimePart("image", "png") { ContentId = "x@y", Content = new MimeContent(new MemoryStream([1])) } };
        var outside = new Multipart(kind) { inside };
        Assert.Equal(0, EscapedLinks.Add(new Multipart("mixed") { outside }));
        Assert.Equal(["Content-Type", "Content-Id"], inside[1].Headers.Select(h => h.Field));
        Assert.Equal(0, EscapedLinks.Add(inside));
        Assert.NotNull(inside[1].Headers[Mark]);
    }

    [Fact]
    public void ForwardedAsAttachment_TheAddedLocationIsStillOurs()
    {
        MimeMessage mime = Export("<img src=\"cid:x%40y\">", Picture("x@y")).Mail;
        var buffer = new MemoryStream();
        mime.WriteTo(LineEnds.CrLf, buffer);
        buffer.Position = 0;
        Assert.Null(Assert.Single(Import(MimeMessage.Load(buffer)).Attachments).ContentLocation);
    }
}
