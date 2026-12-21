// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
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
            ushort? keywordsId = PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, "Keywords");
            foreach (PSTFolder child in pst.TopOfPersonalFolders.GetChildFolders())
                foreach (PstMailItem item in EnumerateFolder(child, new List<string>(), keywordsId, onWarning, onSkipped, selected, token))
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
            var result = new List<PstFolderInfo>();
            foreach (PSTFolder child in pst.TopOfPersonalFolders.GetChildFolders())
                CollectFolders(child, new List<string>(), result, onWarning, countMessages, token);
            return result;
        }
        finally { pst.CloseFile(); }
    }

    private static void CollectFolders(
        PSTFolder folder, List<string> parentPath, List<PstFolderInfo> acc, Action<string>? onWarning,
        bool countMessages, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = new List<string>(parentPath) { folder.DisplayName };
        if (folder is MailFolder)
        {
            int? count = null;
            if (countMessages)
            {
                try { count = folder.MessageCount; }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    onWarning?.Invoke($"Cannot count messages in '{FolderPathDisplay.Join(path)}': {ex.Message}");
                }
            }
            acc.Add(new PstFolderInfo(folder.NodeID.Value, path, count));
        }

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

    private static IEnumerable<PstMailItem> EnumerateFolder(
        PSTFolder folder, List<string> parentPath, ushort? keywordsId, Action<string>? onWarning,
        Action<ExportSkip>? onSkipped, IReadOnlySet<uint>? selected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = new List<string>(parentPath) { folder.DisplayName };

        if (folder is MailFolder mf && (selected == null || selected.Contains(folder.NodeID.Value)))
        {
            int count = 0;
            try { count = mf.MessageCount; }
            catch (Exception ex) when (ex is not OutOfMemoryException)       // corrupt contents table: warn + skip
            {
                onWarning?.Invoke(
                    $"could not read message count of '{string.Join(" / ", path)}': {ex.GetType().Name}: {ex.Message}");
                count = 0;
            }
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                PstMailMessage? msg = null;
                try { msg = ReadNote(mf.GetNote(i), mf, keywordsId, onWarning); }
                catch (Exception ex) when (ex is not OutOfMemoryException)   // bad message: structured skip or legacy warn
                {
                    ReportMessageReadFailure(path, i, ex, onWarning, onSkipped);
                }
                if (msg is not null)
                    yield return new PstMailItem(path, msg);                  // yield OUTSIDE the try/catch
            }
        }
        else if (selected == null)
        {
            int nonMailCount = 0;
            try { nonMailCount = folder.MessageCount; }
            catch (Exception ex) when (ex is not OutOfMemoryException)       // corrupt contents table: warn + skip
            {
                onWarning?.Invoke(
                    $"could not read message count of '{string.Join(" / ", path)}': {ex.GetType().Name}: {ex.Message}");
                nonMailCount = 0;
            }
            if (nonMailCount > 0)                                            // non-mail with messages: warn + skip
            {
                onWarning?.Invoke(
                    $"folder '{string.Join(" / ", path)}' has {nonMailCount} message(s) but is not a mail " +
                    "folder (container class differs); skipping its messages.");
            }
        }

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

    private static PstMailMessage ReadNote(Note note, MailFolder folder, ushort? keywordsId, Action<string>? onWarning)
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
                if (!IsMailbox(address))
                    address = Column((PropertyID)0x39FE); // PidTagSmtpAddress
                recipients.Add(new PstRecipient(address ?? string.Empty, Column(PropertyID.PidTagDisplayName), kind));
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
        if (string.IsNullOrEmpty(plain) && html is not { Length: > 0 } &&
            note.PC.GetRecordByPropertyID(PropertyID.PidTagRtfCompressed) is not null)
            onWarning?.Invoke($"Message {note.NodeID.Value} has only an unsupported RTF body. Exported with an empty body.");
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
            InternetCodepage: note.PC.GetInt32Property(PropertyID.PidTagInternetCodepage),
            TransportHeaders: note.PC.GetStringProperty(PropertyID.PidTagTransportMessageHeaders),
            IsRead: (msgFlags & 0x0001) != 0,
            IsReplied: lastVerb is 102 or 103,
            IsForwarded: lastVerb is 104,
            Categories: categories,
            Attachments: attachments)
        {
            FromName = note.PC.GetStringProperty(PropertyID.PidTagSentRepresentingName),
            DeliveryTime = ReadDeliveryTime(note, onWarning),
            MessageCodepage = ReadMessageCodepage(note, folder, onWarning),
            ReplyRecipientEntries = ReadReplyEntries(note, onWarning),
        };
    }

    private static DateTimeOffset? ReadDeliveryTime(Note note, Action<string>? warn)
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

    private static int? ReadMessageCodepage(Note note, MailFolder folder, Action<string>? warn)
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

    private static byte[]? ReadReplyEntries(Note note, Action<string>? warn)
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
