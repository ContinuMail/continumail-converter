// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using Mail2Pst.Core.Reporting;
using Xunit;

namespace Mail2Pst.Core.Tests.Reporting;

public sealed class ReportFilesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void Write_UsesTheFirstNumberFreeForBothFiles()
    {
        string path = Path.Combine(_dir, "report");
        Directory.CreateDirectory(path + ".json");
        File.WriteAllText(path + "-2.txt", "original");
        Assert.Equal(path + "-3.json", ReportFiles.Write(path, "json", "text"));
        Assert.Equal("json", File.ReadAllText(path + "-3.json"));
        Assert.Equal("text", File.ReadAllText(path + "-3.txt"));
        Assert.Equal("original", File.ReadAllText(path + "-2.txt"));
        Assert.False(File.Exists(path + "-2.json"));
    }

    [Fact]
    public void Write_ThatCannotSucceed_FailsInsteadOfTryingForever() =>
        Assert.ThrowsAny<IOException>(() => ReportFiles.Write(Path.Combine(_dir, "missing", "report"), "json", "text"));
}
