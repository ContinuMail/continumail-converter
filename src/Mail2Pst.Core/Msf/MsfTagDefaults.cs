// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;

namespace Mail2Pst.Core.Msf;

/// <summary>
/// Shared tag-resolution defaults used by both DefaultMsfTagResolver and PrefsJsTagResolver:
/// internal junk tokens to drop, and the five built-in $labelN English fallback names.
/// (Thunderbird lets users rename/localize these; prefs.js is authoritative when present.)
/// </summary>
internal static class MsfTagDefaults
{
    internal static readonly IReadOnlySet<string> Filtered =
        new HashSet<string>(StringComparer.Ordinal) { "NonJunk" };

    /// <summary>
    /// What mail servers and programs note about a mail (IMAP keywords registered with IANA). Thunderbird shows no tag
    /// for them. A tag of the user has a key in small letters. "Junk" is not here: without an index it is the only sign.
    /// </summary>
    internal static bool IsState(string key) => States.Contains(key[0] == '$' ? key.ToLowerInvariant() : key);

    private static readonly HashSet<string> States = new(StringComparer.Ordinal)
    {
        "$forwarded", "$mdnsent", "$submitpending", "$submitted", "$notjunk", "$nonjunk", "$phishing", "$important", "$draft", "$seen", "$flagged", "$answered", "$recent",
        "$autosent", "$canunsubscribe", "$followed", "$hasattachment", "$hasmemo", "$hasnoattachment", "$imported", "$istrusted", "$mailflagbit0", "$mailflagbit1", "$mailflagbit2",
        "$maskedemail", "$memo", "$muted", "$new", "$notify", "$unsubscribed",
        "NotJunk", "NonJunk", "JunkRecorded", "Forwarded", "Redirected",
    };

    /// <summary>The mark of a junk filter. It is no name that the user chose, so there is no doubt about it.</summary>
    internal static bool IsJunk(string key) => key is "Junk" or "$Junk";

    internal static readonly IReadOnlyDictionary<string, string> BuiltinLabels =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["$label1"] = "Important", ["$label2"] = "Work", ["$label3"] = "Personal",
            ["$label4"] = "To Do",     ["$label5"] = "Later",
        };

    internal static readonly IReadOnlyDictionary<string, string> BuiltinColors =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["$label1"] = "#FF0000", ["$label2"] = "#FF9900", ["$label3"] = "#009900",
            ["$label4"] = "#3333FF", ["$label5"] = "#993399",
        };
}
