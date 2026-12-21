// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Diagnostics;
using Mail2Pst.Core.Reverse;

namespace Mail2Pst.Cli;

// One progress line per message made console output, not conversion, the main cost of
// large exports. Pass the first tick, each folder change and at most one tick per interval.
// The terminal "done" event carries the final count.
internal sealed class ExportProgressGate(TimeSpan interval, Func<long>? clockMs = null)
{
    private readonly Func<long> _clockMs = clockMs ?? (() => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency);
    private readonly long _intervalMs = (long)interval.TotalMilliseconds;
    private string? _folder;
    private long _last = long.MinValue;

    public bool ShouldEmit(ExportProgress progress)
    {
        long now = _clockMs();
        if (progress.CurrentFolder == _folder && now - _last < _intervalMs) return false;
        _folder = progress.CurrentFolder;
        _last = now;
        return true;
    }
}
