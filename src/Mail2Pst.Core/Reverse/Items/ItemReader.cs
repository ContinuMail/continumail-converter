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
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Writing;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>What all items of one calendar file share.</summary>
/// <param name="Now">Which reminders are still to come, and how far a series without an end is looked at.</param>
/// <param name="User">The addresses of the user, if they are known.</param>
internal sealed record ItemContext(PSTFile File, PSTFolder Folder, ItemNames Names, ItemZones Zones, Lazy<DirectoryAddresses> Directory, IReadOnlySet<string> User, DateTime Now, CancellationToken Token);

/// <summary>What events and tasks have in common: texts, files, reminders and the fields of the import.</summary>
internal abstract partial class ItemReader(ItemContext context)
{
    protected ItemContext Context { get; } = context;

    /// <summary>
    /// What the item shows now, for the sums of its mark. Outlook 16 leaves out the status of an item (0E17) when it copies one. The import
    /// always writes 0, which says the same, and the sums in every PST of 0.4.0 and later have it.
    /// </summary>
    private static List<string> LinesOf(ItemValues v)
    {
        List<string> lines = NullCharacters.AsStored(v.Item.PC, () => ItemReadback.Stored(v.Item, v.Names.Short, null, _ => null));
        if (!lines.Exists(l => l.StartsWith("0E17=", StringComparison.Ordinal))) lines.Add("0E17=0");
        return lines;
    }

