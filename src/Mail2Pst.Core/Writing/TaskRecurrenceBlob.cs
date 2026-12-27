// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Linq;
using Mail2Pst.Core.Models;
using PSTFileFormat;
// Alias disambiguates our model enum from PSTFileFormat.RecurrenceFrequency (the vendor blob type).
using RecurrenceFrequency = Mail2Pst.Core.Models.RecurrenceFrequency;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// Builds the bare MS-OXOCAL RecurrencePattern bytes for <c>PidLidTaskRecurrence</c>
/// (0x8116, PSETID_Task) from a <see cref="RecurrenceSpec"/>.
/// </summary>
/// <remarks>
/// Tasks carry only the RecurrencePattern prefix — no AppointmentRecurrencePattern tail
/// (no time offsets, no exception list).  The serialiser is the same vendored
/// <see cref="AppointmentRecurrencePatternStructure"/> used by <see cref="AppointmentWriter"/>;
/// the difference is that we call
/// <see cref="AppointmentRecurrencePatternStructure.GetRecurrencePatternBytes"/>
/// instead of <see cref="AppointmentRecurrencePatternStructure.GetBytes"/>.
/// TaskWriterTests and RecurringAppointmentBlobTests compare the bytes with tasks that Outlook wrote (2026-07-01).
/// </remarks>
internal static class TaskRecurrenceBlob
{
    /// <summary>Serialises <paramref name="spec"/> to bare MS-OXOCAL RecurrencePattern bytes.</summary>
    internal static byte[] Build(RecurrenceSpec spec, TimeZoneInfo zone)
        => BuildStructure(spec, zone).GetRecurrencePatternBytes();

