// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MimeKit;

namespace Mail2Pst.Core.Reverse;

/// <summary>The internet headers a PST keeps as one text block (PidTagTransportMessageHeaders), split without
/// changing their order, spelling or folding. MimeKit's own parser rejects the whole block when one header
/// is larger than its buffer or one line is not a header.</summary>
internal static class StoredHeaders
{
    /// <summary>The length of the field name (printable ASCII without a colon) and of the part up to and including the colon.</summary>
    private static bool IsField(ReadOnlySpan<char> line, out int name, out int start)
    {
        name = start = 0;
        while (name < line.Length && line[name] is > ' ' and <= '~' and not ':') name++;
        int colon = name;
        while (colon < line.Length && line[colon] is ' ' or '\t') colon++;
        start = colon + 1;
        return name > 0 && colon < line.Length && line[colon] == ':';
    }

    // Written by Outlook in front of the first header. Not part of the mail.
    internal static bool IsPreamble(ReadOnlySpan<char> line) => line.StartsWith("Microsoft Mail Internet Headers", StringComparison.OrdinalIgnoreCase);

    private static readonly Encoding Windows = Encoding.GetEncoding(1252, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback), Utf8 = new UTF8Encoding(false, true);

    /// <summary>
    /// Outlook reads the header fields of a mail as windows-1252, also when they are UTF-8. The author and the subject have values of
    /// their own. When only the other reading says the same as one of these, all fields of the block are read that way.
    /// </summary>
    /// <param name="topic">PidTagConversationTopic, which Outlook leaves alone when the user edits the subject. When it has the letters of the block, they are right.</param>
    internal static string? AsSent(string? block, string? address, string? name, string? subject, Func<string?>? topic)
    {
        if (block is null || Ascii.IsValid(block)) return block;
        string sent = string.Join('\n', block.Split('\n').Select(line => Ascii.IsValid(line) ? line : Other(line)));
        if (sent == block) return block;
        // What both readings say, such as a subject in an encoded word, proves neither.
        var now = Proofs(Parse(block, out _));
        var then = Proofs(Parse(sent, out _));
        bool more = then.Subject && !now.Subject || then.Address && !now.Address || then.Name && !now.Name, less = now.Subject && !then.Subject || now.Address && !then.Address || now.Name && !then.Name;
        return more && !less && !(now.Title != then.Title && topic?.Invoke() is { Length: > 0 } old && !Ascii.IsValid(old) && now.Title?.EndsWith(old, StringComparison.Ordinal) == true) ? sent : block;

        static string Other(string line)
        {
            try { return Utf8.GetString(Windows.GetBytes(line)); }
            catch (ArgumentException) { return line; }
        }

        (string? Title, bool Subject, bool Address, bool Name) Proofs(List<Header> fields)
        {
            bool Is(string? said, string? value) => !string.IsNullOrEmpty(said) && !Ascii.IsValid(said) && said == value;
            string? title = fields.Get(HeaderId.Subject) is { } field ? Parsing.Mime.MimeMessageMapper.ParseSubject(field) : null;
            MailboxAddress? author = Parsing.Mime.AddressField.Mailboxes(fields, HeaderId.From) is [var one] ? one : null;
            return (title, Is(title, subject), Is(author?.Address, address), Is(author?.Name, name));
        }
    }

    /// <summary>The expiry date that the import reads from these fields: the first that is a date, from 1601 on.</summary>
    internal static DateTimeOffset? Expiry(IReadOnlyCollection<Header> stored)
    {
        foreach (string field in new[] { "Expires", "Expiry-Date" })
            if (stored.FirstOrDefault(h => h.Field.Equals(field, StringComparison.OrdinalIgnoreCase)) is { } header &&
                Parsing.Mime.MailDate.Read(header.Value)?.Time is { } date)
                return date.UtcDateTime < Writing.PstWriter.MinFileTime ? new(Writing.PstWriter.MinFileTime) : date;
        return null;
    }

