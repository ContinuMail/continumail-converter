// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Reporting;

namespace Mail2Pst.Core;

// Keep the public List<string> APIs. Conversion owns these append-only lists until
// reporting. A legacy or changed entry has no trustworthy classification.
internal sealed class ForwardWarnings : List<string>
{
    internal readonly Dictionary<int, ForwardWarning> Details = new();

    /// <summary>Takes back what turned out not to be so.</summary>
    internal void Drop(string code)
    {
        List<ForwardWarning> others = this.Classified().Where(w => w.Code != code).ToList();
        Clear(); Details.Clear();
        foreach (ForwardWarning w in others) this.Warn(w.Code, w.Message, w.Origin);
    }
}

/// <param name="Count">How many dates or other pieces of the item it is about. The message does not get into a report.</param>
internal readonly record struct ForwardWarning(string Code, string Message, IssueOrigin Origin, int Count = 1);

internal static class ForwardWarningExtensions
{
    /// <summary>The PST has the whole value, and Outlook shows it in another way or only in a user-defined field. Nothing is missing. What Outlook
    /// shows wrong, or what is not in the PST, is never here. <c>ItemInventory</c> looks for every value on its own.</summary>
    private static readonly HashSet<string> Kept =
    [
        "alarm-anchor-missing", "alarms-truncated", "attendee-duplicate-omitted", "calendar-local-link", "calendar-remote-link", "contact-birthday-unreadable", "contact-birthday-without-year",
        "contact-photo-external", "contact-photo-not-shown", "event-cancelled", "event-end-clamped", "event-fixed-utc", "event-misgrouped-override", "event-orphan-override",
        "recurrence-end-added", "reminder-after-start", "reminder-at-fixed-time", "seconds-rounded", "task-cancelled", "task-completed-recurrence", "task-misgrouped-override", "task-orphan-override", "task-picture-not-shown",
        "task-recurrence-anchor-missing",
    ];

    internal static void Warn(this List<string> messages, string code, string message,
        IssueOrigin? said = null, int count = 1)
    {
        IssueOrigin origin = said ?? (Kept.Contains(code) ? IssueOrigin.Destination : IssueOrigin.Converter);
        if (messages is ForwardWarnings warnings)
            warnings.Details[messages.Count] = new(code, message, origin, count);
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
