// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Reverse.Items;
using NodaTime;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse.Items;

/// <summary>
/// Every half hour around both changes of the clock in 2027, in three zones and for each kind of item, read as Thunderbird does: at once,
/// after a restart, and after it was saved again and there was another restart. The reader here knows nothing of the code of the export.
/// </summary>
public class SafeTimesTests
{
    private const string Paris = "Europe/Paris", York = "America/New_York", Sydney = "Australia/Sydney";

    // ---- Thunderbird 162 and ESR 153, measured and read in its source ----

    /// <param name="sameName">The zone of the computer has the name of that of the item.</param>
    /// <param name="repaired">With the pull requests 1050 and 1090 of ical.js: the right offset for UTC, and the first of two equal hours (RFC 5545).</param>
    /// <param name="strict">As RFC 5545, 3.3.10: a time that the clock never shows is no date and does not count.</param>
    private sealed class Reader(string here, bool sameName, bool repaired, bool strict = false)
    {
        /// <summary>The offset that ical.js takes for the digits of a clock.</summary>
        private static TimeSpan Looked(DateTime digits, DateTimeZone zone)
        {
            ZoneInterval[] near = zone.GetZoneIntervals(At(digits.AddDays(-2)), At(digits.AddDays(2))).Select(i => new ZoneInterval(i.HasStart ? i.Start.ToDateTimeUtc() : DateTime.MinValue, i.WallOffset.ToTimeSpan())).ToArray();
            TimeSpan offset = near[0].Offset;
            foreach (var (before, after) in near.Zip(near.Skip(1))) if (digits >= after.From + (before.Offset < after.Offset ? before.Offset : after.Offset)) offset = after.Offset;
            return offset;
        }
        private sealed record ZoneInterval(DateTime From, TimeSpan Offset);
        private static Instant At(DateTime t) => Instant.FromDateTimeUtc(DateTime.SpecifyKind(t, DateTimeKind.Utc));

        private readonly DateTimeZone _here = DateTimeZoneProviders.Tzdb[here];
        private DateTime ToUtc(DateTime clock, DateTimeZone zone) => repaired ? Outlook(clock, zone.Id) : clock - Looked(clock, zone);
        private DateTime FromUtc(DateTime utc, DateTimeZone zone) => repaired ? Clock(utc, zone.Id) : utc + Looked(utc, zone);

