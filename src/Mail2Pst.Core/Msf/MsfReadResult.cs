// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace Mail2Pst.Core.Msf;

/// <summary>Result of interpreting a msgs table: typed messages plus any non-fatal diagnostics.</summary>
public sealed class MsfReadResult
{
    public IReadOnlyList<MsfMessage> Messages { get; }
    public IReadOnlyList<MsfDiagnostic> Diagnostics { get; }
    /// <summary>The length of the mbox file when Thunderbird last wrote the index. Null when it does not say.</summary>
    public long? FolderSize { get; init; }
    /// <summary>The bytes of deleted mail that is still in the file, but no longer in the index.</summary>
    internal long? DeletedBytes { get; init; }

    public MsfReadResult(IReadOnlyList<MsfMessage> messages, IReadOnlyList<MsfDiagnostic> diagnostics)
    {
        if (messages is null) throw new ArgumentNullException(nameof(messages));
        if (diagnostics is null) throw new ArgumentNullException(nameof(diagnostics));
        Messages = new ReadOnlyCollection<MsfMessage>(messages.ToList());
        Diagnostics = new ReadOnlyCollection<MsfDiagnostic>(diagnostics.ToList());
    }
}
