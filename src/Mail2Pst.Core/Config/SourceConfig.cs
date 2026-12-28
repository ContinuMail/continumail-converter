// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System.Collections.Generic;

namespace Mail2Pst.Core.Config;

public class SourceConfig
{
    public string Path { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string? TargetFolder { get; set; }
    public List<string>? TargetFolderPath { get; set; }
    public string? MsfPath { get; set; }
    /// <summary>What the scan saw, when the user chose this from a list.</summary>
    public ScannedSource? Scanned { get; set; }
}

/// <summary>A source as it was in the list. It can have changed when it is converted.</summary>
public class ScannedSource
{
    public long Bytes { get; set; }
    public System.DateTime? Modified { get; set; }
    public int Messages { get; set; }
    /// <summary>How many of them the file marks as deleted. Null when the scan did not say.</summary>
    public int? Deleted { get; set; }
}
