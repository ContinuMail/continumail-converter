// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using System.Text.Json;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.SavedSearches;
using MimeKit;
using Xunit;

namespace Mail2Pst.Core.Tests.SavedSearches;

public sealed class TextSearchTests
{
    private static readonly string[] Programs = ["thunderbird 162", "thunderbird 153.9", "outlook 16"];
    private static readonly JsonElement Hits = JsonDocument.Parse(File.ReadAllText(Path.Combine(Cli.CliE2EProcess.RepoRoot(), "tools", "fidelity", "text_hits.json"))).RootElement;

    private static MailMessage Mail(string headers)
    {
        var mime = MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(headers + "\r\ntext")));
        return new MimeMessageMapper().Map(mime, new SourceReference(), []);
    }

    private static string Subject(string text) => $"From: Anna <anna@example.com>\r\nSubject: {(text.Length == 0 ? "" : $"=?utf-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(text))}?=")}\r\n";
    private static bool Certain(string terms, MailMessage mail) => new TextSearch(mail).IsCertain(Assert.Single(SearchTerms.Parse(terms)!.Terms));
    private static bool Certain(string terms, string headers) => Certain(terms, Mail(headers));

    /// <summary>What three programs found. Where the rule says that the answer is certain, they must agree, for every mail and every text.</summary>
    [Fact]
    public void WhereTheAnswerIsCertain_AllProgramsGaveTheSame()
    {
        var mails = Hits.GetProperty("mails").EnumerateObject().ToDictionary(m => m.Name, m => Mail(m.Value.GetString()!));
        int certain = 0, native = 0, withOutlook = 0;
        foreach (var search in Hits.GetProperty("searches").EnumerateArray())
        {
            string text = search.GetProperty("text").GetString()!;
            var term = new SearchTerm(search.GetProperty("field").GetString()!, search.GetProperty("operator").GetString()!, text, 0, 0);
            if (!TextSearch.IsMeasured(term)) continue;
            var found = Programs.Select(p => search.GetProperty(p)).Where(h => h.ValueKind == JsonValueKind.Array).Select(h => h.EnumerateArray().Select(n => n.GetString()!).ToHashSet()).ToList();
            if (found.Count == 3) withOutlook++;
            bool all = true;
            foreach (var (name, mail) in mails)
            {
                if (!new TextSearch(mail).IsCertain(term)) { all = false; continue; }
                certain++;
                Assert.True(found.Select(f => f.Contains(name)).Distinct().Count() == 1, $"{term.Attribute},{term.Operator},{text}: {name}");
            }
            if (all) native++;
        }
        Assert.True(certain > 2000, $"{certain}");
        Assert.True(native > 5, $"{native}");
        Assert.Equal(20, withOutlook);
    }

    [Fact]
    public void WhereALetterIsCertain_AllProgramsGaveTheSame()
    {
        var letters = Hits.GetProperty("letters");
        var mails = letters.GetProperty("subjects").EnumerateArray().Select(s => Mail(Subject(s.GetString()!))).ToList();
        int certain = 0;
        foreach (var search in letters.GetProperty("hits").EnumerateArray())
        {
            var found = Programs.Select(p => search.GetProperty(p).EnumerateArray().Select(n => n.GetInt32()).ToHashSet()).ToList();
            foreach (string how in new[] { "contains", "doesn't contain" })
            {
                var term = new SearchTerm("subject", how, search.GetProperty("text").GetString()!, 0, 0);
                if (!TextSearch.IsMeasured(term)) continue;
                for (int i = 0; i < mails.Count; i++)
                    if (new TextSearch(mails[i]).IsCertain(term)) { certain++; Assert.True(found.Select(f => f.Contains(i)).Distinct().Count() == 1, $"{term.Value}: mail {i}"); }
            }
        }
        Assert.True(certain > 1000, $"{certain}");
    }

    [Theory]
    // found by all, or by none
    [InlineData("AND (subject,contains,invoice)", "INVOICE 7", true)]
    [InlineData("AND (subject,contains,invoice)", "Invoicing", true)]
    [InlineData("AND (subject,contains,invoice)", "Invoice for Åsa", true)]
    [InlineData("AND (subject,contains,invoice)", "Øre", false)]                  // what does the letter stand for?
    [InlineData("AND (subject,contains,invoice)", "invo\u0131ce", false)]
    [InlineData("AND (subject,contains,invoice)", "invoice\u0301", false)]        // the mark belongs to the last letter
    [InlineData("AND (subject,contains,invoice)", "invoice\u0301 invoice", true)]
    [InlineData("AND (subject,contains,strasse)", "\u017Ftrasse", false)]
    [InlineData("AND (subject,contains,a b)", "a  b", true)]
    [InlineData("AND (subject,contains,a b)", "a\tb", false)]
    [InlineData("AND (subject,contains,a b)", "a\u00A0b", false)]
    [InlineData("AND (subject,begins with,invoice)", "Bill for Åsa", true)]
    [InlineData("AND (subject,begins with,invoice)", "Invoice for Åsa", true)]
    [InlineData("AND (subject,begins with,invoice)", "Invø", false)]
    [InlineData("AND (subject,begins with,invoice)", "Øre", false)]
    [InlineData("AND (subject,is,invoice)", "invoice", true)]
    [InlineData("AND (subject,is,invoice)", "invoice ", false)]
    [InlineData("AND (subject,is,invoice)", "invoice\u0301", false)]
    [InlineData("AND (subject,is,invoice)", "inøx", true)]
    [InlineData("AND (subject,is,invoice)", "inøce", false)]
    [InlineData("AND (subject,isn't,invoice)", "inøce", false)]
    // the mark of an answer
    [InlineData("AND (subject,contains,re:)", "Re: invoice", true)]
    [InlineData("AND (subject,contains,invoice)", "Re: Re: invoice", true)]
    [InlineData("AND (subject,contains,re: invoice)", "Re: invoice", false)]      // over both parts that Outlook keeps
    [InlineData("AND (subject,contains,re: re)", "RE: RE: invoice", false)]
    [InlineData("AND (subject,contains,aw)", "AW: invoice", false)]
    [InlineData("AND (subject,contains,re)", "SV: invoice", false)]
    [InlineData("AND (subject,contains,re:)", "RE[2]: invoice", false)]
    [InlineData("AND (subject,begins with,invoice)", "Re: invoice", false)]
    [InlineData("AND (subject,begins with,re)", "Re: invoice", false)]
    [InlineData("AND (subject,begins with,bill)", "Re: invoice", true)]
    [InlineData("AND (subject,is,invoice)", "FW: invoice", false)]
    [InlineData("AND (subject,doesn't contain,invoice)", "", true)]
    public void ASubject(string terms, string subject, bool certain) => Assert.Equal(certain, Certain(terms, Subject(subject)));

    /// <summary>Whether a tab or more spaces at the start of the next line stay is not the same everywhere, and it was not measured.</summary>
    [Theory]
    [InlineData("AND (subject,contains,one two)", "Subject: one\r\n two", true)]
    [InlineData("AND (subject,contains,one two)", "Subject: one\r\n\ttwo", false)]
    [InlineData("AND (subject,contains,one two)", "Subject: one\r\n  two", false)]
    [InlineData("AND (subject,contains,one two)", "Subject: one \r\n two", false)]
    [InlineData("AND (subject,contains,one  two)", "Subject: one\r\n  two", false)]
    [InlineData("AND (subject,contains,one  two)", "Subject: one \r\n  two", false)]
    [InlineData("AND (subject,contains,one  two)", "Subject: one \r\n\ttwo", false)]
    [InlineData("AND (from,contains,anna    b)", "From: Anna \r\n\t  B <a@example.com>", false)]
    [InlineData("AND (from,contains,anna example)", "From: Anna\r\n\tExample <a@example.com>", false)]
    [InlineData("AND (from,contains,b (c)", "From: A <a@example.com> (B\r\n\t(C))", false)]
    [InlineData("AND (subject,contains,two)", "Subject: one\r\n\ttwo", true)]
    [InlineData("AND (subject,contains,two)", "Subject: =?utf-8?Q?one?=\r\n\t=?utf-8?Q?_two?=", true)]
    [InlineData("AND (subject,is,re: one)", "Subject: =?utf-8?Q?Re:_Re:_o=E2=80=8Bne_?=", false)]      // the space at the end can be gone too
    [InlineData("AND (from,contains,anna <a)", "From: Anna \r\n <a@example.com>", false)]
    [InlineData("AND (from,is,anna)", "From: Anna\r\n\t<a@example.com>", true)]
    [InlineData("AND (from,is,anna example)", "From: Anna\r\n\tExample <a@example.com>", false)]
    public void AFieldOfSeveralLines(string terms, string headers, bool certain) => Assert.Equal(certain, Certain(terms, (headers.StartsWith('F') ? "Subject: x\r\n" : "From: a@example.com\r\n") + headers + "\r\n"));

    [Theory]
    [InlineData("AND (from,contains,anna)", "From: Anna Example <a@example.com>", true)]
    [InlineData("AND (from,contains,example.com)", "From: a@example.com", true)]
    [InlineData("AND (from,contains,ple <a)", "From: Anna Example <a@example.com>", false)]           // Thunderbird looks in the whole field
    [InlineData("AND (from,doesn't contain,<)", "From: Anna Example <a@example.com>", false)]
    [InlineData("AND (from,contains,bob)", "From: Åsa <asa@example.com>", false)]
    [InlineData("AND (from,contains,asa)", "From: Åsa <asa@example.com>", true)]
    [InlineData("AND (from,is,asa@example.com)", "From: Åsa <asa@example.com>", true)]
    [InlineData("AND (from,is,asa berg)", "From: =?utf-8?Q?=C3=85sa?= Berg <asa@example.com>", false)]
    [InlineData("AND (from,is,Carl, the First)", "From: \"Carl, the First\" <c@example.com>", true)]
    [InlineData("AND (from,is,the First)", "From: Carl, the First <c@example.com>", false)]
    [InlineData("AND (from,begins with,anna)", "From: Anna (Work) <a@example.com>", false)]
    [InlineData("AND (from,is,anna)", "From: \"An\\na\" <a@example.com>", false)]
    [InlineData("AND (from,contains,bob)", "From: Anna <a@example.com>, Bob <b@example.com>", false)]     // Outlook has the first only
    [InlineData("AND (from,contains,anna)", "From: Anna <a@example.com>, Bob <b@example.com>", true)]
    [InlineData("AND (from,doesn't contain,anna)", "From: Anna <a@example.com>, Bob <b@example.com>", false)]
    [InlineData("AND (from,contains,anna)", "Sender: Anna <a@example.com>", false)]
    [InlineData("AND (from,contains,anna)", "X: y", false)]
    [InlineData("AND (from,contains,anna)", "From: Anna <>", false)]
    [InlineData("AND (from,contains,anna)", "From: Anna <a@example.com>\r\nFrom: Bob <b@example.com>", false)]
    [InlineData("AND (subject,contains,anna)", "Subject: anna\r\nSubject: bob", false)]
    [InlineData("AND (subject,contains,bob)", "Subject: anna\r\nSubject: bob", false)]
    [InlineData("AND (subject,contains,bob)", "Subject:\r\nSubject: bob", false)]
    [InlineData("AND (subject,contains,anna)", "X: y", true)]
    [InlineData("AND (subject,contains,a b)", "Subject: a\r\n b", true)]
    [InlineData("AND (subject,contains,a b)", "Subject: a\r\n  b", false)]                             // one space in Thunderbird, two in Outlook
    [InlineData("AND (subject,contains,anna)", "Subject: x =?utf-8?Q?anna?= y", true)]
    [InlineData("AND (subject,contains,anna)", "Subject: x=?utf-8?Q?anna?= y", false)]
    [InlineData("AND (subject,contains,anna)", "Subject: =?utf-8?Q?anna=?=", false)]
    [InlineData("AND (subject,contains,anna)", "Subject: =?utf-8?B?YW5uYQ?=", false)]
    [InlineData("AND (subject,contains,anna)", "Subject: =?x-unknown?Q?anna?=", false)]
    [InlineData("AND (subject,contains,anna)", "Subject: =?utf-8?Q?=C3?= anna", false)]
    [InlineData("AND (from,contains,anna)", "From: anna@example.com\r\nSubject: =?x-unknown?Q?=C3?=", true)]
    [InlineData("AND (subject,contains,bob)", "Subject: anna\u0001", false)]
    [InlineData("AND (subject,contains,anna)", "Subject: anna\r\nContent-Type: multipart/encrypted; boundary=x", false)]      // Thunderbird stores the inner subject
    [InlineData("AND (from,contains,anna)", "From: anna@example.com\r\nContent-Type: multipart/encrypted; boundary=x", true)]
    public void AField(string terms, string headers, bool certain) => Assert.Equal(certain, Certain(terms, headers + "\r\n"));

    // Outlook shows, and perhaps compares, only the beginning of a long value.
    [Theory]
    [InlineData(0, true)] [InlineData(190, true)] [InlineData(198, false)] [InlineData(5000, false)]
    public void ALongSubject(int before, bool certain) => Assert.Equal(certain, Certain("AND (subject,contains,invoice)", Subject(new string('x', before) + "invoice" + new string('y', 300))));

    [Fact]
    public void ALongSubjectWithoutTheText_IsCertain() => Assert.True(Certain("AND (subject,contains,invoice)", Subject(new string('x', 5000))));

    [Fact]
    public void ASubjectOfReplyMarks_TakesNoTime() => Assert.False(Certain("AND (subject,contains,invoice)", $"Subject: {string.Concat(Enumerable.Repeat("Re: ", 4000))}\r\n"));

    [Fact]
    public void AMailWithoutItsFields_IsNotCertain() =>
        Assert.False(Certain("AND (subject,contains,a)", new MailMessage { Subject = "a", From = new() { Email = "a@example.com" } }));
}
