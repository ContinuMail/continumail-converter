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
        MailMessage m = Map(Multi("mixed", Plain + "Above", Image + "\nAAAA", Html + "<p>Below</p>"));
        MailAttachment image = Assert.Single(m.Attachments);
        Assert.False(string.IsNullOrEmpty(image.ContentId));
        Assert.True(image.IsInline);
        Assert.Equal($"<div>Above</div><img src=\"cid:{image.ContentId}\"><p>Below</p>", m.HtmlBody);
    }

    [Fact]
    public void ImageBetweenPlainTexts_StaysAnOrdinaryFile()
    {
        MailMessage m = Map(Multi("mixed", Plain + "Above", Image + "\nAAAA", Plain + "Below"));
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
        { Multi("related; type=\"text/html\"", "Content-Type: text/html; name=\"a.html\"\n\n<p>Hi</p>", Image + "Content-ID: <p@example.com>\n\nAAAA"), null, "<p>Hi</p>" },
        { Multi("mixed", "Content-Type: text/html; name=\"a.html\"\n\n<p>Hi</p>", Image + "Content-Disposition: attachment; filename=\"p.png\"\n\nAAAA"), null, "<p>Hi</p>" },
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
        Assert.Contains(original.BodyParts.OfType<TextPart>().First().FileName, m.Layout);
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
        MailMessage m = Map(Multi("related", Image + "\nAAAA", Multi("alternative", Plain + "Hi", Html + "<p>Hi</p>")));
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
                    if (kind == 5) { shape = "img"; return Image + "\nAAAA"; }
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
            Html + "<img src=\"cid:used@example.com\"><img src='cid:a%2Bb@example.com'><img src=\"logo.png\">", Image + header + "\nAAAA"));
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
            { ContentLocation = a.ContentLocation }).ToList()) { Layout = m.Layout };

    private static string Shape(MimeEntity? e) => e switch
    {
        Multipart m => $"{m.ContentType.MediaSubtype}({string.Join(",", m.Select(Shape))})",
        TextPart t when !t.IsAttachment && t.FileName is null => $"{t.ContentType.MediaSubtype}:{t.Text.TrimEnd()}[{t.ContentDisposition?.Disposition}]",
        MimePart p => $"{p.ContentType.MediaSubtype}[{p.ContentDisposition?.Disposition},{p.FileName}]",
        _ => "message",
    };

    public static TheoryData<string> Mails() => new()
    {
        Multi("mixed", Plain + "First", Plain + "Second"),
        Multi("mixed", Plain + "Before <", Html + "<p>Middle</p>", Plain + "After"),
        Multi("mixed", Plain + "Above", Image + "\nAAAA", Html + "<p>Below</p>"),
        Multi("mixed", Plain + "Above", Image + "\nAAAA", Plain + "Below"),
        Multi("alternative", Plain + "Text", Multi("alternative", "Content-Type: text/enriched\n\n<bold>Rich</bold>", Html + "<p>Text</p>")),
        Multi("alternative", Plain + "Text", Multi("related", Html + "<img src=\"cid:p@example.com\">", Image + "Content-ID: <p@example.com>\n\nAAAA")),
        Multi("related", Multi("alternative", Plain + "Text", Html + "<img src=\"cid:p@example.com\">"), Image + "Content-ID: <p@example.com>\n\nAAAA"),
        Multi("alternative", Plain + "All", Multi("mixed", Html + "<p>One</p>", Plain + "List footer")),
        Multi("mixed", Plain + "Only one"),
        Multi("mixed", Image + "\nAAAA", Plain + "File first"),
        Plain + "Simple",
        "Content-Disposition: inline\n" + Plain + "Marked inline",
        Multi("mixed", Plain + "x", Image + "Content-Disposition: attachment; filename=a.png\n\nAAAA"),
        Multi("mixed", Plain + "x", Image + "Content-Disposition: inline; filename=a.png\n\nAAAA"),
        Multi("mixed", Plain + "x", "Content-Type: application/pdf; name=a.pdf\n\nx"),
        Multi("mixed", Plain + "x", "Content-Type: application/pdf\nContent-Disposition: attachment\n\nx"),
        Multi("related", Html + "<img src=\"cid:p@example.com\">", Image + "Content-Disposition: attachment; filename=a.png\nContent-ID: <p@example.com>\n\nAAAA"),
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
        string mail = Multi("related", Html + "<img src=\"cid:p@example.com\">", Image + "Content-ID: <p@example.com>\n\nAAAA").Replace("multipart/related", "multipart/" + subtype);
        using MimeMessage original = Load(mail);
        Assert.Equal(original.Body.ContentType.Parameters["type"], new MimeReconstructor().Reconstruct(Stored(Map(mail))).Body.ContentType.Parameters["type"]);
    }

    // The signature needs the original bytes, so a rebuilt mail must not claim to be signed.
    [Fact]
    public void SignedPartInAList_KeepsItsPlace_ButIsNotCalledSigned()
    {
        string mail = Multi("mixed", Multi("signed", Plain + "Signed text", "Content-Type: application/pgp-signature; name=s.asc\n\nx"), Plain + "Footer");
        MailMessage m = Map(mail);
        Assert.Equal("Signed text\r\nFooter", m.TextBody);
        Assert.Equal("mixed(mixed(plain:Signed text[],pgp-signature[,s.asc]),plain:Footer[])", Shape(new MimeReconstructor().Reconstruct(Stored(m)).Body));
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
        PstMailMessage m = Stored(Map(Multi("mixed", Image + "\nAAAA", Plain + "Text"))) with { Attachments = [] };
        Assert.Equal("plain:Text[]", Shape(new MimeReconstructor().Reconstruct(m).Body));
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("1;{0};mixed(t0+9999,h)")]
    [InlineData("1;{0};mixed(7)")]
    [InlineData("1;{0};mixed(((((")]
    [InlineData("1;{0};mixed(t)trailing")]
    [InlineData("1;{0};mixed(r99999999999)")]
    public void DamagedLayout_IsIgnored(string layout)
    {
        PstMailMessage m = Stored(Map(Plain + "Text"));
        string digest = Mail2Pst.Core.Models.BodyLayout.Digest(m.PlainBody, null, []);
        Assert.Equal("plain:Text[]", Shape(new MimeReconstructor().Reconstruct(m with { Layout = string.Format(layout, digest) }).Body));
    }
}
