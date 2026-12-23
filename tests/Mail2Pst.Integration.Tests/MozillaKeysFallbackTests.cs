// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Reporting;
using Xunit;

namespace Mail2Pst.Integration.Tests;

// Thunderbird keeps tags in the .msf index and mirrors them in X-Mozilla-Keys.
// Standalone mbox files have only the header; the index wins when present.
public class MozillaKeysFallbackTests
{
    private static string Msg(string id, string keys) =>
        $"From s@e Thu Jan 01 00:00:00 2026\nMessage-ID: {id}\nSubject: t\n" +
        $"X-Mozilla-Keys: {keys}\n\nbody\n\n";

    private const string MsfWithWorkTag =
        "< <(a=c)> (80=ns:msg:db:row:scope:msgs:all)(96=ns:msg:db:table:kind:msgs)(88=flags)(89=message-id)(8A=keywords) >\n" +
        "{1:^80 {(k^96:c)} [1(^88=0)(^89=a@h)(^8A=Work)] }";

    private static IReadOnlyList<ReadBackMessage> Convert(string mbox, string? msf)
    {
        string dir = Path.Combine(Path.GetTempPath(), "m2p-keys-" + Guid.NewGuid());
        Directory.CreateDirectory(dir);
        var config = new ConversionConfig
        {
            Outputs = { new OutputGroupConfig { Name = "Out",
                Sources = { new SourceConfig { Path = mbox, Type = "mbox", MsfPath = msf } } } },
        };
        ConversionReport report = new ConversionRunner().Run(config, dir);
        return PstReader.Read(report.WrittenFiles()).SelectMany(f => f.Messages).ToList();
    }

    [Fact]
    public void StandaloneMbox_KeepsTagsFromHeader()
    {
        string mbox = Path.GetTempFileName();
        File.WriteAllText(mbox, Msg("<a@h>", "$label1 Custom NonJunk" + new string(' ', 60)) + Msg("<b@h>", ""));
        try
        {
            var read = Convert(mbox, null);
            Assert.Equal(new[] { "Important", "Custom" }, read.Single(m => m.MessageId == "<a@h>").Categories);
            Assert.Empty(read.Single(m => m.MessageId == "<b@h>").Categories);
        }
        finally { File.Delete(mbox); }
    }

    [Fact]
    public void MsfTags_ReplaceStaleHeaderTags()
    {
        string mbox = Path.GetTempFileName(), msf = Path.GetTempFileName();
        File.WriteAllText(mbox, Msg("<a@h>", "Removed"));
        File.WriteAllText(msf, MsfWithWorkTag);
        try
        {
            Assert.Equal(new[] { "Work" }, Convert(mbox, msf).Single().Categories);
        }
        finally { File.Delete(mbox); File.Delete(msf); }
    }
}
