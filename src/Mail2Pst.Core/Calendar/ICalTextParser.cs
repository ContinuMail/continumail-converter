// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using Ical.Net.DataTypes;
using IcalCalendar = Ical.Net.Calendar;

namespace Mail2Pst.Core.Calendar;

// ---------------------------------------------------------------------------
// Domain types for parsed recurrence data.
// ---------------------------------------------------------------------------

public enum ParsedFrequency { Unknown, Daily, Weekly, Monthly, Yearly }

public sealed record ParsedByDay(DayOfWeek DayOfWeek, int? Offset);

/// <summary>Structured representation of an EXDATE or RDATE line.</summary>
public sealed record ParsedDateList(
    string Raw,
    string? TzId,
    bool IsDateOnly,
    IReadOnlyList<string> Values);

/// <summary>Full parsed recurrence for one VEVENT.</summary>
public sealed record ParsedRecurrence(
    ParsedFrequency Frequency,
    string RawFrequency,
    int Interval,
    int Count,
    DateTime? UntilUtc,
    IReadOnlyList<ParsedByDay> ByDay,
    IReadOnlyList<int> ByMonth,
    IReadOnlyList<int> ByMonthDay,
    IReadOnlyList<int> BySetPosition,
    IReadOnlyList<ParsedDateList> ExDates,
    IReadOnlyList<ParsedDateList> RDates);

// ---------------------------------------------------------------------------
// Domain types for attendees and alarms.
// ---------------------------------------------------------------------------

/// <summary>One participant (attendee or organizer) from a VEVENT.</summary>
public sealed record ParsedAttendee(
    string? CommonName,
    string? Email,
    string? Role,
    string? ParticipationStatus,
    string? CuType,
    bool IsOrganizer)
{
    /// <summary>The line as it is written.</summary>
    public string Line { get; init; } = "";
}

/// <summary>Parsed VALARM for a VEVENT.</summary>
public sealed record ParsedAlarm(
    string? Action,
    TimeSpan? RelativeOffset,
    DateTime? AbsoluteTimeUtc,
    string? Related,
    string? Description);

// ---------------------------------------------------------------------------
// Domain type for parsed attachment data.
// ---------------------------------------------------------------------------

/// <summary>
/// Represents a parsed ATTACH property.  Exactly one of <see cref="Uri"/> or
/// <see cref="InlineData"/> is non-null.
/// </summary>
public sealed record ParsedAttachment(
    string? Uri,
    byte[]? InlineData,
    string? FileName,
    string? FormatType)
{
    internal PictureLink? Picture { get; init; }
}

// ---------------------------------------------------------------------------
// ICalTextParser: recurrence rules, attendees, alarms and attachments.
// ---------------------------------------------------------------------------

public static class ICalTextParser
{
    /// <summary>
    /// Parses recurrence from a flat list of iCal property lines (already
    /// belonging to one VEVENT — no BEGIN/END envelope needed).
    /// Lines are individually unfolded before inspection.
    /// Returns <c>Value=null</c> (no warnings) when no RRULE line is present.
    /// </summary>
    public static ParseResult<ParsedRecurrence> ParseRecurrence(IReadOnlyList<string> icalLines)
    {
        string? rruleLine = null;
        var exDates = new List<ParsedDateList>();
        var rDates  = new List<ParsedDateList>();

        foreach (var raw in icalLines)
        {
            // Unfold each individual line (handles wrapped continuations), then strip any trailing
            // line terminator. Mozilla's cal_recurrence stores each property with a trailing CRLF;
            // left in place it corrupts the final RRULE token (Ical.Net rejects "SU\r\n") and every
            // EXDATE/RDATE value (the date parse fails and the deletion is silently lost).
            var line = IcalParseSupport.UnfoldIcalLines(raw).Trim();
            if (line.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase))
            {
                rruleLine ??= line;   // first RRULE wins
            }
            else if (line.StartsWith("EXDATE", StringComparison.OrdinalIgnoreCase))
            {
                exDates.Add(ParseDateListLine(line));
            }
            else if (line.StartsWith("RDATE", StringComparison.OrdinalIgnoreCase))
            {
                rDates.Add(ParseDateListLine(line));
            }
        }

        // No RRULE — normal (single-occurrence event); return null value, no warning.
        if (rruleLine is null)
            return new ParseResult<ParsedRecurrence>(null, Array.Empty<string>());

        // Strip the "RRULE:" prefix to get the bare rule body.
        var ruleBody = rruleLine.Substring("RRULE:".Length);

