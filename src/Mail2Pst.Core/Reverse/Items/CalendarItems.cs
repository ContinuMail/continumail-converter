// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse.Items;

/// <param name="Events">Series count as one, and so do the items that were one event before the import.</param>
/// <param name="Omitted">Items of the folder that are not in the file.</param>
internal sealed record CalendarExport(int Events, int Tasks, int Omitted)
{
    /// <summary>In <see cref="Said"/>: the row is not in the file.</summary>
    internal const string Left = "left";
    /// <summary>The codes that were reported, by the row of the item. The check of the file needs them.</summary>
    internal IReadOnlyDictionary<int, IReadOnlySet<string>> Said { get; init; } = new Dictionary<int, IReadOnlySet<string>>();
}

/// <summary>The appointments and tasks of one Outlook folder as one calendar file for Thunderbird.</summary>
internal static partial class CalendarItems
{
    /// <summary>One item of the folder, as far as it has to be known before the first one is written.</summary>
    private sealed record Entry(int Index, uint Node, ItemMark? Mark, bool Same, string? Uid, bool IsDate, bool IsTask, ItemReader.Tick Tick = ItemReader.Tick.None);

    /// <summary>
    /// Writes the file, which must not be there yet. Nothing is written when the folder has no item that can be told.
    /// </summary>
    /// <param name="report">Gets a text for people, a code, the origin and the number of items. There is one call for each kind of loss.</param>
    /// <param name="rows">The items of a mixed folder that are appointments or tasks. Null for all.</param>
    /// <param name="user">The addresses of the user, if they are known.</param>
    /// <param name="directory">The internet addresses for the names of an Exchange server.</param>
    internal static CalendarExport Export(PSTFile file, PSTFolder folder, string path, Action<string, string, IssueOrigin, int> report, Lazy<DirectoryAddresses> directory,
        IReadOnlySet<string>? user = null, DateTime? now = null, CancellationToken token = default, IReadOnlySet<int>? rows = null)
    {
        var context = new ItemContext(file, folder, new ItemNames(file), new ItemZones(), directory, user ?? new HashSet<string>(), now ?? DateTime.UtcNow, token);
        var events = new AppointmentItemReader(context);
        var todos = new TaskItemReader(context);
        string store = PstMailReader.StoreOf(file) ?? "";
        var losses = new ItemLosses();
        int omitted = 0, written = 0, tasks = 0;
        var said = new Dictionary<int, IReadOnlySet<string>>(); var unsure = new HashSet<int>(); var hours = new Dictionary<int, ItemMark>();

        List<Entry> entries = Entries();
        Dictionary<string, List<Entry>> groups = Groups(entries), ticked = Ticked(entries, groups);
        // A date without its series keeps the ID of the series. Beside the series it would replace one of its dates.
        HashSet<string> series = entries.Where(e => e.Uid is not null && !e.IsDate).Select(e => e.Uid!).ToHashSet(StringComparer.Ordinal), taken = [];
        string part = path + ".part";
        try
        {
            using (var items = new FileStream(part, FileMode.CreateNew, FileAccess.ReadWrite))
            {
                using (StreamWriter to = CalendarItemWriter.To(items))
                    foreach (Entry entry in entries)
                    {
                        token.ThrowIfCancellationRequested();
                        if (entry.Mark is { } mark && groups.TryGetValue(mark.Uid, out List<Entry>? group) && group.Contains(entry))
                        {
                            if (group[0] != entry) continue;
                            if (Joined(group) is { } whole) { Put(to, whole, group); continue; }
                            groups.Remove(mark.Uid);
                        }
                        if (entry.Mark is { } own && ticked.TryGetValue(own.Uid, out List<Entry>? parts) && parts.Contains(entry))
                        {
                            if (parts[0] != entry) continue;
                            if (Advanced(parts) is { } whole) { Put(to, whole, parts); continue; }
                            ticked.Remove(own.Uid);
                        }
                        // A copy whose task is not whole is a task of its own, as it is without the import.
                        bool alone = entry.Mark is not null && entry.Tick == ItemReader.Tick.Done && ItemReader.MarkOf(Open(entry.Index)).Mark is null;
                        Entry one = alone ? entry with { Mark = null, Uid = null, Tick = ItemReader.Tick.None } : entry;
                        if (Single(one) is not { } item) continue;
                        // A date of a task with a time that is not whole, or of one of several such tasks with other times: the day is all that is certain.
                        if ((alone || unsure.Contains(entry.Index)) && item.StartText is null && item.EndText is null && !item.Losses.All.Any(l => l.Code == "calendar-task-time-omitted")) item.Losses.Count("calendar-task-time-omitted");
                        Put(to, item, [entry]);
                    }
                if (written + tasks > 0)
                {
                    items.Position = 0;
                    using var target = new FileStream(path, FileMode.CreateNew);
                    CalendarItemWriter.File(target, folder.DisplayName ?? "", context.Zones.Lines(), items);
                }
            }
        }
        finally { File.Delete(part); }
        foreach (var (code, words, count) in losses.All) report(ItemIssues.Say(code, words, count), code, ItemIssues.OriginOf(code), count);
        return new(written, tasks, omitted) { Said = said };

        List<Entry> Entries()
        {
            var all = new List<Entry>();
            for (int i = 0, count = folder.ItemCount; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (rows?.Contains(i) == false) continue;
                try
                {
                    ItemValues v = Open(i);
                    string kind = v.Text("001A", see: true) ?? "";
                    bool task = Is(kind, "IPM.Task");
                    if (!task && !Is(kind, "IPM.Appointment")) { Omit("calendar-other-item-omitted", i); continue; }
                    (ItemMark? mark, bool same) = ItemReader.MarkOf(v);
                    byte[]? full = v.Bytes("M0003", see: true);
                    string? uid = mark?.Uid is { Length: > 0 } own ? own : MeetingCalendar.UidOf(v.Bytes("M0023", see: true)) ?? MeetingCalendar.UidOf(full);
                    all.Add(new(i, v.Item.NodeID.Value, mark, same, uid, mark is null ? full is { Length: > 40 } && full.AsSpan(16, 4).ContainsAnyExcept((byte)0) : mark.Date is not null || mark.Parts > 1 && !mark.Leads, task,
                        task && mark is not null && !same ? ItemReader.TickOf(v, mark) : ItemReader.Tick.None));
                }
                catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { Omit(ItemIssues.CodeOf(ex), i); }
            }
            // The copy that Outlook keeps of a finished date has no mark. It gets the one of its task.
            List<ItemReader.Made> made = ItemReader.MadeOf(all.FindAll(e => e.IsTask && e.Mark is { Days: not null, Date: null }).Select(e => Open(e.Index)));
            for (int n = 0; made.Count > 0 && n < all.Count; n++)
                if (all[n] is { IsTask: true, Mark: null } copy)
                {
                    if (ItemReader.OwnerOf(Open(copy.Index), made, out List<ItemReader.Made> fits)?.Mark is { } owner) all[n] = copy with { Mark = owner, Uid = owner.Uid, IsDate = false, Tick = ItemReader.Tick.Done };
                    else if (fits.Count > 1) unsure.Add(copy.Index);
                    if (ItemReader.HourOf(fits) is { } hour) hours[copy.Index] = hour;
                }
            return all;
        }

        ItemValues Open(int index)
        {
            MessageObject note = folder.GetMessage(index);
            StoredText.Prepare(note, folder);
            return new(note, context.Names);
        }

        void Omit(string code, int row) { omitted++; losses.Count(code); said[row] = new HashSet<string> { CalendarExport.Left }; }

        ExportedItem ReadOne(Entry entry, string? onlyFirst = null, bool apart = false) => entry.IsTask ? todos.Read(Open(entry.Index), onlyFirst, apart, hour: entry.Mark is null ? hours.GetValueOrDefault(entry.Index) : null) : events.Read(Open(entry.Index), onlyFirst, apart);

        ExportedItem? Read(Entry entry, bool apart = false)
        {
            try
            {
                apart |= entry.Mark?.Parts > 1;
                try { return ReadOne(entry, apart: apart); }
                // One date that is certain is more than none.
                catch (UnfitItemException ex) when (ex.Code is "calendar-series-unreadable" or "calendar-series-zone" or "calendar-task-regenerates") { return ReadOne(entry, ex.Code, apart); }
            }
            catch (UnfitItemException ex) { Omit(ex.Code, entry.Index); return null; }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { Omit(ItemIssues.CodeOf(ex), entry.Index); return null; }
        }

        ExportedItem? Single(Entry entry)
        {
            if (Read(entry) is not { } item) return null;
            bool alone = entry.Mark is { Parts: > 1, Leads: false } && item.Date is null, beside = item.Date is not null && series.Contains(item.Uid), repeated = false;
            if (item.Uid.Length == 0 || alone || beside) (item.Uid, item.Date) = (Own(entry), null);
            else if (repeated = !taken.Add(item.Uid + "\n" + item.Date)) { (item.Uid, item.Date) = (Own(entry), null); item.Losses.Count("calendar-id-repeated"); }
            // It is no date in the file any more, so its reminder is not that of one.
            if (item.Date is null && item.Mark is { Date: not null, Said: var its }) for (int i = 0; i < item.Lines.Count; i++) if (item.Lines[i].Text is var put && put.StartsWith(CalendarExtras.Snooze + "-", StringComparison.Ordinal) && its.Contains(put)) item.Lines[i] = CalendarExtras.Snooze + put[put.IndexOf(':')..];
            // Unedited, but some of the other items are gone or changed.
            if (item is { Same: true, Mark: { Parts: 1, Leads: true } } && Whole(item, [], context.Zones) is { } whole) return whole;
            // One date in the file is not the series, so what was put off with the series is not for it.
            if (item is { Rules.Count: 0, Dates.Count: 0 } && (item.OfSeries.Count > 0 || !item.IsTask && item.Mark?.Rules.Count > 0) && Read(entry, apart: true) is { } one) { (one.Uid, one.Date) = (item.Uid, item.Date); item = one; if (repeated) one.Losses.Count("calendar-id-repeated"); }
            if (item.Same && item.Mark is { Parts: > 1 }) item.Losses.Count("calendar-event-apart");
            return item;
        }

        // The same in every export of this PST.
        string Own(Entry entry) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{store} {entry.Node}")))[..40] + "@continumail";

        // Items that the import made of one event. Null when one of them cannot be read.
        ExportedItem? Joined(List<Entry> group)
        {
            try
            {
                List<ExportedItem> items = group.ConvertAll(e => ReadOne(e));
                ExportedItem main = items.Find(i => i.Mark!.Leads)!;
                if (main.Mark!.Series is { } unseen) main = todos.Unseen(unseen, Open(group.Find(e => e.Mark!.Leads)!.Index), main.IsTask);
                else items.Remove(main);
                if (!taken.Add(main.Uid + "\n")) return null;
                if (Whole(main, items, context.Zones) is { } whole) return whole;
                taken.Remove(main.Uid + "\n");
                return null;
            }
            catch (Exception ex) when (ex is UnfitItemException || MimeReconstructor.IsDamage(ex)) { return null; }
        }

        // The items of a task that the import made for the clock times of its reminder, after dates were ticked off in Outlook and nothing else was changed.
        // The task is as it was. A date with a finished copy is a finished date of it, and one that is passed without a copy is left out.
        ExportedItem? Advanced(List<Entry> group)
        {
            try
            {
                // In each part the task as it was or on a later date, or what is left of it when all its dates are done.
                var open = group.Where(e => e.Same || e.Tick == ItemReader.Tick.Later).ToList(); var done = group.Where(e => !e.Same && e.Tick == ItemReader.Tick.Done).ToList();
                int count = Math.Max(1, group[0].Mark!.Parts);
                if (open.Count + done.Count != group.Count || open.Select(e => e.Mark!.Part).Distinct().Count() != open.Count || group.Select(e => e.Mark!.Part).Distinct().Count() != count) return null;
                // One task has one title: when only some of its tasks have a new one, they are not one any more.
                if (group.Select(e => Open(e.Index).Item.Subject).Distinct(StringComparer.Ordinal).Count() > 1) return null;
                // The first of them says what the task was, in its mark. Ticked off to its last date it is finished itself, and it is that date too.
                // With every date finished no item shows the task itself, and the file would have a task that the PST has not: they stay apart.
                if (open.Count == 0 || (open.Find(e => e.Mark!.Leads) ?? done.Find(e => e.Mark!.Leads && ItemReader.MarkOf(Open(e.Index)).Mark is not null)) is not { } lead) return null;
                List<ExportedItem> others = open.Where(e => e != lead).Select(e => todos.Read(Open(e.Index), tick: e.Tick)).ToList();
                ExportedItem main = todos.Read(Open(lead.Index), tick: lead.Tick == ItemReader.Tick.Done ? ItemReader.Tick.Later : lead.Tick);
                if (!taken.Add(main.Uid + "\n")) return null;
                if (Whole(main, others, context.Zones) is not { } whole || !Dates(whole)) { taken.Remove(main.Uid + "\n"); return null; }
                return whole;

                bool Dates(ExportedItem whole)
                {
                    ItemMark mark = whole.Mark!;
                    bool byStart = whole.Start is not null;
                    (DateTime? first, ItemClock clock) = byStart ? (whole.Start, whole.Clock) : (whole.End, whole.EndClock);
                    if (first is not { } begins || TimeZoneResolver.Resolve(byStart ? mark.Zone : mark.EndZone).Zone is not { } zone || mark.Here is null || ZoneNames.Find(mark.Here) is not { } here) return false;
                    var rules = whole.Rules.Select(l => IcalLine.Parse(l) ?? throw new FormatException()).Select(l => new SeriesDates.Source(l.Name, l["TZID"]?.Trim('"'), l.Parameters.All(p => p.Key is "TZID" or "VALUE"), l.Value)).ToList();
                    DateTime start = TimeZoneInfo.ConvertTimeFromUtc(begins, zone);
                    // A rule without an end is looked at as far as the last day that any of the items has: a part may begin many years after the first one.
                    DateTime? far = group.Max(e => Day(Open(e.Index)))?.AddDays(2);
                    if (SeriesDates.Dates(rules, start, new(zone), false, name => TimeZoneResolver.Resolve(name).Zone, far) is not { } clocks) return false;
                    // Each date of the rule: its moment, its day on the computer of the import, and how many days that is from its day in the zone of the task.
                    var all = clocks.Where(c => !zone.IsInvalidTime(c)).Select(c => (Utc: TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(c, DateTimeKind.Unspecified), zone), Clock: c))
                        .Select(c => (c.Utc, Day: TimeZoneInfo.ConvertTimeFromUtc(c.Utc, here).Date, c.Clock)).Select(c => (c.Utc, c.Day, Apart: (c.Day - c.Clock.Date).Days)).ToList();
                    TimeSpan? length = whole.Start is { } from && whole.End is { } until ? Wall(whole.EndClock, until) - Wall(whole.Clock, from) : null;
                    var passed = new HashSet<DateTime>();
                    foreach (var part in group.GroupBy(e => e.Mark!.Part))
                    {
                        Entry? left = open.Find(e => e.Mark!.Part == part.Key); List<Entry> ends = done.Where(e => e.Mark!.Part == part.Key).ToList();
                        if (left is { Same: true }) { if (ends.Count > 0) return false; continue; }
                        int apart = part.First().Mark!.Days!.Value;
                        // The days of the part, from an item that still has its pattern. A part with one date has none.
                        HashSet<DateTime> plain, moved; DateTime? current = null;
                        var days = part.Select(e => Open(e.Index)).Select(v => (Day: Day(v), Pattern: v.Bytes("T8116", see: true))).ToList();
                        if (left is not null && (current = Day(Open(left.Index))) is null || days.Any(d => d.Day is null)) return false;
                        if (days.Find(d => d.Pattern is not null).Pattern is { } pattern) { if (MeetingSeries.TaskDays(pattern, days.Max(d => d.Day)) is not var (a, b)) return false; (plain, moved) = (a, b); }
                        else if (left is null && ends.Count == 1) (plain, moved) = ([days[0].Day!.Value], []);
                        else return false;
                        if (current is { } now && !plain.Contains(now) && !moved.Contains(now)) return false;
                        var finished = new Dictionary<DateTime, Entry>();
                        foreach (Entry end in ends) if (Day(Open(end.Index)) is not { } day || day >= current || !finished.TryAdd(day, end)) return false;
                        foreach (DateTime day in plain.Concat(moved).Where(d => !(d >= current)).Order())
                        {
                            // Two dates on one day are in two parts, or one of them was moved there. A part for every day has the days of summer and of winter.
                            var its = all.Where(d => d.Day == day).ToList();
                            if (its.Count > 1) its = part.First().Mark!.Later ? [its.MinBy(d => d.Apart)] : its.FindAll(d => (d.Apart == apart) == plain.Contains(day));
                            if (its.Count != 1 || !passed.Add(its[0].Utc)) return false;
                            if (!finished.Remove(day, out Entry? copy)) { whole.Rules.Add("EXDATE" + clock.At(its[0].Utc)); continue; }
                            ExportedItem date = todos.Read(Open(copy.Index), tick: ItemReader.Tick.Done, owner: copy.Mark);
                            (date.Clock, date.EndClock, date.StartText, date.EndText, date.Date) = (whole.Clock, whole.EndClock, null, null, clock.At(its[0].Utc));
                            date.Rules.Clear();
                            date.Start = byStart ? its[0].Utc : null;
                            date.End = !byStart ? its[0].Utc : length is { } l ? Moment(whole.EndClock, Wall(whole.Clock, its[0].Utc) + l) : null;
                            whole.Dates.Add(date);
                        }
                        if (finished.Count > 0) return false;
                    }
                    return true;
                }
            }
            catch (Exception ex) when (ex is UnfitItemException or TimeZoneNotFoundException or InvalidTimeZoneException or FormatException || MimeReconstructor.IsDamage(ex)) { return null; }

            static DateTime? Day(ItemValues v) => (v.Time("T8104", see: true) ?? v.Time("T8105", see: true)) is { Year: < 4501 } day ? DateTime.SpecifyKind(day.Date, DateTimeKind.Unspecified) : null;
            static DateTime Wall(ItemClock clock, DateTime utc) => clock.Zone is { } zone ? zone.Clock(utc) : utc;
            static DateTime Moment(ItemClock clock, DateTime wall) => clock.Zone is { } zone ? zone.Utc(wall) : wall;
        }

