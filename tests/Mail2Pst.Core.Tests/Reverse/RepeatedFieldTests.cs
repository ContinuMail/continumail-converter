// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using Mail2Pst.Core.Parsing.Mime;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Reverse;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

/// <summary>A field that a mail should have once, and has twice. The PST has a place for the first one.</summary>
public class RepeatedFieldTests
{
    private const string Fields = "Subject: one\r\nDate: Tue, 23 Dec 2025 10:00:00 +0000\r\nMessage-ID: <1@example.com>\r\nX-Between: x\r\nSubject: =?utf-8?Q?tw=6F?=\r\n" +
        "Date: Wed, 24 Dec 2025 11:00:00 +0000\r\nMessage-ID: <2@example.com>\r\nReferences: <3@example.com>\r\nReferences: <4@example.com>\r\nIn-Reply-To: <3@example.com>\r\nIn-Reply-To: <5@example.com>\r\n";

    private static PstMailMessage Stored() => new("one", "a@example.com", [], new DateTimeOffset(2025, 12, 23, 10, 0, 0, TimeSpan.Zero), "<1@example.com>", "<3@example.com>", "<3@example.com>",
        "text", null, null, Fields, true, false, false, [], []);

    private static (string Text, List<string> Issues) Written(PstMailMessage mail)
    {
        using var stream = new MemoryStream();
        var issues = new List<string>();
        new MimeReconstructor(issues.Add).Reconstruct(mail).WriteTo(LineEnds.CrLf, stream);
        return (Encoding.UTF8.GetString(stream.ToArray()).Replace("\r\n", "\n"), issues);
    }

    [Fact]
    public void EveryOneOfThem_ComesBackInItsPlace()
    {
        var (text, issues) = Written(Stored());
        Assert.Contains(Fields.Replace("\r\n", "\n"), text, StringComparison.Ordinal);
        Assert.Empty(issues);
    }

    /// <summary>After an edit nobody knows what the second one is worth.</summary>
    [Fact]
    public void AfterAnEdit_OnlyTheNewValueIsThere()
    {
        var (text, issues) = Written(Stored() with { Subject = "edited" });
        Assert.Contains("Subject: edited\n", text, StringComparison.Ordinal);
        Assert.Equal(1, text.Split("Subject:").Length - 1);
        Assert.Equal(2, text.Split("Date:").Length - 1);
        Assert.Single(issues);
    }
}
