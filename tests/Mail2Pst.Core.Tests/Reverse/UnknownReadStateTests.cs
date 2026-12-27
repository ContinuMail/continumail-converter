// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

/// <summary>The PST remembers that nobody knew whether a mail was read, until somebody reads it in Outlook.</summary>
public sealed class UnknownReadStateTests
{
    [Theory]
    [InlineData(ReadStateSource.None, false, 1)]
    [InlineData(ReadStateSource.None, true, 0)]
    [InlineData(ReadStateSource.Header, false, 0)]
    public void UnknownState_IsSaidAgainUntilTheMailIsRead(ReadStateSource source, bool readInOutlook, int count)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var mail = new MailMessage { Subject = "a", TextBody = "b", IsRead = false, ReadStateSource = source };
            string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, [new() { TargetFolderPath = ["Inbox"], Message = mail }], dir.FullName, new ConversionReport()));
            if (readInOutlook)
            {
                var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
                file.BeginSavingChanges();
                MessageObject note = file.TopOfPersonalFolders.FindChildFolder("Inbox")!.GetMessage(0);
                note.PC.SetInt32Property(PropertyID.PidTagMessageFlags, note.PC.GetInt32Property(PropertyID.PidTagMessageFlags)!.Value | 1);
                note.SaveChanges();
                file.EndSavingChanges();
                file.CloseFile();
            }
            ExportReport report = new PstExportRunner().Run(pst, Path.Combine(dir.FullName, "out"), false);
            Assert.Equal(count, report.Issues.Where(i => i.Code == "read-state-missing" && i.Origin == IssueOrigin.Notice).Sum(i => i.Count));
            Assert.Equal(RunOutcome.Complete, report.Outcome);
            string text = File.ReadAllText(Directory.GetFiles(Path.Combine(dir.FullName, "out"), "Inbox", SearchOption.AllDirectories).Single());
            Assert.Contains(readInOutlook ? "X-Mozilla-Status: 0001" : "X-Mozilla-Status: 0000", text);
        }
        finally { dir.Delete(true); }
    }
}
