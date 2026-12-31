// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>Category names from a PST to mail files and back.</summary>
public sealed class TagNameRoundTripTests : IDisposable
{
    private static readonly string[] Names = ["Kundemøde", "Important", "Work", "work", "A/B", "A-B", "東京"];
    private readonly string _dir = Directory.CreateTempSubdirectory("m2p-tagtrip-").FullName;
    private string Out => Path.Combine(_dir, "out");
    private string Table => Path.Combine(ThunderbirdProfileWriter.MailRoot(Out), TagTable.FileName);
    public void Dispose() => Directory.Delete(_dir, true);

    private static void Edit(string pst, Action<PSTFile> change)
    {
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            file.BeginSavingChanges();
            change(file);
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
    }

    // The colours are looked up after all mail is written. Damage there may not cost the mail.
    [Fact]
    public void DamagedFolderList_DoesNotStopTheExport()
    {
        ExportReport report = Export(["Work"], change: pst =>
        {
            Edit(pst, f => f.TopOfPersonalFolders.FindChildFolder("Inbox").CreateChildFolder("Sub", FolderItemTypeName.Note).SaveChanges());
            var file = new PSTFile(pst, FileAccess.Read);
            long at;
            try
            {
                PSTNode table = file.GetNode(file.TopOfPersonalFolders.FindChildFolder("Inbox").GetHierarchyTableNodeID());
                at = (long)file.FindBlockEntryByBlockID(table.DataTree.RootBlock.BlockID.LookupValue).BREF.ib;
            }
            finally { file.CloseFile(); }
            byte[] bytes = File.ReadAllBytes(pst);
            bytes[at + 20] ^= 0x55;
            File.WriteAllBytes(pst, bytes);
        });
        Assert.Equal(1, report.MessagesExported);
        Assert.Contains(report.Issues, i => i.Code.StartsWith("subfolders-unreadable", StringComparison.Ordinal));
    }

    private ExportReport Export(string[] categories, (string, int)[]? colours = null, string[]? folder = null, Action<string>? change = null)
    {
        var plan = new PstOutputPlan { Name = "Source", MaxSizeBytes = 100L << 20, IncludeEmptyFolders = false };
        PlannedMessage[] mail = [new() { Message = new MailMessage { Subject = "Tags", Categories = [.. categories] }, TargetFolderPath = folder ?? ["Inbox"] }];
        string pst = Assert.Single(new PstWriter().WritePlan(plan, mail, _dir, new ConversionReport()));
        if (colours is not null) Edit(pst, file =>
        {
            PSTFolder calendar = file.TopOfPersonalFolders.CreateChildFolder("Calendar", FolderItemTypeName.Appointment);
            CategoryListFaiWriter.Stamp(file, calendar, Encoding.UTF8.GetBytes(CategoryListXml.Append("", colours)));
            calendar.SaveChanges();
        });
        change?.Invoke(pst);
        ExportReport report = new PstExportRunner().Run(pst, Out, false);
        if (!Directory.Exists(Out)) Directory.Move(Path.Combine(report.StagedIn!, "out"), Out);      // withheld, because a category has no colour
        return report;
    }

    private (ConversionReport Report, List<string> Categories, IReadOnlyDictionary<string, int> Colours) Import(string mbox, string? profile = null)
    {
        string target = Directory.CreateDirectory(Path.Combine(_dir, "back-" + Guid.NewGuid().ToString("N"))).FullName;
        ConversionReport report = new ConversionRunner().Run(new ConversionConfig
        {
            ProfilePath = profile,
            Outputs = { new OutputGroupConfig { Name = "Back", Sources = { new SourceConfig { Path = mbox, Type = "mbox" } } } },
        }, target);
        string pst = Assert.Single(report.WrittenFiles());
        return (report, Assert.Single(PstReader.Read([pst]).SelectMany(f => f.Messages)).Categories.ToList(), PstMailReader.CategoryColours(pst, null));
    }

