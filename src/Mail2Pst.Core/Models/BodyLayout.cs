// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Mail2Pst.Core.Models;

/// <summary>
/// The arrangement of a mail's parts. A PST holds one text, one HTML body and a list of files, so mail that is
/// built in another way than <see cref="Usual"/> carries this small note for the way back. It says which piece
/// of the body or which file each part is, and copies only what the PST has no place for: another alternative.
/// It names each text and file that it is about, so a later edit always wins, see <see cref="EditedLayout"/>.
/// <example><c>4;digest;text,html,file;mixed(t0+20,0,t22+9)</c>: text, the first file, more text.</example>
/// </summary>
internal static class BodyLayout
{
    /// <summary>Private to the store like <see cref="Parsing.Mime.KeptSource"/>, because it can hold a text that Outlook does not show.</summary>
    internal const PSTFileFormat.PropertyID Property = (PSTFileFormat.PropertyID)0x6611;
    /// <summary>End of a Content-ID that the mail did not have, made to show a picture at its place.</summary>
    internal const string GeneratedId = "@generated.continumail";
    internal static bool IsGenerated(string? id) => id is not null && Regex.IsMatch(id, @"^image\d+@generated\.continumail$", RegexOptions.CultureInvariant);
    private const int MaxDepth = 100;

    /// <summary>A related group that does not state its type parameter, as RFC 2387 asks for.</summary>
    internal const string RelatedWithoutType = "related.n";

    internal abstract record Node
    {
        /// <summary>What else the part says about itself, see <see cref="Parsing.Mime.PartFields"/>.</summary>
        internal string? Fields { get; init; }
    }
    /// <param name="Preamble">The text in front of the first part, for programs that cannot read parts.</param>
    /// <param name="Epilogue">The text after the last part.</param>
    internal sealed record Group(string Subtype, IReadOnlyList<Node> Parts, string? Preamble = null, string? Epilogue = null) : Node;
    /// <summary>A piece of the plain or HTML body. No length means all of it. The name is the file name that the part had.</summary>
    internal sealed record Text(bool Html, int Start = 0, int? Length = null, bool Inline = false, string? Name = null) : Node
    {
        /// <summary>The text is a whole group that no program can divide into its parts, see <see cref="Parsing.Mime.UndividedMail"/>.</summary>
        internal string? Undivided { get; init; }
    }
    /// <param name="Index">Place in the list of files.</param>
    /// <param name="Disposition">Null for the usual one: inline for a picture in the text, attachment for the rest.</param>
    /// <param name="Unnamed">The mail gave no name, so the one in the PST was made up.</param>
    /// <param name="Whole">The file is the part itself, with its header fields.</param>
    /// <param name="Generated">Only set if the converter supplied the Content-ID.</param>
    /// <param name="Original">The part as Thunderbird left it, when it took the file out of the mail.</param>
    internal sealed record File(int Index, FileDisposition? Disposition = null, bool Unnamed = false, bool Whole = false, bool Generated = false, string? Original = null) : Node
    {
        /// <summary>It was a picture in the text when the note was written. Known after <see cref="Read"/>.</summary>
        internal bool WasInline { get; init; }
    }

    /// <summary>What stands for the bytes of a file that the mail only links to.</summary>
    internal static byte[] LinkHash(string link) => SHA256.HashData(Encoding.UTF8.GetBytes("link " + link));

    internal const char InlineMark = 'i';
    /// <summary>The last character says whether it is a picture in the text, which an edit of the text can change.</summary>
    internal static string FileIdentity(string name, string? type, string? id, string? location, string? charset, bool inline, byte[] hash) =>
        Hash([System.Text.Json.JsonSerializer.Serialize(new object?[] { name, type, Filled(id), Filled(location), Filled(charset), hash })]) + (inline ? InlineMark : 'f');

    /// <summary>An attached mail counts with its place and the name that the source gave it. Its own content is proven by itself.</summary>
    internal static string MailIdentity(string? name, string? id) => FileIdentity(name ?? "", null, id?.Trim().Trim('<', '>'), null, null, false, []);

    // The PST does not get an empty field.
    private static string? Filled(string? value) => string.IsNullOrEmpty(value) ? null : value;

