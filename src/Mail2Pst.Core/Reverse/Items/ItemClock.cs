// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>How an item says its times: as days, on the clock of a zone, on any clock, or in UTC.</summary>
/// <param name="Name">Of the zone in the calendar file.</param>
internal sealed record ItemClock(ItemClock.Form Kind, ItemZone? Zone, string? Name)
{
    internal enum Form { Day, Zoned, Floating, Utc }
    internal static readonly ItemClock InUtc = new(Form.Utc, null, null);

    /// <summary>The rest of a line after its name.</summary>
    internal string At(DateTime utc) => Kind switch
    {
        Form.Day => ";VALUE=DATE:" + CalendarText.Day(DayOf(utc)),
        Form.Zoned => Named(Zone!.Clock(utc)),
        Form.Floating => ":" + CalendarText.Clock(Zone!.Clock(utc)),
        _ => ":" + CalendarText.Utc(utc),
    };

    private string Named(DateTime clock) => $";TZID={(Name!.AsSpan().IndexOfAny(":;,") >= 0 ? $"\"{Name}\"" : Name)}:{CalendarText.Clock(clock)}";

    /// <summary>The same for a date of a series, which Thunderbird knows by its time on the clock.</summary>
    internal string AtDate(ItemZone zone, DateTime clock) => Kind == Form.Zoned ? Named(clock) : At(zone.Utc(clock));

    /// <summary>How long before a time a reminder comes, on the clock, as Thunderbird counts it.</summary>
    /// <param name="exact">Whether that gives this moment. It is right for the other dates of a series all the same.</param>
    internal TimeSpan Before(DateTime utc, DateTime reminder, out bool exact)
    {
        exact = true;
        if (Kind == Form.Utc) return utc - reminder;
        DateTime On(DateTime time) => Kind == Form.Zoned ? Zone!.Clock(time) : TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(time, DateTimeKind.Utc), TimeZoneInfo.Local);
        TimeSpan before = On(utc) - On(reminder);
        // An hour that comes twice does not name a moment, see CalendarExtras.OnClock.
        bool twice = On(reminder.AddHours(1)) == On(reminder) || On(reminder.AddHours(-1)) == On(reminder);
        exact = !twice || utc - before == reminder;
        return before;
    }

    // Where the clock skips midnight, the day begins at one.
    private DateTime DayOf(DateTime utc) => (Zone is null ? utc : Zone.Clock(utc)) is var clock && clock.TimeOfDay == TimeSpan.Zero ? clock : clock.AddHours(clock.TimeOfDay.TotalHours > 12 ? 2 : 0).Date;

    /// <summary>The moment in the form in which Thunderbird keeps it.</summary>
    internal long Micros(DateTime utc) => ((Kind is Form.Day ? DayOf(utc) : Kind == Form.Floating ? Zone!.Clock(utc) : Kind == Form.Zoned ? Zone!.Thunderbird(Zone.Clock(utc)) : utc) - new DateTime(1970, 1, 1)).Ticks / 10;
}
