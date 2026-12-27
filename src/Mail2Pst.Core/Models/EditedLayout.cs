// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Parsing.Mime;
using static Mail2Pst.Core.Models.BodyLayout;

namespace Mail2Pst.Core.Models;

using File = BodyLayout.File;
using Text = BodyLayout.Text;

/// <summary>
/// The arrangement of a mail that was edited after the conversion. The note says for each text and file which one it was,
/// so an edit only takes away what the note says about the piece that was edited. New text and new files have no word in
/// it and get their usual place.
/// </summary>
internal sealed class EditedLayout
{
    private readonly IReadOnlyList<string> _was, _now;
    private readonly int[] _place;             // where each file of the note is now, or -1
    private readonly bool _sameText;
    private readonly Node? _body;              // the text of today, null without one
    private readonly bool _wholeTexts;         // the texts of the note are the whole text of today, so they keep their places
    private readonly Node? _spot;              // here comes the text of today
    private readonly HashSet<int> _placed = [];
    private readonly Dictionary<int, File> _moved = [];   // what the note says about files that are no longer pictures in the text
    private readonly bool _showsMadeUp;        // the text can show a picture by an ID that the converter made up
    private bool _less, _lessIfChanged;

    private EditedLayout(Node tree, IReadOnlyList<string> was, IReadOnlyList<string> now, bool sameText, string? plain, string? html)
    {
        (_was, _now, _sameText) = (was, now, sameText);
        var free = new Dictionary<string, Queue<int>>();
        for (int i = 0; i < now.Count; i++)
        {
            if (!free.TryGetValue(Content(now[i]), out var places)) free[Content(now[i])] = places = new();
            places.Enqueue(i);
        }
        _place = was.Select(id => free.TryGetValue(Content(id), out var places) && places.TryDequeue(out int at) ? at : -1).ToArray();

        _showsMadeUp = html?.Contains(GeneratedId[1..], StringComparison.OrdinalIgnoreCase) == true;
        List<Text> texts = Texts(tree).ToList();
        // A text that the user emptied is still the text of the mail. Without it a report has no first part.
        _body = !string.IsNullOrEmpty(plain) || !string.IsNullOrEmpty(html) ? Usual(plain, html, [])
            : texts.Count > 0 || Raws(tree).Any(IsText) ? new Text(html is not null) : null;
        _wholeTexts = _body is not null && texts.All(t => t.Length is null) &&
            texts.Select(t => t.Html).Order().SequenceEqual(Texts(_body).Select(t => t.Html).Order());
        if (!_wholeTexts)
            _spot = texts.Find(t => t.Html && Texts(_body).Any(b => b.Html)) ?? texts.FirstOrDefault() ?? (Node?)Raws(tree).FirstOrDefault(IsText);
    }

    /// <param name="was">The files that the note is about, see <see cref="FileIdentity"/>.</param>
    /// <param name="now">The files of the mail. Each of them is once in the result.</param>
    /// <param name="less">The note said something about a text or file that was changed, and that is not in the result.</param>
    /// <returns>Null when the note is of no use any more.</returns>
    internal static Node? Fit(Node tree, IReadOnlyList<string> was, IReadOnlyList<string> now, bool sameText, string? plain, string? html, out bool less)
    {
        less = false;
        // Whatever was edited, the text that Outlook shows must be seen. In a group without parts Thunderbird would hide it.
        if (tree is Text { Undivided: not null } own) tree = own with { Undivided = null, Fields = null };
        // Thunderbird decrypts a mail that is encrypted as a whole. Inside of another one it shows nothing of it, so its files must be files.
        if (tree is Exact all && IsEncrypted(all) || tree is Group { Subtype: "encrypted" }) return null;
        // HTML that was joined from several texts can show pictures between them. The note does not know that part of it.
        if (sameText && !string.IsNullOrEmpty(html) && !ShowsHtml(tree) && (was.Except(now).Any() || now.Except(was).Any(id => id[^1] == InlineMark))) sameText = false;
        // The text of a signed part is only in its copy. Without the copy it comes from the text of the mail.
        if (sameText && Exacts(tree).Any(e => !IsEncrypted(e) && !Enumerable.Range(e.First, e.Count).All(i => i < was.Count && i < now.Count && Content(was[i]) == Content(now[i])))) sameText = false;
        var fit = new EditedLayout(tree, was, now, sameText, plain, html);
        Node? root = fit.Walk(tree, versions: false);
        if (!sameText && !fit._wholeTexts && fit._body is { } body && fit._spot is null) root = root is null ? body : InFront(body, root);
        // Nothing is said about a file that was only removed. One that was changed looks like another one.
        less = fit._less || fit._lessIfChanged && fit._placed.Count + fit._moved.Count < now.Count;
        Node? whole = fit.WithNewFiles(root ?? fit._body);
        if (whole is null || PartFields.OfWholeMail(whole.Fields) is var fields && fields == whole.Fields) return whole;
        less = true;
        return whole with { Fields = fields };
    }

    // The last character is not about the content, see FileIdentity.
    private static string Content(string id) => id[..^1];
    private bool IsInline(int file) => _now[file][^1] == InlineMark;

    private static IEnumerable<Text> Texts(Node? node) => node switch { Group group => group.Parts.SelectMany(Texts), Text text => [text], _ => [] };

    private static bool ShowsHtml(Node node) => Texts(node).Any(t => t is { Html: true, Length: null }) || Raws(node).Any(IsText) || Exacts(node).Any();

    private static bool IsText(Raw raw)
    {
        using MimeKit.MimeEntity part = PartFields.Load(raw.Content);
        return part is MimeKit.TextPart;
    }

