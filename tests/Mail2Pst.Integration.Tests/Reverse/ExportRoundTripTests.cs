// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using Mail2Pst.TestSupport;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

public class ExportRoundTripTests
{
    [Fact]
    public void SameMessageIdInMultipleFolders_KeepsEachCopyAndItsReadState()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            const string id = "<shared@example.org>";
            var planned = new[] { "Inbox", "All Mail", "Project" }.Select(folder => new PlannedMessage
            {
                TargetFolderPath = new[] { "Test", folder },
                Message = new MailMessage
                {
                    MessageId = id, Subject = "Shared message", IsRead = folder != "Inbox",
                    From = new MailAddress { Email = "sender@example.org" },
                    TextBody = "From the team\r\n>From an earlier message"
                }
            }).ToArray();
            string pst = Assert.Single(new PstWriter().WritePlan(
                new PstOutputPlan { Name = "Labels" }, planned, dir.FullName,
                new Mail2Pst.Core.Reporting.ConversionReport()));
            var report = new PstExportRunner().Run(pst, Path.Combine(dir.FullName, "out"), false);
            Assert.Equal(0, report.SkippedCount);
            foreach (var copy in planned)
            {
                string folder = copy.TargetFolderPath[^1];
                string path = Assert.Single(report.MboxFiles, p => Path.GetFileName(p) == folder);
                var item = Assert.Single(new MboxParser().Parse(path)).Message!;
                Assert.Equal(id, item.MessageId);
                Assert.Equal(copy.Message.IsRead, item.IsRead);
                Assert.Equal(copy.Message.TextBody, item.TextBody!.TrimEnd().ReplaceLineEndings("\r\n"));
            }
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void DeliveryTime_WithoutTransportHeaders_SurvivesPstAndMbox()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var sent = new DateTimeOffset(2026, 2, 10, 23, 55, 0, TimeSpan.Zero);
            var delivered = sent.AddMinutes(20);
            var planned = new PlannedMessage
            {
                TargetFolderPath = new[] { "Inbox" },
                Message = new MailMessage
                {
                    Subject = "Across midnight", TextBody = "Body",
                    From = new MailAddress { Email = "sender@example.org" },
                    Date = sent, ReceivedDate = delivered
                }
            };
            string pst = Assert.Single(new PstWriter().WritePlan(
                new PstOutputPlan { Name = "Times" }, new[] { planned }, dir.FullName,
                new Mail2Pst.Core.Reporting.ConversionReport()));
            Assert.Null(Assert.Single(PstMailReader.EnumerateMessages(pst)).Message.TransportHeaders);
            var report = new PstExportRunner().Run(pst, Path.Combine(dir.FullName, "out"), false);
            string path = Assert.Single(report.MboxFiles);
            var parsed = Assert.Single(new MboxParser().Parse(path)).Message!;
            Assert.Equal(sent, parsed.Date);
            Assert.Equal(delivered, parsed.ReceivedDate);
            string wire = File.ReadAllText(path);
            Assert.Contains("Delivery-Date: Wed, 11 Feb 2026 00:15:00 +0000", wire);
            Assert.DoesNotContain("\nReceived:", wire);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void LongMessageIdsWithSemicolons_KeepDistinctReplyChains()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string prefix = new string('x', 47) + ";" + new string('y', 265);
            var planned = new List<PlannedMessage>();
            foreach (string tag in new[] { "a", "b" })
            {
                string root = $"<{prefix}{tag}@example.org>";
                string parent = $"<{tag}-parent@example.org>";
                Add(root, null, null);
                Add(parent, root, root);
                Add($"<{tag}-child@example.org>", parent, $"{root} {parent}");
            }

            void Add(string id, string? reply, string? references) => planned.Add(new PlannedMessage
            {
                TargetFolderPath = new[] { "Threads" },
                Message = new MailMessage
                {
                    Subject = $"Message {planned.Count}", TextBody = "Body",
                    From = new MailAddress { Email = "sender@example.org" },
                    MessageId = id, InReplyTo = reply, References = references
                }
            });