    private static void ChangeKeys(string mbox, Func<string, string> change)
    {
        string[] lines = File.ReadAllLines(mbox);
        int at = Array.FindIndex(lines, l => l.StartsWith("X-Mozilla-Keys:", StringComparison.Ordinal));
        lines[at] = "X-Mozilla-Keys: " + change(lines[at]["X-Mozilla-Keys:".Length..].Trim()).PadRight(80);
        File.WriteAllText(mbox, string.Join("\r\n", lines) + "\r\n");
    }

    // Outlook has 25 colours. The one of the tag is kept beside the category, and counts until Outlook gives it another.
    [Theory]
    [InlineData(null, "#112233")]
    [InlineData(5, "#4ab63f")]
    public void ColourOfATag_ComesBackUnlessItWasChangedInOutlook(int? changed, string expected)
    {
        string profile = Directory.CreateDirectory(Path.Combine(_dir, "profile")).FullName, mbox = Path.Combine(profile, "Inbox");
        File.WriteAllText(Path.Combine(profile, "prefs.js"), "user_pref(\"mailnews.tags.kunde.tag\", \"Kundemøde\");\nuser_pref(\"mailnews.tags.kunde.color\", \"#112233\");\n");
        File.WriteAllText(mbox, "From - Tue Dec 23 10:00:00 2025\r\nX-Mozilla-Status: 0001\r\nX-Mozilla-Keys: kunde\r\nFrom: a@example.com\r\nSubject: s\r\nDate: Tue, 23 Dec 2025 10:00:00 +0000\r\n\r\nHi\r\n");
        string target = Directory.CreateDirectory(Path.Combine(_dir, "there")).FullName;
        ConversionReport report = new ConversionRunner().Run(new() { ProfilePath = profile, Outputs = { new() { Name = "B", Sources = { new() { Path = mbox, Type = "mbox" } } } } }, target);
        string pst = Assert.Single(report.WrittenFiles());
        if (changed is { } colour) Edit(pst, file =>
        {
            PSTFolder calendar = file.TopOfPersonalFolders.FindChildFolder("Calendar");
            CategoryListFaiWriter.Stamp(file, calendar, Encoding.UTF8.GetBytes(CategoryListXml.Append("", [("Kundemøde", colour)])));
        });

        ExportReport exported = new PstExportRunner().Run(pst, Out, false);
        Assert.DoesNotContain(exported.Issues, i => i.Origin != IssueOrigin.Notice);
        TagEntry tag = Assert.Single(TagTable.Read(Table)!.Entries);
        Assert.Equal(expected, tag.Hex);
        Assert.Contains($"color\", \"{expected}\"", File.ReadAllText(Path.Combine(Out, "prefs.js")));
    }

    private static string Pref(string key, string name, string colour) => $"user_pref(\"mailnews.tags.{key}.tag\", \"{name}\");\nuser_pref(\"mailnews.tags.{key}.color\", \"{colour}\");\n";

    /// <summary>One mail for each list of keys, to a PST.</summary>
    private (string Pst, string[] Codes) ToPst(string prefs, params string[] keys)
    {
        string profile = Directory.CreateDirectory(Path.Combine(_dir, Guid.NewGuid().ToString("N"))).FullName, mbox = Path.Combine(profile, "Inbox");
        File.WriteAllText(Path.Combine(profile, "prefs.js"), prefs);
        File.WriteAllText(mbox, string.Concat(keys.Select((k, i) => $"From - Tue Dec 23 10:00:00 2025\r\nX-Mozilla-Status: 0001\r\nX-Mozilla-Keys: {k}\r\nFrom: a@example.com\r\nSubject: s{i}\r\nMessage-ID: <{i}@example.com>\r\nDate: Tue, 23 Dec 2025 10:00:00 +0000\r\n\r\nHi\r\n\r\n")));
        ConversionReport report = new ConversionRunner().Run(new() { ProfilePath = profile, Outputs = { new() { Name = "B", Sources = { new() { Path = mbox, Type = "mbox" } } } } }, Directory.CreateDirectory(Path.Combine(_dir, Guid.NewGuid().ToString("N"))).FullName);
        return (Assert.Single(report.WrittenFiles()), report.Issues.Where(i => i.Origin != IssueOrigin.Notice).Select(i => i.Code).ToArray());
    }

