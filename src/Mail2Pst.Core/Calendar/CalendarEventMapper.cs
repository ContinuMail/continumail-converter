// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;

namespace Mail2Pst.Core.Calendar;

public static partial class CalendarEventMapper
{
    // Mozilla calStorageCalendar flag bits (see calStorageCalendar.sys.mjs CAL_ITEM_FLAG):
    // 1=PRIVATE, 2=HAS_ATTENDEES, 4=HAS_PROPERTIES, 8=EVENT_ALLDAY, 16=HAS_RECURRENCE,
    // 32=HAS_EXCEPTIONS, 64=HAS_ATTACHMENTS, 128=HAS_RELATIONS, 256=HAS_ALARMS.
    // NOTE: HAS_PROPERTIES (4) is set on nearly every real event, so all-day MUST key on bit 8.
    private const int EventAllDay = 8;
    private const string Floating = "floating";
    private static readonly System.Threading.AsyncLocal<DateTime?> Fixed = new();
    /// <summary>A test can set another time for itself.</summary>
    internal static DateTime UtcNow { get => Fixed.Value ?? Default ?? DateTime.UtcNow; set => Fixed.Value = value; }
    internal static DateTime? Default { private get; set; }

    /// <summary>The most dates of a series that become appointments because Windows has other rules for the time zone.</summary>
    private const int MaxMoved = 100;
    /// <summary>The dates of a series in the next 20 years get a reminder of their own when the clock changes before them, and so do the first 40. Each takes 42 bytes, and a large pattern is divided (<see cref="SeriesSize"/>).</summary>
    private const int MaxReminders = 40, ReminderYears = 20;

    /// <param name="user">The addresses of the user.</param>
    public static AppointmentRecord? Map(RawEventGroup group, out IReadOnlyList<string> warnings, IReadOnlySet<string>? user = null)
    {
        var w = new ForwardWarnings();
        warnings = w;

        RawEvent? master = group.Master;
        if (master is null && group.Overrides.Count == 0)
        {
            w.Warn("event-orphan-override", "orphan event override (no master) skipped");
            return null;
        }
        // Changed dates whose series is not there. Each has all that an appointment needs.
        if (master?.RecurrenceId is not null || master is null)
        {
            w.Warn(master is null ? "event-orphan-override" : "event-misgrouped-override", "event override without its master became an event of its own");
            var alone = group.Overrides.Select(o => MapOne(o, o, w, user, alone: true)).ToList();
            for (int i = 0; i < alone.Count; i++) alone[i].Mark = alone[i].Mark! with { Date = ItemMark.TimeOf(group.Overrides[i].RecurrenceId, group.Overrides[i].RecurrenceIdTz, alone[i].IsAllDay) };
            if (master is not null)
            {
                alone.Insert(0, MapOne(master, master, w, user, alone: true));
                alone[0].Mark = alone[0].Mark! with { Date = ItemMark.TimeOf(master.RecurrenceId, master.RecurrenceIdTz, alone[0].IsAllDay) };
                alone[0].UserFields = alone[0].UserFields.Concat(CalendarExtras.Rules(master.Recurrence)).ToList();
            }
            alone[0].Others = alone.Skip(1).ToList();
            return alone[0];
        }

        bool repeats = master.Recurrence.Count > 0 || group.Overrides.Count > 0;
        AppointmentRecord whole = MapOne(master, master, w, user, alone: !repeats);
        return repeats ? ApplyRecurrence(whole, master, group, w, user) : whole;
    }

