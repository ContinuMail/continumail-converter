// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing.Mime;
using MimeKit;
using MimeKit.Tnef;
using MimeKit.Utils;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse;

internal sealed partial class MailComparison
{
    // ---- parts -----------------------------------------------------------------------------------------

    private sealed record Piece(string Kind, string Text, string Name = "");
    private sealed record Leaf(MimeEntity Part, byte[]? Hash)
    {
        internal bool Used { get; set; }
        internal bool Marked => Part.ContentDisposition?.FileName is { Length: > 0 } || Part.ContentType.Name is { Length: > 0 } ||
            Same(Part.ContentDisposition?.Disposition, ContentDisposition.Attachment) || Part is not TextPart;
    }

    private static IEnumerable<MimeEntity> Leaves(MimeEntity? entity) => entity switch
    {
        null => [],
        Multipart { Count: 0, Preamble.Length: > 0 } undivided => [undivided],   // no usable boundary: all its text
        Multipart group => group.SelectMany(Leaves),
        _ => [entity],
    };

    private static bool SameText(BodyLayout.Raw noted, TextPart made)
    {
        using var source = new MemoryStream(Encoding.Latin1.GetBytes(noted.Content));
        return MimeEntity.Load(source) is TextPart was && was.Text.ReplaceLineEndings("\n").TrimEnd('\n') == made.Text.ReplaceLineEndings("\n").TrimEnd('\n');
    }

    private void Parts()
    {
        string? layout = Text((int)BodyLayout.Property);
        // The same for a receipt that says something else by now.
        if (_receipt && !_fromNote && BodyLayout.HasRaw(BodyLayout.TreeOf(layout)))
        {
            layout = null;
            Lost(MboxReadback.Changed, "stored-value-unverified");
        }
        // The calendar text in the note is out of date when the meeting was changed.
        if (_meeting && Read(() => (bool?)Writing.MeetingWriter.Fits(message)) != true)
        {
            layout = null;
            _calendar = Meeting();
        }
        // The note no longer fits the text of the mail, so the calendar text was made anew.
        else if (_meeting && CalendarText() is { } made && !BodyLayout.Raws(BodyLayout.TreeOf(layout)).Any(r => SameText(r, made)))
        {
            layout = null;
            _calendar = Meeting();
        }
        else if (_meeting && Read(() => MeetingCalendar.Read(message)) is not { Exact: true } && (CalendarText()?.Text.Contains("X-CONTINUMAIL-", StringComparison.Ordinal) != false || Read(() => (bool?)Writing.MeetingWriter.Unchanged(message)) != true))
        {
            string method = CalendarText()?.ContentType.Parameters["method"]?.ToUpperInvariant() ?? "";
            if (CalendarText()?.Text.Contains("X-CONTINUMAIL-SEAL:", StringComparison.Ordinal) == true && HasTheRest(LinesOf(CalendarText()!), method)) Lost(MboxReadback.Changed, "meeting-values-kept", "special-item-partial");
            else Lost(MboxReadback.Changed, "special-item-partial");
        }
        // A bounce that Outlook imported itself: the stored field still says what the mail was.
        if (!_report && layout is null && !(Proven && mime.Body?.Headers.FirstOrDefault(h => h.Id == HeaderId.ContentType) is { } type && RawValue(type) == Stored("Content-Type")) && ContentType.TryParse(Stored("Content-Type") ?? "", out ContentType? was) && was.IsMimeType("multipart", "report") && was.Parameters["report-type"] is { Length: > 0 } about &&
            Leaves(mime.Body).Any(p => p.ContentType.IsMimeType("message", about)) != (mime.Body is Multipart now && now.ContentType.IsMimeType("multipart", "report") && Same(now.ContentType.Parameters["report-type"], about)))
            Differs(MboxReadback.Changed);
        List<Leaf> leaves = Leaves(mime.Body).Where(p => p != _calendar).Select(p => new Leaf(p, p is MimePart part && (layout is not null || p is not TextPart text || new Leaf(text, null).Marked) ? Hash(part) : null)).ToList();
        var checks = new List<Action<Dictionary<int, BodyLayout.File>>>();
        _exact = Exact(layout, leaves);
        var identities = Files(leaves, layout is not null, checks);
        Bodies(leaves.Where(l => !l.Used).Select(l => l.Part), layout, identities, checks);
    }

