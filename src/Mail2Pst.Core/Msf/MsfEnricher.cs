// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Models;

namespace Mail2Pst.Core.Msf;

public sealed class MsfEnrichmentOptions
{
    public IMsfTagResolver TagResolver { get; set; } = new DefaultMsfTagResolver();
    /// <summary>The addresses of the user, from all identities of the profile.</summary>
    internal System.Collections.Generic.IReadOnlySet<string> OwnAddresses { get; init; } = new System.Collections.Generic.HashSet<string>();
    public JunkHandlingMode JunkHandling { get; set; } = JunkHandlingMode.Off;
    public bool DropExpunged { get; set; }
}

public sealed class MsfEnrichmentResult
{
    public int Matched { get; set; }
    public int SkippedMissingId { get; set; }
    public int SkippedDuplicateId { get; set; }
    public int NoMsfMatch { get; set; }
    /// <summary>Mails for which the index has a state, but it does not say which mail has which.</summary>
    internal int Unassigned { get; set; }
    public int ExpungedMatched { get; set; }
    public int ExpungedDropped { get; set; }
    public int OrphanedCopiesDropped { get; set; }
    public int LiveOffsetFilterEnabledSources { get; set; }
    public int LiveOffsetFilterDisabledSources { get; set; }
    public int DuplicateLiveOffsets { get; set; }
}

/// <summary>
/// Joins .msf rows to MailMessages by place in the file, else by normalized Message-ID, and applies the
/// .msf's authoritative flags, junk, and tags. Pure; no I/O or file pairing (discovery pairs the files, the conversion reads them).
/// </summary>
public static class MsfEnricher
{
    public static MsfEnrichmentResult Enrich(
        IReadOnlyList<MailMessage> messages, MsfReadResult msf, MsfEnrichmentOptions options)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(msf);
        ArgumentNullException.ThrowIfNull(options);

        var result = new MsfEnrichmentResult();
        MsfJoinIndex index = MsfJoinIndex.Build(msf);
        // Batch mode keeps every message: the per-message keep return (used by the streaming
        // path to drop expunged messages) is intentionally discarded here.
        foreach (MailMessage mail in messages)
            _ = TryApply(mail, index, options, result);
        return result;
    }

    internal static bool TryApply(MailMessage mail, MsfJoinIndex index, MsfEnrichmentOptions options, MsfEnrichmentResult result) =>
        TryApply(mail, null, false, index, options, result);

    /// <summary>
    /// Applies one message. Increments EXACTLY ONE of matched/skippedMissingId/skippedDuplicateId/
    /// noMsfMatch on <paramref name="result"/>; mutates <paramref name="mail"/> only on a match.
    /// Returns false ONLY for a match by place where the row is expunged and options.DropExpunged is set
    /// (the message should be dropped, not written); true in every other case.
    /// </summary>
    /// <param name="offset">Where the mail begins in the file.</param>
    /// <param name="placesProven">Every row has a place, and a mail begins at each of them.</param>
    internal static bool TryApply(
        MailMessage mail, long? offset, bool placesProven, MsfJoinIndex index, MsfEnrichmentOptions options, MsfEnrichmentResult result)
    {
        string? key = MessageIdNormalizer.NormalizeForJoin(mail.MessageId);
        MsfMessage row;
        bool atPlace = index.TryGetAt(offset ?? -1, key, placesProven, out row);
        if (!atPlace)
        {
            // The index has a state for this place, but for a mail with another ID.
            bool refused = placesProven && offset is { } place && index.HasRowAt(place);
            // Without a place, only an ID of one row says which it is. One row applies to every copy of the mail in
            // the file (uncompacted IMAP folders have them). With proven places, a mail that has no row is an old
            // copy or new. Otherwise a row may be meant for this mail, and nobody can say which.
            if (key is null)
            {
                result.SkippedMissingId++;
                if (refused || index.HasRowWithoutId && !placesProven) result.Unassigned++;
                if (!refused && !placesProven) TakeRead();
                return true;
            }
            if (index.IsDuplicateMsfId(key))
            {
                if (!index.TryGetAgreed(key, out row))
                {
                    result.SkippedDuplicateId++;
                    if (refused || !placesProven) result.Unassigned++;
                    if (!refused) TakeRead();
                    return true;
                }
            }
            else if (!index.TryGetUnique(key, out row))
            {
                result.NoMsfMatch++;
                if (refused) result.Unassigned++;
                return true;
            }
            // The row stands at another mail with this ID. What this mail says about itself is more certain.
            if (placesProven && mail.ReadStateSource == ReadStateSource.Header) { result.NoMsfMatch++; return true; }
        }

        return ApplyRow(mail, row, atPlace, placesProven, options, result);

        // Nobody can say which row is meant, but all of them can say the same about this.
        void TakeRead()
        {
            if (mail.ReadStateSource != ReadStateSource.None || index.ReadOf(key) is not { } read) return;
            mail.IsRead = read;
            mail.ReadStateSource = ReadStateSource.Index;
        }
    }

    /// <summary>Gives the mail the state in its row.</summary>
    internal static bool ApplyRow(MailMessage mail, MsfMessage row, bool atPlace, bool placesProven, MsfEnrichmentOptions options, MsfEnrichmentResult result)
    {
        mail.MsfMatched = true;
        mail.LostItsEnd = atPlace && row.StoredSize > mail.LongestStoredSize;
        // .msf wins for scalar flags.
        mail.IsRead = row.IsRead;
        mail.ReadStateSource = ReadStateSource.Index;
        mail.IsReplied = row.IsReplied;
        mail.IsForwarded = row.IsForwarded;
        mail.IsFlagged = row.IsFlagged;
        mail.IsJunk = row.IsJunk;
        // Thunderbird notes only here that it answered a receipt request. On the user's own sent mail the mark means nothing.
        if (mail.ReadReceiptRequested is not null && mail.WasReceived && (row.RawFlags & MsfMessageFlags.ReceiptHandled) != 0) mail.ReadReceiptRequested = false;
        // .msf wins for priority too, but ONLY when it carries an explicit one (a user/filter can set
        // priority in Thunderbird without touching the mbox headers). notSet/none leaves the
        // header-derived importance intact — never clobber a header value with a .msf blank.
        if (row.Priority is >= 2 and <= 6 and var priority) mail.TakePriority(7 - priority);
        else mail.ShownImportance = MailImportance.Normal;

        var resolved = new List<string>(options.TagResolver.Resolve(row.Keywords));
        mail.TakeTagKeys(row.Keywords, options.TagResolver);
        mail.TagDoubt = options.TagResolver.DoubtOf(row.Keywords);
        mail.KeywordLeftOut = options.TagResolver.LeavesOut(row.Keywords);
        if (options.JunkHandling == JunkHandlingMode.Category && row.IsJunk) resolved.Add("Junk");
        MergeCategories(mail.Categories, resolved);

        result.Matched++;
        // With proven places, the deleted mail is another copy. Without them nobody knows which copy it is.
        if (row.IsExpunged && (atPlace || !placesProven))
        {
            result.ExpungedMatched++;
            mail.IsExpunged = true;
            if (options.DropExpunged && atPlace)
            {
                result.ExpungedDropped++;
                return false;
            }
        }
        return true;
    }

    // Append new categories to existing, dedupe ordinal, preserve first occurrence; never remove.
    private static void MergeCategories(List<string> existing, IReadOnlyList<string> additions)
    {
        var seen = new HashSet<string>(existing, StringComparer.Ordinal);
        foreach (string c in additions) if (seen.Add(c)) existing.Add(c);
    }
}
