// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System.Collections.Generic;

namespace Mail2Pst.Core.Config;

public class ConversionConfig
{
    public List<OutputGroupConfig> Outputs { get; set; } = new();
    public JunkHandlingMode JunkHandling { get; set; } = JunkHandlingMode.Off;
    public bool DropExpunged { get; set; }
    /// <summary>Opt into sharing the entire category list between all output files.</summary>
    public bool IncludeAllCategories { get; set; }
    /// <summary>Files that were detached into this folder go back into their mail. Nothing is read without it.</summary>
    public string? DetachedFilesFolder { get; set; }
    /// <summary>Keeps the original of every mail in the PST, so that an unchanged one can be given back byte for byte.</summary>
    public bool KeepOriginals { get; set; } = true;
    public bool IncludeSavedSearches { get; set; } = true;
    /// <summary>Lets reminders ring, and shows tasks and flags in the To-Do List, when Outlook opens the PST.</summary>
    public bool IncludeToDoBar { get; set; } = true;
    public string? ProfilePath { get; set; }
}