        void Put(StreamWriter to, ExportedItem item, List<Entry> from)
        {
            foreach (string line in item.OfSeries) if (!item.Lines.Exists(l => l.Text == line)) item.Lines.Add(line);
            SafeTimes.Apply(item, context.Zones);
            foreach (Entry entry in from) said[entry.Index] = item.Losses.All.Select(l => l.Code).ToHashSet();
            CalendarItemWriter.Write(to, item);
            losses.Add(item.Losses);
            if (item.IsTask) tasks++; else written++;
        }
    }

    private static bool Is(string kind, string type) => kind.Equals(type, StringComparison.OrdinalIgnoreCase) || kind.StartsWith(type + ".", StringComparison.OrdinalIgnoreCase);

    // Every part is there once, and nobody changed one.
    private static Dictionary<string, List<Entry>> Groups(List<Entry> entries) => entries.Where(e => e.Mark is { Uid.Length: > 0 } && (e.Mark.Parts > 1 || e.Mark.Series is not null)).GroupBy(e => e.Mark!.Uid)
        .Where(g => g.All(e => e.Same && e.Mark!.Parts == g.First().Mark!.Parts) && g.Count() == g.First().Mark!.Parts && g.Select(e => e.Mark!.Part).Distinct().Count() == g.Count() && g.Count(e => e.Mark!.Leads) == 1 && g.All(e => e.IsTask == g.First().IsTask))
        .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

    // Tasks of one mark that are not all as they were, but where each is as it was, on a later date, or finished.
    private static Dictionary<string, List<Entry>> Ticked(List<Entry> entries, Dictionary<string, List<Entry>> whole) => entries.Where(e => e.IsTask && e.Mark is { Uid.Length: > 0, Date: null } && !whole.ContainsKey(e.Mark.Uid)).GroupBy(e => e.Mark!.Uid)
        .Where(g => g.Any(e => e.Tick != ItemReader.Tick.None) && g.All(e => (e.Same || e.Tick != ItemReader.Tick.None) && e.Mark!.Days is not null && e.Mark.Parts == g.First().Mark!.Parts && e.Mark.Series is null))
        .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

    [GeneratedRegex("(?<=^[^:\"]*;TZID=)(\"[^\"]*\"|[^\":;]*)", RegexOptions.IgnoreCase)] private static partial Regex ZoneIn();

    /// <summary>The event with the times and the rules that it had before the import. Null when the file cannot have the zone of a rule.</summary>
    private static ExportedItem? Whole(ExportedItem main, List<ExportedItem> others, ItemZones zones)
    {
        ItemMark mark = main.Mark!;
        DateTime at = main.Start ?? main.End ?? DateTime.UnixEpoch;
        var rules = new List<string>();
        foreach (string rule in mark.Rules)
        {
            if (rule.AsSpan().IndexOfAny('\r', '\n') >= 0) return null;
            Match named = ZoneIn().Match(rule);
            if (!named.Success) { rules.Add(rule); continue; }
            string name = named.Value.Trim('"');
            if (main.Clock is { Kind: ItemClock.Form.Zoned } clock && name == (main.IsTask && mark.Start is null ? mark.EndZone : mark.Zone)) name = clock.Name!;
            else if (TimeZoneResolver.Resolve(name).Zone is not { } zone || ItemZone.Of(MeetingZone.Read(AppointmentWriter.Definition(OutlookTimeZone.InYearOf(zone, at)).GetBytes()), at) is not { } own
                || Moments(rule, own) is not { } moments || zones.Take(own, name, moments, fixedTimes: true)?.Name != name) return null;
            rules.Add(rule[..named.Index] + (name.AsSpan().IndexOfAny(":;,") >= 0 ? $"\"{name}\"" : name) + rule[(named.Index + named.Length)..]);
        }
        if (main.IsTask) { main.Rules = rules; Dates(); return main; }     // it has the times of the mark already
        if (mark.Start is not { } first || ItemReader.TimeOfMark(main, first) is not { } start) return null;
        TimeSpan length = main.End is { } end ? end - main.Start!.Value : TimeSpan.Zero;
        main.Rules = rules;
        if (main.Clock.Kind is ItemClock.Form.Zoned or ItemClock.Form.Utc) main.StartSaid = start; else main.StartText = AppointmentItemReader.DateLine(main, first);
        if (main.End is not null && main.Clock.Kind == ItemClock.Form.Day) main.EndText = ";VALUE=DATE:" + CalendarText.Day(start.AddDays(Math.Round(length.TotalDays)));
        else if (main.End is not null) (main.EndSaid, main.EndText) = (start + length, null);
        Dates();
        return main;

        void Dates()
        {
            foreach (ExportedItem other in others)
            {
                // Thunderbird keeps what was put off with the series, under the time of the date.
                foreach (string line in other.Lines.Select(l => l.Text).Where(l => l.StartsWith(CalendarExtras.Snooze, StringComparison.Ordinal)))
                {
                    string own = line.StartsWith(CalendarExtras.Snooze + ":", StringComparison.Ordinal) ? $"{CalendarExtras.Snooze}-{MicrosOf(other)}{line[CalendarExtras.Snooze.Length..]}" : line;
                    if (!main.Lines.Exists(l => l.Text == own)) main.Lines.Add(own);
                }
                main.OfSeries.AddRange(other.OfSeries);
                main.Dates.AddRange(other.Dates);
                if (other.Mark!.Date is null) { foreach (ExportedItem date in other.Dates) main.Losses.Add(date.Losses); continue; }
                other.Lines.RemoveAll(l => l.Text.StartsWith(CalendarExtras.Snooze, StringComparison.Ordinal) || l.Text.StartsWith("X-MOZ-LASTACK:", StringComparison.Ordinal));
                other.Date = main.IsTask ? TaskItemReader.LineOf(main.Clock, other.Mark.Date) : AppointmentItemReader.DateLine(main, other.Mark.Date);
                main.Dates.Add(other);
                main.Losses.Add(other.Losses);
            }
        }

        long MicrosOf(ExportedItem item) => item.Mark!.Date is { } date ? (DateTime.ParseExact(date.TrimEnd('Z'), date.Length == 8 ? "yyyyMMdd" : "yyyyMMdd'T'HHmmss", System.Globalization.CultureInfo.InvariantCulture) - new DateTime(1970, 1, 1)).Ticks / 10 : item.Clock.Micros((item.Start ?? item.End)!.Value);
        static List<DateTime>? Moments(string rule, ItemZone zone)
        {
            var all = new List<DateTime>();
            foreach (string text in rule[(rule.IndexOf(':') + 1)..].Split(',', '/'))
                if (DateTime.TryParseExact(text, "yyyyMMdd'T'HHmmss", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTime clock)) all.Add(zone.Utc(clock));
                else return null;
            return all;
        }
    }
}

