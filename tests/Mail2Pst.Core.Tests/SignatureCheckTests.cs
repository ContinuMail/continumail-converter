// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reverse;
using MimeKit;
using Xunit;

namespace Mail2Pst.Core.Tests;

// The signatures were made by OpenSSL and GnuPG (tools/fidelity/make_protected.py).
public class SignatureCheckTests
{
    private static string Case(string name) =>
        Encoding.Latin1.GetString(File.ReadAllBytes(Path.Combine(Cli.CliE2EProcess.RepoRoot(), "tools", "fidelity", "cases", name, "input.eml")));

    private static string Check(string mail)
    {
        using var stream = new MemoryStream(Encoding.Latin1.GetBytes(mail));
        using MimeMessage mime = new SourceParser(ParserOptions.Default, stream).Read();
        return string.Join(", ", SignatureCheck.Of(stream, mime).OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key} {s.Value}"));
    }

    private static string Change(string mail, string from, string to)
    {
        Assert.Contains(from, mail);
        return mail.Replace(from, to);
    }

    [Theory]
    [InlineData("smime-signed", "smime Verified")]
    [InlineData("smime-opaque", "smime Verified")]
    [InlineData("smime-in-list", "smime Verified")]               // inside another mail
    [InlineData("smime-signed-encrypted", "")]                    // nobody can see it without the key
    [InlineData("pgp-signed", "pgp Unavailable")]
    [InlineData("dkim", "dkim Unavailable")]                      // the content fits, but there is no key
    [InlineData("smime-encrypted", "")]
    [InlineData("pgp-encrypted", "")]
    [InlineData("html-only", "")]
    public void SignedMail_IsSaidToBeNoMoreThanIsProven(string name, string expected)
    {
        Assert.Equal(expected, Check(Case(name)));
        Assert.Equal(expected, Check(Case(name).Replace("\r\n", "\n")));     // as most mbox files have it
    }

    [Theory]
    [InlineData("Hi.\r\n\r\nWe lost the game. Are you hungry yet?\r\n\r\nJoe.\r\n", "dkim Unavailable")]
    [InlineData("Hi.\r\n\r\nWe lost the game. Are you hungry yet?\r\n\r\nJoe.\r\n\r\n\r\n", "dkim Unavailable")]      // empty lines at the end do not count
    [InlineData("Hi.\r\n\r\nWe lost the game.  Are you hungry yet?\r\n\r\nJoe.\r\n", "dkim Invalid")]
    public void TheExampleOfTheDkimStandard_HasTheHashThatItPrints(string body, string expected) =>       // RFC 6376, appendix A
        Assert.Equal(expected, Check("DKIM-Signature: v=1; a=rsa-sha256; s=brisbane; d=example.com;\r\n c=simple/simple; q=dns/txt; i=joe@example.com;\r\n h=Received : From : To : Subject : Date : Message-ID;\r\n" +
            " bh=2jUSOH9NhtVGCQWNr9BrIAPreKQjO6Sn7XIkfJVOzv8=;\r\n b=AuUoFEfDxTDkHlLXSZEpZj79LICEps6eda7W3deTVFOk4yAUoqOB;\r\nFrom: Joe SixPack <joe@example.com>\r\n\r\n" + body));

    [Fact]
    public void ABadSignatureBelowAGoodOne_Counts()
    {
        using RSA key = RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=Synthetic", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddYears(-1), DateTimeOffset.UtcNow.AddYears(1));
        string Sign(string part, bool opaque = false)
        {
            var cms = new System.Security.Cryptography.Pkcs.SignedCms(new System.Security.Cryptography.Pkcs.ContentInfo(Encoding.Latin1.GetBytes(part)), detached: !opaque);
            cms.ComputeSignature(new System.Security.Cryptography.Pkcs.CmsSigner(certificate));
            return Convert.ToBase64String(cms.Encode(), Base64FormattingOptions.InsertLineBreaks);
        }
        string Signed(string part, string mark, string protocol = " protocol=\"application/pkcs7-signature\";") => $"Content-Type: multipart/signed;{protocol} boundary={mark}\r\n\r\n--{mark}\r\n{part}\r\n--{mark}\r\n" +
            $"Content-Type: application/pkcs7-signature; name=smime.p7s\r\nContent-Transfer-Encoding: base64\r\n\r\n{Sign(part)}\r\n--{mark}--\r\n";
        const string text = "Content-Type: text/plain\r\n\r\nPay 100\r\n";
        string good = Signed(text, "in"), bad = Change(good, "Pay 100", "Pay 900"), from = "From: a@example.com\r\n";
        Assert.Equal("smime Verified", Check(from + Signed(good, "out")));
        Assert.Equal("smime Invalid", Check(from + Signed(bad, "out")));
        Assert.Equal("smime Invalid", Check(from + "Content-Type: application/pkcs7-mime; smime-type=signed-data; name=smime.p7m\r\nContent-Transfer-Encoding: base64\r\n\r\n" + Sign(bad, opaque: true) + "\r\n"));
        // The type of the second part says it as well.
        Assert.Equal("smime Verified", Check(from + Signed(text, "in", "")));
    }

