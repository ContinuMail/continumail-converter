// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System;

namespace Mail2Pst.Core.Scanning;

/// <summary>One row of a <see cref="ScanReport"/>: the per-source breakdown for a
/// single input file.</summary>
public sealed record SourceScanResult(
    string Id,
    string Path,
    string DisplayName,
    int Messages,
    long EstimatedBytes,
    long SourceBytes,
    DateTimeOffset? DateFrom,
    DateTimeOffset? DateTo,
    int Warnings,
    int Skipped)
{
    /// <summary>The source could not be read, so its numbers say nothing. Only when the scan was told to go on.</summary>
    public bool Failed { get; init; }
    /// <summary>When the source was written last, before it was read.</summary>
    public DateTime? Modified { get; init; }
    /// <summary>How many of the messages were deleted in Thunderbird and are still in the file.</summary>
    public int Deleted { get; init; }
}

/// <summary>Run-wide totals across every source in a <see cref="ScanReport"/>.</summary>
public sealed record ScanTotals(int Messages, long Bytes, long SourceBytes, int Sources);
