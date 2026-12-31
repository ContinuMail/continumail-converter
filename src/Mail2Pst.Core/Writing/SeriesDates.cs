// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Mail2Pst.Core.Models;
using NodaTime;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// Compares the dates that the rules of a repeated item give with those that its Outlook items show. It goes from day to
/// day and asks whether the rule has that day, so it shares nothing with the code that makes the series. A rule that
/// it does not know is not compared: <see cref="Compare"/> is null then. CONVERSION-FIDELITY.md lists those rules.
/// </summary>
internal sealed class SeriesDates
{
    internal const string OtherTime = "the time of a date of the series";
    internal const int MaxDates = 400, MaxDays = 40_000;

    /// <summary>One line of the source: its name, the parameters TZID and VALUE, and its value.</summary>
    internal sealed record Source(string Name, string? Zone, bool Known, string Value);

    /// <summary>One Outlook item.</summary>
    /// <param name="Anchor">The day from which weeks and months are counted.</param>
    /// <param name="Start">The first date that it shows.</param>
    /// <param name="Out">Days that it does not show, or shows otherwise.</param>
    /// <param name="Moment">When Outlook shows a clock time of the series.</param>
    /// <param name="Excused">It stands for a changed date, which is looked at apart.</param>
    /// <param name="Out">Days of the pattern without a date.</param>
    /// <param name="Onto">Days with a date that the pattern does not have: where a date of a task was moved to.</param>
    internal sealed record Shown(RecurrenceSpec? Spec, DateTime Anchor, DateTime Start, HashSet<DateTime> Out, bool Excused, Func<DateTime, DateTime>? Moment = null, IReadOnlyCollection<DateTime>? Onto = null);

    private sealed class Rule
    {
        public string Every = "";
        public int Interval = 1, Count;
        public DateTime? Until;
        public bool UntilIsUtc, ShortMonths;   // Outlook: a day that a month does not have is its last
        public DayOfWeek Week = DayOfWeek.Monday;
        public readonly List<(DayOfWeek Day, int Nth)> Days = new();
        public readonly List<int> Months = new(), MonthDays = new(), Positions = new();
        public bool Ends => Count > 0 || Until is not null;
        /// <summary>Only days and weeks are counted, so the dates repeat themselves long before <see cref="MaxDates"/>.</summary>
        public bool IsEven => Every is "DAILY" or "WEEKLY" && Months.Count + MonthDays.Count + Positions.Count == 0;
        /// <summary>The years after which all dates come again: each weekday and each leap year has met each step of the rule. A calendar has no more than 400.</summary>
        public int Cycle()
        {
            int step = Every == "YEARLY" ? 336 * Interval : Every == "MONTHLY" ? Interval : 1;
            return (int)Math.Min(400, (long)336 / Gcd(336, step) * step / 12);
            static int Gcd(int a, int b) => b == 0 ? a : Gcd(b, a % b);
        }

        private static DateTime Monday(DateTime d, DayOfWeek first) { while (d.DayOfWeek != first) d = d.AddDays(-1); return d; }

        /// <summary>The number of the day, week, month or year, counted from that of the first date.</summary>
        private int Period(DateTime first, DateTime d) => Every switch
        {
            "DAILY" => (d - first).Days,
            "WEEKLY" => (Monday(d, Week) - Monday(first, Week)).Days / 7,
            "MONTHLY" => (d.Year - first.Year) * 12 + d.Month - first.Month,
            _ => d.Year - first.Year,
        };

        public bool Has(DateTime first, DateTime d)
        {
            int p = Period(first, d);
            if (p < 0 || p % Interval != 0 || !Plain(first, d)) return false;
            if (Positions.Count == 0) return true;
            DateTime from = Every switch { "WEEKLY" => Monday(d, Week), "MONTHLY" => new(d.Year, d.Month, 1), _ => new(d.Year, 1, 1) };
            DateTime to = Every switch { "WEEKLY" => from.AddDays(7), "MONTHLY" => from.AddMonths(1), _ => from.AddYears(1) };
            if (Every == "MONTHLY" && Days.Count == 1 && Days[0].Nth == 0 && Months.Count + MonthDays.Count == 0)   // the usual one: a number of one weekday
                return Positions.Contains((d.Day + 6) / 7) || Positions.Contains(-((to.AddDays(-1).Day - d.Day) / 7) - 1);
            int before = 0, after = 0;
            for (DateTime o = from; o < to; o = o.AddDays(1)) if (o != d && Plain(first, o)) { if (o < d) before++; else after++; }
            return Positions.Contains(before + 1) || Positions.Contains(-after - 1);
        }

