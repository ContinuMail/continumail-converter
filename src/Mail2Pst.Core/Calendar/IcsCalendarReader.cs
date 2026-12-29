// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Reporting;
using NodaTime;
using NodaTime.TimeZones;

namespace Mail2Pst.Core.Calendar;

/// <summary>
/// Reads a calendar that is an .ics file, into the rows that Thunderbird would store for it. It follows CalICSCalendar and CalIcsParser:
/// a file that is damaged or not UTF-8 shows nothing there, so it is an error here, and of two items with one ID the last one counts.
/// </summary>
public sealed class IcsCalendarReader : ICalendarReader
{
    /// <summary>Whether it is one. The name can be anything, and only a database says at its start what it is.</summary>
    internal static bool IsFile(string path)
    {
        if (path.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase)) return false;
        if (path.EndsWith(".ics", StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] start = new byte[16];
            return file.ReadAtLeast(start, start.Length, throwOnEndOfStream: false) < start.Length || !start.AsSpan().SequenceEqual("SQLite format 3\0"u8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }     // the reader says why
    }

    /// <summary>Leaves the times as the lines have them, see <see cref="Reverse.Items.SafeTimes"/>.</summary>
    internal bool AsWritten { get; init; }

    /// <summary>The reader for a calendar in this file.</summary>
    internal static ICalendarReader For(string path) => IsFile(path) ? new IcsCalendarReader() : new SqliteCalendarReader();

    /// <summary>One calendar, whose ID is empty because the file does not have it.</summary>
    /// <exception cref="IOException">The file cannot be read, or something writes into it all the time.</exception>
    /// <exception cref="InvalidDataException">It is damaged or not UTF-8.</exception>
    public CalendarReadResult Read(string storePath)
    {
        for (int i = 1; ; i++)
        {
            var before = State();
            Exception? damaged = null; CalendarReadResult? read = null;
            try { read = ReadOnce(storePath); }
            catch (Exception ex) when (ex is FormatException or DecoderFallbackException or OverflowException) { damaged = ex; }
            if (State() == before && read is not null && !AsWritten) read.Calendars.ForEach(Reverse.Items.SafeTimes.Restore);
            if (State() == before) return read ?? throw new InvalidDataException("The calendar file is damaged or is not UTF-8.", damaged);
            if (i == 3) throw new IOException("The calendar file changed while it was read.");
        }
        (long, DateTime) State() { var file = new FileInfo(storePath); return (file.Length, file.LastWriteTimeUtc); }
    }

    private sealed class Part(string kind)
    {
        internal readonly string Kind = kind;
        internal readonly List<string> Lines = [];
        internal readonly List<Part> Parts = [];
        /// <summary>As text again, each line with its end.</summary>
        internal string Text() => $"BEGIN:{Kind}\r\n{string.Concat(Lines.Select(l => l + "\r\n"))}{string.Concat(Parts.Select(p => p.Text()))}END:{Kind}\r\n";
    }

    private static CalendarReadResult ReadOnce(string path)
    {
        var result = new CalendarReadResult();
        var calendar = new RawCalendarRead { IsWholeStore = true };
        result.Calendars.Add(calendar);
        var items = new List<(Part Part, Dictionary<string, string> Zones)>();
        var zones = new Dictionary<string, string>(StringComparer.Ordinal);
        var open = new Stack<Part>();
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(file, new UTF8Encoding(false, throwOnInvalidBytes: true), detectEncodingFromByteOrderMarks: false))
            foreach (string line in Unfolded(reader))
            {
                if (line.StartsWith("BEGIN:", StringComparison.OrdinalIgnoreCase))
                {
                    var part = new Part(line[6..].Trim().ToUpperInvariant());
                    if (open.Count == 0 != (part.Kind == "VCALENDAR")) throw new FormatException("A part outside of a calendar.");
                    if (open.Count == 0) zones = new(zones, StringComparer.Ordinal);     // the names of a calendar are its own
                    if (open.Count > 1) open.Peek().Parts.Add(part);
                    open.Push(part);
                }
                else if (line.StartsWith("END:", StringComparison.OrdinalIgnoreCase))
                {
                    if (open.Count == 0 || open.Peek().Kind != line[4..].Trim().ToUpperInvariant()) throw new FormatException("An end without a beginning.");
                    Part part = open.Pop();
                    if (open.Count != 1) continue;
                    if (part.Kind == "VTIMEZONE") { if (part.Lines.Select(Line.Of).FirstOrDefault(l => l.Name == "TZID")?.Value is { } name) zones[Plain(name)] = OwnName(part.Text()); }
                    else if (part.Kind is "VEVENT" or "VTODO") items.Add((part, zones));
                    else result.Warnings.Warn("calendar-part-not-shown", "a part of the calendar file is no appointment and no task, and Thunderbird does not show it");
                }
                else if (open.Count == 0) throw new FormatException("A line outside of a calendar.");
                else { Line.Of(line); open.Peek().Lines.Add(line); }
            }
        if (open.Count > 0) throw new FormatException("The end is missing.");

