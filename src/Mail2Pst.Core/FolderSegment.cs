// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Globalization;

namespace Mail2Pst.Core;

/// <summary>
/// One folder in a path. A PST can have two folders with one name side by side. The second then carries a number behind
/// a control character, which no name can hold, so that every path stays unique. The number is never written or shown.
/// </summary>
public static class FolderSegment
{
    internal const char Mark = '\u001F';

    public static string Name(string segment) => segment.IndexOf(Mark) is >= 0 and var at ? segment[..at] : segment;
    internal static bool IsNumbered(string segment) => segment.IndexOf(Mark) >= 0;
    /// <summary>Mail that lay in the folder above, or at the top of the PST, and has a folder in Thunderbird only.</summary>
    internal static string InFolderAbove(string name) => Numbered(name, 0);
    internal static bool IsInFolderAbove(string segment) => segment.EndsWith("\u001F0", StringComparison.Ordinal);

    /// <summary>The name of a calendar or an address book as a folder. Two with one name get a folder each.</summary>
    internal static string Unique(string? name, string fallback, System.Collections.Generic.ISet<string> used)
    {
        string plain = new(System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Select(name ?? "", c => c < ' ' ? ' ' : c)));
        if (string.IsNullOrWhiteSpace(plain)) plain = fallback;
        string segment = plain;
        for (int n = 2; !used.Add(segment); n++) segment = Numbered(plain, n);
        return segment;
    }

    internal static string Numbered(string name, int number) => name + Mark + number.ToString(CultureInfo.InvariantCulture);
}
