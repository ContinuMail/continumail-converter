// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
namespace Mail2Pst.Core.Models;

public enum RecurrenceFrequency { Daily, Weekly, Monthly, MonthlyNth, Yearly, YearlyNth }
public enum RecurrenceEndKind { NoEnd, Count, Until }

/// <summary>Original-occurrence identity. TimeZoneId is the canonical IANA/Olson id (or a tzone:// Windows id) verbatim from TB.</summary>
public sealed record RecurrenceInstanceId(
    DateTime OriginalStartUtc, DateTime OriginalStartLocal, string? TimeZoneId, bool IsDateOnly);

public sealed class RecurrenceSpec
{
    public RecurrenceFrequency Frequency { get; set; }
    public int Interval { get; set; } = 1;     // in RecurrenceType natural units (years for yearly)
    public DayOfWeek[] DaysOfWeek { get; set; } = Array.Empty<DayOfWeek>();
    public int? DayOfMonth { get; set; }
    public int? NthOccurrence { get; set; }     // 1..4, -1 = last
    public int? Month { get; set; }
    public RecurrenceEndKind EndKind { get; set; }
    public int? Count { get; set; }
    public DateTime FirstStartUtc { get; set; }
    public DateTime FirstStartLocal { get; set; }
    /// <summary>The last day of the series in its own time zone. Null when it has no end.</summary>
    public DateTime? LastDay { get; set; }
    /// <summary>The day that starts a week. It matters when a series skips weeks.</summary>
    public DayOfWeek WeekStart { get; set; } = DayOfWeek.Sunday;
    /// <summary>Days of the pattern on which a repeated task has no date (DeletedInstanceDates). Outlook 16 passes over them when it makes the next date,
    /// although MS-OXOTASK 2.2.2.2.15 wants none. Not for appointments, which have <see cref="AppointmentRecord.DeletedOccurrences"/>.</summary>
    public DateTime[] LeftOut { get; set; } = Array.Empty<DateTime>();
    /// <summary>Dates of the pattern of a repeated task that are on another day (the day in DeletedInstanceDates, the new one in ModifiedInstanceDates). Whole days only:
    /// with a time of day Outlook 16 never leaves that date.</summary>
    public (DateTime From, DateTime To)[] Moved { get; set; } = Array.Empty<(DateTime, DateTime)>();

    internal RecurrenceSpec Copy() => (RecurrenceSpec)MemberwiseClone();

    /// <summary>The number of dates of a series that ends, with those that are left out.</summary>
    internal int DateCount() => Count ?? Calendar.RecurrencePlanner.OutlookDates(this, FirstStartLocal.Date, LastDay!.Value.Date).Count();
}

/// <summary>One changed date of a series. A field that is null is the same as in the series.</summary>
public sealed class AppointmentException
{
    /// <summary>When the date itself was changed.</summary>
    public DateTime? CreatedUtc { get; init; }
    public DateTime? ModifiedUtc { get; init; }
    public required RecurrenceInstanceId OriginalInstance { get; set; }
    public DateTime? NewStartUtc { get; set; }
    public DateTime? NewEndUtc { get; set; }
    public bool? IsAllDay { get; set; }
    public string? Subject { get; set; }
    public string? Location { get; set; }
    public string? Body { get; set; }
    public string? BodyHtml { get; set; }
    public int? BusyStatus { get; set; }
    public int? Importance { get; set; }
    public bool? ReminderSet { get; set; }
    public int? ReminderMinutesBefore { get; set; }
    /// <summary>The same with seconds, for the time of the next reminder.</summary>
    internal TimeSpan? ReminderLead { get; set; }
    public int Sequence { get; set; }
    /// <summary>This date was cancelled and the series was not, or the other way round.</summary>
    public bool? IsCancelled { get; set; }
    /// <summary>Whether the organizer wants no proposals for another time of this date.</summary>
    public bool? NoCounterProposal { get; set; }
    /// <summary>Who organizes this date, when only the date has people. Else it is the one of the series.</summary>
    public AppointmentAttendee? Organizer { get; set; }
    /// <summary>When only the date has people: the user has sent the invitations to this date.</summary>
    public bool WasSent { get; set; }
    /// <summary>When only the date has people: what Outlook shows as the time of the invitation.</summary>
    internal DateTime? SentUtc { get; set; }
    /// <summary>All the people of this date, when they are others than those of the series.</summary>
    public IReadOnlyList<AppointmentAttendee>? Attendees { get; set; }
    /// <summary>This date has people and its series has none.</summary>
    internal bool IsOnlyMeeting(AppointmentRecord series) => series.Attendees.Count == 0 && Attendees is { Count: > 0 };
    /// <summary>What the user answered for this date, when it is not the answer to the series.</summary>
    public AttendeeResponse? Answer { get; set; }
    /// <summary>Null when this date has the files of the series.</summary>
    public bool? HasFiles { get; set; }
    /// <summary>The files of this date, when they are others than those of the series.</summary>
    public IReadOnlyList<CalendarAttachment> Attachments { get; set; } = Array.Empty<CalendarAttachment>();
    internal IReadOnlyList<Calendar.RawSideText> SourceAttachments { get; set; } = Array.Empty<Calendar.RawSideText>();
    /// <summary>Values that an export of Outlook had kept, when they are others than those of the series.</summary>
    internal IReadOnlyList<Writing.MeetingValue> Kept { get; set; } = [];
}
