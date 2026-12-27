// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reverse.Items;
using Mail2Pst.Core.Writing;
using MimeKit;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse;

/// <summary>The calendar text of a meeting mail, made from what Outlook has about the meeting now.</summary>
/// <param name="Exact">False when the PST says more about the meeting than the text can.</param>
internal sealed record MeetingCalendar(string Method, string? Answer, DateTime Start, DateTime End, string Place, int Sequence, string Uid, DateTime Stamp, bool Free, bool Asks, MeetingZone? StartZone, MeetingZone? EndZone, DateTime? Answered, string? Title, string[] Lines, bool Exact)
{
    /// <summary>Marked by Outlook as the one who called the meeting.</summary>
    internal PstRecipient? Caller { get; init; }

    /// <summary>The time that this date of a series had before, when the mail is about one date.</summary>
    internal DateTime? Original { get; init; }

    internal int? Owner { get; init; }

    /// <summary>Minutes before the start.</summary>
    internal int? Reminder { get; init; }

    /// <summary>Another time that this answer suggests. The meeting itself still has the old one.</summary>
    internal (DateTime Start, DateTime End)? Proposed { get; init; }

    /// <summary>All dates of a series, when the mail is about the whole of it.</summary>
    internal MeetingSeries? Series { get; init; }

    /// <summary>From midnight to midnight in the zone of the meeting.</summary>
    internal bool WholeDays { get; init; }

    /// <summary>What the PST says beside the text. Null when it cannot be written as a line.</summary>
    internal IReadOnlyList<MeetingValue>? Beside { get; init; }

    /// <summary>Whether the text that the import kept comes from an export and has the same values. Null for any other text.</summary>
    internal bool? IsIn(string? layout)
    {
        foreach (Models.BodyLayout.Raw raw in Models.BodyLayout.Raws(Models.BodyLayout.TreeOf(layout)))
        {
            using var source = new System.IO.MemoryStream(Encoding.Latin1.GetBytes(raw.Content));
            if (MimeEntity.Load(source) is not TextPart { Text: var text } part || !part.ContentType.IsMimeType("text", "calendar")) continue;
            List<string> lines = Calendar.IcalParseSupport.UnfoldIcalLines(text).Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
            if (!lines.Exists(l => l.StartsWith(MeetingValue.Seal, StringComparison.Ordinal))) continue;
            return Beside is not null && MeetingValue.Take(lines) is { } said && Lines(said).SequenceEqual(Lines(said.Exists(IsReader) ? Beside : Beside.Where(v => !IsReader(v))));   // the import can add who got the mail
        }
        return null;
        static bool IsReader(MeetingValue value) => MeetingValue.IsReader(value.Set, value.Id);
        static IEnumerable<string> Lines(IEnumerable<MeetingValue> values) => values.Select(v => v.ToLine()).Order(StringComparer.Ordinal);
    }

    /// <summary>Thunderbird shows this meeting an hour wrong after a restart, when the user accepts it (ical.js, repaired in its pull request 1050). No other form of the text is better.</summary>
    /// <param name="now">What is over by then does not matter.</param>
    internal bool IsMisread(DateTime now)
    {
        if (Method != "REQUEST" || WholeDays) return false;
        if (Series is not { } series) return End > now && (Misread(StartZone, Start) || Misread(EndZone, End));
        if (StartZone is not { } zone || zone.Local(Start) is not { } first) return false;
        DateTime far = now.AddYears(20);
        return RecurrencePlanner.OutlookDates(series.Pattern, first.Date, series.LastDay is { } last && last < far ? last : far)
            .Where(d => !series.Out.Contains(d + first.TimeOfDay)).Select(d => ItemZone.Of(zone, Start)?.Utc(d + first.TimeOfDay)).Any(t => t > now && (Misread(zone, t.Value) || Misread(EndZone, t.Value + (End - Start))));
    }
    private static bool Misread(MeetingZone? zone, DateTime utc) => zone is null ? !ItemZone.Here.Shows(utc) : ItemZone.Of(zone, utc) is { } known && !known.Says(utc);

