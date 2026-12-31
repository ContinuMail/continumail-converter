// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

using Mail2Pst.Fuzz;
using Xunit;

namespace Mail2Pst.Integration.Tests.Harness;

/// <summary>A process that ends itself is reported by the one that started it.</summary>
[Collection("Alone")]
public sealed class FuzzGuardTests
{
    [Fact]
    public void Overflow_IsReported()
    {
        var (code, output) = Guard.Run(["guard", "60", "plant", "overflow"], TimeSpan.FromSeconds(90), FuzzReplayTests.Program);
        Assert.NotEqual(0, code);
        Assert.Contains("Stack overflow", output);
        Assert.Contains("ENDED", output);
    }

    [Fact]
    public void Hang_IsReportedWithItsInput()
    {
        var (code, output) = Guard.Run(["guard", "60", "plant", "hang"], TimeSpan.FromSeconds(90), FuzzReplayTests.Program);
        Assert.NotEqual(0, code);
        Assert.Contains("HANG planted", output);
    }

    [Fact]
    public void TimeLimit_EndsIt() => Assert.Equal(Guard.TimeCode, Guard.Run(["plant", "hang"], TimeSpan.FromSeconds(1), FuzzReplayTests.Program).Code);
}
