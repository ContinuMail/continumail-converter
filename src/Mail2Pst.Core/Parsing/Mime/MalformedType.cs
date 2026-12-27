// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>
/// The parser takes a part whose type it cannot read for a file. Thunderbird shows it as plain text when the type is
/// empty, "text", or begins with "text/", as old programs wrote it. So do we, or the mail would arrive without its text.
/// </summary>
internal static class MalformedType
{
    private static readonly Regex Text = new(@"^(?<type>\s*(?:text(?:[\s,/][^;]*)?)?)(?<rest>;.*)?$", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    // The library has no place for a type that it cannot read.
    private static readonly ConditionalWeakTable<MimeEntity, string> Spelled = new();

    /// <summary>The type of a part as it was written, without what stands behind it. Null when it is an ordinary one.</summary>
    internal static string? SpellingOf(MimeEntity part) => Spelled.TryGetValue(part, out string? spelling) ? spelling : null;
    internal static void Spell(MimeEntity part, string spelling)
    {
        // A character set in it would be a second one, because the text is written again.
        if (spelling.Contains('=')) spelling = Regex.Match(spelling, @"^\s*[^\s,;]*").Value;
        spelling = Regex.Replace(spelling, @"\s+", " ").Trim();
        if (!spelling.Contains(';') && !Regex.IsMatch(spelling, "^[^ /]+/[^ /]+$")) Spelled.AddOrUpdate(part, spelling);
    }

    /// <returns>Whether any part has such a type.</returns>
    internal static bool Repair(MimeMessage mime)
    {
        if (mime.Body is Multipart group) return Repair(group, 0);
        if (AsText(mime.Body) is not { } text) return IsUnknown(mime.Body);
        mime.Body = text;
        return true;
    }

    private static bool Repair(Multipart group, int depth)
    {
        bool any = false;
        for (int i = 0; i < group.Count; i++)
            if (group[i] is Multipart below) any |= depth < 100 && Repair(below, depth + 1);
            else if (AsText(group[i]) is { } text) { group[i] = text; any = true; }
            else any |= IsUnknown(group[i]);
        return any;
    }

    // Such as "pdf". It stays a file of no known type. One with a dot before the slash is no such type: the library cannot read it, but we do.
    private static bool IsUnknown(MimeEntity? entity)
    {
        if (entity is not MimePart || TypeOf(entity) is not { } type || ContentType.TryParse(type.RawValue, out _) || StatedType.Read(type.Value) is not null) return false;
        Spell(entity, Encoding.Latin1.GetString(type.RawValue).Split(';')[0]);
        return true;
    }

    private static Header? TypeOf(MimeEntity part) => part.Headers.FirstOrDefault(h => h.Id == HeaderId.ContentType);

    /// <summary>Writes the types as they were. The last thing before the mail is written, because the library cannot read them.</summary>
    internal static void Write(MimeEntity? entity)
    {
        if (entity is Multipart group) foreach (MimeEntity part in group) Write(part);
        else if (entity is not null && SpellingOf(entity) is { } spelling)
        {
            string now = entity.Headers.Contains(HeaderId.ContentType) ? entity.ContentType.ToString(Encoding.UTF8, true) : "";
            var header = new Header(HeaderId.ContentType, "text/plain");
            header.SetRawValue(Encoding.Latin1.GetBytes($" {spelling}{(now.IndexOf(';') is >= 0 and var at ? now[at..].TrimEnd() : "")}\r\n"));
            entity.Headers.Replace(header);
        }
    }

    private static TextPart? AsText(MimeEntity? entity)
    {
        // The parser knows the main type of a TextPart. Only "text/plain/…" is still not read as the plain text that it is.
        if (entity is not MimePart part || part is TextPart && !part.ContentType.MediaSubtype.StartsWith("plain/", System.StringComparison.OrdinalIgnoreCase)) return null;
        if (TypeOf(part) is not { } type || Text.Match(Encoding.Latin1.GetString(type.RawValue)) is not { Success: true } match) return null;

        var text = new TextPart("plain");
        if (ContentType.TryParse("text/plain" + match.Groups["rest"].Value.TrimEnd(), out ContentType? read))
            foreach (Parameter parameter in read.Parameters) text.ContentType.Parameters.Add(parameter.Name, parameter.Value);
        foreach (Header header in part.Headers)
            if (header.Id != HeaderId.ContentType) text.Headers.Add(header.Clone());
        text.Content = part.Content;
        Spell(text, match.Groups["type"].Value);
        return text;
    }
}
