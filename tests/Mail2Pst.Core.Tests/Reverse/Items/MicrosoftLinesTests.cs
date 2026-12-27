// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Models;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse.Items;

/// <summary>What Outlook and Exchange write into an invitation is what Outlook shows for it, and comes back as it was.</summary>
public class MicrosoftLinesTests
{
    private static string Event(string lines) => "BEGIN:VEVENT\r\nUID:one@example.com\r\nCREATED:20260105T080000Z\r\nLAST-MODIFIED:20260105T080000Z\r\nSUMMARY:Fair\r\n"
        + "DTSTART:20270112T090000Z\r\nDTEND:20270112T100000Z\r\n" + lines.Replace("|", "\r\n") + "\r\nEND:VEVENT\r\n";
    private const string Bo = "|ORGANIZER:mailto:anna@example.com|ATTENDEE;PARTSTAT=";

    [Theory]
    [InlineData("X-MICROSOFT-CDO-BUSYSTATUS:OOF|TRANSP:OPAQUE", 3)]
    [InlineData("X-MICROSOFT-CDO-BUSYSTATUS:WORKINGELSEWHERE|TRANSP:OPAQUE", 4)]
    [InlineData("X-MICROSOFT-CDO-BUSYSTATUS:WORKINGELSEWHERE|TRANSP:TRANSPARENT", 4)]
    [InlineData("X-MICROSOFT-CDO-BUSYSTATUS:TENTATIVE|TRANSP:OPAQUE", 1)]
    [InlineData("X-MICROSOFT-CDO-BUSYSTATUS:TENTATIVE|STATUS:CONFIRMED|TRANSP:OPAQUE", 1)]
    [InlineData("X-MICROSOFT-CDO-BUSYSTATUS:TENTATIVE|STATUS:TENTATIVE|TRANSP:OPAQUE", 1)]
    [InlineData("X-MICROSOFT-CDO-BUSYSTATUS:BUSY|TRANSP:OPAQUE", 2)]
    [InlineData("X-MICROSOFT-CDO-BUSYSTATUS:FREE|TRANSP:TRANSPARENT", 0)]
    [InlineData("X-MICROSOFT-CDO-BUSYSTATUS:OOF|TRANSP:TRANSPARENT", 0, true)]       // made free in Thunderbird
    [InlineData("X-MICROSOFT-CDO-BUSYSTATUS:FREE|TRANSP:OPAQUE", 2, true)]
    [InlineData("X-MICROSOFT-CDO-BUSYSTATUS:OOF|STATUS:TENTATIVE|TRANSP:OPAQUE", 1, true)]
    [InlineData("X-MICROSOFT-CDO-BUSYSTATUS:SOMETHING|TRANSP:OPAQUE", 2, true)]
    [InlineData("X-MICROSOFT-CDO-BUSYSTATUS:TENTATIVE|TRANSP:OPAQUE" + Bo + "ACCEPTED:mailto:bo@example.com", 2, true)]       // answered in Thunderbird
    [InlineData("X-MICROSOFT-CDO-BUSYSTATUS:TENTATIVE|TRANSP:OPAQUE" + Bo + "NEEDS-ACTION:mailto:bo@example.com", 1)]
    public void Shows_how_the_time_is_taken(string lines, int busy, bool field = false) => Check(lines, a => a.BusyStatus, busy, field);

    [Theory]
    [InlineData("X-MICROSOFT-CDO-IMPORTANCE:2", 2)]
    [InlineData("X-MICROSOFT-CDO-IMPORTANCE:0", 0)]
    [InlineData("X-MICROSOFT-CDO-IMPORTANCE:1", 1)]
    [InlineData("X-MICROSOFT-CDO-IMPORTANCE:2|PRIORITY:1", 2)]
    [InlineData("X-MICROSOFT-CDO-IMPORTANCE:1|PRIORITY:1", 2, true)]       // raised in Thunderbird
    [InlineData("X-MICROSOFT-CDO-IMPORTANCE:7", 1, true)]
    public void Shows_how_important_it_is(string lines, int importance, bool field = false) => Check(lines, a => a.Importance, importance, field);

    [Theory]
    [InlineData("CLASS:X-PERSONAL")]
    [InlineData("CLASS:PERSONAL")]
    public void Personal_is_not_private(string line) => Check(line, a => a.Sensitivity, 1, false);

    [Theory]
    [InlineData("SEQUENCE:3|X-MICROSOFT-CDO-APPT-SEQUENCE:3|X-MICROSOFT-CDO-ALLDAYEVENT:FALSE", false)]
    [InlineData("SEQUENCE:3|X-MICROSOFT-CDO-APPT-SEQUENCE:2", true)]
    [InlineData("X-MICROSOFT-CDO-ALLDAYEVENT:TRUE", true)]
    public void What_the_item_says_anyway_needs_no_field(string lines, bool field) => Check(lines, _ => 0, 0, field);

    [Fact]
    public void A_date_of_a_series_has_its_own()
    {
        string source = Event("X-MICROSOFT-CDO-BUSYSTATUS:BUSY|X-MICROSOFT-CDO-IMPORTANCE:1|TRANSP:OPAQUE|RRULE:FREQ=WEEKLY;COUNT=4")
            + Event("X-MICROSOFT-CDO-BUSYSTATUS:OOF|X-MICROSOFT-CDO-IMPORTANCE:2|TRANSP:OPAQUE|RECURRENCE-ID:20270119T090000Z").Replace("20270112T", "20270119T");
        AppointmentRecord? got = null;
        CalendarLoop.Result back = CalendarLoop.Run(source, before: a => got = a);
        AppointmentException date = Assert.Single(got!.Exceptions);
        Assert.Equal((3, 2), (date.BusyStatus, date.Importance));
        Assert.Equal(Lines(Ics.Read(source).Parts), Lines(back.Events));
    }

    private static void Check<T>(string lines, System.Func<AppointmentRecord, T> value, T wanted, bool field)
    {
        AppointmentRecord? got = null; string source = Event(lines);
        CalendarLoop.Result back = CalendarLoop.Run(source, before: a => got = a);
        Assert.Equal(wanted, value(got!));
        Assert.Equal(field, got!.UserFields.Any(f => f.Name.Contains("MICROSOFT", System.StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(Lines(Ics.Read(source).Parts), Lines(back.Events));
    }

    // An event without TRANSP or with an old stamp says the same.
    private static List<string> Lines(IEnumerable<Ics> events) => events.SelectMany((e, i) => e.Lines.Where(l => Ics.NameOf(l) is not ("DTSTAMP" or "TRANSP" or "EXDATE") || l == "TRANSP:TRANSPARENT").Select(l => i + l)).Order(System.StringComparer.Ordinal).ToList();
}
