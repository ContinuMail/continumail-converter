// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Reflection;

/// <summary>
/// Runs in a CLI process that <c>OtherPlaceTests</c> starts, before the program itself. On Windows no variable gives one process another
/// time zone, so it is set where .NET keeps the one that it found. The name and the empty namespace are what .NET asks for.
/// </summary>
internal class StartupHook
{
    internal const string Culture = "M2P_TEST_CULTURE", Zone = "M2P_TEST_ZONE", Told = "M2P_TEST_TOLD";

    public static void Initialize()
    {
        if (Environment.GetEnvironmentVariable(Culture) is not { } culture) return;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        _ = TimeZoneInfo.Utc.DisplayName;      // this one is made at the first use and stays, so it would show the language of this hook
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = new CultureInfo(culture);
        const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        _ = TimeZoneInfo.Local;
        object cached = typeof(TimeZoneInfo).GetField("s_cachedData", Hidden)!.GetValue(null)!;
        cached.GetType().GetField("_localTimeZone", Hidden)!.SetValue(cached, TimeZoneInfo.FindSystemTimeZoneById(Environment.GetEnvironmentVariable(Zone)!));
        // Elsewhere than on Windows .NET keeps the language of the first use for the names of zones. The program must be the first.
        foreach (FieldInfo field in typeof(TimeZoneInfo).GetFields(Hidden)) if (field.IsStatic && field.FieldType == typeof(CultureInfo)) field.SetValue(null, null);
        File.WriteAllText(Environment.GetEnvironmentVariable(Told)!, Say());
    }

    /// <summary>What differs from place to place.</summary>
    internal static string Say() => $"{TimeZoneInfo.Local.Id}|{new DateTime(2027, 1, 15, 12, 0, 0, DateTimeKind.Utc).ToLocalTime():yyyy HH}|{1.5}|{"title".ToUpper()}";
}
