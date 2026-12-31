// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>
/// An appointment, a series or a meeting of Outlook as an event of iCalendar. The values that Outlook shows count. What
/// the import kept beside them comes back when it still fits.
/// </summary>
internal sealed partial class AppointmentItemReader(ItemContext context) : ItemReader(context)
{
    /// <summary>What a date of a series can have of its own.</summary>
    private sealed record Facts(string? Title, string? Place, int? Busy, int State, bool Reminds, int? Minutes, bool Days);

    private const int Cancelled = 4, Received = 2, Meeting = 1;

    /// <param name="onlyFirst">Why the item gets only its first date: nobody can say the others.</param>
    /// <param name="apart">Others that the import made of the same event are gone or changed.</param>
    internal ExportedItem Read(ItemValues v, string? onlyFirst = null, bool apart = false)
    {
        var to = new ExportedItem();
        (to.Mark, to.Same) = MarkOf(v);
        if (onlyFirst is not null) { to.Same = false; to.Losses.Count(onlyFirst); }
        KeptFields whole = KeptFields.Of(v), kept = whole.Whole();
        if (v.Time("P820D") is not { } start)
        {
            // Outlook has the start more than once.
            if ((v.Time("C8516") ?? v.Time("0060") ?? (v.Has("P8216") ? null : v.Time("P8235"))) is not { } copy) throw new UnfitItemException("calendar-item-without-start");
            start = copy;
            to.Losses.Count("calendar-item-incomplete");
        }
        if (start.Year is < 1601 or > 4500) throw new UnfitItemException("calendar-item-without-start");
        DateTime? end = v.Time("P820E") ?? (v.Number("P8213", see: true) is { } minutes and >= 0 ? start.AddMinutes(minutes) : null);
        if (end < start || end?.Year > 4501) { end = null; v.Miss("P820E"); to.Losses.Count("calendar-item-times-wrong"); }
        bool days = v.Flag("P8215") == true, repeats = onlyFirst is null && v.Has("P8216");
        if (onlyFirst is null && !repeats && v.Flag("P8223", see: true) == true) throw new UnfitItemException("calendar-series-unreadable");
        if ((start.Ticks % TimeSpan.TicksPerSecond | (end ?? start).Ticks % TimeSpan.TicksPerSecond) != 0)
        {
            to.Losses.Count("calendar-time-shortened");
            (start, end) = (Whole(start), end is { } e ? Whole(e) : null);
        }

        ItemZone? zone = ZoneOf(v, repeats, start), endZone = v.Bytes("P825F", see: true) is { } other ? ItemZone.Of(MeetingZone.Read(other), end ?? start) : null;
        if (days && ZoneOfDays(to, zone, start, end) is { } right) zone = right;
        else if (days)
        {
            if (repeats) throw new UnfitItemException("calendar-series-unreadable");
            // The times are certain, and only the days are not.
            days = false; v.Miss("P8215"); to.Losses.Count("calendar-day-unclear");
        }
        if (repeats && zone is null) zone = ItemZone.Of(MeetingZone.Read(AppointmentWriter.Definition(TimeZoneInfo.Utc).GetBytes()), start);
        MeetingSeries? series = repeats ? SeriesOf(v, zone!, start, end ?? start, days) : null;
        List<DateTime> dates = series is null ? [] : DatesOf(series, zone!, to.Same);

        to.Clock = ClockOf(to, v, kept, zone, days, repeats, [start, .. dates, .. series?.Changes.SelectMany(c => new[] { zone!.Utc(c.Start), zone.Utc(c.End), zone.Utc(c.Was) }) ?? [], .. endZone is null || endZone == zone ? new[] { end ?? start } : []]);
        to.EndClock = days || endZone is null || endZone == zone || to.Clock.Kind == ItemClock.Form.Floating ? to.Clock : EndClockOf(to, v, kept, endZone, end ?? start);
        if (kept.See("Time zone of the end") is [var loose, ..] && to.Same && end is not null && IsFloating(to.Mark, endZone ?? zone, loose.Value)) { kept.Take(loose); to.EndClock = new(ItemClock.Form.Floating, endZone ?? zone, null); }
        if (series is not null) v.Tell("P8216");
        Copies(v, start, end, days);

        (to.Start, to.End) = (start, end);
        if (days && end == start) to.End = null;      // one day, as RFC 5545 says
        if (to.Same && kept.See("End") is [var early, ..] && Moment(early.Value) is { } before) { kept.Take(early); to.EndSaid = before; }
        if (series is not null) Rules(to, series, zone!);
        ExactTimes(to, kept, zone);

        int state = v.Number("P8217") ?? 0;
        if ((state & ~7) != 0) v.Miss("P8217");
        var facts = new Facts(TitleOf(v.Item.Subject, state, kept), v.Text("P8208"), v.Number("P8205"), state, v.Flag("C8503") == true, MeetingValue.Minutes(v.Number("C8501")), days);
        v.Tell("0037");
        List<Guest> people = People(to, v, null, state);
        string[] alarms = Alarms(to, v, kept, facts);
        Event(to, v, kept, facts, people, v, v);
        to.Lines.AddRange(alarms.Select(a => (CalendarLine)a));
        NextReminder(to, v, kept, facts, series, zone, dates, apart);
        if (series is not null) Changed(to, v, whole, facts, series, zone!, people, alarms);
        if (to.Same) kept.Take(kept.See("Repeat rule"));     // the rules of the mark say it
        Identity(to, v);
        Rest(to, v);
        if (series is not null) { OwnDates(to, v, facts, series, zone!); ClockDates(to, facts, zone!, dates); KeepLength(to, series, zone!); }
        return to;
    }

