// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>One mail with an odd field may not hold back a whole mailbox when nothing of it is lost.</summary>
public class OddFieldTests
{
    private static readonly string[] Ids = ["<a@example.com> (comment)", "(comment) <a@example.com>", "a@example.com", "<a@example.com> <b@example.com>", "<a@example.com><b@example.com>", "text <a@example.com>",
        "<a @example.com>", "<a@example.com", "a@example.com>", "<>", "", "<> <a@example.com>", "=?utf-8?Q?=3Ca=40example=2Ecom=3E?=", "<bl\u00e5@example.com>", "<bl\u00c3\u00a5@example.com>", "<a@example.com>,<b@example.com>",
        "<a@example.com>\n <b@example.com>", "<a\n @example.com>", "\"<a@example.com>\"", "<<a@example.com>>", "<a@@example.com>", "<a>", "<\"a b\"@example.com>", "<a@example.com>;", "<a@example.com> <a@example.com>",
        "> <a@example.com>", "Your message of \"Mon\" <a@example.com>", "<\t a@example.com >", "<a<b@example.com>", "<a@example.com>x<b@example.com>", "<a\u0001@example.com>"];
    private static readonly string[] Dates = ["Mon, 06 Dec 2027 09:00:00 +0100", "", "nonsense", "Mon, 31 Feb 2027 09:00:00 +0100", "Mon, 06 Dec 2027 25:00:00 +0100", "Mon, 06 Dec 2027 24:00:00 +0100", "Mon, 06 Dec 2027 09:00:60 +0100",
        "Fri, 01 Jan 1500 00:00:00 +0000", "Mon, 01 Jan 1601 00:00:00 +0000", "Fri, 31 Dec 9999 23:59:59 -1200", "Mon, 06 Dec 0027 09:00:00 +0100", "6/12/2027 09:00", "2027-12-06T09:00:00Z", "Mon, 06 Dec 2027\n 09:00:00 +0100",
        "=?utf-8?Q?Mon,_06_Dec_2027_09:00:00_+0100?=", "Mon, 06 Dec 2027 09:00:00 +0100 x", "\"Mon, 06 Dec 2027 09:00:00 +0100\""];
    private static readonly string[] Levels = ["", "1", "5", "1 (Highest)", "0", "9", "high", "x", "Urgent", "non-urgent", "low, high", "\u00c6"];
    // Everybody in these is known, so nothing is lost.
    private static readonly string[] People = ["", "<>", "Anna", "Anna <>", "a@example.com (Anna)", "\u00c6b <a@example.com>", "=?utf-8?Q?=C6b?= <a@example.com>", "=?xx-none?Q?=C6b?= <a@example.com>", "=?iso-8859-1?Q?=C6b <a@example.com>",
        "Anna <a@example.com>;", "<@relay.example.com:a@example.com>", "Anna <@one.example.com,@two.example.com:a@example.com>", "undisclosed-recipients:;", "\"unclosed <a@example.com>", "<a@example.com> Anna"];
    private static readonly string[] Subjects = ["", "  two", "=?utf-8?Q?a b?=", "=?utf-8?Q?=C3?= =?utf-8?Q?=A6?=", "\u00c6b", "=?xx-none?Q?=C6b?=", "=?utf-8?B?w4Zi", "a\n b", "a \n  b", "a\u0001b", "a\tb", "x  ", "=?utf-8?Q?a=0D=0Ab?=", "Re:", ": x", "=?utf-8?Q?_a_?="];
    private static readonly string[] Types = ["", "text", "text/plain; charset=", "text/plain; charset=\"utf-8", "text/plain; charset=xx-none", "text/plain; charset=utf-8", "text/plain; charset=iso-8859-1; charset=utf-8", "text/plain; charset=utf-16", "text /plain", "x",
        "multipart/mixed", "multipart/mixed; boundary=x", "message/rfc822", "application/octet-stream"];

