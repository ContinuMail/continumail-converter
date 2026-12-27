// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Mail2Pst.Core.Reverse;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

public class MboxTreePlannerTests
{
    /// <summary>Two names that Windows takes for the same must not share a file. Accents may be a letter of their own.</summary>
    [Fact]
    public void NamesThatDifferInCaseOnly_AreTwoFiles()
    {
        var pairs = new List<(string, string)> { ("I\u0307zmir", "i\u0307zmir"), ("H\u0331", "h\u0331"), ("J\u030C", "j\u030C"), ("Caf\u00E9", "CAFE\u0301") };
        for (int c = 0x80; c < 0xD800; c++)
            if (char.ToUpperInvariant((char)c) is var upper && upper != c)
                foreach (var form in new[] { System.Text.NormalizationForm.FormC, System.Text.NormalizationForm.FormD })
                    pairs.Add(("x" + (char)c, ("x" + upper).Normalize(form)));
        Assert.All(pairs, pair => Assert.NotEqual(
            MboxTreePlanner.Plan([new(1, null, pair.Item1), new(2, null, pair.Item2)], "r")[1].MboxFilePath,
            MboxTreePlanner.Plan([new(1, null, pair.Item1), new(2, null, pair.Item2)], "r")[2].MboxFilePath, StringComparer.OrdinalIgnoreCase));
        Assert.EndsWith(" (2)", MboxTreePlanner.Plan([new(1, null, "H\u0331"), new(2, null, "h\u0331")], "r")[2].MboxFilePath);
    }

    private static IReadOnlyList<string> P(params string[] segments) => segments;

    [Fact]
    public void ReleaseGate_ReservesIndexNamesEvenWithoutSibling()
    {
        var plan = MboxTreePlanner.Plan(PathTree.Of(new[] { P("Inbox"), P("Inbox.MsF"), P("Archive.msf") }), "r");
        foreach (string name in new[] { "Inbox.MsF", "Archive.msf" })
        {
            Assert.False(plan.At(name).MboxFilePath.EndsWith(".msf", System.StringComparison.OrdinalIgnoreCase));
            Assert.True(plan.At(name).Renamed);
        }
        Assert.False(plan.At("Inbox").Renamed);
    }

    [Fact]
    public void Plan_NestedTree_BuildsSbdLayout()
    {
        string root = Path.Combine("out", "root");
        var plan = MboxTreePlanner.Plan(PathTree.Of(new[] { P("A"), P("A", "B"), P("A", "B", "C") }), root);

        var a = plan.At("A");
        Assert.Equal(Path.Combine(root, "A"), a.MboxFilePath);
        Assert.Equal(Path.Combine(root, "A.sbd"), a.SbdDirPath);
        Assert.True(a.IsStructuralParent);

        var b = plan.At("A", "B");
        Assert.Equal(Path.Combine(root, "A.sbd", "B"), b.MboxFilePath);
        Assert.Equal(Path.Combine(root, "A.sbd", "B.sbd"), b.SbdDirPath);
        Assert.True(b.IsStructuralParent);

        var c = plan.At("A", "B", "C");
        Assert.Equal(Path.Combine(root, "A.sbd", "B.sbd", "C"), c.MboxFilePath);
        Assert.Null(c.SbdDirPath);                 // leaf: no .sbd
        Assert.False(c.IsStructuralParent);
    }

    [Fact]
    public void Plan_SynthesizesMissingAncestor()
    {
        // Only the child is listed; the planner must still materialize "A" as a structural parent.
        string root = "r";
        var plan = MboxTreePlanner.Plan(PathTree.Of(new[] { P("A", "B") }), root);
        var a = plan.At("A");
        Assert.True(a.IsStructuralParent);
        Assert.Equal(Path.Combine(root, "A.sbd"), a.SbdDirPath);
    }

    [Fact]
    public void Plan_CollidingSanitizedNames_GetDeterministicSuffix_AndWarn()
    {
        // "Team/Alpha" and "Team Alpha" both sanitize to "Team Alpha".
        var plan = MboxTreePlanner.Plan(PathTree.Of(new[] { P("Team/Alpha"), P("Team Alpha") }), "r");

        var first = plan.At("Team/Alpha");
        var second = plan.At("Team Alpha");
        Assert.Equal(Path.Combine("r", "Team Alpha"), first.MboxFilePath);        // first wins
        Assert.Equal(Path.Combine("r", "Team Alpha (2)"), second.MboxFilePath);   // second suffixed
        Assert.True(first.Renamed);     // it lost its stroke
        Assert.True(second.Renamed);
    }

