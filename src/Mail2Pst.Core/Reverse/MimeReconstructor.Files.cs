// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using System.Formats.Asn1;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reporting;
using MimeKit;
using MimeKit.Cryptography;
using MimeKit.Utils;

namespace Mail2Pst.Core.Reverse;

public sealed partial class MimeReconstructor
{
    // One unreadable attachment must not cost the user the message, or the whole export.
    private T? TryBuild<T>(PstAttachment a, Func<T> build) where T : MimeEntity
    {
        try { return build(); }
        catch (PstMailReader.SharedContentLimitException) { return null; }   // already reported
        catch (Exception ex) when (IsDamage(ex))
        {
            _onWarning?.ReadFailure(ex, "attachment-data-omitted", $"Omitted {a.Location ?? "attachment"} ('{a.FileName}'): unreadable data ({ex.GetType().Name}).");
            return null;
        }
    }

    // Damaged PST structures throw many exception types. A failing device or a closed file is not
    // damage: every later read would fail too, so let those stop the export.
    /// <summary>What there is to say about the state of a mail, however the mail itself comes back.</summary>
    internal static void ReportState(PstMailMessage message, Action<string>? onWarning)
    {
        if (message.ReadStateUnknown && !message.IsRead) onWarning?.Report("read-state-missing", "Nothing says whether the mail was read. It is unread, as it was in Thunderbird.", IssueOrigin.Notice);
    }

    internal static bool IsDamage(Exception ex) =>
        ex is not (OutOfMemoryException or OperationCanceledException or ObjectDisposedException) &&
        ex is not (RawMessageSpillException or AttachmentSpillException) &&      // a temporary file of ours, on the disk of the user
        ex is not IOException or EndOfStreamException;

    private static MemoryStream ReadAll(PstAttachment a)
    {
        using Stream source = a.OpenRead();
        var content = new MemoryStream();   // owned, so GetBuffer is available
        source.CopyTo(content);
        KeptMail.Check(source);
        content.Position = 0;
        return content;
    }

    private static bool IsEmailType(PstAttachment a) =>
        ContentType.TryParse(a.ContentType ?? string.Empty, out ContentType? type) && type?.IsMimeType("message", "rfc822") == true;

    /// <summary>An attached mail that has no mail around it.</summary>
    internal static MimeEntity AttachedPart(PstAttachment mail, string key, Action<string> onWarning) => new MimeReconstructor(onWarning) { _key = key }.BuildRegularPart(mail);

    private bool _unreadableOriginal;
    bool IMimeReconstructor.TakeUnreadableOriginal() => (_unreadableOriginal, _unreadableOriginal = false).Item1;