            string pst = Assert.Single(new PstWriter().WritePlan(
                new PstOutputPlan { Name = "Threads" }, planned, dir.FullName,
                new Mail2Pst.Core.Reporting.ConversionReport()));
            var report = new PstExportRunner().Run(pst, Path.Combine(dir.FullName, "out"), false);
            var exported = new MboxParser().Parse(Assert.Single(report.MboxFiles))
                .ToDictionary(result => result.Message!.Subject!, result => result.Message!);
            Assert.Equal(planned.Count, exported.Count);
            foreach (var item in planned)
            {
                var actual = exported[item.Message.Subject!];
                Assert.Equal(item.Message.MessageId, actual.MessageId);
                Assert.Equal(item.Message.InReplyTo, actual.InReplyTo);
                Assert.Equal(item.Message.References, actual.References);
            }
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void LegacySubject_RepairSurvivesMboxAndLeavesSourcePstIntact()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            const string raw = "Søren\u0092s update \u0097 2025\u00962026";
            var planned = new PlannedMessage
            {
                TargetFolderPath = new[] { "Inbox" },
                Message = new MailMessage
                {
                    Subject = raw, TextBody = "Original",
                    From = new MailAddress { Email = "sender@example.org" }
                }
            };
            string pst = Assert.Single(new PstWriter().WritePlan(
                new PstOutputPlan { Name = "Legacy" }, new[] { planned }, dir.FullName,
                new Mail2Pst.Core.Reporting.ConversionReport()));
            byte[] original = File.ReadAllBytes(pst);
            Assert.Equal(raw, Assert.Single(PstMailReader.EnumerateMessages(pst)).Message.Subject);
            var report = new PstExportRunner().Run(pst, Path.Combine(dir.FullName, "out"), false);
            var parsed = Assert.Single(new MboxParser().Parse(Assert.Single(report.MboxFiles)));
            Assert.Equal("Søren’s update — 2025–2026", parsed.Message!.Subject);
            Assert.Single(report.Warnings);
            Assert.Equal(0, report.SkippedCount);
            Assert.Equal(original, File.ReadAllBytes(pst));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void DiscreteReplyRecipients_RoundTripThroughPstAndMboxWithoutTransportHeaders()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var message = new PlannedMessage
            {
                TargetFolderPath = new[] { "Native" },
                Message = new MailMessage
                {
                    Source = new SourceReference(),
                    Subject = "Reply targets",
                    From = new MailAddress { Email = "sender@example.org" },
                    ReplyTo = new List<MailAddress>
                    {
                        new() { Name = "Zo\u00eb", Email = "sales@example.org" },
                        new() { Email = "support@example.org" },
                    },
                    TextBody = "No transport headers",
                }
            };
            var files = new PstWriter().WritePlan(
                new PstOutputPlan { Name = "Native" }, new[] { message }, dir.FullName,
                new Mail2Pst.Core.Reporting.ConversionReport());
            var pst = Assert.Single(files);
            var stored = Assert.Single(PstMailReader.EnumerateMessages(pst)).Message;
            Assert.Null(stored.TransportHeaders);
            Assert.NotNull(stored.ReplyRecipientEntries);
            var report = new PstExportRunner().Run(pst, Path.Combine(dir.FullName, "out"), includeEmpty: false);
            var result = Assert.Single(new MboxParser().Parse(Assert.Single(report.MboxFiles)));
            Assert.True(result.Success);
            Assert.Equal(new[] { "sales@example.org", "support@example.org" }, result.Message!.ReplyTo.Select(r => r.Email));
            Assert.Equal("Zo\u00eb", result.Message.ReplyTo[0].Name);
        }
        finally { dir.Delete(true); }
    }

    // Headline gate: a NESTED profile -> forward ConversionRunner -> PST -> reverse export -> mbox tree,
    // re-parsed with our own MboxParser. Asserts nested folder structure via RELATIVE output paths (leaf
    // names would lose hierarchy and collide), per-folder message counts, and per-message fidelity.
    [Fact]
    public void ForwardThenReverse_PreservesNestedStructureCountsAndFields()
    {
        using GeneratedProfile profile = new ThunderbirdProfileBuilder()
            .WithAccount("alice@example.com", "imap.example.com")
            .WithFolder("InboxSrc", messageCount: 3)
            .WithFolder("SentSrc", messageCount: 2)
            .WithFolder("EmptySrc", messageCount: 0)
            .Build();

        // Map the three sources to a NESTED destination via explicit TargetFolderPath:
        //   Parent/Inbox (3), Sent (2), Empty (0).
        GeneratedFolder inbox = profile.Folders.First(f => f.Name == "InboxSrc");
        GeneratedFolder sent = profile.Folders.First(f => f.Name == "SentSrc");
        GeneratedFolder empty = profile.Folders.First(f => f.Name == "EmptySrc");
        var config = new ConversionConfig { Outputs = { new()
        {
            Name = "Archive", MaxSizeMB = 50_000, FolderMapping = FolderMappingMode.Mirror, IncludeEmptyFolders = true,
            Sources =
            {
                new SourceConfig { Type = "mbox", Path = inbox.FilePath, TargetFolderPath = new List<string> { "Parent", "Inbox" } },
                new SourceConfig { Type = "mbox", Path = sent.FilePath,  TargetFolderPath = new List<string> { "Sent" } },
                new SourceConfig { Type = "mbox", Path = empty.FilePath, TargetFolderPath = new List<string> { "Empty" } },
            },
        }}};

        string convertDir = Path.Combine(Path.GetTempPath(), "m2p-rt-conv-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(convertDir);
        string outRoot = Path.Combine(Path.GetTempPath(), "m2p-rt-out-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (outputs, _) = RoundTripHarness.Convert(config, convertDir);
            string pst = Assert.Single(outputs);

            ExportReport report = new PstExportRunner().Run(pst, outRoot, includeEmpty: true);
            Assert.Equal(5, report.MessagesExported);
            Assert.Equal(0, report.SkippedCount);

            var countByPath = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string mbox in report.MboxFiles)
            {
                int n = 0;
                foreach (ParseResult r in new MboxParser().Parse(mbox))
                {
                    Assert.True(r.Success);
                    MailMessage m = r.Message!;
                    Assert.StartsWith("Generated message", m.Subject);
                    Assert.Equal("sender@example.com", m.From!.Email);
                    Assert.Contains(m.To, a => a.Email == "alice@example.com");
                    Assert.Contains("Synthetic body", m.TextBody ?? m.HtmlBody ?? string.Empty);
                    n++;
                }
                string relative = Path.GetRelativePath(ThunderbirdProfileWriter.MailRoot(outRoot), mbox).Replace(Path.DirectorySeparatorChar, '/');
                countByPath[relative] = n;
            }

            // Nested structure via relative paths (not leaf names).
            Assert.Equal(3, countByPath["Parent.sbd/Inbox"]);
            Assert.Equal(2, countByPath["Sent"]);
            Assert.Equal(0, countByPath["Parent"]);   // structural parent: empty mbox + Parent.sbd/
            Assert.Equal(0, countByPath["Empty"]);    // empty leaf, emitted because includeEmpty=true

            // No warnings expected on this clean fixture. If a benign one ever appears, document + filter it
            // here rather than loosening the assertion.
            // The generated mail does not say whether it was read, which is a notice.
            Assert.Equal(["read-state-missing"], report.Issues.Select(i => i.Code).Distinct());
            Assert.Equal(Mail2Pst.Core.Reporting.RunOutcome.Complete, report.Outcome);
        }
        finally
        {
            Directory.Delete(convertDir, true);
            if (Directory.Exists(outRoot)) Directory.Delete(outRoot, true);
        }
    }
}
