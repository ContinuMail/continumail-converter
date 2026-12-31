// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Text;
using Mail2Pst.Core;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Reverse;
using Microsoft.Data.Sqlite;
using MimeKit;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>Outlook cannot open a file without a name, so the PST gets one. It is ours and must not stay in the mail.</summary>
public sealed class NamelessFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(_dir, true); }

    private const string Pdf = "Content-Type: application/pdf\nContent-Disposition: attachment\nContent-Transfer-Encoding: base64\n\nJVBERi0xLjcg\n";
    private const string Text = "Content-Type: text/x-log\nContent-Disposition: attachment\n\nline one\n";
    private const string Mail = "Content-Type: message/rfc822\nContent-Disposition: attachment\n\nFrom: c@example.com\nSubject: Inner\nMessage-ID: <i@example.com>\n\ninside\n";

    private string Import(string part)
    {
        string root = Directory.CreateDirectory(Path.Combine(_dir, Guid.NewGuid().ToString("N"))).FullName, mail = Directory.CreateDirectory(Path.Combine(root, "Mail", "Local Folders")).FullName;
        File.WriteAllText(Path.Combine(mail, "Inbox"),
            "From - Thu Dec 24 00:00:00 2026\nX-Mozilla-Status: 0001\nFrom: a@example.com\nTo: b@example.com\nSubject: nameless\nMessage-ID: <n@example.com>\nDate: Wed, 23 Dec 2026 00:00:00 +0000\n" +
            "MIME-Version: 1.0\nContent-Type: multipart/mixed; boundary=\"b1\"\n\n--b1\nContent-Type: text/plain\n\nsee the file\n--b1\n" + part + "\n--b1--\n\n", new UTF8Encoding(false));
        var report = new ConversionRunner().Run(ConfigFromDiscovery.Build(MailProfileDiscovery.Discover(root), new() { ProfilePath = root }), Directory.CreateDirectory(Path.Combine(root, "out")).FullName);
        Assert.Empty(report.Issues.Where(i => i.Code != "read-state-missing").Select(i => i.Code));
        return Assert.Single(report.WrittenFiles());
    }

    private static string Edit(string pst, Action<MessageObject, AttachmentObject> change)
    {
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            file.BeginSavingChanges();
            PSTFolder inbox = Find(file.TopOfPersonalFolders)!;
            MessageObject note = inbox.GetMessage(0);
            AttachmentObject attachment = note.GetAttachmentObject(0);
            // An attached mail has no file name of ours at all. Outlook shows its subject.
            string name = attachment.PC.GetStringProperty(PropertyID.PidTagAttachLongFilename) ?? attachment.PC.GetStringProperty(PropertyID.PidTagDisplayName);
            change(note, attachment);
            attachment.SaveChanges(note.SubnodeBTree);
            note.SaveChanges();
            file.EndSavingChanges();
            return name;
        }
        finally { file.CloseFile(); }

        static PSTFolder? Find(PSTFolder folder) => folder.MessageCount > 0 ? folder : folder.GetChildFolders().Select(Find).FirstOrDefault(f => f is not null);
    }

    private static (string? Name, string? TypeName, string[] Codes) Export(string pst)
    {
        var report = new PstExportRunner().Run(pst, pst + ".out", false);
        using var stream = new MemoryStream(File.ReadAllBytes(Assert.Single(report.MboxFiles, f => new FileInfo(f).Length > 0)));
        MimeMessage mail = new MimeParser(stream, MimeFormat.Mbox).ParseMessage();
        MimeEntity part = Assert.IsAssignableFrom<Multipart>(mail.Body)[1];
        return (part.ContentDisposition?.FileName, part.ContentType.Name, report.Issues.Select(i => i.Code).Where(c => c != "folder-name-after-opening").ToArray());
    }

    public static TheoryData<string> Parts => [Pdf, Text, Mail];

    [Theory, MemberData(nameof(Parts))]
    public void MadeUpName_IsThereInOutlookAndGoneAfterwards(string part)
    {
        string pst = Import(part);
        Assert.NotEmpty(Edit(pst, (_, _) => { }));
        Assert.Equal((null, null), Export(pst) is var e ? (e.Name, e.TypeName) : default);
    }

    /// <summary>An edit of the text makes the note about the arrangement of the mail invalid. The name is still ours.</summary>
    [Theory, MemberData(nameof(Parts))]
    public void MadeUpName_IsGoneAlsoWhenTheTextWasEdited(string part)
    {
        string pst = Import(part);
        Edit(pst, (note, _) => note.PC.SetStringProperty(PropertyID.PidTagBody, "edited in Outlook"));
        var (name, typeName, codes) = Export(pst);
        Assert.Equal((null, null), (name, typeName));
        Assert.DoesNotContain(codes, c => c.StartsWith("mail-", StringComparison.Ordinal) || c.Contains("readback"));
    }

    [Theory, MemberData(nameof(Parts))]
    public void NameThatTheUserGave_Stays(string part)
    {
        string pst = Import(part);
        Edit(pst, (_, file) =>
        {
            foreach (var id in new[] { PropertyID.PidTagAttachLongFilename, PropertyID.PidTagAttachFilename, PropertyID.PidTagDisplayName }) file.PC.SetStringProperty(id, "mine.eml");
        });
        Assert.Equal("mine.eml", Export(pst).Name);
    }

    /// <summary>A copy of a mail that Thunderbird attached has these lines, and Outlook shows what they say.</summary>
    [Fact]
    public void StateOfAnAttachedMail_IsThereInOutlookAndComesBack()
    {
        const string state = "X-Mozilla-Status: 0007\nX-Mozilla-Status2: 00000000\nX-Mozilla-Keys: $label1\n";
        string pst = Import(Mail.Replace("From: c@", state + "From: c@"));
        Edit(pst, (note, file) =>
        {
            MessageObject inner = file.OpenMessage();
            var keywords = (PropertyID)PropertyNameToIDMap.ResolveStringNamedProperty(note.File, 2, "Keywords")!.Value;
            Assert.Equal(["Important"], PropertyContext.DeserializeMultiString(inner.PC.GetRecordByPropertyID(keywords) is { } r ? inner.PC.GetExternalRecordData(r) : []));
            Assert.Equal((2, 102), (inner.PC.GetInt32Property((PropertyID)0x1090), inner.PC.GetInt32Property((PropertyID)0x1081)));
        });
        var report = new PstExportRunner().Run(pst, pst + ".state", false);
        Assert.Contains(state + "From: c@example.com", File.ReadAllText(Assert.Single(report.MboxFiles, f => new FileInfo(f).Length > 0)).Replace("\r\n", "\n"));
        Assert.Equal(1, report.OriginalsReturned);
    }

    /// <summary>The ending decides whether Outlook can open the file. It blocks files that are programs altogether.</summary>
    [Theory]
    [InlineData("text/plain", "attachment-1.txt")]
    [InlineData("application/vnd.openxmlformats-officedocument.wordprocessingml.document", "attachment-1.docx")]
    [InlineData("application/pdf", "attachment-1.pdf")]
    [InlineData("text/x-vcard", "attachment-1.vcf")]
    [InlineData("application/hta", "attachment-1")]
    [InlineData("application/x-msdownload", "attachment-1")]
    [InlineData("application/octet-stream", "attachment-1")]
    public void MadeUpName_HasTheEndingOfTheType(string type, string expected) =>
        Assert.Equal(expected, Edit(Import(Pdf.Replace("application/pdf", type)), (_, _) => { }));

    [Fact]
    public void NameInTheMail_IsNotTakenForOurs()
    {
        string pst = Import(Pdf.Replace("attachment\n", "attachment; filename=\"attachment-1.pdf\"\n"));
        Edit(pst, (note, _) => note.PC.SetStringProperty(PropertyID.PidTagBody, "edited in Outlook"));
        Assert.Equal("attachment-1.pdf", Export(pst).Name);
    }
}
