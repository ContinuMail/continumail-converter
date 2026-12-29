// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Concurrent;
using System.Linq;
using NodaTime.TimeZones;

namespace Mail2Pst.Core.Calendar;

/// <summary>
/// Finds a time zone of the system, also by a name that the system no longer has. Ubuntu 24.04 and Debian 13 leave names such as Asia/Calcutta
/// and Europe/Kiev out, and .NET asks for just these when it looks for "India Standard Time".
/// </summary>
internal static class ZoneNames
{
    /// <summary>The name that Windows and Outlook have for a zone. The system can have given it under another one.</summary>
    internal static string OfWindows(TimeZoneInfo zone) => OfWindows(zone.Id);
    internal static string OfWindows(string id) => TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out string? name) ? name : id;

    /// <summary>
    /// The rules for a zone of IANA that Windows calls <paramref name="windows"/>. Other systems do not have the rules of Windows. There that name gives
    /// one place of many: Paris for Copenhagen, which had another clock in 1905. So the place keeps its own rules.
    /// </summary>
    internal static TimeZoneInfo? ForOutlook(string iana, string windows) => Find(OperatingSystem.IsWindows() ? windows : iana);

    /// <summary>Null when nobody knows the name. The zone can have another name than the one asked for: .NET cannot copy the rules of Linux.</summary>
    internal static TimeZoneInfo? Find(string id)
    {
        if (Unknown.ContainsKey(id)) return null;
        TimeZoneInfo? zone = Find(id, OfSystem);
        if (zone is null && Unknown.Count < MostUnknown) Unknown.TryAdd(id, true);
        return zone;
    }

    // .NET remembers the zones that it knows. For any other name it looks through the system every time, and each date of a series asks.
    private static readonly ConcurrentDictionary<string, bool> Unknown = new(StringComparer.Ordinal);
    private const int MostUnknown = 1000;

    internal static TimeZoneInfo? Find(string id, Func<string, TimeZoneInfo?> system)
    {
        if (system(id) is { } known) return known;
        TzdbDateTimeZoneSource names = TzdbDateTimeZoneSource.Default;
        string name = TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out string? iana) ? iana : id;
        if (!names.CanonicalIdMap.TryGetValue(name, out string? main)) return null;
        // All of these names are one zone.
        return names.Aliases[main].Prepend(main).Where(n => n != id).Select(system).FirstOrDefault(z => z is not null);
    }

    private static TimeZoneInfo? OfSystem(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        // A name that is no file name, such as "\\" or "Europe/", gives other exceptions, and another one on each system.
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or System.Security.SecurityException or NullReferenceException
            or System.IO.IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
}
