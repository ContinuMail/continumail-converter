// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Contacts;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;
using Xunit;

namespace Mail2Pst.Core.Tests.Writing;

/// <summary>Values as calendar servers write them, and the check that finds what a mapper lost. The wrong results are ones that a mapper really gave.</summary>
public class ItemInventoryTests
{
    private static readonly DateTime Start = new(2030, 1, 7, 9, 0, 0, DateTimeKind.Utc);
    private static readonly HashSet<string> None = new();
    private static long Micros(DateTime t) => (t - DateTime.UnixEpoch).Ticks / 10;
    private static RawProperty Prop(string key, string value) => new(key, Encoding.UTF8.GetBytes(value), null, null);
    private static RawSideText Alarm(string trigger) => new($"BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER{trigger}\r\nDESCRIPTION:Default Mozilla Description\r\nEND:VALARM\r\n");
    private static void Say(List<RawSideText> to, params string[] lines) => to.AddRange(lines.Select(l => new RawSideText(l)));

    private sealed record Result(List<AppointmentRecord> Items, RawEventGroup Source, string[] Codes)
    {
        public AppointmentRecord Item => Items[0];
        public List<string> Missing => ItemInventory.Missing(Source, Items, Codes.ToHashSet());
        public string[] Fields(string name) => Items.SelectMany(i => i.UserFields).Where(f => f.Name == name).Select(f => f.Value).ToArray();
    }

    private static Result Event(Action<RawEvent> change, params RawEvent[] overrides)
    {
        var e = new RawEvent { Id = "e", Title = "E", EventStart = Micros(Start), EventStartTz = "UTC", EventEnd = Micros(Start.AddHours(1)), EventEndTz = "UTC" };
        change(e);
        var group = new RawEventGroup { Master = e }; group.Overrides.AddRange(overrides);
        AppointmentRecord item = CalendarEventMapper.Map(group, out var warnings)!;
        var items = item.Others.Prepend(item).ToList();
        foreach (AppointmentRecord a in items) ConversionRunner.ApplyCalendarAttachments(a, a.SourceAttachments, new CalendarAttachmentResolver(null), (string _) => { });
        return new(items, group, warnings.Classified().Select(w => w.Code).ToArray());
    }

    /// <summary>Files with the same bytes are told apart by their name and type, and one cannot stand for two.</summary>
    [Fact]
    public void Two_files_with_the_same_bytes_are_two_files()
    {
        Result r = Event(e => Say(e.Attachments, "ATTACH;FMTTYPE=text/plain;FILENAME=a.txt;ENCODING=BASE64;VALUE=BINARY:", "ATTACH;FMTTYPE=text/csv;FILENAME=b.csv;ENCODING=BASE64;VALUE=BINARY:"));
        Assert.Empty(r.Missing);
        r.Item.Attachments = r.Item.Attachments.Take(1).ToArray();
        Assert.NotEmpty(r.Missing);
    }

    private static (TaskRecord Item, List<string> Missing, RawTodoGroup Source) Todo(Action<RawTodo> change)
    {
        var t = new RawTodo { Id = "t", Title = "T", TodoDue = Micros(Start.Date), TodoDueTz = "floating", Flags = 8 };
        change(t);
        var group = new RawTodoGroup { Master = t };
        TaskRecord item = CalendarTaskMapper.Map(group, out var warnings)!;
        return (item, ItemInventory.Missing(group, item.Others.Prepend(item).ToList(), warnings.Classified().Select(w => w.Code).ToHashSet()), group);
    }

    private static (ContactRecord Item, List<string> Missing, string Card) Card(string lines)
    {
        string card = $"BEGIN:VCARD\r\nVERSION:4.0\r\nFN:Ann\r\n{lines}\r\nEND:VCARD\r\n";
        ContactRecord c = new VCardContactMapper().Map(VCardText.Parse(card)!, "c", new ForwardWarnings());
        return (c, ItemInventory.Missing(card, new Dictionary<string, string>(), c), card);
    }

    // ---- Whose meeting it is ----

    private const string Boss = "ORGANIZER;CN=Boss:MAILTO:boss@example.com", Other = "ATTENDEE;PARTSTAT=NEEDS-ACTION:mailto:other@example.com", Me = "ATTENDEE;PARTSTAT=TENTATIVE:MAILTO:Me@example.org";
    private const string Both = "me@example.org boss@example.com";

