// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Text.RegularExpressions;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Writing;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>
/// Reads a finished calendar file as the import does, and the PST once more, and compares every date of every item. Nothing of the export
/// is used but the codes that it reported for an item.
/// </summary>
internal static partial class CalendarReadback
{
    [Flags] private enum About { Times = 1, Title = 2, Place = 4, Text = 8, Categories = 16, People = 32, Files = 64, Reminder = 128, State = 256, Answers = 512, Addresses = 1024, Organizer = 2048, Status = 4096, Html = 8192, Silent = 16384, Hour = 32768 }
    private const int Kinds = 16;
    private const About All = (About)((1 << Kinds) - 1);

    /// <summary>A series is compared for so many years to come.</summary>
    private const int Years = 30;

    /// <summary>One sum over all dates for each kind of value, so it does not matter in which order they are and how a series is divided.</summary>
    private sealed class Sums
    {
        internal readonly UInt128[] Of = new UInt128[Kinds];
        internal string Title = "";
        /// <summary>Series are compared until this year. All parts of a series need the same one.</summary>
        internal required int Until;
        /// <summary>Of a task that the import ended although its rule goes on: dates from this day on are not compared. An export that is made later ends it later.</summary>
        internal DateTime? Reach;
        /// <summary>When it was made and changed. A part of a series has those of the whole.</summary>
        internal (DateTime? Made, DateTime? Changed) Stamps;
        internal bool IsTask;
        /// <summary>In the PST: the next reminder of an item that the import did not make.</summary>
        internal DateTime? Next;
        /// <summary>In the file: until when the reminders of an appointment were answered.</summary>
        internal DateTime? Answered;
        /// <summary>In the file: the same dates when those that are over have the reminder of the others, and until when they were answered.</summary>
        internal (Sums Item, DateTime Answered)? Undivided;
        /// <summary>A series of which every date was changed. No date shows it, so it is compared by itself.</summary>
        internal string? Series;
        internal About Excused;
        /// <summary>The sum of the hours when no date has one, and whether the file may have only the days.</summary>
        internal UInt128 NoHour;
        internal bool DaysWillDo;
        /// <summary>The same for an item without a zone that was imported on a computer with another one: it moves with the computer.</summary>
        internal Sums? Floating;

        /// <param name="values">The hashes of the values from the title on.</param>
        internal void Add(DateTime start, DateTime end, bool days, UInt128[] values)
        {
            if (start.Year >= Until || start >= Reach) return;
            UInt128 at = Mix((ulong)start.Ticks ^ (days ? 1UL << 63 : 0));
            Of[0] += at * Mix((ulong)(end - start).Ticks + 1);
            for (int i = 0; i < values.Length; i++) Of[i + 1] += at * (values[i] | 1);
            NoHour += at;
        }
        internal void Add(Sums other)
        {
            if (Floating is not null || other.Floating is not null) (Floating ??= Copy()).Add(other.Floating ?? other.Copy());
            for (int i = 0; i < Kinds; i++) Of[i] += other.Of[i];
            Series ??= other.Series;
            Excused |= other.Excused;
            NoHour += other.NoHour;
            DaysWillDo |= other.DaysWillDo;
        }
        private Sums Copy()
        {
            var copy = new Sums { Until = Until, Reach = Reach, Stamps = Stamps, Title = Title, IsTask = IsTask, Series = Series, Excused = Excused, NoHour = NoHour, DaysWillDo = DaysWillDo };
            Of.CopyTo(copy.Of, 0);
            return copy;
        }
        internal bool Is(Sums other) => IsTask == other.IsTask && Series == other.Series && (Excused != All || Title == other.Title) && Stamps == other.Stamps && Enumerable.Range(0, Kinds).All(i => Of[i] == other.Of[i] || ((int)Excused >> i & 1) != 0 || i == Kinds - 1 && DaysWillDo && other.Of[i] == NoHour);
        private static UInt128 Mix(ulong v)
        {
            v += 0x9E3779B97F4A7C15; v = (v ^ v >> 30) * 0xBF58476D1CE4E5B9; v = (v ^ v >> 27) * 0x94D049BB133111EB; v ^= v >> 31;
            return new UInt128(v * 0xD6E8FEB86659FD93, v) | 1;
        }
    }

    /// <summary>What the values of an item are for one date.</summary>
    private sealed record Values(string Title, string Place, (UInt128 Plain, UInt128 Html, UInt128 Pictures) Text, UInt128 Categories, (UInt128 Who, UInt128 Answers, UInt128 Addresses) People, string? Organizer, UInt128 Files, int? Minutes, string State, string Status = "", int? Silent = null);     // Silent is the reminder of what was cancelled

