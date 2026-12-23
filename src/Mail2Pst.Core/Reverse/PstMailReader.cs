// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Reporting;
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
/// Failure policy: damage costs only the part that is damaged, and is reported via onWarning or onSkipped.
/// Failures that are not damage (a failing disk, out of memory, cancellation; see
/// <see cref="MimeReconstructor.IsDamage"/>) and a fatal open/root-walk failure propagate.
/// </summary>
public static class PstMailReader
{
    // What Outlook writes when the user only clicks the flag. Any other text was typed or chosen.
    private static readonly HashSet<string> DefaultFlagTexts = new(StringComparer.OrdinalIgnoreCase) { "Follow up", "Opfølgning", "Zur Nachverfolgung" };

    /// <summary>IDs that this PST gave to properties known by name. Null when it does not use them.</summary>
    private sealed record NamedProperties(ushort? Keywords, ushort? Forwarded, PropertyID? FlagStart, PropertyID? FlagDue, PropertyID? Reminder, PropertyID? FlagText, ushort? Layout);

    /// <summary>Lazy: the PST stays open while iterating. Attachment OpenRead must be called during iteration.</summary>
    public static IEnumerable<PstMailItem> EnumerateMessages(
        string pstPath, Action<string>? onWarning = null, Action<ExportSkip>? onSkipped = null,
        IReadOnlySet<uint>? selected = null, CancellationToken token = default)
    {
        var pst = new PSTFile(pstPath, FileAccess.Read);            // fatal on failure -> propagate
        try
        {
            ValidateStore(pst);
            var names = new NamedProperties(
                Optional(() => PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, "Keywords"), "the list of category names", onWarning),
                Optional(() => PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, Writing.PstWriter.ForwardedMarker), "the forwarded marker", onWarning),
                Numeric(0x8104, PropertySetGuid.PSETID_Task), Numeric(0x8105, PropertySetGuid.PSETID_Task),
                Numeric(0x8503, PropertySetGuid.PSETID_Common), Numeric(0x8530, PropertySetGuid.PSETID_Common),
                Optional(() => PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, Models.BodyLayout.PropertyName), "the list of body layouts", onWarning));
            PropertyID? Numeric(int id, Guid set) =>
                Optional(() => pst.NameToIDMap.GetIDFromName(new PropertyName((PropertyLongID)id, set)), "the list of named properties", onWarning);
            var walk = new FolderWalk(onWarning);
            var total = new ExportTotal();
            foreach (var (child, rootName) in TopFolders(pst, walk, onWarning))
                foreach (PstMailItem item in EnumerateFolder(child, new List<string>(), names, onWarning, onSkipped, selected, walk, total, token, rootName))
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
            var walk = new FolderWalk(onWarning);
            foreach (var (child, rootName) in TopFolders(pst, walk, onWarning))
                CollectFolders(child, new List<string>(), result, onWarning, countMessages, walk, token, rootName);
            return result;
        }
        finally { pst.CloseFile(); }
    }

    private static void ValidateStore(PSTFile pst)
    {
        if (pst.Header == null || pst.Header.wVerClient != (int)PSTHeader.ClientVersion.PersonalFolders)
            throw new InvalidDataException("Invalid or unsupported archive. Choose a Unicode Outlook PST (version 23). Legacy ANSI PSTs and OSTs are unsupported.").Shown();
    }

    // The IPM root can contain messages as well as folders. Give only those
    // messages a separate name, without adding a level to every existing path.
    private static IEnumerable<(PSTFolder Folder, string? RootName)> TopFolders(PSTFile pst, FolderWalk walk, Action<string>? warn)
    {
        var root = pst.TopOfPersonalFolders;
        var children = walk.Children(root, new List<string>());
        if (RowCount(root, warn) > 0)
        {
            string name = "Root Mail";
            int suffix = 2;
            while (children.Any(f => string.Equals(FolderName(f), name, StringComparison.OrdinalIgnoreCase)))
                name = $"Root Mail ({suffix++})";
            yield return (root, name);
        }
        foreach (var child in children) yield return (child, null);
    }

    // Opens subfolders one at a time, so an unreadable folder does not cost its neighbours. A damaged
    // hierarchy can also list a folder inside itself, which would otherwise never end.
    private sealed class FolderWalk(Action<string>? warn)
    {
        private const int MaxDepth = 256;
        private readonly HashSet<uint> _seen = new();

        public List<PSTFolder> Children(PSTFolder folder, IReadOnlyList<string> path)
        {
            _seen.Add(folder.NodeID.Value);
            string where = path.Count == 0 ? "the top level" : $"'{FolderPathDisplay.Join(path)}'";
            var result = new List<PSTFolder>();
            TableContext? table;
            int rows;
            try
            {
                table = folder.GetHierarchyTable();
                rows = table?.RowCount ?? 0;
            }
            catch (Exception ex) when (path.Count > 0 && MimeReconstructor.IsDamage(ex))
            {
                warn?.ReadFailure(ex, "subfolders-unreadable", $"could not read subfolders of {where}: {ex.GetType().Name}: {ex.Message}");
                return result;
            }
            if (rows > 0 && path.Count >= MaxDepth)
            {
                warn?.Report("folder-depth-limit", $"Skipped the subfolders of {where}: nested more than {MaxDepth} levels deep.");
                return result;
            }
            for (int i = 0; i < rows; i++)
            {
                try
                {
                    var id = new NodeID(table!.GetRowID(i));
                    if (id.nidType != NodeTypeName.NID_TYPE_NORMAL_FOLDER) continue;
                    if (!_seen.Add(id.Value))
                    {
                        warn?.Report("duplicate-folder-skipped", $"Skipped a folder in {where}: the PST lists it more than once.");
                        continue;
                    }
                    result.Add(Open(folder.File, id));
                }
                catch (Exception ex) when (MimeReconstructor.IsDamage(ex))
                {
                    warn?.ReadFailure(ex, "folder-unreadable", $"Skipped unreadable folder {i + 1} in {where} and everything in it ({ex.GetType().Name}).");
                }
            }
            return result;
        }

        private PSTFolder Open(PSTFile file, NodeID id)
        {
            PSTNode node = file.GetNode(id) ?? throw new InvalidDataException("missing folder node");
            // Without its property list the folder itself is unreadable. Its class and name are optional.
            node.PC.GetRecordByPropertyID(PropertyID.PidTagContainerClass);
            PSTFolder folder;
            try { folder = PSTFolder.GetFolder(node); }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex))
            {
                folder = new PSTFolder(node);
                warn?.ReadFailure(ex, "folder-type-unreadable", $"Folder '{FolderName(folder)}' has an unreadable folder type. Its emails are still exported.");
            }
            try { _ = folder.DisplayName; }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { warn?.ReadFailure(ex, "folder-name-unreadable", $"A folder has an unreadable name. Using '{FolderName(folder)}'."); }
            return folder;
        }
    }

    private static string FolderName(PSTFolder folder)
    {
        try { return folder.DisplayName; }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return $"Folder {folder.NodeID.Value}"; }
    }

    private static string? ContainerClass(PSTFolder folder) =>
        Optional(() => folder.PC.GetStringProperty(PropertyID.PidTagContainerClass), "", null);

    private static int? RowCount(PSTFolder folder, Action<string>? warn)
    {
        try { return folder.GetContentsTable()?.RowCount ?? 0; }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex))
        {
            warn?.ReadFailure(ex, "folder-count-unreadable", $"Cannot read contents count for '{FolderName(folder)}' ({ex.GetType().Name}).");
            return null;
        }
    }

    private static bool CanContainMail(PSTFolder folder, string? rootName)
    {
        if (rootName != null || folder is MailFolder) return true;
        var type = ContainerClass(folder);
        if (string.IsNullOrWhiteSpace(type)) return RowCount(folder, null) > 0;
        return IsImapFolder(folder) || type.Equals("IPF.Note", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("IPF.Note.", StringComparison.OrdinalIgnoreCase);
    }

    // Outlook's IMAP accounts can store their mail folders under this class.
    private static bool IsImapFolder(PSTFolder folder) =>
        string.Equals(ContainerClass(folder), "IPF.Imap", StringComparison.OrdinalIgnoreCase);

    private static void CollectFolders(
        PSTFolder folder, List<string> parentPath, List<PstFolderInfo> acc, Action<string>? onWarning,
        bool countMessages, FolderWalk walk, CancellationToken token, string? rootName = null)
    {
        token.ThrowIfCancellationRequested();
        var path = new List<string>(parentPath) { rootName ?? FolderName(folder) };
        onWarning?.Locate(FolderKey(folder), null, FolderPathDisplay.Join(path));
        if (CanContainMail(folder, rootName))
        {
            int? count = countMessages ? RowCount(folder, onWarning) : null;
            if (count.HasValue) CheckCachedCount(folder, count.Value, onWarning);
            acc.Add(new PstFolderInfo(folder.NodeID.Value, path, count));
        }
        else if (countMessages && RowCount(folder, onWarning) is int other && other > 0)
            onWarning?.Report("non-mail-folder-excluded", $"Folder '{FolderPathDisplay.Join(path)}' contains {other} non-mail item(s) excluded from mail export.");
        if (rootName != null) return;

        foreach (PSTFolder c in walk.Children(folder, path))
            CollectFolders(c, path, acc, onWarning, countMessages, walk, token);
    }

    /// <summary>
    /// Reports a per-message read failure. When <paramref name="onSkipped"/> is supplied (the export runner),
    /// records a STRUCTURED skip ONLY — it is NOT also emitted as a warning, so a skip is not double-counted.
    /// When <paramref name="onSkipped"/> is null (legacy 2-arg callers such as ReadAllForTests), the
    /// human-readable warning is emitted instead. Reason carries the exception type name + message.
    /// </summary>
    internal static void ReportMessageReadFailure(
        IReadOnlyList<string> path, int index, Exception ex, Action<string>? onWarning, Action<ExportSkip>? onSkipped,
        string code = "message-unreadable")
    {
        string display = string.Join(" / ", path);
        string reason = $"{ex.GetType().Name}: {ex.Message}";
        if (onSkipped is not null)
            onSkipped.ReadFailure(ex, code, new ExportSkip(display, index, reason));
        else
            onWarning?.ReadFailure(ex, code, $"skipped message {index} in '{display}': {reason}");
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
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { cached = null; }
        // More promised than listed can mean lost messages. Nothing here proves the count is merely old.
        if (cached > rows)
            warn.Report("folder-count-mismatch", $"Folder '{FolderName(folder)}' says it holds {cached} messages but lists {rows}. Some may be missing.");
        else if (cached != rows)
            warn.Report("folder-count-recovered", $"Folder '{FolderName(folder)}' has a missing or stale message count. Using {rows} contents rows.", IssueOrigin.Notice);
    }

    private static string FolderKey(PSTFolder folder) =>
        folder.NodeID.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static IEnumerable<PstMailItem> EnumerateFolder(
        PSTFolder folder, List<string> parentPath, NamedProperties names, Action<string>? onWarning,
        Action<ExportSkip>? onSkipped, IReadOnlySet<uint>? selected, FolderWalk walk, ExportTotal total,
        CancellationToken token, string? rootName = null)
    {
        token.ThrowIfCancellationRequested();
        var path = new List<string>(parentPath) { rootName ?? FolderName(folder) };

        string folderKey = FolderKey(folder);
        onWarning?.Locate(folderKey, null, FolderPathDisplay.Join(path));
        bool mail = CanContainMail(folder, rootName);
        if (mail && (selected == null || selected.Contains(folder.NodeID.Value)))
        {
            int? rows = RowCount(folder, onWarning);
            if (rows.HasValue) CheckCachedCount(folder, rows.Value, onWarning);
            int count = rows ?? 0;
            var mf = folder as MailFolder ?? new MailFolder(folder);
            bool mailFolder = rootName == null && (folder is MailFolder || IsImapFolder(folder));
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                onWarning?.Locate(folderKey, i);
                PstMailMessage? msg = null;
                var budget = new ReadBudget(folder.File.BaseStream.Length, total, onWarning, token);
                try
                {
                    var note = mf.GetNote(i);
                    if (Optional(() => note.MessageClass, "", null) is { Length: > 0 } cls &&
                        IsUnsupportedClass(cls, mailFolder))
                    {
                        ReportMessageReadFailure(path, i, new InvalidDataException("Unsupported item class in a mixed folder."),
                            onWarning, onSkipped, "item-class-unsupported");
                        continue;
                    }
                    msg = ReadNote(note, mf, names, budget.Warnings.Add, budget);
                }
                catch (Exception ex) when (MimeReconstructor.IsDamage(ex))   // bad message: structured skip or legacy warn
                {
                    ReportMessageReadFailure(path, i, ex, onWarning, onSkipped);
                }
                if (msg is not null)
                    yield return new PstMailItem(path, msg);                  // yield OUTSIDE the try/catch
                budget.Warnings.Finish();
            }
        }
        // Also with a selection: the preview offers only mail folders, so the user did not leave these out.
        else if (!mail && RowCount(folder, onWarning) is int other && other > 0)
            onWarning?.Report("non-mail-folder-excluded", $"Folder '{FolderPathDisplay.Join(path)}' is not a mail folder. Skipping {other} item(s).");
        onWarning?.Locate(null, null);
        if (rootName != null) yield break;

        foreach (PSTFolder c in walk.Children(folder, path))
            foreach (PstMailItem item in EnumerateFolder(c, path, names, onWarning, onSkipped, selected, walk, total, token))
                yield return item;
    }

    // Outlook nests forwarded-as-attachment chains; stop at a depth no real mail reaches.
    private const int MaxEmbeddedDepth = 16;

    /// <summary>One attachment too many: the budget has already reported it, once for the message.</summary>
    internal sealed class SharedContentLimitException() : Exception("Limit for shared content reached.");

    /// <summary>Lists at most 1,000 warnings for one message, and then how many more there were.</summary>
    internal sealed class WarningCap(Action<string>? sink)
    {
        private const int Max = 1_000;
        private int _count;

        public Action<string> Add => ExportIssues.Sink<string>(Forward);

        private void Forward(string message, string code, IssueOrigin origin)
        {
            if (++_count <= Max) sink?.Report(code, message, origin);
        }

        public void Finish()
        {
            if (_count > Max) sink?.Report("warnings-suppressed", $"The previous message has {_count - Max} more warnings, not listed.");
            _count = 0;
        }
    }

    private sealed class ExportTotal { public long Bytes; }

    // Several attachments or messages can point at the same stored content, so a tiny crafted PST can
    // describe billions of nested emails. Content stored once adds up to at most the size of the file.
    // Allow for a good deal of real sharing on top of that, per message and for the whole export.
    private sealed class ReadBudget(long fileLength, ExportTotal total, Action<string>? sink, CancellationToken token)
    {
        private const int MaxEmbedded = 10_000;
        private const long InMemory = 4 << 20;
        private readonly long _messageLimit = 4 * fileLength + (64L << 20), _exportLimit = 10 * fileLength + (256L << 20);
        private int _embedded;
        private long _content, _attachmentBytes;
        private bool _limitReported;

        public WarningCap Warnings { get; } = new(sink);
        public CancellationToken Token => token;

        public bool TryEnterEmbedded(string where)
        {
            token.ThrowIfCancellationRequested();
            if (++_embedded <= MaxEmbedded && !ContentExceeded) return true;
            ReportLimit(where);
            return false;
        }

        // Rows cost time and memory even when they hold nothing. False when there are too many.
        public bool TryAddRow(int cost, string where)
        {
            token.ThrowIfCancellationRequested();
            if (ContentExceeded)
            {
                ReportLimit(where);
                return false;
            }
            Add(ref _content, cost);
            return true;
        }

        public string? Add(string? text)
        {
            Add(ref _content, 2L * (text?.Length ?? 0));
            return text;
        }

        public byte[]? Add(byte[]? data)
        {
            Add(ref _content, data?.LongLength ?? 0);
            return data;
        }

        // Small files are read at once. A mail is written only after all of it could be read, so a larger file is
        // read twice: here to find damage, and again while the mail is written.
        public Stream OpenAttachment(Func<Stream> open, string where, ref bool counted)
        {
            token.ThrowIfCancellationRequested();
            if (!counted && AttachmentsExceeded)
            {
                ReportLimit(where);
                throw new SharedContentLimitException();
            }
            Stream data = open();
            if (data is not MemoryStream && (data.Length > InMemory || _attachmentBytes > 8 * InMemory))
            {
                if (!counted) data.CopyTo(Stream.Null);
                data.Position = 0;
            }
            else if (data is not MemoryStream)
            {
                var copy = new byte[data.Length];
                data.ReadExactly(copy);
                if (data.ReadByte() >= 0) throw new InvalidDataException("Invalid data tree length");
                data = new MemoryStream(copy, 0, copy.Length, false, true);
            }
            if (!counted) Add(ref _attachmentBytes, data.Length);
            counted = true;
            return data;
        }

        private void Add(ref long used, long amount)
        {
            used += amount;
            total.Bytes += amount;
        }

        // Once the whole export is over its limit, a message still gets what content stored once can
        // use, so a few crafted messages cost the ordinary ones nothing.
        private bool ContentExceeded => _content > (total.Bytes > _exportLimit ? 4 * fileLength : _messageLimit);
        private bool AttachmentsExceeded => _attachmentBytes > (total.Bytes > _exportLimit ? fileLength : _messageLimit);

        private void ReportLimit(string where)
        {
            if (!_limitReported) sink?.Report("shared-content-limit", $"Omitted {where} and what follows in this message: limit for shared content reached.");
            _limitReported = true;
        }
    }

    // Reads an optional property. One stored with the wrong type or damaged data counts as absent.
    private static T? Optional<T>(Func<T?> read, string what, Action<string>? warn)
    {
        try { return read(); }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex))
        {
            warn?.ReadFailure(ex, "property-unreadable", $"Could not read {what} ({ex.GetType().Name}). Continued without it.");
            return default;
        }
    }

    private static PstMailMessage ReadNote(MessageObject note, MailFolder folder, NamedProperties names, Action<string>? onWarning, ReadBudget budget, int depth = 0)
    {
        // Without its property list the message itself is unreadable. Every later read is optional.
        note.PC.GetRecordByPropertyID(PropertyID.PidTagMessageClass);
        string message = $"message {note.NodeID.Value} in '{FolderName(folder)}'";
        string? Text(PropertyID id, string what) =>
            budget.Add(Optional(() => note.PC.GetStringProperty(id), $"the {what} of {message}", onWarning));
        int? Number(PropertyID id, string what) =>
            Optional(() => note.PC.GetInt32Property(id), $"the {what} of {message}", onWarning);

        var recipients = new List<PstRecipient>();
        int recipientCount = Optional<int?>(() => note.RecipientCount, $"the recipients of {message}", onWarning) ?? 0;
        for (int i = 0; i < recipientCount; i++)
        {
            if (!budget.TryAddRow(256, $"recipient {i + 1} of {message}")) break;
            var table = note.RecipientsTable!;
            try
            {
                // Meeting flags and tracking status can be absent on individual mail rows.
                string? Column(PropertyID id) => table.ContainsPropertyColumn(id, PropertyTypeName.PtypString)
                    ? budget.Add(table.GetStringProperty(i, id)) : null;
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
                        onWarning?.Report("recipient-address-inferred", "Used a literal mailbox from an unresolved recipient display name.");
                    }
                    string? typed = WithType(address, Column(PropertyID.PidTagAddressType));
                    address = string.IsNullOrWhiteSpace(smtp) && IsLocalName(typed) ? typed : smtp;
                }
                recipients.Add(new PstRecipient(address ?? string.Empty, name, kind));
            }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex))
            {
                onWarning?.ReadFailure(ex, "recipient-row-omitted", $"Omitted unreadable recipient row {i + 1}.");
            }
        }

        var attachments = new List<PstAttachment>();
        int attachmentCount = Optional<int?>(() => note.AttachmentCount, $"the attachments of {message}", onWarning) ?? 0;
        for (int i = 0; i < attachmentCount; i++)
        {
            string where = $"attachment {i + 1} in '{FolderName(folder)}', message {note.NodeID.Value}";
            if (!budget.TryAddRow(1024, where)) break;
            try
            {
                if (ReadAttachment(note, i, where, folder, names, onWarning, budget, depth) is { } attachment)
                    attachments.Add(attachment);
            }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex))
            {
                onWarning?.ReadFailure(ex, "attachment-omitted", $"Omitted {where}: unreadable attachment ({ex.GetType().Name}).");
            }
        }

        int? htmlCodepage = Number(PropertyID.PidTagInternetCodepage, "code page");
        byte[]? html = budget.Add(Optional(() =>
        {
            // The same property ID also exists as text (PidTagBodyHtml).
            if (note.PC.GetRecordByPropertyID(PropertyID.PidTagHtml) is not { } record) return null;
            if (record.wPropType != PropertyTypeName.PtypString)
                return note.PC.GetBytesProperty(PropertyID.PidTagHtml) ?? Array.Empty<byte>();
            htmlCodepage = 65001;
            return Encoding.UTF8.GetBytes(note.PC.GetStringProperty(PropertyID.PidTagHtml));
        }, $"the HTML body of {message}", onWarning));
        string? plain = Text(PropertyID.PidTagBody, "text body");
        if (string.IsNullOrWhiteSpace(plain) && html is not { Length: > 0 } &&
            note.PC.GetRecordByPropertyID(PropertyID.PidTagRtfCompressed) is not null)
        {
            byte[] compressed = Optional(() => note.PC.GetBytesProperty(PropertyID.PidTagRtfCompressed),
                $"the RTF body of {message}", onWarning) ?? Array.Empty<byte>();
            budget.Add(compressed);
            RtfBody? rtf = RtfBodyConverter.Convert(compressed, onWarning, budget.Token);
            // The converted text can be many times larger, and stays in memory with the message.
            budget.Add(rtf?.Html);
            budget.Add(rtf?.Plain);
            // A blank plain body next to blank RTF is simply an empty message.
            if (!string.IsNullOrEmpty(plain) && rtf is not null && !RtfBodyConverter.HasContent(rtf)) { }
            else if (rtf is null)
                onWarning?.Report("rtf-body-omitted", $"Message {note.NodeID.Value} has an unreadable RTF body. Exported with an empty body.");
            else
            {
                html = Encoding.UTF8.GetBytes(rtf.Html);
                htmlCodepage = 65001;
                plain = rtf.Plain;
                if (!rtf.Encapsulated)
                    onWarning?.Report("rtf-body-converted", $"Message {note.NodeID.Value} has only an RTF body. Converted it; formatting may differ.");
            }
        }
        DateTimeOffset? date = null;
        DateTime? submit = Optional(() => note.PC.GetDateTimeProperty(PropertyID.PidTagClientSubmitTime), $"the sent date of {message}", onWarning);
        if (submit.HasValue)
            date = new DateTimeOffset(DateTime.SpecifyKind(submit.Value, DateTimeKind.Utc));

        int msgFlags = Number(PropertyID.PidTagMessageFlags, "read status") ?? 0;
        int? lastVerb = Number(PropertyID.PidTagLastVerbExecuted, "reply status");

        IReadOnlyList<string> categories = Array.Empty<string>();
        if (names.Keywords is ushort kid)
        {
            categories = Optional(() => note.PC.GetRecordByPropertyID((PropertyID)kid) is { } rec
                ? PropertyContext.DeserializeMultiString(budget.Add(note.PC.GetExternalRecordData(rec))) : null,
                $"the categories of {message}", onWarning) ?? categories;
        }

        string? from = Text(PropertyID.PidTagSentRepresentingEmailAddress, "sender");
        if (!IsMailbox(from)) from = Text((PropertyID)0x5D02, "sender") ?? WithType(from, Text(PropertyID.PidTagSentRepresentingAddressType, "sender")); // PidTagSentRepresentingSmtpAddress

        string? fromName = Text(PropertyID.PidTagSentRepresentingName, "sender name");
        string? sender = Text((PropertyID)0x5D01, "sender"); // PidTagSenderSmtpAddress
        if (!IsMailbox(sender)) sender = WithType(Text(PropertyID.PidTagSenderEmailAddress, "sender"), Text(PropertyID.PidTagSenderAddressType, "sender"));
        string? senderName = Text(PropertyID.PidTagSenderName, "sender name");
        // A delegate is not necessarily the author. Use Sender only as a last
        // resort when neither represented identity nor transport From is present.
        bool noAuthor = string.IsNullOrWhiteSpace(from) && string.IsNullOrWhiteSpace(fromName);

        // A plain flag is a star. Thunderbird has no place in an mbox file for anything more than that.
        const int flagged = 2, red = 6;
        int flag = Number(PropertyID.PidTagFlagStatus, "follow-up flag") ?? 0;
        if (flag != 0 && (flag != flagged || Has(names.FlagStart) || Has(names.FlagDue) ||
            Optional(() => names.Reminder is { } id ? note.PC.GetBooleanProperty(id) : null, $"the reminder of {message}", onWarning) == true ||
            (names.FlagText is { } text && Text(text, "flag text") is { Length: > 0 } request && !DefaultFlagTexts.Contains(request)) ||
            Number(PropertyID.PidTagFollowupIcon, "flag colour") is not (null or 0 or red)))
            onWarning?.Report("follow-up-omitted", $"The dates, reminder, text, colour or completion of the follow-up flag of {message} was not exported.");
        bool Has(PropertyID? id) => id is { } known && Optional(() => note.PC.GetRecordByPropertyID(known), $"the flag of {message}", onWarning) is not null;

        // Who did not get the mail, or when and where the meeting is, is in properties of their own.
        string? type = Text(PropertyID.PidTagMessageClass, "message class");
        if (type is not null && (IsClass(type, "REPORT") || IsClass(type, "IPM.Schedule")))
            onWarning?.Report("special-item-partial", $"Exported only the title, text, people and attachments of {message}: it is a {(IsClass(type, "REPORT") ? "delivery report" : "meeting message")}.");

        return new PstMailMessage(
            Subject: budget.Add(Optional(() => note.Subject, $"the subject of {message}", onWarning)),
            FromAddress: from,
            Recipients: recipients,
            Date: date,
            MessageId: Text(PropertyID.PidTagInternetMessageId, "Message-ID"),
            InReplyTo: Text(PropertyID.PidTagInReplyToId, "In-Reply-To ID"),
            References: Text(PropertyID.PidTagInternetReferences, "References"),
            PlainBody: plain,
            HtmlBody: html,
            InternetCodepage: htmlCodepage,
            TransportHeaders: Text(PropertyID.PidTagTransportMessageHeaders, "internet headers"),
            IsRead: (msgFlags & 0x0001) != 0,
            IsReplied: lastVerb is 102 or 103,
            IsForwarded: lastVerb is 104 || (lastVerb is 102 or 103 && names.Forwarded is ushort forwarded &&
                (Optional(() => note.PC.GetBooleanProperty((PropertyID)forwarded), $"the forward status of {message}", onWarning) ?? false)),
            Categories: categories,
            Attachments: attachments)
        {
            FromName = fromName,
            FallbackSender = noAuthor ? sender : null,
            FallbackSenderName = noAuthor ? senderName : null,
            SenderAddress = sender,
            SenderName = senderName,
            Importance = Number(PropertyID.PidTagImportance, "importance"),
            Sensitivity = Number(PropertyID.PidTagSensitivity, "sensitivity"),
            IsFlagged = flag == flagged,
            IsDraft = (msgFlags & 0x0008) != 0,
            ReadReceiptRequested = Optional(() => note.PC.GetBooleanProperty(PropertyID.PidTagReadReceiptRequested), $"the receipt request of {message}", onWarning) ?? false,
            Expires = Optional(() => note.PC.GetDateTimeProperty((PropertyID)0x0015), $"the expiry of {message}", onWarning) is { } expires
                ? new DateTimeOffset(DateTime.SpecifyKind(expires, DateTimeKind.Utc)) : null,
            Layout = names.Layout is ushort layout ? Text((PropertyID)layout, "body layout") : null,
            DeliveryTime = ReadDeliveryTime(note, onWarning),
            MessageCodepage = ReadMessageCodepage(note, folder, onWarning),
            ReplyRecipientEntries = ReadReplyEntries(note, onWarning),
            MessageClass = type,
        };
    }

    private static PstAttachment? ReadAttachment(MessageObject note, int index, string where, MailFolder folder,
        NamedProperties names, Action<string>? onWarning, ReadBudget budget, int depth)
    {
        AttachmentObject att = note.GetAttachmentObject(index);
        string? Text(PropertyID id) => budget.Add(Optional(() => att.PC.GetStringProperty(id), $"a property of {where}", onWarning));
        int? Number(PropertyID id) => Optional(() => att.PC.GetInt32Property(id), $"a property of {where}", onWarning);

        // A missing property is distinct from a present zero-length binary.
        // Linked attachments have no exportable file payload here.
        var data = att.PC.GetRecordByPropertyID(PropertyID.PidTagAttachData);
        if (data?.wPropType == PropertyTypeName.PtypObject &&
            Number(PropertyID.PidTagAttachMethod) is null or (int)AttachMethod.EmbeddedMessage)
            return ReadEmbedded(note, att, where, Text, folder, names, onWarning, budget, depth);
        if (data?.wPropType != PropertyTypeName.PtypBinary)
        {
            string reason = data is null ? "missing data" : "unsupported attachment format";
            onWarning?.Report(data is null ? "attachment-data-missing" : "attachment-method-unsupported", $"Omitted {where}: {reason}.");
            return null;
        }
        bool hidden = Optional(() => att.PC.GetBooleanProperty(PropertyID.PidTagAttachmentHidden), $"a property of {where}", onWarning) ?? false;
        const int mhtmlReference = 4;
        bool referenced = ((Number(PropertyID.PidTagAttachFlags) ?? 0) & mhtmlReference) != 0;
        string name = Text(PropertyID.PidTagAttachLongFilename)
                      ?? Text(PropertyID.PidTagAttachFilename)
                      ?? Text(PropertyID.PidTagDisplayName) ?? string.Empty;
        bool counted = false;
        long? size = null;
        using (Stream? opened = Openable()) size = opened?.Length;
        return new PstAttachment(
            name, Text(PropertyID.PidTagAttachMimeTag), Text(PropertyID.PidTagAttachContentId),
            IsInline: hidden || referenced,
            OpenRead: () => budget.OpenAttachment(() => att.PC.OpenExternalRecordData(data), where, ref counted),
            Length: size)
        {
            ContentLocation = Text(PropertyID.PidTagAttachContentLocation),
            Charset = Text(Writing.AttachmentWriter.TextAttachmentCharset),
            Location = where,
        };

        // Damage is reported when the attachment is read.
        Stream? Openable()
        {
            try { return att.PC.OpenExternalRecordData(data); }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return null; }
        }
    }

    // An attached email is a message object in the attachment's subnodes. Read it like a top-level message.
    private static PstAttachment? ReadEmbedded(MessageObject note, AttachmentObject att, string where,
        Func<PropertyID, string?> text, MailFolder folder, NamedProperties names, Action<string>? onWarning, ReadBudget budget, int depth)
    {
        if (depth >= MaxEmbeddedDepth)
        {
            onWarning?.Report("embedded-depth-limit", $"Omitted {where}: attached emails nested more than {MaxEmbeddedDepth} levels deep.");
            return null;
        }
        if (!budget.TryEnterEmbedded(where)) return null;
        PstMailMessage message;
        try
        {
            Subnode node = att.AttachedNode ?? throw new InvalidDataException("missing embedded message node");
            var inner = new MessageObject(new PSTNode(note.File, node.SubnodeID, node.DataTree, node.SubnodeBTree));
            // A recurring meeting's exceptions are hidden parts of the meeting, not attached emails. Trust only
            // their own class: the exception flag alone could hide a real email.
            string? cls = Optional(() => inner.MessageClass, "", null);
            if (string.Equals(cls, ModifiedAppointmentInstance.RecurringAppointmentExceptionMessageClass, StringComparison.OrdinalIgnoreCase))
                return null;
            message = ReadNote(inner, folder, names, onWarning, budget, depth + 1);
            if (!string.IsNullOrEmpty(cls) && IsUnsupportedClass(cls, mailFolder: false))
                onWarning?.Report("embedded-item-partial", $"Exported only the title, text and attachments of {where}: it is an Outlook item ({cls}), not an email.");
        }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex))
        {
            onWarning?.ReadFailure(ex, "embedded-message-omitted", $"Omitted {where}: unreadable attached email ({ex.GetType().Name}).");
            return null;
        }
        string name = text(PropertyID.PidTagDisplayName)
                      ?? text(PropertyID.PidTagAttachLongFilename)
                      ?? message.Subject ?? string.Empty;
        return new PstAttachment(name, "message/rfc822", null, false,
            OpenRead: () => throw new InvalidOperationException("An attached email has no file bytes."), Length: null)
        { EmbeddedMessage = message, Location = where };
    }

    private static DateTimeOffset? ReadDeliveryTime(MessageObject note, Action<string>? warn)
    {
        try
        {
            // GetDateTimeProperty decodes FILETIME in UTC.
            return note.PC.GetDateTimeProperty(PropertyID.PidTagMessageDeliveryTime);
        }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex))
        {
            warn?.ReadFailure(ex, "delivery-time-invalid", "Invalid PST delivery time. Ignoring the delivery property.");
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
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex))
        {
            warn?.Report("message-codepage-invalid", "Unexpected message code page property type.");
            return null;
        }
    }

    private static byte[]? ReadReplyEntries(MessageObject note, Action<string>? warn)
    {
        try { return note.PC.GetBytesProperty((PropertyID)0x004F); }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex))
        {
            warn?.Report("reply-entries-invalid", "Unexpected Reply-To property type. Checking transport headers.");
            return null;
        }
    }

    internal static bool IsMailbox(string? address) =>
        address is not null && address.Contains('@') && !address.StartsWith("/o=", StringComparison.OrdinalIgnoreCase) &&
        MimeKit.MailboxAddress.TryParse(address, out var parsed) && parsed.Address == address;

    // Mail from the system itself, such as MAILER-DAEMON or root, has no domain.
    internal static bool IsAddress(string? address) => IsMailbox(address) || IsLocalName(address);

    internal static bool IsLocalName(string? address) =>
        address is not null && System.Text.RegularExpressions.Regex.IsMatch(address, @"^[A-Za-z0-9!#$%&'*+=?^_`{|}~.-]+\z");

    // Under another address type the same text is a directory name or a fax number. "EX:NAME" is how MAPI writes both together.
    private static string? WithType(string? address, string? type) =>
        IsLocalName(address) && !string.IsNullOrWhiteSpace(type) && !type.Equals("SMTP", StringComparison.OrdinalIgnoreCase)
            ? $"{type}:{address}" : address;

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
                onWarning?.Report("recipient-type-unsupported", $"Omitted recipient with missing or unsupported recipient type ({raw}).");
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
