// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>Signed and encrypted mail, through a real PST and back. A signature holds only while every byte stays.</summary>
[Collection("Alone")]
public class ProtectedMailRoundTripTests
{
    private const string Signed = "IPM.Note.SMIME.MultipartSigned", Cms = "IPM.Note.SMIME";
    private const string Text = "Content-Type: text/plain; charset=utf-8; format=flowed\nContent-Transfer-Encoding: 8bit\n\nBl\u00e5b\u00e6r and a trailing space \n\n\n";
    private static readonly string Data = Convert.ToBase64String(Enumerable.Range(0, 3000).Select(i => (byte)(i * 7)).ToArray());
    private static string Wrapped(int length) => string.Concat(Data.Chunk(length).Select(c => new string(c) + "\n"));
    private static string File(int length = 76) => "Content-Type: application/pdf; name=\"a.pdf\"\nContent-Description: The offer\nContent-Disposition: attachment; filename=\"a.pdf\"\nContent-Transfer-Encoding: base64\n\n" + Wrapped(length);
    private const string Pgp = "Content-Type: application/pgp-signature; name=\"signature.asc\"\nContent-Description: OpenPGP digital signature\n\n-----BEGIN PGP SIGNATURE-----\n\niQEz\n=abcd\n-----END PGP SIGNATURE-----\n";
    private const string Smime = "Content-Type: application/pkcs7-signature; name=\"smime.p7s\"\nContent-Transfer-Encoding: base64\n\nMA0GCSqGSIb3DQEHAqAA\n";

    private static string Multi(string type, string boundary, params string[] parts) =>
        $"Content-Type: multipart/{type}; boundary=\"{boundary}\"\n\n" + string.Concat(parts.Select(p => $"--{boundary}\n{p}\n")) + $"--{boundary}--\n";
    private static string PgpSigned(string content) => Multi("signed; micalg=pgp-sha256; protocol=\"application/pgp-signature\"", "s", content, Pgp);
    private static string SmimeSigned(string content) => Multi("signed; protocol=\"application/pkcs7-signature\"; micalg=sha-256", "s", content, Smime);
    private static readonly string Encrypted = Multi("encrypted; protocol=\"application/pgp-encrypted\"", "e",
        "Content-Type: application/pgp-encrypted\nContent-Description: PGP/MIME version identification\n\nVersion: 1\n",
        "Content-Type: application/octet-stream; name=\"encrypted.asc\"\nContent-Disposition: inline; filename=\"encrypted.asc\"\n\n-----BEGIN PGP MESSAGE-----\n\n" + Wrapped(64) + "-----END PGP MESSAGE-----\n");
    private const string Footer = "Content-Type: text/plain; charset=utf-8\n\n_____\nList footer\n";
    private const string Mail = "Content-Type: message/rfc822\n\nSubject: Inside\nMessage-ID: <i@example.com>\nMIME-Version: 1.0\nContent-Type: text/plain\n\nold text\n";

    /// <summary>The mail, its class in the PST, and what must come back byte for byte.</summary>
    public static TheoryData<string, string, string> Mails()
    {
        var data = new TheoryData<string, string, string>();
        void Add(string mail, string type, string? exact = null) => data.Add(mail, type, exact ?? mail[(mail.IndexOf("\n\n") + 2)..]);
        Add(SmimeSigned(Text), Signed);
        Add(PgpSigned(Text), Signed);
        Add(PgpSigned(Multi("mixed", "m", Text, File())).Replace("\"s\"\n\n", "\"s\"\n\nThis is an OpenPGP/MIME signed message (RFC 4880 and 3156)\n"), Signed);
        Add(PgpSigned(Multi("mixed; protected-headers=\"v1\"", "m", Text, Mail)), Signed);   // Thunderbird writes this parameter
        Add("Content-Type: application/pkcs7-mime; smime-type=enveloped-data; name=\"smime.p7m\"\nContent-Transfer-Encoding: base64\nContent-Disposition: attachment; filename=\"smime.p7m\"\nContent-Description: S/MIME Encrypted Message\n\nMA0GCSqGSIb3DQEHA6AA\n", Cms);
        Add("Content-Type: application/x-pkcs7-mime; smime-type=signed-data; name=\"smime.p7m\"\nContent-Transfer-Encoding: base64\n\nMA0GCSqGSIb3DQEHAqAA\n", Cms);
        Add(Encrypted, "IPM.Note");
        foreach (string inner in new[] { PgpSigned(Text), SmimeSigned(Multi("mixed", "x", Text, File())), PgpSigned(File(64)), Encrypted })
            Add(Multi("mixed", "list", inner, Footer), "IPM.Note", inner);
        Add(Multi("signed; micalg=pgp-sha256; protocol=\"application/pgp-signature\"", "s", Text, Pgp, Footer), "IPM.Note");   // a list put its footer inside
        Add(Multi("signed", "s", Text, Pgp), "IPM.Note");   // nothing says what kind of signature it is
        return data;
    }

