// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Text;
using Mail2Pst.Core.Reverse;
using MimeKit;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

/// <summary>What the seal of the values of Outlook covers. Two mails that differ in more than the breaks of their lines must not share one.</summary>
public class OutlookValueDigestTests
{
    private const string A = "--a\nContent-Type: text/plain\n\nA\n", B = "--a\nContent-Type: text/plain\n\nB\n", Outer = "--o\nContent-Type: text/plain\n\nB\n";
    private const string Attached = "Subject: s\nContent-Type: message/rfc822\n\nSubject: inside\nFrom: a@example.com\n\nText\n";

    private static string Digest(string mail)
    {
        using var stream = new MemoryStream(Encoding.Latin1.GetBytes(mail));
        return Convert.ToHexString(OriginalFormat.Digest(OutlookValueField.Load(stream), _ => true));
    }

    private static string Nested(string inner, string rest) => $"Content-Type: multipart/mixed; boundary=o\n\n--o\nContent-Type: multipart/mixed; boundary=a\n\n{inner}--a--\n{rest}--o--\n";

    [Fact]
    public void PartInAnotherGroup_IsAnotherMail() => Assert.NotEqual(Digest(Nested(A + B, "")), Digest(Nested(A, Outer)));

    [Theory]
    [InlineData("Subject: inside", "Subject: another")]
    [InlineData("From: a@example.com\n", "")]
    [InlineData("Text", "Test")]
    [InlineData("Subject: s\n", "Subject: t\n")]
    [InlineData("Subject: s\n", "Subject: s\nSubject: s\n")]
    public void ChangedMail_IsAnotherMail(string from, string to) => Assert.NotEqual(Digest(Attached), Digest(Attached.Replace(from, to)));

    [Fact]
    public void OtherBreaksOfLines_AreTheSameMail() =>
        Assert.Equal(Digest(Attached), Digest(Attached.Replace("Subject: inside", "Subject:\n inside").Replace("\n", "\r\n") + "\r\n"));
}
