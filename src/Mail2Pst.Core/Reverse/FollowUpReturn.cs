// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Msf;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using Microsoft.Data.Sqlite;

namespace Mail2Pst.Core.Reverse;

/// <param name="Flag">With the whole title, also when it is the subject of the mail.</param>
/// <param name="TimeOmitted">A date had a time of day, which Outlook does not show.</param>
/// <param name="StarDiffers">The task was finished or opened again, so the flag says something else than the star.</param>
internal sealed record ReturnedFlag(FollowUpFlag Flag, bool TimeOmitted, bool StarDiffers);

/// <summary>
/// Finds the mail that each task from an earlier export belongs to, so that the task becomes its follow-up flag again.
/// The task says what the user last chose. The mail is known by its content alone, so a changed, deleted or copied mail
/// gets nothing, and the task then stays a task.
/// </summary>
internal sealed partial class FollowUpReturn
{
    private sealed record Entry(string? Store, string? Calendar, string Id, string MailHash, int WasStatus, ReturnedFlag? Flag);

    private readonly Dictionary<(string Path, string Place), ReturnedFlag> _mails = [];
    private readonly Dictionary<(string Store, string? Calendar, string Id), HashSet<string>> _taken = [];     // and the files with its mail

    internal ReturnedFlag? Of(string path, Models.MailMessage mail) => PlaceOf(mail) is { } place ? _mails.GetValueOrDefault((path, place)) : null;

    private static string? PlaceOf(Models.MailMessage mail) => mail.StoreName ?? mail.MboxOffset?.ToString(CultureInfo.InvariantCulture);

    /// <summary>Whether the task is now the flag of a mail in the same PST.</summary>
    internal bool Took(PstOutputPlan plan, string store, RawTodo? task) =>
        task?.Id is { } id && _taken.TryGetValue((Path.GetFullPath(store), task.CalId, id), out var files) && plan.SourceMappings.Exists(m => files.Contains(m.Source.Path));

    internal static FollowUpReturn Find(IReadOnlyList<PstOutputPlan> plans, IReadOnlyDictionary<string, MsfEnrichmentOptions> options,
        string? profile, ConversionReport report, CancellationToken token)
    {
        var found = new FollowUpReturn();
        var entries = new List<Entry>();
        foreach (var store in plans.SelectMany(p => p.TaskMappings).GroupBy(t => Path.GetFullPath(t.Source.StorePath)))
        {
            var calendars = store.Select(t => t.Source.CalId ?? "").ToHashSet(StringComparer.Ordinal);
            try
            {
                if (IcsCalendarReader.IsFile(store.Key) || SqliteCalendarReader.HasProperty(store.Key, FollowUpCalendar.Mark))
                    entries.AddRange(calendars.SelectMany(IcsCalendarReader.For(store.Key).Read(store.Key).Of).Distinct()
                        .SelectMany(c => c.TodoGroups).Select(g => EntryOf(store.Key, g)).OfType<Entry>());
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or SqliteException or UnauthorizedAccessException) { }    // reported when its tasks are read
        }

        // Without a calendar the export was never opened as a profile, so its file is the only place with the flags. In a
        // profile the calendar is newer, and what is not there was never imported or was deleted.
        int unread = 0;
        var offered = new List<Entry>();
        // The user can have opened the file itself as a calendar. Then it was read above, or no calendar of it was chosen.
        var opened = plans.SelectMany(p => p.TaskMappings.Select(t => t.Source.StorePath).Concat(p.AppointmentMappings.Select(a => a.Source.StorePath))).Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string file in FilesBeside(profile, plans).Where(f => !opened.Contains(f)))
        {
            bool used = !Directory.Exists(Path.Combine(Path.GetDirectoryName(file)!, "calendar-data"));
            try
            {
                foreach (RawTodoGroup group in FollowUpCalendar.Read(file))
                    if (EntryOf(null, group) is not { } entry) unread++;
                    else if (used) entries.Add(entry);
                    else if (!entries.Exists(e => e.Id == entry.Id)) offered.Add(entry);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { unread++; }
        }
        if (entries.Count + offered.Count > 0) found.Match(entries, offered, plans, options, report, ref unread, token);
        report.RecordCount("", "follow-up-file-unread", IssueOrigin.Converter, unread);
        return found;
    }

