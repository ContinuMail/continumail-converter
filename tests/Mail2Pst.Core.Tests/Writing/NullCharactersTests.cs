// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Writing;

public sealed class NullCharactersTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private const string Head = "From: \"A\" <a@example.com>\nTo: b@example.com\nSubject: s\nDate: Tue, 23 Dec 2025 10:00:00 +0000\nMessage-ID: <1@example.com>\nMIME-Version: 1.0\n";
    private const string Plain = "Content-Type: text/plain; charset=utf-8\n\n";

    private (ConversionReport Report, string Pst) Import(string mail)
    {
        string dir = Directory.CreateDirectory(Path.Combine(_dir, Guid.NewGuid().ToString("N"))).FullName, file = Path.Combine(dir, "Inbox");
        File.WriteAllText(file, "From - Tue Dec 23 10:00:00 2025\nX-Mozilla-Status: 0001\nX-Mozilla-Status2: 00000000\n" + mail + "\n", new UTF8Encoding(false));
        ConversionReport report = new ConversionRunner().Run(new() { KeepOriginals = false, Outputs = { new() { Name = "B", Sources = { new() { Path = file, Type = "mbox" } } } } }, Directory.CreateDirectory(Path.Combine(dir, "o")).FullName);
        return (report, Assert.Single(Directory.GetFiles(Path.Combine(dir, "o"), "*.pst", SearchOption.AllDirectories)));
    }

    private static (string[] Codes, string Text) Export(string pst)
    {
        string target = pst + "-x";
        ExportReport report = new PstExportRunner().Run(pst, target, false);
        string root = Directory.Exists(target) ? target : Path.Combine(report.StagedIn!, Path.GetFileName(target));
        return (report.Issues.Where(i => i.Origin != IssueOrigin.Notice).Select(i => i.Code!).ToArray(), File.ReadAllText(Path.Combine(ThunderbirdProfileWriter.MailRoot(root), "Inbox")).Replace("\r\n", "\n"));
    }

    // Every text in the PST, from the properties, the receivers and the files.
    private static string[] Texts(string pst)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            MessageObject mail = file.TopOfPersonalFolders.GetChildFolders().First(f => f.MessageCount > 0).GetMessage(0);
            return [.. Of(mail)];
        }
        finally { file.CloseFile(); }

        static System.Collections.Generic.IEnumerable<string> Of(MessageObject mail)
        {
            foreach (var pc in Enumerable.Range(0, mail.AttachmentCount).Select(i => (PropertyContext)mail.GetAttachmentObject(i).PC).Prepend(mail.PC))
            {
                foreach (var record in pc.GetAll().Where(r => r.wPropType == PropertyTypeName.PtypString)) yield return pc.GetStringProperty(record.wPropId);
                if (pc.GetRecordByPropertyID(PropertyID.PidTagHtml) is not null) yield return Encoding.UTF8.GetString(pc.GetBytesProperty(PropertyID.PidTagHtml));
            }
            for (int i = 0; i < mail.RecipientCount; i++)
                foreach (PropertyID id in new[] { PropertyID.PidTagDisplayName, PropertyID.PidTagEmailAddress }) yield return mail.RecipientsTable.GetStringProperty(i, id);
            for (int i = 0; i < mail.AttachmentCount; i++)
                if (mail.GetAttachmentObject(i) is { } a && a.PC.GetInt32Property(PropertyID.PidTagAttachMethod) == 5)
                    foreach (string text in Of(a.OpenMessage())) yield return text;
        }
    }

    private static string Multi(params string[] parts) => "Content-Type: multipart/mixed; boundary=b\n\n" + string.Concat(parts.Select(p => "--b\n" + p + "\n")) + "--b--\n";

    /// <summary>Each text is whole in the PST, and each value comes back as it was.</summary>
    [Theory]
    [InlineData(Head + Plain + "before\0after\n", "beforeafter", "before\0after\n")]
    [InlineData(Head + Plain + "\0\0\0a\0b\0\0\n\0", "ab", "\0\0\0a\0b\0\0\n\0")]
    [InlineData(Head + "Content-Type: text/html; charset=utf-8\n\n<p>\u00e6\0after</p>\n", "<p>\u00e6after</p>", "<p>\u00e6\0after</p>")]
    [InlineData(Head + "X-Note: before\0after\n" + Plain + "x\n", "X-Note: beforeafter", "X-Note: before\0after\n")]
    [InlineData(Head + "Reply-To: \"C\0D\" <c@example.com>\n" + Plain + "x\n", "CD", "Reply-To: \"C\0D\" <c@example.com>\n")]
    [InlineData(Head + "Cc: \"C\0D\" <c@example.com>\n" + Plain + "x\n", "CD", "Cc: \"C\0D\" <c@example.com>\n")]
    [InlineData(Head + "Cc: =?utf-8?Q?C=00D?= <c@example.com>\n" + Plain + "x\n", "CD", "Cc: =?utf-8?Q?C=00D?= <c@example.com>\n")]
    [InlineData(Head + "References: <a\0b@example.com>\n" + Plain + "x\n", "<ab@example.com>", "References: <a\0b@example.com>\n")]
    public void Nul_IsNotInThePst_AndComesBack(string mail, string stored, string back)
    {
        var (report, pst) = Import(mail);
        Assert.Contains("control-characters-hidden", report.Issues.Select(i => i.Code));
        Assert.Empty(report.Issues.Where(i => i.Origin != IssueOrigin.Notice).Select(i => i.Code));
        string[] texts = Texts(pst);
        Assert.DoesNotContain(texts, t => t.Contains('\0'));
        Assert.Contains(texts, t => t.Contains(stored));
        var (codes, text) = Export(pst);
        Assert.Empty(codes);
        Assert.Contains(back, text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Subject: before\0after\n")]
    [InlineData("Subject: =?utf-8?Q?before=00after?=\n")]
    [InlineData("Subject: =?utf-8?Q?before=1B=07after?=\n")]
    [InlineData("Subject: Re: =?utf-8?Q?before=0Aafter?=\n")]
    public void ControlCharactersOfASubject_ComeBack(string subject)
    {
        var (report, pst) = Import(Head.Replace("Subject: s\n", subject) + Plain + "x\n");
        Assert.Empty(report.Issues.Where(i => i.Origin != IssueOrigin.Notice).Select(i => i.Code));
        Assert.Contains(Texts(pst), t => t.EndsWith("beforeafter") || t.EndsWith("before after"));
        var (codes, text) = Export(pst);
        Assert.Empty(codes);
        Assert.Contains(subject, text, StringComparison.Ordinal);
    }

    [Fact]
    public void NameOfAFile_AndAttachedMail_ComeBack()
    {
        string mail = Head + Multi(Plain + "x\n", "Content-Type: application/octet-stream\nContent-Disposition: attachment; filename=\"con\0tract.pdf\"\n\ncontent\n",
            "Content-Type: message/rfc822\n\n" + Head.Replace("Subject: s", "Subject: in\0ner") + Plain + "de\0ep\n");
        var (report, pst) = Import(mail);
        Assert.Empty(report.Issues.Where(i => i.Origin != IssueOrigin.Notice).Select(i => i.Code));
        string[] texts = Texts(pst);
        Assert.DoesNotContain(texts, t => t.Contains('\0'));
        Assert.Contains("contract.pdf", texts);
        Assert.Contains(texts, t => t.StartsWith("deep"));
        var (codes, text) = Export(pst);
        Assert.Empty(codes);
        Assert.Contains("filename*=iso-8859-1''con%00tract.pdf", text, StringComparison.Ordinal);
        Assert.Contains("Subject: in\0ner\n", text, StringComparison.Ordinal);
        Assert.Contains("de\0ep\n", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("From: \"john smith\" <\"john smith\"@example.com>\n")]
    [InlineData("From: \"john smith\"@example.com\n")]
    public void AddressWithASpaceInQuotes_IsTheSameOnTheWayBack(string from)
    {
        var (report, pst) = Import(Head.Replace("From: \"A\" <a@example.com>\n", from).Replace("b@example.com", "\"b c\"@example.com") + Plain + "x\n");
        Assert.Empty(report.Issues.Where(i => i.Origin != IssueOrigin.Notice).Select(i => i.Code));
        var (codes, text) = Export(pst);
        Assert.Empty(codes);
        Assert.Contains(from, text, StringComparison.Ordinal);
    }

    /// <summary>The mailbox is written with CR LF, and a file that is no text must not get a CR from that.</summary>
    [Theory]
    [InlineData("application/rtf", "{\\rtf1 x\n}\n")]
    [InlineData("application/x-data", "a\nb\r\nc\n")]
    [InlineData("application/rtf", "{\\rtf1 \r\nx\n}\r\n")]
    public void VersionOfTheTextThatIsAFile_KeepsItsLineEnds(string type, string content)
    {
        string mail = Head + "Content-Type: multipart/alternative; boundary=b\n\n--b\n" + Plain + "x\n--b\nContent-Type: " + type + "\n\n" + content + "\n--b--\n";
        var (report, pst) = Import(mail);
        Assert.Empty(report.Issues.Where(i => i.Origin != IssueOrigin.Notice).Select(i => i.Code));
        var (codes, text) = Export(pst);
        Assert.Empty(codes);
        Assert.Contains(Convert.ToBase64String(Encoding.ASCII.GetBytes(content)), text, StringComparison.Ordinal);
    }

    /// <summary>What somebody wrote in Outlook counts, and gets nothing from the note.</summary>
    [Fact]
    public void ChangedText_StaysAsItWasChanged()
    {
        string pst = Import(Head + Plain + "before\0after\n").Pst;
        var file = new PSTFile(pst);
        try
        {
            file.BeginSavingChanges();
            MessageObject mail = file.TopOfPersonalFolders.GetChildFolders().First(f => f.MessageCount > 0).GetMessage(0);
            mail.PC.SetStringProperty(PropertyID.PidTagBody, "another text\r\n");
            mail.SaveChanges();
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
        var (codes, text) = Export(pst);
        Assert.Empty(codes);
        Assert.Contains("another text\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\0", text, StringComparison.Ordinal);
    }

    /// <summary>The note has a hash of the text as it was, which nobody who gets the copy has to know.</summary>
    [Fact]
    public void CleanCopy_HasTheTextWithoutTheNote()
    {
        string pst = Import(Head + Plain + "before\0after\n").Pst, copy = pst + ".clean.pst";
        CleanCopy.Make(pst, copy);
        Assert.Contains(Texts(copy), t => t.StartsWith("beforeafter"));
        var file = new PSTFile(copy, FileAccess.Read);
        try { Assert.Null(file.TopOfPersonalFolders.GetChildFolders().First(f => f.MessageCount > 0).GetMessage(0).PC.GetRecordByPropertyID(NullCharacters.Property)); }
        finally { file.CloseFile(); }
    }

    /// <summary>Of two receivers that differ only here, neither gets what the other had.</summary>
    [Fact]
    public void SameNameWithAndWithoutNul_IsReported_AndNothingIsInvented()
    {
        var (report, pst) = Import(Head + "Cc: \"C\0D\" <c@example.com>, CD <d@example.com>\n" + Plain + "x\n");
        Assert.Contains("content-changed", report.Issues.Select(i => i.Code));
        Assert.DoesNotContain("\0", Export(pst).Text, StringComparison.Ordinal);
    }

    /// <summary>The same words in another place never had the character.</summary>
    [Theory]
    [InlineData("Subject: ab\n", Plain + "a\0b", "a\0b\n")]
    [InlineData("Subject: s\n", "Content-Type: multipart/alternative; boundary=b\n\n--b\n" + Plain + "a\0b\n--b\nContent-Type: text/html; charset=utf-8\n\nab\n--b--", "a\0b\n")]
    [InlineData("Subject: s\nCc: \"a\0b\" <c@example.com>\n", Plain + "ab", "\"a\0b\" <c@example.com>")]
    public void SameTextInAnotherPlace_StaysWithoutIt(string subject, string rest, string back)
    {
        var (report, pst) = Import(Head.Replace("Subject: s\n", subject) + rest + "\n");
        Assert.Empty(report.Issues.Where(i => i.Origin != IssueOrigin.Notice).Select(i => i.Code));
        var (codes, text) = Export(pst);
        Assert.Empty(codes);
        Assert.Contains(back, text, StringComparison.Ordinal);
        Assert.Equal(1, text.Count(c => c == '\0'));
    }

    /// <summary>A subject that somebody wrote in Outlook, equal to another text of the mail.</summary>
    [Theory]
    [InlineData("From: =?utf-8?Q?Ann=00a?= <a@example.com>\n", "s", "x", "Anna")]
    [InlineData("From: \"A\" <a@example.com>\n", "s", "hello\0", "hello")]
    public void NewSubject_GetsNothingFromAnotherPlace(string from, string subject, string body, string written)
    {
        string pst = Import(Head.Replace("From: \"A\" <a@example.com>\n", from).Replace("Subject: s", "Subject: " + subject) + Plain + body + "\n").Pst;
        var file = new PSTFile(pst);
        try
        {
            file.BeginSavingChanges();
            MessageObject mail = file.TopOfPersonalFolders.GetChildFolders().First(f => f.MessageCount > 0).GetMessage(0);
            mail.PC.SetStringProperty((PropertyID)0x0037, written);
            mail.SaveChanges();
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
        Assert.Contains("\nSubject: " + written + "\n", Export(pst).Text, StringComparison.Ordinal);
    }

    /// <summary>Only a subject can have the mark that begins with U+0001.</summary>
    [Fact]
    public void TextThatBeginsLikeAMark_ComesBack()
    {
        var (codes, text) = Export(Import(Head + Plain + "\u0001abc\0def\n").Pst);
        Assert.Empty(codes);
        Assert.Contains("\u0001abc\0def\n", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(" 1x2000000000")]
    [InlineData(" 9")]
    [InlineData(" 1c65536")]
    [InlineData(" -1")]
    [InlineData(" x")]
    public void DamagedNote_LeavesTheText(string places)
    {
        var mail = new MailMessage { TextBody = "a\0b" };
        Assert.True(NullCharacters.TakeOut(mail));
        Assert.EndsWith(" 1", mail.NullCharacters);
        string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "S" }, [new() { TargetFolderPath = ["Inbox"], Message = new MailMessage { TextBody = "x" } }], _dir, new ConversionReport()));
        var file = new PSTFile(pst);
        try
        {
            PropertyContext pc = file.TopOfPersonalFolders.GetChildFolders().First(f => f.MessageCount > 0).GetMessage(0).PC;
            pc.SetStringProperty(NullCharacters.Property, mail.NullCharacters);
            Assert.Equal("a\0b", NullCharacters.ReaderOf(pc)!(PropertyID.PidTagBody, "ab"));
            Assert.Equal("ab", NullCharacters.ReaderOf(pc)!((PropertyID)0x0037, "ab"));
            pc.SetStringProperty(NullCharacters.Property, mail.NullCharacters![..^2] + places);
            Assert.Equal("ab", NullCharacters.ReaderOf(pc)!(PropertyID.PidTagBody, "ab"));
        }
        finally { file.CloseFile(); }
    }
}
