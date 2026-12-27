// SPDX-FileCopyrightText: 2026 Chris Thorp
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;
using Xunit;

namespace Mail2Pst.Core.Tests.Writing;

public class ReplyRecipientEntriesTests
{
    private static readonly byte[] OneOffProviderUid =
    {
        0x81, 0x2B, 0x1F, 0xA4, 0xBE, 0xA3, 0x10, 0x19, 0x9D, 0x6E, 0x00, 0xDD, 0x01, 0x0F, 0x54, 0x02,
    };

    // Independent reader for the structures under test: FLATENTRYLIST of one-off EntryIDs.
    private static List<(string Name, string Type, string Email)> Decode(byte[] flatEntryList)
    {
        var result = new List<(string, string, string)>();
        using var reader = new BinaryReader(new MemoryStream(flatEntryList));
        uint count = reader.ReadUInt32();
        uint size = reader.ReadUInt32();
        Assert.Equal(flatEntryList.Length - 8, (int)size);
        for (int i = 0; i < count; i++)
        {
            uint entrySize = reader.ReadUInt32();
            byte[] entry = reader.ReadBytes((int)entrySize);
            reader.ReadBytes((int)((4 - entrySize % 4) % 4));

            Assert.Equal(0u, BitConverter.ToUInt32(entry, 0));
            Assert.Equal(OneOffProviderUid, entry[4..20]);
            Assert.Equal(0, BitConverter.ToUInt16(entry, 20));
            Assert.Equal(0x8001, BitConverter.ToUInt16(entry, 22));
            string[] strings = Encoding.Unicode.GetString(entry, 24, entry.Length - 24).Split('\0');
            // Three null-terminated strings leave a trailing empty element after the last terminator.
            Assert.Equal(4, strings.Length);
            Assert.Equal(string.Empty, strings[3]);
            result.Add((strings[0], strings[1], strings[2]));
        }
        Assert.Equal(flatEntryList.Length, reader.BaseStream.Position);
        return result;
    }

    [Fact]
    public void BuildFlatEntryList_TwoAddresses_RoundTripsInOrder()
    {
        var addresses = new List<MailAddress>
        {
            new() { Name = "Support Desk", Email = "support@example.com" },
            new() { Email = "b@example.org" },
        };

        var decoded = Decode(ReplyRecipientEntries.BuildFlatEntryList(addresses));

        Assert.Equal(2, decoded.Count);
        Assert.Equal(("Support Desk", "SMTP", "support@example.com"), decoded[0]);
        // No display name: the address stands in for it, as Outlook does.
        Assert.Equal(("b@example.org", "SMTP", "b@example.org"), decoded[1]);
    }

    [Theory]
    [InlineData("a@example.com")]
    [InlineData("ab@example.com")]
    [InlineData("abc@example.com")]
    [InlineData("abcd@example.com")]
    public void BuildFlatEntryList_EveryEntryLength_IsPaddedToFourBytes(string email)
    {
        var addresses = new List<MailAddress> { new() { Name = "N", Email = email }, new() { Name = "Second", Email = "s@example.com" } };

        byte[] list = ReplyRecipientEntries.BuildFlatEntryList(addresses);

        Assert.Equal(0, list.Length % 4);
        Assert.Equal(email, Decode(list)[0].Email);
        Assert.Equal("s@example.com", Decode(list)[1].Email);
    }

    [Fact]
    public void BuildFlatEntryList_NonAsciiName_StoredAsUtf16()
    {
        var addresses = new List<MailAddress> { new() { Name = "Zoë Åström", Email = "zoe@example.com" } };

        Assert.Equal("Zoë Åström", Decode(ReplyRecipientEntries.BuildFlatEntryList(addresses))[0].Name);
    }

    [Fact]
    public void BuildNames_SemicolonInName_DoesNotSplitTheList()
    {
        var addresses = new List<MailAddress>
        {
            new() { Name = "Sales; EMEA", Email = "sales@example.com" },
            new() { Email = "b@example.org" },
        };

        Assert.Equal("Sales, EMEA; b@example.org", ReplyRecipientEntries.BuildNames(addresses));
    }

    [Fact]
    public void Usable_DropsOnlyThoseWithNeitherNameNorAddress()
    {
        var addresses = new List<MailAddress> { new() { Name = " ", Email = " " }, new() { Name = "Only a name", Email = "" }, new() { Email = "a@example.com" } };

        var usable = ReplyRecipientEntries.Usable(addresses);

        Assert.Equal(new[] { "Only a name", null }, usable.Select(a => a.Name));
    }
}
