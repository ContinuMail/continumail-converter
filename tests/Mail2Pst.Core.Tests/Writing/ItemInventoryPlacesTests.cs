// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Contacts;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;
using Xunit;

namespace Mail2Pst.Core.Tests.Writing;

/// <summary>The dates of a series and the place of each value of a contact. The first ten are faults that the check once let through.</summary>
public class ItemInventoryPlacesTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly DateTime Start = new(2030, 1, 7, 9, 0, 0, DateTimeKind.Utc);
    private static readonly HashSet<string> None = new();
    private static long Micros(DateTime t) => (t - DateTime.UnixEpoch).Ticks / 10;

    private static RawEvent Raw(DateTime start, params string[] rules)
    {
        var e = new RawEvent { Id = "e", Title = "E", EventStart = Micros(start), EventStartTz = "UTC", EventEnd = Micros(start.AddHours(1)), EventEndTz = "UTC" };
        e.Recurrence.AddRange(rules.Select(r => new RawSideText(r)));
        return e;
    }

    private static List<string> Event(string[] source, string[] mapped, Action<RawEventGroup>? more = null)
    {
        var right = new RawEventGroup { Master = Raw(Start, source) }; var wrong = new RawEventGroup { Master = Raw(Start, mapped) };
        more?.Invoke(right); more?.Invoke(wrong);
        AppointmentRecord item = CalendarEventMapper.Map(wrong, out var warnings)!;
        return ItemInventory.Missing(right, item.Others.Prepend(item).ToList(), warnings.Classified().Select(w => w.Code).ToHashSet());
    }

    private static List<string> Todo(string[] source, string[] mapped)
    {
        RawTodoGroup Group(string[] rules) { var t = new RawTodo { Id = "t", Title = "T", TodoEntry = Micros(Start.Date), TodoEntryTz = "floating", Flags = 8 }; t.Recurrence.AddRange(rules.Select(r => new RawSideText(r))); return new() { Master = t }; }
        TaskRecord item = CalendarTaskMapper.Map(Group(mapped), out var warnings)!;
        return ItemInventory.Missing(Group(source), item.Others.Prepend(item).ToList(), warnings.Classified().Select(w => w.Code).ToHashSet());
    }

    // ---- The dates of a series ----

    public static TheoryData<string, string[], string[]> Faults => new()
    {
        { "EXDATE ignored", new[] { "RRULE:FREQ=WEEKLY;COUNT=4", "EXDATE:20300121T090000Z" }, new[] { "RRULE:FREQ=WEEKLY;COUNT=4" } },
        { "RDATE ignored", new[] { "RRULE:FREQ=WEEKLY;COUNT=4", "RDATE:20300109T090000Z" }, new[] { "RRULE:FREQ=WEEKLY;COUNT=4" } },
        { "INTERVAL", new[] { "RRULE:FREQ=WEEKLY;INTERVAL=2;COUNT=4" }, new[] { "RRULE:FREQ=WEEKLY;INTERVAL=1;COUNT=4" } },
        { "COUNT", new[] { "RRULE:FREQ=WEEKLY;COUNT=4" }, new[] { "RRULE:FREQ=WEEKLY;COUNT=3" } },
        { "one too many", new[] { "RRULE:FREQ=WEEKLY;COUNT=4" }, new[] { "RRULE:FREQ=WEEKLY;COUNT=5" } },
        { "end lost", new[] { "RRULE:FREQ=WEEKLY;COUNT=4" }, new[] { "RRULE:FREQ=WEEKLY" } },
        { "end invented", new[] { "RRULE:FREQ=WEEKLY" }, new[] { "RRULE:FREQ=WEEKLY;UNTIL=20600101T000000Z" } },
        { "UNTIL", new[] { "RRULE:FREQ=DAILY;UNTIL=20300120T090000Z" }, new[] { "RRULE:FREQ=DAILY;UNTIL=20300120T085959Z" } },
        { "day of the week", new[] { "RRULE:FREQ=WEEKLY;BYDAY=MO,WE" }, new[] { "RRULE:FREQ=WEEKLY;BYDAY=MO,TH" } },
        { "which week", new[] { "RRULE:FREQ=MONTHLY;BYDAY=1MO" }, new[] { "RRULE:FREQ=MONTHLY;BYDAY=2MO" } },
        { "last day", new[] { "RRULE:FREQ=MONTHLY;BYMONTHDAY=-1" }, new[] { "RRULE:FREQ=MONTHLY;BYMONTHDAY=30" } },
        { "years", new[] { "RRULE:FREQ=YEARLY;INTERVAL=2" }, new[] { "RRULE:FREQ=YEARLY" } },
        { "far deleted date", new[] { "RRULE:FREQ=DAILY", "EXDATE:20350301T090000Z" }, new[] { "RRULE:FREQ=DAILY" } },
        { "far extra date", new[] { "RRULE:FREQ=WEEKLY", "RDATE:20450302T090000Z" }, new[] { "RRULE:FREQ=WEEKLY" } },
        { "start of the week", new[] { "RRULE:FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,SU;WKST=SU" }, new[] { "RRULE:FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,SU;WKST=MO" } },
    };

    [Theory]
    [InlineData("FREQ=MONTHLY;BYDAY=2FR;BYSETPOS=1;COUNT=2", "20300201", "20300208 20300308")]   // the first of the second Fridays
    [InlineData("FREQ=MONTHLY;BYDAY=FR;BYSETPOS=2;COUNT=2", "20300201", "20300208 20300308")]
    [InlineData("FREQ=MONTHLY;BYDAY=FR;BYSETPOS=-1;COUNT=2", "20300201", "20300222 20300329")]
    [InlineData("FREQ=MONTHLY;BYDAY=FR,SA;BYSETPOS=-1;COUNT=2", "20300201", "20300223 20300330")]
    public void The_place_in_the_month_is_counted(string rule, string start, string dates)
    {
        static DateTime Day(string t) => DateTime.ParseExact(t, "yyyyMMdd", null);
        Assert.Equal(dates.Split(' ').Select(Day).Prepend(Day(start)), SeriesDates.Dates(new[] { new SeriesDates.Source("RRULE", null, true, rule) }, Day(start), TimeZoneInfo.Utc, true, _ => null)!.Order());
    }

    [Theory, MemberData(nameof(Faults))]
    public void Other_dates_are_found(string fault, string[] source, string[] mapped)
    {
        Assert.Empty(Event(source, source));
        Assert.True(Event(source, mapped).Any(), fault);
        string[] Days(string[] lines) => lines.Select(l => l.StartsWith("RRULE", StringComparison.Ordinal) ? l.Replace("T000000Z", "").Replace("T090000Z", "").Replace("0120T085959Z", "0119") : l.Replace("DATE:", "DATE;VALUE=DATE:").Replace("T090000Z", "")).ToArray();
        Assert.Empty(Todo(Days(source), Days(source)));
        Assert.True(Todo(Days(source), Days(mapped)).Any(), fault + " of a task");
    }

    /// <summary>A rule that the check does not know must not look like one that was compared.</summary>
    [Theory]
    [InlineData("RRULE:FREQ=WEEKLY;COUNT=4", 0)]
    [InlineData("RRULE:FREQ=YEARLY;BYMONTHDAY=7;COUNT=3", 1)]
    [InlineData("RRULE:FREQ=YEARLY;BYDAY=2MO;COUNT=3", 1)]
    public void A_series_that_is_not_compared_is_said(string rule, int expected)
    {
        var group = new RawEventGroup { Master = Raw(Start, rule) }; int said = 0;
        AppointmentRecord item = CalendarEventMapper.Map(group, out _)!;
        ItemInventory.Missing(group, item.Others.Prepend(item).ToList(), None, () => said++);
        Assert.Equal(expected, said);
        var tasks = new RawTodoGroup { Master = new RawTodo { Id = "t", Title = "T", TodoEntry = Micros(Start.Date), TodoEntryTz = "floating", Flags = 8 } }; tasks.Master.Recurrence.Add(new RawSideText(rule));
        TaskRecord task = CalendarTaskMapper.Map(tasks, out _)!; said = 0;
        ItemInventory.Missing(tasks, task.Others.Prepend(task).ToList(), None, () => said++);
        Assert.Equal(expected, said);
    }

    [Fact]
    public void A_changed_date_at_an_hour_that_the_clock_skips_gives_no_alarm()
    {
        var o = Raw(new DateTime(2026, 3, 29, 9, 0, 0, DateTimeKind.Utc)); o.RecurrenceId = Micros(new(2026, 3, 29, 1, 30, 0, DateTimeKind.Utc)); o.RecurrenceIdTz = o.EventStartTz = o.EventEndTz = "Europe/Berlin";
        var group = new RawEventGroup { Master = Raw(new DateTime(2026, 3, 27, 1, 30, 0, DateTimeKind.Utc), "RRULE:FREQ=DAILY;COUNT=5") }; group.Master!.EventStartTz = group.Master.EventEndTz = "Europe/Berlin"; group.Overrides.Add(o);
        AppointmentRecord item = CalendarEventMapper.Map(group, out _)!;
        Assert.Single(item.Exceptions);
        Assert.Empty(ItemInventory.Missing(group, item.Others.Prepend(item).ToList(), None));
    }

    /// <summary>At the ends of the calendar and with strange rules there is no alarm, and it does not take long.</summary>
    [Theory]
    [InlineData(9999, "RRULE:FREQ=YEARLY")] [InlineData(9998, "RRULE:FREQ=MONTHLY;BYDAY=-1MO;COUNT=400")] [InlineData(3899, "RRULE:FREQ=DAILY")] [InlineData(4100, "RRULE:FREQ=WEEKLY;COUNT=3")]
    [InlineData(1650)] [InlineData(1850)] [InlineData(1895)] [InlineData(1905)]
    [InlineData(1601, "RRULE:FREQ=WEEKLY;INTERVAL=2;WKST=SU;COUNT=9")] [InlineData(1601, "RRULE:FREQ=MONTHLY;BYDAY=5MO")]
    [InlineData(2030, "RRULE:FREQ=YEARLY", "EXDATE:99991231T090000Z")] [InlineData(2030, "RRULE:FREQ=WEEKLY", "RDATE:99991231T090000Z")] [InlineData(2030, "RRULE:FREQ=DAILY;COUNT=100000")]
    [InlineData(2030, "RRULE:FREQ=WEEKLY;INTERVAL=999;COUNT=999")] [InlineData(2030, "RRULE:FREQ=DAILY;INTERVAL=2147483647")] [InlineData(2030, "RRULE:FREQ=YEARLY;BYMONTH=2;BYMONTHDAY=30")] [InlineData(2030, "RRULE:FREQ=MONTHLY;BYDAY=MO;BYSETPOS=9")]
    [InlineData(2030, "RRULE:FREQ=YEARLY;UNTIL=00010101")] [InlineData(2030, "RRULE:")] [InlineData(2030, "RDATE:"), InlineData(2030, "RRULE:FREQ=DAILY;COUNT=3", "EXDATE:20300108T090000Z,")]
    public void Strange_rules_give_no_alarm(int year, params string[] rules)
    {
        foreach (string zone in new[] { "UTC", "Europe/Copenhagen", "America/Los_Angeles" })
        {
            var group = new RawEventGroup { Master = Raw(new DateTime(year, 1, 7, 9, 0, 0, DateTimeKind.Utc), rules) }; group.Master!.EventStartTz = group.Master.EventEndTz = zone;
            var time = System.Diagnostics.Stopwatch.StartNew();
            if (CalendarEventMapper.Map(group, out var warnings) is not { } item) continue;
            long before = time.ElapsedMilliseconds;
            Assert.Empty(ItemInventory.Missing(group, item.Others.Prepend(item).ToList(), warnings.Classified().Select(w => w.Code).ToHashSet()));
            Assert.InRange(time.ElapsedMilliseconds - before, 0, 3000);
        }
    }

    [Theory]
    [InlineData(2027, 3, 28, 0)] [InlineData(2027, 3, 28, 1)] [InlineData(2027, 3, 28, 2)] [InlineData(2027, 10, 31, 0)] [InlineData(2027, 10, 31, 1)] [InlineData(2027, 10, 31, 2)]
    public void An_event_in_the_hours_around_a_clock_change_gives_no_alarm(int year, int month, int day, int hour)
    {
        foreach (string zone in new[] { "Europe/Copenhagen", "Europe/London", "America/New_York", "Asia/Tokyo" })
        {
            var group = new RawEventGroup { Master = Raw(new DateTime(year, month, day, hour, 30, 0, DateTimeKind.Utc)) }; group.Master!.EventStartTz = group.Master.EventEndTz = zone;
            Assert.Empty(ItemInventory.Missing(group, new[] { CalendarEventMapper.Map(group, out _)! }, None));
        }
    }

    [Fact]
    public void A_later_series_at_another_hour_is_found()
    {
        var group = new RawEventGroup { Master = Raw(Start, "RRULE:FREQ=MONTHLY;BYMONTHDAY=7,15") };
        AppointmentRecord item = CalendarEventMapper.Map(group, out _)!;
        AppointmentRecord later = item.Others.Single(o => o.Recurrence is not null);
        Assert.Empty(ItemInventory.Missing(group, item.Others.Prepend(item).ToList(), None));
        later.StartUtc = later.StartUtc.AddHours(1); later.EndUtc = later.EndUtc.AddHours(1);
        Assert.NotEmpty(ItemInventory.Missing(group, item.Others.Prepend(item).ToList(), None));
    }

    [Fact]
    public void A_changed_date_that_the_series_still_shows_is_found()
    {
        var o = Raw(Start.AddDays(8)); o.RecurrenceId = Micros(Start.AddDays(7)); o.RecurrenceIdTz = "UTC"; o.Properties.Add(new("CATEGORIES", "Own"u8.ToArray(), null, null));
        var group = new RawEventGroup { Master = Raw(Start, "RRULE:FREQ=WEEKLY;COUNT=4") }; group.Overrides.Add(o);
        AppointmentRecord item = CalendarEventMapper.Map(group, out _)!;
        List<string> Missing() => ItemInventory.Missing(group, item.Others.Prepend(item).ToList(), None);
        Assert.Empty(Missing());
        item.DeletedOccurrences = Array.Empty<RecurrenceInstanceId>();
        Assert.NotEmpty(Missing());
    }

    // ---- The dates that the check works out ----

    private sealed record Case(string name, string start, string[] lines, string[] dates);
    private static readonly TimeZoneInfo Copenhagen = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");
    private static readonly string[] NotCompared = { "byhour", "dayrdatetime", "exrule", "jan31y", "mhour", "minutely", "rdatedate", "y20mo", "yd2", "yearday", "ymd" };

    /// <summary>The recorded dates of Thunderbird itself (see RecurrencePlannerTests): the check has the same, or it does not compare the rule.</summary>
    [Fact]
    public void The_check_works_out_the_dates_of_Thunderbird()
    {
        using var stream = typeof(ItemInventoryPlacesTests).Assembly.GetManifestResourceStream("thunderbird-rules.json")!;
        var skipped = new List<string>(); var wrong = new List<string>();
        foreach (Case c in System.Text.Json.JsonSerializer.Deserialize<Case[]>(stream)!)
        {
            DateTime Time(string s) { DateTime t = DateTime.ParseExact(s.TrimEnd('Z'), new[] { "yyyyMMdd", "yyyyMMdd'T'HHmmss" }, null); return s.EndsWith('Z') ? DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(t, DateTimeKind.Utc), Copenhagen), DateTimeKind.Unspecified) : t; }
            var lines = c.lines.Select(l => IcalLine.Parse(l)!).Select(l => new SeriesDates.Source(l.Name, l["TZID"], true, l.Value)).ToList();
            HashSet<DateTime>? own = SeriesDates.Dates(lines, Time(c.start), Copenhagen, c.start.Length == 8, TimeZoneInfo.FindSystemTimeZoneById);
            if (own is null) { skipped.Add(c.name); continue; }
            var theirs = c.dates.Select(Time).Select(t => Copenhagen.IsInvalidTime(t) ? t.AddHours(1) : t).ToHashSet(); DateTime to = new[] { theirs.Count == 60 ? theirs.Max() : new DateTime(2040, 12, 31), own.Count >= SeriesDates.MaxDates ? own.Max() : DateTime.MaxValue }.Min();
            if (!own.Where(d => d <= to).ToHashSet().SetEquals(theirs.Where(d => d <= to))) wrong.Add($"{c.name}: missing {string.Join(" ", theirs.Except(own).Order().Take(3))}, extra {string.Join(" ", own.Where(d => d <= to).Except(theirs).Order().Take(3))}");
        }
        Assert.Empty(wrong);
        Assert.Equal(NotCompared, skipped.Order(StringComparer.Ordinal));
    }

    /// <summary>Thunderbird moves 29 February to 1 March in the other years, and an hourly series becomes one series for each hour.</summary>
    [Theory]
    [InlineData("20280229T100000", "FREQ=YEARLY", true)]
    [InlineData("20280229T100000", "FREQ=YEARLY;INTERVAL=2", true)]
    [InlineData("20280229T100000", "FREQ=YEARLY;INTERVAL=3", false)]          // every 144 months, and Outlook has 99
    [InlineData("20280229T100000", "FREQ=YEARLY;INTERVAL=4", true)]
    [InlineData("20280229T100000", "FREQ=YEARLY;COUNT=5", true)]
    [InlineData("20270601T100000", "FREQ=HOURLY;INTERVAL=6;COUNT=6", true)]
    [InlineData("20270601T100000", "FREQ=HOURLY;COUNT=30", true)]
    [InlineData("20270601T100000", "FREQ=HOURLY;INTERVAL=5;UNTIL=20270620T120000Z", true)]
    [InlineData("20271030T100000", "FREQ=HOURLY;COUNT=40", false)]            // over the end of summer time: not known what programs do
    [InlineData("20270601T100000", "FREQ=HOURLY;INTERVAL=6", false)]          // without an end
    [InlineData("20270601T100000", "FREQ=HOURLY;BYDAY=TU;COUNT=6", false)]
    [InlineData("20270601T100000", "FREQ=DAILY;INTERVAL=1000", false)]        // Outlook has no room for more than 999
    [InlineData("20280229T100000", "FREQ=YEARLY;BYMONTH=2,3", false)]
    public void An_odd_series_is_compared_and_a_lost_date_is_found(string start, string rule, bool compared)
    {
        DateTime first = DateTime.ParseExact(start, "yyyyMMdd'T'HHmmss", null);
        var group = new RawEventGroup { Master = Raw(TimeZoneInfo.ConvertTimeToUtc(first, Copenhagen), "RRULE:" + rule) }; group.Master!.EventStartTz = group.Master.EventEndTz = "Europe/Copenhagen";
        AppointmentRecord item = CalendarEventMapper.Map(group, out _)!;
        List<AppointmentRecord> all = item.Others.Prepend(item).ToList(); bool said = false;
        List<string> Missing(IReadOnlyList<AppointmentRecord> items) => ItemInventory.Missing(group, items, None, () => said = true);
        Assert.Empty(Missing(all));
        Assert.Equal(compared, !said);
        if (!compared) return;
        for (int i = 1; i < all.Count; i++) Assert.NotEmpty(Missing(all.Where((_, n) => n != i).ToList()));
        AppointmentRecord series = all.First(a => a.Recurrence is not null);
        series.StartUtc = series.StartUtc.AddDays(1); series.EndUtc = series.EndUtc.AddDays(1);
        Assert.NotEmpty(Missing(all));
    }

    /// <summary>Random series through the mapper: no alarm for the right result, and one when a date of it is taken away.</summary>
    [Theory, InlineData(5), InlineData(6)]
    public void Random_series_give_no_alarm_until_a_date_is_lost(int seed)
    {
        var random = new Random(seed); string[] names = { "MO", "TU", "WE", "TH", "FR", "SA", "SU" }; int compared = 0, lost = 0;
        string Some(int max, Func<string> one) => string.Join(",", Enumerable.Range(0, random.Next(1, max + 1)).Select(_ => one()).Distinct());
        for (int n = 0; n < 700; n++)
        {
            string every = new[] { "DAILY", "WEEKLY", "WEEKLY", "MONTHLY", "YEARLY" }[random.Next(5)], rule = $"FREQ={every};INTERVAL={random.Next(1, 4)}";
            bool byDay = random.Next(2) == 0, days = random.Next(4) == 0;
            if (byDay) rule += ";BYDAY=" + Some(3, () => (every is "MONTHLY" or "YEARLY" && random.Next(2) == 0 ? new[] { "1", "2", "-1", "5" }[random.Next(4)] : "") + names[random.Next(7)]);
            if (random.Next(3) == 0) rule += ";BYMONTH=" + Some(4, () => $"{random.Next(1, 13)}");
            if (every != "WEEKLY" && random.Next(4) == 0) rule += ";BYMONTHDAY=" + Some(3, () => $"{new[] { 1, 15, 28, 29, 30, 31, -1, -2 }[random.Next(8)]}");
            if (byDay && every == "MONTHLY" && random.Next(3) == 0) rule += ";BYSETPOS=" + new[] { "1", "-1", "2" }[random.Next(3)];
            if (every == "WEEKLY" && random.Next(3) == 0) rule += ";WKST=" + names[random.Next(7)];
            DateTime start = new DateTime(2024, 1, 1).AddDays(random.Next(1500)); if (!days) start = start.AddMinutes(30 * random.Next(48));
            string Written(DateTime t) => days ? t.ToString("yyyyMMdd") : t.ToString("yyyyMMdd'T'HHmmss");
            int end = random.Next(3);
            if (end == 0) rule += $";COUNT={random.Next(1, 60)}"; else if (end == 1) rule += ";UNTIL=" + Written(start.AddDays(random.Next(1500))) + (days ? "" : "Z");
            string of = days ? ";VALUE=DATE:" : ";TZID=Europe/Copenhagen:"; var lines = new List<string> { "RRULE:" + rule };
            var source = SeriesDates.Dates(new[] { new SeriesDates.Source("RRULE", null, true, rule) }, start, Copenhagen, days, _ => null);
            if (source is { Count: > 3 } && random.Next(2) == 0) lines.Add("EXDATE" + of + string.Join(",", source.Order().Take(30).Where(_ => random.Next(5) == 0).Append(start.AddDays(3)).Select(Written)));
            if (random.Next(4) == 0) lines.Add("RDATE" + of + Written(start.AddDays(random.Next(1, 400))));

            var e = new RawEvent { Id = "e", Title = "E", Flags = days ? 8 : 0, EventStart = Micros(days ? start : TimeZoneInfo.ConvertTimeToUtc(Copenhagen.IsInvalidTime(start) ? start.AddHours(1) : start, Copenhagen)), EventStartTz = days ? "floating" : "Europe/Copenhagen" };
            e.EventEnd = e.EventStart + (days ? 86_400_000_000 : 1_800_000_000); e.EventEndTz = e.EventStartTz; e.Recurrence.AddRange(lines.Select(l => new RawSideText(l)));
            var group = new RawEventGroup { Master = e }; string text = $"{start:s} {days} {string.Join(" | ", lines)}";
            AppointmentRecord? item = CalendarEventMapper.Map(group, out var warnings); if (item is null) continue;
            var said = warnings.Classified().Select(w => w.Code).ToHashSet(); var items = item.Others.Prepend(item).ToList();
            List<string> missing = ItemInventory.Missing(group, items, said);
            Assert.True(missing.Count == 0, text + ": " + string.Join(", ", missing) + " [" + string.Join(",", said) + "]");
            var t = new RawTodo { Id = "t", Title = "T", Flags = e.Flags, TodoEntry = e.EventStart, TodoEntryTz = e.EventStartTz }; t.Recurrence.AddRange(e.Recurrence);
            var tasks = new RawTodoGroup { Master = t };
            if (CalendarTaskMapper.Map(tasks, out var words) is { } task)
            {
                missing = ItemInventory.Missing(tasks, task.Others.Prepend(task).ToList(), words.Classified().Select(w => w.Code).ToHashSet());
                Assert.True(missing.Count == 0, "Task " + text + ": " + string.Join(", ", missing) + " [" + string.Join(",", words.Classified().Select(w => w.Code)) + "]");
            }
            if (source is null) continue;
            compared++;
            if (said.Any(s => s.StartsWith("recurrence-", StringComparison.Ordinal) && s != "recurrence-split") || item.Recurrence is null) continue;
            DateTime first = item.Recurrence.FirstStartLocal; if (first >= start.AddYears(28)) continue;   // further than is compared
            if (item.DeletedOccurrences.Any(d => d.OriginalStartLocal.Date == first.Date)) continue;
            item.DeletedOccurrences = item.DeletedOccurrences.Append(new RecurrenceInstanceId(item.StartUtc, first, null, days)).ToArray();
            Assert.True(ItemInventory.Missing(group, items, said).Count > 0, "Not found: " + text); lost++;
        }
        output.WriteLine($"{compared} compared, {lost} with a lost date");
        Assert.True(compared > 350 && lost > 200, $"{compared} {lost}");
    }

    // ---- The places of a contact ----

    private const string Lines = "N:Example;Anna\r\nEMAIL;PREF=1:one@example.com\r\nEMAIL:two@example.com\r\nBDAY;VALUE=DATE:19800229\r\nADR;TYPE=home:;;Home 1;HC;;1;DK\r\nADR;TYPE=work:;;Work 2;WC;;2;SE\r\n"
        + "URL;TYPE=home:https://h.example.com\r\nURL;TYPE=work:https://w.example.com\r\nTITLE:Boss\r\nTEL;TYPE=home:1\r\nTEL;TYPE=work:2\r\nTEL;TYPE=cell:3";
    private static readonly Dictionary<string, string> NoRows = new();
    private static string CardOf(string lines, string version = "4.0") => $"BEGIN:VCARD\r\nVERSION:{version}\r\nFN:Anna Example\r\n{lines}\r\nEND:VCARD\r\n";
    private static ContactRecord Card(string card, IReadOnlyDictionary<string, string>? rows = null) => new VCardContactMapper().Map(VCardText.Parse(card)!, "c", new ForwardWarnings(), rows);

    public static TheoryData<string, string, Action<ContactRecord>> Swaps => new()
    {
        { "name", "N", c => (c.Surname, c.GivenName) = (c.GivenName, c.Surname) },
        { "birthday", "BDAY", c => (c.Birthday, c.Anniversary) = (c.Anniversary, c.Birthday) },
        { "address", "ADR", c => (c.HomeAddress, c.BusinessAddress) = (c.BusinessAddress, c.HomeAddress) },
        { "page", "URL", c => (c.Webpage, c.PersonalHomePage) = (c.PersonalHomePage, c.Webpage) },
        { "e-mail", "EMAIL", c => c.Emails.Reverse() },
        { "title", "TITLE", c => (c.JobTitle, c.Profession) = (c.Profession, c.JobTitle) },
        { "phone", "TEL", c => (c.HomePhone, c.BusinessPhone) = (c.BusinessPhone, c.HomePhone) },
        { "street", "ADR", c => (c.HomeAddress!.Street, c.HomeAddress.City) = (c.HomeAddress.City, c.HomeAddress.Street) },
        { "only in a field", "TITLE", c => { c.UserFields.Add(new("Job title", c.JobTitle!)); c.JobTitle = null; } },
    };

    [Theory, MemberData(nameof(Swaps))]
    public void A_value_in_another_place_is_found(string fault, string what, Action<ContactRecord> swap)
    {
        ContactRecord c = Card(CardOf(Lines));
        Assert.Empty(ItemInventory.Missing(CardOf(Lines), NoRows, c));
        swap(c);
        Assert.True(ItemInventory.Missing(CardOf(Lines), NoRows, c).Contains(what), fault);
    }

    [Theory]
    [InlineData("LastName", "FirstName")]
    [InlineData("HomeCity", "WorkCity")]
    [InlineData("WebPage1", "WebPage2")]
    [InlineData("PrimaryEmail", "SecondEmail")]
    [InlineData("HomePhone", "WorkPhone")]
    [InlineData("HomeAddress", "WorkAddress")]
    [InlineData("Custom1", "Custom2")]
    [InlineData("BirthDay", "AnniversaryDay")]
    public void A_row_in_another_place_is_found(string one, string other)
    {
        var rows = new Dictionary<string, string> { ["BirthYear"] = "1980", ["BirthMonth"] = "2", ["AnniversaryYear"] = "1980", ["AnniversaryMonth"] = "2", ["BirthDay"] = "3", ["AnniversaryDay"] = "4", ["DisplayName"] = "X" };
        rows.TryAdd(one, "5a"); rows.TryAdd(other, "6b");
        ContactRecord c = new ContactPropertyMapper().Map(rows, "c");
        Assert.Empty(ItemInventory.Missing(null, rows, c));
        (rows[one], rows[other]) = (rows[other], rows[one]);
        Assert.NotEmpty(ItemInventory.Missing(null, rows, c));
    }

    // ---- No false alarm ----

    [Theory]
    [InlineData("ADR;TYPE=HOME:;;Road 1\\nApt 2;Town;;2000;Denmark")]
    [InlineData("ADR;TYPE=WORK:;Suite 2;Road 1\\nBuilding 2,Gate 3;Town;ST;1000;Denmark\r\nADR;TYPE=work:;;Side 2\\nB;T;;1;DK\r\nADR:;;Other;;;;")]
    [InlineData("NICKNAME:a\\nb,c")]
    [InlineData("ORG:a;b\\nc")]
    [InlineData("ORG:Line\\nTwo;Dept\\nB;C\r\nORG:Two;X\\nY")]
    [InlineData("TITLE:a\\nb\r\nTITLE:c\\nd\r\nROLE:r\\ns")]
    [InlineData("TEL;TYPE=home;PREF=2:1\r\nTEL;TYPE=home;PREF=1:2\r\nTEL;TYPE=home:3\r\nURL;PREF=1:https://a.example.com\r\nURL;PREF=2:https://b.example.com")]
    [InlineData("BDAY:--0501\r\nANNIVERSARY:20100510T000000Z\r\nBDAY:1980")]
    [InlineData("BDAY;X-APPLE-OMIT-YEAR=1604:1604-05-01\r\nitem4.X-ABDATE:20100510\r\nitem4.X-ABLabel:_$!<Anniversary>!$_\r\nitem5.X-ABDATE:20110510\r\nitem5.X-ABLabel:Other")]
    [InlineData("N:;;;;\r\nORG:;Only Department\r\nN:Again;Ann")]
    [InlineData("EMAIL;TYPE=INTERNET;TYPE=HOME:a@example.com\r\nEMAIL;TYPE=pref:b@example.com\r\nEMAIL:mailto:c@example.com\r\nEMAIL:d@example.com")]
    [InlineData("N;CHARSET=UTF-8;ENCODING=QUOTED-PRINTABLE:M=C3=B8ller;Bj=C3=B8rn\r\nADR;HOME;ENCODING=QUOTED-PRINTABLE;CHARSET=UTF-8:;;S=C3=B8ndergade 1=0D=0A2. th;By;;1;DK\r\nNOTE;ENCODING=QUOTED-PRINTABLE:a=0D=0Ab")]
    [InlineData("NOTE;ENCODING=QUOTED-PRINTABLE:a=0D=0Ab=\r\nc=3Dd\r\nPHOTO;ENCODING=BASE64;PNG:iVBORw0K\r\n Ggo=")]
    [InlineData("NOTE:  lead\\n trail  \r\nTITLE:  lead\\ntrail ")]
    [InlineData("AGENT:\r\nBEGIN:VCARD\r\nVERSION:2.1\r\nFN:Bo\r\nTEL;WORK:7\r\nEND:VCARD\r\nTITLE:Boss")]
    public void A_card_that_is_whole_gives_no_alarm(string lines) => Assert.Empty(ItemInventory.Missing(CardOf(lines), NoRows, Card(CardOf(lines), NoRows)));

    [Fact]
    public void Rows_with_two_lines_of_an_address_give_no_alarm()
    {
        var rows = new Dictionary<string, string> { ["DisplayName"] = " X ", ["HomeAddress"] = "Road 1", ["HomeAddress2"] = "Apt 2", ["WorkAddress"] = "Way 3\nB", ["WorkAddress2"] = "Suite 4", ["Notes"] = "a\nb", ["SecondEmail"] = "s@example.com",
            ["BirthYear"] = "0", ["BirthMonth"] = "02", ["BirthDay"] = "30", ["AnniversaryMonth"] = "5", ["AnniversaryDay"] = "6", ["_Skype"] = "sk", ["Custom3"] = "c\nd" };
        Assert.Empty(ItemInventory.Missing(null, rows, new ContactPropertyMapper().Map(rows, "c")));
    }

    // ---- RFC 6868 and addresses ----

    [Fact]
    public void A_caret_that_stands_for_itself_is_no_line_break()
    {
        Assert.Equal("R^n \"x\"\nCo", IcalLine.Parse("ATTENDEE;CN=\"R^^n ^'x^'^nCo\":mailto:bo@example.com")!["CN"]);
        Assert.Equal("a^nb", VCardText.Parse(CardOf("EMAIL;X-L=\"a^^nb\":x@example.com"))!.Single(l => l.Name == "EMAIL").Values("X-L").Single());
        var right = new RawEventGroup { Master = Raw(Start) }; right.Master!.Attendees.Add(new("ATTENDEE;CN=\"R^^n Co\":mailto:bo@example.com"));
        AppointmentRecord item = CalendarEventMapper.Map(right, out _)!;
        Assert.Equal("R^n Co", item.Attendees[0].DisplayName);
        Assert.Empty(ItemInventory.Missing(right, new[] { item }, None));
    }

    [Theory]
    [InlineData("MAILTO: bo@example.com", "bo@example.com")]
    [InlineData("mailto:%20bo@example.com ", "bo@example.com")]
    [InlineData("mailto:\"bo b\"@example.com", "\"bo b\"@example.com")]
    [InlineData("mailto:Bo Example", null)]
    public void What_follows_mailto_must_be_an_address(string value, string? address)
    {
        var group = new RawEventGroup { Master = Raw(Start) }; group.Master!.Attendees.Add(new($"ATTENDEE;CN=Bo:{value}"));
        AppointmentRecord item = CalendarEventMapper.Map(group, out _)!;
        Assert.Equal(("Bo", address ?? ""), (Assert.Single(item.Attendees).DisplayName, item.Attendees[0].Email));
        Assert.Equal(address is null, item.UserFields.Any(f => f.Name == "Attendee details"));
        Assert.Empty(ItemInventory.Missing(group, new[] { item }, None));
    }
}
