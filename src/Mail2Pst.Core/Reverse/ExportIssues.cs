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
    private sealed class Adapter<T>(Action<T, string, IssueOrigin> collect, Action<string?, int?, string?>? locate, Action<T, string, IssueOrigin, int>? counted)
    {
        public void Locate(string? folder, int? index, string? name) => locate?.Invoke(folder, index, name);
        public void Legacy(T value) => collect(value, "unclassified", IssueOrigin.Converter);
        public void Record(T value, string code, IssueOrigin origin, int count)
        {
            if (counted is null) collect(value, code, origin);
            else counted(value, code, origin, count);
        }
    }

    internal static Action<T> Sink<T>(Action<T, string, IssueOrigin> collect, Action<string?, int?, string?>? locate = null,
        Action<T, string, IssueOrigin, int>? counted = null) =>
        new Adapter<T>(collect, locate, counted).Legacy;

    internal static void Locate(this Action<string> sink, string? folder, int? index, string? name = null) =>
        (sink.Target as Adapter<string>)?.Locate(folder, index, name);

    internal static void Report<T>(this Action<T> sink, string code, T value,
        IssueOrigin origin = IssueOrigin.Converter, int count = 1)
    {
        if (sink.Target is Adapter<T> adapter && sink == adapter.Legacy)
            adapter.Record(value, code, origin, count);
        else
            sink(value);
    }

    internal static void ReadFailure<T>(this Action<T> sink, Exception error, string code, T value)
    {
        // PSTFileFormat verifies block/page checksums and signatures. Never infer damage from text.
        // The code keeps what was lost and adds the evidence.
        if (error is PSTFileFormat.InvalidChecksumException)
            sink.Report(code + "-checksum", value, IssueOrigin.Source);
        else
            sink.Report(code, value);
    }
}
