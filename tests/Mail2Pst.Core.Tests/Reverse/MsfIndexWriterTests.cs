// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Mork;
using Mail2Pst.Core.Msf;
using Mail2Pst.Core.Reverse;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

public class MsfIndexWriterTests
{
    private static MorkRow Info(string name)
    {
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(file, MsfIndexWriter.Build(name));
            MorkDocument index = MorkReader.ParseSharedReadWrite(file);
            Assert.Empty(MsfMessageReader.Read(index).Messages);
            Assert.True(index.TryGetSingleTable("ns:msg:db:row:scope:dbfolderinfo:all", "ns:msg:db:table:kind:dbfolderinfo", out MorkTable table));
            return Assert.Single(table.Rows.Values);
        }
        finally { File.Delete(file); }
    }

    // All of these were shown by Thunderbird 162 with their mail.
    [Theory]
    [InlineData("C#")]
    [InlineData("a;b")]
    [InlineData("nnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnnn")]
    [InlineData("Møde: 2026/Q1")]
    [InlineData("日本語 – çà")]
    [InlineData("x\\y)$z (a=b) <c>")]
    [InlineData("📁 ok")]
    [InlineData("  two  spaces ")]
    [InlineData("a\nb\tc")]
    [InlineData("100%41")]
    [InlineData("Kunde <a@example.com>")]
    public void Index_IsReadBackByOurMorkReader(string name)
    {
        Assert.True(Info(name).TryGetCell("folderName", out string found));
        Assert.Equal(name, found);
    }

    /// <summary>An index that seems to be up to date and lists no mail makes the folder look empty.</summary>
    [Fact]
    public void Index_AlwaysAsksForARebuild()
    {
        MorkRow info = Info("C#");
        Assert.Equal("1", info.Cells["forceReparse"]);
        Assert.Equal("0", info.Cells["folderSize"]);
        Assert.Equal("0", info.Cells["folderDate"]);
    }

    [Fact]
    public void Index_IsPlainAscii() => Assert.DoesNotContain(MsfIndexWriter.Build("Ærø 📁"), b => b > 0x7E);
}