    private static readonly (string Name, string Value)[] Usual = [("Message-ID", "<n@example.net>"), ("From", "Anna Example <anna@example.com>"), ("To", "Bo Example <bo@example.org>"), ("Subject", "Mail"),
        ("Date", "Mon, 06 Dec 2027 09:00:00 +0100"), ("Content-Type", "text/plain; charset=iso-8859-1")];

    private static string Mail(string field, string value) =>
        string.Concat(Usual.Where(f => f.Name != field).Append((Name: field, Value: value)).Select(f => $"{f.Name}: {f.Value}\n")) + "\ncaf\u00e9\n";

    public static TheoryData<string, bool> Fields()
    {
        var all = new TheoryData<string, bool>();
        foreach (string field in new[] { "Message-ID", "In-Reply-To", "References", "Date", "Delivery-Date", "Expires", "Expiry-Date", "Received", "X-Priority", "Priority", "Importance", "X-MSMail-Priority",
            "From", "To", "Cc", "Bcc", "Reply-To", "Sender", "Subject", "Thread-Topic", "Content-Type" }) { all.Add(field, false); all.Add(field, true); }
        return all;
    }

    private static IEnumerable<string> Values(string field) => field switch
    {
        "Message-ID" or "In-Reply-To" or "References" => Ids,
        "Received" => Dates.Select(d => "from a by b; " + d),
        "Date" or "Delivery-Date" or "Expires" or "Expiry-Date" => Dates,
        "Subject" or "Thread-Topic" => Subjects,
        "Content-Type" => Types,
        _ when field.Contains("Priority") || field == "Importance" => Levels,
        _ => People,
    };

    [Theory]
    [MemberData(nameof(Fields))]
    public void NothingIsLost_SoNothingIsHeldBack(string field, bool attached)
    {
        var held = new List<string>();
        foreach (string value in Values(field))
        {
            string mail = Mail(field, value);
            if (attached) mail = "From: c@example.com\nSubject: outer\nDate: Mon, 06 Dec 2027 09:00:00 +0100\nContent-Type: multipart/mixed; boundary=out\n\n--out\n\nouter\n--out\nContent-Type: message/rfc822\n\n" + mail + "--out--\n";
            var back = OriginalBytesTests.RoundTrip(mail);
            Assert.Equal(OriginalBytesTests.Escaped(mail), back.First);
            string codes = string.Join(", ", back.Reading.Concat(back.Import.Issues.Concat(back.Report.Issues).Where(i => i.Origin == IssueOrigin.Converter).Select(i => i.Code)));
            if (codes.Length > 0) held.Add($"{value.Replace("\n", "\\n")} -> {codes}");
        }
        Assert.True(held.Count == 0, string.Join('\n', held));
    }

    private const string Head = "From: a@example.com\nSubject: s\nDate: Mon, 06 Dec 2027 09:00:00 +0100\n", Outer = "--m1\nContent-Type: text/plain\n\ntext\n";
    private const string Receipt = "Content-Type: message/disposition-notification\n\nOriginal-Message-ID: <q@example.com>\nDisposition: manual-action/MDN-sent-manually; displayed\n\n";

