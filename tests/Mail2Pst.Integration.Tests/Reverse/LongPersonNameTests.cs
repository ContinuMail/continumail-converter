// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using Mail2Pst.Core;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>Outlook 16 crashes at a name of a person with 4,089 letters or more, also when it made the mail itself.</summary>
public sealed class LongPersonNameTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static string Name(int length, char last = 'z') => "Bo " + new string('x', length - 4) + last;

    // Lines of a mail are short, so the name is folded.
    private static string Folded(string name) => string.Join("\r\n ", name[..3].Trim().Split('|').Append(name[3..]));

    private (ConversionReport Report, string Pst) Convert(string fields, bool originals)
    {
        string source = Path.Combine(_dir, "In");
        File.WriteAllText(source, $"From - Tue Jan 05 10:00:00 2027\r\nX-Mozilla-Status: 0001\r\n{fields}\r\nSubject: S\r\nDate: Tue, 5 Jan 2027 10:00:00 +0100\r\nMessage-ID: <m@example.com>\r\n\r\nHi\r\n\r\n");
        var report = new ConversionRunner().Run(new ConversionConfig { KeepOriginals = originals, Outputs = [new() { Name = "O", Sources = [new() { Type = "mbox", Path = source, TargetFolderPath = ["Inbox"] }] }] },
            Path.Combine(_dir, Guid.NewGuid().ToString("N")));
        return (report, report.OutputFiles.Concat(report.Partials.SelectMany(p => Directory.EnumerateFiles(p.DirectoryPath, "*.pst"))).Single());
    }

    private (ExportReport Report, MimeKit.MimeMessage Mail) Export(string pst)
    {
        ExportReport report = new PstExportRunner().Run(pst, Path.Combine(_dir, Guid.NewGuid().ToString("N")), false);
        using var file = File.OpenRead(Assert.Single(report.MboxFiles));
        return (report, new MimeKit.MimeParser(file, MimeKit.MimeFormat.Mbox).ParseMessage());
    }

    [Theory]
    [InlineData(4088, false)]
    [InlineData(4089, true)]
    [InlineData(9000, true)]
    public void LongName_IsShortInOutlookAndComesBackWhole(int length, bool shortened)
    {
        string to = Name(length), from = Name(length, 'a'), sender = Name(length, 'b'), cc = Name(length, 'c');
        foreach (bool originals in new[] { true, false })
        {
            var (report, pst) = Convert($"From: {Folded(from)} <a@example.com>\r\nSender: {Folded(sender)} <s@example.com>\r\nTo: {Folded(to)} <b@example.com>\r\nCc: {Folded(cc)} <c@example.com>", originals);
            Assert.Equal(shortened ? [("person-name-shortened", IssueOrigin.Destination)] : [], report.Issues.Select(i => (i.Code, i.Origin)));
            Assert.Equal(shortened ? RunOutcome.CompleteWithLimitations : RunOutcome.Complete, report.Outcome);
            ReportMailTests.Open(pst, FileAccess.Read, note =>
            {
                string[] names = [note.PC.GetStringProperty(PropertyID.PidTagSentRepresentingName), note.PC.GetStringProperty(PropertyID.PidTagSenderName),
                    .. Enumerable.Range(0, note.RecipientCount).Select(i => note.RecipientsTable.GetStringProperty(i, PropertyID.PidTagDisplayName))];
                Assert.Equal(4, names.Length);
                Assert.All(names, n => Assert.Equal((4088, shortened), (n.Length, n.EndsWith('…'))));
                Assert.Contains(new string('x', length - 4) + "z", note.PC.GetStringProperty(PropertyID.PidTagTransportMessageHeaders));
            });
            var (exported, mail) = Export(pst);
            Assert.Equal(RunOutcome.Complete, exported.Outcome);
            Assert.Equal([from, sender, to, cc], new[] { mail.From.Mailboxes.Single(), mail.Sender, mail.To.Mailboxes.Single(), mail.Cc.Mailboxes.Single() }.Select(m => m?.Name));
        }
    }

    /// <summary>Two names that begin alike are told apart by their address.</summary>
    [Fact]
    public void TwoLongNames_KeepTheirOwnPerson()
    {
        string one = Name(5000, '1'), two = Name(5000, '2');
        var (_, pst) = Convert($"From: A <a@example.com>\r\nTo: {Folded(one)} <1@example.com>,\r\n {Folded(two)} <2@example.com>", originals: false);
        var (report, mail) = Export(pst);
        Assert.Equal(RunOutcome.Complete, report.Outcome);
        Assert.Equal([(one, "1@example.com"), (two, "2@example.com")], mail.To.Mailboxes.Select(m => (m.Name, m.Address)));
    }

    [Fact]
    public void LongNameInAnAttachedMail_ComesBackWhole()
    {
        string name = Name(5000);
        foreach (bool originals in new[] { true, false })
        {
            var (report, pst) = Convert($"From: A <a@example.com>\r\nTo: B <b@example.com>\r\nMIME-Version: 1.0\r\nContent-Type: message/rfc822\r\nContent-Disposition: attachment\r\n\r\nFrom: {Folded(name)} <c@example.com>\r\nTo: {Folded(name)} <d@example.com>", originals);
            Assert.Equal([("person-name-shortened", IssueOrigin.Destination)], report.Issues.Select(i => (i.Code, i.Origin)));
            var (exported, mail) = Export(pst);
            Assert.Equal(RunOutcome.Complete, exported.Outcome);
            var inner = Assert.Single(mail.BodyParts.OfType<MimeKit.MessagePart>()).Message;
            Assert.NotNull(inner);
            Assert.Equal((name, name), (inner.From.Mailboxes.Single().Name, inner.To.Mailboxes.Single().Name));
        }
    }

    /// <summary>Without the header fields the end of the name is nowhere, so it is lost. The same when they say something else.</summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData("other", false)]
    [InlineData("same", true)]
    public void NameThatIsNowhereWhole_IsNamedAsLost(string? headers, bool whole)
    {
        string name = Name(5000);
        var mail = new Core.Models.MailMessage { TransportHeaders = headers is null ? null : $"To: {(headers == "same" ? name : Name(5000, 'q'))} <b@example.com>\r\n" };
        mail.To.Add(new() { Name = name, Email = "b@example.com" });
        Assert.Equal(whole, Core.Writing.LongName.Shorten(mail));
        Assert.Equal(4088, mail.To[0].Name!.Length);
        Assert.Null(Core.Writing.LongName.Shorten(mail));
    }

    [Fact]
    public void NameChangedInOutlook_Counts()
    {
        var (_, pst) = Convert($"From: {Folded(Name(5000))} <a@example.com>\r\nTo: B <b@example.com>", originals: false);
        ReportMailTests.Open(pst, FileAccess.ReadWrite, note =>
        {
            note.PC.SetStringProperty(PropertyID.PidTagSentRepresentingName, "Eve");
            note.PC.SetStringProperty(PropertyID.PidTagSenderName, "Eve");
        });
        Assert.Equal("Eve", Export(pst).Mail.From.Mailboxes.Single().Name);
    }
}
