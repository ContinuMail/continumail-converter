// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using MimeKit;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>
/// An invitation, a cancellation or an answer as Outlook keeps it. Only a mail that Outlook can show without leaving
/// anything out gets this form. Any other one stays a mail with a calendar file, and that is reported.
/// </summary>
internal sealed record MeetingForm(string MessageClass, DateTime Start, DateTime End, string Location, int Sequence, byte[] GlobalId, DateTime Stamp, int StateFlags, int Busy, int? IntendedBusy, int Response, bool Asks, string Title, IReadOnlyList<string> Kept)
{
    /// <summary>What Outlook had about the meeting beside the text, when the text comes from an export.</summary>
    internal IReadOnlyList<MeetingValue> Beside { get; init; } = [];

    /// <summary>The time that this date of a series had before, when the mail is about one date.</summary>
    internal DateTime? Original { get; init; }

    /// <summary>Another time that this answer suggests.</summary>
    internal (DateTime Start, DateTime End)? Proposed { get; init; }

    /// <summary>The zones that another program names for the start and the end.</summary>
    internal (MeetingZone Start, MeetingZone End)? Clocks { get; init; }

    /// <summary>The dates of a series of another program.</summary>
    internal MeetingPattern? Pattern { get; init; }

    /// <summary>It is about a whole series. Its dates are in <see cref="Pattern"/>, or among the values beside the text.</summary>
    internal bool Repeats { get; init; }

    /// <summary>The ID for one date of a series, or that of the series without a day (MS-OXOCAL 2.2.1.27).</summary>
    internal static byte[]? OnDay(byte[]? id, DateTime? day)
    {
        if (id is null || id.Length < 40) return null;
        byte[] own = [.. id];
        (own[16], own[17], own[18], own[19]) = day is { } on ? ((byte)(on.Year >> 8), (byte)on.Year, (byte)on.Month, (byte)on.Day) : default;
        return own;
    }

    /// <summary>What each guest answered before, for PidTagRecipientTrackStatus.</summary>
    internal IReadOnlyDictionary<string, int> Answered { get; init; } = new Dictionary<string, int>();
    internal IReadOnlyDictionary<string, int> AnsweredByRoom { get; init; } = new Dictionary<string, int>();

    /// <summary>From midnight to midnight in the zone of the meeting.</summary>
    internal bool WholeDays { get; init; }

    internal bool IsAnswer => MessageClass.StartsWith(Prefix + "Resp", StringComparison.Ordinal);
    internal const string Prefix = "IPM.Schedule.Meeting.";

    // What the properties, the mail itself or its people say. Everything else would be out of sight in Outlook.
    private static readonly HashSet<string> Known = ["UID", "DTSTAMP", "DTSTART", "DTEND", "SEQUENCE", "SUMMARY", "LOCATION", "ORGANIZER", "ATTENDEE", "STATUS", "TRANSP", "CREATED", "LAST-MODIFIED"];

    private static readonly HashSet<string> Organiser = ["CN"], Guest = ["CN", "ROLE", "CUTYPE", "PARTSTAT", "RSVP", "X-NUM-GUESTS"], Words_ = ["SUMMARY", "LOCATION", "DESCRIPTION"];

    // What Outlook writes when there is nothing to say.
    private static readonly HashSet<string> Nothing = ["CLASS:PUBLIC", "PRIORITY:5", "PRIORITY:0", "TRANSP:OPAQUE", "X-MICROSOFT-CDO-BUSYSTATUS:TENTATIVE", "X-MICROSOFT-CDO-INTENDEDSTATUS:BUSY", "X-MICROSOFT-CDO-ALLDAYEVENT:FALSE",
        "X-MICROSOFT-CDO-IMPORTANCE:1", "X-MICROSOFT-CDO-INSTTYPE:0", "X-MICROSOFT-DONOTFORWARDMEETING:FALSE", "X-MICROSOFT-DISALLOW-COUNTER:FALSE", "DESCRIPTION:"];

    // Lines of a program for itself. The guest sees none of them in any program, and they change nothing about the meeting.
    // Outlook does not show them. They are kept with the mail, and the export writes them again. Any other unknown line leaves the mail as it is.
    internal static readonly IReadOnlyDictionary<string, string> Harmless = new Dictionary<string, string>
    {
        ["X-APPLE-CREATOR-IDENTITY"] = "the name of the app that made the event, such as com.apple.mobilecal",
        ["X-APPLE-CREATOR-TEAM-IDENTITY"] = "the number of the company that made this app",
        ["X-ENTOURAGE_UUID"] = "the number of the event in the database of Entourage or Outlook for Mac. UID is the one that counts",
        ["X-MOZ-GENERATION"] = "how many times Thunderbird saved the event on the computer of the sender. SEQUENCE is the version that counts",
        ["X-MOZ-RECEIVED-DTSTAMP"] = "a note of Thunderbird: the DTSTAMP of the last mail about it that the sender got",
        ["X-MOZ-RECEIVED-SEQUENCE"] = "the same for its SEQUENCE",
    };

