// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
namespace Mail2Pst.Core.Models;

public enum TaskStatusKind
{
    NotStarted = 0,   // PidLidTaskStatus 0
    InProgress = 1,   // 1
    Complete   = 2,   // 2
    Waiting    = 3,   // 3 (waiting on someone else)
    Deferred   = 4,   // 4
}

public sealed class TaskRecord
{
    public string Subject { get; set; } = "";
    public string? Body { get; set; }                     // plain text from DESCRIPTION
    public TaskStatusKind Status { get; set; } = TaskStatusKind.NotStarted;
    public int PercentComplete { get; set; }              // 0..100
    public DateTimeOffset? StartDate { get; set; }        // todo_entry
    public DateTimeOffset? DueDate { get; set; }          // todo_due
    public DateTimeOffset? CompletedDate { get; set; }    // the day of todo_completed
    public int Importance { get; set; } = 1;              // PidTagImportance 0=low 1=normal 2=high
    public int Sensitivity { get; set; }                  // PidTagSensitivity 0=normal 2=private 3=confidential
    public IReadOnlyList<string> Categories { get; set; } = Array.Empty<string>();

    /// <summary>The formatted text, if the source has one.</summary>
    public string? BodyHtml { get; set; }
    public DateTime? CreatedUtc { get; set; }
    public DateTime? ModifiedUtc { get; set; }
    public IReadOnlyList<UserField> UserFields { get; set; } = Array.Empty<UserField>();

    // Reminder — ABSOLUTE for tasks (as Outlook stores it: PidLidReminderTime + PidLidReminderSignalTime,
    // PidLidReminderDelta stays 0; the appointment-style minutes-before delta does NOT apply to tasks).
    public bool ReminderSet { get; set; }
    public DateTimeOffset? ReminderTime { get; set; }     // absolute reminder instant
    /// <summary>The time that the user put the reminder off to.</summary>
    public DateTimeOffset? ReminderSnoozedTo { get; set; }

    public string SourceId { get; set; } = "";            // cal_todos.id, for skip/warning messages

    // Recurrence — null for non-recurring tasks.
    public RecurrenceSpec? Recurrence { get; set; }

    public IReadOnlyList<CalendarAttachment> Attachments { get; set; } = Array.Empty<CalendarAttachment>();

    /// <summary>The attachment lines of the source, before the files are looked up.</summary>
    internal IReadOnlyList<Calendar.RawSideText> SourceAttachments { get; set; } = Array.Empty<Calendar.RawSideText>();
    /// <summary>Further tasks of the same source task, such as the dates that are done.</summary>
    internal IReadOnlyList<TaskRecord> Others { get; set; } = Array.Empty<TaskRecord>();
    /// <summary>What the export needs to make the same task again.</summary>
    internal Writing.ItemMark? Mark { get; set; }
    /// <summary>Values that an export of Outlook had kept in the source, for their places in Outlook.</summary>
    internal IReadOnlyList<Writing.MeetingValue> Kept { get; set; } = [];
    internal TaskRecord Copy() => (TaskRecord)MemberwiseClone();
}