    /// <summary>One row of the calendar without its repeat rule: an event, a series or one changed date of it.</summary>
    /// <param name="alone">No other date of it is there.</param>
    private static AppointmentRecord MapOne(RawEvent master, RawEvent parent, ForwardWarnings w, IReadOnlySet<string>? user, bool alone = false)
    {
        string title = master.Title ?? "";
        var appt = new AppointmentRecord
        {
            Subject  = title,
            SourceId = master.Id ?? "",
            SourceAttachments = master.Attachments,
        };

        // All-day flag
        bool isAllDay = ((master.Flags ?? 0) & EventAllDay) != 0;
        appt.IsAllDay = isAllDay;

        // Timezone resolution — always resolve from EventStartTz
        var rz = TimeZoneResolver.Resolve(master.EventStartTz, PrTime.FromMicros(master.EventStart)?.UtcDateTime);

        if (rz.Warning is { } rzWarn)
            w.Warn("timezone-unresolved", rzWarn);

        // allDayFloating: an all-day event with no resolvable source zone. Anchored to the machine
        // LOCAL zone (local-midnight-in-UTC), NOT UTC — see the all-day computation below.
        bool allDayFloating = false;
        string? written = null;   // an end that Outlook cannot have
        TimeZoneInfo? resolvedZone;
        if (rz.Zone != null && !rz.IsFloating)
        {
            resolvedZone   = rz.Zone;
            appt.TimeZone  = rz.Zone;
        }
        else if (isAllDay)
        {
            // All-day floating/unresolved: anchor midnight boundaries to the machine local zone and
            // carry that zone in the tz blob — this is how Outlook authors an all-day event. UTC would
            // place midnight at the wrong instant for any viewer east of UTC, straddling two calendar
            // days. (The resolver already warned for a bogus id; genuine floating is normal, so silent.)
            resolvedZone   = TimeZoneInfo.Local;
            appt.TimeZone  = TimeZoneInfo.Local;
            allDayFloating = true;
        }
        else if (rz.IsFloating)
        {
            // Thunderbird shows it at the same clock time everywhere. Outlook has no such time and takes the zone
            // of the computer, also when it opens an iCalendar file with one.
            resolvedZone   = TimeZoneInfo.Local;
            appt.TimeZone  = TimeZoneInfo.Local;
            w.Warn("event-floating-time", $"event '{title}': has no time zone, so it got the one of this computer", Reporting.IssueOrigin.Destination);
        }
        else
        {
            // Timed, unknown zone — keep UTC instant, no display zone
            resolvedZone   = null;
            appt.TimeZone  = null;
            w.Warn("event-fixed-utc", $"event '{title}': unresolved timezone — stored as a fixed UTC instant");
        }
        string? unknown = rz is { Zone: null, IsFloating: false } ? master.EventStartTz!.Trim() : null;

        // Start / End
        if (isAllDay)
        {
            // All-day: interpret the raw micros as a calendar date in resolvedZone,
            // then compute midnight boundaries.
            var startOffset = PrTime.FromMicros(master.EventStart);
            var endOffset   = PrTime.FromMicros(master.EventEnd);

            var tz = resolvedZone ?? TimeZoneInfo.Utc;

            // For a floating all-day event the raw micros ARE the intended wall-clock date; reading it
            // through the display zone would shift the date across the UTC boundary for negative-offset
            // zones. For a resolved zone, the stored instant is interpreted in that zone.
            DateTime AllDayDate(DateTime rawUtc) =>
                allDayFloating ? rawUtc.Date : TimeZoneInfo.ConvertTimeFromUtc(rawUtc, tz).Date;

            if (startOffset is null)
                w.Warn("event-start-substituted", $"all-day event '{title}': missing start — using sentinel date");
            var startLocalDate = AllDayDate(startOffset?.UtcDateTime ?? default);

            // Build local midnight
            var startLocalMidnight = new DateTime(
                startLocalDate.Year, startLocalDate.Month, startLocalDate.Day,
                0, 0, 0, DateTimeKind.Unspecified);

            appt.StartUtc = LocalToUtc(startLocalMidnight, tz);

            // Compute end local midnight
            DateTime? endLocalMidnight = null;
            if (endOffset is { } eo)
            {
                var endLocalDate = AllDayDate(eo.UtcDateTime);
                endLocalMidnight = new DateTime(
                    endLocalDate.Year, endLocalDate.Month, endLocalDate.Day,
                    0, 0, 0, DateTimeKind.Unspecified);
            }

            // If end <= start (in local) or end is null → one-day boundary (DST-aware: next local midnight in tz).
            if (endLocalMidnight is null || endLocalMidnight.Value <= startLocalMidnight)
            {
                var startLocalDate2 = TimeZoneInfo.ConvertTimeFromUtc(appt.StartUtc, tz).Date;
                var nextLocalMidnight = new DateTime(
                    startLocalDate2.Year, startLocalDate2.Month, startLocalDate2.Day,
                    0, 0, 0, DateTimeKind.Unspecified).AddDays(1);
                appt.EndUtc = LocalToUtc(nextLocalMidnight, tz);
            }
            else
                appt.EndUtc = LocalToUtc(endLocalMidnight.Value, tz);
        }
        else
        {
            // Timed events
            appt.StartUtc = Instant(master.EventStart, master.EventStartTz) ?? default;
            appt.EndUtc   = Instant(master.EventEnd, master.EventEndTz ?? master.EventStartTz) ?? appt.StartUtc;
            appt.EndTimeZoneId = TimeZoneResolver.Resolve(master.EventEndTz, PrTime.FromMicros(master.EventEnd)?.UtcDateTime).Zone is null ? null : master.EventEndTz;

            if (appt.EndUtc < appt.StartUtc)
            {
                w.Warn("event-end-clamped", $"event '{title}': end precedes start — clamped to start");
                written = $"{appt.EndUtc:yyyy-MM-dd HH:mm:ss} UTC";
                appt.EndUtc = appt.StartUtc;
            }
        }

        // Preserve the originating timezone id verbatim (canonical IANA/Olson or tzone:// id from TB).
        appt.OriginatingTimeZoneId = master.EventStartTz;

        // Body (DESCRIPTION property)
        appt.Body = PropValue(master, "DESCRIPTION");

        appt.BodyHtml = CalendarExtras.Html(master.Parameters);

        // Location
        appt.Location = PropValue(master, "LOCATION");

        var fields = CalendarExtras.Fields(master.Properties, master.Parameters, master.Relations,
            "DESCRIPTION", "LOCATION", "CATEGORIES", "TRANSP", "CLASS", "STATUS", "PRIORITY", "SEQUENCE", "X-MICROSOFT-DISALLOW-COUNTER", KeptItemValues.Key, MicrosoftLines.Busy, MicrosoftLines.Importance, MicrosoftLines.Version, MicrosoftLines.WholeDay);
        appt.CreatedUtc = CalendarExtras.Stamp(master.TimeCreated, "Created", fields);
        appt.ModifiedUtc = CalendarExtras.Stamp(master.LastModified, "Last-Modified", fields);
        CalendarExtras.KeepLong("Title", appt.Subject, fields);
        CalendarExtras.KeepLong("Location", appt.Location, fields);
        appt.Categories = CalendarExtras.Categories(PropValue(master, "CATEGORIES"), fields);
        CalendarExtras.AttachmentDetails(master.Attachments, fields);
        CalendarExtras.KeepOther("End", written, fields);
        CalendarExtras.KeepOther("Time zone", unknown, fields);
        CalendarExtras.KeepOther("Show time as", PropValue(master, "TRANSP"), fields, "OPAQUE", "TRANSPARENT");
        CalendarExtras.KeepOther("Other times may be proposed", PropValue(master, "X-MICROSOFT-DISALLOW-COUNTER"), fields, "TRUE", "FALSE");
        if (master.IcalStatus is { } column) CalendarExtras.KeepOther("Status", PropValue(master, "STATUS"), fields, column);
        if (master.Privacy is { } privacy) CalendarExtras.KeepOther("Class", PropValue(master, "CLASS"), fields, privacy);
        if (int.TryParse(PropValue(master, "SEQUENCE"), NumberStyles.None, CultureInfo.InvariantCulture, out int sequence)) appt.Sequence = sequence;
        else CalendarExtras.KeepOther("Sequence number", PropValue(master, "SEQUENCE"), fields);
        int? priority = master.Priority ?? CalendarExtras.Number(PropValue(master, "PRIORITY"));
        CalendarExtras.KeepOther("Priority", PropValue(master, "PRIORITY"), fields, $"{priority}");
        bool notable = fields.Count > 0;

        // An event without TRANSP blocks its time (RFC 5545, and so does Thunderbird). A tentative one shows as such.
        bool free = string.Equals(PropValue(master, "TRANSP"), "TRANSPARENT", StringComparison.OrdinalIgnoreCase);
        string status = (master.IcalStatus ?? PropValue(master, "STATUS") ?? "").ToUpperInvariant();
        appt.BusyStatus = status == "TENTATIVE" ? 1 : free ? 0 : 2;
        if (status == "TENTATIVE" && free) { fields.Add(new("Show time as", "Free")); notable = true; }
        // Said already (event-floating-time). Without this nothing tells a time without a zone from one in the zone of this computer.
        if (!isAllDay && master.EventStart is not null && rz.IsFloating) fields.Add(new("Time zone", rz.Warning is null ? Floating : master.EventStartTz!.Trim()));
        if (!isAllDay && master.EventEnd is not null && master.EventEndTz is { } endZone && !rz.IsFloating && TimeZoneResolver.Resolve(endZone) is { IsFloating: true } none) fields.Add(new("Time zone of the end", none.Warning is null ? Floating : endZone.Trim()));
        if (status == "CONFIRMED") fields.Add(new("Status", "Confirmed"));      // Outlook has no such state and shows nothing else either
        if (status is not ("" or "TENTATIVE" or "CONFIRMED" or "CANCELLED")) { fields.Add(new("Status", status)); notable = true; }
        if (status == "CANCELLED")
        {
            appt.IsCancelled = true;
            fields.Add(new("Status", "Cancelled"));
            appt.Subject = CalendarExtras.CancelledTitle(title);
            if (appt.Subject != title && !fields.Exists(f => f.Name == "Title")) fields.Add(new("Title", title));
        }
        appt.NoCounterProposal = string.Equals(PropValue(master, "X-MICROSOFT-DISALLOW-COUNTER"), "TRUE", StringComparison.OrdinalIgnoreCase);

        // Importance from iCal PRIORITY
        appt.Importance = CalendarExtras.Importance(priority, fields);

        // Sensitivity from CLASS (Privacy column first, then CLASS property)
        var cls = master.Privacy ?? PropValue(master, "CLASS");
        appt.Sensitivity = CalendarExtras.Sensitivity(cls, fields);
        notable |= appt.Sensitivity == 2 && fields.Exists(f => f.Name == "Class");

        int before = fields.Count; string? alarm = null;
        var own = alone ? CalendarExtras.OwnSnooze(master.Properties, master.RecurrenceId, master.AlarmLastAck) : null;
        DateTime? snoozed = alone ? own?.To : CalendarExtras.SnoozedTo(parent.Properties, master.RecurrenceId);
        if (CalendarExtras.Reminder(master.Alarms, appt.StartUtc, appt.EndUtc, PrTime.FromMicros(parent.AlarmLastAck)?.UtcDateTime, snoozed, title, fields, w, $"event '{title}'",
            isAllDay ? null : master.EventStartTz, isAllDay ? null : master.EventEndTz ?? master.EventStartTz, parent.Recurrence.Count > 0 ? parent.Alarms : null, exact: false, oneDate: master.RecurrenceId is not null) is { } reminder)
        {
            (appt.ReminderSet, alarm) = (true, reminder.Text);
            appt.ReminderDone = !reminder.Pending || appt.IsCancelled;     // Thunderbird does not remind of what was cancelled
            appt.ReminderLead = appt.StartUtc - reminder.Fire;
            appt.ReminderMinutesBefore = (int)Math.Round(appt.ReminderLead.TotalMinutes);
            bool whole = appt.ReminderLead.Ticks % TimeSpan.TicksPerMinute == 0;
            if (!whole) appt.ReminderSignalUtc = reminder.Fire;      // Outlook counts minutes, but the time itself can have seconds
            if (appt.ReminderMinutesBefore < 0)
            {
                // Outlook has no setting for it, but it keeps the time at which a reminder comes.
                w.Warn("reminder-after-start", $"event '{title}': reminder comes after the start");
                appt.ReminderMinutesBefore = 0;
                appt.ReminderSignalUtc = reminder.Fire;
                if (whole) fields.Add(new("Reminder", $"{(int)-appt.ReminderLead.TotalMinutes} minutes after the start"));
            }
            if (snoozed > reminder.Fire) appt.ReminderSignalUtc = snoozed;
        }
        if (own is not null && appt.ReminderSignalUtc != own.Value.To) own = null;     // no reminder comes at that time
        if (alone) fields.AddRange(CalendarExtras.OtherSnoozes(master.Properties, master.AlarmLastAck, null, own, appt.ReminderSet));
        notable |= fields.Count > before;

        // --- Attendees (after reminder block, before return) ---
        var attendeeLines = master.Attendees
            .Select(s => s.IcalString)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!)
            .ToList();
        if (attendeeLines.Count > 0)
        {
            var parsed = ICalTextParser.ParseAttendees(attendeeLines);
            foreach (var warning in parsed.Warnings.Classified())
                w.Warn(warning.Code, $"event '{appt.Subject}': {warning.Message}", warning.Origin);

            var all = parsed.Value ?? Array.Empty<ParsedAttendee>();
            AppointmentAttendee? organizer = null;
            var attendees = new List<AppointmentAttendee>();
            // Dedup non-organizer attendees by normalized email (case-insensitive, first wins). Pre-seed with the
            // organizer's email so a duplicate ATTENDEE row for the organizer is dropped (common in CalDAV data).
            var seenEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Organizer first (so its email pre-seeds the dedup set). Organizer MAY be display-only (no email);
            // the writer simply omits the organizer recipient row when the email is empty.
            if (all.FirstOrDefault(p => p.IsOrganizer) is { } lead && (Named(lead) ?? lead.Email) is { } shown)
            {
                organizer = new AppointmentAttendee { DisplayName = shown, Email = lead.Email ?? "", Kind = AttendeeKind.Required, Response = AttendeeResponse.Organized, IsOrganizer = true };
                if (lead.Email is not null) seenEmails.Add(lead.Email);
            }

            var details = new List<UserField>();
            details.AddRange(attendeeLines.Where(l => all.All(p => p.Line != l.Trim())).Select(l => new UserField("Attendee details", l.Trim())));   // unreadable
            foreach (ParsedAttendee p in all)
            {
                bool leads = organizer is not null && p.Email is not null && organizer.Email.Equals(p.Email, StringComparison.OrdinalIgnoreCase), more = CalendarExtras.SaysMore(p.Line, leads);
                if (p.IsOrganizer) more |= p.Email is null ? HasAddress(p) : !leads || p.Email != organizer!.Email || organizer.DisplayName != (Named(p) ?? p.Email);
                else if (p.Email is null)
                {
                    // Outlook 16 shows such a person with the role and the answer, and keeps both when the meeting is saved.
                    if (Named(p) is { } name) attendees.Add(new() { DisplayName = name, Kind = MapKind(p.Role, p.CuType), Response = MapResponse(p.ParticipationStatus, isOrganizer: false) });
                    else more |= p.Role is not null || p.ParticipationStatus is not null || p.CuType is not null;
                    more |= HasAddress(p);
                }
                else
                {
                    AppointmentAttendee person = PersonOf(p);
                    if (seenEmails.Add(p.Email)) attendees.Add(person);       // case-insensitive dedup (incl. vs the organizer)
                    else
                    {
                        if ((leads ? organizer!.AsGuest : attendees.Find(a => a.Email.Equals(p.Email, StringComparison.OrdinalIgnoreCase))) is { } same) same.Again.Add(person);
                        else if (leads) organizer!.AsGuest = person;
                        more |= leads ? person.Email != organizer!.Email || (Named(p) ?? organizer.DisplayName) != organizer.DisplayName || person.Kind != AttendeeKind.Required || person.Response is not (AttendeeResponse.None or AttendeeResponse.Accepted)
                            : attendees.All(a => (a.DisplayName, a.Email, a.Kind, a.Response) != (person.DisplayName, person.Email, person.Kind, person.Response));
                        w.Warn("attendee-duplicate-omitted", $"event '{appt.Subject}': duplicate attendee {p.Email} skipped", more ? Reporting.IssueOrigin.Destination : Reporting.IssueOrigin.Notice);
                    }
                }
                if (more) details.Add(new("Attendee details", p.Line));
            }
            fields.AddRange(details);
            notable |= details.Count > 0;
            if (ReferenceEquals(master, parent)) notable |= AddLoneOrganizer(fields, organizer, attendees);
            appt.Organizer = organizer;
            appt.Attendees = attendees;
            // Thunderbird writes it for an event whose guests it has told.
            appt.InvitationUtc = DateTime.TryParseExact(PropValue(master, "X-MOZ-RECEIVED-DTSTAMP"), "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime invited) ? invited : null;
            appt.WasSent = string.Equals(PropValue(master, "X-MOZ-SEND-INVITATIONS"), "TRUE", StringComparison.OrdinalIgnoreCase);
        }

        // --- GlobalObjectId (Exchange-cached events only) ---
        // For Exchange/Owl-cached events the id IS the GlobalObjectId, uppercase-hex-encoded
        // (112 chars = 56 bytes, EDK prefix 040000008200E00074C5B7101A82E008).
        // Mozilla UUIDs and CalDAV UIDs do not match; TryDecode returns false and GlobalObjectId stays null.
        if (GlobalObjectIdCodec.TryDecode(master.Id, out var goid, out _))
            appt.GlobalObjectId = goid;

        MeetingOwner.Tell(appt, user ?? new HashSet<string>());
        if (appt.IsCancelled) w.Warn("event-cancelled", $"event '{title}': was cancelled");
        int withoutKept = fields.Count;
        List<string> lines = MicrosoftLines.Take(appt, master.Properties, status, priority, fields);
        // The way back must not make a state of a line that the source does not have.
        if (status == "TENTATIVE") lines.Add("STATUS:TENTATIVE");
        KeptItemValues.Take(appt, master, parent == master ? null : parent, PropValue(master, "TRANSP"), cls, fields);
        notable |= fields.Count > withoutKept;
        appt.UserFields = fields;
        static string? Name(string? zone) => zone?.StartsWith("BEGIN:", StringComparison.OrdinalIgnoreCase) == true ? null : zone;     // the item has the rules themselves
        appt.Mark = new()
        {
            Uid = master.Id ?? "", Zone = Name(master.EventStartTz), EndZone = Name(master.EventEndTz), SkippedStart = ItemMark.SkippedOf(master.EventStart, master.EventStartTz, isAllDay), SkippedEnd = ItemMark.SkippedOf(master.EventEnd, master.EventEndTz ?? master.EventStartTz, isAllDay), Here = rz.IsFloating || isAllDay ? TimeZoneInfo.Local.Id : null,
            Answered = PrTime.FromMicros(master.AlarmLastAck ?? parent.AlarmLastAck)?.UtcDateTime, Keys = CalendarExtras.UnclearKeys(master.Properties, master.Parameters),
            Alarm = alarm, People = attendeeLines.Select(l => IcalParseSupport.UnfoldIcalLines(l).Trim()).ToList(), Said = [.. CalendarExtras.Said(master.Properties, priority, cls), .. lines, .. CalendarExtras.OwnLine(own)], Kept = KeptItemValues.Marked(appt.Kept),
        };
        if (notable) w.Warn("values-in-user-fields", $"event '{title}': values that Outlook has no field for are in user-defined fields", Reporting.IssueOrigin.Destination);
        return appt;
    }

