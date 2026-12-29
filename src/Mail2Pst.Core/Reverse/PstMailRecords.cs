// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;

namespace Mail2Pst.Core.Reverse;

public enum PstRecipientKind { To, Cc, Bcc }

/// <summary>One resolved recipient: address (+ optional display name) and To/Cc/Bcc kind.</summary>
public sealed record PstRecipient(string Address, string? DisplayName, PstRecipientKind Kind)
{
    /// <summary>Why the address is missing, if it is.</summary>
    internal AddressGap Gap { get; init; }
    /// <summary>Outlook marks who called the meeting (0x5FFD).</summary>
    internal bool IsOrganizer { get; init; }
    /// <summary>What this guest answered before (PidTagRecipientTrackStatus): 2 tentative, 3 accepted, 4 declined.</summary>
    internal int Answered { get; init; }
}

/// <summary>
/// One attachment. <see cref="OpenRead"/> is deferred. It MUST be invoked, and its stream read, while the
/// source PST is still open (i.e. during enumeration of the owning message): a large file is read from
/// the PST block by block. <see cref="Length"/> is null when the PST does not state it.
/// </summary>
public sealed record PstAttachment(
    string FileName, string? ContentType, string? ContentId, bool IsInline,
    Func<Stream> OpenRead, long? Length)
{
    /// <summary>Content-Location (PidTagAttachContentLocation); null when absent.</summary>
    public string? ContentLocation { get; init; }
    public string? Charset { get; init; }
    /// <summary>When the file was made and changed, in UTC. Outlook 16 notes it for a file that the user attached.</summary>
    internal DateTime? Created { get; init; }
    internal DateTime? Modified { get; init; }
    /// <summary>The mail that the PST was made from had no name for this file.</summary>
    internal bool NameMadeUp { get; init; }
    /// <summary>Where the attachment is in the PST, for warnings; null when unknown.</summary>
    internal string? Location { get; init; }
    /// <summary>The address of a file that lies elsewhere. Then the PST has no bytes of it.</summary>
    public string? Link { get; init; }
    /// <summary>The link as it stands in the PST.</summary>
    internal string? LinkPath { get; init; }
    /// <summary>Its number among the files that stand in the text; null for one that does not.</summary>
    internal int? Position { get; init; }
    /// <summary>What Outlook draws there.</summary>
    internal FileInText? InText { get; init; }
    /// <summary>What the exported mail keeps of it for the way back; null when the PST holds nothing more.</summary>
    internal OriginalFile? Original { get; init; }
    /// <summary>Opens the object that the file was taken from.</summary>
    internal Func<Stream>? OpenObject { get; init; }
    /// <summary>The PST has the name of an attached mail as a file name, so nothing needs to be added to it.</summary>
    internal bool NameAsWritten { get; init; }
    /// <summary>The file name of an attached mail, without what Outlook or the import shows when there is none.</summary>
    internal string? GivenName { get; init; }
    /// <summary>An attached email (attach method 5). When set, there are no file bytes to open.</summary>
    public PstMailMessage? EmbeddedMessage { get; init; }
}

/// <summary>What Outlook draws at the place of a file in a formatted text.</summary>
/// <param name="Name">The name below the icon; null when there is none.</param>
/// <param name="Drawing">The icon, or without <paramref name="IsIcon"/> what the object itself looks like.</param>
/// <param name="PictureSize">In twips, when the file is a picture that is shown itself.</param>
/// <param name="Complete">False when the drawing has more than this.</param>
internal sealed record FileInText(string? Name, IconDrawing? Drawing, (int Width, int Height)? PictureSize = null, bool Complete = true, bool IsIcon = true)
{
    /// <summary>Of the picture.</summary>
    public string? ContentId { get; init; }
}

