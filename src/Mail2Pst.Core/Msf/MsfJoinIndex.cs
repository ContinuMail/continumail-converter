// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Mail2Pst.Core.Msf;

/// <summary>
/// Finds the row of the index that belongs to a mail: by its place in the file, else by its Message-ID.
/// An ID that several rows have never matches (TryGetUnique false), unless all of them say the same.
/// </summary>
internal sealed class MsfJoinIndex
{
    private readonly Dictionary<string, MsfMessage> _byId;
    private readonly HashSet<string> _dup;
    private readonly Dictionary<long, MsfMessage?> _byPlace = new();
    private readonly Dictionary<string, MsfMessage?> _agreed = new(StringComparer.Ordinal);

    private MsfJoinIndex(Dictionary<string, MsfMessage> byId, HashSet<string> dup)
    {
        _byId = byId;
        _dup = dup;
    }

    private readonly Dictionary<string, bool?> _read = new(StringComparer.Ordinal);

    /// <summary>Whether the index has a row without an ID, which only its place can match.</summary>
    public bool HasRowWithoutId { get; private set; }

    /// <param name="onlyByPlace">Rows that say which mail they are for. Their ID finds no other.</param>
    public static MsfJoinIndex Build(MsfReadResult msf, Func<MsfMessage, bool>? onlyByPlace = null)
    {
        ArgumentNullException.ThrowIfNull(msf);
        var byId = new Dictionary<string, MsfMessage>(StringComparer.Ordinal);
        var dup = new HashSet<string>(StringComparer.Ordinal);
        foreach (MsfMessage m in msf.Messages)
        {
            string? key = MessageIdNormalizer.NormalizeForJoin(m.MessageId);
            if (key is null || onlyByPlace?.Invoke(m) == true) continue;
            // On a duplicate, drop the first-seen entry too so _byId and _dup stay consistent (SP3 rule).
            if (!byId.TryAdd(key, m)) { byId.Remove(key); dup.Add(key); }
        }
        var index = new MsfJoinIndex(byId, dup);
        foreach (MsfMessage m in msf.Messages)
        {
            if (m.LiveOffset is { } place) Agree(index._byPlace, place, m);
            if (onlyByPlace?.Invoke(m) == true) continue;
            string group = IdOf(m) ?? "";
            if (!index._read.TryAdd(group, m.IsRead) && index._read[group] != m.IsRead) index._read[group] = null;
            if (IdOf(m) is not { } key) index.HasRowWithoutId = true;
            else if (dup.Contains(key)) Agree(index._agreed, key, m);
        }
        return index;

        static void Agree<T>(Dictionary<T, MsfMessage?> rows, T key, MsfMessage m) where T : notnull
        {
            if (!rows.TryAdd(key, m) && rows[key] is { } other && !SameState(other, m)) rows[key] = null;
        }
    }

    // Thunderbird makes up an ID for a mail that has none.
    private static string? IdOf(MsfMessage row) =>
        MessageIdNormalizer.NormalizeForJoin(row.MessageId) is { } id && !id.StartsWith("<md5:", StringComparison.Ordinal) ? id : null;

    // A mail is never left out as deleted when it is not certain which one was.
    private static bool SameState(MsfMessage a, MsfMessage b) =>
        a.IsRead == b.IsRead && a.IsReplied == b.IsReplied && a.IsForwarded == b.IsForwarded && a.IsFlagged == b.IsFlagged &&
        !a.IsExpunged && !b.IsExpunged && a.IsJunk == b.IsJunk && a.Priority == b.Priority && a.Keywords.SequenceEqual(b.Keywords, StringComparer.Ordinal);

    /// <summary>The row for the mail at this place. An index can be older than the file, so the IDs must be the same.
    /// Where there is none to compare, the places must be proven (<paramref name="proven"/>).</summary>
    public bool TryGetAt(long place, string? normalizedId, bool proven, out MsfMessage row)
    {
        row = null!;
        if (!_byPlace.TryGetValue(place, out MsfMessage? found) || found is null) return false;
        row = found;
        return IdOf(found) is { } id && normalizedId is not null ? id == normalizedId : proven;
    }

    public bool HasRowAt(long place) => _byPlace.ContainsKey(place);

    /// <summary>The state that all rows with this ID have.</summary>
    public bool TryGetAgreed(string normalizedId, out MsfMessage row) => _agreed.TryGetValue(normalizedId, out row!) && row is not null;

    /// <summary>Whether the mail was read, when all rows that can be meant say the same: those with its ID, or those without one.</summary>
    public bool? ReadOf(string? normalizedId) => _read.GetValueOrDefault(normalizedId ?? "");

    public bool IsDuplicateMsfId(string normalizedId) => _dup.Contains(normalizedId);

    public bool TryGetUnique(string normalizedId, out MsfMessage row) => _byId.TryGetValue(normalizedId, out row!);
}