        var events = new Dictionary<string, RawEventGroup>(StringComparer.Ordinal); var tasks = new Dictionary<string, RawTodoGroup>(StringComparer.Ordinal);
        foreach ((Part part, Dictionary<string, string> own) in items)
        {
            try
            {
                if (part.Kind == "VEVENT")
                {
                    RawEvent row = EventOf(part, own, result.Warnings);
                    RawEventGroup group = Group(events, calendar.EventGroups, row.Id);
                    if (row.RecurrenceId is not null) { Again(group.Overrides, group.Overrides.FindIndex(o => o.RecurrenceId == row.RecurrenceId), row, group.Left); continue; }
                    if (group.Master is not null) group.Left.Add("a second row of the item");
                    group.Master = row;
                }
                else
                {
                    RawTodo row = TaskOf(part, own, result.Warnings);
                    RawTodoGroup group = Group(tasks, calendar.TodoGroups, row.Id);
                    if (row.RecurrenceId is not null) { Again(group.Overrides, group.Overrides.FindIndex(o => o.RecurrenceId == row.RecurrenceId), row, group.Left); continue; }
                    if (group.Master is not null) group.Left.Add("a second row of the item");
                    group.Master = row;
                }
            }
            // Thunderbird does not show the file at all then.
            catch (Exception ex) when (ex is ArgumentException or OverflowException) { throw new FormatException("A value that cannot be read.", ex); }
        }
        return result;

