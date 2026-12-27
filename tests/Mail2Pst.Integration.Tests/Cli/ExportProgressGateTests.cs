// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using Mail2Pst.Cli;
using Mail2Pst.Core.Reverse;
using Xunit;

namespace Mail2Pst.Integration.Tests.Cli;

public class ExportProgressGateTests
{
    [Fact]
    public void PassesFirstTickFolderChangesAndOneTickPerInterval()
    {
        long now = 0;
        var gate = new ExportProgressGate(TimeSpan.FromMilliseconds(100), () => now);
        Assert.True(gate.ShouldEmit(new ExportProgress(1, "Inbox")));
        now = 50;
        Assert.False(gate.ShouldEmit(new ExportProgress(2, "Inbox")));
        Assert.True(gate.ShouldEmit(new ExportProgress(3, "Sent")));
        now = 149;
        Assert.False(gate.ShouldEmit(new ExportProgress(4, "Sent")));
        now = 150;
        Assert.True(gate.ShouldEmit(new ExportProgress(5, "Sent")));
    }
}
