// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Models;

namespace Mail2Pst.Core.Calendar;

/// <summary>
/// Whose meeting it is. Outlook lets the organiser send and cancel, and shows a guest what they answered. Only the
/// addresses of the profile say which of the two the user is.
/// </summary>
internal static class MeetingOwner
{
    internal static void Tell(AppointmentRecord a, IReadOnlySet<string> own)
    {
        if (a.Attendees.Count == 0) return;
        // Without an invitation there would be no answer.
        a.WasSent |= a.Attendees.Any(p => Answered(p.Response));
        if (own.Count == 0 || a.Organizer is not { Email.Length: > 0 } lead || own.Contains(lead.Email)) return;
        // A guest with several addresses answers with one of them.
        AppointmentAttendee? user = a.Attendees.Where(p => own.Contains(p.Email)).OrderByDescending(p => Answered(p.Response)).FirstOrDefault();
        a.Answer = user is null ? AttendeeResponse.None : Answered(user.Response) ? user.Response : AttendeeResponse.NotResponded;
        a.WasSent = false;   // by the user
    }

    /// <summary>The invitations to a series are for all its dates, and so is an answer to one of them.</summary>
    internal static void ShareSent(IEnumerable<AppointmentRecord> items, bool sent)
    {
        List<AppointmentRecord> own = items.Where(a => a.Answer is null && a.Attendees.Count > 0).ToList();
        if (!sent && !own.Exists(a => a.WasSent)) return;
        own.ForEach(a => a.WasSent = true);
        foreach (AppointmentRecord a in items) foreach (AppointmentException date in a.Exceptions.Where(x => x.IsOnlyMeeting(a) && x.Answer is null)) date.WasSent = true;
    }

    private static bool Answered(AttendeeResponse response) => response is AttendeeResponse.Accepted or AttendeeResponse.Tentative or AttendeeResponse.Declined;
}