    /// <summary>Whether one of these fields says this date, also as an earlier version read it.</summary>
    internal static bool SaysExpiry(IEnumerable<Header> stored, DateTimeOffset time) =>
        stored.Any(h => (h.Field.Equals("Expires", StringComparison.OrdinalIgnoreCase) || h.Field.Equals("Expiry-Date", StringComparison.OrdinalIgnoreCase)) && Parsing.Mime.MailDate.Says(h.Value, time));

    /// <summary>Whether the versions before could read none of these fields. A PST of theirs then has no expiry date, and
    /// that does not mean that somebody removed it.</summary>
    internal static bool HasOnlyNewExpiry(IEnumerable<Header> stored) =>
        stored.Where(h => h.Field.Equals("Expires", StringComparison.OrdinalIgnoreCase) || h.Field.Equals("Expiry-Date", StringComparison.OrdinalIgnoreCase)).All(h => Parsing.Mime.MailDate.Earlier(h.Value) is null);

    /// <param name="body">Takes the fields that describe the body, as they are written. Two of them are not among the others.</param>
    internal static List<Header> Parse(string block, out int unreadableLines, List<(string Name, string Value)>? body = null)
    {
        var result = new List<Header>();
        string? name = null;
        // The value as it stands in the block, or a copy when that has other line ends or lines that do not count.
        int from = 0, to = -1;
        StringBuilder? copy = null;
        bool started = false, odd = false;
        int unreadable = 0;

        void Append(int start, int length)
        {
            int end = start + length;
            if (copy is null && (to < 0 || to == start) && end + 1 < block.Length && block[end] == '\r' && block[end + 1] == '\n')
            {
                if (to < 0) from = start;
                to = end + 2;
                return;
            }
            copy ??= to < 0 ? new StringBuilder() : new StringBuilder(block, from, to - from, 0);
            copy.Append(block, start, length).Append("\r\n");
        }
        ReadOnlySpan<char> Value() => copy is not null ? copy.ToString() : to < 0 ? default : block.AsSpan(from, to - from);
        void Clear() => (to, copy) = (-1, null);

        void Finish()
        {
            if (odd)
            {
                if (NoField(Value().ToString()) is { } line) result.Add(line); else unreadable++;
                odd = false;
                Clear();
            }
            if (name is null) return;
            // These two count only for the body that they describe, and the library refuses to create them without a valid value.
            if (!name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) && !name.Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase))
            {
                var header = new Header(name, string.Empty);
                ReadOnlySpan<char> value = Value();
                byte[] raw = new byte[Encoding.UTF8.GetByteCount(value)];
                Encoding.UTF8.GetBytes(value, raw);
                header.SetRawValue(raw);
                result.Add(header);
            }
            else body?.Add((name, Value().ToString()));
            if (name.Equals("Content-Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) body?.Add((name, Value().ToString()));
            name = null;
            Clear();
        }

        // Lines end at CRLF, CR or LF only. The library functions also split at characters that are ordinary
        // text in a header. This runs for every message, so it copies each line once.
        for (int at = 0; at <= block.Length;)
        {
            int length = block.AsSpan(at).IndexOfAny('\r', '\n');
            if (length < 0) length = block.Length - at;
            ReadOnlySpan<char> line = block.AsSpan(at, length);
            int start = at;
            at += length + 1;
            if (at < block.Length && block[at] == '\n' && block[at - 1] == '\r') at++;
            if (line.Length == 0)
            {
                if (started) break;   // what follows belongs to the body parts
                continue;
            }
            if (line[0] is ' ' or '\t')
            {
                if (line.IsWhiteSpace()) continue;
                if (name is null && !odd) unreadable++;     // it belongs to no line
                else Append(start, length);
                continue;
            }
            Finish();
            if (IsField(line, out int nameLength, out int valueStart))
            {
                name = line[..nameLength].ToString();
                Append(start + valueStart, length - valueStart);
            }
            else if (!started && IsPreamble(line)) continue;   // a blank line may follow it
            else if (line is ":") unreadable++;      // it says nothing: ContinuMail 0.3.4 put one after each such line
            else
            {
                odd = true;
                Append(start, length);
            }
            started = true;
        }
        Finish();
        unreadableLines = unreadable;
        return result;
    }

