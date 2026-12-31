// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Models;

namespace Mail2Pst.Core.Calendar;

/// <summary>What events and tasks share: the reminder that Outlook gets, and the values that it has no field for.</summary>
internal static class CalendarExtras
{
    internal const string Snooze = "X-MOZ-SNOOZE-TIME";

    /// <summary>Thunderbird makes such a series when somebody is invited to single dates of one. It is shown nowhere itself.</summary>
    public static bool IsStandIn(List<RawProperty> properties) => properties.Exists(p => p.Key.Equals("X-MOZ-FAKED-MASTER", StringComparison.OrdinalIgnoreCase));

    // Marks that Thunderbird sets for itself and shows nowhere.
    private static bool IsBookkeeping(string key) => key.ToUpperInvariant() is "DTSTAMP" or "CREATED" or "LAST-MODIFIED" or "UID" or "X-DEFAULT-ALARM"
        or "X-MOZ-GENERATION" or "X-MOZ-LASTACK" or "X-MOZ-FAKED-MASTER" or "X-MOZ-LOCATIONPATH" or "X-MOZ-SEND-INVITATIONS" or "X-MOZ-SEND-INVITATIONS-UNDISCLOSED" or "X-MOZ-INVITED-ATTENDEE"
        or "X-MOZ-RECEIVED-SEQUENCE" or "X-MOZ-RECEIVED-DTSTAMP" || key.StartsWith(Snooze, StringComparison.OrdinalIgnoreCase);

    /// <summary>The properties that no field of Outlook takes, under names that a person can read where the source has a code.</summary>
    public static List<UserField> Fields(List<RawProperty> properties, List<RawParameter> parameters, List<RawSideText> relations, params string[] taken)
    {
        var fields = new List<UserField>(); var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (RawProperty p in properties)
        {
            // Only the first of a kind is read into a field of Outlook.
            if (p.Value is not { Length: > 0 } value || IsBookkeeping(p.Key) || taken.Contains(p.Key, StringComparer.OrdinalIgnoreCase) && seen.Add(p.Key)) continue;
            fields.Add(new(NameOf(p.Key), Encoding.UTF8.GetString(value)));
        }
        foreach (RawParameter p in parameters)
        {
            if (string.IsNullOrEmpty(p.Value) || IsBookkeeping(p.Key1) || IsBookkeeping(p.Key2)) continue;
            if (IsHtml(p)) continue;
            fields.Add(new($"{NameOf(p.Key1)} {p.Key2}", p.Value));
        }
        foreach (string line in relations.Select(r => r.IcalString?.Trim()).OfType<string>().Where(s => s.Length > 0))
            fields.Add(new("Related to", line));
        return fields;
    }

