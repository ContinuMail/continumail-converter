// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reverse;
using MimeKit;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

/// <summary>Checks what a mail client reads from the written mbox, not the object tree in memory.</summary>
public class WrittenMimeTests
{
    private const string Signed = "IPM.Note.SMIME.MultipartSigned";
    private const string Eml =
        "From: a@example.com\r\nSubject: x\r\nContent-Type: multipart/mixed; boundary=\"q\"\r\n\r\npre\r\n" +
        "--q\r\nContent-Type: text/plain\r\n\r\nhi\r\n--q\r\nContent-Type: message/rfc822\r\n\r\nSubject: in\r\n\r\ndeep\r\n--q--\r\n";
    private const string Parts =
        "--s\r\nContent-Type: text/plain\r\n\r\nx\r\n--s\r\nContent-Type: application/pkcs7-signature\r\n" +
        "Content-Transfer-Encoding: base64\r\n\r\nMIAG\r\n--s--\r\n";
    private const string Entity = "Content-Type: multipart/signed; boundary=s\r\n\r\n" + Parts;

    private static byte[] B(string s) => Encoding.Latin1.GetBytes(s);

    private static PstAttachment File(string name, string? type, byte[] data, bool inline = false, string? cid = null) =>
        new(name, type, cid, inline, () => new MemoryStream(data), data.Length);

    private static PstAttachment Damaged(string name, string type) =>
        new(name, type, null, false, () => throw new global::PSTFileFormat.InvalidChecksumException(), null);

    private static PstAttachment Embedded(PstMailMessage message) =>
        new("Inner", "message/rfc822", null, false, () => throw new InvalidOperationException(), null) { EmbeddedMessage = message };

    private static PstMailMessage Mail(string? cls = null, string? html = null, params PstAttachment[] attachments) =>
        new("Subject", "a@example.com", new[] { new PstRecipient("b@example.com", null, PstRecipientKind.To) },
            DateTimeOffset.UnixEpoch, "<m@example.com>", null, null, "Outlook copy", html is null ? null : B(html), 65001,
            null, true, false, false, Array.Empty<string>(), attachments) { MessageClass = cls };

    private sealed record Written(MimeMessage Mime, MailMessage Forward, List<string> Warnings);

