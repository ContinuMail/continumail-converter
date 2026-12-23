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
/// <param name="addFile">Stores a part as a file and returns it, or null when it was left out.</param>
internal sealed class BodyMapper(Func<MimeEntity, MailAttachment?> addFile)
{
    // A stretch of a body. Leaf is the part whose whole text it is.
    private sealed record Piece(string Value, TextPart? Leaf);
    // Derived: some of the text was made from HTML.
    private sealed record Content(List<Piece>? Text, List<Piece>? Html, bool Derived = false);
    // Exactly one of the two is set, except for a file that was left out.
    private sealed record Item(Content? Content, MailAttachment? File, MimeEntity Entity);

    private abstract record Shape;
    private sealed record GroupShape(string Subtype, List<Shape> Parts) : Shape;
    private sealed record FileShape(int Index, MimeEntity Part) : Shape;
    private sealed record BodyShape(TextPart Part) : Shape;
    private sealed record OtherShape(MimeEntity Part) : Shape;

    private readonly List<MailAttachment> _files = new();
    private readonly HashSet<TextPart> _namedBodies = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(MimeEntity, bool), bool> _hasText = new();
    private readonly Dictionary<MimeEntity, (Kinds, Kinds)> _unnamed = new(ReferenceEqualityComparer.Instance);
    private bool _changed;   // something is missing, so the tree cannot be rebuilt as it was

    public string? Text { get; private set; }
    public string? Html { get; private set; }
    public string? Layout { get; private set; }