    /// <summary>The colours that Thunderbird shows on each mail, in the order of the mail, and the settings and keys themselves.</summary>
    private (string[] Shown, string Prefs, string[] Keys, string[] Codes) ToThunderbird(string pst)
    {
        string to = Path.Combine(_dir, Guid.NewGuid().ToString("N"));
        ExportReport report = new PstExportRunner().Run(pst, to, false);
        Assert.DoesNotContain(report.Issues, i => i.Code.StartsWith("readback", StringComparison.Ordinal) || i.Code.StartsWith("mbox-", StringComparison.Ordinal));
        if (!Directory.Exists(to)) to = Path.Combine(report.StagedIn!, Path.GetFileName(to));
        string prefs = File.ReadAllText(Path.Combine(to, "prefs.js"));
        string Of(string key, string what) => System.Text.RegularExpressions.Regex.Match(prefs, $"mailnews\\.tags\\.{key}\\.{what}\", \"([^\"]*)\"").Groups[1].Value;
        var keys = File.ReadAllLines(Path.Combine(ThunderbirdProfileWriter.MailRoot(to), "Inbox")).Where(l => l.StartsWith("X-Mozilla-Keys:", StringComparison.Ordinal)).Select(l => l[15..].Trim()).ToArray();
        return (keys.Select(k => string.Join(" ", k.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(x => Of(x, "tag") + Of(x, "color")))).ToArray(), prefs, keys, report.Issues.Select(i => i.Code).ToArray());
    }

    /// <summary>Thunderbird tells tags apart by their key. Outlook has only the name, so the mail notes which tag it had.</summary>
    [Theory]
    [InlineData("Kunde", "#3267b8", "Kunde", "#d6252e", true)]
    [InlineData("Kunde", "#112233", "Kunde", "#112234", true)]     // one colour in Outlook
    [InlineData("Kunde", "#112233", "Kunde", "#112233", false)]
    [InlineData("Kunde", "#112233", "kunde", "#d6252f", true)]     // Outlook does not tell capitals apart
    public void TwoTagsWithOneName_StayTwo(string first, string colour, string second, string other, bool reported)
    {
        var (pst, codes) = ToPst(Pref("a", first, colour) + Pref("b", second, other) + Pref("c", "Home", "#4ab63f"), "a", "b c", "c b a", "c");
        Assert.Equal(reported, codes.Contains("category-color-conflict"));
        string a = first + colour, b = second + other, c = "Home#4ab63f";
        var (shown, prefs, keys, _) = ToThunderbird(pst);
        Assert.Equal([a, $"{b} {c}", $"{c} {b} {a}", c], shown);
        Assert.Equal(3, keys.SelectMany(k => k.Split(' ')).Distinct().Count());

        // The way back and out again, with the same keys.
        var again = ToThunderbird(ToPst(prefs, keys).Pst);
        Assert.Equal(shown, again.Shown);
        Assert.Equal(keys, again.Keys);
    }

    /// <summary>Outlook shows both in the colour of the first. A mail that gets the category in Outlook has that colour, and a tag without a colour stays without.</summary>
    [Theory]
    [InlineData("Kunde", "#3267b8", "Kunde", null)]
    [InlineData("Kunde", "#3267b8", "KUNDE", null)]
    [InlineData("Kunde", "#3267b8", "KUNDE", "#d6252e")]
    public void TheSharedColour_IsNotTakenForAChoiceOfTheUser(string first, string colour, string second, string? other)
    {
        string pst = ToPst(Pref("a", first, colour) + (other is null ? $"user_pref(\"mailnews.tags.b.tag\", \"{second}\");\n" : Pref("b", second, other)) + Pref("c", "Home", "#4ab63f"), "a", "b", "c").Pst;
        Assert.Equal(8, PstMailReader.CategoryColours(pst, null)["Kunde"]);
        Edit(pst, file =>
        {
            Note mail = ((MailFolder)file.TopOfPersonalFolders.GetChildFolders().Single(f => f.DisplayName == "Inbox")).GetNote(2);
            mail.PC.SetMultiStringProperty((PropertyID)PropertyNameToIDMap.ResolveStringNamedProperty(file, 2, "Keywords")!.Value, ["Kunde"]);
            mail.SaveChanges();
        });
        string[] shown = ToThunderbird(pst).Shown;
        Assert.Equal([first + colour, second + (other ?? TagTable.NoColour)], shown[..2]);
        Assert.Equal("Kunde#3267b8", shown[2]);
    }

