// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
namespace Mail2Pst.Core.Models;

public class MailAttachment
{
    public string FileName { get; set; } = "attachment";
    public string MimeType { get; set; } = "application/octet-stream";
    public string? ContentId { get; set; }
    public string? ContentLocation { get; set; }
    /// <summary>Character set of a text file, as stated by the mail.</summary>
    public string? Charset { get; set; }
    /// <summary>The HTML body shows this file, so it belongs to the text and not to the list of attachments.</summary>
    public bool IsInline { get; set; }
    public AttachmentContent Content { get; set; } = AttachmentContent.FromBytes([]);
    /// <summary>Hash of the file in the original mail, when it is known.</summary>
    internal byte[]? Sha256 { get; set; }
}
