// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Mail2Pst.Core.Reverse;

/// <summary>A series as Outlook has it (MS-OXOCAL 2.2.1.44), told as calendar text: the rule, the dates that are left out, and the changed ones.</summary>
/// <param name="Rule">Without the end. That needs the zone.</param>
/// <param name="Out">On the clock of the meeting, as all times here.</param>
internal sealed record MeetingSeries(string Rule, DateTime? Last, bool WholeDays, IReadOnlyList<DateTime> Out, IReadOnlyList<MeetingSeries.Change> Changes)
{
    /// <summary>What is null is as in the series.</summary>
    internal sealed record Change(DateTime Was, DateTime Start, DateTime End, string? Title, string? Place, int? Busy, bool WholeDays)
    {
        /// <summary>What else is different on this date (MS-OXOCAL 2.2.1.44.2). The mail of a meeting says none of these.</summary>
        internal int Flags { get; init; }
        internal int? Minutes { get; init; }
        internal bool? Reminds { get; init; }
        internal int? State { get; init; }
        internal bool? HasFiles { get; init; }
    }

    /// <summary>The same pattern for the code that works out the dates that Outlook shows.</summary>
    internal Models.RecurrenceSpec Pattern { get; private init; } = new();
    internal int? Count { get; private init; }
    /// <summary>By how much each date is longer than the time that passes in the first one, because the clock changes within that.</summary>
    internal TimeSpan Longer { get; init; }
    /// <summary>Of a task: the later days with a date that was moved there, which the pattern does not have.</summary>
    internal IReadOnlyList<DateTime> Extra { get; private init; } = [];
    /// <summary>Of a task whose current date is a moved one: the day of the pattern that it stands for, where the rule begins. It is in <see cref="Out"/>, and the current date is in <see cref="Extra"/>.</summary>
    internal DateTime? From { get; private init; }
    /// <summary>The last date as the pattern itself names it, also when it counts them.</summary>
    internal DateTime? LastDay { get; private init; }

    private static readonly DateTime Epoch = new(1601, 1, 1);
    private static readonly string[] Names = ["SU", "MO", "TU", "WE", "TH", "FR", "SA"];

    /// <summary>Null when it is damaged, has another calendar, or does not begin where the meeting does.</summary>
    internal static MeetingSeries? Read(byte[]? data, DateTime start, DateTime end, bool wholeDays)
    {
        try { return data is null ? null : new Reader(data).Read(start, end, wholeDays); }
        catch (Exception ex) when (ex is ArgumentException or OverflowException) { return null; }     // too short, or no date
    }

    /// <summary>The pattern of a task (MS-OXOTASK 2.2.2.2.15), which is the first part of that of a series, from its current date on.</summary>
    internal static MeetingSeries? ReadTask(byte[] data, DateTime current)
    {
        try { return new Reader(data).ReadTask(current); }
        catch (Exception ex) when (ex is ArgumentException or OverflowException) { return null; }
    }

    /// <summary>The days of the pattern of a task: those of its rule that are not left out, and those to which a date was moved.</summary>
    /// <param name="until">For a pattern without an end: the last day to look at. Without it such a pattern gives nothing.</param>
    internal static (HashSet<DateTime> Plain, HashSet<DateTime> Moved)? TaskDays(byte[] data, DateTime? until = null)
    {
        try { return new Reader(data).TaskDays(until); }
        catch (Exception ex) when (ex is ArgumentException or OverflowException) { return null; }
    }

    private sealed class Reader(byte[] data)
    {
        private int _at;
        private uint Four() { _at += 4; return BitConverter.ToUInt32(data, _at - 4); }
        private int Two() { _at += 2; return BitConverter.ToUInt16(data, _at - 2); }
        private void Skip(long count) { if (count > data.Length - _at) throw new ArgumentException("too short"); _at += (int)count; }
        private DateTime Time() => Epoch.AddMinutes(Four());
        private DateTime[] Days()
        {
            uint count = Four();
            if (count > (data.Length - _at) / 4) throw new ArgumentException("too short");
            return Enumerable.Range(0, (int)count).Select(_ => Time()).ToArray();
        }