    // The files in the signed or encrypted parts that are in the mbox file with every byte. Null without such a part.
    private HashSet<int>? _exact;
    private HashSet<int>? Exact(string? layout, List<Leaf> leaves)
    {
        List<BodyLayout.Exact> copies = BodyLayout.Exacts(BodyLayout.TreeOf(layout)).ToList();
        if (copies.Count == 0) return null;
        ILookup<string, Multipart> written = ProtectedMail.Groups(mime.Body).ToLookup(g => Convert.ToHexString(LinesOf(g)));
        var used = new HashSet<Multipart>(ReferenceEqualityComparer.Instance);
        HashSet<int>? files = null;
        int count = Read(() => (int?)message.AttachmentCount) ?? 0;
        foreach (BodyLayout.Exact copy in copies)
        {
            if ((long)copy.First + copy.Count > count) continue;   // the user removed one of its files
            using var lines = new LineHash(skipHeaders: false);
            if (!Read(() => (bool?)ProtectedMail.Expand(copy, Content, lines)) ?? true) continue;
            if (written[Convert.ToHexString(lines.Finish())].FirstOrDefault(g => !used.Contains(g)) is not { } group) continue;
            used.Add(group);
            var inside = Leaves(group).ToHashSet<MimeEntity>(ReferenceEqualityComparer.Instance);
            leaves.RemoveAll(l => inside.Contains(l.Part));
            // A file that is not in it has to be somewhere else in the mail.
            (files ??= []).UnionWith(ProtectedMail.FilesIn(group, Enumerable.Range(copy.First, Math.Clamp(copy.Count, 0, Math.Max(0, count - copy.First)))
                .Select(i => (i, Read(() => { using Stream s = Content(i); return HashLines(s); })))));
        }
        return files;

        Stream Content(int index)
        {
            AttachmentObject file = message.GetAttachmentObject(index);
            PropertyContext pc = file.PC;
            if (pc.GetInt32Property(PropertyID.PidTagAttachMethod) == (int)AttachMethod.EmbeddedMessage) return KeptMail.Open(file.OpenMessage()) ?? Stream.Null;
            return pc.OpenExternalRecordData(pc.GetRecordByPropertyID(PropertyID.PidTagAttachData));
        }
    }

