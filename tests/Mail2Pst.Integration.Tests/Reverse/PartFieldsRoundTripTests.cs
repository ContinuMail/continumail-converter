// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.IO;
using System.Linq;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>What the parts of a mail say about themselves, through a real PST and past the check of the export.</summary>
public class PartFieldsRoundTripTests
{
    private const string Text = "Content-Type: text/plain; charset=utf-8; format=flowed\n\nA long line that goes on \nhere.\n";
    private const string File = "Content-Type: application/pdf; name=\"a.pdf\"; x-unix-mode=0644\nContent-Description: The offer\nContent-Disposition: attachment; filename=\"a.pdf\"; size=5\nContent-Transfer-Encoding: base64\n\naGVsbG8=\n";
    private const string Status = "Content-Type: message/delivery-status\n\nReporting-MTA: dns; example.com\n\nFinal-Recipient: rfc822; gone@example.com\n";
    private const string Mail = "Content-Type: message/rfc822\n\nSubject: Returned\nMessage-ID: <r@example.com>\nMIME-Version: 1.0\nContent-Type: text/plain\n\nold text\n";

    private static string Multi(string subtype, params string[] parts) => $"Content-Type: multipart/{subtype}; boundary=\"b\"\n\n" + string.Concat(parts.Select(p => $"--b\n{p}")) + "--b--\n";

    public static TheoryData<string, string[]> Mails() => new()
    {
        { Text, ["format=flowed"] },
        { Multi("mixed", Text, File), ["format=flowed", "x-unix-mode=0644", "Content-Description: The offer", "size=5"] },
        { Multi("mixed", Text, "Content-Type: text/plain\nbar text\n\nreal\n").Replace("\"b\"\n\n", "\"b\"\n\nBefore the parts.\n") + "After the parts.\n", ["\nbar text\n", "Before the parts.\n", "After the parts.\n"] },
        { Multi("report", Text, Status, Mail).Replace("report;", "report; report-type=delivery-status;"), ["multipart/report;", "report-type=delivery-status", "Final-Recipient: rfc822; gone@example.com", "Subject: Returned\nMessage-ID: <r@example.com>", "\nold text\n"] },
        { Multi("report", Text, Status, "Content-Type: text/rfc822-headers\n\nSubject: Returned\n"), ["Final-Recipient: rfc822; gone@example.com", "Content-Type: text/rfc822-headers", "Subject: Returned"] },
        { Multi("mixed", Mail, Text, Mail.Replace("Returned", "Named").Replace("rfc822", "rfc822; name=\"a.eml\""), Mail.Replace("Returned", "Last")), ["Subject: Returned", "Subject: Named", "Subject: Last", "name=a.eml"] },
        { Multi("alternative", Text, "Content-Type: text/enriched\n\n<bold>Rich</bold>\n", "Content-Type: text/html\nContent-Description: rich\n\n<p>Rich</p>\n"), ["Content-Type: text/enriched", "Content-Description: rich"] },
        { Multi("mixed", Text, File.Replace("Content-Description: The offer", "X-Long: " + new string('q', 20_000))), ["X-Long: " + new string('q', 20_000)] },
        { Multi("report", Text, Mail.Replace("Subject: Returned", "Subject: Returned\nTo: " + string.Join(",\n ", Enumerable.Range(0, 900).Select(i => $"reader{i}@example.com")))), ["reader899@example.com", "old text"] },
        { Around(LongLine, Multi("mixed", Text, File), ""), ["\n" + LongLine + "\n"] },
        { Around("This is a multi-part message in MIME format. ", Multi("mixed", Text, File), ""), ["MIME format. \n"] },
        { Around("Before", Multi("related; type=\"text/html\"", Html, Picture), ""), ["\nBefore\n", "type=\"text/html\""] },
        { Around("", Multi("mixed", Text, File), "-- \nlist footer\n"), ["\n-- \nlist footer\n"] },
        { Multi("digest", "\nFrom: q@example.com\nSubject: one\n\none\n", "Content-Description: q\n\nFrom: q@example.com\nSubject: two\n\ntwo\n"), ["multipart/digest", "Subject: one\n", "\n\none\n", "Content-Description: q", "Subject: two\n", "\n\ntwo\n"] },
        { Multi("mixed", Text, Mail, Mail.Replace("rfc822", "rfc822; name=\"n.eml\"")), ["name=n.eml"] },
        { Multi("related; start=\"<root@example.com>\"; type=\"text/html\"", Picture, Html), ["type=\"text/html\"", "start=\"<root@example.com>\""] },
        { Multi("alternative", Text, "Content-Type: text/enriched; foo = bar\nContent-Disposition: inline; foo = bar\n\n<bold>Rich</bold>\n"), ["Content-Type: text/enriched; foo = bar"] },
        { Multi("mixed", Text, Mail.Replace("rfc822\n", "rfc822; name=\"n.eml\"\nContent-ID: <m@example.com>\n")), ["Content-ID: <m@example.com>"] },
        { Multi("mixed", Text, "Content-Type: text/rfc822-headers; name=\"h.txt\"\nContent-Disposition: attachment; filename=\"h.txt\"\n\nSubject: Returned\n"), ["Content-Type: text/rfc822-headers; name=\"h.txt\"", "Subject: Returned"] },
        { Multi("mixed", Text, File.Replace("Disposition: attachment", "Disposition: form-data")), ["Content-Disposition: form-data; filename=a.pdf"] },
    };

