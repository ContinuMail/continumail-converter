// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.IO;

namespace Mail2Pst.Core.Parsing.Mbox;

/// <summary>One result from the mbox boundary engine: either a materialized message buffer
/// (or <c>null</c> in count/offset mode) OR an "oversized" marker for a message that exceeded the
/// max-message-size cap and was skipped without being fully buffered.</summary>
internal readonly record struct MessageChunk(SpillableMessageBuffer? Buffer, long Offset, long Bytes, bool IsOversized)
{
    /// <summary>Where the mail ends in the file.</summary>
    public long End { get; init; }
    /// <summary>So many of its lines end in LF alone.</summary>
    public int BareLines { get; init; }
    /// <summary>"From " lines at the start of this mail or in its text that can be a new mail as well as text.</summary>
    public int Unclear { get; init; }
    /// <summary>In its text is the mark that Thunderbird writes at the start of a mail, and not that of a deleted one.</summary>
    public bool HasOtherMark { get; init; }
    public IReadOnlyList<string>? OtherIds { get; init; }
    /// <summary>An unprotected "From " line in this mail is certainly text.</summary>
    public bool HasPlainFromLine { get; init; }
    /// <summary>Header fields that were left out, because all of them together are over the limit.</summary>
    public bool HasLargeHeader { get; init; }
    /// <summary>The first line is no header field, and was left out because fields follow it. There can be more such lines.</summary>
    public bool HasBadFirstLine { get; init; }
    /// <summary>These lines, or the line of an mbox file that stands there. The PST has them among the internet headers.</summary>
    public MemoryStream? StrayLines { get; init; }
    public bool BeginsWithEmptyLine { get; init; }
    public bool HasOtherLineEnds { get; init; }      // the bytes of the file are not these
}
