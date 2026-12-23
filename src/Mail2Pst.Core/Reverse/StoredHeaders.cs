// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;

namespace Mail2Pst.Core.Reverse;

/// <summary>The internet headers a PST keeps as one text block (PidTagTransportMessageHeaders), split without
/// changing their order, spelling or folding. MimeKit's own parser rejects the whole block when one header
/// is larger than its buffer or one line is not a header.</summary>
internal static class StoredHeaders
{
    private static readonly Regex Field = new(@"^([!-9;-~]+)[ \t]*:", RegexOptions.CultureInvariant);

    // Written by Outlook and by mbox files in front of the first header. Not part of the mail.
    private static bool IsPreamble(string line) =>
        line.StartsWith("Microsoft Mail Internet Headers", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("From ", StringComparison.Ordinal) || line.StartsWith(">From ", StringComparison.Ordinal);

    internal static List<Header> Parse(string block, out int unreadableLines)
    {
        var result = new List<Header>();
        unreadableLines = 0;
        string? name = null;
        var value = new StringBuilder();
        bool started = false;

        void Finish()
        {
            if (name is null) return;
            // These two are never restored, and the library refuses to create them without a valid value.
            if (!name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) && !name.Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase))
            {
                var header = new Header(name, string.Empty);
                header.SetRawValue(Encoding.UTF8.GetBytes(value.ToString()));
                result.Add(header);
            }
            name = null;
            value.Clear();
        }

        // ReplaceLineEndings would also split at characters that are ordinary text in a header.
        foreach (string line in block.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (line.Length == 0)
            {
                if (started) break;   // what follows belongs to the body parts
                continue;
            }
            if (line[0] is ' ' or '\t')
            {
                if (name is not null && !string.IsNullOrWhiteSpace(line)) value.Append(line).Append("\r\n");
                continue;
            }
            Finish();
            Match match = Field.Match(line);
            if (match.Success)
            {
                name = match.Groups[1].Value;
                value.Append(line, match.Length, line.Length - match.Length).Append("\r\n");
            }
            else if (started || !IsPreamble(line)) unreadableLines++;
            started = true;
        }
        Finish();
        return result;
    }

    internal static Header? Get(this List<Header> headers, HeaderId id) => headers.FirstOrDefault(h => h.Id == id);

    /// <summary>Headers that describe the old body, belong to the mbox writer, or must not be restored.</summary>
    internal static bool IsNeverRestored(Header header) => header.Id switch
    {
        HeaderId.MimeVersion or HeaderId.ContentType or HeaderId.ContentTransferEncoding or HeaderId.ContentDisposition or
            HeaderId.ContentLength or HeaderId.ContentMd5 or HeaderId.ResentBcc => true,
        // The draft settings are the only one of these that is not the state of a message.
        _ => header.Field.StartsWith("X-Mozilla-", StringComparison.OrdinalIgnoreCase) &&
             !header.Field.Equals("X-Mozilla-Draft-Info", StringComparison.OrdinalIgnoreCase),
    };

    /// <summary>Fields that are always written from PST properties, whatever the stored ones say.</summary>
    internal static bool IsFromProperties(HeaderId id) => id is HeaderId.From or HeaderId.Sender or HeaderId.ReplyTo or
        HeaderId.To or HeaderId.Cc or HeaderId.Bcc or HeaderId.Subject or HeaderId.Date or HeaderId.MessageId or HeaderId.InReplyTo or HeaderId.References;

    internal static bool IsImportance(Header header) => header.Id is HeaderId.Importance or HeaderId.Priority or HeaderId.XPriority ||
        header.Field.Equals("X-MSMail-Priority", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the stored fields already say what the PST says: 0 low, 1 normal, 2 high.</summary>
    internal static bool SameImportance(List<Header> headers, int importance)
    {
        int Level(Func<Header, bool> which) => headers.Where(which).Select(h => h.Value.Trim().ToLowerInvariant() switch
        {
            "urgent" => 2,
            "non-urgent" => 0,
            var v when v.StartsWith("high", StringComparison.Ordinal) || v.StartsWith('1') || v.StartsWith('2') => 2,
            var v when v.StartsWith("low", StringComparison.Ordinal) || v.StartsWith('4') || v.StartsWith('5') => 0,
            _ => 1,
        }).FirstOrDefault(level => level != 1, 1);
        // The conversion to PST reads only these two, so a difference in the others does not prove an edit.
        int main = Level(h => h.Id is HeaderId.Importance or HeaderId.XPriority);
        return importance == main || (main == 1 && importance == Level(IsImportance));
    }

    internal static string? SensitivityName(int? value) => value switch
    {
        1 => "Personal", 2 => "Private", 3 => "Company-Confidential", _ => null,
    };
}
