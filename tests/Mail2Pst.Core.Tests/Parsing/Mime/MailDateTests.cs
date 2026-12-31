// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reporting;
using MimeKit;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing.Mime;

public class MailDateTests
{
    private static string? Utc(string text) => MailDate.Read(text)?.Time.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.FFF", CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("Mon, 5 Jan 2026 10:15:00 +0100", "2026-01-05 09:15:00")]
    [InlineData("5 Jan 2026 9:05 -0530", "2026-01-05 14:35:00")]
    [InlineData("Mon, 5 Jan (a (b; 11:00) c) 2026 10 : 15 : 00 -0500 (EST)", "2026-01-05 15:15:00")]
    [InlineData("Wed, 31 Dec 2025 10:15:60 +0000", "2025-12-31 10:16:00")]      // a leap second
    [InlineData("Wed, 31 Dec 2025 23:59:60 +0000", "2026-01-01 00:00:00")]
    [InlineData("Mon, 5 Jan 2026 10.15.00 +0100", "2026-01-05 09:15:00")]
    [InlineData("Mon, 5 Jan 2026 10.15 +0100", "2026-01-05 09:15:00")]
    [InlineData("Mon, 5 Jan 2026 10:15:00.123 +0100", "2026-01-05 09:15:00.123")]
    [InlineData("Mon, 5 Jan 2026 9:5:3 +0100", "2026-01-05 08:05:03")]
    [InlineData("Mon, 5 Jan 2026 10:15:00 PM +0100", "2026-01-05 21:15:00")]
    [InlineData("Mon, 5 Jan 2026 12:15 AM GMT", "2026-01-05 00:15:00")]
    [InlineData("Mon, 5 Jan 2026 10:15:00 +01:00", "2026-01-05 09:15:00")]
    [InlineData("Mon, 5 Jan 2026 10:15:00 +01", "2026-01-05 09:15:00")]
    [InlineData("Mon, 5 Jan 2026 10:15:00 GMT+0100", "2026-01-05 09:15:00")]
    [InlineData("Mon, 5 Jan 2026 10:15:00 PST-0800", "2026-01-05 18:15:00")]
    [InlineData("Mon, 5 Jan 2026 10:15:00 +0100 GMT", "2026-01-05 09:15:00")]
    [InlineData("Mon, 5 Jan 2026 10:15:00 \"GMT\"", "2026-01-05 10:15:00")]
    [InlineData("Mon, 5 Jan 2026 10:15:00 edt", "2026-01-05 14:15:00")]
    [InlineData("Mon, 6 Jul 2026 10:15:00 CEST", "2026-07-06 08:15:00")]
    [InlineData("Mon, 5 Jan 2026 10:15:00 cet", "2026-01-05 09:15:00")]
    [InlineData("Mon, 5 Jan 2026 10:15:00 CET+0100", "2026-01-05 09:15:00")]
    [InlineData("Mon, 5 Jan 2026 10:15:00 EET", "2026-01-05 08:15:00")]
    [InlineData("Mon, 5 Jan 2026 10:15:00 JST", "2026-01-05 01:15:00")]
    [InlineData("Mon, 5 Jan 2026 10:15:00 NZDT", "2026-01-04 21:15:00")]
    [InlineData("Mon, 5 Jan 2026 10:15:00 -0000", "2026-01-05 10:15:00")]
    [InlineData("Mon, 5 Jan 126 10:15:00 Z", "2026-01-05 10:15:00")]
    [InlineData("5 Jan 26 10:15 UT", "2026-01-05 10:15:00")]
    [InlineData("5 Jan 99 10:15 UTC", "1999-01-05 10:15:00")]
    [InlineData("Mon, 05-January-2026 10:15:00 +0100", "2026-01-05 09:15:00")]
    [InlineData("Mon Jan  5 10:15:00 2026 +0100", "2026-01-05 09:15:00")]
    [InlineData("Mon Jan  5 10:15:00 +0100 2026", "2026-01-05 09:15:00")]
    [InlineData("Mon Jan  5 10:15:00 EST 2026", "2026-01-05 15:15:00")]
    [InlineData("Monday, January 5, 2026 10:15 AM +0100", "2026-01-05 09:15:00")]
    [InlineData("2026-01-05T10:15:00+01:00", "2026-01-05 09:15:00")]
    [InlineData("2026-01-05 10:15:00Z", "2026-01-05 10:15:00")]
    [InlineData("10:15 5 Jan 2026 +0100", "2026-01-05 09:15:00")]
    [InlineData("man, 5 jan 2026 10:15:00 +0100", "2026-01-05 09:15:00")]
    [InlineData("2026/01/05 10:15:00 +0100", "2026-01-05 09:15:00")]
    [InlineData("2026.1.5 10:15:00 +0100", "2026-01-05 09:15:00")]
    [InlineData("Mon, 5 Jan 2026 - 10:15:00 +0100", "2026-01-05 09:15:00")]
    [InlineData("Mon, 5 Jan 2026 @ 10:15:00 +0100", "2026-01-05 09:15:00")]
    [InlineData("Lun, 5 Janv. 2026 10:15:00 +0100", "2026-01-05 09:15:00")]
    [InlineData("tir, 5 maj 2026 10:15:00 +0200", "2026-05-05 08:15:00")]
    [InlineData("man, 5. okt 2026 10:15:00 +0200", "2026-10-05 08:15:00")]
    [InlineData("Sa, 5. Dez 2026 10:15:00 +0100", "2026-12-05 09:15:00")]
    public void ReadsWhatIsCertain(string text, string utc)
    {
        Assert.Equal(utc, Utc(text));
        Assert.True(MailDate.Read(text)!.Value.ZoneCertain);
    }