/// <summary>Full payload of one mail message (all fields materialized except attachment bytes).</summary>
public sealed record PstMailMessage(
    string? Subject,
    string? FromAddress,
    IReadOnlyList<PstRecipient> Recipients,
    DateTimeOffset? Date,
    string? MessageId,
    string? InReplyTo,
    string? References,
    string? PlainBody,
    byte[]? HtmlBody,
    int? InternetCodepage,
    string? TransportHeaders,
    bool IsRead,
    bool IsReplied,
    bool IsForwarded,
    IReadOnlyList<string> Categories,
    IReadOnlyList<PstAttachment> Attachments)
{
    /// <summary>People who are neither To, Cc nor Bcc, with the number that the PST has for it. Their <see cref="PstRecipient.Kind"/> says nothing.</summary>
    internal IReadOnlyList<(PstRecipient Who, int? Type)> OtherRecipients { get; init; } = [];
    internal string? FallbackSender { get; init; }
    internal string? FallbackSenderName { get; init; }
    /// <summary>Sender display name (PidTagSentRepresentingName); null when absent. Paired with FromAddress.</summary>
    public string? FromName { get; init; }
    public DateTimeOffset? DeliveryTime { get; init; }
    public int? MessageCodepage { get; init; }
    public byte[]? ReplyRecipientEntries { get; init; }
    /// <summary>It is proven that the stored header fields have everybody to answer, and Outlook only the first of them.</summary>
    internal bool ReplyIsShortened { get; init; }
    /// <summary>The names beside <see cref="ReplyRecipientEntries"/>, separated by semicolons.</summary>
    internal string? ReplyRecipientNames { get; init; }
    /// <summary>See <see cref="Writing.NullCharacters"/>.</summary>
    internal Func<PSTFileFormat.PropertyID, string, string>? Restore { get; init; }
    /// <summary>Finds the internet address for a name in the Exchange directory.</summary>
    internal Func<string, (string? Address, AddressGap Gap)>? FindAddress { get; init; }
    /// <summary>Why the address of the author or the sender is missing, if it is.</summary>
    internal AddressGap FromGap { get; init; }
    internal AddressGap SenderGap { get; init; }
    /// <summary>Who actually sent the message (PidTagSender*). Differs from From when sent on behalf of someone.</summary>
    public string? SenderAddress { get; init; }
    public string? SenderName { get; init; }
    /// <summary>PidTagImportance: 0 low, 1 normal, 2 high; null when absent.</summary>
    public int? Importance { get; init; }
    /// <summary>PidTagSensitivity: 0 none, 1 personal, 2 private, 3 company-confidential; null when absent.</summary>
    public int? Sensitivity { get; init; }
    /// <summary>Marked with a follow-up flag, which Thunderbird shows as a star.</summary>
    public bool IsFlagged { get; init; }
    /// <summary>What the flag holds beyond the star. Null when there is nothing more.</summary>
    internal FollowUpFlag? FollowUp { get; init; }
    /// <summary>MSGFLAG_UNSENT: a draft.</summary>
    public bool IsDraft { get; init; }
    internal bool WroteDraft { get; init; }
    /// <summary>The import did not know it either, and nobody has read the mail in Outlook since.</summary>
    internal bool ReadStateUnknown { get; init; }
    /// <summary>The priority that the mail had in Thunderbird, as in X-Priority.</summary>
    internal int? Priority { get; init; }
    /// <summary>The tags of Thunderbird that the categories were, where the names do not say it.</summary>
    internal IReadOnlyList<OutlookCategories.TagIdentity> Tags { get; init; } = [];
    /// <summary>False when Outlook notes that nothing is asked, or no longer. Null when the PST does not say.</summary>
    public bool? ReadReceiptRequested { get; init; }
    public bool? DeliveryReceiptRequested { get; init; }
    /// <summary>The arrangement of the body parts that the conversion to PST recorded.</summary>
    public string? Layout { get; init; }
    /// <summary>Names this mail in this PST and no other; null when the PST has no key of its own.</summary>
    internal string? Key { get; init; }
    /// <summary>PidTagRtfCompressed, when the HTML was made from it or it differs from the text that is exported.</summary>
    internal byte[]? Rtf { get; init; }
    /// <summary>The other texts of a mail whose texts differ.</summary>
    internal StoredBodies? Bodies { get; init; }
    /// <summary>What only Outlook has a place for.</summary>
    internal IReadOnlyList<Writing.MeetingValue> OutlookValues { get; init; } = [];
    /// <summary>A file of the mail could not be read, so it is not among the attachments.</summary>
    internal bool LostFiles { get; init; }
    internal int? NativeBody { get; init; }
    public DateTimeOffset? Expires { get; init; }
    /// <summary>PidTagConversationTopic of a mail about a meeting, see <see cref="StoredHeaders.IsSubject"/>.</summary>
    internal string? Topic { get; init; }
    internal bool TopicIsFresh { get; init; }
    /// <summary>PidTagConversationTopic of any mail, see <see cref="StoredHeaders.AsSent"/>. Hardly any mail needs it.</summary>
    internal Func<string?>? ConversationTopic { get; init; }
    /// <summary>The stored From field names several authors and still belongs to this mail.</summary>
    internal bool AuthorsProven { get; init; }
    /// <summary>Set when Outlook has the mail as a delivery report or a receipt.</summary>
    internal DeliveryReport? Report { get; init; }
    /// <summary>Set when Outlook has a meeting whose calendar text must be made.</summary>
    internal MeetingCalendar? Meeting { get; init; }
    /// <summary>The mail as it was before it was converted to the PST, and the stored files that belong in it.</summary>
    internal Parsing.Mime.KeptSource? Kept { get; init; }
    internal Func<int, Stream?>? KeptFile { get; init; }
    /// <summary>See <see cref="OriginalKey.Property"/>.</summary>
    internal byte[]? SealedWith { get; init; }
    /// <summary>It is attached to another mail.</summary>
    internal bool IsAttached { get; init; }
    /// <summary>The bytes that the mail had before it was converted. Null without them, and when it or something in it was changed.</summary>
    internal System.IO.Stream? OpenOriginal() => OpenOriginal(out _);
    /// <param name="unreadable">A file or a table that belongs to it is damaged. That is no edit.</param>
    internal System.IO.Stream? OpenOriginal(out bool unreadable)
    {
        unreadable = SealIsUnreadable;
        try { return Kept is { } kept && !KeptIsOld && KeptFile is { } file ? KeptMail.Open(kept, file) : null; }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { unreadable = true; return null; }
    }
    /// <summary>What the mail would have to be compared with cannot be read, so nobody knows whether it was changed.</summary>
    internal bool SealIsUnreadable { get; init; }
    /// <summary>Whether its original, or that of a mail in it, is there but cannot be read.</summary>
    internal Func<bool> KeptIsDamaged { get; init; } = () => false;
    /// <summary>The mail was changed in Outlook since.</summary>
    internal bool KeptIsOld { get; init; }
    /// <summary>PidTagMessageClass; null when absent.</summary>
    public string? MessageClass { get; init; }
}

/// <summary>One streamed item: which folder it came from, and the message.</summary>
public sealed record PstMailItem(IReadOnlyList<string> FolderPath, PstMailMessage Message, uint FolderId = 0);

/// <summary>A mail folder grouping (test-only convenience; the production path streams items).</summary>
public sealed record PstMailFolder(IReadOnlyList<string> Path, IReadOnlyList<PstMailMessage> Messages)
{
    public string DisplayPath => string.Join(" / ", Path);
}
