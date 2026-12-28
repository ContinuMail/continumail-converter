// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>An unchanged mail comes back byte for byte. After any change of it in Outlook the old one never does.</summary>
public class OriginalBytesTests
{
    private static readonly string File1 = Lines(Convert.ToBase64String(Enumerable.Range(0, 3000).Select(i => (byte)(i * 31 % 251)).ToArray()), 72);

    private static string Lines(string text, int size) => string.Join('\n', text.Chunk(size).Select(c => new string(c)));

    private const string Fields = "Received: from mail.example.com\n\tby mx.example.org; Tue, 05 Mar 2024 10:42:00 +0100\nFROM:  \"Example, Anna\"   <anna@example.com>\nTo: bo@example.org,\n Cara <cara@example.org>\nBcc: dan@example.org\n" +
        "Subject:   odd   spacing =?utf-8?q?and_=C3=A6?=\nDate: Tue, 5 Mar 2024 10:41:00 +0100 (CET)\nMessage-ID: <x1@example.com>\nX-Odd:no space\nX-Odd: twice\n";
    private static readonly string Mail = Fields + "Content-Type: multipart/mixed;\n  boundary=\"b\"\n\npreamble\n--b\nContent-Type: text/plain; charset=iso-8859-1\nContent-Transfer-Encoding: quoted-printable\n\n" +
        "Pay 5000 to account A=2E \nFrom here\n>From there\n--b\nContent-Type: application/pdf; name=x.pdf\nContent-Transfer-Encoding: base64\n\n" + File1 + "\n--b\nContent-Type: text/plain; name=small.txt\nContent-Disposition: attachment\n\nsmall\n--b--\nepilogue\n";

    internal sealed record Result(byte[] Mbox, ExportReport Report, ConversionReport Import, List<string> Pst)
    {
        /// <summary>What the import held against the mail when it read it, before any PST was written.</summary>
        internal List<string> Reading { get; init; } = [];
        internal string Text => Encoding.Latin1.GetString(Mbox);
        /// <summary>The first mail, as a program finds it, without the state of the mailbox.</summary>
        internal string First => string.Join('\n', Text.Split('\n').Skip(1).Where(l => !l.StartsWith("X-Mozilla-Status") && !l.StartsWith("X-Mozilla-Keys")));
    }

