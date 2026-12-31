// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing.Mime;
using MimeKit;
using MimeKit.Tnef;
using MimeKit.Utils;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse;

internal sealed partial class MailComparison
{
    private TextPart? CalendarText() => Leaves(mime.Body).OfType<TextPart>().Where(p => p.ContentType.IsMimeType("text", "calendar") && p.ContentType.Parameters["method"] is not null && p.ContentDisposition is null).ToList() is [var one] ? one : null;

    private static List<string> LinesOf(TextPart part) => Regex.Replace(part.Text, "\r?\n[ \t]", "").Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();

    // Every value that Outlook has about the meeting is said by the text, follows from it, or stands in a line of its own with the same bytes.
    private bool HasTheRest(List<string> written, string method)
    {
        var lines = new Dictionary<string, (string Type, byte[] Data)>();
        foreach (string line in written.Where(l => l.StartsWith("X-CONTINUMAIL-VALUE:", StringComparison.Ordinal)))
        {
            string[] parts = line["X-CONTINUMAIL-VALUE:".Length..].Split('/', 4);
            string set = parts[0].ToUpperInvariant() switch
            {
                "0006200200000000C000000000000046" => "P", "0006200800000000C000000000000046" => "C", "6ED8DA90450B101B98DA00AA003F1305" => "M", "0002032900000000C000000000000046" => "S", "00000000000000000000000000000000" => "", _ => "?",
            };
            if (parts.Length < 4 || set == "?" || !lines.TryAdd(parts[1].StartsWith('=') ? $"S:{parts[0].ToUpperInvariant()}:{Uri.UnescapeDataString(parts[1][1..])}" : set + parts[1], (parts[2], Convert.FromBase64String(parts[3])))) return false;
        }
        List<string> main = written.SkipWhile(l => l != "BEGIN:VEVENT").TakeWhile(l => l != "END:VEVENT").ToList();     // before it are the zones, and after it single dates of a series
        bool repeats = main.Exists(l => l.StartsWith("RRULE:", StringComparison.Ordinal));
        int? alarm = main.Contains("BEGIN:VALARM") && Regex.Match(string.Join('\n', main), "\nTRIGGER;RELATED=START:-PT(\\d{1,7})M\n") is { Success: true } trigger ? int.Parse(trigger.Groups[1].Value, CultureInfo.InvariantCulture) : null;
        string[] seals = written.Where(l => l.StartsWith("X-CONTINUMAIL-SEAL:", StringComparison.Ordinal)).ToArray();
        if (seals.Length != (lines.Count > 0 ? 1 : 0) || seals.Length == 1 && seals[0]["X-CONTINUMAIL-SEAL:".Length..] !=
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', written.Where(l => l != seals[0])))))) return false;

        bool ours = Read(() => (bool?)Writing.MeetingWriter.Fits(message)) == true;     // the import can have added who got the mail
        return Read(() =>
        {
            var names = Writing.ItemReadback.Names(message.File);
            foreach (var (name, id) in message.File.NameToIDMap.m_map) if (name.IsStringIdentifier) names[id] = $"S:{name.PropertySetGuid.ToString("N").ToUpperInvariant()}:{name.PropertyStringName}";
            var stored = _pc.GetAllProperties().Select(r => (Name: (ushort)r.wPropId >= 0x8000 ? names.GetValueOrDefault((ushort)r.wPropId, "") : $"{(ushort)r.wPropId:X4}", Record: r))
                .Where(v => v.Name is "0060" or "0061" || (lines.ContainsKey(v.Name) || !ours) && v.Name is "003F" or "0040" or "0075" or "0076" or "0051" or "5D07" or "0043" or "0044" or "0077" or "0078" or "0052" or "5D08" || v.Name.Length > 4 && v.Name[0] is 'P' or 'M' || alarm is not null && v.Name is "C8501" or "C8502" or "C8503" or "C8560" || v.Name.StartsWith("S:", StringComparison.Ordinal) && Regex.IsMatch(v.Name, "^S:[^:]*:(?!ContinuMail).*(Meeting|Skype)", RegexOptions.IgnoreCase | RegexOptions.Singleline))
                .ToDictionary(v => v.Name, v => v.Record);
            bool answer = method is "REPLY" or "COUNTER", days = main.Exists(l => l.StartsWith("DTSTART;VALUE=DATE:", StringComparison.Ordinal));
            DateTime? Clock(string name) => stored.TryGetValue(name, out var r) ? _pc.GetDateTimeProperty(r.wPropId) : null;
            DateTime? Second(string name) => Clock(name) is { } time ? time.AddTicks(-(time.Ticks % TimeSpan.TicksPerSecond)) : null;   // as the text has it
            bool Whole(string name) => Clock(name) is { } time && time.Ticks % TimeSpan.TicksPerSecond == 0;
            foreach (var (name, record) in stored)
            {
                bool small = record.wPropType is PropertyTypeName.PtypBoolean or PropertyTypeName.PtypInteger16 or PropertyTypeName.PtypInteger32 or PropertyTypeName.PtypFloating32;
                if (lines.Remove(name, out var line))
                {
                    byte[] data = small ? BitConverter.GetBytes(record.wPropType == PropertyTypeName.PtypBoolean ? record.dwValueHnid & 0xFF : record.wPropType == PropertyTypeName.PtypInteger16 ? record.dwValueHnid & 0xFFFF : record.dwValueHnid)
                        : record.wPropType == PropertyTypeName.PtypString8 ? Encoding.Unicode.GetBytes(_pc.GetStringProperty(record.wPropId) ?? "") : _pc.GetExternalRecordData(record) ?? [];
                    if (!data.AsSpan().SequenceEqual(line.Data) || line.Type != $"{(record.wPropType == PropertyTypeName.PtypString8 ? 0x1F : (int)record.wPropType):X4}") return (bool?)false;
                    continue;
                }
                int number = small ? unchecked((int)record.dwValueHnid) : 0;
                bool said = name switch
                {
                    "P820D" or "P820E" => Whole(name),
                    "M001A" => !answer && Whole(name),
                    "M0001" => answer && Whole(name),
                    "P8201" or "P8208" or "M0003" => true,   // compared with the text itself
                    "0060" => Clock(name) == Second("P820D"),
                    "0061" => Clock(name) == Second("P820E"),
                    "P8213" => Second("P820D") is { } from && Second("P820E") is { } to && (number == (int)(to - from).TotalMinutes || days && number == Writing.AppointmentWriter.LengthOf(from, to, true)),
                    "P8217" => number == (method == "CANCEL" ? 7 : 3),
                    "P8205" => number == (answer ? 2 : method == "CANCEL" ? 0 : 1),
                    "P8218" => number == (!answer ? 5 : (Text(0x001A) ?? "").ToUpperInvariant().Split('.')[^1] switch { "POS" => 3, "TENT" => 2, _ => 4 }),
                    "P8224" => number == (method == "REQUEST" ? 2 : 0) || number == 0,
                    "P8215" => (number & 0xFF) != 0 == days,
                    "M0005" => (number & 0xFF) != 0 == (repeats || main.Exists(l => l.StartsWith("RECURRENCE-ID", StringComparison.Ordinal))),
                    "M000A" => (number & 0xFF) != 0 == main.Exists(l => l.StartsWith("RECURRENCE-ID", StringComparison.Ordinal)),
                    "P8257" => (number & 0xFF) != 0 == (method == "COUNTER"),
                    "P8250" or "P8251" => method == "COUNTER" && Whole(name),   // compared with the text itself
                    "P8256" => method != "COUNTER" ? number == 0 : Second("P8250") is { } early && Second("P8251") is { } late && number == (int)(late - early).TotalMinutes,
                    "P8223" => (number & 0xFF) != 0 == repeats,
                    "P8228" => main.Exists(l => l.StartsWith("RECURRENCE-ID", StringComparison.Ordinal)) && Whole(name),   // compared with the text itself
                    "P8229" => (number & 0xFF) == 1,
                    "C8501" => number == alarm,
                    "C8502" => Clock(name) == Clock("P820D"),
                    "C8503" => (number & 0xFF) == 1,
                    "C8560" => Clock(name)?.AddMinutes(alarm ?? 0) == Clock("P820D"),
                    "M0002" => stored.TryGetValue("P8208", out var place) && _pc.GetStringProperty(record.wPropId) == _pc.GetStringProperty(place.wPropId),
                    "M0023" => stored.TryGetValue("M0003", out var id) && _pc.GetBytesProperty(record.wPropId) is { Length: > 40 } clean && _pc.GetBytesProperty(id.wPropId) is { Length: > 40 } full && clean.AsSpan(16, 4).IndexOfAnyExcept((byte)0) < 0 && clean.AsSpan(0, 16).SequenceEqual(full.AsSpan(0, 16)) && clean.AsSpan(20).SequenceEqual(full.AsSpan(20)),
                    _ => small ? number == 0 : record.wPropType is PropertyTypeName.PtypString or PropertyTypeName.PtypString8 && string.IsNullOrEmpty(_pc.GetStringProperty(record.wPropId)),
                };
                if (!said) return false;
            }
            return lines.Values.All(l => l.Type == "0000" && l.Data.Length == 0);   // what Outlook does not have
        }) == true;
    }

    // Reads the calendar text that the export made, and compares each value with the PST.
    private TextPart? Meeting()
    {
        if (CalendarText() is not { } part || Read(() => MeetingCalendar.Read(message)) is not { } meeting)
        {
            Lost(MboxReadback.Changed, "special-item-partial");
            return null;
        }
        if (!meeting.Exact) Lost(MboxReadback.Changed, "special-item-partial", "meeting-values-kept");
        PropertyID? Id(int id, Guid set) => Read(() => message.File.NameToIDMap.GetIDFromName(new PropertyName((PropertyLongID)id, set)));
        string? Clock(int id, Guid set) => Id(id, set) is { } known && Read(() => _pc.GetDateTimeProperty(known)) is { } time ? time.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture) : null;
        Guid own = PropertySetGuid.PSETID_Appointment, shared = PropertySetGuid.PSETID_Meeting;
        string[] kind = (Text(0x001A) ?? "").ToUpperInvariant().Split('.');
        bool reply = kind.Contains("RESP");
        bool other = Id(0x8257, own) is { } suggests && Read(() => _pc.GetBooleanProperty(suggests)) == true;
        string method = reply ? other ? "COUNTER" : "REPLY" : kind[^1] == "CANCELED" ? "CANCEL" : "REQUEST";
        List<string> written = LinesOf(part);
        if (!reported.Any(r => r.StartsWith("special-item-partial", StringComparison.Ordinal)) && !HasTheRest(written, method)) Differs(MboxReadback.Changed);
        written.RemoveAll(l => l.StartsWith("X-CONTINUMAIL-", StringComparison.Ordinal));
        // The zones by themselves: each must have the offsets that Outlook has, all through the year of the meeting.
        var zones = new Dictionary<string, List<string>>();
        for (int begin; (begin = written.IndexOf("BEGIN:VTIMEZONE")) >= 0;)
        {
            int count = written.IndexOf("END:VTIMEZONE") - begin + 1;
            if (count < 3 || !zones.TryAdd(Regex.Unescape(written[begin + 1]["TZID:".Length..]), written.GetRange(begin, count))) { Differs(MboxReadback.Changed); return part; }
            written.RemoveRange(begin, count);
        }
        var used = new HashSet<string>();
        if (Id(0x8216, own) is { } repeats && Bytes((int)repeats) is { } series && !Dates(series)) Differs(MboxReadback.Changed);
        // What the calendar text said and Outlook has no field for. It counts for this meeting, and its title for this subject.
        byte[]? id = Id(0x0003, shared) is { } unique ? Bytes((int)unique) : null;
        string? title = Text(0x0037);
        if (title is ['\u0001', _, ..]) title = title[2..];
        string[] rest = [];
        if (id is not null && Text((int)Writing.MeetingWriter.Rest) is { } json &&
            Read(() => System.Text.Json.JsonSerializer.Deserialize<string[]>(json)) is { Length: >= 3 } known && known[0] == Convert.ToHexString(id))
        {
            if (known[1] == (title ?? "")) title = known[2];
            rest = known[3..];
        }
        // Each of those lines is there as it was, or what it says is no longer so.
        foreach (string line in rest)
        {
            string name = Regex.Match(line, "^[A-Z-]+").Value;
            if (name is not ("CLASS" or "PRIORITY" or "DESCRIPTION" or "ATTENDEE")) continue;
            bool there = written.Remove(line);
            static string Loose(string? text) => Collapse(System.Net.WebUtility.HtmlDecode(Regex.Replace(text ?? "", "<[^>]*>", " ")).Replace('\u200B', ' ')).ToUpperInvariant();
            string address = Regex.Match(line, "mailto:(.*)$", RegexOptions.IgnoreCase).Groups[1].Value;
            bool gone = name switch
            {
                "CLASS" => Number(0x0036) is not (null or 0),
                "PRIORITY" => Number(0x0017) is not (null or 1),
                "DESCRIPTION" => new[] { Text(0x1000), Bytes(0x1013) is { } html ? Encoding.UTF8.GetString(html) : null }.All(t => !Loose(t).Contains(Loose(Regex.Replace(line[(line.IndexOf(':') + 1)..], @"\\(.)", c => c.Groups[1].Value is "n" or "N" ? "\n" : c.Groups[1].Value)))),
                "ATTENDEE" => _guests.Any(g => Same(g.Who?.Address, address)),
                _ => false,
            };
            if (there == gone) Differs(MboxReadback.Changed);
        }
        // The reminder is there when Outlook has one that is still to come, counted from the start, and no flag.
        PropertyID? Common(int which) => Id(which, PropertySetGuid.PSETID_Common);
        DateTime? begins = Id(0x820D, own) is { } b ? Read(() => _pc.GetDateTimeProperty(b)) : null, rings = Common(0x8560) is { } r ? Read(() => _pc.GetDateTimeProperty(r)) : null, due = Common(0x8502) is { } u ? Read(() => _pc.GetDateTimeProperty(u)) : null;
        double? early = Common(0x8503) is { } on && Read(() => _pc.GetBooleanProperty(on)) == true && method == "REQUEST" && Number(0x1090) is null or 0 && (due ?? begins) == begins ? (begins - rings)?.TotalMinutes : null;
        if (early < 0 || early % 1 != 0 || Common(0x8501) is { } m_ && Number((int)m_) is { } told && told != early && told != 1525252321) early = null;
        int bell = written.IndexOf("BEGIN:VALARM");
        if (bell < 0 ? early is not null : early is null || !written.Skip(bell).Take(5).SequenceEqual(["BEGIN:VALARM", "ACTION:DISPLAY", "DESCRIPTION:REMINDER", $"TRIGGER;RELATED=START:-PT{early}M", "END:VALARM"])) Differs(MboxReadback.Changed);
        if (bell >= 0) written.RemoveRange(bell, Math.Min(5, written.Count - bell));
        if (Number(0x0062) is { } owner and not 0 && !written.Remove($"X-MICROSOFT-CDO-OWNERAPPTID:{owner}")) Differs(MboxReadback.Omitted);
        string? replaced = null;
        var people = new List<(string Role, string Address, string Name, string? State, bool Asked)>();
        var values = new Dictionary<string, string>();
        foreach (string line in written.Where(l => !l.StartsWith("BEGIN:", StringComparison.Ordinal) && !l.StartsWith("END:", StringComparison.Ordinal)))
        {
            Match m = Regex.Match(line, "^([A-Z-]+)((?:;[A-Z-]+=(?:\"[^\"]*\"|[^\";:]*))*):(.*)$");
            string name = m.Groups[1].Value, about = m.Groups[2].Value, value = m.Groups[3].Value;
            if (name is "ORGANIZER" or "ATTENDEE")
                people.Add((name == "ORGANIZER" ? name : about.Contains(";ROLE=OPT-PARTICIPANT") ? "2" : about.Contains(";ROLE=NON-PARTICIPANT") ? "3" : "1", value.Replace("mailto:", ""), Regex.Replace(Regex.Match(about, ";CN=\"([^\"]*)\"").Groups[1].Value, "\\^(['^n])", c => c.Groups[1].Value switch { "'" => "\"", "^" => "^", _ => "\n" }), Regex.Match(about, ";PARTSTAT=([A-Z-]+)").Groups[1].Value, about.Contains(";RSVP=TRUE")));
            else if (Regex.Match(about, "^;TZID=\"([^\"]*)\"$") is { Success: true } inZone && name is "DTSTART" or "DTEND" or "RECURRENCE-ID")
            {
                used.Add(inZone.Groups[1].Value);
                values[name] = InUtc(inZone.Groups[1].Value, value, name == "DTEND" ? 0x825F : 0x825E) ?? "";
                if (name == "RECURRENCE-ID") replaced = value;
            }
            else if (about == ";VALUE=DATE" && name is "DTSTART" or "DTEND" or "RECURRENCE-ID")
            {
                values[name] = Midnight(value, name switch { "DTSTART" => 0x820D, "DTEND" => 0x820E, _ => 0x8228 }, name == "DTEND" ? 0x825F : 0x825E) ?? "";
                if (name == "RECURRENCE-ID") replaced = value;
            }
            else if (!m.Success || about.Length > 0 || !values.TryAdd(name, Regex.Replace(value, @"\\(.)", c => c.Groups[1].Value is "n" or "N" ? "\n" : c.Groups[1].Value))) Differs(MboxReadback.Changed);
            else if (name == "RECURRENCE-ID" && Id(0x825E, own) is { } none && Bytes((int)none) is not null) Differs(MboxReadback.Changed);     // its day is one of the zone
            else if (name == "RECURRENCE-ID") replaced = value;
        }
        void Must(string name, string? value) { if (values.Remove(name, out string? said) ? said != value : !string.IsNullOrEmpty(value)) Differs(MboxReadback.Changed); }
        Must("PRODID", "-//ContinuMail//EN");
        Must("VERSION", "2.0");
        Must("METHOD", method);
        if (part.ContentType.Parameters["method"] != method) Differs(MboxReadback.Changed);
        Must("DTSTART", Clock(other ? 0x8250 : 0x820D, own));
        Must("DTEND", Clock(other ? 0x8251 : 0x820E, own));
        Must("X-MS-OLK-ORIGINALSTART", other ? Clock(0x820D, own) : null);
        Must("X-MS-OLK-ORIGINALEND", other ? Clock(0x820E, own) : null);
        Must("DTSTAMP", Clock(reply ? 0x0001 : 0x001A, shared));
        Must("SEQUENCE", (Id(0x8201, own) is { } version ? Number((int)version) ?? 0 : 0).ToString(CultureInfo.InvariantCulture));
        Must("LOCATION", Id(0x8208, own) is { } place ? Text((int)place) : null);
        Must("STATUS", method == "CANCEL" ? "CANCELLED" : method == "REQUEST" && rest.Contains("STATUS:CONFIRMED") ? "CONFIRMED" : null);
        Must("CREATED", rest.FirstOrDefault(l => l.StartsWith("CREATED:", StringComparison.Ordinal))?["CREATED:".Length..]);
        Must("X-MICROSOFT-CDO-OWNER-CRITICAL-CHANGE", reply ? Clock(0x001A, shared) : null);
        Must("URL", Read(() => message.File.NameToIDMap.m_map.Where(n => n.Key.IsStringIdentifier && n.Key.PropertySetGuid.ToString("N").ToUpperInvariant() == "0002032900000000C000000000000046" && n.Key.PropertyStringName is "SkypeTeamsMeetingUrl" or "OnlineMeetingExternalLink")
            .OrderByDescending(n => n.Key.PropertyStringName, StringComparer.Ordinal).Select(n => _pc.GetStringProperty((PropertyID)n.Value)).FirstOrDefault(l => l is not null && Regex.IsMatch(l, @"\Ahttps?://[!-\[\]-~]+\z", RegexOptions.IgnoreCase))));
        Must("TRANSP", Id(0x8224, own) is { } busy && Number((int)busy) == 0 ? "TRANSPARENT" : null);
        if (values.Remove("SUMMARY", out string? called) ? Collapse(called) != Collapse(title) : !string.IsNullOrEmpty(title)) Differs(MboxReadback.Changed);
        // One date of a series: the time it had, and its day on the clock in the ID.
        bool single = Id(0x000A, shared) is { } oneDate && Read(() => _pc.GetBooleanProperty(oneDate)) == true;
        if (single && Clock(0x8228, own) is null && id is { Length: > 40 } && Id(0x000E, shared) is { } daily && Number((int)daily) is { } packed)
        {
            // The day in the ID with the time of the series: hours, minutes and seconds in 6 bits each.
            if (!values.Remove("RECURRENCE-ID", out string? inUtc) || inUtc.Length == 0 || replaced?[8..] != $"T{packed / 4096:00}{packed / 64 % 64:00}{packed % 64:00}") Differs(MboxReadback.Changed);
        }
        else Must("RECURRENCE-ID", single ? Clock(0x8228, own) : null);
        if (single && id is { Length: > 40 })
        {
            if (replaced is null || replaced[..8] != $"{id[16] * 256 + id[17]:0000}{id[18]:00}{id[19]:00}") Differs(MboxReadback.Changed);
            id = [.. id[..16], 0, 0, 0, 0, .. id[20..]];
        }
        if (!values.Remove("UID", out string? uid) || id is null || uid != Convert.ToHexString(id) &&
            !id.Skip(36).SequenceEqual((byte[])[.. BitConverter.GetBytes(uid.Length + 13), .. "vCal-Uid\u0001\0\0\0"u8, .. Encoding.ASCII.GetBytes(uid), 0])) Differs(MboxReadback.Changed);
        if (values.Count > 0 || !used.SetEquals(zones.Keys)) Differs(MboxReadback.Added);

        // Who called it, who is asked, and what one of them said.
        Person? author = PeopleOf(AddressField.Mailboxes(mime, HeaderId.From)).FirstOrDefault();
        bool asks = Read(() => (bool?)(_pc.GetBooleanProperty((PropertyID)0x0063) == true)) == true;
        static string Called(string? name, string? address) => string.IsNullOrWhiteSpace(name) || name == address ? "" : name;
        (string Address, string Name) by = (author?.Address ?? "", Called(author?.Name, author?.Address));
        (string Address, string Name) caller = _caller is not null ? (_caller, Called(_callerName, _caller)) : !reply ? by : _guests is [(_, { } one)] ? (one.Address, Called(one.Name, one.Address)) : ("", "");
        List<(string Role, string Address, string Name, string? State, bool Asked)> wanted = [("ORGANIZER", caller.Address, caller.Name, "", false)];
        if (reply) wanted.Add(("1", by.Address, by.Name, kind[^1] switch { "POS" => "ACCEPTED", "TENT" => "TENTATIVE", _ => "DECLINED" }, false));
        else wanted.AddRange(_guests.Where(g => !Same(g.Who?.Address, caller.Address)).Select(g => (g.Kind.ToString(CultureInfo.InvariantCulture), g.Who?.Address ?? "", Called(g.Who?.Name, g.Who?.Address), (string?)((g.Who is { } guest ? _before.GetValueOrDefault($"{g.Kind} {guest.Address}") : null) switch { 3 => "ACCEPTED", 4 => "DECLINED", 2 => "TENTATIVE", _ => "NEEDS-ACTION" }), asks)));
        if (!people.OrderBy(p => p.ToString(), StringComparer.Ordinal).SequenceEqual(wanted.OrderBy(p => p.ToString(), StringComparer.Ordinal))) Differs(MboxReadback.Changed);
        return part;

        // The time in the PST, if that is the midnight with which this day starts there, and Outlook has it as a whole day.
        string? Midnight(string day, int time, int zone) =>
            Id(0x8215, own) is { } whole && Read(() => _pc.GetBooleanProperty(whole)) == true && ((Id(zone, own) is { } its ? Bytes((int)its) : null) ?? (Id(0x8216, own) is { } pattern && Bytes((int)pattern) is not null && Id(0x8260, own) is { } dates ? Bytes((int)dates) : null)) is { } data && Id(time, own) is { } at && Read(() => _pc.GetDateTimeProperty(at)) is { } utc &&
            Read(() => (int?)Writing.ItemReadback.Offset(data, utc)) is { } offset && utc.AddMinutes(offset).ToString("yyyyMMdd'T'HHmmssfffffff", CultureInfo.InvariantCulture) == day + "T0000000000000" ? Clock(time, own) : null;

        // The rule gives the dates of Outlook, found there day by day, and each date that is out or different is so in the text. What it says about the dates is taken out of it.
        bool Dates(byte[] data)
        {
            if (Read(() => ((List<DateTime> Dates, DateTime Last, bool Ends, int? Count, HashSet<DateTime> Out, List<Writing.ItemReadback.Different> Changed)?)Writing.ItemReadback.DatesOf(data)) is not { Dates.Count: > 0 } series) return false;
            int end = written.IndexOf("END:VEVENT") + 1, first = written.IndexOf("BEGIN:VEVENT");
            if (first < 0 || end <= first || written[^1] != "END:VCALENDAR") return false;
            List<string> main = written.GetRange(first, end - first), others = written.GetRange(end, written.Count - end - 1), rules = main.FindAll(l => l.StartsWith("RRULE:", StringComparison.Ordinal)), left = main.FindAll(l => l.StartsWith("EXDATE", StringComparison.Ordinal));
            written.RemoveRange(end, others.Count);
            written.RemoveAll(l => rules.Contains(l) || left.Contains(l));
            bool days = main.Exists(l => l.StartsWith("DTSTART;VALUE=DATE:", StringComparison.Ordinal));
            if (rules.Count != 1) return false;
            DateTime begin = series.Dates[0];
            // A time as the text has it: a day, or the clock of a zone that is there as Outlook has it.
            string? When(string line, string name, DateTime clock, bool day)
            {
                if (day) return line == $"{name};VALUE=DATE:{clock:yyyyMMdd}" && clock.TimeOfDay.Ticks == 0 ? line : null;
                Match at = Regex.Match(line, $"^{name};TZID=\"([^\"]*)\":(\\d{{8}}T\\d{{6}})$");
                if (!at.Success || at.Groups[2].Value != clock.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture)) return null;
                used.Add(at.Groups[1].Value);
                return InUtc(at.Groups[1].Value, at.Groups[2].Value, 0x825E);
            }
            if (main.Find(l => l.StartsWith("DTSTART", StringComparison.Ordinal)) is not { } start || When(start, "DTSTART", begin, days) is null) return false;
            string rule = rules[0]["RRULE:".Length..], until = Regex.Match(rule, ";UNTIL=([^;]*)").Groups[1].Value, count = Regex.Match(rule, ";COUNT=([^;]*)").Groups[1].Value;
            string? last = !series.Ends ? "" : days ? series.Last.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : InUtc(Regex.Match(start, "\"([^\"]*)\"").Groups[1].Value, (series.Last + begin.TimeOfDay).ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture), 0x825E);
            if (until != last || count != (series.Count?.ToString(CultureInfo.InvariantCulture) ?? "") ||
                Calendar.RecurrenceRule.Parse(Regex.Replace(rule, ";UNTIL=[^;]*", ""))?.Dates(begin, series.Last.AddDays(1).AddTicks(-1), TimeZoneInfo.Utc, days).Take(Regex.IsMatch(rule, "FREQ=(DAILY|WEEKLY)") ? 400 : int.MaxValue).SequenceEqual(series.Dates) != true) return false;
            var gone = series.Out.Except(series.Changed.Select(c => c.Was)).Order().ToList();
            if (left.Count != gone.Count || !left.Zip(gone).All(l => When(l.First, "EXDATE", l.Second, days) is not null)) return false;

