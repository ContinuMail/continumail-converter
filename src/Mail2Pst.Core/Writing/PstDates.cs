// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Models;

namespace Mail2Pst.Core.Writing;

/// <summary>A PST counts time from 1 January 1601. Earlier dates have no place in it.</summary>
internal static class PstDates
{
    // Two days later, so that no time zone moves a date below the start.
    private static readonly DateTime First = new(1601, 1, 3);

    internal static bool Fits(DateTime date) => date >= First;

    internal static bool Fits(TaskRecord task) =>
        new[] { task.StartDate, task.DueDate, task.CompletedDate, task.ReminderTime }.All(d => d is not { } date || Fits(date.UtcDateTime))
        && Fits(task.Recurrence);

    internal static bool Fits(AppointmentRecord item)
    {
        long minutes = item.ReminderSet ? Math.Max(0L, item.ReminderMinutesBefore) : 0;
        return item.StartUtc >= First && item.EndUtc >= First && (item.StartUtc - First).TotalMinutes >= minutes && Fits(item.Recurrence)
            && item.DeletedOccurrences.All(d => Fits(d.OriginalStartUtc))
            && item.Exceptions.All(e => Fits(e.OriginalInstance.OriginalStartUtc) && Fits(e.NewStartUtc ?? First) && Fits(e.NewEndUtc ?? First));
    }

    private static bool Fits(RecurrenceSpec? series) =>
        series is null || (Fits(series.FirstStartUtc) && Fits(series.LastDay ?? First));
}
