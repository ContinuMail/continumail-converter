// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reverse;
using MimeKit;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing.Mime;

/// <summary>All text of a mail is visible and in order, and the export can rebuild the parts it came from.</summary>
public class BodyStructureTests
{
    private const string Plain = "Content-Type: text/plain; charset=utf-8\n\n";
    private const string Html = "Content-Type: text/html; charset=utf-8\n\n";
    private const string Image = "Content-Type: image/png\nContent-Transfer-Encoding: base64\n";

    private static string Multi(string subtype, params string[] parts)
    {
        string boundary = "b" + string.Concat(parts).Length;
        return $"Content-Type: multipart/{subtype}; boundary=\"{boundary}\"\n\n" +
            string.Concat(parts.Select(p => $"--{boundary}\n{p}\n")) + $"--{boundary}--\n";
    }

    private static MimeMessage Load(string mail) =>
        MimeMessage.Load(new MemoryStream(Encoding.Latin1.GetBytes(("From: a@example.com\nMIME-Version: 1.0\n" + mail).Replace("\n", "\r\n"))));

    private static MailMessage Map(string mail, List<string>? warnings = null)
    {
        using MimeMessage mime = Load(mail);
        return new MimeMessageMapper().Map(mime, new SourceReference(), warnings ?? new List<string>());
    }

    [Fact]
    public void PlainParts_AreJoinedInOrder()
    {
        MailMessage m = Map(Multi("mixed", Plain + "First", Plain + "Second"));
        Assert.Equal("First\r\nSecond", m.TextBody);
        Assert.Null(m.HtmlBody);
        Assert.Empty(m.Attachments);
    }

    // One tab was one space in HTML. The style is Outlook's own, and other programs show the spaces up to the next column of eight.
    [Fact]
    public void TabsInJoinedText_KeepTheirColumns()
    {
        MailMessage m = Map(Multi("mixed", Html + "<p>Offer</p>", Plain + "Price\t10\n<ab>\t\t5"));
        string Tab(int spaces) => $"<span style=\"mso-tab-count:1\">{string.Concat(System.Linq.Enumerable.Repeat("&nbsp;", spaces))}</span>";
        Assert.Equal($"<p>Offer</p><div>Price{Tab(3)}10<br>\r\n&lt;ab&gt;{Tab(12).Replace(":1", ":2")}5</div>", m.HtmlBody);
        Assert.Contains("Price\t10", m.TextBody);
    }

    // Every tab becomes longer. A log file of tabs must not use up the memory and stop the whole run.
    [Fact]
    public void VeryManyTabs_StayAsTheyAreAndAreReported()
    {
        var warnings = new List<string>();
        string table = string.Concat(System.Linq.Enumerable.Repeat("a\t", 1_000_000));
        MailMessage m = Map(Multi("mixed", Html + "<p>Offer</p>", Plain + table), warnings);
        Assert.InRange(m.HtmlBody!.Length, 2_000_000, 2_100_000);
        Assert.Contains(table, m.TextBody);
        Assert.Contains(warnings, w => w.Contains("tabs"));
    }

    [Fact]
    public void PlainAfterHtml_IsEscapedAndVisible()
    {
        MailMessage m = Map(Multi("mixed", Html + "<p>Offer</p>", Plain + "a <b> & c\n  indented"));
        Assert.Equal("<p>Offer</p><div>a &lt;b&gt; &amp; c<br>\r\n&nbsp; indented</div>", m.HtmlBody);
        Assert.Contains("Offer", m.TextBody);
        Assert.EndsWith("a <b> & c\r\n  indented", m.TextBody);
    }

    [Fact]
    public void TextImageText_KeepsOrderInHtml()
    {
        MailMessage m = Map(Multi("mixed", Plain + "Above", Image + "\niVBORw0KGgo=", Html + "<p>Below</p>"));
        MailAttachment image = Assert.Single(m.Attachments);
        Assert.False(string.IsNullOrEmpty(image.ContentId));
        Assert.True(image.IsInline);
        Assert.Equal($"<div>Above</div><img src=\"cid:{image.ContentId}\"><p>Below</p>", m.HtmlBody);
    }

    [Fact]
    public void ImageBetweenPlainTexts_StaysAnOrdinaryFile()
    {
        MailMessage m = Map(Multi("mixed", Plain + "Above", Image + "\niVBORw0KGgo=", Plain + "Below"));
        Assert.Equal("Above\r\nBelow", m.TextBody);
        Assert.Null(m.HtmlBody);
        MailAttachment image = Assert.Single(m.Attachments);
        Assert.Null(image.ContentId);
        Assert.False(image.IsInline);
    }

    [Fact]
    public void PartsInDifferentCharsets_AreAllDecoded()
    {
        MailMessage m = Map(Multi("mixed", "Content-Type: text/plain; charset=iso-8859-1\n\nbl\u00e5",
            "Content-Type: text/plain; charset=windows-1251\n\n\u00e4\u00e0"));
        Assert.Equal("blå\r\nда", m.TextBody);
    }

    // Some programs give the text itself a file name. It is still what the mail shows, and the name is kept in the layout.
    public static TheoryData<string, string?, string?> NamedBodies => new()
    {
        { "Content-Type: text/html; charset=utf-8; name=\"mail.html\"\n\n<p>Hi</p>", null, "<p>Hi</p>" },
        { "Content-Type: text/plain; name=\"message.txt\"\nContent-Disposition: inline; filename=\"message.txt\"\n\nHi", "Hi", null },
        { Multi("alternative", "Content-Type: text/plain; name=\"a.txt\"\n\nHi", "Content-Type: text/html; name=\"a.html\"\n\n<p>Hi</p>"), "Hi", "<p>Hi</p>" },
        { Multi("related; type=\"text/html\"", "Content-Type: text/html; name=\"a.html\"\n\n<p>Hi</p>", Image + "Content-ID: <p@example.com>\n\niVBORw0KGgo="), null, "<p>Hi</p>" },
        { Multi("mixed", "Content-Type: text/html; name=\"a.html\"\n\n<p>Hi</p>", Image + "Content-Disposition: attachment; filename=\"p.png\"\n\niVBORw0KGgo="), null, "<p>Hi</p>" },
    };