    internal static IEnumerable<File> Files(Node? node) => node switch
    {
        Group group => group.Parts.SelectMany(Files),
        File file => [file],
        _ => []
    };
    internal enum FileDisposition { None = 'n', Inline = 'i', Attachment = 'a' }
    /// <summary>A whole part with its headers, one character for each byte.</summary>
    internal sealed record Raw(string Content) : Node;
    /// <summary>A signed or encrypted part, byte for byte, see <see cref="Parsing.Mime.ProtectedMail"/>.</summary>
    /// <param name="First">Place in the list of the first file that is in the part.</param>
    /// <param name="Count">So many files are in it.</param>
    internal sealed record Exact(string Content, int First, int Count, IReadOnlyList<Hole> Holes) : Node;
    /// <summary>Here belongs the content of a file, in Base64 with so many characters in a line, or as it is with 0.</summary>
    internal readonly record struct Hole(int At, int File, int Line);

    internal static IEnumerable<Raw> Raws(Node? node) => node switch { Group group => group.Parts.SelectMany(Raws), Raw raw => [raw], _ => [] };
    internal static IEnumerable<Exact> Exacts(Node? node) => node switch { Group group => group.Parts.SelectMany(Exacts), Exact exact => [exact], _ => [] };
    /// <summary>The arrangement in the note, whether it still fits or not.</summary>
    internal static Node? TreeOf(string? layout) => layout?.Split(';', 4) is [Version, _, _, var tree] ? Parse(tree) : null;

    private const string Version = "4";
    internal static string Note(string? text, string? html, IEnumerable<string> files, string tree)
    {
        string about = string.Join(',', files.Prepend(Hash([html ?? ""])).Prepend(Hash([text ?? ""])));
        return $"{Version};{Hash([about, tree])};{about};{tree}";
    }