    /// <summary>Null when it is gone.</summary>
    /// <param name="versions">It is one of several versions of the same text.</param>
    private Node? Walk(Node node, bool versions)
    {
        switch (node)
        {
            case Text or Raw when _sameText: return node;
            case Text text when _wholeTexts:
                _less |= SaysMoreAboutTexts(text);
                return text with { Fields = null };
            case Text text when text.Name is not null || SaysMoreAboutTexts(text):
                _less = true;
                return ReferenceEquals(node, _spot) ? _body : null;
            case Raw raw when ReferenceEquals(node, _spot):
                // The parameters of its type say nothing about a text of another type.
                using (MimeKit.MimeEntity part = PartFields.Load(raw.Content)) _less |= part.Headers.Any(h => PartFields.IsKept(h, file: false));
                return _body;
            case Text when ReferenceEquals(node, _spot): return _body;
            case Text: return null;
            // Another version of a text that is no longer there. Other parts have nothing to do with the text.
            case Raw raw: return versions || IsText(raw) ? null : raw;
            case File file:
                if (file.Index >= _place.Length || _place[file.Index] is not (>= 0 and var at))
                {
                    bool said = (file.Fields ?? file.Original) is not null || file.Disposition is not null;
                    _lessIfChanged |= said;
                    // Of equal files nobody knows which one was removed.
                    _less |= said && file.Index < _was.Count && _now.Any(id => Content(id) == Content(_was[file.Index]));
                    return null;
                }
                bool moved = IsInline(at) != file.WasInline, needsId = file.Generated && !_sameText && _showsMadeUp;
                // No longer a picture in the text, or the text shows it by an ID now. That works only beside the text.
                if (moved && !IsInline(at) || needsId)
                {
                    _moved[at] = file with { Index = at, Disposition = null, Generated = file.Generated && !needsId };
                    return null;
                }
                _placed.Add(at);
                return file with
                {
                    Index = at,
                    Disposition = moved ? null : file.Disposition,
                };
            case Exact exact:
                // The text that was signed is not the one of today. What is encrypted was never shown as text.
                if (!_sameText && !IsEncrypted(exact) || !Enumerable.Range(exact.First, exact.Count).All(i => i < _place.Length && _place[i] == i)) return null;
                _placed.UnionWith(Enumerable.Range(exact.First, exact.Count));
                return exact;
            case Group group:
                List<Node?> all = group.Parts.Select(p => Walk(p, versions || group.Subtype == "alternative")).ToList();
                List<Node> parts = all.OfType<Node>().ToList();
                bool lost = parts.Count < all.Count;
                bool speaks = (group.Fields ?? group.Preamble ?? group.Epilogue) is not null;
                if (parts.Count == 0)
                {
                    _less |= speaks && Texts(group).Any();
                    return null;
                }
                if (lost && parts.Count == 1)
                {
                    _less |= speaks;
                    return parts[0];
                }
                return group.Subtype switch
                {
                    "signed" or "encrypted" when lost || !_sameText => Mixed(group, parts),
                    "report" when all[0] is null || all.Count > 1 && all[1] is null => Mixed(group, parts),
                    "related" or RelatedWithoutType when !_sameText => group with { Parts = parts, Fields = PartFields.Without(group.Fields, "type", "start", "start-info") },
                    _ => group with { Parts = parts },
                };
            default: throw new InvalidOperationException();
        }
    }

    private static Group Mixed(Group group, List<Node> parts) =>
        group with { Subtype = "mixed", Parts = parts, Fields = PartFields.Without(group.Fields, "report-type", "protocol", "micalg") };

    private static bool IsEncrypted(Exact exact)
    {
        int end = exact.Content.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        using MimeKit.MimeEntity part = PartFields.Load(end < 0 ? exact.Content : exact.Content[..(end + 4)]);
        return part.ContentType.IsMimeType("multipart", "encrypted");
    }

    private static Node InFront(Node first, Node rest) =>
        rest is Group { Subtype: "mixed" } group ? group with { Parts = group.Parts.Prepend(first).ToList() } : new Group("mixed", [first, rest]);

    private Node? WithNewFiles(Node? root)
    {
        ILookup<bool, Node> added = Enumerable.Range(0, _now.Count).Where(i => !_placed.Contains(i)).ToLookup(IsInline, i => (Node)(_moved.GetValueOrDefault(i) ?? new File(i)));
        List<Node> pictures = added[true].ToList(), others = added[false].ToList();
        if (pictures.Count > 0 && root is not null)
        {
            if (BesideHtml(root, pictures) is { } with) root = with;
            else others = added.SelectMany(g => g).OrderBy(n => ((File)n).Index).ToList();
        }
        else others.InsertRange(0, pictures);
        if (others.Count == 0) return root;
        if (root is null) return others.Count == 1 ? others[0] : new Group("mixed", others);
        // A report inside of another group is no report to a mail program.
        return root is Group { Subtype: "mixed" or "report" } group ? group with { Parts = group.Parts.Concat(others).ToList() } : new Group("mixed", others.Prepend(root).ToList());
    }

    // Null when there is no HTML that can show them.
    private static Node? BesideHtml(Node node, List<Node> pictures)
    {
        if (node is Text { Html: true }) return new Group("related", pictures.Prepend(node).ToList());
        if (node is not Group group || !Texts(node).Any(t => t.Html)) return null;
        if (group.Subtype is "related" or RelatedWithoutType) return group with { Parts = group.Parts.Concat(pictures).ToList() };
        var parts = group.Parts.ToList();
        for (int i = 0; i < parts.Count; i++)
            if (BesideHtml(parts[i], pictures) is { } with)
            {
                parts[i] = with;
                return group with { Parts = parts };
            }
        return null;
    }
}
