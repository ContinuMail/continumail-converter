// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

/// <summary>What was made faster says the same as the slow way.</summary>
public class ShortCutTests
{
    [Fact]
    public void WhiteSpaceIsCollapsedAsBefore()
    {
        static string Slow(string? value) => Regex.Replace(value ?? "", @"\s+", " ").Trim();
        for (int c = 0; c <= 0xFFFF; c++)
            foreach (string s in new[] { $"a{(char)c}b", $"{(char)c}a b{(char)c}", $"a {(char)c} b", $"a{(char)c}{(char)c}" }) Assert.Equal(Slow(s), MailComparison.Collapse(s));
        foreach (string? s in new[] { null, "", " ", "\t\r\n", "a", "a b", " a  b\r\n c " }) Assert.Equal(Slow(s), MailComparison.Collapse(s));
    }

    [Theory]
    [InlineData("From: Anna <anna@example.com>\r\nTo: a@example.com, b@example.com\r\n", false)]
    [InlineData("From: Anna\r\n <anna@example.com>\r\nTo: a@example.com\r\n", false)]
    [InlineData("Subject: x\r\n", false)]
    [InlineData("", false)]
    [InlineData("From: anna@example.com, bo@example.org\r\n", true)]
    [InlineData("From: Anna <anna@example.com>\r\n\tBo <bo@example.org>\r\n", true)]
    [InlineData("fROM : anna@example.com,\n bo@example.org\n", true)]
    [InlineData("From: anna@example.com\r\nX: y\r\nFrom: bo@example.org\r\n", true)]
    [InlineData("From: A\u0085B <anna@example.com>, C\u2028D <bo@example.org>\r\n", true)]
    [InlineData("From: Anna, Bo\r\n", true)]
    [InlineData("From-X: a@example.com, b@example.com\r\n", false)]
    [InlineData("From: anna@example.com\r\n", false)]
    [InlineData("From: \"Anna\"  <anna@example.com> \r\n", false)]
    [InlineData("From: =?utf-8?q?=C3=98st_A=2E?=\r\n =?UTF-8?B?w5hzdA==?= <anna@example.com>\r\n", false)]
    [InlineData("From: anna@example.com (Anna) Bo <>\r\n", true)]
    [InlineData("From: <anna@example.com> =?utf-8?q?Bo?=\r\n", true)]
    [InlineData("From: Anna <> Bo <>\r\n", true)]
    public void OnlyMailWithOneAuthorForSureIsPassedOver(string block, bool may) => Assert.Equal(may, AuthorsMark.MayNameSeveral(block));

    private static readonly string[] Pieces = ["From", "from:", ":", ": ", "\r\n", "\n", "\r\n ", "\n\t", " ", "a@example.com", "<a@example.com>", "Anna", "\"x, y\"", "\"x\"", ",", ";", "<>", "< >", "=?utf-8?q?a=2Cb?=", "=?utf-8?q?a,b?=", "=?utf-8?q?a@b?=", "(c)", "(", ")", "\\", "\u0085", "\u2028", "G:", "X-", "From a x\n", "[", "]", "\"", "\u00A0", "."];

    /// <summary>Whatever is passed over has no second author when all fields are read.</summary>
    [Fact]
    public void NobodyIsPassedOver()
    {
        var random = new Random(24);
        int passed = 0;
        for (int i = 0; i < 60_000; i++)
        {
            string block = random.Next(4) == 0 ? "" : "From: ";
            for (int n = random.Next(1, 9); n > 0; n--) block += Pieces[random.Next(Pieces.Length)];
            if (AuthorsMark.MayNameSeveral(block)) continue;
            passed++;
            Assert.True(Mail2Pst.Core.Parsing.Mime.AddressField.Mailboxes(StoredHeaders.Parse(block, out _), MimeKit.HeaderId.From).Count < 2, System.Text.Json.JsonSerializer.Serialize(block));
        }
        Assert.InRange(passed, 1000, 59_000);
    }
}
