// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>
/// A provider signs the header fields and the raw body of a mail (RFC 6376). The field always stays, as history. Whether it
/// still holds is not checked in a conversion, because that takes a key from the network, and nothing says that it does.
/// </summary>
public class DkimRoundTripTests
{
    private static readonly AsymmetricCipherKeyPair Key = NewKey();
    private static AsymmetricCipherKeyPair NewKey()
    {
        var keys = new RsaKeyPairGenerator();
        keys.Init(new KeyGenerationParameters(new SecureRandom(), 2048));
        return keys.GenerateKeyPair();
    }

    /// <summary>Answers with our key, so that nothing goes to the network.</summary>
    private sealed class OurKey : IDnsResolver
    {
        public DnsTxtResponse QueryTxt(string name, CancellationToken token = default) =>
            new(["v=DKIM1; k=rsa; p=" + Convert.ToBase64String(SubjectPublicKeyInfoFactory.CreateSubjectPublicKeyInfo(Key.Public).GetDerEncoded())]);
        public Task<DnsTxtResponse> QueryTxtAsync(string name, CancellationToken token = default) => Task.FromResult(QueryTxt(name, token));
    }

    private const string Plain = "Content-Type: text/plain; charset=utf-8\r\n\r\nThe provider signed  this body.\r\n\r\nTwo  spaces count.\r\n";

    private static string Sign(string content, DkimCanonicalizationAlgorithm how)
    {
        var mail = MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes("From: a@example.com\r\nTo: b@example.org\r\nSubject: Signed\r\nDate: Tue, 05 Mar 2024 10:15:00 +0100\r\nMessage-ID: <d@example.com>\r\nMIME-Version: 1.0\r\n" + content)));
        new DkimSigner(Key.Private, "example.com", "test") { HeaderCanonicalizationAlgorithm = how, BodyCanonicalizationAlgorithm = how }
            .Sign(mail, new[] { HeaderId.From, HeaderId.To, HeaderId.Subject, HeaderId.Date, HeaderId.MessageId });
        using var bytes = new MemoryStream();
        mail.WriteTo(new FormatOptions { NewLineFormat = NewLineFormat.Dos }, bytes);
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static bool Holds(string mail)
    {
        var message = MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(mail)));
        return new DkimVerifier(new OurKey()).Verify(message, message.Headers[message.Headers.IndexOf(HeaderId.DkimSignature)]).Status == DkimSignatureStatus.Pass;
    }

    private static (string Mail, string Report) ThereAndBack(string mail, Action<MailMessage>? change = null)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string source = Path.Combine(dir.FullName, "source");
            File.WriteAllText(source, "From - Mon Jan 01 00:00:00 2024\r\nX-Mozilla-Status: 0001\r\n" + mail);
            ParseResult parsed = Assert.Single(new MboxParser().Parse(source));
            change?.Invoke(parsed.Message!);
            var report = new ConversionReport();
            string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, [new PlannedMessage { TargetFolderPath = ["Inbox"], Message = parsed.Message! }], dir.FullName, report));
            var export = new PstExportRunner().Run(pst, Path.Combine(dir.FullName, "out"), false);
            string box = File.ReadAllText(Assert.Single(export.MboxFiles)).ReplaceLineEndings("\n");
            string back = box[(box.IndexOf('\n') + 1)..];
            if (back.EndsWith("\n\n")) back = back[..^1];   // the empty line between two mails
            return (back.ReplaceLineEndings("\r\n"), string.Join('\n', (parsed.Warnings ?? []).Concat(report.Warnings.Select(w => w.Reason)).Concat(export.Warnings)));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(DkimCanonicalizationAlgorithm.Simple)]
    [InlineData(DkimCanonicalizationAlgorithm.Relaxed)]
    public void Dkim_UnchangedMail(DkimCanonicalizationAlgorithm how)
    {
        string signed = Sign(Plain, how);
        Assert.True(Holds(signed));
        var (back, _) = ThereAndBack(signed);
        Assert.True(Holds(back), back);
    }

    [Fact]
    public void Dkim_EditedMail_IsNotCalledValid()
    {
        var (back, report) = ThereAndBack(Sign(Plain, DkimCanonicalizationAlgorithm.Relaxed), m => m.TextBody = "Edited in Outlook\r\n");
        Assert.Contains("DKIM-Signature: ", back);
        Assert.False(Holds(back));
        Assert.DoesNotContain("valid", back + report);
        Assert.DoesNotContain("dkim=", back);
    }

    [Fact]
    public void Dkim_WithoutKey_IsNotChecked()
    {
        var (back, report) = ThereAndBack(Sign(Plain, DkimCanonicalizationAlgorithm.Relaxed).Replace("d=example.com", "d=nobody.example.com"));
        Assert.Contains("d=nobody.example.com", back);
        Assert.Equal("", report);
    }
}
