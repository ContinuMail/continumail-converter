// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Collections.Generic;
using System.Linq;

namespace Mail2Pst.Core.Models;

public class PostalAddress
{
    public string? PoBox { get; set; }
    /// <summary>A flat or a floor. Outlook has no field for it, so it shows this above the street.</summary>
    public string? Extended { get; set; }
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }
    public bool IsEmpty => new[] { PoBox, Extended, Street, City, State, PostalCode, Country }.All(string.IsNullOrEmpty);

    /// <summary>The address as lines of text.</summary>
    public override string ToString() => Lines(PoBox, Extended, Street, $"{PostalCode} {City}".Trim(), State, Country);

    internal static string Lines(params string?[] parts) => string.Join("\r\n", parts.Where(p => !string.IsNullOrEmpty(p)));
}
