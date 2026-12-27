// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;
using RecurrenceFrequency = Mail2Pst.Core.Models.RecurrenceFrequency;

namespace Mail2Pst.Core.Tests.Writing;

/// <summary>Values that the documents of Microsoft define, read as they are stored: MS-OXOCAL for the calendar and MS-OXOTASK for tasks.</summary>
public class DocumentedValuesTests
{
    private static readonly DateTime Start = new(2027, 6, 10, 8, 0, 0, DateTimeKind.Utc), Epoch = new(1601, 1, 1);
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");

    private static void Read(object item, Action<PSTFile, MessageObject> look)
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var tasks = new[] { item }.OfType<TaskRecord>().Select(i => new PlannedTask { TargetFolderPath = ["Items"], Task = i }).ToList();
            var visits = new[] { item }.OfType<AppointmentRecord>().Select(i => new PlannedAppointment { TargetFolderPath = ["Items"], Appointment = i }).ToList();
            string path = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, [], [], [], tasks, [], visits, [], dir, new ConversionReport()));
            var file = new PSTFile(path, FileAccess.Read, WriterCompatibilityMode.Outlook2007RTM);
            try
            {
                MessageObject message = file.TopOfPersonalFolders.FindChildFolder("Items").GetMessage(0);
                List<string> wanted = ItemReadback.Expected(item), found = ItemReadback.Stored(message, ItemReadback.Names(file), null, _ => null);
                Assert.Equal("", string.Join(" ; ", wanted.Except(found).Select(l => "lost " + l).Concat(found.Except(wanted).Select(l => "new " + l))));
                look(file, message);
            }
            finally { file.CloseFile(); }
        }
        finally { Directory.Delete(dir, true); }
    }

    private static PropertyID Task(PSTFile file, int id) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, PropertySetGuid.PSETID_Task));
    private static PropertyID Visit(PSTFile file, int id) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, PropertySetGuid.PSETID_Appointment));
    private static uint Four(byte[] data, int at) => BitConverter.ToUInt32(data, at);
    private static long Micros(DateTime time) => (DateTime.SpecifyKind(time, DateTimeKind.Utc) - DateTime.UnixEpoch).Ticks / 10;
    private static DateTime WeekOf(DateTime day, DayOfWeek first) { while (day.DayOfWeek != first) day = day.AddDays(-1); return day; }

    // ---- Tasks ----

    private static TaskRecord Job(Action<RawTodo> more)
    {
        var row = new RawTodo { Id = "a", Title = "Job" };
        more(row);
        return CalendarTaskMapper.Map(new RawTodoGroup { Master = row }, out _)!;
    }

    /// <summary>The rows are those of Thunderbird 162 after the first date of a repeated task was ticked off in its task list (tick.py).</summary>
    [Fact]
    public void A_date_that_was_ticked_off_in_Thunderbird_is_stored_as_wanted()
    {
        const long day = 1799020800000000, now = 1798301618000000;
        RawTodo master = new() { Id = "b01", Title = "Job", Flags = 60, TodoEntry = day, TodoEntryTz = "floating", TodoDue = day, TodoDueTz = "floating", LastModified = now };
        master.Recurrence.Add(new RawSideText("RRULE:FREQ=WEEKLY;COUNT=5"));
        RawTodo done = new() { Id = "b01", Title = "Job", Flags = 524, TodoEntry = day, TodoEntryTz = "floating", TodoDue = day, TodoDueTz = "floating", TodoCompleted = now, IcalStatus = "COMPLETED", RecurrenceId = day, RecurrenceIdTz = "floating", TimeCreated = now, LastModified = now };
        done.Properties.Add(new RawProperty("PERCENT-COMPLETE", System.Text.Encoding.UTF8.GetBytes("100"), day, "floating"));
        RawTodoGroup group = new() { Master = master }; group.Overrides.Add(done);
        TaskRecord main = CalendarTaskMapper.Map(group, out _)!;
        Assert.Equal((TaskStatusKind.Complete, 100), (Assert.Single(main.Others).Status, main.Others[0].PercentComplete));
        Assert.NotNull(main.Recurrence);
        foreach (TaskRecord one in main.Others.Append(main)) Read(one, (_, _) => { });
    }

    /// <summary>A calendar file of another program often says only when an item was changed, or nothing at all.</summary>
    [Theory]
    [InlineData(false, false)] [InlineData(false, true)] [InlineData(true, false)] [InlineData(true, true)]
    public void An_item_without_one_of_its_times_is_stored_as_wanted(bool made, bool changed)
    {
        long? first = made ? Micros(Start) : null, last = changed ? Micros(Start.AddDays(1)) : null;
        Read(Job(t => (t.TimeCreated, t.LastModified) = (first, last)), (_, item) =>
        {
            if (made) Assert.Equal(Start, item.PC.GetDateTimeProperty(PropertyID.PidTagCreationTime));
            if (changed) Assert.Equal(Start.AddDays(1), item.PC.GetDateTimeProperty(PropertyID.PidTagLastModificationTime));
        });
        var e = new RawEvent { Id = "a", Title = "Visit", EventStart = Micros(Start), EventEnd = Micros(Start.AddHours(1)), EventStartTz = "Europe/Copenhagen", EventEndTz = "Europe/Copenhagen", TimeCreated = first, LastModified = last };
        Read(CalendarEventMapper.Map(new RawEventGroup { Master = e }, out _)!, (_, _) => { });
    }

    private static readonly string[] Codes = { "SU", "MO", "TU", "WE", "TH", "FR", "SA" };

    /// <summary>The dates are worked out from the text of the rule, day by day, and again from the bytes that are stored.</summary>
    [Theory]
    [InlineData(null)] [InlineData("MO,SU")] [InlineData("TU,TH")] [InlineData("SA,SU,WE")]
    public void A_task_of_every_few_weeks_keeps_the_first_day_of_its_week(string? days)
    {
        foreach (int every in new[] { 1, 2, 3, 4 })
            foreach (DayOfWeek? first in new DayOfWeek?[] { null, DayOfWeek.Sunday, DayOfWeek.Monday, DayOfWeek.Wednesday, DayOfWeek.Saturday })
                for (int day = 16; day < 23; day++)
                {
                    DateTime start = new(2026, 3, day);
                    string rule = $"FREQ=WEEKLY;INTERVAL={every};COUNT=6" + (days is null ? "" : ";BYDAY=" + days) + (first is { } w ? ";WKST=" + Codes[(int)w] : ""), about = $"{start:ddd} {rule}";
                    string[] on = days?.Split(',') ?? [Codes[(int)start.DayOfWeek]];
                    DayOfWeek week = first ?? DayOfWeek.Monday;
                    var wanted = Enumerable.Range(0, 400).Select(i => start.AddDays(i))
                        .Where(d => on.Contains(Codes[(int)d.DayOfWeek]) && (WeekOf(d, week) - WeekOf(start, week)).Days % (7 * every) == 0).Take(6).ToList();
                    if (!wanted.Contains(start)) wanted.Insert(0, start);     // Thunderbird shows the start in any case, and does not count it

                    TaskRecord task = Job(t => { t.Flags = 8; t.TodoEntry = Micros(start); t.TodoEntryTz = "floating"; t.Recurrence.Add(new RawSideText("RRULE:" + rule)); });
                    var found = new List<DateTime>();
                    foreach (TaskRecord one in task.Others.Prepend(task))
                    {
                        if (one.Recurrence is null) { found.Add(one.StartDate!.Value.DateTime); continue; }
                        byte[] data = TaskRecurrenceBlob.Build(one.Recurrence, TimeZoneInfo.Utc);
                        uint period = Four(data, 14), mask = Four(data, 22), begins = Four(data, 34);
                        DateTime from = Epoch.AddMinutes(Four(data, 46)), last = Epoch.AddMinutes(Four(data, 50));
                        found.AddRange(Enumerable.Range(0, (last - from).Days + 1).Select(i => from.AddDays(i))
                            .Where(d => (mask & 1u << (int)d.DayOfWeek) != 0 && (WeekOf(d, (DayOfWeek)begins) - WeekOf(from, (DayOfWeek)begins)).Days % (7 * period) == 0));
                        // MS-OXOCAL 2.2.1.44.1.1: the first day of the week of the first date, counted in whole periods from 1601.
                        Assert.True((WeekOf(from, (DayOfWeek)begins) - Epoch).Days % (7 * period) * 1440 == Four(data, 10), about);
                        if (every > 1) Assert.True(begins == (uint)week, about);
                    }
                    Assert.True(wanted.SequenceEqual(found.Order()), $"{about}: {string.Join(" ", found.Order().Select(d => $"{d:MM-dd}"))}, and not {string.Join(" ", wanted.Select(d => $"{d:MM-dd}"))}");
                }
        Read(Job(t => { t.Flags = 8; t.TodoEntry = Micros(new(2026, 3, 16)); t.TodoEntryTz = "floating"; t.Recurrence.Add(new RawSideText("RRULE:FREQ=WEEKLY;INTERVAL=2;COUNT=6" + (days is null ? "" : ";BYDAY=" + days))); }), (_, _) => { });
    }

    /// <summary>MS-OXOTASK 2.2.2.2.2: "not started" is only for 0 %. What the source said is kept when it was something else.</summary>
    [Theory]
    [InlineData(null, 70, 1, false)] [InlineData("NEEDS-ACTION", 70, 1, true)] [InlineData("NEEDS-ACTION", 0, 0, false)] [InlineData(null, 0, 0, false)] [InlineData(null, 100, 2, false)]
    [InlineData("IN-PROCESS", 70, 1, false)] [InlineData("IN-PROCESS", 0, 1, false)] [InlineData("CANCELLED", 70, 4, false)]
    public void A_task_that_is_partly_done_is_in_progress(string? status, int percent, int stored, bool kept)
    {
        TaskRecord task = Job(t => { t.IcalStatus = status; t.TodoComplete = percent; });
        Assert.Equal(kept, task.UserFields.Any(f => f is { Name: "Status", Value: "NEEDS-ACTION" }));
        Read(task, (file, message) =>
        {
            Assert.Equal(stored, message.PC.GetInt32Property(Task(file, 0x8101)));
            Assert.Equal(percent / 100.0, message.PC.GetFloat64Property(Task(file, 0x8102)));
        });
    }

    /// <summary>MS-OXOTASK 2.2.2.2.9: the day begins at midnight of this computer. The time is kept in a field.</summary>
    [Fact]
    public void The_day_that_a_task_was_done_begins_at_midnight()
    {
        DateTime clock = new(2027, 6, 10, 14, 30, 0);
        Read(Job(t => { t.IcalStatus = "COMPLETED"; t.TodoCompleted = Micros(TimeZoneInfo.ConvertTimeToUtc(clock, TimeZoneInfo.Local)); }), (file, message) =>
        {
            Assert.Equal(clock.Date, TimeZoneInfo.ConvertTimeFromUtc(message.PC.GetDateTimeProperty(Task(file, 0x810F))!.Value, TimeZoneInfo.Local));
            Assert.Contains("Completed time=2027-06-10 14:30", string.Join("\n", ItemReadback.Stored(message, ItemReadback.Names(file), null, _ => null)));
        });
    }

    /// <summary>MS-OXOTASK 2.2.2.2.28 and 2.2.2.2.8: a task that repeats says that it is not the last one.</summary>
    [Fact]
    public void A_task_that_repeats_has_more_to_come()
    {
        Read(Job(t => { t.TodoEntry = Micros(new(2026, 3, 16)); t.Recurrence.Add(new RawSideText("RRULE:FREQ=DAILY;COUNT=3")); }), (file, message) => Assert.False(message.PC.GetBooleanProperty(Task(file, 0x8109)) ?? true));
        Read(Job(_ => { }), (file, message) => Assert.DoesNotContain("T8109", ItemReadback.Names(file).Values));
    }

    // ---- Calendar ----

    private static AppointmentRecord Event(RecurrenceSpec? rule = null)
    {
        var a = new AppointmentRecord { Subject = "Visit", StartUtc = Start, EndUtc = Start.AddHours(1), BusyStatus = 2, TimeZone = Zone, OriginatingTimeZoneId = "Europe/Copenhagen", Recurrence = rule };
        if (rule is not null) (rule.FirstStartUtc, rule.FirstStartLocal) = (Start, TimeZoneInfo.ConvertTimeFromUtc(Start, Zone));
        return a;
    }

    private static RecurrenceSpec Weekly(int every = 1) => new() { Frequency = RecurrenceFrequency.Weekly, Interval = every, DaysOfWeek = [DayOfWeek.Thursday] };
    private static AppointmentAttendee Person(string name, AttendeeResponse answer) => new() { DisplayName = name, Email = name + "@example.com", Response = answer };

    [Fact]
    public void A_changed_date_names_the_date_that_it_replaces_and_its_own_times()
    {
        AppointmentRecord a = Event(Weekly());
        DateTime was = Start.AddDays(7), now = was.AddHours(26);
        a.Exceptions = [new() { OriginalInstance = new(was, TimeZoneInfo.ConvertTimeFromUtc(was, Zone), "Europe/Copenhagen", false), NewStartUtc = now, NewEndUtc = now.AddMinutes(90) }];
        Read(a, (_, message) =>
        {
            AttachmentObject attachment = message.GetAttachmentObject(0);
            Assert.Equal(was, attachment.PC.GetDateTimeProperty(PropertyID.PidTagExceptionReplaceTime));                                  // 2.2.10.1.6, in UTC
            Assert.Equal(TimeZoneInfo.ConvertTimeFromUtc(now, Zone), attachment.PC.GetDateTimeProperty(PropertyID.PidTagExceptionStartTime));
            PropertyContext one = new ModifiedAppointmentInstance(attachment.AttachedNode).PC;
            Assert.Equal((now, now.AddMinutes(90)), (one.GetDateTimeProperty((PropertyID)0x0060), one.GetDateTimeProperty((PropertyID)0x0061)));   // 2.2.1.30, 2.2.1.31
        });
    }

    [Fact]
    public void A_series_without_an_end_ends_a_minute_before_midnight() => Read(Event(Weekly()), (file, message) =>   // 2.2.1.15
        Assert.Equal(new DateTime(4500, 8, 31, 23, 59, 0), TimeZoneInfo.ConvertTimeFromUtc(message.PC.GetDateTimeProperty(Visit(file, 0x8236))!.Value, TimeZoneInfo.Local)));

    /// <summary>MS-OXOCAL 2.2.1.14 and 2.2.1.15: midnight of this computer, on the first and the last day in the zone of the series. So does Outlook 16.</summary>
    [Theory]
    [InlineData("America/New_York", "2026-03-03T03:00:00Z", 2)] [InlineData("Asia/Tokyo", "2026-03-02T16:00:00Z", 3)]
    public void A_series_begins_and_ends_at_midnight_of_this_computer(string zone, string starts, int day)
    {
        long at = DateTimeOffset.Parse(starts, System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds() * 1000;
        var row = new RawEvent { Id = "a", Title = "Visit", EventStart = at, EventEnd = at + 3_600_000_000, EventStartTz = zone, EventEndTz = zone };
        row.Recurrence.Add(new RawSideText("RRULE:FREQ=DAILY;COUNT=30"));
        var a = CalendarEventMapper.Map(new RawEventGroup { Master = row }, out _)!;
        Read(a, (file, message) =>
        {
            DateTime Clock(int id) => TimeZoneInfo.ConvertTimeFromUtc(message.PC.GetDateTimeProperty(Visit(file, id))!.Value, TimeZoneInfo.Local);
            Assert.Equal((new DateTime(2026, 3, day), new DateTime(2026, 3, day).AddDays(29)), (Clock(0x8235), Clock(0x8236)));
        });
    }

    /// <summary>MS-OXOCAL 2.2.1.44.1: the number of dates is worked out when a series ends on a day.</summary>
    [Theory]
    [InlineData("WEEKLY;INTERVAL=2;BYDAY=MO,WE,FR", "20260601", 21)] [InlineData("WEEKLY;INTERVAL=3;BYDAY=MO,SU", "20260720", 14)] [InlineData("DAILY;INTERVAL=3", "20260331", 10)]
    [InlineData("MONTHLY;BYMONTHDAY=2", "20261201", 9)] [InlineData("YEARLY", "20300101", 4)] [InlineData("WEEKLY", "20260601", 14)]
    public void The_dates_of_a_series_that_ends_on_a_day_are_counted(string rule, string until, int count)
    {
        DateTime start = new(2026, 3, 2, 9, 0, 0), stop = DateTime.ParseExact(until, "yyyyMMdd", null);
        var row = new RawEvent { Id = "a", Title = "Visit", EventStart = Micros(start), EventEnd = Micros(start.AddHours(1)), EventStartTz = "UTC", EventEndTz = "UTC" };
        row.Recurrence.Add(new RawSideText($"RRULE:FREQ={rule};UNTIL={until}T235900Z"));
        var a = CalendarEventMapper.Map(new RawEventGroup { Master = row }, out _)!;
        Read(a, (file, message) =>
        {
            byte[] data = message.PC.GetBytesProperty(Visit(file, 0x8216));
            int at = BitConverter.ToUInt16(data, 6) switch { 0 => 22, 3 => 30, _ => 26 };
            Assert.Equal((0x2021u, (uint)count), (Four(data, at), Four(data, at + 4)));
            Assert.Equal(stop, Epoch.AddMinutes(Four(data, at + 24)));   // the day of the source, as Outlook does (RecurringAppointmentBlobTests)
        });
    }

    /// <summary>MS-OXOCAL 2.2.1.49 and 2.2.4.10.2. Outlook 16 writes the same for its own meetings.</summary>
    [Fact]
    public void A_meeting_has_the_icon_of_a_meeting_and_no_answer_is_none()
    {
        foreach (var (rule, meeting, icon) in new[] { ((RecurrenceSpec?)null, true, 0x402), (Weekly(), true, 0x403), (null, false, 0x400), (Weekly(), false, 0x401) })
        {
            AppointmentRecord a = Event(rule);
            if (meeting) (a.Organizer, a.Attendees) = (Person("bo", AttendeeResponse.Organized), [Person("cy", AttendeeResponse.NotResponded), Person("di", AttendeeResponse.Declined), Person("ed", AttendeeResponse.None)]);
            Read(a, (_, message) =>
            {
                Assert.Equal(icon, message.PC.GetInt32Property(PropertyID.PidTagIconIndex));
                if (meeting) Assert.Equal([0, 4, 0], Enumerable.Range(1, 3).Select(i => message.RecipientsTable.GetInt32Property(i, PropertyID.PidTagRecipientTrackStatus) ?? 0));
            });
        }
    }

    // ---- The converter's own check ----

    private static string[] Unlike(object item, Action<PropertyContext, PSTFile> harm, Action<MessageObject>? inner = null)
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var tasks = new[] { item }.OfType<TaskRecord>().Select(i => new PlannedTask { TargetFolderPath = ["Items"], Task = i }).ToList();
            var visits = new[] { item }.OfType<AppointmentRecord>().Select(i => new PlannedAppointment { TargetFolderPath = ["Items"], Appointment = i }).ToList();
            var people = new[] { item }.OfType<ContactRecord>().Select(i => new PlannedContact { TargetFolderPath = ["Items"], Contact = i })
                .Concat(new[] { item }.OfType<ContactGroup>().Select(i => new PlannedContact { TargetFolderPath = ["Items"], Group = i })).ToList();
            string path = new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, [], people, [], tasks, [], visits, [], dir, new ConversionReport())[0];
            var file = new PSTFile(path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            file.BeginSavingChanges();
            MessageObject message = file.TopOfPersonalFolders.FindChildFolder("Items").GetMessage(0);
            harm(message.PC, file);
            inner?.Invoke(message);
            message.SourceModified = message.PC.GetDateTimeProperty(PropertyID.PidTagLastModificationTime);
            message.SaveChanges();
            file.EndSavingChanges();
            file.CloseFile();
            file = new PSTFile(path, FileAccess.Read, WriterCompatibilityMode.Outlook2007RTM);
            try { 
                List<string> wanted = ItemReadback.Expected(item), found = ItemReadback.Stored(file.TopOfPersonalFolders.FindChildFolder("Items").GetMessage(0), ItemReadback.Names(file), null, _ => null);
                return wanted.Except(found).Concat(found.Except(wanted)).ToArray();
            }
            finally { file.CloseFile(); }
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>Another first day of the week, another place in the rhythm, and another number of dates.</summary>
    [Theory]
    [InlineData(34)] [InlineData(10)] [InlineData(30)]
    public void A_wrong_rhythm_of_a_task_is_seen(int at)
    {
        TaskRecord task = Job(t => { t.TodoEntry = Micros(new(2026, 3, 16)); t.TodoEntryTz = "floating"; t.Recurrence.Add(new RawSideText("RRULE:FREQ=WEEKLY;INTERVAL=2;UNTIL=20260601")); });
        Assert.Empty(Unlike(task, (_, _) => { }));
        Assert.NotEmpty(Unlike(task, (pc, file) =>
        {
            byte[] data = pc.GetBytesProperty(Task(file, 0x8116));
            BitConverter.GetBytes(at == 10 ? Four(data, at) + 1440 : Four(data, at) == 0 ? 1 : Four(data, at) - 1).CopyTo(data, at);
            pc.SetBytesProperty(Task(file, 0x8116), data);
        }));
    }

    private static PropertyID Shared(PSTFile file, int id) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, PropertySetGuid.PSETID_Common));

    /// <summary>One hour off is still the same day, but it is not the beginning of it.</summary>
    [Theory] [InlineData("due")] [InlineData("done")] [InlineData("born")] [InlineData("wed")]
    public void A_day_that_does_not_begin_at_midnight_is_seen(string kind)
    {
        DateTimeOffset day = new(2027, 6, 10, 0, 0, 0, TimeSpan.Zero);
        object item = kind is "due" or "done" ? new TaskRecord { DueDate = day, CompletedDate = day, Status = TaskStatusKind.Complete, PercentComplete = 100 } : new ContactRecord { DisplayName = "Ann", Birthday = day, Anniversary = day };
        PropertyID Of(PSTFile file) => kind switch { "due" => Shared(file, 0x8517), "done" => Task(file, 0x810F), "born" => (PropertyID)0x3A42, _ => (PropertyID)0x3A41 };
        Assert.Empty(Unlike(item, (_, _) => { }));
        Assert.NotEmpty(Unlike(item, (pc, file) => pc.SetDateTimeProperty(Of(file), pc.GetDateTimeProperty(Of(file))!.Value.AddHours(1))));
    }

    /// <summary>A changed date names the date that it replaces twice, and its own times in two places. They have to agree.</summary>
    [Theory] [InlineData("replaces")] [InlineData("start")] [InlineData("end")]
    public void A_changed_date_that_contradicts_itself_is_seen(string kind)
    {
        AppointmentRecord a = Event(Weekly());
        DateTime was = Start.AddDays(7);
        a.Exceptions = [new() { OriginalInstance = new(was, TimeZoneInfo.ConvertTimeFromUtc(was, Zone), "Europe/Copenhagen", false), NewStartUtc = was.AddHours(26), NewEndUtc = was.AddHours(27) }];
        Assert.Empty(Unlike(a, (_, _) => { }));
        Assert.NotEmpty(Unlike(a, (_, _) => { }, message =>
        {
            AttachmentObject attachment = message.GetAttachmentObject(0);
            if (kind == "replaces") attachment.PC.SetDateTimeProperty(PropertyID.PidTagExceptionReplaceTime, was.AddHours(26));
            else
            {
                var one = new ModifiedAppointmentInstance(attachment.AttachedNode);
                one.PC.SetDateTimeProperty((PropertyID)(kind == "start" ? 0x0060 : 0x0061), was);
                one.SaveChanges(attachment.SubnodeBTree);
            }
            attachment.SaveChanges(message.SubnodeBTree);
        }));
    }

    /// <summary>MS-OXOCNTC 2.2.2.2.3: 0 at the start and nothing at the end. The members and their number stay as they are.</summary>
    [Fact]
    public void A_wrong_checksum_of_a_list_is_seen()
    {
        var list = new ContactGroup { Name = "Team" };
        list.Members.Add(new() { DisplayName = "Ann", Emails = { "ann@example.com" } });
        PropertyID Sum(PSTFile file) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x804C, PropertySetGuid.PSETID_Address));
        Assert.Empty(Unlike(list, (_, _) => { }));
        Assert.NotEmpty(Unlike(list, (pc, file) => pc.SetInt32Property(Sum(file), ~pc.GetInt32Property(Sum(file))!.Value)));
        Assert.Equal(0xCBF43926u, ~ItemReadback.Crc(Encoding.ASCII.GetBytes("123456789"), 0xFFFFFFFF));   // the value that everyone tests with
    }

    /// <summary>The rules that Outlook made itself have the rhythm that the check asks for.</summary>
    [Fact]
    public void The_check_agrees_with_the_series_of_Outlook()
    {
        using var stream = typeof(DocumentedValuesTests).Assembly.GetManifestResourceStream("OutlookSeries.json")!;
        foreach (JsonElement one in JsonDocument.Parse(stream).RootElement.GetProperty("cases").EnumerateArray())
            Assert.True(ItemReadback.InStep(one.GetProperty("series").GetBytesFromBase64()), one.GetProperty("name").GetString());
    }
}
