// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using CsCheck;
using Mail2Pst.Core.Msf;
using Mail2Pst.Core.Reverse;
using Xunit;

namespace Mail2Pst.Property.Tests;

public class TagNameTests
{
    // Any Unicode text, and short names from a few letters, which collide often.
    private static readonly Gen<string> Name = Gen.OneOf(
        Gen.Int[1, 0x10FFFF].Where(c => c is < 0xD800 or > 0xDFFF).Array[1, 12].Select(a => string.Concat(a.Select(char.ConvertFromUtf32))),
        Gen.Char["aAbBcCmMtTgG_01 $"].Array[1, 8].Select(a => new string(a)));

    [Fact]
    public void Keys_GiveTheNamesBack() => Name.Array[1, 20].Sample(names =>
    {
        var table = new TagTable();
        var keys = names.Select(n => table.KeyFor(n)!).ToList();
        return keys.All(k => k.All(c => c is > ' ' and < (char)0x7F)) &&
            keys.Select(k => new DefaultMsfTagResolver().Resolve([k]).Single()).SequenceEqual(names) &&
            keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() == names.Distinct().Count();
    }, iter: 20_000);
}
