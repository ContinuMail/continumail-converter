// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Calendar;

/// <summary>Reminders, cancelled items and the values that Outlook has no field for. The expected results are what Outlook 16 stores itself.</summary>
public class CalendarExtrasTests
{
    private static readonly DateTime Start = new(2027, 6, 10, 8, 0, 0, DateTimeKind.Utc);
    private static long Micros(DateTime t) => (t - DateTime.UnixEpoch).Ticks / 10;
    private static RawProperty Prop(string key, string value) => new(key, Encoding.UTF8.GetBytes(value), null, null);
    private static RawSideText Alarm(string trigger, string action = "DISPLAY") => new($"BEGIN:VALARM\r\nACTION:{action}\r\nTRIGGER{trigger}\r\nEND:VALARM\r\n");

    private static (AppointmentRecord Item, string[] Codes) Event(Action<RawEvent> change)
    {
        var e = new RawEvent { Id = "e", Title = "E", EventStart = Micros(Start), EventStartTz = "UTC", EventEnd = Micros(Start.AddHours(1)), EventEndTz = "UTC" };
        change(e);
        AppointmentRecord item = CalendarEventMapper.Map(new RawEventGroup { Master = e }, out var warnings)!;
        return (item, warnings.Classified().Select(w => w.Code).ToArray());
    }
    private static (TaskRecord Item, string[] Codes) Todo(Action<RawTodo> change, params RawTodo[] overrides)
    {
        var t = new RawTodo { Id = "t", Title = "T", TodoDue = Micros(Start.Date), TodoDueTz = "floating", Flags = 8 };
        change(t);
        var group = new RawTodoGroup { Master = t }; group.Overrides.AddRange(overrides);
        TaskRecord item = CalendarTaskMapper.Map(group, out var warnings)!;
        return (item, warnings.Classified().Select(w => w.Code).ToArray());
    }

    [Fact]
    public void A_reminder_at_the_start_is_one_of_zero_minutes()
    {
        var (item, codes) = Event(e => e.Alarms.Add(Alarm(":PT0S")));
        Assert.Equal((true, 0, (DateTime?)null), (item.ReminderSet, item.ReminderMinutesBefore, item.ReminderSignalUtc));
        Assert.Empty(codes);
        Assert.Null(item.Body);
    }

    [Fact]
    public void A_reminder_after_the_start_comes_at_its_time_and_is_reported()
    {
        var (item, codes) = Event(e => e.Alarms.Add(Alarm(":PT10M")));
        Assert.Equal((true, 0, Start.AddMinutes(10)), (item.ReminderSet, item.ReminderMinutesBefore, item.ReminderSignalUtc));
        Assert.Contains("reminder-after-start", codes);
        Assert.Contains(new UserField("Reminder", "10 minutes after the start"), item.UserFields);
        Assert.Null(item.Body);
    }

    [Fact]
    public void A_reminder_that_counts_from_the_end_keeps_its_moment()
    {
        var (item, codes) = Event(e => e.Alarms.Add(Alarm(";RELATED=END:-PT90M")));
        Assert.Equal((true, 30), (item.ReminderSet, item.ReminderMinutesBefore));
        Assert.Empty(codes);
    }

    [Theory]
    [InlineData(-10, true)]     // answered before the reminder came
    [InlineData(5, false)]
    public void A_reminder_that_was_closed_stays_closed(int minutesAfter, bool on)
    {
        var (item, _) = Event(e => { e.Alarms.Add(Alarm(":-PT15M")); e.AlarmLastAck = Micros(Start.AddMinutes(-15 + minutesAfter)); });
        Assert.Equal((on, 15), (item.ReminderSet && !item.ReminderDone, item.ReminderMinutesBefore));
    }

    [Fact]
    public void A_reminder_that_was_put_off_comes_at_the_later_time()
    {
        var (item, _) = Event(e => { e.Alarms.Add(Alarm(":-PT15M")); e.AlarmLastAck = Micros(Start.AddMinutes(-14)); e.Properties.Add(Prop("X-MOZ-SNOOZE-TIME", "20270610T075500Z")); });
        Assert.Equal((false, Start.AddMinutes(-5)), (item.ReminderDone, item.ReminderSignalUtc));
        Assert.Empty(item.UserFields);
    }

    [Fact]
    public void Outlook_gets_the_earliest_open_reminder_and_the_others_are_kept()
    {
        var (item, codes) = Event(e => { e.Alarms.AddRange(new[] { Alarm(":-PT5M"), Alarm(":-P1D"), Alarm(":-PT1H"), Alarm(":-PT30M", "EMAIL") }); e.AlarmLastAck = Micros(Start.AddHours(-3)); });
        Assert.Equal(60, item.ReminderMinutesBefore);
        Assert.Equal(new[] { "ACTION:EMAIL\r\nTRIGGER:-PT30M", "ACTION:DISPLAY\r\nTRIGGER:-PT5M", "ACTION:DISPLAY\r\nTRIGGER:-P1D" }, item.UserFields.Where(f => f.Name == "Reminder").Select(f => f.Value));
        Assert.Contains("alarms-truncated", codes);
    }

    /// <summary>Seen in Outlook 16: with the time of the first date it switches off the reminder of the whole series. Its own series have the next date.</summary>
    [Theory]
    [InlineData(-1.0, 0)]             // before the first
    [InlineData(1.5, 2)]
    [InlineData(1.995, 3)]            // the one of the third date has just rung
    [InlineData(30.0, 0)]             // over: as it was
    public void A_series_reminds_of_the_next_date_to_come(double days, int next)
    {
        CalendarEventMapper.UtcNow = Start.AddDays(days);
        var (item, _) = Event(e => { e.Alarms.Add(Alarm(":-PT15M")); e.Recurrence.Add(new RawSideText("RRULE:FREQ=DAILY;COUNT=5")); });
        Assert.Equal((true, false, 15), (item.ReminderSet, item.ReminderDone, item.ReminderMinutesBefore));
        Assert.Equal(next == 0 ? null : Start.AddDays(next).AddMinutes(-15), item.ReminderSignalUtc);
    }

