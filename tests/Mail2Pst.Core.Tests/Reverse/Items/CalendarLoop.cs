// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Reverse.Items;
using Mail2Pst.Core.Writing;
using NodaTime;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse.Items;

/// <summary>One component of an iCalendar text, read with nothing of the product.</summary>
internal sealed class Ics(string kind)
{
    public string Kind { get; } = kind;
    public List<string> Lines { get; } = [];
    public List<Ics> Parts { get; } = [];

    public static Ics Read(string text)
    {
        var root = new Ics("");
        var open = new Stack<Ics>([root]);
        foreach (string line in text.Replace("\r\n ", "").Replace("\r\n\t", "").Replace("\n ", "").Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0))
            if (line.StartsWith("BEGIN:")) { var part = new Ics(line[6..]); open.Peek().Parts.Add(part); open.Push(part); }
            else if (line.StartsWith("END:")) { if (open.Pop().Kind != line[4..]) throw new FormatException(line); }
            else open.Peek().Lines.Add(line);
        if (open.Count != 1) throw new FormatException("open");
        return root;
    }

    public static string NameOf(string line) => line[..line.IndexOfAny([':', ';'])];
    // The value begins after the first colon outside of quotes.
    public static int Colon(string line) { bool quoted = false; for (int i = 0; i < line.Length; i++) if (line[i] == '"') quoted = !quoted; else if (line[i] == ':' && !quoted) return i; return -1; }
    public static string ValueOf(string line) => line[(Colon(line) + 1)..];
    public static List<(string Key, string Value)> Parameters(string line)
    {
        var all = new List<(string, string)>();
        string head = line[..Colon(line)];
        var part = new StringBuilder(); bool quoted = false;
        foreach (char c in head + ";") if (c == ';' && !quoted) { all.Add(part.ToString().Split('=', 2) is [var k, var v] ? (k, v) : ("", "")); part.Clear(); } else { if (c == '"') quoted = !quoted; else part.Append(c); }
        return all.Skip(1).ToList();
    }
    public string? First(string name) => Lines.Where(l => NameOf(l) == name).Select(ValueOf).FirstOrDefault();
    public static string Plain(string value) => System.Text.RegularExpressions.Regex.Replace(value, @"\\(.)", m => m.Groups[1].Value is "n" or "N" ? "\n" : m.Groups[1].Value);

    /// <summary>All that it says, in one order. The order of lines and of parameters means nothing.</summary>
    public string Canon() => string.Join("\n", Lines.Where(l => NameOf(l) != "DTSTAMP").Select(l => NameOf(l) + string.Concat(Parameters(l).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $";{p.Key}={p.Value}")) + ":" + ValueOf(l)).Order(StringComparer.Ordinal)
        .Concat(Parts.Select(p => p.Kind + "{" + p.Canon() + "}").Order(StringComparer.Ordinal)));
}

/// <summary>Takes events the whole way: as Thunderbird stores them, into a PST, and out as a calendar file.</summary>
internal static class CalendarLoop
{
    internal sealed record Result(string Text, List<(string Text, string Code)> Issues, CalendarExport Count, List<(string Code, int Items)> Numbers)
    {
        internal Ics Calendar => Ics.Read(Text).Parts[0];
        internal List<Ics> Events => Calendar.Parts.Where(p => p.Kind is "VEVENT" or "VTODO").ToList();
        internal IEnumerable<string> Codes => Issues.Select(i => i.Code);
    }

