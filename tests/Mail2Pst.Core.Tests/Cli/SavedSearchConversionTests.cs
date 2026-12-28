// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.SavedSearches;
using Mail2Pst.Core.Writing;
using Mail2Pst.TestSupport;
using PSTFileFormat;
using Xunit;
using static Mail2Pst.Core.Tests.Cli.ExportCommandE2ETests;

namespace Mail2Pst.Core.Tests.Cli;

public sealed class SavedSearchConversionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cm-search-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);
    private const string Root = "mailbox://nobody@Local%20Folders/";
    private const string NativeText = "OR (subject,contains,\"zz (1)\") OR (from,isn't,bob@example.com)";
    private const string Read = "AND (status,is,read) AND (status,is,flagged)";

    private string Profile(string terms, string second = "Sent")
    {
        string profile = FolderStateProfiles.Write("no-folder", Path.Combine(_dir, "profile"));
        File.WriteAllText(Path.Combine(profile, "prefs.js"), """
            user_pref("mail.server.server1.type", "none");
            user_pref("mail.server.server1.hostname", "Local Folders");
            user_pref("mail.server.server1.userName", "nobody");
            user_pref("mail.server.server1.directory-rel", "[ProfD]Mail/Local Folders");
            user_pref("mail.account.account1.server", "server1");
            """);
        string local = Path.Combine(profile, "Mail", "Local Folders");
        string inbox = Path.Combine(local, "Inbox");
        File.WriteAllText(inbox, File.ReadAllText(inbox).Replace("Subject:", "X-Mozilla-Status: 0001\r\nSubject:"));
        File.Copy(Path.Combine(local, "Inbox"), Path.Combine(local, "Sent"));
        File.WriteAllText(Path.Combine(local, "Find.msf"), FolderStateProfiles.Index(0, search: true, flags: 0x24)
            .Replace("(8B=searchStr)", "(8B=searchStr)(8E=searchFolderUri)")
            .Replace(@"AND \(unread,is,true\)", terms.Replace("$", @"\$").Replace("(", @"\(").Replace(")", @"\)") + ")(^8E=" + Root + "Inbox|" + Root + second));
        return profile;
    }

    [Theory]
    [InlineData(Read, "Sent", null)]
    [InlineData("AND (body,contains,secret)", "Sent", "saved-search-kept")]
    [InlineData(Read, "Missing", "saved-search-not-restorable")]
    [InlineData(Read, "Sent", "saved-searches-excluded")]
    public async Task PreservesDefinitionAndOnlyCreatesEquivalentSearch(string terms, string second, string? issue)
    {
        bool exclude = issue == "saved-searches-excluded";
        string[] args = ["convert", "--profile", Profile(terms, second), "--output", Path.Combine(_dir, "out")];
        var run = await RunCliAsync(exclude ? [.. args, "--no-saved-searches"] : args);
        Assert.Equal(issue == "saved-search-not-restorable" ? 4 : 0, run.exit);
        if (run.exit == 4) { Assert.Contains(issue!, run.stdout); return; }
        var last = Events(run.stdout).Last();
        Assert.DoesNotContain("secret", run.stdout);
        var codes = last.GetProperty("issues").EnumerateArray().Select(i => i.GetProperty("code").GetString());
        if (issue is null) Assert.Empty(codes);
        else Assert.Contains(issue, codes);
        var file = new PSTFile(last.GetProperty("outputs")[0].GetString()!);
        try
        {
            var top = file.TopOfPersonalFolders;
            var root = PSTFolder.GetFolder(file, new NodeID(0x8042));
            Assert.Equal(issue is null ? 1 : 0, root.AssociatedMessageCount);
            Assert.Equal(exclude ? 0 : 1, top.AssociatedMessageCount);
            if (exclude) return;
            var note = top.GetAssociatedMessage(0).PC;
            Assert.Equal("IPM.Configuration.ContinuMailSavedSearch", note.GetStringProperty(PropertyID.PidTagMessageClass));
            var data = JsonDocument.Parse(note.GetBytesProperty(PropertyID.PidTagRoamingXmlStream)).RootElement;
            Assert.Equal(terms, data.GetProperty("terms").GetString());
            Assert.Equal(2, data.GetProperty("scope").GetArrayLength());
            if (issue is null)
            {
                var native = root.GetAssociatedMessage(0).PC;
                Assert.Equal("IPM.Microsoft.WunderBar.SFInfo", native.GetStringProperty(PropertyID.PidTagMessageClass));
                Assert.Equal("Find", native.GetStringProperty(PropertyID.PidTagSubject));
            }
        }
        finally { file.CloseFile(); }
    }

    // To check one search read the list of all of them, and the names of all folders, so 800 of them took more than a minute.
    [Fact]
    public void ToCheckASearch_CostsTheSameWithManyBesideIt()
    {
        string local = Path.Combine(Profile(Read), "Mail", "Local Folders");
        Check(20);
        long one = Check(50), four = Check(200);
        Assert.True(four < 6 * one, $"{one / 50} bytes for each of 50 searches, {four / 200} for each of 200");

        long Check(int count)
        {
            string text = File.ReadAllText(Path.Combine(local, "Find.msf"));
            var output = new OutputGroupConfig { Name = "Trial" + count, Sources = [
                new() { Type = "mbox", Path = Path.Combine(local, "Inbox"), TargetFolder = "Inbox" },
                new() { Type = "mbox", Path = Path.Combine(local, "Sent"), TargetFolder = "Sent" }] };
            for (int i = 0; i < count; i++)
            {
                File.WriteAllText(Path.Combine(local, $"Find{i}.msf"), text);
                output.Sources.Add(new() { Type = "search", Path = Path.Combine(local, $"Find{i}.msf"), TargetFolder = "Find" + i });
            }
            var plan = Assert.Single(MappingEngine.BuildPlan(new ConversionConfig { ProfilePath = Path.Combine(_dir, "profile"), Outputs = [output] }));
            var report = new ConversionReport();
            PlannedMessage Mail(string folder) => new() { TargetFolderPath = [folder], Message = new MailMessage { Subject = "sample", TextBody = "text", ReadStateSource = ReadStateSource.Index } };
            var files = new PstWriter().WritePlan(plan, [Mail("Inbox"), Mail("Sent")], _dir, report);
            var pst = new PSTFile(Assert.Single(files), FileAccess.Read);
            try { Assert.Equal(count, PSTFolder.GetFolder(pst, new NodeID(0x8042)).AssociatedMessageCount); }
            finally { pst.CloseFile(); }
            long before = GC.GetAllocatedBytesForCurrentThread();
            plan.Searches!.Compare(files, report);
            long used = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Empty(report.Issues);
            return used;
        }
    }

    [Theory]
    [InlineData("junk")]
    [InlineData("junk elsewhere")]
    [InlineData("merged")]
    [InlineData("merged with another")]
    [InlineData("split")]
    [InlineData("readback")]
    public void ScopeAndReadback(string scenario)
    {
        string profile = Profile(Read);
        string local = Path.Combine(profile, "Mail", "Local Folders");
        string second = scenario.StartsWith("merged") ? "Inbox" : "Sent";
        if (scenario == "merged with another")
        {
            string index = Path.Combine(local, "Find.msf");
            File.WriteAllText(index, File.ReadAllText(index).Replace("|" + Root + "Sent", ""));
        }
        var config = new ConversionConfig
        {
            ProfilePath = profile,
            JunkHandling = scenario.StartsWith("junk") ? JunkHandlingMode.Folder : JunkHandlingMode.Off,
            Outputs = [new() { Name = "Trial", Sources = [
                new() { Type = "mbox", Path = Path.Combine(local, "Inbox"), TargetFolder = "Inbox" },
                new() { Type = "mbox", Path = Path.Combine(local, "Sent"), TargetFolder = second },
                new() { Type = "search", Path = Path.Combine(local, "Find.msf"), TargetFolder = "Find" }
            ] }]
        };
        var plan = Assert.Single(MappingEngine.BuildPlan(config));
        if (scenario == "split") plan.MaxSizeBytes = 1;
        var report = new ConversionReport();
        PlannedMessage Mail(string folder) => new() { TargetFolderPath = [folder], MovedFrom = scenario == "junk" ? ["Inbox"] : null, Message = new MailMessage { Subject = "sample", TextBody = "text", ReadStateSource = ReadStateSource.Index } };
        var files = new PstWriter().WritePlan(plan, [Mail("Inbox"), Mail(second)], _dir, report);
        Assert.Equal(scenario == "split" ? 2 : 1, files.Count);
        plan.Searches!.Compare(files, report);
        Assert.DoesNotContain(report.Issues, i => i.Code == "readback-mismatch");
        foreach (string path in files)
        {
            var pst = new PSTFile(path, FileAccess.ReadWrite);
            try
            {
                Assert.Equal(1, pst.TopOfPersonalFolders.AssociatedMessageCount);
                Assert.Equal(scenario is "readback" or "merged" or "junk elsewhere" ? 1 : 0, PSTFolder.GetFolder(pst, new NodeID(0x8042)).AssociatedMessageCount);
                if (scenario != "readback") continue;
                pst.BeginSavingChanges();
                var note = pst.TopOfPersonalFolders.GetAssociatedMessage(0);
                note.PC.SetBytesProperty(PropertyID.PidTagRoamingXmlStream, [1, 2, 3]);
                note.SaveChanges();
                pst.EndSavingChanges();
            }
            finally { pst.CloseFile(); }
        }
        string? expected = scenario switch { "junk" => "saved-search-kept", "split" or "merged with another" => "saved-search-not-restorable", _ => null };
        Assert.Equal(expected is null ? [] : [expected], report.Issues.Select(i => i.Code).Where(c => c is "saved-search-kept" or "saved-search-not-restorable"));
        Assert.Equal(scenario == "junk", report.Issues.Any(i => i.Code == "saved-search-junk-moved"));
        if (scenario == "readback")
        {
            plan.Searches.Compare(files, report);
            Assert.Contains(report.Issues, i => i.Code == "readback-mismatch");
        }
    }

    [Fact]
    public async Task AMailWithoutReadMarkIsUnreadInThunderbirdAndReadInOutlook()
    {
        string profile = Profile(Read);
        string path = Path.Combine(profile, "Mail", "Local Folders", "Inbox");
        File.WriteAllText(path, File.ReadAllText(path).Replace("X-Mozilla-Status: 0001\r\n", ""));
        var run = await RunCliAsync("convert", "--profile", profile, "--output", Path.Combine(_dir, "out"));
        Assert.Equal(0, run.exit);
        Assert.Contains("read-state-missing", run.stdout);
        Assert.Contains("saved-search-kept", run.stdout);
    }

    /// <summary>The address of a search has the account in it, wherever Thunderbird keeps that account.</summary>
    [Theory]
    [InlineData("../away/Local Folders")]
    [InlineData("MyMail/deep/er/Local Folders")]
    [InlineData("../Documents")]
    public async Task SearchOfAMovedAccount_IsConverted(string place)
    {
        string profile = Profile(Read), to = Path.GetFullPath(Path.Combine(profile, place)), prefs = Path.Combine(profile, "prefs.js");
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        Directory.Move(Path.Combine(profile, "Mail", "Local Folders"), to);
        File.WriteAllText(prefs, File.ReadAllText(prefs).Replace("[ProfD]Mail/Local Folders", "[ProfD]" + place));
        var run = await RunCliAsync("convert", "--profile", profile, "--output", Path.Combine(_dir, "out"));
        Assert.True(run.exit == 0, run.stdout);
        Assert.Empty(Events(run.stdout).Last().GetProperty("issues").EnumerateArray());
        var file = new PSTFile(Events(run.stdout).Last().GetProperty("outputs")[0].GetString()!);
        try { Assert.Equal(1, PSTFolder.GetFolder(file, new NodeID(0x8042)).AssociatedMessageCount); }
        finally { file.CloseFile(); }
    }

    [Fact]
    public async Task ProfileListWinsOverStaleIndex()
    {
        string profile = Profile(Read);
        File.WriteAllText(Path.Combine(profile, "virtualFolders.dat"), $"version=1\nuri={Root}Find\nscope={Root}Inbox\nterms=AND (body,contains,secret)\nsearchOnline=false\n");
        var run = await RunCliAsync("convert", "--profile", profile, "--output", Path.Combine(_dir, "out"));
        Assert.Equal(0, run.exit);
        Assert.Contains("saved-search-kept", run.stdout);
        Assert.DoesNotContain("secret", run.stdout);
    }

    [Fact]
    public async Task DamagedListCannotSilentlyUseStaleIndex()
    {
        string profile = Profile(Read);
        File.WriteAllBytes(Path.Combine(profile, "virtualFolders.dat"), [0xff, 0x00, 0xfa]);
        var run = await RunCliAsync("convert", "--profile", profile, "--output", Path.Combine(_dir, "out"));
        Assert.Equal(4, run.exit);
        Assert.Contains("saved-search-not-converted", run.stdout);
    }

    // Each of these gives an answer in Outlook that Thunderbird does not give, or needs what the PST does not have.
    [Theory]
    [InlineData("plain", "AND (status,is,read)", null, 1)]
    [InlineData("deleted", "AND (status,is,read)", "saved-search-kept", 0)]
    [InlineData("importance", "AND (priority,is higher than,Normal)", "saved-search-kept", 0)]
    [InlineData("importance", "AND (status,is,read)", null, 1)]
    [InlineData("x-priority", "AND (priority,is higher than,Normal)", null, 1)]
    [InlineData("tag", "AND (tag,contains,custom)", null, 1)]
    [InlineData("standard tag", "AND (tag,doesn't contain,$label1)", null, 1)]
    [InlineData("twins", "AND (tag,contains,custom)", "saved-search-kept", 0)]
    [InlineData("unknown tag", "AND (tag,contains,nobody)", "saved-search-not-restorable", 0)]
    [InlineData("unified", "AND (status,is,read)", null, 1)]
    [InlineData("not chosen", "AND (status,is,read)", "saved-searches-excluded", 0)]
    [InlineData("feeds", "AND (status,is,read)", null, 1)]
    // Text: only when the answer is certain for every mail of the folders that are searched.
    [InlineData("text", "AND (subject,contains,invoice)", null, 1)]
    [InlineData("text", "OR (from,doesn't contain,bob) OR (status,is,flagged)", null, 1)]
    [InlineData("text", "AND (subject,contains,invoice) AND (body,contains,a)", "saved-search-kept", 0)]
    [InlineData("text", "AND (subject,contains,ivoicé)", "saved-search-kept", 0)]
    [InlineData("special letter", "AND (subject,contains,invoice)", "saved-search-kept", 0)]
    [InlineData("special letter", "AND (subject,begins with,invoice)", null, 1)]
    [InlineData("special letter", "AND (from,contains,anna)", null, 1)]
    [InlineData("special letter elsewhere", "AND (subject,contains,invoice)", null, 1)]
    [InlineData("special letter in a dropped mail", "AND (subject,contains,invoice)", null, 1)]
    [InlineData("online", "AND (subject,contains,invoice)", "saved-search-kept", 0)]
    public async Task NativeSearchOnlyWhereBothFindTheSameMail(string scenario, string terms, string? issue, int native)
    {
        string profile = Profile(terms), local = Path.Combine(profile, "Mail", "Local Folders"), inbox = Path.Combine(local, "Inbox"), prefs = Path.Combine(profile, "prefs.js");
        void Header(string line) => File.WriteAllText(inbox, File.ReadAllText(inbox).Replace("Subject:", line + "\r\nSubject:"));
        if (scenario == "special letter") Mail(inbox, "Subject: B\u00f8ger", "0001");
        if (scenario == "special letter elsewhere") Mail(Path.Combine(local, "Other"), "Subject: B\u00f8ger", "0001");
        if (scenario == "special letter in a dropped mail") Mail(inbox, "Subject: B\u00f8ger", "0009");
        static void Mail(string path, string subject, string state) =>
            File.AppendAllText(path, $"\nFrom - Fri Mar 01 10:00:00 2024\nX-Mozilla-Status: {state}\nFrom: Anna <anna@example.com>\n{subject}\nMessage-ID: <{Guid.NewGuid()}@example.com>\n\ntext\n");
        if (scenario == "deleted") File.WriteAllText(inbox, File.ReadAllText(inbox).Replace("X-Mozilla-Status: 0001", "X-Mozilla-Status: 0009"));
        if (scenario == "importance") Header("Importance: high");
        if (scenario == "x-priority") Header("X-Priority: 1");
        if (scenario is "tag" or "twins")
        {
            Header("X-Mozilla-Keys: custom");
            File.AppendAllText(prefs, "\nuser_pref(\"mailnews.tags.custom.tag\", \"Project\");\nuser_pref(\"mailnews.tags.custom.color\", \"#FF0000\");\n");
        }
        if (scenario == "twins") File.AppendAllText(prefs, "user_pref(\"mailnews.tags.other.tag\", \"Project\");\nuser_pref(\"mailnews.tags.other.color\", \"#00FF00\");\n");
        string List(string address) => $"uri={address}\nscope={Root}Inbox|{Root}Sent\nterms={terms}\nsearchOnline=false\n";
        if (scenario == "online") File.WriteAllText(Path.Combine(profile, "virtualFolders.dat"), "version=1\n" + List(Root + "Find").Replace("=false", "=true"));
        if (scenario == "unified") File.WriteAllText(Path.Combine(profile, "virtualFolders.dat"), "version=1\n" + List(Root + "Find") + "uri=mailbox://nobody@smart%20mailboxes/tags/%24label1\nsearchFolderFlag=1000\nscope=*\nterms=AND (tag,contains,$label1)\nsearchOnline=false\n");
        if (scenario == "not chosen") File.WriteAllText(Path.Combine(profile, "virtualFolders.dat"), "version=1\n" + List(Root + "Find"));
        if (scenario == "feeds")
        {
            File.WriteAllText(prefs, File.ReadAllText(prefs).Replace("\"none\"", "\"rss\"").Replace("hostname\", \"Local Folders\"", "hostname\", \"Feeds\""));
            File.WriteAllText(Path.Combine(local, "Find.msf"), File.ReadAllText(Path.Combine(local, "Find.msf")).Replace("Local%20Folders", "Feeds"));
        }
        string[] args = ["convert", "--profile", profile, "--output", Path.Combine(_dir, "out")];
        if (scenario == "not chosen" || scenario.EndsWith("dropped mail"))
        {
            var chosen = new ConversionConfig { ProfilePath = profile, DropExpunged = scenario != "not chosen", Outputs = [new() { Name = "Trial", Sources = [new() { Type = "mbox", Path = inbox, TargetFolder = "Inbox" }] }] };
            if (chosen.DropExpunged) chosen.Outputs[0].Sources!.AddRange([new() { Type = "mbox", Path = Path.Combine(local, "Sent"), TargetFolder = "Sent" }, new() { Type = "search", Path = Path.Combine(local, "Find.msf"), TargetFolder = "Find" }]);
            string file = Path.Combine(_dir, "config.json");
            File.WriteAllText(file, JsonSerializer.Serialize(chosen, JsonSerializerOptions.Web));
            args = ["convert", "--config", file, "--output", Path.Combine(_dir, "out")];
        }
        var run = await RunCliAsync(args);
        Assert.True(run.exit == (issue == "saved-search-not-restorable" ? 4 : 0), run.stdout);
        Assert.Equal(issue is null ? [] : [issue], Events(run.stdout).Last().GetProperty("issues").EnumerateArray().Select(i => i.GetProperty("code").GetString()).Where(c => c!.StartsWith("saved-search")));
        if (run.exit != 0) return;
        string path = Events(run.stdout).Last().GetProperty("outputs")[0].GetString()!;
        var pst = new PSTFile(path);
        try { Assert.Equal(native, PSTFolder.GetFolder(pst, new NodeID(0x8042)).AssociatedMessageCount); }
        finally { pst.CloseFile(); }
        if (scenario is not ("tag" or "twins" or "standard tag")) return;
        string back = Path.Combine(_dir, "back");
        new PstExportRunner().Run(path, back, true);
        string key = Assert.Single(SearchTerms.Parse(SavedSearch.Read(Directory.GetFiles(back, "Find.msf", SearchOption.AllDirectories).Single())!.Terms)!.Terms).Value;
        Assert.Contains($"mailnews.tags.{key}.tag", File.ReadAllText(Path.Combine(back, "prefs.js")));
        if (scenario != "standard tag") Assert.Matches($"(?m)^X-Mozilla-Keys: {System.Text.RegularExpressions.Regex.Escape(key)} *\r?$", File.ReadAllText(Directory.GetFiles(back, "Inbox", SearchOption.AllDirectories).Single()));
    }

    // One damaged record must not keep the mail from being exported, and must not pass in silence.
    [Theory]
    [InlineData("name of the native search", 0)]
    [InlineData("native definition", 0)]
    [InlineData("kept definition", 1)]      // the native search still tells it
    [InlineData("line break", 0)]
    [InlineData("class of the native search", 1)]
    public async Task ADamagedRecordIsReportedAndTheMailIsStillExported(string what, int returned)
    {
        var run = await RunCliAsync("convert", "--profile", Profile(Read), "--output", Path.Combine(_dir, "out"));
        Assert.Equal(0, run.exit);
        string path = Events(run.stdout).Last().GetProperty("outputs")[0].GetString()!;
        var pst = new PSTFile(path, FileAccess.ReadWrite);
        try
        {
            pst.BeginSavingChanges();
            var item = (what.Contains("native") ? PSTFolder.GetFolder(pst, new NodeID(0x8042)) : pst.TopOfPersonalFolders).GetAssociatedMessage(0);
            var property = what switch { "name of the native search" => PropertyID.PidTagSubject, "native definition" => (PropertyID)0x6845, "class of the native search" => PropertyID.PidTagMessageClass, _ => PropertyID.PidTagRoamingXmlStream };
            if (what == "line break")
            {
                string note = System.Text.Encoding.UTF8.GetString(item.PC.GetBytesProperty(property));
                item.PC.SetBytesProperty(property, System.Text.Encoding.UTF8.GetBytes(note.Replace(Read, Read + "\\nuri=x")));
            }
            else
            {
                item.PC.RemoveProperty(property);
                item.PC.SetInt32Property(property, 7);
            }
            item.SaveChanges();
            pst.EndSavingChanges();
        }
        finally { pst.CloseFile(); }
        string output = Path.Combine(_dir, "back");
        var report = new PstExportRunner().Run(path, output, true);
        if (!what.StartsWith("class"))
        {
            Assert.Contains("saved-search-changed", report.Issues.Select(i => i.Code));
            Assert.Equal(RunOutcome.Incomplete, report.Outcome);
        }
        Assert.Contains(Directory.GetFiles(_dir, "Inbox", SearchOption.AllDirectories), f => f.Contains("back") && new FileInfo(f).Length > 0);
        var back = Directory.GetFiles(_dir, "*.msf", SearchOption.AllDirectories).Where(f => f.Contains("back")).Select(SavedSearch.Read).Where(s => s is not null).ToList();
        Assert.Equal(returned, back.Count);
        Assert.All(back, s => Assert.Equal(Read, s!.Terms));
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("rewritten")]
    [InlineData("scope")]
    [InlineData("subfolders")]
    [InlineData("renamed")]
    [InlineData("deleted")]
    [InlineData("changed")]
    [InlineData("unsupported")]
    [InlineData("unsupported in outlook")]
    [InlineData("outlook")]
    [InlineData("selection")]
    [InlineData("folder")]
    [InlineData("tag")]
    [InlineData("text")]
    [InlineData("native text")]
    [InlineData("native text, other folder")]
    [InlineData("native text, other text")]
    public async Task ReturnSearch(string change)
    {
        string terms = change switch { "tag" => "AND (tag,contains,custom)", "text" => "AND (subject,contains,Ærø)", _ => change.StartsWith("native") ? NativeText : Read };
        string profile = Profile(terms);
        if (change == "tag")
            File.AppendAllText(Path.Combine(profile, "prefs.js"), "\nuser_pref(\"mailnews.tags.custom.tag\", \"Project\");\nuser_pref(\"mailnews.tags.custom.color\", \"#FF0000\");\n");
        var run = await RunCliAsync("convert", "--profile", profile, "--output", Path.Combine(_dir, "out"));
        Assert.Equal(0, run.exit);
        string path = Events(run.stdout).Last().GetProperty("outputs")[0].GetString()!;
        var pst = new PSTFile(path, FileAccess.ReadWrite);
        uint inbox;
        try
        {
            var local = pst.TopOfPersonalFolders.GetChildFolders().Single(f => f.DisplayName == "Local Folders");
            var folder = local.GetChildFolders().Single(f => f.DisplayName == "Inbox");
            inbox = folder.NodeID.Value;
            var root = PSTFolder.GetFolder(pst, new NodeID(0x8042));
            pst.BeginSavingChanges();
            if (change is "deleted" or "outlook" or "unsupported in outlook")
            {
                var owner = change == "deleted" ? root : pst.TopOfPersonalFolders;
                var table = owner.GetAssociatedContentsTable();
                table.DeleteRow(0);
                table.SaveChanges(owner.GetAssociatedContentsTableNodeID());
            }
            if (change.StartsWith("native")) Assert.Equal(1, root.AssociatedMessageCount);
            if (change.StartsWith("native text,"))
            {
                var item = root.GetAssociatedMessage(0);
                byte[] store = PSTNode.GetPSTNode(pst, new NodeID(0x21)).PC.GetBytesProperty(PropertyID.PidTagRecordKey);
                string now = change.EndsWith("folder") ? NativeText : NativeText.Replace("zz", "yy");
                item.PC.SetBytesProperty((PropertyID)0x6845, OutlookSearch.Build(store, [inbox], OutlookSearch.Translate(SearchTerms.Parse(now)!, _ => null, 0, _ => true)!));
                item.SaveChanges();
            }
            if (change == "folder") { folder.DisplayName = "Moved"; folder.SaveChanges(); }
            if (change is "scope" or "subfolders")
            {
                // What the window "Custom Search Folder" of Outlook 16.0.20625 stores: the names of the folders as text,
                // whether their subfolders count, and the folders.
                var item = root.GetAssociatedMessage(0);
                byte[] store = PSTNode.GetPSTNode(pst, new NodeID(0x21)).PC.GetBytesProperty(PropertyID.PidTagRecordKey);
                byte[] plain = OutlookSearch.Build(store, [change == "scope" ? inbox : local.NodeID.Value], OutlookSearch.Translate(SearchTerms.Parse(Read)!, _ => null, 0)!);
                string text = change == "scope" ? "Inbox" : "Local Folders";
                item.PC.SetBytesProperty((PropertyID)0x6845, [.. plain[..17], (byte)(change == "scope" ? 0 : 1), 0, 0, 0,
                    (byte)text.Length, .. System.Text.Encoding.Unicode.GetBytes(text), .. plain[22..38], 0xB6, 1, 0, 0, .. plain[42..]]);
                item.SaveChanges();
            }
            if (change == "rewritten")
            {
                // Outlook 16.0.20625 stores the definition again when it shows the search, with chance bytes in the gaps.
                var item = root.GetAssociatedMessage(0);
                byte[] definition = item.PC.GetBytesProperty((PropertyID)0x6845);
                new byte[] { 0x91, 0xAC, 0x6E, 0xDA }.CopyTo(definition, 46);
                item.PC.SetBytesProperty((PropertyID)0x6845, definition);
                item.SaveChanges();
            }
            if (change is "renamed" or "changed" or "unsupported" or "unsupported in outlook")
            {
                var item = root.GetAssociatedMessage(0);
                if (change == "renamed") item.PC.SetStringProperty(PropertyID.PidTagSubject, "Renamed");
                else
                {
                    byte[] key = PSTNode.GetPSTNode(pst, new NodeID(0x21)).PC.GetBytesProperty(PropertyID.PidTagRecordKey);
                    var filter = OutlookSearch.Translate(SearchTerms.Parse("AND (status,is,replied)")!, _ => null, 0)!;
                    item.PC.SetBytesProperty((PropertyID)0x6845, change.StartsWith("unsupported") ? [1, 2] : OutlookSearch.Build(key, [inbox], filter));
                }
                item.SaveChanges();
            }
            pst.EndSavingChanges();
        }
        finally { pst.CloseFile(); }
        string output = Path.Combine(_dir, "back");
        var report = new PstExportRunner().Run(path, output, true, selected: change == "selection" ? new System.Collections.Generic.HashSet<uint> { inbox } : null);
        if (change is "unsupported" or "unsupported in outlook" or "selection" or "native text, other text")
        {
            Assert.Contains(change == "unsupported in outlook" ? "outlook-search-not-exported" : "saved-search-changed", report.Issues.Select(i => i.Code));
            Assert.Equal(RunOutcome.Incomplete, report.Outcome);
            return;
        }
        Assert.True(report.Outcome <= RunOutcome.CompleteWithLimitations, string.Join(" ", report.Issues.Select(i => i.Code)));
        var indexes = Directory.GetFiles(output, "*.msf", SearchOption.AllDirectories).Where(i => SavedSearch.Read(i) != null);
        if (change == "deleted") { Assert.Empty(indexes); return; }
        string index = Assert.Single(indexes);
        Assert.Equal(change == "renamed" ? "Renamed.msf" : "Find.msf", Path.GetFileName(index));
        if (change != "outlook") Assert.Equal("Local Folders.sbd", Path.GetFileName(Path.GetDirectoryName(index)));
        var search = SavedSearch.Read(index)!;
        Assert.Equal(change switch { "changed" or "scope" or "native text, other folder" => 1, "subfolders" => 3, _ => 2 }, search.Folders.Count);
        if (change == "subfolders") { Assert.Equal(["Local%20Folders", "Local%20Folders/Inbox", "Local%20Folders/Sent"], search.Folders.Select(f => f.Split('/', 4)[3])); return; }
        Assert.EndsWith(change == "folder" ? "/Moved" : "/Inbox", search.Folders[0]);
        if (change == "tag")
        {
            string key = Assert.Single(SearchTerms.Parse(search.Terms)!.Terms).Value;
            Assert.NotEqual("custom", key);
            Assert.Contains($"mailnews.tags.{key}.tag", File.ReadAllText(Path.Combine(output, "prefs.js")));
        }
        else Assert.Equal(change == "changed" ? "AND (status,is,replied)" : terms, search.Terms);
        if (change != "unchanged") return;
        var again = await RunCliAsync("convert", "--profile", output, "--output", Path.Combine(_dir, "again"));
        Assert.Equal(0, again.exit);
        Assert.DoesNotContain("saved-search-kept", again.stdout);
        var second = new PSTFile(Events(again.stdout).Last().GetProperty("outputs")[0].GetString()!);
        try { Assert.Equal(1, PSTFolder.GetFolder(second, new NodeID(0x8042)).AssociatedMessageCount); }
        finally { second.CloseFile(); }
    }

    // Thunderbird 162 and ESR 153.9 take the file for an ordinary folder when one value is not in the list of values.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EveryValueOfTheIndexIsInItsList(bool online)
    {
        string index = System.Text.Encoding.ASCII.GetString(MsfIndexWriter.Search("Find", Read, Root + "Inbox", online));
        string row = index[index.LastIndexOf("[1(", StringComparison.Ordinal)..];
        var values = System.Text.RegularExpressions.Regex.Matches(row, @"\(\^[0-9A-F]+([=^])([0-9A-F]+)\)");
        Assert.Equal(8, values.Count);
        Assert.All(values, v => { Assert.Equal("^", v.Groups[1].Value); Assert.Contains($"({v.Groups[2].Value}=", index); });
        // Thunderbird 162 writes 24 itself (createNewVirtualFolder). Without this value 162 and ESR 153.9 show an ordinary folder.
        string column = System.Text.RegularExpressions.Regex.Match(index, @"\(([0-9A-F]+)=flags\)").Groups[1].Value;
        string value = System.Text.RegularExpressions.Regex.Match(row, @"\(\^" + column + @"\^([0-9A-F]+)\)").Groups[1].Value;
        string flags = System.Text.RegularExpressions.Regex.Match(index, @"\(" + value + @"=([0-9a-f]+)\)").Groups[1].Value;
        Assert.Equal("24", flags);
    }

    // The finished file is read again. ReturnSearch reads it with the same code, so only a damaged file shows that this is done.
    [Theory]
    [InlineData("none", false)]
    [InlineData("terms", true)]
    [InlineData("scope", true)]
    [InlineData("last folder", true)]
    [InlineData("online", true)]
    [InlineData("index", true)]
    [InlineData("mailbox", true)]
    public async Task DamagedSearchInTheExport_IsReported(string damage, bool reported)
    {
        var run = await RunCliAsync("convert", "--profile", Profile(Read), "--output", Path.Combine(_dir, "out"));
        Assert.Equal(0, run.exit);
        string output = Path.Combine(_dir, "back");
        var runner = new PstExportRunner
        {
            BeforeReadback = staging =>
            {
                string index = Assert.Single(Directory.GetFiles(staging, "Find.msf", SearchOption.AllDirectories));
                string text = File.ReadAllText(index), changed = damage == "terms" ? text.Replace("flagged", "replied") : damage == "scope" ? text.Replace("/Sent", "/Sant")
                    : damage == "last folder" ? System.Text.RegularExpressions.Regex.Replace(text, @"\|mailbox:[^)]*/Sent", "") : damage == "online" ? text.Replace("(^B3^81)", "(^B3^80)") : text;
                Assert.Equal(damage is "terms" or "scope" or "last folder" or "online", text != changed);
                File.WriteAllText(index, changed);
                if (damage == "index") File.Delete(index);
                if (damage == "mailbox") File.WriteAllText(index[..^4], "text");
            },
        };
        var report = runner.Run(Events(run.stdout).Last().GetProperty("outputs")[0].GetString()!, output, true);
        Assert.Equal(reported, report.Issues.Any(i => i.Code == "readback-mismatch" && i.Origin == IssueOrigin.Converter));
        Assert.Equal(reported, report.Outcome == RunOutcome.Incomplete);
    }

    /// <summary>The finished PST is asked with sample mail, and for the folders by their names. Neither uses what wrote it.</summary>
    [Fact]
    public async Task AnotherSearchInThePst_IsSeen()
    {
        var run = await RunCliAsync("convert", "--profile", Profile(Read), "--output", Path.Combine(_dir, "out"));
        Assert.Equal(0, run.exit);
        string pst = Events(run.stdout).Last().GetProperty("outputs")[0].GetString()!;
        string[] both = ["Local Folders\0Inbox", "Local Folders\0Sent"];
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            PropertyContext Item() => PSTFolder.GetFolder(file, new NodeID(0x8042)).GetAssociatedMessage(0).PC;
            Guid id = new(Item().GetBytesProperty(SavedSearchWriter.SearchId));
            bool Finds(string terms, string[] paths) => SavedSearchWriter.Finds(file, id, "Find", SearchTerms.Parse(terms)!, k => k, paths);
            both = both.Select(p => file.TopOfPersonalFolders.FindChildFolder("Local Folders") is null ? p.Split('\0')[1] : p).ToArray();
            Assert.True(Finds(Read, both));
            Assert.False(Finds(Read, both[..1]));
            Assert.False(Finds(Read, [both[0], "Elsewhere"]));
            Assert.False(Finds(Read.Replace("AND", "OR"), both));
            Assert.False(Finds(Read.Replace("(status,is,flagged)", "(status,isn't,flagged)"), both));
            Assert.False(Finds(Read.Replace("flagged", "replied"), both));
            foreach (int time in new[] { 0x6834, 0x683A })     // MS-OXOSRCH 2.2.1.2.4 and 2.2.1.2.5: last used and to be filled when it was made
            {
                int kept = Item().GetInt32Property((PropertyID)time)!.Value;
                void Set(int minutes)
                {
                    file.BeginSavingChanges();
                    var item = PSTFolder.GetFolder(file, new NodeID(0x8042)).GetAssociatedMessage(0);
                    item.PC.SetInt32Property((PropertyID)time, minutes);
                    item.SaveChanges();
                    file.EndSavingChanges();
                }
                Set(0x0D5AA304);
                Assert.False(Finds(Read, both));
                Set(kept);
                Assert.True(Finds(Read, both));
            }
        }
        finally { file.CloseFile(); }
    }

    [Fact]
    public void AReturnedSearchObeysTheRulesForFolderFiles()
    {
        string root = Path.Combine(_dir, "mail"), deep = Path.Combine(root, new string('d', 80) + ".sbd");
        Directory.CreateDirectory(deep);
        string Place(string directory, string name)
        {
            string path = MboxTreePlanner.PlaceBeside(root, directory, name)!;
            File.WriteAllText(path, "");
            return Path.GetRelativePath(directory, path);
        }
        Assert.Equal("Find", Place(root, "Find"));
        Assert.Equal("find (2)", Place(root, "find"));
        Assert.Equal("Inbox (2)", Place(root, "Inbox"));
        string name = Place(deep, new string('n', 200)), again = Place(deep, new string('n', 200));
        Assert.NotEqual(name, again);
        Assert.All(new[] { name, again }, n => Assert.True(80 + 5 + n.Length <= 259 - 92 - 25 - 4, n));
        Assert.Null(MboxTreePlanner.PlaceBeside(root, Path.Combine(root, new string('e', 128) + ".sbd"), "Find"));
    }

    [Fact]
    public async Task CleanCopyRemovesOnlyPrivateSearchNotes()
    {
        string profile = Profile(Read);
        string local = Path.Combine(profile, "Mail", "Local Folders");
        string original = File.ReadAllText(Path.Combine(local, "Find.msf"));
        for (int i = 0; i < 18; i++)
            File.WriteAllText(Path.Combine(local, $"Other{i}.msf"), original.Replace("status,is,read", "body,contains,secret"));
        var run = await RunCliAsync("convert", "--profile", profile, "--output", Path.Combine(_dir, "out"));
        Assert.Equal(0, run.exit);
        string path = Events(run.stdout).Last().GetProperty("outputs")[0].GetString()!;
        string copy = Path.Combine(_dir, "clean.pst");
        CleanCopy.Make(path, copy);
        foreach (string name in new[] { path, copy })
        {
            var file = new PSTFile(name);
            try
            {
                Assert.Equal(name == path ? 19 : 0, file.TopOfPersonalFolders.AssociatedMessageCount);
                Assert.Equal(1, PSTFolder.GetFolder(file, new NodeID(0x8042)).AssociatedMessageCount);
            }
            finally { file.CloseFile(); }
        }
    }

    [Fact]
    public async Task ListEntryWithoutIndexIsReported()
    {
        string profile = Profile(Read);
        File.Delete(Path.Combine(profile, "Mail", "Local Folders", "Find.msf"));
        File.WriteAllText(Path.Combine(profile, "virtualFolders.dat"), $"version=1\nuri={Root}Other\nscope={Root}Inbox\nterms={Read}\n");
        var run = await RunCliAsync("convert", "--profile", profile, "--output", Path.Combine(_dir, "out"));
        Assert.Equal(4, run.exit);
        Assert.Contains("saved-search-not-converted", run.stdout);
        Assert.DoesNotContain("Other", run.stdout);
    }
}
