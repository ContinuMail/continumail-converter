// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;
using Xunit;

namespace Mail2Pst.Core.Tests.Calendar;

/// <summary>
/// thunderbird-rules.json holds what Thunderbird 162 shows for each rule from 2026 to 2041, at most 60 dates. Asked in
/// a fresh profile through its own calendar code.
/// </summary>
public class RecurrencePlannerTests(Xunit.Abstractions.ITestOutputHelper testOutput)
{
    public sealed record Case(string name, string start, string[] lines, string[] dates);
    private static readonly TimeZoneInfo Copenhagen = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");
    private static readonly Dictionary<string, Case> Cases = Read();
    private static Dictionary<string, Case> Read()
    {
        using var s = typeof(RecurrencePlannerTests).Assembly.GetManifestResourceStream("thunderbird-rules.json")!;
        return JsonSerializer.Deserialize<Case[]>(s)!.ToDictionary(c => c.name);
    }
    public static IEnumerable<object[]> Names => Cases.Keys.Select(k => new object[] { k });

    private static DateTime Time(string s)
    {
        DateTime t = DateTime.ParseExact(s.TrimEnd('Z'), new[] { "yyyyMMdd", "yyyyMMdd'T'HHmmss" }, CultureInfo.InvariantCulture);
        return s.EndsWith('Z') ? DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(t, DateTimeKind.Utc), Copenhagen), DateTimeKind.Unspecified) : t;
    }
    private static RecurrencePlan Plan(string name) => RecurrencePlanner.Plan(Cases[name].lines, Time(Cases[name].start), Copenhagen, Cases[name].start.Length == 8)!;

    private static List<DateTime> Shown(RecurrencePlan plan, DateTime to) => plan.Pieces.SelectMany(p => p.Spec is null ? new[] { p.Start }
        : RecurrencePlanner.OutlookDates(p.Spec, p.Start.Date, p.Spec.LastDay is { } l && l < to ? l : to).Except(p.Deleted).Select(d => d + p.Start.TimeOfDay)).OrderBy(d => d).ToList();

    [Theory, MemberData(nameof(Names))]
    public void Outlook_shows_the_dates_that_Thunderbird_shows(string name)
    {
        string[] dates = Cases[name].dates;
        DateTime to = dates.Length == 60 ? Time(dates[^1]) : new DateTime(2040, 12, 31);

        List<DateTime> shown = Shown(Plan(name), to).Where(d => d <= (dates.Length == 60 ? to : DateTime.MaxValue)).ToList();

        Assert.Equal(dates.Select(Time).OrderBy(d => d), shown);
    }

    [Theory]
    [InlineData("FREQ=DAILY;BYMONTH=5,7", 62)]              // a series for each day of the year
    [InlineData("FREQ=DAILY;BYMONTH=10,11", 62)]
    [InlineData("FREQ=DAILY;BYMONTH=5,6,7,8,9", 80)]        // a series for each year
    [InlineData("FREQ=DAILY;INTERVAL=2;BYMONTH=8,4,11", 80)]
    public void Days_in_some_months_go_on_for_many_years(string rule, int items)
    {
        DateTime start = new(2024, 1, 2, 11, 30, 0);
        RecurrencePlan plan = RecurrencePlanner.Plan(new[] { "RRULE:" + rule }, start, Copenhagen, false)!;
        Assert.False(plan.CutShort);
        Assert.InRange(plan.Pieces.Count, 1, items + 1);
        Assert.Equal(RecurrenceRule.Parse(rule)!.Dates(start, start.AddYears(20), Copenhagen, false).Append(start).Distinct().OrderBy(d => d), Shown(plan, start.AddYears(20)));
    }

    [Theory]
    [InlineData("FREQ=MONTHLY;BYDAY=5MO;BYMONTH=2", 2024, 6, 22, 2044)]
    [InlineData("FREQ=YEARLY;INTERVAL=3;BYDAY=MO;BYMONTHDAY=29", 2026, 9, 8, 2053)]
    public void A_date_far_ahead_is_not_forgotten(string rule, int year, int month, int day, int next)
    {
        DateTime start = new(year, month, day, 9, 0, 0);
        DateTime wanted = RecurrenceRule.Parse(rule)!.Dates(start, start.AddYears(60), Copenhagen, false).First(d => d > start);
        Assert.Equal(next, wanted.Year);
        Assert.Contains(wanted, Shown(RecurrencePlanner.Plan(new[] { "RRULE:" + rule }, start, Copenhagen, false)!, start.AddYears(60)));
    }

    [Fact]
    public void A_series_with_a_long_break_still_has_no_end()
    {
        DateTime start = new(2026, 1, 1, 9, 0, 0);
        string gone = "EXDATE:" + string.Join(",", Enumerable.Range(30, 110).Select(i => TimeZoneInfo.ConvertTimeToUtc(start.AddDays(i), Copenhagen).ToString("yyyyMMdd'T'HHmmss'Z'")));
        RecurrencePlan plan = RecurrencePlanner.Plan(new[] { "RRULE:FREQ=DAILY", gone }, start, Copenhagen, false)!;
        Assert.Equal(2, plan.Pieces.Count);
        Assert.Equal(Mail2Pst.Core.Models.RecurrenceEndKind.NoEnd, plan.Pieces[1].Spec!.EndKind);
        Assert.False(plan.EndAdded);
    }

    [Fact]
    public void The_last_day_of_the_calendar_means_no_end()
    {
        RecurrencePlan plan = RecurrencePlanner.Plan(new[] { "RRULE:FREQ=DAILY;UNTIL=99991231T000000Z" }, new DateTime(2026, 1, 5, 9, 0, 0), Copenhagen, false)!;
        Assert.Equal(Mail2Pst.Core.Models.RecurrenceEndKind.NoEnd, Assert.Single(plan.Pieces).Spec!.EndKind);
    }

    [Fact]
    public void A_deleted_date_in_the_year_9999_does_no_harm()
    {
        DateTime start = new(2026, 1, 5, 9, 0, 0);
        RecurrencePlan plan = RecurrencePlanner.Plan(new[] { "RRULE:FREQ=YEARLY", "EXDATE:99991231T013000Z" }, start, Copenhagen, false)!;
        Assert.Equal(Enumerable.Range(0, 30).Select(y => start.AddYears(y)), Shown(plan, new DateTime(2055, 12, 31)));
    }

    /// <summary>Outlook has one pattern for these, so nobody gets several series that have to be moved one by one.</summary>
    [Theory]
    [InlineData("2027-01-15", "FREQ=YEARLY;BYMONTH=1,4,7,10")]                    // what Apple writes
    [InlineData("2027-01-15", "FREQ=YEARLY;BYMONTH=7,1,1")]
    [InlineData("2027-01-15", "FREQ=YEARLY;BYMONTH=1,2,3,4,5,6,7,8,9,10,11,12")]
    [InlineData("2027-01-15", "FREQ=YEARLY;BYMONTH=1,3,5,7,9,11;UNTIL=20361231T000000Z")]
    [InlineData("2027-01-31", "FREQ=YEARLY;BYMONTH=1,4,7,10;BYMONTHDAY=-1")]
    [InlineData("2027-01-15", "FREQ=MONTHLY;BYMONTH=1,4,7,10;BYMONTHDAY=15")]
    [InlineData("2027-01-15", "FREQ=DAILY;BYMONTH=1,4,7,10;BYMONTHDAY=15")]
    [InlineData("2027-01-04", "FREQ=YEARLY;BYMONTH=1,4,7,10;BYDAY=1MO")]
    [InlineData("2027-03-26", "FREQ=YEARLY;BYMONTH=3,6,9,12;BYDAY=-1FR")]
    [InlineData("2027-01-01", "FREQ=MONTHLY;BYMONTH=1,4,7,10;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=1")]
    [InlineData("2027-01-04", "FREQ=MONTHLY;BYDAY=1MO,2MO,3MO,4MO,5MO")]
    [InlineData("2027-01-04", "FREQ=MONTHLY;BYDAY=1MO,2MO,3MO,4MO,-1MO")]
    [InlineData("2027-01-04", "FREQ=MONTHLY;BYDAY=1MO,2MO,3MO,4MO,5MO,1TH,2TH,3TH,4TH,5TH")]
    public void One_series_where_Outlook_has_one(string day, string rule)
    {
        DateTime start = DateTime.Parse(day, CultureInfo.InvariantCulture).AddHours(9), to = start.AddYears(60);
        RecurrencePlan plan = RecurrencePlanner.Plan(["RRULE:" + rule], start, Copenhagen, false)!;
        Assert.Single(plan.Pieces);
        Assert.False(plan.EndAdded);
        Assert.Equal(RecurrenceRule.Parse(rule)!.Dates(start, to, Copenhagen, false).Append(start).Distinct().Order(), Shown(plan, to));
    }

    [Theory]
    [InlineData("2027-01-15", "FREQ=YEARLY;BYMONTH=1,3,7,10", 4)]            // not the same way apart
    [InlineData("2027-01-15", "FREQ=YEARLY;INTERVAL=2;BYMONTH=1,7", 2)]
    [InlineData("2027-01-04", "FREQ=MONTHLY;BYDAY=1MO,2MO,3MO,4MO", 4)]      // not in a fifth week
    public void Several_series_where_Outlook_has_no_single_one(string day, string rule, int series)
    {
        DateTime start = DateTime.Parse(day, CultureInfo.InvariantCulture).AddHours(9), to = start.AddYears(40);
        RecurrencePlan plan = RecurrencePlanner.Plan(["RRULE:" + rule], start, Copenhagen, false)!;
        Assert.Equal(series, plan.Pieces.Count);
        Assert.Equal(RecurrenceRule.Parse(rule)!.Dates(start, to, Copenhagen, false).Append(start).Distinct().Order(), Shown(plan, to));
    }

    /// <summary>Random rules: Outlook shows the same dates for 20 years, or the plan says that it does not.</summary>
    [Fact]
    public void Random_rules_show_the_same_dates()
    {
        var random = new Random(11); string[] names = { "MO", "TU", "WE", "TH", "FR", "SA", "SU" };
        string Some(int max, Func<string> one) => string.Join(",", Enumerable.Range(0, random.Next(1, max + 1)).Select(_ => one()).Distinct());
        for (int n = 0; n < 1500; n++)
        {
            string frequency = new[] { "DAILY", "DAILY", "WEEKLY", "MONTHLY", "YEARLY" }[random.Next(5)], rule = $"FREQ={frequency};INTERVAL={random.Next(1, 4)}";
            if (random.Next(3) == 0) rule += ";BYDAY=" + Some(3, () => (frequency is "MONTHLY" or "YEARLY" && random.Next(2) == 0 ? new[] { "1", "2", "-1", "5" }[random.Next(4)] : "") + names[random.Next(7)]);
            if (random.Next(2) == 0) rule += ";BYMONTH=" + Some(4, () => $"{random.Next(1, 13)}");
            if (frequency != "WEEKLY" && random.Next(4) == 0) rule += ";BYMONTHDAY=" + Some(3, () => $"{new[] { 1, 15, 28, 29, 30, 31, -1, -2 }[random.Next(8)]}");
            if (random.Next(3) == 0) rule += $";COUNT={random.Next(1, 60)}";
            DateTime start = new DateTime(2024, 1, 1).AddDays(random.Next(1500)).AddMinutes(30 * random.Next(48)), to = start.AddYears(20);
            RecurrencePlan plan = RecurrencePlanner.Plan(new[] { "RRULE:" + rule }, start, Copenhagen, false)!;
            if (plan.CutShort) continue;
            List<DateTime> wanted = RecurrenceRule.Parse(rule)!.Dates(start, to, Copenhagen, false).Append(start).Where(d => d <= to).Distinct().OrderBy(d => d).ToList(), shown = Shown(plan, to).Where(d => d <= to).ToList();
            Assert.True(wanted.SequenceEqual(shown), $"{start:s} {rule}: missing {string.Join(" ", wanted.Except(shown).Take(3))}, extra {string.Join(" ", shown.Except(wanted).Take(3))}");
        }
    }

    [Theory]
    [InlineData("daily", 1)]
    [InlineData("weekdays", 1)]
    [InlineData("weekly2mo", 1)]
    [InlineData("two", 2)]
    [InlineData("last", 2)]            // the first date does not fit the rule
    [InlineData("jan31", 1)]
    [InlineData("lastweekday", 2)]
    [InlineData("nth", 1)]
    [InlineData("yearlymonth", 1)]
    [InlineData("feb29", 4)]           // 1 March in the years without a 29 February
    [InlineData("exdate", 1)]
    [InlineData("rdate", 2)]
    [InlineData("day31", 1)]
    [InlineData("fifth", 2)]
    [InlineData("friday13", 2)]
    [InlineData("hourly", 4)]
    public void A_rule_needs_as_few_items_as_possible(string name, int items) => Assert.Equal(items, Plan(name).Pieces.Count);

    [Fact]
    public void Only_a_rule_that_Outlook_cannot_say_gets_an_end()
    {
        Assert.Equal(new[] { "day30", "day31", "election", "fifth", "friday13", "lastday5", "m2mo", "m31i2", "setnthneg", "settwo", "weekdays2", "weeklysummer", "yearday" }.OrderBy(n => n, StringComparer.Ordinal),
            Cases.Keys.Where(n => Plan(n).EndAdded).OrderBy(n => n, StringComparer.Ordinal));
        foreach (string n in Cases.Keys.Where(n => Plan(n).EndAdded)) Assert.True(Plan(n).Pieces.Max(p => p.Spec?.LastDay ?? p.Start) > new DateTime(2040, 1, 1), n);
    }

    [Fact]
    public void The_end_of_the_source_is_kept_when_the_dates_stay_the_same()
    {
        RecurrenceSpec spec = Assert.Single(Plan("weeklyuntil").Pieces).Spec!;
        Assert.Equal((RecurrenceEndKind.Until, new DateTime(2027, 8, 2), 9), (spec.EndKind, spec.LastDay!.Value, spec.Count!.Value));
        Assert.Equal(new DateTime(2027, 6, 4), Assert.Single(Plan("untilearly").Pieces).Spec!.LastDay);
    }

    [Fact]
    public void A_series_after_midnight_ends_on_its_own_day()
    {
        RecurrenceSpec spec = Assert.Single(Plan("nightcount").Pieces).Spec!;   // 22:30 UTC is the day before
        Assert.Equal((new DateTime(2027, 6, 5), 4), (spec.LastDay!.Value, spec.Count!.Value));
    }

    [Fact]
    public void A_date_taken_out_far_in_the_future_stays_out()
    {
        RecurrencePlan plan = RecurrencePlanner.Plan(new[] { "RRULE:FREQ=WEEKLY", "EXDATE;TZID=Europe/Copenhagen:20600601T100000" }, new DateTime(2027, 6, 1, 10, 0, 0), Copenhagen, false)!;
        Assert.Equal(new DateTime(2060, 6, 1), Assert.Single(Assert.Single(plan.Pieces).Deleted));
        Assert.False(plan.EndAdded);
    }

    [Fact]
    public void A_series_stays_small_enough_for_Outlook()
    {
        foreach (string n in Cases.Keys)
        {
            RecurrencePlan plan = Plan(n);
            Assert.All(plan.Pieces, p => Assert.InRange(p.Deleted.Count, 0, RecurrencePlanner.MaxDeleted));
            Assert.InRange(plan.Pieces.Count, 1, 41);
            testOutput.WriteLine($"{n}: {plan.Pieces.Count} items, {plan.Pieces.Sum(p => p.Deleted.Count)} dates out{(plan.EndAdded ? ", ends " + plan.Pieces.Max(p => p.Spec?.LastDay ?? p.Start).Year : "")}");
        }
    }

    /// <summary>Thunderbird 153 shows the dates of both rules, 162 only those of the first. Both keep both.</summary>
    [Fact]
    public void Two_rules_give_the_dates_of_both()
    {
        RecurrencePlan plan = RecurrencePlanner.Plan(new[] { "RRULE:FREQ=WEEKLY;BYDAY=TU;COUNT=3", "RRULE:FREQ=WEEKLY;BYDAY=FR;COUNT=2" }, new DateTime(2027, 6, 1, 10, 0, 0), Copenhagen, false)!;
        Assert.Equal(new[] { 1, 4, 8, 11, 15 }, Shown(plan, new DateTime(2028, 1, 1)).Select(d => d.Day));
        Assert.Equal(2, plan.Pieces.Count);
    }

    [Fact]
    public void An_event_without_rule_and_extra_date_has_no_plan() =>
        Assert.Null(RecurrencePlanner.Plan(new[] { "EXDATE:20270601T080000Z" }, new DateTime(2027, 6, 1), Copenhagen, false));

    /// <summary>A rule by the hour goes through every hour of many years. It once took 1.8 GB of memory for one appointment.</summary>
    [Fact]
    public void ARuleByTheHour_TakesLittleMemory()
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        var plan = RecurrencePlanner.Plan(new[] { "RRULE:FREQ=HOURLY;BYDAY=MO" }, new DateTime(2026, 1, 5, 9, 0, 0), TimeZoneInfo.Utc, false);
        long used = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(24, plan!.Pieces.Count);
        Assert.InRange(used, 0, 400_000_000);
    }
}

