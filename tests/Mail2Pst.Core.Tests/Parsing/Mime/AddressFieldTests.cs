// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing.Mime;
using MimeKit;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing.Mime;

public sealed class AddressFieldTests
{
    private static (string[] To, string[] Warnings) Read(string field)
    {
        var warnings = new List<string>();
        MailMessage mail = new MimeMessageMapper().Map(MimeMessage.Load(new ParserOptions { MaxHeaderLength = 1 << 24 }, new MemoryStream(Encoding.UTF8.GetBytes($"From: a@example.com\r\nTo: {field}\r\n\r\nx\r\n"))), new SourceReference(), warnings);
        return (mail.To.Select(p => $"{p.Name}|{p.Email}").ToArray(), warnings.ToArray());
    }

    [Theory]
    [InlineData("Bob <bob@example.com>; Eve <eve@example.com>", "Bob|bob@example.com", "Eve|eve@example.com")]
    [InlineData("bob@example.com; eve@example.com;", "|bob@example.com", "|eve@example.com")]
    [InlineData("\"Smith; Bob\" <bob@example.com>; Eve (a; b) <eve@example.com>", "Smith; Bob|bob@example.com", "Eve|eve@example.com")]
    [InlineData("=?utf-8?q?a;b?= <bob@example.com>; Eve <eve@example.com>", "a;b|bob@example.com", "Eve|eve@example.com")]
    [InlineData("=?utf-8?q?Smith,_Bob?= <bob@example.com>, Eve <eve@example.com>", "Smith, Bob|bob@example.com", "Eve|eve@example.com")]
    [InlineData("=?utf-8?q?Bob_<x>_(y):?= <bob@example.com>, Eve <eve@example.com>", "Bob <x> (y):|bob@example.com", "Eve|eve@example.com")]
    [InlineData("=?utf-8?q?bob@home?= <bob@example.com>, Eve <eve@example.com>", "bob@home|bob@example.com", "Eve|eve@example.com")]
    [InlineData("=?utf-8?b?U8O4cmVu?= <bob@example.com>; Eve <eve@example.com>", "Søren|bob@example.com", "Eve|eve@example.com")]
    [InlineData("Team: bob@example.com; eve@example.com", "|bob@example.com", "|eve@example.com")]
    [InlineData("Team: bob@example.com;, eve@example.com", "|bob@example.com", "|eve@example.com")]
    [InlineData("Team: Bob <bob@example.com>, eve@example.com;", "Bob|bob@example.com", "|eve@example.com")]
    [InlineData("Smith, Bob; Doe, Eve <eve@example.com>", "Smith, Bob|", "Doe, Eve|eve@example.com")]
    [InlineData("Bob <bob@example.com>; Hansen, Ida; Doe, Eve <eve@example.com>", "Bob|bob@example.com", "Hansen, Ida|", "Doe, Eve|eve@example.com")]
    [InlineData("Bob; Eve <eve@example.com>", "Bob|", "Eve|eve@example.com")]
    [InlineData("=?utf-8?q?S=C3=B8ren?=; \"Doe; Eve\"", "Søren|", "Doe; Eve|")]
    [InlineData("a@example.com, b@example.com; c@example.com", "|a@example.com", "|b@example.com", "|c@example.com")]
    public void SemicolonBetweenPeople_IsAComma(string field, params string[] people)
    {
        var (to, warnings) = Read(field);
        Assert.Equal(people, to);
        Assert.Empty(warnings);
    }