    [Theory]
    [InlineData("Mon, 5 Jan 2026 10:75:00 +0100")]
    [InlineData("Mon, 5 Jan 2026 10:15:61 +0100")]
    [InlineData("Mon, 5 Jan 2026 24:00:00 +0100")]     // the start of this day or of the next
    [InlineData("Mon, 5 Jan 2026 25:15:00 +0100")]
    [InlineData("Mon, 5 Jan 2026 14:15:00 AM +0100")]
    [InlineData("Mon, 5 Jan 2026")]
    [InlineData("Mon, 5 Jan 2026 +0100")]
    [InlineData("Mon, 5 Jan 2026 1015 +0100")]
    [InlineData("Mon, 5 Jan 2026 10:15.30 +0100")]     // seconds, or a part of a minute
    [InlineData("Mon, 5 Jan 2026 10:15:00 11:15:00 +0100")]
    [InlineData("Mon, 31 Feb 2026 10:15:00 +0100")]
    [InlineData("05/01/2026 10:15:00 +0100")]          // May or January
    [InlineData("Mon, 5 Jan 2026 (10:15:00 +0100)")]
    [InlineData("5 marraskuuta 2026 10:15:00 +0100")]   // November in Finnish
    [InlineData("10:15:00 +0100")]
    [InlineData("0")]
    [InlineData("")]
    [InlineData(null)]
    public void NeverInventsATime(string? text) => Assert.Null(MailDate.Read(text));

    /// <summary>Digits of other scripts are digits for a pattern, but no number. Nor may the rest be read as another date.</summary>
    [Theory]
    [InlineData("Mon, \u0661\u0663 May 2024 10:15:00 +0100")]
    [InlineData("Mon, 1\u0663 May 2024 10:15:00 +0100")]
    [InlineData("Mon, \u06613 May 2024 10:15:00 +0100")]
    [InlineData("Mon, 13 May \u0662\u0660\u0662\u0664 10:15:00 +0100")]
    [InlineData("Mon, 13 May 202\u0664 10:15:00 +0100")]
    [InlineData("Mon, 13 May 20\u0662\u0664 10:15:00 +0100")]
    [InlineData("Mon, 13 May 2024\u0664 10:15:00 +0100")]
    [InlineData("Mon, 13 May 2024 1\u0660:15:00 +0100")]
    [InlineData("Mon, 13 May 2024 \u06610:15:00 +0100")]
    [InlineData("Mon, 13 May 2024 10:1\u0665:00 +0100")]
    [InlineData("Mon, 13 May 2024 10:\u0661\u0665 +0100")]
    [InlineData("Mon, 13 May 2024 10:15:0\u0660 +0100")]
    [InlineData("Mon, 13 May 2024 10:15:\u0660\u0660 +0100")]
    [InlineData("Mon, 13 May 2024 10.15.\u0660\u0660 +0100")]
    [InlineData("Mon, 13 May 2024 10:15:00.12\u0663 +0100")]
    [InlineData("Mon, 13 May 2024 10:15:00 +0\u0661\u0660\u0660")]
    [InlineData("Mon, 13 May 2024 10:15:00 +010\u0660")]
    [InlineData("Mon, 13 May 2024 10:15:00 +01:\u0660\u0660")]
    [InlineData("Mon, 13 May 2024 10:15:00 GMT+\u0661")]
    [InlineData("Mon May 1\u0663 10:15:00 2024 +0100")]
    [InlineData("Mon May 13 10:15:00 202\u0664 +0100")]
    [InlineData("Mon May 13 10:15:00 +01\u0660\u0660 2024")]
    [InlineData("May 1\u0663, 2024 10:15:00 +0100")]
    [InlineData("202\u0664-05-13T10:15:00+01:00")]
    [InlineData("2024-0\u0665-13T10:15:00+01:00")]
    [InlineData("2024-05-1\u0663T10:15:00+01:00")]
    [InlineData("10:15 1\u0663 May 2024 +0100")]
    [InlineData("10:15 13 May 202\u0664 +0100")]
    [InlineData("Mon, 1\u096D May 2024 10:15:00 +0100")]          // Devanagari
    [InlineData("Mon, 1\uFF13 May 2024 10:15:00 +0100")]          // the wide digits of Japanese
    public void DigitsOfOtherScripts_AreNoDate(string text) => Assert.Null(MailDate.Read(text));

