// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reverse;
using MimeKit;
using PSTFileFormat;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// A PST has room for one author. The stored header fields name all of them, but alone they do not prove that nobody
/// removed one since. This mark covers the people, the identity and the header fields as the import wrote them, so it
/// fits only as long as all of these are the same.
/// </summary>
internal static partial class AuthorsMark
{
    internal const string PropertyName = "ContinuMailAuthors";

    internal static string Of(PropertyContext pc)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (int id in new[] { 0x0042, 0x0064, 0x0065, 0x0C1A, 0x0C1E, 0x0C1F, 0x1035, 0x007D })
        {
            string? value = pc.GetStringProperty((PropertyID)id);
            hash.AppendData(BitConverter.GetBytes(value?.Length ?? -1));
            hash.AppendData(MemoryMarshal.AsBytes(value.AsSpan()));
        }
        hash.AppendData(BitConverter.GetBytes(pc.GetDateTimeProperty(PropertyID.PidTagClientSubmitTime)?.Ticks ?? 0));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>
    /// Whether the stored From field with several authors is still right. A mail that Outlook imported itself has no mark. Then
    /// its ID, its date, its first author and its sender must all be those of the stored fields.
    /// </summary>
    internal static bool IsProof(PropertyContext pc, ushort? id)
    {
        if (id is { } mark && pc.GetStringProperty((PropertyID)mark) is not null) return Fits(pc, id);
        string block = pc.GetStringProperty(PropertyID.PidTagTransportMessageHeaders) ?? "";
        if (!MayNameSeveral(block)) return false;
        List<Header> stored = StoredHeaders.Parse(block, out _);
        var authors = AddressField.Mailboxes(stored, HeaderId.From);
        if (authors.Count < 2) return false;
        bool Is(int property, string? value) => !string.IsNullOrWhiteSpace(value) && string.Equals(pc.GetStringProperty((PropertyID)property)?.Trim(), value.Trim(), StringComparison.OrdinalIgnoreCase);
        MailboxAddress sender = AddressField.Mailboxes(stored, HeaderId.Sender).FirstOrDefault() ?? authors[0];
        return Is(0x0065, authors[0].Address) && Is(0x0042, string.IsNullOrWhiteSpace(authors[0].Name) ? authors[0].Address : authors[0].Name) && Is(0x0C1F, sender.Address) &&
            Is(0x1035, stored.Get(HeaderId.MessageId)?.Value) && pc.GetDateTimeProperty(PropertyID.PidTagClientSubmitTime) is { } sent &&
            stored.Get(HeaderId.Date) is { } date && MailDate.Says(date.Value, new DateTimeOffset(DateTime.SpecifyKind(sent, DateTimeKind.Utc)));
    }

    /// <summary>False when the header fields have no From field, or one that is an address alone or a name and an address, as nearly every mail. This saves reading them all.</summary>
    internal static bool MayNameSeveral(string block)
    {
        int fields = 0;
        bool here = false;
        var from = new System.Text.StringBuilder();
        for (ReadOnlySpan<char> rest = block; rest.Length > 0;)
        {
            int end = rest.IndexOfAny('\r', '\n');        // and at nothing else: a name can hold other signs that end a line
            ReadOnlySpan<char> line = end < 0 ? rest : rest[..end];
            rest = end < 0 ? default : rest[(end + 1)..];
            if (line.Length == 0) continue;
            if (line[0] is not (' ' or '\t')) here = line.StartsWith("From", StringComparison.OrdinalIgnoreCase) && line[4..].TrimStart(" \t").StartsWith(":");
            else if (!here) continue;
            if (!here) continue;
            if (line[0] is ' ' or '\t') from.Append(line);
            else if (++fields > 1) return true;
            else from.Append(line[(line.IndexOf(':') + 1)..]);
        }
        return fields > 0 && !OneAuthor().IsMatch(from.ToString().Trim(' ', '\t'));
    }

    [System.Text.RegularExpressions.GeneratedRegex("""\A(("[^"\\@,;:<>()=\[\]]*"[ \t]*|[^"\\@,;:<>()=\[\]]*|(=\?[^?\s]+\?[bBqQ]\?[A-Za-z0-9+/=_.\-]*\?=[ \t]*)+)<[!#-'*+\-./0-9=?A-Z^-~]+@[A-Za-z0-9.\-]+>|[!#-'*+\-./0-9A-Z^-~]+@[A-Za-z0-9.\-]+)\z""")]
    private static partial System.Text.RegularExpressions.Regex OneAuthor();

    /// <summary>
    /// Outlook answers one author only, and Thunderbird all of them. So the people to reply to are the authors, although
    /// the mail has no Reply-To. This mark says so for exactly these people: after an edit they are a real Reply-To.
    /// </summary>
    internal const string ReplyName = "ContinuMailReplyIsAuthors";

    internal static string OfReply(byte[] entries) => Convert.ToHexString(SHA256.HashData(entries));

    internal static bool IsReply(PropertyContext pc, ushort? id) =>
        id is { } mark && pc.GetStringProperty((PropertyID)mark) is { } value && pc.GetBytesProperty((PropertyID)0x004F) is { } entries && value == OfReply(entries);

    /// <summary>
    /// The mail wants more people to be answered than Outlook can open, so the PST has only the first of them there. This mark says
    /// that the stored header fields have them all. It fits only as long as nobody changed one or the other.
    /// </summary>
    internal const string ShortenedName = "ContinuMailReplyIsShortened";

    internal static string OfShortened(PropertyContext pc)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] entries = pc.GetBytesProperty((PropertyID)0x004F) ?? [];
        hash.AppendData(BitConverter.GetBytes(entries.Length));
        hash.AppendData(entries);
        hash.AppendData(MemoryMarshal.AsBytes(pc.GetStringProperty(PropertyID.PidTagTransportMessageHeaders).AsSpan()));
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static bool IsShortened(PropertyContext pc, ushort? id) =>
        id is { } mark && pc.GetStringProperty((PropertyID)mark) is { } value && value == NullCharacters.AsStored(pc, () => OfShortened(pc));

    internal static bool Fits(PropertyContext pc, ushort? id) => id is { } mark && pc.GetStringProperty((PropertyID)mark) is { } value && value == NullCharacters.AsStored(pc, () => Of(pc));
}
