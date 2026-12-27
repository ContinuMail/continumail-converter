// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Reverse;
using MimeKit.Text;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

/// <summary>Formatting of an RTF body arrives in the HTML. What does not arrive is named.</summary>
public class RtfFormattingTests
{
    static RtfFormattingTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    private const string Head = @"{\rtf1\ansi\ansicpg1252\deff0{\fonttbl{\f0\fswiss Calibri;}{\f1\froman\fcharset204 Times New Roman;}{\f2\fcharset2 Symbol;}{\f3\fcharset2 Wingdings;}}" +
        @"{\colortbl;\red255\green0\blue0;\red255\green255\blue0;\red0\green0\blue0;}{\stylesheet{\s1\b\outl heading 1;}}{\*\generator Test;}\viewkind4\uc1 ";

    private static RtfBody Convert(string body, string head = Head)
    {
        byte[] rtf = Encoding.Latin1.GetBytes(head + body + "}"), data = new byte[16 + rtf.Length];
        BitConverter.GetBytes(rtf.Length + 12).CopyTo(data, 0);
        BitConverter.GetBytes(rtf.Length).CopyTo(data, 4);
        Encoding.ASCII.GetBytes("MELA").CopyTo(data, 8);
        rtf.CopyTo(data, 16);
        return RtfBodyConverter.Convert(data, null)!;
    }

    [Theory]
    [InlineData(@"{\b x}", "font-weight:bold", "x")]
    [InlineData(@"{\i x}", "font-style:italic", "x")]
    [InlineData(@"{\ul x}", "text-decoration:underline", "x")]
    [InlineData(@"{\uldb x}", "text-decoration:underline double", "x")]
    [InlineData(@"{\strike x}", "text-decoration:line-through", "x")]
    [InlineData(@"{\cf1 x}", "color:#ff0000", "x")]
    [InlineData(@"{\highlight2 x}", "background-color:#ffff00", "x")]
    [InlineData(@"{\cb2 x}", "background-color:#ffff00", "x")]
    [InlineData(@"long text{\f1 x}", "font-family:'Times New Roman',serif", "x")]
    [InlineData(@"long text{\fs28 x}", "font-size:14pt", "x")]
    [InlineData(@"{\super x}", "vertical-align:super", "x")]
    [InlineData(@"\pard\qc x\par", "text-align:center", "x")]
    [InlineData(@"\pard\qr x\par", "text-align:right", "x")]
    [InlineData(@"\pard\qj x\par", "text-align:justify", "x")]
    [InlineData(@"\pard\li720\fi-360 x\par", "margin-left:36pt;text-indent:-18pt", "x")]
    [InlineData(@"\pard\sb120\sa240 x\par", "margin-top:6pt;margin-bottom:12pt", "x")]
    [InlineData(@"\pard\rtlpar x\par", "direction:rtl", "x")]
    public void RtfFeature_Arrives(string rtf, string style, string text)
    {
        RtfBody body = Convert(rtf);
        Assert.Matches($"style=\"[^\"]*{Regex.Escape(style)}[^\"]*\">(<[^>]*>)*{text}<", body.Html);
        Assert.Empty(body.Lost);
        Assert.True(body.Formatted);
    }

    [Theory]
    [InlineData(@"{\field{\*\fldinst{HYPERLINK ""https://example.com/pay?a=1&b=2""}}{\fldrslt{\ul here}}}", "<a href=\"https://example.com/pay?a=1&amp;b=2\">", "here")]
    [InlineData(@"{\field{\*\fldinst{HYPERLINK ""https://example.com/"" \\l ""part"" }}{\fldrslt here}}", "<a href=\"https://example.com/#part\">", "here")]
    [InlineData(@"{\field\flddirty{\*\fldinst DATE}{\fldrslt 1 May}}", "", "1 May")]
    public void Field_KeepsItsLinkAndResult(string rtf, string html, string plain)
    {
        RtfBody body = Convert("see " + rtf + " now");
        Assert.Contains(html, body.Html);
        Assert.Equal($"see {plain} now", body.Plain);
        Assert.Empty(body.Lost);
    }

