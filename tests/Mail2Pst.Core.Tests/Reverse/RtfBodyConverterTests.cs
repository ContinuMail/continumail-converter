// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Text;
using Mail2Pst.Core.Reverse;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

public class RtfBodyConverterTests
{
    // [MS-OXRTFCP] 3.1.1: "{\rtf1\ansi\ansicpg1252\pard hello world}\r\n", compressed.
    private static readonly byte[] SpecSample = Convert.FromHexString(
        "2d0000002b0000004c5a4675f1c5c7a703000a0072637067313235423" +
        "20af32068656c090020627705b06c647d0a800fa0");

    // Compressed RTF can also store the document uncompressed ("MELA"), with no checksum.
    private static byte[] Uncompressed(string rtf)
    {
        byte[] body = Encoding.Latin1.GetBytes(rtf);
        var data = new byte[16 + body.Length];
        BitConverter.GetBytes(body.Length + 12).CopyTo(data, 0);
        BitConverter.GetBytes(body.Length).CopyTo(data, 4);
        Encoding.ASCII.GetBytes("MELA").CopyTo(data, 8);
        body.CopyTo(data, 16);
        return data;
    }

    [Fact]
    public void CompressedRtf_ConvertsToTextAndApproximateHtml()
    {
        var warnings = new List<string>();
        var body = RtfBodyConverter.Convert(SpecSample, warnings.Add);
        Assert.NotNull(body);
        Assert.Contains("hello world", body!.Plain);
        Assert.Contains("hello world", body.Html);
        Assert.False(body.Encapsulated);
    }

    [Fact]
    public void WrongChecksum_IsReportedAndTheTextIsKept()
    {
        byte[] damaged = [.. SpecSample];
        damaged[12] ^= 1;
        var warnings = new List<string>();
        Assert.Contains("hello world", RtfBodyConverter.Convert(damaged, warnings.Add)!.Plain);
        Assert.Contains("checksum", Assert.Single(warnings));
    }

    [Fact]
    public void EncapsulatedHtml_IsRecoveredExactly()
    {
        string rtf = @"{\rtf1\ansi\ansicpg1252\fromhtml1 \deff0{\fonttbl{\f0\fswiss Arial;}}" +
            @"{\*\htmltag19 <html>}{\*\htmltag50 <body>}\htmlrtf {\htmlrtf0 " +
            @"{\*\htmltag64 <p>}Caf\'e9 <b>{\*\htmltag84 &lt;}x{\*\htmltag58 </p>}" +
            @"{\*\htmltag58 </body>}{\*\htmltag27 </html>}}";
        var body = RtfBodyConverter.Convert(Uncompressed(rtf), null);
        Assert.NotNull(body);
        Assert.True(body!.Encapsulated);
        Assert.Contains("<p>Café", body.Html);
        Assert.Contains("&lt;x</p>", body.Html);
        Assert.Null(body.Plain);
    }

    [Theory]
    [InlineData(new byte[] { 1, 2, 3 })]
    [InlineData(new byte[0])]
    public void InvalidData_ReturnsNull(byte[] data)
    {
        var warnings = new List<string>();
        Assert.Null(RtfBodyConverter.Convert(data, warnings.Add));
    }
}