    /// <summary>What a line of an attachment says beside the file, its name and its type.</summary>
    public static void AttachmentDetails(IEnumerable<RawSideText> attachments, List<UserField> fields)
    {
        foreach (string text in attachments.Select(a => a.IcalString).OfType<string>())
            if (IcalLine.Parse(text) is { } line && line.Parameters.Any(p => p.Key is not ("FMTTYPE" or "FILENAME" or "ENCODING") && !(p.Key == "VALUE" && p.Value.ToUpperInvariant() is "BINARY" or "URI") && !(p.Key == PictureLink.Parameter && PictureLink.Read(p.Value) is not null)))
            {
                string whole = IcalParseSupport.UnfoldIcalLines(text.Trim());
                bool inside = line["ENCODING"] is not null || line.Value.TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase);
                fields.Add(new("Attachment details", inside ? whole[..^line.Value.Length] : whole));   // the file itself is in the item
            }
    }

    /// <summary>Commas divide categories, and one with a backslash before it belongs to the name.</summary>
    public static IReadOnlyList<string> Categories(string? raw, List<UserField> fields)
    {
        var result = new List<string>();
        foreach (string name in Regex.Split(raw ?? "", @"(?<!\\),").Select(p => p.Replace("\\,", ",").Trim()).Where(p => p.Length > 0))
            if (name.StartsWith("X-MOZ-", StringComparison.OrdinalIgnoreCase)) fields.Add(new("Category", name)); else result.Add(name);
        var (categories, exact) = TagIdentity.Divide(result);
        fields.AddRange(exact.Select(n => new UserField("Category", n)));
        return categories.ToList();
    }

    /// <summary>A value that is not one of those that the place in Outlook can say.</summary>
    /// <summary>The repeat rules of an item that cannot repeat.</summary>
    public static IEnumerable<UserField> Rules(IEnumerable<RawSideText> lines) => lines.Where(l => !string.IsNullOrWhiteSpace(l.IcalString)).Select(l => new UserField("Repeat rule", l.IcalString!.Trim()));

    public static void KeepOther(string name, string? value, List<UserField> fields, params string[] said)
    {
        if (!string.IsNullOrWhiteSpace(value) && !said.Contains(value.Trim(), StringComparer.OrdinalIgnoreCase)) fields.Add(new(name, value));
    }

    /// <summary>The keys that cannot be told from the names of their fields.</summary>
    internal static IReadOnlyList<string> UnclearKeys(IEnumerable<RawProperty> properties, IEnumerable<RawParameter> parameters) =>
        properties.Select(p => p.Key).Concat(parameters.Select(p => p.Key1)).Where(k => !IsBookkeeping(k) && KeyOf(Shown(NameOf(k))) != k.ToUpperInvariant()).Distinct(StringComparer.OrdinalIgnoreCase).Select(k => $"{Shown(NameOf(k))}={k}").ToList();
    /// <summary>What Outlook says in the same way whether the source has such a line or not.</summary>
    internal static IReadOnlyList<string> Said(IEnumerable<RawProperty> properties, int? priority, string? privacy) =>
        properties.Where(p => p.Value is { Length: > 0 } && p.Key.ToUpperInvariant() is "TRANSP" or "SEQUENCE" or "X-MICROSOFT-DISALLOW-COUNTER" or "X-MOZ-SEND-INVITATIONS" or "X-MOZ-SEND-INVITATIONS-UNDISCLOSED" or "X-MOZ-INVITED-ATTENDEE" or "X-MOZ-RECEIVED-SEQUENCE" or "X-MOZ-RECEIVED-DTSTAMP")
            .Select(p => $"{p.Key.ToUpperInvariant()}:{Encoding.UTF8.GetString(p.Value!).Trim()}")
            .Concat(priority is { } number ? [$"PRIORITY:{number}"] : []).Concat(string.IsNullOrWhiteSpace(privacy) ? [] : [$"CLASS:{privacy.Trim()}"]).ToList();
    /// <summary>A time as a calendar file has it. The year 0 is one that Thunderbird can have.</summary>
    internal static string? Moment(long? time) => time is { } micros ? NodaTime.Instant.FromUnixTimeTicks(checked(micros * 10)).ToString("uuuuMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture) : null;

    /// <summary>When an item was made or changed. A PST has no time before 1601, so such a one is in a field, and the item does not get another one.</summary>
    internal static DateTime? Stamp(long? time, string name, List<UserField> fields)
    {
        if (time is not { } micros) return null;
        if (IsStamp(micros)) return PrTime.FromMicros(micros)!.Value.UtcDateTime;
        fields.Add(new(name, Moment(micros)!));
        return null;
    }
    internal static bool IsStamp(long micros) => micros >= (new DateTime(1601, 1, 1).Ticks - DateTime.UnixEpoch.Ticks) / 10 && micros <= (DateTime.MaxValue.Ticks - DateTime.UnixEpoch.Ticks) / 10;

    /// <summary>All of an event or a task but its ID, its times and its rules, as lines of a calendar file.</summary>
    /// <param name="columns">What Thunderbird does not keep among the properties.</param>
    internal static List<string> Lines(string? title, long? made, long? changed, long? answered, IEnumerable<(string Name, string? Value)> columns, IEnumerable<RawProperty> properties, IReadOnlyList<RawParameter> parameters, IEnumerable<RawSideText> sides, IEnumerable<RawSideText> alarms)
    {
        (string Name, string? Value)[] all = [("CREATED", Moment(made)), ("LAST-MODIFIED", Moment(changed)), ("DTSTAMP", Moment(changed ?? made)), ("X-MOZ-LASTACK", Moment(answered)), ("SUMMARY", title), .. columns];
        HashSet<string> own = all.Where(c => c.Value is not null).Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var lines = all.Concat(properties.Where(p => !own.Contains(p.Key)).Select(p => (Name: p.Key.ToUpperInvariant(), Value: p.Value is null ? null : Encoding.UTF8.GetString(p.Value)))).Where(l => l.Value is not null)
            .Select(l => l.Name + string.Concat(parameters.Where(p => p.Key1.Equals(l.Name, StringComparison.OrdinalIgnoreCase) && p.Value is not null).Select(p => $";{p.Key2}={(p.Value!.Length > 0 && p.Value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '/') ? p.Value : Reverse.Items.CalendarText.Parameter(p.Value))}"))
                + ":" + (l.Name is "SUMMARY" or "DESCRIPTION" or "LOCATION" or "COMMENT" or "CONTACT" ? Reverse.FollowUpCalendar.Text(l.Value!) : l.Value)).ToList();
        lines.AddRange(sides.Where(s => s.IcalString is not null).Select(s => IcalParseSupport.UnfoldIcalLines(s.IcalString!).Trim()));
        lines.AddRange(alarms.Where(s => s.IcalString is not null).SelectMany(s => IcalParseSupport.UnfoldIcalLines(s.IcalString!).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)));
        return lines;
    }
    // As UserFieldWriter writes it.
    private static string Shown(string name) => Writing.UserFieldWriter.NameOf(name, [])[Writing.UserFieldWriter.Prefix.Length..];

    /// <summary>The other way round. A name of our own that stands for no single key gives itself.</summary>
    internal static string KeyOf(string name) => name switch { "URL" => "URL", "Comment" => "COMMENT", "Contact" => "CONTACT", "Geographic position" => "GEO", "Resources" => "RESOURCES", _ => name.ToUpperInvariant() };

    internal static string NameOf(string key) => key.ToUpperInvariant() switch
    {
        "URL" => "URL", "COMMENT" => "Comment", "CONTACT" => "Contact", "GEO" => "Geographic position", "RESOURCES" => "Resources", "LOCATION" => "Location",
        "X-GOOGLE-CONFERENCE" or "X-MICROSOFT-SKYPETEAMSMEETINGURL" => "Online meeting", _ => key,
    };

    private static bool IsHtml(RawParameter p) => string.Equals(p.Key1, "DESCRIPTION", StringComparison.OrdinalIgnoreCase)
        && string.Equals(p.Key2, "ALTREP", StringComparison.OrdinalIgnoreCase) && Html(p.Value) is not null;

    /// <summary>The formatted text of an item, which Thunderbird keeps beside the plain one.</summary>
    public static string? Html(List<RawParameter> parameters) => parameters.FirstOrDefault(IsHtml) is { } p ? Html(p.Value) : null;

    private static string? Html(string? uri) => uri is not null && uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
        && IcalDataUri.TryDecode(uri, out string type, out byte[] bytes) && type.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) ? Encoding.UTF8.GetString(bytes) : null;

    /// <summary>
    /// Outlook has one reminder. It gets the earliest one that is still to come, as Thunderbird works it out: a reminder is
    /// over when the last answer came after it. The others are kept as they are written.
    /// </summary>
    /// <param name="ofSeries">The reminders of the series that the item is or belongs to. One at a fixed time is no reminder of each date, so it is only kept.</param>
    /// <param name="exact">False when Outlook counts whole minutes from the start.</param>
    /// <param name="oneDate">The item is a changed date of the series, which has a reminder of its own.</param>
    /// <param name="startTz">The time zones of the start and the end. A series has one distance for all its dates, so there they do not count.</param>
    public static (DateTime Fire, bool Pending, string Text)? Reminder(List<RawSideText> alarms, DateTime? start, DateTime? end, DateTime? answered, DateTime? snoozed, string title,
        List<UserField> fields, ForwardWarnings w, string item, string? startTz, string? endTz, List<RawSideText>? ofSeries = null, bool exact = true, bool oneDate = false)
    {
        var found = new List<(DateTime Fire, string Text)>();
        HashSet<DateTime> common = ofSeries is null ? new() : FixedTimes(ofSeries).ToHashSet();
        foreach (string text in alarms.Select(a => a.IcalString ?? "").Where(t => t.Trim().Length > 0))
        {
            ParseResult<ParsedAlarm> parsed = ICalTextParser.ParseAlarm(text);
            foreach (string warning in parsed.Warnings) w.Warn("alarm-parse-failed", warning);
            DateTime? fire = null;
            if (parsed.Value is { } alarm)
            {
                DateTime? anchor = alarm.Related == "END" ? end : start;
                if (alarm.AbsoluteTimeUtc is { } moment) fire = common.Contains(moment) ? null : moment;
                else if (alarm.RelativeOffset is null) w.Warn("alarm-trigger-missing", $"{item}: a reminder has no time");
                else if (anchor is null) w.Warn("alarm-anchor-missing", $"{item}: a reminder counts from a date that is missing");
                else fire = ofSeries is null || oneDate ? OnClock(anchor.Value, alarm.RelativeOffset.Value, alarm.Related == "END" ? endTz : startTz) : anchor + alarm.RelativeOffset;
                if (alarm.Action is { Length: > 0 } action && !action.Equals("DISPLAY", StringComparison.OrdinalIgnoreCase)) fire = null;   // Thunderbird shows nothing for a mail or a sound
            }
            if (fire is { } time) found.Add((time, text)); else Keep(text);
        }
        if (found.Count == 0) return null;
        if (found.Count > 1) w.Warn("alarms-truncated", $"{item}: Outlook has one reminder, {found.Count - 1} more are in fields");
        bool Pending(DateTime fire) => answered is not { } last || (snoozed > fire ? snoozed.Value : fire) > last;
        var chosen = found.OrderBy(f => !Pending(f.Fire)).ThenBy(f => f.Fire).First();
        foreach (var other in found) if (!ReferenceEquals(other.Text, chosen.Text)) Keep(other.Text);
        if (TellsMore(chosen.Text, title) || (!exact && (chosen.Fire - start)?.Ticks % TimeSpan.TicksPerMinute != 0)) Keep(chosen.Text);
        return (chosen.Fire, Pending(chosen.Fire), Lines(chosen.Text));

        void Keep(string text) => fields.Add(new("Reminder", Lines(text)));
    }

    /// <summary>Thunderbird takes the time off the clock of the item, so a day before 09:00 is 09:00 also when the clock changes in between.</summary>
    internal static DateTime OnClock(DateTime utc, TimeSpan offset, string? tz)
    {
        TimeZoneResolution found = TimeZoneResolver.Resolve(tz, utc);
        if ((found.IsFloating ? TimeZoneInfo.Local : found.Zone) is not { } zone) return utc + offset;
        DateTime clock = DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(utc, zone) + offset, DateTimeKind.Unspecified);
        // An hour that the clock skips or shows twice does not name a moment.
        return zone.IsInvalidTime(clock) || zone.IsAmbiguousTime(clock) ? utc + offset : TimeZoneInfo.ConvertTimeToUtc(clock, zone);
    }

    /// <summary>
    /// When Thunderbird reminds of a date that begins at another time than the item, by the reminder that comes this long
    /// before its start. The end of a date goes by the clock too. Null when none of them counts from the item.
    /// </summary>
    internal static Func<DateTime, DateTime>? OfDates(IEnumerable<RawSideText> alarms, TimeSpan lead, TimeSpan length, Func<DateTime, DateTime> endOf, string? startTz, string? endTz)
    {
        foreach (ParsedAlarm alarm in alarms.Select(a => ICalTextParser.ParseAlarm(a.IcalString ?? "").Value).OfType<ParsedAlarm>())
        {
            bool ofEnd = alarm.Related == "END";
            if (alarm.RelativeOffset is { } offset && (ofEnd ? length : TimeSpan.Zero) + offset == -lead)
                return start => OnClock(ofEnd ? endOf(start) : start, offset, ofEnd ? endTz : startTz);
        }
        return null;
    }

    /// <summary>The reminders that come at one moment, whatever the item says.</summary>
    public static IEnumerable<DateTime> FixedTimes(IEnumerable<RawSideText> alarms) => alarms.Select(a => ICalTextParser.ParseAlarm(a.IcalString ?? "").Value)
        .Where(a => a is { AbsoluteTimeUtc: not null } && (a.Action is not { Length: > 0 } action || action.Equals("DISPLAY", StringComparison.OrdinalIgnoreCase))).Select(a => a!.AbsoluteTimeUtc!.Value);

    // Outlook's reminder has a time and nothing else. The standard text of Thunderbird and the title of the item say nothing new.
    private static bool TellsMore(string alarm, string title) => IcalParseSupport.UnfoldIcalLines(Lines(alarm)).Split('\n').Select(l => l.Trim()).Any(l =>
        l.Length > 0 && !Regex.IsMatch(l, "^(ACTION|TRIGGER|UID|ACKNOWLEDGED|DTSTAMP|X-MOZ-[A-Z-]+|X-WR-ALARMUID|X-LIC-ERROR)[:;]", RegexOptions.IgnoreCase)
        && !(l.StartsWith("DESCRIPTION", StringComparison.OrdinalIgnoreCase) && l[(l.IndexOf(':') + 1)..].Trim() is var text && (text.Length == 0 || text.Contains("Mozilla", StringComparison.Ordinal) || Plain(text) == Plain(title))));
    private static string Plain(string text) => Regex.Replace(text, @"\\(.)", "$1").Trim();

    /// <summary>Outlook has no other classes. The standard says that an unknown one counts as private.</summary>
    public static int Sensitivity(string? cls, List<UserField> fields)
    {
        switch (cls?.Trim().ToUpperInvariant())
        {
            case null or "" or "PUBLIC": return 0;
            case "PRIVATE": return 2;
            case "CONFIDENTIAL": return 3;
            case "X-PERSONAL" or "PERSONAL": return 1;      // as Outlook and Exchange write it (MS-OXCICAL 2.1.3.1.1.20.3)
            default: fields.Add(new("Class", cls.Trim())); return 2;
        }
    }

    /// <summary>Outlook reads 255 letters of a title or a place, and forgets the rest when the item is changed.</summary>
    public static void KeepLong(string name, string? text, List<UserField> fields) { if (text?.Length > 255) fields.Add(new(name, text)); }

    private const string Cancelled = "Canceled: ";

    /// <summary>The title that a cancelled event has in Outlook, which puts the word there itself. Nothing else in the calendar says that it was cancelled.</summary>
    public static string CancelledTitle(string? title) =>
        title is null ? Cancelled : title.StartsWith("Canceled:", StringComparison.OrdinalIgnoreCase) || title.StartsWith("Cancelled:", StringComparison.OrdinalIgnoreCase) ? title : Cancelled + title;

    /// <summary>The title without the word, if the import put it there and nobody changed the title since. Outlook cuts off what is longer than 255 letters.</summary>
    public static string? OwnTitle(string? now, string? kept) =>
        now is not null && kept is not null && CancelledTitle(kept) is var ours && (now == ours || now.Length >= 255 && ours.StartsWith(now, StringComparison.Ordinal)) ? kept : now;

    /// <summary>Outlook has three steps, and the standard says which numbers they are. A number between them is kept as well.</summary>
    public static int Importance(int? priority, List<UserField> fields)
    {
        if (priority is not (null or 0 or 1 or 5 or 9)) fields.Add(new("Priority", priority.Value.ToString(CultureInfo.InvariantCulture)));
        return priority switch { >= 1 and <= 4 => 2, >= 6 and <= 9 => 0, _ => 1 };
    }

    public static int? Number(string? text) => int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n) ? n : null;

    internal static string Lines(string alarm) => string.Join("\r\n", alarm.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0 && !l.StartsWith("BEGIN:", StringComparison.OrdinalIgnoreCase) && !l.StartsWith("END:", StringComparison.OrdinalIgnoreCase)));

    /// <summary>The time a reminder was put off to. Thunderbird keeps it with the series, under the time of the date it belongs to.</summary>
    public static DateTime? SnoozedTo(List<RawProperty> properties, long? occurrence = null) =>
        Snoozes(properties).Where(s => s.Occurrence == occurrence).Select(s => (DateTime?)s.To).Max();

    /// <summary>The same for an item that stands alone. Its own time has no number, or that of the date that it is of a series that is not there. One that nobody answered goes first.</summary>
    public static (long? Occurrence, DateTime To)? OwnSnooze(List<RawProperty> properties, long? date, long? lastAck) =>
        Snoozes(properties).Where(s => s.Occurrence is null || s.Occurrence == date).OrderBy(s => s.To <= PrTime.FromMicros(lastAck)?.UtcDateTime).ThenBy(s => s.Occurrence is not null).ThenByDescending(s => s.To)
            .Select(s => ((long?, DateTime)?)s).FirstOrDefault();

    /// <summary>The same as lines, for the note of the import.</summary>
    internal static IEnumerable<string> SnoozeLines(IEnumerable<RawProperty> properties) => properties.Where(p => p.Value is { Length: > 0 } && p.Key.StartsWith(Snooze, StringComparison.OrdinalIgnoreCase)).Select(p => $"{p.Key.ToUpperInvariant()}:{Encoding.UTF8.GetString(p.Value!).Trim()}");

    private static readonly long Earliest = (DateTime.MinValue - DateTime.UnixEpoch).Ticks / 10, Latest = (DateTime.MaxValue - DateTime.UnixEpoch).Ticks / 10;

    public static IEnumerable<(long? Occurrence, DateTime To)> Snoozes(List<RawProperty> properties)
    {
        foreach (RawProperty p in properties)
        {
            Match key = Regex.Match(p.Key, "^" + Snooze + @"(?:-(-?[0-9]+))?$", RegexOptions.IgnoreCase);
            // The name of a date is its time in microseconds. One that no calendar has belongs to none.
            long micros = 0;
            if (key.Success && (!key.Groups[1].Success || long.TryParse(key.Groups[1].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out micros) && micros >= Earliest && micros <= Latest) && p.Value is not null && DateTime.TryParseExact(Encoding.UTF8.GetString(p.Value).Trim(), "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime to))
                yield return (key.Groups[1].Success ? micros : null, to);
        }
    }

    /// <summary>For the mark: the time of the reminder had the number of its date.</summary>
    internal static string[] OwnLine((long? Occurrence, DateTime To)? own) => own is { Occurrence: { } date } s ? [$"{Snooze}-{date}:{s.To:yyyyMMdd'T'HHmmss'Z'}"] : [];

    /// <summary>For the mark of the item with the fields of a series: its reminder comes at a time that they have, under the right name. Without this note the way back takes it for a date that was put off in Outlook.</summary>
    internal static Writing.ItemMark Noted(Writing.ItemMark mark, DateTime? reminder, IEnumerable<UserField> fields) =>
        reminder is { } to && $"{to:yyyyMMdd'T'HHmmss'Z'}" is var time && fields.Any(f => f.Name == PutOff && f.Value.EndsWith(": " + time, StringComparison.Ordinal)) ? mark with { Said = [.. mark.Said, $"{Snooze}:{time}"] } : mark;

    /// <summary>The field for a time that a reminder was put off to, and what stands before the time when it has no date.</summary>
    internal const string PutOff = "Reminder put off", WholeSeries = "whole series", ThisItem = "this item";

    /// <summary>A snooze that is still to come and that no item has as the time of its reminder. The rest is over. It is only kept: Outlook does not remind of it.</summary>
    /// <param name="used">The times that the items of a series have. Null for an item that stands alone.</param>
    /// <param name="own">What an item that stands alone has as the time of its reminder.</param>
    /// <param name="reminds">It has a reminder. One without a date is for that.</param>
    public static List<UserField> OtherSnoozes(List<RawProperty> properties, long? lastAck, IEnumerable<DateTime?>? used, (long? Occurrence, DateTime To)? own = null, bool reminds = true)
    {
        var there = used?.OfType<DateTime>().ToHashSet(); DateTime? answered = PrTime.FromMicros(lastAck)?.UtcDateTime;
        var open = Snoozes(properties).Where(s => !(s.To <= answered)).Distinct().ToList();
        // Of two with one time nobody can say later which of them the item has.
        bool IsKept((long? Occurrence, DateTime To) s) => there is null ? s != own && (s.Occurrence is not null || !reminds) : s.Occurrence is null || !there.Contains(s.To) || open.Count(o => o.To == s.To) > 1;
        return open.Where(IsKept).Select(s => new UserField(PutOff,
            $"{(s.Occurrence is { } at ? $"{DateTime.UnixEpoch.AddTicks(at * 10):yyyyMMdd'T'HHmmss}" : there is null ? ThisItem : WholeSeries)}: {s.To:yyyyMMdd'T'HHmmss'Z'}")).ToList();
    }

    // Outlook has required, optional and resource, and four answers. A line that says anything else is kept as it is written.
    /// <param name="leads">The person is the organizer, who leads the meeting in any case.</param>
    public static bool SaysMore(string text, bool leads = false)
    {
        if (IcalLine.Parse(text) is not { } line) return true;
        foreach (var (key, written) in line.Parameters)
        {
            string value = written.ToUpperInvariant();
            bool said = key switch
            {
                "CN" => true,
                "ROLE" => value is "REQ-PARTICIPANT" or "OPT-PARTICIPANT" || leads && value == "CHAIR",
                "PARTSTAT" => value is "ACCEPTED" or "DECLINED" or "TENTATIVE" or "NEEDS-ACTION",
                "CUTYPE" => value is "INDIVIDUAL" or "ROOM" or "RESOURCE",
                "RSVP" => value == "FALSE",
                "X-NUM-GUESTS" => value == "0",
                "EMAIL" => line.Value.Trim().Equals("mailto:" + written, StringComparison.OrdinalIgnoreCase),
                _ => value.Length == 0,
            };
            if (!said) return true;
        }
        return false;
    }
}
