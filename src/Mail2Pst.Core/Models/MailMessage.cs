// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System;
using System.Collections.Generic;

namespace Mail2Pst.Core.Models;

/// <summary>
/// Normalized representation of a single email message, produced by every
/// <see cref="Mail2Pst.Core.Parsing.IMailSourceParser"/> implementation.
/// </summary>
public class MailMessage
{
    public string? Subject { get; set; }
    public MailAddress? From { get; set; }
    /// <summary>Who actually sent the mail, when the Sender header names someone. <c>null</c> means From did.</summary>
    public MailAddress? Sender { get; set; }
    /// <summary>Further authors after the first From address. A PST holds one, so these stay in the stored headers.</summary>
    public List<MailAddress> AdditionalFrom { get; set; } = new();
    public List<MailAddress> To { get; set; } = new();
    public List<MailAddress> Cc { get; set; } = new();
    public List<MailAddress> Bcc { get; set; } = new();
    /// <summary>Addresses from the Reply-To header; empty when the message has none.</summary>
    public List<MailAddress> ReplyTo { get; set; } = new();
    public DateTimeOffset? Date { get; set; }
    /// <summary>
    /// When the message was delivered: the timestamp of the topmost <c>Received</c> header that
    /// carries a readable date. <c>null</c> when there is none (for example a Sent-folder copy).
    /// </summary>
    public DateTimeOffset? ReceivedDate { get; set; }
    public string? TextBody { get; set; }
    public string? HtmlBody { get; set; }
    public List<MailAttachment> Attachments { get; set; } = new();
    public SourceReference Source { get; set; } = new();
    public string? MessageId { get; set; }
    public string? InReplyTo { get; set; }
    public string? References { get; set; }
    /// <summary>
    /// The message's original top-level header block, one header per CRLF-terminated line with its
    /// original folding. Written to <c>PidTagTransportMessageHeaders</c> so Outlook's "Internet
    /// headers" view shows the delivery trail. <c>null</c> when the source has no headers to keep.
    /// </summary>
    public string? TransportHeaders { get; set; }
    internal long MeasuredHeaderChars { get; set; }
    public bool IsRead { get; set; } = true;
    public bool IsReplied { get; set; } = false;
    public bool IsForwarded { get; set; } = false;
    public bool IsFlagged { get; set; } = false;
    /// <summary>An unsent draft. Its Date header says when it was saved, so it has no sent time.</summary>
    public bool IsDraft { get; set; }
    /// <summary>0 none, 1 personal, 2 private, 3 company-confidential (PidTagSensitivity).</summary>
    public int Sensitivity { get; set; }
    public bool ReadReceiptRequested { get; set; }
    public DateTimeOffset? Expires { get; set; }
    /// <summary>How the body parts were arranged (see <see cref="BodyLayout"/>); null for the usual arrangement.</summary>
    public string? Layout { get; set; }
    public string? ThreadTopic { get; set; }
    public byte[]? ThreadIndex { get; set; }
    public bool IsJunk { get; set; } = false;
    public List<string> Categories { get; set; } = new();
    /// <summary>Thunderbird tag keywords from X-Mozilla-Keys. Used as categories only when no
    /// .msf row matched, because the index is authoritative and the header can be stale.</summary>
    public List<string> MozillaKeywords { get; set; } = new();
    internal bool MsfMatched { get; set; }
    public MailImportance Importance { get; set; } = MailImportance.Normal;
}