    private static Written Write(PstMailMessage message)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var warnings = new List<string>();
            IReadOnlyList<string> path = new[] { "Inbox" };
            var result = new MboxTreeWriter(new MimeReconstructor(warnings.Add)).Write(
                new[] { new PstMailItem(path, message) }, new[] { path }, dir.FullName, false, warnings.Add);
            string mbox = Assert.Single(result.MboxFiles);
            var bytes = new MemoryStream(System.IO.File.ReadAllBytes(mbox));
            var forward = Assert.Single(new MboxParser().Parse(mbox));
            Assert.True(forward.Success);
            return new Written(new MimeParser(bytes, MimeFormat.Mbox).ParseMessage(), forward.Message!, warnings);
        }
        finally { dir.Delete(true); }
    }

    private static byte[] Bytes(MimeEntity part)
    {
        using var ms = new MemoryStream();
        var file = (MimePart)part;
        Assert.NotNull(file.Content);
        file.Content.DecodeTo(ms);
        return ms.ToArray();
    }

    private static void AssertSentinel(Written w, string context)
    {
        var part = w.Mime.Attachments.OfType<MimePart>().SingleOrDefault(p => p.FileName == "sentinel.pdf");
        Assert.True(part is not null, "Lost the following attachment. " + context);
        Assert.Equal("important", Encoding.ASCII.GetString(Bytes(part!)));
    }

    [Fact]
    public void TruncatedAttachedEmail_NeverSwallowsTheNextAttachment()
    {
        for (int cut = 1; cut <= Eml.Length; cut++)
            AssertSentinel(Write(Mail(attachments: new[] {
                File("x.eml", "message/rfc822", B(Eml[..cut])), File("sentinel.pdf", "application/pdf", B("important")) })), $"cut={cut}");
    }

    [Fact]
    public void TruncatedAttachedEmail_IsKeptAsAFileWithItsExactBytes()
    {
        byte[] cut = B("From: a@example.com\r\nSubject: hi\r\nX-Test: value");
        var w = Write(Mail(attachments: File("x.eml", "message/rfc822", cut)));
        var part = Assert.IsType<MimePart>(Assert.Single(w.Mime.Attachments));
        Assert.Equal("application/octet-stream", part.ContentType.MimeType);
        Assert.Equal(cut, Bytes(part));
        Assert.Contains(w.Warnings, x => x.Contains("attached email"));
    }

    [Fact]
    public void TruncatedSignedEntity_KeepsReadableCopyAndTheNextAttachment()
    {
        for (int cut = 1; cut <= Entity.Length; cut++)
        {
            var file = File("smime.p7m", "multipart/signed", B(Entity[..cut]));
            var nested = Write(Mail(attachments: new[] {
                Embedded(Mail(Signed, null, file)), File("sentinel.pdf", "application/pdf", B("important")) }));
            AssertSentinel(nested, $"cut={cut}");

            // Only the closing line break may be missing from an accepted entity.
            var w = Write(Mail(Signed, null, file));
            if (cut < Entity.Length - 2)
            {
                Assert.Contains("Outlook copy", w.Mime.TextBody);
                Assert.Contains(w.Warnings, x => x.Contains("S/MIME"));
            }
        }
    }

    public static TheoryData<string, string, byte[]> UnusableEntities => new()
    {
        { Signed, "multipart/signed", B("Content-Type: multipart/signed; micalg=sha-256\r\n\r\n" + Parts) },
        { Signed, "multipart/signed", B("Content-Type: multipart/signed; boundary=s\r\n\r\n") },
        { Signed, "multipart/signed", B("Content-Type: multipart/signed; boundary=s\r\n\r\n--s\r\nContent-Type: text/plain\r\n\r\nhalf a mess") },
        { Signed, "multipart/signed", B("Content-Type: multipart/signed; boundary=s\r\n\r\n--s\r\n\r\nx\r\n--s\r\nContent-Type: application/pkcs7-signature\r\n\r\n--s--\r\n") },
        { Signed, "multipart/signed", B("Content-Type: multipart/signed; boundary=s\r\nContent-Type: text/plain\r\n\r\n" + Parts) },
        { Signed, "multipart/signed", B("not a mime entity") },
        { "IPM.Note.SMIME", "application/pkcs7-mime", Array.Empty<byte>() },
        { "IPM.Note.SMIME", "application/pkcs7-mime", B("hello") },
        // A CMS object that declares 200 bytes of content but ends early.
        { "IPM.Note.SMIME", "application/pkcs7-mime", new byte[] { 0x30, 0x81, 200, 0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x07, 0x03 } },
    };

    [Theory]
    [MemberData(nameof(UnusableEntities))]
    public void UnusableSmimeEntity_KeepsReadableCopyAndOriginalBytes(string cls, string type, byte[] entity)
    {
        var w = Write(Mail(cls, null, File("smime.p7m", type, entity)));
        Assert.Contains("Outlook copy", w.Mime.TextBody);
        Assert.Contains(w.Warnings, x => x.Contains("S/MIME"));
        var kept = Assert.IsAssignableFrom<MimePart>(Assert.Single(w.Mime.Attachments));
        Assert.Equal("smime.p7m", kept.FileName);
        Assert.Equal(entity, Bytes(kept));
        Assert.Equal(entity.Length, Assert.Single(w.Forward.Attachments).Content.Length);
    }

    [Fact]
    public void HeadersInsideTheSmimeEntity_DoNotReachTheOuterMessage()
    {
        var w = Write(Mail(Signed, null, File("smime.p7m", "multipart/signed", B(
            "From: evil@example.com\r\nBcc: hidden@example.com\r\nSubject: Fake\r\nX-Mozilla-Status: 0008\r\nMIME-Version: 1.0\r\n" + Entity))));
        Assert.Equal("multipart/signed", w.Mime.Body?.ContentType.MimeType);
        Assert.Equal("a@example.com", Assert.Single(w.Mime.From.Mailboxes).Address);
        Assert.Empty(w.Mime.Bcc);
        Assert.Equal("Subject", w.Mime.Subject);
        Assert.Single(w.Mime.Headers, h => h.Field == "X-Mozilla-Status");
        Assert.Contains(w.Warnings, x => x.Contains("S/MIME"));
    }

    [Theory]
    [InlineData("application/pdf")]
    [InlineData("message/rfc822")]
    public void DamagedAttachment_IsOmittedWithWarning_AndTheRestIsKept(string type)
    {
        var w = Write(Mail(attachments: new[] { Damaged("lost.bin", type), File("sentinel.pdf", "application/pdf", B("important")) }));
        Assert.Equal("Outlook copy", w.Mime.TextBody?.Trim());
        AssertSentinel(w, type);
        Assert.Contains(w.Warnings, x => x.Contains("lost.bin") && x.Contains("Omitted"));
    }

    [Fact]
    public void DamagedAttachmentInAttachedEmail_KeepsBothEmails()
    {
        var w = Write(Mail(attachments: Embedded(Mail(attachments: Damaged("lost.bin", "application/pdf")))));
        var inner = Assert.IsType<MessagePart>(Assert.Single(w.Mime.Attachments)).Message;
        Assert.Equal("Outlook copy", inner?.TextBody?.Trim());
        Assert.Contains(w.Warnings, x => x.Contains("lost.bin"));
    }

    [Theory]
    [InlineData(Signed, "multipart/signed")]
    [InlineData("IPM.Note.SMIME", "application/pkcs7-mime")]
    public void DamagedSmimeEntity_KeepsReadableCopy(string cls, string type)
    {
        var w = Write(Mail(cls, null, Damaged("smime.p7m", type)));
        Assert.Equal("Outlook copy", w.Mime.TextBody?.Trim());
        Assert.Contains(w.Warnings, x => x.Contains("smime.p7m"));
    }

    [Fact]
    public void DeviceReadFailure_StillStopsTheExport()
    {
        var bad = new PstAttachment("a.bin", "application/pdf", null, false, () => throw new IOException("device not ready"), null);
        Assert.Throws<IOException>(() => Write(Mail(attachments: bad)));
    }

    [Theory]
    [InlineData("multipart/related")]
    [InlineData("multipart/signed")]
    [InlineData("message/news")]
    [InlineData("message/global")]
    [InlineData("message/partial")]
    [InlineData("message/external-body")]
    [InlineData("message/delivery-status")]
    [InlineData("message/disposition-notification")]
    [InlineData("text/rfc822-headers")]
    public void AttachmentWithAContainerType_KeepsItsBytes(string type)
    {
        byte[] data = B("From: a@example.com\r\nSubject: in\r\n\r\nbody\r\n");
        var w = Write(Mail(attachments: File("a.dat", type, data)));
        var kept = Assert.Single(w.Forward.Attachments);
        using var stream = kept.Content.OpenRead();
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        Assert.Equal(data, bytes.ToArray());
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "mail@example.com")]
    public void InlineAttachedEmail_IsReadableAfterWriting(bool inline, string? cid)
    {
        var w = Write(Mail(null, "<p>hi</p><img src=\"cid:mail@example.com\">",
            File("x.eml", "message/rfc822", B("From: a@example.com\r\nSubject: in\r\n\r\nbody\r\n"), inline, cid)));
        Assert.Equal("in", Assert.IsType<MessagePart>(Assert.Single(w.Mime.Attachments)).Message?.Subject);
        Assert.Single(w.Forward.Attachments);
    }

    [Fact]
    public void MissingMessageId_IsNotInventedFromTheComputerName()
    {
        var message = Mail(attachments: Embedded(Mail() with { MessageId = null })) with { MessageId = null };
        var w = Write(message);
        Assert.DoesNotContain(w.Mime.Headers, h => h.Id == HeaderId.MessageId);
        var inner = Assert.IsType<MessagePart>(Assert.Single(w.Mime.Attachments)).Message;
        Assert.NotNull(inner);
        Assert.DoesNotContain(inner.Headers, h => h.Id == HeaderId.MessageId);
    }

    [Theory]
    [InlineData("From: a@example.com\r\nSubject: in\r\n\r\nno newline")]
    [InlineData("From: a@example.com\r\nSubject: in\r\nContent-Transfer-Encoding: base64\r\n\r\naGVsbG8=")]
    [InlineData("From: a@example.com\r\nSubject: in\r\nContent-Type: multipart/mixed; boundary=q\r\n\r\n--q\r\n\r\nhi\r\n--q--")]
    [InlineData("From: a@example.com\r\nSubject: in\r\nContent-Type: multipart/signed; boundary=q\r\n\r\n--q\r\n\r\nhi\r\n--q\r\nContent-Type: application/pkcs7-signature\r\n\r\nx\r\n--q--")]
    public void CompleteEmailWithoutAFinalLineBreak_StaysAnAttachedEmail(string eml)
    {
        var w = Write(Mail(attachments: new[] { File("x.eml", "message/rfc822", B(eml)), File("sentinel.pdf", "application/pdf", B("important")) }));
        Assert.Equal("in", Assert.Single(w.Mime.Attachments.OfType<MessagePart>()).Message?.Subject);
        AssertSentinel(w, eml);
        Assert.Empty(w.Warnings);
    }

    [Fact]
    public void InlineAttachedEmail_KeepsItsContentId()
    {
        var w = Write(Mail(null, "<a href=\"cid:mail@example.com\">see</a>",
            File("x.eml", "message/rfc822", B("From: a@example.com\r\nSubject: in\r\n\r\nbody\r\n"), true, "<mail@example.com>")));
        Assert.Equal("mail@example.com", Assert.IsType<MessagePart>(Assert.Single(w.Mime.Attachments)).ContentId);
    }

    // ContentInfo ::= SEQUENCE { contentType OID, content [0] ... } with a definite length.
    private static byte[] Cms(byte[] oid, int size)
    {
        static byte[] Tlv(byte tag, byte[] value)
        {
            byte[] length = value.Length < 0x80 ? new[] { (byte)value.Length }
                : value.Length <= 0xFFFF ? new byte[] { 0x82, (byte)(value.Length >> 8), (byte)value.Length }
                : new byte[] { 0x83, (byte)(value.Length >> 16), (byte)(value.Length >> 8), (byte)value.Length };
            return new[] { tag }.Concat(length).Concat(value).ToArray();
        }
        return Tlv(0x30, Tlv(0x06, oid).Concat(Tlv(0xA0, new byte[size])).ToArray());
    }

    private static readonly byte[] Pkcs = { 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01 };

    [Theory]
    [InlineData(20, new byte[] { 7, 3 })]
    [InlineData(300, new byte[] { 7, 2 })]
    [InlineData(300, new byte[] { 9, 16, 1, 23 })]
    [InlineData(70_000, new byte[] { 7, 3 })]
    [InlineData(70_000, new byte[] { 9, 16, 1, 9 })]
    public void CompleteCmsObject_IsUsedAsTheMessageBody(int size, byte[] kind)
    {
        byte[] cms = Cms(Pkcs.Concat(kind).ToArray(), size);
        var w = Write(Mail("IPM.Note.SMIME", null, File("smime.p7m", "application/pkcs7-mime", cms)));
        Assert.NotNull(w.Mime.Body);
        Assert.Equal("application/pkcs7-mime", w.Mime.Body.ContentType.MimeType);
        Assert.Equal(cms, Bytes(w.Mime.Body));
        Assert.Empty(w.Warnings);
    }

    [Fact]
    public void WellFormedDerThatIsNotCms_KeepsTheReadableCopy()
    {
        byte[] other = Cms(new byte[] { 0x2B, 6, 1, 4, 1, 0x82, 0x37, 2, 1, 4 }, 300);
        var w = Write(Mail("IPM.Note.SMIME", null, File("smime.p7m", "application/pkcs7-mime", other)));
        Assert.Contains("Outlook copy", w.Mime.TextBody);
        Assert.Contains(w.Warnings, x => x.Contains("S/MIME"));
    }
}
