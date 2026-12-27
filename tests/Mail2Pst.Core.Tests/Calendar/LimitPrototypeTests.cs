// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;
using Xunit;

namespace Mail2Pst.Core.Tests.Calendar;

/// <summary>Prototype for the review of limits. It changes no product code: could one series hold what the planner splits?</summary>
public class LimitPrototypeTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");

    [Theory]
    [InlineData("1st and 15th, 24 times", "2026-01-01", "RRULE:FREQ=MONTHLY;BYMONTHDAY=1,15;COUNT=24")]
    [InlineData("1st and 15th, 60 times", "2026-01-01", "RRULE:FREQ=MONTHLY;BYMONTHDAY=1,15;COUNT=60")]
    [InlineData("1st and 15th, no end", "2026-01-01", "RRULE:FREQ=MONTHLY;BYMONTHDAY=1,15")]
    [InlineData("10 Mondays and one extra Wednesday", "2026-01-05", "RRULE:FREQ=WEEKLY;COUNT=10|RDATE:20260121T090000")]
    [InlineData("Mondays, no end, one extra Wednesday", "2026-01-05", "RRULE:FREQ=WEEKLY|RDATE:20260121T090000")]
    [InlineData("Mondays, no end, one moved to Wednesday by EXDATE and RDATE", "2026-01-05", "RRULE:FREQ=WEEKLY|EXDATE:20260119T090000|RDATE:20260121T090000")]
    [InlineData("Mondays, no end, one moved to another hour by EXDATE and RDATE", "2026-01-05", "RRULE:FREQ=WEEKLY|EXDATE:20260119T090000|RDATE:20260119T140000")]
    [InlineData("six listed dates", "2026-01-05", "RDATE:20260107T090000,20260113T090000,20260202T090000,20260219T090000,20260305T090000")]
    [InlineData("listed dates with another hour", "2026-01-05", "RDATE:20260107T140000,20260113T090000,20260202T100000")]
    public void One_series(string name, string first, string rule)
    {
        DateTime start = DateTime.Parse(first).AddHours(9);
        RecurrencePlan plan = RecurrencePlanner.Plan(rule.Split('|'), start, Zone, false)!;
        output.WriteLine($"{name}: today {plan.Pieces.Count} items ({plan.Pieces.Count(p => p.Spec is not null)} series), end added {plan.EndAdded}");
        bool endless = plan.Pieces.Any(p => p.Spec is { LastDay: null });
        if (endless) { output.WriteLine("  no end: a daily series cannot hold it"); return; }
        var wanted = plan.Pieces.SelectMany(p => p.Spec is null ? [p.Start]
            : RecurrencePlanner.OutlookDates(p.Spec, p.Start.Date, p.Spec.LastDay!.Value).Except(p.Deleted).Select(d => d + p.Start.TimeOfDay)).Order().ToList();
        Assert.Equal(wanted.Count, wanted.Select(d => d.Date).Distinct().Count());     // MS-OXOCAL: one a day
        var daily = new RecurrenceSpec { Frequency = RecurrenceFrequency.Daily, Interval = 1 };
        var shown = RecurrencePlanner.OutlookDates(daily, wanted[0].Date, wanted[^1].Date).ToList();
        var deleted = shown.Except(wanted.Select(d => d.Date)).ToList(); int moved = wanted.Count(d => d.TimeOfDay != wanted[0].TimeOfDay);
        Assert.Equal(wanted.Select(d => d.Date), shown.Except(deleted));
        output.WriteLine($"  one daily series: {wanted.Count} dates, {deleted.Count} deleted, {moved} with another hour; under the {RecurrencePlanner.MaxDeleted} allowed: {deleted.Count <= RecurrencePlanner.MaxDeleted}");
    }
}
