// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Globalization;
using System.Text;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Writing;
using MimeKit;
using PSTFileFormat;
using static Mail2Pst.Fuzz.Harness;
using RecurrenceFrequency = Mail2Pst.Core.Models.RecurrenceFrequency;

namespace Mail2Pst.Fuzz;

/// <summary>Lines of a calendar, repeated events, and the text of a meeting.</summary>
internal static class CalendarTargets
{
    // ---- lines -------------------------------------------------------------------------------------------

    public static void Calendar(byte[] data)
    {
        string text = Text(data);
        string[] lines = text.Split('\n');
        // Property "no exception": calendar data is not trusted, and each of these is called for one line.
        ICalTextParser.ParseRecurrence(lines);
        ICalTextParser.ParseAlarm(text);
        ICalTextParser.ParseAttachment(text);
        CalendarExtras.Categories(text, []);
        CalendarExtras.SaysMore(text);
        TimeZoneResolver.Resolve(text);
        GlobalObjectIdCodec.TryDecode(text, out _, out _);
        IcalDataUri.TryDecode(text, out _, out _);

        // Property "ical.people": every line of a person gives a person or a warning, and the line itself is kept.
        string[] people = lines.Where(l => l.StartsWith("ATTENDEE", StringComparison.OrdinalIgnoreCase) || l.StartsWith("ORGANIZER", StringComparison.OrdinalIgnoreCase)).ToArray();
        var read = ICalTextParser.ParseAttendees(people);
        Check((read.Value?.Count ?? 0) + read.Warnings.Count >= people.Length, "ical.people", $"{people.Length} lines gave {read.Value?.Count} people");
        foreach (ParsedAttendee person in read.Value ?? []) Check(people.Any(p => p.Trim() == person.Line), "ical.people", "a line was changed", "line");

        // Property "ical.fold": where a line is folded says nothing (RFC 5545, 3.1).
        string first = lines[0].TrimEnd('\r');
        if (first.Length > 2 && !first.Contains('\r') && first == first.Trim())
        {
            int every = data[^1] % 70 + 2;
            var folded = new StringBuilder();
            for (int i = 0; i < first.Length; i++) folded.Append(i > 0 && i % every == 0 && !char.IsLowSurrogate(first[i]) ? "\r\n " : "").Append(first[i]);
            IcalLine? whole = IcalLine.Parse(first), again = IcalLine.Parse(folded.ToString());
            Check(whole?.Name == again?.Name && whole?.Value == again?.Value && (whole is null || whole.Parameters.SequenceEqual(again!.Parameters)), "ical.fold", Short(first));
        }

        // Property "ical.parameters": a name and an address that are written by the rules (RFC 5545 and 6868) are read as they were.
        var from = new Fields(data);
        string name = from.Plain().Replace("\r", ""), local = string.Concat(from.Line().Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+'));
        if (name.Trim() == name && name.Length > 0 && local.Length > 0)
        {
            string line = $"ATTENDEE;ROLE=OPT-PARTICIPANT;CN=\"{name.Replace("^", "^^").Replace("\n", "^n").Replace("\"", "^'")}\";PARTSTAT=TENTATIVE:mailto:{local}@example.com";
            ParsedAttendee? person = ICalTextParser.ParseAttendees([line]).Value?.SingleOrDefault();
            Check(person is { IsOrganizer: false, Role: "OPT-PARTICIPANT", ParticipationStatus: "TENTATIVE" } && person.CommonName == name && person.Email == local + "@example.com", "ical.parameters", $"{Short(name)} became {Short(person?.CommonName)}, {Short(person?.Email)}");
        }