    /// <summary>Of the source: who is asked and who the user is. Each damage is one value of Outlook: 0x8217 and 0x8218, 0x8207, 0x8229.</summary>
    [Theory]
    [InlineData("me@example.org", new[] { Boss, Other, Me }, null)]
    [InlineData("me@example.org", new[] { Boss, Other, Me }, AttendeeResponse.Accepted)]
    [InlineData("me@example.org", new[] { Boss, Other, Me }, AttendeeResponse.None)]
    [InlineData("me@example.org", new[] { Boss, Other }, AttendeeResponse.NotResponded)]
    [InlineData("me@example.org", new[] { Other, Me }, AttendeeResponse.Tentative)]              // no organizer
    [InlineData("boss@example.com", new[] { Boss, Other, Me }, AttendeeResponse.Tentative)]
    [InlineData(Both, new[] { Boss, Other, Me }, AttendeeResponse.Tentative)]
    [InlineData("", new[] { Boss, Other, Me }, AttendeeResponse.NotResponded)]
    public void The_owner_and_the_answer_are_those_of_the_source(string user, string[] people, AttendeeResponse? wrong)
    {
        foreach (bool repeats in new[] { false, true })
        {
            var own = user.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var e = new RawEvent { Id = "e", Title = "E", EventStart = Micros(Start), EventStartTz = "UTC", EventEnd = Micros(Start.AddHours(1)), EventEndTz = "UTC" };
            Say(e.Attendees, people);
            if (repeats) Say(e.Recurrence, "RRULE:FREQ=DAILY;COUNT=3");
            var group = new RawEventGroup { Master = e };
            AppointmentRecord a = CalendarEventMapper.Map(group, out _, own)!;
            List<string> Missing() => ItemInventory.Missing(group, [a], None, own: own);
            Assert.Empty(Missing());
            a.WasSent = !a.WasSent;
            Assert.Equal(["whose meeting it is"], Missing());
            a.WasSent = !a.WasSent;
            a.Answer = wrong;
            Assert.Equal(["whose meeting it is"], Missing());
        }
    }

    /// <summary>The mapper and this check read the source each on their own. They must agree about every list of people.</summary>
    [Fact]
    public void Two_readings_of_the_same_people_agree()
    {
        string[] lines = [Boss, Other, Me, "ORGANIZER;CN=Me:mailto:me@example.org", "ORGANIZER;CN=Nobody:invalid:nomail", "ORGANIZER;CN=Boss;EMAIL=boss@example.com:urn:uuid:1", "ATTENDEE;PARTSTAT=ACCEPTED:mailto:boss@example.com",
            "ATTENDEE;PARTSTAT=DECLINED:mailto:me@example.net", "ATTENDEE;PARTSTAT=accepted:mailto:ME@example.org", "ATTENDEE;PARTSTAT=DELEGATED:mailto:me%40example.org", "ATTENDEE;CN=Room;PARTSTAT=ACCEPTED:", "ATTENDEE:mailto:"];
        string[] users = ["", "me@example.org", "me@example.org me@example.net", "boss@example.com"];
        int checkedLists = 0;
        foreach (string user in users)
            foreach (string one in lines)
                foreach (string two in lines)
                    foreach (string three in lines)
                    {
                        var own = user.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
                        var e = new RawEvent { Id = "e", Title = "E", EventStart = Micros(Start), EventStartTz = "UTC", EventEnd = Micros(Start.AddHours(1)), EventEndTz = "UTC", IcalStatus = checkedLists % 3 == 0 ? "CANCELLED" : null };
                        Say(e.Attendees, one, two, three);
                        if (checkedLists++ % 5 == 0) e.Properties.Add(Prop("X-MOZ-SEND-INVITATIONS", "TRUE"));
                        var group = new RawEventGroup { Master = e };
                        AppointmentRecord a = CalendarEventMapper.Map(group, out _, own)!;
                        Assert.False(ItemInventory.Missing(group, [a], None, own: own).Contains("whose meeting it is"), $"{user} | {one} | {two} | {three}");
                    }
        Assert.Equal(users.Length * lines.Length * lines.Length * lines.Length, checkedLists);
    }

