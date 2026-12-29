// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Collections.Generic;
using Mail2Pst.Core.Models;

namespace Mail2Pst.Core.Contacts;

public class ContactReadResult
{
    public ContactRecord? Contact { get; private init; }
    /// <summary>A mailing list. Its members are contacts of the same address book.</summary>
    public ContactGroup? Group { get; private init; }
    public string? Error { get; private init; }
    public string Source { get; private init; } = string.Empty;
    public List<string> Warnings { get; private init; } = new();
    internal bool BookFailed { get; private init; }
    /// <summary>Nobody ever wrote anything in it, so nothing is lost without it.</summary>
    internal bool IsBlank { get; private init; }
    internal static ContactReadResult Blank(string source, string error) => new() { Source = source, Error = error, IsBlank = true };
    internal static ContactReadResult FailedBook(string source, string error) =>
        new() { Source = source, Error = error, BookFailed = true };

    public bool Success => Error is null;

    public static ContactReadResult Ok(ContactRecord c, List<string>? warnings = null) =>
        new() { Contact = c, Warnings = warnings ?? new List<string>() };
    public static ContactReadResult Ok(ContactGroup group, List<string>? warnings = null) => new() { Group = group, Warnings = warnings ?? new List<string>() };
    public static ContactReadResult Failed(string source, string error) =>
        new() { Source = source, Error = error };
}
