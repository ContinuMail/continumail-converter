// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Models;

namespace Mail2Pst.Core.Calendar;

/// <summary>
/// The lines that Outlook and Exchange write into an invitation about what iCalendar has no word for, such as "out of
/// office" (MS-OXCICAL 2.1.3.1.1.20). Thunderbird keeps them and does not show them. A line that has the same meaning in
/// Outlook goes there. One that the event contradicts is older than a change in Thunderbird, so it stays a field.
/// </summary>
internal static class MicrosoftLines
{
    private const string Prefix = "X-MICROSOFT-CDO-";
    internal const string Busy = Prefix + "BUSYSTATUS", Importance = Prefix + "IMPORTANCE", Version = Prefix + "APPT-SEQUENCE", WholeDay = Prefix + "ALLDAYEVENT";
    /// <summary>Those that this class answers for. The others become fields as any other line.</summary>
    internal static readonly string[] Keys = [Busy, Importance, Version, WholeDay];

    internal static int? BusyOf(string value) => value.Trim().ToUpperInvariant() switch { "FREE" => 0, "TENTATIVE" => 1, "BUSY" => 2, "OOF" => 3, "WORKINGELSEWHERE" => 4, _ => null };

    /// <summary>Sets what they say. To be called when the rest of the event is known, also the answer of the user.</summary>
    /// <returns>The lines that Outlook says now, for the way back.</returns>
    internal static List<string> Take(AppointmentRecord a, IEnumerable<RawProperty> properties, string status, int? priority, List<UserField> fields)
    {
        var said = new List<string>();
        List<RawProperty> all = properties.Where(p => p.Value is { Length: > 0 }).ToList();
        foreach (string key in Keys)
        {
            List<string> values = all.Where(p => p.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Select(p => Encoding.UTF8.GetString(p.Value!).Trim()).Where(v => v.Length > 0).ToList();
            if (values is [var one] && Shows(key, one)) said.Add($"{key}:{one}");
            else fields.AddRange(values.Select(v => new UserField(CalendarExtras.NameOf(key), v)));
        }
        return said;

        bool Shows(string key, string value)
        {
            switch (key)
            {
                case Busy:
                    if (BusyOf(value) is not { } busy) return false;
                    if (busy == a.BusyStatus) return true;
                    string shown = Encoding.UTF8.GetString(all.Find(p => p.Key.Equals("TRANSP", StringComparison.OrdinalIgnoreCase))?.Value ?? []).Trim().ToUpperInvariant();
                    // Some write "working elsewhere" as free time and some as time that is taken.
                    if (status is not ("" or "CONFIRMED" or "CANCELLED") || !(shown == "" || shown == "OPAQUE" && busy != 0 || shown == "TRANSPARENT" && busy is 0 or 4)) return false;
                    // An invitation is tentative until somebody answers it, and Thunderbird does not change the line with the answer.
                    if (busy == 1 && (a.Answer is AttendeeResponse.Accepted or AttendeeResponse.Declined || a.Answer is null && a.Attendees.Any(p => p.Response == AttendeeResponse.Accepted))) return false;
                    a.BusyStatus = busy;
                    return true;
                case Importance:
                    if (CalendarExtras.Number(value) is not (>= 0 and <= 2 and var level)) return false;
                    if (priority is null) a.Importance = level;
                    return a.Importance == level;
                case Version: return CalendarExtras.Number(value) is { } number && number == a.Sequence;
                default: return IsWholeDay(value, a.IsAllDay);
            }
        }
    }

    internal static bool IsWholeDay(string value, bool day) => value.Equals(day ? "TRUE" : "FALSE", StringComparison.OrdinalIgnoreCase);
    internal static bool IsNumber(string value, int number) => value.Trim() == number.ToString(CultureInfo.InvariantCulture);
}