    /// <param name="rows">The rows of the folder that were to be exported. Null for all.</param>
    /// <param name="said">The codes that the export reported, by row. A row that is not in the file has <see cref="CalendarExport.Left"/>.</param>
    internal static bool Holds(PSTFile file, PSTFolder folder, IReadOnlySet<int>? rows, string icsPath, IReadOnlyDictionary<int, IReadOnlySet<string>> said, CancellationToken token, Lazy<DirectoryAddresses>? directory = null)
    {
        try
        {
            var reach = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            var wanted = InStore(file, new(folder, directory ?? new(() => new DirectoryAddresses()), token), rows, said, reach);
            List<Sums> found = !File.Exists(icsPath) ? [] : IsWhole(icsPath) ? InFile(icsPath, reach, said.Values.Count(c => c.Contains(SafeTimes.Wrong) || c.Contains(SafeTimes.Later)), token) : throw new FormatException();
            // What is certain goes first, so that an item with only a title does not take the place of another one.
            foreach (var group in wanted.GroupBy(w => w.Group).OrderBy(g => g.Max(w => BitOperations.PopCount((uint)w.Item.Excused))))
            {
                // Items that were one event before the import are one again, or each is an event.
                // Changed dates whose series was deleted have one ID, and the other parts have an ID each.
                List<Sums> dates = group.Where(g => g.IsDate).Select(g => g.Item).ToList();
                if (!Take(group.Select(g => g.Item)) && !Take([Whole(group.Select(g => g.Item).ToList())]) && (dates.Count < 2 || !Take([Whole(dates), .. group.Where(g => !g.IsDate).Select(g => g.Item)]))) return false;
            }
            return found.Count == 0;

            static Sums Whole(List<Sums> items)
            {
                var whole = new Sums { Until = 0, Stamps = items[0].Stamps, IsTask = items[0].IsTask, Title = items[0].Title, Next = items.Count == 1 ? items[0].Next : null };
                items.ForEach(whole.Add);
                return whole;
            }

            bool Take(IEnumerable<Sums> items)
            {
                var rest = new List<Sums>(found);
                foreach (Sums item in items)
                    if (rest.FindIndex(f => !(f.Answered >= item.Next) && (item.Is(f) || item.Floating?.Is(f) == true || f.Undivided is { } u && u.Answered < item.Next && item.Is(u.Item))) is >= 0 and var at) rest.RemoveAt(at);
                    else return false;
                found = rest;
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException or OverflowException or UnfitItemException || MimeReconstructor.IsDamage(ex)) { return false; }
    }

    // What a report excuses. Every other code is about something that is in the file all the same, or is not compared.
    private static About Excused(string code) => code switch
    {
        "calendar-series-unreadable" or "calendar-series-zone" or "calendar-task-regenerates" or "calendar-day-unclear" or "calendar-item-times-wrong" => All,
        "calendar-item-incomplete" => About.Text | About.Html | About.Files | About.People | About.Answers | About.Addresses | About.Organizer,
        "calendar-people-damaged" => About.People | About.Answers | About.Addresses,
        "calendar-text-omitted" or "calendar-text-uncertain" or "calendar-text-other" or "calendar-text-uncompared" => About.Text | About.Html,
        "calendar-text-converted" => About.Html,
        "calendar-reminder-clock" => About.Reminder,
        "calendar-reminder-twice" => About.Place,       // where the reminder of a task is
        _ => 0,
    };

    // ------------------------------------------------------------------ the file

    private static bool IsWhole(string path)
    {
        byte[] end = "\r\nEND:VCALENDAR\r\n"u8.ToArray(), last = new byte[end.Length];
        using FileStream file = File.OpenRead(path);
        if (file.Length < end.Length) return false;
        file.Position = file.Length - end.Length;
        file.ReadExactly(last);
        return last.AsSpan().SequenceEqual(end);
    }

    /// <param name="reach">For the ID of a task that the import ended although its rule goes on: the day from which its patterns say nothing.</param>
    private static List<Sums> InFile(string path, IReadOnlyDictionary<string, DateTime> reach, int wrong, CancellationToken token)
    {
        var all = new List<Sums>(); var resolver = new CalendarAttachmentResolver(null);
        CalendarReadResult read = new IcsCalendarReader { AsWritten = true }.Read(path);
        RawCalendarRead calendar = read.Calendars.Single();
        if (read.Warnings.Count > 0 || calendar.EventGroups.Any(g => g.Left.Count > 0 || (g.Master ?? g.Overrides[0]).Id is null) || calendar.TodoGroups.Any(g => g.Left.Count > 0 || (g.Master ?? g.Overrides[0]).Id is null)) throw new FormatException();
        // What Thunderbird shows for each line, now and after a restart. The report says it where no line is right.
        if (SafeTimes.Check(calendar) > wrong) throw new FormatException();
        foreach (RawEventGroup group in calendar.EventGroups)
        {
            token.ThrowIfCancellationRequested();
            AppointmentRecord first = CalendarEventMapper.Map(group, out _) ?? throw new FormatException();
            bool repeats = group.Master?.Recurrence.Count > 0;
            var sums = new Sums { Until = UntilOf(first.Others.Prepend(first).Min(a => a.StartUtc)), Stamps = (To(first.CreatedUtc), To(first.ModifiedUtc)), Title = Plain(first.Subject), Series = SeriesOf(first.Mark), Answered = repeats ? PrTime.FromMicros(group.Master!.AlarmLastAck)?.UtcDateTime : null };
            foreach (AppointmentRecord a in first.Others.Prepend(first))
            {
                // A date that nobody answered itself has the answer of its series, and in the PST it has the reminder of its series.
                if (repeats && a != first && a.Recurrence is null && !first.ReminderDone && !group.Overrides.Exists(o => o.AlarmLastAck is not null)) a.ReminderDone = false;
                ConversionRunner.ApplyCalendarAttachments(a, a.SourceAttachments, resolver, (string _) => { });
                Dates(a, sums, repeats);
            }
            // The import can divide a series into dates that are over and dates to come. Outlook has one reminder for both, and the time of the next one.
            List<AppointmentRecord> parts = [first, .. first.Others], over = parts.FindAll(a => a.ReminderSet && a.ReminderDone && !a.IsCancelled);
            if (repeats && over.Count > 0 && parts.Exists(a => a.ReminderSet && !a.ReminderDone) && !group.Overrides.Exists(o => o.AlarmLastAck is not null) && PrTime.FromMicros(group.Master!.AlarmLastAck)?.UtcDateTime is { } answered)
            {
                over.ForEach(a => a.ReminderDone = false);
                var one = new Sums { Until = sums.Until, Stamps = sums.Stamps, Title = sums.Title, Series = sums.Series };
                parts.ForEach(a => Dates(a, one, repeats));
                sums.Undivided = (one, answered);
            }
            all.Add(sums);
        }
        foreach (RawTodoGroup group in calendar.TodoGroups)
        {
            token.ThrowIfCancellationRequested();
            TaskRecord first = CalendarTaskMapper.Map(group, out _) ?? throw new FormatException();
            var sums = new Sums { Until = UntilOf(first.Others.Prepend(first).Min(t => t.StartDate ?? t.DueDate)?.DateTime), Stamps = (To(first.CreatedUtc), To(first.ModifiedUtc)), Title = Plain(first.Subject), IsTask = true, Series = SeriesOf(first.Mark), Reach = reach.TryGetValue((group.Master ?? group.Overrides[0]).Id!, out DateTime day) ? day : null };
            foreach (TaskRecord t in first.Others.Prepend(first))
            {
                ConversionRunner.ApplyCalendarAttachments(t, t.SourceAttachments, resolver, (string _) => { });
                bool done = t.Status == TaskStatusKind.Complete || t.PercentComplete >= 100;
                Task(sums, t.StartDate?.Date, t.DueDate?.Date, HourOf(t.Mark, name => t.UserFields.FirstOrDefault(f => f.Name == name)?.Value, t.StartDate?.Date, t.DueDate?.Date), t.Recurrence, t.Recurrence?.LastDay, [.. t.Recurrence?.LeftOut ?? [], .. t.Recurrence?.Moved.Select(m => m.From) ?? []], t.Recurrence?.Moved.Select(m => m.To) ?? [], new(Plain(t.Subject), "", Text(t.Body, t.BodyHtml), Hash(t.Categories), default, null, Files(t.Attachments), null,
                    TaskState(done ? 2 : (int)t.Status, done ? 100 : t.PercentComplete, t.CompletedDate?.Date, t.Importance, t.Sensitivity), (group.Master ?? group.Overrides[0]).IcalStatus ?? ""), t.ReminderSet ? t.ReminderTime?.UtcDateTime : null);
            }
            all.Add(sums);
        }
        return all;
    }

    // The name of a zone can be another one in the file.
    private static string? SeriesOf(ItemMark? mark) => mark?.Series is not { } s ? null : string.Join('\n', [s.Start, s.Due, .. s.Rules.Select(r => ZoneName().Replace(r, "$1")), .. s.Said.Where(l => !l.StartsWith("DTSTAMP:", StringComparison.Ordinal)).Order(StringComparer.Ordinal)]);
    [GeneratedRegex("^([^:\"]*);TZID=(\"[^\"]*\"|[^\":;]*)", RegexOptions.IgnoreCase)] private static partial Regex ZoneName();

    // A cancelled event in the file has the word "Canceled" in front of its title once more when it is read.
    private static string TitleOf(ItemValues v, string? title, bool off, DateTime? day = null) => Plain(off ? CalendarExtras.CancelledTitle(Uncut(v, "Title", title, day, CalendarExtras.CancelledTitle)) : Uncut(v, "Title", title, day));

    // Outlook cuts off what is longer than 255 letters when somebody changes the item, and the import kept all of it.
    private static string? Uncut(ItemValues v, string name, string? now, DateTime? day = null, Func<string, string>? shown = null)
    {
        if (now is not { Length: >= 255 }) return now;
        KeptFields kept = KeptFields.Of(v);
        foreach (string whole in (day is { } d ? kept.OnDay(d) : kept.Whole()).See(name).Select(f => f.Value))
            if (whole.StartsWith(now, StringComparison.Ordinal) || shown is not null && shown(whole).StartsWith(now, StringComparison.Ordinal)) return whole;
        return now;
    }

    private static void Dates(AppointmentRecord a, Sums sums, bool repeats)
    {
        TimeZoneInfo zone = a.TimeZone ?? TimeZoneInfo.Local;
        DateTime Clock(DateTime utc) => ClockIn(zone, utc);
        Values values = new(Plain(a.Subject), Plain(a.Location), Text(a.Body, a.BodyHtml), Hash(a.Categories), People(a.Attendees, a.Organizer), a.Organizer?.Email, Files(a.Attachments), a.ReminderSet && !a.ReminderDone ? a.ReminderMinutesBefore : null,
            State(a.BusyStatus, a.IsCancelled, a.Sensitivity, a.Importance), Silent: a.ReminderSet && a.IsCancelled ? a.ReminderMinutesBefore : null);
        DateTime first = a.IsAllDay ? Day(Clock(a.StartUtc)) : Clock(a.StartUtc);
        TimeSpan length = a.ClockLength ?? a.EndUtc - a.StartUtc;     // without a zone it is what the clock counts
        if (a.Recurrence is not { } spec) { One(a.StartUtc, a.EndUtc, a.IsAllDay, values); return; }
        HashSet<DateTime> gone = [.. a.DeletedOccurrences.Concat(a.Exceptions.Select(x => x.OriginalInstance)).Select(d => d.OriginalStartLocal.Date)];
        UInt128[] usual = Of(values);
        foreach (DateTime day in RecurrencePlanner.OutlookDates(spec, first.Date, Last(spec, sums)).Where(d => !gone.Contains(d.Date)))
            if (a.IsAllDay) sums.Add(day.Date, day.Date.AddDays(DaysIn(length)), true, usual);
            else { DateTime clock = day.Date + first.TimeOfDay; sums.Add(Minute(Thunderbird(clock, zone)), Minute(clock == first ? a.EndUtc : Thunderbird(clock + length, zone)), false, usual); }
        foreach (AppointmentException x in a.Exceptions)
            One(x.NewStartUtc ?? x.OriginalInstance.OriginalStartUtc, x.NewEndUtc ?? (x.NewStartUtc ?? x.OriginalInstance.OriginalStartUtc) + length, x.IsAllDay ?? a.IsAllDay, values with
            {
                Title = x.Subject is null ? values.Title : Plain(x.Subject), Place = x.Location is null ? values.Place : Plain(x.Location),
                Text = x.Body is null && x.BodyHtml is null ? values.Text : Text(x.Body, x.BodyHtml), People = x.Attendees is null ? values.People : People(x.Attendees, x.Organizer ?? a.Organizer), Organizer = x.Organizer?.Email ?? values.Organizer,
                Files = x.HasFiles is null ? values.Files : Files(x.Attachments), Minutes = (x.ReminderSet ?? values.Minutes is not null) ? x.ReminderMinutesBefore ?? a.ReminderMinutesBefore : null,
                State = State(x.BusyStatus ?? a.BusyStatus, x.IsCancelled ?? a.IsCancelled, a.Sensitivity, x.Importance ?? a.Importance),
                Silent = x.IsCancelled ?? a.IsCancelled ? x.ReminderMinutesBefore : null,
            });

        void One(DateTime start, DateTime end, bool days, Values v)
        {
            if (days) sums.Add(Day(Clock(start)), Day(Clock(start)).AddDays(DaysIn(end - start)), true, Of(v));
            else sums.Add(repeats ? Minute(start) : Second(start), repeats ? Minute(end) : Second(end), false, Of(v));
        }
    }

    // ------------------------------------------------------------------ the PST

    private static List<(string Group, bool IsDate, Sums Item)> InStore(PSTFile file, Around around, IReadOnlySet<int>? rows, IReadOnlyDictionary<int, IReadOnlySet<string>> said, Dictionary<string, DateTime> reach)
    {
        var (folder, _, token) = around;
        var all = new List<(string, bool, Sums)>(); var names = new ItemNames(file);
        var parts = new List<(int Row, string Uid, DateTime? Start)>();
        // The copy that Outlook 16 keeps of a finished date of a repeated task has no mark. It is a date of the task that the import made.
        var made = new List<int>(); var copies = new List<int>(); var owners = new Dictionary<int, ItemReader.Made>(); var hours = new Dictionary<int, ItemMark>();
        for (int i = 0, count = folder.ItemCount; i < count; i++)
            if (rows?.Contains(i) != false) One(i, null);
        List<ItemReader.Made> tasks = copies.Count == 0 ? [] : ItemReader.MadeOf(made.Select(m => new ItemValues(folder.GetMessage(m), names)));
        foreach (int row in copies)
        {
            if (ItemReader.OwnerOf(new ItemValues(folder.GetMessage(row), names), tasks, out List<ItemReader.Made> fits) is { } owner) owners[row] = owner;
            else if (ItemReader.HourOf(fits) is { } hour) hours[row] = hour;
            One(row, null, known: true);
        }
        // The first part of a series says until when all of them are compared. A part that stays apart is an item of its own in the file.
        foreach (var group in parts.GroupBy(p => (p.Uid, Apart: Apart(p.Row) ? p.Row : -1)))
            foreach (var part in group) One(part.Row, UntilOf(group.Min(p => p.Start)));
        return all;

        bool Apart(int row) => said.GetValueOrDefault(row) is { } codes && (codes.Contains("calendar-event-apart") || codes.Contains("calendar-task-time-omitted"));

        void One(int i, int? until, bool known = false)
        {
            token.ThrowIfCancellationRequested();
            IReadOnlySet<string> codes = said.GetValueOrDefault(i) ?? new HashSet<string>();
            if (codes.Contains(CalendarExport.Left)) return;
            MessageObject note = folder.GetMessage(i);
            StoredText.Prepare(note, folder);
            var v = new ItemValues(note, names);
            ItemMark? mark = owners.GetValueOrDefault(i)?.Mark ?? ItemReader.MarkOf(v).Mark;
            if (mark is null && !known && v.Number("T8101", see: true) == 2 && (v.Has("T8116") || v.Flag("T8126", see: true) == true)) { copies.Add(i); return; }
            if (mark is { Days: not null, Date: null } && until is null && !owners.ContainsKey(i)) made.Add(i);
            // The day of a task is one of this computer. In UTC the first of January is in the year before.
            DateTime? start = v.Time("T8104") ?? v.Time("T8105") ?? v.Time("P820D") ?? v.Time("C8516") ?? v.Time("0060");
            // Two dates without their series have one ID too, and so has a task with the copy that Outlook keeps of a date that is done.
            bool divided = mark is { Uid.Length: > 0 } && (mark.Parts > 1 || mark.Date is not null || mark.Days is not null);
            if (divided && until is null)
            {
                parts.Add((i, mark!.Uid, start is { Year: < 4501 } ? start : null));
                // A task that stays apart is in the file with the days of its pattern, the last one too: nothing ends it anew. A finished copy says nothing about that.
                if (!known && !codes.Contains("calendar-task-time-omitted") && DateTime.TryParseExact(mark.Reach, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime day)) reach[mark.Uid] = day;
                return;
            }
            bool isTask = v.Text("001A")!.StartsWith("IPM.Task", StringComparison.OrdinalIgnoreCase);
            var sums = new Sums { Reach = divided && !codes.Contains("calendar-task-time-omitted") && reach.TryGetValue(mark!.Uid, out DateTime far) ? far : null, Until = until ?? UntilOf(start), Stamps = (Said("CREATED", v.Time("3007")), Said("LAST-MODIFIED", v.Time("3008"))), Title = TitleOf(v, note.Subject, !isTask && ((v.Number("P8217") ?? 0) & 4) != 0), IsTask = isTask };
            DateTime? Said(string name, DateTime? time) => time is { } at && mark?.Filled.Contains($"{name}:{CalendarText.Utc(at)}") == true ? null : To(time);     // else the import filled it in
            if (mark is null) sums.Next = v.Time("C8560");
            foreach (string code in codes) sums.Excused |= sums.IsTask && code == "calendar-reminder-clock" ? About.Place : Excused(code);     // where the reminder of a task is
            if (!codes.Contains("calendar-event-apart")) sums.Series = SeriesOf(mark);     // else the file cannot have it
            // It was imported on a computer with another zone.
            TimeZoneInfo? there = mark?.Here is { } here && TimeZoneResolver.Resolve(here).Zone is { } zone && !zone.HasSameRules(TimeZoneInfo.Local) ? zone : null;
            if (sums.IsTask && there is not null) sums.Excused = All;     // the day of a time can be another one here
            if (sums.Excused != All)
            {
                if (sums.IsTask) Task(v, around, sums, codes, mark, owners.GetValueOrDefault(i)?.Moved, hours.GetValueOrDefault(i)); else Dates(v, around, sums, codes, mark, utc => utc);
                if (there is not null) Dates(v, around, sums.Floating = new Sums { Until = sums.Until, Stamps = sums.Stamps, Title = sums.Title, Excused = sums.Excused }, codes, mark, utc => Utc(ClockIn(there, utc), TimeZoneInfo.Local));
            }
            all.Add((divided ? "u" + mark!.Uid : "i" + i, mark?.Date is not null, sums));
        }
    }

    /// <param name="real">The moment here of a stored moment.</param>
    private static void Dates(ItemValues v, Around around, Sums sums, IReadOnlySet<string> codes, ItemMark? mark, Func<DateTime, DateTime> real)
    {
        DateTime start = v.Time("P820D") ?? v.Time("C8516") ?? v.Time("0060") ?? v.Time("P8235")!.Value, end = v.Time("P820E") ?? start.AddMinutes(v.Number("P8213") ?? 0);
        bool days = v.Flag("P8215") == true, repeats = v.Has("P8216"), minutes = repeats || mark is { Parts: > 1 } or { Rules.Count: > 0 };
        ItemZone? zone = AppointmentItemReader.ZoneOf(v, repeats, start);
        int state = v.Number("P8217") ?? 0, busy = v.Number("P8205") ?? 2, privacy = v.Number("0036") ?? 0, importance = v.Number("0017") ?? 1;
        int? minute = v.Number("C8501") is { } told ? told == 0x5AE980E1 ? 15 : told : null, lead = v.Flag("C8503") == true ? minute : null;     // the default of [MS-OXCICAL] 2.1.3.1.1.20.62
        bool off = (state & 4) != 0;
        if (mark is not null) sums.Excused |= About.Silent;      // the import switches it off in Outlook, and its line comes back from the mark
        KeptFields kept = KeptFields.Of(v), ofSeries = kept.OnDay(DateTime.MinValue);     // without what is of one date
        bool untouched = mark is not null && ItemReader.MarkOf(v).Same;
        List<Row> people = Rows(v.Item);
        Unsure(people);
        // The import makes one row of an organizer who is a guest too, and keeps the line of the guest.
        if (people.Find(r => r.Leads)?.Address is { } leader && !people.Exists(r => !r.Leads && leader.Equals(r.Address, StringComparison.OrdinalIgnoreCase))
            && ICalTextParser.ParseAttendees([.. mark?.People ?? [], .. ofSeries.See("Attendee details").Select(f => f.Value)]).Value?.FirstOrDefault(p => !p.IsOrganizer && leader.Equals(p.Email, StringComparison.OrdinalIgnoreCase)) is { } line
            && CalendarEventMapper.PersonOf(line) is var twice) people.Add(new(twice.DisplayName, twice.Email, (int)twice.Kind + 1, (int)twice.Response, false, false));
        Again(people, ofSeries, mark);
        if (v.Number("P8218") is 2 or 3 or 4) sums.Excused |= About.Answers;       // the answer of the user, whose row does not have it
        Values values = new(TitleOf(v, v.Item.Subject, off), Plain(Uncut(v, "Location", v.Text("P8208"))), Text(v), Hash(TagIdentity.Divide(v.Texts("S:Keywords").ToList()).Categories), People(people), people.Find(r => r.Leads)?.Address, Files(v.Item, around), off ? null : lead, State(busy, off, privacy, importance), Silent: off ? lead : null);
        if (!repeats)
        {
            if (days) sums.Add(DayOf(start), DayOf(start).AddDays(DaysIn(end - start)), true, Of(values));
            else One(start, end, values);
            return;
        }
        // Without a zone the clock counts, and as long as nobody changed the series it means what it meant in Thunderbird.
        bool asWritten = untouched || kept.See("Time zone") is [var loose, ..] && (loose.Value == "floating" || TimeZoneResolver.Resolve(loose.Value).IsFloating);
        zone ??= ItemZone.Fixed(days ? DayOf(start) - start : TimeSpan.Zero);
        MeetingSeries series = AppointmentItemReader.SeriesOf(v, zone, start, end, days);
        // The other decoder of patterns must find the same dates, so that a mistake in one of them shows.
        var again = ItemReadback.DatesOf(v.Bytes("P8216")!);
        TimeSpan length = end - start + series.Longer, time = series.Pattern.FirstStartLocal.TimeOfDay;
        List<DateTime> dates = RecurrencePlanner.OutlookDates(series.Pattern, series.Pattern.FirstStartLocal.Date, series.LastDay is { } l && l < Last(series.Pattern, sums) ? l : Last(series.Pattern, sums)).ToList();
        HashSet<DateTime> gone = [.. series.Out.Select(d => d.Date), .. series.Changes.Select(c => c.Was.Date)];
        int same = Math.Min(Math.Min(dates.Count, again.Dates.Count), 400);
        if (!dates.Take(same).Select(d => d.Date).SequenceEqual(again.Dates.Take(same).Select(d => d.Date)) || !again.Changed.Select(c => (c.Was, c.Start, c.End)).Order().SequenceEqual(series.Changes.Select(c => (c.Was, c.Start, c.End)).Order())
            || !again.Out.Select(d => d.Date).Union(again.Changed.Select(c => c.Was.Date)).ToHashSet().SetEquals(gone)) throw new FormatException();
        UInt128[] usual = Of(values);
        HashSet<DateTime> alone = days || asWritten ? [] : [.. AppointmentItemReader.OddDates(v, series, zone, out bool more)];
        foreach (DateTime day in dates.Where(d => !gone.Contains(d.Date)))
        {
            if (days) { sums.Add(day.Date, day.Date.AddDays(DaysIn(length)), true, usual); continue; }
            DateTime clock = day.Date + time, at = asWritten ? zone.Thunderbird(clock) : zone.Utc(clock);
            bool first = Minute(at) == Minute(start);
            if (alone.Contains(clock) || first && !asWritten && zone.Thunderbird(zone.Clock(end)) != end) { One(at, first ? end : zone.Utc(clock + length), values); continue; }
            // The report says that there are more of them than the file has.
            if (zone.IsOdd(clock) && codes.Contains("calendar-hour-later")) at = zone.Thunderbird(clock);
            // Where only the end is in such an hour the clock is right.
            sums.Add(Minute(real(at)), Minute(real(first ? end : zone.Thunderbird(clock + length))), false, usual);
        }

        List<ItemValues> items = [];
        for (int i = 0; i < v.Item.AttachmentCount; i++)
            if (v.Item.GetAttachmentObject(i) is var held && ItemReader.IsDate(held) && held.OpenMailNode() is { } inside) { inside.PC.DecodeString8 = v.Item.PC.DecodeString8; items.Add(new(inside, v.Names)); }
        foreach (MeetingSeries.Change change in series.Changes)
        {
            ItemValues? own = items.Find(i => i.Time("P8228") is { } was && zone.Clock(was).Date == change.Was.Date);
            List<Row> its = own is null ? [] : Rows(own.Item);
            Again(its, kept.OnDay(change.Was.Date), mark?.Dates.GetValueOrDefault(ItemMark.DayOf(change.Was)) ?? mark);
            if (its.Count > 0) Unsure(its.Exists(r => r.Leads) ? its : [.. its, .. people.Where(p => p.Leads)]);
            bool isOff = ((own?.Number("P8217") ?? change.State ?? state) & 4) != 0;
            int? before = (change.Reminds ?? lead is not null) ? change.Minutes ?? minute : null;
            Values v2 = values with
            {
                Title = TitleOf(v, change.Title ?? v.Item.Subject, isOff, change.Was), Place = change.Place is null ? values.Place : Plain(Uncut(v, "Location", change.Place, change.Was)),
                Text = own?.Flag("P8206") == true ? Text(own) : values.Text,
                People = its.Count == 0 ? values.People : People([.. its.Where(r => !r.Gone), .. people.Where(p => !its.Exists(o => o.Address == p.Address && (p.Address is not null || o.Name == p.Name)) && !(p.Leads && its.Exists(o => o.Leads)))]),
                Organizer = its.Find(r => r.Leads)?.Address ?? values.Organizer,
                Files = own is not null && Files(own.Item, around) is var files && (change.HasFiles is not null || files != Files([])) ? files : change.HasFiles == false ? Files([]) : values.Files,
                Minutes = isOff ? null : before, Silent = isOff ? before : null,
                State = State(change.Busy ?? busy, isOff, privacy, own?.Number("0017") ?? importance),
            };
            if (change.WholeDays) sums.Add(change.Start.Date, change.Start.Date.AddDays(DaysIn(change.End - change.Start)), true, Of(v2));
            else { var (from, until) = AppointmentItemReader.TimesOf(change, own, zone); One(from, until, v2); }
        }

        void One(DateTime from, DateTime until, Values its) => sums.Add(minutes ? Minute(real(from)) : Second(real(from)), minutes ? Minute(real(until)) : Second(real(until)), false, Of(its));

        // The import makes one row of a guest with two lines, and the file has both lines again when nobody changed the item.
        void Again(List<Row> rows, KeptFields fields, ItemMark? mark)
        {
            if (mark is null || !untouched) return;
            List<AppointmentAttendee> lines = (ICalTextParser.ParseAttendees([.. mark.People.Concat(fields.See("Attendee details").Select(f => f.Value)).Distinct()]).Value ?? []).Where(p => !p.IsOrganizer && p.Email is not null).Select(CalendarEventMapper.PersonOf).ToList();
            foreach (Row row in rows.Where(r => !r.Leads && r.Address is not null).ToList())
            {
                List<AppointmentAttendee> its = lines.FindAll(l => l.Email.Equals(row.Address, StringComparison.OrdinalIgnoreCase));
                if (its.Find(l => l.DisplayName == row.Name && (int)l.Kind + 1 == row.Kind && Given((int)l.Response) == Given(row.Answer)) is { } same) its.Remove(same);
                rows.AddRange(its.Select(l => new Row(l.DisplayName, l.Email, (int)l.Kind + 1, (int)l.Response, false, false)));
            }
        }
        // Somebody of the same Exchange server has no address here. The directory of the file says it, or the report does.
        void Unsure(List<Row> rows)
        {
            if (rows.Exists(r => !r.Leads && r.Address is null)) sums.Excused |= About.Addresses;
            if (!rows.Exists(r => r.Leads && r.Address is not null)) sums.Excused |= About.Organizer;
        }
        DateTime DayOf(DateTime utc) => zone is not null && zone.Clock(utc).TimeOfDay == TimeSpan.Zero ? zone.Clock(utc) : utc.AddHours(utc.Hour > 9 ? 14 : 0).Date;
    }

    /// <param name="mark">The mark of the import: its own, or for a copy that Outlook keeps of a finished date the one of its task.</param>
    /// <param name="onto">For such a copy, the days to which a date of its task was moved.</param>
    /// <param name="hour">For a copy that fits several tasks, a mark with the time that all of them have.</param>
    private static void Task(ItemValues v, Around around, Sums sums, IReadOnlySet<string> codes, ItemMark? mark, HashSet<DateTime>? onto = null, ItemMark? hour = null)
    {
        bool imported = mark is not null;
        static DateTime? Day(DateTime? day) => day is { Year: < 4501 } d ? d.Date : null;
        DateTime? start = Day(v.Time("T8104")), due = Day(v.Time("T8105")), done = null;
        if (v.Time("T810F") is { Year: < 4501 } at)
            // The import wrote the midnight of a computer, which can be another one than this. Any other moment is on the day that it has here, as in the file.
            done = mark?.State is { } was && was == ItemMark.StateOf(v.Number("T8101") ?? 0, v.Real("T8102") ?? 0, at) ? at.AddHours(at.Hour > 9 ? 14 : 0).Date : ItemZone.Here.Clock(at).Date;
        // Thunderbird has no place for these, and then the report says that a value was kept: waiting, put off, and a part of a percent. The states come back with the import.
        bool kept = codes.Contains("calendar-value-kept");
        // Thunderbird said the state in its own words, which can be none. The import takes them all for one.
        if (imported) sums.Excused |= About.Status;
        int state = v.Number("T8101") ?? 0;
        double percent = (v.Real("T8102") ?? 0) * 100, whole = Math.Round(percent);
        bool waits = false;
        if (kept && Math.Abs(percent - whole) > 1e-9) whole = 0;
        if (kept && (state == 3 || state == 4 && KeptFields.Of(v).See("Status") is not [{ Value: "Cancelled" }, ..])) waits = true;
        MeetingSeries? series = state != 2 && v.Flag("T811C") != true && v.Bytes("T8116") is { } data && (start ?? due) is { } anchor ? MeetingSeries.ReadTask(data, anchor) ?? throw new FormatException() : null;
        bool same = ItemReader.MarkOf(v).Same;
        KeptFields fields = KeptFields.Of(v);
        // Another program gave it times. Outlook shows only the days, and the file has the moments when they are certain.
        if (!same && series is null && Moments() is var (begins, ends))
        {
            (start, due) = (begins is { } b ? ItemZone.Here.Clock(b).Date : null, ends is { } e ? ItemZone.Here.Clock(e).Date : null);
            Add((_, _) => (UInt128)(ulong)(begins?.Ticks ?? 0) << 64 | (ulong)(ends?.Ticks ?? 0));
            return;
        }
        // The rule of a series that is not whole any more counts the days of this computer, and then the times are among the kept values.
        sums.DaysWillDo = series is not null && kept && (!same || codes.Contains("calendar-event-apart")) || codes.Contains("calendar-task-time-omitted");
        Add(HourOf(mark ?? hour, name => fields.See(name) is [var f, ..] ? f.Value : null, start, due));

        void Add(Func<int, bool, UInt128> hour) => Task(sums, start, due, hour, series?.Pattern, series?.LastDay, [.. series?.Out ?? [], .. series?.From is { } stands ? new[] { stands } : []], series?.Extra ?? (IEnumerable<DateTime>?)onto ?? (v.Bytes("T8116") is { } stored ? MeetingSeries.TaskDays(stored)?.Moved : null) ?? [], new(TitleOf(v, v.Item.Subject, false), "", Text(v), Hash(TagIdentity.Divide(v.Texts("S:Keywords").ToList()).Categories), default, null, Files(v.Item, around), null,
            TaskState(state, state == 2 ? 100 : (int)whole, done, v.Number("0017") ?? 1, v.Number("0036") ?? 0), waits ? "" : state switch { 1 => "IN-PROCESS", 2 => "COMPLETED", 4 => "CANCELLED", _ => "" }), v.Flag("C8503") == true ? v.Time("C8502") ?? v.Time("C8560") : null);
        (DateTime?, DateTime?)? Moments()
        {
            DateTime? from = v.Time("T8104") is { Year: < 4501 } s ? s : null, until = v.Time("T8105") is { Year: < 4501 } d ? d : null;
            if ((from ?? default).TimeOfDay == default && (until ?? default).TimeOfDay == default) return null;
            // On the clock and in UTC, with an offset that a zone can have.
            DateTime? Of(DateTime? clock, string key) => clock is { } c && c.TimeOfDay != default && v.Time(key) is { } utc && (c - utc) is var off && off.TotalMinutes % 15 == 0 && off.TotalHours is >= -12 and <= 14 ? utc : null;
            DateTime? one = Of(from, "C8516"), other = Of(until, "C8517");
            return from is not null && one is null || until is not null && other is null || other < one ? null : (one, other);
        }
    }

    // ------------------------------------------------------------------ both

    /// <param name="gone">Days of the pattern without a date.</param>
    /// <param name="extra">Days with a date that was moved there.</param>
    private static void Task(Sums sums, DateTime? start, DateTime? due, Func<int, bool, UInt128> hour, RecurrenceSpec? repeats, DateTime? last, HashSet<DateTime> gone, IEnumerable<DateTime> extra, Values values, DateTime? reminder)
    {
        UInt128[] all = Of(values);
        DateTime from = start ?? due ?? DateTime.UnixEpoch;
        // Outlook gives each next date the reminder whole days later, at the same time on the clock of this computer. So each date has its own, and it does not matter
        // into which tasks the import divides the dates: an export after a tick, or in a later year, divides them at other dates.
        DateTime? rings = reminder is { } r ? Minute(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(r, DateTimeKind.Utc), TimeZoneInfo.Local)) : null;
        UInt128[] On(DateTime day, UInt128 hour) { UInt128[] its = [.. all, hour]; its[1] = Hash(rings is { } clock ? clock.AddDays((day - from).Days).ToString("s", CultureInfo.InvariantCulture) : ""); return its; }
        // Each date says which of the two days the task has, so that it does not matter into how many tasks the import divides it.
        TimeSpan length = start is null ? TimeSpan.FromTicks(due is null ? 3 : 1) : due is null ? TimeSpan.FromTicks(2) : due.Value - from;
        sums.Add(from, from + length, true, On(from, hour(0, false)));
        // The pattern can begin before the current date, which can be one that was moved.
        DateTime first = repeats?.FirstStartLocal.Date is { Year: > 1601 } begins && begins < from ? begins : from;
        HashSet<DateTime> onto = extra.ToHashSet();
        if (repeats is not null) foreach (DateTime day in RecurrencePlanner.OutlookDates(repeats, first, last is { } l && l < Last(repeats, sums) ? l : Last(repeats, sums)).Where(d => d.Date > from && !gone.Contains(d.Date)).Select(d => d.Date).Concat(onto.Where(d => d > from)).Distinct()) sums.Add(day, day + length, true, On(day, hour((day - from).Days, onto.Contains(day))));
    }