    [Fact]
    public void ChangedContent_IsNotVerified()
    {
        Assert.Equal("smime Invalid", Check(Change(Case("smime-signed"), "1,250.00", "9,250.00")));
        Assert.Equal("dkim Invalid", Check(Change(Case("dkim"), "Two  spaces", "Two spaces")));
        Assert.Equal("pgp Unavailable", Check(Change(Case("pgp-signed"), "1,250.00", "9,250.00")));
    }

    [Fact]
    public void SignatureThatCannotBeRead_IsNotCalledInvalid()
    {
        string mail = Case("smime-signed");
        int at = mail.IndexOf("smime.p7s\"\r\nContent-Transfer", StringComparison.Ordinal);
        at = mail.IndexOf("\r\n\r\n", at, StringComparison.Ordinal) + 4;
        Assert.Equal("smime Unavailable", Check(mail[..at] + "AAAA" + mail[(at + 4)..]));
        Assert.Equal("dkim Unavailable", Check("DKIM-Signature: v=1; a=rsa-sha999; bh=AAAA; b=AAAA\r\nSubject: x\r\n\r\ntext\r\n"));
    }

    [Theory]
    [InlineData("relaxed", "a \t b  \r\n\r\nc\r\n\r\n\r\n", "a b\r\n\r\nc\r\n")]
    [InlineData("relaxed", " \r\n\t\r\n", "")]
    [InlineData("relaxed", "no end", "no end\r\n")]
    [InlineData("simple", "a \t b  \r\n\r\n\r\n", "a \t b  \r\n")]
    [InlineData("simple", "", "\r\n")]
    [InlineData("simple", "\r\n\r\n", "\r\n")]
    public void Body_IsHashedAsTheStandardSays(string way, string body, string canonical)
    {
        string hash = Convert.ToBase64String(SHA256.HashData(Encoding.Latin1.GetBytes(canonical)));
        string mail = $"DKIM-Signature: v=1; a=rsa-sha256; c=relaxed/{way}; bh={hash[..20]}\r\n\t {hash[20..]}; b=AAAA\r\nSubject: x\r\n\r\n";
        Assert.Equal("dkim Unavailable", Check(mail + body));
        Assert.Equal("dkim Invalid", Check(mail + body + "x"));
    }

    [Fact]
    public void Body_CanBeSignedUpToALength()
    {
        string hash = Convert.ToBase64String(SHA256.HashData("signed\r\n"u8));
        string mail = $"DKIM-Signature: v=1; a=rsa-sha256; bh={hash}; l=8; b=AAAA\r\nSubject: x\r\n\r\n";
        Assert.Equal("dkim Unavailable", Check(mail + "signed\r\nfooter of a list\r\n"));
        Assert.Equal("dkim Invalid", Check(mail + "sign\r\n"));
    }

    [Fact]
    public void OneFittingSignatureOfSeveral_IsEnoughForTheContent()
    {
        string good = Convert.ToBase64String(SHA256.HashData("text\r\n"u8)), other = Convert.ToBase64String(SHA256.HashData("other\r\n"u8));
        Assert.Equal("dkim Unavailable", Check($"DKIM-Signature: a=rsa-sha256; bh={other}; b=A\r\nDKIM-Signature: a=rsa-sha256; bh={good}; b=A\r\n\r\ntext\r\n"));
    }
}
