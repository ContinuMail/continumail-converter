// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Text;
using Mail2Pst.Core;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>Header fields that are empty, unreadable or without a clear state, on the way to a PST and back.</summary>
public sealed class OddHeaderRoundTripTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private const string Received = "Received: from a.example.com by b.example.com; Tue, 23 Dec 2025 10:00:00 +0000\r\n", Asks = "Disposition-Notification-To: a@example.com\r\n";

    private static string Mail(string headers, string body = "Hi\r\n", string status2 = "00000000", string status = "0000") =>
        $"From - Tue Dec 23 10:00:00 2025\r\nX-Mozilla-Status: {status}\r\nX-Mozilla-Status2: {status2}\r\nFrom: a@example.com\r\nTo: b@example.com\r\nSubject: s\r\nDate: Tue, 23 Dec 2025 10:00:00 +0000\r\nMessage-ID: <1@example.com>\r\n{headers}\r\n{body}\r\n";

    private (ConversionReport Report, string Pst) Import(string mbox, bool originals = true, Encoding? encoding = null)
    {
        string dir = Directory.CreateDirectory(Path.Combine(_dir, Guid.NewGuid().ToString("N"))).FullName, file = Path.Combine(dir, "Inbox");
        File.WriteAllText(file, mbox, encoding ?? new UTF8Encoding(false));
        ConversionReport report = new ConversionRunner().Run(new() { KeepOriginals = originals, Outputs = { new() { Name = "B", Sources = { new() { Path = file, Type = "mbox" } } } } }, Directory.CreateDirectory(Path.Combine(dir, "o")).FullName);
        Assert.DoesNotContain(report.Issues, i => i.Origin != IssueOrigin.Notice);
        return (report, Assert.Single(report.OutputFiles));
    }

    private static (string[] Codes, string Text) Export(string pst)
    {
        string target = pst + "-x";
        ExportReport report = new PstExportRunner().Run(pst, target, false);
        string root = Directory.Exists(target) ? target : Path.Combine(report.StagedIn!, Path.GetFileName(target));
        return (report.Issues.Where(i => i.Origin != IssueOrigin.Notice).Select(i => $"{i.Code}/{i.Origin}").ToArray(), File.ReadAllText(Path.Combine(ThunderbirdProfileWriter.MailRoot(root), "Inbox")));
    }

    private static bool? State(string pst)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        try { return file.TopOfPersonalFolders.GetChildFolders().First(f => f.MessageCount > 0).GetMessage(0).PC.GetBooleanProperty(PropertyID.PidTagReadReceiptRequested); }
        finally { file.CloseFile(); }
    }

    /// <summary>Outlook stores "no" once a request is answered, and so does the conversion. Every mail in two real mailboxes has the property.</summary>
    [Theory]
    [InlineData("00000000", true)]
    [InlineData("00800000", false)]
    public void ReceiptRequest_KeepsItsState(string status2, bool open)
    {
        string pst = Import(Mail(Received + Asks, status2: status2)).Pst;
        Assert.Equal(open, State(pst));
        var (codes, text) = Export(pst);
        Assert.Empty(codes);
        Assert.Contains(Asks, text);
        Assert.Contains($"X-Mozilla-Status2: {status2}\r\n", text);
    }

    [Fact]
    public void MailWithoutARequest_GetsNoState() => Assert.Null(State(Import(Mail(Received)).Pst));

    /// <summary>ContinuMail 0.3.4 kept the header but never set the property. Nobody knows whether the request was answered.</summary>
    [Theory]
    [InlineData(Received, false)]
    [InlineData(Received, true)]
    [InlineData("", true)]
    public void ReceiptRequestWithoutAState_IsKeptAndReported(string received, bool read)
    {
        string dir = Directory.CreateDirectory(Path.Combine(_dir, "old")).FullName;
        string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "S" }, [new() { TargetFolderPath = ["Inbox"], Message = new MailMessage
            { Subject = "s", TextBody = "x", IsRead = read, From = new() { Email = "a@example.com" }, TransportHeaders = received + Asks } }], dir, new ConversionReport()));
        var (codes, text) = Export(pst);
        Assert.Equal(["receipt-state-unknown/Source"], codes);
        Assert.Contains(Asks, text);
        Assert.Contains("X-Mozilla-Status2: 00000000\r\n", text);
    }

    [Theory]
    [InlineData("Expires: \r\n")]
    [InlineData("Expires: soon\r\n")]
    [InlineData("Expires: 0\r\n")]
    [InlineData("Expires: soon\r\nExpiry-Date: Sat, 11 Apr 2026 12:00:00 +0000\r\n")]
    [InlineData("Expires: Sat, 11 Apr 2026 12:00:00 +0000\r\nExpiry-Date: Sun, 12 Apr 2026 12:00:00 +0000\r\n")]
    [InlineData("Expires: Mon, 01 Jan 1500 00:00:00 +0000\r\n")]
    public void ExpiryThatNobodyChanged_StaysAsItIs(string headers)
    {
        var (codes, text) = Export(Import(Mail(headers)).Pst);
        Assert.Empty(codes);
        Assert.Contains(headers, text);
    }

    public static TheoryData<string, bool> OddLines()
    {
        var data = new TheoryData<string, bool>();
        foreach (string line in new[] { "X-Odd Name: keep me\r\n", "X-Odd Name: keep me\r\n and me\r\n\tand: me\r\n", "X-Odd\tName: a\r\n", "Sub ject: other\r\n", "X-\u00d8dd: \u00f8\r\n", "only words\r\n",
                     "only words\r\n more: words\r\n", ": no name\r\n", ">From nobody\r\n", "X-Odd Name: a\r\nX-Odd Name: b\r\n" })
            foreach (bool originals in new[] { true, false }) data.Add(line, originals);
        return data;
    }

    /// <summary>A line among the header fields that is no field stays what and where it was. The PST got a line ":" after it, and the export without the original left it out.</summary>
    [Theory]
    [MemberData(nameof(OddLines))]
    public void LineThatIsNoField_StaysInItsPlace(string line, bool originals)
    {
        string all = "X-Before: 1\r\n" + line + "X-After: 2\r\n";
        string pst = Import(Mail(all.Replace(">From", ">>From")), originals).Pst;
        var file = new PSTFile(pst, FileAccess.Read);
        try { Assert.Contains("\r\n" + all, file.TopOfPersonalFolders.GetChildFolders().First(f => f.MessageCount > 0).GetMessage(0).PC.GetStringProperty((PropertyID)0x007D)); }
        finally { file.CloseFile(); }
        var (codes, text) = Export(pst);
        Assert.Empty(codes);
        Assert.Contains("\r\n" + all.Replace(">From", ">>From"), text);
    }

    /// <summary>ContinuMail 0.3.4 put a colon on a line of its own after such a line.</summary>
    [Theory]
    [InlineData("X-Before: 1\r\nX-Odd Name: a\r\n:\r\nX-After: 2\r\n", "X-Before: 1\r\nX-Odd Name: a\r\nX-After: 2\r\n")]
    [InlineData(" more of nothing\r\nX-Before: 1\r\nX-After: 2\r\n", "X-Before: 1\r\nX-After: 2\r\n")]
    public void LineThatCannotComeBack_IsReported(string stored, string wanted)
    {
        string dir = Directory.CreateDirectory(Path.Combine(_dir, "before")).FullName;
        string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "S" }, [new() { TargetFolderPath = ["Inbox"], Message = new MailMessage
            { Subject = "s", TextBody = "x", IsRead = true, From = new() { Email = "a@example.com" }, TransportHeaders = stored } }], dir, new ConversionReport()));
        var (codes, text) = Export(pst);
        Assert.Equal(["transport-headers-omitted/Converter"], codes);
        Assert.Contains("\n" + wanted, text);
    }

    /// <summary>Lines before all fields cost the whole mail. They are damage of the source, and stay among the internet headers.</summary>
    [Theory]
    [InlineData("bad\r\n", true, "mbox")]
    [InlineData("bad\r\nworse\r\n", true, "mbox")]
    [InlineData("bad\r\nworse\r\n", false, "mbox")]
    [InlineData("bad\r\nworse\r\n", true, "maildir")]
    [InlineData("bad\r\nworse\r\n", false, "maildir")]
    [InlineData("X-Odd Name: a\r\n more: b\r\n\tand more\r\nbad\r\n", false, "maildir")]
    [InlineData("X-Odd Name: a\r\n more: b\r\n\tand more\r\nbad\r\n", true, "mbox")]
    public void LinesBeforeAllFields_KeepTheMail(string lines, bool originals, string type)
    {
        string mail = lines + "From: a@example.com\r\nTo: b@example.com\r\nSubject: s\r\nDate: Tue, 23 Dec 2025 10:00:00 +0000\r\nMessage-ID: <1@example.com>\r\n\r\nHi\r\n", path = Path.Combine(_dir, "Inbox");
        if (type == "mbox") File.WriteAllText(path, "From - Tue Dec 23 10:00:00 2025\r\n" + mail + "\r\n");
        else
        {
            foreach (string part in new[] { "cur", "tmp" }) Directory.CreateDirectory(Path.Combine(path, part));
            File.WriteAllText(Path.Combine(path, "cur", "1.eml"), mail);
        }
        ConversionReport report = new ConversionRunner().Run(new() { KeepOriginals = originals, Outputs = { new() { Name = "B", Sources = { new() { Path = path, Type = type } } } } }, Directory.CreateDirectory(Path.Combine(_dir, "o")).FullName);
        Assert.Equal(1, report.ConvertedCount);
        Assert.Equal(originals ? ["original-not-kept", "source-data-damaged"] : new[] { "source-data-damaged" }, report.Issues.Where(i => i.Origin != IssueOrigin.Notice).Select(i => i.Code).Order());
        var (codes, text) = Export(Assert.Single(Directory.GetFiles(Path.Combine(_dir, "o"), "*.pst", SearchOption.AllDirectories)));
        Assert.Empty(codes);
        Assert.Contains("\r\n" + mail, text);
    }

    /// <summary>The letter stands in the word as it is, and the word names the right character set.</summary>
    [Theory]
    [InlineData("Subject: =?iso-8859-1?Q?Fr\u00f6sche?=\r\n", "Fr\u00f6sche", true)]
    [InlineData("Subject: =?iso-8859-1?Q?Fr\u00f6sche?=\r\n", "Fr\u00f6sche", false)]
    [InlineData("Subject: a =?iso-8859-1?Q?Fr\u00f6=73che_=FC?= b\r\n", "a Fr\u00f6sche \u00fc b", true)]
    [InlineData("Subject: a =?iso-8859-1?Q?Fr\u00f6=73che_=FC?= b\r\n", "a Fr\u00f6sche \u00fc b", false)]
    public void RawLetterInAnEncodedWord_IsNoLoss(string field, string subject, bool originals)
    {
        string pst = Import(Mail("").Replace("Subject: s\r\n", field), originals, Encoding.Latin1).Pst;      // it reports nothing
        var file = new PSTFile(pst, FileAccess.Read);
        try { Assert.Equal(subject, file.TopOfPersonalFolders.GetChildFolders().First(f => f.MessageCount > 0).GetMessage(0).Subject); }
        finally { file.CloseFile(); }
        string target = pst + "-x";
        ExportReport report = new PstExportRunner().Run(pst, target, false);
        Assert.DoesNotContain(report.Issues, i => i.Origin != IssueOrigin.Notice);
        string text = File.ReadAllText(Path.Combine(ThunderbirdProfileWriter.MailRoot(target), "Inbox"), Encoding.Latin1);
        if (originals) Assert.Contains(field, text);
        else Assert.Equal(subject, MimeKit.MimeMessage.Load(new MemoryStream(Encoding.Latin1.GetBytes(text[(text.IndexOf('\n') + 1)..]))).Subject);
    }

    /// <summary>An attached mail or returned header fields with nothing in them are still there.</summary>
    [Theory]
    [InlineData("message/rfc822", "\r\n", 0, true)]
    [InlineData("message/rfc822", "\r\n", 0, false)]
    [InlineData("message/rfc822; name=x.eml", "", 0, false)]
    [InlineData("message/rfc822", "\r\n\r\n", 0, false)]
    [InlineData("message/rfc822", "\r\n\r\n\r\n", 2, false)]
    [InlineData("text/rfc822-headers", "\r\n", 0, true)]
    [InlineData("text/rfc822-headers", "\r\n", 0, false)]
    public void EmptyAttachedMail_StaysAttached(string type, string content, int size, bool originals)
    {
        string pst = Import(Mail("MIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=b\r\n", $"--b\r\nContent-Type: text/plain\r\n\r\nText\r\n--b\r\nContent-Type: {type}\r\n{content}--b--\r\n"), originals).Pst;
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            var note = file.TopOfPersonalFolders.GetChildFolders().First(f => f.MessageCount > 0).GetMessage(0);
            Assert.Equal(1, note.AttachmentCount);
            Assert.Equal(size, note.GetAttachmentObject(0).PC.GetBytesProperty(PropertyID.PidTagAttachData)?.Length ?? 0);
        }
        finally { file.CloseFile(); }
        var (codes, text) = Export(pst);
        Assert.Empty(codes);
        MimeKit.MimeMessage mail = MimeKit.MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(text[(text.IndexOf('\n') + 1)..])));
        Assert.Equal(type.Split(';')[0], Assert.IsAssignableFrom<MimeKit.MessagePart>(Assert.IsAssignableFrom<MimeKit.Multipart>(mail.Body)[1]).ContentType.MimeType);
    }

    /// <summary>Other programs put the line of an mbox file in front of the fields. It is no field, and it is not lost.</summary>
    [Theory]
    [InlineData("From x\r\n")]
    [InlineData(">From x\r\n")]
    [InlineData("From anna@example.com Mon Jan  5 09:00:00 2026\r\n")]
    [InlineData("From x\r\nFrom y\r\n")]
    [InlineData("From x\r\nodd line\r\n")]
    public void FromLineBeforeTheFields_ComesBack(string lines)
    {
        const string fields = "From: a@example.com\r\nSubject: s\r\nDate: Mon, 05 Jan 2026 09:00:00 +0000\r\n\r\nText\r\n";
        string quoted = string.Concat(lines.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Select(l => (l.TrimStart('>').StartsWith("From ") ? ">" : "") + l + "\r\n"));
        // Several lines at the very start of a mail are reported as damage, see SeveralLinesBeforeTheFields.
        foreach (string state in new[] { "", "X-Mozilla-Status: 0001\r\nX-Mozilla-Status2: 00000000\r\n" }.Skip(lines.Split('\n').Length > 2 ? 1 : 0))
            foreach (bool originals in new[] { true, false })
            {
                var (codes, text) = Export(Import("From - Mon Jan 05 10:15:00 2026\r\n" + state + quoted + fields + "\r\n", originals).Pst);
                Assert.Empty(codes);
                Assert.EndsWith(quoted + fields + "\r\n", text);
                Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, "(?m)^From "));      // still one mail
            }
    }

    /// <summary>Old programs wrote the type of a text so. It is a text here, as in Thunderbird, and is written so again.</summary>
    [Theory]
    [InlineData("text; charset=utf-8", "Hi\r\n")]
    [InlineData("", "Hi\r\n")]
    [InlineData("text/", "Hi\r\n")]
    [InlineData("multipart/mixed; boundary=b", "--b\r\nContent-Type: text/plain\r\n\r\nHi\r\n--b\r\nContent-Type: text; charset=utf-8\r\n\r\nMore\r\n--b--\r\n")]
    [InlineData("multipart/mixed; boundary=b", "--b\r\nContent-Type: text/plain\r\n\r\nHi\r\n--b\r\nContent-Type: ; name=\"a.pdf\"\r\nContent-Disposition: attachment; filename=\"a.pdf\"\r\nContent-Transfer-Encoding: base64\r\n\r\nQUJD\r\n--b--\r\n")]
    [InlineData("multipart/mixed; boundary=b", "--b\r\nContent-Type: text/plain\r\n\r\nHi\r\n--b\r\nContent-Type: message/rfc822\r\n\r\nSubject: In\r\nMIME-Version: 1.0\r\nContent-Type: text\r\n\r\nMore\r\n--b--\r\n")]
    [InlineData("text; charset=iso-8859-1", "Hi\r\n")]
    [InlineData("text/plain/x; charset=utf-8; name=a.txt", "Bl\u00e5\r\n")]
    [InlineData("multipart/mixed; boundary=b", "--b\r\nContent-Type: text/plain\r\n\r\nHi\r\n--b\r\nContent-Type: pdf; name=\"a.pdf\"\r\nContent-Disposition: attachment; filename=\"a.pdf\"\r\nContent-Transfer-Encoding: base64\r\n\r\nQUJD\r\n--b--\r\n")]
    [InlineData("multipart/mixed; boundary=b", "--b\r\nContent-Type: text/plain\r\n\r\nHi\r\n--b\r\nContent-Type: application/\r\nContent-Disposition: attachment; filename=\"a.pdf\"\r\nContent-Transfer-Encoding: base64\r\n\r\nQUJD\r\n--b--\r\n")]
    public void MalformedType_ComesBackAsItWas(string type, string body)
    {
        foreach (bool originals in new[] { true, false })
        {
            var (report, pst) = Import(Mail($"MIME-Version: 1.0\r\nContent-Type: {type}\r\n", body), originals);
            Assert.Equal(originals ? [] : ["content-type-malformed"], report.Issues.Select(i => i.Code));
            var (codes, text) = Export(pst);
            Assert.Empty(codes);
            if (originals) Assert.Contains($"Content-Type: {type}\r\n\r\n{body}", text);
            else foreach (string word in Words($"Content-Type: {type}\r\n{body}")) Assert.Contains(word, Words(text));
        }
    }

    /// <summary>Outlook has a place for one ID and one address of a file. Another one, or an empty one, is not lost.</summary>
    [Theory]
    [InlineData("Content-ID: <p1@example.com>\r\nContent-ID: <p2@example.com>\r\n")]
    [InlineData("Content-ID:\r\n")]
    [InlineData("Content-ID:\r\nContent-ID: <p1@example.com>\r\n")]
    [InlineData("Content-Location: a.png\r\nContent-Location: b.png\r\n")]
    [InlineData("Content-ID: <p1@example.com>\r\nContent-Location: a.png\r\n")]
    public void MoreThanOneIdOfAFile_ComesBack(string fields)
    {
        foreach (bool originals in new[] { true, false })
        {
            var (codes, text) = Export(Import(Mail("MIME-Version: 1.0\r\nContent-Type: multipart/related; boundary=b\r\n",
                $"--b\r\nContent-Type: text/html\r\n\r\n<p>a<img src=\"cid:p1@example.com\"></p>\r\n--b\r\nContent-Type: image/png; name=a.png\r\n{fields}Content-Transfer-Encoding: base64\r\n\r\niVBORw0KGgo=\r\n--b--\r\n"), originals).Pst);
            Assert.Empty(codes);
            string[] Lines(string all) => all.Split('\n').Select(l => l.Trim().ToLowerInvariant()).Where(l => l.StartsWith("content-id:") || l.StartsWith("content-location:")).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(Lines(fields), Lines(text));
        }
    }

    /// <summary>The text is written again in UTF-8. The old character set in front of that would make other letters of it.</summary>
    [Theory]
    [InlineData("text/plain charset=iso-8859-1", "text/plain; charset=utf-8")]
    [InlineData("text/plain, charset=iso-8859-1", "text/plain; charset=utf-8")]
    [InlineData("text charset=iso-8859-1", "text; charset=utf-8")]
    [InlineData("text; charset=iso-8859-1", "text; charset=utf-8")]
    public void MalformedType_NeverHasTwoCharacterSets(string type, string back)
    {
        var (report, pst) = Import(Mail($"MIME-Version: 1.0\r\nContent-Type: {type}\r\n"), originals: false);
        Assert.Equal(["content-type-malformed"], report.Issues.Select(i => i.Code));
        Assert.Contains($"Content-Type: {back}\r\n", Export(pst).Text);
    }

    // The type of every part, without what it says behind it.
    private static string[] Words(string mail) => System.Text.RegularExpressions.Regex.Matches(mail, "(?m)^Content-Type:([^;\\r\\n]*)").Select(m => m.Groups[1].Value.Trim()).ToArray();

    /// <summary>Some programs write "cid:" into the ID itself. A link to it then has it twice.</summary>
    [Theory]
    [InlineData("<cid:p1@example.com>", "cid:cid:p1@example.com", "cid:p1@example.com", true)]
    [InlineData("<cid:p1@example.com>", "cid:cid:p1@example.com", "cid:p1@example.com", false)]
    [InlineData("<cid:p1@example.com>", "cid:p1@example.com", "cid:p1@example.com", true)]
    [InlineData("<cid:p1@example.com>", "cid:p1@example.com", "cid:p1@example.com", false)]
    [InlineData("<p1@example.com>", "cid:p1@example.com", "p1@example.com", false)]
    public void ContentId_StaysAsItIs(string id, string link, string stored, bool originals)
    {
        string pst = Import(Mail("MIME-Version: 1.0\r\nContent-Type: multipart/related; boundary=b\r\n",
            $"--b\r\nContent-Type: text/html\r\n\r\n<p>a<img src=\"{link}\"></p>\r\n--b\r\nContent-Type: image/png; name=a.png\r\nContent-ID: {id}\r\nContent-Transfer-Encoding: base64\r\n\r\niVBORw0KGgo=\r\n--b--\r\n"), originals).Pst;
        var file = new PSTFile(pst, FileAccess.Read);
        try { Assert.Equal(stored, file.TopOfPersonalFolders.GetChildFolders().First(f => f.MessageCount > 0).GetMessage(0).GetAttachmentObject(0).PC.GetStringProperty(PropertyID.PidTagAttachContentId)); }
        finally { file.CloseFile(); }
        var (codes, text) = Export(pst);
        Assert.Empty(codes);
        Assert.Contains($"Content-ID: {id}\r\n", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"src=\"{link}\"", text);
    }

    /// <summary>The import takes ".mbox" away from the name of a file that has no index.</summary>
    [Theory]
    [InlineData("Foo.mbox")]
    [InlineData("Foo.MBOX")]
    [InlineData("Foo.mbx")]
    public void FolderNamedAsAMailFile_KeepsItsName(string name)
    {
        string dir = Directory.CreateDirectory(Path.Combine(_dir, "names")).FullName, target = Path.Combine(dir, "x");
        string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "S" }, [new() { TargetFolderPath = [name], Message = new MailMessage { Subject = "s", TextBody = "x" } }], dir, new ConversionReport()));
        ExportReport report = new PstExportRunner().Run(pst, target, false);
        Assert.DoesNotContain(report.Issues, i => i.Code == "folder-name-after-opening");      // Thunderbird shows this name at once
        Assert.Equal([name], Assert.Single(Mail2Pst.Core.Discovery.MailProfileDiscovery.Discover(target).Sources).TargetFolderPath);
        foreach (string index in Directory.GetFiles(target, "*.msf", SearchOption.AllDirectories)) File.Delete(index);
        Assert.Equal([name], Assert.Single(Mail2Pst.Core.Discovery.MailProfileDiscovery.Discover(target).Sources).TargetFolderPath);
    }

    [Theory]
    [InlineData("Content-Type: application/pdf; name=\"a.pdf\"\r\nContent-Location: \r\n")]
    [InlineData("Content-Type: text/plain; charset=\"\"; name=\"n.txt\"\r\nContent-Disposition: attachment\r\n")]
    [InlineData("Content-Type: image/png; name=\"p.png\"\r\nContent-ID: <>\r\n")]
    public void EmptyFieldOfAFile_IsNoDifference(string headers)
    {
        string mbox = Mail("MIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=b\r\n",
            $"--b\r\nContent-Type: text/plain\r\n\r\nFirst\r\n--b\r\n{headers}Content-Transfer-Encoding: base64\r\n\r\nAAEC\r\n--b\r\nContent-Type: text/plain\r\n\r\nSecond\r\n--b--\r\n");
        var (codes, text) = Export(Import(mbox).Pst);
        Assert.Empty(codes);
        Assert.True(text.IndexOf("First") < text.IndexOf("AAEC") && text.IndexOf("AAEC") < text.IndexOf("Second"));      // the arrangement is still ours
    }
}
