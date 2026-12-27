// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Mail2Pst.Core;
using Mail2Pst.Core.Config;
using Xunit;

namespace Mail2Pst.Integration.Tests;

/// <summary>A difference that the corpus has on record must be in the report of the conversion too.</summary>
public class CorpusReportTests
{
    private static readonly string Cases = RepoPaths.ResolveAgainstRepoRoot("tools/fidelity/cases");

    public static TheoryData<string> WithDifferences => new(Directory.GetDirectories(Cases)
        // A mail with a wrong boundary comes back as it was, but Outlook has it as one text.
        .Where(d => Known(d) > 0 || Path.GetFileName(d) == "broken-boundary").Select(d => Path.GetFileName(d)!)
        // Nothing is dropped: the attached mail is kept byte for byte, as an .eml file and not as a message.
        .Where(n => n is not ("forward-marked" or "forward-unmarked" or "nested-forward" or "bounce"))
        .Order());

    private static int Known(string folder)
    {
        using var expected = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "expected.json")));
        return expected.RootElement.TryGetProperty("knownFailures", out JsonElement known) ? known.GetArrayLength() : 0;
    }

    [Theory]
    [MemberData(nameof(WithDifferences))]
    public void EveryDroppedValue_HasAReport(string name)
    {
        string root = Directory.CreateTempSubdirectory("corpus-report-").FullName;
        try
        {
            string mbox = Path.Combine(root, "Mail");
            File.WriteAllBytes(mbox, [.. Encoding.ASCII.GetBytes("From - Mon Jan 01 00:00:00 2024\n"), .. File.ReadAllBytes(Path.Combine(Cases, name, "input.eml")), (byte)'\n']);
            var config = new ConversionConfig { Outputs = { new OutputGroupConfig { Name = "Out", Sources = { new SourceConfig { Path = mbox, Type = "mbox" } } } } };
            var report = new ConversionRunner().Run(config, Directory.CreateDirectory(Path.Combine(root, "out")).FullName);
            Assert.NotEmpty(report.IssueSummary);
        }
        finally { Directory.Delete(root, true); }
    }

    /// <summary>A scan reads the same mails and only measures them.</summary>
    [Fact]
    public void Scan_TakesEveryMail()
    {
        string mbox = Path.GetTempFileName();
        try
        {
            string[] cases = Directory.GetDirectories(Cases);
            using (var file = File.Create(mbox))
                foreach (string folder in cases)
                {
                    file.Write("From - Mon Jan 01 00:00:00 2024\n"u8);
                    file.Write(File.ReadAllBytes(Path.Combine(folder, "input.eml")));
                    file.Write("\r\n\r\n"u8);
                }
            var found = new Mail2Pst.Core.Parsing.MboxParser(measureOnly: true, rawSpillThreshold: 4L << 20).Parse(mbox).ToList();
            Assert.Equal(cases.Length, found.Count);
            Assert.All(found, f => Assert.NotNull(f.Message));
        }
        finally { File.Delete(mbox); }
    }
}
