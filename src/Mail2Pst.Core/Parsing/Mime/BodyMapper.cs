// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;
using MimeKit;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>
/// Makes one plain text, one HTML body and a list of files out of a MIME tree. Text parts that follow each other
/// are joined in order, so that everything a mail program shows is visible in Outlook too.
/// </summary>
/// <param name="meeting">The calendar text that Outlook has properties for. The note has the part itself.</param>
/// <param name="addFile">Stores a part as a file and returns it, or null when it was left out.</param>
internal sealed class BodyMapper(Func<MimeEntity, MailAttachment?> addFile, Func<Multipart, Multipart?>? untouched = null, TextPart? meeting = null)
{
    // A stretch of a body. Leaf is the part whose whole text it is.
    private sealed record Piece(string Value, TextPart? Leaf);
    // Derived: some of the text was made from HTML.
    private sealed record Content(List<Piece>? Text, List<Piece>? Html, bool Derived = false);
    // Exactly one of the two is set, except for a file that was left out.
    private sealed record Item(Content? Content, MailAttachment? File, MimeEntity Entity);

    private abstract record Shape;
    private sealed record GroupShape(string Subtype, List<Shape> Parts, Multipart Group) : Shape;
    private sealed record FileShape(int Index, MimeEntity Part) : Shape;
    private sealed record BodyShape(TextPart Part) : Shape;
    private sealed record OtherShape(MimeEntity Part) : Shape;

    /// <summary>The files in the order of the PST.</summary>
    internal IReadOnlyList<MailAttachment> StoredOrder => _files;
    private readonly List<MailAttachment> _files = new();
    private readonly HashSet<int> _generated = [];
    private readonly HashSet<TextPart> _namedBodies = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(MimeEntity, bool), bool> _hasText = new();
    private readonly Dictionary<MimeEntity, (Kinds, Kinds)> _unnamed = new(ReferenceEqualityComparer.Instance);
    private bool _measureOnly;   // the files have no content to look at
    private bool _noOther;   // no part is a text that Outlook can show, so other kinds of text take its place
    private bool _changed;   // something is missing, so the tree cannot be rebuilt as it was

    public string? Text { get; private set; }
    public string? Html { get; private set; }
    public string? Layout { get; private set; }
    /// <summary>True when the text has so many tabs that the HTML shows each one as a space.</summary>
    public bool TabsLost { get; private set; }

    /// <param name="signed">Outlook gets the whole mail as it was signed, so it needs no other note.</param>
    /// <param name="swaps">Files that change places in the list. The note has the arrangement of the mail.</param>
    public void Build(MimeEntity? body, bool measureOnly = false, bool signed = false, IReadOnlyList<(MimePart, MimePart)>? swaps = null)
    {
        if (body is null) return;
        _measureOnly = measureOnly;
        FindNamedBodies(body, needed: true, Kinds.None);
        _noOther = !HasText(body, named: true);
        var top = new List<Shape>();
        Item item = Walk(body, top, inAlternative: false, asFile: false);
        if (swaps?.Count > 0) Swap(top, swaps);
        var places = new Dictionary<TextPart, BodyLayout.Text>(ReferenceEqualityComparer.Instance);
        Text = Join(item.Content?.Text, html: false, places);
        Html = Join(item.Content?.Html, html: true, places);
        MarkInline();
        if (signed && !measureOnly) Layout = ProtectedMail.NoteOf(Text, Html);
        if (signed || measureOnly) return;   // the note needs the contents
        if (body is Multipart { Count: 0 } damaged && UndividedMail.NoteOf(damaged) is { } form)
            Layout = NoteFor(Text, Html, _files, new BodyLayout.Text(false) { Undivided = form, Fields = PartFields.Of(damaged, top: true, file: false) });
        if (top.Count == 0) return;
        BodyLayout.Node tree = ToNode(top[0], places, top: true);
        if (_changed && !BodyLayout.HasRaw(tree) && !BodyLayout.HasFields(tree) && !BodyLayout.Exacts(tree).Any() && BodyLayout.Files(tree).All(f => f.Original is null)) return;
        Layout = NoteFor(Text, Html, _files, tree);
    }

