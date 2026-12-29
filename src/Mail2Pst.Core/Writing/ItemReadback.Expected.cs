// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mail2Pst.Core.Models;
using PSTFileFormat;
using RecurrenceFrequency = Mail2Pst.Core.Models.RecurrenceFrequency;

namespace Mail2Pst.Core.Writing;

internal static partial class ItemReadback
{
    // ---- What must be there ----

    private sealed class Lines : List<string>
    {
        public void Text(string key, string? value) { if (!string.IsNullOrEmpty(value)) Add($"{key}={value}"); }
        public void Number(string key, long value) => Add($"{key}={value}");
        public void Flag(string key, bool value) => Add($"{key}={(value ? 1 : 0)}");
        public void Time(string key, DateTime? value) { if (value is { } t) Add($"{key}={Stamp(t)}"); }
    }

    private static string Stamp(DateTime time) => new DateTime(time.Ticks / 10_000_000 * 10_000_000).ToString("s", CultureInfo.InvariantCulture);

    public static List<string> Expected(object item)
    {
        var l = new Lines();
        switch (item)
        {
            case ContactRecord c: Contact(c, l); Files(c.FilesOfOutlook, l); break;
            case ContactGroup g: Group(g, l); break;
            case TaskRecord t: Task(t, l); break;
            case AppointmentRecord a: Appointment(a, l); break;
            default: throw new ArgumentException("Unexpected item type.", nameof(item));
        }
        KeptItemValues.Expect(item, l);
        // Read, and with files: its own, the photo or a changed date.
        l.Number("0E07", l.Exists(x => x.StartsWith("file 0=", StringComparison.Ordinal) || x.StartsWith("photo=", StringComparison.Ordinal) || x.StartsWith("date utc ", StringComparison.Ordinal)) ? 17 : 1);
        l.Number("0E17", 0); l.Number("0026", 0); l.Number("3FDE", 65001);
        Again((item as ContactRecord)?.OfOutlook ?? (item as ContactGroup)?.OfOutlook ?? [], l);
        if (ItemMark.Of(item) is { } mark) l.Add($"{ItemMark.Key}={mark}");
        l.Sort(StringComparer.Ordinal);
        return l;
    }

