// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;

namespace Mail2Pst.Core.Writing;

internal static partial class ItemInventory
{
    // ---- Tasks ----

    public static List<string> Missing(RawTodoGroup group, IReadOnlyList<TaskRecord> items, IReadOnlySet<string> said, Action? notCompared = null) => Checked(() => Look(group, items, said, notCompared));

    private static List<string> Look(RawTodoGroup group, IReadOnlyList<TaskRecord> items, IReadOnlySet<string> said, Action? notCompared)
    {
        var missing = new List<string>(group.Left);
        if (group.Master is not { RecurrenceId: null } master)
        {
            // Changed dates without their series.
            var left = items.ToList();
            foreach (RawTodo o in group.Overrides.Concat(group.Master is { } odd ? new[] { odd } : Array.Empty<RawTodo>()))
            {
                List<string>? best = null; TaskRecord? own = null;
                foreach (TaskRecord a in left) if (Todo(ItemInventory.See(a, a.UserFields), o, o, false, said) is { } found && (best is null || found.Count < best.Count)) (best, own) = (found, a);
                if (own is not null) left.Remove(own);
                missing.AddRange(best ?? new() { "a changed date" });
                if (own is not null && PutOffIsGone(o, [own])) missing.Add("X-MOZ-SNOOZE-TIME");
                foreach (string rule in Texts(o.Recurrence)) if (own?.UserFields.Any(f => f.Value.Contains(rule.Trim(), StringComparison.Ordinal)) != true) missing.Add(Read(rule).Name0);
            }
            return missing.Distinct().ToList();
        }
        var seen = new Dictionary<TaskRecord, Item?>();
        Item? See(TaskRecord t)
        {
            if (!seen.TryGetValue(t, out Item? item)) seen[t] = item = ItemInventory.See(t, t.UserFields);
            return item is null ? null : new Item(item);
        }
        var whole = new HashSet<TaskRecord>(); var known = new HashSet<long>();
        foreach (RawTodo o in group.Overrides.Where(o => o.RecurrenceId is not null))
        {
            if (!known.Add(o.RecurrenceId!.Value) || Excluded(master.Recurrence, o.RecurrenceId.Value, o.RecurrenceIdTz)) continue;
            List<string>? best = null;
            foreach (TaskRecord t in items.Where(t => t.Recurrence is null && t.Subject == (o.Title ?? "") && !whole.Contains(t)))
            {
                List<string> found = Todo(See(t), o, master, false, said);
                Best(ref best, found);
                if (found.Count == 0) { whole.Add(t); break; }
            }
            missing.AddRange(best ?? new() { "a changed date" });
        }
        if (!master.Properties.Exists(p => p.Key.Equals("X-MOZ-FAKED-MASTER", NoCase)) && !(whole.Count > 0 && items.All(whole.Contains)))
        {
            List<string>? best = null;
            foreach (TaskRecord t in items.Where(t => !whole.Contains(t)).OrderBy(t => t.Recurrence is null).Take(20))
                if (best is not { Count: 0 }) Best(ref best, Todo(See(t), master, master, master.Recurrence.Count > 0, said));
            missing.AddRange(best ?? new());
            bool single = said.Contains("task-completed-recurrence") || said.Contains("task-recurrence-anchor-missing");       // only the field has the rule
            foreach (Line line in Texts(master.Recurrence).Select(Read))
            {
                bool plain = !single && line.Name is "RRULE" or "RDATE" or "EXDATE" && line.Parameters.All(p => p.Key is "TZID" or "VALUE") && !(line.Name == "RDATE" && line.Value.Contains('/'));
                if (!plain && !items.Any(t => See(t)?.Has(line.Whole) == true)) missing.Add(line.Name0);
            }
            if (PutOffIsGone(master, items)) missing.Add("X-MOZ-SNOOZE-TIME");
        }
        if ((master.Recurrence.Count > 0 || items.Count > 1) && !master.Properties.Exists(p => p.Key.Equals("X-MOZ-FAKED-MASTER", NoCase))) missing.AddRange(Dates(group, items, whole, said, notCompared));
        return missing.Distinct().ToList();
    }