        private bool Plain(DateTime first, DateTime d)
        {
            if (IsLeapDay(first)) return d == new DateTime(d.Year, 3, 1).AddDays(DateTime.IsLeapYear(d.Year) ? -1 : 0);
            if (Months.Count > 0 ? !Months.Contains(d.Month) : Every == "YEARLY" && (Days.Count == 0 || MonthDays.Count > 0) && d.Month != first.Month) return false;
            if (MonthDays.Count > 0 || (Days.Count == 0 && Every is "MONTHLY" or "YEARLY"))
            {
                int length = DateTime.DaysInMonth(d.Year, d.Month);
                if (MonthDays.Count == 0 ? d.Day != first.Day : !OneOf(d.Day, length)) return false;
            }
            if (Days.Count == 0) return Every != "WEEKLY" || d.DayOfWeek == first.DayOfWeek;
            foreach (var (day, nth) in Days)
                if (day == d.DayOfWeek && (nth == 0 || (nth > 0 ? d.AddDays(-7 * nth).Month != d.Month && d.AddDays(-7 * (nth - 1)).Month == d.Month : d.AddDays(-7 * nth).Month != d.Month && d.AddDays(-7 * (nth + 1)).Month == d.Month))) return true;
            return false;
        }

        private bool OneOf(int day, int length)
        {
            foreach (int n in MonthDays) if (n == day || n == day - length - 1 || (ShortMonths && n > length && day == length)) return true;
            return false;
        }

        /// <summary>The first day after <paramref name="d"/> that can be one. Whole weeks, months and years are passed over.</summary>
        public DateTime Next(DateTime first, DateTime d)
        {
            DateTime next = d.AddDays(1);
            int late = Period(first, next) % Interval;
            if (late <= 0) return next;
            return Every switch
            {
                "DAILY" => next.AddDays(Interval - late),
                "WEEKLY" => Monday(next, Week).AddDays(7.0 * (Interval - late)),
                "MONTHLY" => new DateTime(next.Year, next.Month, 1).AddMonths(Interval - late),
                _ => new DateTime(next.Year, 1, 1).AddYears(Interval - late),
            };
        }

        public static Rule? Read(string text)
        {
            var rule = new Rule(); var seen = new HashSet<string>();
            foreach (string part in text.Trim().ToUpperInvariant().Split(';').Where(p => p.Length > 0))
            {
                string[] pair = part.Split('='); if (pair.Length != 2 || !seen.Add(pair[0])) return null;
                string value = pair[1].Trim(); bool ok;
                switch (pair[0].Trim())
                {
                    case "FREQ": rule.Every = value; ok = value is "HOURLY" or "DAILY" or "WEEKLY" or "MONTHLY" or "YEARLY"; break;
                    case "INTERVAL": ok = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out rule.Interval) && rule.Interval is > 0 and < 1000; break;
                    case "COUNT": ok = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out rule.Count) && rule.Count > 0; break;
                    case "UNTIL":
                        rule.UntilIsUtc = value.EndsWith('Z'); ok = Time(value.TrimEnd('Z')) is { } until; rule.Until = Time(value.TrimEnd('Z'));
                        if (rule.Until is { Year: >= 4000 }) rule.Until = null;   // some programs write a last day of the calendar for no end
                        break;
                    case "WKST": ok = Day(value) is { } week; rule.Week = Day(value) ?? DayOfWeek.Monday; break;
                    case "BYDAY":
                        ok = value.Split(',').All(v => v.Trim() is { Length: >= 2 } t && Day(t[^2..]) is { } day && (t.Length == 2 || (int.TryParse(t[..^2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int nth) && nth is not 0 and >= -5 and <= 5)) && Add(day, t));
                        break;
                    case "BYMONTH": ok = Numbers(value, rule.Months, 12) && rule.Months.TrueForAll(m => m > 0); break;
                    case "BYMONTHDAY": ok = Numbers(value, rule.MonthDays, 31); break;
                    case "BYSETPOS": ok = Numbers(value, rule.Positions, 366); break;
                    default: ok = false; break;
                }
                if (!ok) return null;
            }
            bool counted = rule.Days.Exists(d => d.Nth != 0);
            if (rule.Every == "HOURLY" && (!rule.Ends || rule.Days.Count + rule.Months.Count + rule.MonthDays.Count + rule.Positions.Count > 0)) return null;
            // What programs do in different ways.
            if (rule.Every is "" || (rule.Count > 0 && rule.Until is not null) || (counted && (rule.Every is "DAILY" or "WEEKLY" || (rule.Every == "YEARLY" && rule.Months.Count == 0)))
                || (rule.Every == "YEARLY" && rule.Months.Count == 0 && rule.MonthDays.Count > 0) || (rule.Positions.Count > 0 && (rule.Every == "DAILY" || rule.Days.Count + rule.MonthDays.Count == 0))
                || (rule.Every == "WEEKLY" && rule.MonthDays.Count > 0)) return null;
            return rule;