        /// <summary>A time as the program holds it: digits, and a zone, UTC or null.</summary>
        private (DateTime Digits, DateTimeZone? Zone) Read(string line, int restarts)
        {
            string value = Ics.ValueOf(line);
            DateTime digits = DateTime.ParseExact(value.TrimEnd('Z'), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
            DateTimeZone? zone = value.EndsWith('Z') ? DateTimeZone.Utc : Ics.Parameters(line).Find(p => p.Key == "TZID").Value is { } name ? DateTimeZoneProviders.Tzdb[name] : null;
            for (int i = 0; i < restarts && zone is not null; i++) digits = FromUtc(ToUtc(digits, zone), zone);
            return (digits, zone);
        }
        internal DateTime Shown((DateTime Digits, DateTimeZone? Zone) time) => time.Zone is null || sameName && time.Zone.Id == here ? time.Digits : FromUtc(ToUtc(time.Digits, time.Zone), _here);
        internal DateTime Moment((DateTime Digits, DateTimeZone? Zone) time) => ToUtc(time.Digits, time.Zone ?? _here);
        private DateTime Key((DateTime Digits, DateTimeZone? Zone) time) => time.Zone is null ? time.Digits : ToUtc(time.Digits, time.Zone);

        /// <summary>The start, the end and the reminder of all that is shown.</summary>
        internal List<(DateTime Start, DateTime End, DateTime Rings)> Shows(IEnumerable<Ics> events, int restarts)
        {
            var all = new List<(DateTime, DateTime, DateTime)>();
            foreach (var item in events.GroupBy(e => e.First("UID")))
            {
                var named = item.Where(e => e.First("RECURRENCE-ID") is not null).Select(e => Key(Read(Line(e, "RECURRENCE-ID")!, restarts))).ToHashSet();
                foreach (Ics e in item)
                {
                    var start = Read(Line(e, "DTSTART")!, restarts); var end = Read(Line(e, e.Kind == "VTODO" ? "DUE" : "DTEND")!, restarts);
                    TimeSpan length = start.Zone is null && end.Zone is null ? end.Digits - start.Digits : Moment(end) - Moment(start);
                    if (e.First("RRULE") is not { } rule) { all.Add((Shown(start), Shown(end), Rings(e, start))); continue; }
                    Match form = Regex.Match(rule, "^FREQ=DAILY(?:;COUNT=([0-9]+)|;UNTIL=([0-9]{8}T[0-9]{6})(Z?))$");
                    Assert.True(form.Success, rule);
                    int most = form.Groups[1].Success ? int.Parse(form.Groups[1].Value, CultureInfo.InvariantCulture) : 1000;
                    Assert.True(form.Groups[1].Success || (start.Zone is null) == (form.Groups[3].Length == 0), "UNTIL has the form of the start");
                    DateTime until_ = form.Groups[2].Success ? DateTime.ParseExact(form.Groups[2].Value, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture) : DateTime.MaxValue;
                    // The text of an EXDATE is stored as it is.
                    var gone = e.Lines.Where(l => l.StartsWith("EXDATE")).Select(l => Key(Read(l, 0))).Concat(named).ToHashSet();
                    for (int i = 0, n = 0; n < most; i++)
                    {
                        (DateTime Digits, DateTimeZone? Zone) day = (start.Digits.AddDays(i), start.Zone);
                        if (Key(day) > until_) break;
                        if (strict && (day.Zone ?? _here).MapLocal(LocalDateTime.FromDateTime(day.Digits)).Count == 0) continue;
                        n++;
                        if (gone.Contains(Key(day))) continue;
                        (DateTime Digits, DateTimeZone? Zone) until = (day.Digits + length, day.Zone);     // CalRecurrenceInfo adds it on the clock
                        all.Add((Shown(day), Shown(until), Rings(e, day)));
                    }
                }
            }
            return all.Order().ToList();
        }
        private DateTime Rings(Ics e, (DateTime Digits, DateTimeZone? Zone) start) => e.Parts.SelectMany(p => p.Lines).First(l => l.StartsWith("TRIGGER")) is var line && line.EndsWith('Z')
            ? DateTime.ParseExact(line[^16..], "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture) : Moment((start.Digits - System.Xml.XmlConvert.ToTimeSpan(Ics.ValueOf(line).TrimStart('-')), start.Zone));
        private static string? Line(Ics e, string name) => e.Lines.FirstOrDefault(l => Ics.NameOf(l) == name);
    }

    // ---- The items ----

    private static DateTime Clock(DateTime utc, string zone) => utc + DateTimeZoneProviders.Tzdb[zone].GetUtcOffset(Instant.FromDateTimeUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc))).ToTimeSpan();
    /// <summary>The moment that Outlook has for a clock: the first of two, and an hour later for one that never is.</summary>
    private static DateTime Outlook(DateTime clock, string zone) => DateTimeZoneProviders.Tzdb[zone].MapLocal(LocalDateTime.FromDateTime(clock)) is var map && map.Count == 0 ? clock - map.EarlyInterval.WallOffset.ToTimeSpan() : map.First().ToDateTimeUtc();
    private static string Text(DateTime t) => t.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);

    /// <summary>Each half hour from 18:00 before until 16:00 on the day, and the hour that comes twice also the second time.</summary>
    internal static List<DateTime> Moments(string zone)
    {
        DateTimeZone there = DateTimeZoneProviders.Tzdb[zone];
        return there.GetZoneIntervals(Instant.FromUtc(2027, 1, 2, 0, 0), Instant.FromUtc(2027, 12, 30, 0, 0)).Skip(1).SelectMany(i =>
        {
            DateTime day = Clock(i.Start.ToDateTimeUtc(), zone).Date;
            DateTime from = Outlook(day.AddHours(-6), zone), to = Outlook(day.AddHours(16), zone);
            return Enumerable.Range(0, (int)(to - from).TotalMinutes / 30 + 1).Select(n => from.AddMinutes(30 * n));
        }).ToList();
    }

    private static string Item(string zone, DateTime clock, string name, string rest = "") =>
        $"BEGIN:VEVENT\nUID:{name}\nSUMMARY:{name}\nDTSTART;TZID={zone}:{Text(clock)}\nDTEND;TZID={zone}:{Text(clock.AddMinutes(15))}\n{rest}BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER:-PT20M\nEND:VALARM\nEND:VEVENT\n";
    private static DateTime Utc(string text) => DateTime.ParseExact(text[^15..], "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    /// <summary>What Outlook has: the moments in the name of the item.</summary>
    internal static void AsInOutlook(AppointmentRecord a)
    {
        a.Mark = null;
        a.ReminderMinutesBefore = 20;     // the import has those of Thunderbird, which counts on the clock
        a.UserFields = [.. a.UserFields.Where(f => f.Name != "Reminder")];
        a.Exceptions = [.. a.Exceptions.Where(x => x.NewStartUtc != x.OriginalInstance.OriginalStartUtc)];     // the import made these for the reminder
        if (a.Subject!.StartsWith("single")) (a.StartUtc, a.EndUtc) = (Utc(a.Subject), Utc(a.Subject).AddMinutes(15));
        else if (a.Recurrence is not null) { a.EndUtc = (a.StartUtc = Utc(a.Subject)).AddMinutes(15); a.ClockLength = null; }
    }

    public enum Kind { Single, Date, Changed, First }
    public static TheoryData<string, string, Kind> All()
    {
        var all = new TheoryData<string, string, Kind>();
        foreach (Kind kind in Enum.GetValues<Kind>())
            foreach (var (zone, here) in new[] { (Paris, Paris), (York, York), (Sydney, Sydney), (Paris, York), (York, Paris), (Sydney, Paris) }) all.Add(zone, here, kind);
        return all;
    }

    internal static (string Source, Dictionary<string, List<DateTime>> Wanted) Items(string zone, Kind kind)
    {
        var text = new StringBuilder(); var wanted = new Dictionary<string, List<DateTime>>();
        foreach (DateTime at in Moments(zone))
        {
            DateTime clock = Clock(at, zone);
            // A series has the first of two hours.
            if (kind != Kind.Single && Outlook(clock, zone) != at) continue;
            DateTime first = clock.AddDays(kind == Kind.First ? 0 : -2), begins = Outlook(first, zone);
            string name = kind.ToString().ToLowerInvariant() + Text(kind == Kind.Single ? at : begins);
            List<DateTime> dates = kind == Kind.Single ? [at] : Enumerable.Range(0, 4).Select(i => Outlook(first.AddDays(i), zone)).ToList();
            text.Append(kind == Kind.Single ? Item(zone, clock, name) : Item(zone, first, name, "RRULE:FREQ=DAILY;COUNT=4\n"));
            if (kind == Kind.Changed)
            {
                // The day before in the same week is moved to a time near the change, and the one near the change to noon.
                DateTime moved = clock.Date.AddHours(12);
                text.Append(Item(zone, moved, name, $"RECURRENCE-ID;TZID={zone}:{Text(clock)}\n"));
                dates[2] = Outlook(moved, zone);
            }
            wanted[name] = dates.Order().ToList();
        }
        return (text.ToString(), wanted);
    }

    [Theory]
    [MemberData(nameof(All))]
    public void EveryTimeIsRightBeforeAndAfterARestart(string zone, string here, Kind kind)
    {
        ItemZone.Here = ItemZone.OfRow(here)!;
        var (source, wanted) = Items(zone, kind);
        CalendarLoop.Result back = CalendarLoop.Run(source, AsInOutlook);
        Assert.DoesNotContain("calendar-hour-wrong", back.Codes);
        Assert.DoesNotContain("calendar-hour-later", back.Codes);
        if (kind != Kind.Changed) Assert.Contains("calendar-time-without-zone", back.Codes);     // there only a name is in such an hour
        IsShown(back, wanted, here, 20);
    }

    private static void IsShown(CalendarLoop.Result back, Dictionary<string, List<DateTime>> wanted, string here, int minutes, bool later = true, Func<DateTime, DateTime>? endOf = null)
    {
        endOf ??= d => d.AddMinutes(15);
        var wrong = new List<string>();
        var items = back.Events.GroupBy(e => e.First("SUMMARY")!).ToDictionary(g => g.Key, g => g.ToList());
        Assert.Equal(wanted.Count, items.Count);
        foreach (var (name, dates) in wanted)
            foreach (bool sameName in new[] { true, false })
                foreach (var (restarts, repaired, strict) in new[] { (0, false, false), (1, false, false), (2, false, false), (0, true, false), (1, true, false), (0, true, true) })
                {
                    if (repaired && !later) continue;
                    var should = dates.Select(d => (Clock(d, here), Clock(endOf(d), here), d.AddMinutes(-minutes))).Order().ToList();
                    var shown = new Reader(here, sameName, repaired, strict).Shows(items[name], restarts);
                    if (!shown.SequenceEqual(should)) wrong.Add($"{name} restarts {restarts} {sameName} repaired {repaired} strict {strict}: {string.Join(", ", shown.Except(should))} for {string.Join(", ", should.Except(shown))}\n{string.Join("\n", items[name].SelectMany(e => e.Lines.Where(l => Ics.NameOf(l) is "DTSTART" or "DTEND" or "DUE" or "RECURRENCE-ID" or "RRULE" or "EXDATE")))}");
                }
        Assert.True(wrong.Count == 0, $"{wrong.Count}\n" + string.Join("\n", wrong.Take(6)));
    }

    /// <summary>Dates that go over the change, or end in the hour that comes twice or never. Outlook gives each the hours of the clock.</summary>
    [Theory]
    [InlineData(Paris, Paris, 75)]
    [InlineData(York, York, 75)]
    [InlineData(Sydney, Sydney, 75)]
    [InlineData(Paris, York, 75)]
    [InlineData(York, Paris, 75)]
    [InlineData(Sydney, Paris, 75)]
    [InlineData(Paris, Paris, 600)]
    [InlineData(York, York, 600)]
    [InlineData(Sydney, Sydney, 600)]
    public void EachDateOfASeriesHasTheLengthOfTheClock(string zone, string here, int minutes)
    {
        ItemZone.Here = ItemZone.OfRow(here)!;
        DateTime End(DateTime d) => Outlook(Clock(d, zone).AddMinutes(minutes), zone);
        foreach (Kind kind in new[] { Kind.Date, Kind.First })
        {
            var (source, wanted) = Items(zone, kind);
            CalendarLoop.Result back = CalendarLoop.Run(source, a =>
            {
                AsInOutlook(a);
                a.EndUtc = End(a.StartUtc);
                a.ClockLength = a.EndUtc - a.StartUtc == TimeSpan.FromMinutes(minutes) ? null : TimeSpan.FromMinutes(minutes);
            });
            IsShown(back, wanted, here, 20, endOf: End);
        }
    }

    /// <summary>
    /// A number of dates over the hour that never is. Outlook and Thunderbird count that date and RFC 5545 does not, so it would have one more
    /// at the end. The last date says the same to all, and the number comes back with the import.
    /// </summary>
    [Theory]
    [InlineData(Paris, Paris, 2)]
    [InlineData(York, York, 2)]
    [InlineData(Sydney, Sydney, 2)]
    [InlineData(Paris, York, 2)]
    [InlineData(York, Paris, 2)]
    [InlineData(Sydney, Paris, 2)]
    [InlineData(Paris, Paris, 3)]
    [InlineData(York, York, 3)]
    [InlineData(Sydney, Sydney, 3)]
    public void ANumberOfDatesOverTheHourThatNeverIs(string zone, string here, int before)
    {
        ItemZone.Here = ItemZone.OfRow(here)!;
        DateTime day = DateTimeZoneProviders.Tzdb[zone].GetZoneIntervals(Instant.FromUtc(2027, 1, 20, 0, 0), Instant.FromUtc(2027, 12, 1, 0, 0)).Skip(1).Where(i => i.Savings > Offset.Zero).Select(i => Clock(i.Start.ToDateTimeUtc(), zone).Date).First();
        string source = ""; var wanted = new Dictionary<string, List<DateTime>>();
        foreach (int minute in new[] { 0, 30 })
        {
            // With 3 the last date is the one that never is.
            DateTime first = day.AddDays(-before).AddMinutes(120 + minute);
            string name = "count" + Text(Outlook(first, zone));
            source += Item(zone, first, name, "RRULE:FREQ=DAILY;COUNT=4\n");
            wanted[name] = Enumerable.Range(0, 4).Select(i => Outlook(first.AddDays(i), zone)).ToList();
        }
        CalendarLoop.Result back = CalendarLoop.Run(source, AsInOutlook);
        IsShown(back, wanted, here, 20);
        Assert.All(CalendarLoop.Taken(back.Text).Where(t => t.Contains("RRULE")), t => Assert.Contains("COUNT=4", t));
    }

    /// <summary>What nobody changed in Outlook comes back with the lines that it had, whatever form they have in between.</summary>
    [Theory]
    [MemberData(nameof(All))]
    public void TheExactLinesComeBack(string zone, string here, Kind kind)
    {
        ItemZone.Here = ItemZone.OfRow(here)!;
        string source = Items(zone, kind).Source;
        CalendarLoop.Result back = CalendarLoop.Run(source);
        if (kind != Kind.Date) Assert.Contains(SafeTimes.Key, back.Text);     // the dates of a series of Thunderbird are not stored
        Assert.Equal(CalendarLoop.Taken(source), CalendarLoop.Taken(back.Text));
    }

    /// <summary>What was made in Outlook has the same moments when it is in Outlook again, also in the first of two equal hours.</summary>
    [Theory]
    [MemberData(nameof(All))]
    public void TheMomentsOfOutlookComeBack(string zone, string here, Kind kind)
    {
        ItemZone.Here = ItemZone.OfRow(here)!;
        var (source, wanted) = Items(zone, kind);
        CalendarLoop.Result back = CalendarLoop.Run(source, AsInOutlook), again = CalendarLoop.Run(back.Text.Split("CALNAME:Home\r\n")[^1].Replace("END:VCALENDAR\r\n", ""));
        IsShown(again, wanted, here, 20, later: false);     // as the items of Thunderbird itself, a reminder counts on the clock
    }

    /// <summary>A change in Thunderbird counts, and then the old time is nowhere.</summary>
    [Fact]
    public void ATimeThatWasChangedInThunderbirdStays()
    {
        ItemZone.Here = ItemZone.OfRow(Paris)!;
        CalendarLoop.Result back = CalendarLoop.Run(Item(Paris, new(2026, 10, 25, 2, 30, 0), "a"));
        Assert.Contains("DTSTART:20261025T023000\r\n", back.Text);
        string one = Assert.Single(CalendarLoop.Taken(back.Text.Replace("DTSTART:20261025T023000", "DTSTART:20261025T013000"))), other = Assert.Single(CalendarLoop.Taken(back.Text));
        Assert.Contains("floating", one);
        Assert.DoesNotContain("Paris", one);
        Assert.DoesNotContain("floating", other);
        Assert.DoesNotContain(SafeTimes.Key, one + other);
    }

    /// <summary>A hidden line that is damaged, or that somebody made up, says nothing.</summary>
    [Theory]
    [InlineData("S=99999999T999999Z/20260101T090000Z/UTC")]
    [InlineData("S=x20260329T030000/20260329T010000Z/Europe%2FParis")]
    [InlineData("S=20260329T030000/20269999T010000Z/Europe%2FParis")]
    [InlineData("S=20260329T030000/00010101T000000Z/Europe%2FParis")]
    [InlineData("S=20260329T030000/99991231T235959Z/Europe%2FParis")]
    [InlineData("S=20260329T030000/20260329T010000Z/%ZZ")]
    [InlineData("S=20260329T030000/20260329T010000Z/")]
    [InlineData("S=20260329T030000//Europe%2FParis")]
    [InlineData("S=/20260329T010000Z/Europe%2FParis")]
    [InlineData("E=99999999T999999Z/20260101T090000Z/UTC")]
    [InlineData("E=20260329T031500x/20260329T011500Z/Europe%2FParis")]
    [InlineData("A=20269999T999999Z/TRIGGER%3A-PT15M")]
    [InlineData("A=20260329T004000Z/%ZZ")]
    [InlineData("A=20260329T004000Z/")]
    [InlineData("R=RRULE%3AFREQ%3DDAILY%3BCOUNT%3D4/%ZZ", true)]
    [InlineData("R=RRULE%3AFREQ%3DDAILY%3BCOUNT%3D4/", true)]
    [InlineData("R=RRULE%3AFREQ%3DDAILY%3BCOUNT%3D4/RRULE%3AFREQ%3DNEVER", true)]
    [InlineData("R=RRULE%3AFREQ%3DDAILY%3BCOUNT%3D4/RRULE%3AFREQ%3DDAILY%0D%0ASUMMARY%3Ab", true)]
    [InlineData("R=/RRULE%3AFREQ%3DDAILY", true)]
    [InlineData("D=20269999T999999")]
    [InlineData("D=20260329T030000Z|U=a")]
    [InlineData("D=20260329T030000|U=%ZZ")]
    [InlineData("D=20260329T030000|U=")]
    [InlineData("D=00010101T000000|U=b")]
    [InlineData("D=20260329T030000|Z=%ZZ")]
    [InlineData("D=99991231T235959|Z=Europe%2FParis")]
    [InlineData("N=")]
    [InlineData("N")]
    [InlineData("=|||S|%ZZ=%ZZ")]
    [InlineData("")]
    public void AHiddenLineThatIsWrongSaysNothing(string said, bool valid = false)
    {
        // In a rule only what is said of the rule is wrong, and the time beside it is right.
        string time = valid ? "S=20260329T030000/20260329T010000Z/Europe%2FParis|" : "";
        string one = Item(Paris, new(2026, 3, 29, 3, 0, 0), "a").Replace(";TZID=Europe/Paris", ""), other = Item(Paris, new(2026, 6, 1, 9, 0, 0), "b", "RRULE:FREQ=DAILY;COUNT=4\n");
        string changed = Item(Paris, new(2026, 6, 2, 12, 0, 0), "b", "RECURRENCE-ID;TZID=Europe/Paris:20260602T090000\n");
        foreach (string item in new[] { one, one.Replace("BEGIN:VALARM", "RRULE:FREQ=DAILY;COUNT=4\nBEGIN:VALARM"), changed })
        {
            string With(string line) => (item + other).Replace("SUMMARY:" + (item == changed ? "b\nDTSTART;TZID=Europe/Paris:20260602T120000" : "a"), line + "SUMMARY:" + (item == changed ? "b\nDTSTART;TZID=Europe/Paris:20260602T120000" : "a"));
            string plain = With(time.Length == 0 ? "" : $"{SafeTimes.Key}:{time[..^1]}\n");
            Assert.Equal(CalendarLoop.Taken(plain), CalendarLoop.Taken(With($"{SafeTimes.Key}:{time}{said}\n")));
        }
    }

    /// <summary>A rule with a time that is none stays as it is written, both ways.</summary>
    [Theory]
    [InlineData("RRULE:FREQ=DAILY;UNTIL=20269999T999999Z")]
    [InlineData("RRULE:FREQ=DAILY;UNTIL=20269999T999999")]
    [InlineData("RRULE:FREQ=DAILY;COUNT=4\nEXDATE:20269999T999999Z")]
    [InlineData("RRULE:FREQ=DAILY;COUNT=4\nEXDATE:00010101T000000")]
    [InlineData("RRULE:FREQ=DAILY;COUNT=4\nEXDATE;TZID=Europe/Paris:20269999T999999")]
    [InlineData("RRULE:FREQ=DAILY;COUNT=4\nEXDATE;TZID=America/New_York:20269999T999999")]
    public void ATimeInARuleThatIsNoneStays(string rules)
    {
        ItemZone.Here = ItemZone.OfRow(Paris)!;
        string file = Item(Paris, new(2026, 3, 29, 3, 0, 0), "a", rules + "\n").Replace(";TZID=Europe/Paris:20260329", ":20260329");
        string back = string.Concat(CalendarLoop.Taken(file.Replace("SUMMARY:", $"{SafeTimes.Key}:S=20260329T030000/20260329T010000Z/Europe%2FParis\nSUMMARY:")));
        foreach (string rule in rules.Split('\n')) Assert.Contains(rule[rule.LastIndexOf(':')..], back);
        Assert.Contains("1774746000000000 Europe/Paris", back);

        var item = new ExportedItem { Uid = "a", Start = new(2026, 3, 29, 1, 0, 0, DateTimeKind.Utc), Clock = new(ItemClock.Form.Zoned, ItemZone.OfRow(Paris), Paris), Rules = [.. rules.Split('\n')] };
        SafeTimes.Apply(item, new ItemZones());
        Assert.Equal(ItemClock.Form.Floating, item.Clock.Kind);
        foreach (string rule in rules.Split('\n')) Assert.Contains(item.Rules, r => r.EndsWith(rule[(rule.LastIndexOf(':') + 1)..], StringComparison.Ordinal));
    }

    /// <summary>A line with the zone in a wrong hour does not pass the check of the finished file.</summary>
    [Theory]
    [InlineData(York, "20260307T210000")]
    [InlineData(York, "20261031T220000")]
    [InlineData(Paris, "20260329T030000")]
    [InlineData(Sydney, "20260405T100000")]
    [InlineData(Sydney, "20261004T113000")]
    public void TheCheckFindsALineWithAZoneInSuchAnHour(string zone, string clock)
    {
        ItemZone.Here = ItemZone.OfRow(zone)!;
        DateTime at = DateTime.ParseExact(clock, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
        string single = Item(zone, at, "a"), series = Item(zone, at, "a", "RRULE:FREQ=DAILY;COUNT=4\n");
        foreach (string source in new[] { single, series })
        {
            Assert.True(ClockChangeTests.Holds(source, a => a.Mark = null, null));
            Assert.False(ClockChangeTests.Holds(source, a => a.Mark = null, t => t.Replace("DTSTART:" + clock, $"DTSTART;TZID={zone}:{clock}").Replace("DTEND:" + Text(at.AddMinutes(15)), $"DTEND;TZID={zone}:{Text(at.AddMinutes(15))}")));
            Assert.False(ClockChangeTests.Holds(source, a => a.Mark = null, t => t.Replace("DTSTART:" + clock, "DTSTART:" + Text(at.AddMinutes(30)))));
        }
        // The name of a date, which Thunderbird would not find any more.
        string before = Item(zone, at.AddDays(-2), "a", "RRULE:FREQ=DAILY;COUNT=4\n") + Item(zone, at.Date.AddHours(17), "a", $"RECURRENCE-ID;TZID={zone}:{clock}\n");
        Assert.True(ClockChangeTests.Holds(before, a => a.Mark = null, null));
        Assert.False(ClockChangeTests.Holds(before, a => a.Mark = null, t => Regex.Replace(t, "RECURRENCE-ID:[0-9TZ]+", $"RECURRENCE-ID;TZID={zone}:{clock}")));
    }

    /// <summary>A task with a time that was changed in Outlook.</summary>
    [Theory]
    [InlineData(Paris)]
    [InlineData(York)]
    [InlineData(Sydney)]
    public void EveryTimeOfATaskIsRight(string zone)
    {
        ItemZone.Here = ItemZone.OfRow(zone)!;
        CalendarLoop.Result back = Tasks(zone);
        Assert.Contains("calendar-time-without-zone", back.Codes);
        // A time of a day that the task has twice is a midnight, and Outlook has no time then.
        ArePartlyShown(back, Moments(zone).Where(m => Clock(m, zone).TimeOfDay != default && Clock(m.AddMinutes(15), zone).TimeOfDay != default).ToDictionary(m => "task" + Text(m), m => new List<DateTime> { m }), zone);
    }
    internal static CalendarLoop.Result Tasks(string zone)
    {
        List<DateTime> moments = Moments(zone);
        string source = string.Concat(moments.Select(m => $"BEGIN:VTODO\nUID:task{Text(m)}\nSUMMARY:task{Text(m)}\nDTSTART;VALUE=DATE:20260601\nDUE;VALUE=DATE:20260601\nEND:VTODO\n"));
        return CalendarLoop.Run(source, beforeTask: t => t.Mark = t.Mark! with { Here = zone }, edit: (file, folder) =>
        {
            PropertyID Id(int id, Guid set) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, set));
            for (int i = 0; i < moments.Count; i++)
            {
                MessageObject note = folder.GetMessage(i);
                DateTime start = Utc(note.Subject), end = start.AddMinutes(15);
                foreach (var (task, common, at) in new[] { (0x8104, 0x8516, start), (0x8105, 0x8517, end) })
                {
                    note.PC.SetDateTimeProperty(Id(task, PropertySetGuid.PSETID_Task), DateTime.SpecifyKind(Clock(at, zone), DateTimeKind.Utc));
                    note.PC.SetDateTimeProperty(Id(common, PropertySetGuid.PSETID_Common), at);
                }
                note.PC.SetBooleanProperty(Id(0x8503, PropertySetGuid.PSETID_Common), true);
                foreach (int id in new[] { 0x8502, 0x8560 }) note.PC.SetDateTimeProperty(Id(id, PropertySetGuid.PSETID_Common), start.AddMinutes(-20));
                note.SaveChanges();
            }
        });
    }
    /// <summary>The items of these names only.</summary>
    private static void ArePartlyShown(CalendarLoop.Result back, Dictionary<string, List<DateTime>> wanted, string here)
    {
        List<Ics> known = back.Events.Where(e => wanted.ContainsKey(e.First("SUMMARY")!)).ToList();
        IsShown(back with { Text = "BEGIN:VCALENDAR\n" + string.Concat(known.Select(Whole)) + "END:VCALENDAR\n" }, wanted, here, 20);
        static string Whole(Ics e) => $"BEGIN:{e.Kind}\n{string.Concat(e.Lines.Select(l => l + "\n"))}{string.Concat(e.Parts.Select(Whole))}END:{e.Kind}\n";
    }
}
