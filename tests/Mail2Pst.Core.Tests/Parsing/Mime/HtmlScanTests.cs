// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing.Mime;
using MimeKit;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing.Mime;

public class HtmlScanTests
{
    [Theory]
    [InlineData("<img src=\"cid:a@x\">")]
    [InlineData("<IMG alt='>' SRC = cid:a@x>")]
    [InlineData("<img src=\"cid&#58;a&#64;x\">")]
    [InlineData("<body background='cid:a@x'>")]
    [InlineData("<style>p{color:red} .gone{display:none}</style><div class='here'><img src='cid:a@x'></div>")]
    [InlineData("<div style='display:none'>x</div><img src='cid:a@x'>")]
    [InlineData("<div hidden><p>x</div><b><img src='cid:a@x'>")]
    [InlineData("<td style='font-size:0;line-height:0'><img src='cid:a@x'></td>")]
    [InlineData("<!--[if gte vml 1]><v:shape></v:shape><![endif]--><![if !vml]><img src='cid:a@x'><![endif]>")]
    [InlineData("<!--[if !mso]><!--><p>x</p><!--<![endif]--><img src='cid:a@x'>")]
    [InlineData("<style>@media (max-width:9px){.wide{display:none}}</style><img class=wide src='cid:a@x'>")]
    [InlineData("<script>'<img src=1>'</script><!-- > --><img src='cid:a@x'>")]
    [InlineData("<p style='display:none'>x<p><img src='cid:a@x'>")]
    [InlineData("<table><tr><td hidden>x<td><img src='cid:a@x'></table>")]
    [InlineData("<!--[if !mso]><p>x</p><![endif]--><img src='cid:a@x'>")]
    [InlineData("<!--[if !mso]><!--><p>x</p><!-- <![endif]--><img src='cid:a@x'>")]
    [InlineData("<style>.mobile img{display:none} img[width=\"1\"]{display:none}</style><img width=9 src='cid:a@x'>")]
    [InlineData("<p style='opacity:0.5'><img src='cid:a@x'>")]
    public void ShownPicture_IsFound(string html) => Assert.Equal("cid:a@x", Assert.Single(new HtmlScan(html).Pictures));

    [Theory]
    [InlineData("<a href='cid:a@x'>open</a>")]
    [InlineData("<!-- <img src='cid:a@x'> -->")]
    [InlineData("<script>var s = \"<img src='cid:a@x'>\"</script>")]
    [InlineData("<script><!-- <script></script><img src='cid:a@x'> --></script>")]
    [InlineData("<img alt=\"<img src='cid:a@x'>\">")]
    [InlineData("<title><img src='cid:a@x'></title>")]
    [InlineData("<textarea><img src='cid:a@x'></textarea>")]
    [InlineData("<template><img src='cid:a@x'></template>")]
    [InlineData("<noscript><img src='cid:a@x'></noscript>")]
    [InlineData("<input type=hidden value='cid:a@x'>cid:a@x")]
    [InlineData("<img srcset='cid:a@x 2x'>")]
    [InlineData("<style>p{background:url(cid:a@x)}</style>")]
    [InlineData("<object data='cid:a@x'></object><iframe src='cid:a@x'></iframe><embed src='cid:a@x'>")]
    [InlineData("<img src='cid:a@x' style='display : none'>")]
    [InlineData("<img src='cid:a@x' width=0 height=0>")]
    [InlineData("<div style='color:red; visibility:hidden'><b></b><p><img src='cid:a@x'></p></div>")]
    [InlineData("<div style='max-height:0px;overflow:hidden'><img src='cid:a@x'></div>")]
    [InlineData("<b><div hidden></b><img src='cid:a@x'></div>")]
    [InlineData("<style>/* } */ td .gone, #x { color: red; display: none !important }</style><p id=x><img src='cid:a@x'></p><p class='a gone'><img src='cid:a@x'></p>")]
    [InlineData("<!--[if !mso]><!--><img src='cid:a@x'><!--<![endif]-->")]
    [InlineData("<!--[if mso]><img src='cid:a@x'><![endif]-->")]
    [InlineData("<img src='cid:a@x")]
    [InlineData("<p style='opacity:0'><img src='cid:a@x'></p><p style='opacity: 0.0;x:y'><img src='cid:a@x'></p><p style='opacity:.00 !important'><img src='cid:a@x'></p>")]
    [InlineData("<style>img{display:none}</style><img src='cid:a@x'>")]
    public void AnythingElse_IsNoPicture(string html) => Assert.DoesNotContain("cid:a@x", new HtmlScan(html).Pictures);

