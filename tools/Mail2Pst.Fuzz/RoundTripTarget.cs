// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Net;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using MimeKit;
using static Mail2Pst.Fuzz.Harness;
using static Mail2Pst.Fuzz.MailTargets;

namespace Mail2Pst.Fuzz;

/// <summary>A mail of known values goes into a PST and out again.</summary>
internal static class RoundTripTarget
{
    /// <summary>The first byte says whether the original is kept. The rest gives the mail, as for the target <c>text</c>.</summary>
    public static void Run(byte[] data)
    {
        if (data.Length < 3) return;
        bool keep = data[0] % 2 == 0;
        Built built = Build(new Fields(data[1..]));
        using var scratch = new Scratch();
        MailMessage? mail = new MboxParser(keepOriginals: keep).Parse(scratch.File("Inbox", [.. "From - Thu Jan  1 00:00:00 2026\r\n"u8, .. built.Bytes])).Single().Message;
        Check(mail is not null, "roundtrip.read", "the mail was not read");
        var written = new ConversionReport();
        string pst = new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, [new PlannedMessage { Message = mail!, TargetFolderPath = ["Folder"] }], scratch.Path, written).Single();
        ExportReport report = new PstExportRunner().Run(pst, Path.Combine(scratch.Path, "out"), includeEmpty: false);
        Check(report is { MessagesExported: 1, SkippedCount: 0 }, "roundtrip.one", $"{report.MessagesExported} exported, {report.SkippedCount} left out");

        byte[] back = Exported(File.ReadAllBytes(report.MboxFiles.Single()));
        if (keep)
        {
            // Property "roundtrip.original": the mail comes out byte for byte. The line ends after it belong to the file.
            Check(new ReadOnlySpan<byte>(back).TrimEnd("\r\n"u8).SequenceEqual(new ReadOnlySpan<byte>(built.Bytes).TrimEnd("\r\n"u8)), "roundtrip.original", $"{built.Bytes.Length} bytes became {back.Length}, changed since import {report.ChangedSinceImport}");
            return;
        }
        // Property "roundtrip.same": a mail that is made again from the values in the PST says the same. It is read here with MimeKit alone.
        using MimeMessage read = MimeMessage.Load(new MemoryStream(back));
        Check((read.Subject ?? "") == built.Subject, "roundtrip.same", $"{Short(built.Subject)} became {Short(read.Subject)}", "subject");
        Check(Even(read.TextBody) == Even(built.Text), "roundtrip.same", $"{Short(built.Text)} became {Short(read.TextBody)}", "text");
        Check(built.Html is null || Even(read.HtmlBody).Contains(Even(WebUtility.HtmlEncode(built.Html))), "roundtrip.same", $"{Short(built.Html)} became {Short(read.HtmlBody)}", "html");
        List<MimePart> files = read.Attachments.OfType<MimePart>().ToList();
        Check(files.Select(f => f.FileName).SequenceEqual(built.Files.Select(f => f.Name)), "roundtrip.same", $"{Short(string.Join('|', built.Files.Select(f => f.Name)))} became {Short(string.Join('|', files.Select(f => f.FileName)))}", "names");
        foreach (var (part, (_, bytes)) in files.Zip(built.Files))
        {
            if (part.Content is not { } stored) throw new FuzzFinding("roundtrip.same", $"a file of {bytes.Length} bytes has no content", "files");
            using var content = new MemoryStream();
            stored.DecodeTo(content);
            Check(content.ToArray().AsSpan().SequenceEqual(bytes), "roundtrip.same", $"a file of {bytes.Length} bytes became {content.Length}", "files");
        }
        // Property "roundtrip.false-alarm": nothing is called damaged when nothing was.
        Check(report.OriginalsDamaged == 0 && !report.Issues.Any(i => i.Code.Contains("damaged", StringComparison.Ordinal)), "roundtrip.false-alarm", string.Join(',', report.Issues.Select(i => i.Code)));
    }
}
