// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Mail2Pst.Core.Msf;

public sealed record LiveOffsetFilterResult(
    bool Active,
    IReadOnlySet<long> Live,
    int LiveRows,
    int DuplicateLiveOffsets,
    string? DisabledReason);

/// <summary>
/// Decides whether the places that a folder's index (.msf) lists can be used. Every row must have a place in the
/// file, and a mail must begin at each of them. Otherwise the index belongs to another state of the file. Pure: no I/O.
/// </summary>
public static class LiveOffsetFilter
{
    private static readonly IReadOnlySet<long> None = new HashSet<long>();

    public static LiveOffsetFilterResult Evaluate(
        IReadOnlyList<long?> liveOffsets, Func<long, bool> isMail, long fileLength)
    {
        LiveOffsetFilterResult Disabled(string reason) => new(false, None, liveOffsets.Count, 0, reason);

        if (liveOffsets.Count == 0) return Disabled("empty live set");
        var live = new HashSet<long>(liveOffsets.Count);
        foreach (long? place in liveOffsets)
        {
            if (place is not { } offset || offset < 0 || offset >= fileLength)
                return Disabled("row without usable offset");
            live.Add(offset);
        }
        // In file order, because each one is read from the disk.
        if (!live.Order().All(isMail)) return Disabled("live offset did not match an mbox boundary");
        return new(true, live, liveOffsets.Count, liveOffsets.Count - live.Count, null);
    }
}
