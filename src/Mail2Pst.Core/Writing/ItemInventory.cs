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

/// <summary>
/// Looks for every value of an event, a task or a contact of the source in what the PST gets, each value of a contact in
/// its own place, and compares the dates of a series (<see cref="SeriesDates"/>). It reads the source on its own
/// and never asks the mappers, so a mistake there cannot hide itself. The other side is <see cref="ItemReadback.Expected"/>,
/// which <see cref="PstReadback"/> compares with the finished file. Together they lead from the source to the stored value.
/// Findings name the kind of value and never the value.
/// </summary>
internal static partial class ItemInventory
{
    internal const string Code = "item-value-missing", NotCompared = "series-dates-unchecked";
    internal const string NotComparedMessage = "The dates of a repeated item could not be compared with the source: this check does not know its rule or time zone.";
    internal static string Message(IEnumerable<string> missing) => $"Not the same in the PST: {string.Join(", ", missing)}";

    private const StringComparison NoCase = StringComparison.OrdinalIgnoreCase;

    // A value that cannot be read here is named, and never stops the item.
    private static List<string> Checked(Func<List<string>> look)
    {
        try { return look(); }
        catch (Exception ex) when (ex is ArgumentException or ArithmeticException or FormatException or InvalidOperationException) { return new() { "a value that cannot be read" }; }
    }

    // ---- The source, read without the parsers of the mappers ----

    private sealed record Line(string? Group, string Name, List<(string Key, string Value)> Parameters, string Value, string Whole)
    {
        public string? Of(string key) => Parameters.Where(p => p.Key == key).Select(p => p.Value).FirstOrDefault();
        public string Name0 => Name.StartsWith("X-", StringComparison.Ordinal) ? "X-" : Name;   // an unknown name can say something about a person
    }

    private static string Unfold(string text) => (text.Contains('\n') ? Regex.Replace(text, "\r?\n[ \t]", "") : text).Trim();

    private static Line Read(string text)
    {
        text = Unfold(text);
        var parts = new List<string>(); var part = new StringBuilder(); bool quoted = false; int i = 0;
        for (; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"') quoted = !quoted;
            else if (!quoted && c == ':') break;
            else if (!quoted && c == ';') { parts.Add(part.ToString()); part.Clear(); }
            else part.Append(c);
        }
        parts.Add(part.ToString());
        string name = parts[0].Trim().ToUpperInvariant(); int dot = name.IndexOf('.');
        return new(dot > 0 ? name[..dot] : null, name[(dot + 1)..], parts.Skip(1).Where(p => p.Trim().Length > 0).Select(p => p.IndexOf('=') is var at && at < 0 ? ("TYPE", p.Trim()) : (p[..at].Trim().ToUpperInvariant(),
            Caret(p[(at + 1)..].Trim()))).ToList(), i < text.Length ? text[(i + 1)..] : "", text);
    }

    private static string Caret(string text)
    {
        if (!text.Contains('^')) return text;
        var plain = new StringBuilder();
        for (int i = 0; i < text.Length; i++)
            if (text[i] == '^' && i + 1 < text.Length && text[i + 1] is 'n' or '\'' or '^') plain.Append(text[++i] switch { 'n' => '\n', '\'' => '"', _ => '^' });
            else plain.Append(text[i]);
        return plain.ToString();
    }

    /// <summary>Divides at a sign that has no backslash before it, and takes the backslashes out of the parts.</summary>
    private static List<string> Divide(string value, char sign)
    {
        var parts = new List<string>(); var part = new StringBuilder();
        for (int i = 0; i < value.Length; i++)
            if (value[i] == '\\' && i + 1 < value.Length) part.Append(value[i]).Append(value[++i]);
            else if (value[i] == sign) { parts.Add(part.ToString()); part.Clear(); }
            else part.Append(value[i]);
        parts.Add(part.ToString());
        return parts;
    }

    private static string Plain(string value) => Regex.Replace(value, @"\\([\\,;:nN])", m => m.Groups[1].Value is "n" or "N" ? "\n" : m.Groups[1].Value).Trim();

    // ---- The item ----