    private static string Lf(string text) => text.ReplaceLineEndings("\n");

    [Theory, MemberData(nameof(Mails))]
    public void ProtectedBytes_AreTheSame(string mail, string type, string exact)
    {
        foreach (string end in new[] { "\n", "\r\n" })
            Convert_(mail, end, (parsed, pst, export) =>
            {
                Assert.Empty(parsed.Warnings ?? []);
                PSTFile file = new(pst, FileAccess.Read);
                try
                {
                    MessageObject stored = file.TopOfPersonalFolders.FindChildFolder("Inbox").GetMessage(0);
                    Assert.Equal(type, stored.PC.GetStringProperty(PropertyID.PidTagMessageClass));
                    if (type == Signed)
                    {
                        PropertyContext entity = stored.GetAttachmentObject(0).PC;
                        Assert.Equal((1, "multipart/signed", null), (stored.AttachmentCount, entity.GetStringProperty(PropertyID.PidTagAttachMimeTag), entity.GetStringProperty(PropertyID.PidTagAttachLongFilename)));
                        string held = Encoding.UTF8.GetString(entity.GetBytesProperty(PropertyID.PidTagAttachData));
                        Assert.StartsWith("MIME-Version: 1.0\r\nContent-Type: multipart/signed;", held);
                        Assert.Equal(held.Count(c => c == '\n'), held.Split("\r\n").Length - 1);   // a signature is over CRLF
                    }
                }
                finally { file.CloseFile(); }
                var (report, back) = export();
                Assert.Empty(report.Warnings.Select(w => w.ToString()));
                Assert.Contains(exact.TrimEnd('\n'), back);
            });
    }

    /// <summary>The copy in the note names the files of the PST instead of holding them a second time.</summary>
    [Fact]
    public void ExactCopy_DoesNotHoldTheFiles()
    {
        foreach (string mail in new[] { Encrypted, Multi("mixed", "list", PgpSigned(Multi("mixed", "x", Text, File())), Footer) })
            Convert_(mail, "\n", (parsed, _, _) => Assert.InRange(parsed.Message!.Layout!.Length, 100, 1500));
    }

    /// <summary>Another program changed the text and left the signed copy. The change must not be hidden behind it.</summary>
    [Fact]
    public void TextChangedBesideTheSignedCopy_IsReported()
    {
        Convert_(PgpSigned(Text), "\n", (_, pst, export) =>
        {
            Change(pst, note => note.Body = "Changed text");
            var (report, back) = export();
            Assert.Contains("smime-text-changed", report.Issues.Select(i => i.Code));
            Assert.Contains("Changed text", back);
            Assert.DoesNotContain("multipart/signed; micalg", back[..back.IndexOf("Changed text")]);
        });
    }

    /// <summary>What Outlook makes of a signed mail that is edited: an ordinary one, without a word about the old signature.</summary>
    [Fact]
    public void EditedSignedMail_IsNotExportedAsSigned()
    {
        Convert_(Multi("mixed", "list", PgpSigned(Text), Footer), "\n", (_, pst, export) =>
        {
            Change(pst, note => note.Body = "Edited in Outlook");
            var (_, back) = export();
            Assert.Contains("Edited in Outlook", back);
            Assert.DoesNotContain("multipart/signed", back);
            Assert.DoesNotContain("List footer", back);
        });
    }