    private void Swap(List<Shape> top, IReadOnlyList<(MimePart, MimePart)> swaps)
    {
        var at = new Dictionary<MimeEntity, int>(ReferenceEqualityComparer.Instance);
        void Find(Shape shape) { if (shape is FileShape file) at[file.Part] = file.Index; else if (shape is GroupShape group) group.Parts.ForEach(Find); }
        top.ForEach(Find);
        var now = new Dictionary<int, int>();
        foreach (var (one, other) in swaps)
        {
            if (!at.TryGetValue(one, out int i) || !at.TryGetValue(other, out int j)) continue;
            (_files[i], _files[j]) = (_files[j], _files[i]);
            (now[i], now[j]) = (j, i);
        }
        Shape Moved(Shape shape) => shape switch
        {
            FileShape file when now.TryGetValue(file.Index, out int index) => file with { Index = index },
            GroupShape group => group with { Parts = group.Parts.Select(Moved).ToList() },
            _ => shape,
        };
        for (int i = 0; i < top.Count; i++) top[i] = Moved(top[i]);
        int[] made = _generated.Select(i => now.GetValueOrDefault(i, i)).ToArray();
        _generated.Clear(); _generated.UnionWith(made);
    }

    /// <summary>The note for this arrangement, or null when it is the usual one.</summary>
    internal static string? NoteFor(string? text, string? html, IReadOnlyList<MailAttachment> files, BodyLayout.Node tree)
    {
        BodyLayout.Node usual = BodyLayout.Usual(text, html, files.Select(f => f.IsInline).ToList());
        string layout = BodyLayout.Write(tree);
        // Without a note the export puts every file that the HTML names beside the HTML, and not only the pictures.
        bool moved = html is not null && files.Any(f => !f.IsInline && f.ContentId is { Length: > 0 } id && Reverse.MimeReconstructor.ReferencesContentId(html, id));
        if (layout == BodyLayout.Write(usual) && !moved) return null;
        return BodyLayout.Note(text, html, files.Select(Identity), layout);

        static string Identity(MailAttachment file)
        {
            if (file.Mail is not null) return BodyLayout.MailIdentity(file.NameMadeUp ? null : file.FileName, file.ContentId);
            using var stream = file.Content.OpenRead();
            return BodyLayout.FileIdentity(file.FileName, file.MimeType, file.ContentId, file.ContentLocation,
                file.Charset, file.IsInline, file.Link is { } link ? BodyLayout.LinkHash(link) : System.Security.Cryptography.SHA256.HashData(stream));
        }
    }

    // Adds the shape of the entity to the list, unless the entity was left out.
    private Item Walk(MimeEntity entity, List<Shape> shapes, bool inAlternative, bool asFile)
    {
        if (entity is Multipart multipart) return WalkMultipart(multipart, shapes, asFile);
        bool named = entity.ContentDisposition?.FileName is { Length: > 0 } || entity.ContentType.Name is { Length: > 0 };
        bool attached = IsAttachment(entity) || (named && !(entity is TextPart own && _namedBodies.Contains(own)));
        if (entity is TextPart text && !attached)
        {
            if (!asFile && (text.IsPlain || text.IsHtml))
            {
                shapes.Add(new BodyShape(text));
                var pieces = new List<Piece> { new(Decode(text), text) };
                return new Item(text.IsHtml ? new Content(null, pieces) : new Content(pieces, null), null, entity);
            }
            // Thunderbird shows these as plain text. The note has the part itself, with its type and its bytes.
            if (!asFile && _noOther && IsOtherText(text))
            {
                shapes.Add(new OtherShape(entity));
                return new Item(new Content([new Piece(Decode(text), null)], null), null, entity);
            }
            // Another version of the same text is not a file. A calendar is kept as one unless Outlook has it as a meeting.
            if (inAlternative && !(asFile && (text.IsPlain || text.IsHtml)) && (text == meeting || !text.ContentType.IsMimeType("text", "calendar")))
            {
                shapes.Add(new OtherShape(entity));
                return new Item(null, null, entity);
            }
        }
        if (addFile(entity) is not { } file)
        {
            // The parts of a bounce that are for programs are not shown, so the mail's own copy is all there is of them.
            if (entity is MessagePart || entity.ContentType.IsMimeType("message", "*")) shapes.Add(new OtherShape(entity));
            _changed = true;
            return new Item(null, null, entity);
        }
        shapes.Add(new FileShape(_files.Count, entity));
        _files.Add(file);
        return new Item(null, file, entity);
    }