    /// <summary>[MS-OXCMAIL] 2.2.3.1.1: somebody without an address has a name, and no value for the address. A comma ends a name, as in Thunderbird.</summary>
    [Theory]
    [InlineData("Bo <bo@example.com>, Carl Carlsen", "Bo|bo@example.com", "Carl Carlsen|")]
    [InlineData("Bo <bo@example.com>, Carlsen, Carl", "Bo|bo@example.com", "|Carlsen", "|Carl")]
    [InlineData("Bo <bo@example.com>, Carl Carlsen, Dan Dansen", "Bo|bo@example.com", "Carl Carlsen|", "Dan Dansen|")]
    [InlineData("Carl Carlsen, Dan Dansen", "Carl Carlsen|", "Dan Dansen|")]
    [InlineData("Carl Carlsen, Bo <bo@example.com>, root", "Carl Carlsen, Bo|bo@example.com", "|root")]
    [InlineData("\"Carlsen, Carl\", root", "Carlsen, Carl|", "|root")]
    [InlineData("Carlsen Hansen, Carl", "Carlsen Hansen, Carl|")]      // one word among them: a name with a comma
    [InlineData("Bo <bo@example.com>, Carlsen Hansen, Carl", "Bo|bo@example.com", "Carlsen Hansen, Carl|")]
    [InlineData("Carlsen, Carl", "|Carlsen", "|Carl")]
    [InlineData("Carlsen, Carl <c@example.com>", "Carlsen, Carl|c@example.com")]
    [InlineData("Carl Carlsen; Dan Dansen", "Carl Carlsen|", "Dan Dansen|")]
    [InlineData("Bo <bo@example.com>; Carl Carlsen; Dan Dansen", "Bo|bo@example.com", "Carl Carlsen|", "Dan Dansen|")]
    [InlineData("Carl Carlsen, Dan Dansen; Bo <bo@example.com>", "Carl Carlsen|", "Dan Dansen|", "Bo|bo@example.com")]
    [InlineData("Carlsen Hansen, Carl; Bo <bo@example.com>", "Carlsen Hansen, Carl|", "Bo|bo@example.com")]
    [InlineData("\"Carlsen, Carl\", Dan Dansen, Eve Evans", "Carlsen, Carl|", "Dan Dansen|", "Eve Evans|")]
    [InlineData("Carl Carlsen", "Carl Carlsen|")]
    [InlineData("Carl Carlsen (at home)", "Carl Carlsen|")]
    [InlineData("\"Carlsen, Carl\", Bo <bo@example.com>", "Carlsen, Carl|", "Bo|bo@example.com")]
    [InlineData("Bo <bo@example.com>,\r\n \"Carlsen, Carl\",\r\n \"Dan\",", "Bo|bo@example.com", "Carlsen, Carl|", "Dan|")]
    [InlineData("Bo <bo@example.com>, =?utf-8?q?J=C3=B8rn?=", "Bo|bo@example.com", "J\u00f8rn|")]
    [InlineData("Bo <bo@example.com>, Carl Carlsen; Dan Dansen", "Bo|bo@example.com", "Carl Carlsen|", "Dan Dansen|")]
    [InlineData("Carl Carlsen, Bo <bo@example.com>", "Carl Carlsen, Bo|bo@example.com")]
    [InlineData("\"b c\"@example.com, Bo <bo@example.com>", "|\"b c\"@example.com", "Bo|bo@example.com")]
    [InlineData("Anna Example , bo@example.org", "Anna Example|", "|bo@example.org")]      // nobody else can own the name: the address stands alone
    [InlineData("Anna Example, bo@example.org, Dan Dansen", "Anna Example|", "|bo@example.org", "Dan Dansen|")]
    [InlineData("=?utf-8?q?=C3=85sa_Example?=, bo@example.org", "\u00c5sa Example|", "|bo@example.org")]
    [InlineData("=?utf-8?b?w4VzYQ==?= , bo@example.org", "\u00c5sa|", "|bo@example.org")]
    [InlineData("Anna Example, Carl Carlsen, bo@example.org", "Anna Example|", "Carl Carlsen|", "|bo@example.org")]
    [InlineData("eve@example.com, Anna Example, bo@example.org", "|eve@example.com", "Anna Example|", "|bo@example.org")]
    [InlineData("Anna Example, bo@example.org, Eve <eve@example.com>", "Anna Example|", "|bo@example.org", "Eve|eve@example.com")]
    [InlineData("root, bo@example.org", "|root", "|bo@example.org")]
    public void NameWithoutAnAddress_IsAPerson(string field, params string[] people)
    {
        var (to, warnings) = Read(field);
        Assert.Equal(people, to);
        Assert.Empty(warnings);
    }

