// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Globalization;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Calendar;

namespace Mail2Pst.Core.Reverse;

/// <summary>What an Outlook follow-up flag holds beyond a star. Times are UTC. Start and due are dates, at 00:00.</summary>
/// <param name="Status">0 for a reminder without a flag, 1 finished, 2 flagged.</param>
/// <param name="Title">The title in the task list. Null when it is the subject of the mail.</param>
/// <param name="Reminder">Null when no reminder will ring.</param>
/// <param name="Snoozed">When the reminder rings again, if the user put it off.</param>
/// <param name="Completed">The day that Outlook shows, and <paramref name="CompletedAt"/> when it was marked.</param>
/// <param name="ToDo">Whether the mail is in the To-Do list. A flag without a date can be either.</param>
/// <param name="Order">Its place in the To-Do list: the ticks of a time, a slash and the digits that divide equal times.</param>
/// <param name="StartAt">The time of day that a task in Thunderbird had, see <see cref="FollowUpTime"/>. Outlook shows only the day.</param>
internal sealed record FollowUpFlag(int Status, int Colour, string? Text, string? Title, DateTime? Start, DateTime? Due,
    DateTime? Reminder, DateTime? Snoozed, DateTime? Completed, DateTime? CompletedAt, bool ToDo = false, string? Order = null, string? StartAt = null, string? DueAt = null)
{
    internal const int Finished = 1, Flagged = 2;

    /// <summary>The moment at which the reminder is due. Null when there is none.</summary>
    internal DateTime? Rings => Snoozed ?? Reminder;

    /// <summary>
    /// The moment at which Thunderbird shows the reminder, when it has the task from <paramref name="from"/> on. It looks only at
    /// tasks between a month ago and a month ahead, by their dates. A time that has passed by then is shown at once when the task
    /// is still to come. Null when it never shows it.
    /// </summary>
    internal DateTime? ShownInThunderbird(DateTime from)
    {
        const int month = 28;
        if (Rings is not { } ring) return null;
        DateTime seen = Start is { } start && start.AddDays(-month) > from ? start.AddDays(-month) : from;      // it knows the task from here on
        DateTime shown = ring > seen ? ring : seen;
        if ((Due ?? Start) is { } last && (shown - last).TotalDays > month) return null;
        return ring > seen || Start > seen || Due > seen ? shown : null;
    }

    internal bool IsEmpty => this == new FollowUpFlag(0, 0, null, null, null, null, null, null, null, null);
}

/// <summary>
/// The time of day of a start or due date, which a flag has no place for: a moment in UTC and the time zone in which it was
/// chosen, or a clock time and "floating". It counts only as long as the flag has the same day.
/// </summary>
internal static partial class FollowUpTime
{
    internal const string PropertyName = "ContinuMailFlagTimes";
    private const string Floating = "floating";

    [GeneratedRegex(@"^(\d{8}T\d{6}) (floating)$|^(\d{8}T\d{6}Z) ([A-Za-z0-9_+/-]{1,64})$", RegexOptions.CultureInvariant)]
    private static partial Regex Form();

    /// <summary>Null when the zone has no name that every computer knows.</summary>
    internal static string? Of(DateTime time, TimeZoneResolution zone)
    {
        string text = time.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
        if (zone.IsFloating) return $"{text} {Floating}";
        string? id = zone.Since is not null || zone.ResolvedId is null ? null : zone.ResolvedId.Contains(' ') && TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.ResolvedId, out string? iana) ? iana : zone.ResolvedId;
        return $"{text}Z {id}" is var made && DayOf(made) is not null ? made : null;
    }

    private static DateTime? DayOf(string? value)
    {
        if (value is null || Form().Match(value) is not { Success: true } m || FollowUpCalendar.TimeOf(m.Groups[1].Success ? m.Groups[1].Value + "Z" : m.Groups[3].Value) is not { } time || time.Year is < 1601 or > 9998) return null;
        return m.Groups[1].Success ? time.Date : TimeZoneResolver.Resolve(m.Groups[4].Value) is { Zone: { } zone } ? DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(time, zone).Date, DateTimeKind.Utc) : null;
    }

    /// <summary>The time, unless the flag has another day now.</summary>
    internal static string? For(DateTime? day, string? value) => day is { } date && DayOf(value) == date ? value : null;

    /// <summary>The value in a calendar, and the zone.</summary>
    internal static (string Time, string Zone) Parts(string value) => (value.Split(' ')[0], value.Split(' ')[1]);

    internal static string? Text(FollowUpFlag flag) => flag.StartAt is null && flag.DueAt is null ? null : $"{flag.StartAt};{flag.DueAt}";
    internal static (string? Start, string? Due) Read(string? text) => text?.Split(';') is [var start, var due] ? (start, due) : (null, null);
}
