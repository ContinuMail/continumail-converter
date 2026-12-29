// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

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
    /// <summary>Where the "From " line of this mail begins in the mbox file.</summary>
    internal long? MboxOffset { get; set; }
    /// <summary>As many bytes as this mail can have had when Thunderbird wrote it, if nothing of it is gone. Null when not known.</summary>
    internal long? LongestStoredSize { get; set; }
    /// <summary>The index of Thunderbird says that the mail was longer than what the file has of it.</summary>
    internal bool LostItsEnd { get; set; }
    /// <summary>Another mail can be in this one, because the line between them is damaged or not certain.</summary>
    internal bool MayHoldAnother { get; set; }
    /// <summary>The marks of another mail are in the text of this one.</summary>
    internal bool HoldsAnother { get; set; }
    internal IReadOnlyList<string> IdsInside { get; set; } = [];
    /// <summary>The name of the file, in a folder where every mail has one. An index knows the mail by it.</summary>
    internal string? StoreName { get; set; }
    /// <summary>The character set of a name or the subject was a guess, or some of its letters are lost.</summary>
    internal bool HeadersGuessed { get; init; }
    internal bool HeadersLost { get; init; }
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
    /// <summary>What <see cref="IsRead"/> comes from. With <see cref="ReadStateSource.None"/> it is only assumed.</summary>
    public ReadStateSource ReadStateSource { get; set; }
    /// <summary>The mail has Gmail labels, but they do not say for certain whether it was read.</summary>
    internal bool GmailLanguageUnknown { get; set; }
    /// <summary>A Gmail label was a star or a draft, but its language is not known, so it was not used.</summary>
    internal bool GmailStateLost { get; set; }
    /// <summary>One of the categories can be a label that Gmail made itself.</summary>
    internal bool GmailLabelsUnverified { get; set; }
    public bool IsReplied { get; set; } = false;
    public bool IsForwarded { get; set; } = false;
    public bool IsFlagged { get; set; } = false;
    /// <summary>Deleted by the user, but still in the file because the folder was not compacted.</summary>
    public bool IsExpunged { get; set; }
    /// <summary>An unsent draft. Its Date header says when it was saved, so it has no sent time.</summary>
    public bool IsDraft { get; set; }
    /// <summary>0 none, 1 personal, 2 private, 3 company-confidential (PidTagSensitivity).</summary>
    public int Sensitivity { get; set; }
    /// <summary>Null when the mail asks for no receipt, and false when the request was answered or declined.</summary>
    public bool? ReadReceiptRequested { get; set; }
    /// <summary>A draft that asks the servers to say when it is delivered. A mail that was sent does not say it.</summary>
    public bool DeliveryReceiptRequested { get; set; }
    /// <summary>It came through a mail server. Without that it may be the user's own copy of a sent mail.</summary>
    public bool WasReceived { get; set; }
    public DateTimeOffset? Expires { get; set; }
    /// <summary>How the body parts were arranged (see <see cref="BodyLayout"/>); null for the usual arrangement.</summary>
    public string? Layout { get; set; }

    /// <summary>See <see cref="Writing.NullCharacters"/>.</summary>
    internal string? NullCharacters { get; set; }
    /// <summary>The same mail as Outlook had it, when it came from there and was not changed.</summary>
    internal Reverse.StoredFormat? Original { get; set; }
    /// <summary>What Outlook had of this mail and Thunderbird has no place for.</summary>
    internal IReadOnlyList<Writing.MeetingValue> OutlookValues { get; set; } = [];
    /// <summary>Which of the fields with such values they are from. The others prove nothing, and are fields like any other.</summary>
    internal int ValueField { get; set; } = -1;
    /// <summary>What that was sealed with. The mail goes out again with the same seal when it is not changed.</summary>
    internal byte[]? OriginalKey { get; set; }
    /// <summary>The mail byte for byte, for the way back. Null when it is not kept or was changed on the way.</summary>
    internal Parsing.Mime.KeptSource? Kept { get; set; }
    /// <summary>So much of it goes into the PST, estimated when the mail is only measured.</summary>
    internal long KeptSize { get; set; }
    /// <summary>Only when the mail is measured: how much more the attached mails take than as files, and the bytes of all files that are no mails.</summary>
    internal long AttachedSize { get; set; }
    internal long FileBytes { get; set; }
    /// <summary>How Outlook keeps the mail when it is signed or encrypted as a whole. Then the files are in it.</summary>
    internal Parsing.Mime.ProtectedForm? Protected { get; set; }
    /// <summary>Set for a mail that says that another one was read, or deleted unread.</summary>
    internal Parsing.Mime.ReceiptForm? Receipt { get; init; }
    internal Parsing.Mime.MeetingForm? Meeting { get; set; }
    /// <summary>What Outlook takes the mail for.</summary>
    /// <summary>
    /// What stands in the place of In-Reply-To. Outlook itself puts the mail that asked for a receipt there, but not when
    /// the receipt has that field too, even one that is no ID.
    /// </summary>
    internal string? Answered => InReplyTo ?? (Receipt?.Asked is null || Reverse.StoredHeaders.Parse(TransportHeaders ?? "", out _).Exists(h => h.Id == MimeKit.HeaderId.InReplyTo) ? null : Receipt.Asked);
    /// <summary>The mail that asked for a receipt, when that place is taken.</summary>
    internal string? AskedApart => InReplyTo is not null || Answered is null ? Receipt?.Asked : null;
    internal string MessageClass => Protected?.MessageClass ?? Receipt?.MessageClass ?? Meeting?.MessageClass ?? "IPM.Note";
    /// <summary>Every file that holds storage of its own, also those of attached mails.</summary>
    internal IEnumerable<MailAttachment> OwnedFiles
    {
        get
        {
            var files = Attachments.Concat(Attachments.SelectMany(a => a.Mail?.OwnedFiles ?? []));
            return Protected is { } whole ? files.Append(whole.File) : files;
        }
    }
    /// <summary>The attached mails that go into the PST as mails.</summary>
    internal IEnumerable<MailMessage> AttachedMails => StoredFiles.Select(f => f.File.Mail).OfType<MailMessage>();
    /// <summary>So much is added by it.</summary>
    internal long OriginalSize { get; set; }
    /// <summary>The files as they go into the PST.</summary>
    internal IEnumerable<(MailAttachment File, Reverse.OriginalFile? Original)> StoredFiles =>
        Protected is { } whole ? [(whole.File, null)] :
        Original?.Files.Select(f => (f.File, (Reverse.OriginalFile?)f.Original)) ?? Attachments.Select(a => (a, (Reverse.OriginalFile?)null));
    public string? ThreadTopic { get; set; }
    public byte[]? ThreadIndex { get; set; }
    public bool IsJunk { get; set; } = false;
    public List<string> Categories { get; set; } = new();

    /// <summary>The follow-up flag of Outlook, when more than the star is known of it.</summary>
    internal Reverse.FollowUpFlag? FollowUp { get; set; }

    /// <summary>The Thunderbird tags among <see cref="Categories"/>, each with its key. The colour belongs to the key.</summary>
    internal List<(string Name, string Key)> TagKeys { get; set; } = [];

    /// <summary>What the PST must note about them, where their names are not enough.</summary>
    internal IReadOnlyList<OutlookCategories.TagIdentity> Tags { get; set; } = [];

    internal void TakeTagKeys(IReadOnlyList<string> keywords, Msf.IMsfTagResolver resolver) =>
        TagKeys = keywords.Distinct().SelectMany(key => resolver.Resolve([key]).Select(name => (name, key))).ToList();
    /// <summary>Thunderbird tag keywords from X-Mozilla-Keys. Used as categories only when no
    /// .msf row matched, because the index is authoritative and the header can be stale.</summary>
    public List<string> MozillaKeywords { get; set; } = new();
    internal bool MsfMatched { get; set; }
    /// <summary>The mail comes from another folder. This row of its own folder lists it, and has its state.</summary>
    internal Msf.MsfMessage? ListedBy { get; set; }
    internal Msf.TagDoubt TagDoubt { get; set; }
    internal bool KeywordLeftOut { get; set; }
    public MailImportance Importance { get; set; } = MailImportance.Normal;
    /// <summary>What Thunderbird reads in the fields of the mail, as in X-Priority: 1 highest to 5 lowest. Null when they say none.</summary>
    internal int? PriorityField { get; init; }
    /// <summary>What Outlook would show for the fields of the mail.</summary>
    internal MailImportance ImportanceField { get; init; } = MailImportance.Normal;
    /// <summary>What Thunderbird itself takes for the priority. It reads neither Importance nor X-MSMail-Priority. Null when that is not certain.</summary>
    internal MailImportance? ShownImportance { get; set; } = MailImportance.Normal;
    /// <summary>The mail is in the file, but Thunderbird does not show it.</summary>
    internal bool NotShown { get; set; }
    /// <summary>The priority that the mail got in Thunderbird, as in X-Priority. Null when its fields say the same. Outlook has three levels, not five.</summary>
    internal int? Priority { get; private set; }

    /// <param name="level">1 highest to 5 lowest, as in X-Priority.</param>
    internal void TakePriority(int level)
    {
        Importance = level < 3 ? MailImportance.High : level > 3 ? MailImportance.Low : MailImportance.Normal;
        ShownImportance = Importance;
        Priority = level != (PriorityField ?? 3) || Importance != ImportanceField ? level : null;
    }
}

public enum ReadStateSource { None, Header, Gmail, Index }
