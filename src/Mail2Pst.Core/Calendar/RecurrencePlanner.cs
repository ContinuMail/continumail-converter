// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Models;

namespace Mail2Pst.Core.Calendar;

/// <summary>One Outlook item: a series, or a single date when <see cref="Spec"/> is null. Times are clock times of the appointment.</summary>
internal sealed record RecurrencePiece(RecurrenceSpec? Spec, DateTime Start, IReadOnlyList<DateTime> Deleted, bool AllDay)
{
    /// <summary>True when this item shows an occurrence at this time.</summary>
    public bool Shows(DateTime time) => Spec is null ? time == Start
        : time.TimeOfDay == Start.TimeOfDay && time >= Start && !Deleted.Contains(time.Date)
          && RecurrencePlanner.OutlookDates(Spec, Start.Date, time.Date).LastOrDefault() == time.Date && !(Spec.LastDay < time.Date);
}

/// <param name="Excluded">Times that the source took out, so a changed date there is not shown either.</param>
/// <param name="EndAdded">A rule without an end that Outlook cannot say got one, far in the future.</param>
/// <param name="Unread">A rule that nothing can be made of. Thunderbird shows only the first date then.</param>
internal sealed record RecurrencePlan(IReadOnlyList<RecurrencePiece> Pieces, IReadOnlySet<DateTime> Excluded, bool EndAdded, bool Unread)
{
    public HashSet<DateTime> ExcludedDays { get; init; } = new();
    /// <summary>The end that it got is so near that a user will miss dates.</summary>
    public bool CutShort { get; init; }
    /// <summary>The numbers of the EXDATE lines with something that takes no date out. Outlook has no place for that.</summary>
    public IReadOnlySet<int> Idle { get; init; } = new HashSet<int>();
    public bool IsExcluded(DateTime time) => Excluded.Contains(time) || ExcludedDays.Contains(time.Date);
}

/// <summary>
/// Turns repeat rules into what Outlook can store: a daily, weekly, monthly or yearly pattern with dates taken out.
/// It compares the dates that Thunderbird shows with those that Outlook would show, so nothing is lost or added:
/// what a pattern shows too much becomes a deleted date, and the rest another series or a single appointment.
/// </summary>
internal static class RecurrencePlanner
{
    internal const int MaxDates = 100_000, MaxSingles = 12, MaxRounds = 80, FarYears = 75, NearYears = 20;
    /// <summary>Outlook shows only the first date of a series whose stored pattern is larger than 8,176 bytes (measured in 16.0.20625). A date takes four.</summary>
    internal const int MaxDeleted = 1_500, MaxGap = 100;

