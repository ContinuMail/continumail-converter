// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>
/// Who got a meeting mail. Outlook 16 takes the reader for the organiser when a mail does not say it, and then nobody can
/// accept. Only an identity of the profile that the mail is addressed to, or the mail server, can name this person: the one
/// name in To is not proof, because the reader can be a hidden receiver.
/// </summary>
internal static class MeetingReader
{
    /// <summary>False when it is an invitation to the reader, and the source does not say who that is.</summary>
    internal static bool AddTo(MailMessage message, IReadOnlySet<string> own)
    {
        if (message.Meeting is not { } meeting || message.MessageClass != meeting.MessageClass || meeting.Beside.Any(v => MeetingValue.IsReader(v.Set, v.Id))) return true;
        if (message.From is { } author && own.Contains(author.Email)) return true;       // the reader wrote it
        List<MailAddress> named = [.. message.To, .. message.Cc];
        MailAddress? reader = named.Find(a => own.Contains(a.Email));
        if (reader is null && Delivered(message) is { } address && !address.Equals(message.From?.Email, StringComparison.OrdinalIgnoreCase))
            reader = named.Find(a => a.Email.Equals(address, StringComparison.OrdinalIgnoreCase)) ?? new() { Email = address };
        if (reader is null) return meeting.IsAnswer;
        string name = string.IsNullOrWhiteSpace(reader.Name) ? reader.Email : reader.Name;
        message.Meeting = meeting with { Beside = [.. meeting.Beside, .. MeetingValue.OfReader(name, reader.Email)] };
        return true;
    }

    // The first line is the last delivery. A mailing list writes words there and not one address.
    private static string? Delivered(MailMessage message) =>
        StoredHeaders.Parse(message.TransportHeaders ?? "", out _).Find(h => h.Field.Equals("Delivered-To", StringComparison.OrdinalIgnoreCase))?.Value.Trim() is { } value &&
        value.Count(c => c == '@') == 1 && !value.Any(c => c <= ' ' || c > '~' || "<>(),;:\"\\[]".Contains(c)) && value[0] != '@' && value[^1] != '@' ? value : null;
}
