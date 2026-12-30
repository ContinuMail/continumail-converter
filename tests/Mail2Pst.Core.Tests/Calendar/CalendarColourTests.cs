// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Reporting;
using Microsoft.Data.Sqlite;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Calendar;

/// <summary>Outlook gives a calendar a colour of its own. The one of Thunderbird stays with the folder.</summary>
public class CalendarColourTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(_dir, true); }

    private ConversionReport Convert(string prefs, params (string Id, string Folder)[] calendars)
    {
        string store = Path.Combine(_dir, "local.sqlite");
        using (var db = new SqliteConnection($"Data Source={store}"))
        {
            db.Open();
            using var make = db.CreateCommand();
            make.CommandText = """
                CREATE TABLE cal_events (cal_id TEXT,id TEXT,time_created INTEGER,last_modified INTEGER,title TEXT,priority INTEGER,privacy TEXT,ical_status TEXT,flags INTEGER,event_start INTEGER,event_end INTEGER,event_stamp INTEGER,event_start_tz TEXT,event_end_tz TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,alarm_last_ack INTEGER,offline_journal INTEGER);
                CREATE TABLE cal_todos (cal_id TEXT,id TEXT,time_created INTEGER,last_modified INTEGER,title TEXT,priority INTEGER,privacy TEXT,ical_status TEXT,flags INTEGER,todo_entry INTEGER,todo_due INTEGER,todo_completed INTEGER,todo_complete INTEGER,todo_entry_tz TEXT,todo_due_tz TEXT,todo_completed_tz TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,alarm_last_ack INTEGER,todo_stamp INTEGER,offline_journal INTEGER);
                CREATE TABLE cal_recurrence (item_id TEXT,cal_id TEXT,icalString TEXT);
                CREATE TABLE cal_attendees (item_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,cal_id TEXT,icalString TEXT);
                CREATE TABLE cal_alarms (cal_id TEXT,item_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,icalString TEXT);
                CREATE TABLE cal_attachments (item_id TEXT,cal_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,icalString TEXT);
                CREATE TABLE cal_relations (cal_id TEXT,item_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,icalString TEXT);
                CREATE TABLE cal_properties (item_id TEXT,key TEXT,value BLOB,recurrence_id INTEGER,recurrence_id_tz TEXT,cal_id TEXT);
                CREATE TABLE cal_parameters (cal_id TEXT,item_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,key1 TEXT,key2 TEXT,value TEXT);
                """;
            make.ExecuteNonQuery();
        }
        File.WriteAllText(Path.Combine(_dir, "prefs.js"), prefs);
        return new ConversionRunner().Run(new ConversionConfig
        {
            ProfilePath = _dir,
            Outputs =
            [
                new() { Name = "Out", Sources = [], Calendars = calendars.Select(c => new CalendarSourceConfig { StorePath = store, CalId = c.Id, IncludeAppointments = true, AppointmentFolderPath = ["Calendars", c.Folder], IncludeTasks = true, TaskFolderPath = ["Tasks", c.Folder] }).ToList() },
            ],
        }, _dir);
    }

    private static List<string> Colours(string pst)
    {
        var file = new PSTFile(pst);
        try
        {
            ushort? id = PropertyNameToIDMap.ResolveStringNamedProperty(file, 2, "ContinuMailCalendarColor");
            return file.TopOfPersonalFolders.GetChildFolders().Where(f => f.DisplayName is "Calendars" or "Tasks").SelectMany(f => f.GetChildFolders().Prepend(f), (above, f) => $"{above.DisplayName}/{f.DisplayName}={(id is null ? null : f.PC.GetStringProperty((PropertyID)id))}").Order(StringComparer.Ordinal).ToList();
        }
        finally { file.CloseFile(); }
    }

    [Fact]
    public void The_colour_is_kept_with_the_folder_and_reported()
    {
        const string prefs = "user_pref(\"calendar.registry.a.name\", \"Work\");\nuser_pref(\"calendar.registry.a.color\", \"#1a5fb4\");\nuser_pref(\"calendar.registry.b.name\", \"Home\");\nuser_pref(\"calendar.registry.c.type\", \"storage\");\nuser_pref(\"calendar.registry.c.color\", \"#123456\");\n";
        ConversionReport report = Convert(prefs, ("a", "Work"), ("b", "Home"), ("c", "Work\u001F2"));
        Assert.DoesNotContain(report.Issues, i => i.Code == "readback-mismatch");
        Assert.Equal(["Calendars/Calendars=", "Calendars/Home=", "Calendars/Work=#123456", "Calendars/Work=#1a5fb4", "Tasks/Home=", "Tasks/Tasks=", "Tasks/Work=#123456", "Tasks/Work=#1a5fb4"], Colours(Assert.Single(report.OutputFiles)));
        FidelityIssue issue = Assert.Single(report.Issues);
        Assert.Equal(("calendar-color-kept", IssueOrigin.Notice, 2), (issue.Code, issue.Origin, issue.Count));
    }

    [Fact]
    public void Without_a_colour_nothing_is_said()
    {
        ConversionReport report = Convert("user_pref(\"calendar.registry.a.name\", \"Work\");\n", ("a", "Work"));
        Assert.Equal(["Calendars/Calendars=", "Calendars/Work=", "Tasks/Tasks=", "Tasks/Work="], Colours(Assert.Single(report.OutputFiles)));
        Assert.Empty(report.Issues);
    }
}