    [Theory]
    [InlineData("me@example.org")]
    [InlineData("boss@example.com")]
    public void A_date_with_another_answer_is_compared_too(string user)
    {
        var own = new HashSet<string> { user };
        RawEvent One(string answer) { var e = new RawEvent { Id = "e", Title = "E", EventStart = Micros(Start), EventStartTz = "UTC", EventEnd = Micros(Start.AddHours(1)), EventEndTz = "UTC" }; Say(e.Attendees, Boss, $"ATTENDEE;PARTSTAT={answer}:mailto:me@example.org"); return e; }
        RawEvent series = One("NEEDS-ACTION"), date = One("DECLINED");
        Say(series.Recurrence, "RRULE:FREQ=DAILY;COUNT=3");
        (date.RecurrenceId, date.RecurrenceIdTz) = (series.EventStart, "UTC");
        var group = new RawEventGroup { Master = series }; group.Overrides.Add(date);
        AppointmentRecord a = CalendarEventMapper.Map(group, out _, own)!;
        Assert.Empty(ItemInventory.Missing(group, [a], None, own: own));
        a.Exceptions[0].Answer = AttendeeResponse.Accepted;
        Assert.Equal(["whose meeting it is"], ItemInventory.Missing(group, [a], None, own: own));
    }

    // ---- What servers write ----

    [Theory]
    [InlineData("urn:uuid:11111111-2222-4333-8444-555555555555")]        // Apple
    [InlineData("/aMTQ3NTU2/principal/")]                               // iCloud
    [InlineData("https://example.com/principals/bo")]
    [InlineData("tel:+4512345678")]
    [InlineData("invalid:nomail")]                                      // Google
    [InlineData("mailto:")]
    [InlineData("")]
    public void A_person_without_an_address_keeps_name_role_and_answer(string address)
    {
        string line = $"ATTENDEE;CN=\"Bo, B\";ROLE=OPT-PARTICIPANT;PARTSTAT=ACCEPTED:{address}";
        Result r = Event(e => Say(e.Attendees, "ORGANIZER;CN=Anna:mailto:anna@example.com", line));
        Assert.Empty(r.Fields("Attendee"));
        if (address is "" or "mailto:") Assert.Empty(r.Fields("Attendee details"));     // the row says all of it
        else Assert.Equal(line, Assert.Single(r.Fields("Attendee details")));
        Assert.Empty(r.Missing);
    }

    [Fact]
    public void A_person_whose_address_is_in_a_parameter_gets_a_row()
    {
        Result r = Event(e => Say(e.Attendees, "ORGANIZER;CN=Anna;EMAIL=anna@example.com:/aMTQ3/principal/", "ATTENDEE;CN=Bo;CUTYPE=INDIVIDUAL;EMAIL=bo@example.com;PARTSTAT=TENTATIVE;X-CALENDARSERVER-DTSTAMP=20300101T000000Z:urn:uuid:12"));
        Assert.Equal(("Anna", "anna@example.com"), (r.Item.Organizer!.DisplayName, r.Item.Organizer.Email));
        AppointmentAttendee bo = Assert.Single(r.Item.Attendees);
        Assert.Equal(("Bo", "bo@example.com", AttendeeResponse.Tentative), (bo.DisplayName, bo.Email, bo.Response));
        Assert.Equal(2, r.Fields("Attendee details").Length);
        Assert.Empty(r.Missing);
    }

    [Theory]
    [InlineData("mailto:hanna@example.com", 1)]
    [InlineData("mailto:anna@example.com", 0)]       // the organizer leads in any case
    [InlineData("mailto:joanna@example.com", 1)]     // the address of the organizer is a part of this one
    public void The_chair_is_kept_when_it_is_not_the_organizer(string address, int fields)
    {
        Result r = Event(e => Say(e.Attendees, "ORGANIZER;CN=Anna:mailto:anna@example.com", $"ATTENDEE;CN=Anna;ROLE=CHAIR;PARTSTAT=ACCEPTED:{address}"));
        Assert.Equal(fields, r.Fields("Attendee details").Length);
        Assert.Empty(r.Missing);
    }