        private sealed record Head(int Often, int Kind, int Every, uint Which, uint Number, int Week, uint Ends, uint Count, DateTime[] Left, DateTime[] Moved, DateTime First, DateTime Last);

        private Head? ReadHead()
        {
            if (Two() != 0x3004 || Two() != 0x3004) return null;
            int often = Two(), kind = Two(), calendar = Two();
            Four();      // the first period, which the start says too
            uint every = Four();
            if (calendar > 1 || Four() != 0 || every is 0 or > 1_000_000) return null;
            uint which = kind is 1 or 2 or 3 or 4 ? Four() : 0, number = kind == 3 ? Four() : 0;
            uint ends = Four(), count = Four(), week = Four();
            DateTime[] left = Days(), moved = Days();
            DateTime first = Time(), last = Time();
            return week > 6 || ends is not (0x2021 or 0x2022 or 0x2023 or 0xFFFFFFFF) || ends == 0x2022 && count is 0 or > int.MaxValue ? null : new(often, kind, (int)every, which, number, (int)week, ends, count, left, moved, first, last);
        }

        internal (HashSet<DateTime>, HashSet<DateTime>)? TaskDays(DateTime? until)
        {
            if (ReadHead() is not var (often, kind, every, which, number, week, ends, _, left, moved, first, last) || _at != data.Length || moved.Any(d => d.TimeOfDay != TimeSpan.Zero)) return null;
            // The last day is there for an end on a day and for one after a number of dates (MS-OXOCAL 2.2.1.44.1).
            if (ends is not (0x2021 or 0x2022) || last.Year >= 4500) { if (until is not { } far || moved.Length > 0) return null; last = far; }
            var plain = OutlookDates(Spec(often, kind, every, which, number, week, first.Date), first.Date, last.Date).Except(left.Select(d => d.Date)).ToHashSet();
            return (plain, moved.Where(d => !plain.Contains(d)).ToHashSet());
        }

        internal MeetingSeries? ReadTask(DateTime current)
        {
            if (ReadHead() is not var (often, kind, every, which, number, week, ends, count, left, moved, first, last) || current < first.Date) return null;
            // When the rule of a task is changed in its window, Outlook 16 was seen to write a new pattern without dates that are left out or moved, and to leave the
            // rest of the old value behind it, so that the value is as long as it was. Those bytes say nothing. Behind any other pattern they are not known.
            if (_at != data.Length && (_at > data.Length || left.Length > 0 || moved.Length > 0)) return null;
            // Outlook 16 has a moved date on its new day, unless that day has a date of the pattern. With a time of the day it never leaves that date.
            // What it does with one outside the pattern is not known.
            if (moved.Any(d => d.TimeOfDay != TimeSpan.Zero || d < first.Date)) return null;
            Models.RecurrenceSpec pattern = Spec(often, kind, every, which, number, week, first.Date);
            bool never = ends is not (0x2021 or 0x2022);
            if (!never && last.Year >= 4500) return null;
            var gone = left.Select(d => d.Date).ToHashSet();
            bool Plain(DateTime day) => !gone.Contains(day) && OutlookDates(pattern, first.Date, day).Contains(day);
            DateTime[] extra = moved.Distinct().Where(d => !Plain(d)).Order().ToArray();
            if (extra.Length > 0 && (never || extra[^1] > last.Date)) return null;
            // A rule begins on a date of its own. For a current date that was moved it begins on the day of the pattern that this date stands for, which is left out (RFC 5545, 3.8.5.1).
            DateTime from = current;
            if (extra.Contains(current))
            {
                from = left.Select(d => d.Date).Where(d => OutlookDates(pattern, first.Date, d).Contains(d)).OrderBy(d => Math.Abs((d - current).Ticks)).FirstOrDefault();
                DateTime low = from < current ? from : current, high = from < current ? current : from;
                if (from == default || extra.Any(d => d > low && d < high) || OutlookDates(pattern, first.Date, high).Any(d => d > low && d < high && !gone.Contains(d))) return null;
            }
            else if (!OutlookDates(pattern, first.Date, current).Contains(current)) return null;
            if (RuleOf(often, kind, every, which, number, week, from) is not { } rule) return null;
            if (ends == 0x2022)
            {
                // How many there are must agree with the last one, and those that are done do not come again.
                List<DateTime> all = OutlookDates(pattern, first.Date, last.Date).Take((int)Math.Min(count, 100_000) + 1).ToList();
                if (all.Count != count || !all.Contains(from)) return null;
                rule += ";COUNT=" + all.Count(d => d >= from).ToString(CultureInfo.InvariantCulture);
            }
            else if (!never && last.Date < from) return null;
            bool stands = from != current;
            return new(rule, ends == 0x2021 ? last.Date : null, true, left.Select(d => d.Date).Where(d => stands ? d >= from : d > from).Order().ToArray(), [])
            { Pattern = pattern, Count = ends == 0x2022 ? (int)count : null, LastDay = never ? null : last.Date, Extra = extra.Where(d => stands ? d >= current : d > current).ToArray(), From = stands ? from : null };
        }
        private static IEnumerable<DateTime> OutlookDates(Models.RecurrenceSpec pattern, DateTime first, DateTime last) => Calendar.RecurrencePlanner.OutlookDates(pattern, first, last);