    [Theory]
    [InlineData("<p>a</p>", null)]
    [InlineData("<html><body><div><table><tr><td><b>a", null)]      // hides nothing
    [InlineData("a < b", null)]
    [InlineData("a <", null)]
    [InlineData("<select></select><template></template><div hidden></div>", null)]
    [InlineData("<plaintext>a", null)]                                // nothing can end it, and nothing is hidden
    [InlineData("<!-- a", "-->")]
    [InlineData("<!-- a --!> <!-->", null)]
    [InlineData("<style>a", "</style>")]
    [InlineData("<style", "></style>")]
    [InlineData("<title>a</titles>", "</title>")]
    [InlineData("<noframes>a", "</noframes>")]
    [InlineData("<script><!--<script></script>", "--></script>")]
    [InlineData("<select><option>x", "</option></select>")]
    [InlineData("<template><p>", "</p></template>")]
    [InlineData("<div><div style='display:none'><i>", "</i></div>")]
    [InlineData("<div style=\"font-size:0px\">", "</div>")]
    [InlineData("<a href=\"http://example.com", "\">")]
    [InlineData("<a href='http://example.com", "'>")]
    [InlineData("<a href=http://example.com", ">")]
    [InlineData("<a href", ">")]
    [InlineData("<a", ">")]
    [InlineData("</a", ">")]
    [InlineData("</", ">")]
    [InlineData("<!doc", ">")]
    [InlineData("<div style=\"display:none", "\"></div>")]
    [InlineData("<svg><g>", "</g></svg>")]
    [InlineData("<style>.x div{display:none}</style><div>", "</div>")]     // perhaps hidden
    [InlineData("<!--[if !mso]><!-->a", "<!--<![endif]-->")]
    public void WhatHidesTheRest_IsClosed(string html, string? closing) => Assert.Equal(closing, new HtmlScan(html).Closing);

