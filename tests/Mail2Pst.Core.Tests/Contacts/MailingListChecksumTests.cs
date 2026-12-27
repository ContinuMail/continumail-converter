// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Linq;
using System.Text;
using Mail2Pst.Core.Writing;
using Xunit;

namespace Mail2Pst.Core.Tests.Contacts;

/// <summary>
/// The readback computes the checksum of a mailing list with the same method as the writer, so it cannot see a wrong
/// one. Outlook then ignores the members. The expected value is from zlib: crc32(b"123456789", 0xFFFFFFFF) ^ 0xFFFFFFFF.
/// </summary>
public class MailingListChecksumTests
{
    [Fact]
    public void Checksum_StartsWithZero_AndIsNotInverted()
    {
        byte[] text = Encoding.ASCII.GetBytes("123456789");
        Assert.Equal(0x2DFD2D88, ContactWriter.Checksum([text]));
        Assert.Equal(0x2DFD2D88, ContactWriter.Checksum([text[..4], text[4..]]));      // over all members together
        Assert.Equal(0, ContactWriter.Checksum(Enumerable.Empty<byte[]>()));
    }
}
