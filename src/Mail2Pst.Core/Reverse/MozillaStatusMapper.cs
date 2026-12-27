// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Linq;
using System.Collections.Generic;
using System.Globalization;
using Mail2Pst.Core.Msf;
using Mail2Pst.Core.OutlookCategories;

namespace Mail2Pst.Core.Reverse;

/// <summary>The three Thunderbird header values derived from a message's flags and categories.</summary>
/// <param name="Status">4-digit lowercase hex for <c>X-Mozilla-Status</c> (low-word flags).</param>
/// <param name="Status2">8-digit lowercase hex for <c>X-Mozilla-Status2</c>, which says whether a receipt request was handled.</param>
/// <param name="Keys">Space-joined <c>X-Mozilla-Keys</c> keywords; empty string when none.</param>
public sealed record MozillaStatusHeaders(string Status, string Status2, string Keys);

/// <summary>
/// Pure mapper: a message's read/replied/forwarded flags and categories → the Thunderbird
/// <c>X-Mozilla-Status</c> / <c>X-Mozilla-Status2</c> / <c>X-Mozilla-Keys</c> header values that seed
/// Thunderbird's regenerated <c>.msf</c>. A flag sets the Status Marked bit, and every category, also one
/// named "Star", is a keyword. This is the
/// inverse of the forward <c>MimeMessageMapper</c> <c>X-Mozilla-Status</c> parse; bit values come from
/// <see cref="MsfMessageFlags"/> so both directions share one source of truth. The keywords come from a
/// <see cref="TagTable"/>.
/// </summary>
public static class MozillaStatusMapper
{
    /// <summary>Maps the already-decoded flags/categories of one message to its X-Mozilla-* headers.</summary>
    public static MozillaStatusHeaders Map(
        bool isRead, bool isReplied, bool isForwarded, IReadOnlyList<string> categories, Action<string>? onWarning = null,
        bool isFlagged = false, TagTable? tags = null, bool receiptHandled = false) =>
        Map(isRead, isReplied, isForwarded, categories, onWarning, isFlagged, tags, receiptHandled, []);

    private static MozillaStatusHeaders Map(
        bool isRead, bool isReplied, bool isForwarded, IReadOnlyList<string> categories, Action<string>? onWarning,
        bool isFlagged, TagTable? tags, bool receiptHandled, IReadOnlyList<TagIdentity> identities)
    {
        categories ??= Array.Empty<string>();
        tags ??= new TagTable();

        var keys = new List<string>();
        foreach (string category in categories)
        {
            foreach (TagIdentity? tag in identities.Where(t => t.Name == category).DefaultIfEmpty<TagIdentity?>(null))
            {
                string? key = tags.KeyFor(category, tag);
                if (key is null)
                    onWarning?.Report("category-omitted", "A category has an empty or unreadable name and was omitted.");
                else if (!keys.Contains(key))
                    keys.Add(key);
            }
        }

        uint status = 0;
        if (isRead)      status |= (uint)MsfMessageFlags.Read;      // 0x0001
        if (isReplied)   status |= (uint)MsfMessageFlags.Replied;   // 0x0002
        if (isFlagged)   status |= (uint)MsfMessageFlags.Marked;    // 0x0004
        if (isForwarded) status |= (uint)MsfMessageFlags.Forwarded; // 0x1000

        return new MozillaStatusHeaders(
            status.ToString("x4", CultureInfo.InvariantCulture),
            (receiptHandled ? (uint)MsfMessageFlags.ReceiptHandled : 0).ToString("x8", CultureInfo.InvariantCulture),
            string.Join(" ", keys));
    }

    /// <summary>Convenience overload for a read-back <see cref="PstMailMessage"/>.</summary>
    public static MozillaStatusHeaders Map(PstMailMessage message, Action<string>? onWarning = null, TagTable? tags = null, bool receiptHandled = false)
        => Map(message.IsRead, message.IsReplied, message.IsForwarded, message.Categories, onWarning, message.IsFlagged, tags, receiptHandled, message.Tags);
}
