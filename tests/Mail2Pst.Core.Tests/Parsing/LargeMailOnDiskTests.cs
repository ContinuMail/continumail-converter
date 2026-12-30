// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Parsing.Mbox;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using Mail2Pst.Core.Mapping;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing;

/// <summary>A mail over 16 MB waits as a whole in a temporary file before it is read. Everybody reads that file, so only its own hash shows that it is damaged.</summary>
public sealed class LargeMailOnDiskTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("mail2pst-large-");
    public void Dispose() => _folder.Delete(true);

    private const string Damaged = "Conversion failed. A temporary file on this computer was damaged while it was in use. Your mail files were not changed. Check the disk that has the folder for temporary files, and try again.";
    private const string Head = "From: a@example.com\r\nTo: b@example.com\r\nSubject: s\r\nDate: Tue, 05 Mar 2024 10:00:00 +0100\r\nMessage-ID: <m@example.com>\r\nMIME-Version: 1.0\r\n";

    private static string Mail(string kind, int size)
    {
        string text = string.Concat(Enumerable.Range(0, size / 40).Select(i => $"This is line {i:D8} of a long text.\r\n"));
        if (kind == "text") return Head + "Content-Type: text/plain\r\n\r\n" + text;
        var data = new byte[size];
        new Random(1).NextBytes(data);
        return Head + "Content-Type: multipart/mixed; boundary=b\r\n\r\n--b\r\nContent-Type: text/plain\r\n\r\nHello\r\n--b\r\nContent-Type: application/x-data; name=a.bin\r\nContent-Disposition: attachment; filename=a.bin\r\nContent-Transfer-Encoding: base64\r\n\r\n" +
            Convert.ToBase64String(data, Base64FormattingOptions.InsertLineBreaks) + "\r\n--b--\r\n";
    }

    private string Write(string mail)
    {
        string path = Path.Combine(_folder.FullName, "Inbox");
        File.WriteAllText(path, "From - Tue Mar  5 10:00:00 2024\r\n" + mail, Encoding.ASCII);
        return path;
    }

    [Theory]
    [InlineData("text", "", 40_000)]
    [InlineData("text", "shorter", 40_000)]
    [InlineData("text", "one bit", 40_000)]
    [InlineData("file", "", 40_000)]
    [InlineData("file", "shorter", 40_000)]
    [InlineData("file", "one bit", 40_000)]
    [InlineData("text", "", 17 << 20)]
    [InlineData("text", "shorter", 17 << 20)]
    [InlineData("file", "one bit", 17 << 20)]
    public void ADamagedFile_StopsTheRun(string kind, string how, int size)
    {
        string path = Write(Mail(kind, size));
        var parser = new MboxParser(tempFileThresholdBytes: size / 4, rawSpillThreshold: Math.Min(size / 4, MboxParser.DefaultRawSpillThreshold), keepOriginals: true);
        using FileStream file = File.OpenRead(path);

        // The two steps of Parse, with the damage between them.
        const BindingFlags own = BindingFlags.Instance | BindingFlags.NonPublic;
        MethodInfo divide = typeof(MboxParser).GetMethod("EnumerateMessageChunks", own)!, read = typeof(MboxParser).GetMethod("ReadMail", own)!;
        object?[] values = divide.GetParameters().Select(p => p.Name == "stream" ? file : p.Name == "materialize" ? true : p.DefaultValue).ToArray();
        int seen = 0;
        foreach (object chunk in (IEnumerable)divide.Invoke(parser, values)!)
        {
            seen++;
            var raw = (SpillableMessageBuffer)chunk.GetType().GetProperty("Buffer")!.GetValue(chunk)!;
            Assert.True(raw.SpilledToDisk);
            string there = raw.TempPathForTest!;
            raw.RemoveSeparator();
            raw.OpenRead().Dispose();       // writes the rest, and closes the file
            Damage(there, how);
            Func<IReadOnlyList<byte[]>> keys = () => [];
            object?[] with = read.GetParameters().Select(p => p.Name switch { "chunk" => chunk, "sourceRef" => new SourceReference { SourcePath = path }, "keys" => keys, "single" => true, _ => null }).ToArray();
            if (how == "")
            {
                var (mail, _, _, _) = ((MailMessage?, List<string>, string?, string?))read.Invoke(parser, with)!;
                foreach (MailAttachment attachment in mail!.OwnedFiles) attachment.Content.Dispose();
            }
            else
            {
                Exception error = Assert.IsType<RawMessageSpillException>(Assert.Throws<TargetInvocationException>(() => read.Invoke(parser, with)).InnerException);
                Assert.Equal(Damaged, UserMessage.ForError(error, "Conversion failed."));
            }
            Assert.False(File.Exists(there));
        }
        Assert.Equal(1, seen);
    }

    // The reader that takes the mails gives the error on as it is, so the user sees its text.
    [Fact]
    public void TheErrorComesThroughTheWriter()
    {
        var error = Assert.Throws<RawMessageSpillException>(() => new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, Broken(), _folder.FullName, new ConversionReport()));
        Assert.Equal(Damaged, UserMessage.ForError(error, "Conversion failed."));

        static IEnumerable<PlannedMessage> Broken()
        {
            yield return new PlannedMessage { TargetFolderPath = ["Inbox"], Message = new MailMessage { Subject = "s" } };
            throw new RawMessageSpillException("x") { Damaged = true };
        }
    }

    public static TheoryData<string> Whole() => new("text", "file", "attached", "signed", "no end", "no fields", "large fields");

    // Every mail goes to disk here, and nothing is wrong with any.
    [Theory]
    [MemberData(nameof(Whole))]
    public void AWholeFile_IsNoAlarm(string kind)
    {
        string plain = Mail("file", 40_000), rest = plain[(plain.IndexOf("Content-Type", StringComparison.Ordinal))..];
        string mail = kind switch
        {
            "attached" => Head + "Content-Type: message/rfc822\r\n\r\n" + plain,
            "signed" => Head + "Content-Type: multipart/signed; protocol=\"application/pkcs7-signature\"; micalg=sha-256; boundary=s\r\n\r\n--s\r\n" + rest + "\r\n--s\r\nContent-Type: application/pkcs7-signature\r\nContent-Transfer-Encoding: base64\r\n\r\nMIIB\r\n--s--\r\n",
            "no end" => plain[..^2000],
            "no fields" => "\r\n" + Mail("text", 5000),
            // Over the limit of all fields together, so the largest are taken away again after they went to disk.
            "large fields" => Head + string.Concat(Enumerable.Range(0, 5).Select(i => $"X-Field-{i}: " + string.Concat(Enumerable.Repeat(new string('x', 70) + "\r\n ", 60_000)) + "\r\n")) + rest,
            _ => Mail(kind, 40_000),
        };
        foreach (string between in new[] { "\r\n", "\n", "\r\n\r\n", "" })
        {
            string path = Write(mail + between + "From - Tue Mar  5 10:00:00 2024\r\n" + mail + between);
            foreach (int limit in new[] { 1, 3000 })
            {
                var all = new MboxParser(tempFileThresholdBytes: 1000, rawSpillThreshold: limit, keepOriginals: true).Parse(path).ToList();
                Assert.All(all, r => Assert.NotNull(r.Message));
                if (kind == "large fields") Assert.All(all, r => Assert.Contains(r.Warnings.Classified(), w => w.Code == "header-size-limit"));
                foreach (MailAttachment attachment in all.SelectMany(r => r.Message!.OwnedFiles)) attachment.Content.Dispose();
            }
        }
    }

    private static void Damage(string path, string how)
    {
        if (how == "") return;
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        if (how == "shorter") { file.SetLength(file.Length - 1000); return; }
        file.Position = file.Length / 2;
        int old;
        while ((old = file.ReadByte()) is not (>= 'b' and <= 'x')) { }
        file.Position--;
        file.WriteByte((byte)(old ^ 1));
    }
}