    // ---------------------------------------------------------------------------
    // Attendee mapping helpers
    // ---------------------------------------------------------------------------

    private static string? Named(ParsedAttendee p) => string.IsNullOrWhiteSpace(p.CommonName) ? null : p.CommonName.Trim();

    private static bool HasAddress(ParsedAttendee p) => IcalLine.Parse(p.Line)?.Value.Trim() is { Length: > 0 } value && !value.Equals("mailto:", StringComparison.OrdinalIgnoreCase);

    // CUTYPE wins (a room is a resource regardless of ROLE); else ROLE; default Required.
    private static AttendeeKind MapKind(string? role, string? cuType)
    {
        string c = (cuType ?? "").Trim().ToUpperInvariant();
        if (c is "ROOM" or "RESOURCE") return AttendeeKind.Resource;
        string r = (role ?? "").Trim().ToUpperInvariant();
        if (r is "OPT-PARTICIPANT" or "NON-PARTICIPANT") return AttendeeKind.Optional;
        return AttendeeKind.Required;
    }

    internal static AppointmentAttendee PersonOf(ParsedAttendee p) => new() { DisplayName = Named(p) ?? p.Email ?? "", Email = p.Email ?? "", Kind = MapKind(p.Role, p.CuType), Response = MapResponse(p.ParticipationStatus, isOrganizer: false) };
    private static AttendeeResponse MapResponse(string? partStat, bool isOrganizer)
    {
        if (isOrganizer) return AttendeeResponse.Organized;
        return (partStat ?? "").Trim().ToUpperInvariant() switch
        {
            "ACCEPTED"     => AttendeeResponse.Accepted,
            "DECLINED"     => AttendeeResponse.Declined,
            "TENTATIVE"    => AttendeeResponse.Tentative,
            "NEEDS-ACTION" => AttendeeResponse.NotResponded,
            _              => AttendeeResponse.None,
        };
    }