    [Fact]
    public void TagsWithOneName_FollowWhatWasChangedInOutlook()
    {
        string pst = ToPst(Pref("a", "Kunde", "#112233") + Pref("b", "Kunde", "#d6252f"), "a", "b", "a b").Pst;
        Edit(pst, file =>
        {
            var folder = (MailFolder)file.TopOfPersonalFolders.GetChildFolders().Single(f => f.DisplayName == "Inbox");
            var id = (PropertyID)PropertyNameToIDMap.ResolveStringNamedProperty(file, 2, "Keywords")!.Value;
            Note renamed = folder.GetNote(2);
            renamed.PC.SetMultiStringProperty(id, ["Other"]);
            renamed.SaveChanges();
            // Outlook changes its list and leaves our note beside it.
            MessageObject list = file.TopOfPersonalFolders.FindChildFolder("Calendar").GetAssociatedMessage(0);
            list.PC.SetBytesProperty(PropertyID.PidTagRoamingXmlStream, Encoding.UTF8.GetBytes(CategoryListXml.Append("", [("Kunde", 1), ("Other", 5)])));
            list.SaveChanges();
        });
        // Red (1) is what Outlook would show for the second tag. The first was another colour, so somebody chose red for it.
        Assert.Equal(["Kunde#d6252e", "Kunde#d6252f", "Other#4ab63f"], ToThunderbird(pst).Shown);
    }

    /// <summary>Outlook has the start of the name. The whole name and the colour come back.</summary>
    [Fact]
    public void LongName_ComesBackWhole()
    {
        string name = new string('n', 300) + " end";
        var (pst, codes) = ToPst(Pref("a", name, "#112233") + Pref("b", name[..^1] + "x", "#112233"), "a");
        Assert.Contains("category-name-shortened", codes);
        Assert.Equal([name[..254] + "\u2026"], Assert.Single(PstReader.Read([pst]).SelectMany(f => f.Messages)).Categories);
        Assert.Equal(name, TagTable.NameOf(Assert.Single(ToThunderbird(pst).Keys)));
    }

    /// <summary>Outlook would make two categories of such a name, and shows it without a colour. With another character that looks the same it does neither.</summary>
    [Theory]
    [InlineData("a", "Kunde\u201a ny", "Kunde\u201a ny", "Kunde, ny")]
    [InlineData("a", "Kunde\u201a ny", "Extra|Kunde\u201a ny|Home", "Extra|Kunde, ny|Home")]
    [InlineData("a", "Kunde\u201a ny", "Home", "Home")]                  // somebody took it away
    [InlineData("a b", "Kunde\u201a ny|Kunde", "Kunde\u201a ny|Kunde", "Kunde, ny|Kunde")]
    [InlineData("c", "Alfa\u037e beta", "Alfa\u037e beta", "Alfa; beta")]
    [InlineData("a d", "Kunde\u201a ny", "Kunde\u201a ny", "Kunde, ny|Kunde\u201a ny")]      // two tags that are one in Outlook
    [InlineData("d", "Kunde\u201a ny", "Kunde\u201a ny", "Kunde\u201a ny")]
    public void NameThatOutlookWouldSplit_GetsAnotherCharacter(string keys, string stored, string now, string expected)
    {
        var (pst, codes) = ToPst(Pref("a", "Kunde, ny", "#112233") + Pref("b", "Kunde", "#cc0000") + Pref("c", "Alfa; beta", "#d6252e") + Pref("d", "Kunde\u201a ny", "#112233"), keys);
        Assert.Equal(keys is not ("b" or "d"), codes.Contains("category-name-changed"));
        Assert.DoesNotContain("category-name-unsupported", codes);
        Assert.Subset(PstMailReader.CategoryColours(pst, null).Where(c => c.Value > 0).Select(c => c.Key).ToHashSet(), stored.Split('|').ToHashSet());
        Assert.Equal(stored.Split('|'), Assert.Single(PstReader.Read([pst]).SelectMany(f => f.Messages)).Categories);
        Edit(pst, file =>
        {
            Note mail = ((MailFolder)file.TopOfPersonalFolders.GetChildFolders().Single(f => f.DisplayName == "Inbox")).GetNote(0);
            mail.PC.SetMultiStringProperty((PropertyID)PropertyNameToIDMap.ResolveStringNamedProperty(file, 2, "Keywords")!.Value, [.. now.Split('|')]);
            mail.SaveChanges();
        });
        Assert.Equal(expected, string.Join('|', Assert.Single(ToThunderbird(pst).Keys).Split(' ').Select(TagTable.NameOf)));
    }

