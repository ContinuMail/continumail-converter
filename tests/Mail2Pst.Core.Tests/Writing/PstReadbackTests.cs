// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Writing;

/// <summary>Whatever goes wrong between the converted message and the finished file must be found.</summary>
public class PstReadbackTests
{
    // Changes the message after its fingerprint was taken, as a fault in the writer would.
    private sealed class FaultyWriter(Action<MailMessage>? fault) : PstWriter
    {
        internal override void WriteMessageCore(PSTFile file, PSTFolder folder, MailMessage message)
        {
            fault?.Invoke(message);
            base.WriteMessageCore(file, folder, message);
        }
    }

    private static MailMessage Mail() => new()
    {
        Subject = "Re: Secret æøå", TextBody = "Hello\r\nyou", HtmlBody = "<p>Hello</p><img src=\"cid:p\">",
        From = new() { Name = "Anna", Email = "anna@example.com" }, Sender = new() { Email = "office@example.com" },
        To = { new() { Name = "Bo", Email = "bo@example.org" }, new() { Email = "root" } }, Cc = { new() { Name = "Cara", Email = "cara@example.org" } },
        Bcc = { new() { Email = "dan@example.org" } }, ReplyTo = { new() { Name = "Desk", Email = "desk@example.com" } },
        Date = new DateTimeOffset(2024, 3, 5, 10, 41, 0, TimeSpan.FromHours(1)), ReceivedDate = new DateTimeOffset(2024, 3, 5, 10, 42, 7, TimeSpan.Zero),
        MessageId = "<m@example.com>", InReplyTo = "<p@example.com>", References = "<r@example.com> <p@example.com>",
        TransportHeaders = "Subject: Secret\r\n", IsRead = false, IsReplied = true, IsForwarded = true, IsFlagged = true, Importance = MailImportance.High,
        Sensitivity = 2, ReadReceiptRequested = true, Expires = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), Layout = "1;x;y", ThreadIndex = new byte[22], Categories = { "Work", "Home" },
        Attachments =
        {
            new() { FileName = "p.png", MimeType = "image/png", ContentId = "p", IsInline = true, Content = AttachmentContent.FromBytes([1, 2, 3]) },
            new() { FileName = "n.txt", MimeType = "text/plain", Charset = "utf-8", ContentLocation = "n", Content = AttachmentContent.FromBytes(new byte[20_000]) },
            new() { FileName = "empty", Content = AttachmentContent.FromBytes([]) },
        },
    };

    private static string[] Codes(Action<MailMessage>? fault = null, Action<string>? afterwards = null, params MailMessage[] more)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var report = new ConversionReport();
            var writer = new FaultyWriter(fault);
            var planned = more.Prepend(Mail()).Select((m, i) => new PlannedMessage { TargetFolderPath = new[] { i % 2 == 0 ? "Inbox" : "Sent" }, Message = m });
            var files = writer.WritePlan(new PstOutputPlan { Name = "A" }, planned.ToArray(), dir.FullName, report);
            afterwards?.Invoke(Assert.Single(files));
            PstReadback.Compare(files, writer.Expected, report, default);
            Assert.DoesNotContain(report.Warnings, w => w.Reason.Contains("Secret") || w.Reason.Contains("example"));
            return report.Issues.Select(i => i.Code).ToArray();
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void FaithfulFile_RaisesNothing() =>
        Assert.Empty(Codes(null, null, new MailMessage(), new MailMessage { IsDraft = true, TextBody = "" }, new MailMessage { HtmlBody = "" }, Mail()));

    // Enough messages for several readers at once.
    [Fact]
    public void ManyMessages_AreAllCompared()
    {
        var many = Enumerable.Range(0, 400).Select(i => new MailMessage { Subject = $"m{i}", TextBody = $"Text {i}" }).ToArray();
        Assert.Empty(Codes(null, null, many));
        Assert.Equal(new[] { "readback-mismatch" }, Codes(m => { if (m.Subject == "m237") m.TextBody = "x"; }, null, many));
    }

    public static TheoryData<string> Faults => new(All.Select(f => f.Name));

    private static readonly (string Name, Action<MailMessage> Do)[] All =
    [
        ("subject", m => m.Subject += "."), ("text", m => m.TextBody = "Helo\r\nyou"), ("html", m => m.HtmlBody += " "), ("no text", m => m.TextBody = null),
        ("author", m => m.From!.Email = "eve@example.com"), ("author name", m => m.From!.Name = "Eve"), ("sender", m => m.Sender = null),
        ("recipient", m => m.To[0].Email = "eve@example.org"), ("recipient name", m => m.To[0].Name = null), ("lost recipient", m => m.Cc.Clear()),
        ("role", m => { m.To.Add(m.Bcc[0]); m.Bcc.Clear(); }), ("reply", m => m.ReplyTo.Clear()), ("date", m => m.Date = m.Date!.Value.AddSeconds(1)),
        ("received", m => m.ReceivedDate = null), ("id", m => m.MessageId = null), ("parent", m => m.InReplyTo = null), ("references", m => m.References = "<p@example.com>"),
        ("headers", m => m.TransportHeaders = null), ("read", m => m.IsRead = true), ("replied", m => m.IsReplied = false), ("forwarded", m => m.IsForwarded = false),
        ("star", m => m.IsFlagged = false), ("importance", m => m.Importance = MailImportance.Low), ("sensitivity", m => m.Sensitivity = 0),
        ("receipt", m => m.ReadReceiptRequested = false), ("expiry", m => m.Expires = null), ("layout", m => m.Layout = null), ("category", m => m.Categories.RemoveAt(1)),
        ("conversation", m => m.ThreadIndex = null), ("draft", m => m.IsDraft = true),
        ("lost file", m => m.Attachments.RemoveAt(2)), ("file order", m => m.Attachments.Reverse()), ("file name", m => m.Attachments[1].FileName = "m.txt"),
        ("file type", m => m.Attachments[1].MimeType = "text/html"), ("file byte", m => m.Attachments[0].Content = AttachmentContent.FromBytes([1, 2, 4])),
        ("content id", m => m.Attachments[0].ContentId = "q"), ("inline", m => m.Attachments[0].IsInline = false), ("charset", m => m.Attachments[1].Charset = null),
        ("location", m => m.Attachments[1].ContentLocation = null),
    ];

    [Theory, MemberData(nameof(Faults))]
    public void AnyChangeWhileWriting_IsDetected(string fault) =>
        Assert.Equal(new[] { "readback-mismatch" }, Codes(All.Single(f => f.Name == fault).Do));

    [Fact]
    public void MessageLostFromTheFile_IsDetected()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var report = new ConversionReport();
            var writer = new PstWriter();
            var files = writer.WritePlan(new PstOutputPlan { Name = "A" }, new[] { new PlannedMessage { TargetFolderPath = new[] { "Inbox" }, Message = Mail() } }, dir.FullName, report);
            PstReadback.Compare(files, writer.Expected.Concat(writer.Expected).ToList(), report, default);
            Assert.Equal("readback-mismatch", Assert.Single(report.Issues).Code);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void ShortenedSubject_IsReported() =>
        Assert.Equal(new[] { "content-changed" }, Codes(null, null, new MailMessage { Subject = new string('x', 400) }));
}
