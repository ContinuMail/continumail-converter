// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reverse;
using PSTFileFormat;
using RecurrenceFrequency = Mail2Pst.Core.Models.RecurrenceFrequency;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// The dates of a series as Outlook 16 stores them for an invitation (MS-OXOCAL 2.2.1.44). Only for a rule that is one pattern
/// of Outlook, with the same dates.
/// </summary>
internal sealed record MeetingPattern(byte[] Data, MeetingZone Zone, DateTime First, DateTime Last)
{
    private const uint Never = 0x5AE980DF;     // the last minute that Outlook has
    private static readonly DateTime Epoch = new(1601, 1, 1);

    /// <summary>What Outlook calls a zone without a name, and a series in UTC.</summary>
    internal const string NoName = "(no TZ description)";

    /// <summary>Null when Outlook would show other dates, or when a line has no meaning.</summary>
    /// <param name="start">On the clock of the zone.</param>
    /// <param name="changes">The changed dates of the series. None of them is left out by a line.</param>
    internal static MeetingPattern? Of(IReadOnlyList<string> lines, DateTime start, DateTime end, bool wholeDays, MeetingZone zone, IReadOnlyList<MeetingSeries.Change>? changes = null)
    {
        var rules = lines.Where(l => l.StartsWith("RRULE:", StringComparison.Ordinal)).ToList();
        if (rules is not [var text] || RecurrenceRule.Parse(text["RRULE:".Length..]) is not { } rule) return null;
        var plain = new List<string> { text };
        foreach (string line in lines.Where(l => l != text))
        {
            if (!line.StartsWith("EXDATE", StringComparison.Ordinal) || line.IndexOf(':') is not (> 0 and var colon)) return null;
            string head = line["EXDATE".Length..colon].Replace("\"", ""), values = line[(colon + 1)..];
            if (wholeDays ? head != ";VALUE=DATE" : head != ";TZID=" + zone.Name && !(head.Length == 0 && values.Split(',').All(v => v.EndsWith('Z')))) return null;
            plain.Add("EXDATE" + (wholeDays ? head : "") + ":" + values);
        }
        if (zone.ToTimeZoneInfo() is not { } clock) return null;
        if (RecurrencePlanner.Plan(plain, start, clock, wholeDays) is not { Unread: false, EndAdded: false, CutShort: false, ExcludedDays.Count: 0, Pieces: [{ Spec: { } spec } piece] } plan ||
            piece.Start != start || !plan.Excluded.Select(d => d.Date).ToHashSet().SetEquals(piece.Deleted)) return null;
        // Outlook ends a series on its last date, and not on the day that the rule names.
        DateTime? last = spec.EndKind == RecurrenceEndKind.NoEnd || spec.LastDay is not { } day_ ? null : RecurrencePlanner.OutlookDates(spec, start.Date, day_).Last();
        changes ??= [];
        // Outlook lets nobody put two dates of a series on one day. Nobody has seen what it does with them.
        if (changes.Select(c => c.Was.Date).Concat(piece.Deleted).Distinct().Count() < changes.Count + piece.Deleted.Count || changes.Select(c => c.Start.Date).Distinct().Count() < changes.Count) return null;
        if (last is null && spec.EndKind != RecurrenceEndKind.NoEnd || Write(spec, start, end, last, piece.Deleted, changes, wholeDays) is not { Length: <= SeriesSize.Limit } data) return null;
        // The reader of the export must find the same series in it.
        // The flags of a title, a place, a state and a whole day follow from the values.
        if (MeetingSeries.Read(data, start, end, wholeDays) is not { } read || read.Lines(zone) is null || !read.Changes.Select(c => c with { Flags = c.Flags & ~0xB1 }).SequenceEqual(changes.OrderBy(c => c.Was)) || !read.Out.Select(d => d.Date).SequenceEqual(piece.Deleted.Order()) ||
            RecurrenceRule.Parse(read.Rule) is not { } again) return null;
        DateTime limit = start.AddYears(60);
        IEnumerable<DateTime> Dates(RecurrenceRule r) => r.Dates(start, limit, clock, wholeDays).Take(5_000).Where(d => last is not { } day || d.Date <= day);
        List<DateTime> dates = Dates(rule).ToList();
        if (!dates.SequenceEqual(Dates(again)) || changes.Any(c => !dates.Contains(c.Was) || c.Start.Date != c.Was.Date && dates.Exists(d => d.Date == c.Start.Date && !changes.Any(o => o.Was == d)))) return null;
        return new(data, zone, start.Date, last ?? Epoch.AddMinutes(Never));     // on the clock of the zone, although the values are in UTC
    }