    [Fact]
    public void List_KeepsItsMarks()
    {
        RtfBody body = Convert(@"{\listtext\f2\'b7\tab}\pard\ls1\ilvl0\li720\fi-360 one\par{\listtext\f2\'b7\tab}two\par\pard{\listtext 1.\tab}\ls2 three\par\pard after");
        Assert.Equal("•\tone\r\n•\ttwo\r\n1.\tthree\r\nafter", body.Plain);
        Assert.Equal(["•\tone", "•\ttwo", "1.\tthree", "after"], Paragraphs(body.Html!));
        Assert.Empty(body.Lost);
        Assert.Contains("list", Convert(@"\pard\ls1 no mark\par").Lost);
    }

    [Fact]
    public void Table_KeepsRowsColumnsAndMergedCells()
    {
        const string border = @"\clbrdrt\brdrs\brdrw10\brdrcf1 ";
        RtfBody body = Convert(@"before\par\trowd\trgaph70" + border + @"\cellx1440\clcbpat2\cellx4320\pard\intbl a\cell {\b b}\par c\cell\row" +
            @"\trowd\clmgf\cellx1440\clmrg\cellx4320\pard\intbl wide\cell\cell\row\trowd\cellx4320 one\cell\row\pard after\par");
        Assert.Equal("before\r\na\tb\r\nc\r\nwide\r\none\r\nafter\r\n", body.Plain);
        string html = body.Html!;
        Assert.Equal((1, 3, 4, 2), (Count("<table"), Count("<tr"), Count("<td"), Count("colspan=\"2\"")));
        Assert.Contains("width:72pt", html);
        Assert.Contains("border-top:0.5pt solid #ff0000", html);
        Assert.Contains("background-color:#ffff00", html);
        Assert.True(html.IndexOf("before") < html.IndexOf("<table") && html.IndexOf("</table>") < html.IndexOf("after"));
        Assert.Empty(body.Lost);
        int Count(string part) => Regex.Matches(html, Regex.Escape(part)).Count;
    }

    [Fact]
    public void TableCellsMergedDownwards_StayOne()
    {
        string html = Convert(@"\trowd\clvmgf\cellx1000\cellx2000\intbl a\cell b\cell\row\trowd\clvmrg\cellx1000\cellx2000\intbl\cell c\cell\row\pard").Html!;
        Assert.Contains("rowspan=\"2\"", html);
        Assert.Equal(3, Regex.Matches(html, "<td").Count);
    }

    [Fact]
    public void Picture_IsAFileInTheText()
    {
        const string png = "89504e470d0a1a0a00000000";
        RtfBody body = Convert($@"a{{\*\shppict{{\pict\pngblip\picwgoal1440\pichgoal720 {png}}}}}{{\nonshppict{{\pict\wmetafile8 0100}}}}b{{\pict\jpegblip\picwgoal200\pichgoal200\bin4 " + "\u00ff\u00d8\u00ff}" + "}");
        Assert.Equal(["image/png", "image/jpeg"], body.Pictures.Select(p => p.ContentType));
        Assert.Equal(System.Convert.FromHexString(png), body.Pictures[0].Data);
        Assert.Contains($"a</span><img src=\"cid:{body.Pictures[0].ContentId}\" style=\"width:72pt;height:36pt\">".Replace("</span>", ""), body.Html!.Replace("</span>", ""));
        Assert.Empty(body.Lost);
        Assert.Equal("ab", body.Plain);
    }

    // Found by the fuzzer: after the inner one the outer one was forgotten, and its next word ended the reading.
    [Theory]
    [InlineData(@"{\fldinst", "}")]
    [InlineData("", "")]
    public void PictureInsideAPicture_BothAreKept(string before, string after)
    {
        const string inner = "89504e470d0a1a0a00000001", outer = "89504e470d0a1a0a00000002";
        RtfBody body = Convert($@"a{{\pict{before}{{\pict\pngblip {inner}}}{after}\pngblip\picwgoal1440\pichgoal720 {outer}}}b}}");
        Assert.Equal([inner, outer], body.Pictures.Select(p => System.Convert.ToHexStringLower(p.Data)));
        Assert.Contains("width:72pt;height:36pt", body.Html);
        Assert.Equal("ab", body.Plain);
    }

