// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Parsing.Mime;
using MimeKit;
using MimeKit.Cryptography;
using MimeKit.Utils;

namespace Mail2Pst.Core.Reverse;

/// <summary>
/// Reconstructs a MimeKit <see cref="MimeMessage"/> from one read-back <see cref="PstMailMessage"/> — the
/// inverse of the forward <c>PstWriter</c>/<c>AttachmentWriter</c>. Discrete MAPI props win for structure and
/// display fields; MIME-structural headers are regenerated from the built body tree; identity/thread/trace
/// headers may be filled from <see cref="PstMailMessage.TransportHeaders"/> only where a discrete prop left
/// them unset. NEVER emits <c>X-Mozilla-*</c> headers — the <c>MboxTreeWriter</c> owns those. Lossy points
/// are reported through the constructor-injected <paramref name="onWarning"/> sink (the <see cref="Reconstruct"/>
/// seam has no warning parameter).
/// </summary>
public sealed class MimeReconstructor : IMimeReconstructor
{
    private readonly Action<string>? _onWarning;

    static MimeReconstructor()
    {
        // Legacy Windows code pages (1250–1258, etc.) are not in .NET's built-in encoding provider. Register
        // the CodePages provider so Encoding.GetEncoding(1252) etc. resolve during a reverse export. Idempotent
        // — registering the same provider twice is harmless (the forward .msf reader may also have registered it).
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public MimeReconstructor(Action<string>? onWarning = null) => _onWarning = onWarning;

    public MimeMessage Reconstruct(PstMailMessage message)
    {
        var mime = new MimeMessage();
        // MimeKit's generated ID contains this computer's name. Keep a missing ID missing.
        mime.Headers.Remove(HeaderId.MessageId);
        ApplyIdentityHeaders(mime, message);   // discrete props WIN
        // S/MIME items keep the original secure entity; everything else gets a regenerated tree.
        mime.Body = StoredSmimeBody(message) ?? WrapWithAttachments(BuildBody(message), message);
        if (message.ReplyRecipientEntries is { Length: > 0 } entries && !TryApplyReplyEntries(mime, entries, message.MessageCodepage))
            _onWarning?.Report("reply-entries-invalid", "Invalid or unsupported Outlook Reply-To entries. Checking transport headers.");
        ApplyTransportHeaders(mime, message);  // trace/thread from transport, non-contradicting only
        if (mime.From.Count == 0 && PstMailReader.IsMailbox(message.FallbackSender))
            TryAddMailbox(mime.From, message.FallbackSenderName, message.FallbackSender!, "from");
        // Preserve transport evidence. A delivery timestamp alone cannot identify a server hop.
        if (message.DeliveryTime is { } delivered &&
            delivered.ToUnixTimeSeconds() != message.Date?.ToUnixTimeSeconds() &&
            MimeMessageMapper.ParseReceivedDate(mime) is null)
            mime.Headers[HeaderId.DeliveryDate] = DateUtils.FormatDate(delivered);
        return mime;
    }

    // Some Unicode PSTs contain Windows-1252 punctuation bytes widened into C1
    // controls. The HTML code page says nothing about the Unicode subject. Limit
    // recovery to word-internal apostrophes and dashes between words or spaces.
    private string ExportSubject(string subject)
    {
        char[]? repaired = null;
        for (int i = 1; i < subject.Length - 1; i++)
        {
            char c = subject[i];
            if (c is not ('\u0092' or '\u0096' or '\u0097')) continue;
            char left = subject[i - 1], right = subject[i + 1];
            if (c == '\u0092')
            {
                if (!char.IsLetter(left) || !char.IsLetter(right)) continue;
            }
            else if (!(left == ' ' && right == ' ') &&
                     !(char.IsLetterOrDigit(left) && char.IsLetterOrDigit(right)))
                continue;

            repaired ??= subject.ToCharArray();
            repaired[i] = c switch { '\u0092' => '’', '\u0096' => '–', _ => '—' };
        }

        if (repaired is null) return subject;
        _onWarning?.Report("subject-encoding-inferred", "Recovered probable Windows-1252 punctuation in an exported message subject.");
        return new string(repaired);
    }

    // Identity/display headers from discrete props. These are the authoritative values; the transport-header
    // pass only fills what these leave unset.
    private void ApplyIdentityHeaders(MimeMessage mime, PstMailMessage m)
    {
        mime.Subject = ExportSubject(m.Subject ?? string.Empty);

        // Sender display name (FromName) + address -> "John Doe <john@example.com>", or the bare address when
        // FromName is null. Routed through TryAddMailbox so one malformed address can't abort the whole message.
        if (!string.IsNullOrWhiteSpace(m.FromAddress))
            TryAddMailbox(mime.From, m.FromName, m.FromAddress, "from");

        foreach (PstRecipient r in m.Recipients)
        {
            switch (r.Kind)
            {
                case PstRecipientKind.To: TryAddMailbox(mime.To, r.DisplayName, r.Address, "to"); break;
                case PstRecipientKind.Cc: TryAddMailbox(mime.Cc, r.DisplayName, r.Address, "cc"); break;
                case PstRecipientKind.Bcc: TryAddMailbox(mime.Bcc, r.DisplayName, r.Address, "bcc"); break;
            }
        }

        // A message with no date genuinely has none; MimeKit forces a Date header, so pin a deterministic
        // epoch fallback rather than leaking DateTime.Now into the output.
        mime.Date = m.Date ?? m.DeliveryTime ?? DateTimeOffset.UnixEpoch;

        // MimeKit accepts one well-formed ID per In-Reply-To and rejects malformed
        // References entries. Keep such values verbatim so clients can still thread.
        if (!string.IsNullOrWhiteSpace(m.InReplyTo))
        {
            try { mime.InReplyTo = StripAngle(m.InReplyTo!); }
            catch (Exception ex) when (ex is ArgumentException or FormatException)
            {
                mime.Headers.Add(HeaderId.InReplyTo, SingleLine(m.InReplyTo!));
            }
        }
        if (!string.IsNullOrWhiteSpace(m.References))
        {
            string[] ids = SingleLine(m.References!).Replace("><", "> <")
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            try
            {
                foreach (string id in ids) mime.References.Add(StripAngle(id));
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException)
            {
                mime.Headers.Remove(HeaderId.References);
                mime.Headers.Add(HeaderId.References, string.Join(" ", ids));
            }
        }
    }

    // A header value from a PST property must never add header lines.
    private static string SingleLine(string value) =>
        string.Join(" ", value.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)).Trim();

