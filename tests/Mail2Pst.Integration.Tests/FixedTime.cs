// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Runtime.CompilerServices;

namespace Mail2Pst.Integration.Tests;

/// <summary>The reminder of a series depends on the day of the conversion. The tests must give the same in every year.</summary>
internal static class FixedTime
{
    [ModuleInitializer]
    internal static void Set() => Mail2Pst.Core.Calendar.CalendarEventMapper.Default = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
}
