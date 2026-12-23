// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>Senders and recipients that are not plain "Name &lt;user@domain&gt;" pairs, from mbox to PST and back.</summary>
public class AddressRoundTripTests
{
    private static (string Mbox, List<string> Warnings) RoundTrip(string headers, Action<PlannedMessage>? edit = null)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string source = Path.Combine(dir.FullName, "source");
            File.WriteAllText(source, "From - Mon Jan 01 00:00:00 2024\n" + headers + "Subject: x\nDate: Tue, 05 Mar 2024 10:41:00 +0100\n\nText\n");
            var planned = new PlannedMessage { TargetFolderPath = new[] { "Inbox" }, Message = Assert.Single(new MboxParser().Parse(source)).Message! };
            edit?.Invoke(planned);
            string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, new[] { planned }, dir.FullName, new ConversionReport()));
            var report = new PstExportRunner().Run(pst, Path.Combine(dir.FullName, "out"), false);
            return (File.ReadAllText(Assert.Single(report.MboxFiles)).ReplaceLineEndings("\n"), report.Warnings.Select(w => w.ToString()!).ToList());
        }
        finally { dir.Delete(true); }
    }

    private static string? Field(string mbox, string name) =>
        Regex.Match(mbox.Split("\n\n")[0], $@"(?m)^{name}:[ ]*(.*(?:\n[ \t].*)*)") is { Success: true } m ? m.Groups[1].Value : null;

    [Theory]
    [InlineData("MAILER-DAEMON")]
    [InlineData("Cron Daemon <root>")]
    [InlineData("root (Cron Daemon)")]
    public void AddressWithoutDomain_ComesBack(string address)
    {
        var (mbox, warnings) = RoundTrip($"From: {address}\nTo: bo@example.org, {address}\nReply-To: {address}\n");
        Assert.Equal(address, Field(mbox, "From"));
        Assert.Equal($"bo@example.org, {address}", Field(mbox, "To"));
        Assert.Equal(address, Field(mbox, "Reply-To"));
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("The Board: Bo Example <bo@example.org>, cara@example.org;, Dan Example <dan@example.org>")]
    [InlineData("undisclosed-recipients:;")]
    [InlineData("bo@example.org")]
    public void UnchangedRecipients_KeepTheirOriginalSpelling(string to) =>
        Assert.Equal(to, Field(RoundTrip($"From: anna@example.com\nTo: {to}\n").Mbox, "To"));

    [Fact]
    public void RecipientRemovedInOutlook_DoesNotComeBack()
    {
        string? to = Field(RoundTrip("From: anna@example.com\nTo: Team: bo@example.org, cara@example.org;\n", p => p.Message.To.RemoveAt(1)).Mbox, "To");
        Assert.Contains("bo@example.org", to);
        Assert.DoesNotContain("cara@example.org", to);
        Assert.DoesNotContain("Team", to);
    }

    [Fact]
    public void NameChangedInOutlook_Wins() =>
        Assert.Contains("New Name", Field(RoundTrip("From: anna@example.com\nTo: Old Name <bo@example.org>\n", p => p.Message.To[0].Name = "New Name").Mbox, "To"));
}
