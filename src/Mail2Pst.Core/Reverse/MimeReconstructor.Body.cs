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
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reporting;
using MimeKit;
using MimeKit.Cryptography;
using MimeKit.Utils;

namespace Mail2Pst.Core.Reverse;

public sealed partial class MimeReconstructor
{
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
        // Outlook makes an ordinary mail of a signed one that is edited. Another program may leave the signed copy.
        if (m.Layout is { } note && ProtectedMail.IsNote(note) && note != ProtectedMail.NoteOf(m.PlainBody, m.HtmlBody is null ? null : DecodeHtml(m)?.Text))
        {
            ReportChangedText();
            return null;
        }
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
                if (PartFields.LoadInPlace(content) is Multipart signed && ProtectedMail.IsCompleteSigned(signed, content))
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

        // The class of the mail says that this is the mail itself, also when the file has no type of its own.
        bool untyped = type is null || type.IsMimeType("application", "octet-stream");
        if ((untyped ? !a.FileName.EndsWith(".p7s", StringComparison.OrdinalIgnoreCase) : type!.IsMimeType("application", "pkcs7-mime") || type.IsMimeType("application", "x-pkcs7-mime")) &&
            ProtectedMail.IsCompleteCms(content))
        {
            content.Position = 0;
            // Our note is from a mail without a text, as Outlook never stores one here.
            if (m.Layout is not null && !(string.IsNullOrWhiteSpace(m.PlainBody) && string.IsNullOrWhiteSpace(m.HtmlBody is null ? null : DecodeHtml(m)?.Text)))
            {
                content.Dispose();
                ReportChangedText();
                return null;
            }
            return (m.Layout is null ? null : OriginalLayout(m)) ?? new ApplicationPkcs7Mime(SecureType(type, content), content);
        }