        // Without an ID nothing else belongs to it, but it is an item.
        static T Group<T>(Dictionary<string, T> known, List<T> all, string? id) where T : new()
        {
            if (id is not null && known.TryGetValue(id, out T? found)) return found;
            var made = new T();
            all.Add(made);
            if (id is not null) known[id] = made;
            return made;
        }
        static void Again<T>(List<T> dates, int at, T row, List<string> left) { if (at < 0) dates.Add(row); else { dates[at] = row; left.Add("a second row of a date"); } }
    }

    // A line that begins with a space or a tab goes on with the one before it (RFC 5545, 3.1).
    private static IEnumerable<string> Unfolded(StreamReader reader)
    {
        StringBuilder? open = null;
        bool first = true;
        while (reader.ReadLine() is { } line)
        {
            if (first && line.StartsWith('\uFEFF')) line = line[1..];
            first = false;
            if (line.Length > 0 && line[0] is ' ' or '\t' && open is not null) { open.Append(line, 1, line.Length - 1); continue; }
            if (open is { Length: > 0 }) yield return open.ToString();
            open = new StringBuilder(line);
        }
        if (open is { Length: > 0 } && open.ToString() is var last && !string.IsNullOrWhiteSpace(last)) yield return last;
    }

    private sealed record Line(string Name, List<(string Key, string Value)> Parameters, string Value, string Text)
    {
        internal string? this[string key] => Parameters.Find(p => p.Key == key).Value;

        /// <exception cref="FormatException">It has no name or no value.</exception>
        internal static Line Of(string text)
        {
            var parts = new List<string>();
            bool quoted = false; int from = 0, at = 0;
            for (; at < text.Length; at++)
            {
                if (text[at] == '"') quoted = !quoted;
                if (quoted || text[at] is not (';' or ':')) continue;
                parts.Add(text[from..at]);
                from = at + 1;
                if (text[at] == ':') break;
            }
            if (at == text.Length || parts[0].Length == 0) throw new FormatException("A line without a value.");
            return new(parts[0].ToUpperInvariant(), parts.Skip(1).Select(p => p.IndexOf('=') is > 0 and var i ? (p[..i].ToUpperInvariant(), IcalParseSupport.Caret(p[(i + 1)..].Replace("\"", ""))) : throw new FormatException("A parameter without a value.")).ToList(), text[from..], text);
        }
    }

    private static string Plain(string value)
    {
        if (!value.Contains('\\')) return value;
        var text = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++) text.Append(value[i] != '\\' || i + 1 == value.Length ? value[i] : value[++i] is 'n' or 'N' ? '\n' : value[i]);
        return text.ToString();
    }

    // The names are one text there, in which only a comma of a name has a backslash.
    private static string Names(string value)
    {
        var names = new List<string>(); int from = 0;
        for (int i = 0; i <= value.Length; i++)
            if (i == value.Length || value[i] == ',') { names.Add(Plain(value[from..i]).Replace(",", "\\,")); from = i + 1; }
            else if (value[i] == '\\') i++;
        return string.Join(',', names);
    }

    private static readonly HashSet<string> Texts = new("DESCRIPTION LOCATION COMMENT CONTACT STATUS CLASS TRANSP RESOURCES REQUEST-STATUS".Split(' '), StringComparer.Ordinal);

    /// <summary>A time as a row has it. A day and a time without a zone are stored as if they were UTC.</summary>
    private static (long Micros, string Zone, bool Day) TimeOf(Line line, Dictionary<string, string> zones, List<string> warnings)
    {
        string value = line.Value.Trim();
        bool day = value.Length == 8, utc = value.Length == 16 && value[15] == 'Z';
        LocalDateTime clock = ClockOf(value);
        string? name = line["TZID"];
        if (day || !utc && name is null) return (Micros(clock), "floating", day);
        if (utc) return (Micros(clock), "UTC", false);
        // "/mozilla.org/20050126_1/Europe/Berlin" is an old form of the name.
        if (name!.StartsWith("/mozilla.org/", StringComparison.Ordinal)) name = name[(name.IndexOf('/', 13) + 1)..];
        DateTimeZone? zone = name is "UTC" or "Z" ? DateTimeZone.Utc : zones.TryGetValue(line["TZID"]!, out string? text) && text.Contains(OfFile, StringComparison.Ordinal) ? null : DateTimeZoneProviders.Tzdb.GetZoneOrNull(name);
        string said = name == "Z" ? "UTC" : name;
        if (zone is null && zones.TryGetValue(line["TZID"]!, out string? rules) && TimeZoneResolver.Resolve(rules) is { Zone: { } own }) (zone, said) = (BclDateTimeZone.FromTimeZoneInfo(own), rules);
        // Thunderbird 162 knows the names of Windows too.
        if (zone is null && Named(name) is { } windows) (zone, said) = (windows, windows.Id);
        if (zone is null)
        {
            warnings.Warn("calendar-zone-unknown", "the calendar file has a time in a time zone that nobody knows, so it is the time on the clock of this computer");
            return (Micros(clock), "floating", false);
        }
        // Of two equal hours Thunderbird takes the second, and an hour that does not exist is an hour early.
        var map = zone.MapLocal(clock);
        return (Micros(map.Count > 0 ? map.Last().ToInstant() : clock.WithOffset(map.LateInterval.WallOffset).ToInstant()), said, false);
    }

    private const string OfFile = " (calendar file)";

    /// <summary>
    /// Thunderbird 162 follows the rules in the file, also when it knows a zone with other rules by that name. Such a zone gets a name of its
    /// own, so that nothing after this takes it for the known one.
    /// </summary>
    private static string OwnName(string rules)
    {
        string text = IcalParseSupport.UnfoldIcalLines(rules);
        if (Reverse.MeetingZone.FromText(text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToArray()) is not { } own || own.Zone.ToTimeZoneInfo() is not { } made || Named(own.Zone.Name) is not { } known || known == DateTimeZone.Utc) return rules;
        Instant first = Instant.FromUtc(IanaZone.Edition, 1, 1, 12, 0);
        return Enumerable.Range(0, 2 * 365).Select(d => first + Duration.FromDays(d)).All(at => known.GetUtcOffset(at).ToTimeSpan() == made.GetUtcOffset(at.ToDateTimeUtc())) ? rules
            : text.Replace("TZID:" + own.Zone.Name, "TZID:" + own.Zone.Name + OfFile, StringComparison.Ordinal);
    }

    /// <summary>The zone of a name of IANA or of Windows.</summary>
    private static DateTimeZone? Named(string name) => DateTimeZoneProviders.Tzdb.GetZoneOrNull(name)
        ?? (TzdbDateTimeZoneSource.Default.WindowsMapping.PrimaryMapping.TryGetValue(name, out string? place) ? DateTimeZoneProviders.Tzdb[place] : null);

    private static long Micros(LocalDateTime clock) => Micros(clock.InUtc().ToInstant());
    private static long Micros(Instant time) => time.ToUnixTimeTicks() / 10;

    /// <summary>
    /// Thunderbird counts on from a number that is too large or 0: the hour 24 is the next day, and 30 February is 2 March. What stands behind
    /// the seconds, other than one Z, has no meaning. A value of another form damages the file (seen in Thunderbird 162).
    /// </summary>
    private static LocalDateTime ClockOf(string value)
    {
        if (System.Text.RegularExpressions.Regex.Match(value, @"^([0-9]{4})([0-9]{2})([0-9]{2})(?:T([0-9]{2})([0-9]{2})([0-9]{2})(?!Z.).*)?$") is not { Success: true } m) throw new FormatException("A time that cannot be read.");
        return new LocalDate(N(1), 1, 1).PlusMonths(N(2) - 1).PlusDays(N(3) - 1).AtMidnight().PlusHours(N(4)).PlusMinutes(N(5)).PlusSeconds(N(6));
        int N(int group) => m.Groups[group].Success ? int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture) : 0;
    }

    private static (long, string) After((long Micros, string Zone, bool Day) start, Line length, Line begins, Dictionary<string, string> zones)
    {
        TimeSpan time = System.Text.RegularExpressions.Regex.Match(length.Value.Trim(), @"^([+-]?)P(?:(\d+)W)?(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?)?$") is { Success: true } m
            ? new TimeSpan(N(2) * 7 + N(3), N(4), N(5), N(6)) * (m.Groups[1].Value == "-" ? -1 : 1) : throw new FormatException("A length that cannot be read.");
        // Thunderbird adds hours on the clock too, also when it changes in between.
        if (start.Zone is "UTC" or "floating") return (start.Micros + time.Ticks / 10, start.Zone);
        LocalDateTime clock = ClockOf(begins.Value.Trim()).PlusTicks(time.Ticks);
        var moved = TimeOf(begins with { Value = clock.ToString("uuuuMMdd'T'HHmmss", CultureInfo.InvariantCulture) }, zones, new ForwardWarnings());
        return (moved.Micros, start.Zone);
        int N(int group) => m.Groups[group].Success ? int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture) : 0;
    }

    private const int AllDay = 8;

    private static RawEvent EventOf(Part part, Dictionary<string, string> zones, List<string> warnings)
    {
        var row = new RawEvent { Flags = 0 };
        (long, string, bool)? start = null; Line? begins = null, length = null;
        foreach (Line line in part.Lines.Select(Line.Of))
            switch (line.Name)
            {
                case "DTSTART": (start, begins) = (TimeOf(line, zones, warnings), line); (row.EventStart, row.EventStartTz, bool day) = start.Value; if (day) row.Flags = AllDay; break;
                case "DTEND": (row.EventEnd, row.EventEndTz, _) = TimeOf(line, zones, warnings); break;
                case "DURATION": length = line; break;
                case "UID": row.Id = Id(line); break;
                case "SUMMARY": row.Title = Plain(line.Value); Said(line); break;
                case "PRIORITY": row.Priority = Number(line); Said(line); break;
                case "CLASS": row.Privacy = Plain(line.Value); Said(line); break;
                case "STATUS": row.IcalStatus = Plain(line.Value); Said(line); break;
                case "RECURRENCE-ID": (row.RecurrenceId, row.RecurrenceIdTz, _) = TimeOf(line, zones, warnings); break;
                case "CREATED": row.TimeCreated = TimeOf(line, zones, warnings).Micros; break;
                case "LAST-MODIFIED": row.LastModified = TimeOf(line, zones, warnings).Micros; break;
                case "X-MOZ-LASTACK": row.AlarmLastAck = TimeOf(line, zones, warnings).Micros; break;
                default: Other(line, row.Recurrence, row.Attendees, row.Attachments, row.Relations, row.Properties, row.Parameters); break;
            }
        if (start is { } from && row.EventEnd is null)
            (row.EventEnd, row.EventEndTz) = length is not null ? After(from, length, begins!, zones) : (from.Item1 + (from.Item3 ? 86_400_000_000 : 0), from.Item2);
        Alarms(part, row.Alarms);
        return row;
        void Said(Line line) => AddParameters(line, row.Parameters);
    }

    private static RawTodo TaskOf(Part part, Dictionary<string, string> zones, List<string> warnings)
    {
        var row = new RawTodo { Flags = 0 };
        (long, string, bool)? start = null; Line? begins = null, length = null;
        foreach (Line line in part.Lines.Select(Line.Of))
            switch (line.Name)
            {
                case "DTSTART": (start, begins) = (TimeOf(line, zones, warnings), line); (row.TodoEntry, row.TodoEntryTz, bool day) = start.Value; if (day) row.Flags = AllDay; break;
                case "DUE": (row.TodoDue, row.TodoDueTz, bool dueDay) = TimeOf(line, zones, warnings); if (dueDay) row.Flags = AllDay; break;
                case "COMPLETED": (row.TodoCompleted, row.TodoCompletedTz, _) = TimeOf(line, zones, warnings); break;
                case "PERCENT-COMPLETE": row.TodoComplete = Number(line); Said(line); break;
                case "DURATION": length = line; break;
                case "UID": row.Id = Id(line); break;
                case "SUMMARY": row.Title = Plain(line.Value); Said(line); break;
                case "PRIORITY": row.Priority = Number(line); Said(line); break;
                case "CLASS": row.Privacy = Plain(line.Value); Said(line); break;
                case "STATUS": row.IcalStatus = Plain(line.Value); Said(line); break;
                case "RECURRENCE-ID": (row.RecurrenceId, row.RecurrenceIdTz, _) = TimeOf(line, zones, warnings); break;
                case "CREATED": row.TimeCreated = TimeOf(line, zones, warnings).Micros; break;
                case "LAST-MODIFIED": row.LastModified = TimeOf(line, zones, warnings).Micros; break;
                case "X-MOZ-LASTACK": row.AlarmLastAck = TimeOf(line, zones, warnings).Micros; break;
                default: Other(line, row.Recurrence, row.Attendees, row.Attachments, row.Relations, row.Properties, row.Parameters); break;
            }
        if (start is { } from && row.TodoDue is null && length is not null) (row.TodoDue, row.TodoDueTz) = After(from, length, begins!, zones);
        Alarms(part, row.Alarms);
        return row;
        void Said(Line line) => AddParameters(line, row.Parameters);
    }

    private static string? Id(Line line) => Plain(line.Value) is { Length: > 0 } id ? id : null;
    private static int? Number(Line line) => int.TryParse(line.Value.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int number) ? number : null;
    private static void AddParameters(Line line, List<RawParameter> to) => to.AddRange(line.Parameters.Select(p => new RawParameter(line.Name, p.Key, p.Value, null, null)));
    private static void Alarms(Part part, List<RawSideText> to) => to.AddRange(part.Parts.Where(p => p.Kind == "VALARM").Select(p => new RawSideText(p.Text())));

    private static void Other(Line line, List<RawSideText> rules, List<RawSideText> people, List<RawSideText> files, List<RawSideText> relations, List<RawProperty> properties, List<RawParameter> parameters)
    {
        List<RawSideText>? side = line.Name switch { "RRULE" or "RDATE" or "EXDATE" or "EXRULE" => rules, "ATTENDEE" or "ORGANIZER" => people, "ATTACH" => files, "RELATED-TO" => relations, _ => null };
        if (side is not null) { side.Add(new(line.Text + "\r\n")); return; }
        if (line.Name == "DTSTAMP") return;     // when the text was made, which Thunderbird does not show
        string value = line.Name == "CATEGORIES" ? Names(line.Value) : Texts.Contains(line.Name) ? Plain(line.Value) : line.Value;
        // More than one line with categories is one list.
        if (line.Name == "CATEGORIES" && properties.FindIndex(p => p.Key == "CATEGORIES") is >= 0 and var at) properties[at] = properties[at] with { Value = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(properties[at].Value!) + "," + value) };
        else properties.Add(new(line.Name, Encoding.UTF8.GetBytes(value), null, null));
        AddParameters(line, parameters);
    }
}
