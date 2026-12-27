// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing.Mime;
using MimeKit;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing.Mime;

public class MimeMessageMapperTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReleaseGate_SpillDuringDecodeTransfersOwnershipOnlyOnSuccess(bool complete)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        AttachmentContent? content = null;
        using (var stream = new AttachmentBuffer(4, () => path))
        {
            stream.Write(new byte[] { 1, 2, 3 });
            Assert.False(File.Exists(path));
            stream.WriteByte(4);
            Assert.True(File.Exists(path));
            stream.WriteByte(5);
            if (complete) content = stream.Complete();
        }
        using (content)
        {
            Assert.Equal(complete, File.Exists(path));
            if (content != null) Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, content.ReadAllBytes());
        }
        Assert.False(File.Exists(path));
    }

    private static readonly SourceReference Src = new() { SourcePath = "x.eml", Identifier = "#1" };

    private static MailMessage Map(MimeMessage mime, List<string>? warnings = null) =>
        new MimeMessageMapper().Map(mime, Src, warnings ?? new List<string>());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SpillFailure_AbortsAndCleansEarlierAttachments(bool embedded)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string first = Path.Combine(dir.FullName, "first");
            string collision = Path.Combine(dir.FullName, "existing");
            File.WriteAllText(collision, "keep");
            int attempts = 0;
            var mapper = new MimeMessageMapper(tempFileThresholdBytes: 1)
            {
                NewTempPath = () => ++attempts == 1 ? first : collision
            };
            using var mime = new MimeMessage();
            var body = new BodyBuilder { TextBody = "body" };
            body.Attachments.Add("first.bin", new byte[] { 1 });
            if (embedded)
                body.Attachments.Add(new MessagePart
                {
                    Message = new MimeMessage { Body = new TextPart("plain") { Text = "nested" } },
                    ContentDisposition = new ContentDisposition(ContentDisposition.Attachment)
                });
            else
                body.Attachments.Add("second.bin", new byte[] { 2 });
            mime.Body = body.ToMessageBody();

            var warnings = new List<string>();
            var error = Assert.Throws<AttachmentSpillException>(() => mapper.Map(mime, Src, warnings));
            Assert.IsAssignableFrom<IOException>(error.InnerException);
            Assert.Equal(2, attempts);
            Assert.Empty(warnings);
            Assert.False(File.Exists(first));
            Assert.Equal("keep", File.ReadAllText(collision));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Estimate_IncludesTransportHeadersInBothScanAndWrite()
    {
        using var mime = new MimeMessage { Body = new TextPart("plain") { Text = "body" } };
        var scan = new MimeMessageMapper(measureOnly: true);
        var warnings = new List<string>();
        long before = Core.Writing.PstWriter.EstimateMessageSize(Map(mime));
        mime.Headers.Add("X-Trace", new string('a', 500));
        mime.Headers.Add("X-Mozilla-Status2", "00000000");
        var measured = scan.Map(mime, Src, warnings);
        var mapped = Map(mime);

        Assert.Null(measured.TransportHeaders);
        long after = Core.Writing.PstWriter.EstimateMessageSize(mapped);
        Assert.True(after >= before + 1000);
        Assert.Equal(after, Core.Writing.PstWriter.EstimateMessageSize(measured));
    }

    [Fact]
    public void Map_CoreFieldsAndBodies()
    {
        var mime = new MimeMessage();
        mime.From.Add(new MailboxAddress("Alice", "alice@example.com"));
        mime.To.Add(new MailboxAddress("Bob", "bob@example.com"));
        mime.Cc.Add(new MailboxAddress("Carol", "carol@example.com"));
        mime.Bcc.Add(new MailboxAddress("Dave", "dave@example.com"));
        mime.Subject = "Hello";
        mime.Date = new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero);
        mime.Body = new BodyBuilder { TextBody = "plain", HtmlBody = "<p>html</p>" }.ToMessageBody();

        MailMessage m = Map(mime);

        Assert.Equal("Hello", m.Subject);
        Assert.Equal("Alice", m.From!.Name);
        Assert.Equal("alice@example.com", m.From!.Email);
        Assert.Equal("bob@example.com", Assert.Single(m.To).Email);
        Assert.Equal("carol@example.com", Assert.Single(m.Cc).Email);
        Assert.Equal("dave@example.com", Assert.Single(m.Bcc).Email);
        Assert.Equal(new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero), m.Date);
        Assert.Equal("plain", m.TextBody);
        Assert.Equal("<p>html</p>", m.HtmlBody);
    }

    [Fact]
    public void Map_ThreadingHeaders_NormalizedWithAngleBrackets()
    {
        var mime = new MimeMessage { Subject = "t" };
        mime.From.Add(new MailboxAddress("A", "a@example.com"));
        mime.MessageId = "msg-1@example.com";
        mime.InReplyTo = "parent@example.com";
        mime.References.Add("r1@example.com");
        mime.References.Add("r2@example.com");
        mime.Body = new TextPart("plain") { Text = "b" };

        MailMessage m = Map(mime);

        Assert.Equal("<msg-1@example.com>", m.MessageId);
        Assert.Equal("<parent@example.com>", m.InReplyTo);
        Assert.Equal("<r1@example.com> <r2@example.com>", m.References);
    }

    [Fact]
    public void Map_RegularAndInlineCidAttachments()
    {
        var builder = new BodyBuilder { HtmlBody = "<img src=\"cid:img1\">" };
        builder.Attachments.Add("doc.txt", Encoding.ASCII.GetBytes("file-bytes"), ContentType.Parse("text/plain"));
        var img = builder.LinkedResources.Add("logo.png", new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, ContentType.Parse("image/png"));
        img.ContentId = "img1";
        var mime = new MimeMessage { Subject = "a" };
        mime.From.Add(new MailboxAddress("A", "a@example.com"));
        mime.Body = builder.ToMessageBody();

        MailMessage m = Map(mime);

        MailAttachment regular = Assert.Single(m.Attachments, a => a.FileName == "doc.txt");
        Assert.Equal("text/plain", regular.MimeType);
        Assert.False(regular.IsInline);
        Assert.Equal("file-bytes", Encoding.ASCII.GetString(regular.Content.ReadAllBytes()));

        MailAttachment inline = Assert.Single(m.Attachments, a => a.FileName == "logo.png");
        Assert.True(inline.IsInline);
        Assert.Equal("img1", inline.ContentId);
    }

    [Fact]
    public void Map_ReadState_MozillaStatusGmailLabelsAndDefault()
    {
        var read = new MimeMessage { Subject = "r" };
        read.From.Add(new MailboxAddress("A", "a@example.com"));
        read.Headers.Add("X-Mozilla-Status", "0001");
        read.Body = new TextPart("plain") { Text = "b" };
        Assert.True(Map(read).IsRead);

        var unread = new MimeMessage { Subject = "u" };
        unread.From.Add(new MailboxAddress("A", "a@example.com"));
        unread.Headers.Add("X-Gmail-Labels", "Inbox,Unread");
        unread.Body = new TextPart("plain") { Text = "b" };
        Assert.False(Map(unread).IsRead);

        var bare = new MimeMessage { Subject = "n" };
        bare.From.Add(new MailboxAddress("A", "a@example.com"));
        bare.Body = new TextPart("plain") { Text = "b" };
        Assert.False(Map(bare).IsRead);   // as in Thunderbird
    }

    [Fact]
    public void Map_Importance_FromXPriority()
    {
        var mime = new MimeMessage { Subject = "p" };
        mime.From.Add(new MailboxAddress("A", "a@example.com"));
        mime.Headers.Add("X-Priority", "1");
        mime.Body = new TextPart("plain") { Text = "b" };

        Assert.Equal(MailImportance.High, Map(mime).Importance);
    }

    [Fact]
    public void Map_MissingDate_IsNull()
    {
        var mime = new MimeMessage { Subject = "d" };
        mime.From.Add(new MailboxAddress("A", "a@example.com"));
        mime.Body = new TextPart("plain") { Text = "b" };
        while (mime.Headers.Contains(HeaderId.Date)) mime.Headers.Remove(HeaderId.Date);

        Assert.Null(Map(mime).Date);
    }

    [Fact]
    public void Map_LargeAttachment_SpillsToTempFileAndCleansUp()
    {
        var builder = new BodyBuilder { TextBody = "b" };
        byte[] big = Enumerable.Range(0, 2048).Select(i => (byte)(i % 251)).ToArray();
        builder.Attachments.Add("big.bin", big, ContentType.Parse("application/octet-stream"));
        var mime = new MimeMessage { Subject = "s" };
        mime.From.Add(new MailboxAddress("A", "a@example.com"));
        mime.Body = builder.ToMessageBody();

        var mapper = new MimeMessageMapper(tempFileThresholdBytes: 1024); // < 2048
        MailMessage m = mapper.Map(mime, Src, new List<string>());

        MailAttachment att = Assert.Single(m.Attachments);
        Assert.True(att.Content.IsTempFileBacked);
        string tempPath = att.Content.TempPath!;
        Assert.True(File.Exists(tempPath), "temp file must exist before dispose");
        Assert.Equal(big, att.Content.ReadAllBytes());
        att.Content.Dispose();
        Assert.False(File.Exists(tempPath), "temp file must be deleted on dispose");
    }

    [Fact]
    public void ExtractAttachments_PartWithNoContent_IsAnEmptyFile()
    {
        var mime = new MimeMessage();
        var multipart = new Multipart("mixed");
        multipart.Add(new TextPart("plain") { Text = "body" });

        var emptyPart = new MimePart("application", "octet-stream")
        {
            FileName = "empty.bin",
            ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
        };
        multipart.Add(emptyPart);
        mime.Body = multipart;

        var warnings = new ForwardWarnings();

        List<MailAttachment> attachments = new MimeMessageMapper().ExtractAttachments(mime, warnings);

        // RFC 2046 5.1.1 allows a part without a body.
        Assert.Equal("empty.bin", Assert.Single(attachments).FileName);
        Assert.Equal(0, attachments[0].Content.Length);
        Assert.Empty(warnings);
    }

    [Fact]
    public void ExtractAttachments_MultipartAlternativeBodyPartsWithContentId_ProducesNoAttachments()
    {
        // Regression: LinkedIn-style emails use multipart/alternative with
        // Content-ID headers on the text/plain and text/html body parts as
        // labels (e.g. "Content-ID: text-body"). These must NOT be classified
        // as attachments — they are body content, not inline resources.
        var mime = new MimeMessage();
        var alternative = new MultipartAlternative();

        var plainPart = new TextPart("plain") { Text = "plain body" };
        plainPart.ContentId = "text-body";

        var htmlPart = new TextPart("html") { Text = "<p>html body</p>" };
        htmlPart.ContentId = "html-body";

        alternative.Add(plainPart);
        alternative.Add(htmlPart);
        mime.Body = alternative;

        var warnings = new List<string>();

        List<MailAttachment> attachments = new MimeMessageMapper().ExtractAttachments(mime, warnings);

        Assert.Empty(attachments);
        Assert.Empty(warnings);
    }

    [Fact]
    public void ExtractAttachments_InlineDispositionAlone_IsAnOrdinaryFile()
    {
        var mime = new MimeMessage();
        var multipart = new Multipart("mixed");
        multipart.Add(new TextPart("plain") { Text = "body" });

        var inlinePart = new MimePart("application", "octet-stream")
        {
            Content = new MimeContent(new MemoryStream(Encoding.UTF8.GetBytes("inline data"))),
            ContentDisposition = new ContentDisposition(ContentDisposition.Inline),
        };
        multipart.Add(inlinePart);
        mime.Body = multipart;

        var warnings = new List<string>();

        List<MailAttachment> attachments = new MimeMessageMapper().ExtractAttachments(mime, warnings);

        Assert.Empty(warnings);
        Assert.Single(attachments);
        MailAttachment attachment = attachments[0];
        // The text does not use the file, so hiding it would lose it for the reader.
        Assert.False(attachment.IsInline);
        Assert.Null(attachment.ContentId);
    }

    [Fact]
    public void ExtractAttachments_AttachmentDispositionWithContentId_IsNotInline()
    {
        // A genuine attachment (Content-Disposition: attachment) that also carries a
        // Content-ID — common for PDFs, ICS invites and signed parts — must stay VISIBLE,
        // not be classified inline (which would write it hidden and drop it from the
        // paperclip/HASATTACH computation). The explicit attachment disposition wins over
        // the Content-ID inline heuristic.
        var mime = new MimeMessage();
        var multipart = new Multipart("mixed");
        multipart.Add(new TextPart("plain") { Text = "body" });

        var part = new MimePart("application", "pdf")
        {
            FileName = "invoice.pdf",
            Content = new MimeContent(new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.4 data"))),
            ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
            ContentId = "part1.body@example.com",
        };
        multipart.Add(part);
        mime.Body = multipart;

        var warnings = new List<string>();
        List<MailAttachment> attachments = new MimeMessageMapper().ExtractAttachments(mime, warnings);

        MailAttachment att = Assert.Single(attachments);
        Assert.False(att.IsInline);                              // explicit attachment disposition wins
        Assert.Equal("part1.body@example.com", att.ContentId);  // Content-ID still preserved for reference
    }

    [Fact]
    public void ExtractAttachments_PartWithContentLocation_PopulatesContentLocation()
    {
        var mime = new MimeMessage();
        var multipart = new Multipart("mixed");
        multipart.Add(new TextPart("plain") { Text = "body" });

        const string location = "http://example.com/images/logo.png";
        var part = new MimePart("image", "png")
        {
            FileName = "logo.png",
            Content = new MimeContent(new MemoryStream(Encoding.UTF8.GetBytes("PNGDATA"))),
            ContentDisposition = new ContentDisposition(ContentDisposition.Attachment),
            ContentLocation = new Uri(location),
        };
        multipart.Add(part);
        mime.Body = multipart;

        var warnings = new List<string>();

        List<MailAttachment> attachments = new MimeMessageMapper().ExtractAttachments(mime, warnings);

        Assert.Empty(warnings);
        Assert.Single(attachments);
        Assert.Equal(location, attachments[0].ContentLocation);
    }

    [Fact]
    public void ExtractAttachments_EmbeddedMessageInMultipartReport_KeepsEveryPart()
    {
        // Outlook itself imports the details and the returned mail of a bounce as files.
        var original = new MimeMessage();
        original.Subject = "Original";
        original.Body = new TextPart("plain") { Text = "original body" };

        var report = new Multipart("report");
        report.Add(new TextPart("plain") { Text = "Delivery failed." });

        var deliveryStatus = new MimePart("message", "delivery-status")
        {
            Content = new MimeContent(new System.IO.MemoryStream(System.Text.Encoding.ASCII.GetBytes(
                "Final-Recipient: rfc822; user@example.com\r\nAction: failed\r\n"))),
        };
        report.Add(deliveryStatus);

        var embedded = new MessagePart { Message = original };
        report.Add(embedded);

        var mime = new MimeMessage();
        mime.Body = report;

        var warnings = new List<string>();
        List<MailAttachment> attachments = new MimeMessageMapper().ExtractAttachments(mime, warnings);

        Assert.Equal(["details.txt", "Original.eml"], attachments.Select(a => a.FileName));
        Assert.All(attachments, a => Assert.True(a.NameMadeUp));
        Assert.Empty(warnings);
    }

    private static MailMessage MapWithStatus(string? mozillaStatus, string? gmailLabels = null)
    {
        var mime = new MimeMessage { Subject = "s" };
        mime.From.Add(new MailboxAddress("A", "a@example.com"));
        if (mozillaStatus is not null) mime.Headers.Add("X-Mozilla-Status", mozillaStatus);
        if (gmailLabels is not null) mime.Headers.Add("X-Gmail-Labels", gmailLabels);
        mime.Body = new TextPart("plain") { Text = "b" };
        return Map(mime);
    }

    [Fact]
    public void Map_StatusReadOnly_OnlyReadSet()
    {
        MailMessage m = MapWithStatus("0001");
        Assert.True(m.IsRead);
        Assert.False(m.IsReplied);
        Assert.False(m.IsForwarded);
        Assert.False(m.IsFlagged);
    }

    [Fact]
    public void Map_StatusReplied_ReadAndReplied()
    {
        MailMessage m = MapWithStatus("0003"); // read + replied
        Assert.True(m.IsRead);
        Assert.True(m.IsReplied);
        Assert.False(m.IsForwarded);
        Assert.False(m.IsFlagged);
    }

    [Fact]
    public void Map_StatusStarred_ReadAndFlagged()
    {
        MailMessage m = MapWithStatus("0005"); // read + marked
        Assert.True(m.IsRead);
        Assert.True(m.IsFlagged);
        Assert.False(m.IsReplied);
        Assert.False(m.IsForwarded);
    }

    [Fact]
    public void Map_StatusForwarded_ReadAndForwarded()
    {
        MailMessage m = MapWithStatus("1001"); // read + forwarded
        Assert.True(m.IsRead);
        Assert.True(m.IsForwarded);
        Assert.False(m.IsReplied);
        Assert.False(m.IsFlagged);
    }

    [Fact]
    public void Map_StatusAllFlags_AllSet()
    {
        MailMessage m = MapWithStatus("1007"); // read + replied + marked + forwarded
        Assert.True(m.IsRead);
        Assert.True(m.IsReplied);
        Assert.True(m.IsFlagged);
        Assert.True(m.IsForwarded);
    }

    [Fact]
    public void Map_StatusAllZero_UnreadNoFlags()
    {
        // Regression guard for the parse-once refactor: a PRESENT header must not imply read.
        MailMessage m = MapWithStatus("0000");
        Assert.False(m.IsRead);
        Assert.False(m.IsReplied);
        Assert.False(m.IsForwarded);
        Assert.False(m.IsFlagged);
    }

    [Fact]
    public void Map_StatusMalformed_IsUnread_NoFlags()
    {
        MailMessage m = MapWithStatus("zzzz");
        Assert.False(m.IsRead); // as in Thunderbird
        Assert.False(m.IsReplied);
        Assert.False(m.IsForwarded);
        Assert.False(m.IsFlagged);
    }

    [Fact]
    public void Map_MalformedStatus_DoesNotBlockLegacyStatusFallback()
    {
        // Malformed X-Mozilla-Status -> null -> the legacy "Status:" fallback still applies.
        var mime = new MimeMessage { Subject = "s" };
        mime.From.Add(new MailboxAddress("A", "a@example.com"));
        mime.Headers.Add("X-Mozilla-Status", "zzzz");
        mime.Headers.Add("Status", "O"); // 'O' (old/seen-but-not-read), no 'R' -> not read
        mime.Body = new TextPart("plain") { Text = "b" };

        Assert.False(Map(mime).IsRead);
    }

    [Fact]
    public void Map_NoStatusHeader_IsUnread_NoFlags()
    {
        MailMessage m = MapWithStatus(null);
        Assert.False(m.IsRead);
        Assert.False(m.IsReplied);
        Assert.False(m.IsForwarded);
        Assert.False(m.IsFlagged);
    }

    [Fact]
    public void Map_GmailLabelsWithMozillaStatus_StateIsMozillas()
    {
        MailMessage m = MapWithStatus("1006", gmailLabels: "Inbox,Opened"); // replied+marked+forwarded, read bit clear
        Assert.False(m.IsRead);
        Assert.True(m.IsReplied);
        Assert.True(m.IsFlagged);
        Assert.True(m.IsForwarded);
    }

    [Fact]
    public void ExtractAttachments_EmbeddedMessageInNestedMultipartReport_KeepsEveryPart()
    {
        // Some bounces have the report below the top level.
        var original = new MimeMessage { Subject = "Original" };
        original.Body = new TextPart("plain") { Text = "original body" };

        var report = new Multipart("report");
        report.Add(new TextPart("plain") { Text = "Delivery failed." });
        report.Add(new MimePart("message", "delivery-status")
        {
            Content = new MimeContent(new MemoryStream(Encoding.ASCII.GetBytes(
                "Final-Recipient: rfc822; user@example.com\r\nAction: failed\r\n"))),
        });
        report.Add(new MessagePart { Message = original });

        var outer = new Multipart("mixed");
        outer.Add(new TextPart("plain") { Text = "Your message could not be delivered." });
        outer.Add(report);

        var mime = new MimeMessage();
        mime.Body = outer;

        var warnings = new List<string>();
        List<MailAttachment> attachments = new MimeMessageMapper().ExtractAttachments(mime, warnings);

        Assert.Equal(["details.txt", "Original.eml"], attachments.Select(a => a.FileName));
        Assert.All(attachments, a => Assert.True(a.NameMadeUp));
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("00000000", true, true)]
    [InlineData("00400000", true, true)]
    [InlineData("00800000", true, false)]
    [InlineData("10800000", true, false)]
    [InlineData("x", true, true)]
    [InlineData("00800000", false, true)]   // Thunderbird marks every mail that it sends itself like this
    public void ReceiptRequestThatWasAnswered_IsNotAskedAgain(string status2, bool received, bool asks)
    {
        using var mime = new MimeMessage { Body = new TextPart("plain") { Text = "body" } };
        if (received) mime.Headers.Add("Received", "from a by b; Tue, 05 Mar 2024 11:48:05 +0100");
        mime.Headers.Add("Disposition-Notification-To", "a@example.com");
        mime.Headers.Add("X-Mozilla-Status", "0001");
        mime.Headers.Add("X-Mozilla-Status2", status2);
        Assert.Equal(asks, Map(mime).ReadReceiptRequested);
    }
}