    /// <summary>Null when the lines hold no rule and no extra date.</summary>
    public static RecurrencePlan? Plan(IReadOnlyList<string> lines, DateTime start, TimeZoneInfo zone, bool allDay)
    {
        var rules = new List<RecurrenceRule>(); var added = new List<(DateTime Time, bool AllDay)>(); var excluded = new HashSet<DateTime>(); var excludedDays = new HashSet<DateTime>();
        bool any = false, unread = false; int at = -1; var takenOut = new List<(int Line, DateTime Time, bool Day)>(); HashSet<DateTime>? every = null;
        foreach (string raw in lines)
        {
            string line = IcalParseSupport.UnfoldIcalLines(raw).Trim(); at++;
            if (line.StartsWith("RRULE", StringComparison.OrdinalIgnoreCase))
            {
                any = true;
                if (RecurrenceRule.Parse(line[(line.IndexOf(':') + 1)..]) is { } rule) { rules.Add(rule); unread |= rule.HasWeekNumbers || rule.Frequency is "MINUTELY" or "SECONDLY"; } else unread = true;
            }
            else if (line.StartsWith("EXRULE", StringComparison.OrdinalIgnoreCase)) unread = true;   // Thunderbird stores it and still shows its dates
            else if (line.StartsWith("RDATE", StringComparison.OrdinalIgnoreCase)) { any = true; unread |= !Read(line, start, zone, (t, d) => added.Add((t, d))); }
            else if (line.StartsWith("EXDATE", StringComparison.OrdinalIgnoreCase))
                unread |= !Read(line, start, zone, (t, d) => { takenOut.Add((at, t, d)); if (d && !allDay) excludedDays.Add(t); else if (d == allDay) excluded.Add(t); });
        }
        if (!any) return null;
        if (start.Year > 3900) return new(new[] { new RecurrencePiece(null, start, Array.Empty<DateTime>(), allDay) }, excluded, false, true);

        bool endless = rules.Any(r => !r.Ends && r.Frequency is not ("MINUTELY" or "SECONDLY")), endAdded = false;
        bool IsFar(DateTime t) => t > Limit(start, FarYears * 3 / 4);
        bool Out(DateTime t) => excluded.Contains(t) || excludedDays.Contains(t.Date);
        SortedSet<DateTime> Dates(DateTime limit, out HashSet<DateTime> fromRules)
        {
            fromRules = new HashSet<DateTime>();
            foreach (RecurrenceRule r in rules) foreach (DateTime t in r.Dates(start, r.Ends ? Limit(start, 1000) : limit, zone, allDay).Take(MaxDates)) fromRules.Add(t);
            every ??= new HashSet<DateTime>(fromRules.Append(start).Concat(added.Where(a => a.AllDay == allDay).Select(a => a.Time)));     // the first look goes past every date that is taken out
            fromRules.RemoveWhere(Out);
            var all = new SortedSet<DateTime>(fromRules);
            all.UnionWith(added.Where(a => a.AllDay == allDay).Select(a => a.Time).Append(start).Where(t => !Out(t)));
            return all;
        }

        // An endless rule is compared for some years. That is enough for a pattern that fits, because leap years come round in them.
        int years = 9 + rules.Select(r => r.Frequency == "YEARLY" ? 5 * r.Interval : r.Frequency == "MONTHLY" ? r.Interval : 1).DefaultIfEmpty(0).Max();
        DateTime until = Limit(excluded.Concat(excludedDays).Concat(added.Select(a => a.Time)).Where(d => d.Year < 4000).Append(start).Max(), Math.Min(years, 400));   // counted from the last date that is taken out or added
        SortedSet<DateTime> near = Dates(until, out HashSet<DateTime> nearRules);
        bool cutShort = false;
        if (endless && nearRules.Count(d => d > start) < 2 && until < Limit(start, FarYears)) near = Dates(until = Limit(start, FarYears), out nearRules);   // 29 February on a Monday
        SortedSet<DateTime>? far = null, always = null; HashSet<DateTime> farRules = nearRules;

        var pieces = new List<RecurrencePiece>();
        foreach (var other in added.Where(a => a.AllDay != allDay && !Out(a.Time)).Distinct()) pieces.Add(new(null, other.Time, Array.Empty<DateTime>(), other.AllDay));
        foreach (TimeSpan time in near.Select(t => t.TimeOfDay).Distinct().ToArray())
        {
            var shown = near.Where(t => t.TimeOfDay == time).Select(t => t.Date).ToHashSet();
            var left = new SortedSet<DateTime>(shown);
            foreach (RecurrenceSpec pattern in rules.SelectMany(r => Patterns(r, start))) Take(pattern, false);

            // What no pattern covers: the first date, extra dates, or a rule that Outlook does not have.
            HashSet<DateTime> FromRules() => (far is null ? nearRules : farRules).Where(t => t.TimeOfDay == time).Select(t => t.Date).ToHashSet();
            var alone = new List<DateTime>();
            if (endless ? left.Any(FromRules().Contains) : left.Count > MaxSingles)
            {
                if (endless)
                {
                    far = Dates(Limit(start, FarYears), out farRules);
                    var taken = shown.Except(left).ToArray();
                    shown = far.Where(t => t.TimeOfDay == time).Select(t => t.Date).ToHashSet();
                    left = new SortedSet<DateTime>(shown.Except(taken));
                    foreach (RecurrencePiece p in pieces.Where(p => p.Spec is not null && p.Start.TimeOfDay == time)) left.ExceptWith(OutlookDates(p.Spec!, p.Start.Date, p.Spec!.LastDay ?? Limit(start, FarYears)).Except(p.Deleted));
                }
                alone.AddRange(left.Except(FromRules()));
                if (alone.Count <= MaxSingles) left.ExceptWith(alone); else alone.Clear();
                // Every day of some months: a series for each day of the year goes on for ever. With more days than rounds, one for each year.
                bool runs = endless && left.Select(d => (d.Month, d.Day)).Distinct().Take(MaxRounds).Count() == MaxRounds;
                for (int round = 0; round < MaxRounds && left.Count > (endless ? 0 : MaxSingles); round++)
                    if (Wider(left, rules).OrderBy(s => runs && s.Frequency == RecurrenceFrequency.Weekly ? -9 : Waste(s)).FirstOrDefault() is not { } best || !Take(best, true)) { endAdded |= endless && (left.Count == 1 || IsFar(left.Min)); alone.Add(left.Min); left.Remove(left.Min); }
                if (endless && left.Count > 0) { endAdded = true; cutShort |= left.Min < start.AddYears(NearYears); left.Clear(); }
                far = null;
            }
            pieces.AddRange(left.Concat(alone).Select(d => new RecurrencePiece(null, d + time, Array.Empty<DateTime>(), allDay)));

            // A pattern that was made from the dates can be right for them and wrong later on.
            bool GoesOn(RecurrenceSpec s, DateTime first, List<DateTime> never)
            {
                always ??= Dates(Limit(start, 2 * FarYears), out _);
                return OutlookDates(s, first, Limit(start, 2 * FarYears)).All(d => always.Contains(d + time) || Out(d + time) || never.Contains(d));
            }

            // How many dates a pattern shows too much for each right one, in the first years. One series for all dates is worth some.
            double Waste(RecurrenceSpec s)
            {
                var some = OutlookDates(s, First(s, left)!.Value, Limit(left.Min, 9)).ToList(); int right = some.Count(left.Contains);
                return right < 2 ? 1e6 : (some.Count - right) / (double)right - (right == left.Count(d => d <= Limit(left.Min, 9)) ? 4 : 0);
            }

            bool Take(RecurrenceSpec pattern, bool wide)
            {
                // The first date gives the series its time. On a day whose clock skips that, it is an item of its own.
                List<DateTime> skipped = allDay ? new() : left.Where(d => Fits(pattern, d)).TakeWhile(d => zone.IsInvalidTime(d + time)).ToList();
                if (First(pattern, skipped.Count == 0 ? left : new(left.Except(skipped))) is not { } first) return false;
                DateTime last = endless && !wide ? until.Date : left.Max;
                var hits = new List<DateTime>(); var deleted = new List<DateTime>(); int inside = 0, showing = 0; bool cut = false;
                foreach (DateTime d in OutlookDates(pattern, first, last))
                {
                    if (left.Contains(d)) { hits.Add(d); inside = deleted.Count; showing = hits.Count + inside; }
                    else if (deleted.Count >= MaxDeleted || deleted.Count - inside >= MaxGap) { cut = true; break; }
                    else deleted.Add(d);
                }
                if (hits.Count < 2) return false;
                // 29 February of every fourth year: in 2100 and some later years Outlook shows the 28th. Those dates are taken out.
                List<DateTime> never = endless && pattern is { DayOfMonth: 29, Month: 2 } ? OutlookDates(pattern, first, new DateTime(4000, 12, 31)).Where(d => d > last && d.Day != 29).Take(100).ToList() : [];
                bool noEnd = endless && !cut && never.Count < 100 && deleted.All(d => Out(d + time)) && (!wide || GoesOn(pattern, first, never));
                if (!noEnd)
                {
                    if (endless && !wide) return false;   // the wider search looks further ahead
                    deleted.RemoveRange(inside, deleted.Count - inside);
                    endAdded |= endless && (!cut || IsFar(hits[^1]));   // after an earlier cut another piece goes on
                }
                if (noEnd) deleted.AddRange(never);
                left.ExceptWith(hits); left.ExceptWith(skipped);
                pieces.AddRange(skipped.Select(d => new RecurrencePiece(null, d + time, Array.Empty<DateTime>(), allDay)));
                pattern.LastDay = noEnd ? null : cut ? hits[^1] : LastDay(pattern, first, hits[^1]);
                pattern.EndKind = noEnd ? RecurrenceEndKind.NoEnd : rules.Count == 1 && rules[0].Count > 0 ? RecurrenceEndKind.Count : RecurrenceEndKind.Until;
                pattern.Count = noEnd ? null : showing;
                pattern.FirstStartLocal = first + time;
                pieces.Add(new(pattern, first + time, deleted, allDay));
                return true;
            }
        }
        // Thunderbird takes a time out of whole days no more than Outlook does.
        HashSet<DateTime> days = every!.Select(t => t.Date).ToHashSet();
        var idle = takenOut.Where(t => t.Day && !allDay ? !days.Contains(t.Time) : t.Day != allDay || !every!.Contains(t.Time)).Select(t => t.Line).ToHashSet();
        return new(pieces.OrderBy(p => p.Start).ToList(), excluded, endAdded, unread) { ExcludedDays = excludedDays, CutShort = cutShort, Idle = idle };

        // Keeps the end date of the source when Outlook shows the same dates with it.
        DateTime LastDay(RecurrenceSpec pattern, DateTime first, DateTime last)
        {
            if (rules.Count != 1 || rules[0].Until is not { } stop) return last;
            DateTime day = (rules[0].UntilIsUtc && !allDay ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(stop, DateTimeKind.Utc), zone) : stop).Date;
            return day > last && day.Year < 4500 && OutlookDates(pattern, first, day).Last() == last ? day : last;
        }
    }

    private static DateTime Limit(DateTime start, int years) => start.Year + years >= 4000 ? new DateTime(Math.Max(4000, start.Year), 12, 31) : start.AddYears(years);

    /// <summary>
    /// The clock time of a moment in a series that begins at <paramref name="start"/>. A date on which the clock skips the
    /// time of the series is shown later, but it is still the date of the rule: 02:30 and not 03:30.
    /// </summary>
    internal static DateTime ClockOf(DateTime utc, DateTime start, TimeZoneInfo zone)
    {
        DateTime clock = DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(utc, zone), DateTimeKind.Unspecified), ruled = clock.Date + start.TimeOfDay;
        // Outlook has the hour after it, and Thunderbird the one before.
        return zone.IsInvalidTime(ruled) && (CalendarEventMapper.LocalToUtc(ruled, zone) == utc || ruled - zone.GetUtcOffset(ruled.AddHours(15)) == utc) ? ruled : clock;
    }

    /// <summary>The lines that the items do not say whole: a rule without a counterpart, the end of a period, or a parameter of its own.</summary>
    internal static IEnumerable<string> NotShown(IEnumerable<string> lines, RecurrencePlan plan) => lines.Select(l => IcalParseSupport.UnfoldIcalLines(l).Trim()).Where((l, at) =>
        plan.Idle.Contains(at) || plan.Unread || plan.CutShort || plan.EndAdded || IcalLine.Parse(l) is not { Name: "RRULE" or "RDATE" or "EXDATE" } line
        || line.Parameters.Any(p => p.Key is not ("TZID" or "VALUE")) || line.Name == "RDATE" && line.Value.Contains('/'));

    private static bool Read(string line, DateTime start, TimeZoneInfo zone, Action<DateTime, bool> found)
    {
        ParsedDateList list = ICalTextParser.ParseDateListLine(line); bool ok = true;
        foreach (string value in list.Values)
        {
            string v = value.Split('/')[0];   // a period: Thunderbird keeps its start
            if (CalendarEventMapper.ToInstanceId(v, list.TzId, v.Trim().Length == 8, zone) is not { } id) { ok = false; continue; }
            bool own = id.IsDateOnly || (list.TzId is null && !v.Trim().EndsWith("Z", StringComparison.OrdinalIgnoreCase));
            found(own ? id.OriginalStartLocal : ClockOf(id.OriginalStartUtc, start, zone), id.IsDateOnly);
        }
        return ok;
    }

    // ---- The patterns of Outlook ----

    private static DateTime? First(RecurrenceSpec s, SortedSet<DateTime> dates) { foreach (DateTime d in dates) if (Fits(s, d)) return d; return null; }

    private static bool Fits(RecurrenceSpec s, DateTime d) => s.Frequency switch
    {
        RecurrenceFrequency.Daily => true,
        RecurrenceFrequency.Weekly => s.DaysOfWeek.Contains(d.DayOfWeek),
        _ => (s.Month is null || s.Month == d.Month) && InMonth(s, d) == d,
    };

    /// <summary>The day of a monthly or yearly pattern in the month of <paramref name="m"/>. A day that the month does not have becomes its last.</summary>
    private static DateTime InMonth(RecurrenceSpec s, DateTime m)
    {
        DateTime first = RecurrenceRule.FirstOf(m); int length = DateTime.DaysInMonth(m.Year, m.Month);
        if (s.NthOccurrence is not { } nth) return first.AddDays(Math.Min(s.DayOfMonth!.Value, length) - 1);
        var days = Enumerable.Range(0, length).Select(i => first.AddDays(i)).Where(d => s.DaysOfWeek.Contains(d.DayOfWeek));
        return nth < 0 ? days.Last() : days.ElementAt(nth - 1);
    }

    /// <summary>The dates that Outlook shows for a pattern that starts on <paramref name="first"/>.</summary>
    internal static IEnumerable<DateTime> OutlookDates(RecurrenceSpec s, DateTime first, DateTime last)
    {
        switch (s.Frequency)
        {
            case RecurrenceFrequency.Daily:
                for (DateTime d = first; d <= last; d = d.AddDays(s.Interval)) yield return d;
                break;
            case RecurrenceFrequency.Weekly:
                for (DateTime w = RecurrenceRule.WeekOf(first, s.WeekStart); w <= last; w = w.AddDays(7.0 * s.Interval))
                    for (int i = 0; i < 7; i++) if (w.AddDays(i) is var d && d >= first && d <= last && s.DaysOfWeek.Contains(d.DayOfWeek)) yield return d;
                break;
            default:
                bool yearly = s.Frequency is RecurrenceFrequency.Yearly or RecurrenceFrequency.YearlyNth;
                for (DateTime m = RecurrenceRule.FirstOf(first); m <= last; m = m.AddMonths(yearly ? 12 * s.Interval : s.Interval))
                    if (InMonth(s, m) is var d && d >= first && d <= last) yield return d;
                break;
        }
    }

    /// <summary>The patterns that a rule asks for. Each is compared with the real dates before it is used.</summary>
    private static IEnumerable<RecurrenceSpec> Patterns(RecurrenceRule r, DateTime start)
    {
        DayOfWeek[] days = r.ByDay.Select(b => b.Day).Distinct().ToArray();
        bool plain = r.ByDay.All(b => b.Nth == 0);
        // Months that are the same way apart, also from one year to the next, are one series.
        int[] months = r.Months.Distinct().Order().ToArray();
        int apart = months.Length > 1 && 12 % months.Length == 0 && months.Select((m, i) => m - months[0] == i * (12 / months.Length)).All(same => same) ? 12 / months.Length : 0;
        bool Has(DayOfWeek day, int nth) => r.ByDay.Any(b => b.Day == day && b.Nth == nth);
        RecurrenceSpec Weekly(int interval, DayOfWeek[]? of = null) => new() { Frequency = RecurrenceFrequency.Weekly, Interval = interval, DaysOfWeek = of ?? (days.Length > 0 ? days : new[] { start.DayOfWeek }), WeekStart = interval > 1 ? r.WeekStart : DayOfWeek.Sunday };
        switch (r.Frequency)
        {
            case "HOURLY": yield return new() { Frequency = RecurrenceFrequency.Daily, Interval = Math.Max(1, r.Interval / Gcd(r.Interval, 24)) }; break;
            case "DAILY":
                if (days.Length == 0 && r.MonthDays.Count > 0 && r.Interval == 1)
                {
                    if (apart > 0) foreach (RecurrenceSpec s in InMonths(null, apart)) yield return s;
                    foreach (int? m in r.Months.Count > 0 ? r.Months.Select(m => (int?)m) : new int?[] { null }) foreach (RecurrenceSpec s in InMonths(m, 1)) yield return s;
                }
                else if (days.Length == 0) yield return new() { Frequency = RecurrenceFrequency.Daily, Interval = r.Interval };
                else if (r.Interval == 1) yield return Weekly(1);
                break;
            case "WEEKLY":
                if (r.Positions.Count > 0)   // of the days of the week, only these
                {
                    DayOfWeek[] week = days.OrderBy(d => ((int)d - (int)r.WeekStart + 7) % 7).ToArray();
                    days = r.Positions.Select(p => p > 0 ? p - 1 : week.Length + p).Where(i => i >= 0 && i < week.Length).Distinct().Select(i => week[i]).ToArray();
                    if (days.Length == 0) break;
                }
                yield return Weekly(r.Interval); break;
            case "MONTHLY":
                if (plain && days.Length > 0 && r.Positions.Count == 0 && r.MonthDays.Count == 0) { if (r.Interval == 1 && r.Months.Count == 0) yield return Weekly(1); }
                else if (r.Months.Count == 0)
                {
                    // The first to the fifth Monday are all Mondays. The last one is the fourth or the fifth.
                    if (r.Interval == 1 && r.Positions.Count == 0 && r.MonthDays.Count == 0)
                        foreach (DayOfWeek[] all in new[] { days.Where(d => Enumerable.Range(1, 4).All(n => Has(d, n)) && (Has(d, 5) || Has(d, -1))).ToArray() }.Where(d => d.Length > 0)) yield return Weekly(1, all);
                    foreach (RecurrenceSpec s in InMonths(null, r.Interval)) yield return s;
                }
                else if (r.Interval == 1 && apart > 0) foreach (RecurrenceSpec s in InMonths(null, apart).Concat(r.Months.SelectMany(m => InMonths(m, 1)))) yield return s;
                else if (r.Interval == 1) foreach (int m in r.Months) foreach (RecurrenceSpec s in InMonths(m, 1)) yield return s;
                break;
            case "YEARLY":
                if (r.YearDays.Count > 0) break;
                if (r.Months.Count == 0 && r.MonthDays.Count == 0 && days.Length > 0) { if (r.Interval == 1 && r.Positions.Count == 0) yield return Weekly(1); break; }
                if (apart > 0 && r.Interval == 1) foreach (RecurrenceSpec s in InMonths(null, apart)) yield return s;
                if (days.Length == 0 && r.MonthDays.Count == 0)
                {
                    foreach (int m in r.Months.Count > 0 ? r.Months : new List<int> { start.Month })
                        if (start.Day <= DateTime.DaysInMonth(2028, m)) yield return On(m, start.Day);
                        else yield return On(m + 1, 1);
                    if (start.Day == 29 && (r.Months.Count == 0 ? start.Month == 2 : r.Months.Contains(2)))   // 1 March in the other years
                        for (int i = 1; i < 4; i++) yield return new() { Frequency = RecurrenceFrequency.Yearly, Interval = Lcm(r.Interval), Month = 3, DayOfMonth = 1 };
                    break;
                }
                foreach (int m in r.Months.Count > 0 ? r.Months : new List<int> { start.Month }) foreach (RecurrenceSpec s in InMonths(m, r.Interval)) yield return s;
                break;
        }

        RecurrenceSpec On(int month, int day) => new() { Frequency = RecurrenceFrequency.Yearly, Interval = month == 2 && day == 29 ? Lcm(r.Interval) : r.Interval, Month = month, DayOfMonth = day };
        IEnumerable<RecurrenceSpec> InMonths(int? month, int interval)
        {
            RecurrenceSpec Nth(DayOfWeek[] of, int nth) => new() { Frequency = month is null ? RecurrenceFrequency.MonthlyNth : RecurrenceFrequency.YearlyNth, Interval = interval, Month = month, DaysOfWeek = of, NthOccurrence = nth };
            if (days.Length > 0)
            {
                if (r.MonthDays.Count > 0) yield break;
                if (plain) foreach (int p in r.Positions) { if (p is >= 1 and <= 4 or -1 && IsGroup(days)) yield return Nth(days, p); }
                else if (r.Positions.Count == 0) foreach (var (day, nth) in r.ByDay) if (nth is >= 1 and <= 4 or -1) yield return Nth(new[] { day }, nth);
                yield break;
            }
            foreach (int d in r.MonthDays.Count > 0 ? r.MonthDays : new List<int> { start.Day })
            {
                if (d < -1) continue;
                if (month is null) yield return new() { Frequency = RecurrenceFrequency.Monthly, Interval = interval, DayOfMonth = d == -1 ? 31 : d };
                else if (d == -1) yield return new() { Frequency = RecurrenceFrequency.Yearly, Interval = interval, Month = month, DayOfMonth = DateTime.DaysInMonth(2028, month.Value) };
                else if (d <= DateTime.DaysInMonth(2028, month.Value)) yield return On(month.Value, d);
            }
        }
    }

    // Outlook knows a day, weekday, weekend day and any day here. With other groups it shows other dates.
    private static bool IsGroup(DayOfWeek[] days)
    {
        int weekend = days.Count(d => d is DayOfWeek.Saturday or DayOfWeek.Sunday);
        return days.Length == 1 || (days.Length == 2 && weekend == 2) || (days.Length == 5 && weekend == 0) || days.Length == 7;
    }

    /// <summary>Patterns that show all these dates and more. The rest is taken out.</summary>
    private static IEnumerable<RecurrenceSpec> Wider(SortedSet<DateTime> dates, List<RecurrenceRule> rules)
    {
        if (dates.Count == 0) yield break;
        DateTime first = dates.Min; DayOfWeek week = rules.Count > 0 ? rules[0].WeekStart : DayOfWeek.Monday;
        int months = 0, weeks = 0;
        foreach (DateTime d in dates)
        {
            months = Gcd(months, (d.Year - first.Year) * 12 + d.Month - first.Month);
            weeks = Gcd(weeks, (int)(RecurrenceRule.WeekOf(d, week) - RecurrenceRule.WeekOf(first, week)).TotalDays / 7);
        }
        months = Math.Max(1, months); weeks = Math.Max(1, weeks);
        int day = dates.Max(d => d.Day), nth = (first.Day - 1) / 7 + 1;
        var one = new[] { first.DayOfWeek };
        if (dates.All(d => d.Day == Math.Min(day, DateTime.DaysInMonth(d.Year, d.Month)))) yield return new() { Frequency = RecurrenceFrequency.Monthly, Interval = months, DayOfMonth = day };
        if (dates.All(d => d.DayOfWeek == first.DayOfWeek && d.AddDays(7).Month != d.Month)) yield return new() { Frequency = RecurrenceFrequency.MonthlyNth, Interval = months, DaysOfWeek = one, NthOccurrence = -1 };
        if (nth <= 4 && dates.All(d => d.DayOfWeek == first.DayOfWeek && (d.Day - 1) / 7 + 1 == nth)) yield return new() { Frequency = RecurrenceFrequency.MonthlyNth, Interval = months, DaysOfWeek = one, NthOccurrence = nth };
        int years = months % 12 == 0 ? months / 12 : 1;
        yield return new() { Frequency = RecurrenceFrequency.Yearly, Interval = years, Month = first.Month, DayOfMonth = first.Day };
        if (nth <= 4) yield return new() { Frequency = RecurrenceFrequency.YearlyNth, Interval = years, Month = first.Month, DaysOfWeek = one, NthOccurrence = nth };
        yield return new() { Frequency = RecurrenceFrequency.Weekly, Interval = weeks, WeekStart = weeks > 1 ? week : DayOfWeek.Sunday, DaysOfWeek = dates.Select(d => d.DayOfWeek).Distinct().OrderBy(d => d).ToArray() };
    }

    private static int Gcd(int a, int b) { while (b != 0) (a, b) = (b, a % b); return Math.Abs(a); }
    private static int Lcm(int interval) => interval * 4 / Gcd(interval, 4);
}