        try
        {
            var rr = new RecurrencePattern(ruleBody);

            var freq = MapFrequency(rr.Frequency);

            var byDay = new List<ParsedByDay>(rr.ByDay?.Count ?? 0);
            if (rr.ByDay is not null)
            {
                foreach (var wd in rr.ByDay)
                {
                    int? offset = wd.Offset == int.MinValue ? null : wd.Offset;
                    byDay.Add(new ParsedByDay(wd.DayOfWeek, offset));
                }
            }

            var byMonth      = (IReadOnlyList<int>)(rr.ByMonth      is { Count: > 0 } bm  ? bm  : Array.Empty<int>());
            var byMonthDay   = (IReadOnlyList<int>)(rr.ByMonthDay   is { Count: > 0 } bmd ? bmd : Array.Empty<int>());
            var bySetPosition = (IReadOnlyList<int>)(rr.BySetPosition is { Count: > 0 } bsp ? bsp.ToList() : Array.Empty<int>());

            DateTime? untilUtc = rr.Until is not null ? rr.Until.AsUtc : null;

            var recurrence = new ParsedRecurrence(
                Frequency:     freq,
                RawFrequency:  rr.Frequency.ToString(),
                Interval:      rr.Interval,
                Count:         rr.Count ?? 0,
                UntilUtc:      untilUtc,
                ByDay:         byDay,
                ByMonth:       byMonth,
                ByMonthDay:    byMonthDay,
                BySetPosition: bySetPosition,
                ExDates:       exDates,
                RDates:        rDates);

            return ParseResult<ParsedRecurrence>.Ok(recurrence);
        }
        catch (Exception ex)
        {
            return ParseResult<ParsedRecurrence>.Fail(
                $"RRULE parse failed: {ex.Message} (rule: {ruleBody})");
        }
    }

    /// <summary>
    /// Reads ATTENDEE and ORGANIZER lines. A person whose address is no mail address has none here, and <see cref="ParsedAttendee.Line"/> has all of it.
    /// </summary>
    public static ParseResult<IReadOnlyList<ParsedAttendee>> ParseAttendees(IReadOnlyList<string> icalLines)
    {
        var warnings = new ForwardWarnings();
        var result   = new List<ParsedAttendee>();
        foreach (string line in icalLines)
        {
            if (IcalLine.Parse(line) is not { Name: "ATTENDEE" or "ORGANIZER" } person)
            {
                warnings.Warn("attendee-parse-failed", "Attendee line parse failed");
                continue;
            }
            bool organizer = person.Name == "ORGANIZER";
            result.Add(new ParsedAttendee(person["CN"], MailOf(person), organizer ? null : person["ROLE"], organizer ? null : person["PARTSTAT"], organizer ? null : person["CUTYPE"], organizer) { Line = line.Trim() });
        }
        return new ParseResult<IReadOnlyList<ParsedAttendee>>(result, warnings);
    }

    /// <summary>Servers of Apple write a path or a number and put the mail address beside it (RFC 7986).</summary>
    private static string? MailOf(IcalLine person)
    {
        string value = person.Value.Trim();
        if (value.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) value = Uri.UnescapeDataString(value["mailto:".Length..]).Trim();
        else if (value.AsSpan().IndexOfAny(':', '/') >= 0) value = "";
        if (!value.Contains('@')) value = "";
        return value.Length > 0 ? value : person["EMAIL"];
    }

    /// <summary>
    /// Parses a raw VALARM block (BEGIN:VALARM … END:VALARM) into a
    /// <see cref="ParsedAlarm"/>.  The block is wrapped in a VEVENT so that
    /// relative triggers resolve correctly.
    /// Returns <c>Value=null</c> with a warning when loading fails or the
    /// alarm list is empty.
    /// </summary>
    public static ParseResult<ParsedAlarm> ParseAlarm(string valarmBlock)
    {
        try
        {
            var cal = IcalCalendar.Load(IcalParseSupport.WrapVevent(valarmBlock));
            var evt = cal?.Events.Count > 0 ? cal.Events[0] : null;

            if (evt is null)
                return ParseResult<ParsedAlarm>.Fail("VALARM: no VEVENT found after wrapping.");

            if (evt.Alarms is null || evt.Alarms.Count == 0)
                return ParseResult<ParsedAlarm>.Fail("VALARM: alarm list is empty.");

            var alarm = evt.Alarms[0];

            // Trigger.Related is a TriggerRelation enum (Start/End); normalise to
            // uppercase to match the raw iCal convention ("START"/"END").
            string? related = alarm.Trigger is null
                ? null
                : alarm.Trigger.Related.ToString().ToUpperInvariant();

            // Trigger.Duration is Ical.Net.DataTypes.Duration (struct).
            // ToTimeSpanUnspecified() converts weeks/days/hours/minutes/seconds without
            // needing a CalDateTime anchor (safe for alarm offsets which never use months/years).
            TimeSpan? relativeOffset = alarm.Trigger?.Duration is { } dur
                ? dur.ToTimeSpanUnspecified()
                : (TimeSpan?)null;

            var parsed = new ParsedAlarm(
                Action:          alarm.Action,
                RelativeOffset:  relativeOffset,
                AbsoluteTimeUtc: alarm.Trigger?.DateTime?.AsUtc,
                Related:         related,
                Description:     alarm.Description);

            return ParseResult<ParsedAlarm>.Ok(parsed);
        }
        catch (Exception ex)
        {
            return ParseResult<ParsedAlarm>.Fail($"VALARM parse failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Parses a single raw ATTACH property line and classifies the attachment
    /// as a URI link, inline binary (ENCODING=BASE64;VALUE=BINARY), or a
    /// <c>data:</c> URI decoded to inline bytes.
    /// Returns <c>Value=null</c> with a warning when loading or classification fails.
    /// </summary>
    public static ParseResult<ParsedAttachment> ParseAttachment(string attachLine)
    {
        if (IcalLine.Parse(attachLine) is not { Name: "ATTACH" } line) return ParseResult<ParsedAttachment>.Fail("ATTACH: the line cannot be read.");
        string? fileName = line["FILENAME"] ?? line["X-FILENAME"], formatType = line["FMTTYPE"];
        string value = line.Value.Trim();
        if ("BASE64".Equals(line["ENCODING"], StringComparison.OrdinalIgnoreCase) || "BINARY".Equals(line["VALUE"], StringComparison.OrdinalIgnoreCase))
        {
            try { return ParseResult<ParsedAttachment>.Ok(new ParsedAttachment(null, Convert.FromBase64String(value), fileName, formatType) { Picture = PictureLink.Read(line[PictureLink.Parameter]) }); }
            catch (FormatException) { return ParseResult<ParsedAttachment>.Fail("ATTACH: the data cannot be decoded."); }
        }
        if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            if (!IcalDataUri.TryDecode(value, out var mediaType, out var inlineData)) return ParseResult<ParsedAttachment>.Fail("ATTACH: malformed or undecodable data: URI");
            return ParseResult<ParsedAttachment>.Ok(new ParsedAttachment(null, inlineData, fileName, string.IsNullOrEmpty(formatType) && mediaType.Length > 0 ? mediaType : formatType) { Picture = PictureLink.Read(line[PictureLink.Parameter]) });
        }
        // Exactly as it is written: an address with other escapes can be another address.
        return value.Length > 0 ? ParseResult<ParsedAttachment>.Ok(new ParsedAttachment(value, null, fileName, formatType) { Picture = PictureLink.Read(line[PictureLink.Parameter]) }) : ParseResult<ParsedAttachment>.Fail("ATTACH: no data, no URI");
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    /// <summary>
    /// Parses a single EXDATE or RDATE line into a <see cref="ParsedDateList"/>.
    /// Format: NAME[;param;param]:value,value,...
    /// Recognised params: TZID=..., VALUE=DATE.
    /// </summary>
    internal static ParsedDateList ParseDateListLine(string line)
    {
        // Find the colon that separates property (name + params) from value.
        // A TZID param value may itself contain a colon on some broken TZIDs, but
        // RFC 5545 §3.1 says the first unescaped colon delimits the value.
        int colonIdx = line.IndexOf(':');
        if (colonIdx < 0)
        {
            // Malformed — return empty.
            return new ParsedDateList(line, null, false, Array.Empty<string>());
        }

        var propSection  = line.Substring(0, colonIdx);   // e.g. "EXDATE;TZID=Europe/Oslo;VALUE=DATE"
        var valueSection = line.Substring(colonIdx + 1);  // e.g. "20250516,20250523"

        // Split propSection on ';' — first token is the property name, rest are params.
        var parts = propSection.Split(';');

        string? tzId = null;
        bool isDateOnly = false;

        for (int i = 1; i < parts.Length; i++)
        {
            var param = parts[i];
            if (param.StartsWith("TZID=", StringComparison.OrdinalIgnoreCase))
                tzId = param.Substring("TZID=".Length);
            else if (param.Equals("VALUE=DATE", StringComparison.OrdinalIgnoreCase))
                isDateOnly = true;
        }

        var values = valueSection.Length > 0
            ? (IReadOnlyList<string>)valueSection.Split(',')
            : Array.Empty<string>();

        return new ParsedDateList(line, tzId, isDateOnly, values);
    }

    private static ParsedFrequency MapFrequency(Ical.Net.FrequencyType ft) => ft switch
    {
        Ical.Net.FrequencyType.Daily   => ParsedFrequency.Daily,
        Ical.Net.FrequencyType.Weekly  => ParsedFrequency.Weekly,
        Ical.Net.FrequencyType.Monthly => ParsedFrequency.Monthly,
        Ical.Net.FrequencyType.Yearly  => ParsedFrequency.Yearly,
        _                              => ParsedFrequency.Unknown,
    };
}