    public void Build(MimeEntity? body)
    {
        if (body is null) return;
        FindNamedBodies(body, needed: true, Kinds.None);
        var top = new List<Shape>();
        Item item = Walk(body, top, inAlternative: false, asFile: false);
        var places = new Dictionary<TextPart, BodyLayout.Text>(ReferenceEqualityComparer.Instance);
        Text = Join(item.Content?.Text, html: false, places);
        Html = Join(item.Content?.Html, html: true, places);
        MarkInline();
        if (top.Count == 0) return;
        BodyLayout.Node tree = ToNode(top[0], places);
        if (_changed && !BodyLayout.HasRaw(tree)) return;
        BodyLayout.Node usual = BodyLayout.Usual(Text, Html, _files.Select(f => f.IsInline).ToList());
        string digest = BodyLayout.Digest(Text, Html, _files.Select(f => f.FileName));
        string layout = BodyLayout.Write(digest, tree);
        if (layout != BodyLayout.Write(digest, usual)) Layout = layout;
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
            // Another version of the same text is not a file. Invitations are still kept as one.
            if (inAlternative && !(asFile && (text.IsPlain || text.IsHtml)) && !text.ContentType.IsMimeType("text", "calendar"))
            {
                shapes.Add(new OtherShape(entity));
                return new Item(null, null, entity);
            }
        }
        if (addFile(entity) is not { } file)
        {
            _changed = true;
            return new Item(null, null, entity);
        }
        shapes.Add(new FileShape(_files.Count, entity));
        _files.Add(file);
        return new Item(null, file, entity);
    }

    private static bool IsAttachment(MimeEntity entity) =>
        entity.ContentDisposition?.Disposition.Equals(ContentDisposition.Attachment, StringComparison.OrdinalIgnoreCase) == true;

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
        // The export writes new text parts, which would break a signature.
        if (subtype is "signed" or "encrypted" or "report" || !Regex.IsMatch(subtype, @"^[a-z][a-z0-9.-]*\z")) subtype = "mixed";
        var group = new GroupShape(subtype, new List<Shape>());
        MimeEntity? first = multipart is MultipartRelated related ? related.Root : null;
        MimeEntity? root = first is not null && TextRoot((MultipartRelated)multipart) is { } text ? text : null;
        if (subtype == "related" && multipart.ContentType.Parameters["type"] is null) group = group with { Subtype = BodyLayout.RelatedWithoutType };
        if (first is not null && multipart.IndexOf(first) != 0) _changed = true;
        var items = multipart.Select(part => Walk(part, group.Parts, subtype == "alternative", asFile || (root is not null && part != root))).ToList();
        if (group.Parts.Count > 0) shapes.Add(group);
        else _changed = true;
        // Without a usable boundary the parser finds no parts. The text it could not divide must stay readable.
        if (multipart.Count == 0 && multipart.Preamble is { Length: > 0 } undivided)
            return new Item(new Content(new List<Piece> { new(undivided, null) }, null), null, multipart);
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
        string html = string.Concat(contents.Where(c => c.Html is not null).SelectMany(c => c.Html!).Select(p => p.Value));
        bool hasHtml = contents.Any(c => c.Html is not null), hasText = contents.Any(c => c.Text is not null), derived = false;
        var text = new List<Piece>();
        var rich = new List<Piece>();
        int last = items.FindLastIndex(i => i.Content is not null);
        HashSet<string>? used = null;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].Content is { } content)
            {
                if (text.Count > 0 && text[^1].Value is { Length: > 0 } before && !before.EndsWith('\n')) text.Add(new Piece("\r\n", null));
                if (content.Text is not null) text.AddRange(content.Text);
                else { text.Add(new Piece(PstWriter.HtmlToPlainText(Concat(content.Html!)), null)); derived = true; }
                derived |= content.Derived;
                rich.AddRange(content.Html ?? new List<Piece> { new("<div>" + Escape(Concat(content.Text!)) + "</div>", null) });
            }
            // Text continues after the picture, so its place matters.
            else if (hasHtml && i < last && items[i] is { File: { } file, Entity: MimePart part } && part.ContentType.IsMimeType("image", "*") &&
                part.ContentDisposition?.Disposition.Equals(ContentDisposition.Attachment, StringComparison.OrdinalIgnoreCase) != true &&
                !IsUsed(file, used ??= References(html)))
            {
                file.ContentId ??= $"image{_files.IndexOf(file) + 1}{BodyLayout.GeneratedId}";
                rich.Add(new Piece($"<img src=\"cid:{WebUtility.HtmlEncode(file.ContentId.Replace("%", "%25"))}\">", null));
            }
        }
        return new Content(hasText ? text : null, hasHtml ? rich : null, derived);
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

    private BodyLayout.Node ToNode(Shape shape, Dictionary<TextPart, BodyLayout.Text> places) => shape switch
    {
        GroupShape group => new BodyLayout.Group(group.Subtype, group.Parts.Select(p => ToNode(p, places)).ToList()),
        FileShape file => ToFile(file),
        BodyShape body when places.TryGetValue(body.Part, out var place) => place with { Inline = body.Part.ContentDisposition is not null, Name = body.Part.FileName },
        BodyShape body => Copy(body.Part),
        OtherShape other => Copy(other.Part),
        _ => throw new InvalidOperationException(),
    };

    private BodyLayout.File ToFile(FileShape file)
    {
        if (file.Part is not MimePart part) return new BodyLayout.File(file.Index);
        // Programs treat an unknown disposition as an attachment (RFC 2183 2.8).
        var disposition = part.ContentDisposition is null ? BodyLayout.FileDisposition.None
            : part.ContentDisposition.Disposition.Equals(ContentDisposition.Inline, StringComparison.OrdinalIgnoreCase)
                ? BodyLayout.FileDisposition.Inline : BodyLayout.FileDisposition.Attachment;
        var usual = _files[file.Index].IsInline ? BodyLayout.FileDisposition.Inline : BodyLayout.FileDisposition.Attachment;
        return new BodyLayout.File(file.Index, disposition == usual ? null : disposition, string.IsNullOrEmpty(part.FileName));
    }

    private static BodyLayout.Raw Copy(MimeEntity part)
    {
        using var stream = new MemoryStream();
        part.WriteTo(stream);
        return new BodyLayout.Raw(Encoding.Latin1.GetString(stream.GetBuffer(), 0, (int)stream.Length));
    }

    private static string Decode(TextPart part)
    {
        string text = part.Text ?? string.Empty;
        // With DelSp the space before a soft break is not part of the text (RFC 3676 4.1).
        return part.IsFlowed && part.ContentType.Parameters["delsp"]?.Equals("yes", StringComparison.OrdinalIgnoreCase) == true
            ? new MimeKit.Text.FlowedToText { DeleteSpace = true }.Convert(text) : text;
    }

    // Outlook ignores white-space styles, so line breaks and indentation become part of the HTML.
    private static string Escape(string text)
    {
        string html = text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        html = Regex.Replace(html, @"^ | (?= )", "&nbsp;", RegexOptions.Multiline);
        return Regex.Replace(html, @"\r?\n", "<br>\r\n");
    }

    // ---- pictures that the text shows ----------------------------------------------------------------

    private void MarkInline()
    {
        if (string.IsNullOrEmpty(Html) || !_files.Any(f => f.ContentId is not null || f.ContentLocation is not null)) return;
        HashSet<string> used = References(Html);
        foreach (MailAttachment file in _files) file.IsInline = IsUsed(file, used);
    }

    private static bool IsUsed(MailAttachment file, HashSet<string> references) =>
        (!string.IsNullOrEmpty(file.ContentId) && references.Contains("cid:" + file.ContentId)) ||
        (!string.IsNullOrEmpty(file.ContentLocation) && references.Contains(file.ContentLocation));

    private static readonly Regex Reference = new(
        @"(?:\b(?:src|background|srcset|data|poster|xlink:href)\s*=\s*|\burl\(\s*)(?:""(?<u>[^""]*)""|'(?<u>[^']*)'|(?<u>[^\s""'>)]+))|(?<u>cid:[^\s""'<>)]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Every address in the HTML, as written and decoded. A "cid:" counts wherever it is.
    private static HashSet<string> References(string html)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Reference.Matches(html))
        {
            string value = WebUtility.HtmlDecode(m.Groups["u"].Value).Trim();
            if (value.StartsWith("cid:", StringComparison.OrdinalIgnoreCase)) value = "cid:" + value[4..];
            else if (value.Length > 2048) continue;   // data: addresses
            found.Add(value);
            found.Add(Uri.UnescapeDataString(value));
        }
        return found;
    }
}
