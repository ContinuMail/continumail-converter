// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using NodaTime;
using NodaTime.TimeZones;

namespace Mail2Pst.Core.Calendar;

/// <summary>
/// The real rules of the time zone of a series, where Windows has other ones. Outlook works out each date of a series with
/// the rules of Windows, which know two changes of the clock in a year at most and little of the years before 2007.
/// Clock times are those that Outlook shows on the first date, so a pattern keeps its time.
/// </summary>
internal sealed class IanaZone
{
    private const int Years = 61;   // as far as the dates of a series are looked at
    internal static readonly int Edition = int.Parse(Regex.Match(DateTimeZoneProviders.Tzdb.VersionId, @"\d{4}").Value, CultureInfo.InvariantCulture);
    private static readonly ZoneLocalMappingResolver AsWindows = Resolvers.CreateMappingResolver(Resolvers.ReturnLater, Resolvers.ReturnForwardShifted);
    private static readonly ConcurrentDictionary<(string Id, TimeZoneInfo Outlook, int Year), bool> Known = new();

    private readonly DateTimeZone _real;
    private readonly TimeZoneInfo _outlook;
    private readonly Duration _ahead;

    private IanaZone(DateTimeZone real, TimeZoneInfo outlook, DateTime first) => (_real, _outlook, _ahead) = (real, outlook, Ahead(real, outlook, first));

    /// <summary>Null when the zone is not one of IANA, or when Windows has the same rules for the years of the series.</summary>
    public static IanaZone? Of(string? tz, TimeZoneInfo outlook, DateTime first) =>
        first.Year is > 1600 and < 3900 && TimeZoneResolver.Resolve(tz) is { Since: null, ResolvedId: { } id } && DateTimeZoneProviders.Tzdb.GetZoneOrNull(id) is { } real
            && Enumerable.Range(first.Year, Years).Any(y => Known.GetOrAdd((id, outlook, y), _ => Differs(real, outlook, y))) ? new(real, outlook, first) : null;

    private static bool Differs(DateTimeZone real, TimeZoneInfo outlook, int year)
    {
        var day = new DateTime(year, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        // Other systems have the real rules, so there it is only known that Windows cannot have these.
        return Enumerable.Range(0, 365).Any(d => Ahead(real, outlook, day.AddDays(d)) != Duration.Zero)
            || !OperatingSystem.IsWindows() && real.GetZoneIntervals(Instant.FromUtc(year, 1, 1, 0, 0), Instant.FromUtc(year + 1, 1, 1, 0, 0)).Count() is not (1 or 3);
    }

    private static Duration Ahead(DateTimeZone real, TimeZoneInfo outlook, DateTime utc) => Duration.FromTimeSpan(outlook.GetUtcOffset(utc)) - Duration.FromSeconds(real.GetUtcOffset(Instant.FromDateTimeUtc(utc)).Seconds);

    /// <summary>False when the first date is on another day in Outlook, or when the rules of Windows are not known here.</summary>
    public bool CanCompare(DateTime first) => OperatingSystem.IsWindows() && Clock(first).Date == Clock(first).Add(-_ahead.ToTimeSpan()).Date;
    /// <summary>The rules for later years are a forecast, and Windows can have a newer one.</summary>
    public static bool IsKnown(DateTime utc) => utc.Year <= Edition;

    public DateTime Clock(DateTime utc) => Instant.FromDateTimeUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).InZone(_real).LocalDateTime.ToDateTimeUnspecified() + _ahead.ToTimeSpan();
    public DateTime Utc(DateTime clock) => _real.ResolveLocal(LocalDateTime.FromDateTime(clock - _ahead.ToTimeSpan()), AsWindows).ToInstant().ToDateTimeUtc();

    /// <summary>A repeat rule or a list of dates in which each time is the one that the series has in Outlook.</summary>
    public string Line(string line)
    {
        line = IcalParseSupport.UnfoldIcalLines(line).Trim();
        if (line.StartsWith("RRULE", StringComparison.OrdinalIgnoreCase)) return Regex.Replace(line, @"(?<=UNTIL=)\d{8}T\d{6}(?=Z)", Moved, RegexOptions.IgnoreCase);
        int colon = line.IndexOf(':');
        if (colon < 0 || !Regex.IsMatch(line, "^(RDATE|EXDATE)", RegexOptions.IgnoreCase)) return line;
        string values = Regex.Replace(line[colon..], @"(?<=[:,/])\d{8}T\d{6}(?=Z)", Moved, RegexOptions.IgnoreCase);
        if (_ahead != Duration.Zero && (ICalTextParser.ParseDateListLine(line).TzId is not { } zone || TimeZoneResolver.Resolve(zone).ResolvedId == _real.Id))
            values = Regex.Replace(values, @"(?<=[:,/])\d{8}T\d{6}(?!Z|\d)", m => Read(m) is { } clock ? Text(clock + _ahead.ToTimeSpan()) : m.Value, RegexOptions.IgnoreCase);
        return line[..colon] + values;

        string Moved(Match m) => Read(m) is { } utc ? Text(CalendarEventMapper.LocalToUtc(Clock(utc), _outlook)) : m.Value;
        static DateTime? Read(Match m) => DateTime.TryParseExact(m.Value.ToUpperInvariant(), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime t) && t.Year is > 1600 and < 9000 ? t : null;
        static string Text(DateTime t) => t.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
    }
}
