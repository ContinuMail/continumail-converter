// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Models;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// The bytes of the pattern of a series (0x8216), which also holds its deleted and changed dates. Outlook 16.0.20625 shows
/// one date in place of all when it is larger than about 8 KB, also when Outlook wrote it: 8,106 bytes are fine and 8,506 are not.
/// </summary>
internal static class SeriesSize
{
    /// <summary>No pattern may be larger.</summary>
    internal const int Limit = 8_000;
    /// <summary>For the pattern of a task (0x8116). Outlook 16 went through one of 17,170 bytes with 4,280 dates left out. Larger ones were not tried.</summary>
    internal const int TaskLimit = 17_170;
    /// <summary>What a part of a divided series gets, so that the user can still change dates in Outlook.</summary>
    internal const int Part = 6_000;
    /// <summary>All but the dates (MS-OXOCAL 2.2.1.44), with the longest form of the pattern.</summary>
    internal const int Base = 100, Deleted = 4;

    internal static int Of(int deleted, IEnumerable<AppointmentException> changed) => Base + deleted * Deleted + changed.Sum(Of);

    /// <summary>As if the state is always there. All else is as the writer has it.</summary>
    internal static int Of(AppointmentException x)
    {
        // It is a deleted and a moved date too. Then its times and flags, and the sizes of the empty parts.
        int size = 2 * Deleted + 14 + 4 + 12;
        foreach (string? text in new[] { x.Subject, x.Location }) if (text is not null) size += 4 + text.Length + 2 + 2 * text.Length;     // once in ANSI and once in Unicode
        if (x.Subject is not null || x.Location is not null) size += 12 + 4;
        return size + 4 * new object?[] { x.ReminderMinutesBefore, x.ReminderSet, x.BusyStatus, x.IsAllDay, x.HasFiles }.Count(v => v is not null);
    }
}