    [Theory]
    [InlineData("X-\nMessage-ID: <a@example.com>\n" + Head + "\ntext\n")]                   // the first line is no field
    [InlineData("Some words\nReferences: <b@example.com>\nMessage-ID: <a@example.com>\n" + Head + "\ntext\n")]
    [InlineData("To: Bo <b@example.org>\n\tbh=a/F+A=;\n" + Head + "\ntext\n")]                   // a line of another field
    [InlineData(Head + "Content-Typ\n\ntext\n")]
    [InlineData(Head + "Content-Type\nX-A: b\nContent-T r: base64\n\ntext\n")]
    [InlineData("Content-T r: base64\n" + Head + "Content-Type: text/plain\n\ntext\n")]
    [InlineData("Sender: Sam <sam@example.com>\nTo: b@example.org\nSubject: s\n\ntext\n")]      // no author
    [InlineData("Fr@m: Anna <a@example.com>\nSender: Sam <sam@example.com>\nTo: b@example.org\n\ntext\n")]
    [InlineData(Head + "Content-Type: multipart/report; report-type=delivery-status; boundary=\"m1\"\n")]
    [InlineData(Head + "Content-Type: multipart/report; report-type=delivery-status; boundary=\"m1\"\n\n" + Outer + "--m1--\n")]
    [InlineData(Head + "Content-Type: multipart/report; report-type=other; boundary=\"m1\"\n\n" + Outer + "--m1\n" + Receipt + "--m1--\n")]
    [InlineData(Head + "Content-Type: multipart/report; report-type=disposi:tion-notification; boundary=\"m1\"\n\n" + Outer + "--m1\n" + Receipt + "--m1--\n")]
    [InlineData(Head + "Content-Type: multipart/alternative; boundary=\"m1\"\n\n--m1\n" + Outer + "--m1--\n")]        // a part without anything
    [InlineData(Head + "Content-Type: multipart/mixed; boundary=\"m1\"\n\n--m1\n--m1\nContent-Type: message/rfc822\n\n" + Head + "\ninner\n--m1--\n")]
    [InlineData(Head + "Content-Type: multipart/mixed; boundary=\"m1\"\n\n--m1\nContent-Type: multipart/mixed; boundary=\"f1\"\n--m1\nContent-Type: message/rfc822; name=\"a.eml\"\n\n" + Head + "\ninner\n--m1--\n")]
    public void AnOddMail_IsNotHeldBack(string mail)
    {
        var back = OriginalBytesTests.RoundTrip(mail);
        Assert.Equal(OriginalBytesTests.Escaped(mail), back.First);
        string codes = string.Join(", ", back.Reading.Concat(back.Import.Issues.Concat(back.Report.Issues).Where(i => i.Origin == IssueOrigin.Converter).Select(i => i.Code)));
        Assert.True(codes.Length == 0, codes + "\n" + mail);
    }

    /// <summary>A group without parts has no place in the PST, and the import says so. The export has nothing to add.</summary>
    [Theory]
    [InlineData(Head + "Content-Type: multipart/mixed; boundary=\"m1\"\n\n--m1\nContent-Type: multipart/mixed; boundary=\"f1\"\nX-A: b\n\n--m1\nContent-Type: text/plain; x=y\n\ntext\n--m1--\n")]
    public void WhatTheImportSaid_IsNotSaidAgain(string mail)
    {
        var back = OriginalBytesTests.RoundTrip(mail);
        Assert.Equal(OriginalBytesTests.Escaped(mail), back.First);
        Assert.Equal(["part-fields-omitted"], back.Reading);
        Assert.DoesNotContain(back.Report.Issues, i => i.Origin == IssueOrigin.Converter);
    }

    /// <summary>These people are nowhere in Outlook but in the text of the header.</summary>
    [Theory]
    [InlineData("To", "Anna <anna@@example.com>")]
    [InlineData("To", "Anna anna@example.com")]
    [InlineData("To", "<@relay.example.com:anna@@example.com>")]
    [InlineData("From", "Anna <mailto:a@example.com>")]
    [InlineData("Sender", "a@example.com, b@example.com")]
    [InlineData("Sender", "Team: a@example.com, b@example.com;")]
    public void APersonWhoIsMissing_IsStillReported(string field, string value) =>
        Assert.Contains("address-changed", OriginalBytesTests.RoundTrip(Mail(field, value)).Reading);

