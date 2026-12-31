// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;
using Xunit.Abstractions;

namespace Mail2Pst.Tests;

/// <summary>
/// Starts the classes that take longest first. The tests of a class run one after another, so a long class that starts late runs on
/// alone while the other processors have nothing to do. A name that is missing here costs time and nothing else.
/// </summary>
public sealed class LongestFirst : ITestCollectionOrderer
{
    private static readonly string[] Long =
    [
        // Mail2Pst.Core.Tests, 20 to 120 s each
        "TaskOfAnotherZoneBackTests", "FirstUseTests", "SafeTimesTests", "LargeSeriesTests", "PstWriterFullTableTests", "SavedSearchConversionTests",
        "FolderStateE2ETests", "CalendarLimitsTests", "GroupLinkTests",
        // Mail2Pst.Integration.Tests, 13 to 32 s each
        "NoMailIsLostTests", "OddFieldTests", "MeetingMailTests", "FileInTextTests", "FollowUpReturnTests",
    ];

    public IEnumerable<ITestCollection> OrderTestCollections(IEnumerable<ITestCollection> testCollections) => testCollections.OrderBy(Place);

    private static int Place(ITestCollection collection)
    {
        int at = Array.FindIndex(Long, name => collection.DisplayName.EndsWith("." + name, StringComparison.Ordinal));
        return at < 0 ? Long.Length : at;
    }
}
