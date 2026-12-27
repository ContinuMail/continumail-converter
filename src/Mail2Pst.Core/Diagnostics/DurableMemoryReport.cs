// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Collections.Generic;
using System.Linq;

namespace Mail2Pst.Core.Diagnostics;

/// <summary>Per-accumulator-family residency at one snapshot. Bytes are payload (content) bytes;
/// Evictable = bytes in buffered full leaf DataBlocks that could safely be evicted (see BufferedBlockStore.BlockBufferResidencyForTest).</summary>
public readonly record struct FamilyResidency(
    string Family, int InstanceCount, long PayloadBytes, long PendingBytes, long EvictableBytes, long PinnedBytes);

/// <summary>Aggregate durable-memory snapshot for one PST part at one checkpoint.
/// Measurement-only: classifies the residual; it does not bound memory.</summary>
public sealed record DurableMemoryReport(
    IReadOnlyList<FamilyResidency> Families, long FileLengthBytes, int MessagesWritten)
{
    /// <summary>The evictable share from which evicting leaves would free most of the memory. Below it, eviction could not bound the memory.</summary>
    public const double EvictableDominantThreshold = 0.50;

    public long TotalDurableBytes => Families.Sum(f => f.PayloadBytes);
    public long EvictableBytes => Families.Sum(f => f.EvictableBytes);

    public double EvictableRatio =>
        TotalDurableBytes == 0 ? 0.0 : (double)EvictableBytes / TotalDurableBytes;

    /// <summary>"evictable-leaf-dominant" when evicting leaves would free at least half of the memory, otherwise "pinned-dominant".</summary>
    public string Classification =>
        EvictableRatio >= EvictableDominantThreshold ? "evictable-leaf-dominant" : "pinned-dominant";
}
