// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using Mail2Pst.Core;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>Several people in Sender. Outlook has a place for one. Nobody gets lost, and nobody gets the address of another.</summary>
public sealed class SeveralSendersTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private const string Anna = "Anna Berg <anna@example.com>", Carl = "Carl Fog <carl@example.net>";

    private (ConversionReport Report, string Pst) Convert(string fields, bool originals)
    {
        string source = Path.Combine(_dir, "In");
        File.WriteAllText(source, $"From - Tue Jan 05 10:00:00 2027\r\nX-Mozilla-Status: 0001\r\n{fields}\r\nTo: Bo Dahl <bo@example.org>\r\nSubject: S\r\nDate: Tue, 5 Jan 2027 10:00:00 +0100\r\nMessage-ID: <m@example.com>\r\n\r\nHi\r\n\r\n");
        var report = new ConversionRunner().Run(new ConversionConfig { KeepOriginals = originals, Outputs = [new() { Name = "O", Sources = [new() { Type = "mbox", Path = source, TargetFolderPath = ["Inbox"] }] }] },
            Path.Combine(_dir, Guid.NewGuid().ToString("N")));
        return (report, report.OutputFiles.Concat(report.Partials.SelectMany(p => Directory.EnumerateFiles(p.DirectoryPath, "*.pst"))).Single());
    }

    private (ExportReport Report, string Text) Export(string pst)
    {
        ExportReport report = new PstExportRunner().Run(pst, Path.Combine(_dir, Guid.NewGuid().ToString("N")), false);
        return (report, File.ReadAllText(Assert.Single(report.MboxFiles)).ReplaceLineEndings("\n").Replace("\n\t", " ").Replace("\n ", " "));
    }

    [Theory]
    [InlineData($"From: {Anna}\r\nSender: {Anna}, {Carl}", "anna@example.com", $"Sender: {Anna}, {Carl}\n")]
    [InlineData($"From: {Anna}\r\nSender: {Carl}, {Anna}", "carl@example.net", $"Sender: {Carl}, {Anna}\n")]
    [InlineData($"From: {Anna}\r\nSender: carl@example.net, dora@example.org, {Anna}", "carl@example.net", $"Sender: carl@example.net, dora@example.org, {Anna}\n")]
    [InlineData($"From: {Anna}\r\nSender: {Carl}; {Anna}", "carl@example.net", $"Sender: {Carl}; {Anna}\n")]
    [InlineData($"From: {Anna}\r\nSender: a@example.com, b@example.com", "a@example.com", "Sender: a@example.com, b@example.com\n")]
    [InlineData($"From: {Anna}\r\nSender: Team: a@example.com, b@example.com;", "a@example.com", "Sender: Team: a@example.com, b@example.com;\n")]
    [InlineData($"From: {Anna}, {Carl}\r\nSender: {Carl}, {Anna}", "carl@example.net", $"Sender: {Carl}, {Anna}\n")]
    public void Everybody_IsInThePstAndComesBack(string fields, string first, string back)
    {
        foreach (bool originals in new[] { true, false })
        {
            var (report, pst) = Convert(fields, originals);
            Assert.Equal(IssueOrigin.Destination, Assert.Single(report.Issues, i => i.Code == "additional-sender").Origin);
            Assert.Equal(RunOutcome.CompleteWithLimitations, report.Outcome);
            ReportMailTests.Open(pst, FileAccess.Read, note =>
            {
                Assert.Equal(first, note.PC.GetStringProperty(PropertyID.PidTagSenderEmailAddress));
                Assert.Equal("anna@example.com", note.PC.GetStringProperty(PropertyID.PidTagSentRepresentingEmailAddress));
                string headers = note.PC.GetStringProperty(PropertyID.PidTagTransportMessageHeaders);      // Outlook shows them as "Internet headers"
                Assert.Contains(back.Trim(), headers.ReplaceLineEndings("\n"));
            });
            var (exported, text) = Export(pst);
            Assert.Equal("", string.Join(" ", exported.Issues.Where(i => i.Origin != IssueOrigin.Notice).Select(i => i.Code + (originals ? " kept" : " none"))));
            Assert.Equal(RunOutcome.Complete, exported.Outcome);
            Assert.Contains("\n" + back, text);
        }
    }

    /// <summary>Somebody in the field cannot be read, or another field would lose its people on the way back.</summary>
    [Theory]
    [InlineData($"From: {Anna}\r\nSender: {Anna}, Carl <carl..@@example.net>")]
    [InlineData($"From: {Anna}\r\nSender: {Anna}\r\nSender: {Carl}")]
    [InlineData($"From: {Anna}\r\nSender: {Anna}, {Carl}\r\nSender: Dora <dora@example.org>")]
    public void SomebodyWhoIsLost_HoldsTheResultBack(string fields)
    {
        foreach (bool originals in new[] { true, false }) Assert.Equal(RunOutcome.Incomplete, Convert(fields, originals).Report.Outcome);
    }

    /// <summary>Outlook has another sender now, so the old field does not count.</summary>
    [Theory]
    [InlineData("Eve", "eve@example.com")]
    [InlineData("Anna Berg", "anna@example.com")]       // she is the second in the field
    [InlineData("Carla", "carl@example.net")]           // another name
    public void AnotherSenderInOutlook_IsNotMixedWithTheOldOnes(string name, string address)
    {
        string pst = Convert($"From: {Anna}\r\nSender: {Carl}, {Anna}", originals: false).Pst;
        ReportMailTests.Open(pst, FileAccess.ReadWrite, note =>
        {
            note.PC.SetStringProperty(PropertyID.PidTagSenderEmailAddress, address);
            note.PC.SetStringProperty(PropertyID.PidTagSenderName, name);
        });
        var (report, text) = Export(pst);
        Assert.Equal(RunOutcome.Complete, report.Outcome);
        Assert.Equal(name != "Anna Berg", text.Contains($"\nSender: {name} <{address}>\n"));      // she is the author, who needs no Sender
        Assert.Contains($"\nX-ContinuMail-Stored-Sender: {Carl}, {Anna}\n", text);
    }
}
