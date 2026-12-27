// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using MimeKit;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>
/// What a part of a mail says about itself and a PST has no place for: "format=flowed", a description, dates of a file,
/// the ID of a text. It is kept as header lines in the note about the arrangement, see <see cref="Models.BodyLayout"/>.
/// A type or disposition of "x" there stands for the one that the part has anyway.
/// </summary>
internal static class PartFields
{
    private const string Same = "x";

    /// <param name="top">The header fields of the mail itself are stored with the mail.</param>
    /// <param name="file">The PST has the ID and the place of a file.</param>
    /// <param name="sameType">False for a group that comes back as an ordinary one.</param>
    internal static string? Of(MimeEntity part, bool top, bool file, bool sameType = true)
    {
        var lines = new StringBuilder();
        var type = new ContentType(Same, Same);
        if (sameType) foreach (Parameter p in part.ContentType.Parameters) if (IsKept(part, p)) type.Parameters.Add(p.Name, p.Value);
        if (type.Parameters.Count > 0) lines.Append(type.ToString(Encoding.UTF8, true)).Append("\r\n");
        if (part.ContentDisposition is { } said)
        {
            bool whole = part is Multipart or MessagePart || !IsUsual(said);
            var disposition = new ContentDisposition(whole ? said.Disposition : Same);
            foreach (Parameter p in said.Parameters) if (whole || !p.Name.Equals("filename", StringComparison.OrdinalIgnoreCase)) disposition.Parameters.Add(p.Name, p.Value);
            if (whole || disposition.Parameters.Count > 0) lines.Append(disposition.ToString(Encoding.UTF8, true)).Append("\r\n");
        }
        file &= part is not MessagePart;
        if (!top) foreach (Header header in part.Headers) if (IsKept(header, file) || file && IsPlace(header) && !IsStored(part, header)) lines.Append(LineOf(header));
        if (MalformedType.SpellingOf(part) is { } spelling) lines.Append(Spelling).Append(": ").Append(spelling).Append("\r\n");
        return lines.Length > 0 ? lines.ToString() : null;
    }

    /// <summary>The type as it was written, when no program can read it.</summary>
    private const string Spelling = "X-Mozilla-Type";
    internal static string? SpellingIn(MimeEntity said) => said.Headers.FirstOrDefault(h => h.Field == Spelling) is { } line ? Encoding.Latin1.GetString(line.RawValue).Trim() : null;

    /// <summary>The same lines without some parameters of the type. Null when nothing is left.</summary>
    internal static string? Without(string? fields, params string[] parameters)
    {
        if (fields is null) return null;
        using MimeEntity said = Parse(fields);
        if (!parameters.Any(p => said.ContentType.Parameters.Contains(p))) return fields;
        foreach (string name in parameters) said.ContentType.Parameters.Remove(name);
        var lines = new StringBuilder();
        if (said.ContentType.Parameters.Count > 0) lines.Append(said.ContentType.ToString(Encoding.UTF8, true)).Append("\r\n");
        foreach (Header header in said.Headers.Where(h => h.Id != HeaderId.ContentType && !h.Field.Equals("X-Mozilla-Start", StringComparison.OrdinalIgnoreCase))) lines.Append(LineOf(header));
        return lines.Length > 0 ? lines.ToString() : null;
    }