    [Theory]
    [InlineData(@"\'e6\'f8 {\f1 \'cf\'f0} \u8364? \u-10179?\u-8704?", "æø Пр € 😀")]
    [InlineData(@"{\uc2 \u26085\'93\'fa}x{\uc0\u26085}y", "日x日y")]
    [InlineData(@"\lquote a\rquote  \ldblquote b\rdblquote  \endash\emdash\bullet\~\_ \{\}\\", "‘a’ “b” –—•\u00a0\u2011 {}\\")]
    [InlineData(@"{\upr{old}{\*\ud{new}}}", "new")]
    [InlineData(@"{\f3 J\'e0}{\f2 a\u-3913?}", "☺→α•")]
    [InlineData(@"{\field{\*\fldinst SYMBOL 74 \\f ""Wingdings"" \\s 11}{\fldrslt\f3\fs22}}", "☺")]
    [InlineData("a\r\nb\\line c\\tab d", "ab\r\nc\td")]
    [InlineData(@"a{\*\unknowndest hidden}b", "ab")]
    public void Text_IsRead(string rtf, string text)
    {
        RtfBody body = Convert(rtf);
        Assert.Equal(text, body.Plain);
        Assert.Equal(text, string.Join("\r\n", Paragraphs(body.Html!)));
    }

    [Fact]
    public void AsianText_IsReadWithTheFontsCharacterSet() =>
        Assert.Equal("日本", Convert(@"\f0\'93\'fa\'96\'7b", @"{\rtf1\ansi\deff0{\fonttbl{\f0\fcharset128 MS Mincho;}}").Plain);

    [Theory]
    [InlineData(@"{\outl x}", "outl")]
    [InlineData(@"{\v secret}x", "v")]
    [InlineData(@"{\object\objemb{\*\objdata 00}{\result x}}", "object")]
    [InlineData(@"{\pict\wmetafile8 0100}x", "picture")]
    [InlineData(@"{\header x}y", "header")]
    [InlineData(@"{\*\madeup x}y", "madeup")]
    [InlineData(@"\madeup3 x", "madeup")]
    [InlineData(@"\objattph\'20 x", "objattph")]
    [InlineData(@"{\field{\*\fldinst FORMTEXT}{\fldrslt}}x", "field")]
    [InlineData(@"\tx500 a\tab x", "tx")]
    [InlineData(@"{\f3 \'01}x", "symbol")]
    [InlineData(@"{\*\pn\pnlvlblt\pnf2{\pntxtb\'b7}}no mark\par", "list")]
    [InlineData(@"\trowd\trbrdrt\brdrs\brdrw10\cellx1000\intbl a\cell\row", "trbrdr")]
    [InlineData(@"{\rtlch\ab x}", "rtlch")]
    [InlineData(@"\pard\rtlpar\ql x\par", "ql")]
    [InlineData(@"\u-10179?x", "u")]
    public void UnknownRtfFeature_IsReported(string rtf, string name) => Assert.Contains(name, Convert(rtf).Lost);

    [Theory]
    [InlineData(@"\pard\plain\f0\fs22 only text\par", false)]
    [InlineData(@"\pard\plain\f0\fs22\cf3 black\par", false)]
    [InlineData(@"\pard\plain\f0\fs22 a {\b b}\par", true)]
    [InlineData(@"\pard\plain\f0\fs22 a \fs30 b\par", true)]
    public void Formatted_MeansMoreThanOneKindOfText(string rtf, bool expected) => Assert.Equal(expected, Convert(rtf).Formatted);

    [Fact]
    public void RtfMadeFromPlainText_IsOnlyPlainText()
    {
        RtfBody body = Convert(@"\pard\plain\f0\fs20 one\par two\tab three\par", @"{\rtf1\ansi\ansicpg1252\fromtext \deff0{\fonttbl{\f0\fmodern Courier New;}}\uc1 ");
        Assert.Equal((null, "one\r\ntwo\tthree\r\n", 0), (body.Html, body.Plain, body.Lost.Count));
    }

    [Fact]
    public void Paragraphs_KeepTheirEndsAndHeights()
    {
        RtfBody body = Convert(@"\pard a\sect\pard b\par\pard\sl240\slmult1 c\par\pard\sl360\slmult1 d\par\pard{\fs40\par}long text in the usual size");
        Assert.Equal("a\r\nb\r\nc\r\nd\r\n\r\nlong text in the usual size", body.Plain);
        Assert.Equal(1, Regex.Matches(body.Html!, "line-height").Count);   // one line high is as usual
        Assert.Contains("line-height:150%", body.Html);
        Assert.Contains("<span style=\"font-size:20pt\"><br></span></p>", body.Html);
        Assert.Empty(body.Lost);
    }

