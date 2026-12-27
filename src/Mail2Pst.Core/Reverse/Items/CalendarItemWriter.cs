// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>Writes events and tasks as iCalendar (RFC 5545).</summary>
internal static class CalendarItemWriter
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    internal static StreamWriter To(Stream stream) => new(stream, Utf8, 1 << 16, leaveOpen: true);

    /// <summary>The time that the clock of this computer skips, when the item still has the hour after it.</summary>
    private static string? Skipped(ExportedItem e, ItemClock clock, DateTime? at, string? said) =>
        e.Same && said is not null && clock.Kind == ItemClock.Form.Floating && at is not null && ItemReader.TimeOfMark(e, said) == at ? ":" + said : null;

    /// <summary>One item with all its changed dates.</summary>
    internal static void Write(TextWriter to, ExportedItem item)
    {
        One(item, item.Uid);
        foreach (ExportedItem date in item.Dates) One(date, date.Uid.Length > 0 ? date.Uid : item.Uid);

        void One(ExportedItem e, string uid)
        {
            string kind = e.IsTask ? "VTODO" : "VEVENT";
            CalendarText.Write(to, "BEGIN:" + kind);
            CalendarText.Write(to, "UID:" + FollowUpCalendar.Text(uid));
            if (e.Date is not null) CalendarText.Write(to, "RECURRENCE-ID" + e.Date);
            if ((Skipped(e, e.Clock, e.Start, e.Mark?.SkippedStart) ?? e.StartText ?? ((e.StartSaid ?? e.Start) is { } start ? e.Clock.At(start) : null)) is { } from) CalendarText.Write(to, "DTSTART" + from);
            if ((Skipped(e, e.EndClock, e.End, e.Mark?.SkippedEnd) ?? e.EndText ?? ((e.EndSaid ?? e.End) is { } end ? e.EndClock.At(end) : null)) is { } until) CalendarText.Write(to, (e.IsTask ? "DUE" : "DTEND") + until);
            foreach (string rule in e.Rules) CalendarText.Write(to, rule);
            // The parts of an item come after its own lines.
            bool inside = false;
            var later = new List<CalendarLine>();
            foreach (CalendarLine line in e.Lines)
            {
                inside |= line.Text == "BEGIN:VALARM";
                if (inside) later.Add(line); else Put(line);
                inside &= line.Text != "END:VALARM";
            }
            later.ForEach(Put);
            CalendarText.Write(to, "END:" + kind);
        }

        void Put(CalendarLine line)
        {
            if (line.Data is null) { CalendarText.Write(to, line.Text); return; }
            to.Write(FollowUpCalendar.Fold(line.Text));
            using Stream data = line.Data();
            byte[] some = new byte[54];
            for (int n; (n = data.ReadAtLeast(some, some.Length, throwOnEndOfStream: false)) > 0;) { to.Write("\r\n "); to.Write(Convert.ToBase64String(some, 0, n)); }
            to.Write("\r\n");
        }
    }

    /// <param name="name">What the user calls the folder.</param>
    /// <param name="components">All items, as <see cref="Write"/> writes them.</param>
    internal static void File(Stream file, string name, IEnumerable<string> zones, Stream components)
    {
        using (StreamWriter to = To(file))
            foreach (string line in (string[])["BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//ContinuMail//EN", "X-WR-CALNAME:" + FollowUpCalendar.Text(name), .. zones]) CalendarText.Write(to, line);
        components.CopyTo(file);
        using (StreamWriter to = To(file)) CalendarText.Write(to, "END:VCALENDAR");
    }
}