    // [MS-OXOSMIME]: Outlook keeps an S/MIME message as one attachment. For IPM.Note.SMIME.MultipartSigned
    // it holds the complete multipart/signed entity; for IPM.Note.SMIME, the PKCS #7 blob. The body and
    // other properties are Outlook's decoded copy. Exporting the stored entity as the message body keeps
    // the signed bytes, inner attachments and signature intact. Returns null to use the regenerated tree.
    private MimeEntity? StoredSmimeBody(PstMailMessage m)
    {
        if (m.MessageClass is not { } cls || !cls.StartsWith("IPM.Note.SMIME", StringComparison.OrdinalIgnoreCase))
            return null;
        if (m.Attachments.Count != 1)
        {
            _onWarning?.Report("smime-entity-count", "S/MIME message without exactly one stored entity. Exported Outlook's decoded copy.");
            return null;
        }
        PstAttachment a = m.Attachments[0];
        if (a.EmbeddedMessage is not null)
        {
            _onWarning?.Report("smime-entity-unrecognized", "Unrecognized stored S/MIME entity. Exported Outlook's decoded copy.");
            return null;
        }
        ContentType.TryParse(a.ContentType ?? string.Empty, out ContentType? type);
        MemoryStream content;
        try { content = ReadAll(a); }
        catch (Exception ex) when (IsDamage(ex))
        {
            _onWarning?.ReadFailure(ex, "smime-entity-unreadable", "Could not read the stored S/MIME entity. Exported Outlook's decoded copy.");
            return null;
        }

        if (type?.IsMimeType("multipart", "signed") == true ||
            cls.Equals("IPM.Note.SMIME.MultipartSigned", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                // The parser may return a plain Multipart for multipart/signed: check the type, not the class.
                if (MimeEntity.Load(content) is Multipart signed && IsCompleteSignedEntity(signed, content))
                {
                    // The entity's own headers are not covered by the signature. Any that describe a
                    // message would become a second From, Bcc or status on the exported message.
                    signed.Headers.Remove(HeaderId.MimeVersion);
                    var foreign = signed.Headers.Where(h => !h.Field.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                        .Select(h => h.Field).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    foreach (string field in foreign) signed.Headers.RemoveAll(field);
                    if (foreign.Count > 0)
                        _onWarning?.Report("smime-headers-ignored", "Ignored message headers stored inside an S/MIME entity. The signed content is unchanged.");
                    return signed;
                }
            }
            catch (FormatException) { }
            content.Dispose();
            _onWarning?.Report("smime-signed-invalid", "Incomplete or invalid S/MIME signed message. Exported Outlook's decoded copy with the entity as an attachment.");
            return null;
        }

        if (type is not null && (type.IsMimeType("application", "pkcs7-mime") || type.IsMimeType("application", "x-pkcs7-mime")) &&
            IsCompleteCms(content.GetBuffer().AsSpan(0, (int)content.Length)))
            return new ApplicationPkcs7Mime(SecureType(type, content), content);

        content.Dispose();
        _onWarning?.Report("smime-entity-unrecognized", "Unrecognized stored S/MIME entity. Exported Outlook's decoded copy.");
        return null;
    }

    // Use the stored entity only when a reader can get everything out of it: a closed boundary around
    // exactly the content and a signature (RFC 1847). Otherwise Outlook's decoded copy is worth more.
    private static bool IsCompleteSignedEntity(Multipart signed, MemoryStream raw)
    {
        if (!signed.ContentType.IsMimeType("multipart", "signed") || string.IsNullOrEmpty(signed.Boundary) ||
            signed.Headers.Count(h => h.Id == HeaderId.ContentType) != 1 ||
            signed.Count != 2 || signed[1] is not MimePart { Content.Stream.Length: > 0 })
            return false;

        ReadOnlySpan<byte> bytes = raw.GetBuffer().AsSpan(0, (int)raw.Length);
        byte[] end = Encoding.UTF8.GetBytes("\n--" + signed.Boundary + "--");
        for (int at; (at = bytes.IndexOf(end)) >= 0;)
        {
            bytes = bytes[(at + end.Length)..];
            if (bytes.IsEmpty || bytes[0] is (byte)'\r' or (byte)'\n' or (byte)' ' or (byte)'\t') return true;
        }
        return false;
    }

    // A CMS ContentInfo is a DER/BER SEQUENCE that starts with a PKCS object identifier. Check the
    // declared length too; an indefinite length (0x80) cannot be checked without parsing the content.
    private static bool IsCompleteCms(ReadOnlySpan<byte> data)
    {
        if (data.Length < 2 || data[0] != 0x30) return false;
        int header = 2;
        if (data[1] != 0x80)
        {
            long length = data[1];
            if (length > 0x80)
            {
                int count = (int)length & 0x7F;
                if (count > 4 || data.Length < 2 + count) return false;
                length = 0;
                foreach (byte b in data.Slice(2, count)) length = length << 8 | b;
                header += count;
            }
            if (data.Length - header < length) return false;
        }
        ReadOnlySpan<byte> oid = new byte[] { 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01 };
        data = data[header..];
        return data.Length > 2 + oid.Length && data[0] == 0x06 && data[2..].StartsWith(oid);
    }

    // smime-type parameter first, then the PKCS #7 content-type OID (1.2.840.113549.1.7.x) near the start.
    private static SecureMimeType SecureType(ContentType type, MemoryStream der)
    {
        switch (type.Parameters["smime-type"]?.ToLowerInvariant())
        {
            case "enveloped-data": return SecureMimeType.EnvelopedData;
            case "signed-data": return SecureMimeType.SignedData;
            case "compressed-data": return SecureMimeType.CompressedData;
            case "certs-only": return SecureMimeType.CertsOnly;
        }
        ReadOnlySpan<byte> oid = new byte[] { 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x07 };
        ReadOnlySpan<byte> head = der.GetBuffer().AsSpan(0, (int)Math.Min(der.Length, 32));
        int at = head.IndexOf(oid);
        if (at >= 0 && at + oid.Length < head.Length)
        {
            switch (head[at + oid.Length])
            {
                case 2: return SecureMimeType.SignedData;
                case 9: return SecureMimeType.CompressedData;
            }
        }
        return SecureMimeType.EnvelopedData;
    }

    // Regenerate the body tree from discrete props. Both bodies -> multipart/alternative (least-rich first,
    // per RFC 2046); one body -> that part; neither -> an empty text/plain so subject/headers still round-trip.
    private MimeEntity BuildBody(PstMailMessage m)
    {
        TextPart? plain = m.PlainBody is not null ? new TextPart("plain") { Text = m.PlainBody } : null;

        // A present-but-empty HtmlBody (zero-length byte[]) is a PRESENT html body (the forward writer wrote an
        // empty PidTagHtml), so treat `not null` as present — only a null HtmlBody is absent.
        TextPart? html = null;
        if (m.HtmlBody is not null)
            html = new TextPart("html") { Text = DecodeHtml(m.HtmlBody, m.InternetCodepage) };

        if (plain is not null && html is not null)
        {
            var alt = new MultipartAlternative();
            alt.Add(plain);   // least-rich first
            alt.Add(html);
            return alt;
        }
        if (html is not null) return html;
        if (plain is not null) return plain;

        return new TextPart("plain") { Text = string.Empty };
    }

    private string DecodeHtml(byte[] bytes, int? codepage)
    {
        // ResolveEncoding returns a STRICT encoder (DecoderFallback.ExceptionFallback), so genuinely invalid
        // bytes throw DecoderFallbackException here instead of silently becoming U+FFFD — that is what makes the
        // fallback-and-warn path live rather than dead code. On failure, decode tolerantly as UTF-8.
        Encoding enc = ResolveEncoding(codepage);
        try { return enc.GetString(bytes); }
        catch (DecoderFallbackException)
        {
            _onWarning?.Report("html-decoding-fallback", $"failed to decode HTML body with code page {codepage}; falling back to UTF-8.");
            return TolerantUtf8.GetString(bytes);
        }
    }

    // InternetCodepage informs the decode charset. null/65001 -> STRICT UTF-8 fast path (the forward writer's
    // HTML encoding). Anything else is resolved via Encoding.GetEncoding with STRICT encoder/decoder fallbacks —
    // including legacy Windows code pages (1250–1258, etc.), which work because the static ctor registered the
    // CodePages provider. An unknown/unsupported code page (GetEncoding throws) falls back to strict UTF-8 with a
    // warning; invalid bytes under the chosen page are handled by DecodeHtml's DecoderFallbackException catch.
    private Encoding ResolveEncoding(int? codepage)
    {
        if (codepage is null or 65001) return StrictUtf8;
        try { return Encoding.GetEncoding(codepage.Value, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)   // unknown/unsupported code page
        {
            _onWarning?.Report("html-codepage-unsupported", $"unknown/unsupported InternetCodepage {codepage}; decoding HTML body as UTF-8.");
            return StrictUtf8;
        }
    }

    // STRICT: throwOnInvalidBytes=true so invalid input surfaces as DecoderFallbackException (see DecodeHtml).
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    // TOLERANT: the post-failure fallback — invalid bytes become U+FFFD ('�') rather than throwing again.
    private static readonly Encoding TolerantUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private static bool ReferencesContentId(string html, string id)
    {
        string uri = "cid:" + id;
        int start = 0;
        while ((start = html.IndexOf(uri, start, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            start += uri.Length;
            if (start == html.Length || char.IsWhiteSpace(html[start]) || html[start] is '"' or '\'' or '>' or ')')
                return true;
        }
        return false;
    }

    // Inline (CID) parts -> multipart/related around the body (inverting the forward inline-CID handling);
    // non-inline parts -> multipart/mixed around whatever the body/related is. Attachment bytes are read
    // SYNCHRONOUSLY here (the PstAttachment.OpenRead closure is valid only during this message's enumeration).
    private MimeEntity WrapWithAttachments(MimeEntity body, PstMailMessage m)
    {
        var inline = new List<PstAttachment>();
        var regular = new List<PstAttachment>();
        string? html = null;
        foreach (PstAttachment a in m.Attachments)
        {
            // A regular attachment can carry a Content-ID too. Check for a body
            // reference when the PST does not explicitly mark it as inline.
            // Attached emails are never inline resources.
            bool email = a.EmbeddedMessage is not null || IsEmailType(a);
            bool related = a.IsInline && !email;
            if (!related && !email && m.HtmlBody is not null && !string.IsNullOrWhiteSpace(a.ContentId))
            {
                html ??= body is MultipartAlternative alt ? alt.HtmlBody : (body as TextPart)?.Text;
                string id = StripAngle(a.ContentId);
                related = id.Length > 0 && html is not null && ReferencesContentId(html, id);
            }
            (related ? inline : regular).Add(a);
        }

        List<MimePart> inlineParts = inline.Select(a => TryBuild(a, () => BuildPart(a, inlinePart: true)))
            .OfType<MimePart>().ToList();
        MimeEntity bodyOrRelated = body;
        if (inlineParts.Count > 0)
        {
            // Set Root in the initializer on an EMPTY collection: in MimeKit 4.17.0 the Root setter Insert(0,·)s
            // when it can't resolve an existing root, so `related.Add(body); related.Root = body;` would insert
            // the body TWICE. Assigning Root first (empty collection) adds it once as the root document; the
            // inline parts are appended after.
            var related = new MultipartRelated { Root = body };
            foreach (MimePart part in inlineParts) related.Add(part);
            bodyOrRelated = related;
        }

        List<MimeEntity> regularParts = regular.Select(a => TryBuild(a, () => BuildRegularPart(a)))
            .OfType<MimeEntity>().ToList();
        if (regularParts.Count == 0) return bodyOrRelated;

        var mixed = new Multipart("mixed");
        mixed.Add(bodyOrRelated);
        foreach (MimeEntity part in regularParts) mixed.Add(part);
        return mixed;
    }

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
    internal static bool IsDamage(Exception ex) =>
        ex is not (OutOfMemoryException or OperationCanceledException or ObjectDisposedException) &&
        ex is not IOException or EndOfStreamException;

    private static MemoryStream ReadAll(PstAttachment a)
    {
        using Stream source = a.OpenRead();
        var content = new MemoryStream();   // owned, so GetBuffer is available
        source.CopyTo(content);
        content.Position = 0;
        return content;
    }

    private static bool IsEmailType(PstAttachment a) =>
        ContentType.TryParse(a.ContentType ?? string.Empty, out ContentType? type) && type?.IsMimeType("message", "rfc822") == true;

    // Attached emails become message/rfc822 parts, which mail clients open as emails. That covers
    // Outlook's embedded messages (attach method 5) and .eml bytes typed message/rfc822, which RFC 2046
    // forbids sending base64-encoded under that type.
    private MimeEntity BuildRegularPart(PstAttachment a)
    {
        if (a.EmbeddedMessage is { } embedded)
        {
            MimeMessage message = Reconstruct(embedded);
            if (AttachedEmail(a, message) is { } part) return part;
            using (message)
            {
                var bytes = new MemoryStream();
                message.WriteTo(bytes);
                bytes.Position = 0;
                _onWarning?.Report("attached-email-fallback", "Kept an incomplete attached email as a file attachment.");
                return BuildPart(a with { FileName = EmailFileName(a.FileName), ContentType = "application/octet-stream", OpenRead = () => bytes }, inlinePart: false);
            }
        }
        if (!IsEmailType(a)) return BuildPart(a, inlinePart: false);

        using (MemoryStream content = ReadAll(a))
        {
            try
            {
                MimeMessage message = MimeMessage.Load(content);
                if (message.Headers.Count > 0 && AttachedEmail(a, message) is { } part) return part;
                message.Dispose();
            }
            catch (FormatException) { }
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
        outer.WriteTo(tail);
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

    private static string EmailFileName(string fileName)
    {
        string name = string.IsNullOrWhiteSpace(fileName) ? "message" : fileName.Trim();
        if (name.EndsWith(".msg", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (!name.EndsWith(".eml", StringComparison.OrdinalIgnoreCase)) name += ".eml";
        return name;
    }

    // Null when the email is cut off in a way that would hide the attachments after it.
    private MessagePart? AttachedEmail(PstAttachment a, MimeMessage message)
    {
        var part = new MessagePart("rfc822")
        {
            Message = message,
            ContentDisposition = new ContentDisposition(ContentDisposition.Attachment) { FileName = EmailFileName(a.FileName) },
        };
        if (!EndsBeforeTheBoundary(part)) return null;
        AddReferences(part, a);
        return part;
    }

    // The names that a body can use to link to an attachment.
    private void AddReferences(MimeEntity part, PstAttachment a)
    {
        if (!string.IsNullOrWhiteSpace(a.ContentId))
        {
            try { part.ContentId = StripAngle(a.ContentId); }
            catch (Exception ex) when (ex is ArgumentException or FormatException or ParseException)
            {
                _onWarning?.Report("content-id-omitted", "Omitted invalid attachment Content-ID. Kept the attachment data.");
            }
        }
        if (!string.IsNullOrWhiteSpace(a.ContentLocation))
        {
            if (Uri.TryCreate(a.ContentLocation, UriKind.RelativeOrAbsolute, out Uri? location))
                part.ContentLocation = location;
            else
                _onWarning?.Report("content-location-omitted", $"attachment '{a.FileName}' has an invalid Content-Location '{a.ContentLocation}'; omitting it.");
        }
    }

    // Classic Outlook can omit PR_ATTACH_MIME_TAG on inline images.
    private static string? InferImageType(MemoryStream content)
    {
        Span<byte> prefix = stackalloc byte[8];
        var bytes = prefix[..content.Read(prefix)];
        content.Position = 0;
        if (bytes.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return "png";
        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8)) return "gif";
        if (bytes.StartsWith(new byte[] { 255, 216, 255 })) return "jpeg";
        return null;
    }

    // Instance (not static) so it can warn on invalid attachment metadata. One detached MemoryStream that
    // MimeContent takes ownership of — NO extra byte[]/MemoryStream copy. On any failure before the part owns
    // the stream, dispose it so it can't leak.
    private MimePart BuildPart(PstAttachment a, bool inlinePart)
    {
        Stream source = a.OpenRead();
        // The PST reader already returns a detached byte array in a MemoryStream.
        // Other sources still need to be detached before enumeration advances.
        MemoryStream content = source.GetType() == typeof(MemoryStream) && source.Position == 0
            ? (MemoryStream)source : new MemoryStream();
        try
        {
            if (!ReferenceEquals(content, source))
                using (source) source.CopyTo(content);
            content.Position = 0;

            ContentType ct;
            if (string.IsNullOrWhiteSpace(a.ContentType) && inlinePart && InferImageType(content) is string image)
                ct = new ContentType("image", image);
            else if (ContentType.TryParse(a.ContentType, out ContentType? parsed) && parsed is not null)
                ct = parsed;
            else
            {
                ct = new ContentType("application", "octet-stream");
                _onWarning?.Report("attachment-type-fallback", $"attachment '{a.FileName}' has an invalid MIME type '{a.ContentType}'; using application/octet-stream.");
            }
            // Multipart types may not be base64-encoded (RFC 2045 6.4). Readers drop such a part.
            if (ct.IsMimeType("multipart", "*")) ct = new ContentType("application", "octet-stream");

            var part = new MimePart(ct)
            {
                Content = new MimeContent(content),
                ContentTransferEncoding = ContentEncoding.Base64,
                ContentDisposition = new ContentDisposition(inlinePart ? ContentDisposition.Inline : ContentDisposition.Attachment) { FileName = a.FileName },
            };
            part.ContentType.Name = a.FileName;
            AddReferences(part, a);
            return part;
        }
        catch { content.Dispose(); throw; }
    }

    // FLATENTRYLIST of one-off SMTP EntryIDs. Parse the entire property before
    // changing the MIME message so a damaged entry cannot silently truncate the list.
    private bool TryApplyReplyEntries(MimeMessage mime, ReadOnlySpan<byte> data, int? codepage)
    {
        if (data.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) != data.Length - 8)
            return false;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data);
        data = data[8..];
        if (count == 0 || count > data.Length / 28) return false;
        var targets = new List<MailboxAddress>();
        Encoding? legacy = null;
        bool omittedName = false;
        for (uint i = 0; i < count; i++)
        {
            if (data.Length < 4) return false;
            int length = BinaryPrimitives.ReadInt32LittleEndian(data);
            data = data[4..];
            if (length < 24 || length > data.Length) return false;
            var entry = data[..length];
            data = data[length..];
            // Outlook can write nonzero alignment bytes. They are not part of the address.
            int padding = (4 - length % 4) % 4;
            if (padding > data.Length) return false;
            data = data[padding..];
            if (!entry[4..20].SequenceEqual(OneOffUid) || BinaryPrimitives.ReadUInt16LittleEndian(entry[20..]) != 0)
                return false;
            bool unicode = (BinaryPrimitives.ReadUInt16LittleEndian(entry[22..]) & 0x8000) != 0;
            var fields = entry[24..];
            Encoding encoding = unicode ? StrictUnicode : (legacy ??= LegacyEncoding(codepage));
            if (!ReadField(ref fields, encoding, out var name) ||
                !ReadField(ref fields, encoding, out var type) ||
                !string.Equals(type, "SMTP", StringComparison.OrdinalIgnoreCase) ||
                !ReadField(ref fields, encoding, out var address) || address is null ||
                !address.Contains('@') || !fields.IsEmpty)
                return false;
            if (name is null) omittedName = true;
            try { targets.Add(new MailboxAddress(name ?? string.Empty, address)); }
            catch (Exception e) when (e is ParseException or ArgumentException) { return false; }
        }
        if (!data.IsEmpty) return false;
        if (omittedName)
            _onWarning?.Report("reply-name-undecodable", "Could not decode a legacy Reply-To display name. Kept the SMTP address.");
        mime.ReplyTo.AddRange(targets);
        return true;
    }

    private static readonly byte[] OneOffUid = Convert.FromHexString("812B1FA4BEA310199D6E00DD010F5402");
    private static readonly Encoding StrictUnicode = new UnicodeEncoding(false, false, true);

    private static Encoding LegacyEncoding(int? codepage)
    {
        // Without a usable code page only ASCII bytes can be recovered reliably.
        try
        {
            if (codepage is > 0 and not (1200 or 1201 or 12000 or 12001))
                return Encoding.GetEncoding(codepage.Value, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { }
        return Encoding.GetEncoding(20127, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    private static bool ReadField(ref ReadOnlySpan<byte> data, Encoding encoding, out string? value)
    {
        value = null;
        bool unicode = encoding.CodePage == StrictUnicode.CodePage;
        int width = unicode ? 2 : 1;
        for (int end = 0; end <= data.Length - width; end += width)
        {
            if (data[end] != 0 || (unicode && data[end + 1] != 0)) continue;
            var bytes = data[..end];
            data = data[(end + width)..];
            try { value = encoding.GetString(bytes); }
            catch (DecoderFallbackException) { return !unicode; } // Only a legacy name may be absent.
            return !value.Contains('\r') && !value.Contains('\n');
        }
        return false;
    }

    // Carry identity/thread/trace headers from PidTagTransportMessageHeaders — but ONLY those that a discrete
    // prop left unset (conflict rule: discrete props win). Received has no discrete equivalent, so it is always
    // carried. Structural headers (Content-Type, CTE, boundary, MIME-Version, Content-Disposition) and
    // X-Mozilla-* are NEVER carried: structure is regenerated from the body tree, and the mbox writer owns the
    // X-Mozilla-* lines. Reply-To is parsed as a mailbox list only if the discrete entries were unavailable.
    private void ApplyTransportHeaders(MimeMessage mime, PstMailMessage m)
    {
        // MimeKit supplies a generated ID even when it rejects the PST value.
        // Only a successfully assigned discrete ID takes priority over transport.
        bool hasMessageId = !string.IsNullOrWhiteSpace(m.MessageId) &&
            TrySetHeader(() => mime.MessageId = StripAngle(m.MessageId!), "Message-Id");

        if (string.IsNullOrEmpty(m.TransportHeaders)) return;
        HeaderList? headers = TryParseHeaders(m.TransportHeaders!);
        if (headers is null)
        {
            _onWarning?.Report("transport-headers-omitted", "could not parse PidTagTransportMessageHeaders; skipping transport-header carry.");
            return;
        }

        if (!hasMessageId && headers[HeaderId.MessageId] is { } mid)
        {
            mime.Headers.Remove(HeaderId.MessageId);   // drop the auto-generated id before carrying the transport one
            mime.Headers.Add(HeaderId.MessageId, mid);
        }
        if (!mime.Headers.Contains(HeaderId.InReplyTo) && headers[HeaderId.InReplyTo] is { } irt)
            mime.Headers.Add(HeaderId.InReplyTo, irt);
        if (!mime.Headers.Contains(HeaderId.References) && headers[HeaderId.References] is { } refs)
            mime.Headers.Add(HeaderId.References, refs);

        // Never resolve a directory address by guessing from the display name.
        // Fill only empty roles. A transport Bcc list may be stale or redacted.
        var blind = mime.Bcc.Mailboxes.Select(b => b.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        RestoreMailboxes(HeaderId.From, mime.From);
        RestoreMailboxes(HeaderId.To, mime.To);
        RestoreMailboxes(HeaderId.Cc, mime.Cc);
        if (m.Date is null && headers[HeaderId.Date] is { } date &&
            DateUtils.TryParse(date, out var sent) && sent != DateTimeOffset.MinValue)
            mime.Date = sent;

        void RestoreMailboxes(HeaderId role, InternetAddressList target)
        {
            if (target.Count != 0) return;
            var field = headers.FirstOrDefault(h => h.Id == role);
            if (field is null) return;
            if (!InternetAddressList.TryParse(field.RawValue, out var list))
            {
                _onWarning?.Report("transport-address-invalid", $"Could not parse {role} in the transport headers.");
                return;
            }
            foreach (var mailbox in list.Mailboxes)
            {
                if (!PstMailReader.IsMailbox(mailbox.Address)) continue;
                if (role != HeaderId.From && blind.Contains(mailbox.Address)) continue;
                target.Add(mailbox);
            }
        }

        // ContinuMail 0.3.4 preserves the original Reply-To in the transport block.
        // Parse the raw field to preserve encoded display names and folded address lists.
        var reply = headers.FirstOrDefault(h => h.Id == HeaderId.ReplyTo);
        if (mime.ReplyTo.Count == 0 && reply is not null)
        {
            if (InternetAddressList.TryParse(reply.RawValue, out var addresses) && addresses.Count > 0)
            {
                foreach (var target in addresses.Mailboxes)
                {
                    if (PstMailReader.IsMailbox(target.Address)) mime.ReplyTo.Add(target);
                    else _onWarning?.Report("reply-address-omitted", "Omitted invalid Reply-To mailbox from transport headers.");
                }
            }
            else
                _onWarning?.Report("reply-header-invalid", "Could not parse Reply-To in the transport headers.");
        }

        // Received: no discrete equivalent — carry every occurrence, preserving order.
        foreach (Header h in headers)
            if (h.Id is HeaderId.Received or HeaderId.DeliveryDate)
                mime.Headers.Add(h.Id, h.Value);
    }

    // Parse a raw RFC 822 header block into a HeaderList. Returns null on an expected parse failure (caller warns).
    private static HeaderList? TryParseHeaders(string block)
    {
        try
        {
            // UTF-8, not ASCII: the block is an already-decoded .NET string, so ASCII would replace any
            // non-ASCII header text (e.g. an internationalized display name) with '?'. TrimEnd('\r','\n') only —
            // a bare TrimEnd() would also strip trailing spaces/tabs and could corrupt the last header's folding
            // whitespace.
            byte[] bytes = Encoding.UTF8.GetBytes(block.TrimEnd('\r', '\n') + "\r\n\r\n");
            using var ms = new MemoryStream(bytes);
            return HeaderList.Load(ms);
        }
        catch (Exception ex) when (ex is FormatException or IOException)   // malformed block -> null; real bugs surface
        {
            return null;
        }
    }

    // Narrow catch: MimeKit's Message-Id/In-Reply-To/References setters reject a malformed value with
    // ArgumentException/FormatException — those are recoverable (warn + skip that one header). Anything else is a
    // real bug and must surface (repo fail-loud policy).
    private bool TrySetHeader(Action set, string what)
    {
        try { set(); return true; }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            _onWarning?.Report("header-write-failed", $"could not set {what} header: {ex.GetType().Name}");
            return false;
        }
    }

    // A malformed/legacy non-SMTP Outlook address makes new MailboxAddress throw ArgumentException; one bad
    // address must not abort the whole message, so warn + skip it (valid addresses still land).
    private void TryAddMailbox(InternetAddressList target, string? displayName, string address, string role)
    {
        if (!PstMailReader.IsMailbox(address))
        {
            _onWarning?.Report("address-reconstruction-failed", $"could not reconstruct {role} address from PST properties.");
            return;
        }
        try { target.Add(new MailboxAddress(displayName ?? string.Empty, address)); }
        catch (Exception ex) when (ex is ParseException or ArgumentException)
        {
            _onWarning?.Report("address-reconstruction-failed", $"could not reconstruct {role} address ({ex.GetType().Name}).");
        }
    }

    // IDs may arrive bracketed (ContinuMail-written; NormalizeForJoin adds <>) or unbracketed (arbitrary source
    // PSTs) — strip any surrounding <> so MimeKit (which adds its own) never double-wraps.
    private static string StripAngle(string id)
    {
        id = id.Trim();
        if (id.Length >= 2 && id.StartsWith("<", StringComparison.Ordinal) && id.EndsWith(">", StringComparison.Ordinal))
            id = id.Substring(1, id.Length - 2);
        return id;
    }
}