    // They can differ on the dates of a series. Not in a part of the event, such as a reminder, and not with a parameter.
    private static void LeaveOut(List<string> lines)
    {
        string part = "BEGIN:VEVENT";
        lines.RemoveAll(l =>
        {
            if (l.StartsWith("BEGIN:", StringComparison.Ordinal) || l.StartsWith("END:", StringComparison.Ordinal)) part = l;
            return part == "BEGIN:VEVENT" && l.IndexOf(':') is > 0 and var colon && Harmless.ContainsKey(l[..colon]);
        });
    }

    /// <summary>Lines that count until the meeting is another one, although Outlook has no field for them. The export writes them again.</summary>
    internal static readonly HashSet<string> Again = ["CLASS", "PRIORITY", "DESCRIPTION", "ATTENDEE", .. Harmless.Keys];

    /// <summary>Minutes before the start.</summary>
    internal int? Reminder { get; init; }

    private static readonly HashSet<string> Usual = ["", "REMINDER", "THIS IS AN EVENT REMINDER", "EVENT REMINDER", "ALARM", "DEFAULT MOZILLA DESCRIPTION"];

    // Takes the reminder out of the event. False for one that Outlook does not have.
    private static bool Alarm(List<string> lines, Func<string, bool> shown, out int? minutes)
    {
        minutes = null;
        int at = lines.IndexOf("BEGIN:VALARM"), end = lines.IndexOf("END:VALARM");
        if (at < 0) return true;
        if (end < at) return false;
        List<string> alarm = lines.GetRange(at + 1, end - at - 1);
        lines.RemoveRange(at, end - at + 1);
        if (!alarm.Remove("ACTION:DISPLAY") || alarm.FindIndex(l => l.StartsWith("TRIGGER", StringComparison.Ordinal)) is not (>= 0 and var which)) return false;
        string trigger = alarm[which];
        alarm.RemoveAt(which);
        string about = trigger["TRIGGER".Length..].Replace(";RELATED=START", "").Replace(";VALUE=DURATION", "");
        if (alarm is [['D', 'E', 'S', 'C', 'R', 'I', 'P', 'T', 'I', 'O', 'N', ':', .. var text]] && Plain(text) is var said && (Usual.Contains(said.Trim().ToUpperInvariant()) || lines.Contains("SUMMARY:" + text) || shown(said))) alarm.Clear();
        if (alarm.Count > 0 || about is not [':', .. var length]) return false;
        TimeSpan before;
        try { before = -System.Xml.XmlConvert.ToTimeSpan(length); }
        catch (Exception ex) when (ex is FormatException or OverflowException) { return false; }
        if (before < TimeSpan.Zero || before.Ticks % TimeSpan.TicksPerMinute != 0 || before.TotalMinutes > 1_000_000) return false;
        minutes = (int)before.TotalMinutes;
        return true;
    }

    /// <summary>The number by which Exchange knows the appointment of the organiser (PidTagOwnerAppointmentId).</summary>
    internal int? Owner { get; init; }

