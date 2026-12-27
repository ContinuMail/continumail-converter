// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>Thunderbird shows every unknown kind of text as plain text. A mail with nothing else had an empty window in Outlook.</summary>
public class OtherTextRoundTripTests
{
    private const string Markdown = "Content-Type: text/markdown; charset=iso-8859-1; variant=GFM\nContent-Transfer-Encoding: quoted-printable\n\n# S=F8ren\n\n* one =3D 1\n";
    private const string Csv = "Content-Type: text/csv\n\na;b\n1;2\n";
    private const string File = "Content-Type: application/pdf; name=\"a.pdf\"\nContent-Disposition: attachment; filename=\"a.pdf\"\nContent-Transfer-Encoding: base64\n\naGVsbG8=\n";
    private static string Multi(string subtype, params string[] parts) => $"Content-Type: multipart/{subtype}; boundary=\"b\"\n\n" + string.Concat(parts.Select(p => $"--b\n{p}")) + "--b--\n";

    private static (string? Shown, string[] Files, string Back, string[] Issues) RoundTrip(string mail, string? edit = null)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string source = Path.Combine(dir.FullName, "source");
            System.IO.File.WriteAllText(source, "From - Mon Jan 01 00:00:00 2024\nX-Mozilla-Status: 0001\nFrom: a@example.com\nSubject: x\nDate: Tue, 05 Mar 2024 10:41:00 +0100\nMIME-Version: 1.0\n" + mail);
            var parsed = Assert.Single(new MboxParser().Parse(source));
            Assert.Empty(parsed.Warnings);
            var report = new ConversionReport();
            string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, [new PlannedMessage { TargetFolderPath = ["Inbox"], Message = parsed.Message! }], dir.FullName, report));
            Assert.Empty(report.Issues);
            var file = new PSTFile(pst, FileAccess.ReadWrite);
            file.BeginSavingChanges();
            var note = Note.GetNote(file, file.TopOfPersonalFolders.FindChildFolder("Inbox").GetMessage(0).NodeID);
            string? shown = note.PC.GetStringProperty(PropertyID.PidTagBody);
            string[] files = Enumerable.Range(0, note.AttachmentCount).Select(i => note.GetAttachmentObject(i).PC.GetStringProperty(PropertyID.PidTagAttachLongFilename)).ToArray();
            if (edit is not null) note.PC.SetStringProperty(PropertyID.PidTagBody, edit);
            note.SaveChanges();
            file.EndSavingChanges();
            file.CloseFile();
            var back = new PstExportRunner().Run(pst, Path.Combine(dir.FullName, "out"), false);
            return (shown?.ReplaceLineEndings("\n"), files, System.IO.File.ReadAllText(Assert.Single(back.MboxFiles)).ReplaceLineEndings("\n"), back.Issues.Select(i => i.Code).ToArray());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void OnlyText_IsShownAndComesBackAsItWas()
    {
        var (shown, files, back, issues) = RoundTrip(Markdown);
        Assert.Equal("# Søren\n\n* one = 1\n", shown);
        Assert.Empty(files);
        Assert.Contains(Markdown, back);
        Assert.Empty(issues);
    }

    [Theory]
    [InlineData("text/enriched")]
    [InlineData("text/x-patch")]
    [InlineData("text/xml")]
    public void OtherKinds_AreShownToo(string type)
    {
        var (shown, files, back, issues) = RoundTrip($"Content-Type: {type}\n\n<bold>Hi</bold>\n");
        Assert.Equal("<bold>Hi</bold>\n", shown);
        Assert.Empty(files);
        Assert.Contains($"Content-Type: {type}\n\n<bold>Hi</bold>\n", back);
        Assert.Empty(issues);
    }

    [Fact]
    public void SeveralParts_AreAllShown()
    {
        string mail = Multi("mixed", Markdown, File, Csv);
        var (shown, files, back, issues) = RoundTrip(mail);
        Assert.Equal("# Søren\n\n* one = 1\na;b\n1;2", shown);
        Assert.Equal(["a.pdf"], files);
        Assert.Contains(Markdown + "--b\n", System.Text.RegularExpressions.Regex.Replace(back, "(?m)^--=-[^\n]*?(--)?$", "--b$1"));
        Assert.Contains(Csv, back);
        Assert.Contains("name=a.pdf", back);
        Assert.Empty(issues);
    }

    [Fact]
    public void OfSeveralVersions_TheLastIsShown()
    {
        var (shown, files, back, issues) = RoundTrip(Multi("alternative", Markdown, "Content-Type: text/enriched\n\n<bold>Hi</bold>\n"));
        Assert.Equal("<bold>Hi</bold>", shown);      // the last line end belongs to the boundary (RFC 2046 5.1.1)
        Assert.Empty(files);
        Assert.Contains(Markdown, back);
        Assert.Contains("Content-Type: text/enriched\n\n<bold>Hi</bold>\n", back);
        Assert.Empty(issues);
    }

    /// <summary>Beside a text that Outlook can show, and with a name of its own, it stays the file that it was.</summary>
    [Theory]
    [InlineData("Content-Type: text/plain\n\nHi\n", Csv, "Hi", 1)]
    [InlineData("Content-Type: text/html\n\n<p>Hi</p>\n", Csv, null, 1)]
    [InlineData("Content-Type: text/csv; name=\"a.csv\"\n\na;b\n", File, null, 2)]
    [InlineData("Content-Type: text/vcard\n\nBEGIN:VCARD\nEND:VCARD\n", File, null, 2)]
    [InlineData("Content-Type: text/calendar\n\nBEGIN:VCALENDAR\nEND:VCALENDAR\n", File, null, 2)]
    public void OtherText_StaysAFile(string first, string second, string? shown, int files)
    {
        var result = RoundTrip(Multi("mixed", first, second));
        Assert.Equal(files, result.Files.Length);
        if (shown is not null) Assert.Equal(shown, result.Shown!.TrimEnd());
        Assert.DoesNotContain("a;b", result.Shown ?? "");
    }

    [Fact]
    public void TextChangedInOutlook_Wins()
    {
        var (_, _, back, issues) = RoundTrip(Markdown, "new words\r\n");
        Assert.Contains("\nnew words\n", back);
        Assert.DoesNotContain("S=F8ren", back);
        Assert.Empty(issues);
    }
}
