// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Reverse;
using MimeKit;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

public class StoredHeaderLinesTests
{
    /// <summary>A value is taken from the block as it stands when all its lines end in CRLF, and is put together when they do not. Both give the same fields.</summary>
    [Fact]
    public void Line_ends_make_no_difference()
    {
        string[] pieces = ["\r\n", "\r\n", "\r\n", "\r\n ", "\r\n\t", "\r\n \t\r\n", " ", "\t", ":", ": ", "To: ", "\r\nTo: ", "\r\nContent-Type: ", "\r\nContent-Transfer-Encoding:", "\r\nX-A:", "a", "b c", "\u00E6", "\u0085", "\u2028", "Microsoft Mail Internet Headers Version 2.0"];
        var random = new Random(11);
        int several = 0;
        for (int i = 0; i < 30_000; i++)
        {
            string block = string.Concat(Enumerable.Range(0, random.Next(1, 25)).Select(_ => pieces[random.Next(pieces.Length)]));
            var bodies = new[] { new List<(string, string)>(), [], [] };
            var all = new[] { block, block.Replace("\r\n", "\n"), block.Replace("\r\n", "\r") }.Select((text, n) =>
            {
                List<Header> fields = StoredHeaders.Parse(text, out int unreadable, bodies[n]);
                return (unreadable, string.Join("|", fields.Select(f => Convert.ToHexString(f.RawField) + "=" + Convert.ToHexString(f.RawValue))));
            }).ToList();
            Assert.Equal(all[1], all[0]);
            Assert.Equal(all[1], all[2]);
            Assert.Equal(bodies[1], bodies[0]);
            Assert.Equal(bodies[1], bodies[2]);
            if (bodies[0].Count > 0 && bodies[0].Exists(b => b.Item2.Contains("\r\n "))) several++;
        }
        Assert.True(several > 500, $"{several}");
    }
}