    /// <summary>A stranger can write any of these.</summary>
    [Theory]
    [InlineData("<div>"), InlineData("<script"), InlineData("<script><!--<script>"), InlineData("<style>{"), InlineData("</p>"), InlineData("<p><b>"), InlineData("<!--"), InlineData("<a b=\"")]
    [InlineData("<style>@media "), InlineData("<img src=x>"), InlineData("<div hidden><img src=x>"), InlineData("< ")]
    public void MuchOfAnything_IsQuick(string piece)
    {
        var clock = Stopwatch.StartNew();
        _ = new HtmlScan(string.Concat(Enumerable.Repeat(piece, 4_000_000 / piece.Length)));
        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 20);
    }

    /// <summary>A style can be as long as its sender likes.</summary>
    [Theory]
    [InlineData("opacity:", "0", "x"), InlineData("opacity:0", " ", "x"), InlineData("opacity:.", "0", "x"), InlineData("height:0", " ", "x"), InlineData("overflow", " ", "x"), InlineData("", " ", "x"), InlineData("font-size:", "0", "x")]
    public void LongStyle_IsQuick(string start, string piece, string end)
    {
        string style = start + string.Concat(Enumerable.Repeat(piece, 1_000_000)) + end;
        var clock = Stopwatch.StartNew();
        _ = new HtmlScan($"<p style=\"{style}\">x</p><style>p{{{style}}}</style>");
        Assert.InRange(clock.Elapsed.TotalSeconds, 0, 10);
    }

    // ---- in a mail -------------------------------------------------------------------------------------

    private const string Png = "iVBORw0KGgo=", Pdf = "JVBERi0xLjQK";

    private static MailMessage Map(string html, params string[] parts) => new MimeMessageMapper().Map(MimeMessage.Load(new MemoryStream(Encoding.ASCII.GetBytes(
        "MIME-Version: 1.0\nContent-Type: multipart/mixed; boundary=b\n\n--b\nContent-Type: text/html\n\n" + html + "\n" + string.Concat(parts.Select(p => "--b\n" + p + "\n")) + "--b--\n"))), new SourceReference(), []);

    private static string File(string name, string type, string content, string id = "a@x") =>
        $"Content-Type: {type}; name={name}\nContent-Disposition: attachment; filename={name}\nContent-ID: <{id}>\nContent-Transfer-Encoding: base64\n\n{content}";

    [Theory]
    [InlineData("a.png", "image/png", Png, true)]
    [InlineData("a.jpg", "image/jpeg", "/9j/4AAQ", true)]
    [InlineData("a.gif", "application/octet-stream", "R0lGODlh", true)]
    [InlineData("a.pdf", "application/pdf", Pdf, false)]
    [InlineData("a.png", "image/png", Pdf, false)]
    [InlineData("a.zip", "application/zip", "UEsDBAo=", false)]
    [InlineData("a.bin", "application/octet-stream", "UEsDBAo=", false)]
    [InlineData("a.heic", "image/heic", "AAAAGGZ0eXBoZWlj", false)]
    [InlineData("a.png", "image/png", "", false)]
    public void OnlyAFileThatOutlookDraws_IsPartOfTheText(string name, string type, string content, bool expected) =>
        Assert.Equal(expected, Assert.Single(Map("<img src='cid:a@x'>", File(name, type, content)).Attachments).IsInline);

    [Fact]
    public void OfTwoFilesWithOneId_OnlyTheShownOneIsPartOfTheText()
    {
        bool[] Marks(params string[] parts) => Map("<img src='cid:A@x'>", parts).Attachments.Select(a => a.IsInline).ToArray();
        string png = File("a.png", "image/png", Png), pdf = File("a.pdf", "application/pdf", Pdf);
        Assert.Equal([true, false], Marks(png, pdf));
        Assert.Equal([false, false], Marks(pdf, png));   // Outlook takes the first
        Assert.Equal([true, false], Marks(png, png));
    }

    [Theory]
    [InlineData("<p>first</p><select><option>x", "</option></select>")]
    [InlineData("<p>first</p><a href=\"http://example.com", "\">")]
    [InlineData("<p>first</p><!-- x", "-->")]
    public void TextAndPictureAfterAnUnclosedElement_AreSeen(string html, string closing)
    {
        const string second = "Content-Type: text/plain\n\nTHE SECOND TEXT";
        Assert.Equal(html + closing + "<div>THE SECOND TEXT</div>", Map(html, second).HtmlBody);
        MailMessage mail = Map(html, "Content-Type: image/png\nContent-ID: <a@x>\nContent-Transfer-Encoding: base64\n\n" + Png, second);
        Assert.Equal(html + closing + "<img src=\"cid:a@x\"><div>THE SECOND TEXT</div>", mail.HtmlBody);
        Assert.True(Assert.Single(mail.Attachments).IsInline);
    }

    /// <summary>A link is no picture, so the picture is still put where it stands in the mail.</summary>
    [Fact]
    public void LinkedPictureBetweenTexts_IsShownInItsPlace() =>
        Assert.Equal("<a href='cid:a@x'>big</a><img src=\"cid:a@x\"><div>below</div>",
            Map("<a href='cid:a@x'>big</a>", "Content-Type: image/png\nContent-ID: <a@x>\nContent-Transfer-Encoding: base64\n\n" + Png, "Content-Type: text/plain\n\nbelow").HtmlBody);

    /// <summary>Without its note the export would mark such a file as part of the text again.</summary>
    [Theory]
    [InlineData("<a href='cid:a@x'>contract</a>")]
    [InlineData("<!-- cid:a@x -->")]
    public void FileThatIsOnlyNamed_ComesBackAsAnAttachment(string html) =>
        Assert.StartsWith("4;", Map(html, File("a.pdf", "application/pdf", Pdf)).Layout);
}
