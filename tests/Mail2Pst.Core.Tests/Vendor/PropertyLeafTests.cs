// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Vendor;

/// <summary>The properties of an item, set, changed and removed in any order.</summary>
public class PropertyLeafTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"m2p-props-{Guid.NewGuid():N}.pst");
    private readonly PSTFile _file;

    public PropertyLeafTests()
    {
        PSTFile.CreateEmptyStore(_path);
        _file = new PSTFile(_path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        _file.BeginSavingChanges();
    }

    public void Dispose() { _file.CloseFile(); File.Delete(_path); }

    // The hashes are of the version before the leaf was changed in place. 60 is a mail, 1500 needs an index above several leaves.
    [Theory]
    [InlineData(1, "341186D10C69296B")]
    [InlineData(60, "51EB3DEAD0A3BA62")]
    [InlineData(1500, "E4BC8F71FA686F03")]
    public void The_bytes_are_those_of_a_leaf_that_is_written_whole(int ids, string expected)
    {
        PropertyContext properties = PropertyContext.CreateNewPropertyContext(_file);
        var values = new SortedDictionary<ushort, object>();
        var random = new Random(7);
        for (int step = 0; step < 40 + 4 * ids; step++)
        {
            ushort id = (ushort)(0x1000 + 3 * random.Next(ids));
            int number = random.Next();
            if (random.Next(5) == 0) { properties.RemoveProperty((PropertyID)id); values.Remove(id); }
            else if (id % 2 == 0) { properties.SetInt32Property((PropertyID)id, number); values[id] = number; }
            else { string text = new('x', number % 40); properties.SetStringProperty((PropertyID)id, text); values[id] = text; }
            if (step % 50 == 0) properties.FlushToDataTree();
        }
        properties.FlushToDataTree();
        byte[] bytes = properties.DataTree.GetData();

        // As it is in the file, and not as it is in memory.
        var stored = new PropertyContext(new HeapOnNode(properties.DataTree), null!);
        if (values.Count > 0) Assert.Equal(values.Keys, stored.GetAllProperties().Select(r => (ushort)r.wPropId));
        foreach ((ushort id, object value) in values)
            Assert.Equal(value, value is int ? stored.GetInt32Property((PropertyID)id) : stored.GetStringProperty((PropertyID)id));
        Assert.Equal(expected, Convert.ToHexString(SHA256.HashData(bytes))[..16]);
    }

    [Fact]
    public void Changing_a_property_does_not_write_the_others_again()
    {
        PropertyContext properties = PropertyContext.CreateNewPropertyContext(_file);
        for (int i = 0; i < 100; i++) properties.SetInt32Property((PropertyID)(0x1000 + i), i);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) properties.SetInt32Property((PropertyID)(0x1000 + i), -i);
        long each = (GC.GetAllocatedBytesForCurrentThread() - before) / 100;
        Assert.True(each < 5_000, $"{each} bytes for each change");
    }

    // 100 is one leaf, 1000 has an index above.
    [Theory]
    [InlineData(100)]
    [InlineData(1000)]
    public void A_property_is_found_by_its_ID(int count)
    {
        PropertyContext properties = PropertyContext.CreateNewPropertyContext(_file);
        Assert.Null(properties.GetRecordByPropertyID((PropertyID)0x1000));
        for (int i = 0; i < count; i++) properties.SetInt32Property((PropertyID)(0x1000 + 2 * i), i);
        for (int i = 0; i < count; i++)
        {
            Assert.Equal(i, properties.GetInt32Property((PropertyID)(0x1000 + 2 * i)));
            Assert.Null(properties.GetRecordByPropertyID((PropertyID)(0x1001 + 2 * i)));
        }
        Assert.Null(properties.GetRecordByPropertyID((PropertyID)0x0FFF));
        Assert.Same(properties.GetRecordByPropertyID((PropertyID)0x1010), properties.GetRecordByPropertyID((PropertyID)0x1010));
    }

    [Fact]
    public void Looking_for_a_property_makes_nothing()
    {
        PropertyContext properties = PropertyContext.CreateNewPropertyContext(_file);
        for (int i = 0; i < 60; i++) properties.SetInt32Property((PropertyID)(0x1000 + i), i);
        properties.GetRecordByPropertyID((PropertyID)0x1000);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 80; i++) properties.GetRecordByPropertyID((PropertyID)(0x1000 + i));
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
