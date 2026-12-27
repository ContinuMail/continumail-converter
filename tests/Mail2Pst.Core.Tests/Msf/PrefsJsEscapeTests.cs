// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using Mail2Pst.Core.Msf;
using Xunit;

namespace Mail2Pst.Core.Tests.Msf;

/// <summary>What Thunderbird 162 and 153.9.0 gave for each of these when they read a file of settings. Null: they ignored the setting.</summary>
public class PrefsJsEscapeTests
{
    [Theory]
    [InlineData("a\\x07b", "a\u0007b")]
    [InlineData("a\\x41b", "aAb")]
    [InlineData("a\\u0007b", "a\u0007b")]
    [InlineData("a\\'b", "a'b")]
    [InlineData("a\\ud83d\\ude00b", "a\ud83d\ude00b")]
    [InlineData("a\\ufffeb", "a\ufffeb")]
    [InlineData("a\u0007\tb", "a\u0007\tb")]
    [InlineData("a\\x00b", null)]
    [InlineData("a\\u0000b", null)]
    [InlineData("a\\tb", null)]
    [InlineData("a\\/b", null)]
    [InlineData("a\\ud800b", null)]
    // Not tried in Thunderbird: too short, or no number.
    [InlineData("a\\x4", null)]
    [InlineData("a\\x+4", null)]
    [InlineData("a\\", null)]
    public void Codes_AreThoseOfThunderbird(string raw, string? expected)
    {
        Assert.Equal(expected is not null, PrefsJsEscape.TryUnescape(raw, out string text));
        Assert.Equal(expected ?? "", text);
    }
}