    // ---------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------

    private static string? PropValue(RawEvent ev, string key)
    {
        RawProperty? p = ev.Properties.FirstOrDefault(
            x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));
        return p?.Value is { } b ? Encoding.UTF8.GetString(b) : null;
    }

    // ---------------------------------------------------------------------------
    // Recurrence helpers
    // ---------------------------------------------------------------------------

    /// <summary>
    /// Resolves a timezone id string to a <see cref="TimeZoneInfo"/> using the same
    /// rules as <see cref="TimeZoneResolver"/>. A time without a zone is one of this computer. Falls back to UTC when unresolvable.
    /// </summary>
    private static TimeZoneInfo ResolveZone(string? tzId) =>
        TimeZoneResolver.Resolve(tzId) is var found && found.Zone is null && found.IsFloating ? TimeZoneInfo.Local : found.Zone ?? TimeZoneInfo.Utc;

    /// <summary>The moment of a stored time. One without a zone is stored as its clock time.</summary>
    internal static DateTime? Instant(long? micros, string? tz) =>
        PrTime.FromMicros(micros)?.UtcDateTime is not { } time ? null : TimeZoneResolver.Resolve(tz).IsFloating ? LocalToUtc(time, TimeZoneInfo.Local) : time;

    /// <summary>A clock time that the change to summer time skips is moved forward, as Thunderbird does.</summary>
    internal static DateTime LocalToUtc(DateTime clock, TimeZoneInfo zone)
    {
        clock = DateTime.SpecifyKind(clock, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(clock)) return DateTime.SpecifyKind(clock - zone.GetUtcOffset(clock.AddHours(-3)), DateTimeKind.Utc);
        return TimeZoneInfo.ConvertTimeToUtc(clock, zone);
    }

    /// <summary>
    /// Converts a raw EXDATE date/datetime string to a <see cref="RecurrenceInstanceId"/>.
    /// For date-only values (<paramref name="isDateOnly"/>), the local midnight in
    /// <paramref name="tzId"/> is used as the reference point.
    /// </summary>
    // Returns null when the value cannot be parsed, so the caller skips that EXDATE with a warning
    // instead of emitting a default(0001-01-01) date that would break the vendored serializer.
    // internal for direct unit testing (via InternalsVisibleTo).
    internal static RecurrenceInstanceId? ToInstanceId(string value, string? tzId, bool isDateOnly, TimeZoneInfo? own = null)
    {
        var zone = own is not null && own.Id == tzId ? own : ResolveZone(tzId);   // one that only the item knows by this name
        value = value?.Trim() ?? "";   // tolerate whitespace-padded EXDATE tokens

        if (isDateOnly)
        {
            if (DateTime.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date))
            {
                var localMidnight = new DateTime(date.Year, date.Month, date.Day,
                    0, 0, 0, DateTimeKind.Unspecified);
                var utc = LocalToUtc(localMidnight, zone);
                return new RecurrenceInstanceId(utc, localMidnight, tzId, IsDateOnly: true);
            }
            return null;
        }
        else
        {
            // yyyyMMddTHHmmssZ (UTC) or yyyyMMddTHHmmss (local in tzId zone)
            bool isUtc = value.EndsWith("Z", StringComparison.OrdinalIgnoreCase);
            string valueTrimmed = isUtc ? value.TrimEnd('z', 'Z') : value;

            if (DateTime.TryParseExact(valueTrimmed, "yyyyMMddTHHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed))
            {
                DateTime utc, local;
                if (isUtc)
                {
                    utc   = DateTime.SpecifyKind(parsed, DateTimeKind.Utc);
                    local = new DateTime(
                        TimeZoneInfo.ConvertTimeFromUtc(utc, zone).Ticks,
                        DateTimeKind.Unspecified);
                }
                else
                {
                    local = new DateTime(parsed.Year, parsed.Month, parsed.Day,
                        parsed.Hour, parsed.Minute, parsed.Second, DateTimeKind.Unspecified);
                    utc = LocalToUtc(local, zone);
                }
                return new RecurrenceInstanceId(utc, local, tzId, IsDateOnly: false);
            }
            return null;
        }
    }
}
