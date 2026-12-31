// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse.Items;

/// <summary>Outlook has one time for the reminder of an item. Every other time that a reminder was put off to is kept in a field, and comes back.</summary>
public sealed class PutOffTests
{
    private const string Put = "X-MOZ-SNOOZE-TIME", Field = "Reminder put off", Daily = "RRULE:FREQ=DAILY;COUNT=5\n";
    private const string First = Put + "-1812614400000000:", Second = Put + "-1812700800000000:", Before = Put + "-1812528000000000:";     // 10, 11 and 9 June 2027 at 08:00

    private static string Item(string kind, string lines) => $"BEGIN:{kind}\nUID:4c1e\nSUMMARY:Planning\nDTSTART:20270610T080000Z\n{(kind == "VTODO" ? "DUE:20270610T090000Z" : "DTEND:20270610T090000Z\nTRANSP:OPAQUE")}\n{lines}BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER:-PT15M\nEND:VALARM\nEND:{kind}\n";
    private static List<string> Lines(Ics item) => item.Lines.Where(l => l.StartsWith(Put, StringComparison.Ordinal)).ToList();
    private static List<UserField> Fields(IEnumerable<UserField> all) => all.Where(f => f.Name == Field).ToList();

    private static string Inner(string file) => string.Concat(file.Split("\r\n").SkipWhile(l => l is not ("BEGIN:VEVENT" or "BEGIN:VTODO")).Where(l => l.Length > 0 && l != "END:VCALENDAR" && !l.StartsWith("DTSTAMP:", StringComparison.Ordinal)).Select(l => l + "\n"));

    /// <summary>Goes there and back twice. Gives the reminders of the items, and their fields.</summary>
    private static (List<object?> Reminders, List<string> Fields) Same(string source)
    {
        var reminders = new List<object?>(); var fields = new List<string>();
        void Event(AppointmentRecord a) { reminders.Add((a.ReminderSet, a.ReminderDone, a.ReminderMinutesBefore, a.ReminderSignalUtc)); fields.AddRange(Fields(a.UserFields).Select(f => f.Value)); }
        void Task(TaskRecord t) { reminders.Add((t.ReminderSet, t.ReminderTime, t.ReminderSnoozedTo)); fields.AddRange(Fields(t.UserFields).Select(f => f.Value)); }
        Ics[] wanted = Ics.Read(source).Parts.ToArray();
        CalendarLoop.Result one = CalendarLoop.Run(source, Event, beforeTask: Task);
        (int items, int kept) = (reminders.Count, fields.Count);
        CalendarLoop.Result two = CalendarLoop.Run(Inner(one.Text), Event, beforeTask: Task);
        foreach (CalendarLoop.Result back in new[] { one, two })
        {
            string[] a = [.. wanted.SelectMany(w => w.Canon().Split('\n'))], b = [.. back.Events.SelectMany(e => e.Canon().Split('\n'))];
            Assert.True(wanted.Length == back.Events.Count && a.SequenceEqual(b), "missing:\n" + string.Join("\n", a.Except(b)) + "\nadded:\n" + string.Join("\n", b.Except(a)) + "\n" + back.Text);
            Assert.Empty(back.Codes);
        }
        Assert.Equal(one.Events.Select(Lines), two.Events.Select(Lines));     // in the same order too
        Assert.Equal(reminders[..items], reminders[items..]);
        Assert.Equal(fields[..kept], fields[kept..]);
        return (reminders[..items], fields[..kept]);
    }