    private byte[] Hash(MimePart part)
    {
        using var hash = SHA256.Create();
        using (var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write)) part.Content?.DecodeTo(stream, token);
        return hash.Hash!;
    }

    // The files that stand in a formatted text.
    private readonly List<(int Position, FileInText Shown)> _inText = [];

    // Check metadata exceptions only after validating the layout against all the PST files.
    private List<string> Files(List<Leaf> leaves, bool arranged, List<Action<Dictionary<int, BodyLayout.File>>> checks)
    {
        var fileNames = new List<string>();
        int lastInline = -1, lastOther = -1;
        for (int i = 0, count = Read(() => (int?)message.AttachmentCount) ?? 0; i < count; i++)
        {
            int index = i;
            if (Read(() => message.GetAttachmentObject(index)?.PC) is not { } pc)
            {
                Lost(MboxReadback.Omitted, "attachment-", "shared-content-limit", "property-unreadable");
                continue;
            }
            pc.DecodeString8 = _pc.DecodeString8;
            pc.Restore = Writing.NullCharacters.OfFiles(_pc.Restore);
            string? Part(int property) => Read(() => pc.GetStringProperty((PropertyID)property));
            var data = Read(() => pc.GetRecordByPropertyID(PropertyID.PidTagAttachData));
            string name = PstMailReader.FirstText(Part(0x3707), Part(0x3704), Part(0x3001));
            // A name that the import made up is not in the mail, unless the user changed it.
            string given = names.MadeUpName is { } marker && Part(marker) == name ? "" : name;
            int? method = Read(() => pc.GetInt32Property(PropertyID.PidTagAttachMethod));
            int? place = Read(() => pc.GetInt32Property(PropertyID.PidTagRenderingPosition));
            void InText(FileInText shown) { if (place >= 0) _inText.Add((place.Value, shown)); }
            FileInText Drawn() => PstMailReader.InText(name, Read(() => pc.GetBytesProperty(PropertyID.PidTagAttachRendering)), Read(() => pc.GetBooleanProperty(PropertyID.PidTagAttachmentHidden)) == true);
            if (data?.wPropType == PropertyTypeName.PtypObject && method is null or 5)
            {
                string file = PstMailReader.FirstText(Part(0x3707), Part(0x3704));
                if (names.MadeUpName is { } made && Part(made) == file) file = "";
                string visible = file;
                if (_exact?.Contains(index) != true && AttachedMail(index, leaves, arranged) is var (title, ours, part))
                {
                    visible = PstMailReader.EmbeddedName(Part(0x3001), Part(0x3707), Part(0x3704), title, ours);
                    string wanted = ours ? file : visible, has = part.ContentDisposition?.FileName ?? part.ContentType.Name ?? "";
                    // Without a file name Outlook shows the subject, which the mail has already.
                    bool none = has.Length == 0 && file.Length == 0 && visible == title;
                    if (!none && Bare(has) != Bare(wanted)) Differs(MboxReadback.Changed);
                }
                fileNames.Add(arranged ? BodyLayout.MailIdentity(file, Part(0x3712)) : visible);
                InText(Drawn());
                continue;
            }
            if (_exact?.Contains(index) == true)
            {
                string address = PstMailReader.FirstText(Part(0x370D), Part(0x3708));
                bool hidden = Read(() => pc.GetBooleanProperty(PropertyID.PidTagAttachmentHidden)) == true || ((Read(() => pc.GetInt32Property(PropertyID.PidTagAttachFlags)) ?? 0) & 4) != 0;
                byte[]? content = data is null ? BodyLayout.LinkHash(address) : Read(() => HashOf(pc, data));
                fileNames.Add(BodyLayout.FileIdentity(name, Part(0x370E), Part(0x3712), Part(0x3713), Part(0x371B), hidden, content ?? []));
                continue;
            }
            bool empty = data is null || data.wPropType == PropertyTypeName.PtypBinary && Read(() => { using Stream s = pc.OpenExternalRecordData(data); return (long?)s.Length; }) == 0;
            if ((method is 2 or 3 or 4 or 7 && empty || method is 1 && data is null) && leaves.FirstOrDefault(l => !l.Used && l.Part.Headers[MimeMessageMapper.LinkField] is not null) is { } link)
            {
                link.Used = true;
                Dates(pc, link.Part);
                string path = PstMailReader.FirstText(Part(0x370D), Part(0x3708));
                // The address must lead back to the same place. A path on a disk is compared letter by letter.
                string to = MimeMessageMapper.LinkOf(link.Part) ?? "";
                bool same = to == path || (to.StartsWith("file:", StringComparison.Ordinal) && !path.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                    ? Same(Uri.UnescapeDataString(to[5..].TrimStart('/')).Replace('/', '\\'), path.Replace('/', '\\').TrimStart('\\'))
                    : Uri.TryCreate(to, UriKind.Absolute, out Uri? there) && Uri.TryCreate(path, UriKind.Absolute, out Uri? from) &&
                      Same(there.IdnHost, from.IdnHost) && there.Port == from.Port && there.PathAndQuery == from.PathAndQuery && there.Fragment == from.Fragment && there.UserInfo == from.UserInfo);
                if (!same) Differs(MboxReadback.Changed);
                void Named(BodyLayout.File? file) { if ((MailInventory.NameOf(link.Part) ?? "") != (file is { Unnamed: true } ? "" : given)) Differs(MboxReadback.Changed); }
                if (arranged) checks.Add(files => Named(files.GetValueOrDefault(index))); else Named(null);
                bool inside = Read(() => pc.GetBooleanProperty(PropertyID.PidTagAttachmentHidden)) == true || ((Read(() => pc.GetInt32Property(PropertyID.PidTagAttachFlags)) ?? 0) & 4) != 0;
                fileNames.Add(arranged ? BodyLayout.FileIdentity(name, Part(0x370E), Part(0x3712), Part(0x3713), Part(0x371B), inside, BodyLayout.LinkHash(path)) : name);
                InText(Drawn());
                continue;
            }
            if (data?.wPropType == PropertyTypeName.PtypObject && Object(index, pc)?.Named(name) is { } held)
            {
                InText(held.InText.PictureSize is null ? held.InText : held.InText with { ContentId = PstMailReader.PictureId(Part(0x3712), index) });
                fileNames.Add(held.Name);
                byte[]? content = Read(() => { using Stream s = held.Open(); return SHA256.HashData(s); });
                Leaf? file = leaves.FirstOrDefault(l => !l.Used && l.Marked && l.Hash is not null && l.Hash.AsSpan().SequenceEqual(content) && ((l.Part as MimePart)?.FileName ?? "") == held.Name);
                if (file is null) Lost(MboxReadback.Omitted, "attachment-", "shared-content-limit"); else file.Used = true;
                if (Read(() => { using Stream s = message.GetAttachmentObject(index).AttachedNode.DataTree.OpenRead(); return SHA256.HashData(s); }) is { } whole) _objects.Add(whole);
                continue;
            }
            if (data?.wPropType != PropertyTypeName.PtypBinary) { Lost(MboxReadback.Omitted, "attachment-"); continue; }
            fileNames.Add(name);
            InText(Drawn());
            string? type = Part(0x370E);
            if (Read(() => HashOf(pc, data)) is not { } hash) continue;
            if (arranged)
            {
                bool inline = Read(() => pc.GetBooleanProperty(PropertyID.PidTagAttachmentHidden)) == true ||
                    ((Read(() => pc.GetInt32Property(PropertyID.PidTagAttachFlags)) ?? 0) & 4) != 0;
                fileNames[^1] = BodyLayout.FileIdentity(name, type, Part(0x3712), Part(0x3713), Part(0x371B), inline, hash);
            }
            bool mail = ContentType.TryParse(type ?? "", out ContentType? stated) && (stated.IsMimeType("message", "rfc822") || stated.IsMimeType("text", "rfc822-headers"));
            // Several files may be the same. The one with the right name is the one that is meant.
            Leaf? found = leaves.FirstOrDefault(l => !l.Used && l.Marked && l.Part is MimePart p && l.Hash.AsSpan().SequenceEqual(hash) && (p.FileName ?? "") == given) ??
                leaves.FirstOrDefault(l => !l.Used && l.Marked && l.Hash is not null && l.Hash.AsSpan().SequenceEqual(hash)) ??
                leaves.FirstOrDefault(l => !l.Used && l.Hash is not null && l.Hash.AsSpan().SequenceEqual(hash));
            if (found is null && mail)
            {
                byte[]? lines = Read(() => { using Stream s = pc.OpenExternalRecordData(data); return HashLines(s); });
                // Another one that says the same can be one that the mail does not show as a file.
                found = leaves.Where(l => !l.Used && l.Part is MessagePart).OrderBy(l => (MailInventory.NameOf(l.Part) ?? "") == given ? 0 : l.Marked ? 1 : 2)
                    .FirstOrDefault(l => LinesOfFile((MessagePart)l.Part).AsSpan().SequenceEqual(lines));
                if (found is not null) { found.Used = true; Dates(pc, found.Part); continue; }
            }
            if (found is null && arranged && stated?.IsMimeType("text", "x-moz-deleted") == true)
            {
                // Thunderbird's note in place of a deleted file goes back as text, so its line breaks may differ.
                byte[]? lines = Read(() => { using Stream s = pc.OpenExternalRecordData(data); return HashLines(s); });
                found = leaves.FirstOrDefault(l => !l.Used && l.Part is MimePart { Content: { } note } p && p.ContentType.IsMimeType("text", "x-moz-deleted") && (string.IsNullOrEmpty(p.FileName) || p.FileName == name) && LinesOf(note).AsSpan().SequenceEqual(lines));
            }
            if (found is null && stated?.IsMimeType("message", "*") == true)
            {
                // The details of a report are text in a mail, so only their lines count.
                byte[]? lines = Read(() => { using Stream s = pc.OpenExternalRecordData(data); return HashLines(s); });
                found = leaves.Where(l => !l.Used && l.Part is MimePart { Content: not null } p && p.ContentType.IsMimeType("message", stated.MediaSubtype))
                    .OrderBy(l => ((l.Part as MimePart)!.FileName ?? "") == given ? 0 : 1).FirstOrDefault(l => LinesOf(((MimePart)l.Part).Content!).AsSpan().SequenceEqual(lines));
            }
            if (found is null && arranged)
            {
                // A piece of a split mail, or a link to a file elsewhere: the file is the part itself.
                byte[]? lines = Read(() => { using Stream s = pc.OpenExternalRecordData(data); return HashLines(s); });
                found = leaves.FirstOrDefault(l => !l.Used && MimeMessageMapper.IsWholeFile(l.Part) && LinesOf(l.Part).AsSpan().SequenceEqual(lines));
                if (found is not null) { found.Used = true; continue; }
            }
            if (found is null)
            {
                // A file of the same name is the same file with other bytes.
                found = leaves.FirstOrDefault(l => !l.Used && l.Marked && l.Part is MimePart p && p.FileName == name && name.Length > 0);
                if (found is null) { Lost(MboxReadback.Omitted, "attachment-", "shared-content-limit"); continue; }
                found.Used = true;
                Differs(MboxReadback.Changed);
                continue;
            }
            found.Used = true;
            Dates(pc, found.Part);
            if (mail) continue;   // an incomplete mail kept as a file, which has its own warning
            if (arranged) checks.Add(files => Describe(pc, (MimePart)found.Part, given, stated, files.GetValueOrDefault(index)));
            else Describe(pc, (MimePart)found.Part, given, stated, null);
            if (arranged) continue;
            int at = leaves.IndexOf(found);
            bool shown = Same(found.Part.ContentDisposition?.Disposition, ContentDisposition.Inline);
            if (at < (shown ? lastInline : lastOther)) Differs(MboxReadback.Changed);
            if (shown) lastInline = at; else lastOther = at;
        }
        return fileNames;
    }

    // As with formatted text, only the same reading as in the export can say what the object holds.
    private OleObject? Object(int index, PropertyContext pc) =>
        Read(() => message.GetAttachmentObject(index).AttachedNode) is { DataTree: { } tree } ? OleObject.Read(tree.OpenRead, pc.DecodeString8, token, _looks) : null;

    // A mail has no parts of a second.
    private void Dates(PropertyContext pc, MimeEntity part)
    {
        foreach (var (id, kind) in new[] { (PropertyID.PidTagCreationTime, MimeMessageMapper.CreationDate), (PropertyID.PidTagLastModificationTime, MimeMessageMapper.ModificationDate) })
            if (Read(() => pc.GetDateTimeProperty(id)) is { } own && MimeMessageMapper.FileDate(part, kind)?.Ticks != own.Ticks - own.Ticks % TimeSpan.TicksPerSecond) Differs(MboxReadback.Changed);
    }

    private void Describe(PropertyContext pc, MimePart part, string name, ContentType? type, BodyLayout.File? file)
    {
        string? Part(int property) => Read(() => pc.GetStringProperty((PropertyID)property));
        string? id = Part(0x3712), place = Part(0x3713), charset = Part(0x371B);
        bool madeUp = file is { Generated: true } && BodyLayout.IsGenerated(id);
        bool hidden = Read(() => pc.GetBooleanProperty(PropertyID.PidTagAttachmentHidden)) == true || ((Read(() => pc.GetInt32Property(PropertyID.PidTagAttachFlags)) ?? 0) & 4) != 0;
        // The arrangement says when a mail had no name for a file. The one in the PST was made up.
        if ((part.FileName ?? "") != (file is { Unnamed: true } ? "" : name)) Differs(MboxReadback.Changed);
        if (type is not null && !type.IsMimeType(part.ContentType.MediaType, part.ContentType.MediaSubtype)) Differs(MboxReadback.Changed);
        if (!string.IsNullOrWhiteSpace(charset) && type?.IsMimeType("text", "*") == true && !Same(part.ContentType.Charset, type.Charset ?? charset)) Differs(MboxReadback.Changed);
        if ((madeUp ? "" : (id ?? "").Trim().Trim('<', '>')) != (EscapedLinks.IdOf(part) ?? "")) Lost(MboxReadback.Changed, "content-id-omitted");
        if (Collapse(place) != (EscapedLinks.IsOurs(part) ? "" : Collapse(EscapedLinks.LocationOf(part)))) Lost(MboxReadback.Changed, "content-location-omitted");
        bool attachment = Same(part.ContentDisposition?.Disposition, ContentDisposition.Attachment);
        if (file is { Disposition: { } noted, Whole: false, Original: null } && !Same(part.ContentDisposition?.Disposition, noted == BodyLayout.FileDisposition.None ? null : noted.ToString())) Differs(MboxReadback.Changed);
        if (file is null && (hidden ? attachment : !attachment && string.IsNullOrWhiteSpace(id))) Differs(MboxReadback.Changed);
    }

    // Returns the subject.
    // The export gives it the ending of a mail.
    private static string Bare(string name) => Regex.Replace(name.Trim(), @"\.(eml|msg|ics|vcf)$", "", RegexOptions.IgnoreCase);

    // Null when it cannot be compared.
    private (string? Title, bool Ours, MimeEntity Part)? AttachedMail(int index, List<Leaf> leaves, bool arranged)
    {
        var inner = Read(() => message.GetAttachmentObject(index).AttachedNode is { } node
            ? new MessageObject(new PSTNode(message.File, node.SubnodeID, node.DataTree, node.SubnodeBTree)) : throw new InvalidDataException("missing node"));
        if (inner is not null) StoredText.Prepare(inner, folder);
        string? type = inner is null ? null : Read(() => inner.PC.GetStringProperty(PropertyID.PidTagMessageClass));
        // The changed days of a repeated meeting are stored this way. They are no attached mails.
        if (Same(type, ModifiedAppointmentInstance.RecurringAppointmentExceptionMessageClass)) return null;
        if (inner is not null && Items.AttachedItem.IsKind(type) && Read(() => Items.AttachedItem.Of(inner, folder, names.Directory, check: true, out bool holds, token) is { } made ? new { made.File, holds } : null) is { } item)
        {
            if (!item.holds) Differs(MboxReadback.Unverified);
            byte[] hash = SHA256.HashData(item.File);
            if (leaves.FirstOrDefault(l => !l.Used && l.Hash is { } has && has.AsSpan().SequenceEqual(hash)) is not { } file) { Differs(MboxReadback.Omitted); return null; }
            file.Used = true;
            return (Read(() => inner.Subject), false, file.Part);
        }
        // After an edit a mail can stand at another place than in the list. The one with its ID and subject is meant.
        string? id = inner is null || !arranged ? null : Read(() => inner.PC.GetStringProperty((PropertyID)0x1035)), subject = inner is null ? null : Read(() => inner.Subject);
        Leaf? found = leaves.FirstOrDefault(l => id is not null && !l.Used && l.Part is MessagePart { Message: { } mail } && mail.MessageId == id.Trim().Trim('<', '>') && (mail.Subject ?? "") == (subject ?? "")) ??
            leaves.FirstOrDefault(l => !l.Used && l.Part is MessagePart);
        if (inner is null || found is null) { Lost(MboxReadback.Omitted, "embedded-", "attached-email-fallback", "shared-content-limit", "attachment-"); return null; }
        found.Used = true;
        // The seal covers the marks and tags of an attached mail, and its original has them in its own way.
        using Stream? original = Read(() => KeptMail.Open(inner));
        bool asSource = original is not null && HashLines(original).AsSpan().SequenceEqual(LinesOfFile((MessagePart)found.Part));
        // The end of a mail without its closing boundary reads otherwise inside of another mail. These are the same lines.
        if (asSource) original!.Position = 0;
        using MimeMessage? alone = asSource ? new SourceParser(PartFields.NoLimit, original!).Read(token) : null;
        var comparison = new MailComparison(inner, folder, alone ?? ((MessagePart)found.Part).Message ?? throw new InvalidDataException("There is no mail in the attached mail."), names, reported, token, attached: true, _looks, asSource);
        _found.UnionWith(comparison.Run());
        bool ours = Read(() => inner.PC.GetBytesProperty(Parsing.Mime.KeptSource.Property)) is not null ||
            names.UnknownRead is { } unknown && Read(() => inner.PC.GetBooleanProperty((PropertyID)unknown)) == true;
        return (Read(() => inner.Subject), ours, found.Part);
    }

    private void Bodies(IEnumerable<MimeEntity> rest, string? layout, List<string> identities, List<Action<Dictionary<int, BodyLayout.File>>> checks)
    {
        List<MimeEntity> parts = rest.ToList();
        string? plain = Text(0x1000), html = null;
        if (Read(() => _pc.GetRecordByPropertyID(PropertyID.PidTagHtml)) is { } record)
            html = record.wPropType == PropertyTypeName.PtypString ? Text(0x1013) : Decode(Bytes(0x1013) ?? [], parts);
        bool shared = false;
        int? native = Number((int)StoredText.NativeBody);
        byte[]? rtf = Read(() => _pc.GetRecordByPropertyID(PropertyID.PidTagRtfCompressed)) is null ? null : Bytes(0x1009);
        bool web = !string.IsNullOrEmpty(html);
        if (rtf is not null || web && native is not null and not 3)
        {
            // Only here the same conversion as in the export is used: nothing else says what the text must be.
            RtfBody? made = rtf is null ? null : RtfBodyConverter.Convert(rtf, null, token, _inText.OrderBy(f => f.Position).Select(f => f.Shown).ToList());
            if (rtf is not null && made is null) Lost(MboxReadback.Omitted, "rtf-");
            StoredText.Body body = StoredText.Choose(plain, web ? html : null, made, native);
            if (body.Keep || rtf is not null && made is null)
            {
                if (body.Differ) Lost(MboxReadback.Omitted, "rtf-out-of-date");
                _bodies = new(Read(() => _pc.GetRecordByPropertyID(PropertyID.PidTagHtml)) is { wPropType: not PropertyTypeName.PtypString } ? Bytes(0x1013) : html is null ? null : Encoding.UTF8.GetBytes(html),
                    plain is null ? null : System.Runtime.InteropServices.MemoryMarshal.AsBytes(plain.AsSpan()).ToArray(),
                    Read(() => _pc.GetRecordByPropertyID(PropertyID.PidTagHtml)) is { wPropType: PropertyTypeName.PtypString } ? 65001 : Number(0x3FDE));
                _rtf = rtf;
            }
            else if (body.Rtf is { Encapsulated: false, Html: not null }) _rtf = rtf;
            (plain, html, shared) = (body.Plain, body.Web ? html : body.Html, body.Rtf is not null);
            foreach (RtfPicture picture in body.Rtf?.Pictures ?? [])
                if (parts.RemoveAll(p => p is MimePart file && file.ContentId == picture.ContentId && Hash(file).AsSpan().SequenceEqual(SHA256.HashData(picture.Data))) != 1)
                    Lost(MboxReadback.Omitted, "shared-content-limit");
        }

        if ((_receipt || _delivery) && string.IsNullOrWhiteSpace(plain) && string.IsNullOrEmpty(html) && Text(0x1001) is { } told && !string.IsNullOrWhiteSpace(told)) plain = told;
        var root = layout is null ? null : BodyLayout.Read(layout, plain, html, identities, made: _meeting || _receipt, out _);
        if (_exact is not null && !BodyLayout.Exacts(root).Any()) Differs(MboxReadback.Changed);   // an old copy in spite of a newer text or file
        if (root is not null && mime.Body is { } top && !FieldsAreBack(root, top)) Differs(MboxReadback.Changed);
        // After an edit less of the note is left. A copy of a part may only be missing when the export says so.
        if (root is not null && BodyLayout.TreeOf(layout) is { } was)
        {
            if (BodyLayout.Exacts(root).Count() < BodyLayout.Exacts(was).Count()) Lost(MboxReadback.Omitted, "stored-value-unverified");
            if (BodyLayout.Raws(root).Count() < BodyLayout.Raws(was).Count() && !BodyLayout.ShowsItsCopies(layout)) Lost(MboxReadback.Omitted, "alternative-omitted");
        }
        if (checks.Count > 0)
        {
            var files = new Dictionary<int, BodyLayout.File>();
            foreach (var file in BodyLayout.Files(root))
                if (!files.TryAdd(file.Index, file)) Differs(MboxReadback.Changed);
            foreach (var check in checks) check(files);
            foreach (string original in files.Values.Select(f => f.Original).OfType<string>())
            {
                byte[] lines = HashLines(new MemoryStream(Encoding.Latin1.GetBytes(original)));
                if (!mime.BodyParts.Any(p => LinesOf(p).AsSpan().SequenceEqual(lines))) Differs(MboxReadback.Changed);
            }
        }
        // Parts that Outlook does not show, such as those of a bounce. The note has the whole part.
        foreach (string whole in Raws(root).Where(r => !IsText(r.Content, r.Digest)).Select(r => r.Content))
        {
            byte[] lines = HashLines(new MemoryStream(Encoding.Latin1.GetBytes(whole)));
            if (parts.FindIndex(p => p is not TextPart && LinesOf(p).AsSpan().SequenceEqual(lines)) is >= 0 and var at) parts.RemoveAt(at);
            else Differs(MboxReadback.Omitted);
        }
        parts.Remove(_details!);   // Report() has compared it
        List<Piece> written = [];
        foreach (MimeEntity part in parts)
        {
            if (part is TextPart text) written.Add(new(part.ContentType.MimeType.ToLowerInvariant(), Unify(TextOf(text)), text.FileName ?? ""));
            else if (part is Multipart undivided) written.Add(new("text/plain", Unify(Parsing.Mime.TextDecoder.Decode(undivided).Text), ""));
            else Differs(MboxReadback.Added);
        }
        var pieces = new List<Piece>();
        if (plain is not null) pieces.Add(new("text/plain", Unify(plain)));
        if (html is not null) pieces.Add(new("text/html", Unify(html)));
        // Empty bodies show nothing, but an empty HTML mail is still an HTML mail.
        if (written.All(p => p.Text.Length == 0) && pieces.All(p => p.Text.Length == 0))
        {
            if (written.Count == 0 ? leavesNothing() : (written.Any(p => p.Kind == "text/html") != (html is not null || plain is null && StoredBodyFields.TypeOf(Text(0x007D))?.IsMimeType("text", "html") == true))) Differs(MboxReadback.Changed);
            return;
        }
        List<Piece>? arranged = root is null ? null : Arranged(root, plain, html);
        if (arranged is not null && Equal(written, arranged)) return;
        // The usual arrangement will do, unless the note holds something that the bodies do not have.
        bool more = layout is not null && !(root is null && BodyLayout.ShowsItsCopies(layout)) && !(root is null && _fromNote && BodyLayout.Raws(BodyLayout.TreeOf(layout)).Count() == 1) && (root is null ? BodyLayout.MayHaveRaw(layout) : BodyLayout.HasRaw(root) || arranged?.Any(p => p.Name.Length > 0) == true);
        if (Equal(written, pieces) && !more) return;

        // Say whether text is missing, added or other.
        var wanted = more ? arranged ?? pieces : pieces;
        var left = Filled(wanted).ToList();
        int extra = Filled(written).Count(p => !left.Remove(p));
        string code = extra == 0 ? MboxReadback.Omitted : left.Count == 0 ? MboxReadback.Added : MboxReadback.Changed;
        Lost(code, shared ? "rtf-" : "alternative-omitted", "html-decoding-fallback", "html-codepage-unsupported");

        bool leavesNothing() => layout is null && mime.Body is null;
        static IEnumerable<Piece> Filled(IEnumerable<Piece> all) => all.Where(p => p.Text.Length > 0);
        static bool Equal(IEnumerable<Piece> a, IEnumerable<Piece> b) => Filled(a).SequenceEqual(Filled(b));
    }

    private static IEnumerable<(string Content, bool Digest)> Raws(BodyLayout.Node? node, bool digest = false) => node switch
    {
        BodyLayout.Group group => group.Parts.SelectMany(p => Raws(p, IsDigest(group))),
        BodyLayout.Raw raw => [(raw.Content, digest)],
        _ => [],
    };
    // A part of a digest that does not say what it is, is a mail (RFC 2046 5.1.5).
    private static bool IsDigest(BodyLayout.Group group) => group.Subtype == "digest";
    private static bool IsText(string part, bool digest)
    {
        if (part.Length == 0) return !digest;     // the parser reads no part from nothing
        using MimeEntity entity = PartFields.Load(part);
        return entity is TextPart && !(digest && !entity.Headers.Contains(HeaderId.ContentType));
    }

    // What the parts said about themselves, and the text around them. Each part is compared with its own.
    private static bool FieldsAreBack(BodyLayout.Node node, MimeEntity part)
    {
        try { if (node.Fields is not null && !PartFields.Has(part, node.Fields)) return false; }
        catch (FormatException) { return false; }
        if (node is BodyLayout.Text { Undivided: { } form } && !UndividedMail.Is(part, form)) return false;
        return node is not BodyLayout.Group group || part is Multipart written && written.Count >= group.Parts.Count &&
            Around(group.Preamble, written.Preamble) && Around(group.Epilogue, written.Epilogue) && group.Parts.Zip(written.Count == group.Parts.Count ? written : written.Where(HasParts)).All(p => FieldsAreBack(p.First, p.Second));

        // The note leaves out a group without parts.
        static bool HasParts(MimeEntity entity) => entity is not Multipart all || all.Any(HasParts);
        static bool Around(string? text, string? back) => text is null || Unify(back ?? "").TrimEnd('\n') == Unify(text).TrimEnd('\n');
    }

    // The last line of an mbox part always ends, also when the text did not.
    private static string Unify(string text)
    {
        text = text.Replace("\r\n", "\n");
        return text.EndsWith('\n') ? text[..^1] : text;
    }

    // The pieces that the note of the import lists. Text between them was made for Outlook. Null when the note no longer applies.
    private static List<Piece>? Arranged(BodyLayout.Node root, string? plain, string? html)
    {
        var pieces = new List<Piece>();
        try { Add(root); }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or FormatException) { return null; }
        return pieces;

        void Add(BodyLayout.Node node, bool digest = false)
        {
            if (node is BodyLayout.Group group) foreach (BodyLayout.Node part in group.Parts) Add(part, IsDigest(group));
            if (node is BodyLayout.Text text)
            {
                string body = (text.Html ? html : plain) ?? "";
                pieces.Add(new(text.Html ? "text/html" : "text/plain", Unify(text.Length is { } length ? body.Substring(text.Start, length) : body), text.Name ?? ""));
            }
            if (node is BodyLayout.Raw raw && IsText(raw.Content, digest))
                pieces.Add(raw.Content.Length == 0 ? new("text/plain", "") : PartFields.Load(raw.Content) is TextPart copy
                    ? new(copy.ContentType.MimeType.ToLowerInvariant(), Unify(copy.Text), copy.FileName ?? "") : new("", raw.Content));
        }
    }

    private string Decode(byte[] html, List<MimeEntity> parts)
    {
        int? own = Number((int)StoredText.MessagePage);
        if (own == 0) own = Read(() => folder.PC.GetInt32Property(StoredText.MessagePage));
        if (TextDecoder.DecodeStored(html, Number(0x3FDE), own) is { } known) return known.Text;
        // Nobody can read these bytes, so they must be there as they are.
        return parts.OfType<TextPart>().FirstOrDefault(p => p.IsHtml && Hash(p).AsSpan().SequenceEqual(SHA256.HashData(html)))?.Text ?? Encoding.Latin1.GetString(html);
    }
}
