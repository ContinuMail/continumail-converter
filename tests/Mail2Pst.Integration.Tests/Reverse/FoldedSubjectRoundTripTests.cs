// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using Mail2Pst.Core;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>A subject over several lines. Many older programs begin the next line with a tab, which stands for the space.</summary>
public sealed class FoldedSubjectRoundTripTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(_dir, true); }

    private string Import(string mbox)
    {
        string root = Path.Combine(_dir, Guid.NewGuid().ToString("N")), folder = Directory.CreateDirectory(Path.Combine(root, "Mail", "Local Folders")).FullName;
        File.WriteAllText(Path.Combine(folder, "Inbox"), mbox);
        ConversionReport report = new ConversionRunner().Run(ConfigFromDiscovery.Build(MailProfileDiscovery.Discover(root), new() { ProfilePath = root }), Directory.CreateDirectory(Path.Combine(_dir, Guid.NewGuid().ToString("N"))).FullName);
        return Assert.Single(report.WrittenFiles());
    }

    private string Export(string pst)
    {
        ExportReport report = new PstExportRunner().Run(pst, Path.Combine(_dir, Guid.NewGuid().ToString("N")), false);
        Assert.Empty(report.Issues);
        return File.ReadAllText(report.MboxFiles.Single(f => new FileInfo(f).Length > 0));
    }

    private static string? Subject(string pst)
    {
        static IEnumerable<MessageObject> Mails(PSTFolder folder) => Enumerable.Range(0, folder.MessageCount).Select(folder.GetMessage).Concat(folder.GetChildFolders().SelectMany(Mails));
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            string? subject = Mails(file.TopOfPersonalFolders).Single().PC.GetStringProperty(PropertyID.PidTagSubject);
            return subject is ['\u0001', _, ..] ? subject[2..] : subject;
        }
        finally { file.CloseFile(); }
    }

    [Theory]
    [InlineData("\n", "zebra\n\tlion", "zebra lion")]
    [InlineData("\r\n", "zebra\n\tlion", "zebra lion")]
    [InlineData("\n", "zebra \n\tlion", "zebra  lion")]
    [InlineData("\n", "zebra\n\t\tlion", "zebra \tlion")]
    [InlineData("\n", "zebra\n lion", "zebra lion")]
    [InlineData("\n", "zebra\tlion", "zebra\tlion")]
    [InlineData("\n", "=?utf-8?Q?bl=C3=A5?=\n\t=?utf-8?Q?b=C3=A6r?=", "blåbær")]
    public void ASubjectOverTwoLines_ComesBack_WithoutAnAlarm(string end, string subject, string inOutlook)
    {
        string pst = Import($"From - Thu Jan 01 00:00:00 2026\nX-Mozilla-Status: 0001\nX-Mozilla-Status2: 00000000\nFrom: a@example.com\nTo: b@example.org\nSubject: {subject}\nMessage-ID: <f1@example.com>\nDate: Thu, 1 Jan 2026 10:00:00 +0000\n\nText\n".Replace("\n", end));
        Assert.Equal(inOutlook, Subject(pst));
        Assert.Contains($"Subject: {subject}\n", Export(pst).Replace("\r\n", "\n"));
    }

    [Theory]
    [InlineData("A real tab\tin a subject that is so long that the export has to break it\tinto lines, and the tab may stand\tat the end of one of these lines")]
    [InlineData("Words that are so long that a line of the field ends right before the tab here\tand go on")]
    public void ARealTab_InALongSubjectOfOutlook_StaysATab(string subject)
    {
        string pst = Path.Combine(_dir, "a.pst");
        OddAttachmentTests.WriteMail(pst, (_, note) =>
        {
            note.PC.SetStringProperty(PropertyID.PidTagSubject, subject);
            note.PC.SetStringProperty(PropertyID.PidTagBody, "Text\r\n");
        });
        Assert.Equal(subject, Subject(Import(Export(pst))));
    }
}