    // RTF names a font once for each script. Outside RTF there is only the one font.
    [Theory]
    [InlineData("Calibri Greek", 161, "Calibri")]
    [InlineData("Calibri Cyr", 204, "Calibri")]
    [InlineData("Calibri (Hebrew)", 177, "Calibri")]
    [InlineData("Old Greek", 0, "Old Greek")]
    public void FontOfAScript_HasItsRealName(string name, int charset, string expected)
    {
        RtfBody body = Convert(@"long text \f1 x", $@"{{\rtf1\ansi\deff0{{\fonttbl{{\f0\fswiss\fcharset0 Calibri;}}{{\f1\fswiss\fcharset{charset} {name};}}}}");
        Assert.Equal(expected != "Calibri", body.Html!.Contains($"font-family:'{name}'"));
        Assert.Equal(expected != "Calibri", body.Formatted);
        Assert.Empty(body.Lost);
    }

    // A line has the colour of the element that draws it.
    [Fact]
    public void Lines_HaveTheColourOfTheText() =>
        Assert.Contains("<span style=\"color:#ff0000\"><span style=\"text-decoration:underline\">x</span></span>", Convert(@"{\cf1\ul x}").Html);

    [Fact]
    public void RaisedLetters_KeepTheirSize() =>
        Assert.Contains("<span style=\"font-size:20pt\"><span style=\"vertical-align:super;font-size:smaller\">x</span></span>", Convert(@"long text{\fs40\super x}").Html);

    [Fact]
    public void Highlight_StaysOverAShade() =>
        Assert.Contains("background-color:#ffff00", Convert(@"{\highlight2\chcbpat0 x}").Html);