    private static void Contact(ContactRecord c, Lines l)
    {
        l.Text("001A", "IPM.Contact"); l.Number("1080", 512);
        l.Number("0017", 1);
        string name = c.DisplayName is { } shown && shown.Trim().Length > 0 ? shown
            : string.Join(" ", new[] { c.NamePrefix, c.GivenName, c.MiddleName, c.Surname, c.NameSuffix }.Where(n => n?.Trim().Length > 0));
        l.Add("0037=" + (name.Length > 0 ? name : c.CompanyName));
        l.Text("0070", MessageObject.TopicOf(name.Length > 0 ? name : c.CompanyName));
        l.Text("3001", name);
        foreach (var (key, value) in new[]
        {
            ("3A45", c.NamePrefix), ("3A06", c.GivenName), ("3A44", c.MiddleName), ("3A11", c.Surname), ("3A05", c.NameSuffix), ("3A4F", c.Nickname), ("3A16", c.CompanyName),
            ("3A17", c.JobTitle), ("3A18", c.Department), ("3A46", c.Profession), ("3A08", c.BusinessPhone), ("3A1B", c.BusinessPhone2), ("3A09", c.HomePhone), ("3A2F", c.HomePhone2),
            ("3A1C", c.MobilePhone), ("3A1F", c.OtherPhone), ("3A21", c.PagerNumber), ("3A24", c.BusinessFax), ("3A25", c.HomeFax), ("3A23", c.OtherFax), ("3A50", c.PersonalHomePage),
            ("3A51", c.Webpage), ("A802B", c.Webpage), ("A8062", c.InstantMessaging), ("3A0C", c.Language), ("1000", c.Notes),
            ("A804F", c.Custom[0]), ("A8050", c.Custom[1]), ("A8051", c.Custom[2]), ("A8052", c.Custom[3]),
        }) l.Text(key, value);
        foreach (var (place, text) in c.Places) l.Text((place >= 0x8000 ? "A" : "") + place.ToString("X4", CultureInfo.InvariantCulture), text);
        for (int i = 0; i < c.Certificates.Count; i++) l.Add($"certificate {i}={Hash(c.Certificates[i])}|1:1 6:1{(i == 0 ? " 32:1" : "")}");
        if (c.Children.Count > 0) l.Add("3A58=" + string.Join("\0", c.Children));
        if (c.Gender is { } gender) l.Number("3A4D", gender);
        l.Time("3008", c.ModifiedUtc is { Year: >= 1601 } changed ? changed : null);

        string? listed = new[] { name, c.Nickname, c.CompanyName, c.Emails.FirstOrDefault(), c.MobilePhone, c.HomePhone, c.BusinessPhone, c.OtherPhone, c.PagerNumber, c.BusinessFax, c.HomeFax, c.OtherFax, c.InstantMessaging, c.Webpage, c.PersonalHomePage }
            .Concat(new[] { 0x3A1E, 0x3A2D, 0x3A57, 0x3A2E, 0x3A02, 0x3A1D, 0x3A4B }.Select(p => c.Places.GetValueOrDefault(p))).FirstOrDefault(v => !string.IsNullOrEmpty(v));
        l.Text("A8005", listed);
        if (listed is not null) l.Number("A8006", name.Length == 0 && listed == c.CompanyName ? 0x3A16 : -1);

        foreach (var (date, key, plain) in new[] { (c.Birthday, "3A42", "A80DE"), (c.Anniversary, "3A41", "A80DF") })
            if (date is { } d)
            {
                l.Add($"{plain}={d:yyyy-MM-dd}T00:00:00");
                l.Add($"{key}={d:yyyy-MM-dd}");   // as the clock of this computer shows it
            }

        void Address(PostalAddress? a, string text, params string[] keys)
        {
            if (a is null) return;
            string street = string.Join("\r\n", new[] { a.Extended, a.Street }.Where(s => !string.IsNullOrEmpty(s)));
            foreach (var (key, value) in keys.Zip(new[] { street, a.City, a.State, a.PostalCode, a.Country, a.PoBox })) l.Text(key, value);
            l.Text(text, string.Join("\r\n", new[] { a.PoBox, street, string.Join(" ", new[] { a.PostalCode, a.City }.Where(s => !string.IsNullOrEmpty(s))), a.State, a.Country }.Where(s => !string.IsNullOrEmpty(s))));
        }
        Address(c.HomeAddress, "A801A", "3A5D", "3A59", "3A5C", "3A5B", "3A5A", "3A5E");
        Address(c.OtherAddress, "A801C", "3A63", "3A5F", "3A62", "3A61", "3A60", "3A64");
        Address(c.BusinessAddress, "A801B", "A8045", "A8046", "A8047", "A8048", "A8049", "A804A");
        Address(c.BusinessAddress ?? c.HomeAddress ?? c.OtherAddress, "3A15", "3A29", "3A27", "3A28", "3A2A", "3A26", "3A2B");
        if (c.BusinessAddress is not null) l.Number("A8022", 2); else if (c.HomeAddress is not null) l.Number("A8022", 1); else if (c.OtherAddress is not null) l.Number("A8022", 3);

        var emails = c.Emails.Take(3).ToList();
        for (int i = 0; i < emails.Count; i++)
        {
            string block = "A80" + (8 + i == 10 ? "A" : (8 + i).ToString(CultureInfo.InvariantCulture));
            l.Text(block + "0", emails[i]); l.Text(block + "2", "SMTP"); l.Text(block + "3", emails[i]); l.Text(block + "4", emails[i]); l.Text(block + "5", $"{emails[i]}|SMTP|{emails[i]}");
        }
        if (emails.Count > 0) { l.Text("A8028", string.Join(",", Enumerable.Range(0, emails.Count))); l.Number("A8029", (1 << emails.Count) - 1); }
        Categories(c.Categories, l);
        Fields(c.UserFields, l);
        Uid(c.Uid, l);
        if (c.Photo is { Bytes.Length: > 0 } photo) { l.Flag("A8015", true); l.Add($"photo={Hash(photo.Bytes)}"); l.Text("type of photo", ContactWriter.KindOf(photo).Mime); }
    }