        internal MeetingSeries? Read(DateTime start, DateTime end, bool wholeDays)
        {
            if (ReadHead() is not var (often, kind, every, which, number, week, ends, count, left, moved, first, last)) return null;
            if (first != start.Date || RuleOf(often, kind, every, which, number, week, start) is not { } rule) return null;
            switch (ends)
            {
                case 0x2021: break;
                case 0x2022 when count is > 0 and <= int.MaxValue: rule += ";COUNT=" + count.ToString(CultureInfo.InvariantCulture); break;
                case 0x2023 or 0xFFFFFFFF: break;
                default: return null;
            }
            // The time of day, and what is different on some dates.
            if (Four() != 0x3006) return null;
            uint version = Four(), from = Four(), to = Four();
            if (version is < 0x3006 or > 0x3009 || start.TimeOfDay.TotalMinutes != from || to < from || (end - start).TotalMinutes != to - from) return null;
            var changes = new (DateTime Start, DateTime End, DateTime Was, int Flags, uint? Busy, uint? Days, uint? Minutes, uint? Reminds, uint? State, uint? Files)[Two()];
            if (changes.Length != moved.Length) return null;
            for (int i = 0; i < changes.Length; i++)
            {
                (DateTime begin, DateTime finish, DateTime was) = (Time(), Time(), Time());
                int flags = Two();
                uint? busy = null, days = null, minutes = null, reminds = null, state = null, files = null;
                if ((flags & 0x1) != 0) { Two(); Skip(Two()); }        // the text comes again in Unicode
                if ((flags & 0x2) != 0) state = Four();
                if ((flags & 0x4) != 0) minutes = Four();
                if ((flags & 0x8) != 0) reminds = Four();
                if ((flags & 0x10) != 0) { Two(); Skip(Two()); }
                if ((flags & 0x20) != 0) busy = Four();
                if ((flags & 0x40) != 0) files = Four();
                if ((flags & 0x80) != 0) days = Four();
                if ((flags & 0x100) != 0) Four();
                if (flags >= 0x400) return null;
                changes[i] = (begin, finish, was, flags, busy, days, minutes, reminds, state, files);
            }
            Skip(Four());
            var all = new List<Change>();
            foreach (var (begin, finish, was, flags, busy, days, minutes, reminds, stated, files) in changes)
            {
                if (version >= 0x3009) Skip(Four());
                Skip(Four());
                string? title = null, place = null;
                if ((flags & 0x11) != 0)
                {
                    if (Time() != begin || Time() != finish || Time() != was) return null;
                    if ((flags & 0x1) != 0) title = Wide();
                    if ((flags & 0x10) != 0) place = Wide();
                    Skip(Four());
                }
                bool whole = days is { } said ? said != 0 : wholeDays;
                if (finish < begin || was.TimeOfDay != start.TimeOfDay || !Hits(often, kind, which, number, was) || whole && (begin.TimeOfDay.Ticks != 0 || finish.TimeOfDay.Ticks != 0 || finish == begin && !(wholeDays && to == from))) return null;
                all.Add(new(was, begin, finish, title, place, busy is { } state ? (int)state : null, whole) { Flags = flags, Minutes = Writing.MeetingValue.Minutes((int?)minutes), Reminds = reminds is { } on ? on != 0 : null, State = (int?)stated, HasFiles = files is { } some ? some != 0 : null });
            }
            Skip(Four());
            // A changed date is also in the list of those that are left out.
            if (_at != data.Length || all.Select(c => c.Was).Distinct().Count() < all.Count || all.Any(c => !left.Contains(c.Was.Date)) || !all.Select(c => c.Start.Date).Order().SequenceEqual(moved.Order())) return null;
            return new(rule, ends == 0x2021 ? last.Date + start.TimeOfDay : null, wholeDays, left.Except(all.Select(c => c.Was.Date)).Order().Select(d => d.Date + start.TimeOfDay).ToArray(), all.OrderBy(c => c.Was).ToArray())
            {
                Pattern = Spec(often, kind, (int)every, which, number, (int)week, start), Count = ends == 0x2022 ? (int)count : null, LastDay = ends is 0x2021 or 0x2022 ? last.Date : null,
            };

            string Wide() { int length = 2 * Two(); Skip(length); return Encoding.Unicode.GetString(data, _at - length, length); }
        }

