// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable

using System.Buffers.Text;

namespace Mail2Pst.Core.Parsing.Mbox;

/// <summary>
/// Looks in the text of a mail for the two marks that Thunderbird writes at the start of every mail. There they mean that the
/// line between two mails is damaged. An attached mail can have marks of its own, which mean nothing here.
/// </summary>
internal struct OtherMailFinder
{
    private bool _inPart, _partIsMail, _inAttached, _afterDeleted, _inOther;

    /// <summary>The IDs of the mails that begin in the text. An index knows them by these.</summary>
    internal List<string>? Ids { get; private set; }

    /// <summary>Takes the start of the next line of the text. True when another mail begins here that is not marked as deleted.</summary>
    internal bool Begins(ReadOnlySpan<byte> line, bool isEmpty)
    {
        if (isEmpty)
        {
            (_inAttached, _inPart, _afterDeleted, _inOther) = (_inPart && _partIsMail, false, false, false);
            return false;
        }
        if (_inAttached) return false;
        ReadOnlySpan<byte> id = "Message-ID:"u8;
        if (_inOther && line.Length > id.Length && System.Text.Ascii.EqualsIgnoreCase(line[..id.Length], id)) (Ids ??= []).Add(System.Text.Encoding.UTF8.GetString(line[id.Length..]).Trim());
        if (line.StartsWith("--"u8)) (_inPart, _partIsMail) = (true, false);
        else if (_inPart && Contains(line, "message/rfc822"u8)) _partIsMail = true;

        // The second mark alone does not say that the mail is deleted.
        int? flags = MarkOf(line);
        bool other = flags is { } f ? (f & 8) == 0 : !_afterDeleted && line.StartsWith("X-Mozilla-Status2: "u8);
        _afterDeleted = (flags & 8) > 0;
        _inOther |= flags is not null || other;
        return other;
    }

    // "X-Mozilla-Status: 0001". The bit 8 is that of a deleted mail.
    private static int? MarkOf(ReadOnlySpan<byte> line)
    {
        ReadOnlySpan<byte> name = "X-Mozilla-Status: "u8;
        if (!line.StartsWith(name)) return null;
        line = line[name.Length..].TrimEnd("\r\n"u8);
        return line.Length == 4 && Utf8Parser.TryParse(line, out int flags, out int read, 'x') && read == 4 ? flags : null;
    }

    private static bool Contains(ReadOnlySpan<byte> line, ReadOnlySpan<byte> word)
    {
        for (int i = 0; i + word.Length <= line.Length; i++)
            if (System.Text.Ascii.EqualsIgnoreCase(line.Slice(i, word.Length), word)) return true;
        return false;
    }
}
