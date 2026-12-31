// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
namespace Mail2Pst.Core.Models;

public sealed class AppointmentRecord
{
    public string Subject { get; set; } = "";
    public string? Body { get; set; }                 // plain text (DESCRIPTION)
    public string? BodyHtml { get; set; }             // ALTREP HTML alternate, if present

    public DateTime StartUtc { get; set; }            // event_start as UTC instant
    public DateTime EndUtc { get; set; }              // event_end as UTC instant
    /// <summary>What the clock counts from the start to the end of each date of a series, when that is not what passes in the first one.</summary>
    internal TimeSpan? ClockLength { get; set; }
    public bool IsAllDay { get; set; }                // flags & 4
    public TimeZoneInfo? TimeZone { get; set; }       // resolved display zone (null = floating/all-day)

    public string? Location { get; set; }
    public int BusyStatus { get; set; } = 2;          // 0=Free 1=Tentative 2=Busy 3=OOF 4=working elsewhere
    public int Importance { get; set; } = 1;          // 0/1/2
    public int Sensitivity { get; set; }              // 0 normal / 2 private / 3 confidential
    public IReadOnlyList<string> Categories { get; set; } = Array.Empty<string>();

    public bool ReminderSet { get; set; }
    public int ReminderMinutesBefore { get; set; }    // PidLidReminderDelta (appointments use a delta)

    /// <summary>When it comes, if that is not the start less the minutes: it was put off, or belongs after the start.</summary>
    public DateTime? ReminderSignalUtc { get; set; }
    /// <summary>How long before the start the reminder comes. Below zero it comes after the start.</summary>
    internal TimeSpan ReminderLead { get; set; }
    /// <summary>The reminder is over. Outlook keeps its minutes and turns it off.</summary>
    public bool ReminderDone { get; set; }

    public bool IsCancelled { get; set; }
    /// <summary>The organizer wants no proposals for another time.</summary>
    public bool NoCounterProposal { get; set; }
    /// <summary>How often the organizer changed the meeting.</summary>
    public int Sequence { get; set; }
    public DateTime? CreatedUtc { get; set; }
    public DateTime? ModifiedUtc { get; set; }
    public IReadOnlyList<UserField> UserFields { get; set; } = Array.Empty<UserField>();

    public string SourceId { get; set; } = "";        // cal_events.id, for skip/warning messages

    public AppointmentAttendee? Organizer { get; set; }
    public IReadOnlyList<AppointmentAttendee> Attendees { get; set; } = Array.Empty<AppointmentAttendee>();

    /// <summary>
    /// What the user answered, when somebody else organises the meeting. "None" when the user is no guest of it. Null when it
    /// is the user's own, or when nobody knows.
    /// </summary>
    public AttendeeResponse? Answer { get; set; }
    /// <summary>The user has sent the invitations.</summary>
    public bool WasSent { get; set; }
    /// <summary>A date of a meeting: Outlook shows its organizer also when nobody else is left on it.</summary>
    internal bool IsMeetingDate { get; set; }
    /// <summary>When the invitation that the user got was written.</summary>
    public DateTime? InvitationUtc { get; set; }
    /// <summary>The source does not say when the event was made, so the time of creation is that of the conversion.</summary>
    internal bool HasNoStamps { get; set; }
    /// <summary>What Outlook shows as the time of the invitation. Null when nobody knows it.</summary>
    internal DateTime? SentUtc => (Answer is not null ? InvitationUtc : HasNoStamps ? null : CreatedUtc) is { Year: >= 1601 } time ? time : null;

    public string? OriginatingTimeZoneId { get; set; }   // canonical IANA/Olson id (event_start_tz)
    /// <summary>The time zone of the end, as the source names it. It can be another one than that of the start.</summary>
    public string? EndTimeZoneId { get; set; }
    public RecurrenceSpec? Recurrence { get; set; }
    public IReadOnlyList<RecurrenceInstanceId> DeletedOccurrences { get; set; } = Array.Empty<RecurrenceInstanceId>();
    public IReadOnlyList<AppointmentException> Exceptions { get; set; } = Array.Empty<AppointmentException>();

    /// <summary>The attachment lines of the source, before the files are looked up.</summary>
    internal IReadOnlyList<Calendar.RawSideText> SourceAttachments { get; set; } = Array.Empty<Calendar.RawSideText>();
    /// <summary>Further items of the same event: a rule that Outlook needs several series for, or a date it cannot keep in the series.</summary>
    internal IReadOnlyList<AppointmentRecord> Others { get; set; } = Array.Empty<AppointmentRecord>();
    /// <summary>What the export needs to make the same event again.</summary>
    internal Writing.ItemMark? Mark { get; set; }
    /// <summary>Values that an export of Outlook had kept in the source, for their places in Outlook.</summary>
    internal IReadOnlyList<Writing.MeetingValue> Kept { get; set; } = [];
    internal AppointmentRecord Copy() => (AppointmentRecord)MemberwiseClone();

    public IReadOnlyList<CalendarAttachment> Attachments { get; set; } = Array.Empty<CalendarAttachment>();

    /// <summary>
    /// Raw 56-byte GlobalObjectId blob, hex-decoded from an Exchange-cached event id.
    /// Null when the source id is a Mozilla UUID, CalDAV UID, or otherwise not a GOID
    /// (Outlook generates a GOID on demand for non-Exchange items).
    /// </summary>
    public byte[]? GlobalObjectId { get; set; }
}
