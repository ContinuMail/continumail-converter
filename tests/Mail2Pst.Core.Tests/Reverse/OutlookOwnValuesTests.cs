// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Text;
using Mail2Pst.Core.Reverse.Items;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

/// <summary>The values are those that Outlook 16 stored in contacts, groups and appointments that it made itself.</summary>
public class OutlookOwnValuesTests
{
    private const string Nobody = "554E4B4E4F574E3A554E4B4E4F574E00", NobodyEntry = "00000000812B1FA4BEA310199D6E00DD010F540200000000556E6B6E6F776E00554E4B4E4F574E00556E6B6E6F776E00",
        Correlator = "S:00062008-0000-0000-c000-000000000046:InTransitMessageCorrelator";

    private static MeetingValue Value(object value) => MeetingValue.Of(Guid.Empty, 1, value is string s && s.StartsWith("hex ", StringComparison.Ordinal) ? Convert.FromHexString(s[4..]) : value);
    private static bool Silent(string key, object value, string? note = null, params (string Key, object Value)[] others)
    {
        var all = new Dictionary<string, MeetingValue> { [key] = Value(value) };
        foreach (var (other, said) in others) all[other] = Value(said);
        return OutlookOwnValues.Reason(key, all.GetValueOrDefault, note) is not null;
    }

    [Theory]
    [InlineData("003B", "hex " + Nobody, "hex 534D54503A414E4E404558414D504C452E434F4D00")]
    [InlineData("0C1D", "hex " + Nobody, "hex 534D54503A414E4E404558414D504C452E434F4D00")]
    [InlineData("0041", "hex " + NobodyEntry, "hex 00000000812B1FA4BEA310199D6E00DD010F540200000000416E6E00534D545000616E6E406578616D706C652E636F6D00")]
    [InlineData("0C19", "hex " + NobodyEntry, "hex 00")]
    [InlineData("0042", "Unknown", "Ann Lee")]
    [InlineData("0C1A", "Unknown", "Unknown caller")]
    [InlineData("0064", "UNKNOWN", "SMTP")]
    [InlineData("0C1E", "UNKNOWN", "EX")]
    [InlineData("0065", "Unknown", "ann@example.com")]
    [InlineData("0C1F", "Unknown", "ann@example.com")]
    [InlineData(Correlator, "hex B4A426414E035246AA76481B168D9A3B", "hex 416E6E204C65652C2031393830000000")]     // "Ann Lee, 1980"
    [InlineData("S:InTransitMessageCorrelator", "hex D19A29D0A3B05940A31620840F382816", "Ann Lee")]
    public void Only_the_value_that_says_nobody_is_silent(string key, string own, string other)
    {
        Assert.True(Silent(key, own));
        Assert.False(Silent(key, other));
    }

    [Theory]
    [InlineData("Note line 1\r\n\r\nLine 3", "Note line 1\r\n\r\nLine 3\r\n", true)]
    [InlineData("Note line 1", "Note line 1\r\n\r\nLine 3", true)]
    [InlineData("Note line 1\n\nLine", "Note line 1\r\n\r\nLine 3", true)]
    [InlineData("Line 3", "Note line 1\r\n\r\nLine 3", false)]
    [InlineData("Note line 1", null, false)]
    [InlineData("Another text", "Note line 1", false)]
    public void A_preview_is_silent_only_when_it_repeats_the_start_of_the_text(string preview, string? note, bool silent)
    {
        Assert.Equal(silent, Silent("3FD9", preview, note));
        Assert.Equal(silent, Silent("6619", preview, note));
        Assert.False(Silent("6619", "hex 00000000AABB", note));        // the documented meaning of 6619, a name in Exchange
    }

    [Fact]
    public void The_proof_of_a_flag_is_silent_when_it_is_the_time_of_delivery()
    {
        var time = new DateTime(2026, 12, 26, 11, 14, 52, DateTimeKind.Utc);
        Assert.True(Silent("C85BF", time, null, ("0E06", time)));
        Assert.False(Silent("C85BF", time, null, ("0E06", time.AddSeconds(1))));
        Assert.False(Silent("C85BF", time));
    }

    [Fact]
    public void What_follows_from_private_or_from_a_flag_is_silent_only_with_it()
    {
        Assert.True(Silent("002B", true, null, ("0036", 2)));
        Assert.True(Silent("002B", true, null, ("0036", 1)));
        Assert.False(Silent("002B", true, null, ("0036", 3)));
        Assert.False(Silent("002B", true));
        Assert.True(Silent("0002", true));
        Assert.True(Silent("0002", false, null, ("0036", 2)));
        Assert.False(Silent("0002", false));
        Assert.True(Silent("0C17", true, null, ("1090", 2)));
        Assert.True(Silent("0063", true, null, ("1090", 2)));
        Assert.False(Silent("0C17", true));
        Assert.False(Silent("0063", true, null, ("1090", 0)));
    }

    [Fact]
    public void Nothing_else_is_silent() => Assert.False(Silent("3A19", "Unknown") || Silent("S:Another", "hex B4A426414E035246AA76481B168D9A3B"));
}
