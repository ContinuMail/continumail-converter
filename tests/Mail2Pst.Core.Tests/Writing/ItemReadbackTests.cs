// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;
using RecurrenceFrequency = Mail2Pst.Core.Models.RecurrenceFrequency;

namespace Mail2Pst.Core.Tests.Writing;

/// <summary>Contacts, contact groups, appointments and tasks are compared value by value after writing.</summary>
public class ItemReadbackTests
{
    private static readonly DateTime Start = new(2027, 6, 10, 8, 0, 0, DateTimeKind.Utc);
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");
    private static readonly UserField[] Two = { new("Location", "æ"), new("Location", "b\r\nc") };
    private static CalendarAttachment[] Files => new CalendarAttachment[] { new(CalendarAttachmentKind.InlineBytes, "a.txt", "text/plain", new byte[] { 1, 2 }, null, null), new(CalendarAttachmentKind.LinkOnly, "b", "text/html", null, null, "https://example.com/b") };

    private static ContactRecord Full() => new()
    {
        DisplayName = "Ann", NamePrefix = "Dr.", GivenName = "An", MiddleName = "B", Surname = "C", NameSuffix = "Jr.", Nickname = "A", CompanyName = "Co", JobTitle = "T", Department = "D", Profession = "P",
        Emails = { "a@example.com", "b@example.com", "c@example.com" }, BusinessPhone = "1", BusinessPhone2 = "2", HomePhone = "3", HomePhone2 = "4", MobilePhone = "5", OtherPhone = "6", PagerNumber = "7",
        BusinessFax = "8", HomeFax = "9", OtherFax = "10", Webpage = "https://example.com", PersonalHomePage = "https://example.com/me", InstantMessaging = "im", Language = "da", Gender = 2,
        HomeAddress = new() { Street = "H", City = "HC", Extended = "Flat" }, OtherAddress = new() { Street = "O", Country = "OL", PoBox = "OB" },
        BusinessAddress = new() { PoBox = "Box", Street = "W", City = "WC", State = "WS", PostalCode = "W1", Country = "WL" },
        Birthday = new DateTimeOffset(1975, 7, 1, 0, 0, 0, TimeSpan.Zero), Anniversary = new DateTimeOffset(2005, 1, 2, 0, 0, 0, TimeSpan.Zero), Notes = "n", ModifiedUtc = Start.AddDays(-7), Categories = { "One", "Two" },
        Photo = new() { Bytes = new byte[] { 0xFF, 0xD8, 3 } }, UserFields = { new("X", "y") }, Custom = { [0] = "c1", [3] = "c4" },
    };

    private static ContactGroup Group(params ContactRecord[] members)
    {
        var g = new ContactGroup { Name = "Team", Nickname = "tm", Description = "text" };
        g.Members.AddRange(members);
        return g;
    }

    private static AppointmentAttendee Person(string name, string mail, AttendeeKind kind, AttendeeResponse answer) => new() { DisplayName = name, Email = mail, Kind = kind, Response = answer };

    private static AppointmentRecord Visit() => new()
    {
        Subject = "Visit", Body = "b", BodyHtml = "<p>b</p>", StartUtc = Start, EndUtc = Start.AddHours(9), Location = "L", BusyStatus = 1, Importance = 2, Sensitivity = 2, Categories = new[] { "One" },
        ReminderSet = true, ReminderMinutesBefore = 15, ReminderSignalUtc = Start.AddMinutes(-5), IsCancelled = true, NoCounterProposal = true, CreatedUtc = Start.AddDays(-9), ModifiedUtc = Start.AddDays(-8), UserFields = Two, Attachments = Files,
        TimeZone = Zone, OriginatingTimeZoneId = "Europe/Copenhagen", EndTimeZoneId = "America/New_York", GlobalObjectId = Enumerable.Range(1, 56).Select(i => (byte)i).ToArray(),
        Organizer = Person("Bo", "bo@example.com", AttendeeKind.Required, AttendeeResponse.Organized),
        Attendees = new[] { Person("Cy", "cy@example.com", AttendeeKind.Optional, AttendeeResponse.Declined), Person("Room", "room@example.com", AttendeeKind.Resource, AttendeeResponse.None) },
    };