    [Theory]
    [InlineData("Kunde, ny")]
    [InlineData("Wo\u0007rk")]
    [InlineData("Kunde; ny")]
    [InlineData("300")]
    public void ColourOfANameThatOutlookCannotHold_ComesBack(string name)
    {
        if (name == "300") name = new('x', 300);
        Assert.Equal([name.Replace("\a", "\\u0007") + "#112233"], ToThunderbird(ToPst(Pref("a", name, "#112233"), "a").Pst).Shown);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("nonsense")]
    [InlineData("[[\"Work\",\"../../x\",\"#112233\"]]")]
    [InlineData("[[\"Work\",null,\"red\"]]")]
    [InlineData("[[\"Gone\",\"12345678\",\"#112233\"]]")]
    public void DamagedNoteAboutTags_IsNotUsed(string note)
    {
        string pst = ToPst(Pref("a", "Work", "#112233") + Pref("b", "Work", "#cc0000"), "a").Pst;
        Edit(pst, file =>
        {
            Note mail = ((MailFolder)file.TopOfPersonalFolders.GetChildFolders().Single(f => f.DisplayName == "Inbox")).GetNote(0);
            mail.PC.SetStringProperty((PropertyID)PropertyNameToIDMap.ResolveStringNamedProperty(file, 2, TagIdentity.PropertyName)!.Value, note);
            mail.SaveChanges();
        });
        Assert.Equal(["cmtag_57ork"], ToThunderbird(pst).Keys);
    }

    [Fact]
    public void RoundTrip_KeepsNamesAndColours()
    {
        ExportReport exported = Export(Names, [("Kundemøde", 8), ("Work", 5), ("Not used", 3)]);
        var issue = Assert.Single(exported.Issues);
        Assert.Equal(("tag-without-colour", IssueOrigin.Destination), (issue.Code, issue.Origin));
        Assert.StartsWith("4 ", Assert.Single(exported.Warnings));        // "work" has the colour of "Work": Outlook ignores case
        Assert.DoesNotContain("Kundem", issue.Message);
        Assert.DoesNotContain(Table, exported.MboxFiles);

        var back = Import(Path.Combine(ThunderbirdProfileWriter.MailRoot(Out), "Inbox"));
        Assert.Equal(Names, back.Categories);
        Assert.Equal((8, 5), (back.Colours["Kundemøde"], back.Colours["Work"]));
        Assert.DoesNotContain("Not used", back.Colours.Keys);
        Assert.DoesNotContain(back.Report.Issues, i => i.Code.StartsWith("tag-", StringComparison.Ordinal));
    }