    /// <summary>A name can look like another address. Only what stands outside the encoded word divides the list.</summary>
    [Theory]
    [InlineData("=?utf-8?Q?Bob,_b@example.org?= <bob@example.com>", "Bob, b@example.org|bob@example.com")]
    [InlineData("=?UTF-8?Q?Bob_via_team@example.org,_EU?= <list@example.com>, Eve <eve@example.com>", "Bob via team@example.org, EU|list@example.com", "Eve|eve@example.com")]
    [InlineData("Eve <eve@example.com>, =?utf-8?Q?Bob,_b@example.org?= =?utf-8?Q?,_c@example.org?= <bob@example.com>", "Eve|eve@example.com", "Bob, b@example.org, c@example.org|bob@example.com")]
    [InlineData("=?utf-8?Q?Bob, b@example.org?= <bob@example.com>, eve@example.com", "Bob, b@example.org|bob@example.com", "|eve@example.com")]
    [InlineData("=?utf-8?Q?Bob,_b@example.org?= <bob@example.com>; eve@example.com", "Bob, b@example.org|bob@example.com", "|eve@example.com")]
    [InlineData("=?utf-8?B?Qm9iLCBiQGV4YW1wbGUub3Jn?= <bob@example.com>", "Bob, b@example.org|bob@example.com")]
    public void AddressInAName_IsNotAPerson(string field, params string[] people)
    {
        var (to, warnings) = Read(field);
        Assert.Equal(people, to);
        Assert.Empty(warnings);
        if (people.Length > 1) return;
        MailMessage mail = new MimeMessageMapper().Map(MimeMessage.Load(new MemoryStream(Encoding.ASCII.GetBytes(
            $"From: {field}\r\nSender: {field}\r\nReply-To: {field}\r\nTo: {field}\r\nCc: {field}\r\nBcc: {field}\r\n\r\nx\r\n"))), new SourceReference(), new List<string>());
        Assert.All(new[] { mail.From, mail.Sender, mail.ReplyTo.First(), mail.Cc.First(), mail.Bcc.First() }, p => Assert.Equal(people[0], $"{p!.Name}|{p.Email}"));
        Assert.Equal((1, 1, 1), (mail.ReplyTo.Count, mail.Cc.Count, mail.Bcc.Count));
    }

    [Theory]
    [InlineData("undisclosed-recipients:;")]
    [InlineData("")]
    [InlineData("\"a@example.com\" <b@example.com>")]
    [InlineData("b@example.com (was a@example.com)")]
    public void FieldThatWasReadWhole_IsNotReported(string field) => Assert.Empty(Read(field).Warnings);

    // The time grows with the length: a second or two for this much, and many minutes if it grew with the square. The limit leaves room for a busy computer.
    [Fact(Timeout = 120_000)]
    public async Task HugeDamagedField_IsReadInReasonableTime() => await Task.Factory.StartNew(() =>
    {
        foreach (string piece in new[] { ";", "=?a?q?;", "a@b;", "<", "(;" }) Read(string.Concat(Enumerable.Repeat(piece, 1_000_000 / piece.Length)));
    }, System.Threading.CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    [Theory]
    [InlineData("joann@example.com; Bob (home <ann@example.com>")]
    [InlineData("joann@example.com; [ann@example.com]")]
    [InlineData("joann@example.com; Bob <Ann ann@example.com>")]
    [InlineData("Bob <bob@example.com>; Eve <eve at example.com>")]
    public void PersonThatIsLost_IsReported(string field) => Assert.NotEmpty(Read(field).Warnings);

    [Fact]
    public void AddressThatIsLost_IsReported() =>
        Assert.True(AddressField.LeavesOut(new MimeMessage { Headers = { { "To", "a@example.com, b@example.com" } } }, HeaderId.To, [new MailboxAddress("", "a@example.com")]));

    /// <summary>Nobody whom the field names may be missing without a report.</summary>
    [Theory]
    [InlineData("Smith; Bob <>", "Smith", "Bob")]
    [InlineData("Smith; Bob <bob@example.com>", "Smith", "bob@example.com")]
    [InlineData("Bob <>, Smith", "Smith", "Bob")]
    [InlineData("Bob <bob@example.com>, Smith", "Smith", "bob@example.com")]
    [InlineData("Bob <bob@example.com>; Eve <eve@example.com>", "bob@example.com", "eve@example.com")]
    [InlineData("Bob <bob@example.com> Eve <eve@example.com>", "bob@example.com", "eve@example.com")]
    [InlineData("Bob <bob@example.com, Eve <eve@example.com>", "bob@example.com", "eve@example.com")]
    [InlineData("\"Bob <bob@example.com>, Eve <eve@example.com>", "bob@example.com", "eve@example.com")]
    [InlineData("Team: Bob <>, eve@example.com;", "Bob", "eve@example.com")]
    [InlineData("Smith", "Smith", "Smith")]
    public void MalformedList_KeepsEveryName(string field, string one, string two)
    {
        var (to, warnings) = Read(field);
        Assert.True(warnings.Length > 0 || (to.Any(p => p.Contains(one)) && to.Any(p => p.Contains(two))), $"{string.Join(" ; ", to)}");
    }
}