    private static string? TitleOf(string? title, int state, KeptFields kept) => (state & 4) != 0 && kept.See("Title") is [var own, ..] ? CalendarExtras.OwnTitle(title, own.Value) : title;

    /// <summary>All of an event but its times, its reminder and what is left over.</summary>
    /// <param name="text">Where the text is, and where the files are.</param>
    private void Event(ExportedItem to, ItemValues v, KeptFields kept, Facts facts, List<Guest> people, ItemValues? text, ItemValues? files)
    {
        Stamps(to, v, kept, Context.Now);
        Texts(to, v, kept, facts.Title, facts.Place);
        if (text is not null) Body(to, text, kept);
        Categories(to, v, kept);
        Status(to, v, kept, facts);
        Priority(to, v, kept);
        Class(to, v, kept);
        int version = v.Number("P8201") ?? 0;
        if (version == 0 && kept.See("Sequence number") is [var odd, ..] && IsLine(odd.Value)) { kept.Take(odd); to.Lines.Add("SEQUENCE:" + odd.Value); }
        else Say(to, "SEQUENCE", version > 0 ? $"{version}" : null, said => CalendarExtras.Number(said) == version);
        if (version < 0) v.Miss("P8201");
        if (kept.See("Other times may be proposed") is [var offer, ..] && IsLine(offer.Value) && v.Flag("P825A") != true) { kept.Take(offer); to.Lines.Add("X-MICROSOFT-DISALLOW-COUNTER:" + offer.Value); }
        else Say(to, "X-MICROSOFT-DISALLOW-COUNTER", v.Flag("P825A") == true ? "TRUE" : null, said => "TRUE".Equals(said, StringComparison.OrdinalIgnoreCase) == (v.Flag("P825A") == true));
        Say(to, MicrosoftLines.Busy, null, said => MicrosoftLines.BusyOf(said) == (facts.Busy ?? 2));
        Say(to, MicrosoftLines.Importance, null, said => MicrosoftLines.IsNumber(said, v.Number("0017") ?? 1));
        Say(to, MicrosoftLines.Version, null, said => MicrosoftLines.IsNumber(said, version));
        Say(to, MicrosoftLines.WholeDay, null, said => MicrosoftLines.IsWholeDay(said, facts.Days));
        Guests(to, v, kept, people, facts.State);
        if (files is not null) Files(to, files, kept);
        Pictures(to);
        Others(to, kept);
        if (!to.Lines.Exists(l => l.Text.StartsWith("URL", StringComparison.Ordinal)) && MeetingValue.LinkIn(v.Left().Select(x => x.Value).OfType<MeetingValue>().ToList()) is { } link) to.Lines.Add("URL:" + link);
    }