    private static void Files(IReadOnlyList<AttachmentSpec> files, Lines l)
    {
        for (int i = 0; i < files.Count; i++) l.Add($"file {i}={files[i].FileName}|{files[i].MimeType}|1||{Hash(files[i].Content.ReadAllBytes())}");
    }

    // The values that Outlook had before stand in place of those that the card alone would give.
    private static void Again(IReadOnlyList<MeetingValue> kept, Lines l)
    {
        foreach (MeetingValue value in kept)
        {
            string key = NameOf(value.Set, value.Id, value.Name), line = key == "3A70" ? "certificate " : key == "C8540" ? "fields=" : key + "=";
            string? fields = key == "C8540" ? l.Find(x => x.StartsWith(line, StringComparison.Ordinal))?[line.Length..] : null;
            l.RemoveAll(x => x.StartsWith(line, StringComparison.Ordinal));
            if (value.Type != 0 && !DerivedValues.NotCompared.ContainsKey(key)) l.AddRange(LinesOf(value));
            else if (key == "0037") l.Add("0037=");
            if (fields is not null) l[^1] = "fields=" + string.Join("\0", l[^1][line.Length..].Split('\0').Union(fields.Split('\0')));
        }
    }

    /// <summary>What <see cref="Stored"/> says about a value in a contact or a group, from its bytes.</summary>
    internal static List<string> LinesOf(MeetingValue v)
    {
        string key = NameOf(v.Set, v.Id, v.Name);
        byte[] data = v.Data;
        string One(string? text) => $"{key}={text}";
        switch (key)
        {
            case "0041" or "0C19" or "A8085" or "A8095" or "A80A5": return OneOff(data) is { Length: > 0 } entry ? [One(entry)] : [];
            case "3A41" or "3A42" or "C8516" or "C8517" or "T810F": return [One(DayOf(DateTime.FromFileTimeUtc(BitConverter.ToInt64(data))))];
            case "A8028": return [One(string.Join(",", System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(data).ToArray()))];
            case "C8540": return string.Join("\0", FieldNames(data)) is { Length: > 0 } names ? ["fields=" + names] : [];
            case "S:Keywords" or "3A58": return [One(string.Join("\0", PropertyContext.DeserializeMultiString(data)))];
            case "3A70": return Many(data).Select((one, i) => $"certificate {i}={Certificate(one)}").ToList();
            case "0037" when Encoding.Unicode.GetString(data) is ['\u0001', _, ..] subject: return [One(subject[2..])];
        }
        return [One(v.Type switch
        {
            PropertyTypeName.PtypString => Encoding.Unicode.GetString(data),
            PropertyTypeName.PtypTime => Stamp(DateTime.FromFileTimeUtc(BitConverter.ToInt64(data))),
            PropertyTypeName.PtypFloating64 => BitConverter.ToDouble(data).ToString(CultureInfo.InvariantCulture),
            PropertyTypeName.PtypBoolean => (data[0] & 1).ToString(CultureInfo.InvariantCulture),
            PropertyTypeName.PtypInteger16 => BitConverter.ToInt16(data).ToString(CultureInfo.InvariantCulture),
            PropertyTypeName.PtypInteger32 or PropertyTypeName.PtypFloating32 or PropertyTypeName.PtypErrorCode => BitConverter.ToInt32(data).ToString(CultureInfo.InvariantCulture),
            _ => Convert.ToHexString(data),
        })];
    }