    [Theory]
    [InlineData("Message-ID", "<a@example.com> (comment)")]
    [InlineData("In-Reply-To", "text <a@example.com>")]
    [InlineData("References", "<a@@example.com>")]
    [InlineData("Date", "=?utf-8?Q?Mon,_06_Dec_2027_09:00:00_+0100?=")]
    [InlineData("Received", "from a by b; Mon, 06 Dec 2027 25:00:00 +0100")]
    [InlineData("Importance", "Urgent")]
    [InlineData("Subject", "a \n  b")]
    [InlineData("From", "=?utf-8?Q?=C6b?= <a@example.com>")]
    public void OneChangedByteInTheFile_IsFound(string field, string value)
    {
        byte[] mail = Encoding.Latin1.GetBytes(Mail(field, value));
        foreach (int at in new[] { 0, mail.AsSpan().IndexOf(Encoding.ASCII.GetBytes(field + ": ")) + field.Length + 3, mail.Length - 3 })
            Assert.Equal([MboxReadback.Mismatch], Check(mail, mail, file => file[at] ^= 1));
        Assert.Empty(Check(mail, mail, _ => { }));
    }

    /// <summary>The bytes in the file are right, but the PST says something else than they do.</summary>
    [Theory]
    [InlineData("Message-ID", "<a@example.com> (comment)", "<b@example.com> (comment)", "content-changed")]
    [InlineData("In-Reply-To", "text <a@example.com>", "text <b@example.com>", "content-changed")]
    [InlineData("References", "<a@@example.com>", "<b@@example.com>", "content-changed")]
    [InlineData("Date", "=?utf-8?Q?Mon,_06_Dec_2027_09:00:00_+0100?=", "=?utf-8?Q?Mon,_06_Dec_2027_09:01:00_+0100?=", "content-changed")]
    [InlineData("Received", "from a by b; 6/12/2027 09:00", "from a by b; Tue, 07 Dec 2027 11:00:00 +0100", "content-changed")]
    [InlineData("Importance", "Urgent", "Low", "content-changed")]
    [InlineData("Subject", "a \n  b", "a \n  c", "content-changed")]
    [InlineData("From", "=?utf-8?Q?=C6b?= <a@example.com>", "=?utf-8?Q?=C6b?= <b@example.com>", "address-changed")]
    [InlineData("Sender", "Office <a@example.com>", "Office <b@example.com>", "address-changed")]
    public void AnotherValueInThePst_IsFound(string field, string inFile, string inPst, string code)
    {
        Assert.Contains(code, Check(Encoding.Latin1.GetBytes(Mail(field, inFile)), Encoding.Latin1.GetBytes(Mail(field, inPst)), _ => { }));
        Assert.Contains(code, Check(Encoding.Latin1.GetBytes(Mail(field, inPst)), Encoding.Latin1.GetBytes(Mail(field, inFile)), _ => { }));
    }

    private static List<string> Check(byte[] original, byte[] converted, Action<byte[]> change)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            static byte[] Entry(byte[] mail) => [.. "From - \nX-Mozilla-Status: 0001\nX-Mozilla-Status2: 00000000\n"u8, .. mail, .. "\n"u8];
            string source = Path.Combine(dir.FullName, "source"), mbox = Path.Combine(dir.FullName, "Inbox");
            File.WriteAllBytes(source, Entry(converted));
            var parsed = Assert.Single(new MboxParser().Parse(source));
            string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, [new PlannedMessage { TargetFolderPath = ["Inbox"], Message = parsed.Message! }], dir.FullName, new ConversionReport()));
            byte[] there = [.. original];
            change(there);
            File.WriteAllBytes(mbox, Entry(there));
            uint folder;
            var file = new PSTFile(pst, FileAccess.Read);
            try { folder = file.TopOfPersonalFolders.FindChildFolder("Inbox").NodeID.Value; }
            finally { file.CloseFile(); }
            var found = new List<string>();
            using var session = new MboxReadback.Session(pst, new(() => null!), wait: false, default);
            session.Add(new WrittenMail(mbox, 0, new FileInfo(mbox).Length, folder, 0, []) { Original = KeptSource.Of(new MemoryStream(original), [], []) });
            session.Finish([mbox], (_, code) => found.Add(code));
            return found;
        }
        finally { dir.Delete(true); }
    }
}
