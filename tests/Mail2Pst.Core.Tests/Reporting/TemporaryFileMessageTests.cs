// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Xunit;

namespace Mail2Pst.Core.Tests.Reporting;

/// <summary>What the user reads when a temporary file could not be written. The reason is only named when it is known.</summary>
public class TemporaryFileMessageTests
{
    private static Exception[] Both(Exception cause) => [new RawMessageSpillException("x", cause), new AttachmentSpillException(cause)];

    // Each system has its own numbers for a full disk and for a used up quota.
    private static readonly int[] Full = OperatingSystem.IsWindows() ? [unchecked((int)0x80070070), unchecked((int)0x80070027)] : OperatingSystem.IsMacOS() ? [28, 69] : [28, 122];

    [Fact]
    public void AFullDisk_IsNamed()
    {
        foreach (Exception ex in Full.SelectMany(code => Both(new IOException("C:\\Users\\Anna", code))))
        {
            string import = UserMessage.ForError(ex, "Conversion failed.");
            Assert.Equal("Conversion failed. A temporary file could not be written, because the disk with the folder for temporary files is full. Your mail files were not changed. Free some space there and try again.", import);
            Assert.Equal("Export failed. A temporary file could not be written, because the disk with the folder for temporary files is full. Your PST file was not changed. Free some space there and try again.",
                UserMessage.AboutPst(ex, UserMessage.ForError(ex, "Export failed.")));
        }
    }

    [Fact]
    public void AnyOtherCause_IsNotCalledAFullDisk()
    {
        foreach (Exception ex in new Exception[] { new UnauthorizedAccessException("C:\\Users\\Anna"), new DirectoryNotFoundException("C:\\Users\\Anna"), new IOException("C:\\Users\\Anna"), new IOException("x", unchecked((int)0x80070020)) }.SelectMany(Both))
        {
            Assert.Equal("Conversion failed. A temporary file could not be written or read. Your mail files were not changed. Check the folder for temporary files and try again.", UserMessage.ForError(ex, "Conversion failed."));
            Assert.Equal("Export failed. A temporary file could not be written or read. Your PST file was not changed. Check the folder for temporary files and try again.",
                UserMessage.AboutPst(ex, UserMessage.ForError(ex, "Export failed.")));
        }
    }

    [Fact]
    public void ADamagedFile_IsNamed()
    {
        var ex = new RawMessageSpillException("x") { Damaged = true };
        Assert.Equal("Conversion failed. A temporary file on this computer was damaged while it was in use. Your mail files were not changed. Check the disk that has the folder for temporary files, and try again.", UserMessage.ForError(ex, "Conversion failed."));
        Assert.Equal("Export failed. A temporary file on this computer was damaged while it was in use. Your PST file was not changed. Check the disk that has the folder for temporary files, and try again.",
            UserMessage.AboutPst(ex, UserMessage.ForError(ex, "Export failed.")));
        Assert.False(MimeReconstructor.IsDamage(ex));
    }

    [Fact]
    public void ATextOfOurOwn_Stays()
    {
        foreach (Exception ex in Both(new IOException("x", Full[0]))) Assert.Equal(ex.Message, UserMessage.AboutPst(ex.Shown(), UserMessage.ForError(ex, "Export failed.")));
    }

    [Fact]
    public void ItIsNoDamageOfThePst()
    {
        foreach (Exception ex in Both(new IOException("x"))) Assert.False(MimeReconstructor.IsDamage(ex));
        Assert.True(MimeReconstructor.IsDamage(new InvalidDataException("x")));
        Assert.True(MimeReconstructor.IsDamage(new EndOfStreamException("x")));
    }
}
