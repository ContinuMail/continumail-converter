// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// What Thunderbird knows about an event or a task, and Outlook has no place for: its ID, the names of its time zones, and
/// which items were one event before. The export makes the same event of it again. Outlook never shows this.
/// </summary>
internal sealed record ItemMark
{
    internal const string PropertyName = "ContinuMailItem", Key = "S:" + PropertyName;

    public string Uid { get; init; } = "";
    /// <summary>The time zones as the source names them. Many names are one zone in Windows.</summary>
    public string? Zone { get; init; }
    public string? EndZone { get; init; }
    /// <summary>The zone of the computer, which stands for a time without a zone.</summary>
    public string? Here { get; init; }
    /// <summary>When the user last answered a reminder.</summary>
    public DateTime? Answered { get; init; }
    /// <summary>The date of the series that this item stands for: a day, a clock time, or a time in UTC.</summary>
    public string? Date { get; init; }
    /// <summary>The number of this item among all those of the event, from 1. Zero when they cannot become one again.</summary>
    public int Part { get; init; }
    public int Parts { get; init; }
    /// <summary>When the whole event begins, if these items are parts of one.</summary>
    public string? Start { get; init; }
    /// <summary>A start and an end without a zone that the clock of this computer skips. The item has the hour after it.</summary>
    public string? SkippedStart { get; init; }
    public string? SkippedEnd { get; init; }
    /// <summary>When a whole task is due.</summary>
    public string? Due { get; init; }
    /// <summary>When this item itself begins and is due, in UTC. The fields of a task have the clock of the computer, which can show a time twice.</summary>
    public string? At { get; init; }
    public string? AtDue { get; init; }
    public IReadOnlyList<string> Rules { get; init; } = [];
    /// <summary>Keys of the source that the name of a field does not tell exactly, each as "name of the field=key".</summary>
    public IReadOnlyList<string> Keys { get; init; } = [];
    /// <summary>The reminder that Outlook got, as the source writes it, and the lines of the people.</summary>
    public string? Alarm { get; init; }
    public IReadOnlyList<string> People { get; init; } = [];
    /// <summary>Lines that say no more than Outlook does without them, such as PRIORITY:5.</summary>
    public IReadOnlyList<string> Said { get; init; } = [];
    /// <summary>Values that are not of the import, although it often writes some there: they came from the line of kept values.</summary>
    public IReadOnlyList<string> Kept { get; init; } = [];
    /// <summary>The times that the source did not say and the import filled in, as lines. Those of a changed date begin with its day.</summary>
    public IReadOnlyList<string> Filled { get; init; } = [];
    internal static IEnumerable<string> FilledIn(DateTime? made, DateTime? changed, DateTime? madeNow, DateTime? changedNow, string day = "")
    {
        if (made is null && madeNow is { } first) yield return $"{day}CREATED:{Reverse.Items.CalendarText.Utc(first)}";
        if (changed is null && changedNow is { } last) yield return $"{day}LAST-MODIFIED:{Reverse.Items.CalendarText.Utc(last)}";
    }
    /// <summary>The reminder that Outlook got: whether it is on, its minutes, and when the next one comes.</summary>
    public string? Reminder { get; init; }
    /// <summary>The state of a task in Outlook. As long as it is this one, the lines in <see cref="Said"/> are right.</summary>
    public string? State { get; init; }
    /// <summary>What Thunderbird knows about a changed date of the series, by its day. One that is missing is as the series.</summary>
    public IReadOnlyDictionary<string, ItemMark> Dates { get; init; } = new Dictionary<string, ItemMark>();
    /// <summary>The series itself, when every one of its dates was changed and no item shows it. One of the dates keeps it.</summary>
    public ItemMark? Series { get; init; }
    internal static string DayOf(DateTime date) => date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
    /// <summary>Whether it stands for the whole item, and the other parts only for dates of it.</summary>
    internal bool Leads => Series is not null || Start is not null || Due is not null || Rules.Count > 0;
    /// <summary>Of all that the item shows. Another one means that somebody changed the item.</summary>
    public string? Sum { get; init; }
    /// <summary>Of a repeated task that stands for the dates with one clock time of the reminder (<see cref="Calendar.CalendarTaskMapper"/>): by how many days the days of its
    /// pattern are apart from the days in the zone of the task.</summary>
    public int? Days { get; init; }
    /// <summary>For such a task whose dates are not all as many days apart from their days in the zone: of two dates of the rule on one day of the computer it has the later one,
    /// also when the earlier one is nowhere. Without this it has the one that is as many days apart as its first date.</summary>
    public bool Later { get; init; }
    /// <summary>For such a task: of all that it shows but its current date, which Outlook moves on when a date is ticked off.</summary>
    public string? Rest { get; init; }
    /// <summary>For such a task: of all that it shows but its current date and its state. The copy that Outlook keeps of a finished date has the same.</summary>
    public string? Bulk { get; init; }
    /// <summary>For such a task: of its user-defined fields, which are in neither of the two.</summary>
    public string? Fields { get; init; }
    /// <summary>Of a task whose rule goes on after its patterns end: the day from which the patterns say nothing. An export that is made later works that day out anew.</summary>
    public string? Reach { get; init; }