    /// <summary>A note is only data in a file that anybody can write. A bad one must not stop, slow or change the export.</summary>
    [Theory]
    [InlineData("b{0}f0+1:0.0.0")]                   // the note claims a file that is not in the mail
    [InlineData("b{0}f0+2147483647")]
    [InlineData("b{0}f2147483647+2147483647")]
    [InlineData("b{0}f0+0:0.0.0")]                   // a file outside its own list
    [InlineData("b{0}f0+0:99999999.0.76")]
    [InlineData("b2147483647f0+0")]
    [InlineData("b{0}f0+0:4294967296.0.0")]
    [InlineData("mixed(t,b{0}f0+0")]
    public void DamagedNote_IsNotFollowed(string tree)
    {
        Convert_(PgpSigned(Text).Replace("signed;", "mixed;"), "\n", (parsed, _, _) =>
        {
            string crafted = Crafted, note = string.Format(tree, crafted.Length) + "\n" + crafted, back = "";
            MailMessage message = parsed.Message!;
            message.Attachments.Clear();
            message.Layout = BodyLayout.Note(message.TextBody, message.HtmlBody, [], note);
            Exported(message, (_, mbox) => back = mbox);
            Assert.Contains("and a trailing space", back);
            Assert.DoesNotContain("CRAFTED", back[..(back.IndexOf("X-ContinuMail-Original") is >= 0 and var at ? at : back.Length)]);
        });
    }

    private const string Crafted = "Content-Type: multipart/signed; boundary=\"q\"\r\n\r\n--q\r\n\r\nCRAFTED\r\n--q--\r\n";

    /// <summary>The note says that a file is in the signed part, and it is not. Then it must not be missing without a word.</summary>
    [Fact]
    public void NoteThatClaimsAFile_CannotHideIt()
    {
        Parsed(Multi("mixed", "m", Text, File()), message =>
        {
            message.Layout = BodyMapper.NoteFor(message.TextBody, message.HtmlBody, message.Attachments, new BodyLayout.Group("mixed", [new BodyLayout.Text(false), new BodyLayout.Exact(Crafted, 0, 1, [])]));
            Exported(message, (_, back) =>
            {
                Assert.Contains("a.pdf", back);
                Assert.DoesNotContain("CRAFTED", back);
            });
        });
    }

    /// <summary>Many copies that all name the same large file.</summary>
    [Fact]
    public void NoteThatNamesAFileAgainAndAgain_IsRefusedAtOnce()
    {
        string nodes = string.Join(',', Enumerable.Repeat("b0f0+1:0.0.76", 5000));
        Assert.Null(BodyLayout.TreeOf($"4;0;0;mixed({nodes})"));
        Assert.NotNull(BodyLayout.TreeOf("4;0;0;mixed(b0f0+1:0.0.76,b0f1+2:0.1.76,b0f3+0,b0f3+0)"));
    }

    /// <summary>A scan only measures. It must take the same mails, or one of them ends it for the whole mailbox.</summary>
    [Theory, MemberData(nameof(Mails))]
    public void Scan_TakesTheMailToo(string mail, string type, string exact)
    {
        Assert.Contains(exact, mail);
        string path = Path.GetTempFileName();
        try
        {
            System.IO.File.WriteAllText(path, "From - Mon Jan 01 00:00:00 2024\nX-Mozilla-Status: 0001\nFrom: a@example.com\nSubject: x\nMIME-Version: 1.0\n" + mail);
            ParseResult found = Assert.Single(new MboxParser(measureOnly: true, rawSpillThreshold: 4L << 20).Parse(path));
            Assert.NotNull(found.Message);
            Assert.Equal(type, found.Message.MessageClass);
            Assert.Empty(found.Warnings ?? []);
        }
        finally { System.IO.File.Delete(path); }
    }