    internal static string Digest(string? text, string? html) => Hash([text ?? "", html ?? ""]);
    private static string Hash(IEnumerable<string> values)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string value in values)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(value));
            hash.AppendData([0]);
        }
        return Convert.ToHexString(hash.GetHashAndReset(), 0, 16);
    }

    /// <summary>What an export makes of a mail without a note.</summary>
    internal static Node Usual(string? text, string? html, IReadOnlyList<bool> inlineFiles)
    {
        bool showHtml = html is not null && (html.Length > 0 || string.IsNullOrWhiteSpace(text));
        Node body = showHtml && !string.IsNullOrEmpty(text)
            ? new Group("alternative", [new Text(false), new Text(true)]) : new Text(showHtml);
        foreach (bool inline in new[] { true, false })
        {
            var files = Enumerable.Range(0, inlineFiles.Count).Where(i => inlineFiles[i] == inline).Select(i => (Node)new File(i)).ToList();
            if (files.Count > 0) body = new Group(inline ? "related" : "mixed", files.Prepend(body).ToList());
        }
        return body;
    }

    internal static string Write(Node root)
    {
        var tree = new StringBuilder();
        var raw = new StringBuilder();
        Add(root);
        return tree.ToString() + (raw.Length > 0 ? "\n" + raw : string.Empty);

        void AddCopy(char kind, string? text)
        {
            if (text is null) return;
            tree.Append(kind).Append(text.Length);
            raw.Append(text);
        }

        void Add(Node node)
        {
            switch (node)
            {
                case File file:
                    tree.Append(file.Index);
                    if (file.Disposition is { } disposition) tree.Append((char)disposition);
                    if (file.Unnamed) tree.Append('u');
                    if (file.Whole) tree.Append('w');
                    if (file.Generated) tree.Append('g');
                    if (file.Original is { } original)
                    {
                        tree.Append('o').Append(original.Length);
                        raw.Append(original);
                    }
                    break;
                case Text text:
                    tree.Append(text.Html ? 'h' : 't');
                    if (text.Length is { } length) tree.Append(text.Start).Append('+').Append(length);
                    if (text.Inline) tree.Append('i');
                    if (text.Name is { Length: > 0 } name)
                    {
                        tree.Append('n').Append(name.Length);
                        raw.Append(name);
                    }
                    AddCopy('d', text.Undivided);
                    break;
                case Raw part:
                    tree.Append('r').Append(part.Content.Length);
                    raw.Append(part.Content);
                    break;
                case Exact exact:
                    tree.Append('b').Append(exact.Content.Length).Append('f').Append(exact.First).Append('+').Append(exact.Count);
                    foreach (var (at, file, line) in exact.Holes) tree.Append(':').Append(at).Append('.').Append(file).Append('.').Append(line);
                    raw.Append(exact.Content);
                    break;
                case Group group:
                    tree.Append(group.Subtype).Append('(');
                    for (int i = 0; i < group.Parts.Count; i++)
                    {
                        if (i > 0) tree.Append(',');
                        Add(group.Parts[i]);
                    }
                    tree.Append(')');
                    AddCopy('p', group.Preamble);
                    AddCopy('e', group.Epilogue);
                    break;
            }
            AddCopy('x', node.Fields);
        }
    }

    internal static bool HasFields(Node node) => node.Fields is not null || node is Group group && (group.Preamble ?? group.Epilogue) is not null || node is Group { Parts: var parts } && parts.Any(HasFields);

    /// <summary>Whether a text has header fields of its own. How its lines are broken is not about what it says.</summary>
    internal static bool SaysMoreAboutTexts(Node node) => node is Text { Fields: { } fields } ? Parsing.Mime.PartFields.Without(fields, "format", "delsp") is not null : node is Group group && group.Parts.Any(SaysMoreAboutTexts);

    internal static bool HasRaw(Node? node) => node is Raw || (node is Group group && group.Parts.Any(HasRaw));

    /// <summary>Whether the parts that the note holds are the text that Outlook shows, and no other version of it.</summary>
    internal static bool ShowsItsCopies(string? layout)
    {
        if (TreeOf(layout) is not { } root || HasText(root)) return false;
        List<Raw> copies = Raws(root).ToList();
        return copies.Count > 0 && copies.All(c => { using MimeKit.MimeEntity part = Parsing.Mime.PartFields.Load(c.Content); return part is MimeKit.TextPart text && Parsing.Mime.BodyMapper.IsOtherText(text); });

        static bool HasText(Node node) => node is Text || node is Group group && group.Parts.Any(HasText);
    }

    /// <summary>The arrangement for the content of today. Null when the note is damaged.</summary>
    /// <param name="made">Whether something else is made from the text and has to be made again when it changes, like the calendar text of a meeting.</param>
    /// <param name="less">See <see cref="EditedLayout.Fit"/>.</param>
    internal static Node? Read(string layout, string? plain, string? html, IReadOnlyList<string> files, bool made, out bool less)
    {
        less = false;
        if (layout.Split(';', 4) is not [Version, var digest, var about, var tree] || digest != Hash([about, tree]) || about.Split(',') is not [var text, var web, .. var was] ||
            was.Contains("") || Parse(tree) is not { } root) return null;
        bool textKept = text == Hash([plain ?? ""]) && web == Hash([html ?? ""]);
        if (textKept && was.SequenceEqual(files)) return root;
        if (made && !textKept) return null;
        return EditedLayout.Fit(Known(root), was, files, textKept, plain, html, out less);

        Node Known(Node node) => node switch
        {
            Group group => group with { Parts = group.Parts.Select(Known).ToList() },
            File file when file.Index < was.Length => file with { WasInline = was[file.Index][^1] == InlineMark },
            _ => node,
        };
    }

    /// <summary>False only when the note surely has no copy of a part in it.</summary>
    internal static bool MayHaveRaw(string layout) =>
        !Parsing.Mime.ProtectedMail.IsNote(layout) && (layout.Split(';', 4) is not [Version, _, _, var tree] || Parse(tree) is not { } root || HasRaw(root));

    private static readonly Regex Token = new(@"\G(?:(?<group>[A-Za-z][A-Za-z0-9.-]*)\(|(?<body>[th])(?:(?<start>\d+)\+(?<length>\d+))?(?<inline>i)?(?:n(?<name>\d+))?(?:d(?<undivided>\d+))?|r(?<raw>\d+)|b(?<exact>\d+)f(?<first>\d+)\+(?<count>\d+)(?::(?<hole>\d+\.\d+\.\d+))*|(?<file>\d+)(?<how>[nia])?(?<unnamed>u)?(?<whole>w)?(?<generated>g)?(?:o(?<original>\d+))?)",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);

    private static readonly Regex Extra = new(@"\G(?:p(?<before>\d+))?(?:e(?<after>\d+))?(?:x(?<fields>\d+))?", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);

    private static Node? Parse(string value)
    {
        int newline = value.IndexOf('\n');
        string tree = newline < 0 ? value : value[..newline];
        int at = 0, copied = newline < 0 ? value.Length : newline + 1;
        Node? root = Next(0);
        return at == tree.Length && copied == value.Length && OwnFiles(root) ? root : null;

        // A file can only be in one protected part. Anything else would make a reader go through the same file again and again.
        static bool OwnFiles(Node? root)
        {
            long end = 0;
            foreach (Exact exact in Exacts(root).Where(e => e.Count > 0).OrderBy(e => e.First))
            {
                if (exact.First < end) return false;
                end = exact.First + (long)exact.Count;
            }
            return true;
        }

        string? Copy(ReadOnlySpan<char> length)
        {
            if (!int.TryParse(length, out int size) || size > value.Length - copied) return null;
            copied += size;
            return value.Substring(copied - size, size);
        }

        Node? Next(int depth)
        {
            if (Part(depth) is not { } node) return null;
            Match m = Extra.Match(tree, at);
            at += m.Length;
            string? before = null, after = null, fields = null;
            if (m.Groups["before"].Success && (before = Copy(m.Groups["before"].ValueSpan)) is null ||
                m.Groups["after"].Success && (after = Copy(m.Groups["after"].ValueSpan)) is null ||
                m.Groups["fields"].Success && (fields = Copy(m.Groups["fields"].ValueSpan)) is null) return null;
            if (node is Group group) node = group with { Preamble = before, Epilogue = after };
            return fields is null ? node : node with { Fields = fields };
        }

        Node? Part(int depth)
        {
            Match m = Token.Match(tree, at);
            if (!m.Success || depth > MaxDepth) return null;
            at += m.Length;
            if (m.Groups["body"].Success)
            {
                bool html = m.ValueSpan[0] == 'h';
                bool inline = m.Groups["inline"].Success;
                string? name = null;
                if (m.Groups["name"].Success && (name = Copy(m.Groups["name"].ValueSpan)) is null) return null;
                string? undivided = null;
                if (m.Groups["undivided"].Success && (undivided = Copy(m.Groups["undivided"].ValueSpan)) is null) return null;
                if (!m.Groups["start"].Success) return new Text(html, Inline: inline, Name: name) { Undivided = undivided };
                return int.TryParse(m.Groups["start"].ValueSpan, out int from) && int.TryParse(m.Groups["length"].ValueSpan, out int length)
                    ? new Text(html, from, length, inline, name) { Undivided = undivided } : null;
            }
            string? original = null;
            if (m.Groups["original"].Success && (original = Copy(m.Groups["original"].ValueSpan)) is null) return null;
            if (m.Groups["file"].Success)
                return int.TryParse(m.Groups["file"].ValueSpan, out int index)
                    ? new File(index, m.Groups["how"].Success ? (FileDisposition)m.Groups["how"].ValueSpan[0] : null, m.Groups["unnamed"].Success, m.Groups["whole"].Success, m.Groups["generated"].Success, original) : null;
            if (m.Groups["raw"].Success)
                return Copy(m.Groups["raw"].ValueSpan) is { } whole ? new Raw(whole) : null;
            if (m.Groups["exact"].Success)
            {
                var holes = new List<Hole>();
                foreach (Capture c in m.Groups["hole"].Captures)
                {
                    string[] n = c.Value.Split('.');
                    if (!int.TryParse(n[0], out int place) || !int.TryParse(n[1], out int file) || !int.TryParse(n[2], out int line)) return null;
                    holes.Add(new(place, file, line));
                }
                return int.TryParse(m.Groups["first"].ValueSpan, out int first) && int.TryParse(m.Groups["count"].ValueSpan, out int count) &&
                    Copy(m.Groups["exact"].ValueSpan) is { } all ? new Exact(all, first, count, holes) : null;
            }
            var parts = new List<Node>();
            do
            {
                if (Next(depth + 1) is not { } part) return null;
                parts.Add(part);
            } while (at < tree.Length && tree[at] == ',' && at++ >= 0);
            return at < tree.Length && tree[at++] == ')' ? new Group(m.Groups["group"].Value, parts) : null;
        }
    }
}
