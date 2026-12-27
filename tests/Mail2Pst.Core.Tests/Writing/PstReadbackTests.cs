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
    public void NonMailRowsAreAlsoCompared()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var report = new ConversionReport();
            DateTime start = new(2025, 5, 2, 12, 0, 0, DateTimeKind.Utc);
            var writer = new PstWriter();
            var files = writer.WritePlan(new PstOutputPlan { Name = "A" }, [],
                [new() { TargetFolderPath = ["People"], Contact = new() { DisplayName = "Alice" } }], [],
                [new() { TargetFolderPath = ["Tasks"], Task = new() { Subject = "Call" } }], [],
                [new() { TargetFolderPath = ["Calendar"], Appointment = new() { Subject = "Visit", StartUtc = start, EndUtc = start.AddHours(1) } }], [],
                dir.FullName, report);
            PstReadback.Compare(files, writer.Expected, report, default);
            Assert.DoesNotContain(report.Issues, i => i.Code == "readback-mismatch");
            PstReadback.Compare([], writer.Expected, report, default);
            Assert.Equal(3, report.Issues.Count(i => i.Code == "readback-mismatch"));
            var file = new PSTFile(Assert.Single(files), FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            try
            {
                file.BeginSavingChanges();
                foreach (string name in new[] { "People", "Tasks", "Calendar" })
                {
                    var row = file.TopOfPersonalFolders.FindChildFolder(name).GetMessage(0);
                    row.PC.SetStringProperty(name == "People" ? PropertyID.PidTagMobileTelephoneNumber : PropertyID.PidTagBody, "changed");
                    row.SaveChanges();
                }
                file.EndSavingChanges();
            }
            finally { file.CloseFile(); }
            var changed = new ConversionReport();
            PstReadback.Compare(files, writer.Expected, changed, default);
            Assert.Equal(3, changed.Issues.Count(i => i.Code == "readback-mismatch"));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void FaithfulFile_RaisesNothing() =>
        Assert.Empty(Codes(null, null, new MailMessage(), new MailMessage { IsDraft = true, TextBody = "" }, new MailMessage { HtmlBody = "" }, Mail()));

    [Theory]
    [InlineData(null)]
    [InlineData("gone")]
    [InlineData("seal")]      // the original would never be used
    [InlineData("content")]
    [InlineData("other")]     // a value that the seal covers was written after it
    public void TheKeptOriginal_IsCompared(string? fault)
    {
        MailMessage kept = Mail();
        kept.Subject = "Kept";
        kept.Kept = Mail2Pst.Core.Parsing.Mime.KeptSource.Of(new MemoryStream("Subject: Kept\r\n\r\nHello\r\n"u8.ToArray()), [], []);
        string[] codes = Codes(null, fault is null ? (Action<string>?)null : path =>
        {
            var file = new PSTFile(path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            file.BeginSavingChanges();
            MessageObject note = file.TopOfPersonalFolders.FindChildFolder("Sent").GetMessage(0);
            byte[] value = note.PC.GetBytesProperty(Mail2Pst.Core.Parsing.Mime.KeptSource.Property);
            if (fault == "gone") note.PC.RemoveProperty(Mail2Pst.Core.Parsing.Mime.KeptSource.Property);
            else if (fault == "other") note.PC.SetInt32Property((PropertyID)0x0026, -1);
            else
            {
                value[fault == "seal" ? 10 : value.Length - 6] ^= 1;
                note.PC.SetBytesProperty(Mail2Pst.Core.Parsing.Mime.KeptSource.Property, value);
            }
            note.SaveChanges();
            file.EndSavingChanges();
            file.CloseFile();
        }, kept);
        Assert.Equal(fault is null ? [] : ["readback-mismatch"], codes);
    }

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
        ("conversation", m => m.ThreadIndex = null), ("draft", m => m.IsDraft = true), ("unknown read state", m => m.ReadStateSource = ReadStateSource.Header),
        ("topic", m => m.ThreadTopic = "Changed topic"),
        ("lost file", m => m.Attachments.RemoveAt(2)), ("file order", m => m.Attachments.Reverse()), ("file name", m => m.Attachments[1].FileName = "m.txt"),
        ("file type", m => m.Attachments[1].MimeType = "text/html"), ("file byte", m => m.Attachments[0].Content = AttachmentContent.FromBytes([1, 2, 4])),
        ("content id", m => m.Attachments[0].ContentId = "q"), ("inline", m => m.Attachments[0].IsInline = false), ("charset", m => m.Attachments[1].Charset = null),
        ("location", m => m.Attachments[1].ContentLocation = null), ("made-up name", m => m.Attachments[1].NameMadeUp = true),
    ];

    [Theory, MemberData(nameof(Faults))]
    public void AnyChangeWhileWriting_IsDetected(string fault) =>
        Assert.Equal(new[] { "readback-mismatch" }, Codes(All.Single(f => f.Name == fault).Do));

    /// <summary>The first says which text Outlook shows, the second how it reads the letters.</summary>
    [Theory]
    [InlineData(0x1016, 1)]
    [InlineData(0x1016, null)]
    [InlineData(0x3FDE, 1255)]
    [InlineData(0x3FDE, null)]
    public void AnotherTextOrCodePage_IsDetected(int property, int? value) =>
        Assert.Equal(new[] { "readback-mismatch" }, Codes(null, path =>
        {
            var file = new PSTFile(path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            file.BeginSavingChanges();
            var row = file.TopOfPersonalFolders.FindChildFolder("Inbox").GetMessage(0);
            if (value is { } number) row.PC.SetInt32Property((PropertyID)property, number); else row.PC.RemoveProperty((PropertyID)property);
            row.SaveChanges(); file.EndSavingChanges(); file.CloseFile();
        }));

    /// <summary>One lost value of a contact, a task or an appointment.</summary>
    [Theory]
    [InlineData("People", 0)]
    [InlineData("People", 0x3001)]
    [InlineData("People", 0x3A17)]
    [InlineData("People", 0x3A18)]
    [InlineData("People", 0x3A08)]
    [InlineData("People", 0x3A09)]
    [InlineData("People", 0x3A1C)]
    [InlineData("People", 0x3A24)]
    [InlineData("People", 0x3A21)]
    [InlineData("People", 0x3A51)]
    [InlineData("People", 0x3A46)]
    [InlineData("People", 0x1000)]
    [InlineData("Tasks", 0x0037)]
    [InlineData("Tasks", 0x1000)]
    [InlineData("Calendar", 0x0037)]
    [InlineData("Calendar", 0x1000)]
    [InlineData("Calendar", 0x1013)]
    public void LostValueOfAnotherItem_IsDetected(string folder, int property)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var report = new ConversionReport();
            var writer = new PstWriter();
            var start = new DateTime(2025, 5, 2, 12, 0, 0, DateTimeKind.Utc);
            var files = writer.WritePlan(new PstOutputPlan { Name = "A" }, [],
                [new() { TargetFolderPath = ["People"], Contact = new() { DisplayName = "Al", JobTitle = "j", Department = "d", BusinessPhone = "1", HomePhone = "2", MobilePhone = "3", BusinessFax = "4", PagerNumber = "5", Webpage = "http://example.com", Profession = "p", Notes = "n" } }], [],
                [new() { TargetFolderPath = ["Tasks"], Task = new() { Subject = "Call", Body = "b" } }], [],
                [new() { TargetFolderPath = ["Calendar"], Appointment = new() { Subject = "Visit", Body = "b", BodyHtml = "<p>b</p>", StartUtc = start, EndUtc = start.AddHours(1) } }], [], dir.FullName, report);
            if (property != 0)
            {
                var file = new PSTFile(files[0], FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
                file.BeginSavingChanges();
                MessageObject item = file.TopOfPersonalFolders.FindChildFolder(folder).GetMessage(0);
                Assert.NotNull(item.PC.GetRecordByPropertyID((PropertyID)property));
                item.PC.RemoveProperty((PropertyID)property);
                item.SaveChanges();
                file.EndSavingChanges();
                file.CloseFile();
            }
            PstReadback.Compare(files, writer.Expected, report, default);
            Assert.Equal(property == 0 ? [] : ["readback-mismatch"], report.Issues.Select(i => i.Code));
        }
        finally { dir.Delete(true); }
    }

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
    public void SubjectThatOutlookShowsInPart_IsReported() =>
        Assert.Equal(["subject-shown-shortened"], Codes(null, null, new MailMessage { Subject = new string('x', 400) }));

    [Fact]
    public void SubjectWithoutItsControlCharacters_IsReported() =>
        Assert.Equal(["control-characters-hidden"], Codes(null, null, new MailMessage { Subject = "a\u0002b" }));

    [Fact]
    public void ChangedTopic_IsReportedAndALongOneIsKept()
    {
        Assert.Equal(["control-characters-hidden"], Codes(null, null, new MailMessage { Subject = "Hi", ThreadTopic = "a\u0002b" }));
        Assert.Empty(Codes(null, null, new MailMessage { Subject = "Hi", ThreadTopic = new string('x', 4000) }));
    }

    [Fact]
    public void EmptyHtmlAddedToPlainMail_IsDetected() =>
        Assert.Equal(["readback-mismatch"], Codes(m => m.HtmlBody ??= "", null, new MailMessage { TextBody = "plain" }));

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong method")]
    [InlineData("hidden")]
    public void EmptyAttachmentStillRequiresAVisibleByValueRecord(string change)
    {
        var codes = Codes(null, path =>
        {
            var file = new PSTFile(path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            try
            {
                file.BeginSavingChanges();
                var message = file.TopOfPersonalFolders.FindChildFolder("Inbox").GetMessage(0);
                var attachment = message.GetAttachmentObject(2);
                Assert.Empty(attachment.PC.GetBytesProperty(PropertyID.PidTagAttachData));
                if (change == "missing") attachment.PC.RemoveProperty(PropertyID.PidTagAttachData);
                if (change == "wrong method") attachment.PC.SetInt32Property(PropertyID.PidTagAttachMethod, 2);
                if (change == "hidden") attachment.PC.SetBooleanProperty(PropertyID.PidTagAttachmentHidden, true);
                attachment.SaveChanges(message.SubnodeBTree);
                message.SaveChanges();
                file.EndSavingChanges();
            }
            finally { file.CloseFile(); }
        });
        Assert.Equal(["readback-mismatch"], codes);
    }

    /// <summary>A link works in Outlook only with the right kind of attachment, and it has no content.</summary>
    [Theory]
    [InlineData("https://example.com/a", "nothing", false)]
    [InlineData("https://example.com/a", "method", true)]
    [InlineData("https://example.com/a", "no method", true)]
    [InlineData("https://example.com/a", "content", true)]
    [InlineData("https://example.com/a", "address", true)]
    [InlineData("https://example.com/a", "short address", true)]
    [InlineData("file:///C:/a.txt", "nothing", false)]
    [InlineData("file:///C:/a.txt", "other method", true)]
    [InlineData("file:///C:/a.txt", "content", true)]
    [InlineData(null, "address", true)]
    [InlineData(null, "method", true)]
    public void ChangedLink_IsDetected(string? link, string change, bool found)
    {
        var mail = new MailMessage { Subject = "s", Attachments = { new() { FileName = "a.txt", MimeType = "text/plain", Link = link, Content = AttachmentContent.FromBytes([]) } } };
        var codes = Codes(null, path =>
        {
            if (change == "nothing") return;
            var file = new PSTFile(path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            try
            {
                file.BeginSavingChanges();
                var message = file.TopOfPersonalFolders.FindChildFolder("Sent").GetMessage(0);
                var attachment = message.GetAttachmentObject(0);
                if (change == "method") attachment.PC.SetInt32Property(PropertyID.PidTagAttachMethod, link is null ? 7 : 1);
                if (change == "other method") attachment.PC.SetInt32Property(PropertyID.PidTagAttachMethod, 2);
                if (change == "no method") attachment.PC.RemoveProperty(PropertyID.PidTagAttachMethod);
                if (change == "content") attachment.PC.SetBytesProperty(PropertyID.PidTagAttachData, []);
                if (change == "address") attachment.PC.SetStringProperty(PropertyID.PidTagAttachLongPathname, "https://example.org/b");
                if (change == "short address") attachment.PC.SetStringProperty(PropertyID.PidTagAttachPathname, "https://example.org/b");
                attachment.SaveChanges(message.SubnodeBTree);
                message.SaveChanges();
                file.EndSavingChanges();
            }
            finally { file.CloseFile(); }
        }, mail);
        Assert.Equal(found ? ["readback-mismatch"] : [], codes);
    }

    [Theory]
    [InlineData("replace")]
    [InlineData("extra")]
    [InlineData("split")]
    [InlineData("unchanged")]
    public void EachPhysicalMessageCanSatisfyOnlyOneExpectationInItsOwnPart(string change)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var report = new ConversionReport();
            var writer = new FaultyWriter(m =>
            {
                if (change == "replace" && m.ThreadIndex == null) m.Subject = "Other";
            });
            var one = Mail();
            var two = Mail();
            two.ThreadIndex = null;
            if (change == "split") two.Subject = "Another part";
            var plans = new[] { two, one }.Select(m => new PlannedMessage { TargetFolderPath = ["Inbox"], Message = m }).ToArray();
            var files = writer.WritePlan(new PstOutputPlan { Name = "A", MaxSizeBytes = change == "split" ? 1 : null }, plans, dir.FullName, report);
            if (change == "split") { Assert.Equal(2, files.Count); files.Reverse(); }
            PstReadback.Compare(files, change == "extra" ? writer.Expected.Skip(1).ToList() : writer.Expected, report, default);
            if (change == "unchanged") Assert.Empty(report.Issues);
            else Assert.Contains(report.Issues, i => i.Code == "readback-mismatch");
        }
        finally { dir.Delete(true); }
    }
}
