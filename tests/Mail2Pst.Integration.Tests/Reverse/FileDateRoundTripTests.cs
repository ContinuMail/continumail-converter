// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using Mail2Pst.Core;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using Microsoft.Data.Sqlite;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>
/// When a file was made and changed. Outlook 16 notes both for a file that the user attaches: ten mails with the same
/// file have the same dates, and none of them is that of the mail. For a file out of a mail it notes nothing.
/// </summary>
public sealed class FileDateRoundTripTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(_dir, true); }

    private static readonly DateTime Made = new(2019, 3, 5, 9, 8, 7, 654, DateTimeKind.Utc), Changed = new(2019, 11, 30, 23, 59, 58, 999, DateTimeKind.Utc);
    private static DateTime Second(DateTime t) => new(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);

    private (string Pst, string[] Codes) Import(string root)
    {
        ConversionReport report = new ConversionRunner().Run(ConfigFromDiscovery.Build(MailProfileDiscovery.Discover(root), new() { ProfilePath = root }), Directory.CreateDirectory(Path.Combine(_dir, Guid.NewGuid().ToString("N"))).FullName);
        return (Assert.Single(report.WrittenFiles()), report.Issues.Select(i => i.Code).Distinct().ToArray());
    }

    private (string Root, string Text) Export(string pst)
    {
        ExportReport report = new PstExportRunner().Run(pst, Path.Combine(_dir, Guid.NewGuid().ToString("N")), false);
        Assert.Empty(report.Issues);
        return (report.OutputRoot, File.ReadAllText(report.MboxFiles.Single(f => new FileInfo(f).Length > 0)));
    }

    private static (DateTime?, DateTime?)[] Dates(string pst)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            return Mails(file.TopOfPersonalFolders).SelectMany(m => Enumerable.Range(0, m.AttachmentCount).Select(i => m.GetAttachmentObject(i).PC))
                .Select(a => (a.GetDateTimeProperty(PropertyID.PidTagCreationTime), a.GetDateTimeProperty(PropertyID.PidTagLastModificationTime))).ToArray();
        }
        finally { file.CloseFile(); }
    }

    private static IEnumerable<MessageObject> Mails(PSTFolder folder) =>
        Enumerable.Range(0, folder.MessageCount).Select(folder.GetMessage).Concat(folder.GetChildFolders().SelectMany(Mails));

    [Theory]
    [InlineData("a.bin", "application/octet-stream")]
    [InlineData("a.txt", "text/plain")]
    [InlineData("a.eml", "message/rfc822")]
    public void DatesOfAFile_GoToThunderbirdAndBack(string name, string type)
    {
        string pst = Path.Combine(_dir, "a.pst");
        OddAttachmentTests.WriteMail(pst, (file, note) =>
        {
            note.PC.SetStringProperty(PropertyID.PidTagBody, "Text\r\n");
            foreach (bool dated in new[] { true, false })
                new AttachmentWriter().Write(file, note, new AttachmentSpec(dated ? name : "undated.bin", dated ? type : "application/octet-stream",
                    Mail2Pst.Core.Models.AttachmentContent.FromBytes(dated ? "From: a@example.com\r\nSubject: S\r\n\r\nInner\r\n"u8.ToArray() : [1, 2, 3])) { Created = dated ? Made : null, Modified = dated ? Changed : null });
        });
        Assert.Equal([(Made, Changed), (null, null)], Dates(pst));
        var (root, text) = Export(pst);
        Assert.Contains("creation-date=\"Tue, 05 Mar 2019 09:08:07 +0000\"", text);
        Assert.Contains("modification-date=\"Sat, 30 Nov 2019 23:59:58 +0000\"", text);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, "creation-date"));
        var (again, codes) = Import(root);
        Assert.Empty(codes);
        // An attached mail is one in Outlook, and that has no such dates. They stay in the note of the mail.
        if (type != "message/rfc822") Assert.Equal([(Second(Made), Second(Changed)), (null, null)], Dates(again));   // a mail has no parts of a second
        Assert.Contains("creation-date=\"Tue, 05 Mar 2019 09:08:07 +0000\"", Export(again).Text);
    }

    [Theory]
    [InlineData("creation-date=\"Tue, 5 Mar 2019 10:08:07 +0100\"; modification-date=\"Sat, 30 Nov 2019 23:59:58 GMT\"", true, true)]
    [InlineData("modification-date=\"Sat, 30 Nov 2019 23:59:58 +0000\"", false, true)]
    [InlineData("creation-date=\"yesterday\"; modification-date=\"Sat, 30 Nov 2019 23:59:58\"", false, false)]    // no date, and one without a zone
    [InlineData("creation-date=\"Tue, 5 Mar 1500 10:08:07 +0100\"", false, false)]      // Outlook has no such time
    public void DatesInAMail_AreThoseOfTheFileInOutlook(string said, bool made, bool changed)
    {
        string profile = Path.Combine(_dir, "tb"), box = Path.Combine(Directory.CreateDirectory(Path.Combine(profile, "Mail", "Local Folders")).FullName, "Inbox");
        string mail = "From: a@example.com\nSubject: S\nMessage-ID: <t@example.com>\nDate: Thu, 1 Jan 2026 10:00:00 +0000\nMIME-Version: 1.0\nContent-Type: multipart/mixed; boundary=b\n\n--b\nContent-Type: text/plain\n\nText\n--b\n" +
            "Content-Type: application/octet-stream\nContent-Transfer-Encoding: base64\nContent-Disposition: attachment; filename=a.bin; " + said + "\n\nAAEC\n--b--\n";
        File.WriteAllText(box, "From - Thu Jan 01 00:00:00 2026\nX-Mozilla-Status: 0001\nX-Mozilla-Status2: 00000000\n" + mail + "\n");
        var (pst, codes) = Import(profile);
        Assert.Empty(codes);
        Assert.Equal((made ? Second(Made) : (DateTime?)null, changed ? Second(Changed) : null), Assert.Single(Dates(pst)));
        Assert.EndsWith("\n" + mail + "\n", Export(pst).Text);

        // The file gets another date in Outlook. The words of the mail were about the old one.
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            file.BeginSavingChanges();
            MessageObject m = Mails(file.TopOfPersonalFolders).Single();
            m.PC.SetStringProperty(PropertyID.PidTagBody, "Edited");
            AttachmentObject a = m.GetAttachmentObject(0);
            a.PC.SetDateTimeProperty(PropertyID.PidTagCreationTime, new DateTime(2022, 2, 2, 2, 2, 2, DateTimeKind.Utc));
            a.SaveChanges(m.SubnodeBTree);
            m.SaveChanges();
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
        string text = Export(pst).Text;
        Assert.Contains("creation-date=\"Wed, 02 Feb 2022 02:02:02 +0000\"", text);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, "creation-date"));
        if (changed) Assert.Contains(System.Text.RegularExpressions.Regex.Match(said, "modification-date=\"[^\"]*\"").Value, text);     // that one is as it was
    }
}