    private static bool IsAttachment(MimeEntity entity) =>
        entity.ContentDisposition?.Disposition.Equals(ContentDisposition.Attachment, StringComparison.OrdinalIgnoreCase) == true || MimeMessageMapper.IsLink(entity);

    /// <summary>A text that Thunderbird shows as it is, because it does not know its kind, such as <c>text/markdown</c>. With a name it is a file.</summary>
    internal static bool IsOtherText(TextPart text) => !text.IsPlain && !text.IsHtml && !IsAttachment(text) && string.IsNullOrEmpty(text.FileName) &&
        text.ContentType.MediaSubtype.ToLowerInvariant() is not ("calendar" or "vcard" or "x-vcard" or "rtf" or "x-moz-deleted" or "rfc822-headers");

    [Flags]
    private enum Kinds { None = 0, Plain = 1, Html = 2 }

    private static Kinds KindOf(MimeEntity entity) =>
        entity is TextPart text && !IsAttachment(text) ? text.IsHtml ? Kinds.Html : text.IsPlain ? Kinds.Plain : Kinds.None : Kinds.None;

    // Some programs give the text itself a file name. Such a part is the body when it is one of several versions, the
    // root of a related group, or the first text of a mail that shows no other. Beside other text it is a file, also
    // among several versions when another one has the same kind of text.
    // Taken: the kinds that another version already has. Returns those with the ones found here.
    private Kinds FindNamedBodies(MimeEntity entity, bool needed, Kinds taken)
    {
        switch (entity)
        {
            case TextPart text:
                Kinds kind = KindOf(text);
                if (!needed || string.IsNullOrEmpty(text.FileName) || (kind & ~taken) == 0) return taken;
                _namedBodies.Add(text);
                return taken | kind;
            case MultipartRelated related:
                if (TextRoot(related) is { } root) return FindNamedBodies(root, needed: true, taken);
                goto default;
            case MultipartAlternative versions:
                taken |= Unnamed(versions).Own;
                foreach (MimeEntity version in versions) taken = FindNamedBodies(version, needed: true, taken) | Unnamed(version).All;
                return taken;
            default:
                if (entity is not Multipart group) return taken;
                if (needed && !group.Any(part => HasText(part, named: false)))
                    return group.FirstOrDefault(part => HasText(part, named: true)) is { } first ? FindNamedBodies(first, needed: true, taken) : taken;
                foreach (MimeEntity part in group) taken = FindNamedBodies(part, needed: false, taken);
                return taken;
        }
    }

    // The text that a related group shows. When it starts with something else, it is no more than a list of parts.
    private MimeEntity? TextRoot(MultipartRelated related) => related.Root is { } root && HasText(root, named: true) ? root : null;

    // Whether the entity shows text. Named: also when that is only a named text beside no other.
    private bool HasText(MimeEntity entity, bool named)
    {
        if (_hasText.TryGetValue((entity, named), out bool known)) return known;
        return _hasText[(entity, named)] = entity switch
        {
            TextPart text => KindOf(text) != Kinds.None && (named || string.IsNullOrEmpty(text.FileName)),
            MultipartRelated related when TextRoot(related) is not null => true,
            MultipartAlternative versions => versions.Any(version => HasText(version, named: true)),
            Multipart group => group.Any(part => HasText(part, named)),
            _ => false,
        };
    }

    // The kinds of text that the entity shows without the help of a named text. Plain text below HTML is only in All:
    // it belongs to that version, so an earlier named text can still be the plain version of the whole.
    private (Kinds Own, Kinds All) Unnamed(MimeEntity entity)
    {
        if (_unnamed.TryGetValue(entity, out var known)) return known;
        Kinds kinds = Kinds.None, all = Kinds.None;
        switch (entity)
        {
            case TextPart text when string.IsNullOrEmpty(text.FileName):
                kinds = all = KindOf(text);
                break;
            case MultipartRelated related when TextRoot(related) is { } root:
                (kinds, all) = Unnamed(root);
                break;
            case MultipartAlternative versions:
                foreach (MimeEntity version in versions) (kinds, all) = (kinds | Unnamed(version).Own, all | Unnamed(version).All);
                break;
            case Multipart group:
                foreach (MimeEntity part in group)
                {
                    var (own, every) = Unnamed(part);
                    if (all != Kinds.Html) kinds |= own;
                    all |= every;
                }
                break;
        }
        return _unnamed[entity] = (kinds, all);
    }