            bool Add(DayOfWeek day, string t) { rule.Days.Add((day, t.Length == 2 ? 0 : int.Parse(t[..^2], CultureInfo.InvariantCulture))); return true; }
            static DayOfWeek? Day(string t) => "SUMOTUWETHFRSA".IndexOf(t, StringComparison.Ordinal) is var at && at >= 0 && at % 2 == 0 && t.Length == 2 ? (DayOfWeek)(at / 2) : null;
            static bool Numbers(string value, List<int> to, int most)
            {
                foreach (string v in value.Split(',')) { if (!int.TryParse(v.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n) || n == 0 || Math.Abs(n) > most) return false; to.Add(n); }
                return true;
            }
        }

        /// <summary>Each 29 February. In the other years Thunderbird shows 1 March. Outlook has patterns of 99 months at most (MS-OXOCAL 2.2.1.44.1).</summary>
        public bool IsLeapDay(DateTime first) => Every == "YEARLY" && Interval is 1 or 2 or 4 or 8 && Months.Count + Days.Count + MonthDays.Count == 0 && first is { Month: 2, Day: 29 };

        /// <summary>A day of each year that some of its months do not have, such as 29 February. Programs differ: Thunderbird takes the next day.</summary>
        public bool Moves(DateTime first) => !IsLeapDay(first) && Every == "YEARLY" && Days.Count + MonthDays.Count == 0 && first.Day > 28 && (Months.Count == 0 ? new List<int> { first.Month } : Months).Exists(m => first.Day > DateTime.DaysInMonth(2001, m));