    private static RecurrenceInstanceId On(int day) => new(Start.AddDays(day), TimeZoneInfo.ConvertTimeFromUtc(Start.AddDays(day), Zone), "Europe/Copenhagen", false);

    private static AppointmentRecord Series(RecurrenceSpec? rule = null)
    {
        AppointmentRecord a = Visit();
        (a.IsCancelled, a.EndTimeZoneId, a.EndUtc, a.Attendees, a.Organizer) = (false, null, Start.AddHours(1), Array.Empty<AppointmentAttendee>(), null);
        a.Recurrence = rule ?? new() { Frequency = RecurrenceFrequency.Weekly, Interval = 2, DaysOfWeek = new[] { DayOfWeek.Thursday, DayOfWeek.Friday }, EndKind = RecurrenceEndKind.Count, Count = 9, LastDay = new DateTime(2027, 8, 5, 0, 0, 0, DateTimeKind.Utc), WeekStart = DayOfWeek.Monday };
        a.Recurrence.FirstStartUtc = Start; a.Recurrence.FirstStartLocal = TimeZoneInfo.ConvertTimeFromUtc(Start, Zone);
        if (rule is null)
        {
            a.DeletedOccurrences = new[] { On(1) };
            a.Exceptions = new AppointmentException[]
            {
                new() { OriginalInstance = On(14), NewStartUtc = Start.AddDays(15).AddHours(1), NewEndUtc = Start.AddDays(15).AddHours(4), Subject = "Other æ", Location = "Else", Body = "x", BodyHtml = "<b>x</b>", BusyStatus = 3, Importance = 0, ReminderSet = true, ReminderMinutesBefore = 5, IsAllDay = false },
                new() { OriginalInstance = On(15), ReminderSet = false },
            };
        }
        return a;
    }

    private static TaskRecord Job() => new()
    {
        Subject = "Job", Body = "b", BodyHtml = "<p>b</p>", Status = TaskStatusKind.Waiting, PercentComplete = 40, StartDate = new DateTimeOffset(2027, 6, 9, 0, 0, 0, TimeSpan.Zero), DueDate = new DateTimeOffset(2027, 6, 10, 0, 0, 0, TimeSpan.Zero),
        Importance = 0, Sensitivity = 3, Categories = new[] { "One", "Two" }, CreatedUtc = Start.AddDays(-9), ModifiedUtc = Start.AddDays(-8), UserFields = Two, ReminderSet = true, ReminderTime = Start, ReminderSnoozedTo = Start.AddHours(1), Attachments = Files,
        Recurrence = new() { Frequency = RecurrenceFrequency.Monthly, DayOfMonth = 9, FirstStartUtc = new(2027, 6, 9, 0, 0, 0, DateTimeKind.Utc), FirstStartLocal = new(2027, 6, 9) },
    };

    private static IReadOnlyList<string> Write(string dir, PstWriter writer, object[] items)
    {
        var contacts = items.Where(i => i is ContactRecord or ContactGroup).Select(i => new PlannedContact { TargetFolderPath = ["Items"], Contact = i as ContactRecord ?? new(), Group = i as ContactGroup }).ToList();
        var tasks = items.OfType<TaskRecord>().Select(i => new PlannedTask { TargetFolderPath = ["Items"], Task = i }).ToList();
        var visits = items.OfType<AppointmentRecord>().Select(i => new PlannedAppointment { TargetFolderPath = ["Items"], Appointment = i }).ToList();
        return writer.WritePlan(new PstOutputPlan { Name = "A" }, [], contacts, [], tasks, [], visits, [], dir, new ConversionReport());
    }

    /// <summary>The template of the library says "now", and Outlook shows that in the columns "Sent" and "Received".</summary>
    [Fact]
    public void WhatNobodySent_HasNoTimeOfSending()
    {
        foreach (object item in new object[] { new ContactRecord { DisplayName = "Ann" }, new ContactGroup { Name = "All" }, new TaskRecord { Subject = "Job" }, Job(), new AppointmentRecord { Subject = "No stamps", StartUtc = Start, EndUtc = Start.AddHours(1) } })
        {
            string dir = Directory.CreateTempSubdirectory().FullName;
            try
            {
                Open(Assert.Single(Write(dir, new PstWriter(), [item])), false, (_, folder) =>
                {
                    foreach (var id in new[] { PropertyID.PidTagClientSubmitTime, PropertyID.PidTagMessageDeliveryTime })
                        Assert.True(folder.GetMessage(0).PC.GetDateTimeProperty(id) is null, $"{item.GetType().Name} {id}");
                    return true;
                });
            }
            finally { Directory.Delete(dir, true); }
        }
    }