    internal static Result RoundTrip(string mail, Action<PSTFile, Note>? inOutlook = null, string end = "\n", bool keep = true)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string source = Path.Combine(dir.FullName, "source");
            string escaped = string.Concat(("From - Mon Jan 01 00:00:00 2024\nX-Mozilla-Status: 0001\nX-Mozilla-Status2: 00000000\n" + mail).Split('\n').Select((l, i) => (i > 0 && l.TrimStart('>').StartsWith("From ") ? ">" : "") + l + "\n"));
            File.WriteAllText(source, escaped.Replace("\n", end), Encoding.Latin1);
            var parsed = Assert.Single(new MboxParser(keepOriginals: keep).Parse(source));
            var import = new ConversionReport();
            string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, new[] { new PlannedMessage { TargetFolderPath = new[] { "Inbox" }, Message = parsed.Message! } }, dir.FullName, import));
            if (inOutlook is not null)
            {
                var file = new PSTFile(pst, FileAccess.ReadWrite);
                try
                {
                    file.BeginSavingChanges();
                    var note = Note.GetNote(file, file.TopOfPersonalFolders.FindChildFolder("Inbox").GetMessage(0).NodeID);
                    inOutlook(file, note);
                    note.SaveChanges();
                    file.EndSavingChanges();
                }
                finally { file.CloseFile(); }
            }
            var report = new PstExportRunner().Run(pst, Path.Combine(dir.FullName, "out"), false);
            return new(File.ReadAllBytes(Assert.Single(report.MboxFiles)), report, import, []) { Reading = parsed.Warnings.Classified().Where(w => w.Origin == IssueOrigin.Converter).Select(w => w.Code).ToList() };
        }
        finally { dir.Delete(true); }
    }

    // As an mbox file has it.
    internal static string Escaped(string mail) => string.Concat(mail.TrimEnd('\n').Split('\n').Select(l => (l.TrimStart('>').StartsWith("From ") ? ">" : "") + l + "\n")) + "\n";

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void AnUnchangedMail_ComesBackByteForByte(string end)
    {
        Result back = RoundTrip(Mail, end: end);
        Assert.Equal(Escaped(Mail).Replace("\n", end), back.First);
        Assert.Equal((1, 0), (back.Report.OriginalsReturned, back.Report.ChangedSinceImport));
        Assert.DoesNotContain(back.Report.Issues, i => i.Code is "content-changed" or "readback-mismatch");
    }

    // The two are in the other order in the PST, because Outlook shows the first one with the ID.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TwoPicturesWithOneId_ComeBackInTheirOrder(bool keep)
    {
        string Picture(string name, int step) => $"--b\nContent-Type: image/png; name={name}\nContent-Transfer-Encoding: base64\nContent-ID: <x@example.com>\nContent-Disposition: inline; filename={name}\n\n"
            + Lines(Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. Enumerable.Range(0, 3000).Select(i => (byte)(i * step % 251))]), 72) + "\n";
        string mail = Fields + "MIME-Version: 1.0\nContent-Type: multipart/related; boundary=b\n\n--b\nContent-Type: text/html; charset=utf-8\n\n<p>x</p><img src=\"cid:x@example.com\">\n" + Picture("red.png", 31) + Picture("blue.png", 37) + "--b--\n";
        Result back = RoundTrip(mail, keep: keep);
        if (keep) Assert.Equal(Escaped(mail), back.First);
        Assert.InRange(back.First.IndexOf("red.png", StringComparison.Ordinal), 0, back.First.IndexOf("blue.png", StringComparison.Ordinal));
        Assert.DoesNotContain(back.Report.Issues, i => i.Code is "content-changed" or "readback-mismatch" or "inline-picture-not-shown" or "stored-value-unverified");
        Assert.Empty(back.Import.Issues);
    }

    // The finished file is compared with the raw values of the PST, and the original has them written in its own way.
    [Theory]
    [InlineData("From: anna@example.com\nSubject:   odd   spacing \n\ntext\n")]
    [InlineData("FROM:  \"Example, Anna\"   <anna@example.com>\nSubject: x\n\ntext\n")]
    [InlineData("Subject: =?utf-8?q?and_=C3=A6?=\n\ntext\n")]
    [InlineData("To: bo@example.org,\n Cara <cara@example.org>\nBcc: dan@example.org\nSubject: x\n\ntext\n")]
    [InlineData("Subject: x\nX-Odd:no space\nX-Odd: twice\n\ntext\n")]
    [InlineData("Received: from mail.example.com\n\tby mx.example.org; Tue, 05 Mar 2024 10:42:00 +0100\nSubject: x\nDate: Tue, 5 Mar 2024 10:41:00 +0100 (CET)\n\ntext\n")]
    [InlineData("Subject: x\nContent-Type: text/plain; charset=iso-8859-1\nContent-Transfer-Encoding: quoted-printable\n\nPay to account A=2E \nFrom here =E6\n")]
    [InlineData("Subject: x\n\nFrom here\n>From there\n")]
    [InlineData("Subject: x\nContent-Type: multipart/mixed; boundary=b\n\npreamble\n--b\n\ntext\n--b--\nepilogue\n")]
    [InlineData("Subject: x\nContent-Type: multipart/mixed; boundary=b\n\n--b\n\ntext\n--b\nContent-Type: text/plain; name=small.txt\nContent-Disposition: attachment\n\nsmall\n--b--\n")]
    [InlineData("Subject: x\nContent-Type: text/html\n\n<p>text</p>\n")]
    [InlineData("Subject: x\nContent-Type: multipart/mixed; boundary=wanted\n\n--other\nContent-Type: text/plain\n\ntext\n--other--\n")]
    public void TheOriginal_AgreesWithThePst(string mail)
    {
        Result back = RoundTrip(mail);
        Assert.Equal(Escaped(mail), back.First);
        Assert.Empty(back.Report.Issues);
    }

    // The mail around a signed part, with something before or after it.
    private static string InList(string signed, string before, string after)
    {
        int end = signed.IndexOf("\n\n", StringComparison.Ordinal);
        string head = signed[..(end + 1)], type = System.Text.RegularExpressions.Regex.Match(head, "(?m)^Content-Type:.*\n([ \t].*\n)*").Value;
        return head.Replace(type, "Content-Type: multipart/mixed; boundary=OUT\n") + "\n" + before + "--OUT\n" + type + signed[(end + 1)..] + "\n" + after + "--OUT--\n";
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASignedPartThatIsOnlyQuoted_IsNotWhatIsChecked(bool keep)
    {
        string signed = Signed("smime-signed"), quoted = signed[signed.IndexOf("--sig1\n", StringComparison.Ordinal)..];
        quoted = quoted[..(quoted.IndexOf("\n--sig1", 5, StringComparison.Ordinal) + 8)];
        string mail = InList(signed.Replace("1,250.00", "9,250.00"), "--OUT\nContent-Type: text/plain\n\n" + quoted, "");
        Assert.Equal("smime: 1 invalidBefore", RoundTrip(mail, keep: keep).Report.SignatureText);
    }

    [Fact]
    public void ASignatureInsideAnEditedMail_IsStillReported()
    {
        string mail = InList(Signed("smime-signed"), "", "--OUT\nContent-Type: text/plain\n\nfooter\n");
        Assert.Equal("smime: 1 verified", RoundTrip(mail).Report.SignatureText);
        Assert.Equal("smime: 1 changedInOutlook", RoundTrip(mail, (_, note) => note.Body = "Another text.").Report.SignatureText);
    }

    // A damaged value is not an edit, and nobody may be told so. The mail itself is whole.
    [Theory]
    [InlineData(1)]          // the mark at its start
    [InlineData(10)]         // the seal
    [InlineData(45)]         // the hash
    [InlineData(76)]         // the lengths
    [InlineData(-20)]        // the bytes
    public void ADamagedOriginal_IsCalledDamaged(int at)
    {
        Result back = RoundTrip(Mail, (_, note) =>
        {
            byte[] value = note.PC.GetBytesProperty(Mail2Pst.Core.Parsing.Mime.KeptSource.Property);
            value[at < 0 ? value.Length + at : at] ^= 0x55;
            note.PC.SetBytesProperty(Mail2Pst.Core.Parsing.Mime.KeptSource.Property, value);
        });
        Assert.Equal((0, 0, 1), (back.Report.OriginalsReturned, back.Report.ChangedSinceImport, back.Report.OriginalsDamaged));
        Assert.Equal(("original-damaged", IssueOrigin.Source), Assert.Single(back.Report.Issues.Select(i => (i.Code, i.Origin))));
        Assert.Contains("Pay 5000 to account A", back.Text);
    }

    [Fact]
    public void ADamagedOriginalInside_IsCalledDamagedToo()
    {
        const string two = "From: a@example.com\nSubject: outer\nContent-Type: multipart/mixed; boundary=m\n\n--m\n\nouter text\n--m\nContent-Type: message/rfc822\n\nFrom: c@example.com\nSubject: inner\nX-Odd:inside\n\ninner text\n--m--\n";
        Result Inside(Action<MessageObject> change) => RoundTrip(two, (_, note) =>
        {
            AttachmentObject file = note.GetAttachmentObject(0);
            MessageObject inner = file.OpenMessage();
            change(inner);
            inner.SaveChanges();
            file.StoreMessage(inner);
            file.SaveChanges(note.SubnodeBTree);
        });
        Result damaged = Inside(inner =>
        {
            byte[] value = inner.PC.GetBytesProperty(Mail2Pst.Core.Parsing.Mime.KeptSource.Property);
            value[^20] ^= 0x55;
            inner.PC.SetBytesProperty(Mail2Pst.Core.Parsing.Mime.KeptSource.Property, value);
        }), edited = Inside(inner => inner.PC.SetStringProperty(PropertyID.PidTagBody, "other"));
        Assert.Equal((0, 0, 1), (damaged.Report.OriginalsReturned, damaged.Report.ChangedSinceImport, damaged.Report.OriginalsDamaged));
        Assert.Equal((0, 1, 0), (edited.Report.OriginalsReturned, edited.Report.ChangedSinceImport, edited.Report.OriginalsDamaged));
    }

    // Old and careless programs name no character set, or a wrong one. The import finds the right one, and so must the check.
    [Theory]
    [InlineData("X-Old: Gr\u00f8n\n\ntext\n")]
    [InlineData("X-Old: Gr\u00c3\u00b8n\n\ntext\n")]
    [InlineData("Subject: Gr\u00f8n\n\ntext\n")]
    [InlineData("Subject: Gr\u00f8n =?utf-8?q?=C3=A6?=\n\ntext\n")]
    [InlineData("Subject: =?utf-8?Q?=E6?= =?foo?Q?a?=\n\ntext\n")]
    [InlineData("Subject: =?utf-7?Q?+AOY-?=\n\ntext\n")]
    [InlineData("Subject: 1\u009696 \u0093quoted\u0094\n\ntext\n")]
    [InlineData("Received: from \u00e6 by mx.example.org; Tue, 05 Mar 2024 10:42:00 +0100\n\ntext\n")]
    [InlineData("To: S\u00f8ren <s@example.org>, \"\u00c5se\" <aa@example.org>\n\ntext\n")]
    [InlineData("Reply-To: S\u00f8ren <s@example.org>\nSender: \u00c5se <aa@example.org>\n\ntext\n")]
    [InlineData("X-Return: a\rb\n\ntext\n")]
    [InlineData("Content-Type: text/plain; charset=us-ascii; format=flowed; delsp=yes\n\nabc \ndef\n")]
    [InlineData("Content-Type: text/plain; charset=iso-8859-1\n\nit\u0092s\n")]
    [InlineData("Content-Type: text/plain; charset=us-ascii\n\nGr\u00f8n\n")]
    [InlineData("Content-Type: text/plain; charset=utf-8\n\nGr\u00f8n\n")]
    [InlineData("Content-Type: text/plain; charset=nonsense\n\nGr\u00f8n\n")]
    [InlineData("Content-Type: text/html\n\n<meta charset=windows-1252><p>\u0093Gr\u00f8n\u0094</p>\n")]
    [InlineData("Content-Type: text/html; charset=us-ascii\n\n<p>Gr\u00f8n</p>\n")]
    [InlineData("Content-Type: multipart/mixed; boundary=b\n\n--b\nContent-Type: text/plain; charset=us-ascii\n\nGr\u00f8n\n--b\nContent-Type: text/plain; charset=utf-8\n\nBl\u00e5\n--b--\n")]
    [InlineData("Content-Type: multipart/mixed; boundary=b\n\n--b\n\ntext\n--b\nContent-Type: application/pdf; name=Gr\u00f8n.pdf\nContent-Disposition: attachment; filename=\"Gr\u00f8n.pdf\"\nContent-Description: Bl\u00e5\n\nabc\n--b--\n")]
    [InlineData("Content-Type: multipart/mixed; boundary=b\n\n--b\n\ntext\n--b\nContent-Type: message/rfc822\n\nFrom: c@example.com\nSubject: Gr\u00f8n\nX-Old: bl\u00e5\nContent-Type: text/plain; charset=us-ascii; format=flowed; delsp=yes\n\nGr\u00f8 \nn\n--b--\n")]
    [InlineData("Content-Type: multipart/mixed; boundary=b\n\n--b\n\ntext\n--b\nContent-Type: message/rfc822\n\nFrom: c@example.com\nSubject: outer\nContent-Type: multipart/mixed; boundary=c\n\n--c\n\nx\n--c\nContent-Type: message/rfc822\n\nFrom: d@example.com\nSubject: Gr\u00f8n\n\n\u00e6\n--c--\n--b--\n")]
    public void OldCharacters_AreReadAsTheImportDoes(string rest)
    {
        string mail = "From: a@example.com\nMessage-ID: <old@example.com>\n" + rest;
        Result back = RoundTrip(mail), without = RoundTrip(mail, keep: false);
        Assert.Equal(Escaped(mail), back.First);
        Assert.Equal(1, back.Report.OriginalsReturned);
        Assert.DoesNotContain(back.Report.Issues, i => i.Origin == IssueOrigin.Converter);
        Assert.Subset(without.Report.Issues.Select(i => i.Code).ToHashSet(), back.Report.Issues.Select(i => i.Code).ToHashSet());
    }

    // Outlook has no place for a line that is no field. That is said, and the export does not call it an addition of ours.
    [Theory]
    [InlineData("From: a@example.com\nthis line is no field\nSubject: x\n\ntext\n")]
    [InlineData("From: a@example.com\nSubject: x\nX-A: 1\nthis line is no field\nX-B: 2\n\ntext\n")]
    public void ALineThatIsNoField_IsNoAddition(string mail)
    {
        Result back = RoundTrip(mail);
        Assert.Equal((Escaped(mail), 1), (back.First, back.Report.OriginalsReturned));
        Assert.DoesNotContain(back.Report.Issues, i => i.Origin == IssueOrigin.Converter);
    }

    // A mail that the check reads with the rules of the import is still compared: here the text in Outlook is not that of the original.
    [Theory]
    [InlineData("Content-Type: text/plain; charset=us-ascii\n\nGr\u00f8n\n", 0x1000)]
    [InlineData("X-Old: Gr\u00f8n\n\ntext\n", 0x007D)]
    [InlineData("Subject: Gr\u00f8n\n\ntext\n", 0x0037)]
    public void ADifferenceInOldCharacters_IsStillFound(string rest, int property)
    {
        Result back = RoundTrip("From: a@example.com\n" + rest, (file, note) =>
        {
            string old = note.PC.GetStringProperty((PropertyID)property);
            Assert.Contains("\u00f8", old);
            note.PC.SetStringProperty((PropertyID)property, old.Replace("\u00f8", "\u00e6"));
            var kept = Mail2Pst.Core.Parsing.Mime.KeptSource.Read(note.PC.GetBytesProperty(Mail2Pst.Core.Parsing.Mime.KeptSource.Property))!;
            note.PC.SetBytesProperty(Mail2Pst.Core.Parsing.Mime.KeptSource.Property, kept.ToBytes(SourceSeal.Of(note, kept)));
        });
        Assert.Contains(back.Report.Issues, i => i.Origin == IssueOrigin.Converter);
    }

    // Outlook has the whole field, also what is not written as it should be.
    [Theory]
    [InlineData("<a@example.com>,<b@example.com>", true)]
    [InlineData("<a@example.com>, <b@example.com> (seen)", true)]
    [InlineData("<a@example.com> <broken@example.com <b@example.com>", true)]
    [InlineData("<a@example.com>,<b@example.com>", false)]
    [InlineData("<a@example.com> <broken@example.com <b@example.com>", false)]
    public void OddReferences_AreInOutlookAsTheyAre(string value, bool keep)
    {
        Result back = RoundTrip("From: a@example.com\nReferences: " + value + "\nMessage-ID: <x@example.com>\nSubject: s\n\ntext\n",
            (_, note) => Assert.Equal(value, note.PC.GetStringProperty((PropertyID)0x1039)), keep: keep);
        Assert.Contains("References: " + value, back.Text);
        Assert.Empty(back.Report.Issues);
    }

    [Theory]
    [InlineData("To: Somebody Without")]
    [InlineData("To: \"Without, Somebody\" <>")]
    [InlineData("Cc: Somebody Without, b@example.com")]
    [InlineData("Reply-To: Somebody Without")]
    [InlineData("Sender: Somebody Without")]
    public void PersonWhoNeverHadAnAddress_IsNoLoss(string field)
    {
        Result back = RoundTrip("From: a@example.com\n" + field + "\nMessage-ID: <x@example.com>\nSubject: s\n\ntext\n");
        Assert.Contains("\n" + field, back.Text.Replace("\r\n", "\n"));
        Assert.Equal(1, back.Report.OriginalsReturned);
        Assert.Empty(back.Report.Issues);
    }

    [Fact]
    public void WithoutOriginals_TheMailIsMade()
    {
        Result back = RoundTrip(Mail, keep: false);
        Assert.Equal((0, 0), (back.Report.OriginalsReturned, back.Report.ChangedSinceImport));
        Assert.DoesNotContain("epilogue\nX", back.First);
    }

    [Theory]
    [InlineData(0x0E07)]        // read
    [InlineData(0x1090)]        // flag
    [InlineData(0x1081)]        // answered
    public void StateOfTheMailbox_ChangesNothing(int what)
    {
        Result back = RoundTrip(Mail, (_, note) => note.PC.SetInt32Property((PropertyID)what, what == 0x0E07 ? 0x10 : what == 0x1090 ? 2 : 102));
        Assert.Equal(Escaped(Mail), back.First);
        Assert.Equal(1, back.Report.OriginalsReturned);
        Assert.Contains(what switch { 0x0E07 => "X-Mozilla-Status: 0000", 0x1090 => "X-Mozilla-Status: 0005", _ => "X-Mozilla-Status: 0003" }, back.Text);
    }

    [Fact]
    public void AnEditedText_WinsOverTheOriginal()
    {
        Result back = RoundTrip(Mail, (_, note) => note.Body = "Pay 5000 to account B.");
        Assert.Contains("account B", back.Text);
        Assert.DoesNotContain("account A", back.Text);
        Assert.Equal((0, 1), (back.Report.OriginalsReturned, back.Report.ChangedSinceImport));
    }

    private static string Signed(string name)
    {
        string mail = Encoding.Latin1.GetString(File.ReadAllBytes(Path.Combine(RepoPaths.RepoRoot, "tools", "fidelity", "cases", name, "input.eml"))).Replace("\r\n", "\n");
        return string.Join('\n', mail.Split('\n').Where(l => !l.StartsWith("X-Mozilla-Status")));
    }

    // Exact bytes and a good signature are two different things.
    [Theory]
    [InlineData("smime-signed", true, "smime: 1 verified")]
    [InlineData("smime-opaque", true, "smime: 1 verified")]
    [InlineData("pgp-signed", true, "pgp: 1 cannotBeChecked")]
    [InlineData("dkim", true, "dkim: 1 cannotBeChecked")]
    [InlineData("smime-signed", false, "smime: 1 verified")]
    [InlineData("html-only", true, "")]
    public void Signatures_AreCountedForWhatIsProven(string name, bool keep, string expected) =>
        Assert.Equal(expected, RoundTrip(Signed(name), keep: keep).Report.SignatureText);

    [Theory]
    [InlineData("smime-signed", "1,250.00", "9,250.00", "smime: 1 invalidBefore")]
    [InlineData("dkim", "Two  spaces", "Two spaces", "dkim: 1 invalidBefore")]
    public void SignatureThatWasBroken_IsNotOurs(string name, string from, string to, string expected)
    {
        Result back = RoundTrip(Signed(name).Replace(from, to));
        Assert.Equal((1, expected), (back.Report.OriginalsReturned, back.Report.SignatureText));
    }

    [Theory]
    [InlineData("smime-signed", "smime: 1 changedInOutlook")]
    [InlineData("pgp-signed", "pgp: 1 changedInOutlook")]
    [InlineData("dkim", "dkim: 1 changedInOutlook")]
    public void SignatureOfAnEditedMail_IsSaidToBeChanged(string name, string expected) =>
        Assert.Equal(expected, RoundTrip(Signed(name), (_, note) => note.Body = "Another text.").Report.SignatureText);

    // The PST has the text, and not the spelling that was signed.
    [Theory]
    [InlineData(true, "dkim: 1 cannotBeChecked")]
    [InlineData(false, "dkim: 1 brokenByConversion")]
    public void SignatureThatNeedsTheOriginal_IsBrokenWithoutIt(bool keep, string expected)
    {
        const string body = "=54ext in =\nanother spelling.\n";
        string hash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(body.Replace("\n", "\r\n"))));
        string mail = $"DKIM-Signature: v=1; a=rsa-sha256; d=example.com; s=test; h=from; bh={hash}; b=AAAA\nFrom: a@example.com\nMessage-ID: <x@example.com>\nSubject: s\nMIME-Version: 1.0\nContent-Type: text/plain\nContent-Transfer-Encoding: quoted-printable\n\n{body}";
        Assert.Equal(expected, RoundTrip(mail, keep: keep).Report.SignatureText);
    }

    // Outlook gives named values to whoever gets the mail as a file or attached to another one, and private ones to nobody.
    [Theory]
    [InlineData("Subject: x\nContent-Type: multipart/alternative; boundary=b\n\n--b\nContent-Type: text/plain\n\nshown\n--b\nContent-Type: text/x-other\n\nHIDDEN version\n--b\nContent-Type: text/html\n\n<p>shown</p>\n--b--\n")]
    [InlineData("From: Anna Example <anna@example.com>\nTo: Bo Example <bo@example.org>\nSubject: HIDDEN title\nContent-Type: multipart/alternative; boundary=a1\n\n--a1\nContent-Type: text/plain; charset=utf-8\n\nPlease come.\n--a1\nContent-Type: text/calendar; charset=utf-8; method=REQUEST\n\nBEGIN:VCALENDAR\nPRODID:-//Example//Synthetic//EN\nVERSION:2.0\nMETHOD:REQUEST\nBEGIN:VEVENT\nUID:u1@example.com\nDTSTAMP:20240305T090000Z\nDTSTART:20240312T130000Z\nDTEND:20240312T140000Z\nSEQUENCE:3\nSUMMARY:HIDDEN title\nLOCATION:Room\nORGANIZER;CN=Anna Example:mailto:anna@example.com\nATTENDEE;PARTSTAT=NEEDS-ACTION;RSVP=TRUE:mailto:bo@example.org\nEND:VEVENT\nEND:VCALENDAR\n\n--a1--\n")]
    public void TextThatOutlookDoesNotShow_IsPrivateToThePst(string mail)
    {
        var open = new List<string>();
        int hidden = 0;
        RoundTrip(mail, (_, note) =>
        {
            note.PC.SetStringProperty(PropertyID.PidTagSubject, "shown");
            // The stored header fields and the topic also have the old subject, as in every mail that Outlook itself received.
            foreach (var record in note.PC.GetAllProperties().Where(r => r.wPropType == PropertyTypeName.PtypString && (ushort)r.wPropId is >= 0x6000 or 0x1000))
                if (note.PC.GetStringProperty(record.wPropId)?.Contains("HIDDEN") == true)
                    if ((ushort)record.wPropId is >= 0x6610 and < 0x6620) hidden++; else open.Add($"{(ushort)record.wPropId:X4}");
        });
        Assert.Empty(open);
        Assert.True(hidden > 0);
    }

    // Every value that the import writes, changed one at a time: either it is state, or the original must not come back.
    [Fact]
    public void EveryStoredValue_BreaksTheSeal_OrIsState()
    {
        var ids = new List<ushort>();
        RoundTrip(Mail, (_, note) => ids.AddRange(note.PC.GetAllProperties().Select(r => (ushort)r.wPropId)));
        Assert.True(ids.Count > 25);
        var wrong = new List<string>();
        foreach (ushort id in ids)
        {
            // Our own notes are bound to what they are about.
            if (id >= 0x8000) continue;
            int returned;
            try { returned = RoundTrip(Mail, (_, note) => Change(note.PC, (PropertyID)id)).Report.OriginalsReturned; }
            catch (Exception ex) when (ex is not Xunit.Sdk.XunitException) { continue; }     // the PST cannot be read any more
            if ((returned == 0) == SourceSeal.State.Contains(id) && id != 0x0037 && id != (ushort)Mail2Pst.Core.Parsing.Mime.KeptSource.Property) wrong.Add($"{id:X4}");
        }
        Assert.Empty(wrong);
    }

    private static void Change(PropertyContext pc, PropertyID id)
    {
        PropertyContextRecord record = pc.GetRecordByPropertyID(id);
        switch (record.wPropType)
        {
            case PropertyTypeName.PtypString: pc.SetStringProperty(id, pc.GetStringProperty(id) + "x"); break;
            case PropertyTypeName.PtypBinary: pc.SetBytesProperty(id, [.. pc.GetBytesProperty(id) ?? [], 1]); break;
            case PropertyTypeName.PtypTime: pc.SetDateTimeProperty(id, pc.GetDateTimeProperty(id)!.Value.AddSeconds(5)); break;
            case PropertyTypeName.PtypBoolean: pc.SetBooleanProperty(id, pc.GetBooleanProperty(id) != true); break;
            case PropertyTypeName.PtypInteger32: pc.SetInt32Property(id, pc.GetInt32Property(id)!.Value ^ 2); break;
            default: throw new InvalidOperationException(record.wPropType.ToString());
        }
    }

    [Fact]
    public void AChangedSubject_BreaksTheSeal() =>
        Assert.Equal(0, RoundTrip(Mail, (_, note) => note.PC.SetStringProperty(PropertyID.PidTagSubject, "\u0001\u0001another")).Report.OriginalsReturned);

    [Theory]
    [InlineData("name")]
    [InlineData("content")]     // of a file that is in the original by its place only
    [InlineData("small")]       // of one that is copied there
    public void AChangedFile_BreaksTheSeal(string what)
    {
        Result back = RoundTrip(Mail, (_, note) =>
        {
            AttachmentObject file = note.GetAttachmentObject(what == "small" ? 1 : 0);
            if (what == "name") file.PC.SetStringProperty(PropertyID.PidTagAttachLongFilename, "y.pdf");
            else file.PC.SetBytesProperty(PropertyID.PidTagAttachData, what == "small" ? "other"u8.ToArray() : new byte[3000]);
            file.SaveChanges(note.SubnodeBTree);
        });
        Assert.Equal((0, 1), (back.Report.OriginalsReturned, back.Report.ChangedSinceImport));
        Assert.DoesNotContain(what == "small" ? "\nsmall\n" : what == "name" ? "name=x.pdf" : File1[..60], back.Text);
    }

    [Fact]
    public void APersonTakenAway_DoesNotComeBack()
    {
        Result back = RoundTrip(Mail, (_, note) => note.RecipientsTable.SetStringProperty(2, PropertyID.PidTagEmailAddress, "eve@example.org"));
        Assert.Equal(0, back.Report.OriginalsReturned);
        Assert.Contains("<eve@example.org>", back.Text);
        Assert.DoesNotContain("Bcc: dan@example.org\n", back.Text.ReplaceLineEndings("\n"));
    }

    // Bcc made visible, or the other way. EveryStoredValue_BreaksTheSeal_OrIsState has only the mail itself.
    [Theory]
    [InlineData(0, 2, "Cc", "bo@example.org")]
    [InlineData(1, 3, "Bcc", "cara@example.org")]
    [InlineData(2, 2, "Cc", "dan@example.org")]
    public void APersonOfAnotherKind_BreaksTheSeal(int row, int kind, string field, string address)
    {
        Result back = RoundTrip(Mail, (_, note) =>
        {
            Assert.NotEqual(kind, note.RecipientsTable.GetInt32Property(row, (PropertyID)0x0C15));
            note.RecipientsTable.SetInt32Property(row, (PropertyID)0x0C15, kind);
        });
        Assert.Matches("(?m)^" + field + ":.*" + System.Text.RegularExpressions.Regex.Escape(address), back.Text);
        Assert.Equal((0, 1), (back.Report.OriginalsReturned, back.Report.ChangedSinceImport));
    }

    [Fact]
    public void AMailWithoutLineBreakAtTheEnd_GetsOnlyThatOne()
    {
        Result back = RoundTrip("Subject: x\n\nno end");
        Assert.Equal("Subject: x\n\nno end\n\n", back.First);
        Assert.Equal(1, back.Report.OriginalsReturned);
    }
}