        content.Dispose();
        _onWarning?.Report("smime-entity-unrecognized", "Unrecognized stored S/MIME entity. Exported Outlook's decoded copy.");
        return null;
    }

    private void ReportChangedText() =>
        _onWarning?.Report("smime-text-changed", "The text of a signed or encrypted mail is not the one that was protected. Exported the current text, with the protected mail as an attachment.");

    // smime-type parameter first, then the PKCS #7 content-type OID (1.2.840.113549.1.7.x) near the start.
    private static SecureMimeType SecureType(ContentType? type, MemoryStream der)
    {
        switch (type?.Parameters["smime-type"]?.ToLowerInvariant())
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

    // The note from the conversion to PST says how the parts were arranged. It counts only while the texts and the
    // list of files are the same. Returns null to use the ordinary arrangement.
    private MimeEntity? OriginalLayout(PstMailMessage m)
    {
        if (m.Layout is null || ProtectedMail.IsNote(m.Layout)) return null;
        if (m.Report is { IsReceipt: true } && BodyLayout.HasRaw(BodyLayout.TreeOf(m.Layout)) && FromNote(m) is null)
        {
            _onWarning?.Report("stored-value-unverified", "The receipt no longer says what it said when it was converted to PST. Used the current PST contents.");
            return null;
        }
        string text = m.PlainBody ?? string.Empty;
        string? web = m.HtmlBody is null ? null : DecodeHtml(m)?.Text;
        string html = web ?? string.Empty;
        BodyLayout.Node? root = null;
        bool less = false;
        try
        {
            // HTML that cannot be read goes out as its bytes. The note can only place a text.
            if (web is not null || m.HtmlBody is null) root = BodyLayout.Read(m.Layout, text, web, m.Attachments.Select(Identity).ToList(), made: m.Meeting is not null || m.Report is { IsReceipt: true }, out less);
        }
        catch (Exception e) when (IsDamage(e) || e is PstMailReader.SharedContentLimitException) { }

        static string Identity(PstAttachment file)
        {
            if (file.EmbeddedMessage is not null) return BodyLayout.MailIdentity(file.GivenName, file.ContentId);
            using var stream = file.OpenRead();
            return BodyLayout.FileIdentity(file.FileName, file.ContentType, file.ContentId, file.ContentLocation,
                file.Charset, file.IsInline, file.LinkPath is { } link ? BodyLayout.LinkHash(link) : System.Security.Cryptography.SHA256.HashData(stream));
        }
        var files = new List<int>();
        bool unusable = false;   // a protected part of the note is damaged, so nothing of it counts
        if (root is not null && Fits(root) && files.Count == m.Attachments.Count && files.Distinct().Count() == files.Count &&
            Build(root) is { } body && !unusable)
        {
            ReportEdited(root);
            return body;
        }
        if (m.Attachments.Count > 0)
            _onWarning?.Report("stored-value-unverified", "The stored layout could not be verified against the current attachments. Used the current PST contents.");
        if (BodyLayout.MayHaveRaw(m.Layout) && !BodyLayout.ShowsItsCopies(m.Layout) && !(BodyLayout.TreeOf(m.Layout) is { } tree && BodyLayout.Raws(tree).Count() == 1 && (FromNote(m) is not null || m.Meeting is not null)))
            _onWarning?.Report("alternative-omitted", "The mail was changed after its conversion to PST. Left out an older version of its text.");
        return null;

        // What the note knew about a text that is no longer there.
        void ReportEdited(BodyLayout.Node now)
        {
            if (BodyLayout.TreeOf(m.Layout) is not { } was || ReferenceEquals(was, now)) return;
            if (BodyLayout.Exacts(now).Count() < BodyLayout.Exacts(was).Count())
                _onWarning?.Report("stored-value-unverified", "A signed or encrypted part no longer fits the mail. Exported the current text and files.");
            if (BodyLayout.Raws(now).Count() < BodyLayout.Raws(was).Count() && !BodyLayout.ShowsItsCopies(m.Layout))
                _onWarning?.Report("alternative-omitted", "The mail was changed after its conversion to PST. Left out an older version of its text.");
            if (less)
                _onWarning?.Report("stored-value-unverified", "A text or a file was changed or exchanged after its conversion to PST. Left out what the old one said about itself, such as its language or description.", IssueOrigin.Notice);
        }

        bool Fits(BodyLayout.Node node)
        {
            if (node is BodyLayout.File file) files.Add(file.Index);
            if (node is BodyLayout.Exact { First: var first, Count: var count })
            {
                if ((long)first + count > m.Attachments.Count) return false;
                files.AddRange(Enumerable.Range(first, count));
            }
            return node switch
            {
                BodyLayout.Group group => group.Parts.All(Fits),
                BodyLayout.File { Index: var i } => i < m.Attachments.Count,
                BodyLayout.Text { Length: { } length } part => (long)part.Start + length <= (part.Html ? html : text).Length,
                _ => true,
            };
        }

        MimeEntity? Build(BodyLayout.Node node)
        {
            MimeEntity? part = BuildNode(node);
            try { if (part is not null) PartFields.Restore(part, node.Fields); }
            catch (FormatException) { _onWarning?.Report("stored-value-unverified", "What a part of the mail says about itself could not be read from the PST."); }
            return part;
        }

        MimeEntity? BuildNode(BodyLayout.Node node)
        {
            switch (node)
            {
                case BodyLayout.Text part:
                    string body = part.Html ? html : text;
                    if (part.Undivided is { } form) return UndividedMail.Build(form, body);
                    return new TextPart(part.Html ? "html" : "plain")
                    {
                        Text = part.Length is { } length ? body.Substring(part.Start, length) : body,
                        ContentDisposition = part.Inline ? new ContentDisposition(ContentDisposition.Inline) { FileName = part.Name } : null,
                        ContentType = { Name = part.Name },
                    };
                case BodyLayout.File file:
                    PstAttachment a = m.Attachments[file.Index];
                    if (file.Original is { } left)
                        try
                        {
                            MimeEntity? whole = OnlyPart(PartFields.Load(left), MimeMessageMapper.LinkField, "X-Mozilla-Altered");
                            if (whole is not MessagePart || !whole.ContentType.IsMimeType("text", "*")) return whole;
                            // As a mail the library would add a blank line to these header fields. The file has their bytes.
                            var fields = new MimePart(whole.ContentType) { Content = new MimeContent(a.OpenRead()) };
                            fields.Headers.Clear();
                            foreach (Header header in whole.Headers) fields.Headers.Add(header.Clone());
                            whole.Dispose();
                            return fields;
                        }
                        catch (FormatException) { return null; }
                    if (file.Whole) return TryBuild(a, () =>
                    {
                        using Stream stored = a.OpenRead();
                        return OnlyPart(MimeEntity.Load(PartFields.NoLimit, stored));
                    });
                    if (file.Generated && BodyLayout.IsGenerated(a.ContentId)) a = a with { ContentId = null, IsInline = false };
                    MimeEntity? built = TryBuild(a, () => a.IsInline ? BuildPart(a, inlinePart: true) : BuildRegularPart(a));
                    if (built is null) return null;
                    if (file.Disposition == BodyLayout.FileDisposition.None) built.ContentDisposition = null;
                    else if (file.Disposition is { } disposition) built.ContentDisposition!.Disposition = disposition.ToString().ToLowerInvariant();
                    if (file.Unnamed)
                    {
                        built.ContentType.Name = null;
                        if (built.ContentDisposition is not null) built.ContentDisposition.FileName = null;
                    }
                    return built;
                case BodyLayout.Raw raw:
                    try { return OnlyPart(WithItsLineEnds(PartFields.Load(raw.Content))); }
                    catch (FormatException) { return null; }
                case BodyLayout.Exact exact:
                    try
                    {
                        // Room for all of it at once, because growing takes three times as much.
                        long size = exact.Content.Length + exact.Holes.Where(h => h.File >= 0 && h.File < m.Attachments.Count).Select(h => h.File).Distinct().Sum(i => { using Stream s = m.Attachments[i].OpenRead(); return s.Length / 2 * 3; });
                        var bytes = new MemoryStream((int)Math.Min(size, Array.MaxLength));
                        if (!ProtectedMail.Expand(exact, i => m.Attachments[i].OpenRead(), bytes)) return Unusable();
                        bytes.Position = 0;
                        MimeEntity whole = PartFields.LoadInPlace(bytes);
                        // Every file that the note claims must be in it, or nobody would miss the others.
                        return ProtectedMail.IsGroup(whole) && ProtectedMail.FilesIn(whole, Enumerable.Range(exact.First, exact.Count).Select(i => (i, LinesOf(m.Attachments[i])))).Count == exact.Count
                            ? OnlyPart(whole) : Unusable();
                    }
                    catch (FormatException) { return Unusable(); }
                case BodyLayout.Group group:
                    var parts = group.Parts.Select(Build).OfType<MimeEntity>().ToList();
                    if (parts.Count == 0) return null;
                    Multipart multipart = group.Preamble is null && group.Epilogue is null ? group.Subtype switch
                    {
                        "alternative" => new MultipartAlternative { Boundary = Unset },
                        "related" => new MultipartRelated { Root = parts[0], Boundary = Unset },
                        BodyLayout.RelatedWithoutType => new Multipart("related") { Boundary = Unset },
                        _ => new Multipart(group.Subtype) { Boundary = Unset },
                    } : PartFields.GroupAround(group.Subtype == BodyLayout.RelatedWithoutType ? "related" : group.Subtype, group.Preamble, group.Epilogue);
                    multipart.Boundary = Unset;
                    if (multipart is MultipartRelated { Count: 0 } related && group.Subtype == "related") related.Root = parts[0];
                    foreach (MimeEntity part in multipart.Count > 0 ? parts.Skip(1) : parts) multipart.Add(part);
                    return multipart;
                default: return null;
            }
        }

        // A part has no other fields than these, whatever the PST says.
        MimeEntity? Unusable() { unusable = true; return null; }

        static byte[]? LinesOf(PstAttachment file)
        {
            if (file.LinkPath is not null) return null;
            using var lines = new LineHash(skipHeaders: false);
            using Stream? stored = file.EmbeddedMessage is { } mail ? mail.OpenOriginal() : file.OpenRead();
            if (stored is null) return null;
            stored.CopyTo(lines);
            KeptMail.Check(stored);
            return lines.Finish();
        }

        static MimeEntity OnlyPart(MimeEntity part, params string[] others)
        {
            foreach (string field in part.Headers.Select(h => h.Field).Where(f => !f.StartsWith("Content-", StringComparison.OrdinalIgnoreCase) && !others.Contains(f, StringComparer.OrdinalIgnoreCase)).Distinct().ToList())
                part.Headers.RemoveAll(field);
            return part;
        }
    }

    private static MimeEntity WithMeeting(MimeEntity body, PstMailMessage m)
    {
        if (m.Meeting?.ToPart(m.Subject, m.FromName, m.FromAddress, m.Recipients) is not { } calendar) return body;
        if (body is MultipartAlternative versions) { versions.Add(calendar); return versions; }
        return new MultipartAlternative(body, calendar) { Boundary = Unset };
    }

    // Regenerate the body tree from discrete props. Both bodies -> multipart/alternative (least-rich first,
    // per RFC 2046); one body -> that part; neither -> an empty text/plain so subject/headers still round-trip.
    private MimeEntity BuildBody(PstMailMessage m)
    {
        TextPart? plain = m.PlainBody is not null ? new TextPart("plain") { Text = m.PlainBody } : null;
        // Outlook shows this text of a report when it has no other.
        if (m.Report?.Text is { } told && string.IsNullOrWhiteSpace(m.PlainBody) && m.HtmlBody is not { Length: > 0 }) return new TextPart("plain") { Text = told };

        // A present-but-empty HtmlBody (zero-length byte[]) is a PRESENT html body (the forward writer wrote an
        // empty PidTagHtml), so treat `not null` as present — only a null HtmlBody is absent. Mail programs show
        // the HTML when there are two bodies, so an empty one must not be put on top of text.
        TextPart? html = null;
        if (m.HtmlBody is not null && (m.HtmlBody.Length > 0 || string.IsNullOrWhiteSpace(m.PlainBody)))
            html = DecodeHtml(m) is { } known ? new TextPart("html") { Text = known.Text } : Undecoded(m.HtmlBody, m.InternetCodepage);

        if (plain is not null && html is not null && m.PlainBody!.Length > 0)
        {
            var alt = new MultipartAlternative { Boundary = Unset };
            alt.Add(plain);   // least-rich first
            alt.Add(html);
            return alt;
        }
        if (html is not null) return html;
        if (plain is not null) return plain;

        return new TextPart(StoredBodyFields.TypeOf(m.TransportHeaders)?.IsMimeType("text", "html") == true ? "html" : "plain") { Text = string.Empty };
    }

    private DecodedText? DecodeHtml(PstMailMessage m)
    {
        DecodedText? found = TextDecoder.DecodeStored(m.HtmlBody!, m.InternetCodepage, m.MessageCodepage);
        if (found is null)
            _onWarning?.Report("html-decoding-fallback", $"failed to decode HTML body with code page {m.InternetCodepage}; kept its bytes.",
                // The bytes stay under the name that the PST gives them. Every program sees the same damage, unless the fields or the HTML know more.
                m.InternetCodepage is { } stated && TextDecoder.EncodingOf(stated) is not null && !TextDecoder.NamesUnknown(m.HtmlBody!, m.MessageCodepage) &&
                (StoredBodyFields.TypeOf(m.TransportHeaders)?.Charset is not { } name || TextDecoder.EncodingOf(name)?.CodePage == stated) ? IssueOrigin.Source : IssueOrigin.Converter);
        else if (found.Guessed && m.InternetCodepage is { } page && TextDecoder.EncodingOf(page) is null)
            _onWarning?.Report("html-codepage-unsupported", $"unknown/unsupported InternetCodepage {page}; decoding HTML body as {found.Used.WebName.ToUpperInvariant()}.");
        else if (found.Guessed)
            _onWarning?.Report("html-decoding-fallback", $"HTML body does not fit code page {m.InternetCodepage}; read it as {found.Used.WebName.ToUpperInvariant()}.");
        return found;
    }

    // The bytes are still whole, so a mail program can be told another character set.
    private static TextPart Undecoded(byte[] html, int? page) => new("html")
    {
        Content = new MimeContent(new MemoryStream(html, writable: false)),
        ContentTransferEncoding = ContentEncoding.Base64,
        ContentType = { Charset = page is { } number ? TextDecoder.EncodingOf(number)?.WebName : null },
    };

    internal static bool ReferencesContentId(string html, string id)
    {
        const string scheme = "cid:";
        for (int start = 0; (start = html.IndexOf(scheme, start, StringComparison.OrdinalIgnoreCase)) >= 0;)
        {
            ReadOnlySpan<char> rest = html.AsSpan(start += scheme.Length);
            if (rest.StartsWith(id, StringComparison.OrdinalIgnoreCase) && (rest.Length == id.Length || Ends(rest[id.Length]))) return true;
            // A link may have its special characters encoded, such as %40 for @.
            int end = 0;
            while (end < rest.Length && !Ends(rest[end])) end++;
            if (rest[..end].ContainsAny('%', '&') && string.Equals(Uri.UnescapeDataString(System.Net.WebUtility.HtmlDecode(rest[..end].ToString())), id, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;

        static bool Ends(char c) => char.IsWhiteSpace(c) || c is '"' or '\'' or '>' or ')';
    }

    // Inline (CID) parts -> multipart/related around the body (inverting the forward inline-CID handling);
    // non-inline parts -> multipart/mixed around whatever the body/related is. Attachment bytes are read
    // SYNCHRONOUSLY here (the PstAttachment.OpenRead closure is valid only during this message's enumeration).
    private MimeEntity WrapWithAttachments(MimeEntity body, PstMailMessage m, List<PstAttachment>? written = null)
    {
        if (WithoutText(m) is { } whole)
        {
            written?.AddRange(m.Attachments);
            return whole;
        }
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

        List<MimePart> inlineParts = inline.Select(a => Written(a, TryBuild(a, () => BuildPart(a, inlinePart: true))))
            .OfType<MimePart>().ToList();
        MimeEntity bodyOrRelated = body;
        if (inlineParts.Count > 0)
        {
            // Set Root in the initializer on an EMPTY collection: in MimeKit 4.17.0 the Root setter Insert(0,·)s
            // when it can't resolve an existing root, so `related.Add(body); related.Root = body;` would insert
            // the body TWICE. Assigning Root first (empty collection) adds it once as the root document; the
            // inline parts are appended after.
            var related = new MultipartRelated { Root = body, Boundary = Unset };
            foreach (MimePart part in inlineParts) related.Add(part);
            bodyOrRelated = related;
        }

        List<MimeEntity> regularParts = regular.Select(a => Written(a, TryBuild(a, () => BuildRegularPart(a))))
            .OfType<MimeEntity>().ToList();
        string? report = m.Report?.Type ?? ReportType(m);
        if (regularParts.Count == 0 && report is null)
            // Outlook keeps the best one of several texts. It is still the text of such a mail.
            return bodyOrRelated is TextPart only && only.ContentType.IsMimeType("text", "html") && m.PlainBody is null && StoredBodyFields.TypeOf(m.TransportHeaders)?.IsMimeType("multipart", "alternative") == true
                ? new MultipartAlternative(only) { Boundary = Unset } : bodyOrRelated;

        var mixed = new Multipart(report is null ? "mixed" : "report") { Boundary = Unset };
        if (report is not null) mixed.ContentType.Parameters["report-type"] = report;
        mixed.Add(bodyOrRelated);
        if (m.Report is { } about) mixed.Add(FromNote(m) ?? (PstMailReader.IsAddress(m.SenderAddress) ? about.ToPart(m.SenderAddress, m.SenderName)
            : PstMailReader.IsAddress(m.FromAddress) ? about.ToPart(m.FromAddress, m.FromName) : about.ToPart(null, m.SenderName ?? m.FromName)));
        foreach (MimeEntity part in regularParts) mixed.Add(part);
        return mixed;

        T? Written<T>(PstAttachment file, T? part) where T : MimeEntity
        {
            if (part is not null) written?.Add(file);
            return part;
        }
    }

    // Outlook has no text for a mail that is one file or an encrypted one, only the files. An empty text beside them would
    // make it another mail, and nothing would decrypt it. Null when the mail is not one of these, or no longer.
    private MimeEntity? WithoutText(PstMailMessage m)
    {
        if (!string.IsNullOrEmpty(m.PlainBody) || m.HtmlBody is { Length: > 0 } || m.Rtf is not null || m.Bodies is not null || m.Report is not null || m.Meeting is not null ||
            m.LostFiles || m.Attachments.Any(a => a.EmbeddedMessage is not null) || StoredBodyFields.TypeOf(m.TransportHeaders) is not { } type) return null;
        bool Is(PstAttachment file, string? kind) => ContentType.TryParse(file.ContentType ?? "", out ContentType? own) && own.MimeType.Equals(kind, StringComparison.OrdinalIgnoreCase);
        if (type.IsMimeType("multipart", "encrypted"))
        {
            if (m.Attachments.Count != 2 || type.Parameters["protocol"] is not { } protocol || !Is(m.Attachments[0], protocol) || !Is(m.Attachments[1], "application/octet-stream")) return null;
            var parts = m.Attachments.Select(a => TryBuild(a, () => BuildPart(a, inlinePart: false))).OfType<MimeEntity>().ToList();
            if (parts.Count < 2) return null;
            return new Multipart("encrypted", parts[0], parts[1]) { Boundary = Unset, ContentType = { Parameters = { { "protocol", protocol } } } };
        }
        if (m.Attachments.Count != 1 || type.IsMimeType("multipart", "*") || type.IsMimeType("message", "*") || !Is(m.Attachments[0], type.MimeType)) return null;
        return (type.Name ?? StoredBodyFields.FileNameOf(m.TransportHeaders)) == m.Attachments[0].FileName ? TryBuild(m.Attachments[0], () => BuildPart(m.Attachments[0], m.Attachments[0].IsInline)) : null;
    }

    // The arrangement of the parts no longer counts when a text was changed. The details of a receipt still do,
    // as long as they say the same as Outlook.
    private static MimeEntity? FromNote(PstMailMessage m)
    {
        if (m.Report is not { IsReceipt: true } about || BodyLayout.TreeOf(m.Layout) is not { } tree) return null;
        foreach (BodyLayout.Raw raw in BodyLayout.Raws(tree))
            try
            {
                MimeEntity part = PartFields.Load(raw.Content);
                if (ReceiptForm.OfPart(part) is { } form && form.What == about.Disposition && form.How == about.How && form.Asked == about.OriginalId) return part;
                part.Dispose();
            }
            catch (FormatException) { }
        return null;
    }

    // Outlook imports a bounce as an ordinary mail with its parts as files. The header fields still say what it was.
    private static string? ReportType(PstMailMessage m)
    {
        string? field = MailComparison.Split(m.TransportHeaders, only: "Content-Type").FirstOrDefault().Value;
        if (field is null || !ContentType.TryParse(field, out ContentType? type) ||
            !type.IsMimeType("multipart", "report") || type.Parameters["report-type"] is not { Length: > 0 } kind) return null;
        return m.Attachments.Any(a => ContentType.TryParse(a.ContentType ?? "", out ContentType? own) && own.IsMimeType("message", kind)) ? kind : null;
    }

    private MimeEntity WithOriginal(PstMailMessage m, out OriginalFormat? original)
    {
        var files = new List<PstAttachment>();
        MimeEntity body = WrapWithAttachments(WithMeeting(BuildBody(m), m), m, files);
        original = null;
        if (m.Rtf is null && m.Bodies is null && !files.Exists(f => f.OpenObject is not null)) return body;
        // Outlook gives the places in the text to the files by their order, so a file less would move the others.
        if (m.LostFiles || files.Count < m.Attachments.Count || m.Key is null)
        {
            _onWarning?.Report("original-format-omitted", m.Key is null ? "The PST has no key of its own, so the original of this mail in Outlook's own format cannot be kept beside the converted one."
                : "A file of this mail could not be exported, so its original in Outlook's own format is not kept beside the converted one. Converting it back to Outlook will use the converted one.");
            return body;
        }
        var kept = new List<OriginalFile>();
        long objects = 0;
        foreach (PstAttachment file in files)
        {
            if (file.Original is not { } one) return body;
            // Without a formatted text there is no place in it either.
            if (m.Rtf is null) one = one with { Position = -1, Icon = null };
            if (file.OpenObject is { } open)
            {
                using Stream source = open();
                if ((objects += source.Length) > MostOriginalBytes)
                {
                    ReportTooLarge();
                    return body;
                }
                using var all = new MemoryStream();
                source.CopyTo(all);
                one = one with { Object = all.ToArray() };
            }
            kept.Add(one);
        }
        original = new OriginalFormat(m.Rtf, m.NativeBody, kept, m.Bodies);
        if (body is Multipart) return body;
        var mixed = new Multipart("mixed") { Boundary = Unset };      // only a group of parts has room after the last
        mixed.Add(body);
        return mixed;
    }

    string? IMimeReconstructor.ValueField(PstMailMessage m, string? key, Func<MimeMessage> written, string end) => ValueField(m, key, written, end);

    /// <summary>What the field for the values that only Outlook has must say. Null when there are none, or when they cannot be written.</summary>
    /// <param name="key">See <see cref="PstMailMessage.Key"/>.</param>
    /// <param name="written">The mail as it is in the file.</param>
    internal string? ValueField(PstMailMessage m, string? key, Func<MimeMessage> written, string end)
    {
        if (m.OutlookValues.Count == 0) return null;
        string? text = null;
        if (key is not null)
        {
            byte[] seal = Reverse.OriginalKey.Of(key.Split(' ')[0]);
            if ((text = OutlookValueField.Of(m.OutlookValues, seal, written(), end)) is not null) OriginalKey = seal;
        }
        if (text is null)
            _onWarning?.Report("outlook-values-omitted", key is null ? "The PST has no key of its own, so the values of a mail that only Outlook has a place for cannot be protected. They were not exported."
                : "The values of a mail that only Outlook has a place for are too large to be kept in the mail. They were not exported.");
        return text;
    }

    private static MimeMessage Written(MimeMessage message)
    {
        var bytes = new MemoryStream();
        message.WriteTo(LineEnds.CrLf, bytes);
        bytes.Position = 0;
        return OutlookValueField.Load(bytes);
    }

    private void ReportTooLarge() =>
        _onWarning?.Report("original-format-omitted", "The original of this mail in Outlook's own format is too large to be kept beside the converted one. Converting it back to Outlook will use the converted one.");
}
