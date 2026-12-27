// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Contacts;
using Xunit;

namespace Mail2Pst.Core.Tests.Contacts;

public class MorkAddressBookReaderTests
{
    [Fact]
    public void Read_MabFixture_ReturnsContacts()
    {
        var book = new AddressBook
        {
            DisplayName = "Legacy",
            Path = "Contacts/fixtures/sample-abook.mab",
            Format = AddressBookFormat.ThunderbirdMab,
        };
        var results = new MorkAddressBookReader().Read(book).ToList();
        Assert.True(results.Count >= 2);
        Assert.Contains(results, r => r.Success && r.Contact!.Emails.Count > 0);
    }

    [Fact]
    public void AddressBook_ChangesAfterTheFirstSave_Count()
    {
        const string text = "< <(a=c)> (80=ns:addrbk:db:row:scope:card:all)(81=ns:addrbk:db:row:scope:list:all)(82=ns:addrbk:db:row:scope:data:all)" +
            "(83=DisplayName)(84=PrimaryEmail)(85=ListName)(86=LastRecordKey)(C5=ns:addrbk:db:table:kind:pab)(C6=ns:addrbk:db:table:kind:deleted) >\n" +
            "{1:^80 {(k^C5:c)(s=9)} [1:^82(^86=3)] [1(^83=Anna)(^84=old@example.com)] [2(^83=Bo)(^84=bo@example.org)] [3(^83=Cara)(^84=cara@example.org)] [1:^81(^85=Team)] }\n" +
            "@$${1{@\n[1:^80(^84=new@example.com)]\n@$$}1}@\n@$${2{@\n{1:^80 {(k^C5:c)(s=9)} -\n  [-2]}\n{2:^80 {(k^C6:c)(s=9)} [4(^83=Bo)(^84=bo@example.org)] }\n@$$}2}@\n";
        string path = Path.Combine(Path.GetTempPath(), $"m2p-{Guid.NewGuid():N}.mab");
        File.WriteAllText(path, text);
        try
        {
            var results = new MorkAddressBookReader().Read(new AddressBook { DisplayName = "Book", Path = path, Format = AddressBookFormat.ThunderbirdMab }).ToList();
            Assert.Equal(new[] { ("Anna", "new@example.com"), ("Cara", "cara@example.org") },
                results.Where(r => r.Contact is not null).Select(r => (r.Contact!.DisplayName!, r.Contact.Emails.Single())));
            Assert.Equal("Team", Assert.Single(results, r => r.Group is not null).Group!.Name);
        }
        finally { File.Delete(path); }
    }

    /// <summary>Mork writes the number of a row in capitals and a number in a cell in small letters, both hexadecimal.</summary>
    [Fact]
    public void AddressBook_NumbersAreHexadecimal()
    {
        const string text = "< <(a=c)> (80=ns:addrbk:db:row:scope:card:all)(81=ns:addrbk:db:row:scope:list:all)(83=DisplayName)(84=PrimaryEmail)(85=ListName)(87=LastModifiedDate)" +
            "(88=Address1)(89=Address2)(8A=Address4)(8B=Address3)(C5=ns:addrbk:db:table:kind:pab) >\n" +
            "{1:^80 {(k^C5:c)(s=9)} [1(^83=Anna)(^84=a@example.com)(^87=59123456)] [1A(^83=Bo)(^84=b@example.org)(^87=5f0a1b2c)] [1:^81(^85=Team)(^88=1)(^89=1a)(^8A=1b)] }\n";
        string path = Path.Combine(Path.GetTempPath(), $"m2p-{Guid.NewGuid():N}.mab");
        File.WriteAllText(path, text);
        try
        {
            var results = new MorkAddressBookReader().Read(new AddressBook { DisplayName = "Book", Path = path, Format = AddressBookFormat.ThunderbirdMab }).ToList();
            Assert.Equal(new DateTime?[] { new DateTime(2017, 5, 9, 21, 27, 50), new DateTime(2020, 7, 11, 20, 3, 56) }, results.Where(r => r.Contact is not null).Select(r => r.Contact!.ModifiedUtc));
            ContactReadResult team = Assert.Single(results, r => r.Group is not null);
            Assert.Equal(new[] { "Anna", "Bo" }, team.Group!.Members.Select(m => m.DisplayName));
            Assert.Equal("group-member-missing", Assert.Single(team.Warnings.Classified()).Code);   // 1b is in no row
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Read_TruncatedMabThrowingMorkFormatException_ReturnsSingleFailedBook_DoesNotThrow()
    {
        // A .mab truncated mid-construct: the tokenizer throws MorkFormatException
        // ("Unterminated '<' construct at end of input"). Before the fix this escaped
        // Read() and aborted the whole conversion; now it must degrade to one failed book.
        string path = Path.Combine(Path.GetTempPath(), $"m2p-trunc-{Guid.NewGuid():N}.mab");
        File.WriteAllText(path, "< (80=ns:msg:db:row:scope:cards:all)(81=DisplayName");
        try
        {
            var book = new AddressBook
            {
                DisplayName = "abook.mab",
                Path = path,
                Format = AddressBookFormat.ThunderbirdMab,
            };

            var results = new MorkAddressBookReader().Read(book).ToList();

            var failed = Assert.Single(results);
            Assert.False(failed.Success);
            Assert.Contains("abook.mab", failed.Source);
            // A degraded book must carry a usable reason, not a blank error.
            Assert.False(string.IsNullOrWhiteSpace(failed.Error));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Read_DeeplyNestedMab_ReturnsFailedBook_NotStackOverflow()
    {
        // Composition of #1 (reader catch) + #5 (depth ceiling): a pathologically deep .mab must
        // degrade to a single skipped book, never crash the process. 128 levels is past the
        // ceiling but will not actually overflow the stack on the red path.
        string path = Path.Combine(Path.GetTempPath(), $"m2p-deep-{Guid.NewGuid():N}.mab");
        File.WriteAllText(path, new string('<', 128) + new string('>', 128));
        try
        {
            var book = new AddressBook
            {
                DisplayName = "deep.mab",
                Path = path,
                Format = AddressBookFormat.ThunderbirdMab,
            };

            var results = new MorkAddressBookReader().Read(book).ToList();

            var failed = Assert.Single(results);
            Assert.False(failed.Success);
            Assert.Contains("deep.mab", failed.Source);
            Assert.False(string.IsNullOrWhiteSpace(failed.Error));
        }
        finally { File.Delete(path); }
    }
}
