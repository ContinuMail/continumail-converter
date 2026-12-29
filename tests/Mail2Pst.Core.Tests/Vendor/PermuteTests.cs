// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Linq;
using System.Security.Cryptography;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Vendor;

public class PermuteTests
{
    [Fact]
    public void Every_byte_gets_the_code_of_the_table_and_comes_back()
    {
        byte[] all = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        byte[] coded = [.. all];
        PSTEncryptionUtils.CryptPermute(coded, coded.Length, true);
        Assert.Equal("9ba99036454c100f42d8c59b", Convert.ToHexStringLower(SHA256.HashData(coded))[..24]);     // of the first 256 numbers of the table in [MS-PST] 5.1
        PSTEncryptionUtils.CryptPermute(coded, coded.Length, false);
        Assert.Equal(all, coded);
    }

    [Fact]
    public void Only_the_named_length_is_coded_at_every_place()
    {
        for (int length = 0; length <= 40; length++)
        {
            byte[] data = Enumerable.Range(0, 48).Select(i => (byte)(i * 37 + length)).ToArray(), one = new byte[1], was = [.. data];
            PSTEncryptionUtils.CryptPermute(data, length, false);
            for (int i = 0; i < data.Length; i++)
            {
                one[0] = was[i];
                if (i < length) PSTEncryptionUtils.CryptPermute(one, 1, false);
                Assert.Equal(one[0], data[i]);
            }
        }
    }

    [Theory]
    [InlineData(bCryptMethodName.NDB_CRYPT_NONE)]
    [InlineData(bCryptMethodName.NDB_CRYPT_PERMUTE)]
    [InlineData(bCryptMethodName.NDB_CRYPT_CYCLIC)]
    public void A_block_is_written_with_its_data_coded_and_keeps_its_own(bCryptMethodName method)
    {
        foreach (int length in new[] { 0, 1, 7, 8, 47, 48, 49, 5000, DataBlock.MaximumDataLength })
        {
            byte[] data = Enumerable.Range(0, length).Select(i => (byte)(i * 37 + length)).ToArray(), was = [.. data];
            var block = new DataBlock(method) { Data = data, BlockID = new BlockID(4712) };
            byte[] bytes = block.GetBytes(64 * 300);
            Assert.Equal(was, data);
            Assert.Equal(block.GetEncodedData(), bytes[..length]);
            Assert.All(bytes[length..^16], b => Assert.Equal(0, b));
            Assert.Equal(was, new DataBlock(bytes, method).Data);
        }
    }
}
