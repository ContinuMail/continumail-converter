// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Mail2Pst.Core.Calendar;

/// <summary>
/// One RRULE and the dates that Thunderbird shows for it. Where Thunderbird differs from RFC 5545 this follows
/// Thunderbird 162, because its dates are what the user has. The tests hold its own answers for many rules.
/// </summary>
internal sealed class RecurrenceRule
{
    public string Frequency = "";
    public int Interval = 1, Count;
    public DateTime? Until;
    public bool UntilIsUtc, HasWeekNumbers;
    public DayOfWeek WeekStart = DayOfWeek.Monday;
    public List<(DayOfWeek Day, int Nth)> ByDay = new();
    public List<int> Months = new(), MonthDays = new(), YearDays = new(), Positions = new(), Hours = new(), Minutes = new(), Seconds = new();

    private static readonly string[] Days = { "SU", "MO", "TU", "WE", "TH", "FR", "SA" };

    /// <summary>Reads the text after <c>RRULE:</c>. Null when it is not a rule that Thunderbird can read.</summary>
    public static RecurrenceRule? Parse(string body)
    {
        var rule = new RecurrenceRule();
        foreach (string part in body.Trim().Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq < 0) return null;
            string value = part[(eq + 1)..].Trim().ToUpperInvariant();
            bool ok = true;
            switch (part[..eq].Trim().ToUpperInvariant())
            {
                case "FREQ": rule.Frequency = value; break;
                case "INTERVAL": ok = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out rule.Interval); if (rule.Interval < 1) rule.Interval = 1; break;
                case "COUNT": ok = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out rule.Count); break;
                case "UNTIL":
                    rule.UntilIsUtc = value.EndsWith('Z');
                    ok = DateTime.TryParseExact(value.TrimEnd('Z'), new[] { "yyyyMMdd", "yyyyMMdd'T'HHmmss" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime until);
                    rule.Until = until; break;
                case "WKST": ok = Array.IndexOf(Days, value) is >= 0 and var w && (rule.WeekStart = (DayOfWeek)w) == rule.WeekStart; break;
                case "BYDAY":
                    foreach (string d in value.Split(','))
                    {
                        string t = d.Trim(); int day = t.Length < 2 ? -1 : Array.IndexOf(Days, t[^2..]), nth = 0;
                        if (day < 0 || (t.Length > 2 && !int.TryParse(t[..^2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out nth))) return null;
                        rule.ByDay.Add(((DayOfWeek)day, nth));
                    }
                    break;
                case "BYMONTH": ok = Numbers(value, rule.Months, 1, 12); break;
                case "BYWEEKNO": rule.HasWeekNumbers = true; break;
                case "BYMONTHDAY": ok = Numbers(value, rule.MonthDays, -31, 31); break;
                case "BYYEARDAY": ok = Numbers(value, rule.YearDays, -366, 366); break;
                case "BYSETPOS": ok = Numbers(value, rule.Positions, -366, 366); break;
                case "BYHOUR": ok = Numbers(value, rule.Hours, 0, 23); break;
                case "BYMINUTE": ok = Numbers(value, rule.Minutes, 0, 59); break;
                case "BYSECOND": ok = Numbers(value, rule.Seconds, 0, 59); break;
            }
            if (!ok) return null;
        }
        rule.Interval = Math.Min(rule.Interval, rule.Frequency switch { "DAILY" => 700_000, "WEEKLY" => 100_000, "MONTHLY" => 24_000, "YEARLY" => 2_000, _ => 17_000_000 });   // never a second date
        return rule.Frequency is "DAILY" or "WEEKLY" or "MONTHLY" or "YEARLY" or "HOURLY" or "MINUTELY" or "SECONDLY" ? rule : null;
    }

    private static bool Numbers(string value, List<int> to, int min, int max)
    {
        foreach (string s in value.Split(','))
        {
            if (!int.TryParse(s.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n) || n < min || n > max) return false;
            if (!to.Contains(n)) to.Add(n);
        }
        return true;
    }

    /// <summary>Some programs write a day in the year 9999 for a rule without an end.</summary>
    public bool Ends => Count > 0 || Until is { Year: < 4000 };

    /// <summary>The dates from <paramref name="start"/> up to <paramref name="limit"/>, in the clock time of the appointment.</summary>
    public IEnumerable<DateTime> Dates(DateTime start, DateTime limit, TimeZoneInfo zone, bool allDay)
    {
        int n = 0;
        foreach (DateTime t in All(start, limit))
        {
            if (t < start) continue;
            if (t > limit || IsPast(t, zone, allDay) || (Count > 0 && n++ >= Count)) yield break;
            yield return t;
        }
    }

    private bool IsPast(DateTime t, TimeZoneInfo zone, bool allDay) =>
        Until is { } until && (UntilIsUtc && !allDay ? CalendarEventMapper.LocalToUtc(t, zone) > until : t > until);

    private IEnumerable<DateTime> All(DateTime start, DateTime limit)
    {
        if (Frequency is "MINUTELY" or "SECONDLY") { yield return start; yield break; }   // Thunderbird shows only the first
        if (Frequency == "HOURLY")
        {
            (DateTime Date, bool Fits) day = (start.Date, InDay(start.Date));      // once for all hours of a day
            for (DateTime t = start; t <= limit; t = t.AddHours(Interval))
            {
                if (t.Date != day.Date) day = (t.Date, InDay(t.Date));
                if (day.Fits) yield return t;
            }
            yield break;
        }
        var times = (from h in Or(Hours, start.Hour) from m in Or(Minutes, start.Minute) from s in Or(Seconds, start.Second) orderby h, m, s select new TimeSpan(h, m, s)).ToArray();
        foreach (List<DateTime> set in Sets(start, limit.Date))
        {
            IEnumerable<DateTime> days = set.Distinct().OrderBy(d => d);
            if (Positions.Count > 0)
            {
                DateTime[] all = days.ToArray();
                days = Positions.Select(p => p > 0 ? p - 1 : all.Length + p).Where(i => i >= 0 && i < all.Length).Distinct().OrderBy(i => i).Select(i => all[i]);
            }
            foreach (DateTime d in days) foreach (TimeSpan time in times) yield return d + time;
        }
    }

    private static IEnumerable<int> Or(List<int> list, int value) => list.Count > 0 ? list : new List<int> { value };

    private bool InDay(DateTime d) =>
        (Months.Count == 0 || Months.Contains(d.Month)) && (ByDay.Count == 0 || ByDay.Any(b => b.Day == d.DayOfWeek))
        && (MonthDays.Count == 0 || MonthDays.Contains(d.Day) || MonthDays.Contains(d.Day - DateTime.DaysInMonth(d.Year, d.Month) - 1));

    private IEnumerable<List<DateTime>> Sets(DateTime start, DateTime limit)
    {
        switch (Frequency)
        {
            case "DAILY":
                for (DateTime d = start.Date; d <= limit; d = d.AddDays(Interval)) if (InDay(d)) yield return new() { d };
                break;
            case "WEEKLY":
                DayOfWeek[] days = ByDay.Count > 0 ? ByDay.Select(b => b.Day).ToArray() : new[] { start.DayOfWeek };
                for (DateTime w = WeekOf(start, WeekStart); w <= limit; w = w.AddDays(7.0 * Interval))
                    yield return days.Select(d => w.AddDays(((int)d - (int)WeekStart + 7) % 7)).Where(InDay).ToList();
                break;
            case "MONTHLY":
                for (DateTime m = FirstOf(start); m <= limit; m = m.AddMonths(Interval))
                    if (Months.Count == 0 || Months.Contains(m.Month)) yield return InMonth(m, start.Day);
                break;
            case "YEARLY":
                for (DateTime y = new(start.Year, 1, 1); y <= limit; y = y.AddYears(Interval)) yield return InYear(y, start);
                break;
        }
    }

    private List<DateTime> InYear(DateTime y, DateTime start)
    {
        int length = DateTime.IsLeapYear(y.Year) ? 366 : 365;
        if (YearDays.Count > 0) return YearDays.Select(d => d > 0 ? d : length + d + 1).Where(d => d >= 1 && d <= length).Select(d => y.AddDays(d - 1)).ToList();
        if (Months.Count == 0 && MonthDays.Count == 0 && ByDay.Count > 0)   // Thunderbird leaves out the number in 20MO and also BYWEEKNO
            return Enumerable.Range(0, length).Select(d => y.AddDays(d)).Where(d => ByDay.Any(b => b.Day == d.DayOfWeek)).ToList();
        var months = Or(Months, start.Month).Select(m => new DateTime(y.Year, m, 1));
        return ByDay.Count == 0 && MonthDays.Count == 0 ? months.Select(m => m.AddDays(start.Day - 1)).ToList()   // 29 February becomes 1 March
            : months.SelectMany(m => InMonth(m, start.Day)).ToList();
    }

    private List<DateTime> InMonth(DateTime month, int startDay)
    {
        int length = DateTime.DaysInMonth(month.Year, month.Month);
        IEnumerable<int> days = MonthDays.Count > 0 ? MonthDays.Select(d => d > 0 ? d : length + d + 1).Where(d => d >= 1 && d <= length)
            : ByDay.Count > 0 ? Enumerable.Range(1, length) : new[] { startDay }.Where(d => d <= length);
        return days.Select(d => month.AddDays(d - 1)).Where(d => ByDay.Count == 0 || ByDay.Any(b => b.Day == d.DayOfWeek
            && (b.Nth == 0 || (b.Nth > 0 ? (d.Day - 1) / 7 + 1 == b.Nth : (length - d.Day) / 7 + 1 == -b.Nth)))).ToList();
    }

    internal static DateTime FirstOf(DateTime d) => new(d.Year, d.Month, 1);
    internal static DateTime WeekOf(DateTime d, DayOfWeek first) => d.Date.AddDays(-(((int)d.DayOfWeek - (int)first + 7) % 7));
}