    private Item WalkMultipart(Multipart multipart, List<Shape> shapes, bool asFile)
    {
        string subtype = multipart.ContentType.MediaSubtype.ToLowerInvariant();
        // The export writes new text parts, which would break a signature. An exact copy takes the place of all of it.
        if (subtype is "signed" or "encrypted" || !Regex.IsMatch(subtype, @"^[a-z][a-z0-9.-]*\z")) subtype = "mixed";
        var group = new GroupShape(subtype, new List<Shape>(), multipart);
        MimeEntity? first = multipart is MultipartRelated related ? related.Root : null;
        MimeEntity? root = first is not null && TextRoot((MultipartRelated)multipart) is { } text ? text : null;
        if (subtype == "related" && multipart.ContentType.Parameters["type"] is null) group = group with { Subtype = BodyLayout.RelatedWithoutType };
        if (first is not null && multipart.IndexOf(first) != 0) _changed = true;
        var items = multipart.Select(part => Walk(part, group.Parts, subtype == "alternative", asFile || (root is not null && part != root))).ToList();
        if (group.Parts.Count > 0) shapes.Add(group);
        else _changed = true;
        // Without a usable boundary the parser finds no parts. The text it could not divide must stay readable.
        if (multipart.Count == 0 && multipart.Preamble is { Length: > 0 })
            return new Item(new Content(new List<Piece> { new(TextDecoder.Decode(multipart).Text, null) }, null), null, multipart);
        if (root is not null) return new Item(items[multipart.IndexOf(root)].Content, null, multipart);
        return new Item(subtype == "alternative" ? Choose(items) : JoinAll(items), null, multipart);
    }

    // The last version that a program can show is the best one (RFC 2046 5.1.4).
    private static Content? Choose(List<Item> items)
    {
        var contents = items.Select(i => i.Content).OfType<Content>().ToList();
        Content? text = contents.LastOrDefault(c => c.Text is not null && !c.Derived) ?? contents.LastOrDefault(c => c.Text is not null);
        Content? html = contents.LastOrDefault(c => c.Html is not null);
        return text is null && html is null ? null : new Content(text?.Text, html?.Html, text?.Derived ?? false);
    }

