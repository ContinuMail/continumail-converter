// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.SavedSearches;
using Xunit;

namespace Mail2Pst.Core.Tests.SavedSearches;

public sealed class SavedSearchTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ss").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    // As Thunderbird 162 writes it.
    internal const string Index = """
        // <!-- <mdb:mork:z v="1.4"/> -->
        < <(a=c)> // (f=iso-8859-1)
          (9F=ns:msg:db:row:scope:dbfolderinfo:all)
          (A0=ns:msg:db:table:kind:dbfolderinfo)(AB=version)(AC=forceReparse)(AD=fixedBadRefThreading)(88=flags)>
        <(80=1)(81=0)>
        {1:^9F {(k^A0:c)(s=9u)}
          [1(^AB=1)(^AC=0)(^AD=1)]}
        @$${9{@
        < <(a=c)> // (f=iso-8859-1)
          (B1=searchStr)(B2=searchFolderUri)(B3=searchOnline)>
        <(83=24)(84=AND (status,is,read\) AND (subject,contains,$C3$86r$C3$B8\))(85
            =mailbox://nobody@Local%20Folders/A|mailbox://nobody@Local%20Folders/B)>
        [-1:^9F(^AB=1)(^AC=0)(^AD=1)(^88^83)(^B1^84)(^B2^85)(^B3=0)]
        @$$}9}@

        """;

    [Fact]
    public void Index_GivesTheDefinition()
    {
        string path = Path.Combine(_dir, "My search.msf");
        File.WriteAllText(path, Index.ReplaceLineEndings("\n"));
        SavedSearch search = SavedSearch.Read(path)!;
        Assert.Equal("AND (status,is,read) AND (subject,contains,Ærø)", search.Terms);
        Assert.Equal(["mailbox://nobody@Local%20Folders/A", "mailbox://nobody@Local%20Folders/B"], search.Folders);
        Assert.False(search.Online);
    }

    [Fact]
    public void List_GivesEverySearch()
    {
        string path = Path.Combine(_dir, SavedSearch.ListName);
        File.WriteAllText(path, "version=1\nuri=mailbox://nobody@Local%20Folders/A/Under%20A\nscope=mailbox://nobody@Local%20Folders/A\nterms=OR (priority,is,High) OR (subject,is,Ærø)\nsearchOnline=false\n" +
            "uri=imap://anna@example.com/Two\nscope=x|y\nterms=ALL\nsearchOnline=true\n", new UTF8Encoding(false));
        var found = SavedSearch.ReadList(path);
        Assert.Equal(["mailbox://nobody@Local%20Folders/A/Under%20A", "imap://anna@example.com/Two"], found.Select(s => s.Address));
        Assert.Equal("OR (priority,is,High) OR (subject,is,Ærø)", found[0].Terms);
        Assert.Equal((false, true), (found[0].Online, found[1].Online));
        Assert.Equal(["x", "y"], found[1].Folders);
        Assert.Empty(SavedSearch.ReadList(Path.Combine(_dir, "none")));
    }

    [Fact]
    public void Terms_AreTakenApart()
    {
        SearchTerms search = SearchTerms.Parse("""AND (subject,contains,"a \"b\" (c)") AND ("X-Own, one",is,z) AND (tag,isn't empty,)""")!;
        Assert.False(search.Any || search.Mixed);
        Assert.Equal([("subject", "contains", "a \"b\" (c)"), ("\"X-Own, one\"", "is", "z"), ("tag", "isn't empty", "")], search.Terms.Select(t => (t.Attribute, t.Operator, t.Value)));
        Assert.Empty(SearchTerms.Parse("ALL")!.Terms);
        Assert.True(SearchTerms.Parse("OR (a,is,b) OR (c,is,d)") is { Any: true, Mixed: false });
        Assert.True(SearchTerms.Parse("AND (a,is,b) OR (c,is,d) AND (e,is,f)")!.Mixed);
        Assert.Equal([false, true], new[] { "OR (a,is,b) AND (c,is,d)", "AND (a,is,b) OR (c,is,d)" }.Select(t => SearchTerms.Parse(t)!.Any));
        foreach (string bad in new[] { "", "AND", "AND (", "AND (a,b", "AND (a,b,\"c)", "XOR (a,b,c)", "AND (a,b,c) and more", "AND (a,b,\"c\"d)" }) Assert.Null(SearchTerms.Parse(bad));
    }

    [Fact]
    public void Tags_GetOtherKeys_AndNothingElseChanges()
    {
        const string text = "OR (tag,contains,$label1) OR (subject,is,$label1)  OR (tag,is,other) OR (tag,is empty,)";
        Assert.Equal("OR (tag,contains,cmtagx) OR (subject,is,$label1)  OR (tag,is,other) OR (tag,is empty,)", SearchTerms.WithTags(text, k => k == "$label1" ? "cmtagx" : null));
        Assert.Equal("nonsense", SearchTerms.WithTags("nonsense", _ => "x"));
    }

    [Theory]
    [InlineData(true)]      // older versions, and our export
    [InlineData(false)]     // Thunderbird 162
    public void Placeholder_IsNoFolder(bool file)
    {
        string mail = Directory.CreateDirectory(Path.Combine(_dir, "Mail", "Local Folders")).FullName;
        File.WriteAllText(Path.Combine(mail, "My search.msf"), Index.ReplaceLineEndings("\n"));
        File.WriteAllText(Path.Combine(_dir, "prefs.js"), "user_pref(\"mail.shell.checkDefaultClient\", false);\n");
        if (file) File.WriteAllText(Path.Combine(mail, "My search"), ""); else Directory.CreateDirectory(Path.Combine(mail, "My search"));
        DiscoveryResult found = MailProfileDiscovery.Discover(_dir);
        DiscoveredSource search = Assert.Single(found.Sources);
        Assert.Equal(("search", "My search", ".msf"), (search.Type, search.DisplayName, Path.GetExtension(search.Path)));
        Assert.Empty(found.Warnings);
    }

    // The bytes with which Outlook 16.0.20625 found the same mail as Thunderbird 162 and 153.9.
    [Theory]
    [InlineData("AND (status,is,read)", "0200000006000000000000000300070E01000000")]
    [InlineData("AND (status,isn't,read)", "06000000000000000300070E01000000")]
    [InlineData("AND (status,is,flagged)", "0400000004000000030090100300901002000000")]
    [InlineData("AND (status,isn't,flagged)", "020000000400000004000000030090100300901002000000")]
    [InlineData("OR (status,is,replied)", "010000000200000004000000040000000300811003008110660000000400000004000000030081100300811067000000")]
    [InlineData("AND (priority,is,Normal)", "0400000004000000030017000300170001000000")]
    // Outlook writes the first itself for "importance = 2". With both it found the mails with X-Priority 1 and 2, and 4 and 5, as Thunderbird did.
    [InlineData("AND (priority,is higher than,Normal)", "0400000004000000030017000300170002000000")]
    [InlineData("AND (priority,is lower than,Normal)", "0400000004000000030017000300170000000000")]
    [InlineData("AND (tag,contains,$label1)", "04000000040000001F1014801F001480140049006D0070006F007200740061006E0074000000")]
    [InlineData("AND (tag,doesn't contain,$label1)", "0200000004000000040000001F1014801F001480140049006D0070006F007200740061006E0074000000")]
    public void Criterion_IsThatOfOutlook(string terms, string expected)
    {
        byte[] made = OutlookSearch.Translate(SearchTerms.Parse(terms)!, _ => "Important", 0x8014)!;
        Assert.Equal(expected, Convert.ToHexString(made));
        Assert.Equal(terms.Replace("OR (status", "AND (status"), OutlookSearch.Back(made, 0x8014, n => n == "Important" ? "$label1" : null));
    }

    [Theory]
    [InlineData("ALL")]
    [InlineData("AND (status,is,read) AND (tag,doesn't contain,k) AND (priority,is lower than,High)")]
    [InlineData("OR (status,isn't,replied) OR (priority,is higher than,Low) OR (tag,contains,k)")]
    public void Criteria_ComeBack(string terms)
    {
        byte[] made = OutlookSearch.Translate(SearchTerms.Parse(terms)!, k => k + " æ", 0x8014)!;
        Assert.Equal(terms, OutlookSearch.Back(made, 0x8014, n => n[..^2]));
        for (int cut = 0; cut < made.Length; cut++) Assert.Null(OutlookSearch.Back(made.AsSpan(0, cut), 0x8014, n => n));
        Assert.Null(OutlookSearch.Back([.. made, 0], 0x8014, n => n));
    }

    /// <summary>The check asks sample mail. It has to see each condition, joint, opposite and number that is not the right one.</summary>
    [Theory]
    [InlineData("AND (status,is,read)")] [InlineData("AND (status,isn't,flagged)")] [InlineData("AND (status,is,replied)")] [InlineData("AND (priority,is lower than,Normal)")]
    [InlineData("AND (priority,is higher than,Low)")] [InlineData("AND (tag,doesn't contain,k)")] [InlineData("OR (status,isn't,read) OR (priority,is,Normal) OR (tag,contains,k)")]
    [InlineData("AND (status,is,read) AND (tag,contains,k) AND (tag,doesn't contain,m) AND (tag,contains,n)")]
    [InlineData("AND (subject,contains,ab c)")] [InlineData("AND (subject,isn't,abc)")] [InlineData("AND (from,begins with,abc)")] [InlineData("AND (from,doesn't contain,a@example.com)")]
    [InlineData("OR (subject,begins with,ab) OR (from,is,cd) OR (status,is,flagged)")] [InlineData("AND (subject,contains,ab) AND (subject,doesn't contain,cd) AND (from,contains,ef) AND (tag,contains,k)")]
    public void AnotherCriterion_IsSeen(string terms)
    {
        byte[] store = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        SearchTerms search = SearchTerms.Parse(terms)!;
        byte[] made = OutlookSearch.Build(store, [0x8022, 0x8042], OutlookSearch.Translate(search, k => k + " æ", 0x8014, _ => true)!);
        System.Collections.Generic.IReadOnlyList<uint>? Look(byte[] definition) => SearchCheck.Folders(definition, store, 0x8014, search, k => k + " æ");
        Assert.Equal([0x8022u, 0x8042u], Look(made)!);
        const int folders = 102;     // the head, two folders and an empty list of people
        for (int at = folders; at < made.Length; at++)
            foreach (byte other in new byte[] { 1, 2, 3 })
            {
                byte[] changed = [.. made];
                changed[at] ^= other;
                Assert.True(Look(changed) is null, $"byte {at} of {made.Length}, {other}");
            }
        for (int cut = 0; cut < made.Length; cut++) Assert.Null(Look(made[..cut]));
        Assert.Null(Look([.. made, 0]));
        foreach (string other in new[] { "AND (status,is,flagged)", "OR (status,is,read) OR (status,is,replied)", "AND (priority,is,Normal)", "AND (tag,contains,m)" })
            Assert.Null(Look(OutlookSearch.Build(store, [0x8022], OutlookSearch.Translate(SearchTerms.Parse(other)!, k => k + " æ", 0x8014)!)));
    }

    [Theory]
    [InlineData("AND (subject,contains,invoice)")]
    [InlineData("AND (from,is,a@example.com)")]
    [InlineData("AND (to,contains,a)")]
    [InlineData("AND (body,contains,a)")]
    [InlineData("AND (date,is after,01-Mar-2024)")]
    [InlineData("AND (age in days,is less than,3)")]
    [InlineData("AND (size,is greater than,3)")]
    [InlineData("AND (status,is,forwarded)")]
    [InlineData("AND (status,is,new)")]
    [InlineData("AND (priority,is,High)")]
    [InlineData("AND (priority,is,Highest)")]
    [InlineData("AND (priority,is higher than,High)")]
    [InlineData("AND (tag,is,k)")]
    [InlineData("AND (tag,is empty,)")]
    [InlineData("AND (tag,contains,unknown)")]
    [InlineData("AND (has attachment status,is,true)")]
    [InlineData("AND (junk status,is,Junk)")]
    [InlineData("AND (status,is,read) AND (subject,contains,a)")]
    [InlineData("AND (status,is,read) OR (status,is,flagged) AND (status,is,replied)")]
    public void OtherCriteria_AreNotTranslated(string terms) =>
        Assert.Null(OutlookSearch.Translate(SearchTerms.Parse(terms)!, k => k == "k" ? "Work" : null, 0x8014));

    // The bytes with which Outlook 16.0.20625 gave the hits of tools/fidelity/text_hits.json.
    [Theory]
    [InlineData("AND (subject,contains,one)", "03000000010001001F0037001F00370008006F006E0065000000")]
    [InlineData("AND (subject,doesn't contain,one)", "0200000003000000010001001F0037001F00370008006F006E0065000000")]
    [InlineData("AND (subject,is,one)", "03000000000001001F0037001F00370008006F006E0065000000")]
    [InlineData("AND (subject,begins with,one)", "03000000020001001F0037001F00370008006F006E0065000000")]
    [InlineData("AND (from,contains,one)", "010000000200000003000000010001001F0042001F00420008006F006E006500000003000000010001001F0065001F00650008006F006E0065000000")]
    [InlineData("AND (from,isn't,one)", "02000000010000000200000003000000000001001F0042001F00420008006F006E006500000003000000000001001F0065001F00650008006F006E0065000000")]
    public void Text_IsThatOfOutlook(string terms, string expected)
    {
        byte[] made = OutlookSearch.Translate(SearchTerms.Parse(terms)!, _ => null, 0, _ => true)!;
        Assert.Equal(expected, Convert.ToHexString(made));
        Assert.Equal(terms, OutlookSearch.Back(made, 0, _ => null, terms));
        // A text that was not in the search before may find other mail in Thunderbird.
        Assert.Null(OutlookSearch.Back(made, 0, _ => null));
        Assert.Null(OutlookSearch.Back(made, 0, _ => null, terms.Replace("one", "two")));
    }

    [Theory]
    [InlineData("AND (subject,contains,æ)")] [InlineData("AND (subject,contains, a)")] [InlineData("AND (subject,contains,a )")] [InlineData("AND (subject,contains,)")]
    [InlineData("AND (subject,contains,\"a\\\"b\")")] [InlineData("AND (subject,contains,a\\b)")] [InlineData("AND (subject,contains,a\tb)")] [InlineData("AND (subject,ends with,a)")]
    [InlineData("AND (subject,is empty,)")] [InlineData("AND (from,is in ab,a)")] [InlineData("AND (to,contains,a)")] [InlineData("AND (cc,contains,a)")] [InlineData("AND (to or cc,contains,a)")]
    [InlineData("AND (all addresses,contains,a)")] [InlineData("AND (body,contains,a)")] [InlineData("AND (\"X-Own\",contains,a)")] [InlineData("AND (subject,contains,a) AND (body,contains,a)")]
    public void TextThatWasNotMeasured_IsNotTranslated(string terms) =>
        Assert.Null(OutlookSearch.Translate(SearchTerms.Parse(terms)!, _ => null, 0, _ => true));

    [Fact]
    public void Definition_ComesBack_AndDamageIsNoSearch()
    {
        byte[] store = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray(), condition = OutlookSearch.Translate(SearchTerms.Parse("AND (status,is,read)")!, _ => null, 0)!;
        uint[] folders = Enumerable.Range(1, 300).Select(i => (uint)(i * 32 + 2)).ToArray();
        byte[] made = OutlookSearch.Build(store, folders, condition);
        var (back, deep, restriction) = OutlookSearch.Parse(made, store)!.Value;
        Assert.Equal(folders, back);
        Assert.False(deep);
        Assert.Equal(condition, restriction);
        Assert.Null(OutlookSearch.Parse(made, new byte[16]));       // folders of another file
        for (int cut = 0; cut < made.Length; cut += 7) if (OutlookSearch.Parse(made[..cut], store) is { } part) Assert.NotEqual(condition, part.Restriction);
        var random = new Random(1);
        for (int i = 0; i < 2000; i++)
        {
            byte[] bad = [.. made];
            bad[random.Next(60)] = (byte)random.Next(256);
            OutlookSearch.Parse(bad, store);
        }
    }
}