    /// <summary>A line that is no field, such as one with a space in its name, with the lines that belong to it. The library makes one only when it reads it.</summary>
    private static Header? NoField(string lines)
    {
        try
        {
            using var block = new MemoryStream(Encoding.UTF8.GetBytes("X:\r\n" + lines + "\r\n"));
            return HeaderList.Load(block) is [_, var line] && line.Id == HeaderId.Unknown && Parsing.Mime.MimeMessageMapper.DecodeHeaderBytes([.. line.RawField, .. line.Field.Length == 0 ? ":"u8 : default, .. line.RawValue]) == lines ? line : null;
        }
        catch (FormatException) { return null; }
    }

    internal static Header? Get(this List<Header> headers, HeaderId id) => headers.FirstOrDefault(h => h.Id == id);

    /// <summary>
    /// Whether the stored subject is the one that Outlook has. Outlook leaves out white space at the start. For a mail about a
    /// meeting it shows the title of the meeting and keeps the subject that came as the topic.
    /// </summary>
    /// <param name="topic">Null unless Outlook made a meeting of the mail.</param>
    /// <param name="fresh">PidTagConversationIndexTracking is still set. Outlook 16 takes it away when the user edits the subject, and leaves the topic.</param>
    internal static bool IsSubject(string stored, string now, string? topic, bool fresh) =>
        stored == now || now.Length > 0 && now[0] is not (' ' or '\t') && (stored.TrimStart(' ', '\t') == now || topic == stored && (fresh ? stored.Contains(now, StringComparison.Ordinal) : IsAnnounced(stored, now)));

    // "Cancelled: title", or as Google has it: "Invitation: title @ time (address)". Any other part of the old subject can be an edit.
    // One look is enough, because a subject can be very long.
    private static bool IsAnnounced(string stored, string title)
    {
        int colon = stored.IndexOf(':');
        if (colon < 1 || !stored.AsSpan(colon + 1).StartsWith(" " + title, StringComparison.Ordinal)) return false;
        ReadOnlySpan<char> more = stored.AsSpan(colon + 2 + title.Length);
        if (more.IsEmpty) return true;
        int open = more.LastIndexOf('(');
        if (!more.StartsWith(" @ ") || more[^1] != ')' || open < 3) return false;
        ReadOnlySpan<char> time = more[3..open], address = more[(open + 1)..^1];
        int at = address.IndexOf('@');
        foreach (char c in address) if (char.IsWhiteSpace(c) || c == ')') return false;
        if (at < 1 || at == address.Length - 1 || address[(at + 1)..].Contains('@') || time.Contains('@')) return false;
        foreach (char c in time) if (char.IsDigit(c)) return true;
        return false;
    }

    /// <summary>Headers that describe the old body, belong to the mbox writer, or must not be restored.</summary>
    internal static bool IsNeverRestored(Header header) => header.Id switch
    {
        HeaderId.MimeVersion or HeaderId.ContentType or HeaderId.ContentTransferEncoding or HeaderId.ContentDisposition or
            HeaderId.ContentLength or HeaderId.ContentMd5 or HeaderId.ResentBcc => true,
        // The draft settings are the only one of these that is not the state of a message.
        _ => header.Field.StartsWith("X-Mozilla-", StringComparison.OrdinalIgnoreCase) &&
             !header.Field.Equals("X-Mozilla-Draft-Info", StringComparison.OrdinalIgnoreCase),
    };

