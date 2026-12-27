// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Text;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;
using Xunit;

namespace Mail2Pst.Core.Tests.Calendar;

/// <summary>
/// Unit tests for <see cref="CalendarEventMapper.Map"/>.
/// All data is synthetic/reserved (example.com, example.org) — no real mail or PII.
/// </summary>
public class CalendarEventMapperTests
{
    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private static long MicrosFor(int year, int month, int day, int hour = 0, int minute = 0) =>
        new DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() * 1000L;

    private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);

    private static RawEventGroup SimpleGroup(Action<RawEvent>? configure = null)
    {
        var ev = new RawEvent
        {
            Id          = "event-example-001@example.com",
            Title       = "Example Event",
            EventStart  = MicrosFor(2026, 7, 10, 14, 0),
            EventStartTz = "UTC",
            EventEnd    = MicrosFor(2026, 7, 10, 15, 0),
            EventEndTz  = "UTC",
            Flags       = 0,
            Priority    = 5,
            Privacy     = null,
            IcalStatus  = null,
        };
        configure?.Invoke(ev);
        return new RawEventGroup { Master = ev };
    }

    // -----------------------------------------------------------------------
    // Group-skip rules
    // -----------------------------------------------------------------------

    [Fact]
    public void NullMaster_ReturnsNullWithOrphanWarning()
    {
        var group = new RawEventGroup(); // Master == null
        var result = CalendarEventMapper.Map(group, out var warnings);

        Assert.Null(result);
        Assert.Single(warnings);
        Assert.Contains("orphan event override (no master) skipped", warnings[0]);
    }

    [Fact]
    public void A_changed_date_of_an_event_without_a_rule_is_an_appointment_too()
    {
        var group = SimpleGroup(e => e.Title = "Weekly Standup");
        group.Overrides.Add(new RawEvent { Id = "e1@example.com", Title = "Other", RecurrenceId = MicrosFor(2026, 8, 1, 9, 0), RecurrenceIdTz = "UTC", EventStart = MicrosFor(2026, 8, 1, 9, 0), EventStartTz = "UTC" });

        var result = CalendarEventMapper.Map(group, out _)!;

        Assert.Equal((null, "Other"), (result.Recurrence, Assert.Single(result.Others).Subject));
    }

    [Fact]
    public void MasterWithRecurrenceLine_MapsRecurrenceSpec()
    {
        // RRULE:FREQ=DAILY — always mappable; result should have Recurrence set.
        var group = SimpleGroup(e =>
        {
            e.Title = "Daily Sync";
            e.Recurrence.Add(new RawSideText("RRULE:FREQ=DAILY"));
        });
        var result = CalendarEventMapper.Map(group, out var warnings);

        Assert.NotNull(result);
        Assert.NotNull(result!.Recurrence);
        Assert.Equal(RecurrenceFrequency.Daily, result.Recurrence!.Frequency);
        Assert.Empty(warnings);
    }

    [Fact]
    public void MasterWithRecurrenceIdSet_BecomesAnEventOfItsOwnWithWarning()
    {
        var group = SimpleGroup(e =>
        {
            e.RecurrenceId = MicrosFor(2026, 7, 10);
        });
        var result = CalendarEventMapper.Map(group, out var warnings);

        Assert.NotNull(result);
        Assert.Equal("event-misgrouped-override", Assert.Single(warnings.Classified()).Code);
    }

    // -----------------------------------------------------------------------
    // Flat timed event with resolved timezone
    // -----------------------------------------------------------------------

    [Fact]
    public void FlatTimedEvent_ResolvedTimezone_MapsFieldsCorrectly()
    {
        var startMicros = MicrosFor(2026, 7, 10, 12, 0);
        var endMicros   = MicrosFor(2026, 7, 10, 13, 0);

        var group = SimpleGroup(e =>
        {
            e.Id           = "flat-event-001@example.com";
            e.Title        = "Team Meeting";
            e.EventStart   = startMicros;
            e.EventStartTz = "UTC";
            e.EventEnd     = endMicros;
            e.EventEndTz   = "UTC";
            e.Flags        = 0;
            e.Properties.Add(new RawProperty("DESCRIPTION", Utf8("Meeting agenda."), null, null));
            e.Properties.Add(new RawProperty("LOCATION",    Utf8("Room 101"),         null, null));
        });

        var appt = CalendarEventMapper.Map(group, out var warnings);

        Assert.NotNull(appt);
        Assert.Empty(warnings);
        Assert.Equal("flat-event-001@example.com", appt.SourceId);
        Assert.Equal("Team Meeting", appt.Subject);
        Assert.Equal("Meeting agenda.", appt.Body);
        Assert.Equal("Room 101", appt.Location);
        Assert.False(appt.IsAllDay);
        Assert.NotNull(appt.TimeZone);
        Assert.Equal(TimeZoneInfo.Utc, appt.TimeZone);
        Assert.Equal(new DateTime(2026, 7, 10, 12, 0, 0, DateTimeKind.Utc), appt.StartUtc);
        Assert.Equal(new DateTime(2026, 7, 10, 13, 0, 0, DateTimeKind.Utc), appt.EndUtc);
    }

    // -----------------------------------------------------------------------
    // Timed event with floating/unresolved timezone → TimeZone=null + warn
    // -----------------------------------------------------------------------

    // Outlook gives such an event of an iCalendar file the zone of the computer too (native control Import1).
    [Theory]
    [InlineData("floating", 1)]
    [InlineData("", 1)]
    [InlineData("(no TZ description)", 2)]
    public void An_event_without_a_time_zone_keeps_its_clock_time_on_this_computer(string tz, int count)
    {
        var group = SimpleGroup(e =>
        {
            e.EventStart = MicrosFor(2027, 4, 3, 9, 0); e.EventStartTz = tz;
            e.EventEnd = MicrosFor(2027, 4, 3, 10, 0); e.EventEndTz = tz;
        });

        AppointmentRecord appt = CalendarEventMapper.Map(group, out var warnings)!;

        Assert.Equal(new DateTime(2027, 4, 3, 9, 0, 0), TimeZoneInfo.ConvertTimeFromUtc(appt.StartUtc, TimeZoneInfo.Local));
        Assert.Equal(new DateTime(2027, 4, 3, 10, 0, 0), TimeZoneInfo.ConvertTimeFromUtc(appt.EndUtc, TimeZoneInfo.Local));
        Assert.Same(TimeZoneInfo.Local, appt.TimeZone);
        Assert.Equal(count, warnings.Count);
        Assert.Contains(warnings.Classified(), w => w is { Code: "event-floating-time", Origin: Mail2Pst.Core.Reporting.IssueOrigin.Destination });
    }

    [Fact]
    public void The_time_zone_of_the_end_is_kept()
    {
        var group = SimpleGroup(e => { e.EventStartTz = "America/New_York"; e.EventEndTz = "Asia/Tokyo"; });
        Assert.Equal("Asia/Tokyo", CalendarEventMapper.Map(group, out _)!.EndTimeZoneId);
    }

    [Fact]
    public void A_deleted_date_may_have_a_time_that_the_clock_skips()
    {
        var id = CalendarEventMapper.ToInstanceId("20260329T023000", "Europe/Berlin", false)!;
        Assert.Equal(new DateTime(2026, 3, 29, 1, 30, 0), id.OriginalStartUtc);
        Assert.Equal(new DateTime(2026, 9, 6, 4, 0, 0), CalendarEventMapper.ToInstanceId("20260906", "America/Santiago", true)!.OriginalStartUtc);
    }

    /// <summary>The series is at 02:30 each day. On 29 March 2026 that time does not exist in Berlin, and Thunderbird shows 03:30.</summary>
    [Theory]
    [InlineData("EXDATE;TZID=Europe/Berlin:20260329T023000")] [InlineData("EXDATE:20260329T013000Z")] [InlineData("EXDATE;TZID=Europe/Copenhagen:20260329T023000")] [InlineData(null)]
    public void A_date_whose_time_the_clock_skips_can_be_deleted_or_changed(string? line)
    {
        var group = SimpleGroup(e => { e.EventStart = MicrosFor(2026, 3, 27, 1, 30); e.EventEnd = MicrosFor(2026, 3, 27, 2); e.EventStartTz = e.EventEndTz = "Europe/Berlin"; e.Recurrence.Add(new("RRULE:FREQ=DAILY;COUNT=5")); });
        if (line is not null) group.Master!.Recurrence.Add(new(line));
        else group.Overrides.Add(new RawEvent { Id = group.Master!.Id, Title = "Changed", RecurrenceId = MicrosFor(2026, 3, 29, 1, 30), RecurrenceIdTz = "Europe/Berlin", EventStart = MicrosFor(2026, 3, 29, 9), EventEnd = MicrosFor(2026, 3, 29, 10), EventStartTz = "Europe/Berlin", EventEndTz = "Europe/Berlin" });
        AppointmentRecord a = CalendarEventMapper.Map(group, out _)!;
        Assert.Empty(a.Others);
        var id = line is null ? Assert.Single(a.Exceptions).OriginalInstance : Assert.Single(a.DeletedOccurrences);
        Assert.Equal((new DateTime(2026, 3, 29, 2, 30, 0), new DateTime(2026, 3, 29, 1, 30, 0)), (id.OriginalStartLocal, id.OriginalStartUtc));
    }

    /// <summary>The first date is deleted and the second is on the day whose 02:30 does not exist. The later ones are still at 02:30.</summary>
    [Theory]
    [InlineData("RRULE:FREQ=WEEKLY")] [InlineData("RRULE:FREQ=WEEKLY;COUNT=5")]
    public void A_series_does_not_begin_at_an_hour_that_the_clock_skips(string rule)
    {
        var group = SimpleGroup(e => { e.EventStart = MicrosFor(2026, 3, 22, 1, 30); e.EventEnd = MicrosFor(2026, 3, 22, 2); e.EventStartTz = e.EventEndTz = "Europe/Berlin"; e.Recurrence.Add(new(rule)); e.Recurrence.Add(new("EXDATE:20260322T013000Z")); });
        AppointmentRecord a = CalendarEventMapper.Map(group, out _)!;
        var items = a.Others.Prepend(a).OrderBy(i => i.StartUtc).ToList();
        Assert.Equal(new[] { new DateTime(2026, 3, 29, 1, 30, 0), new DateTime(2026, 4, 5, 0, 30, 0) }, items.Select(i => i.StartUtc));
        Assert.Equal(new[] { false, true }, items.Select(i => i.Recurrence is not null));
        Assert.Empty(Mail2Pst.Core.Writing.ItemInventory.Missing(group, items, new HashSet<string>()));
    }

    [Fact]
    public void A_whole_day_may_begin_without_midnight()
    {
        var group = SimpleGroup(e => { e.Flags = 8; e.EventStart = MicrosFor(2026, 9, 6, 4); e.EventEnd = MicrosFor(2026, 9, 7, 3); e.EventStartTz = e.EventEndTz = "America/Santiago"; });
        AppointmentRecord a = CalendarEventMapper.Map(group, out _)!;
        Assert.Equal((new DateTime(2026, 9, 6, 4, 0, 0), new DateTime(2026, 9, 7, 3, 0, 0), true), (a.StartUtc, a.EndUtc, a.IsAllDay));
    }

    [Fact]
    public void A_clock_time_that_does_not_exist_moves_forward()
    {
        TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");
        Assert.Equal(new DateTime(2027, 3, 28, 1, 30, 0), CalendarEventMapper.LocalToUtc(new DateTime(2027, 3, 28, 2, 30, 0), zone));
    }

    // -----------------------------------------------------------------------
    // All-day event with timezone
    // -----------------------------------------------------------------------

    [Fact]
    public void AllDayEvent_ResolvedTimezone_IsAllDayTrueAndMidnightBoundaries()
    {
        // 2026-07-15 as an all-day event in UTC
        // UTC midnight = 2026-07-15T00:00:00Z
        var startMicros = MicrosFor(2026, 7, 15, 0, 0);
        var endMicros   = MicrosFor(2026, 7, 16, 0, 0);

        var group = SimpleGroup(e =>
        {
            e.Title        = "Company Holiday";
            e.Flags        = 8; // EVENT_ALLDAY
            e.EventStart   = startMicros;
            e.EventStartTz = "UTC";
            e.EventEnd     = endMicros;
            e.EventEndTz   = "UTC";
        });

        var appt = CalendarEventMapper.Map(group, out var warnings);

        Assert.NotNull(appt);
        Assert.True(appt.IsAllDay);
        Assert.NotNull(appt.TimeZone);
        Assert.Equal(new DateTime(2026, 7, 15, 0, 0, 0, DateTimeKind.Utc), appt.StartUtc);
        Assert.Equal(new DateTime(2026, 7, 16, 0, 0, 0, DateTimeKind.Utc), appt.EndUtc);
    }

    [Fact]
    public void EventWithPropertiesFlagButNotAllDayBit_IsTimedNotAllDay()
    {
        // Regression (real Thunderbird data): Mozilla flags bit 4 = HAS_PROPERTIES,
        // bit 8 = EVENT_ALLDAY. Nearly every real event has HAS_PROPERTIES set
        // (DESCRIPTION/LOCATION live in cal_properties), so a timed event routinely
        // arrives with (flags & 4) != 0. All-day detection must key on bit 8 only —
        // otherwise every event renders as all-day in Outlook.
        var group = SimpleGroup(e =>
        {
            e.Title        = "Team Standup";
            e.Flags        = 4 | 16 | 256; // HAS_PROPERTIES | HAS_RECURRENCE | HAS_ALARMS, NOT EVENT_ALLDAY
            e.EventStart   = MicrosFor(2026, 7, 13, 9, 0);
            e.EventStartTz = "UTC";
            e.EventEnd     = MicrosFor(2026, 7, 13, 9, 15);
            e.EventEndTz   = "UTC";
        });

        var appt = CalendarEventMapper.Map(group, out _);

        Assert.NotNull(appt);
        Assert.False(appt!.IsAllDay);
        // Timed boundaries preserved (not snapped to midnight).
        Assert.Equal(new DateTime(2026, 7, 13, 9, 0, 0, DateTimeKind.Utc), appt.StartUtc);
        Assert.Equal(new DateTime(2026, 7, 13, 9, 15, 0, DateTimeKind.Utc), appt.EndUtc);
    }

    [Fact]
    public void EventWithAllDayBitSet_IsAllDay()
    {
        // The genuine all-day flag is bit 8 (EVENT_ALLDAY), here OR'd with HAS_PROPERTIES.
        var group = SimpleGroup(e =>
        {
            e.Title        = "Company Anniversary";
            e.Flags        = 8 | 4; // EVENT_ALLDAY | HAS_PROPERTIES
            e.EventStart   = MicrosFor(2026, 7, 15, 0, 0);
            e.EventStartTz = "UTC";
            e.EventEnd     = MicrosFor(2026, 7, 16, 0, 0);
            e.EventEndTz   = "UTC";
        });

        var appt = CalendarEventMapper.Map(group, out _);

        Assert.NotNull(appt);
        Assert.True(appt!.IsAllDay);
    }

    [Fact]
    public void AllDayEvent_EndEqualStart_EndSetToOneDayLater()
    {
        var startMicros = MicrosFor(2026, 7, 15, 0, 0);

        var group = SimpleGroup(e =>
        {
            e.Title        = "Single Day Holiday";
            e.Flags        = 8;
            e.EventStart   = startMicros;
            e.EventStartTz = "UTC";
            e.EventEnd     = startMicros; // same as start
            e.EventEndTz   = "UTC";
        });

        var appt = CalendarEventMapper.Map(group, out var warnings);

        Assert.NotNull(appt);
        Assert.True(appt.IsAllDay);
        Assert.Equal(new DateTime(2026, 7, 15, 0, 0, 0, DateTimeKind.Utc), appt.StartUtc);
        Assert.Equal(new DateTime(2026, 7, 16, 0, 0, 0, DateTimeKind.Utc), appt.EndUtc);
    }

    [Fact]
    public void AllDayEvent_NullEventStart_UsesSentinelDateAndWarns()
    {
        // All-day event where EventStart is null → must not use DateTime.UtcNow
        // (non-deterministic). Should fall back to default(DateTime) and warn.
        var group = SimpleGroup(e =>
        {
            e.Title        = "Sentinel Holiday";
            e.Flags        = 8; // EVENT_ALLDAY
            e.EventStart   = null;
            e.EventStartTz = "UTC";
            e.EventEnd     = null;
            e.EventEndTz   = "UTC";
        });

        var appt1 = CalendarEventMapper.Map(group, out var warnings1);
        var appt2 = CalendarEventMapper.Map(group, out var warnings2);

        Assert.NotNull(appt1);
        Assert.True(appt1.IsAllDay);

        // Sentinel date — default(DateTime) round-tripped through UTC midnight
        Assert.Equal(default(DateTime), appt1.StartUtc);

        // Warning emitted for missing start
        Assert.Contains(warnings1, w => w.Contains("missing start"));

        // Deterministic: two calls produce identical output
        Assert.Equal(appt1.StartUtc, appt2.StartUtc);
        Assert.Equal(warnings1.Count, warnings2.Count);
    }

    [Fact]
    public void AllDayEvent_NoEndDate_EndUtcIsExactly24hAfterStartUtc()
    {
        // Non-DST zone (UTC): all-day with null end → EndUtc − StartUtc must equal exactly 24 h.
        var startMicros = MicrosFor(2026, 7, 15, 0, 0);

        var group = SimpleGroup(e =>
        {
            e.Title        = "Exact Day Event";
            e.Flags        = 8; // EVENT_ALLDAY
            e.EventStart   = startMicros;
            e.EventStartTz = "UTC";
            e.EventEnd     = null; // missing end → fallback to one-day boundary
            e.EventEndTz   = "UTC";
        });

        var appt = CalendarEventMapper.Map(group, out _);

        Assert.NotNull(appt);
        Assert.True(appt.IsAllDay);
        Assert.Equal(TimeSpan.FromHours(24), appt.EndUtc - appt.StartUtc);
    }

    // -----------------------------------------------------------------------
    // Floating all-day event → anchored to LOCAL zone (local-midnight-in-UTC)
    // -----------------------------------------------------------------------

    [Fact]
    public void AllDayEvent_FloatingTimezone_AnchorsToLocalMidnightInUtc()
    {
        // Regression (real Thunderbird all-day events are floating): a floating all-day event must
        // anchor midnight to the machine LOCAL zone (local-midnight-in-UTC) and carry that zone —
        // NOT UTC. Anchoring to UTC makes the event straddle two calendar days for any viewer east
        // of UTC (e.g. a UTC+2 viewer sees a one-day event span both days).
        var group = SimpleGroup(e =>
        {
            e.Title        = "Company Holiday";
            e.Flags        = 8 | 4;                       // EVENT_ALLDAY | HAS_PROPERTIES
            e.EventStart   = MicrosFor(2026, 7, 1, 0, 0); // floating wall-clock July 1 00:00
            e.EventStartTz = "floating";
            e.EventEnd     = MicrosFor(2026, 7, 2, 0, 0);
            e.EventEndTz   = "floating";
        });

        var appt = CalendarEventMapper.Map(group, out var warnings);

        Assert.NotNull(appt);
        Assert.True(appt!.IsAllDay);
        Assert.Equal(TimeZoneInfo.Local, appt.TimeZone);

        // local-midnight-in-UTC for July 1 / July 2 — deterministic on any machine (incl. UTC CI,
        // where Local == UTC so this reduces to UTC midnight).
        var expStart = TimeZoneInfo.ConvertTimeToUtc(new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Unspecified), TimeZoneInfo.Local);
        var expEnd   = TimeZoneInfo.ConvertTimeToUtc(new DateTime(2026, 7, 2, 0, 0, 0, DateTimeKind.Unspecified), TimeZoneInfo.Local);
        Assert.Equal(expStart, appt.StartUtc);
        Assert.Equal(expEnd, appt.EndUtc);
        // Genuine floating is normal → no warning.
        Assert.Empty(warnings);
    }

    // -----------------------------------------------------------------------
    // All-day event with unresolved (bogus) timezone → LOCAL anchor + resolver warn
    // -----------------------------------------------------------------------

    [Fact]
    public void AllDayEvent_UnresolvedTimezone_AnchorsToLocalAndWarns()
    {
        var startMicros = MicrosFor(2026, 7, 15, 0, 0);
        var endMicros   = MicrosFor(2026, 7, 16, 0, 0);

        var group = SimpleGroup(e =>
        {
            e.Title        = "Holiday";
            e.Flags        = 8;
            e.EventStart   = startMicros;
            e.EventStartTz = "Unknown/Bogus_Timezone_99";
            e.EventEnd     = endMicros;
            e.EventEndTz   = "Unknown/Bogus_Timezone_99";
        });

        var appt = CalendarEventMapper.Map(group, out var warnings);

        Assert.NotNull(appt);
        Assert.True(appt.IsAllDay);
        // Unresolvable zone → anchored to LOCAL (same policy as floating), never straddles days.
        Assert.Equal(TimeZoneInfo.Local, appt.TimeZone);
        // The resolver still surfaces the lost zone.
        Assert.True(warnings.Count > 0, "Expected a warning for unresolved timezone");
        Assert.Contains("unresolved", string.Join(" ", warnings), StringComparison.OrdinalIgnoreCase);
    }

    // -----------------------------------------------------------------------
    // EndUtc < StartUtc → warn + clamp
    // -----------------------------------------------------------------------

    [Fact]
    public void TimedEvent_EndPrecedesStart_ClampsEndToStart()
    {
        var startMicros = MicrosFor(2026, 7, 10, 14, 0);
        var endMicros   = MicrosFor(2026, 7, 10, 13, 0); // before start

        var group = SimpleGroup(e =>
        {
            e.Title      = "Bad Times Event";
            e.EventStart = startMicros;
            e.EventEnd   = endMicros;
        });

        var appt = CalendarEventMapper.Map(group, out var warnings);

        Assert.NotNull(appt);
        Assert.Equal(appt.StartUtc, appt.EndUtc);
        Assert.True(warnings.Count > 0);
        Assert.Contains("end precedes start", warnings[0]);
    }

    // -----------------------------------------------------------------------
    // Zero-length event → warn (allowed)
    // -----------------------------------------------------------------------

    [Fact]
    public void TimedEvent_ZeroLength_IsKept()
    {
        var startMicros = MicrosFor(2026, 7, 10, 14, 0);

        var group = SimpleGroup(e =>
        {
            e.Title      = "Zero Length";
            e.EventStart = startMicros;
            e.EventEnd   = startMicros; // same as start
        });

        var appt = CalendarEventMapper.Map(group, out var warnings);

        Assert.NotNull(appt);
        Assert.Equal(appt.StartUtc, appt.EndUtc);
        Assert.Empty(warnings);
    }

    // -----------------------------------------------------------------------
    // BusyStatus precedence
    // -----------------------------------------------------------------------

    [Fact]
    public void BusyStatus_Tentative_Returns1()
    {
        var group = SimpleGroup(e =>
        {
            e.IcalStatus = "TENTATIVE";
            e.Properties.Add(new RawProperty("TRANSP", Utf8("OPAQUE"), null, null));
        });
        var appt = CalendarEventMapper.Map(group, out _);

        Assert.NotNull(appt);
        Assert.Equal(1, appt.BusyStatus);
    }

    [Fact]
    public void BusyStatus_TranspTransparent_NoStatus_Returns0()
    {
        var group = SimpleGroup(e =>
        {
            e.IcalStatus = null;
            e.Properties.Add(new RawProperty("TRANSP", Utf8("TRANSPARENT"), null, null));
        });
        var appt = CalendarEventMapper.Map(group, out _);

        Assert.NotNull(appt);
        Assert.Equal(0, appt.BusyStatus);
    }

    [Fact]
    public void BusyStatus_Default_TimedEvent_Returns2()
    {
        var group = SimpleGroup(e =>
        {
            e.IcalStatus = null;
            // no TRANSP property; Flags=0 → timed event
        });
        var appt = CalendarEventMapper.Map(group, out _);

        Assert.NotNull(appt);
        Assert.Equal(2, appt.BusyStatus);
    }

    [Fact]
    public void BusyStatus_AllDay_OpaqueTransp_Returns2_Busy()
    {
        // All-day event WITH explicit TRANSP=OPAQUE → Busy (2); explicit wins over all-day default.
        var group = SimpleGroup(e =>
        {
            e.Flags        = 8; // EVENT_ALLDAY
            e.EventStartTz = "UTC";
            e.IcalStatus   = null;
            e.Properties.Add(new RawProperty("TRANSP", Utf8("OPAQUE"), null, null));
        });
        var appt = CalendarEventMapper.Map(group, out _);

        Assert.NotNull(appt);
        Assert.True(appt.IsAllDay);
        Assert.Equal(2, appt.BusyStatus);
    }

    // -----------------------------------------------------------------------
    // Sensitivity / Privacy
    // -----------------------------------------------------------------------

    [Fact]
    public void Privacy_Private_Sensitivity2()
    {
        var group = SimpleGroup(e => e.Privacy = "PRIVATE");
        var appt = CalendarEventMapper.Map(group, out _);

        Assert.NotNull(appt);
        Assert.Equal(2, appt.Sensitivity);
    }

    // -----------------------------------------------------------------------
    // ALTREP HTML body
    // -----------------------------------------------------------------------

    [Fact]
    public void Altrep_DataUriPercentEncoded_SetsBodyHtml()
    {
        // data:text/html;charset=utf-8,<b>Hello</b>  (percent-encoded)
        var htmlEncoded = Uri.EscapeDataString("<b>Hello</b>");
        var dataUri = $"data:text/html;charset=utf-8,{htmlEncoded}";

        var group = SimpleGroup(e =>
        {
            e.Parameters.Add(new RawParameter("DESCRIPTION", "ALTREP", dataUri, null, null));
        });

        var appt = CalendarEventMapper.Map(group, out _);

        Assert.NotNull(appt);
        Assert.Equal("<b>Hello</b>", appt.BodyHtml);
    }

    [Fact]
    public void Altrep_DataUriBase64_SetsBodyHtml()
    {
        var html = "<p>Test</p>";
        var b64  = Convert.ToBase64String(Encoding.UTF8.GetBytes(html));
        var dataUri = $"data:text/html;base64,{b64}";

        var group = SimpleGroup(e =>
        {
            e.Parameters.Add(new RawParameter("DESCRIPTION", "ALTREP", dataUri, null, null));
        });

        var appt = CalendarEventMapper.Map(group, out _);

        Assert.NotNull(appt);
        Assert.Equal("<p>Test</p>", appt.BodyHtml);
    }

    // -----------------------------------------------------------------------
    // Categories
    // -----------------------------------------------------------------------

    [Fact]
    public void Categories_EscapedComma_SplitCorrectly()
    {
        var group = SimpleGroup(e =>
            e.Properties.Add(new RawProperty("CATEGORIES", Utf8(@"A\,B,C"), null, null)));
        var appt = CalendarEventMapper.Map(group, out _);

        Assert.NotNull(appt);
        Assert.Equal(2, appt.Categories.Count);
        Assert.Equal("A\u201aB", appt.Categories[0]);     // Outlook would divide the name at a comma
        Assert.Equal("C",   appt.Categories[1]);
    }

    [Fact]
    public void Categories_XMozPrefixed_Dropped()
    {
        var group = SimpleGroup(e =>
            e.Properties.Add(new RawProperty("CATEGORIES", Utf8("Work,X-MOZ-SNOOZE-TIME,Home"), null, null)));
        var appt = CalendarEventMapper.Map(group, out _);

        Assert.NotNull(appt);
        Assert.Equal(2, appt.Categories.Count);
        Assert.Equal("Work", appt.Categories[0]);
        Assert.Equal("Home", appt.Categories[1]);
    }

    // -----------------------------------------------------------------------
    // VALARM -PT15M → ReminderSet + ReminderMinutesBefore=15
    // -----------------------------------------------------------------------

    [Fact]
    public void Alarm_NegativeTrigger_SetsReminderMinutesBefore()
    {
        var group = SimpleGroup(e =>
        {
            e.Alarms.Add(new RawSideText(
                "BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-PT15M\r\nEND:VALARM"));
        });

        var appt = CalendarEventMapper.Map(group, out var warnings);

        Assert.NotNull(appt);
        Assert.True(appt.ReminderSet);
        Assert.Equal(15, appt.ReminderMinutesBefore);
        Assert.Empty(warnings);
    }

    /// <summary>
    /// Should-fix (SF-A): a malformed EXDATE value must be skipped (null), not coerced to
    /// default(0001-01-01) which would feed the vendored serializer an invalid date; whitespace around a
    /// valid value must be trimmed.
    /// </summary>
    [Fact]
    public void ToInstanceId_malformed_returns_null_and_trims_whitespace()
    {
        Assert.Null(CalendarEventMapper.ToInstanceId("notadate", "UTC", isDateOnly: true));

        var ok = CalendarEventMapper.ToInstanceId("  20260708  ", "UTC", isDateOnly: true);
        Assert.NotNull(ok);
        Assert.Equal(new DateTime(2026, 7, 8), ok!.OriginalStartLocal.Date);
    }

    /// <summary>
    /// Mutation-coverage (Stryker): a resolved-zone (non-floating) all-day event must anchor its start to
    /// LOCAL midnight in that zone, not read the raw UTC instant's date. For an all-day event stored as
    /// 2026-07-09 17:00 UTC with tz=Asia/Bangkok (= Jul 10 00:00 local), StartUtc must be Jul 9 17:00 UTC.
    /// Kills the `allDayFloating ? rawUtc.Date : ConvertTimeFromUtc(...)` conditional mutations.
    /// </summary>
    [Fact]
    public void AllDay_resolved_zone_anchors_start_to_local_midnight()
    {
        var group = SimpleGroup(e =>
        {
            e.Flags        = 8; // EVENT_ALLDAY
            e.EventStart   = MicrosFor(2026, 7, 9, 17, 0);   // Jul 10 00:00 Asia/Bangkok (UTC+7)
            e.EventStartTz = "Asia/Bangkok";
            e.EventEnd     = MicrosFor(2026, 7, 10, 17, 0);  // next day
            e.EventEndTz   = "Asia/Bangkok";
        });

        var appt = CalendarEventMapper.Map(group, out _);

        Assert.NotNull(appt);
        Assert.True(appt!.IsAllDay);
        Assert.Equal(new DateTime(2026, 7, 9, 17, 0, 0, DateTimeKind.Utc), appt.StartUtc);
    }

    // -----------------------------------------------------------------------
    // Recurrence (PR7a Task 2)
    // -----------------------------------------------------------------------

    [Fact]
    public void Daily_rrule_maps_spec_and_iana_id()
    {
        // RRULE:FREQ=DAILY with IANA tz — spec must be non-null, IANA id must pass through.
        var group = SimpleGroup(e =>
        {
            e.Title        = "Daily Standup";
            e.EventStartTz = "Europe/Copenhagen";
            e.EventEndTz   = "Europe/Copenhagen";
            e.Recurrence.Add(new RawSideText("RRULE:FREQ=DAILY"));
        });

        var appt = CalendarEventMapper.Map(group, out _);

        Assert.NotNull(appt);
        Assert.NotNull(appt!.Recurrence);
        Assert.Equal(RecurrenceFrequency.Daily, appt.Recurrence!.Frequency);
        Assert.Equal("Europe/Copenhagen", appt.OriginatingTimeZoneId);
    }

    [Fact]
    public void Monthly_bysetpos_becomes_the_last_monday()
    {
        var group = SimpleGroup(e => { e.EventStart = MicrosFor(2026, 7, 27, 14, 0); e.EventEnd = MicrosFor(2026, 7, 27, 15, 0); e.Recurrence.Add(new RawSideText("RRULE:FREQ=MONTHLY;BYDAY=MO;BYSETPOS=-1")); });

        RecurrenceSpec spec = CalendarEventMapper.Map(group, out var warnings)!.Recurrence!;

        Assert.Equal((RecurrenceFrequency.MonthlyNth, -1, DayOfWeek.Monday), (spec.Frequency, spec.NthOccurrence!.Value, Assert.Single(spec.DaysOfWeek)));
        Assert.Empty(warnings);
    }

    [Fact]
    public void Monthly_byday_without_offset_is_every_monday()
    {
        var group = SimpleGroup(e => { e.EventStart = MicrosFor(2026, 7, 6, 14, 0); e.EventEnd = MicrosFor(2026, 7, 6, 15, 0); e.Recurrence.Add(new RawSideText("RRULE:FREQ=MONTHLY;BYDAY=MO")); });

        var appt = CalendarEventMapper.Map(group, out var warnings)!;

        Assert.Equal((RecurrenceFrequency.Weekly, RecurrenceEndKind.NoEnd), (appt.Recurrence!.Frequency, appt.Recurrence.EndKind));
        Assert.Empty(warnings);
    }

    [Fact]
    public void AllDay_weekly_recurrence_maps_local_midnight()
    {
        // All-day weekly event (Mon) — spec frequency, BYDAY, and EndKind must be correct.
        var group = SimpleGroup(e =>
        {
            e.Title        = "Weekly Review";
            e.Flags        = 8; // EVENT_ALLDAY
            e.EventStart   = MicrosFor(2026, 7, 13, 0, 0); // Monday 2026-07-13
            e.EventEnd     = MicrosFor(2026, 7, 14, 0, 0);
            e.EventStartTz = "UTC";
            e.EventEndTz   = "UTC";
            e.Recurrence.Add(new RawSideText("RRULE:FREQ=WEEKLY;BYDAY=MO;COUNT=4"));
        });

        var appt = CalendarEventMapper.Map(group, out var warnings);

        Assert.NotNull(appt);
        Assert.True(appt!.IsAllDay);
        Assert.NotNull(appt.Recurrence);
        Assert.Equal(RecurrenceFrequency.Weekly, appt.Recurrence!.Frequency);
        Assert.Contains(DayOfWeek.Monday, appt.Recurrence.DaysOfWeek);
        Assert.Equal(RecurrenceEndKind.Count, appt.Recurrence.EndKind);
        Assert.Equal(4, appt.Recurrence.Count);
        Assert.Empty(warnings);
    }

    [Fact]
    public void A_date_taken_out_without_a_time_takes_out_that_day_of_the_event()
    {
        var group = SimpleGroup(e =>
        {
            e.EventStart = MicrosFor(2026, 7, 6, 14, 0); e.EventEnd = MicrosFor(2026, 7, 6, 15, 0);
            e.Recurrence.Add(new RawSideText("RRULE:FREQ=WEEKLY;BYDAY=MO"));
            e.Recurrence.Add(new RawSideText("EXDATE;TZID=Asia/Bangkok;VALUE=DATE:20260713"));
        });
        Assert.Equal(new DateTime(2026, 7, 13, 14, 0, 0, DateTimeKind.Utc), Assert.Single(CalendarEventMapper.Map(group, out _)!.DeletedOccurrences).OriginalStartUtc);
    }

    // Each changed date is a whole event in the database of Thunderbird (asked in 162: a field it lacks shows as empty).
    private static RawEventGroup Series(Action<RawEvent> change, Action<RawEvent>? master = null)
    {
        var group = SimpleGroup(e => { e.Title = "Daily"; e.EventStart = MicrosFor(2026, 7, 6, 14, 0); e.EventEnd = MicrosFor(2026, 7, 6, 15, 0); e.Recurrence.Add(new RawSideText("RRULE:FREQ=DAILY")); master?.Invoke(e); });
        RawEvent m = group.Master!;
        var one = new RawEvent
        {
            Id = m.Id, Title = m.Title, RecurrenceId = MicrosFor(2026, 7, 11, 14, 0), RecurrenceIdTz = "UTC", EventStart = MicrosFor(2026, 7, 11, 14, 0), EventStartTz = "UTC",
            EventEnd = MicrosFor(2026, 7, 11, 15, 0), EventEndTz = "UTC", Privacy = m.Privacy, Properties = m.Properties.ToList(), Alarms = m.Alarms.ToList(), Attachments = m.Attachments.ToList(),
        };
        change(one); group.Overrides.Add(one);
        return group;
    }
    private static RawProperty Prop(string key, string value) => new(key, Utf8(value), null, null);

    [Fact]
    public void A_changed_date_keeps_its_own_text_reminder_place_and_length()
    {
        var group = Series(o =>
        {
            o.Properties.RemoveAll(p => p.Key is "DESCRIPTION" or "LOCATION"); o.Properties.Add(Prop("DESCRIPTION", "Other text"));
            o.Alarms.Clear(); o.Alarms.Add(new RawSideText("BEGIN:VALARM\r\nTRIGGER:-PT10M\r\nEND:VALARM")); o.EventEnd = MicrosFor(2026, 7, 11, 17, 0);
        }, m => { m.Properties.Add(Prop("LOCATION", "Room")); m.Properties.Add(Prop("DESCRIPTION", "Text")); });

        var appt = CalendarEventMapper.Map(group, out var warnings)!;

        AppointmentException x = Assert.Single(appt.Exceptions);
        Assert.Equal(("Other text", "", true, 10, (string?)null, (int?)null), (x.Body, x.Location, x.ReminderSet, x.ReminderMinutesBefore, x.Subject, x.BusyStatus));
        Assert.Equal(new DateTime(2026, 7, 11, 17, 0, 0, DateTimeKind.Utc), x.NewEndUtc);
        Assert.Empty(appt.Others);
        Assert.Empty(warnings);
    }

    [Fact]
    public void A_changed_date_without_a_reminder_has_none()
    {
        var group = Series(o => o.Alarms.Clear(), m => { m.Alarms.Clear(); m.Alarms.Add(new RawSideText("BEGIN:VALARM\r\nTRIGGER:-PT10M\r\nEND:VALARM")); });
        Assert.False(Assert.Single(CalendarEventMapper.Map(group, out _)!.Exceptions).ReminderSet);
    }

    // Outlook refuses another category or privacy for one date of a series (native control Items5).
    [Theory]
    [InlineData("category")]
    [InlineData("private")]
    public void A_date_that_Outlook_cannot_change_in_the_series_becomes_its_own_appointment(string what)
    {
        var group = Series(o =>
        {
            o.Title = "Changed";
            if (what == "category") o.Properties.Add(Prop("CATEGORIES", "Work"));
            if (what == "private") o.Privacy = "PRIVATE";
        });

        var appt = CalendarEventMapper.Map(group, out var warnings)!;

        Assert.Empty(appt.Exceptions);
        Assert.Equal(new DateTime(2026, 7, 11, 14, 0, 0, DateTimeKind.Utc), Assert.Single(appt.DeletedOccurrences).OriginalStartUtc);
        AppointmentRecord one = Assert.Single(appt.Others);
        Assert.Equal(("Changed", new DateTime(2026, 7, 11, 14, 0, 0, DateTimeKind.Utc), (RecurrenceSpec?)null), (one.Subject, one.StartUtc, one.Recurrence));
        Assert.Equal((what == "category", what == "private" ? 2 : 0), (one.Categories.Contains("Work"), one.Sensitivity));
        Assert.Contains(warnings.Classified(), w => w is { Code: "occurrence-separate", Origin: Mail2Pst.Core.Reporting.IssueOrigin.Destination });
    }

    [Fact]
    public void A_changed_date_outside_the_rule_is_shown_too_and_an_excluded_one_is_not()
    {
        var group = Series(o => { o.Title = "Extra"; o.RecurrenceId = MicrosFor(2026, 7, 11, 9, 0); });
        Assert.Equal("Extra", Assert.Single(CalendarEventMapper.Map(group, out _)!.Others).Subject);

        group = Series(o => o.Title = "Gone", m => m.Recurrence.Add(new RawSideText("EXDATE:20260711T140000Z")));
        var appt = CalendarEventMapper.Map(group, out _)!;
        Assert.Empty(appt.Others); Assert.Empty(appt.Exceptions); Assert.Single(appt.DeletedOccurrences);
    }

    [Fact]
    public void A_rule_with_an_extra_date_becomes_a_series_and_an_appointment()
    {
        var group = SimpleGroup(e =>
        {
            e.Title = "Two"; e.EventStart = MicrosFor(2026, 7, 6, 14, 0); e.EventEnd = MicrosFor(2026, 7, 6, 15, 0);
            e.Recurrence.Add(new RawSideText("RRULE:FREQ=WEEKLY;COUNT=3")); e.Recurrence.Add(new RawSideText("RDATE:20260708T140000Z"));
        });
        var appt = CalendarEventMapper.Map(group, out var warnings)!;
        Assert.Equal(3, appt.Recurrence!.Count);
        AppointmentRecord one = Assert.Single(appt.Others);
        Assert.Equal(("Two", new DateTime(2026, 7, 8, 14, 0, 0, DateTimeKind.Utc), new DateTime(2026, 7, 8, 15, 0, 0, DateTimeKind.Utc)), (one.Subject, one.StartUtc, one.EndUtc));
        Assert.Equal(("recurrence-split", Mail2Pst.Core.Reporting.IssueOrigin.Destination), Assert.Single(warnings.Classified()) is var w ? (w.Code, w.Origin) : default);
    }

    [Fact]
    public void ComputeLastInstanceUtc_Weekly_Count_Returns_Nth_Occurrence()
    {
        // WEEKLY MO+WE COUNT=6 from Wed 2026-07-01 14:00 UTC.
        // Raw occurrences: 1-Jul, 6-Jul, 8-Jul, 13-Jul, 15-Jul, 20-Jul → 6th = Mon 20-Jul.
        var group = SimpleGroup(e =>
        {
            e.EventStart   = MicrosFor(2026, 7, 1, 14, 0);
            e.EventEnd     = MicrosFor(2026, 7, 1, 15, 0);
            e.EventStartTz = "UTC";
            e.EventEndTz   = "UTC";
            e.Recurrence.Add(new RawSideText("RRULE:FREQ=WEEKLY;BYDAY=MO,WE;COUNT=6"));
        });

        var appt = CalendarEventMapper.Map(group, out _);

        Assert.NotNull(appt?.Recurrence);
        Assert.Equal(RecurrenceEndKind.Count, appt!.Recurrence!.EndKind);
        Assert.Equal(6, appt.Recurrence.Count);
        Assert.Equal(new DateTime(2026, 7, 20), appt.Recurrence.LastDay);
    }


    [Fact]
    public void ComputeLastInstanceUtc_CountWithExdate_CountNotReduced()
    {
        // EXDATE removes an instance from the visible set but does NOT reduce COUNT.
        // Raw occurrences: Jul 6, Jul 13, Jul 20 → COUNT=3 → last = Jul 20 (EXDATE on Jul 13 ignored).
        var group = SimpleGroup(e =>
        {
            e.EventStart   = MicrosFor(2026, 7, 6, 14, 0);   // Monday
            e.EventEnd     = MicrosFor(2026, 7, 6, 15, 0);
            e.EventStartTz = "UTC";
            e.EventEndTz   = "UTC";
            e.Recurrence.Add(new RawSideText("RRULE:FREQ=WEEKLY;BYDAY=MO;COUNT=3"));
            e.Recurrence.Add(new RawSideText("EXDATE:20260713T140000Z")); // delete 2nd raw occurrence
        });

        var appt = CalendarEventMapper.Map(group, out _);

        Assert.NotNull(appt?.Recurrence);
        // 3rd raw occurrence is Jul 20 — not Jul 27 (which would wrongly count EXDATE as consuming one slot).
        Assert.Equal(new DateTime(2026, 7, 20), appt!.Recurrence!.LastDay);
        // EXDATE is still tracked as a deleted occurrence.
        Assert.Single(appt.DeletedOccurrences);
    }

    // -----------------------------------------------------------------------
    // I1: bare FREQ=WEEKLY with no BYDAY must default to DTSTART weekday (RFC 5545)
    // -----------------------------------------------------------------------

    [Fact]
    public void Weekly_bare_rrule_no_byday_defaults_to_dtstart_weekday()
    {
        // RRULE:FREQ=WEEKLY with no BYDAY — must default DaysOfWeek to the DTSTART weekday
        // per RFC 5545 §3.3.10.  2026-07-06 is a Monday.
        var group = SimpleGroup(e =>
        {
            e.Title        = "Bare Weekly";
            e.EventStart   = MicrosFor(2026, 7, 6, 14, 0); // Monday 2026-07-06
            e.EventEnd     = MicrosFor(2026, 7, 6, 15, 0);
            e.EventStartTz = "UTC";
            e.EventEndTz   = "UTC";
            e.Recurrence.Add(new RawSideText("RRULE:FREQ=WEEKLY"));
        });

        var appt = CalendarEventMapper.Map(group, out var warnings);

        Assert.NotNull(appt);
        Assert.NotNull(appt!.Recurrence);
        Assert.Equal(RecurrenceFrequency.Weekly, appt.Recurrence!.Frequency);
        // RFC 5545: bare FREQ=WEEKLY (no BYDAY) must recur on the DTSTART weekday (Monday here).
        Assert.Equal(new[] { DayOfWeek.Monday }, appt.Recurrence.DaysOfWeek);
        Assert.Empty(warnings);
    }

    // -----------------------------------------------------------------------
    // Bare FREQ=YEARLY / FREQ=MONTHLY (no BY* parts) — recur on DTSTART, don't degrade
    // -----------------------------------------------------------------------

    [Fact]
    public void Yearly_bare_rrule_maps_to_yearly_not_degraded()
    {
        // RRULE:FREQ=YEARLY with no BY* parts recurs on the DTSTART month + day-of-month
        // (RFC 5545). It is representable (writer defaults day from DTSTART, Outlook derives
        // the month from the start date) and must NOT degrade to a single occurrence.
        var group = SimpleGroup(e =>
        {
            e.Title        = "Bare Yearly";
            e.EventStart   = MicrosFor(2026, 7, 1, 9, 0);
            e.EventEnd     = MicrosFor(2026, 7, 1, 10, 0);
            e.EventStartTz = "UTC";
            e.EventEndTz   = "UTC";
            e.Recurrence.Add(new RawSideText("RRULE:FREQ=YEARLY"));
        });

        var appt = CalendarEventMapper.Map(group, out var warnings);

        Assert.NotNull(appt);
        Assert.NotNull(appt!.Recurrence);
        Assert.Equal(RecurrenceFrequency.Yearly, appt.Recurrence!.Frequency);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Monthly_bare_rrule_maps_to_monthly_not_degraded()
    {
        // RRULE:FREQ=MONTHLY with no BY* parts recurs on the DTSTART day-of-month (RFC 5545).
        var group = SimpleGroup(e =>
        {
            e.Title        = "Bare Monthly";
            e.EventStart   = MicrosFor(2026, 7, 15, 9, 0);
            e.EventEnd     = MicrosFor(2026, 7, 15, 10, 0);
            e.EventStartTz = "UTC";
            e.EventEndTz   = "UTC";
            e.Recurrence.Add(new RawSideText("RRULE:FREQ=MONTHLY"));
        });

        var appt = CalendarEventMapper.Map(group, out var warnings);

        Assert.NotNull(appt);
        Assert.NotNull(appt!.Recurrence);
        Assert.Equal(RecurrenceFrequency.Monthly, appt.Recurrence!.Frequency);
        Assert.Empty(warnings);
    }

    // -----------------------------------------------------------------------
    // Yearly recurrence — offset-range guard (finding 1 follow-up tests)
    // -----------------------------------------------------------------------

    [Fact]
    public void Yearly_5th_byday_leaves_out_the_years_without_one()
    {
        var group = SimpleGroup(e => { e.EventStart = MicrosFor(2026, 3, 30, 9, 0); e.EventEnd = MicrosFor(2026, 3, 30, 10, 0); e.Recurrence.Add(new RawSideText("RRULE:FREQ=YEARLY;BYDAY=5MO;BYMONTH=3")); });

        var appt = CalendarEventMapper.Map(group, out var warnings)!;

        Assert.Equal(-1, appt.Recurrence!.NthOccurrence);
        Assert.Contains(appt.DeletedOccurrences, d => d.OriginalStartLocal == new DateTime(2029, 3, 26, 9, 0, 0));   // has only four
        Assert.Equal("recurrence-end-added", Assert.Single(warnings.Classified()).Code);
    }

    [Fact]
    public void Yearly_2nd_byday_maps_to_YearlyNth()
    {
        // BYDAY=2MO;BYMONTH=3 on YEARLY — second Monday in March, valid offset (2).
        // Must map to YearlyNth with NthOccurrence=2.
        var group = SimpleGroup(e =>
        {
            e.EventStart   = MicrosFor(2026, 3, 9, 9, 0); // second Monday in March 2026
            e.EventEnd     = MicrosFor(2026, 3, 9, 10, 0);
            e.EventStartTz = "UTC";
            e.EventEndTz   = "UTC";
            e.Recurrence.Add(new RawSideText("RRULE:FREQ=YEARLY;BYDAY=2MO;BYMONTH=3"));
        });

        var appt = CalendarEventMapper.Map(group, out var warnings);

        Assert.NotNull(appt);
        Assert.NotNull(appt!.Recurrence);
        Assert.Equal(RecurrenceFrequency.YearlyNth, appt.Recurrence!.Frequency);
        Assert.Equal(2, appt.Recurrence.NthOccurrence);
        Assert.Empty(warnings);
    }

    // -----------------------------------------------------------------------
    // Mapper-level timezone integration (finding 2)
    // -----------------------------------------------------------------------

    [Fact]
    public void Timezone_AsiaBangkok_PreservesIanaIdAndResolvesToUtcPlus7()
    {
        // Asia/Bangkok = UTC+7 (no DST). Must resolve without warning and set TimeZone.
        var group = SimpleGroup(e =>
        {
            e.EventStartTz = "Asia/Bangkok";
            e.EventEndTz   = "Asia/Bangkok";
        });

        var appt = CalendarEventMapper.Map(group, out var warnings);

        Assert.NotNull(appt);
        Assert.Equal("Asia/Bangkok", appt!.OriginatingTimeZoneId);
        Assert.NotNull(appt.TimeZone);
        Assert.Equal(TimeSpan.FromHours(7), appt.TimeZone!.BaseUtcOffset);
        // No timezone-resolution warning.
        Assert.DoesNotContain(warnings, w => w.Contains("unresolved", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Timezone_TzoneMicrosoftUtc_ResolvesToUtcNoWarning()
    {
        // tzone://Microsoft/Utc is the canonical Thunderbird id for UTC.
        // Must resolve to TimeZoneInfo.Utc with no warning.
        var group = SimpleGroup(e =>
        {
            e.EventStartTz = "tzone://Microsoft/Utc";
            e.EventEndTz   = "tzone://Microsoft/Utc";
        });

        var appt = CalendarEventMapper.Map(group, out var warnings);

        Assert.NotNull(appt);
        Assert.NotNull(appt!.TimeZone);
        Assert.Equal(TimeZoneInfo.Utc, appt.TimeZone);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Timezone_Utc_ResolvesToUtcNoWarning()
    {
        // Plain "UTC" id must resolve to TimeZoneInfo.Utc with no warning.
        var group = SimpleGroup(e =>
        {
            e.EventStartTz = "UTC";
            e.EventEndTz   = "UTC";
        });

        var appt = CalendarEventMapper.Map(group, out var warnings);

        Assert.NotNull(appt);
        Assert.NotNull(appt!.TimeZone);
        Assert.Equal(TimeZoneInfo.Utc, appt.TimeZone);
        Assert.Empty(warnings);
    }

    [Fact]
    public void Timezone_Unresolvable_EmitsWarningAndPreservesOriginalId()
    {
        // "Mars/Phobos" is not a known timezone. The mapper must:
        //   1. Add a warning naming the unresolved zone.
        //   2. Preserve OriginatingTimeZoneId verbatim.
        //   3. Fall back to appt.TimeZone = null (timed event with unresolvable tz → stored as UTC instant).
        var group = SimpleGroup(e =>
        {
            e.EventStartTz = "Mars/Phobos";
            e.EventEndTz   = "Mars/Phobos";
        });

        var appt = CalendarEventMapper.Map(group, out var warnings);

        Assert.NotNull(appt);
        Assert.Equal("Mars/Phobos", appt!.OriginatingTimeZoneId);
        Assert.Null(appt.TimeZone);
        Assert.Contains(warnings, w => w.Contains("Mars/Phobos", StringComparison.OrdinalIgnoreCase));
    }

    // Thunderbird shows nothing of such an event. An appointment on a date that was taken out would be wrong.
    [Fact]
    public void An_event_whose_dates_are_all_taken_out_is_left_out_and_reported()
    {
        var group = SimpleGroup(e => { e.Recurrence.Add(new RawSideText("RRULE:FREQ=DAILY;COUNT=2")); e.Recurrence.Add(new RawSideText("EXDATE:20260710T140000Z")); e.Recurrence.Add(new RawSideText("EXDATE:20260711T140000Z")); });
        Assert.Null(CalendarEventMapper.Map(group, out var warnings));
        Assert.Equal("event-without-dates", Assert.Single(warnings.Classified()).Code);
    }
}