    [Fact]
    public void Items_of_servers_are_whole()
    {
        Result apple = Event(e =>
        {
            Say(e.Attendees, "ORGANIZER;CN=Anna;EMAIL=anna@example.com;SCHEDULE-AGENT=CLIENT:/a1/principal/");
            e.Properties.AddRange(new[] { Prop("SEQUENCE", "3"), Prop("X-APPLE-TRAVEL-ADVISORY-BEHAVIOR", "AUTOMATIC"), Prop("X-APPLE-STRUCTURED-LOCATION", "geo:55.1,12.2"), Prop("TRANSP", "OPAQUE"), Prop("LOCATION", "Hall\nStreet 1") });
            e.Parameters.Add(new("X-APPLE-STRUCTURED-LOCATION", "X-TITLE", "Hall", null, null));
            e.Alarms.Add(new("BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-PT15M\r\nUID:1\r\nX-WR-ALARMUID:1\r\nX-APPLE-DEFAULT-ALARM:TRUE\r\nDESCRIPTION:Reminder\r\nEND:VALARM"));
        });
        Result sogo = Event(e =>
        {
            Say(e.Attendees, "ORGANIZER;CN=Anna;SENT-BY=\"mailto:cy@example.com\":mailto:anna@example.com", "ATTENDEE;CN=Room;CUTYPE=ROOM;PARTSTAT=ACCEPTED;RSVP=TRUE:mailto:room@example.com", "ATTENDEE;CN=Di;PARTSTAT=DELEGATED;DELEGATED-TO=\"mailto:bo@example.com\":mailto:di@example.com");
            e.Properties.AddRange(new[] { Prop("X-SOGO-SEND-APPOINTMENT-NOTIFICATIONS", "NO"), Prop("CLASS", "CONFIDENTIAL"), Prop("PRIORITY", "3") });
        });
        Result exchange = Event(e =>
        {
            Say(e.Attendees, "ORGANIZER;CN=Anna:MAILTO:Anna@example.com", "ATTENDEE;CN=anna@example.com;ROLE=REQ-PARTICIPANT;PARTSTAT=NEEDS-ACTION;RSVP=TRUE:MAILTO:anna@example.com");
            e.Properties.AddRange(new[] { Prop("X-MICROSOFT-CDO-BUSYSTATUS", "OOF"), Prop("X-MICROSOFT-CDO-APPT-SEQUENCE", "2"), Prop("X-MICROSOFT-DISALLOW-COUNTER", "TRUE"), Prop("DESCRIPTION", "Text\n") });
        });
        Result nextcloud = Event(e =>
        {
            Say(e.Attachments, "ATTACH;FMTTYPE=application/pdf;FILENAME=/plan.pdf;X-NC-FILE-ID=42;X-NC-HAS-PREVIEW=true:/f/42", "ATTACH;MANAGED-ID=7;SIZE=12;FMTTYPE=text/plain;FILENAME=a.txt:https://example.com/a%20b.txt");
            e.Properties.AddRange(new[] { Prop("X-NEXTCLOUD-BC-FIELD-TYPE", "x"), Prop("CATEGORIES", "Work,work,A\\, B,X-MOZ-own") });
        });
        foreach (Result r in new[] { apple, sogo, exchange, nextcloud }) Assert.Empty(r.Missing);
        Assert.Equal(3, apple.Item.Sequence);
        Assert.Equal(new[] { "Work", "work", "A\u201a B" }, nextcloud.Item.Categories);
        Assert.Equal(new[] { "X-MOZ-own", "A, B" }, nextcloud.Fields("Category"));
        Assert.Equal(2, nextcloud.Fields("Attachment details").Length);
    }

    // ---- Times ----

    [Fact]
    public void A_reminder_at_a_fixed_time_is_only_on_the_first_date_after_it()
    {
        Result r = Event(e => { Say(e.Recurrence, "RRULE:FREQ=WEEKLY;COUNT=4"); e.Alarms.Add(Alarm(";VALUE=DATE-TIME:20300114T080000Z")); });
        Assert.False(r.Item.ReminderSet);
        AppointmentException one = Assert.Single(r.Item.Exceptions);
        Assert.Equal((Start.AddDays(7), true, 60), (one.OriginalInstance.OriginalStartUtc, one.ReminderSet, one.ReminderMinutesBefore));
        Assert.Contains("20300114T080000Z", Assert.Single(r.Fields("Reminder")));
        Assert.Contains("reminder-at-fixed-time", r.Codes);
        Assert.Empty(r.Missing);
    }