    /// <summary>Where nothing is read from them they do no harm.</summary>
    [Theory]
    [InlineData("Mon, 13 May 2024 10:15:00 +0100 (\u0661\u0663)")]
    [InlineData("Mon, 13 May 2024 10:15:00.0000000\u0663 +0100")]
    public void DigitsOfOtherScripts_BesideTheDate(string text) => Assert.Equal("2024-05-13 09:15:00", Utc(text));

    [Theory]
    [InlineData("10:15:00", "10:15:00")]
    [InlineData("10:15:00 BST", "09:15:00")]           // British or Bangladesh
    [InlineData("10:15:00 IST", "10:15:00")]           // India, Israel or Ireland
    [InlineData("10:15:00 AST", "14:15:00")]           // Atlantic or Arabia
    [InlineData("10:15:00 NST", "13:45:00")]           // Newfoundland or Nepal
    [InlineData("10:15:00 A", "10:15:00")]              // RFC 5322 4.3: the letters were used with both signs
    [InlineData("10:15:00 Romance Standard Time", "10:15:00")]
    [InlineData("10:15:00 EST5EDT", "10:15:00")]
    [InlineData("10:15:00 +1500", "10:15:00")]
    [InlineData("10:15:00 +0190", "10:15:00")]
    [InlineData("10:15:00 GMT+1", "09:15:00")]
    [InlineData("10:15:00 CET+0200", "08:15:00")]
    public void ZoneThatIsNotCertain_IsSaid(string time, string utc)
    {
        Assert.Equal("2026-01-05 " + utc, Utc("Mon, 5 Jan 2026 " + time));
        Assert.False(MailDate.Read("Mon, 5 Jan 2026 " + time)!.Value.ZoneCertain);
    }