    private static void Group(ContactGroup g, Lines l)
    {
        l.Text("001A", "IPM.DistList"); l.Number("1080", 514);
        l.Number("0017", 1);
        l.Add("0037=" + g.Name); l.Add("0070=" + MessageObject.TopicOf(g.Name));
        foreach (string key in new[] { "3001", "A8005", "A8053" }) l.Add($"{key}={g.Name}");
        l.Number("A8006", -1);
        l.Text("1000", g.Description);
        var shown = g.Members.Where(m => !ContactWriter.IsNameless(m)).ToList();
        for (int i = 0; i < shown.Count; i++) 
            if (shown[i].Inner is { } inner) { l.Add($"member {i}={ContactWriter.GroupName(inner)}|{ContactWriter.GroupType}|{ContactWriter.GroupAddress}"); l.Add($"member {i} is {(ContactWriter.IsUid(inner.Uid ?? "") ? inner.Uid : "")}"); }
            else l.Add($"member {i}={ContactWriter.MemberName(shown[i])}|SMTP|{shown[i].Emails.FirstOrDefault()}");
        if (shown.Count > 0) l.Add("members agree=1");
        var fields = g.Members.Where(ContactWriter.IsNameless).Select(m => new UserField("Member without address", "")).ToList();
        if (!string.IsNullOrEmpty(g.Nickname)) fields.Insert(0, new("Nickname", g.Nickname));
        Fields(UserFieldWriter.Join([.. fields, .. g.UserFields]), l);
        Uid(g.Uid, l);
    }

    // Kept for the way back. One that is no name at all is left out.
    private static void Uid(string? uid, Lines l) { if (uid?.Trim().Length > 0 && uid.Length < 256 && uid.All(ch => ch >= ' ' && ch is not (>= '\x7F' and < '\xA0') && !char.IsSurrogate(ch))) l.Text("S:ContinuMailUid", uid); }

    private static void Task(TaskRecord t, Lines l)
    {
        l.Text("001A", "IPM.Task"); l.Number("1080", t.Recurrence is null ? 0x500 : 0x501);
        l.Text("0037", t.Subject); l.Text("0070", MessageObject.TopicOf(t.Subject));
        Body(t.Body, t.BodyHtml, l);
        l.Number("0017", t.Importance); l.Number("0036", t.Sensitivity); l.Flag("C8506", t.Sensitivity == 2);
        bool done = t.Status == TaskStatusKind.Complete || t.PercentComplete >= 100;
        l.Number("T8101", done ? 2 : (int)t.Status);
        l.Add("T8102=" + (done ? 1 : Math.Max(0, t.PercentComplete) / 100.0).ToString(CultureInfo.InvariantCulture));
        l.Flag("T811C", done);
        l.Number("T8129", 0); l.Number("C8518", 0);
        foreach (var (day, plain, local) in new[] { (t.StartDate, "T8104", "C8516"), (t.DueDate, "T8105", "C8517") })
            if (day is { } d) { l.Add($"{plain}={d:yyyy-MM-dd}T00:00:00"); l.Add($"{local}={d:yyyy-MM-dd}"); }
        if (t.CompletedDate is { } finished) l.Add($"T810F={finished:yyyy-MM-dd}");
        l.Flag("C8503", t.ReminderSet && t.ReminderTime is not null);
        if (t.ReminderTime is { } reminder) { l.Time("C8502", reminder.UtcDateTime); l.Time("C8560", (t.ReminderSnoozedTo ?? reminder).UtcDateTime); l.Number("C8501", 0); }
        l.Time("3007", t.CreatedUtc is { Year: >= 1601 } made ? made : null);
        l.Time("3008", t.ModifiedUtc is { Year: >= 1601 } changed ? changed : null);
        Categories(t.Categories, l);
        Fields(t.UserFields, l);
        if (t.Recurrence is { } r) { l.Flag("T8126", true); l.Flag("T8109", false); Repeat(r, l); }
        Files(t.Attachments, l);
    }