        // Property "ical.alarm": a lead time is read as long as it is written.
        int seconds = from.Number(65536) * (from.Byte() % 60 + 1);
        bool before = from.Byte() % 2 == 0;
        TimeSpan lead = TimeSpan.FromSeconds(seconds);
        string trigger = (before ? "-" : "") + "P" + (lead.Days > 0 ? $"{lead.Days}D" : "") + $"T{lead.Hours}H{lead.Minutes}M{lead.Seconds}S";
        ParsedAlarm? alarm = ICalTextParser.ParseAlarm($"BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER;RELATED=END:{trigger}\r\nDESCRIPTION:x\r\nEND:VALARM").Value;
        Check(alarm is { Related: "END" } && alarm.RelativeOffset == (before ? -lead : lead), "ical.alarm", $"{trigger} became {alarm?.RelativeOffset}");
    }

    // ---- series ------------------------------------------------------------------------------------------

    private static readonly string[] Zones = ["UTC", "Europe/Copenhagen", "America/New_York", "Australia/Lord_Howe", "Asia/Kathmandu", "Africa/Casablanca", "America/St_Johns", "Pacific/Apia"];

    /// <summary>Five bytes say when it begins and in which zone. The rest are the lines of the rule.</summary>
    public static void Series(byte[] data)
    {
        if (data.Length < 5) return;
        TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById(Zones[data[0] % Zones.Length]);
        bool allDay = (data[0] & 0x80) != 0;
        DateTime start = new DateTime(1990, 1, 1).AddDays((data[1] | data[2] << 8) % 25_000).AddMinutes(allDay ? 0 : (data[3] | data[4] << 8) % 1440);
        string[] lines = Text(data.AsSpan(5)).Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).Take(12).ToArray();

        RecurrencePlan? plan = RecurrencePlanner.Plan(lines, start, zone, allDay);
        List<RecurrenceRule> rules = lines.Where(l => l.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase)).Select(l => RecurrenceRule.Parse(l[6..])).OfType<RecurrenceRule>().ToList();
        DateTime last = start.AddYears(5);
        foreach (RecurrenceRule rule in rules) Plainly(rule, start, last, zone, allDay);

        // A rule that cannot be read is reported and kept as text. Lines with anything unusual are left to the other properties.
        if (plan is null || plan.Unread || lines.Any(l => l[0] is ' ' or '\t' || !l.StartsWith("RRULE:", StringComparison.Ordinal))) return;

        // Property "series.dates": Outlook shows the dates of the rules, no other and none less. What Outlook shows is worked out here from MS-OXOCAL, day by day.
        var wanted = new SortedSet<DateTime> { start };
        foreach (RecurrenceRule rule in rules) wanted.UnionWith(rule.Dates(start, last, zone, allDay).Take(20_000));
        if (wanted.Count >= 20_000) return;
        var shown = new List<DateTime>();
        foreach (RecurrencePiece piece in plan.Pieces)
        {
            Check(piece.AllDay == allDay, "series.dates", "whole days became hours", "all-day");
            if (piece.Spec is not { } spec) { shown.Add(piece.Start); continue; }
            var taken = piece.Deleted.ToHashSet();
            foreach (DateTime day in OutlookShows(spec, piece.Start.Date, spec.LastDay is { } end && end < last.Date ? end : last.Date))
                if (!taken.Contains(day)) shown.Add(day + piece.Start.TimeOfDay);
        }
        shown.RemoveAll(d => d > last);
        Check(shown.Count == shown.Distinct().Count(), "series.dates", "a date is shown twice", "twice");
        List<DateTime> added = shown.Except(wanted).ToList(), missing = plan.EndAdded || plan.CutShort ? [] : wanted.Except(shown).ToList();
        string about = $"{string.Join(" | ", lines)} from {start:s} in {zone.Id}";
        Check(added.Count == 0, "series.dates", $"{added.Count} too many, such as {added.FirstOrDefault():s}: {about}", "added");
        Check(missing.Count == 0, "series.dates", $"{missing.Count} missing, such as {missing.FirstOrDefault():s}: {about}", "missing");
    }

    private static IEnumerable<DateTime> OutlookShows(RecurrenceSpec s, DateTime first, DateTime last)
    {
        DateTime week = first.AddDays(-(((int)first.DayOfWeek - (int)s.WeekStart + 7) % 7));
        for (DateTime d = first; d <= last; d = d.AddDays(1))
        {
            int length = DateTime.DaysInMonth(d.Year, d.Month), months = (d.Year - first.Year) * 12 + d.Month - first.Month;
            bool Nth() => s.DaysOfWeek.Contains(d.DayOfWeek) && (s.NthOccurrence is { } nth && nth > 0
                ? Enumerable.Range(1, d.Day).Count(i => s.DaysOfWeek.Contains(new DateTime(d.Year, d.Month, i).DayOfWeek)) == nth
                : !Enumerable.Range(d.Day + 1, length - d.Day).Any(i => s.DaysOfWeek.Contains(new DateTime(d.Year, d.Month, i).DayOfWeek)));
            bool here = s.Frequency switch
            {
                RecurrenceFrequency.Daily => (d - first).Days % s.Interval == 0,
                RecurrenceFrequency.Weekly => s.DaysOfWeek.Contains(d.DayOfWeek) && (d - week).Days / 7 % s.Interval == 0,
                RecurrenceFrequency.Monthly => months % s.Interval == 0 && d.Day == Math.Min(s.DayOfMonth!.Value, length),
                RecurrenceFrequency.MonthlyNth => months % s.Interval == 0 && Nth(),
                RecurrenceFrequency.Yearly => d.Month == s.Month && (d.Year - first.Year) % s.Interval == 0 && d.Day == Math.Min(s.DayOfMonth!.Value, length),
                _ => d.Month == s.Month && (d.Year - first.Year) % s.Interval == 0 && Nth(),
            };
            if (here) yield return d;
        }
    }

    // Property "series.rule": the dates of a plain rule are those of RFC 5545. Only rules for which Thunderbird is known to follow it are looked at.
    // Every day is asked whether it fits. The product makes the dates instead.
    private static void Plainly(RecurrenceRule r, DateTime start, DateTime last, TimeZoneInfo zone, bool allDay)
    {
        if (r.Positions.Count + r.YearDays.Count + r.Hours.Count + r.Minutes.Count + r.Seconds.Count > 0 || r.HasWeekNumbers || r.Until is not null || r.MonthDays.Contains(0)) return;
        bool numbered = r.ByDay.Any(b => b.Nth != 0);
        bool plain = r.Frequency switch
        {
            "DAILY" or "WEEKLY" => !numbered && r.MonthDays.Count == 0,
            "MONTHLY" => true,
            "YEARLY" => r.Months.Count > 0 && r.ByDay.Count + r.MonthDays.Count > 0,
            _ => false,
        };
        if (!plain) return;
        DateTime week = start.Date.AddDays(-(((int)start.DayOfWeek - (int)r.WeekStart + 7) % 7));
        var fits = new List<DateTime>();
        for (DateTime d = start; d <= last && !(r.Count > 0 && fits.Count == r.Count); d = d.AddDays(1))
        {
            int length = DateTime.DaysInMonth(d.Year, d.Month), months = (d.Year - start.Year) * 12 + d.Month - start.Month;
            bool turn = r.Frequency switch
            {
                "DAILY" => (d.Date - start.Date).Days % r.Interval == 0, "WEEKLY" => (d.Date - week).Days / 7 % r.Interval == 0,
                "MONTHLY" => months % r.Interval == 0, _ => (d.Year - start.Year) % r.Interval == 0,
            };
            bool day = r.ByDay.Count > 0 ? r.ByDay.Any(b => b.Day == d.DayOfWeek && (b.Nth == 0 || b.Nth == (d.Day + 6) / 7 || b.Nth == -((length - d.Day) / 7 + 1)))
                : r.MonthDays.Count > 0 || r.Frequency == "DAILY" || (r.Frequency == "WEEKLY" ? d.DayOfWeek == start.DayOfWeek : d.Day == start.Day);
            if (turn && day && (r.Months.Count == 0 || r.Months.Contains(d.Month)) && (r.MonthDays.Count == 0 || r.MonthDays.Contains(d.Day) || r.MonthDays.Contains(d.Day - length - 1))) fits.Add(d);
        }
        List<DateTime> made = r.Dates(start, last, zone, allDay).ToList();
        Check(made.SequenceEqual(fits), "series.rule", $"{r.Frequency} interval {r.Interval} from {start:s}: {made.Count} dates and {fits.Count} fit, first other {made.Except(fits).Concat(fits.Except(made)).Order().FirstOrDefault():s}");
    }

    // ---- meetings ----------------------------------------------------------------------------------------

    private static readonly string[] Methods = ["REQUEST", "CANCEL", "REPLY", "PUBLISH"];
    private static readonly Guid[] Sets = [PropertySetGuid.PSETID_Appointment, PropertySetGuid.PSETID_Meeting, PropertySetGuid.PS_PUBLIC_STRINGS];

    public static void Meeting(byte[] data)
    {
        var from = new Fields(data);
        string method = Methods[from.Byte() % Methods.Length], calendar = Text(from.Rest());
        MeetingForm? form = FormOf(calendar, method);
        if (form is not null)
        {
            // A meeting that Outlook gets says the same as its text. The text is read here line by line, by the letter of RFC 5545.
            List<string> lines = calendar.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n ", "").Replace("\n\t", "").Split('\n').ToList();
            string? Value(string name) => lines.FirstOrDefault(l => l.StartsWith(name + ":", StringComparison.Ordinal))?[(name.Length + 1)..];
            string Stamp(DateTime time) => time.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            if (!lines.Exists(l => l.StartsWith("X-CONTINUMAIL-", StringComparison.Ordinal)))
            {
                // Property "meeting.values".
                Check(Value("DTSTART") == Stamp(form.Start) && Value("DTEND") == Stamp(form.End) && Value("DTSTAMP") == Stamp(form.Stamp), "meeting.values", $"{Value("DTSTART")} to {Value("DTEND")} became {form.Start:s} to {form.End:s}", "time");
                // .NET reads "1" with a NUL behind it as 1 (H4 in Cases.cs). It is no other number.
                Check((Value("SEQUENCE") ?? "0").TrimEnd('\0').TrimStart('0') == form.Sequence.ToString(CultureInfo.InvariantCulture).TrimStart('0'), "meeting.values", "sequence", "sequence");
                Check(Unescaped(Value("LOCATION")) == form.Location, "meeting.values", $"{Short(Value("LOCATION"))} became {Short(form.Location)}", "place");
                Check(Unescaped(Value("SUMMARY")) == form.Title, "meeting.values", $"{Short(Value("SUMMARY"))} became {Short(form.Title)}", "title");
                // Property "meeting.silent": a line that Outlook has no place for keeps the mail from becoming a meeting.
                foreach (string line in new[] { "X-FUZZ-OTHER:1", "RRULE:FREQ=HOURLY;COUNT=3", "ATTACH:https://example.com/plan.pdf", "GEO:1.0;2.0" })
                    Check(FormOf(string.Join("\r\n", lines).Replace("BEGIN:VEVENT", "BEGIN:VEVENT\r\n" + line), method) is null, "meeting.silent", line);
            }
        }

        // Property "meeting.line": a value of Outlook is written as a line and read as the same value.
        from = new Fields(data);
        var values = new List<MeetingValue>();
        for (int n = 0; n < 6 && !from.AtEnd; n++)
        {
            Guid set = Sets[from.Byte() % Sets.Length];
            byte kind = from.Byte();
            string word = from.Line();
            byte[] bytes = from.Bytes();
            byte[] Exactly(int count) => [.. bytes.Take(count), .. new byte[Math.Max(0, count - bytes.Length)]];
            var (type, content) = (kind % 8) switch
            {
                0 => (PropertyTypeName.PtypBoolean, Exactly(4)), 1 => (PropertyTypeName.PtypInteger32, Exactly(4)), 2 => (PropertyTypeName.PtypTime, Exactly(8)), 3 => (PropertyTypeName.PtypBinary, bytes),
                4 => (PropertyTypeName.PtypString, Encoding.Unicode.GetBytes(Text(bytes))), 5 => (PropertyTypeName.PtypGuid, Exactly(16)), 6 => ((PropertyTypeName)0, []), _ => (PropertyTypeName.PtypFloating64, Exactly(8)),
            };
            var value = set == PropertySetGuid.PS_PUBLIC_STRINGS || kind >= 128 ? new MeetingValue(set, 0, "OnlineMeeting" + word, type, content) : new MeetingValue(set, 0x8300 + kind, null, type, content);
            Check(value.Says(MeetingValue.Read(value.ToLine())), "meeting.line", Short(value.ToLine()));
            if (!values.Exists(v => v.Key == value.Key)) values.Add(value);
        }
        MeetingValue.Read(Text(data));
        MeetingValue.Read(MeetingValue.Line + Text(data));

        // Property "meeting.seal": the lines count while the text is as it was, and any change makes them void.
        if (values.Count == 0) return;
        List<string> all = ["BEGIN:VCALENDAR", "SUMMARY:x", .. values.Select(v => v.ToLine()), "END:VCALENDAR"];
        all.Insert(all.Count - 1, MeetingValue.SealOf(all));
        List<string> copy = [.. all];
        Check(MeetingValue.Take(copy) is { } taken && taken.Count == values.Count && taken.Zip(values).All(p => p.First.Says(p.Second)) && copy.Count == 3, "meeting.seal", "the values did not come back", "same");
        int at = data[0] % all.Count;
        all[at] += "x";
        Check(MeetingValue.Take(all) is null, "meeting.seal", $"line {at} was changed", "changed");
    }

    private static string Unescaped(string? value)
    {
        var text = new StringBuilder();
        for (int i = 0; i < value?.Length; i++) text.Append(value[i] != '\\' || i + 1 == value.Length ? value[i] : value[++i] is 'n' or 'N' ? '\n' : value[i]);
        return text.ToString();
    }

    private static MeetingForm? FormOf(string calendar, string method)
    {
        // The subject is the title and the names are those of the text, because others keep the mail from being a meeting.
        string title = calendar.Split('\n').FirstOrDefault(l => l.StartsWith("SUMMARY:", StringComparison.Ordinal)) is { } line ? Unescaped(line[8..].TrimEnd('\r')) : "";
        bool answer = method == "REPLY";
        using var mail = new MimeMessage { Subject = string.Join(' ', title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(w => string.Concat(w.Where(c => !char.IsControl(c))))) };
        mail.From.Add(answer ? Named("Bo", "bo@example.com") : Named("Anna", "anna@example.com"));
        mail.To.Add(answer ? Named("Anna", "anna@example.com") : Named("Bo", "bo@example.com"));
        var part = new TextPart("calendar") { Content = new MimeContent(new MemoryStream(Utf8.GetBytes(calendar))) };
        part.ContentType.Charset = "utf-8";
        part.ContentType.Parameters["method"] = method;
        mail.Body = new MultipartAlternative { new TextPart("plain") { Text = "x" }, part };
        return MeetingForm.Of(mail)?.Form;

        MailboxAddress Named(string name, string address) => new(calendar.Contains("CN=" + name, StringComparison.Ordinal) ? name : "", address);
    }
}