        private static Models.RecurrenceSpec Spec(int often, int kind, int every, uint which, uint number, int week, DateTime start) => new()
        {
            Frequency = kind switch { 0 => Models.RecurrenceFrequency.Daily, 1 => Models.RecurrenceFrequency.Weekly, 3 => Models.RecurrenceFrequency.MonthlyNth, _ => Models.RecurrenceFrequency.Monthly },
            Interval = kind == 0 ? every / 1440 : every, WeekStart = (DayOfWeek)week, FirstStartLocal = start, DayOfMonth = kind == 4 ? 31 : kind == 2 ? (int)which : null,
            DaysOfWeek = Enumerable.Range(0, 7).Where(d => kind is 1 or 3 && (which >> d & 1) != 0).Select(d => (DayOfWeek)d).ToArray(), NthOccurrence = kind != 3 ? null : number == 5 ? -1 : (int)number,
        };

        private static string? RuleOf(int often, int kind, int every, uint which, uint number, int week, DateTime start)
        {
            if (!Hits(often, kind, which, number, start)) return null;
            bool yearly = often == 0x200D;
            string Every(int n) => n == 1 ? "" : ";INTERVAL=" + n.ToString(CultureInfo.InvariantCulture);
            string days = string.Join(',', Enumerable.Range(0, 7).Where(d => (which >> d & 1) != 0).Select(d => Names[d]));
            switch (often, kind)
            {
                case (0x200A, 0): return every % 1440 == 0 ? "FREQ=DAILY" + Every(every / 1440) : null;
                case (0x200A or 0x200B, 1): return "FREQ=WEEKLY" + Every(every) + ";BYDAY=" + days + (every > 1 ? ";WKST=" + Names[week] : "");
                case (0x200C or 0x200D, 2 or 3 or 4) when !yearly || every % 12 == 0: break;
                default: return null;
            }
            if (kind == 2 && which > 28) return InShortMonths((int)which, every, start.Month) is { } rule ? "FREQ=" + rule : null;
            bool simple = kind == 3 ? days.Length == 2 : kind == 2;
            string day = kind == 3 ? days.Length == 2 ? $";BYDAY={(number == 5 ? "-1" : number.ToString(CultureInfo.InvariantCulture))}{days}" : $";BYDAY={days};BYSETPOS={(number == 5 ? "-1" : number.ToString(CultureInfo.InvariantCulture))}"
                : kind == 4 ? ";BYMONTHDAY=-1" : $";BYMONTHDAY={which}";
            return yearly && simple ? "FREQ=YEARLY" + Every(every / 12) + ";BYMONTH=" + start.Month.ToString(CultureInfo.InvariantCulture) + day : "FREQ=MONTHLY" + Every(every) + day;
        }