    [Theory, MemberData(nameof(NamedBodies))]
    public void NamedText_IsTheBody(string mail, string? text, string? html)
    {
        MailMessage m = Map(mail);
        Assert.Equal((text, html), (m.TextBody, m.HtmlBody));
        Assert.DoesNotContain(m.Attachments, a => a.MimeType.StartsWith("text/"));
        using MimeMessage original = Load(mail);
        var warnings = new List<string>();
        MailInventory.Compare(original, m, warnings);
        Assert.Empty(warnings);
        string? name = original.BodyParts.OfType<TextPart>().First().FileName;
        Assert.NotNull(name);
        Assert.Contains(name, m.Layout);
    }

    [Theory]
    [InlineData("Content-Type: text/plain; name=\"notes.txt\"\n\nNotes")]
    [InlineData("Content-Type: text/plain; name=\"notes.txt\"\nContent-Disposition: inline\n\nNotes")]
    [InlineData("Content-Type: text/plain\nContent-Disposition: attachment; filename=\"notes.txt\"\n\nNotes")]
    public void NamedTextBesideTheBody_StaysAFile(string part)
    {
        MailMessage m = Map(Multi("mixed", Plain + "Hi", part));
        Assert.Equal("Hi", m.TextBody);
        Assert.Equal("notes.txt", Assert.Single(m.Attachments).FileName);
        Assert.Empty(Map("Content-Type: text/plain\nContent-Disposition: attachment; filename=\"notes.txt\"\n\nNotes").TextBody ?? "");
    }

    private const string Notes = "Content-Type: text/plain; name=\"notes.txt\"\n\nNOTES", Offer = "Content-Type: application/pdf; name=\"a.pdf\"\n\nPDF";
    private const string NamedBody = "Content-Type: text/plain; name=\"body.txt\"\n\nHi";

    // A named text never takes the place of the text, however deep it lies.
    public static TheoryData<string, string?, string[]> NamedFilesInAlternatives => new()
    {
        { Multi("alternative", Plain + "Hi", Multi("mixed", Notes, Offer)), null, new[] { "notes.txt", "a.pdf" } },
        { Multi("alternative", Plain + "Hi", Html + "<p>Hi</p>", Multi("mixed", Notes, Offer)), "<p>Hi</p>", new[] { "notes.txt", "a.pdf" } },
        { Multi("alternative", Plain + "Hi", Html + "<p>Hi</p>", Multi("related", Notes, Offer)), "<p>Hi</p>", new[] { "notes.txt", "a.pdf" } },
        { Multi("alternative", Multi("mixed", NamedBody), Html + "<p>Hi</p>", Notes), "<p>Hi</p>", new[] { "notes.txt" } },
        { Multi("alternative", NamedBody.Replace("body", "notes"), Html + "<p>Hi</p>", Notes), "<p>Hi</p>", new[] { "notes.txt" } },
        { Multi("alternative", Multi("mixed", Plain + "Hi", Html + "<p>more</p>"), Notes), "<div>Hi</div><p>more</p>", new[] { "notes.txt" } },
        { Multi("alternative", Notes, Multi("mixed", Plain + "Hi", Html + "<p>more</p>")), "<div>Hi</div><p>more</p>", new[] { "notes.txt" } },
        { Multi("alternative", NamedBody, Multi("mixed", Html + "<p>Hi</p>", Plain + "footer")), "<p>Hi</p><div>footer</div>", Array.Empty<string>() },
    };

    [Theory, MemberData(nameof(NamedFilesInAlternatives))]
    public void NamedTextInAnAlternative_NeverReplacesTheText(string mail, string? html, string[] files)
    {
        MailMessage m = Map(mail);
        Assert.Equal(html, m.HtmlBody);
        Assert.StartsWith("Hi", m.TextBody);
        Assert.DoesNotContain("NOTES", m.TextBody);
        Assert.Equal(files, m.Attachments.Select(a => a.FileName));
        using MimeMessage original = Load(mail);
        var warnings = new List<string>();
        MailInventory.Compare(original, m, warnings);
        Assert.Empty(warnings);
    }

    // Without a text as its root, a related group is no more than a list of parts.
    [Fact]
    public void RelatedGroupThatStartsWithAPicture_ShowsItsText()
    {
        MailMessage m = Map(Multi("related", Image + "\niVBORw0KGgo=", Multi("alternative", Plain + "Hi", Html + "<p>Hi</p>")));
        Assert.Equal("Hi", m.TextBody);
        Assert.Contains("<p>Hi</p>", m.HtmlBody);
        Assert.Single(m.Attachments);
        MailMessage second = Map(Multi("related", Html + "<p>Root</p>", Multi("alternative", Plain + "Hi", Html + "<p>Hi</p>")));
        Assert.Equal("<p>Root</p>", second.HtmlBody);
        Assert.Equal(2, second.Attachments.Count);
    }

