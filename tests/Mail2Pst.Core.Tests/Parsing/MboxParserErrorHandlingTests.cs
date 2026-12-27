// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.IO;
using System.Linq;
using MimeKit;
using Mail2Pst.Core.Parsing;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing;

public class MboxParserErrorHandlingTests
{
    private static string WriteTempMbox(string content)
    {
        string path = Path.GetTempFileName();
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void Parse_MalformedMimeMessage_RecordedAsFailedNotThrown()
    {
        // First message is valid; the second has garbage header lines that
        // MimeKit rejects with FormatException. That is an EXPECTED parse error:
        // it must be recorded as a per-message skip, not abort the whole run.
        string mbox =
            "From a@example.com Mon Jan 01 00:00:00 2024\r\n" +
            "From: alice@example.com\r\n" +
            "Subject: Good\r\n" +
            "\r\n" +
            "hello\r\n" +
            "\r\n" +
            "From a@example.com Mon Jan 01 00:00:01 2024\r\n" +
            "ThisLineHasNoColon\r\n" +
            "NeitherDoesThisOne\r\n" +
            "\r\n" +
            "garbage\r\n";
        string path = WriteTempMbox(mbox);
        try
        {
            var results = new MboxParser().Parse(path).ToList();
            Assert.Equal(2, results.Count);
            Assert.True(results[0].Success, results[0].Error);
            Assert.False(results[1].Success);
            Assert.NotNull(results[1].Error);
            Assert.Equal("message-parse-failed", results[1].ErrorCode);
        }
        finally { File.Delete(path); }
    }

    // Several lines without a colon are left out only before the fields of a mail. No mail is cut in two or joined for it.
    [Fact]
    public void Parse_BadLinesBeforeTheFields_CountOnlyForTheirMail()
    {
        const string mark = "From a@example.com Mon Jan 01 00:00:00 2024\r\n";
        string path = WriteTempMbox(mark + "one\r\ntwo\r\nFrom: a@example.com\r\nSubject: 1\r\n\r\nthree\r\nfour\r\nSubject: text\r\n\r\n" +
            mark + "one\r\ntwo\r\nNote: this is text\r\n\r\nmore\r\n\r\n" + mark + "one\r\ntwo\r\n\r\nSubject: text\r\n\r\n" + mark + "Subject: 4\r\n\r\nlast\r\n");
        try
        {
            var results = new MboxParser().Parse(path).ToList();
            Assert.Equal([null, "message-parse-failed", "message-parse-failed", null], results.Select(r => r.ErrorCode));
            Assert.Equal(("1", "three\r\nfour\r\nSubject: text"), (results[0].Message!.Subject, results[0].Message!.TextBody!.TrimEnd()));
            Assert.Equal(("4", "last"), (results[3].Message!.Subject, results[3].Message!.TextBody!.TrimEnd()));
        }
        finally { File.Delete(path); }
    }

    // A parser whose parse step throws an UNEXPECTED exception (a bug class,
    // not malformed MIME). Parse must let it propagate rather than silently
    // downgrade it to a per-message skip, which would hide real defects.
    private sealed class BugParser : MboxParser
    {
        protected override MimeMessage ParseMimeMessage(Stream s, Mail2Pst.Core.Parsing.Mime.DamageLog damage) =>
            throw new InvalidOperationException("simulated bug");
    }

    [Fact]
    public void Parse_UnexpectedExceptionDuringParse_Propagates()
    {
        string path = WriteTempMbox(
            "From a@example.com Mon Jan 01 00:00:00 2024\r\n" +
            "From: alice@example.com\r\n" +
            "\r\n" +
            "hello\r\n");
        try
        {
            var parser = new BugParser();
            Assert.Throws<InvalidOperationException>(() => parser.Parse(path).ToList());
        }
        finally { File.Delete(path); }
    }
}
