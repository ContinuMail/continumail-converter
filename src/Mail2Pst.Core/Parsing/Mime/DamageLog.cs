// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Collections.Generic;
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

    internal void Report(List<string> warnings)
    {
        if (_damaged) warnings.Warn(Code, Text, IssueOrigin.Source);
    }
}
