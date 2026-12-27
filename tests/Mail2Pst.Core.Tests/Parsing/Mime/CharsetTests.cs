// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing.Mime;

/// <summary>Text is read in the character set it is really in, and a guess is never silent.</summary>
public class CharsetTests
{
    private const string Danish = "K\u00e6re S\u00f8ren \u2013 10 \u20ac";
    private const string Russian = "\u041f\u0440\u0438\u0432\u0435\u0442, \u043c\u0438\u0440";

    static CharsetTests() => CodePages.Register();

    private static byte[] Encode(string text, string encoding) => Encoding.GetEncoding(encoding).GetBytes(text);

    /// <summary>Every char of the mail is one byte.</summary>
    internal static (MailMessage Mail, string[] Codes) Read(string mail)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, Encoding.Latin1.GetBytes("From - Thu Jan  1 00:00:00 2026\n" + mail));
            ParseResult result = Assert.Single(new MboxParser().Parse(path));
            Assert.True(result.Success, result.Error);
            return (result.Message!, result.Warnings.Classified().Select(w => w.Code + ":" + w.Origin).ToArray());
        }
        finally { File.Delete(path); }
    }

    private static string Raw(string text, string encoding) => Encoding.Latin1.GetString(Encode(text, encoding));
    private static string Word(string charset, string text, string encoding) => $"=?{charset}?B?{Convert.ToBase64String(Encode(text, encoding))}?=";

    private static readonly string[] Guess = ["charset-guessed:Source"];

    [Theory]
    [InlineData("us-ascii", "utf-8", true)]
    [InlineData("utf-8", "windows-1252", true)]
    [InlineData("iso-8859-1", "windows-1252", false)]
    [InlineData(null, "windows-1252", true)]
    [InlineData("x-unknown", "windows-1252", true)]
    [InlineData(null, "utf-8", false)]
    [InlineData("windows-1252", "windows-1252", false)]
    public void WrongOrMissingCharset_KeepsTheLetters(string? charset, string encoding, bool guessed)
    {
        string type = charset is null ? "Content-Type: text/plain\n" : $"Content-Type: text/plain; charset={charset}\n";
        var (mail, codes) = Read($"Subject: x\n{type}\n{Raw(Danish, encoding)}\n");
        Assert.Equal(Danish, mail.TextBody!.TrimEnd());
        Assert.Equal(guessed ? Guess : [], codes);

        string subject = charset is null ? Raw(Danish, encoding) : Word(charset, Danish, encoding);
        (mail, codes) = Read($"Subject: {subject}\nFrom: {subject} <a@example.com>\n\nx\n");
        Assert.Equal(Danish, mail.Subject);
        Assert.Equal(Danish, mail.From!.Name);
        Assert.Equal("a@example.com", mail.From.Email);
        Assert.Equal(guessed ? Guess : [], codes);
    }

    // Letters that .NET does not have in these sets, and Thunderbird does. The bytes are as other programs write them.
    [Theory]
    [InlineData("big5", "C6E7C6E8C741A4A4", "\u3041\u3042\u305A\u4E2D")]      // found by the fuzzer
    [InlineData("euc-kr", "8141B0A1", "\uAC02\uAC00")]
    [InlineData("gb2312", "A2E3D6D0", "\u20AC\u4E2D")]
    [InlineData("euc-jp", "8FB0A1ADF0", "\u4E02\u2252")]
    [InlineData("iso-8859-16", "A441", "\u20ACA")]
    [InlineData("iso-8859-10", "BD41", "\u2015A")]
    [InlineData("iso-8859-9", "8041FD", "\u20ACA\u0131")]
    [InlineData("shift_jis", "F04082A0", "\uE000\u3042")]
    [InlineData("x-mac-roman", "BD8A", "\u03A9\u00E4")]
    public void LettersOutsideTheTablesOfNet_AreRead(string charset, string hex, string text)
    {
        byte[] bytes = Convert.FromHexString(hex);
        var (mail, codes) = Read($"Subject: =?{charset}?B?{Convert.ToBase64String(bytes)}?=\nContent-Type: text/plain; charset={charset}\n\n{Encoding.Latin1.GetString(bytes)}\n");
        Assert.Equal(text, mail.TextBody!.TrimEnd());
        Assert.Equal(text, mail.Subject);
        Assert.Empty(codes);
    }

    [Fact]
    public void StoredHeadersStayAsTheyWere()
    {
        string word = Word("us-ascii", Danish, "utf-8");
        Assert.Contains($"Subject: {word}\r\n", Read($"Subject: {word}\n\nx\n").Mail.TransportHeaders);
    }

    [Fact]
    public void WordsAroundAWrongOneKeepTheirPlace()
    {
        var (mail, codes) = Read($"Subject: Re: {Word("us-ascii", "\u00e6", "utf-8")} {Word("utf-8", "\u00f8 ", "utf-8")} end\n\nx\n");
        Assert.Equal("Re: \u00e6\u00f8  end", mail.Subject);
        Assert.Equal(Guess, codes);
    }

    [Fact]
    public void WrongCharsetInAFileName_KeepsTheLetters()
    {
        var (mail, codes) = Read("Content-Type: multipart/mixed; boundary=b\n\n--b\nContent-Type: text/plain\n\nx\n--b\n" +
            $"Content-Type: application/pdf\nContent-Disposition: attachment; filename=\"{Raw(Danish, "windows-1252")}.pdf\"\n\nx\n--b--\n");
        Assert.Equal(Danish + ".pdf", Assert.Single(mail.Attachments).FileName);
        Assert.Equal(Guess, codes);
    }

    [Theory]
    [InlineData("<meta charset=windows-1251>")]
    [InlineData("<META http-equiv=\"Content-Type\" content=\"text/html; charset=windows-1251\">")]
    public void HtmlThatNamesItsOwnCharset_IsNoGuess(string meta)
    {
        string html = $"<html><head>{meta}</head><body>{Russian}</body></html>";
        var (mail, codes) = Read($"Subject: x\nContent-Type: text/html\n\n{Raw(html, "windows-1251")}\n");
        Assert.Contains(Russian, mail.HtmlBody);
        Assert.Empty(codes);
    }

    [Theory]
    [InlineData("text/html", "iso-8859-1")]
    [InlineData("text/html; charset=us-ascii", "windows-1252")]
    public void WrongCharsetInHtml_DoesNotGarbleUtf8(string type, string meta)
    {
        var (mail, codes) = Read($"Subject: x\nContent-Type: {type}\n\n{Raw($"<meta charset={meta}><p>{Danish}</p>", "utf-8")}\n");
        Assert.Contains(Danish, mail.HtmlBody);
        Assert.Equal(Guess, codes);
    }

    /// <summary>A program wrote UTF-8 into a word of another character set. Thunderbird makes letters of the whole field first, so it shows these right.</summary>
    [Theory]
    [InlineData("=?iso-8859-1?Q?Bl\u00e5b\u00e6r_=E5?=", "Bl\u00e5b\u00e6r \u00e5", true)]
    [InlineData("=?iso-8859-1?Q?S\u00f8ren_=E6?=", "S\u00f8ren \u00e6", true)]
    [InlineData("=?iso-8859-1?Q?S\u00f8ren_=E6?=", "S\u00f8ren \u00e6", false)]     // a raw F8, which Thunderbird shows as another letter
    [InlineData("=?iso-8859-1?Q?\u0160imon_=E6?=", "\u0160imon \u00e6", true)]
    [InlineData("=?windows-1252?q?Bl\u00e5?= =?windows-1252?q?b\u00e6r?=", "Bl\u00e5b\u00e6r", true)]
    [InlineData("=?utf-8?Q?Bl\u00e5b\u00e6r?=", "Bl\u00e5b\u00e6r", true)]
    [InlineData("=?iso-8859-1?Q?Bl\u00e5b\u00e6r?=", "Bl\u00e5b\u00e6r", false)]
    public void RawLetterInAWord_IsReadAsThunderbirdDoes(string subject, string shown, bool utf8)
    {
        byte[] mail = (utf8 ? Encoding.UTF8 : Encoding.Latin1).GetBytes($"From: a@example.com\r\nSubject: {subject}\r\n\r\nx\r\n");
        Assert.Equal(shown, new Mail2Pst.Core.Parsing.Mime.MimeMessageMapper().Map(MimeKit.MimeMessage.Load(new MemoryStream(mail)), new SourceReference(), new List<string>()).Subject);
    }

    [Fact]
    public void Iso88591LabelOnUtf8_IsAGuess()
    {
        var (mail, codes) = Read("Subject: x\nContent-Type: text/plain; charset=iso-8859-1\n\n10 \u00e2\u0082\u00ac\n");
        Assert.Equal("10 \u20ac", mail.TextBody!.TrimEnd());
        Assert.Equal(Guess, codes);
    }

    [Fact]
    public void FittingLabel_IsBelieved()
    {
        var (mail, codes) = Read("Subject: x\nContent-Type: text/plain; charset=iso-8859-1\n\n\u00c3\u00a5\n");
        Assert.Equal("\u00c3\u00a5", mail.TextBody!.TrimEnd());
        Assert.Empty(codes);
    }

    [Fact]
    public void CyrillicWithoutALabel_IsNeverSilent() =>
        Assert.Equal(Guess, Read($"Subject: x\n\n{Raw(Russian, "windows-1251")}\n").Codes);

    // One damaged byte does not turn the rest into other letters.
    [Theory]
    [InlineData("utf-8", "\u00c3\u00a6\u00c3\u00b8\u00c3\u00a5 \u00ff", "\u00e6\u00f8\u00e5 ")]
    [InlineData("gb2312", "\u00c4\u00e3\u00ba\u00c3 \u00ff", "\u4f60\u597d ")]
    public void DamagedTextInAKnownCharset_KeepsItsOtherLetters(string charset, string body, string start)
    {
        var (mail, codes) = Read($"Subject: x\nContent-Type: text/plain; charset={charset}\n\n{body}\n");
        Assert.StartsWith(start, mail.TextBody);
        Assert.Equal(["charset-unsupported:Converter"], codes);
    }

    // Much damage after good text does not make the good text wrong. Text in another character set does not begin like this.
    [Fact]
    public void MuchDamageAfterGoodText_KeepsTheTextBeforeIt()
    {
        var (mail, codes) = Read("Subject: x\nContent-Type: text/plain; charset=utf-8\n\n\u00c3\u00a6\u00c3\u00b8\u00c3\u00a5 \u00ff\u00fe\u00ff \u00ff\u00fe\u00ff\n");
        Assert.StartsWith("\u00e6\u00f8\u00e5 ", mail.TextBody);
        Assert.Equal(["charset-unsupported:Converter"], codes);
    }

    [Fact]
    public void ByteWithoutALetter_StaysUnsupported() =>
        Assert.Equal(["charset-unsupported:Converter"], Read("Subject: x\nContent-Type: text/plain; charset=iso-8859-1\n\n\u0081\n").Codes);

    [Theory]
    [InlineData("\u00fe\u00ff\0K\0\u00e6\0r\0e", false)]
    [InlineData("\u00ff\u00feK\0\u00e6\0r\0e\0", false)]
    [InlineData("K\0\u00e6\0r\0e\0", true)]
    public void Utf16_FollowsItsMark(string bytes, bool guessed)
    {
        string body = Convert.ToBase64String(Encoding.Latin1.GetBytes(bytes));
        var (mail, codes) = Read($"Subject: x\nContent-Type: text/plain; charset=utf-16\nContent-Transfer-Encoding: base64\n\n{body}\n");
        Assert.Equal("K\u00e6re", mail.TextBody);
        Assert.Equal(guessed ? Guess : [], codes);
    }

    [Theory]
    [InlineData("K+AOY-re", "K\u00e6re")]
    [InlineData("1 +- 1 +2D3eAA", "1 + 1 \ud83d\ude00")]
    [InlineData("Hi Mom +Jjo-!", "Hi Mom \u263a!")]
    public void Utf7Text_IsRead(string body, string expected)
    {
        var (mail, codes) = Read($"Subject: =?utf-7?Q?{body.Replace(' ', '_')}?=\nContent-Type: text/plain; charset=utf-7\n\n{body}\n");
        Assert.Equal(expected, mail.TextBody!.TrimEnd());
        Assert.Equal(expected, mail.Subject);
        Assert.Empty(codes);
    }

    [Fact]
    public void BrokenUtf7_IsReported() =>
        Assert.NotEmpty(Read("Subject: x\nContent-Type: text/plain; charset=utf-7\n\nK+A-re\n").Codes);

    // ---- mail that is built in an unusual way ----

    [Fact]
    public void SplitMail_KeepsItsContent()
    {
        for (int number = 1; number <= 2; number++)
        {
            var (mail, codes) = Read($"Subject: part {number}\nContent-Type: message/partial; id=\"a@example.com\"; number={number}; total=2\n\nSubject: whole\n\npiece {number}\n");
            MailAttachment file = Assert.Single(mail.Attachments);
            string text = Text(file);
            Assert.Contains($"number={number}", text);
            Assert.Contains($"Subject: whole\n\npiece {number}\n", text);
            Assert.EndsWith(".txt", file.FileName);
            Assert.NotNull(mail.Layout);
            Assert.Empty(codes);
        }
    }

    [Fact]
    public void ExternalBody_KeepsItsLink()
    {
        var (mail, codes) = Read("Subject: x\nContent-Type: multipart/mixed; boundary=b\n\n--b\nContent-Type: text/plain\n\nx\n--b\n" +
            "Content-Type: message/external-body; access-type=URL;\n URL=\"https://example.com/file.pdf\"\n\nContent-Type: application/pdf\nContent-ID: <a@example.com>\n\n\n--b--\n");
        Assert.Contains("https://example.com/file.pdf", Text(Assert.Single(mail.Attachments)));
        Assert.NotNull(mail.Layout);
        Assert.Empty(codes);
    }

    private static string Text(MailAttachment file)
    {
        using var reader = new StreamReader(file.Content.OpenRead(), Encoding.Latin1);
        return reader.ReadToEnd().Replace("\r\n", "\n");
    }

    [Fact]
    public void ManyRecipients_AllArrive()
    {
        string to = string.Join(",\n ", Enumerable.Range(0, 2600).Select(i => $"person{i:D5}.longname@example.com"));
        var (mail, codes) = Read($"To: {to}\nSubject: x\n\nx\n");
        Assert.True(to.Length > 80_000);
        Assert.Equal(2600, mail.To.Count);
        Assert.Empty(codes);
    }

    [Fact]
    public void HeaderOverTheLimit_CostsOnlyItself()
    {
        string line = " " + new string('x', 998) + "\n";
        var (mail, codes) = Read("Subject: kept\nX-Big: a\n" + string.Concat(Enumerable.Repeat(line, 20_000)) + "To: b@example.com\n\nbody\n");
        Assert.Equal("kept", mail.Subject);
        Assert.Equal("b@example.com", Assert.Single(mail.To).Email);
        Assert.Equal("body", mail.TextBody!.TrimEnd());
        Assert.DoesNotContain("X-Big", mail.TransportHeaders);
        Assert.Equal(["header-size-limit:Converter"], codes);
    }

    [Fact]
    public void HeaderOverTheLimit_OnOneLine_CostsOnlyItself()
    {
        var (mail, codes) = Read("Subject: kept\nX-Big: " + new string('x', 17_000_000) + "\nTo: b@example.com\n\nbody\n");
        Assert.Equal(("kept", "b@example.com", "body"), (mail.Subject, Assert.Single(mail.To).Email, mail.TextBody!.TrimEnd()));
        Assert.Equal(["header-size-limit:Converter"], codes);
    }

    [Fact]
    public void BadFirstHeaderLine_KeepsTheMail()
    {
        var (mail, codes) = Read("This is not a header\nSubject: kept\nFrom: a@example.com\n\nbody\n");
        Assert.Equal(("kept", "a@example.com", "body"), (mail.Subject, mail.From?.Email, mail.TextBody!.TrimEnd()));
        Assert.Equal(["source-data-damaged:Source"], codes);
    }

    [Theory]
    [InlineData("one\ntwo\nthree\n")]
    [InlineData("one\n more\n")]
    [InlineData(" begins with a space\n")]
    [InlineData("X-Odd Name: a\nX-Odd Name: b\n")]
    public void BadLinesBeforeTheFields_KeepTheMail(string lines)
    {
        var (mail, codes) = Read(lines + "Subject: kept\nFrom: a@example.com\n\nbody\n");
        Assert.Equal(("kept", "a@example.com", "body"), (mail.Subject, mail.From?.Email, mail.TextBody!.TrimEnd()));
        Assert.StartsWith(lines.Replace("\n", "\r\n") + "Subject: kept\r\n", mail.TransportHeaders);
        Assert.Equal(["source-data-damaged:Source"], codes);
    }

    [Theory]
    [InlineData("<p>one</p><!-- open")]
    [InlineData("<p>one</p><style>p {")]
    [InlineData("<title>one")]
    [InlineData("<p>one</p><textarea>")]
    [InlineData("<p>one</p><!-- a --><script>x")]
    public void TextAfterAnUnclosedComment_IsVisible(string html)
    {
        var (mail, _) = Read($"Subject: x\nContent-Type: multipart/mixed; boundary=b\n\n--b\nContent-Type: text/html\n\n{html}\n--b\nContent-Type: text/plain\n\nsecond\n--b--\n");
        Assert.Contains("second", Mail2Pst.Core.Writing.PstWriter.HtmlToPlainText(mail.HtmlBody!));
        string closed = mail.HtmlBody![html.Length..mail.HtmlBody!.IndexOf("second", StringComparison.Ordinal)];
        Assert.Contains(html.Contains("<!-- open") ? "-->" : "</", closed);
    }

    [Theory]
    [InlineData("<p>one</p><!-- closed -->")]
    [InlineData("<style>p {}</style><p>&lt;!-- one</p>")]
    [InlineData("<!--><p>one</p>")]
    [InlineData("<!---><p>one</p>")]
    [InlineData("<!-- a --!><p>one</p>")]
    [InlineData("<script>var a = '<!--';</script><p>one</p>")]
    public void ClosedHtml_GetsNothingExtra(string html)
    {
        var (mail, _) = Read($"Subject: x\nContent-Type: multipart/mixed; boundary=b\n\n--b\nContent-Type: text/html\n\n{html}\n--b\nContent-Type: text/plain\n\nsecond\n--b--\n");
        Assert.StartsWith("<div>", mail.HtmlBody![html.Length..].TrimStart());
    }
}