    // What the text has, what follows from it, and what Outlook notes for itself.
    private static readonly HashSet<string> Known =
    [
        "P8200", "P8201", "P8205", "P8208", "P820D", "P820E", "P8213", "P8215", "P8217", "P8218", "P8223", "P8224", "P8229", "P8250", "P8251", "P8256", "P8257",
        "M0002", "M0003", "M0005", "M000A", "M001A", "M0023",
    ];

    /// <summary>Null for a meeting that cannot be written without saying something wrong.</summary>
    internal static MeetingCalendar? Read(MessageObject note)
    {
        PropertyContext pc = note.PC;
        PropertyID? Id(int id, bool meeting) => note.File.NameToIDMap.GetIDFromName(new PropertyName((PropertyLongID)id, meeting ? PropertySetGuid.PSETID_Meeting : PropertySetGuid.PSETID_Appointment));
        int? Number(int id) => Id(id, false) is { } known ? pc.GetInt32Property(known) : null;
        bool Yes(int id, bool meeting = false) => Id(id, meeting) is { } known && pc.GetBooleanProperty(known) == true;
        DateTime? Time(int id, bool meeting = false) => Id(id, meeting) is { } known ? pc.GetDateTimeProperty(known) : null;
        string Words(int id, bool meeting = false) => (Id(id, meeting) is { } known ? pc.GetStringProperty(known) : null) ?? "";

        string type = pc.GetStringProperty(PropertyID.PidTagMessageClass) ?? "";
        var (method, answer) = type.ToUpperInvariant() switch
        {
            "IPM.SCHEDULE.MEETING.REQUEST" => ("REQUEST", (string?)null),
            "IPM.SCHEDULE.MEETING.CANCELED" => ("CANCEL", null),
            "IPM.SCHEDULE.MEETING.RESP.POS" => ("REPLY", "ACCEPTED"),
            "IPM.SCHEDULE.MEETING.RESP.TENT" => ("REPLY", "TENTATIVE"),
            "IPM.SCHEDULE.MEETING.RESP.NEG" => ("REPLY", "DECLINED"),
            _ => ("", null),
        };
        byte[]? Data(int id) => Id(id, false) is { } known && pc.GetRecordByPropertyID(known) is not null ? pc.GetBytesProperty(known) ?? [] : null;
        byte[]? pattern = Data(0x8216);
        bool repeats = Yes(0x8223);
        if (method.Length == 0 || repeats != pattern is not null || (repeats ? Yes(0x000A, true) : Yes(0x0005, true) != Yes(0x000A, true))) return null;
        if (Time(0x820D) is not { } start || Time(0x820E) is not { } end || end < start || Time(method == "REPLY" ? 0x0001 : 0x001A, true) is not { } stamp ||
            Id(0x0003, true) is not { } unique || UidOf(Yes(0x000A, true) ? MeetingForm.OnDay(pc.GetBytesProperty(unique), null) : pc.GetBytesProperty(unique)) is not { } uid || Number(0x8201) < 0) return null;

        // An answer can suggest another time (MS-OXOCAL 2.2.7). Outlook has none for a whole series.
        (DateTime Start, DateTime End)? proposed = Yes(0x8257) && Time(0x8250) is { } early && Time(0x8251) is { } late && late >= early ? (early, late) : null;
        if (Yes(0x8257) && (proposed is null || method != "REPLY" || repeats || Yes(0x8215))) return null;

        string place = Words(0x8208), where = Words(0x0002, true);
        int state = Number(0x8217) ?? 0, answered = Number(0x8218) ?? 0;
        int? busy = Number(0x8224);
        // The time in the zone of the meeting, or in UTC when the zone cannot say it.
        byte[]? startData = Data(0x825E), endData = Data(0x825F), datesData = Data(0x8260);
        if (repeats && startData is null && endData is null) startData = endData = datesData;
        MeetingZone? from = MeetingZone.Read(startData), to = MeetingZone.Read(endData);
        bool zones = startData is null && endData is null;
        if (from?.Local(start) is null || to?.Local(end) is null || proposed is { } other && (from.Local(other.Start) is null || to.Local(other.End) is null) || from.Name == to.Name && from != to) from = to = null;
        else zones = true;
        // Near a change of the clock Thunderbird shows a time of a zone an hour wrong once the invitation is accepted, and one in UTC right when the clock of this computer does not change then.
        // The zone is a value beside the text, so it is not lost.
        if (method == "REQUEST" && from is not null && !repeats && !Yes(0x8215) && !Yes(0x000A, true) && (Misread(from, start) || Misread(to, end)) && !Misread(null, start) && !Misread(null, end)) (from, to, zones) = (null, null, false);
        // The text names the days. Without the zone nobody knows which.
        bool days = Yes(0x8215);
        if (days && (from?.Local(start) is not { TimeOfDay.Ticks: 0 } || to?.Local(end) is not { TimeOfDay.Ticks: 0 } || end == start)) return null;
        // The dates of a series are on the clock of a zone. It must be that of the times.
        MeetingSeries? series = null;
        if (repeats && (from?.Local(start) is not { } begins || from.Local(end) is not { } finishes || !days && finishes - begins != end - start /* Thunderbird gives the later dates another length */ || datesData is not null && MeetingZone.Read(datesData) is var ruled && (ruled?.Name == Writing.MeetingPattern.NoName ? ruled with { Name = from.Name } : ruled) != from ||
            Data(0x8233) is { } old && MeetingZone.ReadOld(old, from.Name) != from || (series = MeetingSeries.Read(pattern, begins, finishes, days)) is null || series.Lines(from) is null || series.ChangedEvents(from, []) is null)) return null;
        // What must follow from the rest: how it is shown until it is answered, its length, and what was answered.
        int? shown = Number(0x8205), length = Number(0x8213);
        bool follows = (shown is null || method switch { "REQUEST" => shown == 1 || shown == (busy ?? 2), "CANCEL" => shown == 0, _ => shown == 2 }) &&
            (length is null || length == (end - start).TotalMinutes || days && length == Writing.AppointmentWriter.LengthOf(start, end, true)) && (pc.GetDateTimeProperty((PropertyID)0x0060) ?? start) == start && (pc.GetDateTimeProperty((PropertyID)0x0061) ?? end) == end &&
            (answered is 0 or 5 || answer is not null && answered == answer switch { "ACCEPTED" => 3, "TENTATIVE" => 2, _ => 4 });
        var (title, lines) = MeetingWriter.RestOf(note, pc.GetBytesProperty(unique));
        // One date of a series has its day on the clock of the meeting in the ID. The text names the time it had.
        DateTime? original = Yes(0x000A, true) ? Time(0x8228) ?? AtTimeOfSeries(pc.GetBytesProperty(unique)) : null;
        if (Yes(0x000A, true) && (original is not { } was || was.Ticks % TimeSpan.TicksPerSecond != 0 || (startData is null && endData is null ? was : from?.Local(was)) is not { } day || days && day.TimeOfDay != default ||
            !pc.GetBytesProperty(unique).AsSpan().SequenceEqual(MeetingForm.OnDay(pc.GetBytesProperty(unique), day)))) return null;
        bool exact = !days && !repeats && (proposed is { } offer ? offer.Start.Ticks % TimeSpan.TicksPerSecond == 0 && offer.End.Ticks % TimeSpan.TicksPerSecond == 0 && (Number(0x8256) ?? (int)(offer.End - offer.Start).TotalMinutes) == (int)(offer.End - offer.Start).TotalMinutes
                : Time(0x8250) is null && Time(0x8251) is null && Number(0x8256) is null or 0) && original is null && zones && follows && (where.Length == 0 || where == place) && (busy is null or 0 or 2 || busy == -1 && method == "REPLY") && (method == "CANCEL") == ((state & 4) != 0) &&
            start.Ticks % TimeSpan.TicksPerSecond == 0 && end.Ticks % TimeSpan.TicksPerSecond == 0 && !place.Any(c => char.IsControl(c)) && NothingElse(note, method, start, end, Number(0x8201) ?? 0, from);
        // The same meeting as the import would read it from the text.
        DateTime Whole(DateTime time) => time.AddTicks(-(time.Ticks % TimeSpan.TicksPerSecond));
        List<MeetingValue>? beside = MeetingValue.AllOf(note) is { } all && MeetingForm.IdOf(uid) is { } id && MeetingForm.Make(method, answer, Whole(start), Whole(end), place, Number(0x8201) ?? 0, id, Whole(stamp), busy == 0, false, "", []) is { } form
            ? MeetingValue.Beside(all, MeetingWriter.FromText(form with { Reminder = MeetingValue.ReminderOf(note), WholeDays = days, Repeats = repeats, Proposed = proposed is { } p ? (Whole(p.Start), Whole(p.End)) : null, Original = original, GlobalId = original is null ? id : pc.GetBytesProperty(unique) })) : null;
        return new(method, answer, start, end, place, Number(0x8201) ?? 0, uid, stamp, busy == 0, pc.GetBooleanProperty((PropertyID)0x0063) == true, from, to, method == "REPLY" ? Time(0x001A, true) : null, title,
            lines.Where(l => l.StartsWith("CREATED:", StringComparison.Ordinal) || l == "STATUS:CONFIRMED" && method == "REQUEST" || StillSaid(note, l)).ToArray(), exact) { Reminder = MeetingValue.ReminderOf(note), Owner = pc.GetInt32Property((PropertyID)0x0062) is { } number and not 0 ? number : null, Beside = beside, WholeDays = days, Original = original, Series = series, Proposed = proposed };

        // Exchange can leave the time out. Then it is the day in the ID and the time of day of the series (MS-OXCICAL 2.1.3.1.1.20.20).
        DateTime? AtTimeOfSeries(byte[]? id) => id is { Length: > 40 } && Id(0x000E, true) is { } known && pc.GetInt32Property(known) is >= 0 and var time && (time >> 12, time >> 6 & 63, time & 63) is ( < 24, < 60, < 60) and var (hour, minute, second)
            ? from?.Utc($"{id[16] * 256 + id[17]:0000}{id[18]:00}{id[19]:00}T{hour:00}{minute:00}{second:00}") : null;
    }