/// <summary>Runs after the other tests, on its own. Beside them the rule by the hour took 5.1 s on a Mac in place of 0.8 s.</summary>
[CollectionDefinition("Time of strange rules", DisableParallelization = true)]
public class TimeOfStrangeRules { }

[Collection("Time of strange rules")]
public class StrangeRuleTests
{
    private static readonly TimeZoneInfo Copenhagen = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");

    [Theory]
    [InlineData("RRULE:FREQ=DAILY;COUNT=2000000000")]
    [InlineData("RRULE:FREQ=HOURLY;UNTIL=99991231T000000Z")]
    [InlineData("RRULE:FREQ=YEARLY;INTERVAL=2000000000")]
    [InlineData("RRULE:FREQ=DAILY;INTERVAL=2000000000")]
    [InlineData("RRULE:FREQ=MONTHLY;BYMONTH=2;BYMONTHDAY=31")]
    [InlineData("RRULE:FREQ=MONTHLY;BYMONTH=2;BYMONTHDAY=31;COUNT=5")]
    [InlineData("RRULE:FREQ=DAILY;BYSETPOS=9")]
    [InlineData("RRULE:FREQ=WEEKLY;BYDAY=XX")]
    [InlineData("RRULE:")]
    [InlineData("RDATE:nonsense")]
    public void A_strange_rule_ends_quickly_and_keeps_the_first_date(string line)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew(); var start = new DateTime(2027, 6, 1, 10, 0, 0);
        RecurrencePlan plan = RecurrencePlanner.Plan(new[] { line }, start, Copenhagen, false)!;
        Assert.Contains(plan.Pieces, p => p.Shows(start));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), clock.Elapsed.ToString());
    }
}