    [Fact]
    public void Prefs_HoldEveryTagWithNameAndColour()
    {
        Assert.Empty(Export(["Ærø; \"x\" 📁", "Important"], [("Ærø; \"x\" 📁", 8), ("Important", 1)]).Issues);
        string prefs = File.ReadAllText(Path.Combine(Out, "prefs.js"));
        string key = new TagTable().KeyFor("Ærø; \"x\" 📁")!;
        Assert.Contains($"user_pref(\"mailnews.tags.{key}.tag\", \"Ærø; \\\"x\\\" 📁\");", prefs);
        Assert.Contains($"user_pref(\"mailnews.tags.{key}.color\", \"#3267b8\");", prefs);
        Assert.DoesNotContain("$label", prefs);
        var back = Import(Path.Combine(ThunderbirdProfileWriter.MailRoot(Out), "Inbox"), Out);
        Assert.Equal(["Ærø\u037e \"x\" 📁", "Important"], back.Categories);      // Outlook would divide the name at a semicolon
        Assert.Equal(8, back.Colours["Ærø\u037e \"x\" 📁"]);
        Assert.Equal(1, back.Colours["Important"]);
    }

    /// <summary>Thunderbird does not import a tag without a colour, so it gets a grey one. That one is never a colour of the user.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]      // the mail was copied without the table
    public void CategoryWithoutColour_IsShownAndComesBackWithout(bool table)
    {
        Export(["Plain", "Important"]);
        Assert.Contains(".color\", \"#7D7d7F\");", File.ReadAllText(Path.Combine(Out, "prefs.js")));
        if (!table) File.Delete(Table);
        var back = Import(Path.Combine(ThunderbirdProfileWriter.MailRoot(Out), "Inbox"), Out);
        Assert.Equal(["Plain", "Important"], back.Categories);
        Assert.DoesNotContain("Plain", back.Colours.Keys);
        Assert.DoesNotContain("Important", back.Colours.Keys);      // Thunderbird's own tag of this name is red
    }

    /// <summary>Thunderbird writes a colour that the user chose in small letters, also when it is the same grey as ours.</summary>
    [Theory]
    [InlineData("#3267b8", 8)]
    [InlineData("#7d7d7f", 14)]
    [InlineData("#808182", 14)]
    public void ColourGivenInThunderbird_ComesBack(string colour, int expected)
    {
        Export(["Plain"]);
        string prefs = Path.Combine(Out, "prefs.js");
        File.WriteAllText(prefs, File.ReadAllText(prefs).Replace("#7D7d7F", colour));
        Assert.Equal(expected, Import(Path.Combine(ThunderbirdProfileWriter.MailRoot(Out), "Inbox"), Out).Colours["Plain"]);
    }

    [Fact]
    public void StandardTagRenamedByTheUser_DoesNotRenameOurs()
    {
        Export(["Important"], [("Important", 1)]);
        string prefs = Path.Combine(Out, "prefs.js");
        File.AppendAllText(prefs, "user_pref(\"mailnews.tags.$label1.tag\", \"My own name\");\n");
        Assert.Equal(["Important"], Import(Path.Combine(ThunderbirdProfileWriter.MailRoot(Out), "Inbox"), Out).Categories);
    }

    [Fact]
    public void MailWithoutCategories_MakesNoTable()
    {
        Assert.Empty(Export([]).Issues);
        Assert.False(File.Exists(Table));
    }

    [Fact]
    public void MovedMail_KeepsItsNames()
    {
        Export(Names);
        string moved = Path.Combine(_dir, "Elsewhere");
        File.Move(Path.Combine(ThunderbirdProfileWriter.MailRoot(Out), "Inbox"), moved);
        Assert.Equal(Names, Import(moved).Categories);
    }

    [Fact]
    public void MailInASubfolder_FindsTheTable()
    {
        Export(["Kundemøde"], [("Kundemøde", 8)], ["Inbox", "Clients", "North"]);
        Assert.Equal(8, Import(Path.Combine(ThunderbirdProfileWriter.MailRoot(Out), "Inbox.sbd", "Clients.sbd", "North")).Colours["Kundemøde"]);
    }

    [Fact]
    public void TagChangedAfterTheExport_Wins()
    {
        Export(["Kundemøde", "A/B", "Home"]);
        string mbox = Path.Combine(ThunderbirdProfileWriter.MailRoot(Out), "Inbox");
        ChangeKeys(mbox, keys => string.Join(' ', keys.Split(' ')[1..]) + " $label5 new_tag");
        Assert.Equal(["A/B", "Home", "Later", "new_tag"], Import(mbox).Categories);
    }