    private static (MailMessage Mail, string[] Issues) Map(string header)
    {
        var mime = MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(header + "Subject: s\n\nx\n")));
        var warnings = new ForwardWarnings();
        MailMessage mapped = new MimeMessageMapper().Map(mime, new SourceReference(), warnings);
        MailInventory.Compare(mime, mapped, warnings);
        Assert.All(warnings.Classified(), w => Assert.Equal(IssueOrigin.Source, w.Origin));
        return (mapped, warnings.Classified().Select(w => w.Code).ToArray());
    }

    private const string Good = "Date: Mon, 5 Jan 2026 10:00:00 +0100\n", Hop = "Received: from a by b; Mon, 5 Jan 2026 ";

    [Theory]
    [InlineData("Date: Mon, 5 Jan 2026 10:75:00 +0100\n", null, null, "date-unreadable")]
    [InlineData("Date: Mon, 5 Jan 1600 10:00:00 +0100\n", null, null, "date-unreadable")]
    [InlineData("Date: Mon, 5 Jan 2026 10:00:00 IST\n", "10:00", null, "date-zone-uncertain")]
    [InlineData(Hop + "11:59:60 +0100\n" + Good, "09:00", "11:00", "")]
    [InlineData(Hop + "12:00:00 +0100 (CET; summer)\n" + Hop + "11:30:00 +0100\n" + Good, "09:00", "11:00", "")]
    [InlineData(Hop + "12:75:00 +0100\n" + Hop + "11:30:00 +0100\n" + Good, "09:00", "10:30", "date-unreadable")]
    [InlineData("Received: from p (HELO WORKGROUP\\) (192.0.2.1) by b; Mon, 5 Jan 2026 12:00:00 +0100\n" + Hop + "11:30:00 +0100\n" + Good, "09:00", "11:00", "")]
    [InlineData("Received: from p (HELO WORKGROUP\\) by b; Mon, 5 Jan 2026 12:00:00 +0100 (CET)\n" + Good, "09:00", "11:00", "")]
    [InlineData("Received: from p (HELO foo :( by b; Mon, 5 Jan 2026 12:00:00 +0100\n" + Good, "09:00", "11:00", "")]
    [InlineData("Received: from p ([192.0.2.1] helo=(x) by b; Mon, 5 Jan 2026 12:00:00 +0100\n" + Good, "09:00", "11:00", "")]
    [InlineData("Received: from \"a(b\" by b; Mon, 5 Jan 2026 12:00:00 +0100\n" + Good, "09:00", "11:00", "")]
    [InlineData("Received: from \"a(b\" by b (x); Mon, 5 Jan 2026 12:00:00 +0100 (c)\n" + Good, "09:00", "11:00", "")]
    [InlineData("Received: from \"a by b; Mon, 5 Jan 2026 12:00:00 +0100\n" + Good, "09:00", "11:00", "")]
    [InlineData("Received: from p (a\\) by b; Mon, 5 Jan 2026 12:75:00 +0100\n" + Hop + "11:30:00 +0100\n" + Good, "09:00", "10:30", "date-unreadable")]
    [InlineData("Received: from p (tls; bits=256) by b\n" + Hop + "11:30:00 +0100\n" + Good, "09:00", "10:30", "")]
    [InlineData("Received: from p (tls; Mon, 5 Jan 2026 08:00:00 +0100) by b; Mon, 5 Jan 2026 12:00:00 +0100\n" + Good, "09:00", "11:00", "")]
    [InlineData(Hop + "12:00:00 +0100;\n" + Hop + "11:30:00 +0100\n" + Good, "09:00", "11:00", "")]
    [InlineData(Hop + "12:00:00 +0100 ; ;\n" + Hop + "11:30:00 +0100\n" + Good, "09:00", "11:00", "")]
    [InlineData("Received: from a by b;\n" + Hop + "11:30:00 +0100\n" + Good, "09:00", "10:30", "")]
    [InlineData("Received: from a by b for <c@example.org>, Mon, 5 Jan 2026 12:00:00 +0100\n" + Hop + "11:30:00 +0100\n" + Good, "09:00", "10:30", "date-unreadable")]
    [InlineData("Received: from a by b\n" + Hop + "11:30:00 +0100\n" + Good, "09:00", "10:30", "")]
    [InlineData(Hop + "12:00:00 IST\n" + Good, "09:00", "12:00", "date-zone-uncertain")]
    [InlineData(Good + "Delivery-Date: Mon, 5 Jan 2026\n", "09:00", null, "date-unreadable")]
    [InlineData("Date: Mon, \u0665 Jan 2026 10:00:00 +0100\n", null, null, "date-unreadable")]
    [InlineData("Date: =?utf-8?B?TW9uLCDZpSBKYW4gMjAyNiAxMDowMDowMCArMDEwMA==?=\n", null, null, "date-unreadable")]
    [InlineData(Hop + "1\u0662:00:00 +0100\n" + Hop + "11:30:00 +0100\n" + Good, "09:00", "10:30", "date-unreadable")]
    [InlineData("Received: from a by b for <c@example.org>, Mon, \u0665 Jan 2026 12:00:00 +0100\n" + Hop + "11:30:00 +0100\n" + Good, "09:00", "10:30", "date-unreadable")]
    [InlineData(Good + "Delivery-Date: Mon, 5 Jan 202\u0666 12:00:00 +0100\n", "09:00", null, "date-unreadable")]
    [InlineData(Good + "Expires: Mon, \u0665 Jan \u0662\u0660\u0662\u0666 \u0661\u0660:\u0660\u0660\n", "09:00", null, "date-unreadable")]
    [InlineData(Good + "Expires: 0\n", "09:00", null, "")]
    [InlineData(Good + "Expires: Mon, 5 Jan 2026 99:00\n", "09:00", null, "date-unreadable")]
    public void MailWithOddTimes_IsRightOrReported(string header, string? sent, string? received, string issue)
    {
        var (mail, issues) = Map(header);
        Assert.Equal(sent, mail.Date?.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture));
        Assert.Equal(received, mail.ReceivedDate?.UtcDateTime.ToString("HH:mm", CultureInfo.InvariantCulture));
        Assert.Equal(issue, string.Join(' ', issues));
    }

    [Fact]
    public void FileWithADateInOtherDigits_HasNone()
    {
        Assert.Null(MimeMessageMapper.FileDate("Mon, 1\u0663 May 2024 10:15:00 +0100"));
        Assert.NotNull(MimeMessageMapper.FileDate("Mon, 13 May 2024 10:15:00 +0100"));
        Assert.False(MailDate.Says("Mon, 1\u0663 May 2024 10:15:00 +0100", new(2024, 5, 13, 9, 15, 0, TimeSpan.Zero)));
    }

    /// <summary>A PST of version 0.3 has midnight for this field. The export must not put that in its place.</summary>
    [Fact]
    public void FieldOfAnEarlierVersion_IsStillTheOneOfTheMail()
    {
        const string leap = "Wed, 31 Dec 2025 10:15:60 +0000";
        Assert.True(MailDate.Says(leap, new(2025, 12, 31, 10, 16, 0, TimeSpan.Zero)));
        Assert.True(MailDate.Says(leap, new(2025, 12, 31, 0, 0, 0, TimeSpan.Zero)));
        Assert.False(MailDate.Says(leap, new(2025, 12, 31, 10, 15, 0, TimeSpan.Zero)));
    }
}
