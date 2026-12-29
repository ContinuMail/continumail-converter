// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using Mail2Pst.Core.Reporting;
using Xunit;

namespace Mail2Pst.Core.Tests.Reporting;

public class DamagedPstMessageTests
{
    private static string Text(Exception ex) => UserMessage.AboutPst(ex, UserMessage.ForError(ex, "Export failed."));

    [Fact]
    public void AnErrorWhileReading_NamesTheRepair()
    {
        foreach (Exception ex in new Exception[] { new ArgumentException("x"), new InvalidDataException("x"), new EndOfStreamException("x"), new global::PSTFileFormat.InvalidChecksumException() })
        {
            string text = Text(ex);
            Assert.StartsWith("Export failed. The PST file may be damaged.", text);
            Assert.Contains("scanpst.exe", text);
            Assert.EndsWith($"({ex.GetType().Name})", text);     // for a report to us
        }
    }

    [Fact]
    public void AnErrorWithAnotherCause_KeepsItsText()
    {
        foreach (Exception ex in new Exception[] { new UnauthorizedAccessException(), new FileNotFoundException(), new OutOfMemoryException(), new InvalidDataException("Our own text.").Shown() })
            Assert.Equal(UserMessage.ForError(ex, "Export failed."), Text(ex));
    }
}
