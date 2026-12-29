// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable

using Mail2Pst.Core;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Reporting;
using Xunit;

namespace Mail2Pst.Integration.Tests;

/// <summary>
/// Deleted mail can be left out. When the line between two mails is damaged, the next mail is a part of the deleted one,
/// and must not go with it.
/// </summary>
public sealed class DeletedMailHoldsMoreTests : IDisposable
{
    private const string Start = "From - Mon Jan 05 10:15:00 2026\r\n";
    private readonly string _dir = Directory.CreateTempSubdirectory("m2p-holds-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    [Theory]
    [InlineData(Start, "0009", "0001", 1, false)]                                     // nothing is damaged
    [InlineData("", "0009", "0001", 1, true)]
    [InlineData("om - Mon Jan 05 10:15:00 2026\r\n", "0009", "0001", 1, true)]
    [InlineData("Frpm - Mon Jan 05 10:15:00 2026\r\n", "0009", "0001", 1, true)]
    [InlineData("the end of a line ", "0009", "0001", 1, true)]                       // the first mark does not begin a line
    [InlineData("the end of a line ", "0009", "0009", 1, true)]                       // so it does not count
    [InlineData("", "0009", "0009", 0, false)]                                        // both are deleted
    [InlineData("", "0009", "00zz", 1, true)]                                         // the first mark is damaged
    public void AMailInsideADeletedOne_IsNotLeftOut(string between, string first, string second, int others, bool holds)
    {
        ConversionReport report = Convert(Start + Mail(1, first) + between + Mail(2, second) + Start + Mail(3, "0001"), drop: true);

        Assert.Equal(holds ? 1 : 0, report.Issues.Count(i => i.Code == "deleted-mail-holds-more" && i.Origin == IssueOrigin.Source));
        Assert.Equal(holds ? 0 : 1, report.Issues.Count(i => i.Code == "deleted-mail-excluded"));
        Assert.Equal(1 + others, report.ConvertedCount);
        Assert.Equal(holds ? RunOutcome.SourceDamaged : RunOutcome.Complete, report.Outcome);
    }

    /// <summary>All bytes are there, but the second mail is only text of the first one. The user is told.</summary>
    [Theory]
    [InlineData("0001", false)]
    [InlineData("0001", true)]
    [InlineData("0009", false)]
    public void AMailInsideAnother_IsReported(string first, bool drop)
    {
        ConversionReport report = Convert(Start + Mail(1, first) + Mail(2, "0001") + Start + Mail(3, "0001"), drop);

        Assert.Single(report.Issues, i => i.Code == "mail-holds-more" && i.Origin == IssueOrigin.Source);
        Assert.DoesNotContain(report.Issues, i => i.Code == "deleted-mail-holds-more");
        Assert.Equal((2, RunOutcome.SourceDamaged), (report.ConvertedCount, report.Outcome));
    }

    /// <summary>A crash can leave zeros over the end of one mail and the start of the next. A single zero is only an odd letter.</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(200, true)]
    public void ZerosOverMails_AreDamage(int zeros, bool damaged)
    {
        string first = Mail(1, "0001"), second = Start + Mail(2, "0001");
        string box = zeros == 1 ? first.Insert(first.Length - 6, "\0") + second : first[..^10] + new string('\0', zeros) + second[60..];
        ConversionReport report = Convert(Start + box + Start + Mail(3, "0001"), drop: false);

        Assert.Equal(damaged ? 1 : 0, report.Issues.Count(i => i.Code == "source-data-damaged" && i.Origin == IssueOrigin.Source));
        Assert.Equal(damaged ? RunOutcome.SourceDamaged : RunOutcome.Complete, report.Outcome);
    }

    /// <summary>No mail program shows what stands behind the last boundary of a mail. When the line before the next mail is damaged, that is where the next mail is.</summary>
    [Theory]
    [InlineData("Grom - Mon Jan  1 00:00:00 2018\r\n{mail}", "mail-holds-more", RunOutcome.SourceDamaged)]
    [InlineData("\u001aFrom - Mon Jan  1 00:00:00 2018\r\n{mail}", "mail-holds-more", RunOutcome.SourceDamaged)]
    [InlineData("{zeros} rest of a mail\r\n\r\n", "source-data-damaged", RunOutcome.SourceDamaged)]
    [InlineData("List footer: see example.com\r\n\r\n", "text-behind-end", RunOutcome.Complete)]
    [InlineData("From: Bo\r\nTo: Ann\r\nSubject: the mail that this one answers\r\nDate: Monday\r\n\r\n", "text-behind-end", RunOutcome.Complete)]     // no mail has such a head
    [InlineData("ContinuMail-Original: 1\r\nAB\r\nAAAA\r\n{mail}", "mail-holds-more", RunOutcome.SourceDamaged)]
    [InlineData(" \r\n\r\n", null, RunOutcome.Complete)]
    public void TextBehindTheEndOfAMail_IsNamed(string behind, string? code, RunOutcome outcome)
    {
        string first = Mail(1, "0001").Replace("text/plain; charset=utf-8\r\n\r\nText 1", "multipart/mixed; boundary=\"b\"\r\n\r\n--b\r\n\r\nText 1\r\n--b--", StringComparison.Ordinal);
        ConversionReport report = Convert(Start + first + behind.Replace("{mail}", Mail(2, "0001")[53..]).Replace("{zeros}", new string('\0', 100)) + Start + Mail(3, "0001"), drop: false);

        Assert.Equal(code is null ? [] : new[] { code }, report.Issues.Select(i => i.Code).Where(c => c is "mail-holds-more" or "source-data-damaged" or "text-behind-end"));
        Assert.Equal((2, outcome), (report.ConvertedCount, report.Outcome));
    }

    /// <summary>What is said about a mail that is left out is only that it was left out.</summary>
    [Fact]
    public void TextBehindTheEndOfADeletedMail_IsNotCalledKept()
    {
        string first = Mail(1, "0009").Replace("text/plain; charset=utf-8\r\n\r\nText 1", "multipart/mixed; boundary=\"b\"\r\n\r\n--b\r\n\r\nText 1\r\n--b--", StringComparison.Ordinal);
        ConversionReport report = Convert(Start + first + "List footer\r\n\r\n" + Start + Mail(3, "0001"), drop: true);

        Assert.DoesNotContain(report.Issues, i => i.Code == "text-behind-end");
        Assert.Equal((1, RunOutcome.Complete), (report.ConvertedCount, report.Outcome));
    }

    [Fact]
    public void ZerosInAnAttachedMail_AreDamage()
    {
        string first = Mail(1, "0001").Replace("text/plain; charset=utf-8\r\n\r\nText 1", "multipart/mixed; boundary=\"b\"\r\n\r\n--b\r\n\r\nText 1\r\n--b\r\nContent-Type: message/rfc822\r\n\r\nFrom: bo@example.com\r\nSubject: inner\r\n\r\nHello " + new string('\0', 4096) + " there\r\n--b--", StringComparison.Ordinal);
        ConversionReport report = Convert(Start + first + Start + Mail(3, "0001"), drop: false);

        Assert.Single(report.Issues, i => i.Code == "source-data-damaged" && i.Origin == IssueOrigin.Source);
        Assert.Equal((2, RunOutcome.SourceDamaged), (report.ConvertedCount, report.Outcome));
    }

    /// <summary>An attached mail can have marks of its own. The export writes them. It is no other mail of the folder.</summary>
    [Theory]
    [InlineData("0001", false, 2)]
    [InlineData("0009", true, 1)]
    public void TheMarksOfAnAttachedMail_AreNoOtherMail(string mark, bool drop, int converted)
    {
        string mail = Mail(1, mark).Replace("text/plain; charset=utf-8", "multipart/mixed; boundary=\"b\"", StringComparison.Ordinal);
        mail = mail[..mail.IndexOf("\r\n\r\n", StringComparison.Ordinal)] + "\r\n\r\n--b\r\nContent-Type: text/plain\r\n\r\nText\r\n--b\r\nContent-Type: message/rfc822\r\nContent-Disposition: attachment\r\n\r\n" + Mail(2, "0001") + "--b--\r\n\r\n";
        ConversionReport report = Convert(Start + mail + Start + Mail(3, "0001"), drop);

        Assert.DoesNotContain(report.Issues, i => i.Code.EndsWith("holds-more", StringComparison.Ordinal));
        Assert.Equal((converted, RunOutcome.Complete), (report.ConvertedCount, report.Outcome));
    }

    /// <summary>The index lists three mails. The one inside another is in the file, and only one that is nowhere is not on this computer.</summary>
    [Theory]
    [InlineData(2, 0)]
    [InlineData(7, 1)]
    public void AMailInsideAnother_IsOnThisComputer(int listed, int missing)
    {
        File.WriteAllText(Path.Combine(_dir, "Box.msf"), """
            // <!-- <mdb:mork:z v="1.4"/> -->
            < <(a=c)> // (f=iso-8859-1)
              (80=ns:msg:db:row:scope:msgs:all)(96=ns:msg:db:table:kind:msgs)(83=message-id)(88=flags)>
            {1:^80 {(k^96:c)(s=9)}
              [1(^83=g1@example.com)(^88=1)]
              [2(^83=gLISTED@example.com)(^88=1)]
              [3(^83=g3@example.com)(^88=1)]}
            """.Replace("LISTED", $"{listed}", StringComparison.Ordinal));
        ConversionReport report = Convert(Start + Mail(1, "0001") + Mail(2, "0001") + Start + Mail(3, "0001"), drop: false, Path.Combine(_dir, "Box.msf"));

        Assert.Single(report.Issues, i => i.Code == "mail-holds-more");
        Assert.Equal(missing, report.Issues.Where(i => i.Code == "mail-not-on-this-computer").Sum(i => i.Count));
    }

    private static string Mail(int n, string mark) =>
        $"X-Mozilla-Status: {mark}\r\nX-Mozilla-Status2: 00000000\r\nFrom: a@example.com\r\nTo: b@example.com\r\nSubject: Mail {n}\r\n" +
        $"Date: Sun, 24 Jun 2018 05:2{n}:45 +0100\r\nMessage-ID: <g{n}@example.com>\r\nMIME-Version: 1.0\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nText {n}\r\n\r\n";

    private ConversionReport Convert(string mbox, bool drop, string? index = null)
    {
        string box = Path.Combine(_dir, "Box");
        File.WriteAllText(box, mbox);
        var config = new ConversionConfig
        {
            DropExpunged = drop,
            Outputs = [new() { Name = "Out", Sources = [new() { Path = box, Type = "mbox", MsfPath = index, TargetFolderPath = ["Box"] }] }],
        };
        return new ConversionRunner().Run(config, Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName);
    }
}
