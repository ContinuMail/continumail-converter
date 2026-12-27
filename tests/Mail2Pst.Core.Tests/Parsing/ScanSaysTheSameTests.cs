// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Parsing;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing;

/// <summary>A scan reports no loss that the conversion of the same mail does not have, and loses no mail that it has.</summary>
public class ScanSaysTheSameTests
{
    private const string Html = "Content-Type: text/html\n\n<p>a</p>\n", Plain = "Content-Type: text/plain\n\nHello\n",
        Amp = "Content-Type: text/x-amp-html\n\n<b>x</b>\n", Ics = "Content-Type: text/calendar\n\n<b>x</b>\n";

    private static string Group(string kind, string boundary, params string[] parts) =>
        $"Content-Type: multipart/{kind}; boundary={boundary}\n\n{string.Concat(parts.Select(p => $"--{boundary}\n{p}\n"))}--{boundary}--\n";
    private static string Signed(string boundary, string part, bool closed = true)
    {
        string text = Group("signed; protocol=\"application/pkcs7-signature\"", boundary, part, "Content-Type: application/pkcs7-signature; name=s.p7s\nContent-Transfer-Encoding: base64\n\nMIIB\n");
        return closed ? text : text[..text.LastIndexOf("--" + boundary, StringComparison.Ordinal)];
    }
    private static string Attached(string mail) => "Content-Type: message/rfc822\n\n" + mail;

    public static TheoryData<string, string> Mails() => new()
    {
        { "signed version", Group("alternative", "b1", Signed("b2", Plain), Plain) },
        { "other kinds of text", Group("alternative", "b1", Plain, Amp, Html, Ics) },
        { "only other kinds of text", Group("alternative", "b1", Ics) },
        { "the same text twice", Group("mixed", "b0", Group("alternative", "b1", Html, Ics), Ics) },
        { "signed text of another kind", Signed("b1", Amp) },
        { "signed twice, text of another kind", Signed("b1", Signed("b2", Amp)) },
        { "signed file", Group("mixed", "b0", Signed("b1", Signed("b2", Ics))) },
        { "attached and signed", Group("mixed", "b0", Attached("Subject: i\n" + Signed("b1", Html))) },
        { "attached, signed and damaged", Group("mixed", "b0", Attached("damaged line\nSubject: i\n" + Signed("b1", Html, closed: false))) },
        { "in signed mail, signed and damaged", Signed("b0", Attached("damaged line\nSubject: i\n" + Signed("b1", Html, closed: false))) },
        { "three levels", Signed("b0", Attached("Subject: 1\n" + Signed("b1", Attached("Subject: 2\n" + Signed("b2", Attached("damaged line\nSubject: 3\n" + Signed("b3", Html, closed: false))))))) },
    };

    [Theory]
    [MemberData(nameof(Mails))]
    public void ScanAndConversion_SayTheSame(string what, string body)
    {
        var (made, scanned) = Both("Subject: x\n" + body);
        Assert.True(made == scanned, what + "\n" + made + "\n" + scanned);
        Assert.DoesNotContain("part(s)", made);
        Assert.DoesNotContain("could not", made);
    }

    [Fact]
    public void ScanOfRandomMail_LosesNothingThatTheConversionHas()
    {
        for (int seed = 0; seed < 1500; seed++)
        {
            string mail = Mail(new Random(seed), 0);
            var (made, scanned) = Both(mail);
            Assert.True(made == scanned || made.Contains("cut off"), $"{seed}\n{made}\n{scanned}\n{mail}");
            Assert.True(made.StartsWith("True", StringComparison.Ordinal) == scanned.StartsWith("True", StringComparison.Ordinal), $"{seed}\n{made}\n{scanned}\n{mail}");
        }
    }

    /// <summary>A scan reads such an attached mail a second time, from a file when it is large.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Scan_LeavesNoFileBehind(bool damaged)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "From - Mon Jan 01 00:00:00 2024\nSubject: x\n" + Group("mixed", "b0", Attached((damaged ? "damaged line\n" : "") + "Subject: i\n" + Signed("b1", Html, closed: !damaged))) + "\n");
            string[] Files() => Directory.GetFiles(Path.GetTempPath(), $"mail2pst-raw-{Environment.ProcessId}-*");
            string[] before = Files();
            Assert.True(Assert.Single(new MboxParser(measureOnly: true, rawSpillThreshold: 8).Parse(path)).Success);
            string[] made = Files().Except(before).ToArray();
            // Other tests of this process have such files too, but not for long.
            Assert.True(System.Threading.SpinWait.SpinUntil(() => !made.Any(File.Exists), TimeSpan.FromSeconds(20)), "a file stayed");
        }
        finally { File.Delete(path); }
    }

    // What only a conversion looks at is left out.
    private static (string Made, string Scanned) Both(string mail)
    {
        string dir = Directory.CreateTempSubdirectory().FullName, path = Path.Combine(dir, "Inbox");
        try
        {
            File.WriteAllText(path, "From - Mon Jan 01 00:00:00 2024\n" + mail + "\n");
            return (Said(new MboxParser(keepOriginals: true)), Said(new MboxParser(measureOnly: true)));
        }
        finally { Directory.Delete(dir, true); }

        string Said(MboxParser parser)
        {
            ParseResult result = Assert.Single(parser.Parse(path));
            foreach (var file in result.Message?.OwnedFiles ?? []) file.Content.Dispose();
            return $"{result.Success} {result.Error}" + string.Concat((result.Warnings ?? []).Where(w => !w.Contains("signed or encrypted") && !w.Contains("say about themselves")).Order(StringComparer.Ordinal).Select(w => "\n" + w));
        }
    }

    private static string Mail(Random random, int depth) => $"From: a@example.com\nSubject: s{depth}\n" + (random.Next(10) == 0 ? "damaged line\n" : "") + Part(random, depth);

    private static string Part(Random random, int depth)
    {
        string boundary = "b" + random.Next(1_000_000);
        return (depth > 4 ? random.Next(4) : random.Next(10)) switch
        {
            0 => Plain, 1 => Html, 2 => Amp, 3 => Ics,
            4 or 5 => Attached(Mail(random, depth + 1)),
            6 or 7 => Signed(boundary, Part(random, depth + 1), closed: random.Next(6) > 0),
            _ => Group(random.Next(2) == 0 ? "alternative" : "mixed", boundary, Enumerable.Range(0, random.Next(1, 4)).Select(_ => Part(random, depth + 1)).ToArray()),
        };
    }
}
