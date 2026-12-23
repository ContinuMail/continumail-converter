// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Reporting;

namespace Mail2Pst.Integration.Tests;

internal static class WrittenFilesExtensions
{
    /// <summary>Every PST of the run, published or held back in a partial folder.</summary>
    internal static IReadOnlyList<string> WrittenFiles(this ConversionReport report) => report.OutputFiles
        .Concat(report.Partials.SelectMany(p => Directory.GetFiles(p.DirectoryPath, "*.pst"))).ToArray();
}