    /// <summary>The mark of the import, and whether the item is still as the import wrote it.</summary>
    internal static (ItemMark? Mark, bool Same) MarkOf(ItemValues v)
    {
        if (ItemMark.Read(v.Text(ItemMark.Key, see: true)) is not { } mark) return (null, false);
        try { return (mark, mark.Sum is not null && ItemMark.SumOf(LinesOf(v)) == mark.Sum); }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return (mark, false); }
    }

    /// <summary>What happened in Outlook to a repeated task that the import made for one clock time of a reminder, when it is no longer as it was.</summary>
    internal enum Tick
    {
        /// <summary>Something that a user sees was changed, or it is no such task.</summary>
        None,
        /// <summary>Dates were ticked off, so it is on a later one. Nothing else differs.</summary>
        Later,
        /// <summary>It is finished and all else is the same: the copy that Outlook keeps of a date that was ticked off, or the task after its last date.</summary>
        Done,
    }

    internal static Tick TickOf(ItemValues v, ItemMark mark)
    {
        if (mark.Days is null || mark.Rest is null || mark.Bulk is null) return Tick.None;
        try
        {
            List<string> lines = LinesOf(v);
            bool done = v.Number("T8101", see: true) == 2 && v.Flag("T811C", see: true) == true;
            if (!mark.HasFieldsOf(lines)) return Tick.None;
            // A new title changes neither a day nor the pattern: the times of the mark still fit.
            foreach (List<string>? its in new[] { lines, ItemMark.WithFirstTitle(lines) })
                if (its is not null && (done ? ItemMark.BulkOf(its) == mark.Bulk : ItemMark.RestOf(its) == mark.Rest)) return done ? Tick.Done : Tick.Later;
            return Tick.None;
        }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return Tick.None; }
    }

    /// <summary>A task that the import made for one clock time, as it is now: its mark, the sum of its values without the pattern, and the days of its pattern.</summary>
    internal sealed record Made(ItemMark Mark, string Plain, HashSet<DateTime>? Days, HashSet<DateTime>? Moved);

    internal static Made Of(ItemMark mark, string plain, (HashSet<DateTime> Plain, HashSet<DateTime> Moved)? days) => new(mark, plain, days is var (a, b) ? [.. a, .. b] : null, days?.Moved);

    /// <summary>The tasks among these that the import made for one clock time and that have only been ticked since.</summary>
    internal static List<Made> MadeOf(IEnumerable<ItemValues> tasks)
    {
        var all = new List<Made>();
        foreach (ItemValues task in tasks)
            try
            {
                if (MarkOf(task).Mark is not { Days: not null, Date: null } mark) continue;
                List<string> lines = LinesOf(task);
                if (ItemMark.BulkOf(lines) != mark.Bulk && (ItemMark.WithFirstTitle(lines) is not { } first || ItemMark.BulkOf(first) != mark.Bulk) || !mark.HasFieldsOf(lines)) continue;
                all.Add(Of(mark, ItemMark.BulkOf(lines, pattern: false), task.Bytes("T8116", see: true) is { } stored ? MeetingSeries.TaskDays(stored, task.Time("T8104", see: true) ?? task.Time("T8105", see: true)) : null));
            }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { }
        return all;
    }

    /// <summary>
    /// The mark of the task that this finished item is a date of. Outlook 16 keeps a copy of each date of a repeated task that is ticked off, and the copy has
    /// no mark of the import. It belongs to the one task with the same values apart from the date and the state.
    /// The copy has the pattern of its task, or none at all when the pattern is large: then its day must be one of the pattern.
    /// </summary>
    /// <param name="fits">All tasks that fit. When there is more than one, it is given to none: no guess.</param>
    internal static Made? OwnerOf(ItemValues v, List<Made> tasks, out List<Made> fits)
    {
        fits = [];
        if (tasks.Count == 0 || v.Number("T8101", see: true) != 2 || v.Flag("T811C", see: true) != true || v.Flag("T8109", see: true) != true || v.Flag("T8126", see: true) != true) return null;
        try
        {
            List<string> lines = LinesOf(v);
            bool whole = v.Has("T8116");
            string bulk = ItemMark.BulkOf(lines, whole);
            // With a new title it is a date of the task that has that title now, and is as the import made it but for the title.
            string? first = whole && ItemMark.WithFirstTitle(lines) is { } old ? ItemMark.BulkOf(old) : null, plain = first is null ? null : ItemMark.BulkOf(lines, pattern: false);
            DateTime? day = (v.Time("T8104", see: true) ?? v.Time("T8105", see: true))?.Date;
            List<Made> its = tasks.FindAll(t => t.Mark.HasFieldsOf(lines) && (whole ? t.Mark.Bulk == bulk || t.Mark.Bulk == first && t.Plain == plain : t.Plain == bulk && day is { } d && t.Days?.Contains(DateTime.SpecifyKind(d, DateTimeKind.Unspecified)) == true));
            fits = its;
            return its.Count == 1 ? its[0] : null;
        }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return null; }
    }

    /// <summary>A mark with the time of the day that all these tasks have, or null when they do not agree. Such a time is certain, also when nothing says of which task a finished date is.</summary>
    internal static ItemMark? HourOf(List<Made> tasks)
    {
        static (string?, string?, string?, string?, string?) Of(ItemMark m) => (m.Zone, m.EndZone, m.Here, Clock(m.At ?? m.Start, m.Zone), Clock(m.AtDue ?? m.Due, m.EndZone));
        static string? Clock(string? said, string? zone) => said is not { Length: > 8 } ? null
            : FollowUpCalendar.TimeOf(said) is { } utc ? TaskItemReader.ZoneNamed(zone, utc)?.Clock(utc).ToString("HHmmss", CultureInfo.InvariantCulture) ?? said : said[9..];
        return tasks.Count > 0 && tasks.TrueForAll(t => Of(t.Mark) == Of(tasks[0].Mark)) ? tasks[0].Mark : null;
    }

    /// <summary>The moment, or the day, that a time of the mark names.</summary>
    internal static DateTime? TimeOfMark(ExportedItem to, string said) => FollowUpCalendar.TimeOf(said) is { } utc ? utc
        : DateTime.TryParseExact(said, said.Length == 8 ? "yyyyMMdd" : "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime clock) ? said.Length == 8 || to.Clock.Zone is null ? clock : to.Clock.Zone.Utc(clock) : null;

    /// <summary>A line of the source that says the same as Outlook does now, or the usual one.</summary>
    protected static void Say(ExportedItem to, string key, string? usual, Func<string, bool> fits)
    {
        string? said = to.Mark?.Said.FirstOrDefault(l => l.StartsWith(key + ":", StringComparison.Ordinal));
        if (said is not null && fits(said[(key.Length + 1)..]) && CalendarText.IsSound(said) && !said.Contains('\n')) to.Lines.Add(said);
        else if (usual is not null) to.Lines.Add($"{key}:{usual}");
    }

    protected static void Texts(ExportedItem to, ItemValues v, KeptFields kept, string? title, string? place)
    {
        title = Long("Title", title);
        place = Long("Location", place);
        // Outlook shows an item without a title as one with an empty title.
        if (title is not null) to.Lines.Add("SUMMARY" + Parameters(to, kept, "SUMMARY") + ":" + CalendarText.Text(title, to.Losses));
        if (!string.IsNullOrEmpty(place)) to.Lines.Add("LOCATION" + Parameters(to, kept, "LOCATION") + ":" + CalendarText.Text(place, to.Losses));

        // Outlook cuts off what is longer than 255 letters when somebody changes the item.
        string? Long(string name, string? now)
        {
            if (kept.See(name) is not [var field, ..] || now is null || !(field.Value == now || now.Length >= 255 && field.Value.StartsWith(now, StringComparison.Ordinal))) return now;
            kept.Take(field);
            return field.Value;
        }
    }

    /// <summary>Parameters that the source had on a line, such as a language. They count for the text that they were written for.</summary>
    protected static string Parameters(ExportedItem to, KeptFields kept, string key)
    {
        if (!to.Same) return "";
        var text = new StringBuilder();
        foreach (KeptFields.Field field in kept.Left.ToList())
            if (field.Name.LastIndexOf(' ') is > 0 and var at && field.Name[(at + 1)..] is var name && name.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '-') &&
                (KeptFields.KeyOf(field.Name[..at], to.Mark) ?? CalendarExtras.KeyOf(field.Name[..at])) == key && CalendarText.IsSound(field.Value))
            {
                text.Append(';').Append(name).Append('=').Append(field.Value.Length > 0 && field.Value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '/') ? field.Value : CalendarText.Parameter(field.Value));
                kept.Take(field);
            }
        return text.ToString();
    }

    // Distances, lines and shades of the RTF. Everything else that the HTML does not have can be a part of the text.
    private static readonly HashSet<string> OnlyLooks = ["brdr", "cfpat", "clcfpat", "clshdng", "ql", "shading", "sl", "trbrdr", "tx"];

    /// <summary>The text of the item. Thunderbird keeps formatted text beside the plain one.</summary>
    protected void Body(ExportedItem to, ItemValues v, KeptFields kept)
    {
        string? plain = v.Text("1000"), web = null;
        int? native = v.Number("1016");
        if (v.Html() is { } html)
        {
            if (html.Unicode) web = Encoding.UTF8.GetString(html.Data);
            else if (TextDecoder.DecodeStored(html.Data, v.Number("3FDE"), v.Number("3FFD")) is { } decoded) { web = decoded.Text; if (decoded.Guessed) to.Losses.Count("calendar-text-uncertain"); }
            else { v.Miss("1013"); to.Losses.Count("calendar-text-omitted"); }
        }
        RtfBody? rtf = null;
        if (v.Bytes("1009", see: true) is { Length: > 0 } data)
        {
            bool damaged = false;
            rtf = RtfBodyConverter.Convert(data, _ => damaged = true, Context.Token);
            if (rtf is null || damaged) to.Losses.Count("calendar-text-omitted");
        }
        StoredText.Body body = StoredText.Choose(plain, web, rtf, native);
        if (body.Differ) to.Losses.Count("calendar-text-other");
        // The HTML that was made of the RTF looks nearly like it, and pictures are not in it. That it has all the words is only certain when Outlook's own plain text has the same ones.
        if (body.Rtf is { Encapsulated: false } made && (made.Formatted || made.Lost.Count > 0 || made.Pictures.Count > 0)) to.Losses.Count(made.Lost.All(OnlyLooks.Contains) && !string.IsNullOrWhiteSpace(plain) && StoredText.SameText(plain, made) ? "calendar-text-converted" : "calendar-text-uncompared");
        string? page = body.Web ? web : body.Html;
        if (string.IsNullOrEmpty(body.Plain) && string.IsNullOrEmpty(page)) return;
        string text = body.Plain is { Length: > 0 } ? body.Plain : PstWriter.HtmlToPlainText(page!);
        to.Note = text;
        string look = "";
        if (!string.IsNullOrEmpty(page))
        {
            if (!CalendarText.IsSound(page)) to.Losses.Count("calendar-characters-omitted");
            look = ";ALTREP=\"data:text/html," + Uri.EscapeDataString(page) + "\"";
            to.Places = PictureLink.In(page);
        }
        if (body.Html is not null) foreach (RtfPicture picture in body.Rtf?.Pictures ?? []) Attach(to, InRtf(picture), $"ATTACH;FMTTYPE={picture.ContentType};ENCODING=BASE64;VALUE=BINARY:", () => new MemoryStream(picture.Data, writable: false));
        to.Lines.Add("DESCRIPTION" + look + Parameters(to, kept, "DESCRIPTION") + ":" + CalendarText.Text(text, to.Losses));
    }

    /// <summary>A picture that the RTF itself holds is a file beside a page.</summary>
    internal static PictureLink InRtf(RtfPicture picture) => new(picture.ContentId, null, 5);

    private static void Attach(ExportedItem to, PictureLink? link, string head, Func<Stream> data)
    {
        if (link is not null) head = $"{head[..^1]};{PictureLink.Parameter}={link}:";
        to.Lines.Add(new(head, data));
        to.Files.Add(link);
    }

    /// <summary>What the report says about pictures in the text and about files.</summary>
    protected static void Pictures(ExportedItem to)
    {
        List<PictureLink> links = to.Files.OfType<PictureLink>().ToList();
        if (to.Places.Any(p => links.Exists(l => l.Fits(p)))) to.Losses.Count("calendar-picture-hidden");
        if (to.Places.Any(p => PictureLink.IsCid(p) && !links.Exists(l => l.Fits(p)))) to.Losses.Count("calendar-picture-omitted");
        if (to.Files.Exists(f => f is null || !to.Places.Any(f.Fits))) to.Losses.Count("calendar-attachment-inside");
    }

    protected static void Categories(ExportedItem to, ItemValues v, KeptFields kept)
    {
        List<string> names = v.Texts("S:Keywords").Where(n => n.Length > 0).ToList();
        IReadOnlyList<KeptFields.Field> fields = kept.See("Category");
        names = TagIdentity.Exact(names, fields.Select(f => f.Value).ToList());
        kept.Take(fields);
        if (names.Count > 0) to.Lines.Add("CATEGORIES:" + string.Join(',', names.Select(n => CalendarText.Text(n, to.Losses))));
    }

    protected static void Priority(ExportedItem to, ItemValues v, KeptFields kept)
    {
        int importance = v.Number("0017") ?? 1;
        if (importance is < 0 or > 2) { v.Miss("0017"); return; }
        if (kept.See("Priority") is [var field, ..] && (!int.TryParse(field.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int number) ? to.Same : CalendarExtras.Importance(number, []) == importance) && !field.Value.Contains('\n') && CalendarText.IsSound(field.Value))
        {
            kept.Take(field);
            to.Lines.Add("PRIORITY:" + field.Value.Trim());
            return;
        }
        bool other = to.Mark?.Said.Contains($"{MicrosoftLines.Importance}:{importance}") == true;     // it is in a line of its own
        Say(to, "PRIORITY", other ? null : importance switch { 2 => "1", 0 => "9", _ => null }, said => CalendarExtras.Number(said) is { } n && CalendarExtras.Importance(n, []) == importance);
    }

    protected static void Class(ExportedItem to, ItemValues v, KeptFields kept)
    {
        int level = v.Number("0036") ?? 0;
        if (level == 0 && v.Flag("C8506", see: true) == true) level = 2;
        bool personal = level == 1 && to.Mark?.Said.Any(l => l.StartsWith("CLASS:", StringComparison.Ordinal) && CalendarExtras.Sensitivity(l[6..], []) == 1) == true;
        if (level is < 0 or > 3 || level == 1 && !personal) v.Miss("0036");      // "personal" is not a class of iCalendar
        if (level == 2 && kept.See("Class") is [var field, ..] && !field.Value.Contains('\n') && CalendarText.IsSound(field.Value)) { kept.Take(field); to.Lines.Add("CLASS:" + field.Value.Trim()); return; }
        Say(to, "CLASS", level switch { 2 => "PRIVATE", 3 => "CONFIDENTIAL", _ => null }, said => CalendarExtras.Sensitivity(said, []) == level);
    }

    /// <summary>Values of Thunderbird that Outlook had no field for. Each goes back under its own key.</summary>
    protected static void Others(ExportedItem to, KeptFields kept)
    {
        List<KeptFields.Field> left = kept.Left.ToList();
        foreach (KeptFields.Field field in left)
        {
            if (field.Name == "Related to" && IcalLine.Parse(field.Value) is { Name: "RELATED-TO" } && IsLine(field.Value)) { kept.Take(field); to.Lines.Add(field.Value); continue; }
            if (KeptFields.KeyOf(field.Name, to.Mark) is not { } key || !IsKey(key) || !CalendarText.IsSound(field.Value)) continue;
            string parameters = Parameters(to, kept, key);
            bool text = key is "COMMENT" or "CONTACT" || parameters.Contains(";VALUE=TEXT", StringComparison.OrdinalIgnoreCase);
            string value = text ? CalendarText.Text(field.Value, to.Losses) : key == "RESOURCES" ? string.Join(',', field.Value.Split(',').Select(p => CalendarText.Text(p, to.Losses))) : field.Value;
            if (value.AsSpan().IndexOfAny('\r', '\n') >= 0) continue;
            kept.Take(field);
            to.Lines.Add(key + parameters + ":" + value);
        }
        static bool IsKey(string key) => key.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c is '-' or '_');
    }

    protected static bool IsLine(string text) => text.AsSpan().IndexOfAny('\r', '\n') < 0 && CalendarText.IsSound(text);

    protected static void Stamps(ExportedItem to, ItemValues v, KeptFields kept, DateTime now)
    {
        DateTime? made = v.Time("3007"), changed = v.Time("3008");
        // What the source did not say stays unsaid, until Outlook has another time.
        if (made is { } first) Put("CREATED:" + CalendarText.Utc(first), "Created");
        if (changed is { } last) Put("LAST-MODIFIED:" + CalendarText.Utc(last), "Last-Modified");
        void Put(string line, string field)
        {
            bool filled = to.Mark?.Filled.Contains(line) == true;
            if (!filled) to.Lines.Add(line);
            // A time that a PST cannot have. A change in Outlook takes its place.
            if (to.Mark is null || kept.See(field) is not [var one, ..] || one.Value is not { Length: 16 } || one.Value[8] != 'T' || one.Value[15] != 'Z' || !IsLine(one.Value)) return;
            kept.Take(one);
            if (filled) to.Lines.Add(line[..(line.IndexOf(':') + 1)] + one.Value);
        }
        to.Lines.Add("DTSTAMP:" + CalendarText.Utc(changed ?? made ?? now));
    }

    /// <summary>
    /// What is left goes into the file as it is, and the report counts it. All of it is one line, because of several with one name
    /// Thunderbird keeps only the last one when it saves the calendar.
    /// </summary>
    protected static void Rest(ExportedItem to, ItemValues v)
    {
        v.Miss((to.Mark?.Kept ?? []).Where(v.Has));
        List<string> before = to.Lines.Where(l => l.Text.StartsWith(MeetingValue.Line, StringComparison.Ordinal)).Select(l => l.Text[MeetingValue.Line.Length..]).ToList();
        to.Lines.RemoveAll(l => l.Text.StartsWith(MeetingValue.Line, StringComparison.Ordinal));
        var all = new List<string>();
        foreach (var (key, value) in v.Left())
        {
            if (value is null) to.Losses.Count("calendar-value-omitted", ItemNames.Say(key));
            else if (v.Tells(key, value) && v.OwnReason(key, to.Note) is null)
            {
                if (ItemNames.IsInternal(key, value)) to.Losses.Count("calendar-value-internal"); else to.Losses.Count("calendar-value-kept", ItemNames.Say(key));
            }
            if (value is not null) all.Add(value.ToLine()[MeetingValue.Line.Length..]);
        }
        all.AddRange(before.SelectMany(l => l.Split('|')));     // of two with one name the first is the newer one
        if (all.Count == 0) return;
        // Tells the import whether Thunderbird changed the item since.
        if (v.Time("3008", see: true) is { } changed) all.Add(MeetingValue.Of(Guid.Empty, 0x3008, changed).ToLine()[MeetingValue.Line.Length..]);
        to.Lines.Add(MeetingValue.Line + string.Join('|', all.Distinct()));
    }

    [GeneratedRegex("^(?:([0-9]{8}T[0-9]{6})|" + CalendarExtras.WholeSeries + "|(" + CalendarExtras.ThisItem + @")): ([0-9]{8}T[0-9]{6}Z)\z")] private static partial Regex PutOffField();

    /// <summary>The times that a reminder was put off to and that Outlook has no place for, as the import wrote them.</summary>
    /// <param name="apart">Others that the import made of the same item are gone or changed, so this one is not the series.</param>
    protected static void TimesPutOff(ExportedItem to, KeptFields kept, bool repeats, bool apart)
    {
        static bool Is(string text, string form, out DateTime time) => DateTime.TryParseExact(text, form, CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
        foreach (KeptFields.Field field in kept.See(CalendarExtras.PutOff).ToList())
        {
            if (PutOffField().Match(field.Value) is not { Success: true } put) continue;
            string until = put.Groups[3].Value;
            bool ofSeries = repeats || !apart && (to.Mark?.Rules.Count > 0 || to.Mark?.Parts > 1 || to.Mark?.Series is not null);
            if (Is(put.Groups[1].Value, "yyyyMMdd'T'HHmmss", out DateTime of)) to.Lines.Add($"{CalendarExtras.Snooze}-{(of - new DateTime(1970, 1, 1)).Ticks / 10}:{until}");
            else if (!put.Groups[1].Success && Is(until, "yyyyMMdd'T'HHmmss'Z'", out _) && put.Groups[2].Success != ofSeries) { if (ofSeries) to.OfSeries.Add($"{CalendarExtras.Snooze}:{until}"); else to.Lines.Add($"{CalendarExtras.Snooze}:{until}"); }
            else continue;
            kept.Take(field);
        }
    }

    /// <summary>The line of an item that stands alone. A date without its series can have had its number there.</summary>
    protected static void PutOffTo(ExportedItem to, DateTime until)
    {
        string line = $"{CalendarExtras.Snooze}:{CalendarText.Utc(until)}";
        to.Lines.RemoveAll(l => l.Text.StartsWith(CalendarExtras.Snooze + ":", StringComparison.Ordinal));     // the new one is instead of it, as in Thunderbird
        to.Lines.Add(to.Mark?.Said.FirstOrDefault(l => l.StartsWith(CalendarExtras.Snooze + "-", StringComparison.Ordinal) && l.EndsWith(line[CalendarExtras.Snooze.Length..], StringComparison.Ordinal) && IsLine(l)) ?? line);
    }

    /// <summary>The line of a date of a series. When the import noted that the fields say it, under the right name, and one still does, there is none. In doubt there is one more, and never one less.</summary>
    protected static void PutOffTo(ExportedItem to, long date, DateTime until)
    {
        string time = ":" + CalendarText.Utc(until), line = $"{CalendarExtras.Snooze}-{date}{time}";
        bool said = to.Mark?.Said.Contains(CalendarExtras.Snooze + time) == true && to.Lines.Select(l => l.Text).Concat(to.OfSeries).Any(l => l.StartsWith(CalendarExtras.Snooze, StringComparison.Ordinal) && l.EndsWith(time, StringComparison.Ordinal));
        if (!said && !to.Lines.Exists(l => l.Text == line)) to.Lines.Add(line);
    }

    protected static string[] AlarmOf(string lines) => ["BEGIN:VALARM", .. IcalParseSupport.UnfoldIcalLines(lines).Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0), "END:VALARM"];
    protected static ParsedAlarm? Parsed(string lines) => ICalTextParser.ParseAlarm(string.Join("\r\n", AlarmOf(lines))).Value;

    [GeneratedRegex(";" + PictureLink.Parameter + "=[^;:\"]*(?=[;:])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OwnLink();

    /// <summary>The files of the item. Those of a changed date that hold the dates of a series are read elsewhere.</summary>
    protected void Files(ExportedItem to, ItemValues v, KeptFields kept)
    {
        MessageObject note = v.Item;
        List<KeptFields.Field> details = kept.See("Attachment details").ToList();
        ushort? marker = PropertyNameToIDMap.ResolveStringNamedProperty(note.File, 2, AttachmentWriter.MadeUpName);
        for (int i = 0; i < note.AttachmentCount; i++)
        {
            Context.Token.ThrowIfCancellationRequested();
            AttachmentObject file = note.GetAttachmentObject(i);
            file.PC.DecodeString8 = note.PC.DecodeString8;
            file.PC.Restore = NullCharacters.OfFiles(note.PC.Restore);
            if (IsDate(file)) continue;
            int method = file.PC.GetInt32Property(PropertyID.PidTagAttachMethod) ?? 1;
            PropertyContextRecord? data = file.PC.GetRecordByPropertyID(PropertyID.PidTagAttachData);
            if (method == (int)AttachMethod.EmbeddedMessage)
            {
                if (AttachedMail.Of(note, i, Context.Folder, Context.Directory, Context.Token) is not { } mail) { to.Losses.Count("calendar-attachment-omitted", "an attached email or item"); continue; }
                if (!mail.IsWhole) to.Losses.Count("calendar-attachment-omitted", "a part of an attached email or item");
                if (!CalendarText.IsSound(mail.Name)) to.Losses.Count("calendar-characters-omitted");
                Attach(to, null, $"ATTACH;FMTTYPE={mail.Type};ENCODING=BASE64;VALUE=BINARY;FILENAME={CalendarText.Parameter(mail.Name)}:", () => new MemoryStream(mail.File, writable: false));
                continue;
            }
            if (data is not null && data.wPropType != PropertyTypeName.PtypBinary)
            {
                if (OleObject.Of(file, Context.Token) is not { } held) { to.Losses.Count("calendar-attachment-omitted", "an embedded object"); continue; }
                if (held.Type == OleObject.WholeType) to.Losses.Count("calendar-object-not-openable");
                if (held.IsWorkbook) to.Losses.Count("calendar-workbook-hidden");
                if (!CalendarText.IsSound(held.Name)) to.Losses.Count("calendar-characters-omitted");
                Attach(to, PictureLink.Of(file.PC), $"ATTACH;FMTTYPE={Bare(held.Type is { Length: > 0 } kind ? kind : MimeKit.MimeTypes.GetMimeType(held.Name))};ENCODING=BASE64;VALUE=BINARY{(held.Name.Length > 0 ? ";FILENAME=" + CalendarText.Parameter(held.Name) : "")}:", held.Open);
                continue;
            }
            string name = PstMailReader.FirstText(file.PC.GetStringProperty(PropertyID.PidTagAttachLongFilename), file.PC.GetStringProperty(PropertyID.PidTagAttachFilename), file.PC.GetStringProperty(PropertyID.PidTagDisplayName));
            string type = file.PC.GetStringProperty(PropertyID.PidTagAttachMimeTag) is { Length: > 0 } said && MimeKit.ContentType.TryParse(said, out _) && IsLine(said) ? said : "application/octet-stream";
            if (marker is { } own && file.PC.GetStringProperty((PropertyID)own) == name) name = "";
            string path = PstMailReader.FirstText(file.PC.GetStringProperty(PropertyID.PidTagAttachLongPathname), file.PC.GetStringProperty(PropertyID.PidTagAttachPathname));
            if (data is null || method is 2 or 3 or 4 or 7)
            {
                string? link = to.Mark is not null && path.Length > 0 && IsLine(path) ? path : PstMailReader.LinkTo(path);
                if (link is null) { to.Losses.Count("calendar-attachment-omitted", "a file that is not in the PST"); continue; }
                foreach (KeptFields.Field same in kept.See("Attachment").Where(f => f.Value == path)) kept.Take(same);
                if (details.Find(d => IcalLine.Parse(d.Value) is { Name: "ATTACH" } l && l.Value.Trim() == link && IsLine(d.Value)) is { } whole) { details.Remove(whole); kept.Take(whole); to.Lines.Add(whole.Value); continue; }
                to.Lines.Add("ATTACH" + (type == "application/octet-stream" ? "" : ";FMTTYPE=" + Bare(type)) + (name.Length > 0 && to.Mark is null ? ";FILENAME=" + CalendarText.Parameter(name) : "") + ":" + link);
                continue;
            }
            if (path.Length > 0) to.Losses.Count("calendar-attachment-omitted", "the place of a file");
            if (!CalendarText.IsSound(name)) to.Losses.Count("calendar-characters-omitted");
            string head = "ATTACH;FMTTYPE=" + Bare(type) + ";ENCODING=BASE64;VALUE=BINARY" + (name.Length > 0 ? ";FILENAME=" + CalendarText.Parameter(name) : "") + ":";
            if (details.Find(d => IcalLine.Parse(d.Value + (d.Value.EndsWith(':') ? "" : ":")) is { Name: "ATTACH" } l && l["ENCODING"] is not null && (l["FILENAME"] ?? l["X-FILENAME"] ?? "") == name && IsLine(d.Value) && d.Value.EndsWith(':')) is { } known) { details.Remove(known); kept.Take(known); head = OwnLink().Replace(known.Value, ""); }
            // Damage shows here, and not in the middle of the file that is written.
            using (Stream content = file.PC.OpenExternalRecordData(data)) content.CopyTo(Stream.Null);
            Attach(to, PictureLink.Of(file.PC), head, () => file.PC.OpenExternalRecordData(data));
        }
        // Outlook hides most links, so the import kept them as a text too.
        foreach (KeptFields.Field link in kept.See("Attachment").Where(f => IsLine(f.Value) && to.Same && kept.Left.Contains(f)).ToList()) { kept.Take(link); to.Lines.Add("ATTACH:" + link.Value); }

        static string Bare(string type) => type.AsSpan().IndexOfAny(";:,\"") >= 0 ? CalendarText.Parameter(type) : type;
    }

    /// <summary>Whether it is no file, but a changed date of a series.</summary>
    internal static bool IsDate(AttachmentObject file) => ((file.PC.GetInt32Property((PropertyID)0x7FFD) ?? 0) & 2) != 0 ||
        file.OpenMailNode() is { } inside && string.Equals(inside.PC.GetStringProperty(PropertyID.PidTagMessageClass), ModifiedAppointmentInstance.RecurringAppointmentExceptionMessageClass, StringComparison.OrdinalIgnoreCase);
}
