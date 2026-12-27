// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing.Mime;
using MimeKit;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing.Mime;

/// <summary>Header fields that must arrive in the PST exactly as the mail states them.</summary>
public class MailFieldTests
{
    private static MailMessage Map(string headers, List<string>? warnings = null)
    {
        using var mime = MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(headers.TrimEnd('\n').Replace("\n", "\r\n") + "\r\n\r\nbody\r\n")));
        return new MimeMessageMapper().Map(mime, new SourceReference(), warnings ?? new List<string>());
    }

    [Theory]
    [InlineData("Subject: =?utf-8?Q?=20=20Budget=20=20=202024=20=09final=20=20?=", "  Budget   2024 \tfinal  ")]
    [InlineData("Subject: one\n\ttwo\n three", "one two three")]
    [InlineData("Subject:no space", "no space")]
    [InlineData("Subject: =?utf-8?Q?bl=C3=A5?=\n =?utf-8?Q?b=C3=A6r?=", "blåbær")]
    [InlineData("Subject:", "")]
    public void Subject_KeepsItsWhiteSpace(string header, string expected) => Assert.Equal(expected, Map(header).Subject);

    [Fact]
    public void NoSubject_StaysMissing() => Assert.Null(Map("From: a@example.com").Subject);

    [Fact]
    public void TwoInReplyToIds_AreBothStored() =>
        Assert.Equal("<q1@example.com> <q2@example.com>", Map("In-Reply-To: <q1@example.com>\n <q2@example.com>").InReplyTo);

    [Fact]
    public void Sender_IsNotOverwrittenByFrom()
    {
        var m = Map("From: Mona <mona@example.com>\nSender: Sam <sam@example.com>");
        Assert.Equal("mona@example.com", m.From!.Email);
        Assert.Equal("sam@example.com", m.Sender!.Email);
        Assert.Equal("Sam", m.Sender.Name);
    }

    [Fact]
    public void ExtraFrom_IsKeptAndReported()
    {
        var warnings = new ForwardWarnings();
        var m = Map("From: Anna <anna@example.com>, Dora <dora@example.com>", warnings);
        Assert.Equal("dora@example.com", Assert.Single(m.AdditionalFrom).Email);
        Assert.Contains("dora@example.com", m.TransportHeaders);
        // A known limitation of what Outlook shows.
        Assert.True(Assert.Single(warnings.Classified()) is { Code: "additional-from", Origin: Mail2Pst.Core.Reporting.IssueOrigin.Destination });
    }

    [Theory]
    [InlineData("Personal", 1)]
    [InlineData("private", 2)]
    [InlineData("Company-Confidential", 3)]
    [InlineData("Normal", 0)]
    [InlineData("something else", 0)]
    public void Sensitivity_IsRead(string value, int expected) => Assert.Equal(expected, Map("Sensitivity: " + value).Sensitivity);

    [Theory]
    [InlineData("X-MSMail-Priority: High", MailImportance.High)]
    [InlineData("X-MSMail-Priority: Low", MailImportance.Low)]
    [InlineData("Priority: urgent", MailImportance.High)]
    [InlineData("Priority: non-urgent", MailImportance.Low)]
    [InlineData("Importance: normal\nPriority: urgent", MailImportance.High)]     // as Thunderbird shows it
    public void OtherPriorityFields_SetTheImportance(string headers, MailImportance expected) => Assert.Equal(expected, Map(headers).Importance);

    [Fact]
    public void ReceiptRequest_ThreadIndexAndTopic_AreRead()
    {
        var m = Map("Disposition-Notification-To: anna@example.com\nThread-Topic: Budget\nThread-Index: Adn5a6xEdmpUb0hGSlq+zpEW9SrTIQ==");
        Assert.True(m.ReadReceiptRequested);
        Assert.Equal("Budget", m.ThreadTopic);
        Assert.Equal(22, m.ThreadIndex!.Length);
    }

    [Theory]
    [InlineData("Thread-Index: ???")]
    [InlineData("Thread-Index: AAAA")]   // shorter than the 22 bytes every index has
    public void InvalidThreadIndex_IsIgnored(string header) => Assert.Null(Map(header).ThreadIndex);

    [Theory]
    [InlineData("Status: RO\nX-Status: AF", true, true, true)]
    [InlineData("Status: O\nX-Status: A", false, true, false)]
    [InlineData("X-Status: F", false, false, true)]
    [InlineData("X-Status: AF\nX-Mozilla-Status: 0001", true, false, false)]   // Thunderbird's own state wins
    public void XStatus_GivesReplyAndStar(string headers, bool read, bool replied, bool flagged)
    {
        var m = Map(headers);
        Assert.Equal((read, replied, flagged), (m.IsRead, m.IsReplied, m.IsFlagged));
    }

    [Fact]
    public void Draft_IsRecognisedAndKeepsItsSettings()
    {
        var m = Map("Date: Tue, 05 Mar 2024 10:45:00 +0100\nX-Mozilla-Draft-Info: internal/draft; vcard=0;\n receipt=0\nX-Mozilla-Status: 0001");
        Assert.True(m.IsDraft);
        Assert.Contains("X-Mozilla-Draft-Info: internal/draft; vcard=0;\r\n receipt=0\r\n", m.TransportHeaders);
        Assert.DoesNotContain("X-Mozilla-Status", m.TransportHeaders);
    }

    [Fact]
    public void StoredHeaders_KeepTheirOrderAroundContentFields()
    {
        var m = Map("From: a@example.com\nContent-Language: da-DK\nX-One: 1\nMIME-Version: 1.0\nContent-Type: text/plain\nX-Last: 2");
        Assert.Equal(new[] { "From", "Content-Language", "X-One", "MIME-Version", "Content-Type", "X-Last" },
            m.TransportHeaders!.Split("\r\n", System.StringSplitOptions.RemoveEmptyEntries).Select(l => l[..l.IndexOf(':')]));
    }
}
