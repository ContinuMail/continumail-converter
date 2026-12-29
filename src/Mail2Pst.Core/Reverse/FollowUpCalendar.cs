// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mail2Pst.Core.Calendar;

namespace Mail2Pst.Core.Reverse;

/// <param name="MessageId">As it stands in the mail, without the angle brackets. Null when a link could open another mail.</param>
/// <param name="MailHash">See <see cref="Reverse.MailHash"/>.</param>
internal sealed record FollowUpTask(FollowUpFlag Flag, string Subject, string? MessageId, string MailHash);

/// <summary>
/// The follow-up flags as tasks, in a file that the user can import into a calendar of its own in Thunderbird. The task
/// links to its mail in the way that Thunderbird does when it makes a task from a mail.
/// </summary>
internal static class FollowUpCalendar
{
    internal const string FileName = "Outlook follow-up.ics", Mark = "X-CONTINUMAIL-FLAG";

    internal static void Write(string path, IReadOnlyList<FollowUpTask> tasks, DateTime now)
    {
        using var file = new FileStream(path, FileMode.CreateNew);
        using var writer = new StreamWriter(file, new UTF8Encoding(false)) { NewLine = "\r\n" };
        var seen = new Dictionary<string, int>();
        void Line(string text) => writer.WriteLine(Fold(text));
        Line("BEGIN:VCALENDAR");
        Line("VERSION:2.0");
        Line("PRODID:-//ContinuMail//Outlook follow-up//EN");
        foreach (FollowUpTask task in tasks)
        {
            FollowUpFlag flag = task.Flag;
            int copy = seen[task.MailHash] = seen.GetValueOrDefault(task.MailHash) + 1;
            Line("BEGIN:VTODO");
            // The same mail gets the same ID in every export, so Thunderbird does not take it twice into one calendar.
            Line($"UID:{Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes($"{task.MailHash} {copy}")))[..40]}@continumail");
            Line("DTSTAMP:" + Time(now));
            Line("SUMMARY:" + Text(flag.Title ?? task.Subject));
            if (flag.Text is { Length: > 0 } text) Line("DESCRIPTION:" + Text(text));
            if (flag.Start is { } start) Line("DTSTART" + Date(start, flag.StartAt));
            if (flag.Due is { } due) Line("DUE" + Date(due, flag.DueAt));
            bool finished = flag.Status == FollowUpFlag.Finished;
            Line(finished ? "STATUS:COMPLETED" : "STATUS:NEEDS-ACTION");
            if (finished)
            {
                Line("PERCENT-COMPLETE:100");
                if ((flag.Completed ?? flag.CompletedAt) is { } done) Line("COMPLETED:" + Time(done));
            }
            if (task.MessageId is { } id) Line("URL:mid:" + id);
            Line($"{Mark}:1 status={flag.Status} colour={flag.Colour} mail={task.MailHash}" + (flag.CompletedAt is { } at ? " marked=" + Time(at) : "") + (finished && flag.Completed is { } day ? " done=" + Time(day) : "") + (flag.ToDo ? " todo=1" : "") + (flag.Order is { } order ? " order=" + order : "") +
                ((flag.Start?.TimeOfDay ?? default) != default || (flag.Due?.TimeOfDay ?? default) != default ? " times=1" : "") +
                (FollowUpTime.Text(flag) is null ? "" : $" at={(flag.StartAt is { } a ? FollowUpTime.Parts(a).Zone : "")},{(flag.DueAt is { } b ? FollowUpTime.Parts(b).Zone : "")}"));
            if (flag.Snoozed is { } later) Line("X-MOZ-SNOOZE-TIME:" + Time(later));
            if (flag.Reminder is { } ring)
            {
                Line("BEGIN:VALARM");
                Line("ACTION:DISPLAY");
                Line("DESCRIPTION:" + Text(flag.Title ?? task.Subject));
                Line("TRIGGER;VALUE=DATE-TIME:" + Time(ring));
                Line("END:VALARM");
            }
            Line("END:VTODO");
        }
        Line("END:VCALENDAR");
    }