    // Attached emails become message/rfc822 parts, which mail clients open as emails. That covers
    // Outlook's embedded messages (attach method 5) and .eml bytes typed message/rfc822, which RFC 2046
    // forbids sending base64-encoded under that type.
    private MimeEntity BuildRegularPart(PstAttachment a)
    {
        if (a.EmbeddedMessage is { } embedded)
        {
            // Not changed since the conversion, whatever happened to the mail around it.
            Stream? original = embedded.OpenOriginal(out bool unreadable);
            _unreadableOriginal |= unreadable;
            if (original is not null)
            {
                MemoryStream bytes = ReadAll(a with { OpenRead = () => original });
                return BuildPart(a with { FileName = MailName(a), ContentType = "message/rfc822", OpenRead = () => bytes }, inlinePart: false);
            }
            string? key = _key;
            MimeMessage message = Reconstruct(embedded with { Key = key is null ? null : $"{key}/{a.Original?.Index}" });
            _key = key;
            // Thunderbird takes tags, replied and forwarded when the user copies the attached mail to a folder. It marks every such
            // copy as read and without a star, also those of its own mail. Repair Folder then takes all of them.
            MozillaStatusHeaders state = MozillaStatusMapper.Map(embedded, _onWarning, Tags,
                receiptHandled: embedded.ReadReceiptRequested == false && message.Headers.Contains(HeaderId.DispositionNotificationTo));
            // The mail had none of these lines, and there is nothing to say in them.
            bool stateless = embedded is { ReadStateUnknown: true, IsReplied: false, IsForwarded: false, IsFlagged: false, Categories.Count: 0 };
            if (state.Keys.Length > 0) message.Headers.Insert(0, EscapedLinks.Raw("X-Mozilla-Keys", state.Keys));   // on one line, as Thunderbird reads it
            if (!stateless)
            {
                message.Headers.Insert(0, "X-Mozilla-Status2", state.Status2);
                message.Headers.Insert(0, "X-Mozilla-Status", state.Status);
            }
            if (embedded.Categories.Count > 0 || embedded.IsReplied || embedded.IsForwarded || embedded.IsFlagged || embedded.OutlookValues.Any(OutlookOnlyValues.IsFlag))
                _onWarning?.Report("attached-state-not-shown", $"The categories, follow-up flag, star, replied or forwarded mark of {a.Location ?? "an attached email"} are in the file, but Thunderbird does not show them. When that email is copied to a folder, tags and the replied and forwarded mark appear. The star and an unread state appear only after Repair Folder, and the dates of a flag not at all.", IssueOrigin.Destination);
            message = WithoutAddedLine(message);
            if (ValueField(embedded, _key, () => Written(message), "\r\n") is { } values)
            {
                var field = new Header(OutlookValueField.Field, string.Empty);
                field.SetRawValue(Encoding.ASCII.GetBytes(values));
                message.Headers.Insert(message.Headers.TakeWhile(h => h.Field.StartsWith("X-Mozilla-", StringComparison.OrdinalIgnoreCase)).Count(), field);
            }
            if (AttachedEmail(a, message) is { } part) return part;
            using (message)
            {
                var bytes = new MemoryStream();
                message.WriteTo(LineEnds.CrLf, bytes);
                bytes.Position = 0;
                _onWarning?.Report("attached-email-fallback", "Kept an incomplete attached email as a file attachment.");
                return BuildPart(a with { FileName = EmailFileName(a.FileName), ContentType = "application/octet-stream", OpenRead = () => bytes }, inlinePart: false);
            }
        }
        if (!IsEmailType(a)) return BuildPart(a, inlinePart: false);

        using (MemoryStream content = ReadAll(a))
        {
            // An attached mail can be empty too.
            if (!content.GetBuffer().AsSpan(0, (int)content.Length).ContainsAnyExcept("\r\n"u8)) return BuildPart(a with { ContentType = "message/rfc822" }, inlinePart: false);
            try
            {
                MimeMessage message = MimeMessage.Load(PartFields.NoLimit, content);
                if (message.Headers.Count > 0 && AttachedEmail(a, message, content) is { } part) return part;
                bool noFields = message.Headers.Count == 0 && content.Length > 0 && content.GetBuffer()[0] is (byte)'\r' or (byte)'\n';
                message.Dispose();
                // A mail can be without fields. It is what the file says.
                if (noFields) return BuildPart(a with { ContentType = "message/rfc822" }, inlinePart: false);
            }
            catch (FormatException)
            {
                // Inside a mail the library reads it all the same, and so do the mail programs.
                try
                {
                    var part = new MemoryStream();
                    part.Write("Content-Type: message/rfc822\r\n\r\n"u8);
                    part.Write(content.GetBuffer().AsSpan(0, (int)content.Length));
                    part.Position = 0;
                    if (MimeEntity.Load(PartFields.NoLimit, part) is MessagePart { Message: { Headers.Count: > 0 } inner } && AttachedEmail(a, inner, content) is { } whole) return whole;
                }
                catch (FormatException) { }
            }
        }
        _onWarning?.Report("attached-email-fallback", "Kept an incomplete or invalid attached email as a file attachment.");
        return BuildPart(a with { ContentType = "application/octet-stream" }, inlinePart: false);
    }

    // After some cut-off emails MimeKit writes the outer boundary on the email's last line, and readers
    // then miss every attachment that follows. Write the part inside a multipart to see where it lands.
    private static bool EndsBeforeTheBoundary(MessagePart part)
    {
        var outer = new Multipart("mixed") { part };
        using var tail = new TailStream();
        outer.WriteTo(LineEnds.CrLf, tail);
        outer.Clear();
        return Encoding.UTF8.GetString(tail.Bytes).TrimEnd('\r', '\n').EndsWith("\n--" + outer.Boundary + "--", StringComparison.Ordinal);
    }