    // A line that Outlook has no field for, unless what it says is another thing now.
    private static bool StillSaid(MessageObject note, string line)
    {
        int end = line.IndexOfAny([';', ':']);
        if (end < 0 || !MeetingForm.Again.Contains(line[..end])) return false;
        string Said() => string.Concat(new[] { (PropertyID)0x1000, PropertyID.PidTagHtml }.Select(id => id == PropertyID.PidTagHtml ? Encoding.UTF8.GetString(note.PC.GetBytesProperty(id) ?? []) : note.PC.GetStringProperty(id) ?? "").Select(t => "\n" + MeetingForm.Bare(t)));
        return line[..end] switch
        {
            "CLASS" => note.PC.GetInt32Property((PropertyID)0x0036) is null or 0,
            "PRIORITY" => note.PC.GetInt32Property((PropertyID)0x0017) is null or 1,
            "DESCRIPTION" => Said().Contains(MeetingForm.Bare(MeetingForm.Plain(line[(line.IndexOf(':') + 1)..])), StringComparison.OrdinalIgnoreCase),
            "ATTENDEE" => !Enumerable.Range(0, note.RecipientCount).Any(i => StoredText.Column(note, i, PropertyID.PidTagEmailAddress) is { } address && line.EndsWith(":mailto:" + address, StringComparison.OrdinalIgnoreCase)),
            _ => true,
        };
    }