        /// <summary>What Outlook makes of a stored pattern (MS-OXOCAL 2.2.1.44.1). The month of a yearly one is that of its first date.</summary>
        public static Rule Of(RecurrenceSpec s, DateTime first)
        {
            bool yearly = s.Frequency is RecurrenceFrequency.Yearly or RecurrenceFrequency.YearlyNth;
            var rule = new Rule
            {
                Every = s.Frequency switch { RecurrenceFrequency.Daily => "DAILY", RecurrenceFrequency.Weekly => "WEEKLY", _ => "MONTHLY" },
                Interval = Math.Max(1, s.Interval) * (yearly ? 12 : 1), Week = s.WeekStart, ShortMonths = true,
            };
            if (s.Frequency is RecurrenceFrequency.Monthly or RecurrenceFrequency.Yearly) rule.MonthDays.Add(s.DayOfMonth ?? first.Day);
            else if (s.Frequency != RecurrenceFrequency.Daily) rule.Days.AddRange(s.DaysOfWeek.Select(d => (d, 0)));
            if (s.Frequency is RecurrenceFrequency.MonthlyNth or RecurrenceFrequency.YearlyNth) rule.Positions.Add(s.NthOccurrence ?? 1);
            return rule;
        }
    }

    private static DateTime? Time(string text) => DateTime.TryParseExact(text.Trim(), new[] { "yyyyMMdd", "yyyyMMdd'T'HHmmss" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime t) ? t : null;

    // ---- Clock times ----

    /// <summary>A time zone with the rules of this computer, or the real ones of IANA.</summary>
    internal sealed record Zone(TimeZoneInfo Here, DateTimeZone? Real = null)
    {
        private static readonly NodaTime.TimeZones.ZoneLocalMappingResolver Later = NodaTime.TimeZones.Resolvers.CreateMappingResolver(NodaTime.TimeZones.Resolvers.ReturnLater, NodaTime.TimeZones.Resolvers.ReturnForwardShifted);
        public static implicit operator Zone(TimeZoneInfo zone) => new(zone);
        public bool Skips(DateTime clock) => Real is null ? Here.IsInvalidTime(clock) : Real.MapLocal(LocalDateTime.FromDateTime(clock)).Count == 0;
        public DateTime Utc(DateTime clock) => Real is not null ? Real.ResolveLocal(LocalDateTime.FromDateTime(clock), Later).ToInstant().ToDateTimeUtc()
            : Here.IsInvalidTime(clock) ? DateTime.SpecifyKind(clock - Here.GetUtcOffset(clock.AddHours(-3)), DateTimeKind.Utc) : TimeZoneInfo.ConvertTimeToUtc(clock, Here);
        public DateTime Clock(DateTime utc) => Real is not null ? Instant.FromDateTimeUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).InZone(Real).LocalDateTime.ToDateTimeUnspecified()
            : DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Here), DateTimeKind.Unspecified);
    }

    private readonly Zone _zone;
    private readonly bool _days;
    private readonly HashSet<DateTime> _gone = new(), _goneDays = new(), _wanted = new();
    private DateTime _until;        // how far the dates were worked out
    private bool _whole, _endless;  // they are all of them; a rule has no end
    private readonly HashSet<Source> _idle = new(ReferenceEqualityComparer.Instance);     // an EXDATE with something that takes no date out
    private SeriesDates(Zone zone, bool days) => (_zone, _days) = (zone, days);

    /// <summary>The time that the clock shows. It is later than the one of the rule on a day whose clock skips that.</summary>
    private DateTime Seen(DateTime clock) => _days ? clock : Seen(clock, _zone);
    internal static DateTime Seen(DateTime clock, Zone zone) => zone.Skips(clock) ? zone.Clock(zone.Utc(clock)) : clock;

    // ---- The comparison ----

    /// <summary>The dates of the source as far as they are compared, or null when it has something that is not known here.</summary>
    internal static HashSet<DateTime>? Dates(IReadOnlyList<Source> lines, DateTime start, Zone zone, bool days, Func<string, TimeZoneInfo?> zoneOf, DateTime? reach = null) => Of(lines, start, zone, days, zoneOf, reach)?._wanted;

    /// <summary>The last day of the items of a rule that got an end. Up to there no date may be missing.</summary>
    internal static DateTime? Reach(IEnumerable<RecurrenceSpec?> items) => items.Max(s => s is { EndKind: not RecurrenceEndKind.NoEnd } ? s.LastDay : null);

    /// <summary>Whether Outlook shows a pattern on this day, apart from its end and from the dates that were taken out.</summary>
    internal static bool Shows(RecurrenceSpec spec, DateTime anchor, DateTime day) => Rule.Of(spec, anchor.Date).Has(anchor.Date, day);

    /// <summary>The numbers of the EXDATE lines with something that takes no date out.</summary>
    internal static IEnumerable<int> Idle(IReadOnlyList<Source> lines, DateTime start, Zone zone, bool days, Func<string, TimeZoneInfo?> zoneOf) =>
        Of(lines, start, zone, days, zoneOf) is { } me ? Enumerable.Range(0, lines.Count).Where(i => me._idle.Contains(lines[i])) : Array.Empty<int>();

    /// <param name="reach">A rule without an end is looked at up to this day at least.</param>
    private static SeriesDates? Of(IReadOnlyList<Source> lines, DateTime start, Zone zone, bool days, Func<string, TimeZoneInfo?> zoneOf, DateTime? reach = null)
    {
        if (!days && zone.Skips(start)) return null;
        var me = new SeriesDates(zone, days); HashSet<DateTime> gone = me._gone, goneDays = me._goneDays, wanted = me._wanted;
        var rules = new List<Rule>(); var more = new List<DateTime>(); var taken = new List<(Source Line, DateTime Time, bool Day)>();
        foreach (Source line in lines)
        {
            if (!line.Known) return null;
            if (line.Name == "RRULE") { if (Rule.Read(line.Value) is not { } rule || rule.Moves(start)) return null; rules.Add(rule); continue; }
            if (line.Name is not ("RDATE" or "EXDATE")) return null;
            foreach (string written in line.Value.Split(',').Select(v => v.Split('/')[0].Trim()))
            {
                bool day = written.Length == 8, utc = written.EndsWith("Z", StringComparison.OrdinalIgnoreCase);
                if (Time(written.TrimEnd('z', 'Z')) is not { } time || (day != days && line.Name != "EXDATE")) return null;
                if (days && !day) { me._idle.Add(line); continue; }     // a time takes no whole day out
                if (day && line.Name == "EXDATE") taken.Add((line, time, true));
                if (day) { if (line.Name == "RDATE") more.Add(time); else if (days) gone.Add(time); else goneDays.Add(time); continue; }
                // The zone is made here by name: left to the conversion, an unknown one would become a zone without rules.
                Zone? own = utc ? TimeZoneInfo.Utc : string.IsNullOrEmpty(line.Zone) || line.Zone == zone.Here.Id || line.Zone == zone.Real?.Id ? zone : zoneOf(line.Zone) is { } other ? new Zone(other) : null;
                if (own is null) return null;
                DateTime seen = own == zone ? me.Seen(time) : zone.Clock(own.Utc(time));
                (line.Name == "RDATE" ? (ICollection<DateTime>)more : gone).Add(seen);
                if (line.Name == "EXDATE") taken.Add((line, seen, false));
            }
        }

        bool Out(DateTime t) => gone.Contains(t) || goneDays.Contains(t.Date);
        bool endless = rules.Exists(r => !r.Ends), goesOn = false;
        DateTime far = start.Year > 3900 ? start : start.AddYears(rules.Where(r => !r.Ends).Select(r => r.Cycle()).Append(28).Max()), last = start.Year > 3900 ? start : start.AddDays(MaxDays), until = endless ? far : last;
        // Outlook has no 1 March for a 29 February that a century does not have. CONVERSION-FIDELITY.md says so.
        if (endless && until.Year >= 2100 && start.Year < 2096 && rules.Exists(r => !r.Ends && r.IsLeapDay(start))) until = new DateTime(2099, 12, 31);
        if (endless && reach?.AddDays(1) > until) until = reach.Value.AddDays(1);
        bool whole = !endless;
        foreach (Rule rule in rules.OrderBy(r => r.Ends))   // one without an end says how far to look
        {
            int n = 0; bool ended = false;
            var own = new List<DateTime>();
            if (rule.Every == "HOURLY")
            {
                // Over a change of the clock it is not known what programs do.
                for (DateTime t = start; !ended; t = t.AddHours(rule.Interval))
                {
                    if (days || zone.Utc(t) - zone.Utc(start) != t - start || n > MaxDates * 10) return null;
                    if (rule.Until is { } stop && (rule.UntilIsUtc ? zone.Utc(t) : t) > stop) break;
                    own.Add(t); ended = ++n == rule.Count;
                }
                wanted.UnionWith(own);
                continue;
            }
            for (DateTime d = start.Date; d <= until.Date; d = rule.Next(start.Date, d))
            {
                if (!rule.Has(start.Date, d)) continue;
                DateTime t = d + start.TimeOfDay;
                if ((rule.Count > 0 && n >= rule.Count) || (rule.Until is { } stop && (rule.UntilIsUtc && !days ? zone.Utc(t) : t) > stop)) { ended = true; break; }
                own.Add(me.Seen(t));
                if (++n >= MaxDates && !rule.Ends && rule.IsEven && !(d <= reach)) { until = d; break; }
                if (n == rule.Count) { ended = true; break; }
            }
            if (rule.Until is { } end && end < until) ended = true;
            whole &= ended; goesOn |= !rule.Ends && own.Exists(t => t.Date != start.Date);   // some months never come: INTERVAL=2;BYMONTH=3 from February
            wanted.UnionWith(own);
        }
        if (!endless && whole) until = wanted.Append(start).Max();
        wanted.RemoveWhere(t => t.Date > until.Date);
        wanted.UnionWith(more); wanted.Add(start);
        foreach (var (line, time, day) in taken)
            if (!(day ? wanted.Any(t => t.Date == time) : wanted.Contains(time)) && !(time.Date > until.Date && rules.Exists(r => !r.Ends && r.Has(start.Date, time.Date)) && (day || me.Seen(time.Date + start.TimeOfDay) == time))) me._idle.Add(line);
        wanted.RemoveWhere(Out);
        (me._until, me._whole, me._endless) = (until, whole, goesOn);
        return me;
    }

    /// <param name="start">The clock time of the first date in the zone of the item, or its day.</param>
    /// <param name="zoneOf">The zone with a name of the source, or null if it is unknown.</param>
    /// <param name="changed">The dates of the rule that have an event of their own.</param>
    /// <param name="cut">It was already said that dates are missing.</param>
    /// <param name="dayShown">For a task: the day that Outlook has for a date.</param>
    /// <returns>What differs, or null when it cannot be compared.</returns>
    public static List<string>? Compare(IReadOnlyList<Source> lines, DateTime start, Zone zone, bool days, Func<string, TimeZoneInfo?> zoneOf, IReadOnlySet<DateTime> changed,
        IReadOnlyList<Shown> items, bool cut, Func<DateTime, DateTime>? dayShown = null)
    {
        // After the end that a rule got, dates are missing and that was said. Before it none may be.
        DateTime? reach = cut && dayShown is not null ? Reach(items.Select(i => i.Spec)) : null;
        if (Of(lines, start, zone, days, zoneOf, reach) is not { } me) return null;
        HashSet<DateTime> wanted = me._wanted, gone = me._gone, goneDays = me._goneDays; DateTime until = me._until; bool whole = me._whole, endless = me._endless;
        wanted.RemoveWhere(changed.Contains);

        // A task stands on a day of this computer.
        Func<DateTime, DateTime> place = dayShown ?? (t => t);
        DateTime edge = dayShown is null ? until.Date : place(until.Date + start.TimeOfDay);
        var expected = wanted.Select(place).ToHashSet();

        var problems = new List<string>(); var shown = new HashSet<DateTime>(); var excused = new HashSet<DateTime>(); bool goesOn = false, late = false;
        var patterns = new List<(Shown Item, Rule Rule)>();
        foreach (Shown item in items)
        {
            if (item.Spec is not { } spec) { (item.Excused ? excused : shown).Add(item.Start); continue; }
            Rule rule = Rule.Of(spec, item.Anchor); patterns.Add((item, rule));
            DateTime? end = spec.EndKind == RecurrenceEndKind.NoEnd ? null : spec.LastDay?.Date;
            goesOn |= end is null;
            // Behind the last date of the source there must be none.
            DateTime to = end is { } e ? (whole ? e : e < edge ? e : edge) : edge; int steps = 0;
            for (DateTime d = item.Start.Date; d <= to && steps++ < MaxDays; d = rule.Next(item.Anchor.Date, d))
                if (rule.Has(item.Anchor.Date, d) && !item.Out.Contains(d))
                {
                    shown.Add(me.Seen(d + item.Start.TimeOfDay));
                    late |= item.Moment is { } moment && moment(d + item.Start.TimeOfDay) != zone.Utc(d + item.Start.TimeOfDay);
                }
            foreach (DateTime day in item.Onto ?? []) if (day <= to) shown.Add(day);
        }
        bool In((Shown Item, Rule Rule) p, DateTime t) => t.Date >= p.Item.Start.Date && !(p.Item.Spec!.EndKind != RecurrenceEndKind.NoEnd && p.Item.Spec.LastDay?.Date < t.Date) && !p.Item.Out.Contains(t.Date)
            && me.Seen(t.Date + p.Item.Start.TimeOfDay) == t && p.Rule.Has(p.Item.Anchor.Date, t.Date);
        bool Shows(DateTime t) => shown.Contains(t) || patterns.Exists(p => In(p, t));

        if (expected.Any(t => (!cut || t.Date < reach) && !Shows(t) && !excused.Contains(t))) problems.Add("a date of the series");
        if (shown.Any(t => t.Date <= edge && !expected.Contains(t)) || (whole && goesOn) || (whole && shown.Any(t => t.Date > edge && !expected.Contains(t)))
            || gone.Concat(goneDays.Select(d => d + start.TimeOfDay)).Where(t => t.Date > until.Date).Select(place).Any(t => !expected.Contains(t) && Shows(t))) problems.Add("a date that the source does not have");
        // Two dates of a task can be on one day here, and then two tasks have that day. A day with one date is in one task.
        if (dayShown is not null)
            foreach (var day in wanted.GroupBy(place).Where(g => g.Key <= edge && !excused.Contains(g.Key)))
            {
                int times = items.Count(i => i.Spec is null && !i.Excused && i.Start == day.Key) + patterns.Count(p => p.Item.Onto?.Contains(day.Key) == true || In(p, day.Key));
                string? problem = times > day.Count() ? "a date that the source does not have" : times > 0 && times < day.Count() && (!cut || day.Key < reach) ? "a date of the series" : null;
                if (problem is not null && !problems.Contains(problem)) problems.Add(problem);
            }
        if (endless && !goesOn && !cut) problems.Add("the end of the series");
        if (late) problems.Add(OtherTime);
        return problems;
    }
}
