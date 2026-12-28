// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Mail2Pst.Integration.Tests;

/// <summary>The tests call the parts of the program without its start, which sets this. Else they fail on a computer that writes 14.00, as a Danish Mac does.
/// OtherPlaceTests starts the program itself in other languages.</summary>
internal static class LanguageOfTheProgram
{
#pragma warning disable CA2255      // the tests have no start of their own
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Set() => CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
}