    [Fact]
    public void NameAndColourInTheProfile_Win()
    {
        Export(["Kundemøde", "Home"], [("Kundemøde", 8), ("Home", 5)]);
        string profile = Directory.CreateDirectory(Path.Combine(_dir, "profile")).FullName;
        string key = new TagTable().KeyFor("Kundemøde")!;
        File.WriteAllText(Path.Combine(profile, "prefs.js"),
            $"user_pref(\"mailnews.tags.{key}.tag\", \"Kunder\");\nuser_pref(\"mailnews.tags.{key}.color\", \"#D6252E\");\n");
        var back = Import(Path.Combine(ThunderbirdProfileWriter.MailRoot(Out), "Inbox"), profile);
        Assert.Equal(["Kunder", "Home"], back.Categories);
        Assert.Equal((1, 5), (back.Colours["Kunder"], back.Colours["Home"]));
        Assert.DoesNotContain("Kundemøde", back.Colours.Keys);
    }

    [Theory]
    [InlineData("""{"schemaVersion":2,"tags":[]}""")]
    [InlineData("{")]
    public void ForeignOrDamagedTable_ChangesNothing(string content)
    {
        Export(Names, [("Kundemøde", 8)]);
        File.WriteAllText(Table, content);
        // The names are complete, so only the colours are missing. The conversion says so.
        string target = Directory.CreateDirectory(Path.Combine(_dir, "damaged")).FullName;
        var report = new ConversionRunner().Run(new ConversionConfig
        {
            Outputs = { new OutputGroupConfig { Name = "Back", Sources = { new SourceConfig { Path = Path.Combine(ThunderbirdProfileWriter.MailRoot(Out), "Inbox"), Type = "mbox" } } } },
        }, target);
        var issue = Assert.Single(report.Issues, i => i.Code == "tag-table-invalid");
        Assert.Equal(IssueOrigin.Converter, issue.Origin);
        Assert.Equal(Names, Assert.Single(PstReader.Read(report.WrittenFiles()).SelectMany(f => f.Messages)).Categories);
    }

    [Fact]
    public void EmptyName_IsReported() =>
        Assert.Contains(Export(["", "Work"]).Issues, i => i.Code == "category-omitted" && i.Origin == IssueOrigin.Converter);

    [Fact]
    public void EightBitNames_AreRead()
    {
        var plan = new PstOutputPlan { Name = "Source", MaxSizeBytes = 100L << 20, IncludeEmptyFolders = false };
        PlannedMessage[] mail = [new() { Message = new MailMessage { Subject = "Tags", Categories = ["Work"] }, TargetFolderPath = ["Inbox"] }];
        string pst = Assert.Single(new PstWriter().WritePlan(plan, mail, _dir, new ConversionReport()));
        Edit(pst, file =>
        {
            var folder = (MailFolder)file.TopOfPersonalFolders.GetChildFolders().Single(f => f.DisplayName == "Inbox");
            Note note = folder.GetNote(0);
            var id = (PropertyID)PropertyNameToIDMap.ResolveStringNamedProperty(file, 2, "Keywords")!.Value;
            byte[] first = Encoding.Latin1.GetBytes("Kundemøde"), second = "Work"u8.ToArray();
            var value = new MemoryStream();
            foreach (int n in new[] { 2, 12, 12 + first.Length }) value.Write(BitConverter.GetBytes(n));
            value.Write(first);
            value.Write(second);
            note.PC.RemoveProperty(id);
            note.PC.SetExternalProperty(id, (PropertyTypeName)0x101E, value.ToArray());
            note.PC.SetInt32Property((PropertyID)0x3FFD, 1252);
            note.SaveChanges();
        });
        ExportReport report = new PstExportRunner().Run(pst, Out, false);
        Assert.Equal("tag-without-colour", Assert.Single(report.Issues).Code);
        Assert.Equal(["Kundemøde", "Work"], Import(Path.Combine(ThunderbirdProfileWriter.MailRoot(Out), "Inbox")).Categories);
    }
}