    private static DateTime Whole(DateTime time) => time.AddTicks(-(time.Ticks % TimeSpan.TicksPerSecond));
    private static DateTime? Moment(string text) => DateTime.TryParseExact(text, "yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime t) ? t : null;

    // ------------------------------------------------------------------ times

    internal static ItemZone? ZoneOf(ItemValues v, bool repeats, DateTime start)
    {
        MeetingZone? zone = repeats ? MeetingZone.Read(v.Bytes("P8260", see: true)) : null;
        zone ??= MeetingZone.Read(v.Bytes("P825E", see: true));
        // A series of an old Outlook has only the rules, and a name for people.
        if (zone is null && repeats && v.Bytes("P8233", see: true) is { } old) zone = MeetingZone.ReadOld(old, v.Text("P8234", see: true) is { Length: > 0 } name && !name.Any(c => char.IsControl(c) || c == '"') ? name : "Time zone of a series");
        return ItemZone.Of(zone, start);
    }

    /// <summary>The zone in which the item goes from midnight to midnight. Outlook does not always store the right one.</summary>
    private static ItemZone? ZoneOfDays(ExportedItem to, ItemZone? zone, DateTime start, DateTime? end)
    {
        bool Fits(ItemZone z) => IsMidnight(z, start) && (end is not { } e || IsMidnight(z, e));
        if (zone is not null && Fits(zone)) return zone;
        // Only one offset makes it midnight, unless it is one near the date line.
        TimeSpan time = start.TimeOfDay, east = time == TimeSpan.Zero ? TimeSpan.Zero : TimeSpan.FromDays(1) - time, west = east - TimeSpan.FromDays(1);
        ItemZone[] can = new[] { east, west }.Where(o => o > TimeSpan.FromHours(-12) && o <= TimeSpan.FromHours(14) && o.Ticks % TimeSpan.TicksPerMinute == 0).Select(ItemZone.Fixed).ToArray();
        // The clock can have changed before the end.
        can = can.Where(z => end is not { } e || Math.Abs((z.Clock(e) - z.Clock(e).AddHours(12).Date).TotalHours) <= 1).ToArray();
        if (can.Length != 1) return null;
        to.Losses.Count("calendar-day-derived");
        return can[0];
    }
    private static bool IsMidnight(ItemZone zone, DateTime utc) => zone.Clock(utc).TimeOfDay == TimeSpan.Zero || zone.Utc(zone.Clock(utc).Date) == utc;

    private static bool IsFloating(ItemMark? mark, ItemZone? zone, string text) =>
        zone?.Windows is { } windows && ZoneNames.OfWindows(windows) == ZoneNames.OfWindows(mark?.Here ?? TimeZoneInfo.Local.Id) && (text == "floating" || TimeZoneResolver.Resolve(text).IsFloating);

    private ItemClock ClockOf(ExportedItem to, ItemValues v, KeptFields kept, ItemZone? zone, bool days, bool repeats, IReadOnlyCollection<DateTime> moments)
    {
        string[] stored = ["P825E", "P825F", "P8260", "P8233"];
        if (zone is null) return ItemClock.InUtc;
        v.Tell(stored);
        if (days) return new(ItemClock.Form.Day, zone, null);
        if (kept.See("Time zone") is [var field, ..] && IsFloating(to.Mark, zone, field.Value)) { kept.Take(field); return new(ItemClock.Form.Floating, zone, null); }
        if (zone.IsUtc) return ItemClock.InUtc;
        if (Context.Zones.Take(zone, to.Mark?.Zone, moments, fixedTimes: !repeats) is { } found && new ItemClock(ItemClock.Form.Zoned, found.Zone, found.Name) is var clock) return clock;
        // The dates of a series follow the clock, so UTC would move them.
        if (repeats) throw new UnfitItemException("calendar-series-zone");
        to.Losses.Count("calendar-zone-omitted");
        return ItemClock.InUtc;
    }

    private ItemClock EndClockOf(ExportedItem to, ItemValues v, KeptFields kept, ItemZone zone, DateTime end)
    {
        if (zone.IsUtc) return ItemClock.InUtc;
        if (Context.Zones.Take(zone, to.Mark?.EndZone, [end], fixedTimes: true) is { } found && new ItemClock(ItemClock.Form.Zoned, found.Zone, found.Name) is var clock) return clock;
        to.Losses.Count("calendar-zone-omitted");
        return ItemClock.InUtc;
    }

    // The same times once more. When they differ, somebody else than Outlook wrote the item, and the file keeps them.
    private static void Copies(ItemValues v, DateTime start, DateTime? end, bool days)
    {
        foreach (var (key, time) in new[] { ("C8516", start), ("C8517", end), ("0060", start), ("0061", end) })
            if (v.Time(key, see: true) is { } copy && (Whole(copy) == time || days && time is { } t && Math.Abs((copy - t).TotalHours) <= 14 || time is null)) v.Tell(key);
    }

    /// <summary>A series has whole minutes in Outlook. The import kept the seconds.</summary>
    private static void ExactTimes(ExportedItem to, KeptFields kept, ItemZone? zone)
    {
        if (zone is null || to.Clock.Kind == ItemClock.Form.Day || kept.See("Exact start") is not [var first, ..] || kept.See("Exact end") is not [var last, ..] || Clock(first.Value) is not { } start || Clock(last.Value) is not { } end) return;
        DateTime now = zone.Clock(to.Start!.Value);
        if (to.Same ? Math.Abs((start.TimeOfDay - now.TimeOfDay).TotalMinutes) >= 1 : start != now || to.End is not { } until || Math.Abs((end - zone.Clock(until)).TotalMinutes) >= 1) return;
        kept.Take(first, last);
        DateTime from = zone.Clock(to.Start!.Value).Date + start.TimeOfDay;
        (to.Start, to.End) = (zone.Utc(from), zone.Utc(from + (end - start)));
        static DateTime? Clock(string text) => DateTime.TryParseExact(text, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime t) ? t : null;
    }

    // ------------------------------------------------------------------ state

    private static void Status(ExportedItem to, ItemValues v, KeptFields kept, Facts facts)
    {
        bool off = (facts.State & Cancelled) != 0;
        int busy = facts.Busy ?? 2;
        string? status = off ? "CANCELLED" : busy == 1 ? "TENTATIVE" : null;
        string? line = to.Mark?.Said.FirstOrDefault(l => l.StartsWith(MicrosoftLines.Busy + ":", StringComparison.Ordinal));
        bool told = line is not null && MicrosoftLines.BusyOf(line[(MicrosoftLines.Busy.Length + 1)..]) == busy;     // the line says it, as in the source
        if (told && busy == 1 && !off && !to.Mark!.Said.Contains("STATUS:TENTATIVE")) status = null;
        foreach (KeptFields.Field field in kept.See("Status"))
        {
            string said = field.Value.Trim();
            if (said.Equals("Cancelled", StringComparison.OrdinalIgnoreCase)) { if (off) kept.Take(field); }
            else if (said == "Not cancelled") { if (!off) kept.Take(field); }
            else if (status is null && IsLine(said)) { kept.Take(field); status = said.ToUpperInvariant(); }
        }
        if (status is not null) to.Lines.Add("STATUS:" + status);
        bool free = busy == 0 || told && busy == 4 && to.Mark!.Said.Any(l => l.Equals("TRANSP:TRANSPARENT", StringComparison.OrdinalIgnoreCase));
        if (kept.See("Show time as") is [var shown, ..])
        {
            if (busy == 1 && shown.Value == "Free") { kept.Take(shown); free = true; }
            else if (busy == 2 && IsLine(shown.Value)) { kept.Take(shown); to.Lines.Add("TRANSP:" + shown.Value.Trim()); return; }
        }
        // Out of office and working elsewhere take up the time too, but Thunderbird has no name for them.
        if (!told && (busy is < 0 or > 2 || off && busy == 1)) v.Miss("P8205");
        Say(to, "TRANSP", free ? "TRANSPARENT" : "OPAQUE", said => said.Equals("TRANSPARENT", StringComparison.OrdinalIgnoreCase) == free && said.ToUpperInvariant() is "TRANSPARENT" or "OPAQUE");
    }

    /// <summary>The ID that the event had, or that the meeting has for everybody in it.</summary>
    private static void Identity(ExportedItem to, ItemValues v)
    {
        byte[]? clean = v.Bytes("M0023", see: true), full = v.Bytes("M0003", see: true);
        string? id = MeetingCalendar.UidOf(clean) ?? MeetingCalendar.UidOf(full is { Length: > 40 } ? Parsing.Mime.MeetingForm.OnDay(full, null) : full);
        to.Uid = to.Mark?.Uid is { Length: > 0 } own ? own : id ?? "";
        to.Date = to.Mark?.Date is { } said ? DateLine(to, said) : null;
        if (full is not null && GlobalObjectIdCodec.TryDecode(to.Uid, out byte[] same, out byte[] without) && same.AsSpan().SequenceEqual(full) && (clean is null || without.AsSpan().SequenceEqual(clean))) v.Tell("M0023", "M0003");
        if (id is null || !id.Equals(to.Uid, StringComparison.OrdinalIgnoreCase)) return;
        v.Tell("M0023", "M0003");
        // The key of one date of a series has the day. The time is that of the series.
        if (to.Mark is not null || full is not { Length: > 40 } || full.AsSpan(16, 4).IndexOfAnyExcept((byte)0) < 0) return;
        int year = full[16] * 256 + full[17];
        if (year is < 1601 or > 4500 || full[18] is < 1 or > 12 || full[19] < 1 || full[19] > DateTime.DaysInMonth(year, full[18])) { v.Miss("M0003"); return; }
        var day = new DateTime(year, full[18], full[19]);
        if (v.Time("P8228", see: true) is { } was) to.Date = to.Clock.At(was);
        else if (to.Clock.Kind == ItemClock.Form.Day) to.Date = ";VALUE=DATE:" + CalendarText.Day(day);
        else if (to.Clock.Zone is { } zone && v.Number("M000E", see: true) is { } time && (time >> 12, time >> 6 & 63, time & 63) is ( >= 0 and < 24, < 60, < 60) and var (hour, minute, second)) to.Date = to.Clock.At(zone.Utc(day + new TimeSpan(hour, minute, second)));
        else { v.Miss("M0003"); to.Uid = ""; }      // nobody knows which time it had
    }

    /// <summary>A time of the mark as the rest of a line.</summary>
    internal static string? DateLine(ExportedItem to, string said) => said.Length == 8 ? ";VALUE=DATE:" + said : FollowUpCalendar.TimeOf(said) is { } utc ? to.Clock.Kind == ItemClock.Form.Day ? ":" + said : to.Clock.At(utc) : said.Length == 15 ? ":" + said : null;
}
