// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using Mail2Pst.Core.Reverse;
using MimeKit;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>
/// Reads a mail and leaves the contents in the stream. It also knows where an attached mail or returned header fields
/// (text/rfc822-headers) are, because the library would write other bytes: it adds a blank line, leaves out lines that
/// are no fields and changes line ends.
/// </summary>
internal sealed class SourceParser(ParserOptions options, Stream stream) : MimeParser(options, stream, MimeFormat.Entity, MimeContentStorage.Source)
{
    private readonly Stream _source = stream;
    private sealed record Place(Stream Mail, long Start, long End);
    private static readonly ConditionalWeakTable<MessagePart, Place> Sources = new();
    private static readonly ConditionalWeakTable<MimeMessage, List<(long Start, long End)>> Places = new();
    private readonly Dictionary<ContentType, (long Start, long End)> _places = new(ReferenceEqualityComparer.Instance);

    /// <summary>Where the contents of the parts are, also of those in an attached mail.</summary>
    internal List<(long Start, long End)> Leaves { get; } = [];

    internal static IReadOnlyList<(long Start, long End)> LeavesOf(MimeMessage mail) => Places.TryGetValue(mail, out var leaves) ? leaves : [];

    private static readonly ConditionalWeakTable<ContentType, object> Groups = new();

    /// <summary>Where the parts of a multipart are, with the text around them. Null when it was read in another way.</summary>
    internal static (long Start, long End)? PlaceOf(Multipart group) => Groups.TryGetValue(group.ContentType, out object? place) ? ((long, long))place : null;

    protected override void OnMultipartEnd(ContentType contentType, long beginOffset, int beginLineNumber, long headersEndOffset, long endOffset, int lines, CancellationToken cancellationToken)
    {
        if (contentType.IsMimeType("multipart", "signed")) Groups.AddOrUpdate(contentType, (headersEndOffset, endOffset));
        base.OnMultipartEnd(contentType, beginOffset, beginLineNumber, headersEndOffset, endOffset, lines, cancellationToken);
    }

    protected override void OnMimePartEnd(ContentType contentType, long beginOffset, int beginLineNumber, long headersEndOffset, long endOffset, int lines, CancellationToken cancellationToken)
    {
        Leaves.Add((headersEndOffset, endOffset));
        base.OnMimePartEnd(contentType, beginOffset, beginLineNumber, headersEndOffset, endOffset, lines, cancellationToken);
    }

    protected override void OnMessagePartEnd(ContentType contentType, long beginOffset, int beginLineNumber, long headersEndOffset, long endOffset, int lines, CancellationToken cancellationToken)
    {
        Leaves.Add((headersEndOffset, endOffset));
        if (contentType.IsMimeType("text", "*") || contentType.IsMimeType("message", "*")) _places[contentType] = (headersEndOffset, endOffset);
        base.OnMessagePartEnd(contentType, beginOffset, beginLineNumber, headersEndOffset, endOffset, lines, cancellationToken);
    }

    internal MimeMessage Read(CancellationToken token = default)
    {
        MimeMessage mail = ParseMessage(token);
        Places.AddOrUpdate(mail, Leaves);
        if (_places.Count == 0) return mail;
        foreach (var (part, _) in MailInventory.Leaves(mail.Body))
            if (part is MessagePart attached && _places.TryGetValue(part.ContentType, out var place) && place.End >= place.Start)
                Sources.AddOrUpdate(attached, new(_source, place.Start, place.End));
        return mail;
    }

    /// <summary>Whether the library writes the mail with the lines that the file has.</summary>
    internal static bool Same(Stream file, MimeMessage mail)
    {
        using LineHash stored = new(skipHeaders: false), written = new(skipHeaders: false);
        var some = new byte[81920];
        file.Position = 0;
        for (int read; (read = file.Read(some)) > 0;) stored.Write(some.AsSpan(0, read));
        file.Position = 0;
        mail.WriteTo(LineEnds.CrLf, written);
        return stored.Finish().AsSpan().SequenceEqual(written.Finish());
    }

    /// <summary>The bytes of the file that the part is. The mail that it was read from must still be open.</summary>
    internal static void WriteTo(MessagePart part, Stream target)
    {
        if (!Sources.TryGetValue(part, out Place? source)) { part.Message?.WriteTo(LineEnds.CrLf, target); return; }
        var some = new byte[81920];
        long before = source.Mail.Position;
        source.Mail.Position = source.Start;
        for (long left = source.End - source.Start; left > 0;)
        {
            int read = source.Mail.ReadAtLeast(some.AsSpan(0, (int)Math.Min(left, some.Length)), 1);
            target.Write(some.AsSpan(0, read));
            left -= read;
        }
        source.Mail.Position = before;
    }
}
