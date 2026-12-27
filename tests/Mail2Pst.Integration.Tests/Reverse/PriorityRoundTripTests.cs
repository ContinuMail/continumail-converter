// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using Mail2Pst.Core;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Reverse;
using MimeKit;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>Thunderbird has five priorities and Outlook three. A priority that was set in Thunderbird is only in its index.</summary>
public sealed class PriorityRoundTripTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    /// <param name="index">2 lowest, 3 low, 4 normal, 5 high, 6 highest.</param>
    [Theory]
    [InlineData("", 2, "5")]
    [InlineData("", 3, "4")]
    [InlineData("", 4, null)]
    [InlineData("", 5, "2")]
    [InlineData("", 6, "1")]
    [InlineData("X-Priority: 2 (High)\n", 6, "1")]
    [InlineData("X-Priority: 1 (Highest)\n", 5, "2")]
    [InlineData("X-Priority: 1 (Highest)\n", 4, "3")]
    [InlineData("X-Priority: 2 (High)\n", 5, "2")]
    [InlineData("X-Priority: 4 (Low)\n", 0, "4")]
    [InlineData("Priority: urgent\n", 3, "4")]
    [InlineData("Importance: high\n", 5, "2")]
    [InlineData("X-Priority: 1\nX-Other: a\n b\nPriority:\n non-urgent\nX-Last: c\n", 6, "1")]
    public void EveryLevel_ComesBack(string field, int index, string? wanted)
    {
        MimeMessage mail = RoundTrip(field, index, _ => { });
        // Thunderbird takes the last one.
        Assert.Equal(wanted, mail.Headers.LastOrDefault(h => h.Id is HeaderId.XPriority or HeaderId.Priority)?.Value[..1]);
    }

    /// <summary>The priority of the index stands beside the mail, as the read mark does. The mail keeps every byte, again and again.</summary>
    [Theory]
    [InlineData("", 6)]
    [InlineData("X-Priority: 1 (Highest)\n", 4)]
    [InlineData("Priority: urgent\nX-Last: a\n b\n", 2)]
    public void OwnPriority_LeavesTheMailAsItWas(string field, int index)
    {
        RoundTrip(field, index, _ => { });
        string original = Original(field), first = Box("back");
        Assert.Equal(original, WithoutState(first));
        Assert.Contains($"X-Priority: {7 - index} (set in Thunderbird)\n", first);

        // The folder of the export has no index. A second way there and back says the same.
        string box = Directory.GetFiles(Path.Combine(_dir, "back"), "*", SearchOption.AllDirectories).Single(f => File.ReadAllText(f).StartsWith("From - "));
        var config = new ConversionConfig { Outputs = { new OutputGroupConfig { Name = "A", Sources = { new SourceConfig { Path = box, Type = "mbox" } } } } };
        var report = new ConversionRunner().Run(config, Directory.CreateDirectory(Path.Combine(_dir, "out2")).FullName);
        Assert.DoesNotContain(report.Issues, i => i.Code == "original-not-kept");
        Assert.Empty(new PstExportRunner().Run(Assert.Single(report.WrittenFiles()), Path.Combine(_dir, "back2"), false).Issues);
        Assert.Equal(WithoutState(first), WithoutState(Box("back2")));
        Assert.Contains($"X-Priority: {7 - index} (set in Thunderbird)\n", Box("back2"));
    }

    private static string Original(string field) => $"Message-ID: <m1@example.com>\nFrom: a@example.com\nDate: Thu, 01 Jan 2026 00:00:00 +0000\n{field}Subject: s\n\ntext\n\n";
    private string Box(string folder) => File.ReadAllText(Directory.GetFiles(Path.Combine(_dir, folder), "*", SearchOption.AllDirectories).Single(f => File.ReadAllText(f).StartsWith("From - ")));
    private static string WithoutState(string box) =>
        string.Concat(box.Split('\n').Skip(1).Where(l => !l.StartsWith("X-Mozilla-") && !l.EndsWith("(set in Thunderbird)")).Select((l, i) => i == 0 ? l : "\n" + l));

    // Outlook has its own three. Who changes it there gets that.
    [Theory]
    [InlineData(5, 0, "5")]
    [InlineData(5, 1, null)]
    [InlineData(3, 2, "1")]
    public void ChangeInOutlook_Wins(int index, int importance, string? wanted)
    {
        MimeMessage mail = RoundTrip("", index, pc => pc.SetInt32Property(PropertyID.PidTagImportance, importance));
        Assert.Equal(wanted, mail.Headers["X-Priority"]?[..1]);
    }

    /// <summary>Thunderbird reads only X-Priority and Priority, and of those the last one. Importance counts when there is neither.</summary>
    [Theory]
    [InlineData("X-Priority: 5 (Lowest)\nImportance: high\n", 0)]
    [InlineData("Importance: high\nX-Priority: 5\n", 0)]
    [InlineData("X-Priority: 1\nImportance: low\n", 2)]
    [InlineData("X-Priority: 3 (Normal)\nImportance: high\n", 1)]
    [InlineData("Priority: non-urgent\nImportance: high\n", 0)]
    [InlineData("X-Priority: 1\nPriority: normal\n", 1)]
    [InlineData("Priority: normal\nX-Priority: 1\n", 2)]
    [InlineData("X-Priority: unknown\nImportance: high\n", 2)]
    [InlineData("X-MSMail-Priority: Low\nX-Priority: 2\n", 2)]
    [InlineData("Importance: normal\nX-MSMail-Priority: High\n", 1)]
    [InlineData("X-MSMail-Priority: High\n", 2)]
    public void FieldsThatDisagree_GiveTheLevelOfThunderbird(string fields, int importance)
    {
        foreach (bool originals in new[] { true, false })
        {
            int? stored = null;
            MimeMessage mail = RoundTrip(fields, 0, pc => stored = pc.GetInt32Property(PropertyID.PidTagImportance), originals);
            Assert.Equal(importance, stored);
            Assert.Equal(fields, string.Concat(mail.Headers.Where(h => h.Field.EndsWith("Priority") || h.Field == "Importance").Select(h => $"{h.Field}: {h.Value}\n")));
            Directory.Delete(Path.Combine(_dir, "out"), true);
            Directory.Delete(Path.Combine(_dir, "back"), true);
        }
    }

    [Theory]
    [InlineData(2, "1")]
    [InlineData(1, null)]
    public void ChangeInOutlookOfFieldsThatDisagree_Wins(int importance, string? wanted) =>
        Assert.Equal(wanted, RoundTrip("X-Priority: 5\nImportance: high\n", 0, pc => pc.SetInt32Property(PropertyID.PidTagImportance, importance)).Headers["X-Priority"]);

    private MimeMessage RoundTrip(string field, int index, Action<PropertyContext> change, bool originals = true)
    {
        string mail = Path.Combine(Directory.CreateDirectory(Path.Combine(_dir, "profile", "Mail", "Local Folders")).FullName, "Box");
        File.WriteAllText(mail, $"From - Thu Jan 01 00:00:00 2026\nX-Mozilla-Status: 0001\nX-Mozilla-Status2: 00000000\n{Original(field)}");
        File.WriteAllText(mail + ".msf", "// <!-- <mdb:mork:z v=\"1.4\"/> -->\n< <(a=c)> (80=ns:msg:db:row:scope:msgs:all)(96=ns:msg:db:table:kind:msgs)(88=flags)(81=message-id)(82=priority)(83=msgOffset)(84=storeToken) >\n" +
            $"{{1:^80 {{(k^96:c)(s=9)}} [1:^80(^88=1)(^81=m1@example.com)(^82={index})(^83=0)(^84=0)] }}\n");
        var report = new ConversionRunner().Run(ConfigFromDiscovery.Build(MailProfileDiscovery.Discover(Path.Combine(_dir, "profile")), new() { ProfilePath = Path.Combine(_dir, "profile"), KeepOriginals = originals }), Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName);
        Assert.Empty(report.Issues);
        string pst = Assert.Single(report.WrittenFiles());
        Change(pst, change);
        ExportReport back = new PstExportRunner().Run(pst, Path.Combine(_dir, "back"), false);
        Assert.Empty(back.Issues);
        using var stream = new MemoryStream(File.ReadAllBytes(back.MboxFiles.Single(f => Path.GetFileName(f) == "Box")));
        return new MimeParser(stream, MimeFormat.Mbox).ParseMessage();
    }

    private static void Change(string pst, Action<PropertyContext> change)
    {
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            file.BeginSavingChanges();
            Visit(file.TopOfPersonalFolders);
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }

        void Visit(PSTFolder folder)
        {
            for (int i = 0; i < folder.MessageCount; i++)
            {
                MessageObject mail = folder.GetMessage(i);
                change(mail.PC);
                mail.SaveChanges();
            }
            foreach (PSTFolder child in folder.GetChildFolders()) Visit(child);
        }
    }
}