    /// <summary>A series that no item shows, with these lines.</summary>
    internal ItemMark Unseen(IEnumerable<string> lines, IEnumerable<string> rules, string? start, string? due) => new() { Uid = Uid, Zone = Zone, EndZone = EndZone, Here = Here, Start = start, Due = due, Rules = rules.ToList(), Said = lines.ToList() };

    internal static ItemMark? Of(object item) => item switch { AppointmentRecord a => a.Mark, TaskRecord t => t.Mark, _ => null };

    /// <summary>The time of a changed date as the source has it.</summary>
    internal static string? TimeOf(long? micros, string? zone, bool day) => PrTime.FromMicros(micros)?.UtcDateTime is not { } time ? null
        : TimeZoneResolver.Resolve(zone).IsFloating ? time.ToString(day ? "yyyyMMdd" : "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture) : time.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    /// <summary>What the PST must hold. To be called when nothing of the item changes any more.</summary>
    internal static List<string> Seal(object item)
    {
        if (Of(item) is not { } mark) return ItemReadback.Expected(item);
        mark = mark with { Reminder = item is AppointmentRecord e ? $"{(e.ReminderSet && !e.ReminderDone ? 1 : 0)} {(e.ReminderSet ? e.ReminderMinutesBefore : -1)} {(e.ReminderSet || e.ReminderSignalUtc is not null ? Reverse.Items.CalendarText.Utc(e.ReminderSignalUtc ?? e.StartUtc.AddMinutes(-e.ReminderMinutesBefore)) : "-")}" : ReminderOf(((TaskRecord)item).ReminderSet && ((TaskRecord)item).ReminderTime is not null, ((TaskRecord)item).ReminderTime?.UtcDateTime), Sum = null };
        if (item is TaskRecord t) mark = mark with { State = StateOf((int)t.Status, t.PercentComplete / 100.0, t.CompletedDate is { } day ? CalendarEventMapper.LocalToUtc(day.DateTime.Date, TimeZoneInfo.Local) : null) };
        List<string> lines = ItemReadback.Expected(item).FindAll(l => !l.StartsWith(Key + "=", StringComparison.Ordinal));
        mark = mark with { Sum = SumOf(lines), Rest = mark.Days is null ? null : RestOf(lines), Bulk = mark.Days is null ? null : BulkOf(lines), Fields = mark.Days is null ? null : FieldsOf(lines, out _) };
        if (item is AppointmentRecord a) a.Mark = mark; else ((TaskRecord)item).Mark = mark;
        lines.Add($"{Key}={mark}");
        lines.Sort(StringComparer.Ordinal);
        return lines;
    }

    internal static string ReminderOf(bool on, DateTime? at) => $"{(on ? 1 : 0)} {(at is { } time ? time.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture) : "-")}";
    internal static string StateOf(int state, double done, DateTime? finished) => string.Create(CultureInfo.InvariantCulture, $"{state} {done:0.######} {(finished is { } day ? day.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture) : "-")}");

    internal static string? SkippedOf(long? micros, string? zone, bool day) =>
        !day && PrTime.FromMicros(micros)?.UtcDateTime is { } time && TimeZoneResolver.Resolve(zone).IsFloating && TimeZoneInfo.Local.IsInvalidTime(DateTime.SpecifyKind(time, DateTimeKind.Unspecified)) ? TimeOf(micros, zone, false) : null;

    // Outlook changes these by itself: the next reminder, the last change, and whether the item was opened.
    private static readonly string[] Volatile = ["C8502=", "C8503=", "C8560=", "3008=", "0E07=", Key + "="];

    // What Outlook 16 changes or adds when a date of a repeated task is ticked off: the current date with its reminder,
    // and values that say nothing to a user, such as the version of Outlook and the place in a list.
    // Each with the value that Outlook sets by itself. A line with another value is something that a user did, and stays in the sum. Without a value: any.
    private static readonly Dictionary<string, string?> Ticked = new()
    {
        ["T8104"] = null, ["T8105"] = null, ["C8516"] = null, ["C8517"] = null, ["C8502"] = null, ["C8560"] = null, ["3008"] = null, ["0063"] = "0", ["0C17"] = "0", ["0E2B"] = "0",
        ["11000e07-b51b-40d6-af21-caa85edab1d0:0015"] = "0", ["C8530"] = "", ["C8552"] = null, ["C8554"] = null, ["C85A0"] = null, ["C85A1"] = null, ["S:InTransitMessageCorrelator"] = null,
        ["T8107"] = "0", ["T8110"] = "0", ["T8111"] = "0", ["T8112"] = null, ["T8123"] = null, ["T812B"] = "",
    };
    private static readonly string[] Pattern = ["repeat=", "repeat ends=", "repeat starts=", "left out ", "moved to ", "pattern of "];
    // What else differs in the copy that it keeps of the finished date: the state, and that it reminds no more.
    private static readonly Dictionary<string, string?> Finished = new()
    {
        ["0002"] = null, ["0023"] = "0", ["0029"] = "0", ["0E01"] = "0", ["0E17"] = null, ["1080"] = null, ["3007"] = null, ["3016"] = "1", ["3FF1"] = null, ["6E01"] = "0", ["C8501"] = "0", ["C8503"] = null,
        ["C850E"] = "0", ["C8510"] = "0", ["T8101"] = null, ["T8102"] = null, ["T8103"] = "0", ["T8109"] = null, ["T810F"] = null, ["T8113"] = "1", ["T811C"] = null, ["T811E"] = "1", ["T811F"] = "",
        ["T8121"] = "", ["T8124"] = "0", ["T8127"] = "", ["T812A"] = "0", ["T812C"] = "0",
    };
    private static bool Skips(Dictionary<string, string?> list, string line) => line.IndexOf('=') is > 0 and var at && list.TryGetValue(line[..at], out string? own) && (own is null || line.AsSpan(at + 1).SequenceEqual(own));

    // The user-defined fields are in a sum of their own. A click of a person leaves them as they are, with the times of the first date. MarkComplete() of the
    // object model empties them in the task and in the later copies. Of a pattern for every day
    // that ends on a day Outlook also counts the number of dates down, which says nothing there.
    private static List<string> WithoutFields(IEnumerable<string> lines, out bool empty) => WithoutFields(lines, out empty, out _);
    private static readonly string[] Times = ["Start time", "Start time zone", "Due time", "Due time zone", "Repeat rule"];
    private static List<string> WithoutFields(IEnumerable<string> lines, out bool empty, out string sum)
    {
        List<string> all = lines.Select(l => l.StartsWith("repeat ends=on ", StringComparison.Ordinal) && l.IndexOf(" with ", StringComparison.Ordinal) is > 0 and var at ? l[..at] : l).ToList();
        string[] fields = all.Find(l => l.StartsWith("fields=", StringComparison.Ordinal))?[7..].Split('\0').Select(n => $"S:{n}=").ToArray() ?? [];
        bool none = true;
        var its = new List<string>();
        all.RemoveAll(l => Array.Find(fields, f => l.StartsWith(f, StringComparison.Ordinal)) is { } field && (none &= l.Length == field.Length) | true && Took(l));
        bool Took(string line) { its.Add(line); return true; }
        // Only the fields with the times can be made again from the mark. Another field that is empty is a value that is gone.
        empty = none && fields.All(f => Times.Any(t => f == $"S:{UserFieldWriter.NameOf(t, [])}="));
        sum = SumOf(its);
        return all;
    }

    /// <summary>The sum of the user-defined fields of the item.</summary>
    /// <param name="empty">The fields with the times are empty and it has no others, as after MarkComplete() of the object model.</param>
    internal static string FieldsOf(IEnumerable<string> lines, out bool empty) { WithoutFields(lines, out empty, out string sum); return sum; }

    /// <summary>Whether the fields are as the import wrote them, or emptied.</summary>
    internal bool HasFieldsOf(IEnumerable<string> lines) => FieldsOf(lines, out bool empty) == Fields || empty;

    /// <summary>All but the current date. The days between start and due, and the clock time of the reminder on this computer, stay as they are when Outlook goes to the next date.</summary>
    internal static string RestOf(IEnumerable<string> lines)
    {
        List<string> all = WithoutFields(lines, out _);
        DateTime? At(string key) => all.FirstOrDefault(l => l.StartsWith(key, StringComparison.Ordinal)) is { } line
            && DateTime.TryParseExact(line[key.Length..], ["yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime time) ? time : null;
        DateTime? start = At("T8104="), due = At("T8105="), rings = At("C8502="), signal = At("C8560=");
        string clock = rings is { } r && (start ?? due) is { } day ? (TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(r, DateTimeKind.Utc), TimeZoneInfo.Local) - day.Date).ToString() : "";
        return SumOf(all.Where(l => !Skips(Ticked, l)).Append($"days={(due - start)?.Days}").Append($"rings={clock}").Append($"again={signal - rings}"));
    }

    /// <param name="pattern">Without it the sum leaves the pattern out: the copy of a date of a large pattern has none.</param>
    internal static string BulkOf(IEnumerable<string> lines, bool pattern = true)
    {
        List<string> all = WithoutFields(lines, out _);
        if (!pattern) all.RemoveAll(l => Pattern.Any(p => l.StartsWith(p, StringComparison.Ordinal)));
        DateTime? Day(string key) => all.FirstOrDefault(l => l.StartsWith(key, StringComparison.Ordinal)) is { } line && DateTime.TryParse(line[key.Length..], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime time) ? time.Date : null;
        return SumOf(all.Where(l => !Skips(Ticked, l) && !Skips(Finished, l)).Append($"days={(Day("T8105=") - Day("T8104="))?.Days}"));
    }

    /// <summary>
    /// The lines with the title that the item had before it was changed in Outlook 16, which was seen to leave the old title as the topic of the item, in the task and in
    /// every finished copy of a date. When the sums of the mark fit these, nothing but the title is another. Null when the two are the same.
    /// </summary>
    internal static List<string>? WithFirstTitle(IEnumerable<string> lines)
    {
        List<string> all = [.. lines];
        int title = all.FindIndex(l => l.StartsWith("0037=", StringComparison.Ordinal));
        if (title < 0 || all.Find(l => l.StartsWith("0070=", StringComparison.Ordinal)) is not { } topic || all[title][5..] == topic[5..] || topic.Length - 5 >= PSTFileFormat.DataBlock.MaximumDataLength / 2 - 1) return null;
        all[title] = "0037=" + topic[5..];
        return all;
    }

    /// <param name="lines">As <see cref="ItemReadback"/> gives them.</param>
    internal static string SumOf(IEnumerable<string> lines) => Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(
        string.Join('\n', lines.Where(l => !Volatile.Any(v => l.StartsWith(v, StringComparison.Ordinal))).Order(StringComparer.Ordinal)))), 0, 16);