    /// <summary>The words of a text, to see whether another one has them too.</summary>
    internal static string Bare(string text) => OneSpace(System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(text, "<[^>]*>", " ")).Replace('\u200B', ' '));

    internal static (MeetingForm Form, TextPart Part)? Of(MimeMessage mail)
    {
        if (mail.Headers.Contains("X-Mozilla-Draft-Info") || mail.From.Mailboxes.Count() != 1) return null;
        MimeEntity? body = Within(Within(mail.Body, "mixed"), "related");
        if (body is not MultipartAlternative versions || versions.OfType<TextPart>().Where(p => p.ContentType.IsMimeType("text", "calendar")).ToList() is not [var part] ||
            !versions.OfType<TextPart>().Any(p => p.IsPlain || p.IsHtml) || part.ContentDisposition is not null || part.ContentType.Name is { Length: > 0 }) return null;
        // A second one can be about another meeting. Only one can be the item of Outlook.
        if (mail.BodyParts.Any(p => p != part && p.ContentType.IsMimeType("text", "calendar") && p.ContentType.Parameters["method"] is not null)) return null;
        return Words(part) is { } text && !text.Contains('\0') && Read(text, part.ContentType.Parameters["method"], mail) is { } form ? (form, part) : null;
    }

    // The text stands before the files, and before the pictures in it.
    private static MimeEntity? Within(MimeEntity? body, string kind) => body is Multipart { Count: > 0 } group && group.ContentType.IsMimeType("multipart", kind) ? group[0] : body;

    // Null when a letter does not fit the character set that the mail names.
    private static string? Words(TextPart part)
    {
        if (part.Content is null) return null;
        using var bytes = new System.IO.MemoryStream();
        part.Content.DecodeTo(bytes);
        return (part.ContentType.Charset is { Length: > 0 } charset ? TextDecoder.EncodingOf(charset) : Encoding.UTF8) is { } encoding ? TextDecoder.Strict(bytes.ToArray(), encoding) : null;
    }

    private static MeetingForm? Read(string text, string? method, MimeMessage mail)
    {
        List<string> lines = IcalParseSupport.UnfoldIcalLines(text).Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
        if (MeetingValue.Take(lines) is not { } beside || !Zones(lines, beside, out List<MeetingZone> zones)) return null;
        bool ours = beside.Count > 0;
        var named = new List<(MeetingZone Zone, DateTime Since)>();
        if (!ours && !Named(lines, named)) return null;
        if (!ours) Ends(lines, named);
        MeetingZone? startClock = null, endClock = null;
        int begin = lines.IndexOf("BEGIN:VEVENT"), end = lines.IndexOf("END:VEVENT");
        byte[]? pattern = beside.FirstOrDefault(v => v.Set == PSTFileFormat.PropertySetGuid.PSETID_Appointment && v.Id == 0x8216 && v.Type == PSTFileFormat.PropertyTypeName.PtypBinary)?.Data;
        if (begin < 1 || end < begin || pattern is null && ours && end != lines.Count - 2 || lines[0] != "BEGIN:VCALENDAR" || lines[^1] != "END:VCALENDAR") return null;
        method = method?.Trim().ToUpperInvariant();
        if (lines.Take(begin).Skip(1).Any(l => l.StartsWith("BEGIN:", StringComparison.Ordinal)) || lines.Take(begin).Count(l => l.StartsWith("METHOD:", StringComparison.Ordinal)) != 1 ||
            !lines.Contains("METHOD:" + method)) return null;
        if (lines.Take(begin).Skip(1).Any(l => !l.StartsWith("PRODID:", StringComparison.Ordinal) && l != "VERSION:2.0" && l != "METHOD:" + method && l != "CALSCALE:GREGORIAN")) return null;

        var values = new Dictionary<string, string>();
        var guests = new List<(string Address, string Answer, bool Optional, bool Asked, bool Room)>();
        var kept = new List<string>();
        var dates = new List<string>();
        int days = 0;
        string? replaced = null;      // the day of the series, as it is written
        int? owner = null;
        string? all = null;
        bool Shown(string text) => (all ??= Bare(mail.TextBody ?? "") + "\n" + Bare(mail.HtmlBody ?? "")).Contains(Bare(text), StringComparison.OrdinalIgnoreCase);
        List<string> own = lines.GetRange(begin + 1, end - begin - 1);
        List<string> said = [.. own], more = lines.GetRange(end + 1, lines.Count - end - 2);
        if (!ours) { LeaveOut(said); LeaveOut(more); }
        if (!Alarm(own, Shown, out int? reminder) || reminder is not null && method != "REQUEST") return null;
        foreach (string line in own)
        {
            int colon = Colon(line);
            if (colon < 1) return null;
            string[] head = Parts(line[..colon]);
            string name = head[0], value = line[(colon + 1)..];
            if (head.Length == 1 && Harmless.ContainsKey(name)) { kept.Add(line); continue; }
            // An answer names the version of the invitation. Outlook has it as a value.
            if (ours && name == "X-MICROSOFT-CDO-OWNER-CRITICAL-CHANGE" && head.Length == 1) continue;
            if ((pattern is not null || !ours) && name is "RRULE" or "EXDATE") { dates.Add(line); continue; }
            if (ours && line == "URL:" + MeetingValue.LinkIn(beside)) continue;   // Outlook has it as a value
            if (ours && name is "DTSTART" or "DTEND" or "RECURRENCE-ID" && head is [_, var zoned] && zones.Find(z => zoned == $"TZID=\"{z.Name}\"") is { } zone)
            {
                if (zone.Utc(value) is not { } utc || !values.TryAdd(name, utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture))) return null;
                continue;
            }
            if (!ours && name is "DTSTART" or "DTEND" or "RECURRENCE-ID" && head is [_, ['T', 'Z', 'I', 'D', '=', .. var id_]])
            {
                if (named.Find(z => z.Zone.Name == id_.Trim('"')) is not ({ } its, var since) || !DateTime.TryParseExact(value, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime clock_) || clock_ < since ||
                    its.Utc(value) is not { } utc || !values.TryAdd(name, utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture))) return null;
                if (name == "DTSTART") startClock = its; else if (name == "DTEND") endClock = its; else replaced = value;
                continue;
            }
            // A day without a zone is that day on this computer, also for Outlook.
            if (!ours && name is "DTSTART" or "DTEND" or "RECURRENCE-ID" && head is [_, "VALUE=DATE"])
            {
                if (!DateTime.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime day_) || day_.Year is < 1602 or > 9998 || OfThisComputer(day_) is not { } its || its.Utc(value + "T000000") is not { } utc ||
                    !values.TryAdd(name, utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture))) return null;
                if (name == "RECURRENCE-ID") { replaced = value; continue; }
                if (name == "DTSTART") startClock = its; else endClock = its;
                days++;
                continue;
            }
            // A whole day starts at midnight in the zone that Outlook has for it.
            if (ours && name is "DTSTART" or "DTEND" or "RECURRENCE-ID" && head is [_, "VALUE=DATE"])
            {
                byte[]? data = ZoneData(beside, name == "DTEND" ? 0x825F : 0x825E);
                if (MeetingZone.Read(data)?.Utc(value + "T000000") is not { } midnight || !values.TryAdd(name, midnight.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture))) return null;
                if (name == "RECURRENCE-ID") replaced = value; else days++;
                continue;
            }
            if (name == "RECURRENCE-ID" && head.Length == 1) { if (value.Length != 16 || !values.TryAdd(name, value)) return null; continue; }
            if (method == "COUNTER" && name is "X-MS-OLK-ORIGINALSTART" or "X-MS-OLK-ORIGINALEND" && head.Length == 1) { if (!values.TryAdd(name, value)) return null; continue; }
            if (head.Length == 1 && Nothing.Contains(line)) { if (!values.TryAdd("=" + name, value)) return null; if (Again.Contains(name) && value.Length > 0) kept.Add(line); continue; }
            if (name == "X-MICROSOFT-CDO-APPT-SEQUENCE" && head.Length == 1) { if (!values.TryAdd(name, value)) return null; continue; }
            if (name == "X-MICROSOFT-CDO-OWNERAPPTID" && head.Length == 1) { if (owner is not null || !int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int its_)) return null; owner = its_; continue; }
            // The mail has the text itself, or Outlook would not show it.
            if (name == "DESCRIPTION" && head.Length <= 2 && head.Skip(1).All(Tongue)) { if (!values.TryAdd("=" + name, value) || !Shown(Plain(value))) return null; kept.Add(line); continue; }
            if (Words_.Contains(name) && head.Length == 2 && Tongue(head[1])) head = [name];
            if (!Known.Contains(name) || head.Skip(1).Any(p => name is not ("ORGANIZER" or "ATTENDEE") || p.IndexOf('=') is var end_ && (end_ < 1 || !(name == "ORGANIZER" ? Organiser : Guest).Contains(p[..end_].ToUpperInvariant())))) return null;
            if (line is "STATUS:CONFIRMED" || name == "CREATED") kept.Add(line);
            string? Said(string parameter) => head.Skip(1).FirstOrDefault(p => p.StartsWith(parameter + "=", StringComparison.OrdinalIgnoreCase))?[(parameter.Length + 1)..].ToUpperInvariant();
            if (name is "ORGANIZER" or "ATTENDEE")
            {
                if (!value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) return null;
                value = value["mailto:".Length..];
                // Outlook has the name of the mail, so another one would be out of sight.
                if (head.Skip(1).FirstOrDefault(p => p.StartsWith("CN=", StringComparison.OrdinalIgnoreCase))?[3..].Trim('"') is { Length: > 0 } called && !Same(called, value) &&
                    !mail.From.Mailboxes.Concat(mail.To.Mailboxes).Concat(mail.Cc.Mailboxes).Concat(mail.Bcc.Mailboxes).Where(m => Same(m.Address, value)).All(m => m.Name == IcalParseSupport.Caret(called) || Shown(called))) return null;
            }
            if (name == "ATTENDEE")
            {
                // Outlook has a room, or another resource, where a mail has a blind copy (MS-OXCICAL 2.1.3.1.1.20.2). The mail has to say the same.
                bool room = method is "REQUEST" or "CANCEL" && Said("CUTYPE") == "RESOURCE" && Said("ROLE") == "NON-PARTICIPANT" && mail.Bcc.Mailboxes.Any(m => Same(m.Address, value));
                if (!room && (Said("ROLE") is not (null or "REQ-PARTICIPANT" or "OPT-PARTICIPANT") || Said("CUTYPE") is not (null or "INDIVIDUAL")) || Said("DELEGATED-TO") is not null || Said("DELEGATED-FROM") is not null || Said("X-NUM-GUESTS") is not (null or "0")) return null;
                bool author_ = Same(value, mail.From.Mailboxes.First().Address);
                bool invited = mail.To.Mailboxes.Concat(mail.Cc.Mailboxes).Any(m => Same(m.Address, value));
                // Google also lists who invites, and those who got a mail of their own. The mail has to name them.
                if (!room && method is "REQUEST" or "CANCEL" && (author_ ? Said("PARTSTAT") is null or "ACCEPTED" or "NEEDS-ACTION" : !invited && Said("PARTSTAT") is null or "NEEDS-ACTION" && Shown(value)))
                {
                    if (kept.Exists(l => l.StartsWith("ATTENDEE", StringComparison.Ordinal) && Same(l[(l.LastIndexOf(':') + 1)..], value))) return null;
                    kept.Add(line);
                    continue;
                }
                guests.Add((value, Said("PARTSTAT") ?? "NEEDS-ACTION", Said("ROLE") == "OPT-PARTICIPANT", Said("RSVP") == "TRUE", room));
            }
            else if (name.StartsWith("DT", StringComparison.Ordinal) && head.Length > 1 || !values.TryAdd(name, value)) return null;
        }

        // A zone that no time has would be out of sight, and Outlook has one for both times or for none.
        if (startClock is null != endClock is null || startClock != endClock && startClock?.Name == endClock?.Name && days == 0 || named.Any(z => z.Zone != startClock && z.Zone != endClock && !(days > 0 && more.Exists(l => l.StartsWith("DTSTART;TZID=", StringComparison.Ordinal) && Parts(l[..Colon(l)])[1][5..].Trim('"') == z.Zone.Name)))) return null;

        string? Value(string name) => values.GetValueOrDefault(name);
        if (Plain(Value("UID") ?? "") is not { Length: > 0 } uid || IdOf(uid) is not { } id || !Ascii.IsValid(uid) || Time("DTSTART") is not { } start || Time("DTEND") is not { } finish || finish < start || days == 1 || days > 0 && finish == start || Time("DTSTAMP") is not { } stamp ||
            !ours && (finish - start).Ticks % TimeSpan.TicksPerMinute != 0 || !int.TryParse(Value("SEQUENCE") ?? "0", NumberStyles.None, CultureInfo.InvariantCulture, out int sequence)) return null;
        if (days > 0 && !ours)
        {
            if (startClock!.Local(finish) is not { TimeOfDay.Ticks: 0 }) return null;     // the rule of this computer is another one in the next year
            endClock = startClock;
        }
        if (Value("X-MICROSOFT-CDO-APPT-SEQUENCE") is { } again_ && again_ != sequence.ToString(CultureInfo.InvariantCulture) || values.ContainsKey("=TRANSP") && Value("TRANSP") is not null || Value("TRANSP") is not null && values.ContainsKey("=X-MICROSOFT-CDO-INTENDEDSTATUS") || days > 0 && values.ContainsKey("=X-MICROSOFT-CDO-ALLDAYEVENT")) return null;
        (DateTime Start, DateTime End)? proposed = null;
        if (method == "COUNTER")
        {
            // Outlook also shows the time that the meeting has. Without it nobody can say what the answer is about.
            if (days > 0 || pattern is not null || Time("X-MS-OLK-ORIGINALSTART") is not { } first || Time("X-MS-OLK-ORIGINALEND") is not { } last || last < first || !ours && (last - first).Ticks % TimeSpan.TicksPerMinute != 0) return null;
            (proposed, start, finish) = ((start, finish), first, last);
        }
        DateTime? original = values.ContainsKey("RECURRENCE-ID") ? Time("RECURRENCE-ID") : null;
        if (original is { } was)
        {
            // Outlook has the day as it is written, and looks for it on the clock of the meeting. Without a zone that clock is UTC.
            byte[]? data = ZoneData(beside, 0x825E);
            MeetingZone? its = ours ? MeetingZone.Read(data) : startClock;
            bool whole = replaced?.Length == 8;
            if (pattern is not null || dates.Count > 0 || whole != days > 0 || (its is null && data is null && ZoneData(beside, 0x825F) is null ? was : its?.Local(was)) is not { } day || whole && day.TimeOfDay != default ||
                !ours && (replaced ?? Value("RECURRENCE-ID"))![..8] != day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) || OnDay(id, day) is not { } one) return null;
            id = one;
        }
        // The rule and the changed dates say what the series in Outlook says, and nothing else.
        if (pattern is not null && (MeetingZone.Read(ZoneData(beside, 0x825E)) is not { } clock || clock.Local(start) is not { } begins || clock.Local(finish) is not { } finishes || MeetingSeries.Read(pattern, begins, finishes, days > 0) is not { } series ||
            series.Lines(clock)?.SequenceEqual(dates) != true || series.ChangedEvents(clock, lines.GetRange(begin, end - begin + 1))?.SequenceEqual(lines.GetRange(end + 1, lines.Count - end - 2)) != true)) return null;
        MeetingPattern? foreign = null;
        if (!ours && more.Count > 0 && dates.Count == 0) return null;
        if (!ours && dates.Count > 0)
        {
            // Outlook has one zone for all of it. A series in UTC has none, and its dates are those of UTC.
            MeetingZone its = startClock ?? new(MeetingPattern.NoName, 0, 0, null, null);
            if (method == "COUNTER" || startClock != endClock || its.Local(start) is not { } begins_ || its.Local(finish) is not { } finishes_ ||
                days == 0 && finishes_ - begins_ != finish - start ||     // over a change of the clock Thunderbird gives each date the hours that pass, and Outlook those of the clock
                Changes(said, more, its, named, days > 0) is not { } changes ||
                (foreign = MeetingPattern.Of(dates, begins_, finishes_, days > 0, its, changes)) is null) return null;
        }
        string title = Plain(Value("SUMMARY") ?? ""), place = Plain(Value("LOCATION") ?? "");
        if (!OneSpace(mail.Subject ?? "").Contains(OneSpace(title), StringComparison.Ordinal) || !ours && place.Any(char.IsControl) || Value("STATUS") is { } status && status != (method == "CANCEL" ? "CANCELLED" : "CONFIRMED")) return null;

        // The people of the meeting are those of the mail. Outlook shows no others.
        string author = mail.From.Mailboxes.First().Address, organiser = Value("ORGANIZER") ?? "";
        HashSet<string> Of(InternetAddressList list) => list.Mailboxes.Select(m => m.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        HashSet<string> must = Of(mail.To), can = Of(mail.Cc), rooms = Of(mail.Bcc);   // Outlook shows who may stay away as a copy
        // One answer is asked of all, or of nobody, and nobody is there twice. Only a room can be among the guests too.
        if (guests.Count == 0 || mail.Bcc.Count != guests.Count(g => g.Room) || !rooms.SetEquals(guests.Where(g => g.Room).Select(g => g.Address)) || guests.Select(g => g.Asked).Distinct().Count() > 1 ||
            guests.GroupBy(g => g.Address, StringComparer.OrdinalIgnoreCase).Any(g => g.Count(x => x.Room) > 1 || g.Count(x => !x.Room) > 1)) return null;
        bool asks = guests[0].Asked;
        bool free = Value("TRANSP") == "TRANSPARENT";
        if (method is "REQUEST" or "CANCEL")
        {
            if (!Same(author, organiser) || guests.Any(g => g.Answer is not ("NEEDS-ACTION" or "ACCEPTED" or "TENTATIVE" or "DECLINED")) ||
                !must.SetEquals(guests.Where(g => !g.Optional && !g.Room).Select(g => g.Address)) || !can.SetEquals(guests.Where(g => g.Optional).Select(g => g.Address))) return null;
            Dictionary<string, int> Before(bool room) => guests.Where(g => g.Room == room).ToDictionary(g => g.Address, g => g.Answer switch { "TENTATIVE" => 2, "ACCEPTED" => 3, "DECLINED" => 4, _ => 0 }, StringComparer.OrdinalIgnoreCase);
            return Made(method, null) is { } made ? made with { Answered = Before(room: false), AnsweredByRoom = Before(room: true) } : null;
        }
        if (method is not ("REPLY" or "COUNTER") || guests is not [var (who, answer, _, _, _)] || asks || free || !Same(who, author) || !must.SetEquals([organiser]) || can.Count > 0) return null;
        return Made("REPLY", answer);

        MeetingForm? Made(string kind, string? said) => Make(kind, said, start, finish, place, sequence, id, stamp, free, asks, title, kept) is { } form ? form with { Owner = owner, Reminder = reminder, Beside = beside, WholeDays = days > 0, Clocks = startClock is { } one_ ? (one_, endClock!) : null, Repeats = pattern is not null || foreign is not null, Pattern = foreign, Proposed = proposed, Original = original } : null;
        DateTime? Time(string name) => DateTime.TryParseExact(Value(name), "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time) && time.Year >= 1601 ? time : null;
    }

    /// <summary>Null for an answer that Outlook does not have.</summary>
    internal static MeetingForm? Make(string method, string? answer, DateTime start, DateTime end, string place, int sequence, byte[] id, DateTime stamp, bool free, bool asks, string title, IReadOnlyList<string> kept)
    {
        return (method, answer) switch
        {
            ("REQUEST", _) => new(Prefix + "Request", start, end, place, sequence, id, stamp, 3, 1, free ? 0 : 2, 5, asks, title, kept),
            ("CANCEL", _) => new(Prefix + "Canceled", start, end, place, sequence, id, stamp, 7, 0, free ? 0 : null, 5, asks, title, kept),
            ("REPLY", "ACCEPTED") => Answer("Resp.Pos", 3),
            ("REPLY", "TENTATIVE") => Answer("Resp.Tent", 2),
            ("REPLY", "DECLINED") => Answer("Resp.Neg", 4),
            _ => null,
        };
        MeetingForm Answer(string kind, int response) => new(Prefix + kind, start, end, place, sequence, id, stamp, 3, 2, null, response, false, title, kept);
    }

    // A series without a zone for its times has one for its dates.
    private static byte[]? ZoneData(List<MeetingValue> beside, int id)
    {
        byte[]? Data(int which) => beside.FirstOrDefault(v => v.Set == PSTFileFormat.PropertySetGuid.PSETID_Appointment && v.Id == which && v.Type != 0)?.Data;
        return Data(id) ?? (Data(0x8216) is not null && Data(0x825E) is null && Data(0x825F) is null ? Data(0x8260) : null);
    }

    // Takes out the zones that Outlook has too. Any other one stays, and then the mail does not become a meeting.
    private static bool Zones(List<string> lines, List<MeetingValue> beside, out List<MeetingZone> zones)
    {
        zones = new[] { 0x825E, 0x825F }.Select(id => MeetingZone.Read(ZoneData(beside, id))).OfType<MeetingZone>().Distinct().ToList();
        foreach (MeetingZone zone in zones)
        {
            List<string> written = zone.Lines().ToList();
            int at = lines.IndexOf("BEGIN:VTIMEZONE");
            if (at < 0) continue;   // the export had to write the time in UTC
            if (!lines.Skip(at).Take(written.Count).SequenceEqual(written)) return false;
            lines.RemoveRange(at, written.Count);
        }
        return true;
    }

    // Takes out the zones of another program.
    private static bool Named(List<string> lines, List<(MeetingZone Zone, DateTime Since)> zones)
    {
        for (int at; (at = lines.IndexOf("BEGIN:VTIMEZONE")) >= 0;)
        {
            int end = lines.IndexOf("END:VTIMEZONE", at);
            if (end < 0 || MeetingZone.FromText(lines.GetRange(at, end - at + 1)) is not { } zone || zones.Exists(z => z.Zone.Name == zone.Zone.Name)) return false;
            zones.Add(zone);
            lines.RemoveRange(at, end - at + 1);
        }
        return true;
    }

    // Writes the end where another program gives the length. It stays when programs can mean different ends by it, and then the mail is no meeting.
    private static void Ends(List<string> lines, List<(MeetingZone Zone, DateTime Since)> named)
    {
        for (int at = 0; (at = lines.IndexOf("BEGIN:VEVENT", at)) >= 0; at++)
        {
            int end = at + 1;
            while (end < lines.Count && !lines[end].StartsWith("BEGIN:", StringComparison.Ordinal) && !lines[end].StartsWith("END:", StringComparison.Ordinal)) end++;
            List<string> own = lines.GetRange(at + 1, end - at - 1);
            if (own.FindAll(l => l.StartsWith("DTSTART", StringComparison.Ordinal)) is not [var start] || own.Exists(l => l.StartsWith("DTEND", StringComparison.Ordinal)) || own.FindAll(l => l.StartsWith("DURATION:", StringComparison.Ordinal)) is not [var length] ||
                System.Text.RegularExpressions.Regex.Match(length, @"^DURATION:\+?P(?:(\d{1,4})W|(?:(\d{1,5})D)?(T(?=\d)(?:(\d{1,5})H)?(?:(\d{1,7})M)?(?:(\d{1,8})S)?)?)$") is not { Success: true } said || Colon(start) is not (> 0 and var colon)) continue;
            int Part(int group) => said.Groups[group].Success ? int.Parse(said.Groups[group].Value, CultureInfo.InvariantCulture) : 0;
            TimeSpan lasts = new(Part(1) * 7 + Part(2), Part(4), Part(5), Part(6));
            string[] head = Parts(start[..colon]);
            string value = start[(colon + 1)..], form = head is [_, "VALUE=DATE"] ? "yyyyMMdd" : head.Length == 1 ? "yyyyMMdd'T'HHmmss'Z'" : "yyyyMMdd'T'HHmmss";
            if (lasts == default || form.Length == 8 && said.Groups[3].Success || !DateTime.TryParseExact(value, form, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime from) || from.Year > 9900) continue;
            string until = (from + lasts).ToString(form, CultureInfo.InvariantCulture);
            if (head is [_, ['T', 'Z', 'I', 'D', '=', .. var id]] && (named.Find(z => z.Zone.Name == id.Trim('"')).Zone is not { } zone || zone.Utc(until) - zone.Utc(value) != lasts)) continue;
            lines[at + 1 + own.IndexOf(length)] = "DTEND" + start["DTSTART".Length..colon] + ":" + until;
        }
    }

    private static readonly HashSet<string> OfOneDate = ["RECURRENCE-ID", "DTSTART", "DTEND", "SUMMARY", "LOCATION", "RRULE", "EXDATE", "LAST-MODIFIED"];

    // The changed dates of a series of another program, on its clock. Null when one says more than another time, title or place.
    private static List<MeetingSeries.Change>? Changes(List<string> series, List<string> more, MeetingZone zone, List<(MeetingZone Zone, DateTime Since)> named, bool wholeDays)
    {
        // The value of a line that can be another one, and all other lines.
        static (Dictionary<string, (string[] Head, string Value)> Own, List<string> Others)? Split(List<string> lines)
        {
            var own = new Dictionary<string, (string[], string)>();
            var rest = new List<string>();
            int inside = 0;
            foreach (string line in lines)
            {
                if (line.StartsWith("BEGIN:", StringComparison.Ordinal)) inside++;
                int colon = Colon(line);
                if (colon < 1) return null;
                string[] head = Parts(line[..colon]);
                if (inside > 0 || !OfOneDate.Contains(head[0])) rest.Add(line);
                else if (!own.TryAdd(head[0], (head, line[(colon + 1)..])) && head[0] != "EXDATE") return null;
                if (line.StartsWith("END:", StringComparison.Ordinal)) inside--;
            }
            return inside == 0 ? (own, rest) : null;
        }
        (DateTime Time, bool Day)? Clock((string[] Head, string Value) line)
        {
            DateTime? Read(string form) => DateTime.TryParseExact(line.Value, form, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime time) && time.Year is > 1601 and < 9999 ? time : null;
            switch (line.Head)
            {
                // Outlook shows it from midnight on the clock of the series.
                case [_, "VALUE=DATE"]:
                    return Read("yyyyMMdd") is { } day && zone.Utc(line.Value + "T000000") is { } midnight && OfThisComputer(day)?.Utc(line.Value + "T000000") == midnight ? (day, true) : null;
                case [_, ['T', 'Z', 'I', 'D', '=', .. var name]]:
                    // Whole days are on the clock of this computer. A zone with the same rules shows the same times.
                    (MeetingZone Zone, DateTime Since)? its = named.Exists(z => z.Zone.Name == name.Trim('"')) ? named.Find(z => z.Zone.Name == name.Trim('"')) : null;
                    return (its?.Zone == zone || wholeDays && its?.Zone is { } other && other with { Name = zone.Name } == zone) && Read("yyyyMMdd'T'HHmmss") is { } clock && zone.Utc(line.Value) is not null && clock >= its!.Value.Since ? (clock, false) : null;
                case [_]:
                    return Read("yyyyMMdd'T'HHmmss'Z'") is { } utc && zone.Local(DateTime.SpecifyKind(utc, DateTimeKind.Utc)) is { } local && zone.Utc(local.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture)) == utc ? (local, false) : null;
                default: return null;
            }
        }
        static string? Text(Dictionary<string, (string[] Head, string Value)> of, string name) =>
            !of.TryGetValue(name, out var line) ? "" : line.Head.Length == 1 || line.Head.Length == 2 && Tongue(line.Head[1]) ? Plain(line.Value) : null;

        var changes = new List<MeetingSeries.Change>();
        if (more.Count == 0) return changes;
        if (Split(series) is not var (its, all) || Text(its, "SUMMARY") is not { } title || Text(its, "LOCATION") is not { } place) return null;
        for (int at = 0, end; at < more.Count; at = end + 1)
        {
            end = more.IndexOf("END:VEVENT", at);
            if (more[at] != "BEGIN:VEVENT" || end < 0 || Split(more.GetRange(at + 1, end - at - 1)) is not var (own, rest) || !rest.SequenceEqual(all) || own.ContainsKey("RRULE") || own.ContainsKey("EXDATE") ||
                !own.TryGetValue("RECURRENCE-ID", out var id) || !own.TryGetValue("DTSTART", out var from) || !own.TryGetValue("DTEND", out var to) ||
                Clock(id) is not var (was, wasDay) || wasDay != wholeDays || Clock(from) is not var (start, day) || Clock(to) is not var (finish, endDay) || day != endDay ||
                start.Second != 0 || finish.Second != 0 || Text(own, "SUMMARY") is not { } called || Text(own, "LOCATION") is not { } where || where.Any(char.IsControl)) return null;
            // Outlook takes an empty one from the series.
            if (called.Length == 0 && title.Length > 0 || where.Length == 0 && place.Length > 0) return null;
            changes.Add(new(was, start, finish, called == title ? null : called, where == place ? null : where, null, day));
        }
        return changes;
    }

    private static MeetingZone? OfThisComputer(DateTime day) =>
        MeetingZone.Read(AppointmentWriter.Definition(OutlookTimeZone.InYearOf(TimeZoneInfo.Local, CalendarEventMapper.LocalToUtc(day, TimeZoneInfo.Local))).GetBytes());

    private static bool Same(string a, string b) => a.Length > 0 && a.Equals(b, StringComparison.OrdinalIgnoreCase);

    // A semicolon in quotes belongs to a value.
    private static string[] Parts(string head)
    {
        var parts = new List<string>();
        bool quoted = false;
        int from = 0;
        for (int i = 0; i < head.Length; i++)
            if (head[i] == '"') quoted = !quoted;
            else if (head[i] == ';' && !quoted) { parts.Add(head[from..i]); from = i + 1; }
        parts.Add(head[from..]);
        return [.. parts];
    }

    // The colon before the value. One in quotes belongs to a parameter.
    private static int Colon(string line)
    {
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
            if (line[i] == '"') quoted = !quoted;
            else if (line[i] == ':' && !quoted) return i;
        return -1;
    }

    private static bool Tongue(string parameter) => parameter.StartsWith("LANGUAGE=", StringComparison.OrdinalIgnoreCase);

    private static string OneSpace(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    internal static string Plain(string value)
    {
        var text = new StringBuilder();
        for (int i = 0; i < value.Length; i++)
            text.Append(value[i] != '\\' || i + 1 == value.Length ? value[i] : value[++i] is 'n' or 'N' ? '\n' : value[i]);
        return text.ToString();
    }

    /// <summary>The ID of a meeting in Outlook, with the one of another program inside (MS-OXOCAL 2.2.1.27).</summary>
    internal static byte[]? IdOf(string uid)
    {
        // One date of a series has its day in the ID, and the export writes capital letters.
        if (GlobalObjectIdCodec.TryDecode(uid, out byte[] own, out byte[] whole)) return Convert.ToHexString(own) == uid && own.AsSpan().SequenceEqual(whole) ? own : null;
        byte[] data = [.. "vCal-Uid"u8, 1, 0, 0, 0, .. Encoding.ASCII.GetBytes(uid), 0];
        return [.. Convert.FromHexString("040000008200E00074C5B7101A82E008"), .. new byte[20], .. BitConverter.GetBytes(data.Length), .. data];
    }
}