    private static void Appointment(AppointmentRecord a, Lines l)
    {
        l.Text("001A", "IPM.Appointment");
        l.Number("1080", 0x400 + (a.Attendees.Count > 0 ? 2 : 0) + (a.Recurrence is null ? 0 : 1));   // MS-OXOCAL 2.2.1.49
        l.Add("0037=" + a.Subject); l.Add("0070=" + MessageObject.TopicOf(a.Subject)); l.Number("P8241", 0);
        Body(a.Body, a.BodyHtml, l);
        l.Number("0017", a.Importance is >= 0 and <= 2 ? a.Importance : 1);
        int privacy = a.Sensitivity is >= 1 and <= 3 ? a.Sensitivity : 0;
        l.Number("0036", privacy); l.Flag("C8506", privacy == 2);
        l.Text("P8208", a.Location);
        l.Number("C8510", 369);
        l.Number("P8205", a.BusyStatus is >= 0 and <= 4 ? a.BusyStatus : 2);
        l.Flag("P8215", a.IsAllDay);
        int minutes = Math.Max(0, (int)Math.Round((a.EndUtc - a.StartUtc).TotalMinutes));
        DateTime until = a.Recurrence is not null ? a.StartUtc.AddMinutes(minutes) : a.EndUtc > a.StartUtc ? a.EndUtc : a.StartUtc;
        l.Time("P820D", a.StartUtc); l.Time("P820E", until); if (a.Recurrence is not null) l.Number("P8213", Length(a, minutes));
        l.Time("C8516", a.StartUtc); l.Time("C8517", until);
        if (a.Attendees.Count > 0 || a.IsCancelled) l.Number("P8217", (a.Attendees.Count > 0 ? a.Answer is null ? 1 : 3 : 0) | (a.IsCancelled ? 4 : 0));
        if (a.Attendees.Count > 0 && a.WasSent) l.Flag("P8229", true);
        if (a.Attendees.Count > 0 && a.Answer == AttendeeResponse.None) l.Number("P8207", 9);
        if (a.Sequence > 0) l.Number("P8201", a.Sequence);
        if (a.NoCounterProposal) l.Flag("P825A", true);
        l.Flag("C8503", a.ReminderSet && !a.ReminderDone);
        if (a.ReminderSet) l.Number("C8501", a.ReminderMinutesBefore);
        if (a.ReminderSet || a.ReminderSignalUtc is not null) { l.Time("C8502", a.StartUtc); l.Time("C8560", a.ReminderSignalUtc ?? a.StartUtc.AddMinutes(-a.ReminderMinutesBefore)); }
        l.Time("3007", a.CreatedUtc is { Year: >= 1601 } made ? made : null);
        l.Time("3008", a.ModifiedUtc is { Year: >= 1601 } changed ? changed : null);
        foreach (string key in new[] { "0039", "0E06" }) l.Time(key, a.SentUtc);
        if (a.GlobalObjectId is { } id)
        {
            l.Text("M0003", Convert.ToHexString(id));
            l.Text("M0023", Convert.ToHexString(id.Select((b, i) => i is >= 16 and < 20 ? (byte)0 : b).ToArray()));
        }
        Categories(a.Categories, l);
        Fields(a.UserFields, l);
        Files(a.Attachments, l);

        if (a.Attendees.Count > 0 || a.IsMeetingDate)
        {
            if (a.Organizer is { } o)
            {
                if (a.Attendees.Count > 0) l.Number("P8218", (long)(a.Answer ?? AttendeeResponse.Organized));
                Organizer(o, l);
            }
            People(a.Organizer, a.Attendees, l);
        }

        var (from, to) = AppointmentWriter.ZonesOf(a);
        if (from is not null)
        {
            l.Number("offset at start", (long)from.GetUtcOffset(a.StartUtc).TotalMinutes);
            l.Number("offset at end", (long)(to ?? from).GetUtcOffset(a.EndUtc).TotalMinutes);
            l.Text("P8234", from.DisplayName);
            // Outlook finds the rules of other years by this name.
            string named = Calendar.ZoneNames.OfWindows(from);
            l.Text("zone at start", named); l.Text("zone at end", Calendar.ZoneNames.OfWindows(to ?? from)); if (a.Recurrence is not null) l.Text("zone of repeats", named);
        }
        l.Flag("P8223", a.Recurrence is not null);
        if (a.Recurrence is not { } r) { l.Time("P8235", a.StartUtc); l.Time("P8236", until); return; }
        Repeat(r, l);
        TimeZoneInfo zone = from!;
        l.Number("clock start", a.IsAllDay ? 0 : (long)TimeZoneInfo.ConvertTimeFromUtc(a.StartUtc, zone).TimeOfDay.TotalMinutes);
        l.Number("clock length", Length(a, minutes));
        TimeZoneInfo real = AppointmentWriter.ResolveWindowsZone(a) ?? TimeZoneInfo.Utc;
        l.Add("offsets of repeats=" + Offsets(a.StartUtc, t => (long)real.GetUtcOffset(Regular(real, a.StartUtc) ? t : a.StartUtc).TotalMinutes));
        l.Number("offset of old repeats", (long)zone.GetUtcOffset(a.StartUtc).TotalMinutes);
        DateTime last = r.EndKind != RecurrenceEndKind.NoEnd && r.LastDay is { } end1 ? DateTime.SpecifyKind(end1.Date, DateTimeKind.Unspecified) : new DateTime(4500, 8, 31, 23, 59, 0);
        l.Time("P8235", Calendar.CalendarEventMapper.LocalToUtc(TimeZoneInfo.ConvertTimeFromUtc(a.StartUtc, zone).Date, TimeZoneInfo.Local));   // of this computer: MS-OXOCAL 2.2.1.14
        l.Time("P8236", Calendar.CalendarEventMapper.LocalToUtc(last, TimeZoneInfo.Local));
        var days = new HashSet<DateTime>();
        foreach (AppointmentException e in a.Exceptions)
        {
            DateTime original = OnTheClock(e.OriginalInstance.OriginalStartUtc, a.IsAllDay);
            if (!days.Add(original.Date)) continue;
            DateTime start = e.NewStartUtc ?? e.OriginalInstance.OriginalStartUtc, end = e.NewEndUtc ?? start.AddMinutes(minutes);
            var (hereStart, hereEnd) = (start, end); (start, end) = AppointmentWriter.TimesInSeries(a, e, start, end, real);
            string key = $"date {original:yyyy-MM-dd HH:mm}";
            l.Add($"{key} moved={Stamp(OnTheClock(start, e.IsAllDay ?? a.IsAllDay))}|{Stamp(OnTheClock(end, e.IsAllDay ?? a.IsAllDay))}");
            l.Text($"{key} subject", e.Subject); l.Text($"{key} location", e.Location);
            if (e.BusyStatus is { } busy) l.Number($"{key} busy", busy);
            if (e.ReminderMinutesBefore is { } before) l.Number($"{key} minutes", before);
            if (e.ReminderSet is { } set) l.Flag($"{key} reminder", set);
            if (e.IsAllDay is { } allDay) l.Flag($"{key} all day", allDay);
            if (e.HasFiles is { } has) l.Flag($"{key} files", has);
            int? state = AppointmentWriter.StateOf(a, e);
            if (state is { } own && own != ((a.Attendees.Count > 0 ? a.Answer is null ? 1 : 3 : 0) | (a.IsCancelled ? 4 : 0))) l.Number($"{key} state", own);
            key = $"date utc {Stamp(e.OriginalInstance.OriginalStartUtc)}";
            l.Add($"{key} item={Stamp(start)}|{Stamp(end)}|{e.Subject ?? a.Subject}|{e.Location}|{e.BusyStatus ?? (a.BusyStatus is >= 0 and <= 4 ? a.BusyStatus : 2)}|{e.Importance}|{e.Sequence}");
            if (e.Attendees is { } people) People(e.Organizer ?? a.Organizer, people, l, $"{key} ", a.Attendees);
            Files(e.Attachments, l, $"{key} ");
            if (state is not null) l.Add($"{key} answer={state}|{(int?)AppointmentWriter.AnswerOn(a, e)}|{((e.Answer ?? a.Answer) is { } answer ? answer == AttendeeResponse.None ? 9 : 0 : null)}");
            if (e.Organizer is { } o) Organizer(o, l, $"{key} ");
            foreach (string time in new[] { "0039", "0E06" }) l.Time($"{key} {time}", e.SentUtc);
            if (e.WasSent) l.Flag($"{key} P8229", true);
            if (e.NoCounterProposal is { } no) l.Flag($"{key} P825A", no);
            l.Add($"{key} in the calendar={Stamp(hereStart)}|{Stamp(hereEnd)}");
            l.Number($"{key} offset", (long)real.GetUtcOffset(start).TotalMinutes);
            l.Add($"{key} own={e.ReminderMinutesBefore}|{e.ReminderSet}|{e.IsAllDay}|{Stamp(OnTheClock(start, false))}|{Stamp(OnTheClock(end, false))}|{Calendar.ZoneNames.OfWindows(real)}");
            if (e.Body is not null) l.Add($"{key} text={(e.Body.Length > 0 || e.BodyHtml is null ? e.Body : PstWriter.HtmlToPlainText(e.BodyHtml))}|{e.BodyHtml}");
            KeptItemValues.Expect(e, l, $"{key} ");
        }
        if (a.Exceptions.Any(e => e.Attendees is not null)) l.Flag("P822B", true);
        foreach (DateTime day in days.Union(a.DeletedOccurrences.Select(d => d.OriginalStartLocal.Date))) l.Add($"left out {day:yyyy-MM-dd}=1");
        DateTime OnTheClock(DateTime utc, bool wholeDay) => TimeZoneInfo.ConvertTimeFromUtc(utc, real)     // Outlook takes the rule of the year of the date
            is var clock && wholeDay ? clock.Date : clock;
    }

