// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>Follow-up flags with a date, a reminder, a text or a colour. The properties are those that Outlook itself writes.</summary>
public sealed class FollowUpTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static readonly DateTime Day = new(2027, 3, 25, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Alarm = new(2027, 3, 28, 7, 30, 0, DateTimeKind.Utc);

    private sealed class Flags(PSTFile file, Note note)
    {
        private PropertyID Id(int id, Guid set) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, set));
        public Flags Status(int status, int colour = 0) { note.PC.SetInt32Property(PropertyID.PidTagFlagStatus, status); if (colour > 0) note.PC.SetInt32Property(PropertyID.PidTagFollowupIcon, colour); return this; }
        public Flags Text(string text) { note.PC.SetStringProperty(Id(0x8530, PropertySetGuid.PSETID_Common), text); return this; }
        public Flags Title(string text) { note.PC.SetStringProperty(Id(0x85A4, PropertySetGuid.PSETID_Common), text); return this; }
        public Flags Dates(DateTime? start, DateTime? due)
        {
            if (start is { } s) note.PC.SetDateTimeProperty(Id(0x8104, PropertySetGuid.PSETID_Task), s);
            if (due is { } d) note.PC.SetDateTimeProperty(Id(0x8105, PropertySetGuid.PSETID_Task), d);
            return this;
        }
        public Flags Reminder(DateTime time, DateTime? signal = null, bool set = true)
        {
            note.PC.SetBooleanProperty(Id(0x8503, PropertySetGuid.PSETID_Common), set);
            note.PC.SetDateTimeProperty(Id(0x8502, PropertySetGuid.PSETID_Common), time);
            note.PC.SetDateTimeProperty(Id(0x8560, PropertySetGuid.PSETID_Common), signal ?? time);
            return this;
        }
        public Flags ToDo() { note.PC.SetInt32Property((PropertyID)0x0E2B, 1); return this; }
        public Flags Done(DateTime day, DateTime at) { note.PC.SetDateTimeProperty(Id(0x810F, PropertySetGuid.PSETID_Task), day); note.PC.SetDateTimeProperty((PropertyID)0x1091, at); return this; }
    }

    private (ExportReport Report, string Calendar, string Mail) Export(bool calendar, params (string Subject, string? Id, Action<Flags>? Flag)[] mails)
    {
        string pst = Path.Combine(_dir, "t.pst"), output = Path.Combine(_dir, Guid.NewGuid().ToString("N"));
        File.Delete(pst);
        PSTFile.CreateEmptyStore(pst);
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            file.BeginSavingChanges();
            PSTFolder folder = file.TopOfPersonalFolders.CreateChildFolder("Inbox", FolderItemTypeName.Note);
            foreach (var (subject, id, flag) in mails)
            {
                Note note = Note.CreateNewNote(file, folder.NodeID);
                note.Subject = subject;
                // The library takes the time of now, and a second PST would be of other mails.
                note.PC.SetDateTimeProperty(PropertyID.PidTagClientSubmitTime, Day);
                note.PC.SetDateTimeProperty(PropertyID.PidTagMessageDeliveryTime, Day);
                note.PC.SetStringProperty(PropertyID.PidTagBody, "Secret text of the mail");
                note.PC.SetInt32Property(PropertyID.PidTagMessageFlags, 1);
                if (id is not null) note.PC.SetStringProperty(PropertyID.PidTagInternetMessageId, id);
                flag?.Invoke(new Flags(file, note));
                note.SaveChanges();
                folder.AddMessage(note);
            }
            folder.SaveChanges();
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
        ExportReport report = new PstExportRunner { FollowUpCalendar = calendar }.Run(pst, output, false);
        string root = Path.Combine(report.StagedIn ?? report.OutputRoot);
        string? found = Directory.EnumerateFiles(root, "*.ics", SearchOption.AllDirectories).SingleOrDefault();
        return (report, found is null ? "" : File.ReadAllText(found), string.Concat(report.MboxFiles.Select(File.ReadAllText)));
    }

    private static string[] Lines(string calendar) => calendar.Replace("\r\n ", "").Split("\r\n");
    private static string[] Codes(ExportReport report) => report.IssueSummary.Select(i => i.Code).ToArray();

    [Fact]
    public void DatedFlag_BecomesATaskWithTheSameDates()
    {
        var (report, calendar, mail) = Export(true, ("Offer", "<offer@example.com>", f => f.Status(2, 6).Text("Follow up").Dates(Day, Day.AddDays(4))));
        string[] lines = Lines(calendar);
        Assert.Contains("SUMMARY:Offer", lines);
        Assert.Contains("DTSTART;VALUE=DATE:20270325", lines);
        Assert.Contains("DUE;VALUE=DATE:20270329", lines);
        Assert.Contains("STATUS:NEEDS-ACTION", lines);
        Assert.Contains("URL:mid:offer@example.com", lines);
        Assert.Contains("DESCRIPTION:Follow up", lines);
        Assert.DoesNotContain("Secret", calendar);
        Assert.Contains("X-Mozilla-Status: 0005", mail);
        Assert.Equal(IssueOrigin.Destination, Assert.Single(report.Issues, i => i.Code == "follow-up-omitted").Origin);     // nothing is lost: it is in the calendar
        Assert.Equal(1, report.FollowUpTasks);
    }

    [Fact]
    public void Reminder_KeepsItsTimeAndZone()
    {
        string[] lines = Lines(Export(true, ("A", null, f => f.Status(2).Reminder(Alarm))).Calendar);
        Assert.Contains("TRIGGER;VALUE=DATE-TIME:20270328T073000Z", lines);
        Assert.DoesNotContain(lines, l => l.StartsWith("X-MOZ-SNOOZE"));
    }

    [Fact]
    public void SnoozedReminder_RingsAtTheNewTime() =>
        Assert.Contains("X-MOZ-SNOOZE-TIME:20270328T083000Z", Lines(Export(true, ("A", null, f => f.Status(2).Reminder(Alarm, Alarm.AddHours(1)))).Calendar));

    /// <summary>Thunderbird rings only for a task whose dates are within a month, and not for a time that has passed.</summary>
    [Theory]
    [InlineData(10, null, null, false)]
    [InlineData(10, 9, 12, false)]
    [InlineData(10, null, 200, false)]
    [InlineData(10, -200, 200, false)]
    [InlineData(10, 100, 104, true)]
    [InlineData(200, 1, 2, true)]
    [InlineData(200, 1, null, true)]
    [InlineData(-1, null, null, true)]
    [InlineData(-1, -3, -1, true)]
    [InlineData(-1, null, 5, false)]        // missed, but the task is still to come
    [InlineData(-45, null, 60, false)]
    [InlineData(-1, 3, 5, false)]
    public void ReminderThatThunderbirdDoesNotShow_IsReported(int ring, int? start, int? due, bool silent)
    {
        DateTime today = DateTime.UtcNow.Date;
        var (report, calendar, _) = Export(true, ("A", null, f => f.Status(2).Dates(start is { } s ? today.AddDays(s) : null, due is { } d ? today.AddDays(d) : null).Reminder(today.AddDays(ring))));
        Assert.Equal(silent, Codes(report).Contains("reminder-not-shown"));
        // The task shows a time that has passed. One that is still to come would ring in Outlook, so the user would miss it.
        Assert.Equal(silent && ring > 0 ? RunOutcome.Incomplete : RunOutcome.CompleteWithLimitations, report.Outcome);
        if (silent) Assert.Equal(ring > 0 ? IssueOrigin.Converter : IssueOrigin.Destination, Assert.Single(report.Issues, i => i.Code == "reminder-not-shown").Origin);
        string[] lines = Lines(calendar);
        Assert.Contains($"TRIGGER;VALUE=DATE-TIME:{today.AddDays(ring):yyyyMMdd}T000000Z", lines);
        if (start is { } first) Assert.Contains($"DTSTART;VALUE=DATE:{today.AddDays(first):yyyyMMdd}", lines);
        if (due is { } last) Assert.Contains($"DUE;VALUE=DATE:{today.AddDays(last):yyyyMMdd}", lines);
    }

    /// <summary>The time can pass before the user imports the calendar, and then Thunderbird shows nothing. It is said, and nothing is missing.</summary>
    [Theory]
    [InlineData(0.01, null, true)]
    [InlineData(23, null, true)]
    [InlineData(25, null, false)]
    [InlineData(1, -24, true)]
    [InlineData(1, 72, false)]          // the task is still to come, so a missed reminder is shown
    public void ReminderThatComesSoon_IsReported(double hours, int? due, bool named)
    {
        DateTime now = DateTime.UtcNow;
        ExportReport report = Export(true, ("A", null, f => f.Status(2).Dates(null, due is { } d ? now.Date.AddHours(d) : null).Reminder(now.AddHours(hours)))).Report;
        Assert.Equal(named ? [IssueOrigin.Destination] : Array.Empty<IssueOrigin>(), report.Issues.Where(i => i.Code == "reminder-not-shown").Select(i => i.Origin));
        Assert.Equal(RunOutcome.CompleteWithLimitations, report.Outcome);
    }

    /// <summary>Thunderbird never shows it, however soon it comes, because the task is far away.</summary>
    [Theory]
    [InlineData(12, 12, 104)]
    [InlineData(23, 23, null)]
    [InlineData(-48, 12, 104)]          // put off
    public void SoonReminderOfATaskFarAway_IsHeldBack(int hours, int signal, int? due)
    {
        DateTime now = DateTime.UtcNow;
        ExportReport report = Export(true, ("A", null, f => f.Status(2).Dates(now.Date.AddDays(100), due is { } d ? now.Date.AddDays(d) : null).Reminder(now.AddHours(hours), now.AddHours(signal)))).Report;
        Assert.Equal(IssueOrigin.Converter, Assert.Single(report.Issues, i => i.Code == "reminder-not-shown").Origin);
        Assert.Equal(RunOutcome.Incomplete, report.Outcome);
    }

    /// <summary>It has passed, and Thunderbird does not look at the task before it comes near. Then it is late.</summary>
    [Fact]
    public void PassedReminderOfATaskFarAway_IsReported()
    {
        DateTime today = DateTime.UtcNow.Date;
        ExportReport report = Export(true, ("A", null, f => f.Status(2).Dates(today.AddDays(100), today.AddDays(104)).Reminder(today.AddDays(-1)))).Report;
        Assert.Equal((IssueOrigin.Destination, RunOutcome.CompleteWithLimitations), (Assert.Single(report.Issues, i => i.Code == "reminder-not-shown").Origin, report.Outcome));
    }

    /// <summary>The user put off a reminder that has passed, to a time that is still to come.</summary>
    [Fact]
    public void ReminderThatWasPutOff_IsStillToCome()
    {
        DateTime today = DateTime.UtcNow.Date;
        ExportReport report = Export(true, ("A", null, f => f.Status(2).Dates(today.AddDays(90), today.AddDays(91)).Reminder(today.AddDays(-2), today.AddDays(3)))).Report;
        Assert.Equal(IssueOrigin.Converter, Assert.Single(report.Issues, i => i.Code == "reminder-not-shown").Origin);
        Assert.Equal(RunOutcome.Incomplete, report.Outcome);
    }

    [Fact]
    public void ReminderThatIsOff_DoesNotRing() =>
        Assert.DoesNotContain("VALARM", Export(true, ("A", null, f => f.Status(2).Dates(Day, Day).Reminder(Alarm, set: false))).Calendar);

    [Fact]
    public void ReminderWithoutAFlag_IsNotLost()
    {
        var (report, calendar, mail) = Export(true, ("A", null, f => f.Reminder(Alarm)));
        Assert.Contains("TRIGGER;VALUE=DATE-TIME:20270328T073000Z", Lines(calendar));
        Assert.Contains("X-Mozilla-Status: 0001", mail);   // no star
        Assert.Contains("follow-up-omitted", Codes(report));
        Assert.Contains("follow-up-omitted", Codes(Export(false, ("A", null, f => f.Reminder(Alarm))).Report));
    }

    [Fact]
    public void FinishedFlag_IsAFinishedTask()
    {
        string[] lines = Lines(Export(true, ("A", null, f => f.Status(1).Dates(Day, Day).Done(Day.AddHours(-1), Day.AddHours(9)))).Calendar);
        Assert.Contains("STATUS:COMPLETED", lines);
        Assert.Contains("COMPLETED:20270324T230000Z", lines);
        Assert.Contains("PERCENT-COMPLETE:100", lines);
    }

    [Fact]
    public void TextTitleAndColour_AreInTheTask()
    {
        string[] lines = Lines(Export(true, ("Offer", null, f => f.Status(2, 3).Text("Ring; hvis, \\ så\r\nnu").Title("Another title"))).Calendar);
        Assert.Contains("SUMMARY:Another title", lines);
        Assert.Contains(@"DESCRIPTION:Ring\; hvis\, \\ så\nnu", lines);
        Assert.Contains(lines, l => l.StartsWith("X-CONTINUMAIL-FLAG:1 status=2 colour=3 mail="));
    }

    /// <summary>Outlook 16 counts these as marked for follow-up, and a star not.</summary>
    [Fact]
    public void RedFlagWithTheUsualText_IsMoreThanAStar()
    {
        var (report, calendar, _) = Export(true, ("A", null, f => f.Status(2, 6)), ("B", null, f => f.Status(2).Text("Follow up")));
        Assert.Contains("X-CONTINUMAIL-FLAG:1 status=2 colour=6 ", calendar);
        Assert.Contains("X-CONTINUMAIL-FLAG:1 status=2 colour=0 ", calendar);
        Assert.Equal(2, report.FollowUpTasks);
    }

    [Fact]
    public void PlainStar_MakesNoTask()
    {
        var (report, calendar, _) = Export(true, ("A", null, f => f.Status(2)), ("B", null, null));
        Assert.Equal("", calendar);
        Assert.Equal(0, report.FollowUpTasks);
        Assert.DoesNotContain("follow-up-omitted", Codes(report));
    }

    /// <summary>"No date" puts the mail in Outlook's To-Do list, which a plain flag does not.</summary>
    [Fact]
    public void FlagWithoutADateInTheToDoList_IsATask()
    {
        string[] lines = Lines(Export(true, ("A", null, f => f.Status(2, 6).Text("Follow up").Title("A").ToDo())).Calendar);
        Assert.Contains(lines, l => l.StartsWith("X-CONTINUMAIL-FLAG:1 status=2 colour=6 mail=") && l.EndsWith(" todo=1"));
        Assert.DoesNotContain(lines, l => l.StartsWith("DUE") || l.StartsWith("DTSTART"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("<same@example.com>")]
    public void MailThatALinkCannotTellApart_HasNoLink(string? id)
    {
        var (_, calendar, _) = Export(true, ("A", id, f => f.Status(2).Dates(Day, Day)), ("B", id, null));
        Assert.Contains("BEGIN:VTODO", calendar);
        Assert.DoesNotContain("URL", calendar);
    }

    /// <summary>A link is plain ASCII, and Thunderbird finds the mail only by exactly this ID.</summary>
    [Fact]
    public void MailWhoseIdALinkCannotHold_HasNoLink()
    {
        var (_, calendar, _) = Export(true, ("A", "<bl\u00E5@example.com>", f => f.Status(2).Dates(Day, Day)));
        Assert.Contains("BEGIN:VTODO", calendar);
        Assert.DoesNotContain("URL", calendar);
    }

    [Fact]
    public void WithoutTheCalendar_TheFlagIsReported()
    {
        var (report, calendar, _) = Export(false, ("A", null, f => f.Status(2).Dates(Day, Day)));
        Assert.Equal("", calendar);
        Assert.Equal(IssueOrigin.Converter, Assert.Single(report.Issues, i => i.Code == "follow-up-omitted").Origin);
    }

    [Fact]
    public void EveryTask_HasItsOwnIdAndTheSameOneNextTime()
    {
        (string, string?, Action<Flags>?)[] mails = [("A", "<a@example.com>", f => f.Status(2).Dates(Day, Day)), ("A", "<a@example.com>", f => f.Status(2).Dates(Day, Day))];
        string[] Ids() => Lines(Export(true, mails).Calendar).Where(l => l.StartsWith("UID:")).ToArray();
        string[] ids = Ids();
        Assert.Equal(2, ids.Distinct().Count());
        Assert.Equal(ids, Ids());
    }

    [Fact]
    public void LongLines_AreFoldedBetweenCharacters()
    {
        string title = string.Concat(Enumerable.Repeat("æøå😀", 60));
        string calendar = Export(true, (title, null, f => f.Status(2).Dates(Day, Day))).Calendar;
        Assert.All(calendar.Split("\r\n"), l => Assert.True(Encoding.UTF8.GetByteCount(l) <= 75));
        Assert.Contains("SUMMARY:" + title, Lines(calendar));
    }
}
