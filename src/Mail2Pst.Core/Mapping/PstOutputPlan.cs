// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System.Collections.Generic;

namespace Mail2Pst.Core.Mapping;

public class PstOutputPlan
{
    internal SavedSearches.SavedSearchWriter? Searches { get; set; }
    internal OutlookCategories.PartCategories? PartCategories { get; set; }
    internal Writing.CalendarColours CalendarColours { get; } = new();
    internal Writing.OriginalFolderNames FolderNames { get; } = new();
    internal bool ToDoBar { get; set; }
    internal Writing.OutgoingViews OutgoingViews { get; } = new();
    public string Name { get; set; } = string.Empty;
    public long? MaxSizeBytes { get; set; }
    /// <summary>What stands between the name and the number of a part. Another one when an output of this run has such a name.</summary>
    internal string PartMark { get; set; } = "-";

    // When true (default), a source with zero messages still produces an empty
    // folder in the PST. When false, empty sources are dropped.
    public bool IncludeEmptyFolders { get; set; } = true;

    public List<SourceMapping> SourceMappings { get; set; } = new();
    public List<ContactMapping> ContactMappings { get; set; } = new();
    public List<TaskMapping> TaskMappings { get; set; } = new();
    public List<AppointmentMapping> AppointmentMappings { get; set; } = new();

    /// <summary>Warnings raised while building this plan (e.g. a mirror-mode folder-name collision that
    /// was disambiguated). Drained into the ConversionReport by ConversionRunner before writing.</summary>
    public List<string> PlanningWarnings { get; set; } = new ForwardWarnings();
}
