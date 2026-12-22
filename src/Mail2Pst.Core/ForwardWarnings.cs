// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Generic;
using Mail2Pst.Core.Reporting;

namespace Mail2Pst.Core;

// Keep the public List<string> APIs. Conversion owns these append-only lists until
// reporting. A legacy or changed entry has no trustworthy classification.
internal sealed class ForwardWarnings : List<string>
{
    internal readonly Dictionary<int, ForwardWarning> Details = new();
}

internal readonly record struct ForwardWarning(string Code, string Message, IssueOrigin Origin);

internal static class ForwardWarningExtensions
{
    internal static void Warn(this List<string> messages, string code, string message,
        IssueOrigin origin = IssueOrigin.Converter)
    {
        if (messages is ForwardWarnings warnings)
            warnings.Details[messages.Count] = new(code, message, origin);
        messages.Add(message);
    }

    internal static IEnumerable<ForwardWarning> Classified(this IReadOnlyList<string> messages)
    {
        for (int i = 0; i < messages.Count; i++)
            yield return messages is ForwardWarnings warnings &&
                warnings.Details.TryGetValue(i, out var detail) && detail.Message == messages[i]
                ? detail : new("unclassified", messages[i], IssueOrigin.Converter);
    }
}