    [Fact]
    public void Seconds_are_exact_where_outlook_has_them_and_in_a_field_for_a_series()
    {
        void Times(RawEvent e) => (e.EventStart, e.EventEnd) = (Micros(Start.AddSeconds(30)), Micros(Start.AddHours(1).AddSeconds(45)));
        Result one = Event(e => { Times(e); e.Alarms.Add(Alarm(":-PT90S")); });
        Assert.Equal((Start.AddHours(1).AddSeconds(45), Start.AddSeconds(-60)), (one.Item.EndUtc, one.Item.ReminderSignalUtc));
        Assert.Contains($"P820E={Start.AddHours(1).AddSeconds(45):s}", ItemReadback.Expected(one.Item).Select(l => l.Replace(".0000000Z", "").TrimEnd('Z')));
        Assert.Contains("-PT90S", Assert.Single(one.Fields("Reminder")));
        Assert.Empty(one.Missing);

        Result series = Event(e => { Times(e); Say(e.Recurrence, "RRULE:FREQ=DAILY;COUNT=3"); });
        Assert.Contains("seconds-rounded", series.Codes);
        Assert.Equal("2030-01-07 10:00:45", Assert.Single(series.Fields("Exact end")));
        Assert.Empty(series.Missing);
    }

    [Fact]
    public void A_put_off_reminder_of_one_date_comes_at_its_time()
    {
        Result r = Event(e =>
        {
            Say(e.Recurrence, "RRULE:FREQ=WEEKLY;COUNT=4"); e.Alarms.Add(Alarm(":-PT15M"));
            e.Properties.Add(Prop($"X-MOZ-SNOOZE-TIME-{Micros(Start)}", "20300107T093000Z"));
        });
        Assert.Equal(Start.AddMinutes(30), r.Item.ReminderSignalUtc);
        Assert.Empty(r.Missing);
        r.Item.ReminderSignalUtc = Start.AddMinutes(-15);
        Assert.Contains("X-MOZ-SNOOZE-TIME", r.Missing);
    }

    // ---- Tasks ----

    [Theory]
    [InlineData("NEEDS-ACTION", null)]
    [InlineData("IN-PROCESS", 50)]
    [InlineData("COMPLETED", 40)]
    [InlineData(null, null)]
    public void A_task_with_a_completion_date_is_done_and_keeps_what_else_it_said(string? status, int? percent)
    {
        var (t, missing, source) = Todo(t => { t.TodoCompleted = Micros(Start); t.IcalStatus = status; if (percent is { } p) t.Properties.Add(Prop("PERCENT-COMPLETE", $"{p}")); });
        Assert.Equal((TaskStatusKind.Complete, 100), (t.Status, t.PercentComplete));
        Assert.Equal(status is "NEEDS-ACTION" or "IN-PROCESS", t.UserFields.Any(f => f == new UserField("Status", status!)));
        Assert.Equal(percent is not null, t.UserFields.Any(f => f == new UserField("Percent complete", $"{percent}")));
        Assert.Empty(missing);
        (t.Status, t.PercentComplete) = (TaskStatusKind.NotStarted, 0);
        Assert.Contains("COMPLETED", ItemInventory.Missing(source, new[] { t }, None));
    }

    [Theory] [InlineData(null)] [InlineData("NEEDS-ACTION")]
    public void A_task_that_is_partly_done_and_says_not_started_is_found(string? status)
    {
        var (t, missing, source) = Todo(t => { t.IcalStatus = status; t.Properties.Add(Prop("PERCENT-COMPLETE", "70")); });
        Assert.Empty(missing);
        t.Status = TaskStatusKind.NotStarted;
        Assert.Contains("PERCENT-COMPLETE", ItemInventory.Missing(source, new[] { t }, None));
    }

    [Fact]
    public void A_task_of_100_percent_without_a_date_is_done_and_keeps_its_status()
    {
        var (t, missing, _) = Todo(t => { t.IcalStatus = "NEEDS-ACTION"; t.Properties.Add(Prop("PERCENT-COMPLETE", "100")); });
        Assert.Equal((TaskStatusKind.Complete, 100, (DateTimeOffset?)null), (t.Status, t.PercentComplete, t.CompletedDate));
        Assert.Contains(new UserField("Status", "NEEDS-ACTION"), t.UserFields);
        Assert.Empty(missing);
    }

    // ---- What the check must find: every wrong result that was once written without a word ----

