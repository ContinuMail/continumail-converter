// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using Mail2Pst.Core.Writing;
using Xunit;

namespace Mail2Pst.Core.Tests.Writing;

public class PstWriterHtmlToPlainTextTests
{
    [Fact]
    public void HtmlToPlainText_UnderCap_StripsScriptAndStyleContent()
    {
        string html = "<style>.x{}</style><script>secret</script><p>visible</p>";

        string text = PstWriter.HtmlToPlainText(html);

        Assert.Contains("visible", text);
        Assert.DoesNotContain("secret", text);
    }

    /// <summary>The start of a page as Outlook 16 writes it for an appointment. Its words showed in the calendar of Thunderbird.</summary>
    [Fact]
    public void WhatWordWritesForItself_IsNoText() => Assert.Equal("Before \u00A0after\r\nNext", PstWriter.HtmlToPlainText(
        "<html xmlns:o=\"urn:o\">\n<head>\n<title>A title</title><!--[if gte mso 9]><xml>\n <w:View>false</w:View>\n <w:Lang>EN-GB</w:Lang>\n</xml><![endif]-->\n<style>\n<!-- p {margin:0} -->\n</style></head>"
        + "\n<body lang=EN-GB>\n<div class=WordSection1>\n\n<p class=MsoNormal>Before <span><img src=\"cid:a\"></span><span>&nbsp;</span>after<o:p></o:p></p>\n\n<p class=MsoNormal>Next</p>\n</div>\n</body></html>"));

    [Theory]
    [InlineData("<p>One</p><p>Two</p>", "One\r\nTwo")]
    [InlineData("One<br>Two<br/>\n<br>Three", "One\r\nTwo\r\n\r\nThree")]
    [InlineData("<p>One</p><p>&nbsp;</p><p>Two</p>", "One\r\n\u00A0\r\nTwo")]
    [InlineData("one\n  long   line", "one long line")]
    [InlineData("a<b>b</b> <i>c</i>", "ab c")]
    [InlineData("<pre>a  b\n c</pre>d", "a  b\n c\r\nd")]
    [InlineData("<table><tr><td>A</td><td>B</td></tr>\n<tr><td>C</td><td>D</td></tr></table>", "A\tB\r\nC\tD")]
    [InlineData("<ul><li>One</li><li>Two</li></ul>", "One\r\nTwo")]
    [InlineData("1 &lt; 2 &amp; 3 &#248;", "1 < 2 & 3 \u00F8")]
    [InlineData("a <!-- hidden > still --> b", "a b")]
    [InlineData("only text", "only text")]
    [InlineData("", "")]
    public void TextIsWhatAReaderSees(string html, string text) => Assert.Equal(text, PstWriter.HtmlToPlainText(html));

    [Theory]
    [InlineData("<script>")]
    [InlineData("<style>")]
    [InlineData("<!--")]
    [InlineData("<a <a <a ")]
    [InlineData("<div>")]
    public void LargeAndDamagedPages_AreQuick(string start)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        PstWriter.HtmlToPlainText(string.Concat(System.Linq.Enumerable.Repeat(start, 100_000)));
        PstWriter.HtmlToPlainText(start + new string('a', 2_000_000) + "<script>secret</script>");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");
    }
}
