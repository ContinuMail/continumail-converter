// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Linq;
using System.Threading;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse;

public sealed record PstFolderInfo(uint Id, IReadOnlyList<string> Path, int? Count);

/// <summary>
/// Streams mail messages from a PST for the reverse (PST→Thunderbird) export — one message alive at a
/// time, so a large PST is never fully materialized. Based on the Integration.Tests PstReader.
/// Failure policy: a non-mail folder with messages, or a per-message read failure, is reported via
/// onWarning and skipped; OutOfMemory/process failures and a fatal open/root-walk failure propagate.
/// </summary>
public static class PstMailReader
{
    /// <summary>Lazy: the PST stays open while iterating. Attachment OpenRead must be called during iteration.</summary>
    public static IEnumerable<PstMailItem> EnumerateMessages(
        string pstPath, Action<string>? onWarning = null, Action<ExportSkip>? onSkipped = null,
        IReadOnlySet<uint>? selected = null, CancellationToken token = default)
    {
        var pst = new PSTFile(pstPath, FileAccess.Read);            // fatal on failure -> propagate
        try
        {
            ValidateStore(pst);
            ushort? keywordsId = PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, "Keywords");
            foreach (var (child, rootName) in TopFolders(pst, onWarning))
                foreach (PstMailItem item in EnumerateFolder(child, new List<string>(), keywordsId, onWarning, onSkipped, selected, token, rootName))
                    yield return item;
        }
        finally { pst.CloseFile(); }
    }

    /// <summary>
    /// The STRUCTURE AUTHORITY for the reverse export: walks the whole tree from TopOfPersonalFolders and
    /// returns every mail folder's path INCLUDING empty ones (which <see cref="EnumerateMessages"/> never
    /// yields). Recurses THROUGH non-mail containers so their mail descendants are returned with their full
    /// path (the container itself is not a mail folder and is not returned; MboxTreePlanner synthesizes it as
    /// a structural parent). Reads no messages and does NOT modify the store. A fatal open/root-walk failure
    /// propagates; a corrupt child-walk is reported via <paramref name="onWarning"/> and that subtree stops.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<string>> EnumerateFolders(string pstPath, Action<string>? onWarning = null)
        => InspectFolders(pstPath, onWarning, countMessages: false).Select(f => f.Path).ToList();

    public static IReadOnlyList<PstFolderInfo> InspectFolders(string pstPath, Action<string>? onWarning = null,
        bool countMessages = true, CancellationToken token = default)
    {
        var pst = new PSTFile(pstPath, FileAccess.Read);          // fatal on failure -> propagate
        try
        {
            ValidateStore(pst);
            var result = new List<PstFolderInfo>();
            foreach (var (child, rootName) in TopFolders(pst, onWarning))
                CollectFolders(child, new List<string>(), result, onWarning, countMessages, token, rootName);
            return result;
        }
        finally { pst.CloseFile(); }
    }

    private static void ValidateStore(PSTFile pst)
    {
        if (pst.Header == null || pst.Header.wVerClient != (int)PSTHeader.ClientVersion.PersonalFolders)
            throw new InvalidDataException("Invalid or unsupported archive. Choose a Unicode Outlook PST (version 23). Legacy ANSI PSTs and OSTs are unsupported.");
    }

    // The IPM root can contain messages as well as folders. Give only those
    // messages a separate name, without adding a level to every existing path.
    private static IEnumerable<(PSTFolder Folder, string? RootName)> TopFolders(PSTFile pst, Action<string>? warn)
    {
        var root = pst.TopOfPersonalFolders;
        var children = root.GetChildFolders();
        if (RowCount(root, warn) > 0)
        {
            string name = "Root Mail";
            int suffix = 2;
            while (children.Any(f => string.Equals(f.DisplayName, name, StringComparison.OrdinalIgnoreCase)))
                name = $"Root Mail ({suffix++})";
            yield return (root, name);
        }
        foreach (var child in children) yield return (child, null);
    }

    private static int? RowCount(PSTFolder folder, Action<string>? warn)
    {
        try { return folder.GetContentsTable()?.RowCount ?? 0; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            warn?.Invoke($"Cannot read contents count for '{folder.DisplayName}' ({ex.GetType().Name}).");
            return null;
        }
    }

    private static bool CanContainMail(PSTFolder folder, string? rootName)
    {
        if (rootName != null || folder is MailFolder) return true;
        var type = folder.PC.GetStringProperty(PropertyID.PidTagContainerClass);
        if (string.IsNullOrWhiteSpace(type)) return RowCount(folder, null) > 0;
        return type.Equals("IPF.Note", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("IPF.Note.", StringComparison.OrdinalIgnoreCase);
    }

    private static void CollectFolders(
        PSTFolder folder, List<string> parentPath, List<PstFolderInfo> acc, Action<string>? onWarning,
        bool countMessages, CancellationToken token, string? rootName = null)
    {
        token.ThrowIfCancellationRequested();
        var path = new List<string>(parentPath) { rootName ?? folder.DisplayName };
        if (CanContainMail(folder, rootName))
        {
            int? count = countMessages ? RowCount(folder, onWarning) : null;
            if (count.HasValue) CheckCachedCount(folder, count.Value, onWarning);
            acc.Add(new PstFolderInfo(folder.NodeID.Value, path, count));
        }
        else if (countMessages && RowCount(folder, onWarning) is int other && other > 0)
            onWarning?.Invoke($"Folder '{FolderPathDisplay.Join(path)}' contains {other} non-mail item(s) excluded from mail export.");
        if (rootName != null) return;

        List<PSTFolder> children;
        try { children = folder.GetChildFolders(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) // corrupt subtree: warn + stop this branch
        {
            onWarning?.Invoke(
                $"could not read subfolders of '{FolderPathDisplay.Join(path)}': {ex.GetType().Name}: {ex.Message}");
            return;
        }
        foreach (PSTFolder c in children)
            CollectFolders(c, path, acc, onWarning, countMessages, token);
    }

    /// <summary>
    /// Reports a per-message read failure. When <paramref name="onSkipped"/> is supplied (the export runner),
    /// records a STRUCTURED skip ONLY — it is NOT also emitted as a warning, so a skip is not double-counted.
    /// When <paramref name="onSkipped"/> is null (legacy 2-arg callers such as ReadAllForTests), the
    /// human-readable warning is emitted instead. Reason carries the exception type name + message.
    /// </summary>
    internal static void ReportMessageReadFailure(
        IReadOnlyList<string> path, int index, Exception ex, Action<string>? onWarning, Action<ExportSkip>? onSkipped)
    {
        string display = string.Join(" / ", path);
        string reason = $"{ex.GetType().Name}: {ex.Message}";
        if (onSkipped is not null)
            onSkipped(new ExportSkip(display, index, reason));
        else
            onWarning?.Invoke($"skipped message {index} in '{display}': {reason}");
    }

    private static bool IsClass(string value, string type) =>
        value.Equals(type, StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith(type + ".", StringComparison.OrdinalIgnoreCase);

    private static bool IsNonMailClass(string value) =>
        IsClass(value, "IPM.Contact") || IsClass(value, "IPM.Appointment") ||
        IsClass(value, "IPM.Task") || IsClass(value, "IPM.DistList") ||
        IsClass(value, "IPM.StickyNote") || IsClass(value, "IPM.Activity");

    // A mail folder keeps everything except known non-mail items. Elsewhere only mail
    // classes are kept: notes, meeting messages, posts and delivery reports.
    internal static bool IsUnsupportedClass(string value, bool mailFolder) =>
        IsNonMailClass(value) || (!mailFolder && !IsClass(value, "IPM.Note") &&
        !IsClass(value, "IPM.Schedule") && !IsClass(value, "IPM.Post") && !IsClass(value, "REPORT"));

    private static void CheckCachedCount(PSTFolder folder, int rows, Action<string>? warn)
    {
        if (warn == null) return;
        int? cached;
        try { cached = folder.PC.GetInt32Property(PropertyID.PidTagContentCount); }
        catch (InvalidPropertyException) { cached = null; }
        if (cached != rows)
            warn($"Folder '{folder.DisplayName}' has a missing or stale message count. Using {rows} contents rows.");
    }

    private static IEnumerable<PstMailItem> EnumerateFolder(
        PSTFolder folder, List<string> parentPath, ushort? keywordsId, Action<string>? onWarning,
        Action<ExportSkip>? onSkipped, IReadOnlySet<uint>? selected, CancellationToken token, string? rootName = null)
    {
        token.ThrowIfCancellationRequested();
        var path = new List<string>(parentPath) { rootName ?? folder.DisplayName };

        bool mail = CanContainMail(folder, rootName);
        if (mail && (selected == null || selected.Contains(folder.NodeID.Value)))
        {
            int count = RowCount(folder, onWarning) ?? 0;
            CheckCachedCount(folder, count, onWarning);
            var mf = folder as MailFolder ?? new MailFolder(folder);
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                PstMailMessage? msg = null;
                try
                {
                    var note = mf.GetNote(i);
                    if (note.MessageClass is { Length: > 0 } cls &&
                        IsUnsupportedClass(cls, folder is MailFolder && rootName == null))
                        throw new InvalidDataException("Unsupported item class in a mixed folder.");
                    msg = ReadNote(note, mf, keywordsId, onWarning);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)   // bad message: structured skip or legacy warn
                {
                    ReportMessageReadFailure(path, i, ex, onWarning, onSkipped);
                }
                if (msg is not null)
                    yield return new PstMailItem(path, msg);                  // yield OUTSIDE the try/catch
            }
        }
        else if (!mail && selected == null && RowCount(folder, onWarning) is int other && other > 0)
            onWarning?.Invoke($"Folder '{FolderPathDisplay.Join(path)}' is not a mail folder. Skipping {other} item(s).");
        if (rootName != null) yield break;

        // NOTE: C# iterators forbid `yield` inside a catch clause, so this must NOT `yield break` in the
        // catch. On a corrupt child-walk we warn and fall through with an empty child list (skips subtree).
        List<PSTFolder> children;
        try { children = folder.GetChildFolders(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)           // corrupt subtree: warn + skip
        {
            onWarning?.Invoke(
                $"could not read subfolders of '{string.Join(" / ", path)}': {ex.GetType().Name}: {ex.Message}");
            children = new List<PSTFolder>();
        }
        foreach (PSTFolder c in children)
            foreach (PstMailItem item in EnumerateFolder(c, path, keywordsId, onWarning, onSkipped, selected, token))
                yield return item;
    }

    // Outlook nests forwarded-as-attachment chains; stop at a depth no real mail reaches.
    private const int MaxEmbeddedDepth = 16;

    private static PstMailMessage ReadNote(MessageObject note, MailFolder folder, ushort? keywordsId, Action<string>? onWarning, int depth = 0)
    {
        var recipients = new List<PstRecipient>();
        for (int i = 0; i < note.RecipientCount; i++)
        {
            var table = note.RecipientsTable!;
            try
            {
                // Meeting flags and tracking status can be absent on individual mail rows.
                string? Column(PropertyID id) => table.ContainsPropertyColumn(id, PropertyTypeName.PtypString)
                    ? table.GetStringProperty(i, id) : null;
                int? raw = table.ContainsPropertyColumn(PropertyID.PidTagRecipientType, PropertyTypeName.PtypInteger32)
                    ? table.GetInt32Property(i, PropertyID.PidTagRecipientType) : null;
                if (MapKind(raw, onWarning) is not { } kind) continue;
                string? address = Column(PropertyID.PidTagEmailAddress);
                string? name = Column(PropertyID.PidTagDisplayName);
                if (!IsMailbox(address))
                {
                    string? smtp = Column((PropertyID)0x39FE); // PidTagSmtpAddress
                    // Outlook drafts can store an unresolved, literal SMTP address only
                    // as the display name. Never override a directory or other identity.
                    if (string.IsNullOrWhiteSpace(address) && string.IsNullOrWhiteSpace(smtp) &&
                        string.IsNullOrWhiteSpace(Column(PropertyID.PidTagAddressType)) && IsMailbox(name))
                    {
                        smtp = name;
                        name = null;
                        onWarning?.Invoke("Used a literal mailbox from an unresolved recipient display name.");
                    }
                    address = smtp;
                }
                recipients.Add(new PstRecipient(address ?? string.Empty, name, kind));
            }
            catch (Exception ex) when (ex is InvalidPropertyException or ArgumentException or IndexOutOfRangeException)
            {
                onWarning?.Invoke($"Omitted unreadable recipient row {i + 1}.");
            }
        }

        var attachments = new List<PstAttachment>();
        for (int i = 0; i < note.AttachmentCount; i++)
        {
            AttachmentObject att = note.GetAttachmentObject(i);
            // A missing property is distinct from a present zero-length binary.
            // Embedded messages and linked attachments have no exportable file payload here.
            var data = att.PC.GetRecordByPropertyID(PropertyID.PidTagAttachData);
            if (data?.wPropType == PropertyTypeName.PtypObject &&
                att.PC.GetInt32Property(PropertyID.PidTagAttachMethod) == (int)AttachMethod.EmbeddedMessage)
            {
                if (ReadEmbedded(note, att, i, folder, keywordsId, onWarning, depth) is { } embedded)
                    attachments.Add(embedded);
                continue;
            }
            if (data?.wPropType != PropertyTypeName.PtypBinary)
            {
                string reason = data is null ? "missing data" : "unsupported attachment format";
                onWarning?.Invoke($"Omitted attachment {i + 1} in '{folder.DisplayName}', message {note.NodeID.Value}: {reason}.");
                continue;
            }
            string? contentId = att.PC.GetStringProperty(PropertyID.PidTagAttachContentId);
            bool hidden = att.PC.GetBooleanProperty(PropertyID.PidTagAttachmentHidden) ?? false;
            const int mhtmlReference = 4;
            bool referenced = ((att.PC.GetInt32Property(PropertyID.PidTagAttachFlags) ?? 0) & mhtmlReference) != 0;
            string name = att.PC.GetStringProperty(PropertyID.PidTagAttachLongFilename)
                          ?? att.PC.GetStringProperty(PropertyID.PidTagAttachFilename)
                          ?? att.PC.GetStringProperty(PropertyID.PidTagDisplayName) ?? string.Empty;
            string? mime = att.PC.GetStringProperty(PropertyID.PidTagAttachMimeTag);
            attachments.Add(new PstAttachment(
                name, mime, contentId,
                IsInline: hidden || referenced,
                OpenRead: () => new MemoryStream(att.PC.GetExternalRecordData(data)),
                Length: null)
            {
                ContentLocation = att.PC.GetStringProperty(PropertyID.PidTagAttachContentLocation),
            });
        }

        byte[]? html = note.PC.GetBytesProperty(PropertyID.PidTagHtml);
        string? plain = note.Body;
        int? htmlCodepage = note.PC.GetInt32Property(PropertyID.PidTagInternetCodepage);
        if (string.IsNullOrEmpty(plain) && html is not { Length: > 0 } &&
            note.PC.GetRecordByPropertyID(PropertyID.PidTagRtfCompressed) is not null)
        {
            RtfBody? rtf = RtfBodyConverter.Convert(note.PC.GetBytesProperty(PropertyID.PidTagRtfCompressed) ?? Array.Empty<byte>(), onWarning);
            if (rtf is null)
                onWarning?.Invoke($"Message {note.NodeID.Value} has an unreadable RTF body. Exported with an empty body.");
            else
            {
                html = Encoding.UTF8.GetBytes(rtf.Html);
                htmlCodepage = 65001;
                plain = rtf.Plain;
                if (!rtf.Encapsulated)
                    onWarning?.Invoke($"Message {note.NodeID.Value} has only an RTF body. Converted it; formatting may differ.");
            }
        }
        DateTimeOffset? date = null;
        DateTime? submit = note.PC.GetDateTimeProperty(PropertyID.PidTagClientSubmitTime);
        if (submit.HasValue)
            date = new DateTimeOffset(DateTime.SpecifyKind(submit.Value, DateTimeKind.Utc));

        int msgFlags = note.PC.GetInt32Property(PropertyID.PidTagMessageFlags) ?? 0;
        int? lastVerb = note.PC.GetInt32Property(PropertyID.PidTagLastVerbExecuted);

        IReadOnlyList<string> categories = Array.Empty<string>();
        if (keywordsId is ushort kid)
        {
            var rec = note.PC.GetRecordByPropertyID((PropertyID)kid);
            if (rec != null)
                categories = PropertyContext.DeserializeMultiString(note.PC.GetExternalRecordData(rec));
        }

        string? from = note.PC.GetStringProperty(PropertyID.PidTagSentRepresentingEmailAddress);
        if (!IsMailbox(from))
        {
            try { from = note.PC.GetStringProperty((PropertyID)0x5D02) ?? from; } // PidTagSentRepresentingSmtpAddress
            catch (InvalidPropertyException) { onWarning?.Invoke("Invalid represented SMTP address property."); }
        }

        string? fromName = note.PC.GetStringProperty(PropertyID.PidTagSentRepresentingName);
        string? sender = null, senderName = null;
        // A delegate is not necessarily the author. Use Sender only as a last
        // resort when neither represented identity nor transport From is present.
        if (string.IsNullOrWhiteSpace(from) && string.IsNullOrWhiteSpace(fromName))
        {
            try
            {
                sender = note.PC.GetStringProperty((PropertyID)0x5D01); // PidTagSenderSmtpAddress
                if (!IsMailbox(sender)) sender = note.PC.GetStringProperty(PropertyID.PidTagSenderEmailAddress);
                senderName = note.PC.GetStringProperty(PropertyID.PidTagSenderName);
            }
            catch (InvalidPropertyException) { onWarning?.Invoke("Invalid sender property."); }
        }

        return new PstMailMessage(
            Subject: note.Subject,
            FromAddress: from,
            Recipients: recipients,
            Date: date,
            MessageId: note.PC.GetStringProperty(PropertyID.PidTagInternetMessageId),
            InReplyTo: note.PC.GetStringProperty(PropertyID.PidTagInReplyToId),
            References: note.PC.GetStringProperty(PropertyID.PidTagInternetReferences),
            PlainBody: plain,
            HtmlBody: html is { Length: > 0 } ? html : null,
            InternetCodepage: htmlCodepage,
            TransportHeaders: note.PC.GetStringProperty(PropertyID.PidTagTransportMessageHeaders),
            IsRead: (msgFlags & 0x0001) != 0,
            IsReplied: lastVerb is 102 or 103,
            IsForwarded: lastVerb is 104,
            Categories: categories,
            Attachments: attachments)
        {
            FromName = fromName,
            FallbackSender = sender,
            FallbackSenderName = senderName,
            DeliveryTime = ReadDeliveryTime(note, onWarning),
            MessageCodepage = ReadMessageCodepage(note, folder, onWarning),
            ReplyRecipientEntries = ReadReplyEntries(note, onWarning),
            MessageClass = note.MessageClass,
        };
    }

    // An attached email is a message object in the attachment's subnodes. Read it like a top-level message.
    private static PstAttachment? ReadEmbedded(MessageObject note, AttachmentObject att, int index, MailFolder folder,
        ushort? keywordsId, Action<string>? onWarning, int depth)
    {
        string where = $"attachment {index + 1} in '{folder.DisplayName}', message {note.NodeID.Value}";
        if (depth >= MaxEmbeddedDepth)
        {
            onWarning?.Invoke($"Omitted {where}: attached emails nested more than {MaxEmbeddedDepth} levels deep.");
            return null;
        }
        PstMailMessage message;
        try
        {
            Subnode node = att.AttachedNode ?? throw new InvalidDataException("missing embedded message node");
            var inner = new MessageObject(new PSTNode(note.File, node.SubnodeID, node.DataTree, node.SubnodeBTree));
            // A recurring meeting's exceptions are hidden parts of the meeting, not attached emails.
            if (((att.PC.GetInt32Property(PropertyID.PidTagAttachmentFlags) ?? 0) & (int)AttachmentFlags.afException) != 0 ||
                string.Equals(inner.MessageClass, ModifiedAppointmentInstance.RecurringAppointmentExceptionMessageClass, StringComparison.OrdinalIgnoreCase))
                return null;
            message = ReadNote(inner, folder, keywordsId, onWarning, depth + 1);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            onWarning?.Invoke($"Omitted {where}: unreadable attached email ({ex.GetType().Name}).");
            return null;
        }
        string name = att.PC.GetStringProperty(PropertyID.PidTagDisplayName)
                      ?? att.PC.GetStringProperty(PropertyID.PidTagAttachLongFilename)
                      ?? message.Subject ?? string.Empty;
        return new PstAttachment(name, "message/rfc822", null, false,
            OpenRead: () => throw new InvalidOperationException("An attached email has no file bytes."), Length: null)
        { EmbeddedMessage = message };
    }

    private static DateTimeOffset? ReadDeliveryTime(MessageObject note, Action<string>? warn)
    {
        try
        {
            // GetDateTimeProperty decodes FILETIME in UTC.
            return note.PC.GetDateTimeProperty(PropertyID.PidTagMessageDeliveryTime);
        }
        catch (Exception ex) when (ex is InvalidPropertyException or ArgumentException or IndexOutOfRangeException)
        {
            warn?.Invoke("Invalid PST delivery time. Ignoring the delivery property.");
            return null;
        }
    }

    private static int? ReadMessageCodepage(MessageObject note, MailFolder folder, Action<string>? warn)
    {
        // PR_MESSAGE_CODEPAGE is separate from the HTML body's Internet code page.
        const PropertyID codepage = (PropertyID)0x3FFD;
        try
        {
            int? page = note.PC.GetInt32Property(codepage);
            return page == 0 ? folder.PC.GetInt32Property(codepage) : page;
        }
        catch (InvalidPropertyException)
        {
            warn?.Invoke("Unexpected message code page property type.");
            return null;
        }
    }

    private static byte[]? ReadReplyEntries(MessageObject note, Action<string>? warn)
    {
        try { return note.PC.GetBytesProperty((PropertyID)0x004F); }
        catch (InvalidPropertyException)
        {
            warn?.Invoke("Unexpected Reply-To property type. Checking transport headers.");
            return null;
        }
    }

    internal static bool IsMailbox(string? address) =>
        address is not null && address.Contains('@') && !address.StartsWith("/o=", StringComparison.OrdinalIgnoreCase) &&
        MimeKit.MailboxAddress.TryParse(address, out var parsed) && parsed.Address == address;

    private static PstRecipientKind? MapKind(int? raw, Action<string>? onWarning)
    {
        // MS-OXOMSG 2.2.3.1: resend flags do not change To/Cc/Bcc visibility.
        const int resendFlags = unchecked((int)0x90000000);
        switch (raw & ~resendFlags)
        {
            case 1: return PstRecipientKind.To;
            case 2: return PstRecipientKind.Cc;
            case 3: return PstRecipientKind.Bcc;
            case 0: return null; // originator
            default:
                onWarning?.Invoke($"Omitted recipient with missing or unsupported recipient type ({raw}).");
                return null;
        }
    }

    /// <summary>TEST ONLY. Materializes all folders/messages (attachment bytes still lazy via OpenRead,
    /// which must be read during the underlying enumeration — so tests that assert attachment payload
    /// should use EnumerateMessages directly, not this helper).</summary>
    public static IReadOnlyList<PstMailFolder> ReadAllForTests(string pstPath, Action<string>? onWarning = null)
    {
        var byKey = new Dictionary<string, (List<string> Path, List<PstMailMessage> Msgs)>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (PstMailItem item in EnumerateMessages(pstPath, onWarning))
        {
            string key = FolderPathKey.Join(item.FolderPath);
            if (!byKey.TryGetValue(key, out var entry))
            {
                entry = (new List<string>(item.FolderPath), new List<PstMailMessage>());
                byKey[key] = entry; order.Add(key);
            }
            entry.Msgs.Add(item.Message);
        }
        var result = new List<PstMailFolder>();
        foreach (string k in order) result.Add(new PstMailFolder(byKey[k].Path, byKey[k].Msgs));
        return result;
    }
}