    // Whole days that repeat are counted in days, not in the hours of the first one.
    private static int Length(AppointmentRecord a, int minutes) => a.ClockLength is { } clock ? (int)Math.Round(clock.TotalMinutes) : a.IsAllDay ? (minutes + 720) / 1440 * 1440 : minutes;

    private static void Body(string? text, string? html, Lines l)
    {
        l.Text("1000", string.IsNullOrEmpty(text) && !string.IsNullOrEmpty(html) ? PstWriter.HtmlToPlainText(html) : text);
        if (!string.IsNullOrEmpty(html)) { l.Text("1013", Convert.ToHexString(Encoding.UTF8.GetBytes(html))); l.Number("1016", 3); }
    }

    private static void Categories(IReadOnlyList<string> names, Lines l) { if (names.Count > 0) l.Add("S:Keywords=" + string.Join("\0", names)); }

    private static void Fields(IReadOnlyList<UserField> fields, Lines l)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = fields.Select(f => UserFieldWriter.NameOf(f.Name, used)).ToList();
        for (int i = 0; i < names.Count; i++) l.Add($"S:{names[i]}={fields[i].Value}");
        if (names.Count > 0) l.Add("fields=" + string.Join("\0", names));
    }

    private static void Organizer(AppointmentAttendee o, Lines l, string date = "")
    {
        foreach (string key in new[] { "0042", "0C1A" }) l.Text(date + key, o.DisplayName);
        if (string.IsNullOrEmpty(o.Email)) return;
        foreach (string key in new[] { "0064", "0C1E" }) l.Text(date + key, "SMTP");
        foreach (string key in new[] { "0065", "0C1F" }) l.Text(date + key, o.Email);
        foreach (string key in new[] { "0041", "0C19" }) l.Text(date + key, $"{o.DisplayName}|SMTP|{o.Email}");
    }

    private static void People(AppointmentAttendee? organizer, IReadOnlyList<AppointmentAttendee> people, Lines l, string date = "", IReadOnlyList<AppointmentAttendee>? series = null)
    {
        foreach (var (key, group) in new[] { ("0E04", AttendeeKind.Required), ("0E03", AttendeeKind.Optional), ("0E02", AttendeeKind.Resource) })
            l.Text(date + key, string.Join("; ", people.Where(p => p.Kind == group).Select(p => p.DisplayName).Prepend(key == "0E04" && organizer is { Email.Length: > 0 } ? organizer.DisplayName : "").Where(n => n.Length > 0)));
        if (organizer is { Email.Length: > 0 }) l.Add($"{date}person 0={organizer.DisplayName}|{organizer.Email}|1|0|organizer");
        int first = organizer is { Email.Length: > 0 } ? 1 : 0;
        List<AppointmentAttendee> gone = AppointmentWriter.NotOn(people, series).ToList();
        for (int i = 0; i < people.Count + gone.Count; i++)
        {
            AppointmentAttendee p = i < people.Count ? people[i] : gone[i - people.Count];
            string own = i >= people.Count ? "not on this date" : series?.FirstOrDefault(o => AppointmentWriter.IsSame(o, p)) is { } before && Said(before) != Said(p) ? "own answer" : "";
            l.Add($"{date}person {first + i}={p.DisplayName}|{p.Email}|{(p.Kind == AttendeeKind.Optional ? 2 : p.Kind == AttendeeKind.Resource ? 3 : 1)}|{Said(p)}|{own}");
        }
        static int Said(AppointmentAttendee p) => p.Response is AttendeeResponse.Tentative or AttendeeResponse.Accepted or AttendeeResponse.Declined ? (int)p.Response : p.Response == AttendeeResponse.Organized ? 1 : 0;
    }

    private static void Files(IReadOnlyList<CalendarAttachment> files, Lines l, string date = "")
    {
        int i = 0;
        foreach (CalendarAttachment f in files)
        {
            byte[]? content = f.Kind == CalendarAttachmentKind.InlineBytes ? f.InlineData : f.Kind == CalendarAttachmentKind.LocalFileByValue && f.LocalPath is { } path ? System.IO.File.ReadAllBytes(path) : null;
            if (f.NameMadeUp && (content is not null || f.PreservedReference is not null)) l.Add($"{date}name of file {i}=ours");
            if (content is not null && f.Picture is { } picture) l.Add($"{date}link of file {i}={picture}");
            if (content is not null) l.Add($"{date}file {i++}={f.FileName}|{f.MimeType}|1||{Hash(content)}");
            else if (f.PreservedReference is { } link) l.Add($"{date}file {i++}={f.FileName}|{f.MimeType}|{(link.StartsWith("https:", StringComparison.OrdinalIgnoreCase) ? 7 : 1)}|{link}|");
        }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static void Repeat(RecurrenceSpec r, Lines l)
    {
        bool nth = r.Frequency is RecurrenceFrequency.MonthlyNth or RecurrenceFrequency.YearlyNth, yearly = r.Frequency is RecurrenceFrequency.Yearly or RecurrenceFrequency.YearlyNth;
        string kind = yearly ? "year" : r.Frequency is RecurrenceFrequency.Monthly or RecurrenceFrequency.MonthlyNth ? "month" : r.Frequency == RecurrenceFrequency.Weekly ? "week" : "day";
        int days = r.DaysOfWeek.Aggregate(0, (m, d) => m | 1 << (int)d);
        string which = r.Frequency switch
        {
            RecurrenceFrequency.Daily => "",
            RecurrenceFrequency.Weekly => $"days {(days == 0 ? 1 << (int)r.FirstStartLocal.DayOfWeek : days)} week from {(int)r.WeekStart}",
            _ when nth => $"days {(days == 0 ? 2 : days)} number {(r.NthOccurrence is null ? 1 : r.NthOccurrence == -1 ? 5 : Math.Clamp(r.NthOccurrence.Value, 1, 4))}",
            _ => $"day {r.DayOfMonth ?? r.FirstStartLocal.Day}",
        };
        l.Add($"repeat={kind} every {Math.Max(1, r.Interval) * (yearly ? 12 : 1)} {which}".TrimEnd());
        bool ends = r.EndKind != RecurrenceEndKind.NoEnd && r.LastDay is not null;
        l.Add("repeat ends=" + (!ends ? "never" : r.EndKind == RecurrenceEndKind.Count ? $"after {r.Count} on {r.LastDay:yyyy-MM-dd}" : $"on {r.LastDay:yyyy-MM-dd} with {r.DateCount()}"));
        l.Add($"repeat starts={r.FirstStartLocal:yyyy-MM-dd}");
        foreach (DateTime day in r.LeftOut.Concat(r.Moved.Select(m => m.From)).Select(d => d.Date).Distinct().Order()) l.Add($"left out {day:yyyy-MM-dd}=1");
        foreach (DateTime day in r.Moved.Select(m => m.To).Distinct().Order()) l.Add($"moved to {day:yyyy-MM-dd HH:mm}=1");
    }
}
