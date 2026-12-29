// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reporting;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse;

public static partial class PstMailReader
{
    private static PstAttachment? ReadAttachment(MessageObject note, int index, string where, MailFolder folder,
        NamedProperties names, Action<string>? onWarning, ReadBudget budget, int depth)
    {
        AttachmentObject att = note.GetAttachmentObject(index);
        att.PC.DecodeString8 = note.PC.DecodeString8;
        att.PC.Restore = Writing.NullCharacters.OfFiles(note.PC.Restore);
        string? Text(PropertyID id) => budget.Add(Optional(() => att.PC.GetStringProperty(id), $"a property of {where}", onWarning));
        int? Number(PropertyID id) => Optional(() => att.PC.GetInt32Property(id), $"a property of {where}", onWarning);

        // A missing property is distinct from a present zero-length binary.
        var data = att.PC.GetRecordByPropertyID(PropertyID.PidTagAttachData);
        string name = FirstText(Text(PropertyID.PidTagAttachLongFilename), Text(PropertyID.PidTagAttachFilename), Text(PropertyID.PidTagDisplayName));
        bool madeUp = name.Length > 0 && names.MadeUpName is { } marker && Text((PropertyID)marker) == name;
        bool counted = false;
        int? position = Number(PropertyID.PidTagRenderingPosition) is >= 0 and var place ? place : null;
        bool hidden = Optional(() => att.PC.GetBooleanProperty(PropertyID.PidTagAttachmentHidden), $"a property of {where}", onWarning) ?? false;
        FileInText? Drawn(string shown) => position is null ? null : InText(shown, budget.Add(Optional(() => att.PC.GetBytesProperty(PropertyID.PidTagAttachRendering), $"a property of {where}", onWarning)), hidden);
        OriginalFile Kept(string kind) => new(kind, index, Text(PropertyID.PidTagDisplayName), position ?? -1, hidden,
            Optional(() => att.PC.GetBytesProperty(PropertyID.PidTagAttachRendering), $"a property of {where}", onWarning), Text(PropertyID.PidTagAttachContentId));
        if (data?.wPropType == PropertyTypeName.PtypObject &&
            Number(PropertyID.PidTagAttachMethod) is null or (int)AttachMethod.EmbeddedMessage)
        {
            string shown = FirstText(Text(PropertyID.PidTagAttachLongFilename), Text(PropertyID.PidTagAttachFilename), Text(PropertyID.PidTagDisplayName));
            return ReadEmbedded(note, att, where, Text, folder, names, onWarning, budget, depth) is { } mail ? mail with { Position = position, InText = Drawn(shown), Original = Kept(OriginalFile.Mail) } : null;
        }
        // Without content the address is all there is. Outlook 16 hides the other kinds of link, so the import writes an ordinary file without content.
        int? method = Number(PropertyID.PidTagAttachMethod);
        string path = method is 1 && data is null || method is 2 or 3 or 4 or 7 ? FirstText(Text(PropertyID.PidTagAttachLongPathname), Text(PropertyID.PidTagAttachPathname)) : "";
        if ((data is null || data.wPropType == PropertyTypeName.PtypBinary && Openable() is { Length: 0 }) && LinkTo(path) is { } link)
        {
            if (link.StartsWith("http", StringComparison.Ordinal))
                onWarning?.Report("attachment-link-not-openable", $"{where} is a web link. Thunderbird shows its name and address, but opens web links only in feeds.", Reporting.IssueOrigin.Destination);
            else if (link.StartsWith("file://///", StringComparison.Ordinal))
                onWarning?.Report("attachment-link-not-openable", $"{where} is a link to a file on a server. Thunderbird opens it after the name of the server was added to the setting mail.allowed_attachment_hostnames.", Reporting.IssueOrigin.Destination);
            return new PstAttachment(name, Text(PropertyID.PidTagAttachMimeTag), Text(PropertyID.PidTagAttachContentId), InTheText(), () => new MemoryStream(), 0)
            { Created = Date(PropertyID.PidTagCreationTime), Modified = Date(PropertyID.PidTagLastModificationTime), NameMadeUp = madeUp, Link = link, LinkPath = path, Charset = Text(Writing.AttachmentWriter.TextAttachmentCharset), ContentLocation = Text(PropertyID.PidTagAttachContentLocation), Location = where, Position = position, InText = Drawn(name), Original = Kept(OriginalFile.File) };
        }
        if (data?.wPropType == PropertyTypeName.PtypObject && Optional(() => att.AttachedNode, $"a property of {where}", onWarning) is { DataTree: { } tree } &&
            OleObject.Read(tree.OpenRead, att.PC.DecodeString8, budget.Token, budget.Drawings)?.Named(name) is { } held)
        {
            if (held.Type == OleObject.WholeType)
                onWarning?.Report("object-not-openable", $"Kept {where} whole: an embedded object of a kind that Thunderbird has no program for.");
            if (held.IsWorkbook)
                onWarning?.Report("workbook-window-hidden", $"{where} is a workbook from the text of the mail. Excel can open it without showing its window. View > Unhide shows it.");
            return new PstAttachment(held.Name, held.Type, Text(PropertyID.PidTagAttachContentId), false, () => budget.OpenAttachment(held.Open, where, ref counted), held.Length)
            { ContentLocation = Text(PropertyID.PidTagAttachContentLocation), Location = where, Position = position, OpenObject = depth == 0 ? tree.OpenRead : null,
                Original = Kept(OriginalFile.Embedded),
                InText = held.InText.PictureSize is null ? held.InText : held.InText with { ContentId = PictureId(Text(PropertyID.PidTagAttachContentId), index) } };
        }
        if (data?.wPropType != PropertyTypeName.PtypBinary)
        {
            string reason = data is null ? "missing data" : "an embedded object that is damaged";
            onWarning?.Report(data is null ? "attachment-data-missing" : "attachment-method-unsupported", $"Omitted {where}: {reason}.");
            return null;
        }
        if (method is 2 or 4 or 7 && LinkTo(path) is not null)
            onWarning?.Report("attachment-link-omitted", $"{where} has a file and the address of the place where it is kept. Only the file was exported.");
        long? size = null;
        using (Stream? opened = Openable()) size = opened?.Length;
        return new PstAttachment(
            name, Text(PropertyID.PidTagAttachMimeTag), Text(PropertyID.PidTagAttachContentId),
            IsInline: InTheText(),
            OpenRead: () => budget.OpenAttachment(() => att.PC.OpenExternalRecordData(data), where, ref counted),
            Length: size)
        {
            ContentLocation = Text(PropertyID.PidTagAttachContentLocation),
            NameMadeUp = madeUp,
            Charset = Text(Writing.AttachmentWriter.TextAttachmentCharset),
            Location = where,
            Position = position,
            InText = Drawn(name),
            Original = Kept(OriginalFile.File),
            Created = Date(PropertyID.PidTagCreationTime), Modified = Date(PropertyID.PidTagLastModificationTime),
        };

        DateTime? Date(PropertyID id) => Optional(() => att.PC.GetDateTimeProperty(id), $"a date of {where}", onWarning);

        bool InTheText()
        {
            const int mhtmlReference = 4;
            return hidden || ((Number(PropertyID.PidTagAttachFlags) ?? 0) & mhtmlReference) != 0;
        }

        // Damage is reported when the attachment is read.
        Stream? Openable()
        {
            try { return att.PC.OpenExternalRecordData(data); }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return null; }
        }
    }

    internal static FileInText InText(string name, byte[]? drawing, bool hidden)
    {
        IconDrawing? icon = IconDrawing.Read(drawing, named: false);
        return new(name.Length > 0 ? name : null, icon, Complete: icon is not null && !hidden);
    }

    /// <summary>The Content-ID by which the text calls a picture that Outlook draws there.</summary>
    internal static string PictureId(string? own, int index) => own is { Length: > 0 } ? own : $"object{index + 1}{Models.BodyLayout.GeneratedId}";

    internal static string FirstText(params string?[] texts) => texts.FirstOrDefault(t => !string.IsNullOrEmpty(t)) ?? string.Empty;

    /// <summary>The address under which Thunderbird opens a file elsewhere; null when the path leads nowhere by itself.</summary>
    internal static string? LinkTo(string path)
    {
        // A path on a disk is no address: every sign in it is part of a name.
        bool server = path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal), disk = path.Length > 2 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/';
        if (server || disk)
        {
            string[] names = path.Replace('/', '\\').TrimStart('\\').Split('\\');
            if (server && (names.Length < 3 || Uri.CheckHostName(WebFolder().Replace(names[0], "")) == UriHostNameType.Unknown)) return null;
            // Thunderbird leaves out a server that stands in the usual place of a file address.
            return (server ? "file://///" : "file:///") + Uri.EscapeDataString(names[0]).Replace("%3A", ":") + "/" + string.Join('/', names.Skip(1).Select(Uri.EscapeDataString));
        }
        if (!Uri.TryCreate(path, UriKind.Absolute, out Uri? uri)) return null;
        // As a browser and Thunderbird write them. Another spelling can be another address.
        if (WrittenAddress().IsMatch(path)) return path;
        if (uri.IsFile) return System.Text.Ascii.IsValid(uri.Host) ? uri.IsUnc ? "file:///" + uri.AbsoluteUri["file:".Length..] : uri.AbsoluteUri : null;
        return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps
            ? new UriBuilder(uri) { Host = uri.IdnHost }.Uri.GetComponents(UriComponents.AbsoluteUri, UriFormat.UriEscaped) : null;
    }

    // Windows writes a folder on a web server as \\server@SSL\DavWWWRoot or \\server@8080\DavWWWRoot.
    [System.Text.RegularExpressions.GeneratedRegex(@"(?<=[^@])(@SSL)?(@[0-9]{1,5})?\z", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex WebFolder();

    [System.Text.RegularExpressions.GeneratedRegex(@"^(https?://[!-~]+|file:///(//)?[!-.0-~][!-~]*)\z")]
    private static partial System.Text.RegularExpressions.Regex WrittenAddress();

    /// <summary>
    /// The file name of an attached email. Without one Outlook stores what it shows, the subject and the size, such as
    /// "Original offer (377 bytes)". Neither belongs to the mail. Mail programs show the subject themselves.
    /// </summary>
    /// <param name="ours">
    /// The import made it. Then a name from the source is a file name, and what Outlook shows is only the subject that the mail had then.
    /// </param>
    internal static string EmbeddedName(string? shown, string? longName, string? shortName, string? subject, bool ours)
    {
        if (ours) return FirstText(longName, shortName);
        if (string.IsNullOrEmpty(shown)) return FirstText(longName, shortName);
        string bare = shown == subject ? shown : ShownSize().Replace(shown, "");
        if (bare.Length == shown.Length) return shown;
        return FirstText(longName, shortName, bare == subject ? null : bare);
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\s\(\d+([.,]\d+)?\s?(bytes?|[KMG]?B)\)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex ShownSize();

    /// <summary>A mail or another item attached to an appointment or a task. Of another item only the title, the text and the files, with a warning.</summary>
    internal static PstAttachment? ReadAttachedMail(MessageObject item, int index, PSTFolder folder, Lazy<DirectoryAddresses> directory, Action<string> onWarning, CancellationToken token)
    {
        if (item.GetAttachmentObject(index).OpenMailNode() is not { } inner) return null;
        StoredText.Prepare(inner, folder);
        NamedProperties names = NamesOf(item.File, directory, onWarning);
        var budget = new ReadBudget(item.File.BaseStream.Length, new ExportTotal(), onWarning, token);
        return ReadAttachment(item, index, "a mail", folder as MailFolder ?? new MailFolder(folder), names, onWarning, budget, 0) is { EmbeddedMessage: not null } mail ? mail : null;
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
            StoredText.Prepare(inner, folder);
            string? cls = Optional(() => inner.MessageClass, "", null);
            if (string.Equals(cls, ModifiedAppointmentInstance.RecurringAppointmentExceptionMessageClass, StringComparison.OrdinalIgnoreCase))
                return null;
            if (Items.AttachedItem.Of(inner, folder, names.Directory, check: false, out _, budget.Token) is { } item)
            {
                foreach (var (said, code, origin, count) in item.Issues) onWarning?.Report(code, $"{where}: {said}", origin, count);
                string shown = EmbeddedName(text(PropertyID.PidTagDisplayName), text(PropertyID.PidTagAttachLongFilename), text(PropertyID.PidTagAttachFilename), inner.Subject, ours: false);
                return new PstAttachment((shown.Length > 0 ? shown : "item") + item.Ending, item.Type, null, false, () => new MemoryStream(item.File, writable: false), item.File.Length)
                { Charset = "utf-8", Location = where };
            }
            message = ReadNote(inner, folder, names, onWarning, budget, depth + 1);
            if (!string.IsNullOrEmpty(cls) && IsUnsupportedClass(cls, mailFolder: false))
                onWarning?.Report("embedded-item-partial", $"Exported only the title, text and attachments of {where}: it is an Outlook item ({cls}), not an email.");
        }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex))
        {
            onWarning?.ReadFailure(ex, "embedded-message-omitted", $"Omitted {where}: unreadable attached email ({ex.GetType().Name}).");
            return null;
        }
        bool ours = message.Kept is not null || message.ReadStateUnknown;
        string name = EmbeddedName(text(PropertyID.PidTagDisplayName), text(PropertyID.PidTagAttachLongFilename), text(PropertyID.PidTagAttachFilename), message.Subject, ours);
        bool nameless = ours && name.Length == 0;
        string file = FirstText(text(PropertyID.PidTagAttachLongFilename), text(PropertyID.PidTagAttachFilename));
        bool madeUp = names.MadeUpName is { } marker && text((PropertyID)marker) == file;
        return new PstAttachment(name, "message/rfc822", text(PropertyID.PidTagAttachContentId), false,
            OpenRead: () => throw new InvalidOperationException("An attached email has no file bytes."), Length: null)
        { EmbeddedMessage = message, NameMadeUp = nameless || madeUp && file == name, GivenName = madeUp ? null : file, NameAsWritten = name.Length > 0 && text(PropertyID.PidTagAttachLongFilename) == name, ContentLocation = text(PropertyID.PidTagAttachContentLocation), Location = where };
    }
}
