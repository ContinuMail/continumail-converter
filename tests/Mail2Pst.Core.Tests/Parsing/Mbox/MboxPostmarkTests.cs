// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using Mail2Pst.Core.Parsing.Mbox;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing.Mbox;

public class MboxPostmarkTests
{
    private static bool Sniff(string line) =>
        MboxPostmark.IsEnvelopePostmark(Encoding.ASCII.GetBytes(line));

    [Fact]
    public void ValidAsctimePostmark_Matches()
        => Assert.True(Sniff("From sender@host Mon Jan  1 00:00:00 2020"));

    [Fact]
    public void ValidPostmarkWithTimezone_Matches()
        => Assert.True(Sniff("From a@b Tue Feb 10 09:30:15 PST 2021"));

    [Fact]
    public void BodyLineThatStartsWithFrom_DoesNotMatch()
        => Assert.False(Sniff("From x foo bar 12 10:00:00 2020"));

    [Fact]
    public void PlainText_DoesNotMatch()
        => Assert.False(Sniff("Hello, this is not an mbox line"));

    // Thunderbird writes "From - " and the date. It begins a mail there also when the date is damaged.
    [Theory]
    [InlineData("From - Moon Jan 05 10:15:00 2026", "Subject: x", true, null, "Mail")]
    [InlineData("From - Mkn Jan 05 10:15:00 2026", "Subject: x", true, null, "Mail")]
    [InlineData("From - Mon Jan 05 10:15:00 20", "Subject: x", true, null, "Mail")]
    [InlineData("From - MonJJan 05 10:15:00 2026", "Subject: x", true, null, "Mail")]
    [InlineData("From - Moon Jan 05 10:15:00 2026", "and text", true, null, "Text")]
    [InlineData("From - Moon Jan 05 10:15:00 2026", "Subject: x", false, null, "Text")]
    [InlineData("From - Moon Jan 05 10:15:00 2026", "Subject: x", true, false, "Text")]
    [InlineData("From - the meeting on 5 Jan", "Subject: x", true, null, "Text")]
    [InlineData("From - about 10:15 in 2026", "Subject: x", true, null, "Unclear")]
    public void MarkOfThunderbirdWithADamagedDate(string line, string next, bool blank, bool? listed, string expected) =>
        Assert.Equal(expected, MboxPostmark.Classify(Encoding.ASCII.GetBytes(line + "\n"), blank, Encoding.ASCII.GetBytes(next + "\n"), listed).ToString());
}