    /// <summary>The mapper repairs types and names. The signed bytes must stay as they are, wrong or not.</summary>
    [Theory]
    [InlineData("Content-Type: text\n\nHello\n")]
    [InlineData("Content-Type: text; charset=utf-8\n\nHello\n")]
    [InlineData("Content-Type: text,plain\n\nHello\n")]
    [InlineData("Content-Type: text/plain/x\n\nHello\n")]
    [InlineData("Content-Type: ;\n\nHello\n")]
    [InlineData("Content-Type: application/pdf; name=\"bl\u00e5.pdf\"\n\nHello\n")]
    public void SignedBytes_AreNotRepaired(string part)
    {
        foreach (bool list in new[] { false, true })
        {
            string signed = PgpSigned(part);
            Convert_(list ? Multi("mixed", "list", signed, Footer) : signed, "\n", (parsed, _, export) =>
            {
                Assert.DoesNotContain(parsed.Warnings ?? [], w => w.Contains("signed or encrypted"));
                string back = export().Mbox;
                Assert.Contains(signed[(signed.IndexOf("\n\n") + 2)..].TrimEnd('\n'), back);
            }, Encoding.Latin1);
        }
    }

    /// <summary>Outlook never stores a text beside such a mail, so one that is there is from another program.</summary>
    [Fact]
    public void TextBesideAnEncryptedMail_IsExported()
    {
        foreach (string more in new[] { "", "Content-Description: S/MIME Encrypted Message\n" })
            Convert_("Content-Type: application/pkcs7-mime; smime-type=enveloped-data; name=\"smime.p7m\"\nContent-Transfer-Encoding: base64\n" + more + "\nMA0GCSqGSIb3DQEHA6AA\n", "\n", (_, pst, export) =>
            {
                Change(pst, note => note.Body = "Changed by hand");
                var (report, back) = export();
                Assert.Contains("Changed by hand", back);
                Assert.Contains("smime.p7m", back);
                Assert.Contains("not the one that was protected", report.Warnings[0]);
                Assert.InRange(report.Warnings.Count, 1, 2);   // the note about the arrangement cannot be used then
            });
    }

    /// <summary>An ordinary mail that still has the note of the signed one, with everything in it.</summary>
    [Fact]
    public void NoteOfASignedMail_OnAnOrdinaryOne_IsNoLoss()
    {
        Parsed(Multi("mixed", "m", Text, File()), message =>
        {
            message.Layout = ProtectedMail.NoteOf("other text", null);
            Exported(message, (report, back) => { Assert.Empty(report.Warnings); Assert.Contains("a.pdf", back); });
        });
    }

    [Theory]
    [InlineData("Content-Type: text/plain; charset=utf-8; name=\"message.txt\"\n\nHello\n")]
    [InlineData("Content-Type: text/plain; charset=utf-8\nContent-Disposition: inline; filename=\"message.txt\"\n\nHello\n")]
    [InlineData("Content-Type: text/html; charset=utf-8; name=\"message.html\"\n\n<p>Hello</p>\n")]
    public void NamedTextInASignedMail_IsNoChange(string part)
    {
        Convert_(PgpSigned(part), "\n", (parsed, _, _) => Assert.Empty(parsed.Warnings ?? []));
    }

    /// <summary>Outlook could not read it, so the user gets the files.</summary>
    [Fact]
    public void SignedMailThatIsCutOff_KeepsItsFilesInReach()
    {
        Convert_(PgpSigned(Multi("mixed", "m", Text, File())).Replace("--s--\n", ""), "\n", (parsed, _, export) =>
        {
            Assert.Null(parsed.Message!.Protected);
            Assert.Equal(["a.pdf", "signature.asc"], parsed.Message.Attachments.Select(a => a.FileName));
            Assert.Contains("cut off", Assert.Single(parsed.Warnings!));
            Assert.DoesNotContain("--s--", export().Mbox);   // the bytes are still those that were signed
        });
    }

