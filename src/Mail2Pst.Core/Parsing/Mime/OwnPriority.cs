// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Reverse;
using MimeKit;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>
/// The priority that a user or a filter gave a mail in Thunderbird. It is only in the index, and an mbox file has none. So the
/// export writes it as a line of its own beside the mail, like the read mark and the tags, and the mail keeps every byte.
/// Thunderbird takes the last priority of a mail, so the line stands behind one that the sender gave.
/// </summary>
internal static class OwnPriority
{
    private const string Field = "X-Priority", Note = " (set in Thunderbird)";

    internal static string Line(int level, string end) => $"{Field}: {(char)('0' + level)}{Note}{end}";

    /// <summary>1 highest to 5 lowest. Null when the line is not ours.</summary>
    internal static int? LevelOf(string field, string value) =>
        field.Equals(Field, StringComparison.OrdinalIgnoreCase) && value.Trim() is [>= '1' and <= '5' and var level, .. var note] && note == Note ? level - '0' : null;

    /// <summary>Takes our line out of the fields, so that they are those of the mail.</summary>
    internal static int? Take(MimeMessage mail)
    {
        int? level = null;
        foreach (Header header in mail.Headers.Where(h => LevelOf(h.Field, h.Value) is not null).ToList())
        {
            level = LevelOf(header.Field, header.Value);
            mail.Headers.Remove(header);
        }
        return level;
    }

    /// <summary>The level that the line must say. Null when the mail says it already.</summary>
    /// <param name="wanted">See <see cref="Models.MailMessage.Priority"/>.</param>
    internal static int? Needed(int? wanted, HeaderList fields) => wanted is { } level &&
        (level != (StoredHeaders.PriorityOf(fields) ?? 3) || StoredHeaders.ImportanceOf(fields.ToList()) != (level < 3 ? 2 : level > 3 ? 0 : 1)) ? level : null;

    /// <summary>Where the line goes: behind the last priority of the sender, else before the mail.</summary>
    internal static long PlaceIn(Stream mail) => KeptSource.LastField(mail, field => field.Equals(Field, StringComparison.OrdinalIgnoreCase) || field.Equals("Priority", StringComparison.OrdinalIgnoreCase));
}