    private static byte[]? Write(RecurrenceSpec spec, DateTime start, DateTime end, DateTime? last, IReadOnlyList<DateTime> deleted, IReadOnlyList<MeetingSeries.Change> changes, bool wholeDays)
    {
        bool nth = spec.Frequency is RecurrenceFrequency.MonthlyNth or RecurrenceFrequency.YearlyNth, yearly = spec.Frequency is RecurrenceFrequency.Yearly or RecurrenceFrequency.YearlyNth;
        (int often, int kind, var frequency) = spec.Frequency switch
        {
            RecurrenceFrequency.Daily => (0x200A, 0, PSTFileFormat.RecurrenceFrequency.Daily),
            RecurrenceFrequency.Weekly => (0x200B, 1, PSTFileFormat.RecurrenceFrequency.Weekly),
            _ => (yearly ? 0x200D : 0x200C, nth ? 3 : 2, yearly ? PSTFileFormat.RecurrenceFrequency.Yearly : PSTFileFormat.RecurrenceFrequency.Monthly),
        };
        long period = spec.Interval * (kind == 0 ? 1440L : yearly ? 12L : 1L);
        if (spec.Interval < 1 || period > 1_000_000) return null;
        uint days = (uint)spec.DaysOfWeek.Aggregate(0, (all, d) => all | 1 << (int)d);
        int first = AppointmentRecurrencePatternStructure.CalculateFirstDateTimeInDays(frequency, (PatternType)kind, spec.Interval, start, spec.WeekStart);

        using var stream = new MemoryStream();
        using var to = new BinaryWriter(stream);
        foreach (int two in new[] { 0x3004, 0x3004, often, kind, 0 }) to.Write((ushort)two);
        to.Write((uint)(first * 1440L)); to.Write((uint)period); to.Write(0u);
        if (kind == 1) to.Write(days);
        else if (kind == 2) to.Write((uint)(spec.DayOfMonth ?? start.Day));
        else if (kind == 3) { to.Write(days); to.Write((uint)(spec.NthOccurrence is -1 ? 5 : spec.NthOccurrence!.Value)); }
        to.Write(last is null ? 0x2023u : spec.EndKind == RecurrenceEndKind.Count ? 0x2022u : 0x2021u);
        to.Write((uint)(last is null ? 10 : spec.Count ?? 10));
        to.Write((uint)spec.WeekStart);
        // A changed date is left out too, and stands with its new day in the second list.
        to.Write((uint)(deleted.Count + changes.Count));
        foreach (DateTime day in deleted.Concat(changes.Select(c => c.Was.Date)).Order()) to.Write(Minutes(day));
        MeetingSeries.Change[] changed = changes.OrderBy(c => c.Start).ToArray();
        to.Write((uint)changed.Length);
        foreach (MeetingSeries.Change c in changed) to.Write(Minutes(c.Start.Date));
        to.Write(Minutes(start.Date)); to.Write(last is { } day_ ? Minutes(day_.Date) : Never);
        to.Write(0x3006u); to.Write(0x3009u);
        to.Write((uint)start.TimeOfDay.TotalMinutes); to.Write((uint)(start.TimeOfDay + (end - start)).TotalMinutes);
        to.Write((ushort)changed.Length);
        foreach (MeetingSeries.Change c in changed)
        {
            if (new[] { c.Title, c.Place }.Any(t => t?.Length > 30_000)) return null;
            to.Write(Minutes(c.Start)); to.Write(Minutes(c.End)); to.Write(Minutes(c.Was));
            to.Write((ushort)((c.Title is null ? 0 : 0x1) | (c.Place is null ? 0 : 0x10) | (c.WholeDays == wholeDays ? 0 : 0x80)));
            // Outlook reads the text in Unicode below. Here it writes "?" for a letter that the old character set lacks.
            foreach (string text in new[] { c.Title, c.Place }.OfType<string>()) { to.Write((ushort)(text.Length + 1)); to.Write((ushort)text.Length); to.Write(System.Text.Encoding.Latin1.GetBytes(text)); }
            if (c.WholeDays != wholeDays) to.Write(c.WholeDays ? 1u : 0u);
        }
        to.Write(0u);
        foreach (MeetingSeries.Change c in changed)
        {
            to.Write(4u); to.Write(0u); to.Write(0u);
            if (c.Title is null && c.Place is null) continue;
            to.Write(Minutes(c.Start)); to.Write(Minutes(c.End)); to.Write(Minutes(c.Was));
            foreach (string text in new[] { c.Title, c.Place }.OfType<string>()) { to.Write((ushort)text.Length); to.Write(System.Text.Encoding.Unicode.GetBytes(text)); }
            to.Write(0u);
        }
        to.Write(0u);
        return stream.ToArray();
        static uint Minutes(DateTime time) => (uint)(time - Epoch).TotalMinutes;
    }

    internal IEnumerable<MeetingValue> Values()
    {
        Guid own = PropertySetGuid.PSETID_Appointment;
        int offset = Math.Abs(Zone.Winter);
        string shown = $"(GMT{(Zone.Winter > 0 ? '+' : '-')}{offset / 60:00}:{offset % 60:00}) {Zone.Name}";
        return [MeetingValue.Of(own, 0x8216, Data), MeetingValue.Of(own, 0x8233, Zone.OldData()), MeetingValue.Of(own, 0x8234, shown), MeetingValue.Of(own, 0x8235, First), MeetingValue.Of(own, 0x8236, Last), MeetingValue.Of(own, 0x8260, Zone.Data(series: true))];
    }
}