    /// <summary>A time that a reminder was put off to is in no item. One without a date, from before the reminder of a single item, says nothing.</summary>
    private static bool PutOffIsGone(RawTodo row, IReadOnlyList<TaskRecord> items) => Snoozes(row.Properties, row.AlarmLastAck).Any(s => (s.At is not null || row.Recurrence.Count > 0 || items.Any(i => i.ReminderTime is not { } at || at.UtcDateTime < s.To))
        && !items.Any(i => i.ReminderSnoozedTo?.UtcDateTime == s.To || i.UserFields.Any(f => f.Value.Contains($"{s.To:yyyyMMdd'T'HHmmss'Z'}", StringComparison.Ordinal))));

    private static List<string> Todo(Item? i, RawTodo t, RawTodo parent, bool repeats, IReadOnlySet<string> said)
    {
        if (i is null) return new();
        Shared(i, Row.Of(t), false, said);
        DateTime? start = Moment(t.TodoEntry, t.TodoEntryTz), due = Moment(t.TodoDue, t.TodoDueTz);
        foreach (var (time, tz, key, what) in new[] { (start, t.TodoEntryTz, "T8104", "DTSTART"), (due, t.TodoDueTz, "T8105", "DUE") })
        {
            if (time is not { } utc) { i.Need(i[key] is null, what); continue; }
            DateTime clock = Clock(utc, TimeZoneInfo.Local);
            i.Need(repeats ? i[key] is not null : i.Time(key) == clock.Date, what);
            if (((t.Flags ?? 0) & 8) == 0 && !(clock.TimeOfDay == default && Floats(tz)) && !repeats) i.Need(i.Mentions(clock.Second == 0 ? $"{clock:yyyy-MM-dd HH:mm}" : $"{clock:yyyy-MM-dd HH:mm:ss}"), what);
            if (((t.Flags ?? 0) & 8) == 0 && !(clock.TimeOfDay == default && Floats(tz)) && (NoZone(tz) || ZoneOf(tz)?.HasSameRules(TimeZoneInfo.Local) != true))
                i.Need(i.In(what == "DUE" ? "Due time zone" : "Start time zone", Floats(tz) ? "floating" : tz!.Trim()), "the zone of " + what);
            if (((t.Flags ?? 0) & 8) == 0 && clock.Second != 0 && repeats) i.Need(i.Mentions($"{clock:mm:ss}"), what);
        }
        if (t.TodoCompleted is { } done)
        {
            DateTime clock = Clock(DateTime.UnixEpoch.AddTicks(done * 10), TimeZoneInfo.Local);
            i.Need(i.Time("T810F") == clock.Date && (clock.TimeOfDay == default || i.Has(clock.Second == 0 ? $"{clock:yyyy-MM-dd HH:mm}" : $"{clock:yyyy-MM-dd HH:mm:ss}")), "COMPLETED");
            i.Need(i["T811C"] == "1", "COMPLETED");
        }
        string[] percents = t.Properties.Where(p => p.Key.Equals("PERCENT-COMPLETE", NoCase) && p.Value is { Length: > 0 }).Select(p => Encoding.UTF8.GetString(p.Value!).Trim()).Concat(t.TodoComplete is { } n ? new[] { $"{n}" } : Array.Empty<string>()).ToArray();
        foreach (string percent in percents)
            i.Need((double.TryParse(percent, NumberStyles.Float, CultureInfo.InvariantCulture, out double p) && i["T8102"] == (p / 100.0).ToString(CultureInfo.InvariantCulture)) || i.Has(percent), "PERCENT-COMPLETE");
        if (percents.Length > 0 && double.TryParse(percents[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out double part) && part is > 0 and < 100) i.Need(i["T8101"] != "0", "PERCENT-COMPLETE");   // MS-OXOTASK 2.2.2.2.2
        foreach (RawProperty p in t.Properties.Where(p => p.Key.Equals("COMPLETED", NoCase) && p.Value is { Length: > 0 } && t.TodoCompleted is null)) i.Need(i.Has(Encoding.UTF8.GetString(p.Value!)), "COMPLETED");
        // Each date of a repeated task has its own moment.
        Reminders(i, Row.Of(t), 0, start ?? due, due ?? start, repeats, true, (lead, fire) => repeats ? i["C8502"] is not null : Same(i.Time("C8502"), fire),
            start is null ? t.TodoDueTz : t.TodoEntryTz, due is null ? t.TodoEntryTz : t.TodoDueTz);
        foreach (Line l in Texts(t.Attendees).Select(Read)) i.Need(i.Has(l.Whole), l.Name0);
        return i.Missing;
    }
}
