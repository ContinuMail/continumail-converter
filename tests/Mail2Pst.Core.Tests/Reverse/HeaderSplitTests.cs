// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Reverse;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

public class HeaderSplitTests
{
    // The first form of it, which is slow and easy to read.
    private static List<(string Name, string Value)> Plain(string? block, bool odd)
    {
        var fields = new List<(string Name, StringBuilder Value)>();
        foreach (string line in Regex.Split((block ?? "").TrimStart('\r', '\n'), "\r\n|\r|\n"))
        {
            if (line.Length == 0) { if (fields.Count > 0) break; continue; }
            if (line[0] is ' ' or '\t') { if (fields.Count > 0) fields[^1].Value.Append(' ').Append(line); continue; }
            if (odd && fields.Count == 0 && line.StartsWith("Microsoft Mail Internet Headers", StringComparison.OrdinalIgnoreCase)) continue;
            Match m = Regex.Match(line, @"^([!-9;-~]+)[ \t]*:");
            fields.Add(m.Success ? (m.Groups[1].Value, new StringBuilder(line, m.Length, line.Length - m.Length, 0)) : ("", new StringBuilder(line)));
        }
        fields.RemoveAll(f => f.Name.Length == 0 != odd);
        return fields.ConvertAll(f => (f.Name, Regex.Replace(f.Value.ToString(), @"\s+", " ").Trim()));
    }

    [Fact]
    public void Any_block_is_split_as_by_the_plain_form()
    {
        string[] pieces = ["\r\n", "\r\n", "\r\n", "\n", "\r", " ", "\t", ":", "To", "to", "Content-Type", "X-A", ": ", "a", "b c", "  ", "\u00A0", "\u0085", "\u2028", "\u00E6", "~", "!", "\0", "\x7F", "\f", "Microsoft Mail Internet Headers Version 2.0"];
        var random = new Random(7);
        int found = 0;
        for (int i = 0; i < 60_000; i++)
        {
            string block = string.Concat(Enumerable.Range(0, random.Next(1, 30)).Select(_ => pieces[random.Next(pieces.Length)]));
            foreach (bool odd in new[] { false, true }) Assert.Equal(Plain(block, odd), MailComparison.Split(block, odd));
            var one = Plain(block, false).Where(f => f.Name.Equals("TO", StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.Equal(one, MailComparison.Split(block, only: "TO"));
            found += one.Count;
        }
        Assert.True(found > 1000, $"{found}");
        Assert.Empty(MailComparison.Split(null));
        Assert.Empty(MailComparison.Split(""));
    }
}
