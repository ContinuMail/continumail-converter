// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using Mail2Pst.Core.Writing;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>A line, and for a file what follows it in base 64.</summary>
internal readonly record struct CalendarLine(string Text, Func<Stream>? Data = null)
{
    public static implicit operator CalendarLine(string text) => new(text);
}

/// <summary>An event or a task as the calendar file gets it.</summary>
internal sealed class ExportedItem
{
    /// <summary>The text as it is in the file. Null when there is none.</summary>
    internal string? Note { get; set; }
    /// <summary>The links to pictures in the formatted text.</summary>
    internal string[] Places = [];
    /// <summary>What the files of the item, whole in the calendar file, are tied with.</summary>
    internal readonly List<Calendar.PictureLink?> Files = [];
    internal string Uid = "";
    /// <summary>The rest of the line RECURRENCE-ID, for one date of a series.</summary>
    internal string? Date;
    internal ItemClock Clock = ItemClock.InUtc, EndClock = ItemClock.InUtc;
    internal DateTime? Start, End;
    /// <summary>The moments that the lines get, when they are not those of the item.</summary>
    internal DateTime? StartSaid, EndSaid;
    /// <summary>The same as text.</summary>
    internal string? StartText, EndText;
    internal List<string> Rules = [];
    internal readonly List<CalendarLine> Lines = [];
    /// <summary>The lines of the times that a whole series was put off to. They are only for a series, not for one of its items.</summary>
    internal readonly List<string> OfSeries = [];
    /// <summary>The changed dates of a series.</summary>
    internal readonly List<ExportedItem> Dates = [];
    internal readonly ItemLosses Losses = new();
    internal ItemMark? Mark;
    /// <summary>Nobody changed it since the import.</summary>
    internal bool Same;
    internal bool IsTask;
    /// <summary>The reminder counts minutes, as Outlook does.</summary>
    internal bool HasUsualReminder;
}
