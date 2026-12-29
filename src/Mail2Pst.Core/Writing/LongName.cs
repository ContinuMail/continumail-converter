// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reverse;
using MimeKit;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// Outlook 16.0.20625 crashes when it copies a mail with a person whose name has 4,089 letters or more. The PST has the start
/// of such a name. The stored header fields, which Outlook shows as "Internet headers", have it whole.
/// </summary>
internal static class LongName
{
    internal const string Code = "person-name-shortened";
    private const int Most = 4_088;
    private const char More = '…';
    private static readonly HeaderId[] Fields = [HeaderId.From, HeaderId.Sender, HeaderId.To, HeaderId.Cc, HeaderId.Bcc];

    private static string Shown(string name) => name.Length <= Most ? name : name[..(char.IsHighSurrogate(name[Most - 2]) ? Most - 2 : Most - 1)] + More;

    /// <summary>Shortens the long names of a mail.</summary>
    /// <returns>Null when there are none. Else whether each of them is whole in the stored header fields.</returns>
    internal static bool? Shorten(MailMessage mail)
    {
        List<(string Name, string Address)>? stored = null; bool? whole = null;
        MailAddress Short(MailAddress a)
        {
            if ((a.Name ?? a.Email) is not { Length: > Most } name) return a;
            string shown = Shown(name);
            whole = whole != false && Whole(shown, a.Email, stored ??= People(mail.TransportHeaders)) == name;
            return new MailAddress { Name = shown, Email = a.Email };
        }
        if (mail.From is { } from) mail.From = Short(from);
        if (mail.Sender is { } sender) mail.Sender = Short(sender);
        foreach (List<MailAddress> list in new[] { mail.To, mail.Cc, mail.Bcc })
            for (int i = 0; i < list.Count; i++) list[i] = Short(list[i]);
        return whole;
    }

    /// <summary>The whole name when the stored header fields have exactly one for this person that begins like the shortened one.</summary>
    internal static string? Whole(string? shown, string? address, Func<string?> headers) =>
        shown is { Length: Most or Most - 1 } && shown[^1] == More ? Whole(shown, address, People(headers())) : shown;

    private static string Whole(string shown, string? address, List<(string Name, string Address)> stored) =>
        stored.Where(p => p.Name.Length > Most && Shown(p.Name) == shown && p.Address.Equals(address ?? "", StringComparison.OrdinalIgnoreCase)).Select(p => p.Name).Distinct().Take(2).ToList() is [var one] ? one : shown;

    private static List<(string Name, string Address)> People(string? headers)
    {
        if (string.IsNullOrEmpty(headers)) return [];
        List<Header> stored = StoredHeaders.Parse(headers, out _);
        return Fields.SelectMany(f => AddressField.Mailboxes(stored.Where(h => h.Id == f).ToList(), f)).Select(m => (m.Name ?? "", m.Address)).ToList();
    }
}