    private sealed class Item
    {
        private readonly ILookup<string, string> _values;
        private readonly List<string> _fields, _names;
        private readonly HashSet<int> _used = new();
        public readonly List<string> Missing = new();

        public Item(IEnumerable<string> lines, IEnumerable<UserField> fields)
        {
            _values = lines.Select(l => (Line: l, At: l.IndexOf('='))).ToLookup(l => l.Line[..l.At], l => l.Line[(l.At + 1)..]);
            _fields = fields.Select(f => Same(f.Value)).ToList();
            _names = fields.Select(f => f.Name).ToList();
        }

        /// <summary>The same item for another look at it, in which each field can count again.</summary>
        public Item(Item same) => (_values, _fields, _names) = (same._values, same._fields, same._names);

        private static string Same(string text) => Unfold(text).Replace("\r\n", "\n");
        public string? this[string key] => _values[key].FirstOrDefault();
        public long Number(string key) => long.TryParse(this[key], out long n) ? n : long.MinValue;
        public DateTime? Time(string key) => DateTime.TryParse(this[key], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime t) ? t : null;
        public IEnumerable<string> All(string start) => _values.Where(v => v.Key.StartsWith(start, StringComparison.Ordinal)).SelectMany(v => v);
        public bool Anywhere(string value) => _values.Any(v => v.Contains(value));
        public bool Has(string text) => Same(text) is var t && _fields.Exists(f => ("\n" + f + "\n").Contains("\n" + t + "\n", StringComparison.Ordinal));
        /// <summary>Whether a field of this kind, such as "Job title 2", has the text and nothing else.</summary>
        public bool In(string kind, string text) { string t = Same(text); for (int i = 0; i < _fields.Count; i++) if (_fields[i] == t && _names[i].StartsWith(kind, StringComparison.Ordinal)) return true; return false; }
        public bool InOne(string kind, IEnumerable<string> texts) { for (int i = 0; i < _fields.Count; i++) if (_names[i].StartsWith(kind, StringComparison.Ordinal) && texts.All(t => _fields[i].Contains(Same(t), StringComparison.Ordinal))) return true; return false; }
        /// <summary>Whether the value is in this place of Outlook.</summary>
        public bool Is(string key, string text) => this[key] is { } there && Same(there) == Same(text);
        public bool Mentions(string text) => _fields.Exists(f => f.Contains(Same(text), StringComparison.Ordinal));

        /// <summary>As <see cref="Has"/>, but two values cannot count on one field.</summary>
        public bool Takes(string text)
        {
            string t = Same(text);
            for (int i = 0; i < _fields.Count; i++) if (_fields[i] == t && _used.Add(i)) return true;
            return _fields.Exists(f => f != t && ("\n" + f + "\n").Contains("\n" + t + "\n", StringComparison.Ordinal));
        }

        public void Need(bool there, string what) { if (!there && !Missing.Contains(what)) Missing.Add(what); }
    }

    private static Item? See(object item, IReadOnlyList<UserField> fields)
    {
        try { return new Item(ItemReadback.Expected(item), fields); }
        catch (Exception ex) when (ex is ArgumentException or ArithmeticException or InvalidOperationException or System.IO.IOException or UnauthorizedAccessException) { return null; }   // the writer leaves it out and says so
    }

    // ---- Times ----

    private static bool Floats(string? tz) => string.IsNullOrEmpty(tz) || tz.Equals("floating", NoCase);

    /// <summary>Also a text that does not name a zone.</summary>
    private static bool NoZone(string? tz) => Floats(tz) || tz!.StartsWith("(no", NoCase) || tz.StartsWith("BEGIN", NoCase) && !tz.Contains("TZID:", NoCase);