    // Everything else that is filled in is something that the text leaves out.
    private static bool NothingElse(MessageObject note, string method, DateTime start, DateTime end, int sequence, MeetingZone? zone)
    {
        PropertyContext pc = note.PC;
        Dictionary<ushort, string> names = ItemReadback.Names(note.File);
        return pc.GetAllProperties().All(r => (ushort)r.wPropId < 0x8000 || !names.TryGetValue((ushort)r.wPropId, out string? name) || name[0] is not ('P' or 'M') && !(name.StartsWith("S:", StringComparison.Ordinal) && MeetingValue.IsOnline(name[2..])) || Known.Contains(name) || Follows(name, r.wPropId) || MeetingValue.IsNothingIn(pc, r, name));

        // Outlook also stores the same thing in other ways.
        bool Follows(string name, PropertyID id) => name switch
        {
            "P8235" => pc.GetDateTimeProperty(id) == start,
            "P8236" => pc.GetDateTimeProperty(id) == end,
            "P825E" or "P825F" or "P8234" => zone is not null,   // checked above, and what Outlook calls the zone in its own language
            "P8233" => zone is not null && MeetingZone.ReadOld(pc.GetBytesProperty(id), zone.Name) == zone,
            "P8238" or "P823B" or "P823C" => (pc.GetStringProperty(id) ?? "").Split(';').Select(n => n.Trim()).All(n => n.Length == 0 || People().Contains(n)),
            "M0024" => string.Equals(pc.GetStringProperty(id), "IPM.Appointment", StringComparison.OrdinalIgnoreCase),
            "P825D" => pc.GetBytesProperty(id) is [1, 0, 0, 0, 0, 0, 0, 0],   // nobody (MS-OXOCAL 2.2.1.25)
            "P8203" => pc.GetInt32Property(id) == sequence,
            "M0026" => method == "REQUEST" && pc.GetInt32Property(id) == 1,   // an invitation, which the method says
            "M0001" => method == "REPLY",
            "M0004" => method == "REPLY",   // the answer has no text of its own, which the mail shows
            _ => false,
        };

        HashSet<string> People()
        {
            var people = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < note.RecipientCount; i++)
                foreach (PropertyID id in new[] { PropertyID.PidTagDisplayName, PropertyID.PidTagEmailAddress, (PropertyID)0x39FE })
                    if (StoredText.Column(note, i, id) is { Length: > 0 } text) people.Add(text.Trim());
            foreach (PropertyID id in new[] { (PropertyID)0x0042, (PropertyID)0x0065 })
                if (pc.GetStringProperty(id) is { Length: > 0 } text) people.Add(text.Trim());
            return people;
        }
    }

    /// <summary>The ID that another program gave the meeting, or that of Outlook as text (MS-OXOCAL 2.2.1.27, MS-OXCICAL 2.1.3.1.1.20.26).</summary>
    internal static string? UidOf(byte[]? id)
    {
        if (id is null || id.Length < 40 || id.AsSpan(16, 4).ContainsAnyExcept((byte)0)) return null;   // the day of one date of a series
        ReadOnlySpan<byte> mark = [.. "vCal-Uid"u8, 1, 0, 0, 0];
        if (!id.AsSpan(40).StartsWith(mark)) return Convert.ToHexString(id);
        ReadOnlySpan<byte> own = id.AsSpan(40 + mark.Length);
        if (own.Length < 2 || own[^1] != 0 || own[..^1].ContainsAnyExceptInRange((byte)0x20, (byte)0x7E)) return null;
        return Encoding.ASCII.GetString(own[..^1]);
    }

    /// <summary>Null when a person in it has no address.</summary>
    internal TextPart? ToPart(string? title, string? authorName, string? author, IReadOnlyList<PstRecipient> people)
    {
        if (!PstMailReader.IsAddress(author)) return null;
        PstRecipient? organiser = Caller ?? (Method == "REPLY" && people.Count == 1 ? people[0] : null);
        List<PstRecipient> guests = people.Where(p => !string.Equals(p.Address, organiser?.Address ?? author, StringComparison.OrdinalIgnoreCase)).ToList();
        // Somebody else can write the invitation. Outlook marks who called the meeting.
        if (organiser is null && Method != "REPLY") organiser = new PstRecipient(author!, authorName, PstRecipientKind.To);
        if (!PstMailReader.IsAddress(organiser?.Address) || Method != "REPLY" && (guests.Count == 0 || guests.Any(g => !PstMailReader.IsAddress(g.Address)))) return null;
        var lines = new List<string>(
        [
            "BEGIN:VCALENDAR", "PRODID:-//ContinuMail//EN", "VERSION:2.0", "METHOD:" + Kind, .. Zones(), "BEGIN:VEVENT", "UID:" + Escaped(Uid), .. Original is { } was ? new[] { "RECURRENCE-ID" + When(StartZone, was) } : [],
            "DTSTAMP:" + At(Stamp), "DTSTART" + When(StartZone, Proposed?.Start ?? Start), "DTEND" + When(EndZone, Proposed?.End ?? End),
            .. Proposed is null ? [] : new[] { "X-MS-OLK-ORIGINALSTART:" + At(Start), "X-MS-OLK-ORIGINALEND:" + At(End) }, "SEQUENCE:" + Sequence.ToString(CultureInfo.InvariantCulture), "SUMMARY:" + Escaped(Title ?? title ?? ""),
        ]);
        if (Series?.Lines(StartZone!) is { } dates) lines.InsertRange(lines.Count - 2, dates);
        if (Place.Length > 0) lines.Add("LOCATION:" + Escaped(Place));
        lines.AddRange(Lines.Where(l => !l.StartsWith("ATTENDEE", StringComparison.Ordinal)));
        if (Owner is { } owner) lines.Add("X-MICROSOFT-CDO-OWNERAPPTID:" + owner.ToString(CultureInfo.InvariantCulture));   // MS-OXCICAL 2.1.3.1.1.20.41
        if (Answered is { } version) lines.Add("X-MICROSOFT-CDO-OWNER-CRITICAL-CHANGE:" + At(version));   // MS-OXCICAL 2.1.3.1.1.20.40
        if (MeetingValue.LinkIn(Beside) is { } link) lines.Add("URL:" + link);
        if (Free) lines.Add("TRANSP:TRANSPARENT");
        if (Method == "CANCEL") lines.Add("STATUS:CANCELLED");
        lines.Add("ORGANIZER" + Name(organiser!.DisplayName, organiser.Address) + ":mailto:" + organiser.Address);
        if (Method == "REPLY") lines.Add("ATTENDEE" + Name(authorName, author!) + ";PARTSTAT=" + Answer + ":mailto:" + author);
        else
            foreach (PstRecipient guest in guests)
                lines.Add("ATTENDEE" + Name(guest.DisplayName, guest.Address) + (guest.Kind switch { PstRecipientKind.Cc => ";ROLE=OPT-PARTICIPANT", PstRecipientKind.Bcc => ";CUTYPE=RESOURCE;ROLE=NON-PARTICIPANT", _ => "" }) +
                    ";PARTSTAT=" + (guest.Answered switch { 2 => "TENTATIVE", 3 => "ACCEPTED", 4 => "DECLINED", _ => "NEEDS-ACTION" }) + (Asks ? ";RSVP=TRUE" : "") + ":mailto:" + guest.Address);
        lines.AddRange(Lines.Where(l => l.StartsWith("ATTENDEE", StringComparison.Ordinal)));
        if (Reminder is { } before) lines.AddRange(["BEGIN:VALARM", "ACTION:DISPLAY", "DESCRIPTION:REMINDER", "TRIGGER;RELATED=START:-PT" + before.ToString(CultureInfo.InvariantCulture) + "M", "END:VALARM"]);
        int inside = lines.Count;
        lines.Add("END:VEVENT");
        if (Series?.ChangedEvents(StartZone!, lines.GetRange(lines.IndexOf("BEGIN:VEVENT"), lines.Count - lines.IndexOf("BEGIN:VEVENT"))) is { } changed) lines.AddRange(changed);
        lines.Add("END:VCALENDAR");
        if (Beside is { Count: > 0 })
        {
            lines.InsertRange(inside, Beside.Select(v => v.ToLine()));
            lines.Insert(inside + Beside.Count, MeetingValue.SealOf(lines));
        }
        var part = new TextPart("calendar") { Text = string.Concat(lines.Select(l => FollowUpCalendar.Fold(l) + "\r\n")) };
        part.ContentType.Parameters["method"] = Kind;
        return part;
    }

    private string Kind => Proposed is null ? Method : "COUNTER";     // MS-OXCICAL 2.1.3.1.1.1

    private IEnumerable<string> Zones() => WholeDays && Series?.Changes.All(c => c.WholeDays) != false ? [] : new[] { StartZone, EndZone }.OfType<MeetingZone>().Distinct().SelectMany(z => z.Lines());

    private string When(MeetingZone? zone, DateTime utc) => WholeDays ? ";VALUE=DATE:" + zone!.Local(utc)!.Value.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : Time(zone, utc);

    private static string Time(MeetingZone? zone, DateTime utc) => zone is null ? ":" + At(utc)
        : $";TZID=\"{zone.Name}\":" + zone.Local(utc)!.Value.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);

    private static string At(DateTime utc) => utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
    private static string Escaped(string value) => FollowUpCalendar.Text(value);

    // RFC 6868 for what a parameter cannot hold as it is.
    internal static string Name(string? name, string address) => string.IsNullOrWhiteSpace(name) || name == address ? "" :
        ";CN=\"" + string.Concat(name.Where(c => !char.IsControl(c))).Replace("^", "^^").Replace("\"", "^'") + "\"";
}