    /// <summary>The memory follows the text of the mail, not its files.</summary>
    [Fact]
    public void LargeEncryptedMail_IsNotHeldInMemory()
    {
        string line = new string('a', 76) + "\n", mail = Encrypted.Replace("-----END PGP MESSAGE-----", string.Concat(Enumerable.Repeat(line, 600_000)) + "-----END PGP MESSAGE-----");
        string path = Path.GetTempFileName();
        try
        {
            System.IO.File.WriteAllText(path, "From - Mon Jan 01 00:00:00 2024\nX-Mozilla-Status: 0001\nFrom: a@example.com\nSubject: x\nMIME-Version: 1.0\n" + mail);
            long size = mail.Length;
            mail = "";
            var parser = new MboxParser(tempFileThresholdBytes: 1 << 20, rawSpillThreshold: 4L << 20);
            long before = GC.GetTotalAllocatedBytes();
            ParseResult parsed = Assert.Single(parser.Parse(path));
            long used = GC.GetTotalAllocatedBytes() - before;
            foreach (MailAttachment file in parsed.Message!.OwnedFiles) file.Content.Dispose();
            Assert.Empty(parsed.Warnings ?? []);
            Assert.InRange(used, 0, size);
        }
        finally { System.IO.File.Delete(path); }
    }

    /// <summary>The mail reader stops at a header field over 16 KB. One such field must not end the export of a mailbox.</summary>
    [Fact]
    public void NoteWithAVeryLongField_DoesNotStopTheExport()
    {
        Convert_(Multi("mixed", "m", Text, File()), "\n", (parsed, _, _) =>
        {
            MailMessage message = parsed.Message!;
            string field = "Content-Description: " + new string('a', 100_000) + "\n";
            message.Attachments.Clear();
            message.Layout = BodyLayout.Note(message.TextBody, message.HtmlBody, [], $"tx{field.Length}\n{field}");
            Exported(message, (_, back) => Assert.Contains("and a trailing space", back));
        });
    }

    private static void Parsed(string mail, Action<MailMessage> use)
    {
        string path = Path.GetTempFileName();
        try
        {
            System.IO.File.WriteAllText(path, "From - Mon Jan 01 00:00:00 2024\nX-Mozilla-Status: 0001\nFrom: a@example.com\nSubject: x\nMIME-Version: 1.0\n" + mail);
            use(Assert.Single(new MboxParser().Parse(path)).Message!);
        }
        finally { System.IO.File.Delete(path); }
    }

    private static void Exported(MailMessage message, Action<ExportReport, string> check)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, [new PlannedMessage { TargetFolderPath = ["Inbox"], Message = message }], dir.FullName, new ConversionReport()));
            var export = new PstExportRunner().Run(pst, Path.Combine(dir.FullName, "out"), false);
            check(export, Lf(System.IO.File.ReadAllText(Assert.Single(export.MboxFiles))));
        }
        finally { dir.Delete(true); }
    }

    private static void Change(string pst, Action<Note> change)
    {
        PSTFile file = new(pst, FileAccess.ReadWrite);
        try
        {
            file.BeginSavingChanges();
            PSTFolder folder = file.TopOfPersonalFolders.FindChildFolder("Inbox");
            Note note = Note.GetNote(file, folder.GetMessage(0).NodeID);
            change(note);
            note.SaveChanges();
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
    }

    private static void Convert_(string mail, string end, Action<ParseResult, string, Func<(ExportReport Report, string Mbox)>> check, Encoding? encoding = null)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string source = Path.Combine(dir.FullName, "source");
            System.IO.File.WriteAllText(source, ("From - Mon Jan 01 00:00:00 2024\nX-Mozilla-Status: 0001\nFrom: a@example.com\nSubject: x\nDate: Tue, 05 Mar 2024 10:41:00 +0100\nMIME-Version: 1.0\n" + mail).Replace("\n", end), encoding ?? new UTF8Encoding(false));
            ParseResult parsed = Assert.Single(new MboxParser().Parse(source));
            var report = new ConversionReport();
            string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, [new PlannedMessage { TargetFolderPath = ["Inbox"], Message = parsed.Message! }], dir.FullName, report));
            check(parsed, pst, () =>
            {
                var export = new PstExportRunner().Run(pst, Path.Combine(dir.FullName, "out"), false);
                return (export, Lf(System.IO.File.ReadAllText(Assert.Single(export.MboxFiles), encoding ?? Encoding.UTF8)));
            });
        }
        finally { dir.Delete(true); }
    }
}