    /// <summary>Thunderbird takes the time off the clock (addDuration in its Ical.sys.mjs): a day before 09:00 is 09:00, also when the night has 23 or 25 hours.</summary>
    [Theory]
    [InlineData("2027-03-28 07:00", ":-P1D", "2027-03-27 08:00")]
    [InlineData("2027-10-31 08:00", ":-P1D", "2027-10-30 07:00")]
    [InlineData("2027-10-31 08:00", ";RELATED=END:-PT25H", "2027-10-30 07:00")]
    [InlineData("2027-03-28 01:10", ":-PT15M", "2027-03-28 00:55")]      // 02:55 is no time on that day
    [InlineData("2027-03-29 07:00", ":-P1D", "2027-03-28 07:00")]
    public void A_reminder_counts_on_the_clock(string start, string trigger, string rings)
    {
        static DateTime Utc(string t) => DateTime.Parse(t, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
        const string zone = "Europe/Copenhagen";
        var (item, codes) = Event(e => { e.EventStart = Micros(Utc(start)); e.EventEnd = Micros(Utc(start).AddHours(1)); e.EventStartTz = e.EventEndTz = zone; e.Alarms.Add(Alarm(trigger)); });
        Assert.Equal(Utc(rings), item.ReminderSignalUtc ?? item.StartUtc.AddMinutes(-item.ReminderMinutesBefore));
        Assert.Equal((int)(Utc(start) - Utc(rings)).TotalMinutes, item.ReminderMinutesBefore);
        Assert.Empty(codes);
        var (task, _) = Todo(t => { t.TodoEntry = Micros(Utc(start)); t.TodoDue = Micros(Utc(start).AddHours(1)); t.TodoEntryTz = t.TodoDueTz = zone; t.Alarms.Add(Alarm(trigger)); });
        Assert.Equal(Utc(rings), task.ReminderTime!.Value.UtcDateTime);
    }

    /// <summary>A birthday stands in the calendar from the year of the birth.</summary>
    [Theory]
    [InlineData("YEARLY", 1948, 2026)]
    [InlineData("YEARLY", 1970, 2026)]
    [InlineData("WEEKLY", 1950, 2026)]
    public void A_series_that_began_very_long_ago_reminds_of_its_next_date(string every, int year, int now)
    {
        CalendarEventMapper.UtcNow = new DateTime(now, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        DateTime first = new(year, 6, 10, 8, 0, 0, DateTimeKind.Utc);
        var (item, _) = Event(e => { e.EventStart = Micros(first); e.EventEnd = Micros(first.AddHours(1)); e.Alarms.Add(Alarm(":-PT15M")); e.Recurrence.Add(new RawSideText($"RRULE:FREQ={every}")); });
        Assert.InRange(item.ReminderSignalUtc ?? first, CalendarEventMapper.UtcNow, new DateTime(now, 6, 10, 7, 45, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void A_date_that_was_put_off_until_a_time_that_is_over_is_in_a_field()
    {
        CalendarEventMapper.UtcNow = Start.AddDays(2).AddHours(1);
        var (item, _) = Event(e => { e.Alarms.Add(Alarm(":-PT15M")); e.Recurrence.Add(new RawSideText("RRULE:FREQ=DAILY;COUNT=5")); e.Properties.Add(Prop($"X-MOZ-SNOOZE-TIME-{Micros(Start)}", $"{Start.AddMinutes(20):yyyyMMdd'T'HHmmss'Z'}")); });
        Assert.Equal(Start.AddDays(3).AddMinutes(-15), item.ReminderSignalUtc);
        Assert.Contains(item.UserFields, f => f.Name == "Reminder put off" && f.Value.Contains($"{Start.AddMinutes(20):yyyyMMdd'T'HHmmss'Z'}"));
    }

    /// <summary>The number is one of microseconds. With any other the event was lost.</summary>
    [Theory]
    [InlineData("18\u0661")]
    [InlineData("253402300800000000")]       // the first after the year 9999, and the last before the year 1
    [InlineData("-62135596800000001")]
    [InlineData("-99999999999999999")]
    [InlineData("9223372036854775807")]
    [InlineData("99999999999999999999")]
    public void A_date_with_a_number_that_is_no_time_is_not_put_off(string number)
    {
        foreach (string rule in new[] { "", "RRULE:FREQ=DAILY;COUNT=5" })
        {
            var (item, _) = Event(e => { e.Alarms.Add(Alarm(":-PT15M")); if (rule.Length > 0) e.Recurrence.Add(new RawSideText(rule)); e.Properties.Add(Prop($"X-MOZ-SNOOZE-TIME-{number}", $"{Start.AddMinutes(20):yyyyMMdd'T'HHmmss'Z'}")); });
            Assert.Equal((true, 15), (item.ReminderSet, item.ReminderMinutesBefore));
            Assert.DoesNotContain(item.UserFields, f => f.Name == "Reminder put off");
            Assert.Equal(["X-MOZ-SNOOZE-TIME"], MissingOfEvent(Prop($"X-MOZ-SNOOZE-TIME-{number}", $"{Start.AddMinutes(20):yyyyMMdd'T'HHmmss'Z'}"), rule.Length > 0 ? new RawSideText(rule) : null));
        }
        Assert.NotNull(Todo(t => { t.Alarms.Add(Alarm(":-PT15M")); t.Properties.Add(Prop($"X-MOZ-SNOOZE-TIME-{number}", $"{Start.AddMinutes(20):yyyyMMdd'T'HHmmss'Z'}")); }).Item);
    }

    /// <summary>A field says to which date of the calendar the time belongs, for a series and for an item of its own.</summary>
    [Theory]
    [InlineData("99999999999999999", "51381116T094639")]
    [InlineData("253402300799999999", "99991231T235959")]
    [InlineData("-62135596800000000", "00010101T000000")]
    public void A_date_that_is_far_away_is_still_a_time(string number, string clock)
    {
        RawProperty put = Prop($"X-MOZ-SNOOZE-TIME-{number}", $"{Start.AddMinutes(20):yyyyMMdd'T'HHmmss'Z'}");
        var field = new UserField("Reminder put off", $"{clock}: {Start.AddMinutes(20):yyyyMMdd'T'HHmmss'Z'}");
        var daily = new RawSideText("RRULE:FREQ=DAILY;COUNT=5");
        foreach (RawSideText? rule in new[] { null, daily })
        {
            Assert.Contains(field, Event(e => { e.Alarms.Add(Alarm(":-PT15M")); if (rule is not null) e.Recurrence.Add(rule); e.Properties.Add(put); }).Item.UserFields);
            Assert.Contains(field, Todo(t => { t.Alarms.Add(Alarm(":-PT15M")); if (rule is not null) t.Recurrence.Add(rule); t.Properties.Add(put); }).Item.UserFields);
            Assert.Empty(MissingOfEvent(put, rule));
        }
    }

    /// <summary>Outlook has one time for the reminder of a task. One that was put off under the name of a date is named in the report when it is in no place.</summary>
    [Theory]
    [InlineData("-1812614400000000", false, false)]      // the start of the task itself, in a field
    [InlineData("-1812700800000000", false, false)]
    [InlineData("-18\u0661", false, true)]
    [InlineData("-18\u0661", true, true)]
    [InlineData("-abc", true, true)]
    [InlineData("-1812614400000000", true, false)]       // the reminder of the series
    [InlineData("-1812700800000000", true, false)]       // in a field
    [InlineData("", false, false)]
    [InlineData("", true, false)]                        // no date of the series, in a field
    public void A_task_that_was_put_off_has_the_time_or_a_warning(string number, bool repeats, bool named)
    {
        foreach (bool answered in new[] { false, true })
        {
            var t = new RawTodo { Id = "t", Title = "T", TodoEntry = Micros(Start), TodoEntryTz = "UTC", TodoDue = Micros(Start.AddHours(1)), TodoDueTz = "UTC", AlarmLastAck = answered ? Micros(Start.AddMinutes(30)) : null };
            t.Alarms.Add(Alarm(":-PT15M")); t.Properties.Add(Prop("X-MOZ-SNOOZE-TIME" + number, $"{Start.AddMinutes(20):yyyyMMdd'T'HHmmss'Z'}"));
            if (repeats) t.Recurrence.Add(new RawSideText("RRULE:FREQ=DAILY;COUNT=5"));
            var group = new RawTodoGroup { Master = t };
            TaskRecord item = CalendarTaskMapper.Map(group, out var warnings)!;
            // A time that was answered later is over, and nobody misses it.
            string[] missing = named && !answered ? ["X-MOZ-SNOOZE-TIME"] : [];
            Assert.Equal(missing, ItemInventory.Missing(group, item.Others.Prepend(item).ToList(), warnings.Classified().Select(w => w.Code).ToHashSet()));
        }
    }

    [Fact]
    public void A_series_that_was_put_off_as_a_whole_has_the_time_in_a_field()
    {
        RawProperty put = Prop("X-MOZ-SNOOZE-TIME", $"{Start.AddMinutes(20):yyyyMMdd'T'HHmmss'Z'}");
        var daily = new RawSideText("RRULE:FREQ=DAILY;COUNT=5");
        var (item, codes) = Event(e => { e.Alarms.Add(Alarm(":-PT15M")); e.Recurrence.Add(daily); e.Properties.Add(put); });
        Assert.Contains(new UserField("Reminder put off", $"whole series: {Start.AddMinutes(20):yyyyMMdd'T'HHmmss'Z'}"), item.UserFields);
        Assert.Equal(["values-in-user-fields"], codes);
        Assert.Empty(MissingOfEvent(put, daily));
        Assert.Empty(MissingOfEvent(put, null));
    }

    /// <summary>The check speaks up when the field is not there, also for a time before the reminder.</summary>
    [Theory]
    [InlineData(-30)]
    [InlineData(20)]
    public void A_series_without_the_field_for_the_time_of_the_whole_has_a_warning(int minutes)
    {
        RawProperty put = Prop("X-MOZ-SNOOZE-TIME", $"{Start.AddMinutes(minutes):yyyyMMdd'T'HHmmss'Z'}"); var daily = new RawSideText("RRULE:FREQ=DAILY;COUNT=5");
        var e = new RawEvent { Id = "e", Title = "E", EventStart = Micros(Start), EventStartTz = "UTC", EventEnd = Micros(Start.AddHours(1)), EventEndTz = "UTC" };
        var t = new RawTodo { Id = "t", Title = "T", TodoEntry = Micros(Start), TodoEntryTz = "UTC", TodoDue = Micros(Start.AddHours(1)), TodoDueTz = "UTC" };
        e.Alarms.Add(Alarm(":-PT15M")); e.Properties.Add(put); e.Recurrence.Add(daily); t.Alarms.Add(Alarm(":-PT15M")); t.Properties.Add(put); t.Recurrence.Add(daily);
        var events = new RawEventGroup { Master = e }; var tasks = new RawTodoGroup { Master = t };
        AppointmentRecord item = CalendarEventMapper.Map(events, out var said)!;
        item.UserFields = item.UserFields.Where(f => f.Name != "Reminder put off").ToList();
        Assert.Equal(["X-MOZ-SNOOZE-TIME"], ItemInventory.Missing(events, [item], said.Classified().Select(w => w.Code).ToHashSet()));
        TaskRecord task = CalendarTaskMapper.Map(tasks, out said)!;
        task.UserFields = task.UserFields.Where(f => f.Name != "Reminder put off").ToList();
        Assert.Equal(["X-MOZ-SNOOZE-TIME"], ItemInventory.Missing(tasks, [task], said.Classified().Select(w => w.Code).ToHashSet()));
    }

    /// <summary>A changed date without its series. Nothing is said of a time that the item has, and all of one that nobody can read.</summary>
    [Theory]
    [InlineData("", false)]
    [InlineData("-1812614400000000", false)]
    [InlineData("-1812700800000000", false)]
    [InlineData("-18\u0661", true)]
    [InlineData("-abc", true)]
    public void A_date_without_its_series_that_was_put_off_has_the_time_or_a_warning(string number, bool named)
    {
        RawProperty put = Prop("X-MOZ-SNOOZE-TIME" + number, $"{Start.AddMinutes(20):yyyyMMdd'T'HHmmss'Z'}");
        foreach (bool reminds in new[] { true, false })
        {
            var e = new RawEvent { Id = "e", Title = "E", EventStart = Micros(Start), EventStartTz = "UTC", EventEnd = Micros(Start.AddHours(1)), EventEndTz = "UTC", RecurrenceId = Micros(Start), RecurrenceIdTz = "UTC" };
            var t = new RawTodo { Id = "t", Title = "T", TodoEntry = Micros(Start), TodoEntryTz = "UTC", TodoDue = Micros(Start.AddHours(1)), TodoDueTz = "UTC", RecurrenceId = Micros(Start), RecurrenceIdTz = "UTC" };
            if (reminds) { e.Alarms.Add(Alarm(":-PT15M")); t.Alarms.Add(Alarm(":-PT15M")); }
            e.Properties.Add(put); t.Properties.Add(put);
            var events = new RawEventGroup(); events.Overrides.Add(e); var tasks = new RawTodoGroup(); tasks.Overrides.Add(t);
            string[] missing = named ? ["X-MOZ-SNOOZE-TIME"] : [];
            AppointmentRecord item = CalendarEventMapper.Map(events, out var said)!;
            Assert.Equal(missing, ItemInventory.Missing(events, [item], said.Classified().Select(w => w.Code).ToHashSet()));
            item.ReminderSignalUtc = null; item.UserFields = [];     // without the value the check speaks up
            Assert.Contains("X-MOZ-SNOOZE-TIME", ItemInventory.Missing(events, [item], said.Classified().Select(w => w.Code).ToHashSet()));
            TaskRecord task = CalendarTaskMapper.Map(tasks, out said)!;
            Assert.Equal(missing, ItemInventory.Missing(tasks, [task], said.Classified().Select(w => w.Code).ToHashSet()));
            task.ReminderSnoozedTo = null; task.UserFields = [];
            Assert.Contains("X-MOZ-SNOOZE-TIME", ItemInventory.Missing(tasks, [task], said.Classified().Select(w => w.Code).ToHashSet()));
        }
    }

    private static List<string> MissingOfEvent(RawProperty put, RawSideText? rule)
    {
        var e = new RawEvent { Id = "e", Title = "E", EventStart = Micros(Start), EventStartTz = "UTC", EventEnd = Micros(Start.AddHours(1)), EventEndTz = "UTC" };
        e.Alarms.Add(Alarm(":-PT15M")); e.Properties.Add(put);
        if (rule is not null) e.Recurrence.Add(rule);
        var group = new RawEventGroup { Master = e };
        AppointmentRecord item = CalendarEventMapper.Map(group, out var warnings)!;
        return ItemInventory.Missing(group, item.Others.Prepend(item).ToList(), warnings.Classified().Select(w => w.Code).ToHashSet());
    }

    [Fact]
    public void A_series_reminds_of_the_next_date_that_was_not_answered()
    {
        void Daily(RawEvent e) { e.Alarms.Add(Alarm(":-PT15M")); e.Recurrence.Add(new RawSideText("RRULE:FREQ=DAILY;COUNT=5")); }
        var (item, _) = Event(e => { Daily(e); e.AlarmLastAck = Micros(Start.AddDays(1)); });
        Assert.Equal((false, Start.AddDays(2).AddMinutes(-15)), (item.ReminderDone, item.ReminderSignalUtc));

        (item, _) = Event(e => { Daily(e); e.AlarmLastAck = Micros(Start.AddDays(1)); e.Properties.Add(Prop($"X-MOZ-SNOOZE-TIME-{Micros(Start.AddDays(1))}", "20270611T090000Z")); });
        Assert.Equal(new DateTime(2027, 6, 11, 9, 0, 0, DateTimeKind.Utc), item.ReminderSignalUtc);

        (item, _) = Event(e => { Daily(e); e.AlarmLastAck = Micros(Start.AddDays(9)); });
        Assert.True(item.ReminderDone);
    }

    [Theory]
    [InlineData("CANCELLED", null, 2, true, "event-cancelled")]
    [InlineData("TENTATIVE", null, 1, false, null)]
    [InlineData("CONFIRMED", "TRANSPARENT", 0, false, null)]
    [InlineData(null, null, 2, false, null)]
    public void States(string? status, string? transp, int busy, bool cancelled, string? code)
    {
        var (item, codes) = Event(e => { e.IcalStatus = status; e.Flags = 8; if (transp is not null) e.Properties.Add(Prop("TRANSP", transp)); });
        Assert.Equal((busy, cancelled), (item.BusyStatus, item.IsCancelled));
        Assert.Equal(code is null ? Array.Empty<string>() : new[] { code }, codes);
    }

    /// <summary>The PST has the whole value, and only Outlook shows it in another way or place. Nothing is missing, so the conversion is handed over with a named limitation.</summary>
    [Theory]
    [InlineData("event-cancelled")]
    [InlineData("alarms-truncated")]
    [InlineData("reminder-after-start")]
    [InlineData("reminder-at-fixed-time")]
    [InlineData("seconds-rounded")]
    [InlineData("event-end-clamped")]
    [InlineData("recurrence-end-added")]
    [InlineData("recurrence-cut-short", IssueOrigin.Converter)]      // dates are missing in Outlook
    [InlineData("attendee-duplicate-omitted", IssueOrigin.Notice)]    // the same line twice
    [InlineData("attendee-duplicate-omitted")]
    public void AKeptValueIsALimitation(string code, IssueOrigin origin = IssueOrigin.Destination)
    {
        var e = new RawEvent { Id = "e", Title = "E", EventStart = Micros(Start), EventStartTz = "UTC", EventEnd = Micros(Start.AddHours(1)), EventEndTz = "UTC" };
        const string bo = "ATTENDEE;CN=Bo;PARTSTAT=ACCEPTED:mailto:bo@example.com";
        switch (code)
        {
            case "event-cancelled": e.IcalStatus = "CANCELLED"; break;
            case "alarms-truncated": e.Alarms.Add(Alarm(":-PT5M")); e.Alarms.Add(Alarm(":-PT15M")); break;
            case "reminder-after-start": e.Alarms.Add(Alarm(":PT10M")); break;
            case "reminder-at-fixed-time": e.Recurrence.Add(new("RRULE:FREQ=DAILY;COUNT=3")); e.Alarms.Add(Alarm(";VALUE=DATE-TIME:20270610T070000Z")); break;
            case "seconds-rounded": e.EventStart += 5_000_000; e.Recurrence.Add(new("RRULE:FREQ=DAILY;COUNT=3")); break;
            case "event-end-clamped": e.EventEnd = Micros(Start.AddHours(-1)); break;
            case "recurrence-end-added": e.EventStart = Micros(new(2026, 3, 30, 9, 0, 0)); e.EventEnd = e.EventStart; e.Recurrence.Add(new("RRULE:FREQ=YEARLY;BYDAY=5MO;BYMONTH=3")); break;
            case "recurrence-cut-short": e.EventStart = Micros(new(2026, 3, 2, 9, 0, 0)); e.EventEnd = e.EventStart; e.Recurrence.Add(new("RRULE:FREQ=MONTHLY;INTERVAL=5;BYMONTH=1,2,4,5,7,8,10,11;BYMONTHDAY=4,5,8,16,21,22,23")); break;
            default: e.Attendees.Add(new(bo)); e.Attendees.Add(new(origin == IssueOrigin.Notice ? bo : bo.Replace("CN=Bo", "CN=Bo;ROLE=OPT-PARTICIPANT"))); break;
        }
        CalendarEventMapper.Map(new RawEventGroup { Master = e }, out var warnings);
        Assert.Equal(origin, Assert.Single(warnings.Classified(), w => w.Code == code).Origin);
    }

    [Fact]
    public void ACancelledTaskIsALimitation()
    {
        CalendarTaskMapper.Map(new RawTodoGroup { Master = new RawTodo { Id = "t", Title = "T", IcalStatus = "CANCELLED" } }, out var warnings);
        Assert.Equal(IssueOrigin.Destination, Assert.Single(warnings.Classified(), w => w.Code == "task-cancelled").Origin);
    }

    /// <summary>Outlook puts the word in front of a cancelled meeting itself. Without it nothing in the calendar says so.</summary>
    [Theory]
    [InlineData("Budget", "Canceled: Budget", "Budget")]
    [InlineData("", "Canceled: ", "")]
    [InlineData("Canceled: Budget", "Canceled: Budget", null)]
    [InlineData("cancelled:Budget", "cancelled:Budget", null)]
    [InlineData("Canceled orders", "Canceled: Canceled orders", "Canceled orders")]
    public void The_title_of_a_cancelled_event_says_so_and_its_own_title_is_kept(string title, string shown, string? kept)
    {
        var (item, codes) = Event(e => { e.Title = title; e.IcalStatus = "CANCELLED"; });
        Assert.Equal(shown, item.Subject);
        Assert.Equal(kept, item.UserFields.SingleOrDefault(f => f.Name == "Title")?.Value);
        Assert.Contains("event-cancelled", codes);
    }

    [Fact]
    public void A_long_title_of_a_cancelled_event_is_kept_once()
    {
        string title = new('x', 300);
        var (item, _) = Event(e => { e.Title = title; e.IcalStatus = "CANCELLED"; });
        Assert.Equal("Canceled: " + title, item.Subject);
        Assert.Equal(title, Assert.Single(item.UserFields, f => f.Name == "Title").Value);
    }

    [Fact]
    public void Values_without_a_field_are_kept_under_their_names_and_the_text_stays_as_it_was()
    {
        var (item, codes) = Event(e =>
        {
            foreach (var (k, v) in new[] { ("DESCRIPTION", "Own text"), ("URL", "https://example.com/x"), ("COMMENT", "c"), ("X-GOOGLE-CONFERENCE", "https://meet.example.com/a"), ("X-FOO", "bar"), ("X-MOZ-GENERATION", "3"), ("SEQUENCE", "2") }) e.Properties.Add(Prop(k, v));
            e.Relations.Add(new RawSideText("RELATED-TO;RELTYPE=PARENT:uid-æ"));
            e.Attendees.Add(new RawSideText("ORGANIZER;CN=Bo:mailto:bo@example.com"));
        });
        Assert.Equal("Own text", item.Body);
        Assert.Equal(new[] { "URL=https://example.com/x", "Comment=c", "Online meeting=https://meet.example.com/a", "X-FOO=bar", "Related to=RELATED-TO;RELTYPE=PARENT:uid-æ", "Organizer=Bo <bo@example.com>" }, item.UserFields.Select(f => $"{f.Name}={f.Value}"));
        Assert.Equal(new[] { "values-in-user-fields" }, codes);
    }

    /// <summary>Outlook shows the reminder of a changed date only when the series has the time of a next reminder, even one that is off.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_reminder_that_only_one_date_has_gives_the_series_its_time(bool answered)
    {
        var e = new RawEvent { Id = "e", Title = "E", EventStart = Micros(Start), EventStartTz = "UTC", EventEnd = Micros(Start.AddHours(1)), EventEndTz = "UTC", AlarmLastAck = answered ? Micros(Start.AddDays(3)) : null };
        e.Recurrence.Add(new("RRULE:FREQ=DAILY;COUNT=5"));
        DateTime day = Start.AddDays(2);
        var one = new RawEvent { Id = "e", Title = "E", RecurrenceId = Micros(day), RecurrenceIdTz = "UTC", EventStart = Micros(day.AddHours(2)), EventStartTz = "UTC", EventEnd = Micros(day.AddHours(3)), EventEndTz = "UTC", AlarmLastAck = e.AlarmLastAck };
        one.Alarms.Add(Alarm(":-PT20M"));
        var group = new RawEventGroup { Master = e }; group.Overrides.Add(one);
        AppointmentRecord item = CalendarEventMapper.Map(group, out _)!;
        Assert.False(item.ReminderSet);
        Assert.Equal((true, 20), (item.Exceptions.Single().ReminderSet, item.Exceptions.Single().ReminderMinutesBefore));
        Assert.Equal(answered ? null : day.AddHours(2).AddMinutes(-20), item.ReminderSignalUtc);
        var lines = ItemReadback.Expected(item);
        Assert.Contains("C8503=0", lines);
        Assert.Equal(!answered, lines.Any(l => l.StartsWith("C8560=")));
    }

    [Fact]
    public void A_cancelled_task_that_repeats_does_not_remind()
    {
        var (item, _) = Todo(t => { t.TodoDue = Micros(Start); t.TodoDueTz = "UTC"; t.Flags = 0; t.IcalStatus = "CANCELLED"; t.Alarms.Add(Alarm(":-PT15M")); t.Recurrence.Add(new("RRULE:FREQ=WEEKLY;COUNT=5")); });
        Assert.NotNull(item.Recurrence);
        Assert.False(item.ReminderSet);
    }

    [Fact]
    public void Every_date_of_a_task_has_its_own_time_in_the_fields()
    {
        var (item, _) = Todo(t => { t.TodoEntry = Micros(Start); t.TodoEntryTz = "UTC"; t.TodoDue = Micros(Start.AddHours(26)); t.TodoDueTz = "UTC"; t.Flags = 0; t.Recurrence.Add(new("RDATE:20270620T140000Z")); });
        static string Local(DateTime t) => TimeZoneInfo.ConvertTimeFromUtc(t, TimeZoneInfo.Local).ToString("yyyy-MM-dd HH:mm");
        string[] Times(TaskRecord r) => r.UserFields.Where(f => !f.Name.EndsWith(" zone", StringComparison.Ordinal)).Select(f => $"{f.Name}={f.Value}").ToArray();
        DateTime second = new(2027, 6, 20, 14, 0, 0, DateTimeKind.Utc);
        Assert.Equal(new[] { $"Start time={Local(Start)}", $"Due time={Local(Start.AddHours(26))}" }, Times(item));
        Assert.Equal(new[] { $"Start time={Local(second)}", $"Due time={Local(second.AddHours(26))}" }, Times(Assert.Single(item.Others)));
    }

    [Theory]
    [InlineData("REPEAT:3\r\nDURATION:PT5M\r\nDESCRIPTION:Bring the passport", true)]
    [InlineData("DESCRIPTION:Default Mozilla Description", false)]
    [InlineData("DESCRIPTION:E", false)]              // the title again
    public void The_text_of_the_reminder_is_kept(string lines, bool kept)
    {
        var (item, _) = Event(e => e.Alarms.Add(new($"BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-PT15M\r\n{lines}\r\nEND:VALARM\r\n")));
        Assert.Equal(15, item.ReminderMinutesBefore);
        Assert.Equal(kept ? new[] { $"Reminder=ACTION:DISPLAY\r\nTRIGGER:-PT15M\r\n{lines}" } : Array.Empty<string>(), item.UserFields.Select(f => $"{f.Name}={f.Value}"));
    }

    [Theory]
    [InlineData("PARTSTAT=ACCEPTED;ROLE=REQ-PARTICIPANT;CUTYPE=INDIVIDUAL;RSVP=FALSE;X-NUM-GUESTS=0", false)]
    [InlineData("PARTSTAT=ACCEPTED;EMAIL=cy@example.com", false)]
    [InlineData("PARTSTAT=ACCEPTED;X-NUM-GUESTS=2", true)]
    [InlineData("PARTSTAT=ACCEPTED;X-RESPONSE-COMMENT=\"Coming; late: 5\"", true)]
    [InlineData("PARTSTAT=X-MAYBE", true)]
    [InlineData("ROLE=X-GUEST", true)]
    [InlineData("LANGUAGE=da", true)]
    public void A_person_line_is_kept_when_it_says_more(string parameters, bool kept)
    {
        var (item, _) = Event(e => { e.Attendees.Add(new("ORGANIZER;CN=Bo:mailto:bo@example.com")); e.Attendees.Add(new($"ATTENDEE;CN=\"Cy; X\";{parameters}:mailto:cy@example.com")); });
        Assert.Equal(kept ? 1 : 0, item.UserFields.Count(f => f.Name == "Attendee details"));
    }

    [Fact]
    public void An_unknown_class_is_private_and_an_unknown_status_is_kept()
    {
        var (item, _) = Event(e => { e.Privacy = "X-SECRET"; e.IcalStatus = "X-HELD"; });
        var (task, _) = Todo(t => { t.Privacy = "X-SECRET"; t.IcalStatus = "X-HELD"; });
        string[] wanted = { "Status=X-HELD", "Class=X-SECRET" };
        Assert.Equal((2, 2), (item.Sensitivity, task.Sensitivity));
        Assert.Equal(wanted, item.UserFields.Select(f => $"{f.Name}={f.Value}"));
        Assert.Equal(wanted, task.UserFields.Select(f => $"{f.Name}={f.Value}"));
    }

    [Fact]
    public void What_Outlook_cannot_say_about_a_person_is_kept()
    {
        var (item, _) = Event(e =>
        {
            e.Attendees.Add(new RawSideText("ORGANIZER;CN=Bo:mailto:bo@example.com"));
            e.Attendees.Add(new RawSideText("ATTENDEE;CN=Bo;ROLE=CHAIR;PARTSTAT=ACCEPTED:mailto:bo@example.com"));
            e.Attendees.Add(new RawSideText("ATTENDEE;CN=Ann;PARTSTAT=ACCEPTED:mailto:ann@example.com"));
            e.Attendees.Add(new RawSideText("ATTENDEE;CN=Cy;PARTSTAT=DELEGATED;DELEGATED-TO=\"mailto:di@example.com\":mailto:cy@example.com"));
        });
        Assert.StartsWith("ATTENDEE;CN=Cy", Assert.Single(item.UserFields, f => f.Name == "Attendee details").Value);
    }

    [Fact]
    public void A_task_keeps_its_clock_times_and_the_day_that_the_clock_shows()
    {
        TimeZoneInfo here = TimeZoneInfo.Local;
        DateTime due = TimeZoneInfo.ConvertTimeToUtc(new DateTime(2027, 6, 10, 0, 30, 0), here), from = TimeZoneInfo.ConvertTimeToUtc(new DateTime(2027, 6, 9, 23, 30, 0), here);
        var (item, codes) = Todo(t => { t.Flags = 0; t.TodoDue = Micros(due); t.TodoDueTz = "UTC"; t.TodoEntry = Micros(from); t.TodoEntryTz = "UTC"; t.Alarms.Add(Alarm(";RELATED=END:PT2H")); });
        Assert.Equal((new DateTime(2027, 6, 9), new DateTime(2027, 6, 10)), (item.StartDate!.Value.DateTime, item.DueDate!.Value.DateTime));
        Assert.Equal(new[] { "Start time=2027-06-09 23:30", "Due time=2027-06-10 00:30" }, item.UserFields.Where(f => !f.Name.EndsWith(" zone", StringComparison.Ordinal)).Select(f => $"{f.Name}={f.Value}"));
        Assert.Equal((true, due.AddHours(2)), (item.ReminderSet, item.ReminderTime!.Value.UtcDateTime));   // Outlook takes any time
        Assert.Equal(new[] { "values-in-user-fields" }, codes);
    }

    [Fact]
    public void A_task_keeps_its_formatted_text_place_person_and_cancelled_state()
    {
        var (item, codes) = Todo(t =>
        {
            t.IcalStatus = "CANCELLED"; t.Properties.Add(Prop("LOCATION", "Desk")); t.Attendees.Add(new RawSideText("ATTENDEE;CN=Ann:mailto:ann@example.com"));
            t.Parameters.Add(new RawParameter("DESCRIPTION", "ALTREP", "data:text/html,%3Cb%3Ehi%3C%2Fb%3E", null, null));
        });
        Assert.Equal("<b>hi</b>", item.BodyHtml);
        Assert.Equal(new[] { "Location", "Assigned to", "Status" }, item.UserFields.Select(f => f.Name));
        Assert.Contains("task-cancelled", codes);
    }

    [Fact]
    public void A_date_of_a_repeated_task_that_is_done_becomes_its_own_task_and_the_series_goes_on()
    {
        // Outlook does the same when a date is ticked off (native control Tk1): a finished copy, and the same pattern with a later current date.
        var done = new RawTodo { Id = "t", Title = "T", RecurrenceId = Micros(Start.Date), RecurrenceIdTz = "floating", TodoDue = Micros(Start.Date), TodoDueTz = "floating", Flags = 8, IcalStatus = "COMPLETED", TodoCompleted = Micros(Start) };
        var (item, codes) = Todo(t => t.Recurrence.Add(new RawSideText("RRULE:FREQ=WEEKLY;COUNT=4")), done);
        Assert.Equal(new DateTime(2027, 6, 17), item.DueDate!.Value.DateTime);
        Assert.Equal((4, new DateTime(2027, 6, 10)), (item.Recurrence!.Count!.Value, item.Recurrence.FirstStartLocal));
        TaskRecord one = Assert.Single(item.Others);
        Assert.Equal((TaskStatusKind.Complete, new DateTime(2027, 6, 10), (RecurrenceSpec?)null), (one.Status, one.DueDate!.Value.DateTime, one.Recurrence));
        Assert.Contains("recurrence-split", codes);
    }

    [Fact]
    public void A_later_date_that_is_left_out_is_left_out_of_the_pattern()
    {
        // Outlook 16 passes over such a date of a task. Before that was known, the dates before it became tasks of their own.
        var (item, _) = Todo(t => { t.Recurrence.Add(new RawSideText("RRULE:FREQ=WEEKLY")); t.Recurrence.Add(new RawSideText("EXDATE;VALUE=DATE:20270624")); });
        Assert.Equal((new DateTime(2027, 6, 10), RecurrenceEndKind.NoEnd), (item.DueDate!.Value.DateTime, item.Recurrence!.EndKind));
        Assert.Equal([new DateTime(2027, 6, 24)], item.Recurrence.LeftOut);
        Assert.Empty(item.Others);
    }

    [Fact]
    public void A_pattern_ends_on_its_last_date_that_is_not_left_out()
    {
        var (item, _) = Todo(t => { t.Recurrence.Add(new RawSideText("RRULE:FREQ=WEEKLY;COUNT=4")); t.Recurrence.Add(new RawSideText("EXDATE;VALUE=DATE:20270617")); t.Recurrence.Add(new RawSideText("EXDATE;VALUE=DATE:20270701")); });
        Assert.Equal(new DateTime(2027, 6, 24), item.Recurrence!.LastDay);
        Assert.Equal([new DateTime(2027, 6, 17)], item.Recurrence.LeftOut);
        Assert.Empty(item.Others);
    }

    [Fact]
    public void A_series_of_tasks_counts_from_the_start_date()
    {
        var (item, _) = Todo(t => { t.TodoEntry = Micros(Start.Date.AddDays(-2)); t.TodoEntryTz = "floating"; t.Recurrence.Add(new RawSideText("RRULE:FREQ=WEEKLY;COUNT=3")); });
        Assert.Equal((new DateTime(2027, 6, 8), new DateTime(2027, 6, 10), DayOfWeek.Tuesday), (item.Recurrence!.FirstStartLocal, item.DueDate!.Value.DateTime, item.Recurrence.DaysOfWeek.Single()));
    }

    [Fact]
    public void The_fields_are_stored_as_Outlook_stores_them()
    {
        // Definition of the two fields in the native control Ev1.
        const string Native = "030102000000450000000800000000000A00520065006C006100740065006400200074006F000A52656C6174656420746F0000000000000000150000000A520065006C006100740065006400200074006F0000000000450000000800000000000300550052004C000355524C00000000000000000700000003550052004C0000000000";
        string path = Path.Combine(Path.GetTempPath(), $"m2p-field-{Guid.NewGuid():N}.pst");
        try
        {
            PSTFile.CreateEmptyStore(path);
            var pst = new PSTFile(path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            pst.BeginSavingChanges();
            PSTFolder folder = pst.TopOfPersonalFolders.CreateChildFolder("Calendar", FolderItemTypeName.Appointment);
            new AppointmentWriter().WriteAppointment(pst, folder, new AppointmentRecord
            {
                StartUtc = Start, EndUtc = Start.AddHours(1), ReminderSet = true, ReminderDone = true, ReminderMinutesBefore = 20, IsCancelled = true,
                UserFields = new UserField[] { new("Related to", "a\r\nb"), new("URL", "https://example.com/x") },
            });
            folder.SaveChanges(); pst.EndSavingChanges(); pst.CloseFile();

            pst = new PSTFile(path, FileAccess.Read);
            PropertyContext pc = pst.TopOfPersonalFolders.FindChildFolder("Calendar").GetMessage(0).PC;
            PropertyID Id(int lid, Guid set) => pst.NameToIDMap.GetIDFromName(new PropertyName((PropertyLongID)lid, set))!.Value;
            Assert.Equal(Native, Convert.ToHexString(UserFieldWriter.Definition(new[] { "Related to", "URL" })));
            Assert.Equal(UserFieldWriter.Definition(new[] { "Thunderbird: Related to", "Thunderbird: URL" }), pc.GetBytesProperty(Id(0x8540, PropertySetGuid.PSETID_Common)));
            Assert.Equal("a\r\nb", pc.GetStringProperty((PropertyID)PropertyNameToIDMap.ResolveStringNamedProperty(pst, 2, "Thunderbird: Related to")!.Value));
            Assert.Equal((false, 20, 4), (pc.GetBooleanProperty(Id(0x8503, PropertySetGuid.PSETID_Common)), pc.GetInt32Property(Id(0x8501, PropertySetGuid.PSETID_Common)), pc.GetInt32Property(Id(0x8217, PropertySetGuid.PSETID_Appointment))));
            pst.CloseFile();
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(null, 1, null)] [InlineData(0, 1, null)] [InlineData(1, 2, null)] [InlineData(5, 1, null)] [InlineData(9, 0, null)] [InlineData(3, 2, "3")] [InlineData(7, 0, "7")]
    public void A_priority_between_the_three_of_Outlook_is_kept_too(int? priority, int importance, string? field)
    {
        var (item, _) = Event(e => e.Priority = priority);
        var (task, _) = Todo(t => t.Priority = priority);
        Assert.Equal((importance, field), (item.Importance, item.UserFields.SingleOrDefault(f => f.Name == "Priority")?.Value));
        Assert.Equal((importance, field), (task.Importance, task.UserFields.SingleOrDefault(f => f.Name == "Priority")?.Value));
    }

    [Theory]
    [InlineData(255, false)] [InlineData(256, true)]
    public void Outlook_shows_255_letters_of_a_title_and_place(int length, bool kept)
    {
        string text = new('x', length);
        var (item, codes) = Event(e => { e.Title = text; e.Properties.Add(new RawProperty("LOCATION", System.Text.Encoding.UTF8.GetBytes(text), null, null)); });
        Assert.Equal((text, text), (item.Subject, item.Location));
        Assert.Equal(kept ? [new("Title", text), new("Location", text)] : [], item.UserFields);
        Assert.Equal(kept, codes.Contains("values-in-user-fields"));
        Assert.Equal(kept, Todo(t => t.Title = text).Item.UserFields.Contains(new UserField("Title", text)));
    }

    // Thunderbird makes such a stand-in when somebody is invited to single dates of a series. Only those dates are shown.
    [Fact]
    public void Single_dates_of_an_unknown_series_are_complete()
    {
        long first = Micros(Start), second = Micros(Start.AddDays(7));
        byte[] yes = "1"u8.ToArray();
        RawSideText[] dates = [new($"RDATE:{Start:yyyyMMdd'T'HHmmss'Z'}"), new($"RDATE:{Start.AddDays(7):yyyyMMdd'T'HHmmss'Z'}")];
        var events = new RawEventGroup { Master = new RawEvent { Id = "e", EventStart = first, EventStartTz = "UTC" } };
        events.Master.Properties.Add(new RawProperty("X-MOZ-FAKED-MASTER", yes, null, null));
        events.Master.Recurrence.AddRange(dates);
        events.Overrides.AddRange(new[] { first, second }.Select(t => new RawEvent { Id = "e", Title = "T", RecurrenceId = t, RecurrenceIdTz = "UTC", EventStart = t, EventStartTz = "UTC", EventEnd = t + 3600_000_000, EventEndTz = "UTC" }));
        AppointmentRecord item = CalendarEventMapper.Map(events, out var warnings)!;
        Assert.Empty(warnings);
        Assert.Equal([(Start, "T"), (Start.AddDays(7), "T")], item.Others.Prepend(item).Select(i => (i.StartUtc, i.Subject)).Order());

        var tasks = new RawTodoGroup { Master = new RawTodo { Id = "t", TodoEntry = first, TodoEntryTz = "UTC", Flags = 8 } };
        tasks.Master.Properties.Add(new RawProperty("X-MOZ-FAKED-MASTER", yes, null, null));
        tasks.Master.Recurrence.AddRange(dates);
        tasks.Overrides.AddRange(new[] { first, second }.Select(t => new RawTodo { Id = "t", Title = "T", RecurrenceId = t, RecurrenceIdTz = "UTC", TodoEntry = t, TodoEntryTz = "UTC", Flags = 8 }));
        TaskRecord task = CalendarTaskMapper.Map(tasks, out warnings)!;
        Assert.Empty(warnings);
        Assert.Equal(["T", "T"], task.Others.Prepend(task).Select(i => i.Subject));
    }

    [Fact]
    public void An_appointment_without_length_is_complete() => Assert.Empty(Event(e => e.EventEnd = e.EventStart).Codes);

    [Fact]
    public void Something_cancelled_does_not_remind()
    {
        const string Alarm = "BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-PT15M\r\nEND:VALARM";
        var (item, _) = Event(e => { e.IcalStatus = "CANCELLED"; e.Alarms.Add(new RawSideText(Alarm)); });
        Assert.Equal((true, true, 15), (item.ReminderSet, item.ReminderDone, item.ReminderMinutesBefore));
        var (series, _) = Event(e => { e.IcalStatus = "CANCELLED"; e.Alarms.Add(new RawSideText(Alarm)); e.Recurrence.Add(new RawSideText("RRULE:FREQ=DAILY")); });
        Assert.True(series.ReminderDone);
        var (task, _) = Todo(t => { t.IcalStatus = "CANCELLED"; t.Alarms.Add(new RawSideText(Alarm)); });
        Assert.False(task.ReminderSet);
        Assert.NotNull(task.ReminderTime);
    }

    [Fact]
    public void The_time_of_the_last_change_is_kept()
    {
        DateTime then = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        Assert.Equal(then, Event(e => e.LastModified = Micros(then)).Item.ModifiedUtc);
        Assert.Equal(then, Todo(t => t.LastModified = Micros(then)).Item.ModifiedUtc);
    }

    [Fact]
    public void A_field_gets_a_name_that_Outlook_allows()
    {
        var used = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(new[] { "Thunderbird: X-A B", "Thunderbird: x-a b 2", "Thunderbird: Field", "Thunderbird: æ" }, new[] { "X-A_B", "x-a[b]", "##", "æ" }.Select(n => UserFieldWriter.NameOf(n, used)));
    }

    [Theory]
    [InlineData("BEGIN:VALARM\r\nACTION:DISPLAY\r\nEND:VALARM", "alarm-trigger-missing")]
    [InlineData("nonsense", "alarm-parse-failed")]
    public void A_reminder_that_cannot_be_read_is_kept_as_it_is(string text, string code)
    {
        var (item, codes) = Event(e => e.Alarms.Add(new RawSideText(text)));
        Assert.False(item.ReminderSet);
        Assert.Contains(code, codes);
        Assert.Equal("Reminder", Assert.Single(item.UserFields).Name);
        Assert.Null(item.Body);
    }

    [Fact]
    public void A_reminder_of_a_task_without_a_date_is_kept()
    {
        var (item, codes) = Todo(t => { t.TodoDue = null; t.Alarms.Add(Alarm(":-PT5M")); });
        Assert.False(item.ReminderSet);
        Assert.Equal("ACTION:DISPLAY\r\nTRIGGER:-PT5M", Assert.Single(item.UserFields).Value);
        Assert.Contains("alarm-anchor-missing", codes);
    }

    [Fact]
    public void A_finished_task_keeps_its_rule_and_its_changed_dates()
    {
        var other = new RawTodo { Id = "t", Title = "Other", RecurrenceId = Micros(Start.Date), RecurrenceIdTz = "floating", TodoDue = Micros(Start.Date.AddDays(1)), TodoDueTz = "floating", Flags = 8 };
        var (item, codes) = Todo(t => { t.IcalStatus = "COMPLETED"; t.Recurrence.Add(new RawSideText("RRULE:FREQ=WEEKLY")); }, other);
        Assert.Equal(new[] { new UserField("Repeat rule", "RRULE:FREQ=WEEKLY") }, item.UserFields);
        Assert.Equal("Other", Assert.Single(item.Others).Subject);
        Assert.Contains("task-completed-recurrence", codes);
    }

    [Theory]
    [InlineData("task-completed-recurrence", false)]
    [InlineData("task-recurrence-anchor-missing", true)]
    public void A_rule_that_is_not_in_the_field_is_found(string code, bool noDate)
    {
        var group = new RawTodoGroup { Master = new RawTodo { Id = "t", Title = "T", IcalStatus = noDate ? null : "COMPLETED", TodoDue = noDate ? null : Micros(Start.Date), TodoDueTz = "floating", Flags = 8, Recurrence = { new("RRULE:FREQ=WEEKLY"), new("EXDATE;VALUE=DATE:20260803") } } };
        TaskRecord item = CalendarTaskMapper.Map(group, out var warnings)!;
        HashSet<string> said = warnings.Classified().Select(w => w.Code).ToHashSet();
        Assert.Contains(code, said);
        Assert.Empty(ItemInventory.Missing(group, [item], said));
        item.UserFields = [new UserField("Repeat rule", "RRULE:FREQ=WEEKLY")];
        Assert.Equal(["EXDATE"], ItemInventory.Missing(group, [item], said));
        item.UserFields = [];
        Assert.Equal(["EXDATE", "RRULE"], ItemInventory.Missing(group, [item], said).Order());
    }

    [Fact]
    public void A_task_on_two_days_of_a_month_becomes_two_series()
    {
        var (item, codes) = Todo(t => { t.TodoDue = Micros(new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc)); t.Recurrence.Add(new RawSideText("RRULE:FREQ=MONTHLY;BYMONTHDAY=1,15")); });
        Assert.Equal(new[] { 1, 15 }, item.Others.Prepend(item).Select(i => i.Recurrence!.DayOfMonth!.Value));
        Assert.Equal(new[] { "recurrence-split" }, codes);
    }
}