        // Outlook takes the last day of a month that is too short. The day alone would skip that month, as in the text of Outlook itself.
        // Thunderbird 153 knows no BYSETPOS for days of the month, and no BYMONTH beside an interval of months.
        private static string? InShortMonths(int day, int every, int first)
        {
            string Every(int n) => n == 1 ? "" : ";INTERVAL=" + n.ToString(CultureInfo.InvariantCulture);
            if (every % 12 == 0) return $"YEARLY{Every(every / 12)};BYMONTH={first};BYMONTHDAY={(day > DateTime.DaysInMonth(2027, first) ? -1 : day)}";
            if (day == 31) return $"MONTHLY{Every(every)};BYMONTHDAY=-1";
            int[] months = Enumerable.Range(0, 12).Select(i => (int)((first - 1 + (long)i * every) % 12) + 1).Distinct().Order().ToArray();
            if (!months.Contains(2)) return $"MONTHLY{Every(every)};BYMONTHDAY={day}";
            // From the end of the year every day after January has the same number in each year, and so has the last one of February.
            return 12 % every != 0 ? null : "YEARLY;BYYEARDAY=" + string.Join(',', months.Select(m => new DateTime(2027, m, m == 2 ? 28 : day).DayOfYear - (m == 1 ? 0 : 366)));
        }

        // Whether the pattern can have this day. How often it comes is not looked at.
        private static bool Hits(int often, int kind, uint which, uint number, DateTime day)
        {
            int length = DateTime.DaysInMonth(day.Year, day.Month);
            bool On(DateTime d) => (which >> (int)d.DayOfWeek & 1) != 0;
            return kind switch
            {
                0 => true,
                1 => which is > 0 and < 128 && On(day),
                2 => which is >= 1 and <= 31 && day.Day == Math.Min((int)which, length),
                3 => which is > 0 and < 128 && number is >= 1 and <= 5 && On(day) && (number == 5
                    ? !Enumerable.Range(1, length - day.Day).Any(d => On(day.Date.AddDays(d))) : Enumerable.Range(0, day.Day).Count(d => On(day.Date.AddDays(-d))) == number),
                4 => day.Day == length,
                _ => false,
            };
        }
    }

    /// <summary>The lines of the rule. Null when the clock of the meeting never shows one of the times.</summary>
    internal List<string>? Lines(MeetingZone zone)
    {
        string rule = "RRULE:" + Rule;
        if (Last is { } last)
        {
            if (WholeDays) rule += ";UNTIL=" + Day(last);
            else if (zone.Utc(Clock(last)) is { } utc) rule += ";UNTIL=" + Clock(utc) + "Z";
            else return null;
        }
        var lines = new List<string> { rule };
        foreach (DateTime time in Out)
            if (At(zone, time, WholeDays) is { } at) lines.Add("EXDATE" + at); else return null;
        return lines;
    }

    /// <summary>One more event for each changed date, made from the lines of the series.</summary>
    internal List<string>? ChangedEvents(MeetingZone zone, IReadOnlyList<string> series)
    {
        var lines = new List<string>();
        foreach (Change change in Changes)
        {
            if (At(zone, change.Was, WholeDays) is not { } was || At(zone, change.Start, change.WholeDays) is not { } from || At(zone, change.End, change.WholeDays) is not { } to) return null;
            foreach (string line in series)
                switch (line[..line.IndexOfAny([':', ';'])])
                {
                    case "RRULE" or "EXDATE": break;
                    case "TRANSP" when change.Busy is not null: break;
                    case "LOCATION" when change.Place is not null: break;
                    case "UID": lines.AddRange([line, "RECURRENCE-ID" + was]); break;
                    case "DTSTART": lines.Add("DTSTART" + from); break;
                    case "DTEND": lines.Add("DTEND" + to); break;
                    case "SUMMARY":
                        lines.Add(change.Title is { } title ? "SUMMARY:" + FollowUpCalendar.Text(title) : line);
                        if (change.Place is { Length: > 0 } place) lines.Add("LOCATION:" + FollowUpCalendar.Text(place));
                        if (change.Busy == 0) lines.Add("TRANSP:TRANSPARENT");
                        break;
                    default: lines.Add(line); break;
                }
        }
        return lines;
    }

    private static string? At(MeetingZone zone, DateTime clock, bool day) => zone.Utc(Clock(clock)) is null ? null : day ? ";VALUE=DATE:" + Day(clock) : $";TZID=\"{zone.Name}\":{Clock(clock)}";
    private static string Clock(DateTime time) => time.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
    private static string Day(DateTime time) => time.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
}
