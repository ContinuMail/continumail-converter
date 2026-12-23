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
/// It holds as long as <see cref="Digest"/> does, so a later edit always wins.
/// <example><c>1;digest;mixed(t0+20,0,t22+9)</c>: text, the first file, more text.</example>
/// </summary>
internal static class BodyLayout
{
    internal const string PropertyName = "ContinuMailLayout";
    /// <summary>End of a Content-ID that the mail did not have, made to show a picture at its place.</summary>
    internal const string GeneratedId = "@generated.continumail";
    private const int MaxDepth = 100;

    /// <summary>A related group that does not state its type parameter, as RFC 2387 asks for.</summary>
    internal const string RelatedWithoutType = "related.n";

    internal abstract record Node;
    internal sealed record Group(string Subtype, IReadOnlyList<Node> Parts) : Node;
    /// <summary>A piece of the plain or HTML body. No length means all of it. The name is the file name that the part had.</summary>
    internal sealed record Text(bool Html, int Start = 0, int? Length = null, bool Inline = false, string? Name = null) : Node;
    /// <param name="Index">Place in the list of files.</param>
    /// <param name="Disposition">Null for the usual one: inline for a picture in the text, attachment for the rest.</param>
    /// <param name="Unnamed">The mail gave no name, so the one in the PST was made up.</param>
    internal sealed record File(int Index, FileDisposition? Disposition = null, bool Unnamed = false) : Node;
    internal enum FileDisposition { None = 'n', Inline = 'i', Attachment = 'a' }
    /// <summary>A whole part with its headers, one character for each byte.</summary>
    internal sealed record Raw(string Content) : Node;

    internal static string Digest(string? text, string? html, IEnumerable<string> files)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string value in files.Prepend(html ?? string.Empty).Prepend(text ?? string.Empty))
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

    internal static string Write(string digest, Node root)
    {
        var tree = new StringBuilder();
        var raw = new StringBuilder();
        Add(root);
        return $"1;{digest};{tree}" + (raw.Length > 0 ? "\n" + raw : string.Empty);

        void Add(Node node)
        {
            switch (node)
            {
                case File file:
                    tree.Append(file.Index);
                    if (file.Disposition is { } disposition) tree.Append((char)disposition);
                    if (file.Unnamed) tree.Append('u');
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
                    break;
                case Raw part:
                    tree.Append('r').Append(part.Content.Length);
                    raw.Append(part.Content);
                    break;
                case Group group:
                    tree.Append(group.Subtype).Append('(');
                    for (int i = 0; i < group.Parts.Count; i++)
                    {
                        if (i > 0) tree.Append(',');
                        Add(group.Parts[i]);
                    }
                    tree.Append(')');
                    break;
            }
        }
    }

    internal static bool HasRaw(Node node) => node is Raw || (node is Group group && group.Parts.Any(HasRaw));

    /// <summary>Null when the note is damaged or was written for other content.</summary>
    internal static Node? Read(string layout, string digest)
    {
        string start = $"1;{digest};";
        return layout.StartsWith(start, StringComparison.Ordinal) ? Parse(layout[start.Length..]) : null;
    }

    /// <summary>False only when the note surely has no copy of a part in it.</summary>
    internal static bool MayHaveRaw(string layout) =>
        layout.Split(';', 3) is not ["1", _, var tree] || Parse(tree) is not { } root || HasRaw(root);

    private static readonly Regex Token = new(@"\G(?:(?<group>[A-Za-z][A-Za-z0-9.-]*)\(|(?<body>[th])(?:(?<start>\d+)\+(?<length>\d+))?(?<inline>i)?(?:n(?<name>\d+))?|r(?<raw>\d+)|(?<file>\d+)(?<how>[nia])?(?<unnamed>u)?)",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture);

    private static Node? Parse(string value)
    {
        int newline = value.IndexOf('\n');
        string tree = newline < 0 ? value : value[..newline];
        int at = 0, copied = newline < 0 ? value.Length : newline + 1;
        Node? root = Next(0);
        return at == tree.Length && copied == value.Length ? root : null;

        string? Copy(ReadOnlySpan<char> length)
        {
            if (!int.TryParse(length, out int size) || size > value.Length - copied) return null;
            copied += size;
            return value.Substring(copied - size, size);
        }

        Node? Next(int depth)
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
                if (!m.Groups["start"].Success) return new Text(html, Inline: inline, Name: name);
                return int.TryParse(m.Groups["start"].ValueSpan, out int from) && int.TryParse(m.Groups["length"].ValueSpan, out int length)
                    ? new Text(html, from, length, inline, name) : null;
            }
            if (m.Groups["file"].Success)
                return int.TryParse(m.Groups["file"].ValueSpan, out int index)
                    ? new File(index, m.Groups["how"].Success ? (FileDisposition)m.Groups["how"].ValueSpan[0] : null, m.Groups["unnamed"].Success) : null;
            if (m.Groups["raw"].Success)
                return Copy(m.Groups["raw"].ValueSpan) is { } whole ? new Raw(whole) : null;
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
