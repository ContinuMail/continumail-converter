// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Globalization;
using System.Text;
using Mail2Pst.Core;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using Microsoft.Data.Sqlite;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>
/// Follow-up flags on the way back to Outlook: from the calendar that Thunderbird made of the exported file, or from
/// that file itself when no Thunderbird profile lies around it.
/// </summary>
public sealed class FollowUpReturnTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(_dir, true); }

    private static readonly DateTime Day = new(2027, 3, 25, 0, 0, 0, DateTimeKind.Utc), Ring = new(2027, 3, 28, 7, 30, 0, DateTimeKind.Utc);
    private static readonly FollowUpFlag Dated = new(2, 6, "Call back", null, Day, Day.AddDays(4), Ring, null, null, null, true);

    private static MailMessage Mail(string subject, FollowUpFlag? flag, string? id = null) => new()
    {
        Subject = subject, TextBody = "Text of " + subject, From = new() { Email = "a@example.com" }, Date = new(2027, 1, 1, 9, 0, 0, TimeSpan.Zero),
        MessageId = id, IsRead = true, IsFlagged = flag?.Status == 2, FollowUp = flag,
    };

    /// <summary>A PST with these mails, exported. The result is the folder of the export.</summary>
    private string Exported(params MailMessage[] mails)
    {
        string dir = Directory.CreateDirectory(Path.Combine(_dir, Guid.NewGuid().ToString("N"))).FullName;
        string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "S" }, mails.Select(m => new PlannedMessage { TargetFolderPath = ["Inbox"], Message = m }).ToArray(), dir, new ConversionReport()));
        ExportReport report = new PstExportRunner().Run(pst, Path.Combine(dir, "x"), false);
        return report.StagedIn is { } staged ? Path.Combine(staged, "x") : report.OutputRoot;
    }

    private static string Inbox(string root) => Path.Combine(ThunderbirdProfileWriter.MailRoot(root), "Inbox");

    /// <summary>The calendar as Thunderbird 162 stores it after an import, and then what the user does.</summary>
    private static void ImportCalendar(string root, params string[] edits)
    {
        string file = Path.Combine(root, "Outlook follow-up.ics"), store = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "calendar-data")).FullName, "local.sqlite");
        using var db = new SqliteConnection($"Data Source={store}");
        db.Open();
        void X(string sql, params object?[] values)
        {
            using var command = db.CreateCommand();
            command.CommandText = sql;
            for (int i = 0; i < values.Length; i++) command.Parameters.AddWithValue("$" + (i + 1), values[i] ?? DBNull.Value);
            command.ExecuteNonQuery();
        }
        X("CREATE TABLE cal_events (cal_id TEXT,id TEXT,time_created INTEGER,last_modified INTEGER,title TEXT,priority INTEGER,privacy TEXT,ical_status TEXT,flags INTEGER,event_start INTEGER,event_end INTEGER,event_stamp INTEGER,event_start_tz TEXT,event_end_tz TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,alarm_last_ack INTEGER,offline_journal INTEGER)");
        X("CREATE TABLE cal_todos (cal_id TEXT,id TEXT,time_created INTEGER,last_modified INTEGER,title TEXT,priority INTEGER,privacy TEXT,ical_status TEXT,flags INTEGER,todo_entry INTEGER,todo_due INTEGER,todo_completed INTEGER,todo_complete INTEGER,todo_entry_tz TEXT,todo_due_tz TEXT,todo_completed_tz TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,alarm_last_ack INTEGER,todo_stamp INTEGER,offline_journal INTEGER)");
        X("CREATE TABLE cal_recurrence (item_id TEXT,cal_id TEXT,icalString TEXT)");
        foreach (string table in new[] { "attendees", "alarms", "attachments", "relations" })
            X($"CREATE TABLE cal_{table} (item_id TEXT,cal_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,icalString TEXT)");
        X("CREATE TABLE cal_properties (item_id TEXT,key TEXT,value BLOB,recurrence_id INTEGER,recurrence_id_tz TEXT,cal_id TEXT)");
        X("CREATE TABLE cal_parameters (cal_id TEXT,item_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,key1 TEXT,key2 TEXT,value TEXT)");
        foreach (string block in File.ReadAllText(file).Replace("\r\n ", "").Split("BEGIN:VTODO\r\n")[1..])
        {
            string[] lines = block.Split("END:VTODO")[0].Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            string? Value(string name) => lines.TakeWhile(l => l != "BEGIN:VALARM").FirstOrDefault(l => l.StartsWith(name + ":") || l.StartsWith(name + ";"))?.Split(':', 2)[1];
            static long? Micros(string? t) => t is null ? null : new DateTimeOffset(DateTime.ParseExact(t.TrimEnd('Z'), t.Length == 8 ? "yyyyMMdd" : "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture), TimeSpan.Zero).ToUnixTimeMilliseconds() * 1000;
            string id = Value("UID")!;
            string? Zone(string name) => Value(name) is { } t ? t.EndsWith('Z') ? "UTC" : "floating" : null;
            X("INSERT INTO cal_todos (cal_id,id,title,ical_status,flags,todo_entry,todo_due,todo_completed,todo_entry_tz,todo_due_tz,todo_completed_tz) VALUES ('c',$1,$2,$3,12,$4,$5,$6,$7,$8,$9)",
                id, Value("SUMMARY"), Value("STATUS"), Micros(Value("DTSTART")), Micros(Value("DUE")), Micros(Value("COMPLETED")), Zone("DTSTART"), Zone("DUE"), Zone("COMPLETED"));
            foreach (string key in new[] { "DESCRIPTION", "PERCENT-COMPLETE", "URL", "X-CONTINUMAIL-FLAG", "X-MOZ-SNOOZE-TIME" })
                if (Value(key) is { } value) X("INSERT INTO cal_properties (item_id,cal_id,key,value) VALUES ($1,'c',$2,$3)", id, key, Encoding.UTF8.GetBytes(System.Text.RegularExpressions.Regex.Replace(value, @"\\(.)", m => m.Groups[1].Value == "n" ? "\n" : m.Groups[1].Value)));
            if (block.Contains("BEGIN:VALARM"))
                X("INSERT INTO cal_alarms (item_id,cal_id,icalString) VALUES ($1,'c',$2)", id, "BEGIN:VALARM\r\nACTION:DISPLAY\r\n" + lines.Single(l => l.StartsWith("TRIGGER")) + "\r\nEND:VALARM\r\n");
        }
        foreach (string edit in edits) X(edit);
    }

    private sealed record Result(Dictionary<string, FollowUpFlag?> Flags, Dictionary<string, int> Stars, string[] Tasks, string[] Codes);

    private Result Convert(string root)
    {
        ConversionConfig Config() => ConfigFromDiscovery.Build(MailProfileDiscovery.Discover(root), new() { ProfilePath = root });
        ConversionReport report = new ConversionRunner().Run(Config(), Directory.CreateDirectory(Path.Combine(_dir, Guid.NewGuid().ToString("N"))).FullName);
        string pst = Assert.Single(report.WrittenFiles());
        var stars = new Dictionary<string, int>();
        var tasks = new List<string>();
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            void Visit(PSTFolder folder)
            {
                for (int i = 0; i < folder.MessageCount; i++)
                {
                    PropertyContext pc = folder.GetMessage(i).PC;
                    string subject = folder.GetMessage(i).Subject;
                    if (pc.GetStringProperty(PropertyID.PidTagMessageClass) == "IPM.Task") tasks.Add(subject);
                    else stars[subject] = pc.GetInt32Property(PropertyID.PidTagFlagStatus) ?? 0;
                }
                foreach (PSTFolder child in folder.GetChildFolders()) Visit(child);
            }
            Visit(file.TopOfPersonalFolders);
        }
        finally { file.CloseFile(); }
        return new(PstMailReader.EnumerateMessages(pst).ToDictionary(m => m.Message.Subject!, m => m.Message.FollowUp), stars, [.. tasks],
            report.Issues.Select(i => $"{i.Code}/{i.Origin}").ToArray());
    }

    private static void SameFlag(FollowUpFlag? expected, FollowUpFlag? actual) => Assert.Equal(expected?.ToString(), actual?.ToString());

    public static TheoryData<string> Kinds() => [.. All.Keys];
    private static readonly Dictionary<string, FollowUpFlag> All = new()
    {
        ["dated"] = Dated,
        ["with a place in the list"] = Dated with { Order = $"{Ring.Ticks + 1234567}/5555550001" },
        ["no date"] = new(2, 6, "Follow up", null, null, null, null, null, null, null, true),
        ["colour"] = new(2, 3, "Follow up", null, null, null, null, null, null, null),
        ["title and lines"] = new(2, 6, "One; two, \\ three\r\nfour", "Another title", Day, Day, null, null, null, null, true),
        ["due only"] = new(2, 6, "Follow up", null, null, Day, null, null, null, null, true),
        ["snoozed"] = Dated with { Snoozed = Ring.AddHours(1) },
        ["reminder only"] = new(0, 0, null, null, null, null, Ring, null, null, null),
        ["finished"] = new(1, 0, "Follow up", null, Day, Day, null, null, LocalMidnight(2027, 3, 20), new(2027, 3, 26, 9, 19, 0, DateTimeKind.Utc), true),
        ["finished without a time"] = new(1, 0, "Follow up", null, Day, Day, null, null, LocalMidnight(2027, 3, 20), null, true),
    };
    private static DateTime LocalMidnight(int year, int month, int day) => TimeZoneInfo.ConvertTimeToUtc(new(year, month, day), TimeZoneInfo.Local);

    [Theory, MemberData(nameof(Kinds))]
    public void Flag_ComesBackFromTheCalendar(string kind)
    {
        string root = Exported(Mail("A", All[kind], "<a@example.com>"), Mail("B", null));
        ImportCalendar(root);
        Result result = Convert(root);
        SameFlag(All[kind], result.Flags["A"]);
        Assert.Null(result.Flags["B"]);
        Assert.Equal((All[kind].Status, 0), (result.Stars["A"], result.Stars["B"]));
        Assert.Empty(result.Tasks);
        Assert.DoesNotContain(result.Codes, c => !c.EndsWith("/Notice"));
    }

    [Theory, MemberData(nameof(Kinds))]
    public void Flag_ComesBackFromTheExportItself(string kind)
    {
        Result result = Convert(Exported(Mail("A", All[kind])));
        SameFlag(All[kind], result.Flags["A"]);
        Assert.Empty(result.Tasks);
        Assert.Empty(result.Codes);
    }

    /// <summary>The account in which the user keeps the mail now has one file per message, without the marks of an mbox file.</summary>
    /// <summary>The user opened the exported file itself as a calendar, so that Thunderbird keeps everything in it.</summary>
    private static void Register(string root, string own = "")
    {
        string file = Path.Combine(root, "Outlook follow-up.ics");
        if (own.Length > 0) File.WriteAllText(file, File.ReadAllText(file).Replace("END:VCALENDAR", own.Replace("\n", "\r\n") + "END:VCALENDAR"));
        Directory.CreateDirectory(Path.Combine(root, "calendar-data"));
        const string Key = "user_pref(\"calendar.registry.c1.";
        File.AppendAllText(Path.Combine(root, "prefs.js"), $"\n{Key}name\", \"Flags\");\n{Key}type\", \"ics\");\n{Key}uri\", \"{new Uri(file).AbsoluteUri}\");\n");
    }

    [Theory, MemberData(nameof(Kinds))]
    public void Flag_ComesBackFromTheFileAsACalendar(string kind)
    {
        string root = Exported(Mail("A", All[kind], "<a@example.com>"), Mail("B", null));
        Register(root);
        Result result = Convert(root);
        SameFlag(All[kind], result.Flags["A"]);
        Assert.Empty(result.Tasks);
        Assert.DoesNotContain(result.Codes, c => c.StartsWith("follow-up") || c.Contains("calendar"));
    }

    [Fact]
    public void WhatTheUserPutIntoTheFile_StaysAnItemOfItsOwn()
    {
        string root = Exported(Mail("A", Dated, "<a@example.com>"));
        Register(root, "BEGIN:VEVENT\nUID:own1\nSUMMARY:Dentist\nDTSTART:20270310T090000Z\nDTEND:20270310T100000Z\nEND:VEVENT\nBEGIN:VTODO\nUID:own2\nSUMMARY:Shopping\nEND:VTODO\n");
        Result result = Convert(root);
        SameFlag(Dated, result.Flags["A"]);
        Assert.Equal(["Shopping"], result.Tasks);
        Assert.Contains("Dentist", result.Stars.Keys);
        Assert.DoesNotContain(result.Codes, c => c.StartsWith("follow-up") || c.Contains("calendar"));
    }

    /// <summary>A file that nobody opened as a calendar gives only its flags. Anything else in it is counted.</summary>
    [Fact]
    public void AnEventInAFileThatIsNoCalendar_IsReported()
    {
        string root = Exported(Mail("A", Dated, "<a@example.com>"));
        string file = Path.Combine(root, "Outlook follow-up.ics");
        File.WriteAllText(file, File.ReadAllText(file).Replace("END:VCALENDAR", "BEGIN:VEVENT\r\nUID:own1\r\nSUMMARY:Dentist\r\nDTSTART:20270310T090000Z\r\nEND:VEVENT\r\nEND:VCALENDAR"));
        Result result = Convert(root);
        SameFlag(Dated, result.Flags["A"]);
        Assert.Contains(result.Codes, c => c.StartsWith("follow-up-file-unread"));
    }

    [Fact]
    public void Flag_ComesBack_WhenEveryMailHasAFileOfItsOwn()
    {
        MailMessage quoted = Mail("A", Dated);
        quoted.TextBody = "From here on\r\n>From there\r\nend";
        string root = Exported(quoted, Mail("B", null)), inbox = Inbox(root);
        ImportCalendar(root);
        string[] mails = System.Text.RegularExpressions.Regex.Split(File.ReadAllText(inbox), "(?m)^From .*\r?\n")[1..];
        Assert.Equal(2, mails.Length);
        File.Delete(inbox);
        foreach (string part in new[] { "cur", "tmp" }) Directory.CreateDirectory(Path.Combine(inbox, part));
        for (int i = 0; i < mails.Length; i++)
            File.WriteAllText(Path.Combine(inbox, "cur", $"{i}.eml"), System.Text.RegularExpressions.Regex.Replace(mails[i], "(?m)^>(>*From )", "$1"));
        Result result = Convert(root);
        SameFlag(Dated, result.Flags["A"]);
        Assert.Null(result.Flags["B"]);
        Assert.Empty(result.Tasks);
    }

    /// <summary>In a Thunderbird profile the file can be older than the calendar, or the user never wanted it.</summary>
    [Fact]
    public void FileInAProfileWithACalendar_IsNotUsed()
    {
        string root = Exported(Mail("A", Dated));
        ImportCalendar(root, "DELETE FROM cal_todos", "DELETE FROM cal_properties", "DELETE FROM cal_alarms");
        Result result = Convert(root);
        Assert.Null(result.Flags["A"]);
        Assert.Equal(2, result.Stars["A"]);
        Assert.Contains("follow-up-not-used/Notice", result.Codes);
    }

    [Fact]
    public void DamagedFile_IsReported()
    {
        string root = Exported(Mail("A", Dated)), file = Path.Combine(root, "Outlook follow-up.ics");
        File.WriteAllText(file, File.ReadAllText(file).Replace("20270328T073000Z", "soon"));
        Assert.Contains("follow-up-file-unread/Converter", Convert(root).Codes);
    }

    [Fact]
    public void AfterReadingSortingAndCompacting_FlagsStay()
    {
        string root = Exported(Mail("A", Dated), Mail("B", null));
        ImportCalendar(root);
        string text = File.ReadAllText(Inbox(root)).Replace("X-Mozilla-Keys: ", "X-Mozilla-Keys: $label1 ").Replace("From - ", "From - Mon ");
        int second = text.IndexOf("From - ", 5);
        File.WriteAllText(Inbox(root), text[second..] + "\r\n\r\n" + text[..second]);
        SameFlag(Dated, Convert(root).Flags["A"]);
    }

    /// <summary>After a move Thunderbird leaves the old copy in the file, marked as deleted, until it compacts.</summary>
    [Fact]
    public void MovedMail_KeepsItsFlag()
    {
        string root = Exported(Mail("A", Dated));
        ImportCalendar(root);
        string text = File.ReadAllText(Inbox(root));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(Inbox(root))!, "Moved"), text);
        File.WriteAllText(Inbox(root), text.Replace("X-Mozilla-Status: 0005", "X-Mozilla-Status: 000d"));
        var config = ConfigFromDiscovery.Build(MailProfileDiscovery.Discover(root), new() { ProfilePath = root });
        config.DropExpunged = true;
        ConversionReport report = new ConversionRunner().Run(config, Directory.CreateDirectory(Path.Combine(_dir, "moved")).FullName);
        SameFlag(Dated, Assert.Single(PstMailReader.EnumerateMessages(Assert.Single(report.WrittenFiles()))).Message.FollowUp);
    }

    [Fact]
    public void RemovedStar_Wins()
    {
        string root = Exported(Mail("A", Dated));
        ImportCalendar(root);
        File.WriteAllText(Inbox(root), File.ReadAllText(Inbox(root)).Replace("X-Mozilla-Status: 0005", "X-Mozilla-Status: 0001"));
        Result result = Convert(root);
        Assert.Null(result.Flags["A"]);
        Assert.Equal(0, result.Stars["A"]);
        Assert.Equal(["A"], result.Tasks);      // Thunderbird still has it
        Assert.Contains("follow-up-unmatched/Notice", result.Codes);
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("deleted")]
    [InlineData("twice")]
    public void MailThatCannotBeTold_LeavesTheTaskAsItIs(string change)
    {
        string root = Exported(Mail("A", Dated), Mail("B", null));
        ImportCalendar(root);
        string text = File.ReadAllText(Inbox(root));
        int second = text.IndexOf("From - ", 5);
        File.WriteAllText(Inbox(root), change switch { "changed" => text.Replace("Text of A", "Text on A"), "deleted" => text[second..], _ => text + text[..second] });
        ConversionReport report = new ConversionRunner().Run(ConfigFromDiscovery.Build(MailProfileDiscovery.Discover(root), new() { ProfilePath = root }), Directory.CreateDirectory(Path.Combine(_dir, "o")).FullName);
        Assert.Contains(report.Issues, i => i is { Code: "follow-up-unmatched", Origin: IssueOrigin.Notice });
        Assert.All(PstMailReader.EnumerateMessages(Assert.Single(report.WrittenFiles())), m => Assert.Null(m.Message.FollowUp));
        Assert.Equal(1, report.TasksConverted);
    }

    [Fact]
    public void TwoEqualMails_KeepEqualFlags_ButNotDifferentOnes()
    {
        string equal = Exported(Mail("A", Dated), Mail("A", Dated)), other = Exported(Mail("A", Dated), Mail("A", Dated with { Due = Day.AddDays(9) }));
        foreach (var (root, tasks) in new[] { (equal, 0), (other, 2) })
        {
            ImportCalendar(root);
            ConversionReport report = new ConversionRunner().Run(ConfigFromDiscovery.Build(MailProfileDiscovery.Discover(root), new() { ProfilePath = root }), Directory.CreateDirectory(Path.Combine(_dir, "o" + tasks)).FullName);
            var flags = PstMailReader.EnumerateMessages(Assert.Single(report.WrittenFiles())).Select(m => m.Message.FollowUp).ToList();
            Assert.All(flags, f => SameFlag(tasks == 0 ? Dated : null, f));
            Assert.Equal(tasks, report.TasksConverted);
        }
    }

    /// <summary>The user can leave a folder out. That is no fault of the file.</summary>
    [Fact]
    public void MailThatIsNotChosen_DoesNotStopTheConversion()
    {
        string dir = Directory.CreateDirectory(Path.Combine(_dir, "two")).FullName;
        PlannedMessage[] mails = [new() { TargetFolderPath = ["Inbox"], Message = Mail("A", null) }, new() { TargetFolderPath = ["Old"], Message = Mail("B", Dated) }];
        string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "S" }, mails, dir, new ConversionReport()));
        ExportReport export = new PstExportRunner().Run(pst, Path.Combine(dir, "x"), false);
        string root = export.StagedIn is { } staged ? Path.Combine(staged, "x") : export.OutputRoot;
        ConversionConfig config = ConfigFromDiscovery.Build(MailProfileDiscovery.Discover(root), new() { ProfilePath = root });
        config.Outputs[0].Sources.RemoveAll(s => s.Path.EndsWith("Old"));
        var report = new ConversionRunner().Run(config, Directory.CreateDirectory(Path.Combine(_dir, "o")).FullName);
        Assert.Equal(["follow-up-not-used/Notice"], report.Issues.Select(i => $"{i.Code}/{i.Origin}"));
    }

    /// <summary>The user can also choose the folder with the mail, below the one with the file.</summary>
    [Fact]
    public void FileAboveTheChosenFolder_IsUsed()
    {
        string root = Exported(Mail("A", Dated)), mail = Path.Combine(root, "Mail");
        ConversionConfig config = ConfigFromDiscovery.Build(MailProfileDiscovery.Discover(mail), new() { ProfilePath = mail });
        var report = new ConversionRunner().Run(config, Directory.CreateDirectory(Path.Combine(_dir, "o")).FullName);
        SameFlag(Dated, Assert.Single(PstMailReader.EnumerateMessages(Assert.Single(report.WrittenFiles()))).Message.FollowUp);
    }

    /// <summary>A task leaves a PST only when its mail is in the same one.</summary>
    [Fact]
    public void CalendarInTwoOutputs_LosesNoTask()
    {
        string root = Exported(Mail("A", Dated), Mail("B", null));
        ImportCalendar(root);
        ConversionConfig config = ConfigFromDiscovery.Build(MailProfileDiscovery.Discover(root), new() { ProfilePath = root });
        config.Outputs.Add(new OutputGroupConfig { Name = "Second", Calendars = config.Outputs[0].Calendars });
        var report = new ConversionRunner().Run(config, Directory.CreateDirectory(Path.Combine(_dir, "o")).FullName);
        Assert.Equal(1, report.TasksConverted);
    }

    /// <summary>A calendar that is not chosen says nothing about the mail.</summary>
    [Fact]
    public void CalendarThatIsNotChosen_IsNotUsed()
    {
        string root = Exported(Mail("A", Dated));
        ImportCalendar(root, "INSERT INTO cal_todos (cal_id,id,title,flags) VALUES ('d','own','Own',0)");
        ConversionConfig config = ConfigFromDiscovery.Build(MailProfileDiscovery.Discover(root), new() { ProfilePath = root });
        config.Outputs[0].Calendars.RemoveAll(c => c.CalId == "c");
        var report = new ConversionRunner().Run(config, Directory.CreateDirectory(Path.Combine(_dir, "o")).FullName);
        Assert.Null(PstMailReader.EnumerateMessages(Assert.Single(report.WrittenFiles())).Single(m => m.Message.Subject == "A").Message.FollowUp);
        Assert.Contains(report.Issues, i => i.Code == "follow-up-not-used");
    }

    [Theory]
    [InlineData(12)]
    [InlineData(-1)]
    public void UnusualColour_ComesBackAndHurtsNoOther(int colour)
    {
        Result result = Convert(Exported(Mail("A", Dated with { Colour = colour }), Mail("B", Dated)));
        SameFlag(Dated with { Colour = colour }, result.Flags["A"]);
        SameFlag(Dated, result.Flags["B"]);
    }

    /// <summary>Midnight on a computer in another time zone, and the time at which the user marked it.</summary>
    [Fact]
    public void FinishedDayOfAnotherTimeZone_StaysAsItWas()
    {
        FollowUpFlag flag = All["finished"] with { Completed = new(2027, 3, 20, 5, 0, 0, DateTimeKind.Utc) };
        SameFlag(flag, Edited(flag));
    }

    [Fact]
    public void ReminderAtTheEndOfTime_IsExported() => Assert.NotNull(Exported(Mail("A", Dated with { Reminder = new(9999, 12, 20, 0, 0, 0, DateTimeKind.Utc) })));

    /// <summary>The file is read again after it was written.</summary>
    [Fact]
    public void FileThatLostSomething_IsNoticed()
    {
        string file = Path.Combine(_dir, "a.ics");
        FollowUpTask task = new(All["title and lines"], "S", "a@example.com", new string('a', 64));
        FollowUpCalendar.Write(file, [task, task with { Flag = Dated }], Day);
        Assert.True(FollowUpReturn.Holds(file, [task, task with { Flag = Dated }]));
        Assert.False(FollowUpReturn.Holds(file, [task]));
        Assert.False(FollowUpReturn.Holds(file, [task, task with { Flag = Dated with { Text = "Other" } }]));
        Assert.False(FollowUpReturn.Holds(file, [task, task with { Flag = Dated with { Due = Day } }]));
        Assert.False(FollowUpReturn.Holds(file, [task, task with { Flag = Dated, MailHash = new string('b', 64) }]));
        string written = File.ReadAllText(file);
        Assert.Contains(" colour=6 ", written);
        // A digit of another script is no number, and then the task is none of ours.
        File.WriteAllText(file, written.Replace(" colour=6 ", " colour=\u0666 "));
        Assert.False(FollowUpReturn.Holds(file, [task, task with { Flag = Dated }]));
        File.WriteAllText(file, "BEGIN:VCALENDAR");
        Assert.False(FollowUpReturn.Holds(file, [task]));
    }

    /// <summary>Such a task is an ordinary one, and nothing of it is lost.</summary>
    [Theory]
    [InlineData("x")]
    [InlineData("\u0666")]
    public void TaskWithAMarkThatNobodyCanRead_StaysATask(string colour)
    {
        string root = Exported(Mail("A", Dated));
        ImportCalendar(root, $"UPDATE cal_properties SET value=replace(value,' colour=6 ',' colour={colour} ')");
        Result result = Convert(root);
        Assert.Single(result.Tasks);
        Assert.True(result.Flags.ContainsKey("A"));
    }

    /// <summary>The mail must arrive whatever stands in the calendar.</summary>
    [Theory]
    [InlineData("UPDATE cal_todos SET alarm_last_ack=9223372036854775807")]
    [InlineData("UPDATE cal_todos SET todo_due=9223372036854775807")]
    [InlineData("UPDATE cal_todos SET todo_due=253402300800000000")]
    [InlineData("UPDATE cal_todos SET todo_entry=-62135596800000000, todo_entry_tz='America/New_York'")]
    [InlineData("UPDATE cal_todos SET todo_due_tz='Nowhere/Land'")]
    [InlineData("UPDATE cal_alarms SET icalString=replace(icalString,'TRIGGER;VALUE=DATE-TIME:20270328T073000Z','TRIGGER:-P9999999D')")]
    public void StrangeDate_DoesNotStopTheConversion(string edit)
    {
        string root = Exported(Mail("A", Dated), Mail("B", null));
        ImportCalendar(root, edit);
        Result result = Convert(root);
        Assert.Equal(2, result.Stars.Count);
        Assert.Null(result.Flags["A"]);
        Assert.Contains("follow-up-unmatched/Notice", result.Codes);
    }

    // ---- what the user changed in Thunderbird ------------------------------------------------------------

    private FollowUpFlag? Edited(FollowUpFlag flag, params string[] edits)
    {
        string root = Exported(Mail("A", flag));
        ImportCalendar(root, edits);
        Result result = Convert(root);
        Assert.Empty(result.Tasks);
        return result.Flags["A"];
    }

    private static long Micros(DateTime utc) => new DateTimeOffset(utc).ToUnixTimeMilliseconds() * 1000;

    [Fact]
    public void TaskMovedInThunderbird_NewDateWins()
    {
        // Thunderbird stores a date that was chosen in its window as a time in the zone of the user.
        long midnight = Micros(new(2027, 4, 1, 22, 0, 0, DateTimeKind.Utc));     // 2 April in Copenhagen
        SameFlag(Dated with { Due = new(2027, 4, 2) }, Edited(Dated, $"UPDATE cal_todos SET todo_due={midnight}, todo_due_tz='Europe/Copenhagen'"));
        SameFlag(Dated with { Start = null }, Edited(Dated, "UPDATE cal_todos SET todo_entry=NULL, todo_entry_tz=NULL"));
    }

    [Fact]
    public void TimeOfDay_IsReported()
    {
        string root = Exported(Mail("A", Dated));
        ImportCalendar(root, $"UPDATE cal_todos SET todo_due={Micros(new(2027, 4, 2, 9, 0, 0, DateTimeKind.Utc))}, todo_due_tz='Europe/Copenhagen'");
        Result result = Convert(root);
        SameFlag(Dated with { Due = new(2027, 4, 2), DueAt = "20270402T090000Z Europe/Copenhagen" }, result.Flags["A"]);
        Assert.Contains("follow-up-time-omitted/Converter", result.Codes);
    }

    [Fact]
    public void TitleTextAndReminder_AreTheNewOnes()
    {
        SameFlag(Dated with { Title = "New" }, Edited(Dated, "UPDATE cal_todos SET title='New'"));
        SameFlag(Dated with { Text = "New" }, Edited(Dated, "UPDATE cal_properties SET value='New' WHERE key='DESCRIPTION'"));
        SameFlag(Dated with { Reminder = null }, Edited(Dated, "DELETE FROM cal_alarms"));
        SameFlag(Dated with { Snoozed = Ring.AddDays(1) }, Edited(Dated, "INSERT INTO cal_properties (item_id,cal_id,key,value) SELECT id,'c','X-MOZ-SNOOZE-TIME','20270329T073000Z' FROM cal_todos"));
    }

    /// <summary>A mail can have a reminder without a flag. Dismissed, nothing is left of it.</summary>
    [Fact]
    public void DismissedReminderWithoutAFlag_LeavesNothing()
    {
        var only = new FollowUpFlag(0, 0, null, null, null, null, Ring, null, null, null, false);
        string root = Exported(Mail("A", only));
        ImportCalendar(root, $"UPDATE cal_todos SET alarm_last_ack={Micros(Ring)}");
        Result result = Convert(root);
        Assert.Null(result.Flags["A"]);
        Assert.DoesNotContain(result.Codes, c => c.StartsWith("readback", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(-1, false)]     // noted before the reminder: it is for an earlier one
    public void DismissedReminder_IsOff(int minutes, bool off) =>
        SameFlag(off ? Dated with { Reminder = null } : Dated, Edited(Dated, $"UPDATE cal_todos SET alarm_last_ack={Micros(Ring.AddMinutes(minutes))}"));

    [Fact]
    public void TaskFinishedInThunderbird_IsAFinishedFlag()
    {
        DateTime done = new(2027, 3, 26, 9, 19, 0, DateTimeKind.Utc), local = TimeZoneInfo.ConvertTimeFromUtc(done, TimeZoneInfo.Local);
        FollowUpFlag? flag = Edited(Dated, $"UPDATE cal_todos SET ical_status='COMPLETED', todo_completed={Micros(done)}, todo_completed_tz='UTC'", "INSERT INTO cal_properties (item_id,cal_id,key,value) SELECT id,'c','PERCENT-COMPLETE','100' FROM cal_todos");
        SameFlag(Dated with { Status = 1, Colour = 0, Reminder = null, Completed = LocalMidnight(local.Year, local.Month, local.Day), CompletedAt = done }, flag);
    }

    [Fact]
    public void TaskOpenedAgain_IsAFlagAgain() =>
        SameFlag(All["finished"] with { Status = 2, Colour = 6, Completed = null, CompletedAt = null },
            Edited(All["finished"], "UPDATE cal_todos SET ical_status='NEEDS-ACTION', todo_completed=NULL, todo_completed_tz=NULL", "DELETE FROM cal_properties WHERE key='PERCENT-COMPLETE'"));

    [Theory]
    [InlineData("0000000000000000001/5")]
    [InlineData("9999999999999999999/5")]
    public void ImpossiblePlaceInTheList_IsLeftOut(string place) =>
        SameFlag(Dated, Edited(Dated, $"UPDATE cal_properties SET value=CAST(value AS TEXT)||' order={place}' WHERE key='X-CONTINUMAIL-FLAG'"));

    /// <summary>A PST has no dates before 1601.</summary>
    [Fact]
    public void ImpossibleDate_IsNoFlagAndIsReported()
    {
        string root = Exported(Mail("A", Dated));
        ImportCalendar(root, "UPDATE cal_todos SET todo_entry=-14831769600000000");
        Result result = Convert(root);
        Assert.Null(result.Flags["A"]);
        Assert.Contains(result.Codes, c => c.EndsWith("/Converter") || c.EndsWith("/Source"));
    }

    // Thunderbird 162 stores the text a second time, as HTML, when it was edited in the window of the task.
    private static string Html(string html) => "INSERT INTO cal_parameters (cal_id,item_id,key1,key2,value) SELECT cal_id,id,'DESCRIPTION','ALTREP','data:text/html," + Uri.EscapeDataString(html) + "' FROM cal_todos";

    [Theory]
    [InlineData("Call back more<br>second line")]
    [InlineData("a &lt;b&gt; &amp; <a class=\"moz-txt-link-freetext\" href=\"https://example.com/a\">https://example.com/a</a>")]
    [InlineData("<b class=\"moz-txt-star\"><span class=\"moz-txt-tag\">*</span>now<span class=\"moz-txt-tag\">*</span></b>")]
    public void TextEditedInTheTaskWindow_IsUsed(string html) =>
        SameFlag(Dated with { Text = "New" }, Edited(Dated, "UPDATE cal_properties SET value='New' WHERE key='DESCRIPTION'", Html(html)));

    [Theory]
    [InlineData("<b>Call back</b>")]
    [InlineData("<a href=\"https://example.com/a\">Call back</a>")]
    [InlineData("<a class=\"moz-txt-link-freetext\" href=\"https://example.com/other\">https://example.com/a</a>")]
    [InlineData("<ul><li>Call back</li></ul>")]
    public void FormattedText_StaysATask(string html)
    {
        string root = Exported(Mail("A", Dated));
        ImportCalendar(root, Html(html));
        Result result = Convert(root);
        Assert.Null(result.Flags["A"]);
        Assert.Single(result.Tasks);
        Assert.Contains("follow-up-unmatched/Notice", result.Codes);
    }

    [Theory]
    [InlineData("TRIGGER:PT1H", 0)]
    [InlineData("TRIGGER;RELATED=END:-PT1H", 4)]
    public void ReminderBesideADate_IsATime(string trigger, int days)
    {
        DateTime ring = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(Day.AddDays(days), DateTimeKind.Unspecified), TimeZoneInfo.Local).AddHours(days == 0 ? 1 : -1);
        SameFlag(Dated with { Reminder = ring }, Edited(Dated, $"UPDATE cal_alarms SET icalString=replace(icalString,'TRIGGER;VALUE=DATE-TIME:20270328T073000Z','{trigger}')"));
    }

    [Fact]
    public void TimeOfDayInUtc_IsReportedToo()
    {
        string root = Exported(Mail("A", Dated));
        ImportCalendar(root, $"UPDATE cal_todos SET todo_due={Micros(new(2027, 4, 2, 9, 0, 0, DateTimeKind.Utc))}, todo_due_tz='UTC'");
        Result result = Convert(root);
        SameFlag(Dated with { Due = new(2027, 4, 2), DueAt = "20270402T090000Z UTC" }, result.Flags["A"]);
        Assert.Contains("follow-up-time-omitted/Converter", result.Codes);
    }

    private static string Exact(string root, string name)
    {
        using var db = new SqliteConnection($"Data Source={Path.Combine(root, "calendar-data", "local.sqlite")}");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = $"SELECT todo_{name}, todo_{name}_tz FROM cal_todos";
        using var row = command.ExecuteReader();
        Assert.True(row.Read());
        return $"{row.GetInt64(0)} {row.GetString(1)}";
    }

    /// <summary>To Outlook, and again to Thunderbird and to Outlook. The lines are what Thunderbird imports.</summary>
    [Theory]
    [InlineData("due", 9, "Europe/Copenhagen", 2, "DUE:20270402T090000Z")]
    [InlineData("due", 23, "Europe/Copenhagen", 3, "DUE:20270402T230000Z")]         // the next day there
    [InlineData("due", 1, "America/New_York", 1, "DUE:20270402T010000Z")]
    [InlineData("due", 9, "UTC", 2, "DUE:20270402T090000Z")]
    [InlineData("due", 9, "floating", 2, "DUE:20270402T090000")]
    [InlineData("entry", 9, "Europe/Copenhagen", 2, "DTSTART:20270402T090000Z")]
    public void TimeOfDay_ComesBack(string name, int hour, string zone, int day, string line)
    {
        DateTime time = new(2027, 4, 2, hour, 0, 0, DateTimeKind.Utc), shown = new(2027, 4, day, 0, 0, 0, DateTimeKind.Utc);
        string root = Exported(Mail("A", Dated));
        ImportCalendar(root, $"UPDATE cal_todos SET todo_{name}={Micros(time)}, todo_{name}_tz='{zone}'");
        FollowUpFlag flag = Convert(root).Flags["A"]!;
        Assert.Equal(shown, name == "due" ? flag.Due : flag.Start);

        string again = Exported(Mail("A", flag));
        Assert.Contains(line, File.ReadAllLines(Path.Combine(again, "Outlook follow-up.ics")));
        ImportCalendar(again);
        Assert.Equal($"{Micros(time)} {(zone == "floating" ? zone : "UTC")}", Exact(again, name));
        Result last = Convert(again);
        SameFlag(flag, last.Flags["A"]);
        Assert.Empty(last.Tasks);

        // A day chosen later wins.
        FollowUpFlag other = flag with { Start = Day.AddDays(20), Due = Day.AddDays(21) };
        string moved = File.ReadAllText(Path.Combine(Exported(Mail("A", other)), "Outlook follow-up.ics"));
        Assert.Contains("DUE;VALUE=DATE:20270415", moved);
        Assert.Contains("DTSTART;VALUE=DATE:20270414", moved);
    }

    [Fact]
    public void TimeInAZoneThatOnlyTheTaskDescribes_StaysATask()
    {
        string root = Exported(Mail("A", Dated));
        ImportCalendar(root, $"UPDATE cal_todos SET todo_due={Micros(new(2027, 4, 2, 9, 0, 0, DateTimeKind.Utc))}, todo_due_tz='BEGIN:VTIMEZONE'||char(10)||'TZID:Own'||char(10)||'BEGIN:STANDARD'||char(10)||'DTSTART:16010101T000000'||char(10)||'TZOFFSETFROM:+0130'||char(10)||'TZOFFSETTO:+0130'||char(10)||'END:STANDARD'||char(10)||'END:VTIMEZONE'");
        Result result = Convert(root);
        Assert.Null(result.Flags["A"]);
        Assert.Single(result.Tasks);
        Assert.Contains("follow-up-unmatched/Notice", result.Codes);
    }

    /// <summary>Another program can store a time beside the day.</summary>
    [Fact]
    public void TimeOfDayFromThePst_IsKept()
    {
        FollowUpFlag flag = Dated with { Due = new(2027, 4, 2, 9, 0, 0, DateTimeKind.Utc) };
        SameFlag(flag, Edited(flag));
    }

    /// <summary>A flag has no place for these, so the task stays a task and nothing is lost.</summary>
    [Theory]
    [InlineData("INSERT INTO cal_properties (item_id,cal_id,key,value) SELECT id,'c','CATEGORIES','Work' FROM cal_todos")]
    [InlineData("INSERT INTO cal_properties (item_id,cal_id,key,value) SELECT id,'c','LOCATION','Room' FROM cal_todos")]
    [InlineData("INSERT INTO cal_recurrence (item_id,cal_id,icalString) SELECT id,'c','RRULE:FREQ=DAILY' FROM cal_todos")]
    [InlineData("INSERT INTO cal_alarms (item_id,cal_id,icalString) SELECT item_id,cal_id,icalString FROM cal_alarms")]
    [InlineData("INSERT INTO cal_attachments (item_id,cal_id,icalString) SELECT id,'c','ATTACH:https://example.com/a' FROM cal_todos")]
    [InlineData("INSERT INTO cal_properties (item_id,cal_id,key,value) SELECT id,'c','PERCENT-COMPLETE','40' FROM cal_todos")]
    [InlineData("UPDATE cal_todos SET ical_status='CANCELLED'")]
    [InlineData("UPDATE cal_alarms SET icalString=replace(icalString,'ACTION:DISPLAY','ACTION:EMAIL')")]
    [InlineData("UPDATE cal_alarms SET icalString=replace(icalString,'ACTION:DISPLAY','ACTION:AUDIO')")]
    [InlineData("UPDATE cal_alarms SET icalString=replace(icalString,'ACTION:DISPLAY','ACTION:DISPLAY'||char(13,10)||'REPEAT:3'||char(13,10)||'DURATION:PT5M')")]
    [InlineData("UPDATE cal_todos SET priority=1")]
    [InlineData("UPDATE cal_todos SET privacy='PRIVATE'")]
    [InlineData("UPDATE cal_properties SET value='https://example.com/' WHERE key='URL'")]
    public void TaskWithMoreThanAFlagHolds_StaysATask(string edit)
    {
        string root = Exported(Mail("A", Dated, "<a@example.com>"));
        ImportCalendar(root, edit);
        Result result = Convert(root);
        Assert.Null(result.Flags["A"]);
        Assert.Equal(2, result.Stars["A"]);
        Assert.Equal(["A"], result.Tasks);
        Assert.Contains("follow-up-unmatched/Notice", result.Codes);
    }

    [Fact]
    public void OtherTasks_StayTasksWithoutAWord()
    {
        string root = Exported(Mail("A", Dated));
        ImportCalendar(root, "INSERT INTO cal_todos (cal_id,id,title,flags) VALUES ('c','own','Own',0)");
        Result result = Convert(root);
        SameFlag(Dated, result.Flags["A"]);
        Assert.Equal(["Own"], result.Tasks);
        Assert.DoesNotContain("follow-up-unmatched/Notice", result.Codes);
    }
}
