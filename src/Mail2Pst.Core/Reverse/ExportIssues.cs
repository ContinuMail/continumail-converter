// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using Mail2Pst.Core.Reporting;

namespace Mail2Pst.Core.Reverse;

// Preserve the public Action<T> callbacks (including injected reconstructors). Only the
// runner's own adapters accept metadata. Plain callbacks still receive the original value.
internal static class ExportIssues
{
    private sealed class Adapter<T>(Action<T, string, IssueOrigin> collect, Action<string?, int?>? locate)
    {
        public void Locate(string? folder, int? index) => locate?.Invoke(folder, index);
        public void Legacy(T value) => collect(value, "unclassified", IssueOrigin.Converter);
        public void Record(T value, string code, IssueOrigin origin) => collect(value, code, origin);
    }

    internal static Action<T> Sink<T>(Action<T, string, IssueOrigin> collect, Action<string?, int?>? locate = null) =>
        new Adapter<T>(collect, locate).Legacy;

    internal static void Locate(this Action<string> sink, string? folder, int? index) =>
        (sink.Target as Adapter<string>)?.Locate(folder, index);

    internal static void Report<T>(this Action<T> sink, string code, T value,
        IssueOrigin origin = IssueOrigin.Converter)
    {
        if (sink.Target is Adapter<T> adapter && sink == adapter.Legacy)
            adapter.Record(value, code, origin);
        else
            sink(value);
    }

    internal static void ReadFailure<T>(this Action<T> sink, Exception error, string code, T value)
    {
        // PSTFileFormat verifies block/page checksums and signatures. Never infer damage from text.
        if (error is PSTFileFormat.InvalidChecksumException)
            sink.Report("pst-checksum-mismatch", value, IssueOrigin.Source);
        else
            sink.Report(code, value);
    }
}