    private static AppointmentRecurrencePatternStructure BuildStructure(RecurrenceSpec spec, TimeZoneInfo zone)
    {
        // Map our model enum → vendored PSTFileFormat.RecurrenceType (mirrors AppointmentWriter.ApplyRecurrence).
        PSTFileFormat.RecurrenceType recType = spec.Frequency switch
        {
            RecurrenceFrequency.Daily      => PSTFileFormat.RecurrenceType.EveryNDays,
            RecurrenceFrequency.Weekly     => PSTFileFormat.RecurrenceType.EveryNWeeks,
            RecurrenceFrequency.Monthly    => PSTFileFormat.RecurrenceType.EveryNMonths,
            RecurrenceFrequency.MonthlyNth => PSTFileFormat.RecurrenceType.EveryNthDayOfEveryNMonths,
            RecurrenceFrequency.Yearly     => PSTFileFormat.RecurrenceType.EveryNYears,
            RecurrenceFrequency.YearlyNth  => PSTFileFormat.RecurrenceType.EveryNthDayOfEveryNYears,
            _                              => PSTFileFormat.RecurrenceType.EveryNDays,
        };

        var freq    = RecurrenceTypeHelper.GetRecurrenceFrequency(recType);
        var patType = RecurrenceTypeHelper.GetPatternType(recType);
        int period  = Math.Max(1, spec.Interval);

        AppointmentRecurrencePatternStructure structure;

        switch (freq)
        {
            case PSTFileFormat.RecurrenceFrequency.Weekly:
            {
                // Guard: default to the DTSTART weekday if DaysOfWeek is empty.
                var mask = ToDaysMask(spec.DaysOfWeek);
                if (mask == 0) mask = ToDaysMask(new[] { spec.FirstStartLocal.DayOfWeek });
                var w = new WeeklyRecurrencePatternStructure { DaysOfWeek = mask };
                structure   = w;
                break;
            }
            case PSTFileFormat.RecurrenceFrequency.Monthly:
            {
                var m = new MonthlyRecurrencePatternStructure();
                if (patType == PSTFileFormat.PatternType.Month)
                {
                    m.DayOfMonth = (uint)(spec.DayOfMonth ?? spec.FirstStartLocal.Day);
                }
                else // MonthNth
                {
                    m.DayOfWeek          = (OutlookDayOfWeek)ToDaysMask(spec.DaysOfWeek.Length > 0 ? spec.DaysOfWeek : new[] { DayOfWeek.Monday });
                    m.DayOccurenceNumber = ToOccurrenceNumber(spec.NthOccurrence);
                }
                structure = m;
                break;
            }
            case PSTFileFormat.RecurrenceFrequency.Yearly:
            {
                var y = new YearlyRecurrencePatternStructure();
                if (patType == PSTFileFormat.PatternType.Month)
                {
                    y.DayOfMonth = (uint)(spec.DayOfMonth ?? spec.FirstStartLocal.Day);
                }
                else // MonthNth
                {
                    y.DayOfWeek          = (OutlookDayOfWeek)ToDaysMask(spec.DaysOfWeek.Length > 0 ? spec.DaysOfWeek : new[] { DayOfWeek.Monday });
                    y.DayOccurenceNumber = ToOccurrenceNumber(spec.NthOccurrence);
                }
                structure = y;
                break;
            }
            default: // Daily
            {
                structure   = new DailyRecurrencePatternStructure();
                break;
            }
        }

        structure.PatternType = patType;
        structure.PeriodInRecurrenceTypeUnits = period;

        // SetStartAndDuration sets StartDate (the private backing field) via StartDTZone.
        // duration=0: tasks have no appointment duration; StartTimeOffset/EndTimeOffset are
        // NOT part of the bare RecurrencePattern emitted by GetRecurrencePatternBytes().
        structure.SetStartAndDuration(spec.FirstStartUtc, 0, zone);

        // FirstDateTime: days-within-period offset from Jan 1, 1601 epoch.
        // Must use zone-local start (not UTC) — same convention as RecurringAppointment.GetRecurrencePattern.
        DateTime startDTZone = TimeZoneInfo.ConvertTimeFromUtc(spec.FirstStartUtc, zone);
        structure.FirstDateTimeInDays = AppointmentRecurrencePatternStructure.CalculateFirstDateTimeInDays(
            freq, patType, period, startDTZone, spec.WeekStart);
        structure.FirstDOW = (uint)spec.WeekStart;

        // EndType + OccurrenceCount + EndDate (LastInstanceStartDate).
        if ((spec.EndKind is RecurrenceEndKind.Count or RecurrenceEndKind.Until)
            && spec.LastDay is { } last)
        {
            bool isCount = (spec.EndKind == RecurrenceEndKind.Count);
            structure.EndType = isCount
                ? PSTFileFormat.RecurrenceEndType.EndAfterNOccurrences
                : PSTFileFormat.RecurrenceEndType.EndAfterDate;
            structure.OccurrenceCount = (uint)Math.Max(1, spec.DateCount());   // must not be 0 (Outlook 2003 recurrence-window guard)
            structure.LastInstanceStartDate = last;
        }
        else // NoEnd
        {
            structure.EndType         = PSTFileFormat.RecurrenceEndType.NeverEnd;
            structure.OccurrenceCount = 10; // no-end sentinel per MS-OXOCAL, and as Outlook writes it
            structure.LastInstanceStartDate = new DateTime(4500, 8, 31, 0, 0, 0, DateTimeKind.Utc);
        }

        // Dates that are left out or on another day. Outlook 16 follows both in a task.
        // With a time of the day in a moved date Outlook 16 shows that date again after every tick, so none may ever be written.
        if (spec.Moved.Any(m => m.To.TimeOfDay != default || m.From.TimeOfDay != default)) throw new ArgumentException("A moved date of a task is a day.", nameof(spec));
        foreach (DateTime day in spec.LeftOut.Concat(spec.Moved.Select(m => m.From)).Order()) structure.DeletedInstanceDates.Add(DateTime.SpecifyKind(day.Date, DateTimeKind.Utc));
        foreach (DateTime to in spec.Moved.Select(m => m.To).Order()) structure.ModifiedInstanceDates.Add(DateTime.SpecifyKind(to, DateTimeKind.Utc));
        return structure;
    }

    // -----------------------------------------------------------------------
    // Helpers (mirrors AppointmentWriter.ToMask / ToOutlookDay)
    // -----------------------------------------------------------------------

    private static DaysOfWeekFlags ToDaysMask(DayOfWeek[] days)
    {
        DaysOfWeekFlags m = 0;
        foreach (var d in days) m |= (DaysOfWeekFlags)(1u << (int)d);
        return m;
    }

    private static OutlookDayOfWeek ToOutlookDay(DayOfWeek d)
        => (OutlookDayOfWeek)(1u << (int)d);

    private static DayOccurenceNumber ToOccurrenceNumber(int? n) => (n ?? 1) switch
    {
        -1 => DayOccurenceNumber.Last,
        2  => DayOccurenceNumber.Second,
        3  => DayOccurenceNumber.Third,
        4  => DayOccurenceNumber.Fourth,
        _  => DayOccurenceNumber.First,
    };
}
