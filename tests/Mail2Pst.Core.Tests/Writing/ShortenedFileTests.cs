// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Writing;

/// <summary>A large file of a mail waits in a temporary file. When that is damaged before it is written, the PST gets
/// the damaged file, and the check afterwards has to find it.</summary>
public sealed class ShortenedFileTests : IDisposable
{
    private const int Small = 30_000, Large = 5 << 20;
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("mail2pst-short-");
    public void Dispose() => _folder.Delete(true);

    // ---- the mails -------------------------------------------------------------------------------------

    private const string Head = "From: a@example.com\r\nTo: b@example.com\r\nSubject: s\r\nDate: Tue, 05 Mar 2024 10:00:00 +0100\r\nMessage-ID: <m@example.com>\r\nMIME-Version: 1.0\r\n";

    private static byte[] Data(int size, int seed = 1)
    {
        var data = new byte[size];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static string Text(int size) => string.Concat(Enumerable.Range(0, size / 40).Select(i => $"This is line {i:D8} of a long text.\r\n"));

    private static string Coded(string type, byte[] data, string more = "") =>
        $"Content-Type: {type}\r\n{more}Content-Transfer-Encoding: base64\r\n\r\n{Convert.ToBase64String(data, Base64FormattingOptions.InsertLineBreaks)}\r\n";

    private static string File_(byte[] data, string name = "a.bin", string more = "") =>
        Coded($"application/x-data; name={name}", data, $"Content-Disposition: attachment; filename={name}\r\n" + more);

    private static string Group(string subtype, string boundary, params string[] parts) =>
        $"Content-Type: multipart/{subtype}; boundary={boundary}\r\n\r\n" + string.Concat(parts.Select(p => $"--{boundary}\r\n{p}\r\n")) + $"--{boundary}--\r\n";

    private const string Hello = "Content-Type: text/plain\r\n\r\nHello\r\n";

    private static string Signed(string content, string kind = "pkcs7") => Group($"signed; protocol=\"application/{kind}-signature\"; micalg=sha-256", "s", content,
        $"Content-Type: application/{kind}-signature; name=smime.p7s\r\nContent-Disposition: attachment; filename=smime.p7s\r\nContent-Transfer-Encoding: base64\r\n\r\nMIIB\r\n");

    private static string Mail(string kind, int size)
    {
        byte[] data = Data(size);
        string mixed = Group("mixed", "b", Hello, File_(data));
        return Head + kind switch
        {
            "file" => mixed,
            "text file" => Group("mixed", "b", Hello, "Content-Type: text/plain; charset=utf-8; name=a.txt\r\nContent-Disposition: attachment; filename=a.txt\r\n\r\n" + Text(size)),
            "file in uuencode" => Group("mixed", "b", Hello, "Content-Type: application/x-data; name=a.bin\r\nContent-Disposition: attachment; filename=a.bin\r\nContent-Transfer-Encoding: x-uuencode\r\n\r\n" + UuCoded(data)),
            "same file twice" => Group("mixed", "b", Hello, File_(data), File_(data)),
            "two pictures with one name" => Group("related", "b", "Content-Type: text/html\r\n\r\n<p>Hello<img src=\"cid:p\"></p>\r\n",
                Coded("image/png; name=p.png", data, "Content-ID: <p>\r\n"), Coded("image/png; name=q.png", Data(size, 2), "Content-ID: <p>\r\n")),
            "picture in the text" => Group("related", "b", "Content-Type: text/html\r\n\r\n<p>Hello<img src=\"cid:p\"></p>\r\n",
                Coded("image/png; name=p.png", data, "Content-ID: <p>\r\nContent-Disposition: inline; filename=p.png\r\n")),
            // Other versions of a text are no files, but a calendar that is no meeting is one.
            "calendar among the versions" => Group("alternative", "b", Hello, "Content-Type: text/calendar\r\n\r\n" + Text(size)),
            "signed" => Signed(mixed),
            "signed with PGP" => Signed(mixed, "pgp"),
            "signed part" => Group("mixed", "o", Signed(mixed), "Content-Type: text/plain\r\n\r\nThe end of a list\r\n"),
            "encrypted" => Coded("application/pkcs7-mime; smime-type=enveloped-data; name=smime.p7m", [0x30, 0x84, .. BitConverter.GetBytes(size).Reverse(), .. data], "Content-Disposition: attachment; filename=smime.p7m\r\n"),
            "encrypted with PGP" => Group("encrypted; protocol=\"application/pgp-encrypted\"", "b", "Content-Type: application/pgp-encrypted\r\n\r\nVersion: 1\r\n", "Content-Type: application/octet-stream; name=encrypted.asc\r\n\r\n" + Text(size)),
            "attached mail" => Group("mixed", "o", Hello, "Content-Type: message/rfc822\r\n\r\n" + Head + mixed),
            "attached signed mail" => Group("mixed", "o", Hello, "Content-Type: message/rfc822\r\n\r\n" + Head + Signed(mixed)),
            "attached mail without fields" => Group("mixed", "o", Hello, "Content-Type: message/rfc822\r\n\r\n\r\n" + Text(size)),
            "attached fields" => Group("mixed", "o", Hello, "Content-Type: text/rfc822-headers\r\n\r\n" + Head + string.Concat(Enumerable.Range(0, size / 40).Select(i => $"X-Field-{i:D8}: a value of the field\r\n"))),
            "piece of a mail" => "Content-Type: message/partial; id=x; number=1; total=2\r\n\r\n" + Head + "\r\n" + Text(size),
            "file without its end" => mixed[..^(size / 3)],
            _ => throw new ArgumentException(kind),
        };
    }

    private static readonly string[] Kinds =
    [
        "file", "text file", "file in uuencode", "same file twice", "two pictures with one name", "picture in the text", "calendar among the versions", "signed", "signed with PGP", "signed part",
        "encrypted", "encrypted with PGP", "attached mail", "attached signed mail", "attached mail without fields", "attached fields", "piece of a mail", "file without its end",
    ];

    private static string UuCoded(byte[] data)
    {
        var text = new StringBuilder("begin 644 a.bin\r\n");
        foreach (byte[] line in data.Chunk(45))
        {
            text.Append(Sign(line.Length));
            foreach (byte[] three in line.Chunk(3))
            {
                int all = three[0] << 16 | (three.Length > 1 ? three[1] << 8 : 0) | (three.Length > 2 ? three[2] : 0);
                for (int shift = 18; shift >= 0; shift -= 6) text.Append(Sign(all >> shift & 63));
            }
            text.Append("\r\n");
        }
        return text.Append("`\r\nend\r\n").ToString();
        static char Sign(int value) => value == 0 ? '`' : (char)(value + 32);
    }

    private string Mbox(string kind, int size)
    {
        string path = Path.Combine(_folder.FullName, "Inbox");
        File.WriteAllText(path, "From - Tue Mar  5 10:00:00 2024\r\n" + Mail(kind, size), Encoding.Latin1);
        return path;
    }

    private MailMessage Read(string kind, int size) =>
        Assert.Single(new MboxParser(tempFileThresholdBytes: Math.Min(size / 4, 4 << 20), keepOriginals: true).Parse(Mbox(kind, size))).Message!;

    // ---- the damage ------------------------------------------------------------------------------------

    /// <summary>The files that go into the PST from a temporary file, also those in an attached mail.</summary>
    private static List<MailAttachment> Waiting(MailMessage mail) =>
        mail.StoredFiles.SelectMany(f => f.File.Mail is { } inner ? Waiting(inner) : f.File.Content.IsTempFileBacked ? [f.File] : []).ToList();

    private static void Damage(MailMessage mail, string how)
    {
        // The last one, because every single one has to be found.
        using var file = new FileStream(Waiting(mail)[^1].Content.TempPath!, FileMode.Open, FileAccess.ReadWrite);
        if (how == "shorter") { file.SetLength(file.Length - 1000); return; }
        file.Position = file.Length / 2;
        int old = file.ReadByte();
        file.Position--;
        file.WriteByte((byte)(old ^ 1));
    }

    private sealed class Writer(Action<MailMessage>? before) : PstWriter
    {
        internal override void WriteMessageCore(PSTFile file, PSTFolder folder, MailMessage message)
        {
            before?.Invoke(message);
            base.WriteMessageCore(file, folder, message);
        }
    }

    // ---- the tests -------------------------------------------------------------------------------------

    public static TheoryData<string, string, string, int> Cases()
    {
        var all = new TheoryData<string, string, string, int>();
        foreach (string kind in Kinds)
        {
            all.Add(kind, "", "", Small);
            // In the queue: before the writer takes the mail. While writing: after it noted what the PST must have.
            foreach (string when in new[] { "queue", "writing" })
                foreach (string how in new[] { "shorter", "one bit" }) all.Add(kind, when, how, Small);
        }
        // As large as a file is that waits on disk by itself, and still small enough to be read as a whole.
        foreach (string kind in new[] { "file", "attached mail", "signed" })
            foreach (string when in new[] { "", "queue", "writing" }) all.Add(kind, when, when == "" ? "" : "shorter", Large);
        return all;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void TheCheckFindsIt(string kind, string when, string how, int size)
    {
        MailMessage mail = Read(kind, size);
        Assert.NotEmpty(Waiting(mail));
        if (when == "queue") Damage(mail, how);
        Assert.Equal(when != "", Mismatch(mail, when == "writing" ? m => Damage(m, how) : null));
    }

    private bool Mismatch(MailMessage mail, Action<MailMessage>? before = null)
    {
        var report = new ConversionReport();
        var writer = new Writer(before);
        var files = writer.WritePlan(new PstOutputPlan { Name = "A" }, [new PlannedMessage { TargetFolderPath = ["Inbox"], Message = mail }], _folder.FullName, report);
        PstReadback.Compare(files, writer.Expected, report, default);
        return report.Issues.Any(i => i.Code == "readback-mismatch");
    }

    /// <summary>What a file must be is known before anybody reads the temporary file for it.</summary>
    [Fact]
    public void EveryWaitingFile_HasTheHashOfTheMail()
    {
        var missing = new List<string>();
        foreach (string kind in Kinds)
        {
            MailMessage mail = Read(kind, Small);
            foreach (MailAttachment file in Waiting(mail))
                if (file.Sha256 is null) missing.Add(kind);
                else Assert.Equal(SHA256.HashData(file.Content.ReadAllBytes()), file.Sha256);
            foreach (MailAttachment file in mail.OwnedFiles) file.Content.Dispose();
        }
        Assert.Empty(missing);
    }

    // The comparison with the mail gives no hash to a file that it cannot find there.
    [Theory]
    [InlineData("shorter")]
    [InlineData("one bit")]
    public void AFileThatIsNotFoundInTheMail(string how)
    {
        MailMessage mail = Read("file", Small);
        Waiting(mail).ForEach(f => f.Sha256 = null);
        Damage(mail, how);
        Assert.True(Mismatch(mail));
    }

    // The hash made from the mail counts, whatever was written to the temporary file.
    [Theory]
    [InlineData("file")]
    [InlineData("signed")]
    public void TwoHashesThatDiffer_TheOneOfTheMailCounts(string kind)
    {
        MailMessage mail = Read(kind, Small);
        MailAttachment file = Waiting(mail)[^1];
        byte[] ofTheMail = SHA256.HashData(Data(Small, 3));
        file.Sha256 = ofTheMail;
        Assert.NotEqual(ofTheMail, file.Content.Sha256);
        Assert.Equal(ofTheMail, file.Sha256);
        Assert.True(Mismatch(mail));
    }

    // Damaged before the comparison with the mail: both checks say so, and each alone keeps the PST from the user.
    [Theory]
    [InlineData("file", "shorter", "content-changed")]
    [InlineData("file", "one bit", "content-changed")]
    [InlineData("signed", "shorter", "protected-mail-changed")]
    [InlineData("signed", "one bit", "protected-mail-changed")]
    public void DamagedBeforeItIsComparedWithTheMail(string kind, string how, string code)
    {
        byte[] bytes = Encoding.Latin1.GetBytes(Mail(kind, Small));
        using var mime = MimeKit.MimeMessage.Load(new MemoryStream(bytes));
        var warnings = new ForwardWarnings();
        using var source = new ProtectedMail.Source(() => MimeKit.MimeMessage.Load(new MemoryStream(bytes)));
        MailMessage mail = new MimeMessageMapper(1000).Map(mime, new SourceReference(), warnings, null, source: source);
        byte[] written = Waiting(mail)[^1].Content.Sha256!;
        Damage(mail, how);
        MailInventory.Compare(mime, mail, warnings, raw: () => new MemoryStream(bytes), source: source);
        Assert.Contains(warnings.Classified(), w => w.Code == code && w.Origin == IssueOrigin.Converter);
        Assert.Equal(written, Waiting(mail)[^1].Sha256);
        Assert.True(Mismatch(mail));
    }

    [Theory]
    [InlineData("")]
    [InlineData("shorter")]
    [InlineData("one bit")]
    public void ADetachedFileThatWasPutBack(string how)
    {
        string there = Path.Combine(_folder.FullName, "a.bin");
        using (FileStream file = File.Create(there)) file.Write(Data(Large));
        MailMessage mail = new()
        {
            Subject = "s", TextBody = "Hello",
            Attachments = { new() { FileName = "a.bin", Link = new Uri(there).AbsoluteUri } },
        };
        Assert.Single(new DetachedFiles(_folder.FullName).AddTo(mail));
        Assert.Single(Waiting(mail));
        if (how != "") Damage(mail, how);
        Assert.Equal(how != "", Mismatch(mail));
        Assert.Equal(Large, new FileInfo(there).Length);
    }

    [Theory]
    [InlineData("file", false)]
    [InlineData("file", true)]
    [InlineData("signed", false)]
    [InlineData("signed", true)]
    public void TheRunIsNotComplete(string kind, bool damaged)
    {
        var config = new ConversionConfig { Outputs = [new OutputGroupConfig { Name = "A", Sources = [new SourceConfig { Type = "mbox", Path = Mbox(kind, Large) }] }] };
        var runner = new ConversionRunner();
        typeof(ConversionRunner).GetField("_writer", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(runner, new Writer(damaged ? m => Damage(m, "shorter") : null));
        ConversionReport report = runner.Run(config, Path.Combine(_folder.FullName, "out"));
        Assert.Equal(damaged, report.Issues.Any(i => i.Code == "readback-mismatch"));
        Assert.Equal(damaged, report.OutcomeOf(0) == RunOutcome.Incomplete);
    }
}
