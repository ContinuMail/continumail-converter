// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// The daylight saving rule of a time zone in the year of an appointment, as a zone with that rule only.
/// Outlook stores one rule with an appointment. When it is not the rule that Windows has for that year, Outlook
/// takes the clock time by the stored rule and moves the appointment to that clock time under the rule of Windows.
/// The rule is read from the offsets of the zone, because its rules look different on each platform.
/// </summary>
internal static class OutlookTimeZone
{
    internal static TimeZoneInfo InYearOf(TimeZoneInfo zone, DateTime utc)
    {
        if (!zone.SupportsDaylightSavingTime && zone.GetAdjustmentRules().Length == 0) return zone;
        TimeSpan here = zone.GetUtcOffset(utc);
        return Years.GetOrAdd((zone, zone.DisplayName, utc.Year is > 1 and < 9999 ? (utc + here).Year : utc.Year, here), static k => InYear(k.Zone, k.Year, k.Offset));
    }

    // It takes a look at each day of the year, and many events are in the same one.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(TimeZoneInfo Zone, string Name, int Year, TimeSpan Offset), TimeZoneInfo> Years = new();

    private static TimeZoneInfo InYear(TimeZoneInfo zone, int year, TimeSpan offset)
    {
        List<(DateTime Utc, TimeSpan Before, TimeSpan After)> changes = Changes(zone, year);
        if (changes.Count != 2 || changes[0].Before != changes[1].After)
            return Fixed(zone, offset);

        var start = changes.Single(c => c.After > c.Before);
        var end = changes.Single(c => c.After < c.Before);
        TimeSpan standard = start.Before, delta = start.After - start.Before;
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, delta,
            Transition(zone, start.Utc + start.Before, up: true), Transition(zone, end.Utc + end.Before, up: false));
        return TimeZoneInfo.CreateCustomTimeZone(zone.Id, standard, zone.DisplayName, zone.StandardName, zone.DaylightName, new[] { rule });
    }

    private static TimeZoneInfo Fixed(TimeZoneInfo zone, TimeSpan offset) =>
        TimeZoneInfo.CreateCustomTimeZone(zone.Id, offset, zone.DisplayName, zone.StandardName);

    private static List<(DateTime Utc, TimeSpan Before, TimeSpan After)> Changes(TimeZoneInfo zone, int year)
    {
        var found = new List<(DateTime, TimeSpan, TimeSpan)>();
        if (year is < 2 or > 9997) return found;
        DateTime day = new(year, 1, 1, 0, 0, 0, DateTimeKind.Utc), last = day.AddYears(1);
        TimeSpan before = zone.GetUtcOffset(day);
        for (; day < last; day = day.AddDays(1))
        {
            TimeSpan after = zone.GetUtcOffset(day.AddDays(1));
            if (after == before) continue;
            DateTime low = day, high = day.AddDays(1);
            while (high - low > TimeSpan.FromMinutes(1))
            {
                DateTime middle = low.AddMinutes(Math.Floor((high - low).TotalMinutes / 2));
                if (zone.GetUtcOffset(middle) == before) low = middle; else high = middle;
            }
            found.Add((high, before, after));
            before = after;
        }
        return found;
    }

    /// <summary>The day as "second Sunday" or "last Sunday", whichever fits the years after it best.</summary>
    private static TimeZoneInfo.TransitionTime Transition(TimeZoneInfo zone, DateTime local, bool up)
    {
        int week = (local.Day - 1) / 7 + 1;
        if (local.Day + 7 > DateTime.DaysInMonth(local.Year, local.Month) && week < 5)
        {
            for (int year = local.Year + 1; year <= local.Year + 6; year++)
            {
                DateTime? next = Changes(zone, year).Where(c => c.After > c.Before == up).Select(c => (DateTime?)(c.Utc + c.Before)).FirstOrDefault();
                if (next is not { } n || n.Month != local.Month || n.DayOfWeek != local.DayOfWeek) break;
                bool counted = (n.Day - 1) / 7 + 1 == week, final = n.Day + 7 > DateTime.DaysInMonth(n.Year, n.Month);
                if (counted != final) { if (final) week = 5; break; }
            }
        }
        return TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1) + local.TimeOfDay, local.Month, week, local.DayOfWeek);
    }
}