    [Fact]
    public void Every_lost_value_of_an_event_is_found()
    {
        Result Whole() => Event(e =>
        {
            Say(e.Attendees, "ORGANIZER;CN=Anna:mailto:anna@example.com", "ATTENDEE;CN=Hanna;ROLE=CHAIR;PARTSTAT=ACCEPTED:mailto:hanna@example.com", "ATTENDEE;CN=Bo;PARTSTAT=DECLINED:urn:uuid:12", "ATTENDEE;CN=Cy;PARTSTAT=TENTATIVE:mailto:cy@example.com");
            Say(e.Attachments, "ATTACH:https://example.com/my%20plan.pdf?sig=a%2Bb%22c");
            e.EventEnd = Micros(Start.AddHours(1).AddSeconds(45)); e.Alarms.Add(Alarm(":-PT30S")); e.IcalStatus = "CONFIRMED"; e.Privacy = "PRIVATE"; e.Priority = 1;
            e.Properties.AddRange(new[] { Prop("SEQUENCE", "2"), Prop("LOCATION", "Hall"), Prop("DESCRIPTION", "Text"), Prop("CATEGORIES", "Work,work"), Prop("TRANSP", "TRANSPARENT"), Prop("X-OTHER", "o") });
        });
        Assert.Empty(Whole().Missing);
        void Finds(string what, Action<AppointmentRecord> damage) { Result r = Whole(); damage(r.Item); Assert.Contains(what, r.Missing); }
        void Without(string what, string field) => Finds(what, a => a.UserFields = a.UserFields.Where(f => f.Name != field).ToList());

        Without("ATTENDEE", "Attendee details");
        Finds("X-", a => a.UserFields = a.UserFields.Where(f => f.Value != "o").ToList());
        Finds("ATTENDEE", a => a.Attendees = a.Attendees.Where(p => p.DisplayName != "Cy").ToList());
        Finds("ATTENDEE", a => a.Attendees = a.Attendees.Select(p => new AppointmentAttendee { DisplayName = p.DisplayName, Email = p.Email, Kind = p.Kind }).ToList());
        Finds("ORGANIZER", a => a.Organizer = null);
        Finds("DTEND", a => a.EndUtc = Start.AddHours(1));
        Finds("DTSTART", a => a.StartUtc = Start.AddMinutes(1));
        Finds("TRIGGER", a => { a.UserFields = a.UserFields.Where(f => f.Name != "Reminder").ToList(); a.ReminderSignalUtc = null; });
        Finds("ATTACH", a => a.Attachments = Array.Empty<CalendarAttachment>());
        Finds("SEQUENCE", a => a.Sequence = 0);
        Finds("LOCATION", a => a.Location = null);
        Finds("DESCRIPTION", a => a.Body = "Tex");
        Finds("CATEGORIES", a => a.Categories = new[] { "Work" });
        Finds("PRIORITY", a => a.Importance = 1);
        Finds("title", a => a.Subject = "e");
    }

    [Fact]
    public void A_reminder_of_a_series_that_the_source_does_not_have_is_found()
    {
        Result r = Event(e => { Say(e.Recurrence, "RRULE:FREQ=WEEKLY;COUNT=4"); e.Alarms.Add(Alarm(";VALUE=DATE-TIME:20300107T080000Z")); });
        r.Item.UserFields = Array.Empty<UserField>(); (r.Item.ReminderSet, r.Item.ReminderMinutesBefore) = (true, 60);
        Assert.Contains("TRIGGER", r.Missing);
        Assert.Contains("a reminder that the source does not have", r.Missing);
    }

    [Fact]
    public void A_changed_date_is_looked_for_in_the_series_and_beside_it()
    {
        RawEvent Other(string title, Action<RawEvent>? more = null) { var o = new RawEvent { Id = "e", Title = title, RecurrenceId = Micros(Start.AddDays(7)), RecurrenceIdTz = "UTC", EventStart = Micros(Start.AddDays(7).AddHours(2)), EventStartTz = "UTC", EventEnd = Micros(Start.AddDays(7).AddHours(3)), EventEndTz = "UTC" }; more?.Invoke(o); return o; }
        Result inside = Event(e => Say(e.Recurrence, "RRULE:FREQ=WEEKLY;COUNT=4"), Other("Changed")), beside = Event(e => Say(e.Recurrence, "RRULE:FREQ=WEEKLY;COUNT=4"), Other("E", o => o.Properties.Add(Prop("CATEGORIES", "Own"))));
        Assert.Empty(inside.Missing); Assert.Empty(beside.Missing);
        Assert.NotEmpty(inside with { Items = inside.Items.Select(i => { i.Exceptions = Array.Empty<AppointmentException>(); return i; }).ToList() } is { } lost ? lost.Missing : new());
        Assert.NotEmpty((beside with { Items = beside.Items.Take(1).ToList() }).Missing);
    }