    // Keeps only the end of what is written: an attached email can be very large.
    private sealed class TailStream : Stream
    {
        public byte[] Bytes { get; private set; } = Array.Empty<byte>();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            const int kept = 256;
            ReadOnlySpan<byte> added = buffer.AsSpan(offset, count);
            Bytes = added.Length >= kept ? added[^kept..].ToArray()
                : [.. Bytes.AsSpan(Math.Max(0, Bytes.Length + added.Length - kept)), .. added];
        }
    }

    private static string MailName(PstAttachment a) => a.NameAsWritten && !a.FileName.EndsWith(".msg", StringComparison.OrdinalIgnoreCase) ? a.FileName : EmailFileName(a.FileName);

    private static string EmailFileName(string fileName)
    {
        string name = fileName.Trim();
        if (name.Length == 0) return name;
        if (name.EndsWith(".msg", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (!name.EndsWith(".eml", StringComparison.OrdinalIgnoreCase)) name += ".eml";
        return name;
    }

    // The library ends the text of a mail that it made with a line break. In a mail that it read, it does not.
    private static MimeMessage WithoutAddedLine(MimeMessage message)
    {
        if (message.Body is not TextPart { Content: { } content } part) return message;
        using var text = new MemoryStream();
        content.DecodeTo(text);
        bool added = text.Length > 0 ? text.GetBuffer()[text.Length - 1] != '\n' : part.ContentTransferEncoding != ContentEncoding.Base64;
        return added || AddsVersion(message) ? Read(message, added) : message;
    }

    // It also adds a MIME-Version to a mail that it made.
    private static bool AddsVersion(MimeMessage message) => !message.Headers.Contains(HeaderId.MimeVersion) && message.Body is { Headers.Count: > 0 };

    private static MimeMessage Read(MimeMessage message, bool withoutLine)
    {
        bool version = !AddsVersion(message);
        // The library does not read a mail whose first line is no field, or leaves the line out. So it gets a field before it.
        bool first = message.Headers.Count > 0 && PartFields.IsNoField(message.Headers[0]);
        using var bytes = new MemoryStream();
        if (first) bytes.Write("X-First: 1\r\n"u8);
        message.WriteTo(LineEnds.CrLf, bytes);
        byte[] all = bytes.GetBuffer();
        int end = (int)bytes.Length;
        if (withoutLine && end > 0 && all[end - 1] == '\n') end--;
        if (withoutLine && end > 0 && all[end - 1] == '\r') end--;
        // In this encoding the added line break has a "=" before it. One of the text is "=3D".
        if (withoutLine && end > 0 && all[end - 1] == '=' && message.Body is TextPart { ContentTransferEncoding: ContentEncoding.QuotedPrintable }) end--;
        message.Dispose();
        MimeMessage read = MimeMessage.Load(PartFields.NoLimit, new MemoryStream(all, 0, end));
        if (first) read.Headers.RemoveAt(0);
        if (!version) read.Headers.Remove(HeaderId.MimeVersion);
        return read;
    }

    // Null when the email is cut off in a way that would hide the attachments after it.
    private MimeEntity? AttachedEmail(PstAttachment a, MimeMessage message, Stream? file = null)
    {
        // The library leaves out a first line that is no field. Then the bytes of the file are the part.
        if (file is not null && !SourceParser.Same(file, message))
        {
            message.Dispose();
            return BuildPart(a with { FileName = EmailFileName(a.FileName), ContentType = "message/rfc822" }, inlinePart: false);
        }
        var part = new MessagePart("rfc822")
        {
            Message = message,
            ContentDisposition = new ContentDisposition(ContentDisposition.Attachment) { FileName = !a.NameMadeUp && MailName(a) is { Length: > 0 } name ? name : null },
        };
        if (!EndsBeforeTheBoundary(part)) return null;
        AddReferences(part, a);
        AddDates(part, a);
        return part;
    }

    // MS-OXCMAIL 2.1.3.4.2.2. A mail that said it in other words gets these back from the note.
    private static void AddDates(MimeEntity part, PstAttachment a)
    {
        ContentDisposition shown = part.ContentDisposition!;     // whoever calls this has set it
        if (a.Created is { } created) shown.Parameters[MimeMessageMapper.CreationDate] = MimeKit.Utils.DateUtils.FormatDate(new DateTimeOffset(DateTime.SpecifyKind(created, DateTimeKind.Utc)));
        if (a.Modified is { } modified) shown.Parameters[MimeMessageMapper.ModificationDate] = MimeKit.Utils.DateUtils.FormatDate(new DateTimeOffset(DateTime.SpecifyKind(modified, DateTimeKind.Utc)));
    }

    // The names that a body can use to link to an attachment.
    private void AddReferences(MimeEntity part, PstAttachment a)
    {
        if (!string.IsNullOrWhiteSpace(a.ContentId))
        {
            try { EscapedLinks.SetId(part, StripAngle(a.ContentId)); }
            catch (Exception ex) when (ex is ArgumentException or FormatException or ParseException)
            {
                _onWarning?.Report("content-id-omitted", "Omitted invalid attachment Content-ID. Kept the attachment data.");
            }
        }
        if (!string.IsNullOrWhiteSpace(a.ContentLocation))
        {
            if (!a.ContentLocation.Any(char.IsControl))
                part.Headers.Add(EscapedLinks.Raw("Content-Location", a.ContentLocation.Trim()));
            else
                _onWarning?.Report("content-location-omitted", $"attachment '{a.FileName}' has an invalid Content-Location '{a.ContentLocation}'; omitting it.");
        }
    }

    // Classic Outlook can omit PR_ATTACH_MIME_TAG on inline images.
    private static string? InferImageType(Stream content)
    {
        Span<byte> prefix = stackalloc byte[8];
        var bytes = prefix[..content.ReadAtLeast(prefix, prefix.Length, throwOnEndOfStream: false)];
        content.Position = 0;
        if (bytes.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return "png";
        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8)) return "gif";
        if (bytes.StartsWith(new byte[] { 255, 216, 255 })) return "jpeg";
        return null;
    }

    // Instance (not static) so it can warn on invalid attachment metadata. One stream that
    // MimeContent takes ownership of — NO extra byte[]/MemoryStream copy. On any failure before the part owns
    // the stream, dispose it so it can't leak.
    private MimePart BuildPart(PstAttachment a, bool inlinePart)
    {
        Stream source = a.OpenRead();
        // The PST reader returns a detached byte array in a MemoryStream, or blocks that are read while the
        // mail is written, before the enumeration goes on. Other sources still need to be detached.
        Stream content = (source.GetType() == typeof(MemoryStream) || source is PSTFileFormat.DataTreeStream) && source.Position == 0
            ? source : new MemoryStream();
        try
        {
            if (!ReferenceEquals(content, source))
                using (source) source.CopyTo(content);
            content.Position = 0;

            ContentType ct;
            if (string.IsNullOrWhiteSpace(a.ContentType) && inlinePart && InferImageType(content) is string image)
                ct = new ContentType("image", image);
            // Nothing is lost when the PST has no type: the name says as much as it does in Outlook.
            else if (string.IsNullOrWhiteSpace(a.ContentType))
                ct = TypeOf(a.FileName);
            else if (ContentType.TryParse(a.ContentType, out ContentType? parsed) && parsed is not null)
                ct = parsed;
            else if (StatedType.Read(a.ContentType) is { } dotted)
                ct = dotted;
            else
            {
                ct = new ContentType("application", "octet-stream");
                _onWarning?.Report("attachment-type-fallback", $"attachment '{a.FileName}' has an invalid MIME type '{a.ContentType}'; using application/octet-stream.");
            }
            // Multipart types may not be base64-encoded (RFC 2045 6.4). Readers drop such a part.
            if (ct.IsMimeType("multipart", "*")) ct = new ContentType("application", "octet-stream");

            string? named = a.FileName.Length > 0 && !a.NameMadeUp ? a.FileName : null;
            var part = new MimePart(ct)
            {
                Content = new MimeContent(content),
                ContentTransferEncoding = ContentEncoding.Base64,
                ContentDisposition = new ContentDisposition(inlinePart ? ContentDisposition.Inline : ContentDisposition.Attachment) { FileName = named },
            };
            part.ContentType.Name = named;
            if (!string.IsNullOrWhiteSpace(a.Charset) && part.ContentType.IsMimeType("text", "*") && part.ContentType.Charset is null)
                part.ContentType.Charset = a.Charset;
            // Parts of a report may not be base64 either (RFC 6522, RFC 2046 5.2).
            if (ct.IsMimeType("message", "*") || ct.IsMimeType("text", "rfc822-headers"))
            {
                ContentEncoding best = part.GetBestEncoding(EncodingConstraint.EightBit);
                content.Position = 0;
                // The library also avoids a line that begins with "From ", which the mbox file protects by itself.
                if (best is not (ContentEncoding.SevenBit or ContentEncoding.EightBit)) best = PlainEncoding(content) ?? best;
                if (best == ContentEncoding.SevenBit) part.Headers.Remove(HeaderId.ContentTransferEncoding);   // what a part without this field is
                else if (best == ContentEncoding.EightBit) part.ContentTransferEncoding = best;
                content.Position = 0;
            }
            AddReferences(part, a);
            AddDates(part, a);
            // Thunderbird opens the file behind this field. It shows message/external-body as a small text file.
            // It reads the field as it is written, so the address may not be folded or encoded.
            if (a.Link is not null)
            {
                var link = new Header(MimeMessageMapper.LinkField, string.Empty);
                link.SetRawValue(Encoding.ASCII.GetBytes(" " + a.Link + "\r\n"));
                part.Headers.Add(link);
            }
            return part;
        }
        catch { content.Dispose(); throw; }
    }

    // Null when the content cannot be written as lines of text.
    private static ContentEncoding? PlainEncoding(Stream content)
    {
        var some = new byte[81920];
        bool eight = false;
        for (int read; (read = content.Read(some)) > 0;)
        {
            if (some.AsSpan(0, read).Contains((byte)0)) return null;
            eight |= some.AsSpan(0, read).ContainsAnyInRange((byte)0x80, (byte)0xFF);
        }
        return eight ? ContentEncoding.EightBit : ContentEncoding.SevenBit;
    }

    // A mail or a group of parts may not be written as base64 under its own type.
    private static ContentType TypeOf(string fileName) =>
        ContentType.TryParse(MimeTypes.GetMimeType(fileName), out ContentType? type) && !type.IsMimeType("message", "*") && !type.IsMimeType("multipart", "*")
            ? type : new ContentType("application", "octet-stream");
}