/// <summary>What the report says about the items. It never has a text, a name or an address of an item.</summary>
internal static class ItemIssues
{
    /// <summary>Of an item that could not be read. Only a checksum shows damage, as for mail and contacts. The rest can be a fault of ours.</summary>
    internal static string CodeOf(Exception ex) => ex is InvalidChecksumException ? "calendar-item-damaged" : "calendar-item-unreadable";

    internal static IssueOrigin OriginOf(string code) => code switch
    {
        "calendar-item-damaged" or "calendar-item-without-start" or "calendar-item-times-wrong" or "calendar-item-incomplete" or "calendar-people-damaged" => IssueOrigin.Source,
        "calendar-day-derived" or "calendar-id-repeated" or "calendar-value-internal" or "calendar-task-time-local" or SafeTimes.Without => IssueOrigin.Notice,
        "calendar-value-kept" or "calendar-attachment-inside" or "calendar-picture-hidden" or "calendar-workbook-hidden" or "calendar-text-converted" => IssueOrigin.Destination,
        _ => IssueOrigin.Converter,
    };

    internal static string Say(string code, string words, int count)
    {
        string items = count == 1 ? "1 item" : $"{count} items";
        return code switch
        {
            "calendar-other-item-omitted" => $"Omitted {items} of another kind in a calendar or task folder.",
            "calendar-item-damaged" => $"Omitted {items} that are damaged in the PST.",
            "calendar-item-unreadable" => $"Omitted {items} that could not be read. The PST can be all right.",
            "calendar-item-without-start" => $"Omitted {items} without a start time.",
            "calendar-item-times-wrong" => $"{items}: the end is before the start, so the end is missing.",
            "calendar-series-unreadable" => $"Only the first date of {items} is in the file, because the repeat pattern is damaged or of an unknown kind.",
            "calendar-series-zone" => $"Only the first date of {items} is in the file, because the time zone cannot be written for all dates.",
            "calendar-task-regenerates" => $"{items} of the kind that comes again some days after it is finished: only the current one is in the file. Thunderbird cannot repeat a task in this way.",
            "calendar-day-unclear" => $"{items} for whole days: the time zone does not say which days, so the file has the times.",
            "calendar-day-derived" => $"{items}: the days were worked out from the times, because the stored time zone does not fit.",
            "calendar-item-incomplete" => $"{items}: a part is missing in the PST, such as the text or the files of one date of a series. The rest is in the file.",
            "calendar-people-damaged" => $"{items}: the list of people is damaged. It does not say of everybody whether they have to come.",
            "calendar-time-shortened" => $"{items}: a part of a second is missing in the times.",
            "calendar-reminder-clock" => $"{items}: on some dates of the series Thunderbird reminds an hour earlier or later than Outlook, because the clock changes. The dates themselves are right.",
            "calendar-reminder-twice" => $"{items} with a reminder in the hour that the clock shows twice when summer ends. Thunderbird can remind an hour earlier or later than Outlook on that date.",
            "calendar-task-time-omitted" => $"{items}: the time of the day of a task that was changed in Outlook is not certain and not in the file. The file has its days.",
            "calendar-task-time-local" => $"{items}: a copied task no longer says its time zone. The file has the hour that Outlook shows in a field, as the time of this computer.",
            "calendar-task-time-unclear" => $"{items}: the clock of the computer shows the time of the task twice on that day, and the PST does not say which one it is. The file has only the day.",
            SafeTimes.Without => $"{items} near a clock change without a time zone, because Thunderbird would show the time an hour wrong. It is right while this computer keeps its time zone.",
            SafeTimes.Wrong => $"{items} within the hour that comes twice when summer ends. Thunderbird shows the start or the end an hour wrong.",
            SafeTimes.Later => $"{items} with later dates near a clock change. Thunderbird can be an hour off on those dates.",
            "calendar-zone-omitted" => $"{items}: the time is right, but the time zone is missing.",
            "calendar-text-uncertain" => $"{items}: some letters of the text may be wrong.",
            "calendar-text-omitted" => $"{items}: a text cannot be read and is missing.",
            "calendar-text-other" => $"{items}: Outlook has a second text that says something else. Only the one that Outlook shows is exported.",
            "calendar-text-converted" => $"{items}: the formatted text was converted and can look different.",
            "calendar-text-uncompared" => $"{items}: the formatted text was converted, and a part of it may be missing.",
            "calendar-picture-hidden" => $"{items}: Thunderbird does not show a picture in the text. The picture and its place are kept in the file.",
            "calendar-picture-omitted" => $"{items}: a picture in the text is missing.",
            "calendar-characters-omitted" => $"{items}: characters that a calendar file cannot hold are missing.",
            "calendar-object-not-openable" => $"{items}: an object of another program lies in the text. It is kept whole as a file, but Thunderbird has no program for it.",
            "calendar-workbook-hidden" => $"{items} with a workbook from the text. Excel can open it without showing its window. View > Unhide shows it.",
            "calendar-attachment-omitted" => $"{items}: {words} is missing.",
            "calendar-attachment-inside" => $"{items}: a file is in the calendar file, but Thunderbird does not show it.",
            "calendar-person-without-address" => $"{items}: a person has no internet address.",
            "calendar-organizer-missing" => $"{items}: nothing says who called the meeting.",
            "calendar-date-hidden" => $"{items}: a changed date that does not belong to the repeat pattern is missing.",
            "calendar-id-repeated" => $"{items} had the ID of another one and got a new ID.",
            "calendar-event-apart" => $"{items} belonged to one event before the import. Some of its parts were changed or deleted, so they stay apart.",
            "calendar-value-internal" => $"{items} with internal values that Outlook does not show either. They are kept.",
            "calendar-value-omitted" => $"{items} with a value of a form that cannot be kept, so it is missing: {words}.",
            "calendar-value-kept" => $"{items} with a value that Thunderbird has no place for: {words}. It is kept in the file.",
            _ => $"{items}: {code}",
        };
    }
}