            string[] own = ["RECURRENCE-ID", "DTSTART", "DTEND", "SUMMARY", "LOCATION", "TRANSP", "RRULE", "EXDATE"];
            static string Name(string line) => line[..line.IndexOfAny([':', ';'])];
            static string? Of(List<string> lines, string name) => lines.Find(l => Name(l) == name);
            string Plain(string? line) => line is null ? "" : Regex.Replace(line[(line.IndexOf(':') + 1)..], @"\\(.)", c => c.Groups[1].Value is "n" or "N" ? "\n" : c.Groups[1].Value);
            foreach (var change in series.Changed.OrderBy(c => c.Was))
            {
                int size = others.IndexOf("END:VEVENT") + 1;
                if (size == 0) return false;
                List<string> one = others.GetRange(0, size);
                others.RemoveRange(0, size);
                bool whole = change.WholeDay is { } said ? said != 0 : days;
                if (!one.Where(l => !own.Contains(Name(l))).SequenceEqual(main.Where(l => !own.Contains(Name(l)))) || one.Where(l => own.Contains(Name(l))).GroupBy(Name).Any(g => g.Count() > 1) || Of(one, "RRULE") is not null || Of(one, "EXDATE") is not null ||
                    When(Of(one, "RECURRENCE-ID") ?? "", "RECURRENCE-ID", change.Was, days) is null || When(Of(one, "DTSTART") ?? "", "DTSTART", change.Start, whole) is null || When(Of(one, "DTEND") ?? "", "DTEND", change.End, whole) is null ||
                    Collapse(Plain(Of(one, "SUMMARY"))) != Collapse(change.Subject ?? Plain(Of(main, "SUMMARY"))) || Plain(Of(one, "LOCATION")) != (change.Place ?? Plain(Of(main, "LOCATION"))) ||
                    Plain(Of(one, "TRANSP")) != (change.Busy is { } busy ? busy == 0 ? "TRANSPARENT" : "" : Plain(Of(main, "TRANSP")))) return false;
            }
            return others.Count == 0;
        }

        string? InUtc(string zone, string local, int property)
        {
            if ((Id(property, own) is { } its && Bytes((int)its) is not null ? its : Id(0x8216, own) is { } pattern && Bytes((int)pattern) is not null ? Id(0x8260, own) : null) is not { } known || Bytes((int)known) is not { } data || !zones.TryGetValue(zone, out var lines) || Encoding.Unicode.GetString(data, 8, 2 * BitConverter.ToUInt16(data, 6)) != zone ||
                !DateTime.TryParseExact(local, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime clock)) return null;
            for (var day = new DateTime(clock.Year, 1, 1, 12, 0, 0); day.Year == clock.Year; day = day.AddDays(1))
                if (Said(lines, day) is not { } said || said != Writing.ItemReadback.Offset(data, day.AddMinutes(-said))) return null;
            return Said(lines, clock) is { } offset && Writing.ItemReadback.Offset(data, clock.AddMinutes(-offset)) == offset ? clock.AddMinutes(-offset).ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture) : null;
        }

        // The last change before this time of the clock counts.
        static int? Said(List<string> zone, DateTime clock)
        {
            var changes = new List<(DateTime At, int Offset)>();
            foreach (Match m in Regex.Matches(string.Join('\n', zone), "BEGIN:(?:STANDARD|DAYLIGHT)\nDTSTART:16010101T(\\d{6})\nTZOFFSETFROM:([+-]\\d{4})\nTZOFFSETTO:([+-]\\d{4})\n(?:RRULE:FREQ=YEARLY;BYDAY=(-?\\d)([A-Z]{2});BYMONTH=(\\d+)\n)?END:"))
            {
                int Minutes(int group) => (m.Groups[group].Value[0] == '-' ? -1 : 1) * (int.Parse(m.Groups[group].Value[1..3], CultureInfo.InvariantCulture) * 60 + int.Parse(m.Groups[group].Value[3..], CultureInfo.InvariantCulture));
                if (!m.Groups[4].Success) return Minutes(3);
                for (int year = clock.Year - 1; year <= clock.Year; year++)
                {
                    int month = int.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture), week = int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
                    var days = Enumerable.Range(1, DateTime.DaysInMonth(year, month)).Select(d => new DateTime(year, month, d)).Where(d => d.DayOfWeek.ToString().StartsWith(m.Groups[5].Value, StringComparison.OrdinalIgnoreCase)).ToList();
                    DateTime at = (week < 0 ? days[^1] : days[week - 1]) + TimeSpan.ParseExact(m.Groups[1].Value, "hhmmss", CultureInfo.InvariantCulture);
                    changes.Add((at, Minutes(3)));
                }
            }
            return changes.Where(c => c.At <= clock).OrderBy(c => c.At).Select(c => (int?)c.Offset).LastOrDefault();
        }
    }

    private bool IsOrganiser(int row) => Read(() => (bool?)(message.RecipientsTable.ContainsPropertyColumn((PropertyID)0x5FFD, PropertyTypeName.PtypInteger32) && ((message.RecipientsTable.GetInt32Property(row, (PropertyID)0x5FFD) ?? 0) & 2) != 0)) == true;
}