    private Content? JoinAll(List<Item> items)
    {
        var contents = items.Select(i => i.Content).OfType<Content>().ToList();
        if (contents.Count == 0) return null;
        bool hasHtml = contents.Any(c => c.Html is not null), hasText = contents.Any(c => c.Text is not null), derived = false;
        var text = new List<Piece>();
        var rich = new List<Piece>();
        int last = items.FindLastIndex(i => i.Content is not null);
        HashSet<MailAttachment>? shown = null;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].Content is { } content)
            {
                Close(rich);
                if (text.Count > 0 && text[^1].Value is { Length: > 0 } before && !before.EndsWith('\n')) text.Add(new Piece("\r\n", null));
                if (content.Text is not null) text.AddRange(content.Text);
                else { text.Add(new Piece(PstWriter.HtmlToPlainText(Concat(content.Html!)), null)); derived = true; }
                derived |= content.Derived;
                rich.AddRange(content.Html ?? new List<Piece> { new("<div>" + Escape(Concat(content.Text!)) + "</div>", null) });
            }
            // Text continues after the picture, so its place matters.
            else if (hasHtml && i < last && items[i] is { File: { } file, Entity: MimePart part } && part.ContentType.IsMimeType("image", "*") &&
                part.ContentDisposition?.Disposition.Equals(ContentDisposition.Attachment, StringComparison.OrdinalIgnoreCase) != true &&
                // Outlook would show the earlier file with this ID a second time.
                !(file.ContentId is { } own && _files.Find(f => own.Equals(f.ContentId, StringComparison.OrdinalIgnoreCase)) != file) &&
                !(shown ??= Shown(contents.SelectMany(c => c.Html ?? []).Select(p => p.Value), anySpelling: true)).Contains(file))
            {
                if (file.ContentId is null)
                {
                    int index = _files.IndexOf(file);
                    _generated.Add(index);
                    file.ContentId = $"image{index + 1}{BodyLayout.GeneratedId}";
                }
                Close(rich);
                rich.Add(new Piece($"<img src=\"cid:{WebUtility.HtmlEncode(file.ContentId.Replace("%", "%25"))}\">", null));
            }
        }
        return new Content(hasText ? text : null, hasHtml ? rich : null, derived);
    }

    // What is still open would hide the next text or picture.
    private static void Close(List<Piece> html)
    {
        if (html.Count > 0 && new HtmlScan(html[^1].Value).Closing is { } end) html.Add(new Piece(end, null));
    }

    private static string Concat(List<Piece> pieces) => string.Concat(pieces.Select(p => p.Value));

    private static string? Join(List<Piece>? pieces, bool html, Dictionary<TextPart, BodyLayout.Text> places)
    {
        if (pieces is null) return null;
        int at = 0;
        foreach (Piece piece in pieces)
        {
            if (piece.Leaf is not null) places[piece.Leaf] = pieces.Count == 1 ? new(html) : new(html, at, piece.Value.Length);
            at += piece.Value.Length;
        }
        return Concat(pieces);
    }

    private BodyLayout.Node ToNode(Shape shape, Dictionary<TextPart, BodyLayout.Text> places, bool top = false) => shape switch
    {
        GroupShape signed when ProtectedMail.IsGroup(signed.Group) && ExactCopy(signed) is { } exact => exact,
        GroupShape { Group: var all } group => new BodyLayout.Group(group.Subtype, group.Parts.Select(p => ToNode(p, places)).ToList(), Filled(all.Preamble), Reverse.OriginalFormat.IsIn(all, out _) ? null : Filled(all.Epilogue))
            { Fields = PartFields.Of(all, top, file: false, all.ContentType.IsMimeType("multipart", group.Subtype.Split('.')[0])) },
        FileShape file => ToFile(file) is { Whole: false, Original: null } node ? node with { Fields = PartFields.Of(file.Part, top, file: true) } : ToFile(file),
        BodyShape body when places.TryGetValue(body.Part, out var place) => place with
            { Inline = body.Part.ContentDisposition is not null, Name = body.Part.FileName, Fields = PartFields.Of(body.Part, top, file: false) },
        BodyShape body => Copy(body.Part),
        OtherShape other => Copy(other.Part),
        _ => throw new InvalidOperationException(),
    };

    private BodyLayout.Exact? ExactCopy(GroupShape group)
    {
        if (Reverse.OriginalFormat.IsIn(group.Group, out _)) return null;
        if ((untouched is null ? group.Group : untouched(group.Group)) is not { } source) return null;
        // The same leaf of the mail as it is in the file.
        var twins = new Dictionary<MimeEntity, MimeEntity>(ReferenceEqualityComparer.Instance);
        foreach (var (ours, theirs) in MailInventory.Leaves(group.Group).Zip(MailInventory.Leaves(source))) twins[ours.Part] = theirs.Part;
        var files = Files(group).Select(f => (f.Index, twins.GetValueOrDefault(f.Part) ?? f.Part, File: _files[f.Index])).ToList();
        // Only its own bytes can show later that an attached mail is still the one that was signed.
        foreach (var (_, _, file) in files) if (file.Mail is { Kept: null }) file.MakeFile();
        return ProtectedMail.Copy(source, files);

        static IEnumerable<FileShape> Files(Shape shape) => shape switch { GroupShape inner => inner.Parts.SelectMany(Files), FileShape file => [file], _ => [] };
    }

    private static string? Filled(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private BodyLayout.File ToFile(FileShape file)
    {
        if (MimeMessageMapper.IsWholeFile(file.Part)) return new BodyLayout.File(file.Index, Whole: true);
        // The library reads a list of header fields as a mail, but it is of another type.
        if (_files[file.Index].Link is not null || file.Part is MessagePart && !file.Part.ContentType.IsMimeType("message", "rfc822") || file.Part.ContentType.IsMimeType("text", "x-moz-deleted"))
            return new BodyLayout.File(file.Index, Unnamed: MailInventory.NameOf(file.Part) is null, Original: Copy(file.Part).Content);
        if (file.Part is not MimePart part)
            return new BodyLayout.File(file.Index, file.Part.ContentDisposition is null ? BodyLayout.FileDisposition.None : null, MailInventory.NameOf(file.Part) is null);
        // Programs treat an unknown disposition as an attachment (RFC 2183 2.8).
        var disposition = part.ContentDisposition is null ? BodyLayout.FileDisposition.None
            : part.ContentDisposition.Disposition.Equals(ContentDisposition.Inline, StringComparison.OrdinalIgnoreCase)
                ? BodyLayout.FileDisposition.Inline : BodyLayout.FileDisposition.Attachment;
        var usual = _files[file.Index].IsInline ? BodyLayout.FileDisposition.Inline : BodyLayout.FileDisposition.Attachment;
        // Without the ID that we gave it, a file is an attachment to the way back. So what it really was is always noted.
        bool generated = _generated.Contains(file.Index);
        return new BodyLayout.File(file.Index, disposition == usual && !generated ? null : disposition, string.IsNullOrEmpty(part.FileName), Generated: generated);
    }

    private static BodyLayout.Raw Copy(MimeEntity part) => new(RawOf(part));

    /// <summary>The part with its header. The library writes every line end as CR LF, and in a file that is no text one is a byte like any other.</summary>
    internal static string RawOf(MimeEntity part)
    {
        using var stream = new MemoryStream();
        if (HasOwnLineEnds(part))
        {
            part.Headers.WriteTo(LineEnds.CrLf, stream);     // with the empty line after them
            ((MimePart)part).Content!.WriteTo(stream);     // it has content, or it would have no line ends of its own
        }
        else part.WriteTo(LineEnds.CrLf, stream);
        return Encoding.Latin1.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    /// <summary>A file that is no text, is not encoded, and has an LF without a CR. A mailbox with CR LF would change it.</summary>
    internal static bool HasOwnLineEnds(MimeEntity part)
    {
        if (part is not MimePart { Content: { } content, ContentTransferEncoding: not (ContentEncoding.Base64 or ContentEncoding.QuotedPrintable or ContentEncoding.UUEncode) } file ||
            file.ContentType.IsMimeType("text", "*") || file.ContentType.IsMimeType("message", "*") || file.ContentType.MediaSubtype.StartsWith("pgp-", StringComparison.OrdinalIgnoreCase)) return false;
        using var bytes = new MemoryStream();
        content.WriteTo(bytes);
        ReadOnlySpan<byte> all = bytes.GetBuffer().AsSpan(0, (int)bytes.Length);
        return all.Count((byte)'\n') != all.Count("\r\n"u8);
    }

    internal static string Decode(TextPart part)
    {
        string text = TextDecoder.Decode(part).Text;
        // With DelSp the space before a soft break is not part of the text (RFC 3676 4.1).
        return part.IsFlowed && part.ContentType.Parameters["delsp"]?.Equals("yes", StringComparison.OrdinalIgnoreCase) == true
            ? Unflowed(text) : text;
    }

    // RFC 3676 4. MimeKit joins "-- ", the line above a signature, with its neighbours (4.3) and drops an empty quoted line.
    private static string Unflowed(string text)
    {
        var whole = new StringBuilder(text.Length);
        int open = -1;      // how deep the line that goes on is quoted
        for (int at = 0, next; at < text.Length; at = next)
        {
            int end = text.IndexOf('\n', at);
            next = end < 0 ? text.Length : end + 1;
            ReadOnlySpan<char> line = text.AsSpan(at, (end < 0 ? text.Length : end) - at);
            if (line.EndsWith("\r")) line = line[..^1];
            ReadOnlySpan<char> words = line.TrimStart('>');
            int depth = line.Length - words.Length;
            if (words.StartsWith(" ")) words = words[1..];
            bool signature = words.SequenceEqual("-- "), goesOn = words.EndsWith(" ") && !signature;
            if (open != depth || signature)
            {
                if (open >= 0) whole.Append("\r\n");
                if (depth > 0) whole.Append('>', depth).Append(' ');
            }
            whole.Append(goesOn ? words[..^1] : words);
            open = goesOn ? depth : -1;
            if (!goesOn && end >= 0) whole.Append("\r\n");
        }
        return whole.ToString();
    }

    // Outlook ignores white-space styles, so line breaks and indentation become part of the HTML.
    private string Escape(string text)
    {
        var tabs = new Queue<int>();      // the spaces that each group of tabs takes
        long size = 0;
        for (int i = 0, column = 0; text.Contains('\t') && i < text.Length; i++)
        {
            if (text[i] != '\t')
            {
                column = text[i] is '\r' or '\n' ? 0 : column + 1;
                continue;
            }
            int start = column;
            do column += 8 - column % 8; while (i + 1 < text.Length && text[i + 1] == '\t' && i++ >= 0);
            tabs.Enqueue(column - start);
            size += 50 + 6L * (column - start);
        }
        string html = text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        html = Regex.Replace(html, @"^ | (?= )", "&nbsp;", RegexOptions.Multiline);
        // Outlook makes real tabs of this. Other programs show the spaces.
        if (size > MostTabText) TabsLost = true;
        else if (size > 0) html = Regex.Replace(html, "\t+", t => $"<span style=\"mso-tab-count:{t.Length}\">{string.Concat(Enumerable.Repeat("&nbsp;", tabs.Dequeue()))}</span>");
        return Regex.Replace(html, @"\r?\n", "<br>\r\n");
    }
    private const long MostTabText = 10_000_000;

    // ---- pictures that the text shows ----------------------------------------------------------------

    private void MarkInline()
    {
        if (_measureOnly || string.IsNullOrEmpty(Html) || !_files.Any(f => f.ContentId is not null || f.ContentLocation is not null)) return;
        HashSet<MailAttachment> shown = Shown([Html], anySpelling: false);
        foreach (MailAttachment file in _files) file.IsInline = shown.Contains(file);
    }

    // The files that Outlook shows as a picture in the text. It takes the first that fits, by the ID in any letters or by
    // the location as it is written. Any other file must stay in the list of files.
    // AnySpelling: all that the text means, also when Outlook does not find or draw them.
    private HashSet<MailAttachment> Shown(IEnumerable<string> html, bool anySpelling)
    {
        var ids = new Dictionary<string, MailAttachment>(StringComparer.OrdinalIgnoreCase);
        var places = new Dictionary<string, MailAttachment>(StringComparer.Ordinal);
        foreach (MailAttachment file in _files)
        {
            if (!string.IsNullOrEmpty(file.ContentId)) ids.TryAdd(file.ContentId, file);
            if (!string.IsNullOrEmpty(file.ContentLocation)) places.TryAdd(file.ContentLocation, file);
        }
        var shown = new HashSet<MailAttachment>();
        foreach (string link in html.SelectMany(h => new HtmlScan(h).Pictures).Distinct(StringComparer.Ordinal))
        {
            Find(link);
            if (anySpelling && link.Length <= 2048) Find(Uri.UnescapeDataString(link.Trim()));
        }
        return shown;

        void Find(string link)
        {
            bool cid = link.StartsWith("cid:", StringComparison.OrdinalIgnoreCase);
            if (cid && link.Contains(' ') && !anySpelling) return;
            if ((cid ? ids.GetValueOrDefault(link[4..]) : places.GetValueOrDefault(link)) is { } file && (anySpelling || IsPicture(file))) shown.Add(file);
        }
    }

    // By its content. A PDF or a picture that Outlook cannot draw shows no more than an empty frame.
    private static bool IsPicture(MailAttachment file)
    {
        if (file.Link is not null || file.Mail is not null || !file.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && !file.MimeType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase)) return false;
        Span<byte> start = stackalloc byte[44];
        using Stream content = file.Content.OpenRead();
        start = start[..content.ReadAtLeast(start, start.Length, throwOnEndOfStream: false)];
        return start.StartsWith((ReadOnlySpan<byte>)[0x89, .. "PNG\r\n"u8]) || start.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ||
            start.StartsWith("GIF8"u8) || start.StartsWith("BM"u8) || start.StartsWith("II*\0"u8) || start.StartsWith("MM\0*"u8) ||
            start.StartsWith((ReadOnlySpan<byte>)[0xD7, 0xCD, 0xC6, 0x9A]) || start.Length == 44 && start[..4].SequenceEqual((ReadOnlySpan<byte>)[1, 0, 0, 0]) && start[40..].SequenceEqual(" EMF"u8);
    }
}
