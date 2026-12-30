// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
namespace Mail2Pst.Core.Models;

public class MailAttachment
{
    public string FileName { get; set; } = "attachment";
    /// <summary>The mail gave no name. Outlook cannot open a file without one, so this one is ours and goes again on the way back.</summary>
    internal bool NameMadeUp { get; set; }
    /// <summary>It is the whole signed mail. Outlook gives it no name.</summary>
    internal bool IsMail { get; init; }
    public string MimeType { get; set; } = "application/octet-stream";
    public string? ContentId { get; set; }
    public string? ContentLocation { get; set; }
    /// <summary>Character set of a text file, as stated by the mail.</summary>
    public string? Charset { get; set; }
    /// <summary>The HTML body shows this file, so it belongs to the text and not to the list of attachments.</summary>
    public bool IsInline { get; set; }
    /// <summary>When the file was made and changed, in UTC, if the mail says so (RFC 2183).</summary>
    internal DateTime? Created { get; set; }
    internal DateTime? Modified { get; set; }
    public AttachmentContent Content { get; set; } = AttachmentContent.FromBytes([]);
    /// <summary>Where the file is, when the mail has only a link to it. Then there is no content.</summary>
    public string? Link { get; set; }

    /// <summary>The attached mail, when it goes into the PST as a mail and not as a file. <see cref="Content"/> has its bytes.</summary>
    internal MailMessage? Mail { get; private set; }

    internal static MailAttachment Of(MailMessage mail, AttachmentContent content, string? name) => new()
    {
        // Outlook shows the subject of a mail without a name.
        FileName = name ?? (string.IsNullOrWhiteSpace(mail.Subject) ? NoSubject : mail.Subject),
        NameMadeUp = name is null,
        MimeType = "message/rfc822",
        Content = content,
        Mail = mail,
    };
    internal const string NoSubject = "attached-message";

    /// <summary>Makes a file of it after all.</summary>
    internal void MakeFile()
    {
        if (Mail is not { } mail) return;
        foreach (MailAttachment file in mail.OwnedFiles) file.Content.Dispose();
        Mail = null;
        if (NameMadeUp) FileName = Parsing.Mime.MimeMessageMapper.NameFromSubject(mail.Subject);
    }

    /// <summary>What was reported about the link, for when the file is found after all.</summary>
    internal string? LinkWarning { get; init; }
    /// <summary>Hash of the file in the original mail, when it is known. A temporary file can be damaged while it waits,
    /// so it is never read to find out what the file must be.</summary>
    internal byte[]? Sha256 { get => _sha256 ?? Content.Sha256; set => _sha256 = value; }
    private byte[]? _sha256;
}
