// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;
using PSTFileFormat;
// Alias disambiguates our model enum from PSTFileFormat.RecurrenceFrequency (the vendor blob type).
using RecurrenceFrequency = Mail2Pst.Core.Models.RecurrenceFrequency;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// Writes an <see cref="AppointmentRecord"/> as an IPM.Appointment item into an
/// IPF.Appointment (CalendarFolder) via the vendored <see cref="Appointment"/> substrate
/// (<see cref="SingleAppointment"/> for non-recurring, <see cref="RecurringAppointment"/>
/// for series masters).
/// </summary>
/// <remarks>
/// The properties are taken from an appointment that Outlook itself exported (2026-06-30).
/// Key decisions:
/// <list type="bullet">
///   <item>Timezone via <c>SetOriginalTimeZone(tz)</c> — only when a resolved zone is available;
///         floating events (null tz) skip it for single appointments. Recurring appointments
///         ALWAYS get a non-null zone (UTC fallback) so <c>RecurringAppointment.SaveChanges()</c>
///         never hits the Win32 system-TZ fallback.</item>
///   <item>Reminder uses a MINUTES-BEFORE DELTA (<c>PidLidReminderDelta</c>) + derived signal time —
///         unlike tasks, which use an absolute reminder instant.</item>
///   <item>A plain appointment gets no meeting status, as in Outlook's export. <c>PidLidAppointmentStateFlags</c> is only
///         written for a meeting (at least one attendee) or a cancelled event.</item>
///   <item>Common fields (body, categories, reminder, attendees) run for BOTH single and recurring paths.</item>
/// </list>
/// The caller must call <see cref="PSTFile.BeginSavingChanges"/> before this method
/// (named-property allocation requires it) and <see cref="PSTFolder.SaveChanges"/> +
/// <see cref="PSTFile.EndSavingChanges"/> after.
/// </remarks>
public sealed class AppointmentWriter
{
    /// <summary>
    /// Writes one appointment into <paramref name="folder"/> inside <paramref name="file"/>.
    /// Branches on <see cref="AppointmentRecord.Recurrence"/>: null → <see cref="SingleAppointment"/>;
    /// non-null → <see cref="RecurringAppointment"/>.
    /// </summary>
    public void WriteAppointment(PSTFile file, PSTFolder folder, AppointmentRecord a)
    {
        // Branch on recurrence: single vs. series master.
        Appointment appt = a.Recurrence is null
            ? SingleAppointment.CreateNewSingleAppointment(file, folder.NodeID)
            : RecurringAppointment.CreateNewRecurringAppointment(file, folder.NodeID);

        appt.InternetCodepage = 65001;  // override the 1255 Hebrew default (CreateNew* gotcha)
        appt.Subject = a.Subject;

        // Defensive normalization — AppointmentWriter must never emit invalid MAPI even if handed a
        // bad AppointmentRecord (it is called directly in tests / future pipelines, not only via the mapper).
        int busy        = a.BusyStatus  is >= 0 and <= 4  ? a.BusyStatus  : 2;   // default Busy
        int importance  = a.Importance  is >= 0 and <= 2  ? a.Importance  : 1;
        int sensitivity = a.Sensitivity is >= 0 and <= 3 ? a.Sensitivity : 0;

        // Resolve and apply timezone BEFORE SetStartAndDuration.
        // RecurringAppointment.StartDTUtc setter computes PidLidClipStart using this.OriginalTimeZone;
        // if the zone is applied AFTER, ClipStart is computed in the host's local zone (wrong on any
        // host whose local zone ≠ the event zone). SingleAppointment is unaffected (its ClipStart
        // setter does not use OriginalTimeZone), so this reorder is safe for both paths.
        //   - Single appointments: null = floating/unresolved → skip SetOriginalTimeZone (no Win32 call).
        //   - Recurring appointments: MUST be non-null — SaveChanges() falls back to Win32
        //     TimeZoneInfo.Local when OriginalTimeZone is unset, breaking cross-platform builds.
        //     UTC is always a safe fallback for the blob's KeyName.
        var (zone, endZone) = ZonesOf(a);
        if (zone is not null)
            appt.SetOriginalTimeZone(zone);   // MUST precede SetStartAndDuration (RecurringAppointment ClipStart depends on the zone)
        if (zone is not null)
            appt.TimeZoneDefinitionEndDisplay = endZone is not null ? Definition(endZone) : appt.TimeZoneDefinitionStartDisplay;

        // SetStartAndDuration writes PidLidAppointmentStartWhole / EndWhole + Clip + Common.
        int durationMinutes = (int)Math.Max(0, Math.Round((a.EndUtc - a.StartUtc).TotalMinutes));
        appt.SetStartAndDuration(a.StartUtc, durationMinutes);
        if (appt is SingleAppointment one) one.EndDTUtc = a.EndUtc > a.StartUtc ? a.EndUtc : a.StartUtc;   // the end can have seconds, the length of a series cannot
        if (a.IsAllDay && appt is RecurringAppointment days) days.SetWholeDays((int)Math.Round(durationMinutes / 1440.0));
        else if (a.ClockLength is { } length && appt is RecurringAppointment hours) hours.SetClockLength(durationMinutes = (int)Math.Round(length.TotalMinutes));

        appt.IsAllDayEvent = a.IsAllDay;

        if (!string.IsNullOrEmpty(a.Location)) appt.Location = a.Location;
        appt.BusyStatus = (BusyStatus)busy;

        // PidLidPrivate (PSETID_Common 0x8506): coupled to Sensitivity==2 only.
        // Confidential (3) intentionally does NOT set it — matches Outlook's own export.
        appt.IsPrivate = sensitivity == 2;

        // Static-tag props (same pattern as TaskWriter)
        appt.PC.SetInt32Property(PropertyID.PidTagImportance, importance);
        appt.PC.SetInt32Property(PropertyID.PidTagSensitivity, sensitivity);

        WriteBody(appt, a);
        WriteCategories(file, appt, a);
        WriteReminder(file, appt, a);

        // Recurring-specific: apply recurrence pattern, deletions, and overrides to the master.
        if (appt is RecurringAppointment ra)
        {
            ApplyRecurrence(ra, a.Recurrence!, durationMinutes);
            ApplyDeletions(ra, a, out var deletedDates);
            ApplyExceptions(file, ra, a, durationMinutes, (BusyStatus)busy, ResolveWindowsZone(a) ?? TimeZoneInfo.Utc, deletedDates);
        }

        WriteAttendees(file, appt, a);   // recipients + organizer + meeting state (no-op when no attendees)

        WriteAttachments(file, appt, a.Attachments);   // ByValue inline/local-file attachments + no-op for LinkOnly

        WriteGlobalObjectId(file, appt, a);

        const int AsfCancelled = 0x4;
        if (a.IsCancelled) appt.StateFlags = AsfCancelled | MeetingFlags(a);
        if (a.Sequence > 0) appt.PC.SetInt32Property(file.NameToIDMap.ObtainIDFromName(new PropertyName(PropertyLongID.PidLidAppointmentSequence, PropertySetGuid.PSETID_Appointment)), a.Sequence);
        if (a.NoCounterProposal)
            appt.PC.SetBooleanProperty(file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x825A, PropertySetGuid.PSETID_Appointment)), true);   // PidLidAppointmentNotAllowPropose
        appt.SourceModified = a.ModifiedUtc is { Year: >= 1601 } ? a.ModifiedUtc : null;
        if (a.CreatedUtc is { Year: >= 1601 } created) appt.PC.SetDateTimeProperty(PropertyID.PidTagCreationTime, created);
        // The template has the time of the conversion here, and Outlook shows it as the time of the invitation.
        NeverSent(appt.PC);
        if (a.SentUtc is { } sent) foreach (PropertyID id in SendingTimes) appt.PC.SetDateTimeProperty(id, sent);
        UserFieldWriter.Write(file, appt.PC, a.UserFields);
        if (a.Mark is { } mark) appt.PC.SetStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, ItemMark.PropertyName), mark.ToString());

        KeptItemValues.Write(file, appt.PC, a);
        appt.SaveChanges();
        folder.AddMessage(appt);
        // folder.SaveChanges() is the caller's responsibility (must be called before EndSavingChanges).
    }

    private static readonly PropertyID[] SendingTimes = { PropertyID.PidTagClientSubmitTime, PropertyID.PidTagMessageDeliveryTime };

    /// <summary>Takes away the time of now, which every new item of the library has as its time of sending and delivery.</summary>
    internal static void NeverSent(PropertyContext pc) { foreach (PropertyID id in SendingTimes) pc.RemoveProperty(id); }

    // -----------------------------------------------------------------------
    // Recurrence helpers
    // -----------------------------------------------------------------------

    /// <summary>
    /// Resolves the Windows timezone for blob writing from <see cref="AppointmentRecord.OriginatingTimeZoneId"/>.
    /// Deterministic and silent — the mapper already warned on unmappable zones.
    ///
    /// Resolution order:
    /// <list type="number">
    ///   <item><see cref="AppointmentRecord.OriginatingTimeZoneId"/> is null → return <see cref="AppointmentRecord.TimeZone"/> (may be null for floating events).</item>
    ///   <item>Id starts with <c>tzone://Microsoft/</c> → strip prefix, use remainder as Windows id.</item>
    ///   <item>Id equals "UTC" (case-insensitive) → <see cref="TimeZoneInfo.Utc"/>.</item>
    ///   <item>IANA id → <see cref="TimeZoneInfo.TryConvertIanaIdToWindowsId"/> → <see cref="TimeZoneInfo.FindSystemTimeZoneById"/>.</item>
    ///   <item>Already-Windows id → <see cref="TimeZoneInfo.FindSystemTimeZoneById"/>.</item>
    ///   <item>Any failure → <see cref="AppointmentRecord.TimeZone"/>, the zone that the mapper found, else <see cref="TimeZoneInfo.Utc"/> (no warning).</item>
    /// </list>
    /// </summary>
    internal static TimeZoneInfo? ResolveWindowsZone(AppointmentRecord a)
    {
        return a.OriginatingTimeZoneId is { } id ? ZoneOf(id) ?? a.TimeZone ?? TimeZoneInfo.Utc   // the zone the mapper found, so the rule fits the start
            : a.TimeZone;  // null = floating or unresolved → caller decides (recurring gets UTC fallback)
    }

    /// <summary>The time zone of the end, when it is another one than that of the start.</summary>
    /// <summary>The zones that the item gets, as they are in its year. No second one means the same zone.</summary>
    internal static (TimeZoneInfo? Start, TimeZoneInfo? End) ZonesOf(AppointmentRecord a) =>
        (ResolveWindowsZone(a) ?? (a.Recurrence is null ? null : TimeZoneInfo.Utc)) is not { } zone ? (null, null)
            : (OutlookTimeZone.InYearOf(zone, a.StartUtc), EndZone(a) is { } end ? OutlookTimeZone.InYearOf(end, a.EndUtc) : null);

    private static TimeZoneInfo? EndZone(AppointmentRecord a) =>
        a.IsAllDay || a.EndTimeZoneId is null || a.EndTimeZoneId == a.OriginatingTimeZoneId ? null : ZoneOf(a.EndTimeZoneId) ?? Calendar.TimeZoneResolver.Resolve(a.EndTimeZoneId).Zone;

    internal static TimeZoneDefinitionStructure Definition(TimeZoneInfo zone) =>
        TimeZoneDefinitionStructure.FromTimeZoneInfo(zone, zone.GetAdjustmentRules().FirstOrDefault(), DateTime.Now.Year, false);

    // Windows takes long to answer, and most events of a calendar have the same few zones.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, TimeZoneInfo?> Zones = new();
    private static TimeZoneInfo? ZoneOf(string id) => Zones.GetOrAdd(id, FindZone);

    private static TimeZoneInfo? FindZone(string id)
    {
        // Strip tzone://Microsoft/ prefix → use remainder as Windows zone id
        const string TzonePrefix = "tzone://Microsoft/";
        if (id.StartsWith(TzonePrefix, StringComparison.Ordinal))
            id = id.Substring(TzonePrefix.Length);

        // UTC sentinel (case-insensitive to catch both "UTC" and "Utc" from Thunderbird)
        if (string.Equals(id, "UTC", StringComparison.OrdinalIgnoreCase))
            return TimeZoneInfo.Utc;

        // Try IANA → Windows id first (.NET 6+ TryConvertIanaIdToWindowsId works cross-platform via ICU)
        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out string? winId) && winId is not null && ZoneNames.ForOutlook(id, winId) is { } windows) return windows;

        // Try directly as a Windows/system id (also handles already-Windows ids from tzone:// prefix)
        return ZoneNames.Find(id);
    }

    /// <summary>
    /// Applies the recurrence pattern to the series master.
    /// The field mapping is that of the blobs from Outlook 16 in the test class
    /// <c>RecurringAppointmentBlobTests</c>.
    /// </summary>
    private static void ApplyRecurrence(RecurringAppointment ra, RecurrenceSpec s, int durationMinutes)
    {
        ra.RecurrenceType = s.Frequency switch
        {
            RecurrenceFrequency.Daily      => RecurrenceType.EveryNDays,
            RecurrenceFrequency.Weekly     => RecurrenceType.EveryNWeeks,
            RecurrenceFrequency.Monthly    => RecurrenceType.EveryNMonths,
            RecurrenceFrequency.MonthlyNth => RecurrenceType.EveryNthDayOfEveryNMonths,
            RecurrenceFrequency.Yearly     => RecurrenceType.EveryNYears,
            RecurrenceFrequency.YearlyNth  => RecurrenceType.EveryNthDayOfEveryNYears,
            _ => RecurrenceType.EveryNDays,
        };

        // Period: natural units (days, weeks, months, or years depending on frequency).
        // Vendored setter scales to the internal blob unit automatically.
        ra.Period = Math.Max(1, s.Interval);
        ra.FirstDayOfWeek = s.WeekStart;

        // Day: day-mask for weekly; OutlookDayOfWeek for nth-day patterns; day-of-month for others.
        ra.Day = s.Frequency switch
        {
            // Empty weekly day-mask → fall back to the DTSTART weekday (matches TaskRecurrenceBlob);
            // a zero mask is an invalid weekly pattern. The mapper normally fills this, but the writer
            // is called directly too, so guard here.
            RecurrenceFrequency.Weekly =>
                (int)(ToMask(s.DaysOfWeek) is { } m && m != 0 ? m : ToMask(new[] { s.FirstStartLocal.DayOfWeek })),
            RecurrenceFrequency.MonthlyNth or RecurrenceFrequency.YearlyNth =>
                (int)ToMask(s.DaysOfWeek.Length > 0 ? s.DaysOfWeek : new[] { DayOfWeek.Monday }),   // several days: the first weekday
            // Day-of-month defaults to the LOCAL start day, not the UTC day: an all-day event anchored
            // to a positive-offset zone stores StartUtc as local-midnight-in-UTC (e.g. the prior day),
            // so FirstStartUtc.Day would be off by one. FirstStartLocal == FirstStartUtc when no zone.
            _ => s.DayOfMonth ?? s.FirstStartLocal.Day,
        };

        // DayOccurrenceNumber: only for Nth-day patterns (2nd Tuesday, Last Friday, etc.)
        if (s.Frequency is RecurrenceFrequency.MonthlyNth or RecurrenceFrequency.YearlyNth)
        {
            ra.DayOccurenceNumber = (s.NthOccurrence ?? 1) == -1
                ? DayOccurenceNumber.Last
                : (DayOccurenceNumber)Math.Clamp(s.NthOccurrence ?? 1, 1, 4);
        }

        // End-of-series: Count / Until → EndAfterNumberOfOccurrences + LastInstanceStartDate;
        //               NoEnd → sentinel year 4500.
        if ((s.EndKind is RecurrenceEndKind.Count or RecurrenceEndKind.Until)
            && s.LastDay is { } last)
        {
            ra.EndAfterNumberOfOccurences = (s.EndKind == RecurrenceEndKind.Count);
            ra.OccurrenceCount = s.DateCount();
            ra.LastInstanceStartDate = last;
        }
        else // NoEnd
        {
            ra.EndAfterNumberOfOccurences = false;
            ra.LastInstanceStartDate = new DateTime(4500, 8, 31, 0, 0, 0, DateTimeKind.Utc);
        }

        // Note: yearly Month is NOT set here — YearlyRecurrencePatternStructure has no Month field;
        // Outlook derives it from the start date via FirstDateTime. s.Month is for cardinality checks only.
    }

    // -----------------------------------------------------------------------
    // Deletion helpers
    // -----------------------------------------------------------------------

    /// <summary>
    /// Populates <see cref="RecurringAppointment.DeletedInstanceDates"/> from
    /// <see cref="AppointmentRecord.DeletedOccurrences"/> (EXDATE lines).
    /// De-duplicates via <paramref name="deletedDates"/>: the caller passes the same set to
    /// <c>ApplyExceptions</c>, so an EXDATE and an override on the same day don't create two entries.
    /// </summary>
    private static void ApplyDeletions(RecurringAppointment ra, AppointmentRecord a,
        out HashSet<DateTime> deletedDates)
    {
        deletedDates = new HashSet<DateTime>();
        foreach (var d in a.DeletedOccurrences)
            AddDeletedDate(ra, deletedDates, d.OriginalStartLocal.Date);
    }

    /// <summary>
    /// Adds a single zone-local day-start to <see cref="RecurringAppointment.DeletedInstanceDates"/>,
    /// guarded by <paramref name="seen"/> to prevent duplicates.
    /// The date is stored with <see cref="DateTimeKind.Unspecified"/> so the vendored serializer
    /// writes it verbatim as a zone-local wall-clock value, as Outlook stores it.
    /// </summary>
    private static void AddDeletedDate(RecurringAppointment ra, HashSet<DateTime> seen, DateTime localDate)
    {
        DateTime key = DateTime.SpecifyKind(localDate, DateTimeKind.Unspecified);
        if (seen.Add(key)) ra.DeletedInstanceDates.Add(key);
    }

    // -----------------------------------------------------------------------
    // Exception helpers
    // -----------------------------------------------------------------------

    /// <summary>
    /// For each <see cref="AppointmentException"/> in <see cref="AppointmentRecord.Exceptions"/>:
    /// (a) writes a <c>method=5</c> embedded-message attachment via
    ///     <see cref="RecurringAppointment.AddModifiedInstanceAttachment"/>,
    /// (b) adds an <see cref="ExceptionInfoStructure"/> to the blob's <c>ExceptionList</c>, and
    /// (c) adds the original occurrence's zone-local date to the shared deleted-dates set
    ///     (count-equality invariant:
    ///     <c>ExceptionList.Count == ModifiedInstanceDates.Count</c>;
    ///     <c>ModifiedInstanceDates.Count ≤ DeletedInstanceDates.Count</c>).
    /// The blob gets the changed subject, times, location, busy status, reminder, all-day flag, meeting state and
    /// "has files", and a flag for a changed text. The attachment also gets the text, importance, people and files
    /// (<c>WriteChanges</c>). A changed date that Outlook cannot keep in the series is not in
    /// <see cref="AppointmentRecord.Exceptions"/>: <c>CalendarEventMapper</c> makes it an appointment of its own and warns.
    /// </summary>
    /// <param name="zone">With the rules of every year. Outlook reads the clock time of a changed date by the rule of the year of that date, and not by the one that is stored with the series.</param>
    private static void ApplyExceptions(PSTFile file, RecurringAppointment ra, AppointmentRecord master,
        int masterDurationMinutes, BusyStatus masterBusy, TimeZoneInfo zone, HashSet<DateTime> deletedDates)
    {
        // MS-OXOCAL stores at most one exception per calendar day: ModifiedInstanceDates is keyed by day,
        // and DeletedInstanceDates below collapses by the same zone-local original day. Two exceptions on
        // one original day would make ModifiedInstanceDates.Count exceed DeletedInstanceDates.Count, which
        // the vendored recurrence serializer rejects with InvalidRecurrencePatternException — aborting the
        // run. The mapper already de-dups+warns (CalendarEventMapper.ApplyRecurrence); this is the
        // defensive backstop for any direct caller, keeping the first exception per original day.
        var exceptionDays = new HashSet<DateTime>();
        foreach (var ex in master.Exceptions)
        {
            DateTime origStartUtc = ex.OriginalInstance.OriginalStartUtc;
            DateTime origDay = TimeZoneInfo.ConvertTimeFromUtc(origStartUtc, zone).Date;
            if (!exceptionDays.Add(origDay))
                continue;   // duplicate original day — one exception already emitted for it

            DateTime newStartUtc = ex.NewStartUtc ?? origStartUtc;
            DateTime newEndUtc   = ex.NewEndUtc   ?? newStartUtc.AddMinutes(masterDurationMinutes);
            int newDuration = (int)Math.Max(0, Math.Round((newEndUtc - newStartUtc).TotalMinutes));
            BusyStatus busy = ex.BusyStatus is { } bs ? (BusyStatus)bs : masterBusy;

            // For the calendar the item keeps the midnight of this computer, and for the series that of its own zone, as in Outlook.
            (DateTime hereStart, DateTime hereEnd) = (newStartUtc, newEndUtc);
            (newStartUtc, newEndUtc) = TimesInSeries(master, ex, newStartUtc, newEndUtc, zone);
            newDuration = (int)Math.Max(0, Math.Round((newEndUtc - newStartUtc).TotalMinutes));

            ra.AddModifiedInstanceAttachment(origStartUtc, masterDurationMinutes, newStartUtc, newDuration,
                ex.Subject ?? master.Subject, ex.Location, busy, 0, MessagePriority.Normal, zone, one => WriteChanges(ra, one, master, ex, newStartUtc, newEndUtc, hereStart, hereEnd, zone),
                ex.Attendees is null && ex.Attachments.Count == 0 ? null : one =>
                {
                    if (ex.Attendees is { } people) one.AddRecipients(Recipients(ex.Organizer ?? master.Organizer, people, master.Attendees));
                    WriteAttachments(file, one, ex.Attachments);
                });
            if (ex.Attendees is not null) ra.PC.SetBooleanProperty(file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x822B, PropertySetGuid.PSETID_Appointment)), true);   // PidLidFExceptionalAttendees

            var info = new ExceptionInfoStructure();
            info.SetOriginalStartDTUtc(origStartUtc, zone);
            info.SetStartAndDuration(newStartUtc, newDuration, zone);
            info.NewEndDT = TimeZoneInfo.ConvertTimeFromUtc(newStartUtc.AddMinutes(newDuration), zone);   // the clock can change before the end
            if (master.IsAllDay) info.OriginalStartDT = info.OriginalStartDT.Date;
            if (ex.IsAllDay ?? master.IsAllDay) (info.NewStartDT, info.NewEndDT) = (info.NewStartDT.Date, info.NewEndDT.Date);
            if (ex.Subject is not null) { info.HasModifiedSubject = true; info.Subject = ex.Subject; }
            if (ex.ReminderMinutesBefore is { } minutes) { info.Flags |= OverrideFlags.ModifiedReminderTime; info.ReminderTime = unchecked((uint)minutes); }
            if (ex.ReminderSet is { } set) { info.Flags |= OverrideFlags.ModifiedIsReminderSet; info.IsReminderSet = set; }
            if (ex.Location is not null) { info.HasModifiedLocation = true; info.Location = ex.Location; }
            if (ex.BusyStatus is not null) { info.HasModifiedBusyStatus = true; info.BusyStatus = busy; }
            if (ex.IsAllDay is { } allDay) { info.Flags |= OverrideFlags.ModifiedIsAllDayEvent; info.IsAllDayEvent = allDay; }
            if (StateOf(master, ex) is { } state && state != StateOf(master)) { info.Flags |= OverrideFlags.ModifiedStateFlags; info.AppointmentStateFlags = (uint)state; }
            if (ex.Body is not null) info.Flags |= OverrideFlags.ModifiedBody;
            if (ex.HasFiles is { } files) { info.Flags |= OverrideFlags.ModifiedHasAttachment; info.HasAttachment = files; }
            ra.ExceptionList.Add(info);

            // Original date must also be a deleted instance (count-equality; de-dups shared set vs EXDATE).
            AddDeletedDate(ra, deletedDates, origDay);
        }
    }

    /// <summary>What Outlook keeps with a changed date itself: its text, reminder, importance and what makes it a meeting.</summary>
    private static void WriteChanges(RecurringAppointment ra, ModifiedAppointmentInstance one, AppointmentRecord master, AppointmentException ex, DateTime startUtc, DateTime endUtc, DateTime hereStart, DateTime hereEnd, TimeZoneInfo zone)
    {
        PropertyID Id(PropertyLongID id, Guid set) => ra.File.NameToIDMap.ObtainIDFromName(new PropertyName(id, set));
        PropertyID Own(int id) => Id((PropertyLongID)id, PropertySetGuid.PSETID_Appointment);
        if ((ex.CreatedUtc ?? master.CreatedUtc) is { Year: >= 1601 } made) one.PC.SetDateTimeProperty(PropertyID.PidTagCreationTime, made);
        one.SourceModified = (ex.ModifiedUtc ?? master.ModifiedUtc) is { Year: >= 1601 } changed ? changed : null;
        if (StateOf(master, ex) is { } state)
        {
            // As for a meeting without a series.
            one.PC.SetInt32Property(Own(0x8217), state);
            if (AnswerOn(master, ex) is { } answer) one.PC.SetInt32Property(Own(0x8218), (int)answer);
            if ((ex.Answer ?? master.Answer) is { } said) one.PC.SetInt32Property(Own(0x8207), said == AttendeeResponse.None ? 9 : 0);
        }
        if (ex.Organizer is { } organizer) WriteOrganizer(one.PC, organizer);
        if (ex.WasSent) one.PC.SetBooleanProperty(Own(0x8229), true);
        if (ex.SentUtc is { } sent) foreach (PropertyID id in SendingTimes) one.PC.SetDateTimeProperty(id, sent);
        if (ex.NoCounterProposal is { } no) one.PC.SetBooleanProperty(Own(0x825A), no);
        (one.StartDate, one.EndDate) = (hereStart, hereEnd);
        foreach (var (id, group, time) in new[] { (0x8235, PropertySetGuid.PSETID_Appointment, hereStart), (0x8236, PropertySetGuid.PSETID_Appointment, hereEnd),
            (0x8516, PropertySetGuid.PSETID_Common, hereStart), (0x8517, PropertySetGuid.PSETID_Common, hereEnd) }) one.PC.SetDateTimeProperty(Id((PropertyLongID)id, group), time);
        if (ra.TimeZoneDefinitionStartDisplay is not null)
        {
            TimeZoneDefinitionStructure definition = Definition(OutlookTimeZone.InYearOf(zone, startUtc));
            one.PC.SetBytesProperty(Id(PropertyLongID.PidLidAppointmentTimeZoneDefinitionStartDisplay, PropertySetGuid.PSETID_Appointment), definition.GetBytes());
            one.PC.SetBytesProperty(Id(PropertyLongID.PidLidAppointmentTimeZoneDefinitionEndDisplay, PropertySetGuid.PSETID_Appointment), definition.GetBytes());
        }
        if (ex.IsAllDay is { } allDay) one.AppointmentSubType = allDay;
        one.PC.SetInt32Property(Own(0x8213), LengthOf(startUtc, endUtc, ex.IsAllDay ?? master.IsAllDay));
        if (ex.Sequence > 0) one.PC.SetInt32Property(Id(PropertyLongID.PidLidAppointmentSequence, PropertySetGuid.PSETID_Appointment), ex.Sequence);
        if (ex.Importance is { } importance) one.PC.SetInt32Property(PropertyID.PidTagImportance, importance);
        if (ex.ReminderSet is { } set) one.PC.SetBooleanProperty(Id(PropertyLongID.PidLidReminderSet, PropertySetGuid.PSETID_Common), set);
        if (ex.ReminderMinutesBefore is { } minutes) one.PC.SetInt32Property(Id(PropertyLongID.PidLidReminderDelta, PropertySetGuid.PSETID_Common), minutes);
        one.PC.SetDateTimeProperty(Id(PropertyLongID.PidLidReminderTime, PropertySetGuid.PSETID_Common), hereStart);
        KeptItemValues.Write(ra.File, one.PC, ex);
        if (ex.Body is null) return;
        one.PC.SetBooleanProperty(Id(PropertyLongID.PidLidFExceptionalBody, PropertySetGuid.PSETID_Appointment), true);
        one.PC.SetInt32Property(PropertyID.PidTagInternetCodepage, 65001);
        if (ex.BodyHtml is not null) { one.PC.SetBytesProperty(PropertyID.PidTagHtml, Encoding.UTF8.GetBytes(ex.BodyHtml)); one.PC.SetInt32Property(PropertyID.PidTagNativeBody, 3); }
        one.PC.SetStringProperty(PropertyID.PidTagBody, ex.Body.Length > 0 || ex.BodyHtml is null ? ex.Body : PstWriter.HtmlToPlainText(ex.BodyHtml));
    }

    /// <summary>Converts a <see cref="DayOfWeek"/> array to a bitfield mask for weekly recurrence.</summary>
    /// <remarks>
    /// Maps DayOfWeek enum values to <see cref="DaysOfWeekFlags"/> bit positions:
    /// Sunday(0)→0x01, Monday(1)→0x02, …, Saturday(6)→0x40 — both enums share the same layout.
    /// </remarks>
    private static DaysOfWeekFlags ToMask(DayOfWeek[] days)
    {
        DaysOfWeekFlags m = 0;
        foreach (var d in days)
            m |= (DaysOfWeekFlags)(1u << (int)d);
        return m;
    }

    /// <summary>
    /// Converts a single <see cref="DayOfWeek"/> to the corresponding <see cref="OutlookDayOfWeek"/>
    /// value for Nth-day patterns (e.g., "2nd Tuesday").
    /// </summary>
    private static OutlookDayOfWeek ToOutlookDay(DayOfWeek d)
        => (OutlookDayOfWeek)(1u << (int)d);

    // -----------------------------------------------------------------------
    // Shared helpers (common fields — run for BOTH single and recurring paths)
    // -----------------------------------------------------------------------

    private static RecipientType MapRecipientType(AttendeeKind kind) => kind switch
    {
        AttendeeKind.Optional => RecipientType.Cc,
        AttendeeKind.Resource => RecipientType.Bcc,
        _ => RecipientType.To,
    };

    /// <summary>
    /// Writes meeting attendees, organizer, and meeting-state props onto <paramref name="appt"/>.
    /// Promotes the item to a meeting ONLY when <paramref name="a"/> has ≥1 attendee —
    /// an organizer-only event is treated as a plain appointment (no recipient rows, no meeting state).
    /// Works for both <see cref="SingleAppointment"/> and <see cref="RecurringAppointment"/>.
    /// </summary>
    private static void WriteAttendees(PSTFile file, Appointment appt, AppointmentRecord a)
    {
        // Promotes to a meeting ONLY when there is ≥1 non-organizer attendee. An organizer-only event
        // (just an ORGANIZER line, no attendees) is a plain appointment — no recipient rows, no meeting state
        // (avoids the hybrid "recipient table but not a meeting" state). An attendee can have no address, as in a mail;
        // the organizer may be display-only (no email).
        if (a.Attendees.Count == 0) return;

        if (a.Organizer is { } org) WriteOrganizer(appt.PC, org);

        appt.AddRecipients(Recipients(a.Organizer, a.Attendees));

        // asfMeeting = 0x1 (PidLidAppointmentStateFlags, PSETID_Appointment 0x8217)
        appt.StateFlags = MeetingFlags(a);
        appt.IconIndex = appt is RecurringAppointment ? IconIndex.RecurringMeeting : IconIndex.SingleInstanceMeeting;

        // PidLidFInvited: without it Outlook says that the invitation was not sent yet, and hides the answers.
        if (a.WasSent) appt.PC.SetBooleanProperty(file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x8229, PropertySetGuid.PSETID_Appointment)), true);

        // PidLidAppointmentAuxiliaryFlags as Outlook writes them for a copied meeting: the user is not a guest, so Outlook must
        // not ask for an answer. With 1 alone, the documented "copied", Outlook 16 still asks.
        if (a.Answer == AttendeeResponse.None) appt.PC.SetInt32Property(file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x8207, PropertySetGuid.PSETID_Appointment)), 9);

        // PidLidResponseStatus: respOrganized for the user's own meeting. Only written when a.Organizer is known.
        if (a.Organizer is not null)
        {
            PropertyID rs = file.NameToIDMap.ObtainIDFromName(
                new PropertyName(PropertyLongID.PidLidResponseStatus, PropertySetGuid.PSETID_Appointment));
            appt.PC.SetInt32Property(rs, (int)(a.Answer ?? AttendeeResponse.Organized));
        }
    }

    /// <summary>Organizer → sender (mail precedent): name always, SMTP address only when present.</summary>
    private static void WriteOrganizer(PropertyContext pc, AppointmentAttendee org)
    {
        // The window of a meeting that somebody else organises shows the sender, 0x0C1A and so on.
        foreach (int id in new[] { 0x0042, 0x0C1A }) pc.SetStringProperty((PropertyID)id, org.DisplayName);
        if (string.IsNullOrEmpty(org.Email)) return;
        byte[] entry = ReplyRecipientEntries.BuildOneOffEntryId(org.DisplayName, org.Email);
        foreach (int id in new[] { 0x0064, 0x0C1E }) pc.SetStringProperty((PropertyID)id, "SMTP");
        foreach (int id in new[] { 0x0065, 0x0C1F }) pc.SetStringProperty((PropertyID)id, org.Email);
        foreach (int id in new[] { 0x0041, 0x0C19 }) pc.SetBytesProperty((PropertyID)id, entry);
    }

    private static int StateOf(AppointmentRecord a) => MeetingFlags(a) | (a.IsCancelled ? 4 : 0);

    /// <summary>The state of a changed date. Null when it says no more than the series.</summary>
    internal static int? StateOf(AppointmentRecord series, AppointmentException date) =>
        date.Answer is null && !date.IsOnlyMeeting(series) && date.IsCancelled is null ? null
            : (series.Attendees.Count == 0 && !date.IsOnlyMeeting(series) ? 0 : (date.Answer ?? series.Answer) is null ? 1 : 3) | (date.IsCancelled ?? series.IsCancelled ? 4 : 0);

    /// <summary>What the window of such a date shows as the answer of the user, who can be the organizer.</summary>
    internal static AttendeeResponse? AnswerOn(AppointmentRecord series, AppointmentException date) =>
        date.Answer ?? series.Answer ?? ((date.IsOnlyMeeting(series) || series.Attendees.Count > 0) && (date.Organizer ?? series.Organizer) is not null ? AttendeeResponse.Organized : null);

    /// <summary>The minutes of PidLidAppointmentDuration. A whole day has 1440 in Outlook 16, also when the clock changes on it. With 1380 it ended at 23:00.</summary>
    internal static int LengthOf(DateTime start, DateTime end, bool wholeDays)
    {
        double minutes = Math.Max(0, Math.Round((end - start).TotalMinutes));
        return wholeDays ? (int)Math.Round(minutes / 1440) * 1440 : (int)minutes;
    }

    /// <summary>A whole day in a series with times begins at midnight in the zone of the series: seen in series that Outlook 16 made.</summary>
    internal static (DateTime Start, DateTime End) TimesInSeries(AppointmentRecord series, AppointmentException date, DateTime start, DateTime end, TimeZoneInfo zone)
    {
        DateTime There(DateTime here) => Calendar.CalendarEventMapper.LocalToUtc(TimeZoneInfo.ConvertTimeFromUtc(here, TimeZoneInfo.Local).Date, zone);
        return date.IsAllDay == true && !series.IsAllDay ? (There(start), There(end)) : (start, end);
    }

    /// <summary>asfMeeting, and asfReceived when it is the meeting of somebody else.</summary>
    private static int MeetingFlags(AppointmentRecord a) => a.Attendees.Count == 0 ? 0 : a.Answer is null ? 1 : 3;

    /// <summary>The rows of the people, for the item or for one date of a series.</summary>
    /// <param name="series">The people of the series. Outlook adds them to those of a date, with the answer to the series, unless a row says otherwise.</param>
    private static List<MessageRecipient> Recipients(AppointmentAttendee? organizer, IReadOnlyList<AppointmentAttendee> attendees, IReadOnlyList<AppointmentAttendee>? series = null)
    {
        // Recipient rows — in Outlook's own export the organizer is a MeetingOrganizer-flagged To row
        // (isOrganizer:true sets RecipientFlags.MeetingOrganizer) AND attendees are To/Cc/Bcc.
        // AddRecipients also builds PidTagDisplayTo/Cc/Bcc automatically.
        var recipients = new List<MessageRecipient>();

        // Organizer recipient row ONLY when it has an email (a row with an empty address is invalid MAPI).
        if (organizer is { Email: { Length: > 0 } } orgWithEmail)
            recipients.Add(new MessageRecipient(orgWithEmail.DisplayName, orgWithEmail.Email, isOrganizer: true,
                RecipientType.To) { ResponseStatus = (int)AttendeeResponse.None });   // as in the mailboxes of Exchange: the organizer answers nobody

        foreach (var att in attendees)
            recipients.Add(Row(att, series?.FirstOrDefault(p => IsSame(p, att)) is { } there && Answer(there) != Answer(att) ? RecipientFlags.ExceptionalResponse : 0));
        foreach (var gone in NotOn(attendees, series)) recipients.Add(Row(gone, RecipientFlags.ExceptionalDeleted));
        return recipients;

        static MessageRecipient Row(AppointmentAttendee p, RecipientFlags more) =>
            new(p.DisplayName, p.Email, isOrganizer: false, MapRecipientType(p.Kind)) { ResponseStatus = Answer(p), MoreFlags = more };
    }

    /// <summary>"No answer yet" is only a state of the item, MS-OXOCAL 2.2.4.10.2.</summary>
    private static int Answer(AppointmentAttendee p) => p.Response == AttendeeResponse.NotResponded ? 0 : (int)p.Response;

    internal static bool IsSame(AppointmentAttendee one, AppointmentAttendee other) => one.Email.Length + other.Email.Length > 0
        ? one.Email.Equals(other.Email, StringComparison.OrdinalIgnoreCase) : one.DisplayName == other.DisplayName;

    /// <summary>Who is in the series and not on the date.</summary>
    internal static IEnumerable<AppointmentAttendee> NotOn(IReadOnlyList<AppointmentAttendee> date, IReadOnlyList<AppointmentAttendee>? series) =>
        (series ?? []).Where(p => !date.Any(d => IsSame(p, d)));

    // WriteBody rules (ground-truthed from PstWriter.WriteMessage pattern):
    //   - If a.Body present → PidTagBody (plain text).
    //   - If a.BodyHtml present → PidTagHtml (UTF-8 bytes) + PidTagNativeBody=3 + InternetCodepage=65001;
    //     AND ensure PidTagBody exists — derive it from HTML via PstWriter.HtmlToPlainText if a.Body is empty.
    //   - PstWriter.HtmlToPlainText is internal-static in the same assembly (Mail2Pst.Core); no HtmlBody.cs needed.
    private static void WriteBody(Appointment appt, AppointmentRecord a)
    {
        string? plain = a.Body;
        if (!string.IsNullOrEmpty(a.BodyHtml))
        {
            appt.PC.SetBytesProperty(PropertyID.PidTagHtml, Encoding.UTF8.GetBytes(a.BodyHtml));
            appt.PC.SetInt32Property(PropertyID.PidTagNativeBody, 3);
            // InternetCodepage=65001 already set unconditionally at the top of WriteAppointment.
            if (string.IsNullOrEmpty(plain))
                plain = PstWriter.HtmlToPlainText(a.BodyHtml);
        }

        if (!string.IsNullOrEmpty(plain))
            appt.PC.SetStringProperty(PropertyID.PidTagBody, plain);
    }

    private static void WriteAttachments(PSTFile file, MessageObject appt, IReadOnlyList<CalendarAttachment> atts)
    {
        var writer = new AttachmentWriter();
        foreach (CalendarAttachment att in atts)
        {
            // Visible, but for a picture in the text that Outlook had out of its list.
            if (att.Kind == CalendarAttachmentKind.InlineBytes && att.InlineData is not null)
                writer.Write(file, appt, new AttachmentSpec(att.FileName, att.MimeType,
                    AttachmentContent.FromBytes(att.InlineData)) { NameMadeUp = att.NameMadeUp, Picture = att.Picture });
            else if (att.Kind == CalendarAttachmentKind.LocalFileByValue && att.LocalPath is not null)
                writer.Write(file, appt, new AttachmentSpec(att.FileName, att.MimeType,
                    AttachmentContent.FromExistingFile(att.LocalPath)) { Picture = att.Picture });   // NEVER FromTempFile — that deletes the source
            else if (att.PreservedReference is { } link)
                writer.Write(file, appt, new AttachmentSpec(att.FileName, att.MimeType, AttachmentContent.FromBytes(Array.Empty<byte>())) { Link = link, NameMadeUp = att.NameMadeUp });
        }
    }

    /// <summary>
    /// Writes <c>PidLidGlobalObjectId</c> (PSETID_Meeting LID 0x0003) and
    /// <c>PidLidCleanGlobalObjectId</c> (PSETID_Meeting LID 0x0023) when
    /// <see cref="AppointmentRecord.GlobalObjectId"/> is non-null.
    ///
    /// These are byte-exact blobs derived by <see cref="Calendar.GlobalObjectIdCodec"/> from the
    /// Exchange-cached source event id. CleanGlobalObjectId = GlobalObjectId with exception-date
    /// bytes [16..20) zeroed (they are already zero for non-exception occurrences).
    /// No-op when GlobalObjectId is null (Mozilla UUID / CalDAV events — Outlook generates on demand).
    /// </summary>
    private static void WriteGlobalObjectId(PSTFile file, Appointment appt, AppointmentRecord a)
    {
        if (a.GlobalObjectId is null) return;

        // CleanGlobalObjectId = GlobalObjectId with exception-date bytes [16..20) zeroed (shared codec).
        byte[] clean = Calendar.GlobalObjectIdCodec.ToCleanGlobalObjectId(a.GlobalObjectId);

        PropertyID goidPropId = file.NameToIDMap.ObtainIDFromName(
            new PropertyName(PropertyLongID.PidLidGlobalObjectId, PropertySetGuid.PSETID_Meeting));
        appt.PC.SetBytesProperty(goidPropId, a.GlobalObjectId);

        PropertyID cleanPropId = file.NameToIDMap.ObtainIDFromName(
            new PropertyName(PropertyLongID.PidLidCleanGlobalObjectId, PropertySetGuid.PSETID_Meeting));
        appt.PC.SetBytesProperty(cleanPropId, clean);
    }

    /// <summary>Writes Keywords (categories) MV-string if any are present.</summary>
    private static void WriteCategories(PSTFile file, Appointment appt, AppointmentRecord a)
    {
        if (a.Categories.Count > 0)
        {
            ushort kw = PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, "Keywords");
            appt.PC.SetMultiStringProperty((PropertyID)kw, a.Categories);
        }
    }

    /// <summary>
    /// Writes reminder props (PidLidReminderSet, PidLidReminderDelta, PidLidReminderSignalTime)
    /// if <see cref="AppointmentRecord.ReminderSet"/> is true.
    /// Appointments use a MINUTES-BEFORE DELTA (unlike tasks, which use an absolute time).
    /// </summary>
    private static void WriteReminder(PSTFile file, Appointment appt, AppointmentRecord a)
    {
        appt.IsReminderSet = a.ReminderSet && !a.ReminderDone;
        // Without the time in the series, Outlook takes the reminder of a changed date for one that is off.
        if (!a.ReminderSet && a.ReminderSignalUtc is null) return;

        PropertyID deltaId = file.NameToIDMap.ObtainIDFromName(
            new PropertyName(PropertyLongID.PidLidReminderDelta, PropertySetGuid.PSETID_Common));
        if (a.ReminderSet) appt.PC.SetInt32Property(deltaId, a.ReminderMinutesBefore);

        PropertyID signalId = file.NameToIDMap.ObtainIDFromName(
            new PropertyName(PropertyLongID.PidLidReminderSignalTime, PropertySetGuid.PSETID_Common));
        // Signal time = start − delta (UTC). This is the instant Outlook fires the reminder.
        // One in the past is written as it is. A series with dates to come has the next one, as in Outlook.
        DateTime signalTime = a.ReminderSignalUtc ?? a.StartUtc.AddMinutes(-a.ReminderMinutesBefore);
        appt.PC.SetDateTimeProperty(signalId, signalTime);
        appt.PC.SetDateTimeProperty(file.NameToIDMap.ObtainIDFromName(new PropertyName(PropertyLongID.PidLidReminderTime, PropertySetGuid.PSETID_Common)), a.StartUtc);
    }
}
