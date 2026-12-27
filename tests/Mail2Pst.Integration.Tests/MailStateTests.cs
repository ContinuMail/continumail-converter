// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Reporting;
using Xunit;

namespace Mail2Pst.Integration.Tests;

/// <summary>Read, star and tag of a mail are those that Thunderbird or Gmail stored for it.</summary>
public sealed class MailStateTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("m2p-state-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static string Mail(string subject, string fields = "") =>
        $"From a@example.com Thu Jan  1 00:00:00 2026\n{fields}From: anna@example.com\nSubject: {subject}\n\ntext\n\n";

    // A row is `offset|id|flags|keywords`. A row without a place or an ID has "-".
    private static string Index(params string[] rows) =>
        "< <(a=c)> (80=ns:msg:db:row:scope:msgs:all)(96=ns:msg:db:table:kind:msgs)(88=flags)(89=message-id)(CE=storeToken)(82=keywords) >\n{1:^80 {(k^96:c)(s=9)} " +
        string.Concat(rows.Select((row, i) =>
        {
            string[] r = row.Split('|');
            return $"[{i + 1:X}(^88={r[2]})(^82={r[3].Replace("$", "\\$")}){(r[1] == "-" ? "" : $"(^89={r[1]})")}{(r[0] == "-" ? "" : $"(^CE={r[0]})")}] ";
        })) + "}\n";

    private (ConversionReport Report, string[] State) Convert(string mbox, string? index = null, bool drop = false)
    {
        string path = Path.Combine(_dir, "Inbox"), output = Directory.CreateDirectory(Path.Combine(_dir, Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes(mbox));
        if (index is not null) File.WriteAllText(path + ".msf", index);
        var config = new ConversionConfig
        {
            DropExpunged = drop,
            Outputs = { new OutputGroupConfig { Name = "Out", Sources = { new SourceConfig { Path = path, Type = "mbox", MsfPath = index is null ? null : path + ".msf" } } } },
        };
        var report = new ConversionRunner().Run(config, output);
        return (report, PstReader.Read(report.WrittenFiles()).SelectMany(f => f.Messages).OrderBy(m => m.Subject)
            .Select(m => $"{m.Subject}{(m.IsRead ? " read" : "")}{(m.IsFlagged ? " star" : "")}{string.Concat(m.Categories.Select(c => " " + c))}").ToArray());
    }

    private static string Codes(ConversionReport report) => string.Join(" ", report.IssueSummary.Select(i => $"{i.Code}:{i.Origin}:{i.Count}"));

    // Made with Thunderbird 162 and a new profile: seven mails, of which 1 and 2 have the same ID, and 3 and 4 none.
    // Read, star and tags were changed and one mail deleted after the index was first saved. Thunderbird showed
    // this state before and after a restart. The marks in the mails are set back here, so that only the index knows.
    [Fact]
    public void ChangesAfterTheFirstSave_Count()
    {
        string folder = Path.Combine(AppContext.BaseDirectory, "fixtures", "thunderbird");
        string mbox = File.ReadAllText(Path.Combine(folder, "state-appended.mbox"));
        foreach (string mark in new[] { "0001", "0004", "0005" }) mbox = mbox.Replace("X-Mozilla-Status: " + mark, "X-Mozilla-Status: 0000");
        var (report, state) = Convert(mbox, File.ReadAllText(Path.Combine(folder, "state-appended.msf")));
        Assert.Equal(["state 1 read", "state 2 star Important", "state 3 read Work", "state 4 star", "state 5", "state 6", "state 7 read star"], state);
        Assert.Equal("category-name-may-differ:notice:2 deleted-mail-kept:notice:1", Codes(report));
    }

    [Fact]
    public void SharedAndMissingIds_MatchByPosition()
    {
        string a = Mail("a", "Message-ID: <same@example.com>\n"), b = Mail("b", "Message-ID: <same@example.com>\n"), c = Mail("c");
        var (report, state) = Convert(a + b + c, Index("0|same@example.com|1|", $"{a.Length}|same@example.com|4|$label1", $"{a.Length + b.Length}|md5:x|5|"));
        Assert.Equal(["a read", "b star Important", "c read star"], state);
        Assert.Equal("category-name-may-differ:notice:1", Codes(report));
    }

    [Theory]
    [InlineData("-|same@example.com|1|", "-|same@example.com|4|", true, "")]
    [InlineData("-|same@example.com|1|", "-|same@example.com|1|", false, " read")]   // it does not matter which
    [InlineData("-|same@example.com|1|", "-|same@example.com|1|$label1", true, " read")]
    [InlineData("-|-|1|", "-|-|4|", true, "")]
    [InlineData("-|-|1|", "-|-|5|", true, " read")]
    public void StateThatCannotBePlaced_IsReported(string first, string second, bool reported, string read)
    {
        string id = first.Contains("same") ? "Message-ID: <same@example.com>\n" : "";
        var (report, state) = Convert(Mail("a", id) + Mail("b", id), Index(first, second));
        Assert.Equal(["a" + read, "b" + read], state);
        Assert.Equal(reported ? "incomplete" : "complete", report.OutcomeName);
        Assert.Equal(reported ? 2 : 0, report.IssueSummary.Where(i => i.Code == "state-unassigned" && i.Origin == "converter").Sum(i => i.Count));
    }

    [Fact]
    public void RowAtAPlaceWithAnotherId_IsNotForThisMail()
    {
        // The index is older than the file. Its first row stands where another mail begins now.
        var (_, state) = Convert(Mail("a", "Message-ID: <new@example.com>\nX-Mozilla-Status: 0001\n") + Mail("b", "Message-ID: <old@example.com>\n"), Index("0|old@example.com|4|"));
        Assert.Equal(["a read", "b star"], state);
    }

    [Fact]
    public void OwnStatus_BeatsTheRowOfACopy()
    {
        var (_, state) = Convert(Mail("a", "Message-ID: <same@example.com>\n") + Mail("b", "Message-ID: <same@example.com>\nX-Mozilla-Status: 0000\n"),
            Index("0|same@example.com|5|$label1"));
        Assert.Equal(["a read star Important", "b"], state);
    }

    [Theory]
    [InlineData("0", "b read")]          // the row stands at the first mail
    [InlineData("-", "a read|b read")]   // no place: nobody knows which copy was deleted
    public void DeletedRow_LeavesOutOnlyTheMailAtItsPlace(string place, string kept)
    {
        var (report, state) = Convert(Mail("a", "Message-ID: <same@example.com>\n") + Mail("b", "Message-ID: <same@example.com>\n"), Index(place + "|same@example.com|9|"), drop: true);
        Assert.Equal(kept.Split('|'), state);
        Assert.Contains(place == "0" ? "deleted-mail-excluded:notice:1" : "deleted-mail-kept:notice:2", Codes(report));
    }

    [Fact]
    public void RowAtTheRightPlaceWithAnotherId_IsReported()
    {
        var (report, _) = Convert(Mail("a", "Message-ID: <new@example.com>\n"), Index("0|old@example.com|4|$label1"));
        Assert.Contains("state-unassigned:converter:1", Codes(report));
    }

    [Theory]
    [InlineData("Starred", "Status: RO", "gmail-language-unknown:converter:1 gmail-labels-unverified:notice:1")]
    [InlineData("Entwürfe", "X-Mozilla-Status: 0001", "gmail-language-unknown:converter:1 gmail-labels-unverified:notice:1")]
    [InlineData("Starred", "X-Mozilla-Status: 0001", "gmail-labels-unverified:notice:1")]   // Thunderbird's own star counts
    [InlineData("Work", "Status: RO", "")]
    public void StarOrDraftOfAnUnknownLanguage_IsReported(string label, string status, string reported)
    {
        var (report, _) = Convert(Mail("a", $"X-Gmail-Labels: {label}\n{status}\n"));
        Assert.Equal(reported, Codes(report));
    }

    [Fact]
    public void OldCopyOfAMail_IsNoUnclearState()
    {
        string a = Mail("a", "Message-ID: <same@example.com>\n"), b = Mail("b", "Message-ID: <same@example.com>\n");
        var (report, _) = Convert(a + b + Mail("c", "Message-ID: <same@example.com>\n"), Index("0|same@example.com|1|", $"{a.Length}|same@example.com|4|"));
        Assert.DoesNotContain("state-unassigned", Codes(report));
    }

    [Fact]
    public void NoReadState_IsCountedOnce()
    {
        var (report, state) = Convert(Mail("a") + Mail("b", "Status: O\n") + Mail("c"));
        Assert.Equal(["a", "b", "c"], state);   // as in Thunderbird
        Assert.Equal("read-state-missing:notice:2", Codes(report));
        Assert.Equal((RunOutcome.Complete, 0), (report.Outcome, report.ExitCode));
    }

    [Fact]
    public void GmailLabelsOfAnUnknownLanguage_AreReported()
    {
        var (report, _) = Convert(Mail("a", "X-Gmail-Labels: Foo,Bar\n") + Mail("b", "X-Gmail-Labels: Foo\nX-Mozilla-Status: 0001\n"));
        Assert.Equal("gmail-language-unknown:converter:1", Codes(report));
        Assert.Equal("incomplete", report.OutcomeName);
    }
}