    /// <summary>The lines that a part may have when it is the whole mail. The others would be fields of the mail.</summary>
    internal static string? OfWholeMail(string? fields)
    {
        if (fields is null) return null;
        using MimeEntity said = Parse(fields);
        string lines = string.Concat(said.Headers.Where(h => h.Field.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)).Select(LineOf));
        return lines.Length > 0 ? lines : null;
    }

    /// <summary>The way back makes one of these two by itself.</summary>
    internal static bool IsUsual(ContentDisposition disposition) =>
        disposition.Disposition.ToLowerInvariant() is ContentDisposition.Attachment or ContentDisposition.Inline;

    /// <summary>Whether a parameter of the type is lost without the note.</summary>
    internal static bool IsKept(MimeEntity part, Parameter parameter) => parameter.Name.ToLowerInvariant() switch
    {
        "boundary" => false,
        "charset" => part is not TextPart,   // text is written again in UTF-8, and a text file has its own place for it
        "name" => part is MessagePart || part.ContentDisposition?.FileName is { Length: > 0 } other && other != parameter.Value,
        // The way back takes the type of the first part.
        "type" => part is not MultipartRelated { Count: > 0 } related || related.Root != related[0] || related.Root?.ContentType.IsMimeType(parameter.Value.Split('/')[0], parameter.Value.Split('/')[^1]) != true,
        // The stored text has whole lines when the space before a break is no part of it.
        "format" or "delsp" => !(part is TextPart { IsFlowed: true } && part.ContentType.Parameters["delsp"]?.Equals("yes", StringComparison.OrdinalIgnoreCase) == true),
        _ => true,
    };

    internal static bool IsKept(Header header, bool file) => header.Id switch
    {
        HeaderId.ContentType or HeaderId.ContentDisposition or HeaderId.ContentTransferEncoding or HeaderId.ContentLength => false,
        HeaderId.ContentId or HeaderId.ContentLocation or HeaderId.ContentBase => !file || header.Id == HeaderId.ContentBase,
        HeaderId.ContentMd5 => file,   // text is written again
        _ => !header.Field.StartsWith("X-Mozilla-", StringComparison.OrdinalIgnoreCase),
    };

    private static bool IsPlace(Header header) => header.Id is HeaderId.ContentId or HeaderId.ContentLocation;

    /// <summary>Outlook has a place for one ID and one address of a file. The first is there, if it says anything.</summary>
    private static bool IsStored(MimeEntity part, Header header) => part.Headers.First(h => h.Id == header.Id) == header &&
        !string.IsNullOrEmpty(header.Id == HeaderId.ContentId ? Reverse.EscapedLinks.IdOf(part) : Reverse.EscapedLinks.LocationOf(part));

    /// <summary>A line among the header fields that is none, such as one with a space in its name. The parser gives all of it as a name without a value.</summary>
    internal static bool IsNoField(Header header) => header.RawValue.Length == 0 && header.Field.AsSpan().IndexOfAny(" \t\r\n") >= 0;

    /// <summary>The line as it was.</summary>
    internal static string LineOf(Header header)
    {
        string line = IsNoField(header) ? header.Field : header.Field + ":" + Encoding.Latin1.GetString(header.RawValue);
        return line.EndsWith('\n') ? line : line + "\r\n";
    }

    // The parser needs a real field in front. This one is never restored.
    private static MimeEntity Parse(string fields) => Load("X-Mozilla-Start: x\r\n" + fields + "\r\n");

    internal static readonly ParserOptions NoLimit = Options();
    private static ParserOptions Options()
    {
        ParserOptions options = ParserOptions.Default.Clone();
        options.MaxHeaderLength = int.MaxValue / 2;   // the import takes longer fields than the library does by itself
        return options;
    }

    /// <summary>A part out of a note, one character for each byte.</summary>
    internal static MimeEntity Load(string part) => Load(Encoding.Latin1.GetBytes(part));
    /// <summary>The contents stay in the stream, which must stay open.</summary>
    internal static MimeEntity LoadInPlace(Stream part) => new MimeParser(NoLimit, part, MimeFormat.Entity, MimeContentStorage.Source).ParseEntity();
    internal static MimeEntity Load(byte[] part) => MimeEntity.Load(NoLimit, new MemoryStream(part));

    /// <summary>The line without the way it is folded.</summary>
    internal static string Plain(Header header) => string.Join(' ', LineOf(header).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Whether the part has everything that the lines say. Another way of writing it does not count.</summary>
    internal static bool Has(MimeEntity part, string fields)
    {
        using MimeEntity said = Parse(fields);
        var lines = part.Headers.Select(Plain).ToHashSet();
        return (!said.Headers.Contains(HeaderId.ContentType) || said.ContentType.Parameters.All(p => part.ContentType.Parameters[p.Name] == p.Value)) &&
            (said.ContentDisposition is not { } d || part.ContentDisposition is { } own && (d.Disposition == Same || d.Disposition == own.Disposition) && d.Parameters.All(p => own.Parameters[p.Name] == p.Value || IsOldDate(part, p))) &&
            (SpellingIn(said) is not { } spelling || MalformedType.SpellingOf(part) == spelling) &&
            said.Headers.Where(h => IsKept(h, file: false) || h.Id == HeaderId.ContentMd5).All(h => lines.Contains(Plain(h)));
    }

    /// <summary>The library folds and trims the text around the parts when it is set. A group that was read keeps it.</summary>
    internal static Multipart GroupAround(string subtype, string? before, string? after)
    {
        string boundary = "=-" + Guid.NewGuid().ToString("N");
        var group = (Multipart)MimeEntity.Load(NoLimit, new MemoryStream(Encoding.UTF8.GetBytes(
            $"Content-Type: multipart/{subtype}; boundary=\"{boundary}\"\r\n\r\n{before}{(before is null || before.EndsWith('\n') ? "" : "\r\n")}--{boundary}\r\n\r\n\r\n--{boundary}--\r\n{after}")));
        group.Clear();
        return group;
    }

    /// <summary>The file has another date now than the words in the note say.</summary>
    private static bool IsOldDate(MimeEntity part, Parameter said) => said.Name.ToLowerInvariant() is MimeMessageMapper.CreationDate or MimeMessageMapper.ModificationDate
        && part.ContentDisposition?.Parameters[said.Name] is { } own && MimeMessageMapper.FileDate(own) != MimeMessageMapper.FileDate(said.Value);

    internal static void Restore(MimeEntity part, string? fields)
    {
        if (fields is null) return;
        using MimeEntity said = Parse(fields);
        if (said.Headers.Contains(HeaderId.ContentType))
            foreach (Parameter p in said.ContentType.Parameters)
                if (!p.Name.Equals("boundary", StringComparison.OrdinalIgnoreCase) && !(part is TextPart && p.Name.Equals("charset", StringComparison.OrdinalIgnoreCase)))
                    part.ContentType.Parameters[p.Name] = p.Value;
        if (said.ContentDisposition is { } disposition)
        {
            if (disposition.Disposition != Same) (part.ContentDisposition ??= new ContentDisposition()).Disposition = disposition.Disposition;
            if (part.ContentDisposition is not null) foreach (Parameter p in disposition.Parameters.Where(p => !IsOldDate(part, p))) part.ContentDisposition.Parameters[p.Name] = p.Value;
        }
        if (SpellingIn(said) is { } spelling) MalformedType.Spell(part, spelling);
        var own = part.Headers.Select(h => h.Field).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (Header header in said.Headers)
            if ((IsKept(header, file: false) || header.Id == HeaderId.ContentMd5) && (!own.Contains(header.Field) || IsPlace(header) && !part.Headers.Any(h => Plain(h) == Plain(header)))) part.Headers.Add(header.Clone());
    }
}