    private static T Open<T>(string path, bool write, Func<PSTFile, PSTFolder, T> look)
    {
        var file = new PSTFile(path, write ? FileAccess.ReadWrite : FileAccess.Read, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            if (write) file.BeginSavingChanges();
            T result = look(file, file.TopOfPersonalFolders.FindChildFolder("Items"));
            if (write) file.EndSavingChanges();
            return result;
        }
        finally { file.CloseFile(); }
    }

    private static void Same(params object[] items)
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string path = Assert.Single(Write(dir, new PstWriter(), items));
            Open(path, false, (file, folder) =>
            {
                byte[] store = PSTNode.GetPSTNode(file, new NodeID(0x21)).PC.GetBytesProperty(PropertyID.PidTagRecordKey);
                string? Mail(uint node) => Text(node, 0x8083) ?? Text(node, 0x8005);
                string? Text(uint node, int name) => file.NameToIDMap.GetIDFromName(new PropertyName((PropertyLongID)name, PropertySetGuid.PSETID_Address)) is { } id ? file.GetNode(node).PC.GetStringProperty(id) : null;
                for (int i = 0; i < items.Length; i++)
                {
                    List<string> wanted = ItemReadback.Expected(items[i]), found = ItemReadback.Stored(folder.GetMessage(i), ItemReadback.Names(file), store, Mail);
                    string differences = string.Join(" ; ", wanted.Except(found).Select(l => "lost " + l).Concat(found.Except(wanted).Select(l => "new " + l)));
                    Assert.True(differences.Length == 0, differences);
                    Assert.Equal(wanted, found);
                }
                return 0;
            });
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact] public void Contacts_are_stored_whole() => Same(Full());
    [Fact] public void A_contact_with_one_value() => Same(new ContactRecord { MobilePhone = "1" });
    [Fact] public void A_contact_with_only_a_company() => Same(new ContactRecord { CompanyName = "Co" });
    [Fact] public void Tasks_are_stored_whole() => Same(Job());
    [Fact] public void Appointments_are_stored_whole() => Same(Visit());
    [Fact] public void Series_are_stored_whole() => Same(Series());
    /// <summary>A rule that Outlook made itself for a day of 23 or 25 hours says 00:00 and 1440 minutes (first-day.pst).</summary>
    [Theory]
    [InlineData("Europe/Berlin", 2027, 3, 28, 1)] [InlineData("Europe/Berlin", 2027, 10, 31, 2)] [InlineData("America/Santiago", 2026, 9, 6, 1)] [InlineData("America/Santiago", 2026, 9, 5, 1)]
    public void Whole_days_that_repeat_stay_whole_days_when_the_clock_changes(string zone, int year, int month, int day, int days)
    {
        long Micros(DateTime clock) => (Mail2Pst.Core.Calendar.CalendarEventMapper.LocalToUtc(clock, TimeZoneInfo.FindSystemTimeZoneById(zone)) - DateTime.UnixEpoch).Ticks / 10;
        DateTime first = new(year, month, day);
        var row = new Mail2Pst.Core.Calendar.RawEvent { Id = "a", Title = "Day", Flags = 8, EventStart = Micros(first), EventEnd = Micros(first.AddDays(days)), EventStartTz = zone, EventEndTz = zone };
        row.Recurrence.Add(new("RRULE:FREQ=WEEKLY;COUNT=4"));
        AppointmentRecord a = Mail2Pst.Core.Calendar.CalendarEventMapper.Map(new() { Master = row }, out _)!;
        Same(a);
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Open(Write(dir, new PstWriter(), [a])[0], false, (file, folder) =>
            {
                var series = new RecurringAppointment(folder.GetMessage(0));
                byte[] rule = series.PC.GetBytesProperty(file.NameToIDMap.GetIDFromName(new PropertyName(PropertyLongID.PidLidAppointmentRecur, PropertySetGuid.PSETID_Appointment))!.Value);
                var pattern = AppointmentRecurrencePatternStructure.GetRecurrencePatternStructure(rule);
                Assert.Equal((first, days * 1440, days * 1440), (pattern.StartDTZone, pattern.Duration, series.AppointmentDuration));
                return 0;
            });
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(2026, 8, 16)] [InlineData(2026, 9, 6)]
    public void A_series_may_begin_or_end_on_a_day_without_midnight(int year, int month, int day)
    {
        TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById("America/Santiago"); DateTime first = new(year, month, day, 10, 0, 0);
        AppointmentRecord a = Series(new() { Frequency = RecurrenceFrequency.Weekly, Interval = 1, DaysOfWeek = new[] { DayOfWeek.Sunday }, EndKind = RecurrenceEndKind.Count, Count = 4, LastDay = DateTime.SpecifyKind(first.Date.AddDays(21), DateTimeKind.Utc) });
        (a.TimeZone, a.OriginatingTimeZoneId, a.StartUtc) = (zone, "America/Santiago", TimeZoneInfo.ConvertTimeToUtc(first, zone)); a.EndUtc = a.StartUtc.AddHours(1);
        (a.Recurrence!.FirstStartUtc, a.Recurrence.FirstStartLocal) = (a.StartUtc, first);
        Same(a);
    }

    /// <summary>Each new name of a field makes the PST larger, and a stranger can send thousands of them in one invitation.</summary>
    /// <summary>Zones with other rules now than in the year of the start, and one with four changes in that year.</summary>
    [Theory]
    [InlineData("Europe/Istanbul", 2015)] [InlineData("Europe/Moscow", 2009)] [InlineData("America/Sao_Paulo", 2018)] [InlineData("America/New_York", 2005)]
    [InlineData("Africa/Casablanca", 2017)] [InlineData("Australia/Lord_Howe", 2026)] [InlineData("Asia/Kathmandu", 2026)] [InlineData("Europe/Dublin", 2026)]
    public void The_rule_of_a_zone_is_right_in_every_month(string id, int year)
    {
        TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById(id); AppointmentRecord a = Series();
        (a.TimeZone, a.OriginatingTimeZoneId, a.StartUtc) = (zone, id, TimeZoneInfo.ConvertTimeToUtc(new DateTime(year, 1, 10, 10, 0, 0), zone)); a.EndUtc = a.StartUtc.AddHours(1);
        a.Exceptions = Array.Empty<AppointmentException>(); a.DeletedOccurrences = Array.Empty<RecurrenceInstanceId>();
        a.Recurrence!.FirstStartLocal = new DateTime(year, 1, 10, 10, 0, 0); a.Recurrence.FirstStartUtc = a.StartUtc;
        Same(a);
    }

    [Theory] [InlineData("X-{0}")] [InlineData("Attendee details")] [InlineData(null)]
    public void Thousands_of_fields_are_kept_without_filling_the_disk(string? name)
    {
        var fields = Enumerable.Range(0, 3000).Select(i => new UserField(string.Format(name ?? "", i), $"value {i}")).ToList();
        object item;
        if (name is null) item = Group(fields.Select(f => new ContactRecord { DisplayName = f.Value }).ToArray());
        else if (name.StartsWith('X')) { ContactRecord c = Full(); c.UserFields = fields; item = c; }
        else { AppointmentRecord a = Visit(); a.UserFields = fields; item = a; }
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var writer = new PstWriter(); var report = new ConversionReport();
            string path = Assert.Single(Write(dir, writer, [item]));
            Assert.InRange(new FileInfo(path).Length, 0, 20_000_000);
            PstReadback.Compare(new[] { path }, writer.Expected, report, default, writer.ExpectedCategories);
            Assert.Equal(0, report.WarningCount);
            var all = Open(path, false, (file, folder) => ItemReadback.Stored(folder.GetMessage(0), ItemReadback.Names(file), null, _ => null))
                .SelectMany(l => System.Text.RegularExpressions.Regex.Matches(l, "value [0-9]+")).Select(m => m.Value).ToHashSet();
            Assert.Empty(fields.Select(f => f.Value).Except(all));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void An_item_with_impossible_values_does_not_stop_the_others()
    {
        AppointmentRecord bad = Series(); bad.Exceptions = new AppointmentException[] { new() { OriginalInstance = On(14), NewStartUtc = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc) } };
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var report = new ConversionReport(); var plan = new[] { bad, Visit() }.Select(a => new PlannedAppointment { TargetFolderPath = ["Items"], Appointment = a }).ToList();
            string path = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, [], [], [], [], [], plan, [], dir, report));
            Assert.Equal((1, 1), (report.AppointmentsConverted, report.AppointmentsSkipped));
            Assert.Equal(1, Open(path, false, (_, folder) => folder.MessageCount));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact] public void An_empty_appointment() => Same(new AppointmentRecord { StartUtc = Start, EndUtc = Start });
    [Fact] public void An_empty_task() => Same(new TaskRecord());

    [Fact]
    public void Groups_point_to_their_contacts()
    {
        ContactRecord a = Full(), b = new() { DisplayName = "No mail" }, c = new() { GivenName = "Cy", Emails = { "cy@example.com" } }, elsewhere = new() { DisplayName = "Not here", Emails = { "x@example.com" } };
        Same(a, b, c, Group(a, b, c, elsewhere, new() { MobilePhone = "+45 00 00 00 01" }, new()), Group());
    }

    /// <summary>Outlook 16 listed such a member with its name. Its link has only that name to be checked with.</summary>
    [Theory] [InlineData(false)] [InlineData(true)]
    public void A_member_without_an_address_points_to_its_own_contact(bool wrong)
    {
        ContactRecord a = new() { DisplayName = "Ann" }, b = new() { DisplayName = "Bea" };
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var writer = new PstWriter(); var report = new ConversionReport();
            string path = Assert.Single(Write(dir, writer, [a, b, Group(a)]));
            Open(path, true, (file, folder) =>
            {
                PropertyID Id(int name) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)name, PropertySetGuid.PSETID_Address));
                MessageObject list = folder.GetMessage(2);
                byte[] members = list.PC.GetExternalRecordData(list.PC.GetRecordByPropertyID(Id(0x8055)));
                Assert.Equal(folder.GetMessage(0).NodeID.Value, BitConverter.ToUInt32(members, members.Length - 4));
                if (!wrong) return true;
                BitConverter.GetBytes(folder.GetMessage(1).NodeID.Value).CopyTo(members, members.Length - 4);
                list.PC.SetExternalProperty(Id(0x8055), (PropertyTypeName)0x1102, members);
                list.PC.SetInt32Property(Id(0x804C), ContactWriter.Checksum([members[8..]]));
                list.SourceModified = list.PC.GetDateTimeProperty(PropertyID.PidTagLastModificationTime);
                list.SaveChanges();
                return true;
            });
            PstReadback.Compare(new[] { path }, writer.Expected, report, default, writer.ExpectedCategories);
            Assert.Equal(wrong, report.WarningCount > 0);
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>Files, the photo, people and changed dates lie beside the properties of an item.</summary>
    [Theory]
    [InlineData("contact", 0)] [InlineData("appointment", 0)] [InlineData("appointment", 1)] [InlineData("task", 0)] [InlineData("series", 2)] [InlineData("series", 3)]
    public void Every_file_is_looked_at(string kind, int index)
    {
        object item = kind switch { "contact" => Full(), "task" => Job(), "appointment" => Visit(), _ => Series() };
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string path = Write(dir, new PstWriter(), [item])[0], copy = Path.Combine(dir, "copy.pst");
            bool Same(string file) => Open(file, false, (pst, folder) => ItemReadback.Expected(item).SequenceEqual(ItemReadback.Stored(folder.GetMessage(0), ItemReadback.Names(pst), null, _ => null)));
            Assert.True(Same(path));
            foreach (PropertyID property in new[] { PropertyID.PidTagAttachMethod, PropertyID.PidTagAttachLongFilename, PropertyID.PidTagAttachMimeTag, PropertyID.PidTagAttachData, PropertyID.PidTagAttachLongPathname })
            {
                File.Copy(path, copy, true);
                bool changed = Open(copy, true, (_, folder) =>
                {
                    MessageObject message = folder.GetMessage(0);
                    AttachmentObject attachment = message.GetAttachmentObject(index);
                    if (attachment.PC.GetRecordByPropertyID(property) is null || kind == "series" && index > 1 && property != PropertyID.PidTagAttachMethod) return false;
                    if (property == PropertyID.PidTagAttachMethod) attachment.PC.SetInt32Property(property, 6); else attachment.PC.RemoveProperty(property);
                    attachment.SaveChanges(message.SubnodeBTree);
                    message.SourceModified = message.PC.GetDateTimeProperty(PropertyID.PidTagLastModificationTime);
                    message.SaveChanges();
                    return true;
                });
                // The name and type of a photo come from its content.
                if (changed && !(kind == "contact" && property is PropertyID.PidTagAttachMimeTag or PropertyID.PidTagAttachMethod)) Assert.False(Same(copy), $"{property}");
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(PropertyID.PidTagDisplayName)] [InlineData(PropertyID.PidTagEmailAddress)] [InlineData(PropertyID.PidTagRecipientType)] [InlineData((PropertyID)0x5FFF)] [InlineData((PropertyID)0x5FFD)]
    public void Every_person_is_looked_at(PropertyID property)
    {
        AppointmentRecord item = Visit();
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string path = Write(dir, new PstWriter(), [item])[0];
            Open(path, true, (_, folder) =>
            {
                MessageObject message = folder.GetMessage(0);
                if (property is PropertyID.PidTagDisplayName or PropertyID.PidTagEmailAddress) message.RecipientsTable.SetStringProperty(0, property, "x");
                else message.RecipientsTable.SetInt32Property(0, property, 5);
                message.SourceModified = message.PC.GetDateTimeProperty(PropertyID.PidTagLastModificationTime);
                    message.SaveChanges();
                return 0;
            });
            Open(path, false, (pst, folder) => { Assert.NotEqual(ItemReadback.Expected(item), ItemReadback.Stored(folder.GetMessage(0), ItemReadback.Names(pst), null, _ => null)); return 0; });
        }
        finally { Directory.Delete(dir, true); }
    }

    public static TheoryData<RecurrenceFrequency, int, string, int, RecurrenceEndKind> Rules => new()
    {
        { RecurrenceFrequency.Daily, 3, "", 0, RecurrenceEndKind.NoEnd }, { RecurrenceFrequency.Weekly, 1, "Thursday", 0, RecurrenceEndKind.Until }, { RecurrenceFrequency.Monthly, 2, "", 10, RecurrenceEndKind.Count },
        { RecurrenceFrequency.MonthlyNth, 1, "Thursday", 2, RecurrenceEndKind.Until }, { RecurrenceFrequency.MonthlyNth, 1, "Monday,Tuesday,Wednesday,Thursday,Friday", -1, RecurrenceEndKind.NoEnd },
        { RecurrenceFrequency.Yearly, 1, "", 10, RecurrenceEndKind.NoEnd }, { RecurrenceFrequency.YearlyNth, 1, "Thursday", 2, RecurrenceEndKind.Count },
    };

    [Theory, MemberData(nameof(Rules))]
    public void Rules_are_stored_as_they_are(RecurrenceFrequency often, int every, string days, int number, RecurrenceEndKind end)
    {
        bool nth = often is RecurrenceFrequency.MonthlyNth or RecurrenceFrequency.YearlyNth;
        RecurrenceSpec Rule() => new()
        {
            Frequency = often, Interval = every, DaysOfWeek = days.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Enum.Parse<DayOfWeek>).ToArray(), DayOfMonth = nth || number == 0 ? null : number,
            NthOccurrence = nth ? number : null, Month = 6, EndKind = end, Count = end == RecurrenceEndKind.Count ? 4 : null, LastDay = end == RecurrenceEndKind.NoEnd ? null : new DateTime(2031, 6, 12, 0, 0, 0, DateTimeKind.Utc),
            FirstStartUtc = Start.Date, FirstStartLocal = Start.Date,
        };
        TaskRecord task = Job();
        task.Recurrence = Rule();
        Same(task);
        Same(Series(Rule()));
    }

    /// <summary>Takes away or changes each stored property, one after the other. Every time, the check has to see it.</summary>
    [Theory]
    [InlineData("contact")] [InlineData("group")] [InlineData("task")] [InlineData("appointment")] [InlineData("series")]
    public void Every_property_is_looked_at(string kind)
    {
        ContactRecord person = Full();
        object[] items = kind switch { "contact" => [person], "group" => [person, Group(person)], "task" => [Job()], "appointment" => [Visit()], _ => [Series()] };
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string path = Write(dir, new PstWriter(), items)[0];
            var free = DerivedValues.NotCompared.Keys.ToHashSet();
            if (kind is not ("contact" or "group")) free.Remove("3007");
            if (kind is not "group") free.Remove("3008");
            string[] keys = Open(path, false, (file, folder) => { var names = ItemReadback.Names(file); return folder.GetMessage(items.Length - 1).PC.GetAllProperties().Select(r => (ushort)r.wPropId < 0x8000 ? $"{(ushort)r.wPropId:X4}" : names[(ushort)r.wPropId]).ToArray(); });
            var unseen = new List<string>();
            foreach (string key in keys.Except(free))
                foreach (bool change in new[] { false, true })
                {
                    string copy = Path.Combine(dir, "copy.pst");
                    File.Copy(path, copy, true);
                    bool changed = Open(copy, true, (file, folder) =>
                    {
                        var names = ItemReadback.Names(file);
                        MessageObject item = folder.GetMessage(items.Length - 1);
                        var record = item.PC.GetAllProperties().Single(r => ((ushort)r.wPropId < 0x8000 ? $"{(ushort)r.wPropId:X4}" : names[(ushort)r.wPropId]) == key);
                        if (!change) item.PC.RemoveProperty(record.wPropId);
                        else switch (record.wPropType)
                        {
                            case PropertyTypeName.PtypString: item.PC.SetStringProperty(record.wPropId, item.PC.GetStringProperty(record.wPropId) + "x"); break;
                            case PropertyTypeName.PtypInteger32: item.PC.SetInt32Property(record.wPropId, item.PC.GetInt32Property(record.wPropId)!.Value + 1); break;
                            case PropertyTypeName.PtypBoolean: item.PC.SetBooleanProperty(record.wPropId, !item.PC.GetBooleanProperty(record.wPropId)!.Value); break;
                            case PropertyTypeName.PtypTime: item.PC.SetDateTimeProperty(record.wPropId, item.PC.GetDateTimeProperty(record.wPropId)!.Value.AddDays(1)); break;
                            default: return false;
                        }
                        if (record.wPropId != PropertyID.PidTagLastModificationTime) item.SourceModified = item.PC.GetDateTimeProperty(PropertyID.PidTagLastModificationTime);
                        item.SaveChanges();
                        return true;
                    });
                    if (!changed) continue;
                    bool same;
                    try
                    {
                        same = Open(copy, false, (file, folder) => ItemReadback.Expected(items[^1]).SequenceEqual(ItemReadback.Stored(folder.GetMessage(items.Length - 1), ItemReadback.Names(file),
                            PSTNode.GetPSTNode(file, new NodeID(0x21)).PC.GetBytesProperty(PropertyID.PidTagRecordKey), _ => person.Emails[0])));
                    }
                    catch (Exception ex) when (ex is not Xunit.Sdk.XunitException) { same = false; }
                    if (same) unseen.Add($"{key} {(change ? "changed" : "missing")}");
                }
            Assert.True(unseen.Count == 0, string.Join(", ", unseen));
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>The same for the item of a changed date, here a meeting that was cancelled in a series without people.</summary>
    [Fact]
    public void Every_property_of_a_changed_date_is_looked_at()
    {
        AppointmentRecord series = Series();
        AppointmentException date = series.Exceptions[0];
        var ann = new AppointmentAttendee { DisplayName = "Ann", Email = "ann@example.com", IsOrganizer = true, Response = AttendeeResponse.Organized };
        (date.Organizer, date.Attendees, date.Answer, date.IsCancelled) = (ann, [new() { DisplayName = "Bo", Email = "bo@example.com" }], AttendeeResponse.Accepted, true);
        (date.NoCounterProposal, date.WasSent, date.SentUtc, date.IsAllDay, date.Sequence) = (true, true, Start.AddDays(-1), true, 2);
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string path = Write(dir, new PstWriter(), [series])[0], copy = Path.Combine(dir, "copy.pst");
            static string Key(PSTFile file, PropertyContextRecord r) => DerivedValues.Name(r.wPropId, ItemReadback.Names(file));
            static Note Of(MessageObject item) => item.GetAttachmentObject(0).OpenMessage();
            bool Seen() => !Open(copy, false, (file, folder) => ItemReadback.Expected(series).SequenceEqual(ItemReadback.Stored(folder.GetMessage(0), ItemReadback.Names(file), PSTNode.GetPSTNode(file, new NodeID(0x21)).PC.GetBytesProperty(PropertyID.PidTagRecordKey), _ => null)));
            string[] keys = Open(path, false, (file, folder) => Of(folder.GetMessage(0)).PC.GetAllProperties().Select(r => Key(file, r)).ToArray());
            foreach (string key in new[] { "P8217", "P8218", "P8207", "P8229", "P825A", "P8215", "0042", "0064", "0065", "0041", "0C1A", "0C1E", "0C1F", "0C19", "0039", "0E06" }) Assert.Contains(key, keys);
            var unseen = new List<string>();
            foreach (string key in keys.Except(DerivedValues.NotCompared.Keys).Prepend("nothing"))
                foreach (bool change in new[] { false, true })
                {
                    File.Copy(path, copy, true);
                    bool changed = Open(copy, true, (file, folder) =>
                    {
                        MessageObject item = folder.GetMessage(0); AttachmentObject holder = item.GetAttachmentObject(0); Note one = holder.OpenMessage();
                        if (key != "nothing")
                        {
                            var record = one.PC.GetAllProperties().Single(r => Key(file, r) == key); PropertyID id = record.wPropId;
                            if (!change) one.PC.RemoveProperty(id);
                            else switch (record.wPropType)
                            {
                                case PropertyTypeName.PtypString: one.PC.SetStringProperty(id, one.PC.GetStringProperty(id) + "x"); break;
                                case PropertyTypeName.PtypInteger32: one.PC.SetInt32Property(id, one.PC.GetInt32Property(id)!.Value + 1); break;
                                case PropertyTypeName.PtypBoolean: one.PC.SetBooleanProperty(id, !one.PC.GetBooleanProperty(id)!.Value); break;
                                case PropertyTypeName.PtypTime: one.PC.SetDateTimeProperty(id, one.PC.GetDateTimeProperty(id)!.Value.AddDays(1)); break;
                                case PropertyTypeName.PtypBinary when key is "0041" or "0C19": one.PC.SetBytesProperty(id, ReplyRecipientEntries.BuildOneOffEntryId("Eve", "eve@example.com")); break;
                                default: return false;
                            }
                        }
                        one.SaveChanges(); holder.StoreMessage(one); holder.SaveChanges(item.SubnodeBTree);
                        item.SourceModified = item.PC.GetDateTimeProperty(PropertyID.PidTagLastModificationTime);
                        item.SaveChanges();
                        return true;
                    });
                    bool seen; try { seen = Seen(); } catch (Exception ex) when (ex is not Xunit.Sdk.XunitException) { seen = true; }
                    if (changed && seen == (key == "nothing")) unseen.Add($"{key} {(change ? "changed" : "missing")}");
                }
            // The same state stands in the data of the series.
            foreach (uint? state in new uint?[] { 7, null, 3 })
            {
                File.Copy(path, copy, true);
                Open(copy, true, (file, folder) =>
                {
                    MessageObject item = folder.GetMessage(0); var id = (PropertyID)ItemReadback.Names(file).Single(n => n.Value == "P8216").Key;
                    var data = AppointmentRecurrencePatternStructure.GetRecurrencePatternStructure(item.PC.GetBytesProperty(id));
                    foreach (ExceptionInfoStructure x in data.ExceptionList) x.IsAllDayEvent = x.HasModifiedIsAllDayEvent;      // the library reads it the wrong way round
                    ExceptionInfoStructure info = data.ExceptionList.Single(x => (x.Flags & OverrideFlags.ModifiedStateFlags) != 0);
                    Assert.Equal(7u, info.AppointmentStateFlags);
                    if (state is { } other) info.AppointmentStateFlags = other; else info.Flags &= ~OverrideFlags.ModifiedStateFlags;
                    item.PC.SetBytesProperty(id, data.GetBytes(WriterCompatibilityMode.Outlook2007RTM));
                    item.SourceModified = item.PC.GetDateTimeProperty(PropertyID.PidTagLastModificationTime);
                    item.SaveChanges();
                    return 0;
                });
                if (Seen() == (state == 7)) unseen.Add($"state of the series data {state}");
            }
            Assert.True(unseen.Count == 0, string.Join(", ", unseen));
        }
        finally { Directory.Delete(dir, true); }
    }
}
