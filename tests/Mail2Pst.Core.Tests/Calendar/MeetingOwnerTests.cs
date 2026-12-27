// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;
using Xunit;

namespace Mail2Pst.Core.Tests.Calendar;

/// <summary>Whose meeting an event is: Outlook offers "send" and "cancel" to the organiser, and the own answer to a guest.</summary>
public class MeetingOwnerTests
{
    private const string Lead = "ORGANIZER;CN=Boss:mailto:boss@example.com", Me = "me@example.org";

    private static (AppointmentRecord Item, string[] Codes) Map(string[] people, string? own = Me, Action<RawEvent>? change = null)
    {
        RawEvent row = Row(people);
        change?.Invoke(row);
        AppointmentRecord item = CalendarEventMapper.Map(new RawEventGroup { Master = row }, out var warnings, own is null ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { own })!;
        return (item, warnings.Classified().Select(i => i.Code).ToArray());
    }

    private static RawEvent Row(string[] people)
    {
        var row = new RawEvent { Id = "owner@example.com", Title = "Meeting", EventStart = 1785578400000000, EventStartTz = "UTC", EventEnd = 1785582000000000, EventEndTz = "UTC", Priority = 5 };
        foreach (string line in people) row.Attendees.Add(new RawSideText(line));
        return row;
    }

    private static string Guest(string address, string answer) => $"ATTENDEE;PARTSTAT={answer}:mailto:{address}";

    [Theory]
    [InlineData("ACCEPTED", AttendeeResponse.Accepted)]
    [InlineData("TENTATIVE", AttendeeResponse.Tentative)]
    [InlineData("DECLINED", AttendeeResponse.Declined)]
    [InlineData("NEEDS-ACTION", AttendeeResponse.NotResponded)]
    [InlineData("DELEGATED", AttendeeResponse.NotResponded)]
    public void AMeetingOfSomebodyElse_HasTheAnswerOfTheUser(string stored, AttendeeResponse expected)
    {
        AppointmentRecord item = Map([Lead, Guest("other@example.com", "DECLINED"), Guest("ME@Example.org", stored)]).Item;
        Assert.Equal(expected, item.Answer);
        Assert.False(item.WasSent);   // not by the user
    }

    /// <summary>The user can be a guest under two addresses, and answers with one of them.</summary>
    [Theory]
    [InlineData("NEEDS-ACTION", "ACCEPTED")]
    [InlineData("ACCEPTED", "NEEDS-ACTION")]
    public void AGuestWithTwoAddresses_HasTheAnswerThatWasGiven(string first, string second)
    {
        RawEvent row = Row([Lead, Guest(Me, first), Guest("me@example.net", second)]);
        var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Me, "me@example.net" };
        Assert.Equal(AttendeeResponse.Accepted, CalendarEventMapper.Map(new RawEventGroup { Master = row }, out _, own)!.Answer);
    }

    /// <summary>Outlook hides the answers for one date when the series itself was "not sent yet".</summary>
    [Theory]
    [InlineData("boss@example.com", true)]
    [InlineData(Me, false)]
    public void AnAnswerForOneDate_SaysThatTheSeriesWasSent(string own, bool sent)
    {
        RawEvent row = Row([Lead, Guest("other@example.com", "NEEDS-ACTION")]), date = Row([Lead, Guest("other@example.com", "DECLINED")]);
        row.Recurrence.Add(new RawSideText("RRULE:FREQ=DAILY;COUNT=3"));
        (date.RecurrenceId, date.RecurrenceIdTz) = (row.EventStart, "UTC");
        var group = new RawEventGroup { Master = row };
        group.Overrides.Add(date);
        AppointmentRecord series = CalendarEventMapper.Map(group, out _, new HashSet<string> { own })!;
        Assert.Single(series.Exceptions);
        Assert.Equal(sent, series.WasSent);
    }

    [Fact]
    public void AMeetingWithoutTheUser_HasNoAnswer() =>
        Assert.Equal(AttendeeResponse.None, Map([Lead, Guest("other@example.com", "ACCEPTED")]).Item.Answer);

    [Theory]
    [InlineData("BOSS@example.com")]   // the user's own meeting
    [InlineData(null)]                 // nobody knows who the user is
    public void OtherwiseItStaysAMeetingOfTheUser(string? own)
    {
        AppointmentRecord item = Map([Lead, Guest("other@example.com", "NEEDS-ACTION")], own).Item;
        Assert.Null(item.Answer);
        Assert.False(item.WasSent);
        Assert.True(Map([Lead, Guest("other@example.com", "TENTATIVE")], own).Item.WasSent);
    }

    [Theory]
    [InlineData("TRUE", true)]
    [InlineData("FALSE", false)]
    public void ThunderbirdKeepsWhetherTheGuestsWereTold(string stored, bool sent) =>
        Assert.Equal(sent, Map([Lead, Guest("other@example.com", "NEEDS-ACTION")], "boss@example.com", r => r.Properties.Add(new RawProperty("X-MOZ-SEND-INVITATIONS", System.Text.Encoding.UTF8.GetBytes(stored), null, null))).Item.WasSent);

    [Fact]
    public void ACancelledMeeting_IsReported_BecauseItsTitleSaysSo()
    {
        void Cancel(RawEvent r) => r.IcalStatus = "CANCELLED";
        Assert.Contains("event-cancelled", Map([Lead, Guest(Me, "ACCEPTED")], Me, Cancel).Codes);
        Assert.Contains("event-cancelled", Map([Lead, Guest(Me, "ACCEPTED")], "boss@example.com", Cancel).Codes);
        Assert.Contains("event-cancelled", Map([], Me, Cancel).Codes);
    }
}