    [Fact]
    public void Plan_StructuralParentSbdVsLiteralSbdLeaf_DoNotClash()
    {
        // "X" is a structural parent -> file "X" + dir "X.sbd". A sibling leaf literally named "X.sbd"
        // would sanitize to "X.sbd" and clash with that directory; the planner must avoid it + warn.
        var plan = MboxTreePlanner.Plan(PathTree.Of(new[] { P("X", "Child"), P("X.sbd") }), "r");

        var x = plan.At("X");
        var leaf = plan.At("X.sbd");
        Assert.True(x.IsStructuralParent);
        Assert.NotEqual(x.SbdDirPath, leaf.MboxFilePath);   // the .sbd dir and the leaf file must differ
        Assert.Equal((false, true), (x.Renamed, leaf.Renamed));
    }

    // Also inside a folder, where the two can have folders with one name again.
    [Fact]
    public void TwoFoldersWithOneName_StayTwo()
    {
        var plan = MboxTreePlanner.Plan([new(1, null, "Projects"), new(2, null, "Projects"), new(3, 1, "North"), new(4, 2, "North"), new(5, null, "projects")], "r");
        Assert.Equal(new[] { "Projects", "Projects (2)", "Projects.sbd/North", "Projects (2).sbd/North", "projects (3)" },
            System.Linq.Enumerable.Select(plan.Folders, f => Path.GetRelativePath("r", f.MboxFilePath).Replace('\\', '/')));
        Assert.Equal(new[] { false, true, false, false, true }, System.Linq.Enumerable.Select(plan.Folders, f => f.Renamed));
    }

    // Thunderbird does not show a file with such a name (nsMsgLocalStoreUtils::nsShouldIgnoreFile).
    [Theory]
    [InlineData("#Projects", "_Projects")]
    [InlineData("Old~", "Old~_")]
    [InlineData("#~", "_~_")]
    [InlineData("rules.dat", "rules.dat (mail)")]
    [InlineData("MsgFilterRules.DAT", "MsgFilterRules.DAT (mail)")]
    [InlineData("feeds.json", "feeds.json (mail)")]
    [InlineData("feeditems_error1", "_feeditems_error1")]
    [InlineData("Old.toc", "Old.toc (mail)")]
    [InlineData("Old.snm", "Old.snm (mail)")]
    [InlineData("Old.mozmsgs", "Old.mozmsgs (mail)")]
    [InlineData(".hidden", "hidden")]
    [InlineData("CON", "_CON")]
    [InlineData("com1.txt", "_com1.txt")]
    [InlineData("Q1/Q2: plan?", "Q1 Q2_ plan_")]
    [InlineData("budget.dat", "budget.dat")]
    [InlineData("C#", "C_")]                // Thunderbird lists these, but looks for the mail in another file
    [InlineData("a;b", "a_b")]
    [InlineData("a%20b", "a_20b")]          // and shows this one as "a b"
    [InlineData("100% ok", "100% ok")]
    [InlineData("Client 2024.Q1", "Client 2024.Q1")]
    public void HiddenOrForbiddenNames_AreChanged(string name, string file)
    {
        var folder = MboxTreePlanner.Plan(PathTree.Of(new[] { P(name) }), "r").At(name);
        Assert.Equal(Path.Combine("r", file), folder.MboxFilePath);
        Assert.Equal(name != file, folder.Renamed);
    }

