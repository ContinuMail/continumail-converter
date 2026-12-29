// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using MimeKit;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>Notes that the text or a file of a mail is cut off or broken in the source. Other findings of the MIME
/// parser, such as long lines, take nothing away from the mail and do not count.</summary>
public sealed class DamageLog : IMimeComplianceLogger
{
    internal const string Code = "source-data-damaged";
    internal const string Text = "The text or a file of this message is cut off or broken in the source. What could be read was converted.";

    private bool _damaged;

    void IMimeComplianceLogger.Log(in MimeComplianceIssue issue) => _damaged |= issue.Violation is
        MimeComplianceViolation.MissingMultipartBoundary or
        MimeComplianceViolation.MissingMultipartBoundaryParameter or
        MimeComplianceViolation.InvalidMultipartBoundaryParameter or
        MimeComplianceViolation.IncompleteBase64Quantum or
        MimeComplianceViolation.InvalidBase64Character or
        MimeComplianceViolation.InvalidBase64Padding or
        MimeComplianceViolation.Base64CharactersAfterPadding or
        MimeComplianceViolation.ObsoleteBase64Comment or
        MimeComplianceViolation.InvalidQuotedPrintableEncoding or
        MimeComplianceViolation.InvalidQuotedPrintableSoftBreak or
        MimeComplianceViolation.InvalidUUEncodedContent or
        MimeComplianceViolation.InvalidUUEncodedLineLength or
        MimeComplianceViolation.IncompleteUUEncodedLine or
        MimeComplianceViolation.InvalidUUEncodedLineExtraData or
        MimeComplianceViolation.IncompleteUUEncodedContent;

    /// <summary>For damage that was found before the MIME parser saw the mail.</summary>
    internal void Note() => _damaged = true;

    /// <summary>
    /// A line of text among the fields of a mail or a part, because the empty line before the text is missing. The parser takes it for a
    /// field, so nobody would see it. No name of a field has a space in it or a letter outside ASCII. Some programs write "X-Attachment Id",
    /// and old mailboxes have "From " and ">From " lines. None of 45,000 real mails had another one.
    /// At the top a line with a field after it is only an odd line.
    /// </summary>
    internal static bool HasTextAmongFields(MimeMessage mail) => mail.Headers.LastOrDefault() is { } last && IsText(last) || HasTextAmongFields(mail.Body, false);
    private static bool HasTextAmongFields(MimeEntity? part, bool inside) =>
        inside && part!.Headers.Any(IsText) || part is Multipart group && group.Any(p => HasTextAmongFields(p, true));
    private static bool IsText(Header field) => field.Field.TrimEnd().Any(c => c is <= ' ' or > '~') &&
        !field.Field.StartsWith("X-", StringComparison.OrdinalIgnoreCase) && !field.Field.TrimStart('>').StartsWith("From ", StringComparison.Ordinal);

    /// <summary>A crash leaves zeros where a part of the mailbox was. No text has so many in a row. Files may, so they do not count.</summary>
    internal static bool HasHole(MailMessage mail) => IsHole(mail.TextBody) || IsHole(mail.HtmlBody) || IsHole(mail.TransportHeaders) || mail.AttachedMails.Any(HasHole);
    internal static bool IsHole(string? text) => text is not null && text.AsSpan().IndexOf(Zeros) >= 0;
    private static readonly string Zeros = new('\0', 32);

    internal void Report(List<string> warnings)
    {
        if (_damaged) warnings.Warn(Code, Text, IssueOrigin.Source);
    }
}