    private const string LongLine = "This message is in MIME format. Since your mail reader does not understand this format, some or all of this message may not be legible.";
    private const string Html = "Content-Type: text/html; charset=utf-8\nContent-ID: <root@example.com>\n\n<p>Hi<img src=\"cid:p@example.com\"></p>\n";
    private const string Picture = "Content-Type: image/png; name=\"p.png\"\nContent-ID: <p@example.com>\nContent-Disposition: inline; filename=\"p.png\"\nContent-Transfer-Encoding: base64\n\naGVsbG8=\n";
    private static string Around(string before, string group, string after) => group.Insert(group.IndexOf("\n\n") + 2, before.Length > 0 ? before + "\n" : "") + after;

    /// <summary>The time follows the size of the mail, not its square.</summary>
    [Fact]
    public void ManyPartsWithManyFields_AreQuick()
    {
        string many = string.Concat(Enumerable.Range(0, 20_000).Select(i => $"X-{i}: {i}\n"));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        MailComesBackWithThem_AndTheExportFindsNothingWrong(Multi("mixed", Text, many + File), ["X-19999: 19999"]);
        MailComesBackWithThem_AndTheExportFindsNothingWrong(Multi("mixed", Enumerable.Range(0, 3000).Select(i => $"Content-Description: part {i}\n{File.Replace("Content-Description: The offer\n", "")}").Prepend(Text).ToArray()), ["Content-Description: part 2999"]);
        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 30);   // both took far over a minute
    }

    [Theory, MemberData(nameof(Mails))]
    public void MailComesBackWithThem_AndTheExportFindsNothingWrong(string mail, string[] kept)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string source = Path.Combine(dir.FullName, "source");
            System.IO.File.WriteAllText(source, "From - Mon Jan 01 00:00:00 2024\nX-Mozilla-Status: 0001\nFrom: a@example.com\nSubject: x\nDate: Tue, 05 Mar 2024 10:41:00 +0100\nMIME-Version: 1.0\n" + mail);
            ParseResult parsed = Assert.Single(new MboxParser().Parse(source));
            Assert.DoesNotContain(parsed.Warnings ?? [], w => w.Contains("say about themselves"));
            var planned = new PlannedMessage { TargetFolderPath = ["Inbox"], Message = parsed.Message! };
            string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, [planned], dir.FullName, new ConversionReport()));

            var report = new PstExportRunner().Run(pst, Path.Combine(dir.FullName, "out"), false);

            Assert.Empty(report.Warnings.Select(w => w.ToString()));
            string back = System.IO.File.ReadAllText(Assert.Single(report.MboxFiles)).ReplaceLineEndings("\n").Replace("\n\t", " ");
            Assert.All(kept, part => Assert.Contains(part, back));
        }
        finally { dir.Delete(true); }
    }
}