    [Fact]
    public void CraftedRtf_IsReadInReasonableTime()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Convert(string.Concat(Enumerable.Repeat(@"{\field x", 200_000)));
        Convert(@"\trowd" + string.Concat(Enumerable.Range(1, 20_000).Select(i => $@"\clvmgf\clvmrg\cellx{i}")) + string.Concat(Enumerable.Repeat(@"\intbl\cell\row", 20_000)));
        Convert(@"\trowd" + string.Concat(Enumerable.Range(1, 30_000).Select(i => $@"\clvmgf\cellx{i}")) + @"\intbl" + string.Concat(Enumerable.Repeat(@"\cell", 30_000)) + @"\row");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), watch.Elapsed.ToString());
    }

    private static readonly string[] Words = ["b", "i", "ul", "strike", "cf1", "highlight2", "f1", "fs28"];
    private static readonly string[] Off = ["b0", "i0", "ulnone", "strike0", "cf0", "highlight0", "f0", "fs24"];

    [Fact]
    public void CombinedAndNestedFormatting_Arrives()
    {
        for (int a = 0; a < Words.Length; a++)
            for (int b = 0; b < Words.Length; b++)
                Same($@"k{{\{Words[a]} l{{\{Words[b]} m\{Off[a]}  n}}o\{Off[b]}  p}}q");
        Same(@"{\b a {\i b} \b0 c}");

        var random = new Random(14);
        for (int i = 0; i < 5000; i++)
        {
            var rtf = new StringBuilder();
            Nest(rtf, 0);
            Same(rtf.ToString());
        }

        void Nest(StringBuilder rtf, int depth)
        {
            for (int n = random.Next(1, 5); n > 0; n--)
                switch (random.Next(4))
                {
                    case 0 when depth < 6: rtf.Append('{'); Nest(rtf, depth + 1); rtf.Append('}'); break;
                    case 1: rtf.Append('\\').Append(Words[random.Next(Words.Length)]).Append(' '); break;
                    case 2: rtf.Append('\\').Append(random.Next(8) == 0 ? "plain" : Off[random.Next(Off.Length)]).Append(' '); break;
                    default: rtf.Append((char)('a' + random.Next(26))); break;
                }
        }

        static void Same(string rtf) => Assert.Equal((rtf, RunsOfRtf(rtf)), (rtf, RunsOfHtml(Convert(rtf).Html!)));
    }

    // A reader of its own for the few words above, so that the converter is not checked by itself.
    private static string RunsOfRtf(string rtf)
    {
        var stack = new Stack<string[]>();
        string[] now = Plain();
        var runs = new List<(string Format, char Letter)>();
        for (int at = 0; at < rtf.Length;)
        {
            char c = rtf[at++];
            if (c == '{') stack.Push([.. now]);
            else if (c == '}') now = stack.Pop();
            else if (c != '\\') runs.Add((string.Join(' ', now), c));
            else
            {
                string word = Regex.Match(rtf[at..], "^[a-z]+[0-9]*").Value;
                at += word.Length;
                if (at < rtf.Length && rtf[at] == ' ') at++;
                int on = Array.IndexOf(Words, word), off = Array.IndexOf(Off, word);
                if (word == "plain") now = Plain();
                else if (on >= 0) now[on] = "1";
                else now[off] = "0";
            }
        }
        return Join(runs);
        static string[] Plain() => Enumerable.Repeat("0", Words.Length).ToArray();
    }

    // Many programs name no character set for a font. Then that of the whole text counts.
    [Theory]
    [InlineData(1250, @"\'e8", "č")]
    [InlineData(1251, @"\'cf\'f0\'e8\'e2\'e5\'f2", "Привет")]
    [InlineData(932, @"\'93\'fa", "日")]
    public void FontWithoutACharacterSet_UsesThatOfTheText(int page, string text, string expected)
    {
        RtfBody body = Convert(@"\pard\f0 " + text + @"\par", @"{\rtf1\ansi\ansicpg" + page + @"\deff0{\fonttbl{\f0\fswiss Arial;}}");
        Assert.Contains(expected, body.Html);
    }

    // Some programs leave out the empty first colour. Without a colour of its own, text still has no background.
    [Fact]
    public void ColourTableWithoutAnEmptyEntry_GivesNoBackground()
    {
        const string head = @"{\rtf1\ansi\ansicpg1252\deff0{\fonttbl{\f0\fswiss\fcharset0 Arial;}}{\colortbl\red0\green0\blue0;\red0\green0\blue255;}";
        Assert.DoesNotContain("background", Convert(@"\pard\cf0\highlight0\cb0 Hello\par", head).Html ?? "");
        Assert.DoesNotContain("background", Convert(@"\trowd\clcbpat0\cellx2000\pard\intbl a\cell\row", head).Html ?? "");
        Assert.Contains("background-color:#0000FF", Convert(@"\pard\highlight1 Hello\par", head).Html, StringComparison.OrdinalIgnoreCase);
    }

    private static string RunsOfHtml(string html)
    {
        var styles = new Stack<(string Tag, string Css)>();
        var runs = new List<(string, char)>();
        var reader = new HtmlTokenizer(new System.IO.StringReader(html));
        while (reader.ReadNextToken(out HtmlToken token))
        {
            if (token is HtmlTagToken { IsEndTag: false, IsEmptyElement: false } open && open.Name is "body" or "p" or "span")
                styles.Push((((HtmlTagToken)token).Name, ((HtmlTagToken)token).Attributes.FirstOrDefault(x => x.Name == "style")?.Value ?? ""));
            else if (token is HtmlTagToken { IsEndTag: true } close && close.Name is "body" or "p" or "span") styles.Pop();
            else if (token.Kind == HtmlTokenKind.Data && styles.Any(s => s.Tag == "p"))
            {
                string all = string.Join(";", styles.Select(s => s.Css));   // the innermost first
                string format = string.Join(' ', new[]
                {
                    all.Contains("font-weight:bold"), all.Contains("font-style:italic"), all.Contains("text-decoration:underline"), all.Contains("text-decoration:line-through"),
                    all.Contains("color:#ff0000"), all.Contains("background-color:#ffff00"), First(all, "font-family").Contains("Times"), First(all, "font-size") == "14pt",
                }.Select(on => on ? "1" : "0"));
                runs.AddRange(((HtmlDataToken)token).Data.Select(c => (format, c)));
            }
        }
        return Join(runs);
        static string First(string css, string name) => Regex.Match(css, "(?:^|;)" + name + ":([^;]*)").Groups[1].Value;
    }

    private static string Join(List<(string Format, char Letter)> runs)
    {
        var text = new StringBuilder();
        for (int i = 0; i < runs.Count; i++)
        {
            if (i == 0 || runs[i].Format != runs[i - 1].Format) text.Append($"[{runs[i].Format}]");
            text.Append(runs[i].Letter);
        }
        return text.ToString();
    }

    private static List<string> Paragraphs(string html) => Regex.Matches(html, "<p[ >].*?</p>", RegexOptions.Singleline)
        .Select(p => System.Net.WebUtility.HtmlDecode(Regex.Replace(Regex.Replace(p.Value, "<br>", "\r\n"), "<[^>]*>", ""))).ToList();
}
