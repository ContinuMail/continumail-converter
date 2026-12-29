// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Msf;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.OutlookCategories;

/// <summary>The colour of a category is the one that Thunderbird shows for the key that the mail has.</summary>
public sealed class PartCategoriesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private const string Account = "user_pref(\"mail.server.server1.hostname\", \"pop.example.com\");\nuser_pref(\"mail.server.server1.type\", \"pop3\");\nuser_pref(\"mail.server.server1.directory-rel\", \"[ProfD]Mail/pop.example.com\");\n";
    private const string Red = "#d6252e", Blue = "#3267b8";
    private static string Tag(string key, string name, string? colour) => $"user_pref(\"mailnews.tags.{key}.tag\", \"{name}\");\n" + (colour is null ? "" : $"user_pref(\"mailnews.tags.{key}.color\", \"{colour}\");\n");

    private (string Colours, string[] Codes) Convert(string prefs, string keys, bool all = false)
    {
        File.WriteAllText(Path.Combine(_dir, "prefs.js"), Account + prefs);
        string mbox = Path.Combine(_dir, "Inbox");
        File.WriteAllText(mbox, $"From - Tue Dec 23 10:00:00 2025\r\nX-Mozilla-Status: 0001\r\nX-Mozilla-Keys: {keys}\r\nFrom: a@example.com\r\nSubject: s\r\nDate: Tue, 23 Dec 2025 10:00:00 +0000\r\nMessage-ID: <1@example.com>\r\n\r\nHi\r\n");
        ConversionReport report = new ConversionRunner().Run(new() { ProfilePath = _dir, IncludeAllCategories = all, Outputs = { new() { Name = "B", Sources = { new() { Path = mbox, Type = "mbox" } } } } },
            Directory.CreateDirectory(Path.Combine(_dir, Guid.NewGuid().ToString("N"))).FullName);
        string file = report.OutputFiles.Concat(report.Partials.SelectMany(p => Directory.EnumerateFiles(p.DirectoryPath, "*.pst"))).First();
        return (string.Join(",", PstMailReader.CategoryColours(file, null).OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value}")), report.Issues.Select(i => i.Code).ToArray());
    }

    [Theory]
    [InlineData(Blue, "Important=8")]
    [InlineData("#7D7d7F", "")]     // our mark for "no colour", in exactly these letters
    [InlineData("#7d7d7f", "Important=14")]
    [InlineData("#808182", "Important=14")]
    public void OurOwnTag_DoesNotGetTheColourOfTheStandardTag(string colour, string expected)
    {
        var (colours, codes) = Convert(Tag("cmtag_49mportant", "Important", colour), "cmtag_49mportant");
        Assert.Equal(expected, colours);
        Assert.DoesNotContain("category-color-conflict", codes);
    }

    [Fact]
    public void TwoTagsWithOneName_GiveTheColourOfTheOneInUse() =>
        Assert.Equal("Kunde=1", Convert(Tag("cmtag_4bunde", "Kunde", Blue) + Tag("kunde", "Kunde", Red), "kunde").Colours);

    [Theory]
    [InlineData("KUNDE", Red, true)]
    [InlineData("Kunde", Red, true)]
    [InlineData("Kunde", null, true)]
    [InlineData("KUNDE", Blue, false)]
    public void TwoUsedTagsWithOneName_AreReportedWhenTheColoursDiffer(string second, string? colour, bool conflict)
    {
        var (colours, codes) = Convert(Tag("a", "Kunde", Blue) + Tag("b", second, colour), "a b");
        Assert.Equal(conflict, codes.Contains("category-color-conflict"));
        Assert.Equal("Kunde=8", colours);       // Outlook has one colour for both, the one of the first
        Assert.DoesNotContain("unused-categories-omitted", codes);
    }

    [Theory]
    [InlineData(Blue, false)]        // one of the 25 colours of Outlook
    [InlineData("#3267B8", false)]
    [InlineData("#3267b9", true)]
    [InlineData(null, false)]
    public void ColourThatOutlookDoesNotHave_IsReported(string? colour, bool reported) =>
        Assert.Equal(reported, Convert(Tag("a", "Kunde", colour) + Tag("unused", "Other", "#123456"), "a").Codes.Contains("category-color-approximated"));

    // Outlook shows such a name, but takes it for two categories once somebody changes the categories of the mail.
    [Theory]
    [InlineData("Kunde, ny", false)]
    [InlineData("Kunde; ny", false)]
    [InlineData("Kunde\uff1b ny", false)]
    [InlineData("256", false)]
    [InlineData("Wo\\x07rk", true)]     // the list is XML, which has no place for it, and the whole conversion failed
    [InlineData("Wo\u0007rk", true)]
    [InlineData("Wo\\uFFFErk", true)]
    [InlineData("\ud83d\ude00 \\u00e6\\x09", false)]
    [InlineData("255", false)]
    [InlineData("Kunde ny", false)]
    public void NameThatOutlookCannotHold_IsKeptAndReported(string name, bool reported)
    {
        if (int.TryParse(name, out int length)) name = new string('x', length);
        Assert.Equal(reported, Convert(Tag("a", name, Blue) + Tag("unused", "Other, one", Blue), "a").Codes.Contains("category-name-unsupported"));
        if (!name.Contains('\\')) Assert.Equal(reported, Convert("", TagTable.Encode(name)!).Codes.Contains("category-name-unsupported"));      // known from the key alone
    }

    /// <summary>Outlook divides a name at these characters, so it gets others that look the same, and keeps its colour.</summary>
    [Theory]
    [InlineData("Kunde, ny", "Kunde\u201a ny", true)]
    [InlineData("Kunde; ny", "Kunde\u037e ny", true)]
    [InlineData("Kunde\u061b ny\ufe54\uff1b", "Kunde\u037e ny\u037e\u037e", true)]
    [InlineData("Kunde ny", "Kunde ny", false)]
    public void NameThatOutlookWouldDivide_GetsOtherCharacters(string name, string shown, bool reported)
    {
        foreach (bool all in new[] { false, true })
        {
            var (colours, codes) = Convert(Tag("a", name, Blue), "a", all);
            Assert.Contains(shown + "=8", colours.Split(','));
            Assert.DoesNotContain(name + "=8", colours.Split(',').Where(_ => reported));
            Assert.Equal(reported, codes.Contains("category-name-changed"));
        }
    }

    /// <summary>Outlook gets the first 254 letters, with its colour. Half a letter is never left.</summary>
    [Theory]
    [InlineData(255, 0, false)]
    [InlineData(256, 254, true)]
    [InlineData(4000, 254, true)]
    [InlineData(-300, 253, true)]        // a letter of two halves lies over the end
    public void LongName_IsShortenedAndReported(int length, int left, bool shortened)
    {
        string name = length > 0 ? new string('x', length) : new string('x', 253) + "\ud83d\ude00" + new string('y', 45);
        string shown = shortened ? name[..left] + "\u2026" : name;
        var (colours, codes) = Convert(Tag("a", name, Blue), "a");
        Assert.Equal(shown + "=8", colours);
        Assert.Equal(shortened, codes.Contains("category-name-shortened"));
        Assert.DoesNotContain(codes, c => c is "category-name-unsupported" or "category-name-changed" or "readback-mismatch");
    }

    /// <summary>The user could not tell them apart in Outlook.</summary>
    [Theory]
    [InlineData(1, "xxxxxx1", "xxxxxx2", true)]
    [InlineData(1, "xxxxxx1", "\u2026", true)]        // a short name that looks like the shortened one
    [InlineData(0, "axxxxxx1", "bxxxxxx1", false)]
    public void LongNamesThatBeginAlike_AreHeldBack(int alike, string one, string two, bool held)
    {
        string Name(string end) => alike == 1 ? new string('x', 254) + end : end + new string('x', 260);
        Assert.Equal(held, Convert(Tag("a", Name(one), Blue) + Tag("b", Name(two), Blue), "a b").Codes.Contains("category-name-unsupported"));
    }

    [Fact]
    public void LongNameWithAControlCharacter_IsStillHeldBack() => Assert.Contains("category-name-unsupported", Convert(Tag("a", new string('x', 300) + "\\x07", Blue), "a").Codes);

    /// <summary>An appointment, a task and a contact have the exact name in a field. What somebody took away or changed in Outlook stays that way.</summary>
    [Theory]
    [InlineData("Work|a, b", "Work|a\u201a b", "a, b", null, "Work|a, b")]
    [InlineData("Work|a, b", "Work|a\u201a b", "a, b", "Work", "Work")]
    [InlineData("Work|a, b", "Work|a\u201a b", "a, b", "New|a\u201a b|Work", "New|a, b|Work")]
    [InlineData("Work|a, b", "Work|a\u201a b", "a, b", "Work|a", "Work|a")]
    [InlineData("a; b", "a\u037e b", "a; b", null, "a; b")]
    [InlineData("a, b|a\u201a b", "a\u201a b", "a, b|a\u201a b", null, "a, b|a\u201a b")]       // one in Outlook
    [InlineData("a, b|a\u201a b", "a\u201a b", "a, b|a\u201a b", "Work", "Work")]
    [InlineData("a\u201a b", "a\u201a b", "", null, "a\u201a b")]
    [InlineData("a;b|a\uff1bb", "a\u037eb", "a;b|a\uff1bb", null, "a;b|a\uff1bb")]
    [InlineData("Work|{L}1|{L}2", "Work|{S}", "{L}1|{L}2", null, "Work|{L}1|{L}2")]       // long, and only the end differs
    public void ItemsNoteTheExactName(string names, string shown, string noted, string? later, string back)
    {
        static string[] List(string text) => text.Replace("{L}", new string('x', 260)).Replace("{S}", new string('x', 254) + "\u2026").Split('|', StringSplitOptions.RemoveEmptyEntries);
        var (categories, fields) = TagIdentity.Divide(List(names));
        Assert.Equal(List(shown), categories);
        Assert.Equal(List(noted), fields);
        Assert.Equal(List(back), TagIdentity.Exact(List(later ?? shown), fields.ToList()));
    }

    // One such tag costs its colour, and neither the mail nor the colours of the others.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NameThatXmlCannotHold_LeavesTheOtherColours(bool all) =>
        Assert.Contains("Kunde=8", Convert(Tag("a", "Wo\\x07rk", Red) + Tag("b", "Kunde", Blue), "a b", all).Colours);

    // Two tags of Thunderbird can have one name. Outlook has one colour for both, and one of the two is not exact.
    [Theory]
    [InlineData(Red, "#ff0000", true)]
    [InlineData("#ff0000", Red, true)]
    [InlineData(Red, Red, false)]
    public void TwoTagsWithOneNameAndNearColours_AreReported(string first, string second, bool reported)
    {
        var (colours, codes) = Convert(Tag("a", "Kunde", first) + Tag("b", "Kunde", second), "a b");
        Assert.Equal("Kunde=1", colours);
        Assert.Equal(reported, codes.Contains("category-color-conflict"));      // one of the two colours is lost for good
    }

    /// <summary>What Outlook's list must hold is known from the tags, not from what was written.</summary>
    [Theory]
    [InlineData("nothing", false)]
    [InlineData("list lost", true)]
    [InlineData("originals lost", true)]
    [InlineData("original changed", true)]
    [InlineData("originals damaged", true)]
    [InlineData("original added", true)]
    [InlineData("category lost", true)]
    [InlineData("category renamed", true)]
    [InlineData("colour changed", true)]
    [InlineData("category added", true)]
    [InlineData("category twice", true)]
    [InlineData("subject lost", true)]
    [InlineData("folder renamed", true)]
    public void DamagedCategoryList_IsDetected(string change, bool found)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_dir, "readback"));
        File.WriteAllText(Path.Combine(_dir, "prefs.js"), Account + Tag("a", "Kunde", "#112233") + Tag("b", "Work", Blue));
        var report = new ConversionReport();
        var categories = new PartCategories(_dir, report);
        categories.Register(["x"], null);
        var mail = new MailMessage { Subject = "s", TextBody = "t", Categories = { "Kunde", "Work" }, TagKeys = { ("Kunde", "a"), ("Work", "b") }, Source = new() { SourcePath = "x" } };
        var writer = new PstWriter();
        var files = writer.WritePlan(new PstOutputPlan { Name = "A", PartCategories = categories }, [new() { TargetFolderPath = ["Inbox"], Message = mail }], dir.FullName, report);
        if (change != "nothing")
        {
            var file = new PSTFile(files[0], FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            file.BeginSavingChanges();
            PSTFolder calendar = file.TopOfPersonalFolders.FindChildFolder("Calendar");
            MessageObject list = calendar.GetAssociatedMessage(0);
            var originals = (PropertyID)PropertyNameToIDMap.ResolveStringNamedProperty(file, 2, OriginalColours.PropertyName)!.Value;
            Assert.Equal("{\"Kunde\":\"#112233\"}", list.PC.GetStringProperty(originals));
            string xml = System.Text.Encoding.UTF8.GetString(list.PC.GetBytesProperty(PropertyID.PidTagRoamingXmlStream));
            string kunde = System.Text.RegularExpressions.Regex.Match(xml, "<category name=\"Kunde\"[^>]*/>").Value;
            Assert.NotEmpty(kunde);
            void Xml(string changed) { Assert.NotEqual(xml, changed); list.PC.SetBytesProperty(PropertyID.PidTagRoamingXmlStream, System.Text.Encoding.UTF8.GetBytes(changed)); }
            switch (change)
            {
                case "list lost": list.PC.RemoveProperty(PropertyID.PidTagRoamingXmlStream); break;
                case "originals lost": list.PC.RemoveProperty(originals); break;
                case "original changed": list.PC.SetStringProperty(originals, "{\"Kunde\":\"#112234\"}"); break;
                case "originals damaged": list.PC.SetStringProperty(originals, "{\"Kunde\":"); break;
                case "original added": list.PC.SetStringProperty(originals, "{\"Kunde\":\"#112233\",\"Work\":\"#3267b9\"}"); break;
                case "category lost": Xml(xml.Replace(kunde, "")); break;
                case "category renamed": Xml(xml.Replace("\"Kunde\"", "\"KUNDE\"")); break;
                case "colour changed": Xml(xml.Replace(kunde, System.Text.RegularExpressions.Regex.Replace(kunde, " color=\"\\d+\"", " color=\"3\""))); break;
                case "category added": Xml(xml.Replace(kunde, kunde + kunde.Replace("Kunde", "Other"))); break;
                case "category twice": Xml(xml.Replace(kunde, kunde + kunde)); break;
                case "subject lost": list.PC.SetStringProperty(PropertyID.PidTagSubject, "x"); break;
                case "folder renamed": calendar.PC.SetStringProperty(PropertyID.PidTagDisplayName, "Kalender"); break;
            }
            list.SaveChanges();
            calendar.SaveChanges();
            file.EndSavingChanges();
            file.CloseFile();
        }
        PstReadback.Compare(files, writer.Expected, report, default, writer.ExpectedCategories);
        Assert.Equal(found ? ["readback-mismatch"] : [], report.Issues.Select(i => i.Code));
    }

    /// <summary>Outlook writes color="-1" when the user takes the colour away (seen in Outlook 16). The note of a mail may not bring it back.</summary>
    [Theory]
    [InlineData("-1", null)]
    [InlineData("3", "#fffe3d")]
    [InlineData("same", "#112233")]
    public void ColourTakenAwayInOutlook_StaysAway(string now, string? wanted)
    {
        const string name = "Kunde; ny";
        File.WriteAllText(Path.Combine(_dir, "prefs.js"), Account + Tag("a", name, "#112233"));
        var report = new ConversionReport();
        var categories = new PartCategories(_dir, report);
        categories.Register(["x"], null);
        var mail = new MailMessage { Subject = "s", TextBody = "t", Categories = { name }, TagKeys = { (name, "a") }, Source = new() { SourcePath = "x" } };
        string output = Path.Combine(_dir, "out");
        string pst = new PstWriter().WritePlan(new PstOutputPlan { Name = "A", PartCategories = categories }, [new() { TargetFolderPath = ["Inbox"], Message = mail }], Directory.CreateDirectory(Path.Combine(_dir, "none")).FullName, report)[0];
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        file.BeginSavingChanges();
        PSTFolder calendar = file.TopOfPersonalFolders.FindChildFolder("Calendar");
        MessageObject list = calendar.GetAssociatedMessage(0);
        string xml = System.Text.Encoding.UTF8.GetString(list.PC.GetBytesProperty(PropertyID.PidTagRoamingXmlStream));
        Assert.Contains("\"Kunde", xml);
        if (now != "same") list.PC.SetBytesProperty(PropertyID.PidTagRoamingXmlStream, System.Text.Encoding.UTF8.GetBytes(Regex.Replace(xml, " color=\"\\d+\"", $" color=\"{now}\"")));
        list.SaveChanges(); calendar.SaveChanges(); file.EndSavingChanges(); file.CloseFile();

        var export = new Mail2Pst.Core.Reverse.PstExportRunner().Run(pst, output, false);
        string table = Directory.GetFiles(Directory.Exists(output) ? output : export.StagedIn!, ".continumail-tags.json", SearchOption.AllDirectories).Single();
        Assert.Equal(wanted, Assert.Single(Mail2Pst.Core.Reverse.TagTable.Read(table)!.Entries).Hex);
    }

    // The parts of one output have different categories. A list in the wrong part is found.
    [Fact]
    public void CategoryListOfAnotherPart_IsDetected()
    {
        File.WriteAllText(Path.Combine(_dir, "prefs.js"), Account + Tag("a", "Kunde", Red) + Tag("b", "Work", Blue));
        var report = new ConversionReport();
        var categories = new PartCategories(_dir, report);
        categories.Register(["x"], null);
        var writer = new PstWriter();
        PlannedMessage One(string name, string key) => new() { TargetFolderPath = ["Inbox"], Message = new() { Subject = name, Categories = { name }, TagKeys = { (name, key) }, Source = new() { SourcePath = "x" } } };
        var files = writer.WritePlan(new PstOutputPlan { Name = "A", MaxSizeBytes = 1, PartCategories = categories }, [One("Kunde", "a"), One("Work", "b"), new() { TargetFolderPath = ["Inbox"], Message = new() { Subject = "none" } }],
            Directory.CreateDirectory(Path.Combine(_dir, "parts")).FullName, report);
        Assert.Equal(3, files.Count);
        Assert.Null(writer.ExpectedCategories[2]);
        PstReadback.Compare(files, writer.Expected, report, default, writer.ExpectedCategories);
        Assert.Empty(report.Issues);
        PstReadback.Compare(files, writer.Expected, report, default, [writer.ExpectedCategories[0], null, writer.ExpectedCategories[1]]);
        Assert.Equal(2, report.Issues.Where(i => i.Code == "readback-mismatch").Sum(i => i.Count));
    }

    // Each output has its own report before it gets its name, so the ones that are right are still published.
    [Theory]
    [InlineData("Kunde\\x07 ny", "Other", "category-name-unsupported")]
    public void OutputWithAChangedCategory_IsNotPublished(string name, string second, string code)
    {
        File.WriteAllText(Path.Combine(_dir, "prefs.js"), Account + Tag("a", name, Blue) + Tag("b", second, "#3267b9"));
        var config = new ConversionConfig { ProfilePath = _dir };
        foreach (var (output, key) in new[] { ("One", "a b"), ("Two", "b"), ("Three", "a b") })
        {
            string mbox = Path.Combine(_dir, output);
            File.WriteAllText(mbox, $"From - Tue Dec 23 10:00:00 2025\r\nX-Mozilla-Status: 0001\r\nX-Mozilla-Keys: {key}\r\nFrom: a@example.com\r\nSubject: s\r\nDate: Tue, 23 Dec 2025 10:00:00 +0000\r\nMessage-ID: <1@example.com>\r\n\r\nHi\r\n");
            config.Outputs.Add(new() { Name = output, Sources = { new() { Path = mbox, Type = "mbox" } } });
        }
        ConversionReport report = new ConversionRunner().Run(config, Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName);
        Assert.Equal("Two.pst", Path.GetFileName(Assert.Single(report.OutputFiles)));
        Assert.Equal(2, report.Partials.Count);
        Assert.Equal(2, report.Issues.Count(i => i.Code == code));
        Assert.Equal(RunOutcome.Incomplete, report.Outcome);
    }

    /// <summary>Nothing is lost: both names are there, and each mail notes the colour of its own tag.</summary>
    [Fact]
    public void OneColourForTwoTags_IsALimitOfOutlook()
    {
        File.WriteAllText(Path.Combine(_dir, "prefs.js"), Account + Tag("a", "Kunde", Blue) + Tag("b", "Kunde", Red));
        string mbox = Path.Combine(_dir, "One");
        File.WriteAllText(mbox, "From - Tue Dec 23 10:00:00 2025\r\nX-Mozilla-Status: 0001\r\nX-Mozilla-Keys: a b\r\nFrom: a@example.com\r\nSubject: s\r\nDate: Tue, 23 Dec 2025 10:00:00 +0000\r\nMessage-ID: <1@example.com>\r\n\r\nHi\r\n");
        ConversionReport report = new ConversionRunner().Run(new() { ProfilePath = _dir, Outputs = { new() { Name = "One", Sources = { new() { Path = mbox, Type = "mbox" } } } } }, Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName);
        Assert.Equal(RunOutcome.CompleteWithLimitations, report.Outcome);
        Assert.Equal("category-color-conflict", Assert.Single(report.Issues).Code);
        var originals = new Dictionary<string, string>();
        Assert.Equal(8, PstMailReader.CategoryColours(Assert.Single(report.OutputFiles), null, originals)["Kunde"]);
        Assert.Empty(originals);
    }

    [Theory]
    [InlineData(null, Red, 1)]       // a colour rather than none
    [InlineData(Red, null, 1)]
    [InlineData(Blue, Red, 8)]
    public void OneColourForTwoTags_IsTheFirstOne(string? first, string? second, int expected) =>
        Assert.Equal($"Kunde={expected}", Convert(Tag("a", "Kunde", first) + Tag("b", "Kunde", second), "a b").Colours);

    /// <summary>Thunderbird has a tag and a calendar category that are both called Personal, in other colours.</summary>
    [Fact]
    public void PersonalOnAMailAndInTheCalendar_HasTheColourOfTheTag()
    {
        File.WriteAllText(Path.Combine(_dir, "prefs.js"), Account);
        var report = new ConversionReport();
        var part = new PartCategories(_dir, report);
        part.Register(["s"], null);
        part.Add(new() { Source = new() { SourcePath = "s" }, Categories = ["Personal"], TagKeys = [("Personal", "$label3")] });
        part.AddCalendar(["Personal"]);
        var expected = part.FinishPart()!.Value.Expected;
        Assert.Equal(OlCategoryColorMap.TryNearestIndex(MsfTagDefaults.BuiltinColors["$label3"], out int own) ? own : 0, expected.Colours["Personal"]);
        Assert.Equal(("category-color-conflict", IssueOrigin.Destination), (Assert.Single(report.Issues).Code, report.Issues[0].Origin));
    }

    // The nearest colour is all that Outlook can show. The exact one is in the file, so the output counts as finished.
    [Fact]
    public void ApproximatedColour_IsALimitOfOutlook()
    {
        File.WriteAllText(Path.Combine(_dir, "prefs.js"), Account + Tag("a", "Kunde", "#112233"));
        string mbox = Path.Combine(_dir, "One");
        File.WriteAllText(mbox, "From - Tue Dec 23 10:00:00 2025\r\nX-Mozilla-Status: 0001\r\nX-Mozilla-Keys: a\r\nFrom: a@example.com\r\nSubject: s\r\nDate: Tue, 23 Dec 2025 10:00:00 +0000\r\nMessage-ID: <1@example.com>\r\n\r\nHi\r\n");
        ConversionReport report = new ConversionRunner().Run(new() { ProfilePath = _dir, Outputs = { new() { Name = "One", Sources = { new() { Path = mbox, Type = "mbox" } } } } }, Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName);
        Assert.Equal(RunOutcome.CompleteWithLimitations, report.Outcome);
        Assert.Equal("category-color-approximated", Assert.Single(report.Issues).Code);
        var originals = new Dictionary<string, string>();
        PstMailReader.CategoryColours(Assert.Single(report.OutputFiles), null, originals);
        Assert.Equal("#112233", originals["Kunde"]);
    }

    [Fact]
    public void AllCategories_HaveTheColourOfTheOneInUseToo()
    {
        string colours = Convert(Tag("cmtag_4bunde", "Kunde", Blue) + Tag("kunde", "Kunde", Red) + Tag("other", "Other", Blue), "kunde", all: true).Colours;
        Assert.Contains("Kunde=1", colours);
        Assert.Contains("Other=8", colours);
        Assert.Contains("Later=", colours);
    }

    private (string Colours, string[] Codes) Part(string prefs, (string Name, string Key)[] mail, string[] calendar)
    {
        File.WriteAllText(Path.Combine(_dir, "prefs.js"), Account + prefs);
        var report = new ConversionReport();
        var part = new PartCategories(_dir, report);
        part.Register(["s"], null);
        part.Add(new() { Source = new() { SourcePath = "s" }, Categories = mail.Select(m => m.Name).ToList(), TagKeys = mail.ToList() });
        part.AddCalendar(calendar);
        string xml = part.FinishPart()?.Xml is { } bytes ? Encoding.UTF8.GetString(bytes) : "";
        return (string.Join(",", Regex.Matches(xml, "name=\"([^\"]*)\" color=\"([^\"]*)\"").Select(m => m.Groups[1].Value)), report.Issues.Select(i => i.Code).ToArray());
    }

    [Theory]
    [InlineData("Foo")]
    [InlineData("foo")]
    [InlineData("personal")]
    public void CalendarCategory_KeepsItsColour(string name)
    {
        var (names, codes) = Part(Tag("foo", "Foo", Red) + Tag("other", "Other", Red), [], [name]);
        Assert.Equal(name, names);
        Assert.DoesNotContain("category-color-conflict", codes);
    }

    [Fact]
    public void MailTagWithoutAColour_TakesThatOfTheCalendar()
    {
        var (names, codes) = Part(Tag("foo", "Foo", null), [("Foo", "foo")], ["Foo"]);
        Assert.Equal("Foo", names);
        Assert.DoesNotContain("category-color-conflict", codes);
    }

    // Outlook has one colour for both. The mail notes its own, so that an export gets it back.
    [Theory]
    [InlineData(Red, true)]
    [InlineData(Blue, false)]
    public void MailNotesItsColour_WhenTheCalendarHasAnother(string colour, bool noted)
    {
        File.WriteAllText(Path.Combine(_dir, "prefs.js"), Account + Tag("foo", "Foo", colour) + "user_pref(\"calendar.category.color.foo\", \"" + Blue + "\");\n");
        var report = new ConversionReport();
        report.RecordCalendarCategories(["foo"]);
        var part = new PartCategories(_dir, report);
        part.Register(["s"], null);
        var mail = new MailMessage { Source = new() { SourcePath = "s" }, Categories = ["Foo"], TagKeys = [("Foo", "foo")] };
        part.Identify(mail);
        Assert.Equal(noted ? [new TagIdentity("Foo", null, Red)] : [], mail.Tags);
    }

    // Thunderbird shows no colour for the category of a contact, so there is none to convert and none that differs.
    [Fact]
    public void ContactCategory_HasNoColourOfItsOwn()
    {
        string book = Path.Combine(_dir, "abook.sqlite"), mbox = Path.Combine(_dir, "Inbox");
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={book};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TABLE properties(card TEXT,name TEXT,value TEXT); INSERT INTO properties VALUES('c','_vCard','BEGIN:VCARD\r\nVERSION:4.0\r\nFN:A\r\nCATEGORIES:Foo,Only here\r\nEND:VCARD')";
            command.ExecuteNonQuery();
        }
        File.WriteAllText(Path.Combine(_dir, "prefs.js"), Account + Tag("foo", "Foo", Red));
        File.WriteAllText(mbox, "From - Tue Dec 23 10:00:00 2025\r\nX-Mozilla-Status: 0001\r\nX-Mozilla-Keys: foo\r\nFrom: a@example.com\r\nSubject: s\r\nDate: Tue, 23 Dec 2025 10:00:00 +0000\r\nMessage-ID: <1@example.com>\r\n\r\nHi\r\n");
        ConversionReport report = new ConversionRunner().Run(new() { ProfilePath = _dir, Outputs = { new() { Name = "B", Sources = { new() { Path = mbox, Type = "mbox" } }, Contacts = { new() { Path = book, Format = "thunderbird-sqlite" } } } } },
            Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName);
        Assert.DoesNotContain(report.Issues, i => i.Code == "category-color-conflict");
        Assert.Equal("Foo", Assert.Single(PstMailReader.CategoryColours(Assert.Single(report.OutputFiles), null)).Key);
    }

    [Fact]
    public void MailAndCalendarWithOtherColours_AreReported()
    {
        // The calendar has a colour of its own for the name, which the settings can change.
        string own = "user_pref(\"calendar.category.color.foo\", \"" + Blue + "\");\n";
        Assert.Contains("category-color-conflict", Part(Tag("foo", "Foo", Red) + own, [("Foo", "foo")], ["foo"]).Codes);
        Assert.DoesNotContain("category-color-conflict", Part(Tag("foo", "Foo", Blue) + own, [("Foo", "foo")], ["foo"]).Codes);
    }
}