    /// <summary>Has what a stored Sender field says, when the PST names somebody else.</summary>
    internal const string OtherSender = "X-ContinuMail-Stored-Sender";

    /// <summary>Fields that are always written from PST properties, whatever the stored ones say.</summary>
    internal static bool IsFromProperties(HeaderId id) => id is HeaderId.From or HeaderId.Sender or HeaderId.ReplyTo or
        HeaderId.To or HeaderId.Cc or HeaderId.Bcc or HeaderId.Subject or HeaderId.Date or HeaderId.MessageId or HeaderId.InReplyTo or HeaderId.References;

    /// <summary>Whether the draft settings of Thunderbird ask for a receipt ("receipt", the kind of request plus one) or a report of the delivery ("DSN").</summary>
    internal static bool DraftAsks(string? info, string what) => info is not null && DraftSetting(what).Match(info) is { Success: true } said && said.Groups[1].Value.AsSpan().ContainsAnyExcept('0');

    /// <summary>The draft settings with what the PST says about the two requests. Null stands for no word about it.</summary>
    internal static string DraftInfo(string info, bool? receipt, bool? delivery)
    {
        foreach (var (what, asks) in new[] { ("receipt", receipt), ("DSN", delivery) })
        {
            if (asks is not { } wanted || wanted == DraftAsks(info, what)) continue;
            string now = $"{what}={(wanted ? 1 : 0)}";
            info = DraftSetting(what).IsMatch(info) ? DraftSetting(what).Replace(info, now, 1) : info.TrimEnd(' ', ';', '\r', '\n') + "; " + now + "\r\n";
        }
        return info;
    }

    private static System.Text.RegularExpressions.Regex DraftSetting(string what) => new($@"\b{what}=([0-9]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    internal static bool IsImportance(Header header) => header.Id is HeaderId.Importance or HeaderId.Priority or HeaderId.XPriority ||
        header.Field.Equals("X-MSMail-Priority", StringComparison.OrdinalIgnoreCase);

    /// <summary>The priority as Thunderbird reads it (NS_MsgGetPriorityFromString): 1 highest to 5 lowest. It takes the last of these fields. Null when they say none.</summary>
    internal static int? PriorityOf(IEnumerable<Header> headers)
    {
        string? value = headers.LastOrDefault(h => h.Id is HeaderId.XPriority or HeaderId.Priority)?.Value;
        if (value is null) return null;
        bool Says(string word) => value.Contains(word, StringComparison.OrdinalIgnoreCase);
        for (int level = 1; level <= 5; level++)
            if (value.Contains((char)('0' + level))) return level;
        return Says("highest") ? 1 : Says("high") ? 2 : Says("normal") ? 3 : Says("lowest") ? 5 : Says("low") || Says("non-urgent") ? 4 : Says("urgent") ? 2 : null;
    }

    /// <summary>What Outlook shows for these fields: 0 low, 1 normal, 2 high. The level of Thunderbird decides. The other two count when it has none.</summary>
    internal static int ImportanceOf(IReadOnlyCollection<Header> headers)
    {
        if (PriorityOf(headers) is { } priority) return priority < 3 ? 2 : priority > 3 ? 0 : 1;
        string? word = (headers.FirstOrDefault(h => h.Id == HeaderId.Importance) ?? headers.FirstOrDefault(h => h.Field.Equals("X-MSMail-Priority", StringComparison.OrdinalIgnoreCase)))?.Value.Trim();
        return word is null ? 1 : word.StartsWith("high", StringComparison.OrdinalIgnoreCase) ? 2 : word.StartsWith("low", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
    }

    /// <summary>Whether the stored fields already say what the PST says.</summary>
    internal static bool SameImportance(List<Header> headers, int importance) => importance == ImportanceOf(headers);

    internal static string? SensitivityName(int? value) => value switch
    {
        1 => "Personal", 2 => "Private", 3 => "Company-Confidential", _ => null,
    };
}
