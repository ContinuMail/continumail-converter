// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
namespace Mail2Pst.Core.Models;

/// <summary>A value that Outlook has no field for. It becomes a user-defined field, which Outlook lists under All Fields.</summary>
public sealed record UserField(string Name, string Value);