    public static TheoryData<string, string, string[], string[]> Times()
    {
        var data = new TheoryData<string, string, string[], string[]>();
        const string at = "20270610T082000Z", later = "20270610T083000Z";
        foreach (string kind in new[] { "VEVENT", "VTODO" })
        {
            void Add(string rule, string[] lines, params string[] fields) => data.Add(kind, rule, lines, fields);
            Add("", [First + at], "20270610T080000: " + at);
            Add("", [Second + at], "20270611T080000: " + at);
            Add("", [Put + ":" + at]);
            Add("", [First + later, Put + ":" + at], "20270610T080000: " + later);
            Add("", [First + at, Put + ":" + at], "20270610T080000: " + at);     // the same time under two names
            Add("", [Second + at, First + later], "20270611T080000: " + at, "20270610T080000: " + later);
            Add("", [Second + at, First + at, Before + later], "20270611T080000: " + at, "20270610T080000: " + at, "20270609T080000: " + later);
            Add(Daily, [Put + ":" + at], "whole series: " + at);
            Add(Daily, [First + at]);
            Add(Daily, [First + at, Put + ":" + later], "whole series: " + later);
            Add(Daily, [First + at, Put + ":" + at], "20270610T080000: " + at, "whole series: " + at);
            Add(Daily, [Before + at, Put + ":" + later], "20270609T080000: " + at, "whole series: " + later);
            Add(Daily, [Before + later, First + at], "20270609T080000: " + later);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Times))]
    public void EveryTimeThatAReminderWasPutOffToComesBack(string kind, string rule, string[] lines, string[] fields)
    {
        Assert.Equal(fields, Same(Item(kind, rule + string.Concat(lines.Select(l => l + "\n")))).Fields);
    }

    /// <summary>The field is only a note. Outlook reminds as it did without it.</summary>
    [Theory]
    [InlineData("VEVENT", "", First)]
    [InlineData("VEVENT", "", Second)]
    [InlineData("VEVENT", Daily, Put + ":")]
    [InlineData("VTODO", "", First)]
    [InlineData("VTODO", "", Second)]
    [InlineData("VTODO", Daily, Put + ":")]
    public void AKeptTimeIsNotTheReminder(string kind, string rule, string line)
    {
        Assert.Equal(Same(Item(kind, rule)).Reminders, Same(Item(kind, rule + line + "20270610T082000Z\n")).Reminders);
    }

    /// <summary>A time that was answered later is over.</summary>
    [Theory]
    [InlineData("VEVENT", "", First)]
    [InlineData("VEVENT", Daily, Put + ":")]
    [InlineData("VTODO", "", First)]
    [InlineData("VTODO", Daily, Put + ":")]
    public void ATimeThatIsOverIsNotKept(string kind, string rule, string line)
    {
        var fields = new List<UserField>();
        CalendarLoop.Run(Item(kind, rule + line + "20270610T082000Z\nX-MOZ-LASTACK:20270610T083000Z\n"), a => fields.AddRange(Fields(a.UserFields)), beforeTask: t => fields.AddRange(Fields(t.UserFields)));
        Assert.Empty(fields);
    }

    /// <summary>A series that needs more than one item in Outlook. The time of the whole of it is with the first, and is no time of a date.</summary>
    [Theory]
    [InlineData("VEVENT", "RRULE:FREQ=MONTHLY;BYMONTHDAY=10,20;COUNT=6\n")]
    [InlineData("VEVENT", "RDATE:20270615T100000Z,20270620T110000Z\n")]
    [InlineData("VTODO", "RRULE:FREQ=MONTHLY;BYMONTHDAY=10,20;COUNT=6\n")]
    [InlineData("VTODO", "RDATE:20270615T080000Z,20270620T080000Z\n")]
    public void ADividedSeriesHasTheTimeOfTheWholeOnce(string kind, string rule)
    {
        const string whole = Put + ":20270610T082000Z\n";
        var (reminders, fields) = Same(Item(kind, rule + whole));
        Assert.True(reminders.Count > 1);
        Assert.Equal("whole series: 20270610T082000Z", Assert.Single(fields));
        // A date of another item was put off too, and to the same time.
        long date = (kind, rule[0..5]) == ("VEVENT", "RDATE") ? 1813489200000000 : 1813478400000000;
        foreach (string to in new[] { "20270620T120000Z", "20270610T082000Z" }) Same(Item(kind, rule + $"{Put}-{date}:{to}\n" + whole));
    }

    /// <summary>The first item is one date itself, and that date was put off.</summary>
    [Theory]
    [InlineData("VEVENT", "RDATE:20270615T100000Z,20270620T110000Z\n")]
    [InlineData("VTODO", "RDATE:20270615T080000Z,20270620T080000Z\n")]
    public void TheFirstDateOfADividedSeriesKeepsItsNumber(string kind, string rule)
    {
        foreach (string whole in new[] { "", Put + ":20270610T082000Z\n", Put + ":20270610T083000Z\n" }) Same(Item(kind, rule + First + "20270610T082000Z\n" + whole));
    }

    /// <summary>The export writes such times without the zone, and the import puts it back.</summary>
    [Theory]
    [InlineData("", Put + "-1635640200000000:20301031T014000Z\n")]
    [InlineData("", Put + "-1635640200000000:20301031T014000Z\n" + Put + ":20301031T015000Z\n")]
    [InlineData(Daily, Put + ":20301031T014000Z\n")]
    [InlineData(Daily, Put + "-1635730200000000:20301031T014000Z\n" + Put + ":20301031T015000Z\n")]
    public void ATimeInTheHourThatComesTwiceIsKeptToo(string rule, string lines)
    {
        string source = Item("VEVENT", rule + lines).Replace("DTSTART:20270610T080000Z", "DTSTART;TZID=Europe/Paris:20211031T023000").Replace("DTEND:20270610T090000Z", "DTEND;TZID=Europe/Paris:20211031T024500");
        CalendarLoop.Result one = CalendarLoop.Run(source), two = CalendarLoop.Run(Inner(one.Text));
        List<string> Times(CalendarLoop.Result back) => back.Events.SelectMany(e => Lines(e)).ToList();
        Assert.Equal(lines.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l[l.LastIndexOf(':')..]).Order(), Times(one).Select(l => l[l.LastIndexOf(':')..]).Order());
        Assert.Equal(Times(one), Times(two));
        foreach (CalendarLoop.Result back in new[] { one, two }) Assert.DoesNotContain("calendar-value-kept", back.Codes);
    }

    /// <summary>A changed date without its series, as after an invitation to one date. The time without a number, or under its own date, is that of its reminder.</summary>
    [Theory]
    [InlineData(Put + ":20270610T082000Z\n", 20)]
    [InlineData(First + "20270610T082000Z\n", 20)]
    [InlineData(Second + "20270610T082000Z\n", null, "20270611T080000: 20270610T082000Z")]
    [InlineData(First + "20270610T083000Z\n" + Put + ":20270610T082000Z\n", 20, "20270610T080000: 20270610T083000Z")]
    [InlineData(First + "20270610T082000Z\n" + Put + ":20270610T082000Z\n", 20, "20270610T080000: 20270610T082000Z")]
    [InlineData(First + "20270610T082000Z\n" + Second + "20270610T082000Z\n", 20, "20270611T080000: 20270610T082000Z")]
    [InlineData("X-MOZ-LASTACK:20270610T081000Z\n" + First + "20270610T082000Z\n", 20)]
    public void ADateWithoutItsSeriesHasItsOwnTime(string lines, int? minute, params string[] fields)
    {
        DateTime? to = minute is { } m ? new DateTime(2027, 6, 10, 8, m, 0, DateTimeKind.Utc) : null;
        foreach (string kind in new[] { "VEVENT", "VTODO" })
        {
            var (reminders, kept) = Same(Item(kind, "RECURRENCE-ID:20270610T080000Z\n" + lines));
            object expected = kind == "VEVENT" ? (true, false, 15, to) : (true, (DateTimeOffset?)new DateTimeOffset(2027, 6, 10, 7, 45, 0, TimeSpan.Zero), to is { } at ? (DateTimeOffset?)new DateTimeOffset(at) : null);
            Assert.Equal(expected, Assert.Single(reminders));
            Assert.Equal(fields, kept);
        }
    }

    /// <summary>Put off in Outlook after the import: the line has the new time and no number.</summary>
    [Fact]
    public void ADateWithoutItsSeriesThatIsPutOffAgain()
    {
        CalendarLoop.Result back = CalendarLoop.Run(Item("VEVENT", "RECURRENCE-ID:20270610T080000Z\n" + First + "20270610T082000Z\n"), edit: (file, folder) =>
        {
            MessageObject n = folder.GetMessage(0);
            n.PC.SetDateTimeProperty(file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x8560, PropertySetGuid.PSETID_Common)), new(2027, 6, 10, 8, 40, 0, DateTimeKind.Utc));
            n.SaveChanges(); folder.SaveChanges();
        });
        Assert.Equal([Put + ":20270610T084000Z"], Lines(Assert.Single(back.Events)));
    }

    /// <summary>The same date twice in one folder. The second becomes a task of its own, so its line has no number of a date.</summary>
    [Fact]
    public void ADateThatIsThereTwiceIsPutOffInBothItems()
    {
        CalendarLoop.Result back = CalendarLoop.Run(Item("VTODO", "RECURRENCE-ID:20270610T080000Z\n" + First + "20270610T082000Z\n"), twice: [0]);
        Assert.Equal([First + "20270610T082000Z", Put + ":20270610T082000Z"], back.Events.OrderBy(e => e.First("RECURRENCE-ID") is null).SelectMany(Lines));
    }

    /// <summary>There is no reminder that could come at that time.</summary>
    [Theory]
    [InlineData("", Put + ":20270610T082000Z\n", "this item: 20270610T082000Z")]
    [InlineData("", First + "20270610T082000Z\n", "20270610T080000: 20270610T082000Z")]
    [InlineData("RECURRENCE-ID:20270610T080000Z\n", Put + ":20270610T082000Z\n", "this item: 20270610T082000Z")]
    [InlineData("RECURRENCE-ID:20270610T080000Z\n", First + "20270610T082000Z\n", "20270610T080000: 20270610T082000Z")]
    public void AnItemWithoutAReminderKeepsTheTime(string date, string line, string field)
    {
        foreach (string kind in new[] { "VEVENT", "VTODO" })
        {
            string source = Item(kind, date + line);
            source = source[..source.IndexOf("BEGIN:VALARM", StringComparison.Ordinal)] + $"END:{kind}\n";
            var (reminders, kept) = Same(source);
            Assert.Equal(kind == "VEVENT" ? (false, false, 0, (DateTime?)null) : (object)(false, (DateTimeOffset?)null, (DateTimeOffset?)null), Assert.Single(reminders));
            Assert.Equal(field, Assert.Single(kept));
        }
    }

    /// <summary>With one of its items changed in Outlook the others stand for themselves. A single date does not get the time of the series.</summary>
    [Fact]
    public void ASingleDateOfABrokenSeriesIsNotPutOff()
    {
        foreach (string kind in new[] { "VEVENT", "VTODO" })
        {
            string rule = kind == "VTODO" ? "RDATE:20270615T080000Z,20270620T080000Z\n" : "RDATE:20270615T100000Z,20270620T110000Z\n";
            CalendarLoop.Result back = CalendarLoop.Run(Item(kind, rule + Put + ":20270610T082000Z\n"), edit: (_, folder) =>
            {
                MessageObject last = folder.GetMessage(folder.MessageCount - 1);
                last.PC.SetStringProperty(PropertyID.PidTagSubject, "Changed"); last.SaveChanges(); folder.SaveChanges();
            });
            Assert.All(back.Events, e => Assert.Empty(Lines(e)));
            Assert.Contains("calendar-value-kept", back.Codes);
        }
    }

    /// <summary>One date is left of the series, and somebody changed it in Outlook. It stands for itself in the file.</summary>
    [Theory]
    [InlineData("VEVENT")]
    [InlineData("VTODO")]
    public void TheOnlyDateLeftOfASeriesIsNotPutOffWhenItWasChanged(string kind)
    {
        foreach (bool changed in new[] { false, true })
        {
            CalendarLoop.Result back = CalendarLoop.Run(Item(kind, "RRULE:FREQ=DAILY;COUNT=2\nEXDATE:20270611T080000Z\n" + Put + ":20270610T082000Z\n"), edit: (_, folder) =>
            {
                Assert.Equal(1, folder.MessageCount);
                if (!changed) return;
                MessageObject n = folder.GetMessage(0);
                n.PC.SetStringProperty(PropertyID.PidTagSubject, "Changed"); n.SaveChanges(); folder.SaveChanges();
            });
            Ics item = Assert.Single(back.Events);
            Assert.Equal(changed, item.First("RRULE") is null);
            Assert.Equal(changed ? [] : [Put + ":20270610T082000Z"], Lines(item));
            Assert.Equal(changed, back.Codes.Contains("calendar-value-kept"));
        }
    }

    /// <summary>Without the field the reminder itself still says that a date was put off.</summary>
    [Theory]
    [InlineData("VEVENT")]
    [InlineData("VTODO")]
    public void AFieldThatWasDeletedDoesNotTakeTheReminderWithIt(string kind)
    {
        CalendarLoop.Result back = CalendarLoop.Run(Item(kind, Daily + First + "20270610T082000Z\n" + Put + ":20270610T082000Z\n"), a => a.UserFields = a.UserFields.Except(Fields(a.UserFields)).ToList(), beforeTask: t => t.UserFields = t.UserFields.Except(Fields(t.UserFields)).ToList());
        Assert.Equal([First + "20270610T082000Z"], Lines(Assert.Single(back.Events)));
    }

    /// <summary>A PST that version 0.4.1 made: no note in the mark, and the field has only the times that no item had. It comes back as it did.</summary>
    [Theory]
    [InlineData("VEVENT")]
    [InlineData("VTODO")]
    public void APstOfAnOlderVersionComesBackAsBefore(string kind)
    {
        static List<UserField> Old(IEnumerable<UserField> all) => all.Where(f => f.Name != Field || !f.Value.StartsWith("whole", StringComparison.Ordinal) && !f.Value.EndsWith("T082000Z", StringComparison.Ordinal)).ToList();
        static ItemMark Bare(ItemMark mark) => mark with { Said = [.. mark.Said.Where(l => !l.StartsWith(Put, StringComparison.Ordinal))] };
        CalendarLoop.Result back = CalendarLoop.Run(Item(kind, Daily + First + "20270610T082000Z\n" + Before + "20270610T083000Z\n" + Put + ":20270610T082000Z\n"),
            a => { Assert.Contains(Put + ":20270610T082000Z", a.Mark!.Said); (a.UserFields, a.Mark) = (Old(a.UserFields), Bare(a.Mark)); },
            beforeTask: t => { Assert.Contains(Put + ":20270610T082000Z", t.Mark!.Said); (t.UserFields, t.Mark) = (Old(t.UserFields), Bare(t.Mark)); });
        Assert.Equal([Before + "20270610T083000Z", First + "20270610T082000Z"], Lines(Assert.Single(back.Events)));
        Assert.Empty(back.Codes);
    }

    /// <summary>The field has the line of the date already.</summary>
    [Fact]
    public void AFinishedTaskPutOffToItsKeptTimeHasTheLineOnce()
    {
        CalendarLoop.Result back = CalendarLoop.Run(Item("VTODO", "STATUS:COMPLETED\nCOMPLETED:20260311T101500Z\nPERCENT-COMPLETE:100\nRRULE:FREQ=DAILY\n" + First + "20270610T082000Z\n"), edit: (file, folder) =>
        {
            MessageObject n = folder.GetMessage(0);
            n.PC.SetDateTimeProperty(file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x8560, PropertySetGuid.PSETID_Common)), new(2027, 6, 10, 8, 20, 0, DateTimeKind.Utc));
            n.SaveChanges(); folder.SaveChanges();
        });
        Assert.Equal([First + "20270610T082000Z"], Lines(Assert.Single(back.Events)));
    }

    /// <summary>In Outlook the date is put off to the very time that a field has for the series, or for another date.</summary>
    [Theory]
    [InlineData("VEVENT", Put + ":")]
    [InlineData("VEVENT", Before)]
    [InlineData("VTODO", Put + ":")]
    [InlineData("VTODO", Before)]
    [InlineData("VEVENT", Before, Put + ":")]
    [InlineData("VTODO", Before, Put + ":")]
    public void ADatePutOffInOutlookToAKeptTimeHasItsOwnLine(string kind, params string[] lines)
    {
        CalendarLoop.Result back = CalendarLoop.Run(Item(kind, Daily + string.Concat(lines.Select(l => l + "20270610T082000Z\n"))), edit: (file, folder) =>
        {
            MessageObject n = folder.GetMessage(0);
            n.PC.SetDateTimeProperty(file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)0x8560, PropertySetGuid.PSETID_Common)), new(2027, 6, 10, 8, 20, 0, DateTimeKind.Utc));
            n.SaveChanges(); folder.SaveChanges();
        });
        Assert.Equal(lines.Append(First).Select(l => l + "20270610T082000Z").Order(), Lines(Assert.Single(back.Events)).Order());
    }

    /// <summary>Every date was changed, so no item shows the series.</summary>
    [Fact]
    public void ASeriesThatNoItemShowsHasTheTimeOnce()
    {
        foreach (string kind in new[] { "VEVENT", "VTODO" })
        {
            string Changed(string day) => Item(kind, $"RECURRENCE-ID:202706{day}T080000Z\nLOCATION:Room {day}\n");
            Same(Item(kind, "RRULE:FREQ=DAILY;COUNT=2\n" + Put + ":20270610T082000Z\n") + Changed("10") + Changed("11"));
        }
    }

    /// <summary>A finished task does not repeat in Outlook.</summary>
    [Theory]
    [InlineData("RRULE:FREQ=DAILY\n")]
    [InlineData("RRULE:FREQ=DAILY;COUNT=3\n")]
    public void AFinishedTaskKeepsWhatWasPutOff(string rule)
    {
        const string done = "STATUS:COMPLETED\nCOMPLETED:20260311T101500Z\nPERCENT-COMPLETE:100\n";
        Same(Item("VTODO", done + rule + Before + "20270610T083000Z\n"));
        Same(Item("VTODO", done + rule + Put + ":20270610T082000Z\n"));
        Same(Item("VTODO", done + rule + Before + "20270610T082000Z\n" + Put + ":20270610T082000Z\n"));
    }

    /// <summary>A task with a rule and no date to count from is one item too.</summary>
    [Fact]
    public void ARepeatedTaskWithoutADateKeepsWhatWasPutOff()
    {
        string source = Item("VTODO", Daily + Put + ":20270610T082000Z\n").Replace("DTSTART:20270610T080000Z\n", "").Replace("DUE:20270610T090000Z\n", "").Replace("TRIGGER:-PT15M", "TRIGGER;VALUE=DATE-TIME:20270610T074500Z");
        Assert.Equal("whole series: 20270610T082000Z", Assert.Single(Same(source).Fields));
    }

    /// <summary>Only the form that the import writes. Anything else that stands there in Outlook stays in the line of the export, and is reported.</summary>
    [Theory]
    [InlineData("whole series: 20270610T082000Z", true)]
    [InlineData("Whole series: 20270610T082000Z", false)]
    [InlineData("whole series:20270610T082000Z", false)]
    [InlineData("whole series : 20270610T082000Z", false)]
    [InlineData("whole series: 20270610T082000", false)]
    [InlineData("whole series: 20270610", false)]
    [InlineData("whole series: ", false)]
    [InlineData("series: 20270610T082000Z", false)]
    [InlineData("whole series: 20270610T082000Z ", false)]
    [InlineData("whole series: 20270610T082000Z\r\nX-A:b", false)]
    [InlineData("whole series: 2027061\u0660T082000Z", false)]
    [InlineData("whole series: 20271310T082000Z", false)]
    [InlineData("20270610T080000", false)]
    [InlineData("This item: 20270610T082000Z", false)]
    [InlineData("this item: 20270610T082000", false)]
    [InlineData("this item: 20270610T082000Z", false)]       // a series is no single item
    public void AFieldThatSomebodyChangedIsNotRead(string text, bool read)
    {
        foreach (string kind in new[] { "VEVENT", "VTODO" })
        {
            CalendarLoop.Result back = CalendarLoop.Run(Item(kind, Daily), a => a.UserFields = [.. a.UserFields, new(Field, text)], beforeTask: t => t.UserFields = [.. t.UserFields, new(Field, text)]);
            Assert.Equal(read ? [Put + ":20270610T082000Z"] : [], Lines(Assert.Single(back.Events)));
            Assert.Equal(!read, back.Codes.Contains("calendar-value-kept"));
        }
        // An item that does not repeat has no series.
        if (read) foreach (string kind in new[] { "VEVENT", "VTODO" })
            Assert.Empty(Lines(Assert.Single(CalendarLoop.Run(Item(kind, ""), a => a.UserFields = [.. a.UserFields, new(Field, text)], beforeTask: t => t.UserFields = [.. t.UserFields, new(Field, text)]).Events)));
    }
}