    // Whatever the structure is: a text is in the body, in a file or in the report. Only of the versions of an
    // alternative one is enough, but a named text is always there.
    [Fact]
    public void NoTextDisappears_WhateverTheStructure()
    {
        var random = new Random(20261223);
        var lost = new List<string>();
        for (int run = 0; run < 20_000; run++)
        {
            int count = 0;
            var alone = new List<string>();
            var versions = new List<List<string>>();
            string mail = Tree(4, inVersion: false, null, out string shape);
            MailMessage m = Map(mail);
            string seen = m.TextBody + m.HtmlBody + string.Concat(m.Attachments.Select(a => { using var r = new StreamReader(a.Content.OpenRead()); return r.ReadToEnd(); }));
            var warnings = new List<string>();
            using (MimeMessage original = Load(mail)) MailInventory.Compare(original, m, warnings);
            if (alone.Any(t => !seen.Contains(t)) || versions.Any(v => v.Count > 0 && !v.Any(seen.Contains))) { if (warnings.Count == 0) lost.Add("silent " + shape); }
            else if (warnings.Count > 0) lost.Add("alarm " + shape);

            string Tree(int depth, bool inVersion, List<string>? group, out string shape)
            {
                int kind = random.Next(depth == 0 ? 6 : 10);
                if (kind < 6)
                {
                    string token = $"T{count++}x";
                    bool named = kind is 2 or 3, attached = kind == 4;
                    if (kind == 5) { shape = "img"; return Image + "\niVBORw0KGgo="; }
                    if (!inVersion || named || attached) alone.Add(token); else group!.Add(token);
                    bool html = kind is 1 or 3;
                    shape = (attached ? "att" : (named ? "named-" : "") + (html ? "html" : "plain"));
                    return $"Content-Type: text/{(html ? "html" : "plain")}{(named || attached ? $"; name=\"n{count}.txt\"" : "")}\n{(attached ? "Content-Disposition: attachment\n" : "")}\n{(html ? $"<p>{token}</p>" : token)}";
                }
                string type = kind == 6 ? "related" : kind == 7 ? "alternative" : "mixed";
                List<string>? mine = group;
                if (type == "alternative" && !inVersion) versions.Add(mine = new List<string>());
                var parts = new List<string>();
                var shapes = new List<string>();
                for (int i = random.Next(1, 4); i > 0; i--) { parts.Add(Tree(depth - 1, inVersion || type == "alternative", mine, out string s)); shapes.Add(s); }
                shape = $"{type}[{string.Join(", ", shapes)}]";
                return Multi(type, parts.ToArray());
            }
        }
        Assert.True(lost.Count == 0, $"{lost.Count}: " + string.Join("\n", lost.OrderBy(l => l.Length).Take(12)));
    }

    // The work must not grow with the square of the number of parts.
    [Fact]
    public void AlternativeWithThousandsOfNamedTexts_IsQuick()
    {
        using MimeMessage mail = Load(Multi("alternative", Enumerable.Range(0, 20_000).Select(i => $"Content-Type: text/x{i}; name=\"n{i}\"\n\nx").Append(Plain + "Hi").ToArray()));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        new BodyMapper(_ => null).Build(mail.Body);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"{clock.Elapsed}");
    }

    [Theory]
    [InlineData("Content-Type: text/plain\n\nHi")]
    [InlineData("Content-Type: text/plain; name=\"body.txt\"\n\nHi")]
    public void SecondTextOfTheSameKindInAnAlternative_StaysAFile(string body)
    {
        string mail = Multi("alternative", body, Html + "<p>Hi</p>", "Content-Type: text/plain; name=\"notes.txt\"\n\nNOTES");
        MailMessage m = Map(mail);
        Assert.Equal(("Hi", "<p>Hi</p>"), (m.TextBody, m.HtmlBody));
        Assert.Equal("notes.txt", Assert.Single(m.Attachments).FileName);
        using MimeMessage original = Load(mail);
        var warnings = new List<string>();
        MailInventory.Compare(original, m, warnings);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Alternative_IsNotJoined()
    {
        MailMessage m = Map(Multi("alternative", Plain + "Text", Html + "<p>Text</p>"));
        Assert.Equal("Text", m.TextBody);
        Assert.Equal("<p>Text</p>", m.HtmlBody);
        Assert.Null(m.Layout);
    }

    [Fact]
    public void OtherAlternative_IsKeptButIsNoFile()
    {
        MailMessage m = Map(Multi("alternative", Plain + "Text", "Content-Type: text/enriched\n\n<bold>Rich</bold>", Html + "<p>Text</p>"));
        Assert.Empty(m.Attachments);
        Assert.Contains("<bold>Rich</bold>", m.Layout);
    }

    [Fact]
    public void AlternativeWithSeveralParts_ShowsAllOfThem()
    {
        MailMessage m = Map(Multi("alternative", Plain + "All text",
            Multi("mixed", Html + "<p>One</p>", "Content-Type: application/pdf; name=a.pdf\n\nx", Html + "<p>Two</p>")));
        Assert.Equal("All text", m.TextBody);
        Assert.Equal("<p>One</p><p>Two</p>", m.HtmlBody);
        Assert.Equal("a.pdf", Assert.Single(m.Attachments).FileName);
    }

    [Theory]
    [InlineData("Content-ID: <used@example.com>\n", true)]
    [InlineData("Content-ID: <used@example.com>\nContent-Disposition: attachment; filename=a.png\n", true)]
    [InlineData("Content-ID: <a%2Bb@example.com>\n", true)]
    [InlineData("Content-Location: logo.png\n", true)]
    [InlineData("Content-ID: <other@example.com>\n", false)]
    [InlineData("Content-Disposition: inline; filename=a.png\n", false)]
    public void OnlyAPictureThatTheTextUses_IsPartOfTheText(string header, bool expected)
    {
        MailMessage m = Map(Multi("related",
            Html + "<img src=\"cid:used@example.com\"><img src='cid:a%2Bb@example.com'><img src=\"logo.png\">", Image + header + "\niVBORw0KGgo="));
        Assert.Equal(expected, Assert.Single(m.Attachments).IsInline);
    }

    [Fact]
    public void SecondPageOfRelated_IsKeptAsAFile()
    {
        MailMessage m = Map(Multi("related", Html + "<p>Main</p>", "Content-Location: frame.html\n" + Html + "<p>Frame</p>"));
        Assert.Equal("<p>Main</p>", m.HtmlBody);
        Assert.Equal("text/html", Assert.Single(m.Attachments).MimeType);
    }

    [Fact]
    public void AttachmentWithoutContent_IsAnEmptyFile()
    {
        var warnings = new List<string>();
        var mime = new MimeMessage { Body = new Multipart("mixed") { new TextPart("plain") { Text = "x" }, new MimePart("application", "pdf") { FileName = "a.pdf" } } };
        MailAttachment a = Assert.Single(new MimeMessageMapper().Map(mime, new SourceReference(), warnings).Attachments);
        Assert.Equal(0, a.Content.Length);
        Assert.Empty(warnings);
    }

    [Fact]
    public void CharsetOfATextFile_IsKept() =>
        Assert.Equal("iso-8859-1", Assert.Single(Map(Multi("mixed", Plain + "x",
            "Content-Type: text/csv; charset=iso-8859-1; name=a.csv\n\na;b")).Attachments).Charset);

    // ---- the way back --------------------------------------------------------------------------------

    private static PstMailMessage Stored(MailMessage m) => new(null, "a@example.com", [], null, null, null, null, m.TextBody,
        m.HtmlBody is null ? null : Encoding.UTF8.GetBytes(m.HtmlBody), 65001, null, true, false, false, [],
        m.Attachments.Select(a => new PstAttachment(a.FileName, a.MimeType, a.ContentId, a.IsInline, () => new MemoryStream(a.Content.ReadAllBytes()), null)
            { ContentLocation = a.ContentLocation, Charset = a.Charset }).ToList()) { Layout = m.Layout };

    /// <summary>The header names one boundary and the text uses another. The mail comes back in its own form, byte for byte.</summary>
    [Theory]
    [InlineData("Content-Type: multipart/mixed; boundary=\"wanted\"", "--other\nContent-Type: text/plain\n\nHello\n--other--\n")]
    [InlineData("Content-Type: multipart/Alternative;\n\tcharset=\"x\"; boundary=wanted", "Before\n\n--other\n\nHello\n")]
    [InlineData("Content-Type: multipart/mixed", "--other\n\nHello\n--other--\n")]
    [InlineData("Content-Type: multipart/mixed; boundary=\"wanted\"", "--other\n\nbl\u00c3\u00a5\n")]     // UTF-8
    [InlineData("Content-Type: multipart/mixed; boundary=\"wanted\"", "--other\n\nbl\u00e5 \u0080 5\n")]  // windows-1252
    public void MailThatCannotBeDivided_ComesBackAsItWas(string type, string text)
    {
        MailMessage mapped = Map(type + "\n\n" + text);
        Assert.NotNull(mapped.Layout);
        PstMailMessage m = Stored(mapped) with { TransportHeaders = "From: a@example.com\r\nMIME-Version: 1.0\r\n" + type.Replace("\n", "\r\n") + "\r\n" };
        var codes = new List<string>();
        using MimeMessage back = new MimeReconstructor(ExportIssues.Sink<string>((_, c, _) => codes.Add(c))).Reconstruct(m);
        using var bytes = new MemoryStream();
        back.WriteTo(LineEnds.CrLf, bytes);
        Assert.Equal("From: a@example.com\nMIME-Version: 1.0\n" + type + "\n\n" + text, Encoding.Latin1.GetString(bytes.ToArray()).Replace("\r\n", "\n"));
        Assert.Empty(codes);
    }

    /// <summary>Thunderbird shows nothing of a group without parts, so what somebody wrote or added in Outlook never goes into one.</summary>
    [Theory]
    [InlineData("text", "text/plain")]
    [InlineData("html", "multipart/alternative")]
    [InlineData("file", "multipart/mixed")]
    public void MailThatCannotBeDivided_IsAnOrdinaryOneAfterAnEdit(string edit, string type)
    {
        PstMailMessage m = Stored(Map("Content-Type: multipart/mixed; boundary=\"wanted\"\n\n--other\n\nOld words\n--other--\n"));
        m = m with { TransportHeaders = "From: a@example.com\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=\"wanted\"\r\n" };
        m = edit switch
        {
            "text" => m with { PlainBody = "New words" },
            "html" => m with { PlainBody = "New words", HtmlBody = Encoding.UTF8.GetBytes("<p>New words</p>") },
            _ => m with { Attachments = [new("new.bin", "application/octet-stream", null, false, () => new MemoryStream([1]), null)] },
        };
        var (body, codes) = Edited(m);
        Assert.Equal(type, body.ContentType.MimeType);
        List<TextPart> texts = new MimeMessage { Body = body }.BodyParts.OfType<TextPart>().ToList();
        Assert.All(texts, t => Assert.Contains(edit == "file" ? "Old words" : "New words", t.Text));
        Assert.Equal(edit == "html" ? 2 : 1, texts.Count);
        if (edit != "file") Assert.DoesNotContain("Old words", body.ToString());
        Assert.Equal("", codes);
    }

    [Fact]
    public void RealIdThatLooksGeneratedSurvives()
    {
        const string id = "image1" + BodyLayout.GeneratedId;
        var stored = Stored(Map(Multi("mixed", Plain + "First", Image + $"Content-ID: <{id}>\n\niVBORw0KGgo=", Html + "Last")));
        using var result = new MimeReconstructor().Reconstruct(stored);
        Assert.Contains(result.BodyParts, part => part.ContentId == id);
    }

    [Theory]                        // Found by the fuzzer: it came back as an attachment, and no program showed it in the text
    [InlineData("Content-Disposition: inline\n", "inline")]
    [InlineData("Content-Disposition: inline; filename=a.png\n", "inline")]
    [InlineData("", null)]
    public void PictureWithoutId_ComesBackAsItWas(string disposition, string? expected)
    {
        MailMessage mail = Map(Multi("mixed", Html + "First", "Content-Type: image/png\nContent-Transfer-Encoding: base64\n" + disposition + "\niVBORw0KGgo=", Plain + "Last"));
        Assert.True(Assert.Single(mail.Attachments).IsInline);
        using var result = new MimeReconstructor().Reconstruct(Stored(mail));
        MimeEntity picture = Assert.Single(result.BodyParts, p => p.ContentType.IsMimeType("image", "png"));
        Assert.Equal(expected, picture.ContentDisposition?.Disposition);
        Assert.Null(picture.ContentId);
    }

    [Theory]
    [InlineData("bytes")]
    [InlineData("id")]
    [InlineData("location")]
    [InlineData("type")]
    [InlineData("charset")]
    [InlineData("inline")]
    public void ReplacementWithSameNameDoesNotInheritOldLayout(string change)
    {
        var stored = Stored(Map(Multi("mixed", Plain + "First", Image + "\niVBORw0KGgo=", Html + "Last")));
        var file = Assert.Single(stored.Attachments);
        var edited = change switch
        {
            "bytes" => file with { OpenRead = () => new MemoryStream([1,2,3]) },
            "id" => file with { ContentId = "new@example.com" },
            "location" => file with { ContentLocation = "new.png" },
            "charset" => file with { Charset = "utf-8" },
            "inline" => file with { IsInline = !file.IsInline },
            _ => file with { ContentType = "image/jpeg" }
        };
        using var result = new MimeReconstructor().Reconstruct(stored with { Attachments = [edited] });
        Assert.Contains(result.BodyParts, part => part.ContentId == edited.ContentId);
        Assert.Contains("cid:", result.HtmlBody);
    }

    private static string Shape(MimeEntity? e) => e switch
    {
        Multipart m => $"{m.ContentType.MediaSubtype}({string.Join(",", m.Select(Shape))})",
        TextPart t when !t.IsAttachment && t.FileName is null => $"{t.ContentType.MediaSubtype}:{LineEnds.TextOf(t).TrimEnd()}[{t.ContentDisposition?.Disposition}]",
        MimePart p => $"{p.ContentType.MediaSubtype}[{p.ContentDisposition?.Disposition},{p.FileName}]",
        _ => "message",
    };

    public static TheoryData<string> Mails() => new()
    {
        Multi("mixed", Plain + "First", Plain + "Second"),
        Multi("mixed", Plain + "Before <", Html + "<p>Middle</p>", Plain + "After"),
        Multi("mixed", Plain + "Above", Image + "\niVBORw0KGgo=", Html + "<p>Below</p>"),
        Multi("mixed", Plain + "Above", Image + "\niVBORw0KGgo=", Plain + "Below"),
        Multi("alternative", Plain + "Text", Multi("alternative", "Content-Type: text/enriched\n\n<bold>Rich</bold>", Html + "<p>Text</p>")),
        Multi("alternative", Plain + "Text", Multi("related", Html + "<img src=\"cid:p@example.com\">", Image + "Content-ID: <p@example.com>\n\niVBORw0KGgo=")),
        Multi("related", Multi("alternative", Plain + "Text", Html + "<img src=\"cid:p@example.com\">"), Image + "Content-ID: <p@example.com>\n\niVBORw0KGgo="),
        Multi("alternative", Plain + "All", Multi("mixed", Html + "<p>One</p>", Plain + "List footer")),
        Multi("mixed", Plain + "Only one"),
        Multi("mixed", Image + "\niVBORw0KGgo=", Plain + "File first"),
        Plain + "Simple",
        "Content-Disposition: inline\n" + Plain + "Marked inline",
        Multi("mixed", Plain + "x", Image + "Content-Disposition: attachment; filename=a.png\n\niVBORw0KGgo="),
        Multi("mixed", Plain + "x", Image + "Content-Disposition: inline; filename=a.png\n\niVBORw0KGgo="),
        Multi("mixed", Plain + "x", "Content-Type: application/pdf; name=a.pdf\n\nx"),
        Multi("mixed", Plain + "x", "Content-Type: application/pdf\nContent-Disposition: attachment\n\nx"),
        Multi("related", Html + "<img src=\"cid:p@example.com\">", Image + "Content-Disposition: attachment; filename=a.png\nContent-ID: <p@example.com>\n\niVBORw0KGgo="),
    };

    [Theory]
    [MemberData(nameof(Mails))]
    public void PartsComeBackAsTheyWere(string mail)
    {
        using MimeMessage original = Load(mail);
        var warnings = new List<string>();
        MimeMessage back = new MimeReconstructor(warnings.Add).Reconstruct(Stored(Map(mail)));
        Assert.Equal(Shape(original.Body), Shape(back.Body));
        Assert.Empty(warnings);
        Assert.DoesNotContain(back.BodyParts, p => p.ContentId is { } id && !mail.Contains(id));
    }

    [Theory]
    [InlineData("related")]
    [InlineData("related; type=\"text/html\"")]
    public void TypeOfARelatedGroup_IsNotInvented(string subtype)
    {
        string mail = Multi("related", Html + "<img src=\"cid:p@example.com\">", Image + "Content-ID: <p@example.com>\n\niVBORw0KGgo=").Replace("multipart/related", "multipart/" + subtype);
        using MimeMessage original = Load(mail);
        MimeEntity? back = new MimeReconstructor().Reconstruct(Stored(Map(mail))).Body;
        Assert.NotNull(original.Body); Assert.NotNull(back);
        Assert.Equal(original.Body.ContentType.Parameters["type"], back.ContentType.Parameters["type"]);
    }

    // The signature needs the original bytes, so a rebuilt mail must not claim to be signed.
    [Fact]
    public void SignedPartInAList_StaysSigned()
    {
        string mail = Multi("mixed", Multi("signed", Plain + "Signed text", "Content-Type: application/pgp-signature; name=s.asc\n\nx"), Plain + "Footer");
        MailMessage m = Map(mail);
        Assert.Equal("Signed text\r\nFooter", m.TextBody);
        Assert.Equal("mixed(signed(plain:Signed text[],pgp-signature[,s.asc]),plain:Footer[])", Shape(new MimeReconstructor().Reconstruct(Stored(m)).Body));
    }

    [Fact]
    public void EditedText_WinsOverTheStoredLayout()
    {
        PstMailMessage m = Stored(Map(Multi("mixed", Plain + "First", Plain + "Second"))) with { PlainBody = "Edited" };
        var warnings = new List<string>();
        Assert.Equal("plain:Edited[]", Shape(new MimeReconstructor(warnings.Add).Reconstruct(m).Body));
        Assert.Empty(warnings);
    }

    [Fact]
    public void EditedText_DropsAnOldAlternative_AndSaysSo()
    {
        PstMailMessage m = Stored(Map(Multi("alternative", Plain + "Text", "Content-Type: text/enriched\n\nRich", Html + "<p>Text</p>"))) with { PlainBody = "Edited" };
        var warnings = new List<string>();
        Assert.Equal("alternative(plain:Edited[],html:<p>Text</p>[])", Shape(new MimeReconstructor(warnings.Add).Reconstruct(m).Body));
        Assert.Single(warnings);
    }

    [Fact]
    public void RemovedAttachment_IsNotRestored()
    {
        PstMailMessage m = Stored(Map(Multi("mixed", Image + "\niVBORw0KGgo=", Plain + "Text"))) with { Attachments = [] };
        Assert.Equal("plain:Text[]", Shape(new MimeReconstructor().Reconstruct(m).Body));
    }

    private const string Pdf = "Content-Type: application/pdf; name=\"a.pdf\"\nContent-Description: The offer\nContent-Disposition: attachment; filename=\"a.pdf\"; size=3\n\nPDF";
    private const string Flowed = "Content-Type: text/plain; charset=utf-8; format=flowed\nContent-Language: en-US\n\n";
    private const string Picture = Image + "Content-ID: <p@example.com>\nContent-Disposition: inline\n\niVBORw0KGgo=";
    private const string Shows = Html + "<img src=\"cid:p@example.com\">";

    /// <summary>What the note says about a part counts until that part is edited, whatever else is.</summary>
    [Theory]
    [InlineData("mixed", Flowed + "Text", Pdf, "text", "mixed(plain:Edited[],pdf[attachment,a.pdf])", "stored-value-unverified")]
    [InlineData("mixed", Plain + "Text", Pdf, "text", "mixed(plain:Edited[],pdf[attachment,a.pdf])", "")]
    [InlineData("mixed", Flowed + "Text", Pdf, "add", "mixed(plain:Text[],pdf[attachment,a.pdf],octet-stream[attachment,new.bin])", "")]
    [InlineData("mixed", Plain + "Text", "Content-Type: message/rfc822-headers\n\nSubject: x", "text", "mixed(plain:Edited[],rfc822-headers[,])", "")]
    [InlineData("report", Plain + "Text", "Content-Type: message/delivery-status\n\nStatus: 5.0.0", "add", "report(plain:Text[],delivery-status[,],octet-stream[attachment,new.bin])", "")]
    [InlineData("report", Plain + "Text", "Content-Type: message/delivery-status\n\nStatus: 5.0.0", "text", "report(plain:Edited[],delivery-status[,])", "")]
    [InlineData("alternative", Plain + "Text", "Content-Type: text/enriched\n\nRich", "add", "mixed(alternative(plain:Text[],enriched:Rich[]),octet-stream[attachment,new.bin])", "")]
    [InlineData("alternative", Plain + "Text", "Content-Type: text/enriched\n\nRich", "text", "plain:Edited[]", "alternative-omitted")]
    [InlineData("mixed", Plain + "One", Plain + "Two", "add", "mixed(plain:One[],plain:Two[],octet-stream[attachment,new.bin])", "")]
    [InlineData("mixed", Plain + "One", Picture, "html", "mixed(alternative(plain:Edited[],html:<p>Edited</p>[]),png[inline,])", "")]
    [InlineData("related", Shows, Picture, "remove", "html:<img src=\"cid:p@example.com\">[]", "")]
    [InlineData("mixed", Plain + "One", Pdf, "remove", "plain:One[]", "")]
    [InlineData("mixed", Plain + "One", Pdf, "swap", "mixed(plain:One[],octet-stream[attachment,new.bin])", "stored-value-unverified")]
    [InlineData("mixed", Pdf, Plain + "One", "first", "mixed(pdf[attachment,a.pdf],plain:One[],octet-stream[attachment,new.bin])", "")]
    public void Edit_TakesOnlyTheWordOfWhatWasEdited(string group, string one, string two, string edit, string wanted, string code)
    {
        PstMailMessage m = Stored(Map(Multi(group, one, two)));
        Assert.NotNull(m.Layout);
        var added = new PstAttachment("new.bin", "application/octet-stream", null, false, () => new MemoryStream([1]), null);
        m = edit switch
        {
            "text" => m with { PlainBody = "Edited" },
            "html" => m with { PlainBody = "Edited", HtmlBody = Encoding.UTF8.GetBytes("<p>Edited</p>") },
            "add" => m with { Attachments = [.. m.Attachments, added] },
            "first" => m with { Attachments = [added, .. m.Attachments] },
            "remove" => m with { Attachments = [] },
            _ => m with { Attachments = [added] },
        };
        var codes = new List<string>();
        MimeEntity? back = new MimeReconstructor(ExportIssues.Sink<string>((_, c, _) => codes.Add(c))).Reconstruct(m).Body;
        Assert.Equal(wanted, Shape(back));
        Assert.Equal(code, string.Join(",", codes));
        foreach (MimePart file in back is Multipart ? ((Multipart)back).OfType<MimePart>().Where(p => p.FileName == "a.pdf") : [])
        {
            Assert.Equal("The offer", file.ContentDescription);
            Assert.Equal(3, file.ContentDisposition?.Size);
        }
    }

    private static (MimeEntity Body, string Codes) Edited(PstMailMessage m)
    {
        var codes = new List<string>();
        MimeEntity? body = new MimeReconstructor(ExportIssues.Sink<string>((_, c, _) => codes.Add(c))).Reconstruct(m).Body;
        Assert.NotNull(body);
        return (body, string.Join(",", codes));
    }

    /// <summary>What the note says about a file that is another one now is given up, and the report says so. A file that was only removed takes nothing with it.</summary>
    [Theory]
    [InlineData("rename", "stored-value-unverified")]
    [InlineData("replace", "stored-value-unverified")]
    [InlineData("remove", "")]
    public void FileThatIsAnotherNow_IsReported(string edit, string code)
    {
        PstMailMessage m = Stored(Map(Multi("mixed", Plain + "One", Pdf)));
        m = edit switch
        {
            "rename" => m with { Attachments = [m.Attachments[0] with { FileName = "b.pdf" }] },
            "replace" => m with { Attachments = [m.Attachments[0] with { OpenRead = () => new MemoryStream([1]) }] },
            _ => m with { Attachments = [] },
        };
        Assert.Equal(code, Edited(m).Codes);
    }

    [Fact]
    public void PictureThatLeavesTheText_KeepsItsDescription()
    {
        PstMailMessage m = Stored(Map(Multi("related", Shows, Image + "Content-ID: <p@example.com>\nContent-Description: A cat\n\niVBORw0KGgo=")));
        var (body, codes) = Edited(m with { HtmlBody = Encoding.UTF8.GetBytes("<p>Edited</p>"), Attachments = [m.Attachments[0] with { IsInline = false }] });
        Assert.Equal("mixed(html:<p>Edited</p>[],png[attachment,])", Shape(body));
        Assert.Equal("A cat", ((MimePart)((Multipart)body)[1]).ContentDescription);
        Assert.Equal("", codes);
    }

    /// <summary>The joined HTML shows the picture, so the texts lose their places with it, and what they said about themselves.</summary>
    [Fact]
    public void TextThatLosesItsPlaceToAnEditedFile_IsReported()
    {
        PstMailMessage m = Stored(Map(Multi("mixed", Flowed + "One", Image + "\niVBORw0KGgo=", Html + "<p>Two</p>")));
        var (body, codes) = Edited(m with { Attachments = [m.Attachments[0] with { OpenRead = () => new MemoryStream([1]) }] });
        Assert.DoesNotContain("en-US", body.ToString());
        Assert.Equal("stored-value-unverified", codes);
    }

    /// <summary>An ID that the converter made up belongs into the mail only when the text shows the picture by it.</summary>
    [Theory]
    [InlineData("<p>Edited</p>", false)]
    [InlineData("<p>Edited</p><img src=\"cid:image1@generated.continumail\">", true)]
    public void MadeUpId_IsOnlyWrittenWhenTheTextNeedsIt(string html, bool written)
    {
        PstMailMessage m = Stored(Map(Multi("mixed", Plain + "One", Image + "\niVBORw0KGgo=", Html + "<p>Two</p>")));
        Assert.Equal(written, Edited(m with { HtmlBody = Encoding.UTF8.GetBytes(html) }).Body.ToString().Contains("generated.continumail>"));
    }

    [Theory]
    [InlineData("report", "Content-Type: message/delivery-status\n\nStatus: 5.0.0", "", "report(plain:[],delivery-status[,])")]
    [InlineData("mixed", Pdf, "", "mixed(plain:[],pdf[attachment,a.pdf])")]
    [InlineData("mixed", Pdf, " ", "mixed(plain:[],pdf[attachment,a.pdf])")]      // not beside an empty HTML that the PST does not have
    public void EmptiedText_StaysTheTextOfTheMail(string group, string file, string text, string wanted) =>
        Assert.Equal(wanted, Shape(Edited(Stored(Map(Multi(group, Plain + "One", file))) with { PlainBody = text }).Body));

    /// <summary>The note cannot place HTML that nobody can read, but its bytes are in the mail.</summary>
    [Fact]
    public void HtmlThatCannotBeRead_IsNotLeftOut()
    {
        PstMailMessage m = Stored(Map(Multi("mixed", Html + "<p>One</p>", Pdf))) with { HtmlBody = [.. "<p>Edited "u8, 0xFF, 0xE6, .. "</p>"u8], InternetCodepage = 65001 };
        MimeEntity body = Edited(m).Body;
        Assert.Contains(body is Multipart all ? all.OfType<TextPart>() : [], t => t.IsHtml);
    }

    /// <summary>Outlook shows this text itself, so another one in its place is no lost version. Its language is lost.</summary>
    [Theory]
    [InlineData("", "")]
    [InlineData("Content-Language: da\n", "stored-value-unverified")]
    public void OtherKindOfText_ThatIsEdited_IsReportedWhenItSaidMore(string more, string code) =>
        Assert.Equal(code, Edited(Stored(Map(Multi("mixed", $"Content-Type: text/markdown\n{more}\nRich", Pdf))) with { PlainBody = "Edited" }).Codes);

    /// <summary>Two files that are the same but for their descriptions. Nothing in the PST says which of them the user removed.</summary>
    [Fact]
    public void OneOfTwoEqualFiles_WhenRemoved_IsReported()
    {
        PstMailMessage m = Stored(Map(Multi("mixed", Plain + "One", Pdf, Pdf.Replace("The offer", "The old offer"))));
        Assert.Equal("stored-value-unverified", Edited(m with { Attachments = [m.Attachments[1]] }).Codes);
    }

    /// <summary>The text of a group was edited, so nothing of the group is left.</summary>
    [Fact]
    public void GroupWithoutItsText_IsReported()
    {
        PstMailMessage m = Stored(Map(Multi("mixed", Plain + "One", Pdf, Multi("alternative", Plain + "Two").Replace("Content-Type: multipart", "Content-Description: The end\nContent-Type: multipart"))));
        Assert.Equal("stored-value-unverified", Edited(m with { PlainBody = "Edited" }).Codes);
    }

    /// <summary>A part that is the whole mail now has its fields among those of the mail. There they would say something about the mail.</summary>
    [Fact]
    public void PartThatBecomesTheMail_AddsNoFieldToTheMail()
    {
        PstMailMessage m = Stored(Map(Multi("mixed", "Content-Type: text/plain; charset=utf-8\nContent-Language: da\nReply-To: b@example.org\nX-Part: 1\n\nOne", Pdf))) with { Attachments = [] };
        var codes = new List<string>();
        MimeMessage mail = new MimeReconstructor(ExportIssues.Sink<string>((_, c, _) => codes.Add(c))).Reconstruct(m);
        Assert.Empty(mail.ReplyTo);
        Assert.DoesNotContain("X-Part", mail.ToString());
        Assert.Contains("Content-Language: da", mail.ToString());
        Assert.Equal(["stored-value-unverified"], codes);
    }

    private const string Status = "Content-Type: message/delivery-status\n\nStatus: 5.0.0", Markdown = "Content-Type: text/markdown\n\n";
    private static readonly string Signed = Multi("signed; protocol=\"application/pgp-signature\"; micalg=pgp-sha256", Multi("mixed", Plain + "Signed", Pdf), "Content-Type: application/pgp-signature; name=s.asc\n\nSIG");
    private static readonly string TwoPdfs = Multi("mixed", Plain + "One", Pdf, Pdf);

    /// <summary>Each row failed to fail when a fault was put into <see cref="EditedLayout"/>.</summary>
    public static TheoryData<string, string, string, string> Edits() => new()
    {
        { TwoPdfs, "text", "mixed(plain:Edited[],pdf[attachment,a.pdf],pdf[attachment,a.pdf])", "" },
        { Multi("mixed", Plain + "One", Multi("related", Shows, Picture)), "html", "related(alternative(plain:Edited[],html:<p>Edited</p>[]),png[inline,])", "" },
        { Multi("mixed", Plain + "One", Image + "\niVBORw0KGgo=", Html + "<p>Two</p>"), "picture", "alternative(plain:One\r\nTwo[],related(html:<div>One</div><img src=\"cid:image1@generated.continumail\"><p>Two</p>[],png[inline,],png[inline,new.png]))", "" },
        { Multi("mixed", Markdown + "One", Pdf, Markdown + "Two"), "text", "mixed(plain:Edited[],pdf[attachment,a.pdf])", "" },
        { Multi("mixed", Plain + "One", Image + "\niVBORw0KGgo="), "hide", "mixed(plain:One[],png[inline,])", "" },
        { Multi("mixed", Html + "One", Pdf), "picture", "mixed(related(html:One[],png[inline,new.png]),pdf[attachment,a.pdf])", "" },
        { Multi("report", Pdf, Status, "Content-Type: text/rfc822-headers\n\nSubject: x"), "first", "mixed(delivery-status[,],rfc822-headers[,])", "" },
        { Multi("mixed", Signed, Plain + "After"), "add", "mixed(signed(mixed(plain:Signed[],pdf[attachment,a.pdf]),pgp-signature[,s.asc]),plain:After[],octet-stream[attachment,new.bin])", "" },
        { Multi("mixed", Signed, Pdf), "text", "mixed(plain:Edited[],pdf[attachment,a.pdf],pdf[attachment,a.pdf],pgp-signature[attachment,s.asc])", "stored-value-unverified" },
        { Multi("mixed", Signed, Plain + "After"), "replace", "mixed(plain:Signed\r\nAfter[],octet-stream[attachment,new.bin],pgp-signature[attachment,s.asc])", "stored-value-unverified" },
        { Multi("report", Plain.Replace("plain", "plain; name=n.txt") + "One", Status), "html", "report(alternative(plain:Edited[],html:<p>Edited</p>[]),delivery-status[,])", "stored-value-unverified" },
        { Multi("mixed", Pdf, Pdf), "text", "mixed(plain:Edited[],pdf[attachment,a.pdf],pdf[attachment,a.pdf])", "" },
        { Multi("mixed", Pdf.Replace("a.pdf", "b.pdf"), Signed), "first", "mixed(plain:Signed[],pdf[attachment,a.pdf],pgp-signature[attachment,s.asc])", "stored-value-unverified,stored-value-unverified" },
    };

    [Theory, MemberData(nameof(Edits))]
    public void Edit_LeavesEachTextAndFileOnce(string mail, string edit, string wanted, string code)
    {
        PstMailMessage m = Stored(Map(mail));
        PstAttachment Added(bool picture) => new(picture ? "new.png" : "new.bin", picture ? "image/png" : "application/octet-stream", picture ? "new@example.com" : null, picture, () => new MemoryStream([1]), null);
        m = edit switch
        {
            "text" => m with { PlainBody = "Edited" },
            "html" => m with { PlainBody = "Edited", HtmlBody = Encoding.UTF8.GetBytes("<p>Edited</p>") },
            "picture" => m with { Attachments = [.. m.Attachments, Added(true)] },
            "hide" => m with { Attachments = [m.Attachments[0] with { IsInline = true }] },
            "first" => m with { Attachments = [.. m.Attachments.Skip(1)] },
            "add" => m with { Attachments = [.. m.Attachments, Added(false)] },
            _ => m with { Attachments = [Added(false), .. m.Attachments.Skip(1)] },
        };
        var (body, codes) = Edited(m);
        Assert.Equal(wanted, Shape(body));
        Assert.Equal(code, codes);
    }

    /// <summary>It named the text that was edited.</summary>
    [Fact]
    public void NameOfAnEditedText_IsNotTheStartOfItsGroup()
    {
        PstMailMessage m = Stored(Map(Multi("related; start=\"<t@example.com>\"", Shows.Replace("\n\n", "\nContent-ID: <t@example.com>\n\n"), Picture)));
        Assert.DoesNotContain("t@example.com", Edited(m with { HtmlBody = Encoding.UTF8.GetBytes("<p>Edited</p>") }).Body.ToString());
    }

    /// <summary>What a group says about itself is no less than what a part says.</summary>
    [Fact]
    public void GroupThatIsNotNeededAnyMore_IsReported()
    {
        PstMailMessage m = Stored(Map(Multi("mixed", Multi("mixed", Plain + "One", Pdf).Replace("Content-Type: multipart", "Content-Description: The pair\nContent-Type: multipart"), Pdf.Replace("a.pdf", "b.pdf"))));
        Assert.Equal("stored-value-unverified", Edited(m with { Attachments = [m.Attachments[1]] }).Codes);
    }

    /// <summary>Thunderbird shows nothing at all of an encrypted part inside of an ordinary mail, not even that it is there.</summary>
    [Theory]
    [InlineData(true, "mixed(plain:[],pgp-encrypted[attachment,attachment-1],octet-stream[attachment,e.asc],octet-stream[attachment,new.bin])")]
    [InlineData(false, "mixed(plain:Edited[],pgp-encrypted[attachment,attachment-1],octet-stream[attachment,e.asc])")]
    public void EncryptedMail_ShowsItsFilesAfterAnEdit(bool file, string wanted)
    {
        PstMailMessage m = Stored(Map(Multi("encrypted; protocol=\"application/pgp-encrypted\"", "Content-Type: application/pgp-encrypted\n\nVersion: 1", "Content-Type: application/octet-stream; name=e.asc\nContent-Disposition: inline; filename=e.asc\n\n-----BEGIN PGP MESSAGE-----")));
        var codes = new List<string>();
        m = file ? m with { Attachments = [.. m.Attachments, new PstAttachment("new.bin", "application/octet-stream", null, false, () => new MemoryStream([1]), null)] } : m with { PlainBody = "Edited" };
        Assert.Equal(wanted, Shape(new MimeReconstructor(ExportIssues.Sink<string>((_, c, _) => codes.Add(c))).Reconstruct(m).Body));
        Assert.Equal(["stored-value-unverified"], codes);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("4;{0};mixed(t0+9999,h)")]
    [InlineData("4;{0};mixed(7)")]
    [InlineData("4;{0};mixed(((((")]
    [InlineData("4;{0};mixed(t)trailing")]
    [InlineData("4;{0};mixed(r99999999999)")]
    public void DamagedLayout_IsIgnored(string layout)
    {
        PstMailMessage m = Stored(Map(Plain + "Text"));
        Assert.Equal("plain:Text[]", Shape(new MimeReconstructor().Reconstruct(m with { Layout = layout.StartsWith("4;") ? BodyLayout.Note(m.PlainBody, null, [], layout[6..]) : layout }).Body));
    }
}