    // The user can also have chosen a folder inside the export.
    private static IEnumerable<string> FilesBeside(string? profile, IReadOnlyList<PstOutputPlan> plans)
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? place in plans.SelectMany(p => p.SourceMappings).Select(m => Path.GetDirectoryName(Path.GetFullPath(m.Source.Path))).Append(profile is null ? null : Path.GetFullPath(profile)))
            for (string? folder = place; folder is not null && folders.Add(folder); folder = Path.GetDirectoryName(folder)) { }
        return folders.Select(f => Path.Combine(f, FollowUpCalendar.FileName)).Where(File.Exists);
    }

    private void Match(List<Entry> entries, List<Entry> offered, IReadOnlyList<PstOutputPlan> plans, IReadOnlyDictionary<string, MsfEnrichmentOptions> options,
        ConversionReport report, ref int unread, CancellationToken token)
    {
        var mails = entries.Concat(offered).Select(e => e.MailHash).Distinct().ToDictionary(h => h, _ => new List<(string Path, string Place, bool Star)>());
        byte[] buffer = new byte[1 << 16];
        foreach (var source in plans.SelectMany(p => p.SourceMappings).Select(m => m.Source).DistinctBy(s => s.Path))
        {
            try { Search(source); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }    // reported when its mail is read
        }

        int notUsed = 0;
        foreach (var group in entries.GroupBy(e => e.MailHash))
        {
            // One task in two calendars is still one flag. Between equal mails nobody can tell which task is whose.
            var ids = group.Select(e => e.Id).Distinct().Count();
            Entry first = group.First();
            var its = mails[group.Key].Where(m => m.Star == (first.WasStatus == FollowUpFlag.Flagged)).ToList();
            if (first.Flag is { } flag && ids == its.Count && group.All(e => e.Flag == flag && e.WasStatus == first.WasStatus))
            {
                foreach (var mail in its) _mails[(mail.Path, mail.Place)] = flag;
                foreach (Entry entry in group)
                    if (entry.Store is not null) _taken[(entry.Store, entry.Calendar, entry.Id)] = its.Select(m => m.Path).ToHashSet();
                continue;
            }
            foreach (Entry entry in group)
                if (entry.Store is null && its.Count == 0) notUsed++;   // left out, changed, deleted or without its star
                else if (entry.Store is null) unread++;
                else report.RecordTaskWarning("A task from the follow-up flags of an earlier export stays a task. Its mail was changed, deleted, copied or lost its star, or the task has something that a flag cannot hold.", "follow-up-unmatched", IssueOrigin.Notice);
        }

        notUsed += offered.Count(e => mails[e.MailHash].Exists(m => m.Star == (e.WasStatus == FollowUpFlag.Flagged) && !_mails.ContainsKey((m.Path, m.Place))));
        report.RecordCount("", "follow-up-not-used", IssueOrigin.Notice, notUsed);

        void Search(Config.SourceConfig source)
        {
            if (source.Type.Equals(MaildirStore.Type, StringComparison.OrdinalIgnoreCase)) { SearchFiles(source); return; }
            using var file = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            var parser = new MboxParser(measureOnly: true, rawSpillThreshold: 4L << 20);
            SourceEnrichmentContext? index = null;
            bool looked = false;
            foreach (var (start, end) in parser.Places(source.Path, null))
            {
                token.ThrowIfCancellationRequested();
                if (!mails.TryGetValue(MailHash.Of(At(start), end - start, buffer), out var list)) continue;
                if (!looked) index = SourceEnrichmentContext.TryCreate(source, options[source.Path], new ConversionReport());
                looked = true;
                if (parser.ReadAt(source.Path, start, end) is not { } mail) continue;
                bool there = index?.Apply(mail) ?? true;
                if (there && !mail.IsExpunged) list.Add((source.Path, PlaceOf(mail)!, mail.IsFlagged));
            }
            FileStream At(long place) { file.Position = place; return file; }
        }

        void SearchFiles(Config.SourceConfig source)
        {
            var parser = new MboxParser(measureOnly: true, rawSpillThreshold: 4L << 20);
            var context = new MboxParser.FolderContext(source.Path);
            SourceEnrichmentContext? index = null;
            bool looked = false;
            foreach (MaildirStore.MailFile file in MaildirStore.Files(source.Path).Where(f => f.Listed is not null))
            {
                token.ThrowIfCancellationRequested();
                List<(string, string, bool)>? list;
                try
                {
                    using var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
                    if (!mails.TryGetValue(MailHash.Of(stream, stream.Length, buffer, quoted: false), out list)) continue;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }      // reported when its mail is read
                if (!looked) index = SourceEnrichmentContext.TryCreate(source, options[source.Path], new ConversionReport());
                looked = true;
                if (parser.ParseFile(file.Path, new Models.SourceReference { SourcePath = source.Path }, context, out _).Message is not { } mail) continue;
                foreach (Models.MailAttachment attachment in mail.OwnedFiles) attachment.Content.Dispose();
                mail.StoreName = file.Listed;
                index?.Judge(mail);      // the index says whether it was deleted
                if ((index?.Apply(mail) ?? true) && !mail.IsExpunged) list.Add((source.Path, file.Listed!, mail.IsFlagged));
            }
        }
    }

    [GeneratedRegex(@"^1 status=([012]) colour=(-?[0-9]{1,9}) mail=([0-9a-f]{64})(?: marked=([0-9]{8}T[0-9]{6}Z))?(?: done=([0-9]{8}T[0-9]{6}Z))?( todo=1)?(?: order=([0-9]+/[0-9]*))?( times=1)?(?: at=([A-Za-z0-9_+/-]{0,64}),([A-Za-z0-9_+/-]{0,64}))?$", RegexOptions.CultureInvariant)]
    private static partial Regex MarkForm();

    // Everything that Thunderbird keeps of the exported task, and what it notes itself.
    private static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        "DESCRIPTION", "PERCENT-COMPLETE", "URL", FollowUpCalendar.Mark, "X-MOZ-SNOOZE-TIME", "X-MOZ-LASTACK", "X-MOZ-GENERATION", "SEQUENCE", "DTSTAMP", "CREATED", "LAST-MODIFIED",
    };

    /// <summary>Null when the task is not one of ours.</summary>
    private static Entry? EntryOf(string? store, RawTodoGroup group)
    {
        if (group.Master is not { Id: { } id } task || Property(task, FollowUpCalendar.Mark) is not { } text || MarkForm().Match(text) is not { Success: true } mark) return null;
        int was = int.Parse(mark.Groups[1].Value, CultureInfo.InvariantCulture);
        ReturnedFlag? flag = null;
        try { if (group.Overrides.Count == 0) flag = FlagOf(task, was, mark); }
        catch (Exception ex) when (ex is ArgumentException or OverflowException) { }     // a date that no calendar has
        return new(store, task.CalId, id, mark.Groups[3].Value, was, flag);
    }

    // Thunderbird keeps a text that was edited in the window of the task as HTML too. A flag has no place for a format.
    private static bool IsPlainText(RawParameter parameter)
    {
        const string start = "data:text/html,";
        if (parameter.Key1 != "DESCRIPTION" || parameter.Key2 != "ALTREP" || parameter.Value?.StartsWith(start, StringComparison.Ordinal) != true) return false;
        return Tag().Matches(Uri.UnescapeDataString(parameter.Value[start.Length..])).All(tag => tag.Groups["plain"].Success ||
            tag.Groups["text"].Value is { Length: > 0 } text && tag.Groups["href"].Value is var href && (href == text || href == "http://" + text || href == "mailto:" + text));
    }

    // The plain ones are line breaks and what Thunderbird itself makes of a text like *this* when it shows it.
    [GeneratedRegex("""<(?:(?<plain>br ?/?|/?(?:div|p)|/[a-z]+|[a-z]+ class="moz-txt-(?!link)[a-z]+")|a class="moz-txt-link-[a-z0-9]+" href="(?<href>[^"<>]*)">(?<text>[^<>]*)</a|[^>]*)>""", RegexOptions.CultureInvariant)]
    private static partial Regex Tag();

    // A reminder that comes again, which Outlook does not have.
    [GeneratedRegex(@"^(REPEAT|DURATION)[:;]", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Again();

    /// <summary>Whether the file gives every flag back.</summary>
    internal static bool Holds(string file, IReadOnlyList<FollowUpTask> tasks)
    {
        List<RawTodoGroup> read;
        try { read = FollowUpCalendar.Read(file); }
        catch (FormatException) { return false; }
        return read.Count == tasks.Count && read.Zip(tasks).All(p => EntryOf(null, p.First) is { Flag.Flag: { } flag } entry && entry.MailHash == p.Second.MailHash &&
            FollowUpCalendar.Same(flag.Title, p.Second.Flag.Title ?? p.Second.Subject) && FollowUpCalendar.Same(flag.Text, p.Second.Flag.Text) && Times(flag) == Times(p.Second.Flag));
        static FollowUpFlag Times(FollowUpFlag f) => f with { Title = null, Text = null, Start = Second(f.Start), Due = Second(f.Due), Reminder = Second(f.Reminder), Snoozed = Second(f.Snoozed), Completed = Second(f.Completed), CompletedAt = Second(f.CompletedAt) };
        static DateTime? Second(DateTime? time) => time is { } t ? new DateTime(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond) : null;
    }

    private static string? Place(string text) =>
        long.TryParse(text.Split('/')[0], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks) && ticks <= DateTime.MaxValue.Ticks && PstDates.Fits(new DateTime(ticks)) ? text : null;

    /// <summary>Null when the task has something that a flag cannot hold.</summary>
    private static ReturnedFlag? FlagOf(RawTodo task, int was, Match mark)
    {
        int colour = int.Parse(mark.Groups[2].Value, CultureInfo.InvariantCulture);
        DateTime? marked = FollowUpCalendar.TimeOf(mark.Groups[4].Value), day = FollowUpCalendar.TimeOf(mark.Groups[5].Value);
        bool toDo = mark.Groups[6].Success, times = mark.Groups[8].Success;
        string? percent = task.TodoComplete?.ToString(CultureInfo.InvariantCulture) ?? Property(task, "PERCENT-COMPLETE");
        bool finished = string.Equals(task.IcalStatus, "COMPLETED", StringComparison.OrdinalIgnoreCase);
        if (!finished && !(string.IsNullOrEmpty(task.IcalStatus) || task.IcalStatus.Equals("NEEDS-ACTION", StringComparison.OrdinalIgnoreCase)) ||
            percent is not (null or "0") && !(finished && percent == "100") ||
            task.Properties.Exists(p => !Known.Contains(p.Key)) || Property(task, "URL") is { } url && !url.StartsWith("mid:", StringComparison.OrdinalIgnoreCase) ||
            task.Priority is not (null or 0) || task.Privacy is not (null or "" or "PUBLIC") || task.RecurrenceId is not null || task.Alarms.Count > 1 ||
            task.Recurrence.Count + task.Attendees.Count + task.Attachments.Count + task.Relations.Count > 0 || !task.Parameters.TrueForAll(IsPlainText)) return null;

        bool timeOmitted = false;
        if (!Day(task.TodoEntry, task.TodoEntryTz, mark.Groups[9].Value, out DateTime? start, out DateTime? startsAt, out string? startTime) ||
            !Day(task.TodoDue, task.TodoDueTz, mark.Groups[10].Value, out DateTime? due, out DateTime? dueAt, out string? dueTime)) return null;

        DateTime? reminder = null, snoozed = null;
        if (task.Alarms.Count == 1)
        {
            string text = task.Alarms[0].IcalString ?? "";
            if (ICalTextParser.ParseAlarm(text).Value is not { } alarm || !"DISPLAY".Equals(alarm.Action, StringComparison.OrdinalIgnoreCase) || Again().IsMatch(text)) return null;
            bool ofEnd = alarm.Related == "END";
            reminder = alarm.AbsoluteTimeUtc ?? ((ofEnd ? dueAt : startsAt) is { } from && alarm.RelativeOffset is { } offset ? CalendarExtras.OnClock(from, offset, ofEnd ? task.TodoDueTz : task.TodoEntryTz) : null);
            if (reminder is null) return null;
            if (Property(task, "X-MOZ-SNOOZE-TIME") is { } later && FollowUpCalendar.TimeOf(later) is { } time && time > reminder) snoozed = time;
            DateTime? dismissed = task.AlarmLastAck is { } ack ? PrTime.FromMicros(ack)!.Value.UtcDateTime : null;
            // Dismissed for this time, or no longer of use because the task is done now.
            if (dismissed >= (snoozed ?? reminder) || finished && was != FollowUpFlag.Finished) reminder = snoozed = null;
        }

        DateTime? completed = null, at = null;
        if (finished && PrTime.FromMicros(task.TodoCompleted)?.UtcDateTime is { } done)
        {
            // As it was, or the time at which the user finished it in Thunderbird. Outlook keeps the day beside it.
            if (was == FollowUpFlag.Finished && done == (day ?? marked)) (completed, at) = (day, marked);
            else (completed, at) = (MidnightOf(TimeZoneInfo.ConvertTimeFromUtc(done, TimeZoneInfo.Local).Date), done);
        }
        int status = finished ? FollowUpFlag.Finished : was == 0 ? 0 : FollowUpFlag.Flagged;
        const int red = 6;
        int shown = status == FollowUpFlag.Flagged ? was == FollowUpFlag.Finished && colour == 0 ? red : colour : status == was ? colour : 0;
        var flag = new FollowUpFlag(status, shown, Property(task, "DESCRIPTION") is { Length: > 0 } words ? Lines(words) : null, task.Title ?? "", start, due, reminder, snoozed, completed, at, toDo, Place(mark.Groups[7].Value), startTime, dueTime);
        if (new[] { start, due, reminder, snoozed, completed, at }.Any(d => d is { } date && !PstDates.Fits(date))) return null;
        return new(flag, timeOmitted, (status == FollowUpFlag.Flagged) != (was == FollowUpFlag.Flagged));

        // Outlook has days. Thunderbird keeps a day that the user chose as midnight in a time zone.
        // The file has a time in UTC, and beside it the zone in which it was chosen.
        bool Day(long? micros, string? zone, string chosenIn, out DateTime? day, out DateTime? instant, out string? at)
        {
            day = instant = null; at = null;
            if (PrTime.FromMicros(micros)?.UtcDateTime is not { } value) return true;
            TimeZoneResolution known = TimeZoneResolver.Resolve(zone);
            if (known.Warning is not null || known.Zone is null && !known.IsFloating) return false;
            if (chosenIn.Length > 0 && known.Zone == TimeZoneInfo.Utc && TimeZoneResolver.Resolve(chosenIn) is { Zone: not null } own) known = own;
            else if (times && known.Zone == TimeZoneInfo.Utc) { day = instant = value; return true; }        // a time that another program wrote, see FollowUpCalendar.Date
            DateTime local = known.Zone is null ? value : TimeZoneInfo.ConvertTimeFromUtc(value, known.Zone);
            instant = known.Zone is null ? MidnightOf(local.Date) + local.TimeOfDay : value;
            day = DateTime.SpecifyKind(local.Date, DateTimeKind.Utc);
            if (local.TimeOfDay == TimeSpan.Zero) return true;
            timeOmitted = true;
            if ((at = FollowUpTime.For(day, FollowUpTime.Of(value, known))) is null) return false;      // then the task stays, with its time
            return true;
        }
    }

    /// <summary>The start of a day on this computer, in UTC, as Outlook stores it beside the day.</summary>
    internal static DateTime MidnightOf(DateTime day) => MidnightOf(day, TimeZoneInfo.Local);
    internal static DateTime MidnightOf(DateTime day, TimeZoneInfo zone)
    {
        DateTime local = DateTime.SpecifyKind(day, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(30);    // where summer time begins at midnight
        // Of two midnights Outlook takes the first.
        return zone.IsAmbiguousTime(local) ? DateTime.SpecifyKind(local - zone.GetAmbiguousTimeOffsets(local).Max(), DateTimeKind.Utc) : TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }

    private static string Lines(string text) => text.Replace("\r\n", "\n").Replace("\n", "\r\n");

    private static string? Property(RawTodo task, string key) =>
        task.Properties.Find(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value is { } value ? Encoding.UTF8.GetString(value) : null;
}