    private static readonly DateTime Now = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);

    internal static Result Run(string source, Action<AppointmentRecord>? before = null, Action<PSTFile, PSTFolder>? edit = null, IReadOnlySet<string>? user = null, Action<string>? inspect = null, Action<TaskRecord>? beforeTask = null, IReadOnlySet<int>? rows = null, IReadOnlyList<int>? twice = null)
    {
        CalendarEventMapper.UtcNow = Now;
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string[] where = ["Calendars", "Home"];
            var events = new List<PlannedAppointment>(); var tasks = new List<PlannedTask>();
            var resolver = new CalendarAttachmentResolver(null);
            var store = new RawCalendarRead();
            foreach (var group in Rows(source, "VEVENT"))
            {
                store.EventGroups.Add(new() { Master = group.Find(e => e.RecurrenceId is null) });
                store.EventGroups[^1].Overrides.AddRange(group.Where(e => e.RecurrenceId is not null));
            }
            foreach (var group in Todos(source))
            {
                store.TodoGroups.Add(new() { Master = group.Find(e => e.RecurrenceId is null) });
                store.TodoGroups[^1].Overrides.AddRange(group.Where(e => e.RecurrenceId is not null));
            }
            SafeTimes.Restore(store);
            foreach (RawEventGroup row in store.EventGroups)
            {
                AppointmentRecord first = CalendarEventMapper.Map(row, out _, user)!;
                foreach (AppointmentRecord a in first.Others.Prepend(first))
                {
                    ConversionRunner.ApplyCalendarAttachments(a, a.SourceAttachments, resolver, (string _) => { });
                    before?.Invoke(a);
                    NullInItems.TakeOut(a);
                    events.Add(new() { Appointment = a, TargetFolderPath = where });
                }
            }
            foreach (RawTodoGroup row in store.TodoGroups)
            {
                TaskRecord first = CalendarTaskMapper.Map(row, out _)!;
                foreach (TaskRecord t in first.Others.Prepend(first))
                {
                    ConversionRunner.ApplyCalendarAttachments(t, t.SourceAttachments, resolver, (string _) => { });
                    beforeTask?.Invoke(t);
                    NullInItems.TakeOut(t);
                    tasks.Add(new() { Task = t, TargetFolderPath = where });
                }
                // The same task once more, as Outlook copies one when a date of it is done.
                foreach (int index in twice ?? [])
                {
                    TaskRecord again = CalendarTaskMapper.Map(row, out _)!, copy = again.Others.Prepend(again).ElementAt(index);
                    ConversionRunner.ApplyCalendarAttachments(copy, copy.SourceAttachments, resolver, (string _) => { });
                    NullInItems.TakeOut(copy);
                    tasks.Add(new() { Task = copy, TargetFolderPath = where });
                }
            }
            List<string[]> eventFolders = events.Count > 0 ? [where] : [], taskFolders = events.Count == 0 ? [where] : [];
            var report = new ConversionReport();
            new PstWriter().WritePlan(new PstOutputPlan { Name = "Out", MaxSizeBytes = long.MaxValue }, [], [], [], tasks, taskFolders, events, eventFolders, dir, report);
            if (report.AppointmentsConverted != events.Count || report.TasksConverted != tasks.Count) throw new InvalidOperationException("The import left something out.");
            string pst = Path.Combine(dir, "Out.pst");
            if (edit is not null)
            {
                var open = new PSTFile(pst);
                try
                {
                    open.BeginSavingChanges();
                    edit(open, open.TopOfPersonalFolders.FindChildFolder("Calendars").FindChildFolder("Home"));
                    open.EndSavingChanges();
                }
                finally { open.CloseFile(); }
            }
            inspect?.Invoke(pst);
            return Export(pst, where, user, rows);
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>What the import takes from a file: the times, the rules and the reminders of each item, with the exact ones put back.</summary>
    internal static List<string> Taken(string file)
    {
        string path = Path.Combine(Directory.CreateTempSubdirectory().FullName, "a.ics");
        try
        {
            File.WriteAllText(path, file.StartsWith("BEGIN:VCALENDAR") ? file : "BEGIN:VCALENDAR\r\nVERSION:2.0\r\n" + file.Replace("\r", "").Replace("\n", "\r\n") + "END:VCALENDAR\r\n", new UTF8Encoding(false));
            RawCalendarRead read = new IcsCalendarReader().Read(path).Calendars.Single();
            string Said(params object?[] all) => string.Join(" ", all.Select(a => a is List<RawSideText> list ? string.Join("", list.Select(l => l.IcalString)) : a?.ToString()?.Replace("\n", "").Replace("\r", "")));
            return [.. read.EventGroups.SelectMany(g => g.Overrides.Prepend(g.Master)).OfType<RawEvent>().Select(e => Said(e.Title, e.EventStart, e.EventStartTz, e.EventEnd, e.EventEndTz, e.RecurrenceId, e.RecurrenceIdTz, e.Recurrence, e.Alarms, string.Join(" ", e.Properties.Select(p => p.Key).Where(k => k.StartsWith("X-")).Order()))).Order(),
                .. read.TodoGroups.SelectMany(g => g.Overrides.Prepend(g.Master)).OfType<RawTodo>().Select(e => Said(e.Title, e.TodoEntry, e.TodoEntryTz, e.TodoDue, e.TodoDueTz, e.RecurrenceId, e.RecurrenceIdTz, e.Recurrence, e.Alarms, string.Join(" ", e.Properties.Select(p => p.Key).Where(k => k.StartsWith("X-")).Order()))).Order()];
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    internal static Result Export(string pst, string[] where, IReadOnlySet<string>? user = null, IReadOnlySet<int>? rows = null)
    {
        string path = Path.ChangeExtension(pst, ".ics");
        var issues = new List<(string, string)>(); var numbers = new List<(string, int)>();
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            PSTFolder folder = where.Aggregate(file.TopOfPersonalFolders, (f, name) => f.FindChildFolder(name));
            CalendarExport count = CalendarItems.Export(file, folder, path, (text, code, _, items) => { issues.Add((text, code)); numbers.Add((code, items)); }, new(() => DirectoryAddresses.Of(pst, default)), user, Now, rows: rows);
            Assert.True(CalendarReadback.Holds(file, folder, rows, path, count.Said, default), "the check of the file\n" + string.Join("\n", issues) + (Environment.GetEnvironmentVariable("CM_SHOW") == "1" && File.Exists(path) ? "\n" + File.ReadAllText(path) : ""));
            return new(File.Exists(path) ? File.ReadAllText(path, new UTF8Encoding(false, true)) : "", issues, count, numbers);
        }
        finally { file.CloseFile(); }
    }

    // As calStorageCalendar of Thunderbird stores them.
    private static List<List<RawEvent>> Rows(string source, string kind)
    {
        var rows = new List<RawEvent>();
        foreach (Ics e in Ics.Read(source).Parts.Where(p => p.Kind == kind))
        {
            var row = new RawEvent { CalId = "cal", Id = Ics.Plain(e.First("UID")!), Flags = 0 };
            foreach (string line in e.Lines)
            {
                string name = Ics.NameOf(line), value = Ics.ValueOf(line);
                var parameters = Ics.Parameters(line);
                switch (name)
                {
                    case "UID": continue;
                    case "DTSTART": (row.EventStart, row.EventStartTz) = Time(line); if (value.Length == 8) row.Flags |= 8; continue;
                    case "DTEND": (row.EventEnd, row.EventEndTz) = Time(line); continue;
                    case "RECURRENCE-ID": (row.RecurrenceId, row.RecurrenceIdTz) = Time(line); continue;
                    case "RRULE" or "RDATE" or "EXDATE": row.Recurrence.Add(new(line + "\r\n")); continue;
                    case "ATTENDEE" or "ORGANIZER": row.Attendees.Add(new(line + "\r\n")); continue;
                    case "ATTACH": row.Attachments.Add(new(line + "\r\n")); continue;
                    case "RELATED-TO": row.Relations.Add(new(line + "\r\n")); continue;
                    case "CREATED": row.TimeCreated = Time(line).Item1; continue;
                    case "LAST-MODIFIED": row.LastModified = Time(line).Item1; continue;
                    case "X-MOZ-LASTACK": row.AlarmLastAck = Time(line).Item1; continue;
                    case "SUMMARY": row.Title = Ics.Plain(value); break;
                    case "PRIORITY": row.Priority = int.Parse(value, CultureInfo.InvariantCulture); break;
                    case "CLASS": row.Privacy = value; break;
                    case "STATUS": row.IcalStatus = value; break;
                    default: row.Properties.Add(new(name, Encoding.UTF8.GetBytes(name is "DESCRIPTION" or "LOCATION" or "COMMENT" or "CONTACT" ? Ics.Plain(value) : value), null, null)); break;
                }
                foreach (var (key, said) in parameters) row.Parameters.Add(new(name, key, said.Replace("^'", "\"").Replace("^n", "\n").Replace("^^", "^"), null, null));
            }
            foreach (Ics alarm in e.Parts) row.Alarms.Add(new("BEGIN:VALARM\r\n" + string.Concat(alarm.Lines.Select(l => l + "\r\n")) + "END:VALARM\r\n"));
            rows.Add(row);
        }
        return rows.GroupBy(r => r.Id).Select(g => g.ToList()).ToList();
    }

    private static List<List<RawTodo>> Todos(string source)
    {
        var rows = new List<RawTodo>();
        foreach (Ics e in Ics.Read(source).Parts.Where(p => p.Kind == "VTODO"))
        {
            var row = new RawTodo { CalId = "cal", Id = Ics.Plain(e.First("UID")!), Flags = 0 };
            foreach (string line in e.Lines)
            {
                string name = Ics.NameOf(line), value = Ics.ValueOf(line);
                var parameters = Ics.Parameters(line);
                switch (name)
                {
                    case "UID": continue;
                    case "DTSTART": (row.TodoEntry, row.TodoEntryTz) = Time(line); if (value.Length == 8) row.Flags |= 8; continue;
                    case "DUE": (row.TodoDue, row.TodoDueTz) = Time(line); if (value.Length == 8) row.Flags |= 8; continue;
                    case "COMPLETED": (row.TodoCompleted, row.TodoCompletedTz) = Time(line); continue;
                    case "PERCENT-COMPLETE": row.TodoComplete = int.Parse(value, CultureInfo.InvariantCulture); break;
                    case "RECURRENCE-ID": (row.RecurrenceId, row.RecurrenceIdTz) = Time(line); continue;
                    case "RRULE" or "RDATE" or "EXDATE": row.Recurrence.Add(new(line + "\r\n")); continue;
                    case "ATTENDEE" or "ORGANIZER": row.Attendees.Add(new(line + "\r\n")); continue;
                    case "ATTACH": row.Attachments.Add(new(line + "\r\n")); continue;
                    case "RELATED-TO": row.Relations.Add(new(line + "\r\n")); continue;
                    case "CREATED": row.TimeCreated = Time(line).Item1; continue;
                    case "LAST-MODIFIED": row.LastModified = Time(line).Item1; continue;
                    case "X-MOZ-LASTACK": row.AlarmLastAck = Time(line).Item1; continue;
                    case "SUMMARY": row.Title = Ics.Plain(value); break;
                    case "PRIORITY": row.Priority = int.Parse(value, CultureInfo.InvariantCulture); break;
                    case "CLASS": row.Privacy = value; break;
                    case "STATUS": row.IcalStatus = value; break;
                    default: row.Properties.Add(new(name, Encoding.UTF8.GetBytes(name is "DESCRIPTION" or "LOCATION" or "COMMENT" or "CONTACT" ? Ics.Plain(value) : value), null, null)); break;
                }
                foreach (var (key, said) in parameters) row.Parameters.Add(new(name, key, said.Replace("^'", "\"").Replace("^n", "\n").Replace("^^", "^"), null, null));
            }
            foreach (Ics alarm in e.Parts) row.Alarms.Add(new("BEGIN:VALARM\r\n" + string.Concat(alarm.Lines.Select(l => l + "\r\n")) + "END:VALARM\r\n"));
            rows.Add(row);
        }
        return rows.GroupBy(r => r.Id).Select(g => g.ToList()).ToList();
    }

    private static (long, string) Time(string line)
    {
        string value = Ics.ValueOf(line), zone = Ics.Parameters(line).Find(p => p.Key == "TZID").Value ?? (value.EndsWith('Z') ? "UTC" : "floating");
        zone = zone.Trim('"');
        DateTime clock = DateTime.ParseExact(value.TrimEnd('Z'), value.Length == 8 ? "yyyyMMdd" : "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
        if (zone is "UTC" or "floating") return ((clock.Ticks - DateTime.UnixEpoch.Ticks) / 10, zone);
        // Thunderbird stores the second of two equal hours, and an hour that does not exist an hour early (Thunderbird 162 and ESR 153).
        NodaTime.TimeZones.ZoneLocalMapping map = DateTimeZoneProviders.Tzdb[zone].MapLocal(LocalDateTime.FromDateTime(clock));
        DateTime utc = map.Count > 0 ? map.Last().ToDateTimeUtc() : clock - map.LateInterval.WallOffset.ToTimeSpan();
        return ((utc.Ticks - DateTime.UnixEpoch.Ticks) / 10, zone);
    }
}
