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
}