    public override string ToString()
    {
        var text = new StringBuilder("1");
        void Add(string key, string? value) { if (value is not null) text.Append('\n').Append(key).Append('=').Append(value.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\0", "\\0")); }
        Add("uid", Uid); Add("zone", Zone); Add("end-zone", EndZone); Add("here", Here);
        Add("answered", Answered?.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture));
        Add("date", Date); Add("start", Start); Add("skipped-start", SkippedStart); Add("skipped-end", SkippedEnd); Add("due", Due); Add("at", At); Add("at-due", AtDue);
        if (Parts > 0) Add("part", $"{Part}/{Parts}");
        foreach (string rule in Rules) Add("rule", rule);
        foreach (string key in Keys) Add("key", key);
        foreach (string person in People) Add("person", person);
        foreach (string line in Said) Add("said", line);
        foreach (string name in Kept) Add("kept", name);
        foreach (string line in Filled) Add("filled", line);
        Add("alarm", Alarm);
        foreach (var (day, date) in Dates.OrderBy(d => d.Key, StringComparer.Ordinal)) Add("on", day + date);
        Add("series", Series?.ToString());
        Add("reminder", Reminder); Add("state", State); Add("sum", Sum);
        Add("days", Days?.ToString(CultureInfo.InvariantCulture)); Add("later", Later ? "1" : null); Add("rest", Rest); Add("bulk", Bulk); Add("fields", Fields); Add("reach", Reach);
        return text.ToString();
    }

    /// <summary>Null for a text that the import did not write.</summary>
    internal static ItemMark? Read(string? text)
    {
        if (text?.Split('\n') is not ["1", .. var lines]) return null;
        var mark = new ItemMark(); var rules = new List<string>(); var keys = new List<string>(); var people = new List<string>(); var said = new List<string>(); var kept = new List<string>(); var filled = new List<string>(); var dates = new Dictionary<string, ItemMark>();
        foreach (string line in lines)
        {
            if (line.IndexOf('=') is not (> 0 and var at)) return null;
            string value = Plain(line[(at + 1)..]);
            switch (line[..at])
            {
                case "uid": mark = mark with { Uid = value }; break;
                case "zone": mark = mark with { Zone = value }; break;
                case "end-zone": mark = mark with { EndZone = value }; break;
                case "here": mark = mark with { Here = value }; break;
                case "answered": mark = mark with { Answered = Reverse.FollowUpCalendar.TimeOf(value) }; break;
                case "date": mark = mark with { Date = value }; break;
                case "start": mark = mark with { Start = value }; break;
                case "skipped-start": mark = mark with { SkippedStart = value }; break;
                case "skipped-end": mark = mark with { SkippedEnd = value }; break;
                case "due": mark = mark with { Due = value }; break;
                case "at": mark = mark with { At = value }; break;
                case "at-due": mark = mark with { AtDue = value }; break;
                case "part": if (value.Split('/') is not [var a, var b] || !int.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out int part) || !int.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out int parts)) return null; mark = mark with { Part = part, Parts = parts }; break;
                case "rule": rules.Add(value); break;
                case "key": keys.Add(value); break;
                case "person": people.Add(value); break;
                case "said": said.Add(value); break;
                case "kept": kept.Add(value); break;
                case "filled": filled.Add(value); break;
                case "on": if (value.Length < 9 || Read(value[8..]) is not { } date || !dates.TryAdd(value[..8], date)) return null; break;
                case "series": if (Read(value) is not { } series) return null; mark = mark with { Series = series }; break;
                case "alarm": mark = mark with { Alarm = value }; break;
                case "reminder": mark = mark with { Reminder = value }; break;
                case "state": mark = mark with { State = value }; break;
                case "sum": mark = mark with { Sum = value }; break;
                case "days": if (!int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int days)) return null; mark = mark with { Days = days }; break;
                case "rest": mark = mark with { Rest = value }; break;
                case "bulk": mark = mark with { Bulk = value }; break;
                case "fields": mark = mark with { Fields = value }; break;
                case "reach": mark = mark with { Reach = value }; break;
                case "later": if (value != "1") return null; mark = mark with { Later = true }; break;
            }
        }
        return mark with { Rules = rules, Keys = keys, People = people, Said = said, Kept = kept, Filled = filled, Dates = dates };

        static string Plain(string value)
        {
            var plain = new StringBuilder();
            for (int i = 0; i < value.Length; i++) plain.Append(value[i] != '\\' || i + 1 == value.Length ? value[i] : value[++i] switch { 'n' => '\n', 'r' => '\r', '0' => '\0', var c => c });
            return plain.ToString();
        }
    }
}