    /// <summary>The tasks of the file, in the form in which Thunderbird stores them.</summary>
    /// <exception cref="FormatException">The file is not as it was written.</exception>
    internal static List<RawTodoGroup> Read(string path)
    {
        string[] lines = File.ReadAllText(path, new UTF8Encoding(false)).Replace("\r\n", "\n").Replace("\n ", "").Split('\n');
        if (lines[0] != "BEGIN:VCALENDAR" || !lines.Contains("END:VCALENDAR")) throw new FormatException();
        var tasks = new List<RawTodoGroup>();
        RawTodo? task = null;
        StringBuilder? alarm = null;
        foreach (string line in lines)
        {
            if (line == "BEGIN:VTODO") { task = new(); continue; }
            if (line == "BEGIN:VEVENT") tasks.Add(new());     // it is not from here, and is no flag
            if (task is null) continue;
            if (line == "END:VTODO")
            {
                tasks.Add(new() { Master = task });
                task = null;
                continue;
            }
            if (line == "BEGIN:VALARM") alarm = new();
            if (alarm is not null)
            {
                alarm.Append(line).Append("\r\n");
                if (line.StartsWith("TRIGGER", StringComparison.Ordinal) && TimeOf(line[(line.IndexOf(':') + 1)..]) is null) throw new FormatException();
                if (line == "END:VALARM") { task.Alarms.Add(new(alarm.ToString())); alarm = null; }
                continue;
            }
            int colon = line.IndexOf(':');
            if (colon < 0) throw new FormatException();
            string name = line[..colon].Split(';')[0], value = line[(colon + 1)..];
            switch (name)
            {
                case "UID": task.Id = value; break;
                case "SUMMARY": task.Title = Plain(value); break;
                case "STATUS": task.IcalStatus = value; break;
                case "DTSTART": (task.TodoEntry, task.TodoEntryTz) = Micros(value); break;
                case "DUE": (task.TodoDue, task.TodoDueTz) = Micros(value); break;
                case "COMPLETED": (task.TodoCompleted, task.TodoCompletedTz) = Micros(value); break;
                default: task.Properties.Add(new(name, Encoding.UTF8.GetBytes(Plain(value)), null, null)); break;
            }
        }
        if (task is not null) throw new FormatException();
        return tasks;

        static (long, string) Micros(string value)
        {
            bool day = value.Length == 8;
            DateTime time = TimeOf(day ? value + "T000000Z" : value.TrimEnd('Z') + "Z") ?? throw new FormatException();
            return (new DateTimeOffset(time).ToUnixTimeMilliseconds() * 1000, value.EndsWith('Z') ? "UTC" : "floating");
        }

        static string Plain(string value)
        {
            var text = new StringBuilder();
            for (int i = 0; i < value.Length; i++)
                text.Append(value[i] != '\\' || ++i >= value.Length ? value[Math.Min(i, value.Length - 1)] : value[i] is 'n' or 'N' ? '\n' : value[i]);
            return text.ToString();
        }
    }

    /// <summary>Whether a title is the subject of the mail, as far as the file can hold it.</summary>
    internal static bool Same(string? title, string? subject)
    {
        return Plain(title) == Plain(subject);
        static string Plain(string? value) => string.Concat((value ?? "").Where(c => !char.IsControl(c)));
    }

    internal static DateTime? TimeOf(string value) =>
        DateTime.TryParseExact(value, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time) ? time : null;

    private static string Time(DateTime utc) => utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    // Outlook keeps these as days. Another program may have written a time, and a task from Thunderbird can have had one.
    private static string Date(DateTime value, string? at) =>
        at is not null ? ":" + FollowUpTime.Parts(at).Time : value.TimeOfDay == TimeSpan.Zero ? ";VALUE=DATE:" + value.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : ":" + Time(value);

    /// <summary>Outlook has \v for a line break within a paragraph (Shift+Enter).</summary>
    internal static string Text(string value)
    {
        value = value.Replace('\v', '\n');
        string text = value.Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,").Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\\n");
        return string.Concat(text.Where(c => c == '\t' || !char.IsControl(c)));
    }

    // At most 75 bytes in a line, and never a break within a character (RFC 5545, 3.1).
    internal static string Fold(string line)
    {
        if (Encoding.UTF8.GetByteCount(line) <= 75) return line;
        var result = new StringBuilder();
        int used = 0;
        foreach (Rune rune in line.EnumerateRunes())
        {
            if (used + rune.Utf8SequenceLength > 75) { result.Append("\r\n "); used = 1; }
            result.Append(rune.ToString());
            used += rune.Utf8SequenceLength;
        }
        return result.ToString();
    }
}
