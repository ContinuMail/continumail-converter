// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Models;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse.Items;

/// <summary>
/// A repeated task of another time zone is one Outlook task for each clock time of its reminder, with dates that are left out and moved.
/// These tests ask for the way back. The numbers are those of a computer with the clock of Copenhagen.
/// </summary>
public class TaskOfAnotherZoneBackTests
{
    private const string Head = "BEGIN:VTODO\nUID:7a2e\nCREATED:20260101T080000Z\nLAST-MODIFIED:20260102T090000Z\nSUMMARY:Report\n", End = "END:VTODO\n";
    private const string Alarm = "BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:Mozilla Alarm\nTRIGGER:-PT15M\nEND:VALARM\n";
    private static bool Here => TimeZoneInfo.Local.HasSameRules(TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen"));
    private static string Tokyo(string time, string rule, bool alarm = false, string more = "") => Head + $"DTSTART;TZID=Asia/Tokyo:20270104T{time}\nDUE;TZID=Asia/Tokyo:20270104T{time}\nRRULE:{rule}\n{more}" + (alarm ? Alarm : "") + End;

    public static TheoryData<string, string, int> Tasks => new()
    {
        // name, source, tasks in Outlook
        { "another day in winter, so the dates of the summer are moved", Tokyo("073000", "FREQ=WEEKLY;COUNT=60"), 1 },
        { "without an end", Tokyo("073000", "FREQ=WEEKLY"), 1 },
        { "a reminder at two clock times", Tokyo("180000", "FREQ=WEEKLY;COUNT=60", alarm: true), 2 },
        { "a reminder, and another day in winter", Tokyo("073000", "FREQ=WEEKLY;COUNT=60", alarm: true), 2 },
        { "every day, and one day in autumn has two", Tokyo("073000", "FREQ=DAILY;COUNT=400"), 2 },
        { "every day with a reminder", Tokyo("180000", "FREQ=DAILY;COUNT=400", alarm: true), 2 },
        { "a date that Thunderbird leaves out", Tokyo("073000", "FREQ=WEEKLY;COUNT=60", more: "EXDATE;TZID=Asia/Tokyo:20270412T073000\n"), 1 },
        { "two dates and two clocks", Head + "DTSTART;TZID=Asia/Tokyo:20270322T180000\nRRULE:FREQ=WEEKLY;COUNT=2\n" + Alarm + End, 2 },
    };

    private static void Equal(string source, CalendarLoop.Result back)
    {
        Ics[] wanted = Ics.Read(source).Parts.ToArray();
        Assert.True(wanted.Length == back.Events.Count, $"{back.Events.Count} tasks\n" + string.Join("\n", back.Issues));
        for (int i = 0; i < wanted.Length; i++)
        {
            string[] a = wanted[i].Canon().Split('\n'), b = back.Events[i].Canon().Split('\n');
            Assert.True(a.SequenceEqual(b), "missing:\n" + string.Join("\n", a.Except(b)) + "\nadded:\n" + string.Join("\n", b.Except(a)) + "\n" + string.Join("\n", back.Issues));
        }
        Assert.Empty(back.Codes);
    }

    [Theory]
    [MemberData(nameof(Tasks))]
    public void It_comes_back_as_the_one_task_that_it_was(string name, string source, int items)
    {
        Assert.NotEmpty(name);
        if (!Here) return;
        int count = 0;
        var back = CalendarLoop.Run(source, edit: (_, folder) => count = folder.MessageCount);
        Assert.Equal(items, count);
        Equal(source, back);
    }

    /// <summary>Outlook leaves out a value that is always 0 when it copies a task. Nobody changed it.</summary>
    [Theory]
    [MemberData(nameof(Tasks))]
    public void It_comes_back_as_the_one_task_that_it_was_also_after_a_copy_in_Outlook(string name, string source, int items)
    {
        Assert.NotEmpty(name);
        if (!Here) return;
        int count = 0;
        var back = CalendarLoop.Run(source, edit: (_, folder) => { count = folder.MessageCount; for (int i = 0; i < count; i++) ChangedInOutlookTests.Copied(folder.GetMessage(i), null); });
        Assert.Equal(items, count);
        Equal(source, back);
    }

    /// <summary>A computer that does not know the zone cannot repeat the task. It has the first date, as the report says.</summary>
    [Fact]
    public void A_task_of_an_unknown_zone_keeps_its_first_date()
    {
        var back = CalendarLoop.Run(Head + "DUE;TZID=Asia/Tokyo:20270104T180000\nRRULE:FREQ=WEEKLY;COUNT=60\n" + End, edit: (file, folder) =>
        {
            Assert.Equal(1, folder.MessageCount);
            MessageObject n = folder.GetMessage(0); var key = (PropertyID)PropertyNameToIDMap.ResolveStringNamedProperty(file, 2, Mail2Pst.Core.Writing.ItemMark.PropertyName)!.Value;
            n.PC.SetStringProperty(key, n.PC.GetStringProperty(key).Replace("=Asia/Tokyo", "=Asia/Nowhere", StringComparison.Ordinal)); n.SaveChanges();
        });
        Ics task = Assert.Single(back.Events);
        Assert.Contains("DUE:20270104T090000Z", task.Canon()); Assert.DoesNotContain("RRULE", task.Canon());
        Assert.Contains("calendar-series-zone", back.Codes);
    }

    /// <summary>The export is months after the import. A rule without an end was cut 20 years after the import, and the check of the file must not ask for 20 years from now.</summary>
    [Theory]
    [InlineData("Asia/Tokyo", "073000", "FREQ=WEEKLY")]
    [InlineData("Asia/Tokyo", "180000", "FREQ=DAILY")]
    [InlineData("Europe/Paris", "090000", "FREQ=DAILY")]
    [InlineData("Asia/Tokyo", "073000", "FREQ=MONTHLY;BYDAY=3TH")]
    [InlineData("Asia/Tokyo", "073000", "FREQ=MONTHLY;BYMONTHDAY=15")]
    public void An_export_long_after_the_import_gives_the_same_task(string zone, string time, string rule)
    {
        if (!Here) return;
        string source = Task(zone, time, rule, alarm: true);
        DateTime now = Mail2Pst.Core.Calendar.CalendarEventMapper.UtcNow;
        try
        {
            var back = CalendarLoop.Run(source, edit: (_, _) => Mail2Pst.Core.Calendar.CalendarEventMapper.UtcNow = new DateTime(2028, 5, 17, 12, 0, 0, DateTimeKind.Utc));
            Equal(source, back);
        }
        finally { Mail2Pst.Core.Calendar.CalendarEventMapper.UtcNow = now; }
    }

    // ------------------------------------------------------------------ a date is ticked off in Outlook

    private static readonly Guid T = PropertySetGuid.PSETID_Task, C = PropertySetGuid.PSETID_Common;
    private static PropertyID Id(PSTFile file, int id, Guid? set = null) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, set ?? T));
    private static DateTime Day(MessageObject n, PSTFile f) => (n.PC.GetDateTimeProperty(Id(f, 0x8104)) ?? n.PC.GetDateTimeProperty(Id(f, 0x8105)))!.Value;

    /// <summary>What Outlook 16 did to the stored task when a date was ticked off: the task
    /// goes to its next date with the reminder at the same clock time, and its user-defined fields are empty. A copy of it as it was is the finished date, without the mark of the import.</summary>
    /// <param name="emptied">As MarkComplete() of the object model does it: the fields of the task are emptied, and so are those of every copy but the first.
    /// A click by a person leaves them all as they are, with the times of the first date.</param>
    /// <param name="later">The copy is of a date after the first one.</param>
    private static void Tick(PSTFile f, MessageObject series, MessageObject? copy, DateTime next, bool bare = false, bool emptied = true, bool later = false)
    {
        DateTime was = Day(series, f);
        int days = (next - was).Days;
        PropertyID Named(string name) => (PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(f, 2, name);
        void Empty(MessageObject item)
        {
            foreach (string field in new[] { "Start time", "Start time zone", "Due time", "Due time zone", "Repeat rule" })
                if (item.PC.GetStringProperty(Named("Thunderbird: " + field)) is not null) item.PC.SetStringProperty(Named("Thunderbird: " + field), "");
        }
        if (emptied) Empty(series);
        if (copy is not null)
        {
            if (later)
            {
                if (emptied) Empty(copy);
                int on = (was - Day(copy, f)).Days;
                foreach (var (id, set) in new[] { (0x8104, T), (0x8105, T) })
                    if (copy.PC.GetDateTimeProperty(Id(f, id, set)) is { } day) copy.PC.SetDateTimeProperty(Id(f, id, set), day.AddDays(on));
                foreach (int id in new[] { 0x8516, 0x8517, 0x8502, 0x8560 })
                    if (copy.PC.GetDateTimeProperty(Id(f, id, C)) is { } at)
                        copy.PC.SetDateTimeProperty(Id(f, id, C), TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(at, TimeZoneInfo.Local).AddDays(on), DateTimeKind.Unspecified), TimeZoneInfo.Local));
            }
            Assert.NotNull(copy.PC.GetStringProperty(Named("ContinuMailItem")));
            copy.PC.RemoveProperty(Named("ContinuMailItem"));
            // The copy of a date of a large pattern has no pattern: seen for 10,914 bytes and more, not for 5,198 and less.
            if (bare) copy.PC.RemoveProperty(Id(f, 0x8116));
            copy.PC.SetInt32Property(Id(f, 0x8101), 2);
            copy.PC.SetExternalProperty(Id(f, 0x8102), PropertyTypeName.PtypFloating64, BitConverter.GetBytes(1.0));
            copy.PC.SetBooleanProperty(Id(f, 0x811C), true);
            copy.PC.SetBooleanProperty(Id(f, 0x8109), true);
            copy.PC.SetDateTimeProperty(Id(f, 0x810F), new DateTime(2026, 12, 26, 0, 0, 0, DateTimeKind.Utc));
            copy.PC.SetBooleanProperty(Id(f, 0x8503, C), false);
            copy.PC.SetInt32Property((PropertyID)0x1080, 1280);
            copy.PC.SetDateTimeProperty(PropertyID.PidTagLastModificationTime, new DateTime(2026, 12, 26, 20, 25, 15, DateTimeKind.Utc));
            copy.SaveChanges();
        }
        foreach (var (id, set) in new[] { (0x8104, T), (0x8105, T) })
            if (series.PC.GetDateTimeProperty(Id(f, id, set)) is { } day) series.PC.SetDateTimeProperty(Id(f, id, set), day.AddDays(days));
        // These are moments, and the clock of this computer keeps its time.
        foreach (int id in new[] { 0x8516, 0x8517, 0x8502, 0x8560 })
            if (series.PC.GetDateTimeProperty(Id(f, id, C)) is { } at)
                series.PC.SetDateTimeProperty(Id(f, id, C), TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(at, TimeZoneInfo.Local).AddDays(days), DateTimeKind.Unspecified), TimeZoneInfo.Local));
        // Of a pattern for every day that ends on a day Outlook counts the number of dates down.
        if (series.PC.GetBytesProperty(Id(f, 0x8116)) is { } pattern && BitConverter.ToUInt16(pattern, 4) == 0x200A && BitConverter.ToUInt32(pattern, 22) == 0x2021)
        {
            BitConverter.TryWriteBytes(pattern.AsSpan(26), BitConverter.ToUInt32(pattern, 26) - 1);
            series.PC.SetBytesProperty(Id(f, 0x8116), pattern);
        }
        series.PC.SetBooleanProperty(Id(f, 0x8107), false);
        series.PC.SetInt32Property(Id(f, 0x8110), 0);
        series.PC.SetInt32Property(Id(f, 0x8111), 0);
        series.PC.SetInt32Property(Id(f, 0x8112), 9);
        series.PC.SetInt32Property(Id(f, 0x8552, C), 1620625);
        series.PC.SetStringProperty(Id(f, 0x8554, C), "16.0");
        series.PC.SetDateTimeProperty(PropertyID.PidTagLastModificationTime, new DateTime(2026, 12, 26, 20, 25, 15, DateTimeKind.Utc));
        series.SaveChanges();
    }

    private static string Unchanged(Ics item) => string.Join("\n", item.Canon().Split('\n').Where(l => !l.StartsWith("LAST-MODIFIED:", StringComparison.Ordinal)));
    private static string[] Of(Ics item, params string[] names) => item.Canon().Split('\n').Where(l => names.Any(n => l.StartsWith(n, StringComparison.Ordinal))).Order(StringComparer.Ordinal).ToArray();

    /// <summary>The first date is ticked off, and then the second one, which is in another task when the reminder has another clock time there.</summary>
    [Theory]
    [InlineData("one task, and the next date is a moved one", "073000", "FREQ=WEEKLY;COUNT=60", false, 1, false)]
    [InlineData("two tasks", "180000", "FREQ=WEEKLY;COUNT=60", true, 2, false)]
    [InlineData("every day", "073000", "FREQ=DAILY;COUNT=400", false, 2, false)]
    [InlineData("one task, and the copy has no pattern", "073000", "FREQ=WEEKLY;COUNT=60", false, 1, true)]
    [InlineData("two tasks, and the copy has no pattern", "180000", "FREQ=WEEKLY;COUNT=60", true, 2, true)]
    [InlineData("every day, and the copy has no pattern", "073000", "FREQ=DAILY;COUNT=400", false, 2, true)]
    public void A_date_that_is_ticked_off_is_a_finished_date_of_the_same_task(string name, string time, string rule, bool alarm, int items, bool bare)
    {
        Assert.NotEmpty(name);
        if (!Here) return;
        string source = Tokyo(time, rule, alarm);
        int step = rule.Contains("DAILY") ? 1 : 7;
        var back = CalendarLoop.Run(source, twice: [0], edit: (f, folder) =>
        {
            Assert.Equal(items + 1, folder.MessageCount);
            Tick(f, folder.GetMessage(0), folder.GetMessage(items), Day(folder.GetMessage(0), f).AddDays(step), bare);
        });
        Assert.Empty(back.Codes);
        Assert.Equal(2, back.Events.Count);
        // All of the task as it was. Only the time of the last change is that of the tick.
        Assert.Equal(Unchanged(Ics.Read(source).Parts[0]), Unchanged(back.Events[0]));
        Assert.Contains("LAST-MODIFIED:20", back.Events[0].Canon());
        Assert.Equal([$"DTSTART;TZID=Asia/Tokyo:20270104T{time}", $"DUE;TZID=Asia/Tokyo:20270104T{time}", "PERCENT-COMPLETE:100", $"RECURRENCE-ID;TZID=Asia/Tokyo:20270104T{time}", "STATUS:COMPLETED", "SUMMARY:Report", "UID:7a2e"],
            Of(back.Events[1], "DTSTART", "DUE", "PERCENT-COMPLETE", "RECURRENCE-ID", "STATUS", "SUMMARY", "UID", "RRULE", "EXDATE", "RDATE"));
        Assert.Equal(alarm, back.Events[1].Canon().Contains("VALARM"));
    }

    private static string Task(string zone, string time, string rule, bool alarm) => Head + $"DTSTART;TZID={zone}:20270104T{time}\nDUE;TZID={zone}:20270104T{time}\nRRULE:{rule}\n" + (alarm ? Alarm : "") + End;

    /// <summary>
    /// One or two dates are ticked off, by a person (the fields with the times stay as the import wrote them, for the first date) or by MarkComplete() of the
    /// object model (they are emptied). Also for a task of the zone of this computer, which is one ordinary task.
    /// </summary>
    [Theory]
    [InlineData("Asia/Tokyo", "073000", "FREQ=WEEKLY;COUNT=60", false, 1, 1, false)]
    [InlineData("Asia/Tokyo", "073000", "FREQ=WEEKLY;COUNT=60", false, 1, 2, false)]
    [InlineData("Asia/Tokyo", "073000", "FREQ=WEEKLY;COUNT=60", false, 1, 2, true)]
    [InlineData("Asia/Tokyo", "180000", "FREQ=WEEKLY;COUNT=60", true, 2, 2, false)]
    [InlineData("Asia/Tokyo", "073000", "FREQ=WEEKLY", false, 1, 1, false)]
    [InlineData("Asia/Tokyo", "073000", "FREQ=WEEKLY", false, 1, 2, true)]
    [InlineData("Europe/Paris", "090000", "FREQ=DAILY;COUNT=60", true, 1, 1, false)]
    [InlineData("Europe/Paris", "090000", "FREQ=DAILY;COUNT=60", true, 1, 2, false)]
    [InlineData("Europe/Paris", "090000", "FREQ=DAILY;COUNT=60", true, 1, 1, true)]
    [InlineData("Europe/Paris", "090000", "FREQ=DAILY;COUNT=60", true, 1, 2, true)]
    [InlineData("Europe/Paris", "090000", "FREQ=WEEKLY", false, 1, 1, false)]
    [InlineData("Europe/Paris", "090000", "FREQ=WEEKLY", false, 1, 2, false)]
    [InlineData("Europe/Paris", "090000", "FREQ=WEEKLY", false, 1, 1, true)]
    [InlineData("Europe/Paris", "090000", "FREQ=WEEKLY", false, 1, 2, true)]
    [InlineData("Europe/Copenhagen", "233000", "FREQ=WEEKLY;COUNT=10", true, 1, 2, false)]
    public void Dates_that_are_ticked_off_are_finished_dates_with_their_times(string zone, string time, string rule, bool alarm, int items, int ticks, bool emptied)
    {
        if (!Here) return;
        string source = Task(zone, time, rule, alarm);
        int step = rule.Contains("DAILY") ? 1 : 7;
        var back = CalendarLoop.Run(source, twice: Enumerable.Repeat(0, ticks).ToArray(), edit: (f, folder) =>
        {
            Assert.Equal(items + ticks, folder.MessageCount);
            for (int n = 0; n < ticks; n++) Tick(f, folder.GetMessage(0), folder.GetMessage(items + n), Day(folder.GetMessage(0), f).AddDays(step), emptied: emptied, later: n > 0);
        });
        Assert.DoesNotContain(back.Codes, c => c != "recurrence-end-added");
        Assert.Equal(1 + ticks, back.Events.Count);
        Assert.Equal(Unchanged(Ics.Read(source).Parts[0]), Unchanged(back.Events[0]));
        for (int n = 0; n < ticks; n++)
        {
            string at = $"{new DateTime(2027, 1, 4).AddDays(n * step):yyyyMMdd}T{time}";
            Assert.Equal([$"DTSTART;TZID={zone}:{at}", $"DUE;TZID={zone}:{at}", "PERCENT-COMPLETE:100", $"RECURRENCE-ID;TZID={zone}:{at}", "STATUS:COMPLETED", "SUMMARY:Report", "UID:7a2e"],
                Of(back.Events[1 + n], "DTSTART", "DUE", "PERCENT-COMPLETE", "RECURRENCE-ID", "STATUS", "SUMMARY", "UID", "RRULE", "EXDATE", "RDATE"));
            Assert.Equal(alarm, back.Events[1 + n].Canon().Contains("VALARM"));
        }
    }

    /// <summary>
    /// A value that Outlook sets by itself at a tick is no change. The same key with another value is something that the user did besides the tick:
    /// the hours of work, a flag, the owner, "do not archive". Then it is no plain tick.
    /// </summary>
    [Theory]
    [InlineData("the task", 0x8110, "T", 90, true)]             // actual work, in minutes
    [InlineData("the task", 0x8111, "T", 120, true)]            // total work
    [InlineData("the task", 0x8530, "C", "Call back", true)]    // the text of a flag
    [InlineData("the task", 0x0063, "", true, false)]            // asks for an answer
    [InlineData("the task", 0x0C17, "", true, true)]
    [InlineData("the task", 0x0E2B, "", 1, true)]               // flagged
    [InlineData("the task", 0x812B, "T", "x", true)]
    [InlineData("the copy", 0x0023, "", true, true)]            // asks for a delivery report
    [InlineData("the copy", 0x0029, "", true, true)]            // asks for a read receipt
    [InlineData("the copy", 0x850E, "C", true, true)]           // do not archive
    [InlineData("the copy", 0x8510, "C", 8, false)]
    [InlineData("the copy", 0x8103, "T", true, true)]           // a task of a team
    [InlineData("the copy", 0x8127, "T", "Lead", true)]         // the role
    [InlineData("the copy", 0x811F, "T", "Bo", true)]           // the owner
    [InlineData("the copy", 0x8121, "T", "Cara", true)]         // who gave it
    [InlineData("the copy", 0x8124, "T", true, false)]
    [InlineData("the copy", 0x812A, "T", 2, true)]
    [InlineData("the copy", 0x812C, "T", true, false)]
    [InlineData("the copy", 0x8501, "C", 30, false)]             // minutes of the reminder
    public void A_value_that_the_user_changed_besides_the_tick_is_not_passed_over(string where, int id, string set, object value, bool shown)
    {
        if (!Here) return;
        var back = CalendarLoop.Run(Task("Europe/Paris", "090000", "FREQ=WEEKLY;COUNT=10", alarm: true), twice: [0], edit: (f, folder) =>
        {
            Tick(f, folder.GetMessage(0), folder.GetMessage(1), Day(folder.GetMessage(0), f).AddDays(7), emptied: false);
            MessageObject item = folder.GetMessage(where == "the task" ? 0 : 1);
            PropertyID key = set == "" ? (PropertyID)id : Id(f, id, set == "T" ? T : C);
            if (value is int number) item.PC.SetInt32Property(key, number); else if (value is bool flag) item.PC.SetBooleanProperty(key, flag); else item.PC.SetStringProperty(key, (string)value);
            item.SaveChanges();
        });
        // No plain tick: the items are two tasks, the value of the user is in the file. The copy has no mark, so its hour is the one of the field, without a zone, and the report says so.
        Assert.Equal(2, back.Events.Count);
        Assert.DoesNotContain(back.Events, e => e.Canon().Contains("RECURRENCE-ID"));
        Assert.All(back.Events, e => Assert.EndsWith("T090000", e.First("DTSTART") ?? e.First("DUE")));
        Assert.Equal(["calendar-task-time-local"], back.Codes.Where(c => c.StartsWith("calendar-task-time")));
        // Outlook has no place to type the others, and the export has none for them in any task.
        if (shown) Assert.Contains(back.Events, e => e.Canon().Contains($"/{id:X4}/"));
    }

    /// <summary>
    /// Two tasks that differ in nothing but their ID, and the first date of each is ticked off. Each finished copy fits both. No guess: it stays a task of its own.
    /// Its time is certain, as both tasks have it. The ticked tasks have that date left out.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_copy_that_fits_two_tasks_is_given_to_neither(bool emptied)
    {
        if (!Here) return;
        string one = Task("Europe/Paris", "090000", "FREQ=WEEKLY;COUNT=10", alarm: true);
        var back = CalendarLoop.Run(one + one.Replace("UID:7a2e", "UID:7a2f"), twice: [0], edit: (f, folder) =>
        {
            Assert.Equal(4, folder.MessageCount);
            for (int n = 0; n < 4; n += 2) Tick(f, folder.GetMessage(n), folder.GetMessage(n + 1), Day(folder.GetMessage(n), f).AddDays(7), emptied: emptied);
        });
        Assert.True(back.Events.Count == 4, string.Join("\n", back.Issues));
        Assert.DoesNotContain(back.Codes, c => c != "calendar-value-kept");
        List<Ics> copies = back.Events.Where(e => e.Canon().Contains("STATUS:COMPLETED")).ToList();
        Assert.Equal(2, copies.Count);
        Assert.All(copies, copy =>
        {
            Assert.Equal(["DTSTART;TZID=Europe/Paris:20270104T090000", "DUE;TZID=Europe/Paris:20270104T090000"], Of(copy, "DTSTART", "DUE", "RECURRENCE-ID"));
            Assert.DoesNotContain(Assert.Single(Of(copy, "UID")), new[] { "UID:7a2e", "UID:7a2f" });
        });
        Assert.Equal(2, back.Events.Count(e => e.Canon().Contains("EXDATE;TZID=Europe/Paris:20270104T090000") && e.Canon().Contains("DTSTART;TZID=Europe/Paris:20270104T090000")));
    }

    /// <summary>A task with days only has no time to lose. Its ticked date is a finished task of its own with its day, as before, and nothing is reported as lost.</summary>
    [Fact]
    public void A_ticked_date_of_a_task_with_days_only_is_a_finished_task()
    {
        if (!Here) return;
        string source = Head + "DTSTART;VALUE=DATE:20270104\nDUE;VALUE=DATE:20270104\nRRULE:FREQ=WEEKLY;COUNT=10\n" + End;
        var back = CalendarLoop.Run(source, twice: [0], edit: (f, folder) => Tick(f, folder.GetMessage(0), folder.GetMessage(1), Day(folder.GetMessage(0), f).AddDays(7), emptied: false));
        Assert.True(back.Events.Count == 2, string.Join("\n", back.Issues));
        Assert.DoesNotContain("calendar-task-time-omitted", back.Codes);
        Assert.Equal(["DTSTART;VALUE=DATE:20270111", "DUE;VALUE=DATE:20270111"], Of(back.Events.Single(e => !e.Canon().Contains("STATUS:COMPLETED")), "DTSTART", "DUE"));
        Assert.Equal(["DTSTART;VALUE=DATE:20270104", "DUE;VALUE=DATE:20270104"], Of(back.Events.Single(e => e.Canon().Contains("STATUS:COMPLETED")), "DTSTART", "DUE"));
    }

    /// <summary>The finished copy is deleted in Outlook, so that date is nowhere.</summary>
    [Fact]
    public void A_date_that_is_ticked_off_and_deleted_is_left_out()
    {
        if (!Here) return;
        string source = Tokyo("180000", "FREQ=WEEKLY;COUNT=60", alarm: true);
        var back = CalendarLoop.Run(source, edit: (f, folder) => Tick(f, folder.GetMessage(0), null, Day(folder.GetMessage(0), f).AddDays(7)));
        Assert.Empty(back.Codes);
        Ics item = Assert.Single(back.Events);
        Assert.Equal(Unchanged(Ics.Read(source.Replace("RRULE:", "EXDATE;TZID=Asia/Tokyo:20270104T180000\nRRULE:")).Parts[0]), Unchanged(item));
    }

    /// <summary>
    /// Only the title was changed in Outlook 16, before or between ticks. Outlook leaves the old title as the
    /// topic of the item, so it can be seen that nothing else is another: the days and the pattern are those of the import, and its times still fit them.
    /// It is the one task with its times and the new title. It came back as tasks with days only, and that held everything back.
    /// A task that is several in Outlook is one again when all of them have the new title.
    /// </summary>
    [Theory]
    [InlineData("073000", "FREQ=WEEKLY", false, 0, true)]
    [InlineData("073000", "FREQ=WEEKLY", false, 3, true)]
    [InlineData("073000", "FREQ=WEEKLY", false, 3, false)]
    [InlineData("073000", "FREQ=DAILY", true, 2, false)]
    [InlineData("180000", "FREQ=WEEKLY;COUNT=60", true, 2, true)]
    public void A_task_of_which_only_the_title_was_changed_keeps_its_times(string time, string rule, bool alarm, int ticks, bool emptied)
    {
        if (!Here) return;
        string source = Tokyo(time, rule, alarm);
        int step = rule.Contains("DAILY") ? 1 : 7, items = 0;
        var back = CalendarLoop.Run(source, twice: Enumerable.Repeat(0, ticks).ToArray(), edit: (f, folder) =>
        {
            items = folder.MessageCount - ticks;
            for (int n = 0; n < folder.MessageCount; n++)
            {
                MessageObject item = folder.GetMessage(n);
                Assert.Equal("Report", item.PC.GetStringProperty(PropertyID.PidTagConversationTopic));
                item.PC.SetStringProperty(PropertyID.PidTagSubject, "New title");
                item.SaveChanges();
            }
            for (int n = 0; n < ticks; n++) Tick(f, folder.GetMessage(0), folder.GetMessage(items + n), Day(folder.GetMessage(0), f).AddDays(step), emptied: emptied, later: n > 0);
        });
        Assert.DoesNotContain(back.Codes, c => c != "recurrence-end-added");
        Assert.Equal(1 + ticks, back.Events.Count);
        Assert.Equal(Unchanged(Ics.Read(source.Replace("SUMMARY:Report", "SUMMARY:New title")).Parts[0]), Unchanged(back.Events[0]));
        for (int n = 0; n < ticks; n++)
        {
            string at = $"{new DateTime(2027, 1, 4).AddDays(n * step):yyyyMMdd}T{time}";
            Assert.Equal([$"DTSTART;TZID=Asia/Tokyo:{at}", $"DUE;TZID=Asia/Tokyo:{at}", $"RECURRENCE-ID;TZID=Asia/Tokyo:{at}", "STATUS:COMPLETED", "SUMMARY:New title"], Of(back.Events[1 + n], "DTSTART", "DUE", "RECURRENCE-ID", "STATUS", "SUMMARY"));
        }
    }

    /// <summary>One of the two tasks of a task has a new title. They are two tasks then, each with its title, its dates and its times, and nothing is held back.</summary>
    [Fact]
    public void One_of_the_tasks_of_a_task_with_a_new_title_stays_apart()
    {
        if (!Here) return;
        string source = Tokyo("180000", "FREQ=WEEKLY;COUNT=60", alarm: true);
        var back = CalendarLoop.Run(source, edit: (f, folder) =>
        {
            Assert.Equal(2, folder.MessageCount);
            MessageObject series = folder.GetMessage(0);
            series.PC.SetStringProperty(PropertyID.PidTagSubject, "New title");
            series.SaveChanges();
        });
        Assert.DoesNotContain("calendar-task-time-omitted", back.Codes);
        Assert.Contains("calendar-event-apart", back.Codes);
        Assert.Equal(["SUMMARY:New title", "SUMMARY:Report"], back.Events.SelectMany(e => Of(e, "SUMMARY")).Order());
        Assert.Equal(["DTSTART;TZID=Asia/Tokyo:20270104T180000", "DTSTART;TZID=Asia/Tokyo:20270329T180000", "DUE;TZID=Asia/Tokyo:20270104T180000", "DUE;TZID=Asia/Tokyo:20270329T180000"], back.Events.SelectMany(e => Of(e, "DTSTART", "DUE")).Order(StringComparer.Ordinal));
    }

    /// <summary>More than a tick, and nothing says what the title was: the parts stay apart, each with its own dates, and the report says so.</summary>
    [Fact]
    public void A_task_that_was_changed_besides_stays_apart()
    {
        if (!Here) return;
        string source = Tokyo("180000", "FREQ=WEEKLY;COUNT=60", alarm: true);
        var back = CalendarLoop.Run(source, edit: (f, folder) =>
        {
            MessageObject series = folder.GetMessage(0);
            series.PC.SetStringProperty(PropertyID.PidTagSubject, "New");
            series.PC.SetStringProperty(PropertyID.PidTagConversationTopic, "New");
            Tick(f, series, null, Day(series, f).AddDays(7));
        });
        Assert.Contains("calendar-event-apart", back.Codes);
        // Outlook has emptied the fields with the times. Each date is on the same day in Tokyo and here, so the time of before fits.
        Assert.DoesNotContain("calendar-task-time-omitted", back.Codes);
        Assert.All(back.Events, e => Assert.All(Of(e, "DTSTART", "DUE", "EXDATE"), l => Assert.EndsWith("T180000", l)));
        Assert.Equal(2, back.Events.Count);
        Assert.Single(back.Events, e => e.Canon().Contains("SUMMARY:New"));
    }

    /// <summary>The dates of the summer are moved ones in the pattern. Thirteen dates are passed without a copy, and the task is on a moved one.</summary>
    [Fact]
    public void Many_dates_are_passed_up_to_one_that_was_moved()
    {
        if (!Here) return;
        string source = Tokyo("073000", "FREQ=WEEKLY;COUNT=60");
        var back = CalendarLoop.Run(source, edit: (f, folder) => Tick(f, folder.GetMessage(0), null, new DateTime(2027, 4, 5)));
        Assert.Empty(back.Codes);
        Ics item = Assert.Single(back.Events);
        string[] left = Of(item, "EXDATE");
        Assert.Equal(Enumerable.Range(0, 13).Select(i => $"EXDATE;TZID=Asia/Tokyo:{new DateTime(2027, 1, 4).AddDays(7 * i):yyyyMMdd}T073000"), left);
        Assert.Equal(Unchanged(Ics.Read(source).Parts[0]), string.Join("\n", Unchanged(item).Split('\n').Where(l => !l.StartsWith("EXDATE", StringComparison.Ordinal))));
    }

    /// <summary>The second task has the dates of the summer. Its first one is ticked off.</summary>
    [Fact]
    public void A_date_of_the_second_task_is_ticked_off()
    {
        if (!Here) return;
        string source = Tokyo("180000", "FREQ=WEEKLY;COUNT=60", alarm: true);
        var back = CalendarLoop.Run(source, twice: [1], edit: (f, folder) =>
        {
            Assert.Equal(new DateTime(2027, 3, 29), Day(folder.GetMessage(1), f));
            Tick(f, folder.GetMessage(1), folder.GetMessage(2), new DateTime(2027, 4, 5));
        });
        Assert.Empty(back.Codes);
        Assert.Equal(2, back.Events.Count);
        Assert.Equal(Unchanged(Ics.Read(source).Parts[0]), Unchanged(back.Events[0]));
        Assert.Equal(["RECURRENCE-ID;TZID=Asia/Tokyo:20270329T180000", "STATUS:COMPLETED"], Of(back.Events[1], "RECURRENCE-ID", "STATUS"));
    }

    // ------------------------------------------------------------------ dates of several of the tasks are ticked off

    /// <summary>The last date of a task is ticked off: Outlook keeps no copy, the task itself is the finished date. As Outlook 16 left the second task of "every day over midnight".</summary>
    private static void Finish(PSTFile f, MessageObject series)
    {
        Tick(f, series, null, Day(series, f));
        series.PC.SetInt32Property(Id(f, 0x8101), 2);
        series.PC.SetExternalProperty(Id(f, 0x8102), PropertyTypeName.PtypFloating64, BitConverter.GetBytes(1.0));
        series.PC.SetBooleanProperty(Id(f, 0x811C), true);
        series.PC.SetBooleanProperty(Id(f, 0x8109), true);
        series.PC.SetDateTimeProperty(Id(f, 0x810F), new DateTime(2026, 12, 27, 0, 0, 0, DateTimeKind.Utc));
        series.PC.SetInt32Property((PropertyID)0x1080, 1280);
        // Seen for a task without a reminder. That Outlook turns the reminder of a task off when it finishes it is seen for the copies only.
        if (series.PC.GetBooleanProperty(Id(f, 0x8503, C)) is not null) series.PC.SetBooleanProperty(Id(f, 0x8503, C), false);
        series.SaveChanges();
    }

    private static List<DateTime> DaysOf(PSTFile f, MessageObject series) => Mail2Pst.Core.Reverse.MeetingSeries.TaskDays(series.PC.GetBytesProperty(Id(f, 0x8116)))!.Value.Plain.Order().ToList();

    private static void Finished(CalendarLoop.Result back, string source, params string[] dates)
    {
        Assert.DoesNotContain(back.Codes, c => c != "recurrence-end-added");
        Assert.Equal(Unchanged(Ics.Read(source).Parts[0]), Unchanged(back.Events[0]));
        Assert.Equal(dates.Select(d => $"RECURRENCE-ID;TZID=Asia/Tokyo:{d}T073000|DTSTART;TZID=Asia/Tokyo:{d}T073000|STATUS:COMPLETED").Order(),
            back.Events.Skip(1).Select(e => string.Join("|", Of(e, "RECURRENCE-ID", "DTSTART", "STATUS").OrderByDescending(l => l[0] == 'R').ThenBy(l => l[0] != 'D'))).Order());
    }

    /// <summary>
    /// A task of Tokyo for every day with a reminder is seven tasks here for 60 years. Dates of the first three are ticked off: the winters, the summers, and the winters from 2046 on, as in the file that
    /// Outlook 16 ticked. The third begins in 2046: the dates of the rule are looked at that far. It came back as days only and was held back.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public void Dates_of_every_task_of_the_one_task_are_ticked_off(int ticks, bool emptied)
    {
        if (!Here) return;
        string source = Tokyo("073000", "FREQ=DAILY", alarm: true);
        var back = CalendarLoop.Run(source, twice: Enumerable.Range(0, 3).SelectMany(p => Enumerable.Repeat(p, ticks)).ToArray(), edit: (f, folder) =>
        {
            int parts = folder.MessageCount - 3 * ticks;
            Assert.Equal(7, parts);
            Assert.Equal([new DateTime(2027, 1, 3), new DateTime(2027, 3, 29), new DateTime(2046, 10, 28)], Enumerable.Range(0, 3).Select(p => Day(folder.GetMessage(p), f)));
            for (int p = 0; p < 3; p++)
                for (int n = 0; n < ticks; n++) Tick(f, folder.GetMessage(p), folder.GetMessage(parts + p * ticks + n), Day(folder.GetMessage(p), f).AddDays(1), bare: p < 2, emptied: emptied, later: n > 0);
        });
        Finished(back, source, new[] { new DateTime(2027, 1, 4), new DateTime(2027, 3, 29), new DateTime(2046, 10, 29) }.SelectMany(d => Enumerable.Range(0, ticks).Select(n => d.AddDays(n).ToString("yyyyMMdd"))).ToArray());
    }

    /// <summary>
    /// So many dates of each of the tasks are ticked off, in turn. Whatever the numbers, it is the one task again with those dates finished at their times, and nothing is reported.
    /// A copy of a date of a large pattern has no pattern, as Outlook 16 left them.
    /// </summary>
    [Theory]
    [InlineData("Asia/Tokyo", "073000", "FREQ=DAILY", true, "5,0,0")]
    [InlineData("Asia/Tokyo", "073000", "FREQ=DAILY", true, "0,4,0")]
    [InlineData("Asia/Tokyo", "073000", "FREQ=DAILY", true, "0,0,3")]
    [InlineData("Asia/Tokyo", "073000", "FREQ=DAILY", true, "1,7,2")]
    [InlineData("Asia/Tokyo", "073000", "FREQ=DAILY", false, "4,0,0")]
    [InlineData("Asia/Tokyo", "073000", "FREQ=DAILY", false, "0,3,0")]
    [InlineData("Asia/Tokyo", "073000", "FREQ=DAILY", false, "0,0,2")]
    [InlineData("Asia/Tokyo", "073000", "FREQ=DAILY", false, "3,2,4")]
    [InlineData("America/New_York", "183000", "FREQ=DAILY", false, "3,2,2")]
    [InlineData("America/New_York", "183000", "FREQ=DAILY", true, "2,3,1")]
    [InlineData("Asia/Tokyo", "180000", "FREQ=WEEKLY", true, "3,2,0")]      // the third one goes on after 20 years
    [InlineData("Asia/Tokyo", "180000", "FREQ=WEEKLY;COUNT=60", true, "0,4")]
    [InlineData("Australia/Sydney", "080000", "FREQ=WEEKLY", true, "2,1,3")]
    public void Any_number_of_ticks_on_any_of_the_tasks_gives_the_one_task(string zone, string time, string rule, bool alarm, string ticks)
    {
        if (!Here) return;
        string source = Task(zone, time, rule, alarm);
        int[] counts = ticks.Split(',').Select(int.Parse).ToArray();
        var back = CalendarLoop.Run(source, twice: Enumerable.Range(0, counts.Length).SelectMany(p => Enumerable.Repeat(p, counts[p])).ToArray(), edit: (f, folder) =>
        {
            // A task for every day is more tasks than are ticked here: 60 years of it.
            int copy = folder.MessageCount - counts.Sum();
            Assert.InRange(copy, rule == "FREQ=DAILY" ? 6 : counts.Length, rule == "FREQ=DAILY" ? 7 : counts.Length);
            for (int round = 0; round < counts.Max(); round++)
                for (int p = 0; p < counts.Length; p++)
                {
                    if (round >= counts[p]) continue;
                    MessageObject task = folder.GetMessage(p);
                    byte[] pattern = task.PC.GetBytesProperty(Id(f, 0x8116));
                    var (plain, moved) = Mail2Pst.Core.Reverse.MeetingSeries.TaskDays(pattern, new DateTime(2030, 1, 1))!.Value;
                    DateTime next = plain.Concat(moved).Where(d => d > Day(task, f)).Min();
                    Tick(f, task, folder.GetMessage(copy + counts.Take(p).Sum() + round), next, bare: pattern.Length > 6000, emptied: p % 2 == 0, later: round > 0);
                }
        });
        Assert.DoesNotContain(back.Codes, c => c != "recurrence-end-added");
        Assert.Equal(1 + counts.Sum(), back.Events.Count);
        Assert.Equal(Unchanged(Ics.Read(source).Parts[0]), Unchanged(back.Events[0]));
        var dates = back.Events.Skip(1).Select(e => Of(e, "RECURRENCE-ID", "STATUS", "DTSTART")).ToList();
        Assert.All(dates, d => Assert.True(d.Length == 3 && d[1].StartsWith($"RECURRENCE-ID;TZID={zone}:", StringComparison.Ordinal) && d[1].EndsWith("T" + time, StringComparison.Ordinal) && d[2] == "STATUS:COMPLETED" && d[0][7..] == d[1][13..], string.Join("|", d)));
        Assert.Equal(dates.Count, dates.Select(d => d[1]).Distinct().Count());
    }

    /// <summary>What a person does: the dates of the winter are ticked off until the clock changes, then dates of the task for the summer.</summary>
    [Fact]
    public void The_winter_is_ticked_off_to_its_last_date_and_then_the_summer()
    {
        if (!Here) return;
        string source = Head + "DTSTART;TZID=Asia/Tokyo:20270323T073000\nDUE;TZID=Asia/Tokyo:20270323T073000\nRRULE:FREQ=DAILY\n" + Alarm + End;
        var back = CalendarLoop.Run(source, twice: [0, 0, 0, 0, 0, 0, 1, 1], edit: (f, folder) =>
        {
            Assert.Equal([new DateTime(2027, 3, 22), new DateTime(2027, 3, 29)], Enumerable.Range(0, 2).Select(p => Day(folder.GetMessage(p), f)));
            int at = folder.MessageCount - 8;
            // After 27 March the next date of the winters is the day in October with two dates.
            for (int n = 0; n < 6; n++) Tick(f, folder.GetMessage(0), folder.GetMessage(at + n), n < 5 ? new DateTime(2027, 3, 23 + n) : new DateTime(2027, 10, 31), bare: true, emptied: false, later: n > 0);
            for (int n = 0; n < 2; n++) Tick(f, folder.GetMessage(1), folder.GetMessage(at + 6 + n), new DateTime(2027, 3, 30 + n), bare: true, emptied: false, later: n > 0);
        });
        Finished(back, source, Enumerable.Range(23, 8).Select(d => $"202703{d}").ToArray());
    }

    /// <summary>
    /// Without a reminder the task for every day is one task, and the day in October with two dates has its earlier date in a second one, one date a year. Every date of that one is
    /// ticked off: the last one leaves no copy, the task itself is finished. The first task is ticked off into the summer, so what is left of it begins as many days
    /// from its days in Tokyo as the dates of the second one: its mark says that it has the later date of such a day.
    /// </summary>
    [Fact]
    public void A_task_of_the_one_task_is_ticked_off_to_its_end()
    {
        if (!Here) return;
        string source = Head + "DTSTART;TZID=Asia/Tokyo:20270323T073000\nDUE;TZID=Asia/Tokyo:20270323T073000\nRRULE:FREQ=DAILY\n" + End;
        var second = new List<DateTime>();
        int[] days = [22, 23, 24, 25, 26, 27, 29, 30, 31];     // here 28 March has no date
        var back = CalendarLoop.Run(source, twice: [.. Enumerable.Repeat(0, 8), .. Enumerable.Repeat(1, 11)], edit: (f, folder) =>
        {
            int parts = folder.MessageCount - 19;
            Assert.Equal(6, parts);
            for (int n = 0; n < 8; n++) Tick(f, folder.GetMessage(0), folder.GetMessage(parts + n), new DateTime(2027, 3, days[n + 1]), later: n > 0);
            second.AddRange(DaysOf(f, folder.GetMessage(1)));
            Assert.Equal(new DateTime(2027, 10, 31), second[0]);
            Assert.Equal(12, second.Count);     // as many years as a pattern has room for, with every other day left out
            for (int n = 0; n < second.Count - 1; n++) Tick(f, folder.GetMessage(1), folder.GetMessage(parts + 8 + n), second[n + 1], later: n > 0);
            Finish(f, folder.GetMessage(1));
        });
        // In Tokyo the earlier date of such a day is on the same day of the month.
        Finished(back, source, [.. Enumerable.Range(23, 8).Select(d => $"202703{d}"), .. second.Select(d => d.ToString("yyyyMMdd"))]);
    }

    /// <summary>
    /// The first of the tasks is ticked off to its end, so Outlook finished it: the winter of a task of eight days, of which two are in the summer. What the task was
    /// before is in its mark. The dates that are left are all in the summer, a day later here than a pattern from the first day counts: the file is read with their days
    /// (the check of the file lost the last date).
    /// With every date ticked off no item shows the task itself any more. Then each date is a finished task with its day and its time.
    /// </summary>
    [Theory]
    [InlineData("FREQ=DAILY;COUNT=8", true, 1, 7, true)]
    [InlineData("FREQ=DAILY;COUNT=8", true, 0, 6, true)]
    [InlineData("FREQ=DAILY;COUNT=8", true, 2, 8, false)]
    [InlineData("FREQ=DAILY;COUNT=6", false, 0, 6, false)]
    public void The_first_task_is_ticked_off_to_its_end(string rule, bool alarm, int summer, int finished, bool one)
    {
        if (!Here) return;
        string source = Head + $"DTSTART;TZID=Asia/Tokyo:20270323T073000\nDUE;TZID=Asia/Tokyo:20270323T073000\nRRULE:{rule}\n" + (alarm ? Alarm : "") + End;
        int parts = rule.EndsWith('8') ? 2 : 1, copies = 5 + Math.Min(summer, 1);
        var back = CalendarLoop.Run(source, twice: [.. Enumerable.Repeat(0, 5), .. Enumerable.Repeat(1, Math.Min(summer, 1))], edit: (f, folder) =>
        {
            Assert.Equal(parts + copies, folder.MessageCount);
            for (int n = 0; n < 5; n++) Tick(f, folder.GetMessage(0), folder.GetMessage(parts + n), new DateTime(2027, 3, 23 + n), later: n > 0);
            Finish(f, folder.GetMessage(0));
            if (summer > 0) Tick(f, folder.GetMessage(1), folder.GetMessage(parts + 5), new DateTime(2027, 3, 30), emptied: false);
            if (summer > 1) Finish(f, folder.GetMessage(1));
        });
        if (one) { Finished(back, source, Enumerable.Range(23, finished).Select(d => $"202703{d}").ToArray()); return; }
        Assert.Equal(finished, back.Events.Count);
        Assert.DoesNotContain("calendar-task-time-omitted", back.Codes);
        Assert.All(back.Events, e => Assert.Equal(["STATUS:COMPLETED"], Of(e, "STATUS", "RRULE", "RECURRENCE-ID")));
        Assert.Equal(Enumerable.Range(23, finished).Select(d => $"DTSTART;TZID=Asia/Tokyo:202703{d}T073000"), back.Events.Select(e => Of(e, "DTSTART").Single()).Order());
    }

    /// <summary>
    /// The tasks cannot be one again: here the task for the summers is not exported. Dates were ticked off, with emptied fields as by MarkComplete(). Then every item is a task
    /// of its own, and the check of the file holds: the calendar is handed over. The finished copies have their times. The two that go on have only days, as 07:30 in Tokyo is
    /// the day before here in winter and the rule counts the days of here, and they say so.
    /// The copies said nothing, and the day where the patterns end was compared on one side only (readback-mismatch).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Tasks_that_cannot_be_one_again_have_what_is_certain(bool alarm)
    {
        if (!Here) return;
        int parts = alarm ? 7 : 6;
        // All but the second one.
        var back = CalendarLoop.Run(Tokyo("073000", "FREQ=DAILY", alarm), twice: [0, 0, 2], rows: Enumerable.Range(0, parts + 3).Where(r => r != 1).ToHashSet(), edit: (f, folder) =>
        {
            Assert.Equal(parts + 3, folder.MessageCount);
            for (int n = 0; n < 2; n++) Tick(f, folder.GetMessage(0), folder.GetMessage(parts + n), new DateTime(2027, 1, 4 + n), bare: true, later: n > 0);
            Tick(f, folder.GetMessage(2), folder.GetMessage(parts + 2), Day(folder.GetMessage(2), f).AddDays(alarm ? 1 : 364));
        });
        Assert.Equal(parts + 2, back.Events.Count);
        Assert.Equal(parts - 1, back.Numbers.Single(n => n.Code == "calendar-task-time-omitted").Items);
        var ended = back.Events.ToLookup(e => Of(e, "STATUS").SequenceEqual(["STATUS:COMPLETED"]));
        Assert.All(ended[false], e => Assert.All(Of(e, "DTSTART", "DUE", "RECURRENCE-ID", "EXDATE", "RDATE"), l => Assert.Contains(";VALUE=DATE:", l)));
        Assert.Equal(3, ended[true].Count());
        Assert.All(ended[true], e => Assert.All(Of(e, "DTSTART", "DUE"), l => Assert.Matches("TZID=Asia/Tokyo:\\d{8}T073000$", l)));
    }

    /// <summary>
    /// The check of the file compares a series for 30 years from the year of its first day. That day is one of this computer, not of UTC: on 1 January it was
    /// taken for the year before, and the file was held back.
    /// </summary>
    [Theory]
    [InlineData("20270101T090000")]
    [InlineData("20270102T090000")]
    [InlineData("20280101T090000")]
    [InlineData("20271231T090000")]
    public void A_task_without_an_end_that_begins_on_the_first_of_January_comes_back(string first)
    {
        if (!Here) return;
        string source = Head + $"DTSTART;TZID=Europe/Copenhagen:{first}\nDUE;TZID=Europe/Copenhagen:{first}\nRRULE:FREQ=WEEKLY\n" + Alarm + End;
        Equal(source, CalendarLoop.Run(source));
    }

    [Theory]
    [InlineData("DTSTART;TZID=Europe/Copenhagen:20270101T003000\nDTEND;TZID=Europe/Copenhagen:20270101T013000\n")]
    [InlineData("DTSTART;TZID=Europe/Copenhagen:20280101T090000\nDTEND;TZID=Europe/Copenhagen:20280101T100000\n")]
    [InlineData("DTSTART;VALUE=DATE:20270101\nDTEND;VALUE=DATE:20270102\n")]
    [InlineData("DTSTART;VALUE=DATE:20280101\nDTEND;VALUE=DATE:20280102\n")]
    public void An_appointment_without_an_end_that_begins_on_the_first_of_January_comes_back(string times)
    {
        if (!Here) return;
        string source = Head.Replace("VTODO", "VEVENT") + times + "RRULE:FREQ=WEEKLY\n" + End.Replace("VTODO", "VEVENT");
        Assert.Contains("RRULE:FREQ=WEEKLY", CalendarLoop.Run(source).Text);
    }

    /// <summary>
    /// One of the two dates of the day in October is left out in Thunderbird, or the export is made in another year. The task comes back as it was.
    /// </summary>
    [Theory]
    [InlineData("EXDATE;TZID=Asia/Tokyo:20271031T073000\n", 2027)]
    [InlineData("EXDATE;TZID=Asia/Tokyo:20271101T073000\n", 2027)]
    [InlineData("", 2028)]
    public void A_day_with_two_dates_of_which_one_is_left_out_comes_back(string more, int year)
    {
        if (!Here) return;
        string source = Tokyo("073000", "FREQ=DAILY", more: more);
        DateTime now = Mail2Pst.Core.Calendar.CalendarEventMapper.UtcNow;
        try
        {
            var back = CalendarLoop.Run(source, edit: (_, _) => Mail2Pst.Core.Calendar.CalendarEventMapper.UtcNow = new DateTime(year, 5, 17, 12, 0, 0, DateTimeKind.Utc));
            Equal(source, back);
        }
        finally { Mail2Pst.Core.Calendar.CalendarEventMapper.UtcNow = now; }
    }

    /// <summary>
    /// Two dates with two clock times are two single tasks. The first is finished, and Outlook keeps no copy of a task that does not repeat: it is the finished date itself,
    /// as a task that is ticked off to its last date. All else in it is as the import wrote it, so it is that date of the one task. Before the tasks stayed apart.
    /// </summary>
    [Fact]
    public void A_single_date_that_is_finished_is_a_finished_date_of_the_task()
    {
        if (!Here) return;
        string source = Head + "DTSTART;TZID=Asia/Tokyo:20270322T180000\nRRULE:FREQ=WEEKLY;COUNT=2\n" + Alarm + End;
        var back = CalendarLoop.Run(source, edit: (f, folder) =>
        {
            MessageObject first = folder.GetMessage(0);
            first.PC.SetInt32Property(Id(f, 0x8101), 2);
            first.PC.SetExternalProperty(Id(f, 0x8102), PropertyTypeName.PtypFloating64, BitConverter.GetBytes(1.0));
            first.PC.SetBooleanProperty(Id(f, 0x811C), true);
            first.PC.SetDateTimeProperty(Id(f, 0x810F), new DateTime(2026, 12, 26, 0, 0, 0, DateTimeKind.Utc));
            first.PC.SetBooleanProperty(Id(f, 0x8503, C), false);
            first.SaveChanges();
        });
        Assert.Empty(back.Codes);
        Assert.Equal(2, back.Events.Count);
        Assert.Equal(Unchanged(Ics.Read(source).Parts[0]), Unchanged(back.Events[0]));
        Assert.Equal(["DTSTART;TZID=Asia/Tokyo:20270322T180000", "RECURRENCE-ID;TZID=Asia/Tokyo:20270322T180000", "STATUS:COMPLETED"], Of(back.Events[1], "DTSTART", "RECURRENCE-ID", "STATUS", "RRULE"));
    }

    /// <summary>The same, and its title was changed too: that is no plain tick, so the two stay apart.</summary>
    [Fact]
    public void A_single_date_that_is_finished_and_changed_stays_apart()
    {
        if (!Here) return;
        string source = Head + "DTSTART;TZID=Asia/Tokyo:20270322T180000\nRRULE:FREQ=WEEKLY;COUNT=2\n" + Alarm + End;
        var back = CalendarLoop.Run(source, edit: (f, folder) =>
        {
            MessageObject first = folder.GetMessage(0);
            first.PC.SetInt32Property(Id(f, 0x8101), 2);
            first.PC.SetExternalProperty(Id(f, 0x8102), PropertyTypeName.PtypFloating64, BitConverter.GetBytes(1.0));
            first.PC.SetBooleanProperty(Id(f, 0x811C), true);
            first.PC.SetDateTimeProperty(Id(f, 0x810F), new DateTime(2026, 12, 26, 0, 0, 0, DateTimeKind.Utc));
            first.PC.SetBooleanProperty(Id(f, 0x8503, C), false);
            first.Subject = "Report, done";
            first.SaveChanges();
        });
        Assert.Equal(2, back.Events.Count);
        Assert.Single(back.Events, e => e.First("STATUS") == "COMPLETED");
        Assert.Contains("calendar-event-apart", back.Codes);
    }

    /// <summary>
    /// Outlook never shows the time of a task, so nobody changes it there. A task whose day, rule or priority is new keeps the time that it had, on its new days:
    /// also in another time zone, when each date is on the same day in both.
    /// </summary>
    [Theory]
    [InlineData("Europe/Paris", "090000", "priority", true)]
    [InlineData("Europe/Paris", "090000", "priority", false)]
    [InlineData("Europe/Paris", "090000", "rule", true)]
    [InlineData("Europe/Paris", "090000", "rule", false)]
    [InlineData("America/New_York", "080000", "rule", true)]
    [InlineData("America/New_York", "080000", "priority", false)]
    [InlineData("Asia/Tokyo", "180000", "rule", false)]
    public void A_changed_task_keeps_its_time(string zone, string time, string what, bool emptied)
    {
        if (!Here) return;
        var back = CalendarLoop.Run(Task(zone, time, "FREQ=WEEKLY;COUNT=60", alarm: false), edit: (f, folder) =>
        {
            MessageObject series = folder.GetMessage(0);
            if (what == "priority") series.PC.SetInt32Property(PropertyID.PidTagImportance, 2);
            else
            {
                // It ends after 30 dates, on 26 July 2027, and no longer after 60 (MS-OXOCAL 2.2.1.44.1).
                byte[] pattern = series.PC.GetBytesProperty(Id(f, 0x8116));
                Assert.Equal(60, BitConverter.ToInt32(pattern, 30));
                BitConverter.TryWriteBytes(pattern.AsSpan(30), 30);
                BitConverter.TryWriteBytes(pattern.AsSpan(pattern.Length - 4), (uint)(new DateTime(2027, 7, 26) - new DateTime(1601, 1, 1)).TotalMinutes);
                series.PC.SetBytesProperty(Id(f, 0x8116), pattern);
            }
            Tick(f, series, null, Day(series, f).AddDays(14), emptied: emptied);
        });
        Ics item = Assert.Single(back.Events);
        Assert.DoesNotContain("calendar-task-time-omitted", back.Codes);
        Assert.Equal([$"DTSTART;TZID={zone}:20270118T{time}", $"DUE;TZID={zone}:20270118T{time}"], Of(item, "DTSTART", "DUE"));
        Assert.Equal("RRULE:FREQ=WEEKLY;BYDAY=MO;COUNT=" + (what == "rule" ? 28 : 58), Of(item, "RRULE").Single());
    }

    /// <summary>A task that does not repeat was moved to another day in Outlook. At 07:30 in Tokyo it is the day before here in winter, so the file has the day after the one of Outlook.</summary>
    [Theory]
    [InlineData("Europe/Paris", "090000", "20270315", "20270315")]
    [InlineData("Europe/Paris", "090000", "20270705", "20270705")]
    [InlineData("Asia/Tokyo", "073000", "20270315", "20270316")]
    [InlineData("Asia/Tokyo", "073000", "20270705", "20270705")]     // in summer it is the same day
    [InlineData("Europe/Paris", "023000", "20270328", null)]     // the clock has no such time on that day
    [InlineData("Europe/Paris", "023000", "20271031", null)]     // and here it has two
    public void A_task_on_another_day_keeps_its_time(string zone, string time, string day, string? then)
    {
        if (!Here) return;
        string source = Head + $"DTSTART;TZID={zone}:20270104T{time}\nDUE;TZID={zone}:20270104T{time}\n" + End;
        var back = CalendarLoop.Run(source, edit: (f, folder) =>
        {
            MessageObject task = folder.GetMessage(0);
            foreach (int id in new[] { 0x8104, 0x8105 }) task.PC.SetDateTimeProperty(Id(f, id), DateTime.SpecifyKind(DateTime.ParseExact(day, "yyyyMMdd", null), DateTimeKind.Utc));
            task.SaveChanges();
        });
        Ics item = Assert.Single(back.Events);
        Assert.Equal(then is null, back.Codes.Contains("calendar-task-time-omitted"));
        Assert.Equal(then is null ? [$"DTSTART;VALUE=DATE:{day}", $"DUE;VALUE=DATE:{day}"] : [$"DTSTART;TZID={zone}:{then}T{time}", $"DUE;TZID={zone}:{then}T{time}"], Of(item, "DTSTART", "DUE"));
    }

    /// <summary>The field that shows the time was changed by hand, and its day is another one. Which of the two times holds is not certain.</summary>
    [Fact]
    public void A_task_whose_field_was_changed_too_has_its_days()
    {
        if (!Here) return;
        string source = Head + "DTSTART;TZID=Europe/Paris:20270104T090000\nDUE;TZID=Europe/Paris:20270104T090000\n" + End;
        var back = CalendarLoop.Run(source, edit: (f, folder) =>
        {
            MessageObject task = folder.GetMessage(0);
            foreach (int id in new[] { 0x8104, 0x8105 }) task.PC.SetDateTimeProperty(Id(f, id), new DateTime(2027, 3, 15, 0, 0, 0, DateTimeKind.Utc));
            foreach (string field in new[] { "Start time", "Due time" }) task.PC.SetStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(f, 2, "Thunderbird: " + field), "2027-03-14 11:00");
            task.SaveChanges();
        });
        Assert.Contains("calendar-task-time-omitted", back.Codes);
        Assert.Equal(["DTSTART;VALUE=DATE:20270315", "DUE;VALUE=DATE:20270315"], Of(Assert.Single(back.Events), "DTSTART", "DUE"));
    }

    /// <summary>The priority is new and the task is on a moved date. It stands on the days of this computer: the rule begins on the day that the moved date stands for,
    /// leaves that day out and adds the current one.</summary>
    [Fact]
    public void A_changed_task_on_a_moved_date_has_the_days_that_Outlook_shows()
    {
        if (!Here) return;
        var back = CalendarLoop.Run(Tokyo("073000", "FREQ=WEEKLY;COUNT=60"), edit: (f, folder) =>
        {
            MessageObject series = folder.GetMessage(0);
            series.PC.SetInt32Property(PropertyID.PidTagImportance, 2);     // a new title alone would leave it the one task with its times
            Tick(f, series, null, new DateTime(2027, 4, 5));
        });
        Ics item = Assert.Single(back.Events);
        Assert.Contains("calendar-task-time-omitted", back.Codes);
        Assert.Equal(["DTSTART;VALUE=DATE:20270404", "DUE;VALUE=DATE:20270404", "RRULE:FREQ=WEEKLY;BYDAY=SU;UNTIL=20280220"], Of(item, "DTSTART", "DUE", "RRULE"));
        // The dates of the summer are Mondays here, from the current one on, and those of the next winter are Sundays again.
        Assert.Equal(Enumerable.Range(0, 30).Select(i => $"EXDATE;VALUE=DATE:{new DateTime(2027, 4, 4).AddDays(7 * i):yyyyMMdd}"), Of(item, "EXDATE"));
        Assert.Equal(Enumerable.Range(0, 30).Select(i => $"RDATE;VALUE=DATE:{new DateTime(2027, 4, 5).AddDays(7 * i):yyyyMMdd}"), Of(item, "RDATE"));
    }

    /// <summary>The same in winter, when the task is on a date of its pattern.</summary>
    [Fact]
    public void A_changed_task_with_moved_dates_has_the_days_that_Outlook_shows()
    {
        if (!Here) return;
        var back = CalendarLoop.Run(Tokyo("073000", "FREQ=WEEKLY;COUNT=60"), edit: (_, folder) => { MessageObject series = folder.GetMessage(0); series.PC.SetInt32Property(PropertyID.PidTagImportance, 2); series.SaveChanges(); });
        Ics item = Assert.Single(back.Events);
        Assert.Equal(["DTSTART;VALUE=DATE:20270103", "DUE;VALUE=DATE:20270103", "RRULE:FREQ=WEEKLY;BYDAY=SU;UNTIL=20280220"], Of(item, "DTSTART", "DUE", "RRULE"));
        Assert.Equal(31, Of(item, "EXDATE").Length);
        Assert.Equal(Enumerable.Range(0, 31).Select(i => $"RDATE;VALUE=DATE:{new DateTime(2027, 3, 29).AddDays(7 * i):yyyyMMdd}"), Of(item, "RDATE"));
    }

    /// <summary>Experiment 1b: Outlook 16 never leaves a moved date that has a time of the day. The converter writes none. A pattern with one is not gone through: the task has its current date and the report says so.</summary>
    [Fact]
    public void A_pattern_with_a_time_in_a_moved_date_gives_the_current_date_and_a_report()
    {
        if (!Here) return;
        var back = CalendarLoop.Run(Tokyo("073000", "FREQ=WEEKLY;COUNT=60"), edit: (f, folder) =>
        {
            MessageObject series = folder.GetMessage(0);
            byte[] pattern = series.PC.GetBytesProperty(Id(f, 0x8116));
            // The moved dates are the last list of the pattern, before its first and last day (MS-OXOCAL 2.2.1.44.1).
            BitConverter.TryWriteBytes(pattern.AsSpan(pattern.Length - 12), BitConverter.ToUInt32(pattern, pattern.Length - 12) + 9 * 60);
            series.PC.SetBytesProperty(Id(f, 0x8116), pattern);
            series.SaveChanges();
        });
        Ics item = Assert.Single(back.Events);
        Assert.Contains("calendar-series-unreadable", back.Codes);
        Assert.Empty(Of(item, "RRULE", "EXDATE", "RDATE"));
    }

    /// <summary>
    /// The pattern as Outlook 16 wrote it when the task was changed to every second week in its window:
    /// a new pattern of 54 bytes without dates that are left out or moved, with an end on a day, the old number of dates, and behind it what was left of the
    /// old value, which stays as long as it was. Outlook shows every second Sunday. That is a series, with the days that Outlook has: it gave only the current date.
    /// </summary>
    /// <param name="current">The day that the task is on, after dates were ticked off.</param>
    [Theory]
    [InlineData(3)]
    [InlineData(17)]
    [InlineData(31)]
    public void A_pattern_that_Outlook_wrote_anew_with_old_bytes_behind_it_is_a_series(int current)
    {
        if (!Here) return;
        var back = CalendarLoop.Run(Tokyo("073000", "FREQ=WEEKLY"), edit: (f, folder) =>
        {
            MessageObject series = Assert.Single(Enumerable.Range(0, folder.MessageCount).Select(folder.GetMessage));
            Assert.Equal(new DateTime(2027, 1, 3), Day(series, f));
            series.PC.SetBytesProperty(Id(f, 0x8116), Anew(series.PC.GetBytesProperty(Id(f, 0x8116)), 0, 0));
            foreach (int id in new[] { 0x8104, 0x8105 }) series.PC.SetDateTimeProperty(Id(f, id), new DateTime(2027, 1, current, 0, 0, 0, DateTimeKind.Utc));
            series.SaveChanges();
        });
        Ics item = Assert.Single(back.Events);
        Assert.DoesNotContain("calendar-series-unreadable", back.Codes);
        // The rule of a changed task counts the days of this computer, so the file has days, and the report says that the time is not there.
        Assert.Contains("calendar-task-time-omitted", back.Codes);
        Assert.Equal([$"DTSTART;VALUE=DATE:202701{current:00}", $"DUE;VALUE=DATE:202701{current:00}", "RRULE:FREQ=WEEKLY;INTERVAL=2;BYDAY=SU;WKST=SA;UNTIL=20530720"], Of(item, "DTSTART", "DUE", "RRULE", "EXDATE", "RDATE"));
    }

    /// <summary>Bytes behind a pattern that has dates left out are not what Outlook was seen to write. Nothing is made of them: the current date and the report.</summary>
    [Theory]
    [InlineData(1, 0)]
    [InlineData(0, 1)]
    public void Bytes_behind_a_pattern_of_another_kind_give_the_current_date_and_a_report(int left, int moved)
    {
        if (!Here) return;
        var back = CalendarLoop.Run(Tokyo("073000", "FREQ=WEEKLY"), edit: (f, folder) =>
        {
            MessageObject series = folder.GetMessage(0);
            series.PC.SetBytesProperty(Id(f, 0x8116), Anew(series.PC.GetBytesProperty(Id(f, 0x8116)), left, moved));
            series.SaveChanges();
        });
        Ics item = Assert.Single(back.Events);
        Assert.Contains("calendar-series-unreadable", back.Codes);
        Assert.Empty(Of(item, "RRULE", "EXDATE", "RDATE"));
    }

    // Every second Sunday from 3 January 2027 to 20 July 2053, as in the file of Outlook 16 (MS-OXOCAL 2.2.1.44.1), with so many dates left out and moved.
    private static byte[] Anew(byte[] old, int left, int moved)
    {
        uint Minutes(DateTime day) => (uint)(day - new DateTime(1601, 1, 1)).TotalMinutes;
        var to = new System.IO.MemoryStream();
        using (var w = new System.IO.BinaryWriter(to, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            foreach (ushort two in new ushort[] { 0x3004, 0x3004, 0x200B, 1, 0 }) w.Write(two);
            foreach (uint four in new uint[] { 17280, 2, 0, 1, 0x2021, 1044, 6 }) w.Write(four);
            w.Write((uint)left);
            for (int n = 0; n < left; n++) w.Write(Minutes(new DateTime(2027, 1, 31)));
            w.Write((uint)moved);
            for (int n = 0; n < moved; n++) w.Write(Minutes(new DateTime(2027, 2, 1)));
            w.Write(Minutes(new DateTime(2027, 1, 3)));
            w.Write(Minutes(new DateTime(2053, 7, 20)));
        }
        byte[] head = to.ToArray();
        Assert.True(old.Length > head.Length + 100);
        return [.. head, .. old.AsSpan(head.Length)];
    }

    /// <summary>
    /// The files that Outlook 16 itself ticked: the weekly task of Tokyo at 07:30, finished once or twice by a click on the
    /// box, the button, the status, and MarkComplete() of the object model. Run with CM_TICKED set to their folder: start.pst and files whose names end in the number of ticks. They were imported by an older build, whose mark has
    /// no moment, other sums and no day where its patterns end. So the mark of each open task is first written as this build writes it for start.pst, the task before any tick
    /// (the patterns end 20 years after the first date, 4 January 2027). All else is as Outlook left it.
    /// </summary>
    [Fact]
    public void The_files_that_Outlook_ticked_come_back_as_one_task_with_its_times()
    {
        if (!Here || Environment.GetEnvironmentVariable("CM_TICKED") is not { Length: > 0 } folder) return;
        string dir = System.IO.Directory.CreateTempSubdirectory().FullName;
        try
        {
            (string Text, string Where) Mark(string path, Func<string, string>? change)
            {
                var file = new PSTFile(path, change is null ? System.IO.FileAccess.Read : System.IO.FileAccess.ReadWrite);
                try
                {
                    if (change is not null) file.BeginSavingChanges();
                    PSTFolder tasks = file.TopOfPersonalFolders.GetChildFolders().First(f => f.GetContentsTable()?.RowCount > 0);
                    PropertyID key = (PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, "ContinuMailItem");
                    MessageObject open = Enumerable.Range(0, tasks.MessageCount).Select(tasks.GetMessage).Single(m => m.PC.GetStringProperty(key) is not null);
                    string text = open.PC.GetStringProperty(key);
                    if (change is not null)
                    {
                        open.PC.SetStringProperty(key, text = change(text));
                        open.SaveChanges(); file.EndSavingChanges();
                    }
                    else
                    {
                        var names = new Mail2Pst.Core.Reverse.Items.ItemNames(file);
                        List<string> lines = Mail2Pst.Core.Writing.NullCharacters.AsStored(open.PC, () => Mail2Pst.Core.Writing.ItemReadback.Stored(open, names.Short, null, _ => null));
                        string Said(string name) => text.Split('\n').First(l => l.StartsWith(name + "=", StringComparison.Ordinal))[(name.Length + 1)..];
                        text = string.Join("\n", text.Split('\n').Where(l => !l.StartsWith("rest=", StringComparison.Ordinal) && !l.StartsWith("bulk=", StringComparison.Ordinal))
                            .Concat([$"at={Said("start")}", $"at-due={Said("due")}", $"rest={Mail2Pst.Core.Writing.ItemMark.RestOf(lines)}", $"bulk={Mail2Pst.Core.Writing.ItemMark.BulkOf(lines)}", $"fields={Mail2Pst.Core.Writing.ItemMark.FieldsOf(lines, out _)}", "reach=20470103"]));
                    }
                    return (text, tasks.DisplayName);
                }
                finally { file.CloseFile(); }
            }
            string[] sums = Mark(System.IO.Path.Combine(folder, "start.pst"), null).Text.Split('\n').Where(l => new[] { "at=", "at-due=", "rest=", "bulk=", "fields=", "reach=" }.Any(k => l.StartsWith(k, StringComparison.Ordinal))).ToArray();
            int files = 0;
            foreach (string source in System.IO.Directory.GetFiles(folder, "*.pst").Order())
            {
                string name = System.IO.Path.GetFileNameWithoutExtension(source), copy = System.IO.Path.Combine(dir, name + ".pst");
                System.IO.File.Copy(source, copy);
                string where = Mark(copy, text => string.Join("\n", text.Split('\n').Where(l => !l.StartsWith("rest=", StringComparison.Ordinal) && !l.StartsWith("bulk=", StringComparison.Ordinal)).Concat(sums))).Where;
                var back = CalendarLoop.Export(copy, [where]);
                int ticks = int.TryParse(name[(name.LastIndexOf('-') + 1)..], out int number) ? number : 0;
                Assert.True(!back.Codes.Any() && back.Events.Count == 1 + ticks, name + ": " + string.Join("\n", back.Issues));
                Assert.Equal(["DTSTART;TZID=Asia/Tokyo:20270104T073000", "DUE;TZID=Asia/Tokyo:20270104T073000", "RRULE:FREQ=WEEKLY", "UID:h1"], Of(back.Events[0], "DTSTART", "DUE", "RRULE", "EXDATE", "RDATE", "UID", "RECURRENCE-ID"));
                for (int n = 0; n < ticks; n++)
                {
                    string at = $"{new DateTime(2027, 1, 4).AddDays(7 * n):yyyyMMdd}T073000";
                    Assert.Equal([$"DTSTART;TZID=Asia/Tokyo:{at}", $"DUE;TZID=Asia/Tokyo:{at}", "PERCENT-COMPLETE:100", $"RECURRENCE-ID;TZID=Asia/Tokyo:{at}", "STATUS:COMPLETED", "UID:h1"],
                        Of(back.Events[1 + n], "DTSTART", "DUE", "PERCENT-COMPLETE", "RECURRENCE-ID", "STATUS", "UID", "RRULE", "EXDATE", "RDATE"));
                }
                files++;
            }
            Assert.True(files > 1);
        }
        finally { System.IO.Directory.Delete(dir, true); }
    }

    /// <summary>
    /// Tasks that this build imported and Outlook 16 ticked, by the mouse (-hand) and by MarkComplete() (-run),
    /// also on all three tasks of one task and to the end of one of them. In two the task was changed in Outlook (-a-run its subject, -b-run its pattern).
    /// Run with CM_TICKED_1D set to their folder. Nothing in them is changed.
    /// </summary>
    [Theory]
    [InlineData("h1-b-every-day-over-midnight-run", 1, 110, "T073000", "")]
    [InlineData("h1-b-every-day-with-a-reminder-run", 1, 18, "T073000", "")]
    [InlineData("h1-b-every-day-with-a-reminder-hand", 1, 2, "T073000", "")]
    [InlineData("h1-c-every-week-over-midnight-hand", 1, 2, "T073000", "")]
    [InlineData("h1-c-every-week-over-midnight-run", 1, 14, "T073000", "")]
    [InlineData("e1d-paris-hand", 2, 5, "T090000", "")]
    [InlineData("e1d-paris-run", 2, 6, "T090000", "")]
    // In -a-run only the title was changed: the one task with its times and the new title. In -b-run the rule: every second week from the day that the task is on,
    // the finished dates apart, all with their days, and the report says that the times are not in the file.
    [InlineData("h1-c-every-week-over-midnight-a-run", 1, 16, "T073000", "")]
    [InlineData("h1-c-every-week-over-midnight-b-run", 17, 0, "", "calendar-task-time-omitted")]
    public void The_files_of_this_build_that_Outlook_ticked_come_back(string name, int tasks, int finished, string time, string code)
    {
        if (!Here || Environment.GetEnvironmentVariable("CM_TICKED_1D") is not { Length: > 0 } folder) return;
        string dir = System.IO.Directory.CreateTempSubdirectory().FullName;
        try
        {
            string copy = System.IO.Path.Combine(dir, name + ".pst");
            System.IO.File.Copy(System.IO.Path.Combine(folder, name + ".pst"), copy);
            string where;
            var file = new PSTFile(copy, System.IO.FileAccess.Read);
            try { where = file.TopOfPersonalFolders.GetChildFolders().First(f => f.GetContentsTable()?.RowCount > 0).DisplayName; }
            finally { file.CloseFile(); }
            var back = CalendarLoop.Export(copy, [where]);     // it also asks that the check of the file holds, so the calendar is handed over
            var dates = back.Events.Where(e => Of(e, "RECURRENCE-ID").Length > 0).ToList();
            Assert.True(back.Events.Count - dates.Count == tasks && dates.Count == finished, $"{back.Events.Count - dates.Count} tasks, {dates.Count} finished dates\n" + string.Join("\n", back.Issues));
            if (code.Length > 0)
            {
                Assert.Contains(code, back.Codes);
                Assert.DoesNotContain("calendar-series-unreadable", back.Codes);
                Assert.Equal(["DTSTART;VALUE=DATE:20270815", "DUE;VALUE=DATE:20270815", "RRULE:FREQ=WEEKLY;INTERVAL=2;BYDAY=SU;WKST=SA;UNTIL=20530720"], Of(back.Events.Single(e => Of(e, "RRULE").Length > 0), "DTSTART", "DUE", "RRULE", "EXDATE", "RDATE"));
                return;
            }
            Assert.Empty(back.Codes);
            Assert.All(back.Events, e => Assert.All(Of(e, "DTSTART", "DUE", "RECURRENCE-ID"), l => Assert.EndsWith(time, l)));
            Assert.All(dates, e => Assert.Equal(["STATUS:COMPLETED"], Of(e, "STATUS")));
            Assert.Equal(dates.Count, dates.Select(e => Of(e, "UID", "RECURRENCE-ID")).Select(l => string.Join("|", l)).Distinct().Count());
        }
        finally { System.IO.Directory.Delete(dir, true); }
    }
}