    private static TimeZoneInfo? ZoneOf(string? tz)
    {
        if (NoZone(tz)) return TimeZoneInfo.Local;
        string rules = tz!;
        if (Regex.Match(tz!, @"^TZID:(.*?)\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase) is { Success: true } block) tz = block.Groups[1].Value;
        return ZoneNames.Find(Regex.Replace(tz!.Trim(), "^tzone://Microsoft/", "", RegexOptions.IgnoreCase)) ?? ByRules(tz.Trim(), Unfold(rules));
    }

    /// <summary>The zone with the rules of IANA. Those of this computer can be others, and Outlook uses them.</summary>
    private static SeriesDates.Zone? RealZone(string? tz)
    {
        if (ZoneOf(tz) is not { } here || NoZone(tz)) return null;
        string id = Regex.Match(tz!, @"^TZID:(.*?)\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase) is { Success: true } block ? block.Groups[1].Value : tz!;
        return NodaTime.DateTimeZoneProviders.Tzdb.GetZoneOrNull(id.Trim()) is { } real ? new(here, real) : null;
    }

    /// <summary>How far the clock of Outlook is ahead of the real one.</summary>
    private static TimeSpan Ahead(SeriesDates.Zone zone, DateTime utc) => zone.Real is null ? default : new SeriesDates.Zone(zone.Here).Clock(utc) - zone.Clock(utc);

    /// <summary>A zone from the usual form of its rules in the text: one yearly change to summer time and one back, or none.</summary>
    private static TimeZoneInfo? ByRules(string name, string text)
    {
        string Part(string kind) => Regex.Match(text, $"BEGIN:{kind}(.*?)END:{kind}", RegexOptions.Singleline).Groups[1].Value;
        static string Of(string part, string key) => Regex.Match(part, $@"^{key}:(.*?)\r?$", RegexOptions.Multiline).Groups[1].Value;
        static TimeSpan? Offset(string part) => Regex.Match(Of(part, "TZOFFSETTO"), @"^([+-])(\d\d)(\d\d)$") is { Success: true } m ? new TimeSpan(int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), 0) * (m.Groups[1].Value == "-" ? -1 : 1) : null;
        static TimeZoneInfo.TransitionTime? Change(string part)
        {
            string rule = Of(part, "RRULE"); Match day = Regex.Match(rule, @"BYDAY=\+?(-1|[1-4])(SU|MO|TU|WE|TH|FR|SA)(;|$)"), month = Regex.Match(rule, @"BYMONTH=(\d+)(;|$)"), at = Regex.Match(Of(part, "DTSTART"), @"T(\d\d)(\d\d)(\d\d)$");
            if (!day.Success || !month.Success || !at.Success) return null;
            return TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, int.Parse(at.Groups[1].Value), int.Parse(at.Groups[2].Value), int.Parse(at.Groups[3].Value)), int.Parse(month.Groups[1].Value),
                day.Groups[1].Value == "-1" ? 5 : int.Parse(day.Groups[1].Value), (DayOfWeek)("SUMOTUWETHFRSA".IndexOf(day.Groups[2].Value, StringComparison.Ordinal) / 2));
        }
        string winter = Part("STANDARD"), summer = Part("DAYLIGHT");
        if (Offset(winter) is not { } off) return null;
        if (summer.Length == 0) return TimeZoneInfo.CreateCustomTimeZone(name, off, name, name);
        if (Offset(summer) is not { } on || Change(winter) is not { } back || Change(summer) is not { } to) return null;
        return TimeZoneInfo.CreateCustomTimeZone(name, off, name, name, name, new[] { TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, on - off, to, back) });
    }

    /// <summary>The store has moments, and the clock time where the item has no zone.</summary>
    private static DateTime? Moment(long? micros, string? tz)
    {
        if (micros is not { } m) return null;
        DateTime time = DateTime.UnixEpoch.AddTicks(m * 10);
        return NoZone(tz) ? Utc(time) : time;
    }

    private static DateTime Utc(DateTime clock)
    {
        clock = DateTime.SpecifyKind(clock, DateTimeKind.Unspecified);
        return TimeZoneInfo.Local.IsInvalidTime(clock) ? Utc(clock.AddHours(1)) : TimeZoneInfo.ConvertTimeToUtc(clock, TimeZoneInfo.Local);
    }

    private static DateTime Clock(DateTime utc, TimeZoneInfo? zone) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone ?? TimeZoneInfo.Utc);
    private static bool Same(DateTime? a, DateTime? b) => a is { } x && b is { } y && x.Ticks / TimeSpan.TicksPerSecond == y.Ticks / TimeSpan.TicksPerSecond;
    private static long Seconds(TimeSpan t) => (long)t.TotalSeconds;
    private static bool Fits(DateTime? t) => t is { Year: >= 1601 };

    // ---- What events and tasks share ----

    private sealed record Row(string? Id, string? Title, int? Priority, string? Privacy, string? Status, long? Created, long? Modified, long? Ack, List<RawProperty> Properties, List<RawParameter> Parameters,
        List<RawSideText> People, List<RawSideText> Alarms, List<RawSideText> Files, List<RawSideText> Relations)
    {
        public static Row Of(RawEvent e) => new(e.Id, e.Title, e.Priority, e.Privacy, e.IcalStatus, e.TimeCreated, e.LastModified, e.AlarmLastAck, e.Properties, e.Parameters, e.Attendees, e.Alarms, e.Attachments, e.Relations);
        public static Row Of(RawTodo t) => new(t.Id, t.Title, t.Priority, t.Privacy, t.IcalStatus, t.TimeCreated, t.LastModified, t.AlarmLastAck, t.Properties, t.Parameters, t.Attendees, t.Alarms, t.Attachments, t.Relations);
    }

    private static IEnumerable<string> Texts(IEnumerable<RawSideText> rows) => rows.Select(r => r.IcalString ?? "").Where(t => t.Trim().Length > 0);

    // Said in CONVERSION-FIDELITY.md: these say nothing about the item. The times stand in columns of the store.
    private static readonly HashSet<string> Omitted = new(StringComparer.OrdinalIgnoreCase)
    {
        "UID", "DTSTAMP", "CREATED", "LAST-MODIFIED", "X-DEFAULT-ALARM", "X-MOZ-GENERATION", "X-MOZ-LASTACK", "X-MOZ-FAKED-MASTER", "X-MOZ-LOCATIONPATH", "X-MOZ-SEND-INVITATIONS", "X-MOZ-SEND-INVITATIONS-UNDISCLOSED",
        "X-MOZ-INVITED-ATTENDEE", "X-MOZ-RECEIVED-SEQUENCE", "X-MOZ-RECEIVED-DTSTAMP",
    };

    private static IEnumerable<MeetingValue> Kept(List<RawProperty> properties) => properties.Find(p => p.Key.Equals(KeptItemValues.Key, NoCase))?.Value is { } line
        ? Encoding.UTF8.GetString(line).Trim().Split('|').Select(p => MeetingValue.Parse(MeetingValue.Line + p)).OfType<MeetingValue>() : [];

    /// <summary>A value that an export of Outlook had kept: it is in its place, or in a field, or a change in Thunderbird took its place.</summary>
    private static bool IsKept(Item i, Row r, string part)
    {
        if (part.Split('/') is not [_, var id, ..] || id == "3008" || i.Mentions(part)) return true;     // that one is only about the change
        if (MeetingValue.Parse(MeetingValue.Line + part) is not { } value || KeptItemValues.NameOf(value) is not { } key) return false;
        if (key == "C8540") return ItemReadback.FieldNames(value.Data).All((i["fields"] ?? "").Split('\0').Contains);
        if (i[key] == ItemReadback.TextOf(value)) return true;
        string Says(string name) => r.Properties.Find(p => p.Key.Equals(name, NoCase))?.Value is { } text ? Encoding.UTF8.GetString(text).Trim().ToUpperInvariant() : "";
        if (key == "P8205") return Says("TRANSP") is not ("" or "OPAQUE") || (r.Status ?? Says("STATUS")).Equals("TENTATIVE", NoCase);
        if (key == "T8101") return !string.IsNullOrWhiteSpace(r.Status ?? Says("STATUS")) || i["T811C"] == "1";
        if (key == "0036") return !string.IsNullOrWhiteSpace(r.Privacy ?? Says("CLASS"));
        if (key == "P8229" && !i.All("person ").Any()) return true;
        return key is "3FFA" or "3FFB" or "3FD9" or "6619" or "T8122" or "T8102" or "P8218"
            && !(Kept(r.Properties).FirstOrDefault(v => v is { Id: 0x3008 }) is { } stamp
                && r.Modified is { } last && CalendarExtras.IsStamp(last) && DateTime.TryParse(ItemReadback.TextOf(stamp), CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime then) && Same(then, DateTime.UnixEpoch.AddTicks(last * 10)));
    }

    /// <summary>Whether the text has the value as whole lines. Spaces before and after it do not count. A pattern took minutes for a note of 1 MB.</summary>
    internal static bool Within(string? text, string value)
    {
        string all = "\n" + text?.Replace("\r\n", "\n") + "\n", part = value.Trim().Replace("\r\n", "\n");
        if (part.Length == 0) return all.Split('\n')[1..^1].Any(string.IsNullOrWhiteSpace);
        for (int at = all.IndexOf(part, StringComparison.Ordinal); at >= 0; at = all.IndexOf(part, at + 1, StringComparison.Ordinal))
            if (IsEdge(at - 1, -1) && IsEdge(at + part.Length, 1)) return true;
        return false;
        bool IsEdge(int at, int step)
        {
            for (; at >= 0 && at < all.Length && char.IsWhiteSpace(all[at]); at += step) if (all[at] == '\n') return true;
            return false;
        }
    }

    private static void Shared(Item i, Row r, bool isEvent, IReadOnlySet<string> said)
    {
        // Outlook has the word in the title of what was cancelled, and the own title is beside it.
        string? state = r.Status ?? r.Properties.Where(p => p.Key.Equals("STATUS", NoCase) && p.Value is not null).Select(p => Encoding.UTF8.GetString(p.Value!)).FirstOrDefault();
        bool off = isEvent && state?.Equals("CANCELLED", NoCase) == true && !(r.Title ?? "").StartsWith("canceled:", StringComparison.OrdinalIgnoreCase) && !(r.Title ?? "").StartsWith("cancelled:", StringComparison.OrdinalIgnoreCase);
        i.Need((i["0037"] ?? "") == (off ? "Canceled: " : "") + r.Title, "title");
        if (r.Title?.Length > 255 || off && r.Title is { Length: > 0 }) i.Need(i.Has(r.Title!), "title");
        foreach (var (time, key) in new[] { (r.Created, "3007"), (r.Modified, "3008") })
            if (time is { } t) i.Need(CalendarExtras.IsStamp(t) ? DateTime.UnixEpoch.AddTicks(t * 10) is var at && (!Fits(at) || Same(i.Time(key), at)) : i.Has(CalendarExtras.Moment(t)!), "stamp");

        if (r.Status is { Length: > 0 } status) Status(status);
        if (r.Privacy is { Length: > 0 } privacy) Class(privacy);
        if (r.Priority is { } priority) Priority(priority.ToString(CultureInfo.InvariantCulture));
        foreach (RawProperty p in r.Properties)
        {
            if (p.Value is not { Length: > 0 } bytes || Omitted.Contains(p.Key) || p.Key.StartsWith("X-MOZ-SNOOZE-TIME", NoCase)) continue;
            string value = Encoding.UTF8.GetString(bytes), key = p.Key.ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(value)) continue;
            switch (key)
            {
                case "DESCRIPTION": i.Need(i["1000"] == value || i.Takes(value), key); break;
                case "LOCATION" when isEvent: i.Need((i["P8208"] == value && (value.Length <= 255 || i.Has(value))) || i.Takes(value), key); break;
                case "CATEGORIES":
                    string[] names = (i["S:Keywords"] ?? "").Split('\0');
                    foreach (string name in Divide(value, ',').Select(n => n.Replace("\\,", ",").Trim()).Where(n => n.Length > 0)) i.Need(names.Contains(name) || i.Takes(name), key);
                    break;
                case "STATUS": if (r.Status is null) Status(value); else i.Need(value.Equals(r.Status, NoCase) || i.Takes(value), key); break;
                case "CLASS": if (r.Privacy is null) Class(value); else i.Need(value.Equals(r.Privacy, NoCase) || i.Takes(value), key); break;
                case "PRIORITY": if (r.Priority is null) Priority(value.Trim()); else i.Need(value.Trim() == $"{r.Priority}" || i.Takes(value), key); break;
                case "SEQUENCE": i.Need(value.Trim() == "0" || (isEvent && i["P8201"] == value.Trim()) || i.Takes(value), key); break;
                case "TRANSP" when isEvent:
                    string shown = i["P8205"] ?? "";
                    i.Need(value.Equals("OPAQUE", NoCase) ? shown is "1" or "2" || shown is "3" or "4" && r.Properties.Exists(o => o.Key.Equals(KeptItemValues.Key, NoCase) || o.Key.Equals("X-MICROSOFT-CDO-BUSYSTATUS", NoCase)) : value.Equals("TRANSPARENT", NoCase) ? shown == "0" || i.Has("Free") || shown == "4" && r.Properties.Exists(o => o.Key.Equals("X-MICROSOFT-CDO-BUSYSTATUS", NoCase)) : i.Takes(value), key);
                    break;
                case "X-MICROSOFT-CDO-BUSYSTATUS" when isEvent: i.Need(i["P8205"] == Array.IndexOf(["FREE", "TENTATIVE", "BUSY", "OOF", "WORKINGELSEWHERE"], value.Trim().ToUpperInvariant()).ToString(CultureInfo.InvariantCulture) || i.Takes(value), "X-"); break;
                case "X-MICROSOFT-CDO-IMPORTANCE" when isEvent: i.Need(i["0017"] == value.Trim() || i.Takes(value), "X-"); break;
                case "X-MICROSOFT-CDO-APPT-SEQUENCE" when isEvent: i.Need((i["P8201"] ?? "0") == value.Trim() || i.Takes(value), "X-"); break;
                case "X-MICROSOFT-CDO-ALLDAYEVENT" when isEvent: i.Need(i["P8215"] == (value.Trim().Equals("TRUE", NoCase) ? "1" : value.Trim().Equals("FALSE", NoCase) ? "0" : "?") || i.Takes(value), "X-"); break;
                case "X-MICROSOFT-DISALLOW-COUNTER" when isEvent: i.Need(value.Equals("FALSE", NoCase) || (value.Equals("TRUE", NoCase) && i["P825A"] == "1") || i.Takes(value), "X-"); break;
                case KeptItemValues.Key: foreach (string part in value.Trim().Split('|')) i.Need(IsKept(i, r, part), "X-"); break;
                case "PERCENT-COMPLETE" or "COMPLETED" when !isEvent: break;   // with the state of the task
                default: i.Need(i.Takes(value), key.StartsWith("X-", StringComparison.Ordinal) ? "X-" : key); break;
            }
        }
        foreach (RawParameter p in r.Parameters)
        {
            if (string.IsNullOrEmpty(p.Value) || Omitted.Contains(p.Key1) || Omitted.Contains(p.Key2)) continue;
            bool formatted = p.Key1.Equals("DESCRIPTION", NoCase) && p.Key2.Equals("ALTREP", NoCase) && Data(p.Value) is { } data && i["1013"] == Convert.ToHexString(data);
            i.Need(formatted || i.Takes(p.Value), "parameter");
        }
        foreach (string text in Texts(r.Relations)) i.Need(i.Takes(text), "RELATED-TO");
        foreach (string text in Texts(r.Files)) File(i, text, said);

        void Status(string value)
        {
            bool there = value.ToUpperInvariant() switch
            {
                "TENTATIVE" when isEvent => i["P8205"] == "1",
                "CANCELLED" => i.Has("Cancelled") && (!isEvent || (i.Number("P8217") & 4) != 0),
                "CONFIRMED" when isEvent => i.Has("Confirmed"),
                "COMPLETED" when !isEvent => i["T8101"] == "2" && i["T811C"] == "1",
                "IN-PROCESS" when !isEvent => i["T8101"] == "1" || i.Mentions("IN-PROCESS"),
                "NEEDS-ACTION" when !isEvent => i["T8101"] == "0" || i.Mentions("NEEDS-ACTION"),
                _ => i.Has(value) || i.Has(value.ToUpperInvariant()),
            };
            i.Need(there, "STATUS");
        }
        void Class(string value) => i.Need(value.Trim().ToUpperInvariant() switch { "PUBLIC" => i["0036"] == "0", "PRIVATE" => i["0036"] == "2" && i["C8506"] == "1", "CONFIDENTIAL" => i["0036"] == "3", "X-PERSONAL" or "PERSONAL" => i["0036"] == "1", _ => i.Has(value) && i["0036"] == "2" }, "CLASS");
        void Priority(string value) => i.Need(value switch { "0" or "5" => i["0017"] == "1", "1" => i["0017"] == "2", "9" => i["0017"] == "0", _ => i.Has(value) }, "PRIORITY");
    }

    private static byte[]? Data(string uri)
    {
        int comma = uri.IndexOf(',');
        if (!uri.StartsWith("data:", NoCase) || comma < 0) return null;
        string text = uri[(comma + 1)..];
        if (!uri[..comma].EndsWith(";base64", NoCase)) return WebUtility.UrlDecodeToBytes(Encoding.UTF8.GetBytes(text.Replace("+", "%2B")), 0, Encoding.UTF8.GetByteCount(text.Replace("+", "%2B")));
        return Bytes(WebUtility.UrlDecode(text.Replace("+", "%2B")));
    }

    // The = at the end can be missing.
    private static byte[]? Bytes(string base64) { try { return Convert.FromBase64String(base64 + (base64.TrimEnd('=').Length == base64.Length ? new string('=', (4 - Regex.Replace(base64, @"\s", "").Length % 4) % 4) : "")); } catch (FormatException) { return null; } }

    private static void File(Item i, string text, IReadOnlySet<string> said)
    {
        Line line = Read(text); string value = line.Value.Trim();
        var files = i.All("file ").ToList();
        if (i.Has(line.Whole) || files.Exists(f => Unfold(f).Contains(line.Whole, StringComparison.Ordinal))) return;   // kept as it is written
        bool inside = line.Of("ENCODING")?.Equals("BASE64", NoCase) == true || line.Of("VALUE")?.Equals("BINARY", NoCase) == true, embedded = inside || value.StartsWith("data:", NoCase);
        string? hash = (inside ? Bytes(value) : Data(value)) is { } bytes ? Convert.ToHexString(SHA256.HashData(bytes)) : null;
        // A file of the profile is in the item instead of its address.
        // Several can have the same bytes, so the one with the stated name and type comes first.
        string? found = files.OrderByDescending(f => (line.Of("FILENAME") is not { } name || f.StartsWith(name + "|", StringComparison.Ordinal)) && (line.Of("FMTTYPE") is not { } type || f.Contains($"|{type}|", StringComparison.Ordinal))).FirstOrDefault(f => embedded ? hash is not null && f.EndsWith("|" + hash, StringComparison.Ordinal) : f.Contains($"|{value}|", StringComparison.Ordinal) || (value.StartsWith("file:", NoCase) && Regex.IsMatch(f, @"\|1\|\|[0-9A-F]{64}$")));
        i.Need(found is not null || (!embedded && i.Has(value)) || said.Contains("calendar-attachment-size-limit"), "ATTACH");
        foreach (var (key, stated) in line.Parameters)
        {
            bool there = key switch
            {
                "ENCODING" => embedded,
                "VALUE" => stated.ToUpperInvariant() is "BINARY" or "URI",
                "FILENAME" => found?.StartsWith(stated + "|", StringComparison.Ordinal) == true,
                // The check of the PST compares the whole of it. Of a file that no text shows only the names are there.
                Calendar.PictureLink.Parameter => Calendar.PictureLink.Read(stated)?.InSight() is not { } link ? Calendar.PictureLink.Read(stated) is not null
                    : found is null || i.All("link of file ").Any(l => l.StartsWith(link.ToString()[..^3], StringComparison.Ordinal)),
                "FMTTYPE" => found?.Contains($"|{stated}|", StringComparison.Ordinal) == true,
                _ => false,
            };
            i.Need(there || i.Mentions(line.Whole[..^line.Value.Length]) || i.Has(value) && key is "FILENAME" or "FMTTYPE", "ATTACH parameter");
        }
    }

    private static readonly Regex Duration = new(@"^([+-]?)P(?:(\d+)W)?(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?)?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static DateTime? Stamp(string text) => DateTime.TryParseExact(text.Trim(), "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime t) ? t : null;

    /// <param name="exact">Whether the reminder of the item is this far before the start, or at this moment.</param>
    /// <param name="single">The item is one date of the series, so it has the minutes of that date.</param>
    /// <returns>The moments that the reminders name.</returns>
    private static List<DateTime> Reminders(Item i, Row r, long? ack, DateTime? start, DateTime? end, bool repeats, bool off, Func<TimeSpan?, DateTime, bool> exact, string? startTz, string? endTz, bool single = false)
    {
        bool any = false; var moments = new List<DateTime>();
        foreach (string text in Texts(r.Alarms))
        {
            string[] lines = Unfold(text).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("BEGIN:", NoCase) && !l.StartsWith("END:", NoCase)).ToArray();
            bool kept = i.Has(string.Join("\n", lines)) || lines.All(i.Has);
            Line? trigger = lines.Select(Read).FirstOrDefault(l => l.Name == "TRIGGER");
            bool shows = lines.Select(Read).FirstOrDefault(l => l.Name == "ACTION")?.Value.Trim() is null or "" or "DISPLAY" or "display";
            bool held = false;
            if (shows && trigger is not null)
            {
                DateTime? moment = Stamp(trigger.Value); Match m = Duration.Match(trigger.Value.Trim());
                if (m.Success && (trigger.Of("RELATED")?.Equals("END", NoCase) == true ? end : start) is { } from)
                {
                    long N(int g) => m.Groups[g].Success ? long.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture) : 0;
                    long seconds = ((((N(2) * 7 + N(3)) * 24 + N(4)) * 60 + N(5)) * 60 + N(6)) * (m.Groups[1].Value == "-" ? -1 : 1);
                    moment = from.AddSeconds(seconds);
                    // The same time on the clock of the item, unless the clock skips it or shows it twice.
                    string? tz = trigger.Of("RELATED")?.Equals("END", NoCase) == true ? endTz : startTz;
                    if ((!repeats || single) && (NoZone(tz) ? TimeZoneInfo.Local : ZoneOf(tz)) is { } here)
                    {
                        DateTime shown = Clock(from, here).AddSeconds(seconds);
                        DateTime[] same = new[] { -2, -1, 0, 1, 2 }.Select(h => moment.Value.AddHours(h / 2.0)).Concat(new[] { moment.Value.AddHours(-2), moment.Value.AddHours(2) }).Distinct().Where(u => Clock(u, here) == shown).ToArray();
                        if (same.Length == 1) moment = same[0];
                    }
                    any = true;
                }
                else if (moment is not null) any |= !repeats;
                if (moment is { } named) moments.Add(named);
                // A moment is not a time before each date of a series.
                held = moment is { } fire && (m.Success || !repeats) && exact(start - fire, fire);
            }
            if (held && ack is null && !off) i.Need(i["C8503"] == "1", "TRIGGER");
            string[] more = lines.Where(l => !Regex.IsMatch(l, "^(ACTION|TRIGGER|UID|ACKNOWLEDGED|DTSTAMP|X-MOZ-[A-Z-]+|X-WR-ALARMUID|X-LIC-ERROR)[:;]", RegexOptions.IgnoreCase)
                && !(Read(l) is { Name: "DESCRIPTION", Parameters.Count: 0 } d && (d.Value.Trim().Length == 0 || d.Value.Contains("Mozilla", StringComparison.Ordinal) || Plain(d.Value) == Plain(r.Title ?? "")))).ToArray();
            i.Need(kept || held, "TRIGGER");
            i.Need(kept || more.All(i.Has), "VALARM");
        }
        i.Need(any || i["C8501"] is null, "a reminder that the source does not have");
        return moments;
    }
}
