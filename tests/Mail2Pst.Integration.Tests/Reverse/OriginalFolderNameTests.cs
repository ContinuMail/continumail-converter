// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using Mail2Pst.Core;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>Outlook gets the nearest name that it can have. The exact one is kept beside it, and comes back.</summary>
public sealed class OriginalFolderNameTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private string Root(string profile) => Directory.CreateDirectory(Path.Combine(_dir, profile, "Mail", "Local Folders")).FullName;

    private static void Folder(string directory, string file, string name, bool empty = false)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, file), empty ? "" : "From - Thu Jan 01 00:00:00 2026\nX-Mozilla-Status: 0001\nX-Mozilla-Status2: 00000000\nFrom: a@example.com\nSubject: s\nDate: Thu, 01 Jan 2026 00:00:00 +0000\n\ntext\n\n");
        File.WriteAllBytes(Path.Combine(directory, file + ".msf"), MsfIndexWriter.Build(name));
    }

    private (ConversionReport Report, string Pst) Convert(string profile, bool originals = true, bool emptyFolders = true)
    {
        string path = Path.Combine(_dir, profile);
        ConversionConfig config = ConfigFromDiscovery.Build(MailProfileDiscovery.Discover(path), new() { ProfilePath = path, KeepOriginals = originals });
        foreach (var output in config.Outputs) output.IncludeEmptyFolders = emptyFolders;
        ConversionReport report = new ConversionRunner().Run(config, Directory.CreateDirectory(Path.Combine(_dir, "pst-" + Guid.NewGuid().ToString("N"))).FullName);
        Assert.DoesNotContain(report.Issues, i => i.Code == "readback-mismatch");
        return (report, Assert.Single(report.WrittenFiles()));
    }

    private string[] NamesAfterExport(string pst)
    {
        string back = Path.Combine(_dir, "back-" + Guid.NewGuid().ToString("N"));
        ExportReport report = new PstExportRunner().Run(pst, back, false);
        Assert.Equal(RunOutcome.Complete, report.Outcome);
        return Directory.GetFiles(back, "*.msf", SearchOption.AllDirectories).Select(f => Mail2Pst.Core.Msf.MsfFolderName.Read(f, "", out _)!).Order(StringComparer.Ordinal).ToArray();
    }

    private static string[] InOutlook(string pst, Action<PSTFolder>? change = null)
    {
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            if (change is not null) file.BeginSavingChanges();
            var folders = file.TopOfPersonalFolders.GetChildFolders().SelectMany(f => f.GetChildFolders()).ToList();
            if (change is not null)
            {
                folders.ForEach(f => { change(f); f.SaveChanges(); });
                file.EndSavingChanges();
            }
            return folders.Select(f => f.DisplayName).ToArray();
        }
        finally { file.CloseFile(); }
    }

    [Theory]
    [InlineData("A\u0007B", "A B", true)]
    [InlineData("A\u0007B", "A B", false)]
    [InlineData("A\u001FB", "A B", true)]       // our own mark between a name and its number
    [InlineData("\u0007", "Folder", true)]
    [InlineData("\u0007Year\t2026", " Year 2026", false)]
    public void ExactName_ComesBack(string name, string shown, bool originals)
    {
        Folder(Root("p"), "f1", name);
        string pst = Convert("p", originals).Pst;
        Assert.Contains(shown, InOutlook(pst));
        Assert.Equal([name], NamesAfterExport(pst));
    }

    [Fact]
    public void NewNameInOutlook_Wins()
    {
        Folder(Root("p"), "f1", "A\u0007B");
        string pst = Convert("p").Pst;
        InOutlook(pst, f => { if (f.DisplayName == "A B") f.PC.SetStringProperty(PropertyID.PidTagDisplayName, "New name"); });
        Assert.Empty(NamesAfterExport(pst));
    }

    [Fact]
    public void FoldersThatLookTheSame_KeepTheirOwnNames()
    {
        string root = Root("p");
        Folder(root, "f1", "A\u0007B");
        Folder(root, "f2", "A\u0008B");
        Folder(Path.Combine(root, "f1.sbd"), "f3", "Below\u0007it");
        Assert.Equal(["A\u0007B", "A\u0008B", "Below\u0007it"], NamesAfterExport(Convert("p").Pst));
    }

    [Fact]
    public void FolderThatIsLeftOut_IsNoMismatch()
    {
        string root = Root("p");
        Folder(root, "f1", "A\u0007B", empty: true);
        Folder(root, "f2", "C\u0007D");
        Assert.Equal(["C\u0007D"], NamesAfterExport(Convert("p", emptyFolders: false).Pst));
    }

    [Fact]
    public void ExportedFolder_CanGoBackAgain()
    {
        Folder(Root("p"), "f1", "A\u0007B");
        string back = Path.Combine(_dir, "again");
        new PstExportRunner().Run(Convert("p").Pst, back, false);
        Assert.Equal(["A\u0007B"], NamesAfterExport(Convert("again").Pst));
    }

    /// <summary>Two folders that look the same in Outlook, in every part of a divided PST.</summary>
    [Fact]
    public void DividedPst_HasTheNameInEveryPart()
    {
        string root = Root("p"), mail = "From - Thu Jan 01 00:00:00 2026\nX-Mozilla-Status: 0001\nX-Mozilla-Status2: 00000000\nFrom: a@example.com\nSubject: s\nDate: Thu, 01 Jan 2026 00:00:00 +0000\n\n" +
            string.Concat(Enumerable.Repeat(new string('x', 70) + "\n", 12_000)) + "\n";
        foreach (var (file, name) in new[] { ("f1", "A\u0007B"), ("f2", "A\u0008B") })
        {
            Folder(root, file, name);
            File.WriteAllText(Path.Combine(root, file), string.Concat(Enumerable.Repeat(mail, 8)));
        }
        string path = Path.Combine(_dir, "p");
        ConversionConfig config = ConfigFromDiscovery.Build(MailProfileDiscovery.Discover(path), new() { ProfilePath = path, KeepOriginals = false });
        foreach (var output in config.Outputs) output.MaxSizeMB = 4;
        ConversionReport report = new ConversionRunner().Run(config, Directory.CreateDirectory(Path.Combine(_dir, "parts")).FullName);
        Assert.DoesNotContain(report.Issues, i => i.Code == "readback-mismatch");
        var parts = report.WrittenFiles().ToList();
        Assert.True(parts.Count > 2);
        string[][] names = parts.Select(p => (string[])[.. Mail2Pst.Core.Writing.OriginalFolderNames.Read(p).Values]).ToArray();
        Assert.All(parts.Zip(names), p =>
        {
            Assert.Equal(InOutlook(p.First).Count(n => n == "A B"), p.Second.Length);
        });
        // An empty folder of a part is left out of the export, as always.
        string[] back = parts.SelectMany(NamesAfterExport).ToArray();
        Assert.Equal(["A\u0007B", "A\u0008B"], back.Distinct().Order(StringComparer.Ordinal));
        Assert.True(back.Length >= parts.Count);
        Assert.Equal(["A\u0007B", "A\u0008B"], names.SelectMany(n => n).Distinct().Order(StringComparer.Ordinal));
        Assert.Contains("A\u0008B", names[^1]);
    }

    /// <summary>What is renamed in Outlook to the name that it had there is still the same folder.</summary>
    [Fact]
    public void NameThatComesBackInOutlook_IsTheOldOne()
    {
        Folder(Root("p"), "f1", "A\u0007B");
        string pst = Convert("p").Pst;
        InOutlook(pst, f => { if (f.DisplayName == "A B") f.PC.SetStringProperty(PropertyID.PidTagDisplayName, "New name"); });
        InOutlook(pst, f => { if (f.DisplayName == "New name") f.PC.SetStringProperty(PropertyID.PidTagDisplayName, "A B"); });
        Assert.Equal(["A\u0007B"], NamesAfterExport(pst));
    }

    /// <summary>After a rename in Outlook, the new name goes to Thunderbird and is the only one in the next PST.</summary>
    [Fact]
    public void NewNameInOutlook_StaysAfterASecondImport()
    {
        Folder(Root("p"), "f1", "A\u0007B");
        Folder(Root("p"), "f2", "A\u0008B");
        string pst = Convert("p").Pst;
        bool first = true;
        InOutlook(pst, f => { if (f.DisplayName == "A B" && first) { first = false; f.PC.SetStringProperty(PropertyID.PidTagDisplayName, "New name"); } });
        new PstExportRunner().Run(pst, Path.Combine(_dir, "again"), false);
        string next = Convert("again").Pst;
        Assert.Equal(["A B", "New name"], InOutlook(next).Where(n => n is "A B" or "New name").Order(StringComparer.Ordinal));
        Assert.Single(Mail2Pst.Core.Writing.OriginalFolderNames.Read(next));
    }

    [Fact]
    public void OrdinaryFolder_HasNoNameOfItsOwn()
    {
        Folder(Root("p"), "f1", "Year 2026");
        string pst = Convert("p").Pst;
        Assert.Empty(Mail2Pst.Core.Writing.OriginalFolderNames.Read(pst));
        Assert.Contains("Year 2026", InOutlook(pst));
    }

    // ---- Address books ----

    private void Book(string profile, string file, string name)
    {
        string path = Directory.CreateDirectory(Path.Combine(_dir, profile)).FullName;
        Mail2Pst.Core.Reverse.Items.AddressBookWriter.Write(Path.Combine(path, file), []);
        File.AppendAllLines(Path.Combine(path, "prefs.js"), Mail2Pst.Core.Reverse.Items.ContactExport.Preferences(Path.GetFileNameWithoutExtension(file).Replace("-", ""), name, file));
    }

    private static string[] BooksIn(string profile) =>
        Mail2Pst.Core.Contacts.AddressBookRegistryReader.Read(Path.Combine(profile, "prefs.js")).Select(e => e.Name!).Order(StringComparer.Ordinal).ToArray();

    private string[] BooksAfterExport(string pst)
    {
        string back = Path.Combine(_dir, "back-" + Guid.NewGuid().ToString("N"));
        Assert.Equal(RunOutcome.Complete, new PstExportRunner().Run(pst, back, true).Outcome);
        return BooksIn(back);
    }

    [Fact]
    public void AddressBook_KeepsItsExactName()
    {
        Folder(Root("p"), "f1", "Mail");
        string[] names = ["A B", "A\u0007B", "A\u0008B", "\u0007", "Plain", "Two words"];
        for (int i = 0; i < names.Length; i++) Book("p", $"abook-{i}.sqlite", names[i]);
        var (report, pst) = Convert("p");
        Assert.Equal((3, "notice"), (report.IssueSummary.Single(i => i.Code == "invalid-folder-name").Count, report.IssueSummary.Single(i => i.Code == "invalid-folder-name").Origin));
        Assert.Equal(["A B", "A B", "A B", "Address book", "Plain", "Two words"], InOutlook(pst).Where(n => n != "Mail").Order(StringComparer.Ordinal).ToArray()[..6]);
        Assert.Equal(names.Order(StringComparer.Ordinal), BooksAfterExport(pst));
        Assert.Equal(["A\u0007B", "A\u0008B", "\u0007"], Mail2Pst.Core.Writing.OriginalFolderNames.Read(pst).Values.Order(StringComparer.Ordinal).OrderBy(n => n.Length == 1));
    }

    [Fact]
    public void AddressBook_WithANewNameInOutlook_HasThatOne()
    {
        Folder(Root("p"), "f1", "Mail");
        Book("p", "abook-1.sqlite", "A\u0007B");
        string pst = Convert("p").Pst;
        InOutlook(pst, f => { if (f.DisplayName == "A B") f.PC.SetStringProperty(PropertyID.PidTagDisplayName, "New name"); });
        Assert.Equal(["New name"], BooksAfterExport(pst));
    }

    // ---- Calendars ----

    private void Calendar(string profile, string id, string name, string items)
    {
        string path = Directory.CreateDirectory(Path.Combine(_dir, profile)).FullName, file = Path.Combine(path, id + ".ics"), key = $"user_pref(\"calendar.registry.{id}.";
        File.WriteAllText(file, $"BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Example//EN\r\n{items}END:VCALENDAR\r\n");
        File.AppendAllLines(Path.Combine(path, "prefs.js"), [$"{key}name\", \"{string.Concat(name.Select(c => c < ' ' ? $"\\u{(int)c:x4}" : c.ToString()))}\");", $"{key}type\", \"ics\");", $"{key}uri\", \"{new Uri(file).AbsoluteUri}\");"]);
    }

    private const string Event = "BEGIN:VEVENT\r\nUID:e1\r\nDTSTAMP:20260101T080000Z\r\nSUMMARY:x\r\nDTSTART:20260102T080000Z\r\nDTEND:20260102T090000Z\r\nEND:VEVENT\r\n";
    private const string Todo = "BEGIN:VTODO\r\nUID:t1\r\nDTSTAMP:20260101T080000Z\r\nSUMMARY:y\r\nEND:VTODO\r\n";

    private string[] CalendarsAfterExport(string pst)
    {
        string back = Path.Combine(_dir, "back-" + Guid.NewGuid().ToString("N"));
        Assert.Equal(RunOutcome.Complete, new PstExportRunner().Run(pst, back, true).Outcome);
        return Mail2Pst.Core.Calendar.CalendarRegistryReader.Read(Path.Combine(back, "prefs.js")).Select(e => e.DisplayName).Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>Outlook shows a name that can be read, and Thunderbird gets its own one back. A calendar with events and tasks is two folders and one notice.</summary>
    [Fact]
    public void Calendar_KeepsItsExactName()
    {
        Folder(Root("p"), "f1", "Mail");
        string[] names = ["A B", "A\u0007B", "A\u0008B", "\u0007", "Plain", "Two words"];
        for (int i = 0; i < names.Length; i++) Calendar("p", $"c{i}", names[i], Event.Replace("e1", $"e{i}") + (i == 1 ? Todo : ""));
        var (report, pst) = Convert("p");
        Assert.Equal((3, "notice"), (report.IssueSummary.Single(i => i.Code == "invalid-folder-name").Count, report.IssueSummary.Single(i => i.Code == "invalid-folder-name").Origin));
        Assert.Equal(["A B", "A B", "A B", "A B", "Calendar", "Plain", "Two words"], InOutlook(pst).Where(n => n != "Mail").Order(StringComparer.Ordinal).ToArray()[..7]);
        Assert.Equal(names.Append("A\u0007B (tasks)").Order(StringComparer.Ordinal), CalendarsAfterExport(pst));
    }

    [Fact]
    public void Calendar_WithANewNameInOutlook_HasThatOne()
    {
        Folder(Root("p"), "f1", "Mail");
        Calendar("p", "c1", "A\u0007B", Event);
        string pst = Convert("p").Pst;
        InOutlook(pst, f => { if (f.DisplayName == "A B") f.PC.SetStringProperty(PropertyID.PidTagDisplayName, "New name"); });
        Assert.Equal(["New name"], CalendarsAfterExport(pst));
    }

    /// <summary>The user chose another folder, so the name of the calendar has nothing to do with it.</summary>
    [Fact]
    public void Calendar_InAnotherFolder_HasNoExactName()
    {
        Folder(Root("p"), "f1", "Mail");
        Calendar("p", "c1", "A\u0007B", Event);
        string path = Path.Combine(_dir, "p");
        ConversionConfig config = ConfigFromDiscovery.Build(MailProfileDiscovery.Discover(path), new() { ProfilePath = path });
        foreach (var calendar in config.Outputs.SelectMany(o => o.Calendars ?? [])) calendar.AppointmentFolderPath = ["Calendars", "Mine"];
        ConversionReport report = new ConversionRunner().Run(config, Directory.CreateDirectory(Path.Combine(_dir, "pst")).FullName);
        Assert.DoesNotContain(report.Issues, i => i.Code == "invalid-folder-name");
        Assert.Equal(["Mine"], CalendarsAfterExport(Assert.Single(report.WrittenFiles())));
    }
}
