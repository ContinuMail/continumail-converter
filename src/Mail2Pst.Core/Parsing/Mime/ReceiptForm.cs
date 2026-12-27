// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Reverse;
using MimeKit;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>What Outlook 16 notes about a receipt (RFC 8098) when it reads one itself.</summary>
/// <param name="What">What was done with the mail, such as "displayed".</param>
/// <param name="How">Such as "manual-action/MDN-sent-manually".</param>
/// <param name="Asked">The Message-ID of the mail that asked for it.</param>
internal sealed record ReceiptForm(string MessageClass, string What, string How, string? Asked)
{
    internal const string Read = "REPORT.IPM.Note.IPNRN", NotRead = "REPORT.IPM.Note.IPNNRN";

    /// <summary>
    /// Null for any other mail. Outlook's window for reports shows no files and of the people only one author and To,
    /// so a receipt with more than that is an ordinary mail in Outlook.
    /// </summary>
    internal static (ReceiptForm Form, MimeEntity Part)? Of(MimeMessage mail)
    {
        if (mail.Cc.Count > 0 || mail.Bcc.Count > 0 || mail.From.Mailboxes.Count() > 1 ||
            mail.Sender is { } sender && !(mail.From.FirstOrDefault() is MailboxAddress author && author.Address.Equals(sender.Address, StringComparison.OrdinalIgnoreCase)) ||
            mail.Body is not Multipart { Count: 2 } report || !report.ContentType.IsMimeType("multipart", "report") || !OnlyText(report[0]) ||
            report[1] is not MimePart { Content: { } content } part || !part.ContentType.IsMimeType("message", "disposition-notification") ||
            part.ContentDisposition is not null || part.ContentType.Name is { Length: > 0 }) return null;
        return OfPart(part) is { } form ? (form, part) : null;

        static bool OnlyText(MimeEntity entity) => entity switch
        {
            MultipartAlternative versions => versions.Count > 0 && versions.All(OnlyText),
            TextPart text => (text.IsPlain || text.IsHtml) && !text.IsAttachment && string.IsNullOrEmpty(text.FileName),
            _ => false,
        };
    }

    /// <summary>What the details of a receipt say. Null for any other part.</summary>
    internal static ReceiptForm? OfPart(MimeEntity entity)
    {
        if (entity is not MimePart { Content: { } content } part || !part.ContentType.IsMimeType("message", "disposition-notification")) return null;
        using var bytes = new MemoryStream();
        content.DecodeTo(bytes);
        if (bytes.GetBuffer().AsSpan(0, (int)bytes.Length).Contains((byte)0)) return null;      // Outlook would show its values up to there
        var fields = MailComparison.Split(Encoding.UTF8.GetString(bytes.ToArray()));
        string? Field(string name) => fields.FirstOrDefault(f => f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
        if (Field("Disposition")?.Split(';') is not [var how, var what]) return null;
        (how, what) = (how.Trim(), what.Trim());
        string? type = what.Split('/')[0].Trim().ToLowerInvariant() switch { "displayed" => Read, "deleted" => NotRead, _ => null };
        return type is null || how.Length == 0 ? null : new(type, what, how, Field("Original-Message-ID") is { Length: > 0 } id ? id : null);
    }
}
