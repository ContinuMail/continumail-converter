// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mail2Pst.Core.Parsing.Mime;
using Xunit;

namespace Mail2Pst.Core.Tests.Text;

public class WebEncodingsTests
{
    /// <summary>Old address books and saved searches ask by the name. 0xA1 is a quotation mark in the Greek set, and .NET has another letter there.</summary>
    [Theory]
    [InlineData("iso-8859-7")]
    [InlineData("greek")]
    [InlineData("iso-8859-8")]
    [InlineData("shift_jis")]
    [InlineData("euc-jp")]
    [InlineData("big5")]
    [InlineData("gb2312")]
    [InlineData("euc-kr")]
    [InlineData("macintosh")]
    [InlineData("iso-2022-jp")]
    public void A_name_gives_the_same_table_as_its_number(string name)
    {
        CodePages.Register();
        Encoding named = Encoding.GetEncoding(name);
        Assert.Equal(Encoding.GetEncoding(named.CodePage).GetType(), named.GetType());
    }

    [Fact]
    public void The_Greek_set_has_its_quotation_mark() { CodePages.Register(); Assert.Equal("\u2018", Encoding.GetEncoding("iso-8859-7").GetString([0xA1])); }

    // The number of letters and the hash are of what Thunderbird 162 and 153 ESR answered for each byte and each pair of
    // bytes, taken from their own decoder. In iso-2022-jp row 2A is left out: .NET reads half-width kana there.
    [Theory]
    [InlineData("ibm866", 128, "7ffc596cb77902c54b0e9dc3")]
    [InlineData("iso-8859-2", 96, "9faed8bdf02ca27fb9934f27")]
    [InlineData("iso-8859-3", 89, "cdda1737bad6c2bdda2fc532")]
    [InlineData("iso-8859-4", 96, "8aac2b53c7fde23ab635a8e9")]
    [InlineData("iso-8859-5", 96, "27960aff5f49db07d6cea80d")]
    [InlineData("iso-8859-6", 51, "f6d3a7287a6219198f2c0112")]
    [InlineData("iso-8859-7", 93, "13b07294c8219409f381595e")]
    [InlineData("iso-8859-8", 60, "1522e02d50825b64b7d33e09")]
    [InlineData("iso-8859-8-i", 60, "1522e02d50825b64b7d33e09")]
    [InlineData("iso-8859-10", 96, "b54a1f36ec38feee3d2aa3da")]
    [InlineData("iso-8859-13", 96, "cbb2f7755268853c22f25330")]
    [InlineData("iso-8859-14", 96, "0093c746a62f11e9e67ea157")]
    [InlineData("iso-8859-15", 96, "6319b7370a296a72fe6cdc97")]
    [InlineData("iso-8859-16", 96, "9bbf89a2b608c17cbf66877c")]
    [InlineData("koi8-r", 128, "f218618f4b7487d276ff8404")]
    [InlineData("koi8-u", 128, "986308ea82e552b76ff08988")]
    [InlineData("macintosh", 128, "d2a4c868abe68fcee9edccba")]
    [InlineData("windows-874", 97, "4ca796eaca1c06d7e3e2a546")]
    [InlineData("windows-1250", 123, "f40db595e7bf15fcaa24dfab")]
    [InlineData("windows-1251", 127, "bb621a62ac55efea953dfccf")]
    [InlineData("windows-1252", 123, "90291ab6faac4ee6ead034c6")]
    [InlineData("windows-1253", 111, "bdafc48b481bfcf8205af617")]
    [InlineData("windows-1254", 121, "57fdb6e981a2134ca591068c")]
    [InlineData("windows-1255", 106, "24b0f9efcf3086f222f1db19")]
    [InlineData("windows-1256", 128, "56ff3c6d002bdeddd0aacd92")]
    [InlineData("windows-1257", 116, "e4818f86b318ff61dd9734eb")]
    [InlineData("windows-1258", 119, "9e95ee6d5ce2c5c20ad3ce09")]
    [InlineData("x-mac-cyrillic", 128, "fb5cd9f7e27be9f48cba2837")]
    [InlineData("tis-620", 97, "4ca796eaca1c06d7e3e2a546")]
    [InlineData("iso-8859-11", 97, "4ca796eaca1c06d7e3e2a546")]
    [InlineData("gbk", 23941, "9c6bb15a5f2705b09a815e7a")]
    [InlineData("gb18030", 23941, "9c6bb15a5f2705b09a815e7a")]
    [InlineData("gb2312", 23941, "9c6bb15a5f2705b09a815e7a")]
    [InlineData("big5", 18594, "9568ea5adde536abf3cdf37b")]
    [InlineData("big5-hkscs", 18594, "9568ea5adde536abf3cdf37b")]
    [InlineData("euc-jp", 7399, "0c725c351b0993cd06ec355f")]
    [InlineData("shift_jis", 17668, "cafa4d5e4c3c4500a28a5fba")]
    [InlineData("euc-kr", 17048, "df8846376e2b5798b923e887")]
    [InlineData("ks_c_5601-1987", 17048, "df8846376e2b5798b923e887")]
    [InlineData("euc-jp/3", 6067, "0d67ef47e50428d5500a3ef1")]
    [InlineData("iso-2022-jp", 7336, "6be4c166e3bb246b56f4edc2")]
    public void EveryByteAndPair_IsTheLetterThatThunderbirdShows(string charset, int letters, string hash)
    {
        Encoding encoding = TextDecoder.EncodingOf(charset.Split('/')[0])!;
        string[] read = Codes(charset).Select(b => charset == "iso-2022-jp" && b[3] == 0x2A ? "" : TextDecoder.Strict(b, encoding) ?? "").ToArray();
        Assert.Equal(letters, read.Count(l => l.Length > 0));
        Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(read.Select(l => l + "\n"))))).ToLowerInvariant()[..24]);
    }

    private static IEnumerable<byte[]> Codes(string charset)
    {
        if (charset is "euc-jp/3" or "iso-2022-jp")
        {
            for (int i = 0x21; i < 0x7F; i++)
                for (int j = 0x21; j < 0x7F; j++)
                    yield return charset == "iso-2022-jp" ? [0x1B, (byte)'$', (byte)'B', (byte)i, (byte)j, 0x1B, (byte)'(', (byte)'B'] : [0x8F, (byte)(i | 0x80), (byte)(j | 0x80)];
            yield break;
        }
        for (int i = 0x80; i < 0x100; i++) yield return [(byte)i];
        if (charset is not ("gbk" or "gb18030" or "gb2312" or "big5" or "big5-hkscs" or "euc-jp" or "shift_jis" or "euc-kr" or "ks_c_5601-1987")) yield break;
        for (int i = 0x81; i < 0xFF; i++)
            for (int j = 0x40; j < 0xFF; j++) yield return [(byte)i, (byte)j];
    }

    [Theory]
    [InlineData("big5", "A4A4C6E741C6E8C7F3")]
    [InlineData("euc-kr", "8141B0A141C8FE")]
    [InlineData("gb18030", "D6D081308130418130813184318236")]
    [InlineData("euc-jp", "A4A28FB0A141ADF08EB1")]
    [InlineData("shift_jis", "82A0879041B1")]
    [InlineData("iso-8859-16", "A441A6")]
    [InlineData("iso-2022-jp", "411B2442467C2D704B5C7C7B1B284242431B2849311B2842")]
    public void TextInPieces_ReadsTheSame(string charset, string hex)
    {
        byte[] bytes = Convert.FromHexString(hex);
        Encoding encoding = TextDecoder.EncodingOf(charset)!;
        string whole = encoding.GetString(bytes);
        Assert.DoesNotContain('\uFFFD', whole);
        Assert.Equal(whole.Length, encoding.GetCharCount(bytes));
        Decoder decoder = encoding.GetDecoder();
        var text = new StringBuilder();
        for (int i = 0; i < bytes.Length; i++)
        {
            var chars = new char[encoding.GetMaxCharCount(1)];
            text.Append(chars, 0, decoder.GetChars(bytes, i, 1, chars, 0, flush: i == bytes.Length - 1));
        }
        Assert.Equal(whole, text.ToString());
        // As the mail parser does it: little room for the letters, and an empty piece at the end.
        decoder = encoding.GetDecoder();
        text.Clear();
        var room = new char[2];
        for (int at = 0; at < bytes.Length;)
        {
            decoder.Convert(bytes, at, Math.Min(3, bytes.Length - at), room, 0, 2, false, out int read, out int written, out _);
            text.Append(room, 0, written);
            at += read;
        }
        decoder.Convert(bytes, 0, 0, room, 0, 2, true, out _, out int rest, out bool done);
        Assert.True(done);
        Assert.Equal(whole, text.Append(room, 0, rest).ToString());
        using var reader = new StreamReader(new MemoryStream(bytes), encoding, false, 128);
        Assert.Equal(whole, reader.ReadToEnd());
    }

    // What Thunderbird 162 makes of damaged text: a letter of ASCII after half a letter stays.
    [Theory]
    [InlineData("big5", "A4A4FF41", "\u4E2D\uFFFDA")]
    [InlineData("big5", "A441A4", "\u4E59\uFFFD")]
    [InlineData("big5", "A43CA4A4", "\uFFFD<\u4E2D")]
    [InlineData("euc-kr", "B0A1C93C", "\uAC00\uFFFD<")]
    [InlineData("gb18030", "D6D0813081", "\u4E2D\uFFFD")]
    [InlineData("gb18030", "D6D0813041", "\u4E2D\uFFFD0A")]
    [InlineData("gb18030", "813081FF41", "\uFFFD0\uFFFDA")]
    [InlineData("euc-jp", "A4A28FA2", "\u3042\uFFFD")]
    [InlineData("euc-jp", "A4A28FA23C", "\u3042\uFFFD<")]
    [InlineData("shift_jis", "82A0A0", "\u3042\uFFFD")]
    public void DamagedText_KeepsWhatFollows(string charset, string hex, string expected) =>
        Assert.Equal(expected, TextDecoder.EncodingOf(charset)!.GetString(Convert.FromHexString(hex)));

    [Theory]
    [InlineData("x-mac-roman", 10000)]
    [InlineData("ISO8859-10", 28600)]
    [InlineData("windows-31j", 932)]
    [InlineData("iso-8859-16", 28606)]
    [InlineData("iso88592", 28592)]
    [InlineData("x-cp1252", 1252)]
    public void NamesThatThunderbirdKnows_AreKnown(string name, int page) => Assert.Equal(page, TextDecoder.EncodingOf(name)?.CodePage);

    [Fact]
    public void Writing_StaysAsItWas()
    {
        Assert.Equal("A4A4", Convert.ToHexString(Encoding.GetEncoding(950).GetBytes("\u4E2D")));
        Assert.Equal("A4", Convert.ToHexString(Encoding.GetEncoding(28606).GetBytes("\u20AC")));
        Assert.Throws<EncoderFallbackException>(() => Encoding.GetEncoding(28606, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetBytes("\u4E2D"));
    }
}
