// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reverse;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

/// <summary>A PST of an earlier version has the times as that version read them. Its own fields must come back all the same.</summary>
public sealed class EarlierPstDatesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private const int Expiry = 0x0015, Delivered = 0x0E06, Sent = 0x0039;

    // Converts a mail with these fields, puts in what an earlier version stored, and exports it.
    private (string[] Codes, string Text) Export(string fields, Action<PropertyContext> asBefore)
    {
        string box = Path.Combine(_dir, "Inbox"), made = Directory.CreateDirectory(Path.Combine(_dir, "o")).FullName, target = Path.Combine(_dir, "x");
        File.WriteAllText(box, "From - Tue Dec 23 10:00:00 2025\nX-Mozilla-Status: 0001\n" + fields + "From: a@example.com\nTo: b@example.com\nSubject: s\nDate: Mon, 5 Jan 2026 07:00:00 +0000\nMessage-ID: <1@example.com>\n\nx\n", new UTF8Encoding(false));
        new ConversionRunner().Run(new() { KeepOriginals = false, Outputs = { new() { Name = "B", Sources = { new() { Path = box, Type = "mbox" } } } } }, made);
        string pst = Assert.Single(Directory.GetFiles(made, "*.pst", SearchOption.AllDirectories));
        var file = new PSTFile(pst);
        try
        {
            file.BeginSavingChanges();
            MessageObject mail = file.TopOfPersonalFolders.GetChildFolders().First(f => f.MessageCount > 0).GetMessage(0);
            asBefore(mail.PC);
            mail.SaveChanges();
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
        ExportReport report = new PstExportRunner().Run(pst, target, false);
        string root = Directory.Exists(target) ? target : Path.Combine(report.StagedIn!, Path.GetFileName(target));
        return (report.Issues.Select(i => i.Code!).ToArray(), File.ReadAllText(Path.Combine(ThunderbirdProfileWriter.MailRoot(root), "Inbox")).Replace("\r\n", "\n"));
    }

    /// <summary>Nobody can tell whether it was removed in Outlook or never read, so it stays and the report says so.</summary>
    [Theory]
    [InlineData("Expires: 5th Jan 2026 10:15:00 +0000\n")]
    [InlineData("Expires: Mon, 5 Jan. 2026 10:15:00 +0000\n")]
    public void ExpiryThatWasNotRead_IsKept(string field)
    {
        var (codes, text) = Export(field, pc => pc.RemoveProperty((PropertyID)Expiry));
        Assert.Contains(field, text, StringComparison.Ordinal);
        Assert.Equal(["stored-value-unverified"], codes);
    }

    [Fact]
    public void ExpiryThatWasRemoved_StaysAway()
    {
        var (codes, text) = Export("Expires: Mon, 5 Jan 2026 10:15:00 +0000\n", pc => pc.RemoveProperty((PropertyID)Expiry));
        Assert.DoesNotContain("Expires", text, StringComparison.Ordinal);
        Assert.Equal(["stored-value-unverified"], codes);
    }

    [Fact]
    public void ExpiryThatWasTakenAsMidnight_IsTheSameField()
    {
        var (codes, text) = Export("Expires: Mon, 5 Jan 2026\n", pc => pc.SetDateTimeProperty((PropertyID)Expiry, new DateTime(2026, 1, 5, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Contains("Expires: Mon, 5 Jan 2026\n", text, StringComparison.Ordinal);
        Assert.Empty(codes);
    }

    [Fact]
    public void HopThatIsReadNow_IsTheTimeOfDelivery()
    {
        var (codes, text) = Export("Received: from a by b; 5th Jan 2026 10:15:00 +0000\n", pc => Assert.Equal(new DateTime(2026, 1, 5, 10, 15, 0), pc.GetDateTimeProperty((PropertyID)Delivered)));
        Assert.DoesNotContain("Delivery-Date", text, StringComparison.Ordinal);
        Assert.Empty(codes);
    }

    [Fact]
    public void HopThatWasNotRead_BringsNoDeliveryDate()
    {
        var (codes, text) = Export("Received: from a by b; 5th Jan 2026 10:15:00 +0000\n", pc => pc.SetDateTimeProperty((PropertyID)Delivered, pc.GetDateTimeProperty((PropertyID)Sent)!.Value));
        Assert.DoesNotContain("Delivery-Date", text, StringComparison.Ordinal);
        Assert.Empty(codes);
    }
}
