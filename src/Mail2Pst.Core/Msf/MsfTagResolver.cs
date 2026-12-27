// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;

namespace Mail2Pst.Core.Msf;

public interface IMsfTagResolver
{
    IReadOnlyList<string> Resolve(IReadOnlyList<string> keywords);

    /// <summary>How sure it is that Thunderbird showed the names that <see cref="Resolve"/> gives.</summary>
    TagDoubt DoubtOf(IReadOnlyList<string> keywords);

    /// <summary>True when a keyword of a mail server was left out because Thunderbird shows no tag for it.</summary>
    bool LeavesOut(IReadOnlyList<string> keywords);
}

/// <summary>Standard: the name of one of Thunderbird's own tags, as it is in English. Unknown: only the key gives the name.</summary>
public enum TagDoubt { None, Standard, Unknown }

/// <summary>
/// Default: drop internal junk tokens, map the five built-in $labelN to Thunderbird's
/// default tag names, pass custom tokens through, dedupe (ordinal, first wins). MsfTagResolverFactory
/// uses PrefsJsTagResolver instead when prefs.js names any tag. (English defaults are a best guess; TB lets users
/// rename/localize them — prefs.js is authoritative.)
/// </summary>
public sealed class DefaultMsfTagResolver : IMsfTagResolver
{
    private static readonly PrefsJsTagResolver Defaults = new(new Dictionary<string, string>());

    public IReadOnlyList<string> Resolve(IReadOnlyList<string> keywords) => Defaults.Resolve(keywords);

    public TagDoubt DoubtOf(IReadOnlyList<string> keywords) => Defaults.DoubtOf(keywords);

    public bool LeavesOut(IReadOnlyList<string> keywords) => Defaults.LeavesOut(keywords);
}