    /// <summary>The exact times of a task, for the date that is so many days later. Zero when it has only days.</summary>
    /// <param name="field">The value of a user-defined field: the time on the clock of the computer.</param>
    private static Func<int, bool, UInt128> HourOf(ItemMark? mark, Func<string, string?> field, DateTime? start, DateTime? due)
    {
        ItemZone? here = TaskItemReader.ZoneNamed(mark?.Here, start ?? due ?? DateTime.UnixEpoch);
        // The mark of a task of another zone has the first date of all, and the task can stand on a later one.
        bool other = mark?.Days is not null;
        var from = Time(mark?.At, mark?.Start, "Start time", mark?.Zone, start); var until = Time(mark?.AtDue, mark?.Due, "Due time", mark?.EndZone, due);
        if (here is null && mark is not null || start is not null && from is null || due is not null && until is null) return (_, _) => 0;
        return (days, moved) =>
        {
            int by = days;
            // With another zone there is a mark, and a mark without a zone of this computer did not come this far.
            if (other && (from ?? until) is { Zone: { } zone } one)
            {
                // In its zone the date is so many days after the first one, or a day more or less: the one that is on this day here. A moved date is not the one that the pattern has there.
                DateTime day = (start ?? due)!.Value.AddDays(days); int n = (day - here!.Clock(one.At).Date).Days;
                by = (moved ? new[] { n - 1, n + 1, n } : mark!.Later ? [n + 1, n, n - 1] : [n, n - 1, n + 1]).Where(i => here.Clock(zone.Utc(zone.Clock(one.At).AddDays(i))).Date == day).DefaultIfEmpty(n).First();
            }
            return (UInt128)On(from, by) << 64 | On(until, by);
        };

        // A time in UTC with its zone, or one on every clock.
        (DateTime At, ItemZone? Zone)? Time(string? at, string? whole, string name, string? of, DateTime? day)
        {
            if (day is not { } d) return null;
            // A copy without the mark: the hour of the field, on every clock.
            if (mark is null) return DateTime.TryParseExact(field(name), ["yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime plain) && plain.Date == d ? (plain, null) : null;
            if (here is null) return null;
            foreach (string? said in new[] { at, whole })
                if (said is { Length: > 8 } && (FollowUpCalendar.TimeOf(said) is { } utc ? (utc, TaskItemReader.ZoneNamed(of, utc) ?? ItemZone.Fixed(TimeSpan.Zero)) : ((DateTime, ItemZone?)?)null) is { } exact && (other || here.Clock(exact.Item1).Date == d)) return exact;
            string[] forms = ["yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyyMMdd'T'HHmmss"];
            foreach (string? said in new[] { field(name), whole })
                if (DateTime.TryParseExact(said, forms, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime clock) && clock.Date == d)
                    return TimeZoneResolver.Resolve(of).IsFloating ? (clock, null) : here.IsTwice(clock) ? null : (here.Utc(clock), TaskItemReader.ZoneNamed(of, here.Utc(clock)) ?? ItemZone.Fixed(TimeSpan.Zero));
            // It has another day now, and the time of before.
            if (FollowUpCalendar.TimeOf(at ?? whole ?? "") is { } was && TaskItemReader.ZoneNamed(of, was) is { } zone)
                foreach (int n in new[] { 0, -1, 1 })
                    if (zone.Utc(d.AddDays(n) + zone.Clock(was).TimeOfDay) is var moment && here.Clock(moment).Date == d) return (moment, zone);
            if (DateTime.TryParseExact(at ?? whole, forms[2], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime any)) return (d + any.TimeOfDay, null);
            return null;
        }
        // Ticks of whole seconds are even, so there is room to say that a time has no zone.
        static ulong On((DateTime At, ItemZone? Zone)? time, int days) => time is not { } t ? 0
            : t.Zone is not { } zone ? (ulong)t.At.AddDays(days).Ticks + 2 : (ulong)(days == 0 ? t.At : zone.Utc(zone.Clock(t.At).AddDays(days))).Ticks;
    }

    private sealed record Row(string Name, string? Address, int Kind, int Answer, bool Leads, bool Gone);
    private static List<Row> Rows(MessageObject note)
    {
        var all = new List<Row>();
        for (int i = 0; i < note.RecipientCount; i++)
        {
            TableContext table = note.RecipientsTable; int row = i;
            int Number(int id) => table.ContainsPropertyColumn((PropertyID)id, PropertyTypeName.PtypInteger32) ? table.GetInt32Property(row, (PropertyID)id) ?? 0 : 0;
            string? address = new[] { 0x39FE, 0x3003 }.Select(id => StoredText.Column(note, row, (PropertyID)id)).FirstOrDefault(PstMailReader.IsMailbox);
            all.Add(new(StoredText.Column(note, row, (PropertyID)0x3001) ?? StoredText.Column(note, row, (PropertyID)0x5FF6) ?? address ?? "", address, Number(0x0C15) & 0xF, Number(0x5FFF), (Number(0x5FFD) & 2) != 0, (Number(0x5FFD) & 0x20) != 0));
        }
        return all;
    }

    private static int Given(int answer) => answer is 2 or 3 or 4 ? answer : 0;     // no answer has two numbers
    private static (UInt128, UInt128, UInt128) People(List<Row> rows) => People(rows.Where(r => !r.Leads).Select(r => (r.Name, r.Address, r.Kind, r.Answer)));
    private static (UInt128, UInt128, UInt128) People(IReadOnlyList<AppointmentAttendee> people, AppointmentAttendee? organizer) => People(people.Where(p => !p.IsOrganizer).Concat(organizer?.AsGuest is { } guest ? [guest] : []).SelectMany(p => p.Again.Prepend(p)).Select(p => (p.DisplayName, (string?)p.Email, (int)p.Kind + 1, (int)p.Response)));
    private static (UInt128, UInt128, UInt128) People(IEnumerable<(string Name, string? Address, int Kind, int Answer)> all) =>
        (Hash(all.Select(p => $"{(p.Name.Length > 0 ? Plain(p.Name) : p.Address)}|{p.Kind}").Order(StringComparer.Ordinal)), Hash(all.Select(p => $"{(p.Name.Length > 0 ? Plain(p.Name) : p.Address)}|{Given(p.Answer)}").Order(StringComparer.Ordinal)), Hash(all.Select(p => p.Address?.ToLowerInvariant() ?? "").Order(StringComparer.Ordinal)));

    /// <summary>What an attached mail is read with.</summary>
    private sealed record Around(PSTFolder Folder, Lazy<DirectoryAddresses> Directory, CancellationToken Token);

    private static UInt128 Files(MessageObject note, Around around)
    {
        UInt128 all = 0;
        for (int i = 0; i < note.AttachmentCount; i++)
        {
            AttachmentObject file = note.GetAttachmentObject(i);
            if (ItemReader.IsDate(file)) continue;
            if (file.OpenMailNode() is not null)
            {
                if (AttachedMail.Of(note, i, around.Folder, around.Directory, around.Token) is { } mail) all += OfFile(SHA256.HashData(mail.File), null);
                continue;
            }
            if (OleObject.Of(file, around.Token) is { } held)
            {
                using Stream inside = held.Open();
                all += OfFile(SHA256.HashData(inside), PictureLink.Of(file.PC));
                continue;
            }
            if ( (file.PC.GetInt32Property(PropertyID.PidTagAttachMethod) ?? 1) is not 1 || file.PC.GetRecordByPropertyID(PropertyID.PidTagAttachData) is not { wPropType: PropertyTypeName.PtypBinary } data) continue;
            using Stream content = file.PC.OpenExternalRecordData(data);
            all += OfFile(SHA256.HashData(content), PictureLink.Of(file.PC));
        }
        return all;
    }
    private static UInt128 Files(IReadOnlyList<CalendarAttachment> files) => files.Where(f => f.InlineData is not null).Aggregate((UInt128)0, (sum, f) => sum + OfFile(SHA256.HashData(f.InlineData!), f.Link));
    private static UInt128 OfFile(byte[] content, PictureLink? link) => Hash($"{Convert.ToHexString(content)} {link}");

    /// <summary>The letters of the text, and those of the formatted one.</summary>
    private static (UInt128 Plain, UInt128 Html, UInt128 Pictures) Text(ItemValues v)
    {
        string? web = v.Html() is { Data.Length: > 0 } html ? html.Unicode ? Encoding.UTF8.GetString(html.Data) : TextDecoder.DecodeStored(html.Data, v.Number("3FDE"), v.Number("3FFD"))?.Text : null;
        StoredText.Body body = StoredText.Choose(v.Text("1000"), web, v.Bytes("1009") is { Length: > 0 } data ? RtfBodyConverter.Convert(data, _ => { }, default) : null, v.Number("1016"));
        // Those that the RTF itself holds are files beside the page.
        IReadOnlyList<RtfPicture> pictures = body.Html is null ? [] : body.Rtf?.Pictures ?? [];
        return Text(body.Plain, body.Web ? web : body.Html) with { Item3 = pictures.Aggregate((UInt128)0, (sum, p) => sum + OfFile(SHA256.HashData(p.Data), ItemReader.InRtf(p))) };
    }
    private static (UInt128, UInt128, UInt128) Text(string? plain, string? html)
    {
        string page = string.IsNullOrEmpty(html) ? "" : PstWriter.HtmlToPlainText(html);
        return (Letters(plain is { Length: > 0 } ? plain : page), Letters(page), 0);
    }

    private static string State(int busy, bool off, int privacy, int importance) => $"{(off ? "off" : busy is >= 0 and <= 4 ? busy : 2)} {(privacy is 2 or 3 ? privacy : 0)} {importance}";
    private static string TaskState(int state, int percent, DateTime? done, int importance, int privacy) => $"{state} {percent} {done:yyyy-MM-dd} {importance} {(privacy is 2 or 3 ? privacy : 0)}";
    private static UInt128[] Of(Values v) => [Hash(v.Title), Hash(v.Place), v.Text.Plain, v.Categories, v.People.Who, v.Files + v.Text.Pictures, Hash($"{v.Minutes}"), Hash(v.State), v.People.Answers, v.People.Addresses, Hash(v.Organizer?.ToLowerInvariant() ?? ""), Hash(v.Status), v.Text.Html, Hash($"{v.Silent}")];
    private static UInt128 Hash(IEnumerable<string> all) => Hash(string.Join("\0", all.Select(Plain)));
    private static UInt128 Hash(string text) => System.Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    // A line cannot have a control character, and the report says when one was left out. Spaces and lines of a text differ with its form.
    // A line break of any kind stands for one, so that two words never run together.
    private static string Plain(string? text) => string.Concat((text ?? "").Replace("\r\n", "\n").Select(c => c is '\r' or '\n' or '\v' ? ' ' : c).Where(c => !char.IsControl(c))).Trim();
    private static UInt128 Letters(string? text) => Hash(string.Concat((text ?? "").Where(c => !char.IsControl(c) && !char.IsWhiteSpace(c))));
    private static DateTime ClockIn(TimeZoneInfo zone, DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);
    // A time that the clock skips has the offset from before it, and of a time that comes twice the first one counts.
    private static DateTime Utc(DateTime clock, TimeZoneInfo zone) => zone.IsInvalidTime(clock) ? clock - zone.GetUtcOffset(clock.AddDays(-1)) : zone.IsAmbiguousTime(clock) ? clock - zone.GetAmbiguousTimeOffsets(clock).Max() : clock - zone.GetUtcOffset(clock);
    // What Thunderbird takes for a time with a zone, see ItemZone.Thunderbird.
    private static DateTime Thunderbird(DateTime clock, TimeZoneInfo zone) => zone.IsInvalidTime(clock) ? clock - zone.GetUtcOffset(clock.AddHours(15)) : zone.IsAmbiguousTime(clock) ? clock - zone.GetAmbiguousTimeOffsets(clock).Min() : clock - zone.GetUtcOffset(clock);
    private static int DaysIn(TimeSpan length) => Math.Max(1, (int)Math.Round(length.TotalDays));
    private static DateTime Day(DateTime clock) => clock.AddHours(12).Date;
    private static DateTime Minute(DateTime t) => new(t.Ticks - t.Ticks % TimeSpan.TicksPerMinute);
    private static DateTime? To(DateTime? stamp) => stamp is { } time ? Second(time) : null;
    private static DateTime Second(DateTime t) => new(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond);
    private static int UntilOf(DateTime? start) => Math.Max(CalendarEventMapper.UtcNow.Year, start is { Year: < 4501 } day ? day.Year : 0) + Years;
    private static DateTime Last(RecurrenceSpec spec, Sums sums) => new DateTime(sums.Until, 1, 1) is var far && spec.LastDay is { } last && last < far ? last : far;
}
