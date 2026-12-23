// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using global::PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.PSTFileFormat;

/// <summary>The checksum of [MS-PST] 5.3 is computed with processor instructions where they exist. It must stay the same.</summary>
public class CrcTests
{
    // One bit at a time, straight from the polynomial, so that neither the tables nor the instructions can agree by mistake.
    private static uint Reference(uint crc, byte value)
    {
        crc ^= value;
        for (int bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320 : crc >> 1;
        return crc;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void EveryLength_GivesTheSameChecksum(int seed)
    {
        var data = new byte[8192];
        new Random(seed).NextBytes(data);
        if (seed == 2) Array.Fill(data, (byte)0xFF);
        uint expected = 0;
        for (int length = 0; length <= data.Length; length++)
        {
            if (length > 0) expected = Reference(expected, data[length - 1]);
            Assert.Equal((length, expected), (length, PSTCRCCalculation.ComputeCRC(data, length)));
            Assert.Equal((length, expected), (length, PSTCRCCalculation.ComputeCRCFromTables(data, length)));
        }
    }
}