    [Fact]
    public void Plan_LongNames_FitTheFileSystemAndStayDistinct()
    {
        // 300 characters, 100 characters of three bytes each, and characters that need a surrogate pair.
        string a = new('x', 300), b = new string('x', 299) + "y", wide = new('\u6f22', 100), pairs = string.Concat(System.Linq.Enumerable.Repeat("\U0001F600", 100));
        var plan = MboxTreePlanner.Plan(PathTree.Of(new[] { P(a), P(a, "child"), P(b), P(wide), P(pairs), P("tab\tbed\t"), P(new string('z', 55)) }), "r");
        Assert.Equal(7, new HashSet<string>(System.Linq.Enumerable.Select(plan.Folders, f => f.MboxFilePath)).Count);
        foreach (var f in plan.Folders)
        {
            string name = Path.GetFileName(f.MboxFilePath) + ".sbd";
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(name) <= 255, name);
            Assert.DoesNotContain('\uFFFD', System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(name)));
        }
        Assert.Equal(5, System.Linq.Enumerable.Count(plan.Folders, f => f.Renamed));     // the four long ones and the one with tabs
        Assert.Equal(new string('z', 55), Path.GetFileName(plan.Folders[^1].MboxFilePath));
        Assert.All(plan.Folders, f => Assert.InRange(Path.GetFileName(f.MboxFilePath).Length, 1, 55));
    }

    // Thunderbird looks for a longer name in a file of another name, so the folder would be empty. What we add counts as well.
    [Fact]
    public void AddedText_KeepsTheNameWithin55Characters()
    {
        string a = new('a', 55), toc = new string('b', 51) + ".toc", tilde = new string('c', 54) + "~", error = "feeditems_error" + new string('d', 40);
        var plan = MboxTreePlanner.Plan([new(1, null, a), new(2, null, a), new(3, null, toc), new(4, null, tilde), new(5, null, error), new(6, null, new('漢', 55))], "r");
        Assert.All(plan.Folders, f => Assert.InRange(Path.GetFileName(f.MboxFilePath).Length, 1, 55));
        Assert.Equal(new[] { false, true, true, true, true, false }, plan.Folders.Select(f => f.Renamed));
        Assert.Equal(6, plan.Folders.Select(f => f.MboxFilePath).Distinct().Count());
        Assert.DoesNotContain(plan.Folders, f => f.MboxFilePath[^1] == '~');
    }

    // Measured with Thunderbird 162: one file with a path above 259 characters, index file included, hides every folder
    // beside it. 117 characters of that are the folder of the account in a profile, with a user name of 20.
    [Fact]
    public void NestedLongNames_ShareTheRoomThatThunderbirdHas()
    {
        string a = new('a', 55), b = new('b', 55), c = new('c', 55);
        var plan = MboxTreePlanner.Plan(PathTree.Of(new[] { P(a, b, c), P(a, "Short"), P("Other", b) }), "r");
        Assert.All(plan.Folders, f => Assert.InRange(Path.GetRelativePath("r", f.MboxFilePath).Length, 1, 138));
        Assert.DoesNotContain(plan.Folders, f => f.Moved);
        Assert.True(plan.At(a, b, c).Renamed);
        Assert.False(plan.At(a, "Short").Renamed);
        Assert.False(plan.At("Other", b).Renamed);      // there is room for this one
    }

    // One path that is too long stops the import of the whole account (seen with Thunderbird 153 and 162, d2.log). So a
    // folder that does not fit goes beside the one it was in.
    [Theory]
    [InlineData(12, 0)]
    [InlineData(20, 0)]
    [InlineData(21, 1)]
    [InlineData(40, 20)]
    [InlineData(300, 280)]
    public void DeepFolders_GetShortFileNames_AndAlwaysFit(int depth, int moved)
    {
        var folders = Enumerable.Range(1, depth).Select(d => new PlannedFolder((uint)d, d == 1 ? null : (uint)d - 1, "Year 2026"))
            .Append(new((uint)depth + 1, (uint)depth - 1, "Year 2026")).ToList();
        var plan = MboxTreePlanner.Plan(folders, "r");
        Assert.Equal(moved, plan.Folders.Count(f => f.Moved) - (depth > 20 ? 1 : 0));      // and the second one at the end
        Assert.Equal(folders.Select(f => f.NodeId), plan.Folders.Select(f => f.NodeId));
        Assert.Equal(depth + 1, plan.Folders.Select(f => f.MboxFilePath).Distinct(System.StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(plan.Folders, f => Assert.InRange(Path.GetRelativePath("r", f.MboxFilePath).Length, 1, 138));
        Assert.All(plan.Folders.Where(f => f.IsStructuralParent), f => Assert.Contains(plan.Folders, c => Path.GetDirectoryName(c.MboxFilePath) == f.SbdDirPath));
    }

    // Equal names at one place need file names of their own, but no room that other folders lose.
    [Fact(Timeout = 60000)]
    public async Task ManyEqualNamesAtOneDeepPlace_LeaveTheOtherFoldersWhereTheyAre()
    {
        var folders = Enumerable.Range(1, 19).Select(d => new PlannedFolder((uint)d, d == 1 ? null : (uint)d - 1, "Year 2026"))
            .Concat(Enumerable.Range(1001, 19).Select(d => new PlannedFolder((uint)d, d == 1001 ? null : (uint)d - 1, "Other")))
            .Concat(Enumerable.Range(10000, 150).Select(n => new PlannedFolder((uint)n, 18, "New folder"))).ToList();
        var plan = await Task.Run(() => MboxTreePlanner.Plan(folders, "r"));
        Assert.DoesNotContain(plan.Folders, f => f.Moved);
        Assert.Equal(folders.Count, plan.Folders.Select(f => f.MboxFilePath).Distinct(System.StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(plan.Folders, f => Assert.InRange(Path.GetRelativePath("r", f.MboxFilePath).Length, 1, 138));

        // Ten thousand equal names took minutes, at the top as well as deep down.
        foreach (uint? parent in new uint?[] { null, 18 })
        {
            var many = folders.Take(19).Concat(Enumerable.Range(10000, 10000).Select(n => new PlannedFolder((uint)n, parent, "New folder"))).ToList();
            plan = await Task.Run(() => MboxTreePlanner.Plan(many, "r"));
            Assert.Equal(many.Count, plan.Folders.Select(f => f.MboxFilePath).Distinct(System.StringComparer.OrdinalIgnoreCase).Count());
        }
    }

    [Fact]
    public void ManyFoldersThatLieTooDeep_AllFit()
    {
        var folders = Enumerable.Range(1, 25).Select(d => new PlannedFolder((uint)d, d == 1 ? null : (uint)d - 1, "Year 2026"))
            .Concat(Enumerable.Range(100, 3000).Select(n => new PlannedFolder((uint)n, 25, "Customer number " + n))).ToList();
        var plan = MboxTreePlanner.Plan(folders, "r");
        Assert.Equal(folders.Count, plan.Folders.Select(f => f.MboxFilePath).Distinct(System.StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(plan.Folders, f => Assert.InRange(Path.GetRelativePath("r", f.MboxFilePath).Length, 1, 138));
    }

    [Fact]
    public void ManyFoldersThatLieDeep_StayApart()
    {
        var folders = Enumerable.Range(1, 18).Select(d => new PlannedFolder((uint)d, d == 1 ? null : (uint)d - 1, "Year 2026"))
            .Concat(Enumerable.Range(100, 3000).Select(n => new PlannedFolder((uint)n, 18, "Customer number " + n))).ToList();
        var plan = MboxTreePlanner.Plan(folders, "r");
        Assert.Equal(folders.Count, plan.Folders.Select(f => f.MboxFilePath).Distinct(System.StringComparer.OrdinalIgnoreCase).Count());
        Assert.DoesNotContain(plan.Folders, f => f.Moved);
    }

    // macOS sees one file in "é" written as one character and as "e" with an accent after it.
    [Theory]
    [InlineData("Caf\u00E9", "Cafe\u0301")]
    [InlineData("CAF\u00C9", "cafe\u0301")]
    public void NamesThatDifferOnlyInUnicodeForm_GetTwoFiles(string first, string second)
    {
        var plan = MboxTreePlanner.Plan([new(1, null, first), new(2, null, second), new(3, 1, "a"), new(4, 2, "a")], "r");
        Assert.Equal(first, Path.GetFileName(plan[1].MboxFilePath));
        string other = Path.GetFileName(plan[2].MboxFilePath);
        Assert.Equal(second + " (2)", other);
        Assert.True(plan[2].Renamed);     // its real name goes into the index
        Assert.Equal(other + ".sbd", Path.GetFileName(plan[2].SbdDirPath));
    }

    [Fact]
    public void NameWithHalfACharacter_IsNoReasonToStop() =>
        Assert.Equal(2, MboxTreePlanner.Plan([new(1, null, "Caf\u00E9\uD800"), new(2, null, "Cafe\u0301\uD800")], "r").Folders.Count);

    /// <summary>Thunderbird treats these files as its own inbox, sent mail and so on, and shows its own name for them.</summary>
    [Theory]
    [InlineData("Sent.")]
    [InlineData("Trash/")]
    [InlineData("Inbox ")]
    [InlineData("drafts ")]
    public void OtherName_NeverGetsTheFileOfAStandardFolder(string name)
    {
        MboxFolderPlan plan = Assert.Single(MboxTreePlanner.Plan([new(1, null, name)], "r").Folders);
        Assert.True(plan.Renamed);
        Assert.False(MboxFolderNameSanitizer.IsStandard(Path.GetFileName(plan.MboxFilePath)));
    }
}
