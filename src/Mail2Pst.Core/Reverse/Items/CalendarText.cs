// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>The item, or the way it repeats, cannot be told without saying something wrong.</summary>
internal sealed class UnfitItemException(string code) : Exception(code) { internal string Code => Message; }

/// <summary>What the calendar files do not say of the items, counted by kind. No value of an item is in it.</summary>
internal sealed class ItemLosses
{
    private readonly SortedDictionary<(string Code, string Words), int> _counts = [];
    internal void Count(string code, string words = "") => _counts[(code, words)] = _counts.GetValueOrDefault((code, words)) + 1;
    internal IEnumerable<(string Code, string Words, int Count)> All => _counts.Select(c => (c.Key.Code, c.Key.Words, c.Value));
    /// <summary>Those of an item count once it is written, and each kind counts the item once.</summary>
    internal void Add(ItemLosses other) { foreach (var (code, words, _) in other.All) _counts[(code, words)] = _counts.GetValueOrDefault((code, words)) + 1; }
}

/// <summary>Lines of iCalendar (RFC 5545), not folded yet.</summary>
internal static class CalendarText
{
    internal static string Day(DateTime day) => day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
    internal static string Clock(DateTime time) => time.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
    internal static string Utc(DateTime time) => Clock(time) + "Z";

    /// <summary>A text for a value. What a line cannot hold is counted.</summary>
    internal static string Text(string value, ItemLosses losses)
    {
        if (!IsSound(value.Replace('\v', '\n'))) losses.Count("calendar-characters-omitted");
        return FollowUpCalendar.Text(value);
    }

    /// <summary>Whether a calendar file can hold every character: no control characters, and no half of a pair.</summary>
    internal static bool IsSound(string value)
    {
        for (int i = 0; i < value.Length; i++)
            if (char.IsControl(value[i]) && value[i] is not ('\t' or '\r' or '\n') || char.IsLowSurrogate(value[i]) || char.IsHighSurrogate(value[i]) && !(++i < value.Length && char.IsLowSurrogate(value[i]))) return false;
        return true;
    }

    /// <summary>A value of a parameter, in quotes. RFC 6868 says how to write what it cannot hold as it is.</summary>
    internal static string Parameter(string value) => "\"" + string.Concat(value.Replace("^", "^^").Replace("\"", "^'").Replace("\r\n", "\n").Replace("\n", "^n").Where(c => c == '\t' || !char.IsControl(c))) + "\"";

    /// <summary>How long before (or, below zero, after) an event a reminder comes.</summary>
    internal static string Trigger(TimeSpan before)
    {
        TimeSpan time = before.Duration();
        if (time == TimeSpan.Zero) return "PT0S";
        string text = (time.TotalMinutes >= 1 ? $"{(long)time.TotalMinutes}M" : "") + (time.Seconds > 0 ? $"{time.Seconds}S" : "");
        return $"{(before > TimeSpan.Zero ? "-" : "")}PT{text}";
    }

    internal static void Write(TextWriter to, string line)
    {
        // A file in a line is long and has nothing but ASCII.
        if (line.Length <= 75 || !Ascii.IsValid(line)) { to.Write(FollowUpCalendar.Fold(line)); to.Write("\r\n"); return; }
        to.Write(line.AsSpan(0, 75));
        for (int at = 75; at < line.Length; at += 74) { to.Write("\r\n "); to.Write(line.AsSpan(at, Math.Min(74, line.Length - at))); }
        to.Write("\r\n");
    }
}