    [Theory]
    [InlineData(long.MaxValue, ":-PT15M")]
    [InlineData(long.MinValue, ":-PT15M")]
    [InlineData(1893488400000000, ":-PT99999999999999999999S")]
    [InlineData(1893488400000000, ":-P99999999999W")]
    public void A_value_that_no_date_can_be_is_named_and_stops_nothing(long start, string trigger)
    {
        var e = new RawEvent { Id = "e", Title = "E", EventStart = start, EventStartTz = "UTC", EventEnd = Micros(Start.AddHours(1)), EventEndTz = "UTC" };
        e.Alarms.Add(Alarm(trigger));
        var item = new AppointmentRecord { Subject = "E", StartUtc = Start, EndUtc = Start.AddHours(1), TimeZone = TimeZoneInfo.Utc };
        Assert.NotEmpty(ItemInventory.Missing(new RawEventGroup { Master = e }, new[] { item }, None));
    }

    // ---- Contacts ----

    [Fact]
    public void A_card_is_whole_and_a_lost_value_is_found()
    {
        const string lines = "N:Clark;Ann;Bea,Cee;Dr.;Jr.\r\nORG:Acme;Sales\\; EU;North\r\nCATEGORIES:Work,work\r\nTEL;TYPE=work:+45 1\r\nTEL;TYPE=cell:+45 2\r\nEMAIL;PREF=1:ann@example.com\r\nADR;TYPE=home:;;Street 4;Town;;200;\r\nNOTE:one\\ntwo\r\nBDAY:20050607\r\nURL:https://example.com/a%20b\r\nX-ODD;X-P=1:odd";
        var (c, missing, card) = Card(lines);
        Assert.Empty(missing);
        Assert.Equal("ORG:Acme;Sales\\; EU;North", Assert.Single(c.UserFields, f => f.Name == "Company details").Value);
        void Finds(string what, Action<ContactRecord> damage) { var r = Card(lines).Item; damage(r); Assert.Contains(what, ItemInventory.Missing(card, new Dictionary<string, string>(), r)); }
        Finds("ORG", r => r.UserFields.RemoveAll(f => f.Name == "Company details"));
        Finds("CATEGORIES", r => r.UserFields.RemoveAll(f => f.Name == "Category"));
        Finds("X-", r => r.UserFields.RemoveAll(f => f.Value.Contains("odd")));
        Finds("NOTE", r => r.Notes = "one");
        Finds("N", r => r.MiddleName = null);
        Finds("ADR", r => r.HomeAddress = null);
        Finds("BDAY", r => r.Birthday = null);
    }

    [Fact]
    public void A_row_of_the_address_book_that_got_lost_is_found() =>
        Assert.Contains("a row of the address book", ItemInventory.Missing(null, new Dictionary<string, string> { ["Custom1"] = "mine" }, new ContactRecord { DisplayName = "Ann" }));

    [Fact]
    public void A_value_is_in_a_text_as_whole_lines()
    {
        // The pattern says what is meant. It is too slow for a long note.
        static bool Meant(string text, string value) => System.Text.RegularExpressions.Regex.IsMatch("\n" + text.Replace("\r\n", "\n") + "\n", @"\n\s*" + System.Text.RegularExpressions.Regex.Escape(value.Trim().Replace("\r\n", "\n")) + @"\s*\n");
        var random = new Random(1); int found = 0;
        string Text(int most) => string.Concat(Enumerable.Range(0, random.Next(most)).Select(_ => new[] { "a", "b", "ab", " ", "\n", "\r\n", "\t" }[random.Next(7)]));
        for (int n = 0; n < 50000; n++)
        {
            string text = Text(9), value = Text(5);
            bool meant = Meant(text, value);
            Assert.True(meant == ItemInventory.Within(text, value), $"{System.Text.Json.JsonSerializer.Serialize(text)} {System.Text.Json.JsonSerializer.Serialize(value)} {meant}");
            if (meant) found++;
        }
        Assert.InRange(found, 5000, 45000);
        string note = string.Concat(Enumerable.Repeat("some words here\n", 60000));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(ItemInventory.Within(note, note + " "));
        Assert.False(ItemInventory.Within(note, note + "x"));
        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 5);
    }
}
