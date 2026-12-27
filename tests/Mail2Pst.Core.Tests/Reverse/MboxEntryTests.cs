// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.IO;
using System.Text;
using System.Threading;
using Mail2Pst.Core.Reverse;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

public class MboxEntryTests
{
    // The writer ends an entry with a line break of the kind that the first line of the mail has. The last line can have the other kind.
    [Theory]
    [InlineData("Subject: a\r\n\r\ntext\r\n", "\r\n")]
    [InlineData("Subject: a\n\ntext\n", "\n")]
    [InlineData("Subject: a\r\n\r\ntext\n", "\r\n")]
    [InlineData("Subject: a\n\ntext\r\n", "\n")]
    [InlineData("Subject: a\r\n\r\ntext\r\n\n", "\r\n")]
    [InlineData("Subject: a\r\n\r\n>From x\n", "\r\n")]
    public void The_blank_line_behind_a_mail_is_no_part_of_it(string mail, string end)
    {
        Assert.Equal(mail, Read("From - x\r\n" + mail.Replace(">From", ">>From") + end));
    }

    [Theory]
    [InlineData("From - x\r\nSubject: a\r\n\r\ntext\r\n")]
    [InlineData("From - x\r\nSubject: a\r\n\r\ntext\n")]
    [InlineData("From - x\r\nSubject: a\r\n\r\ntext\r\r\n")]
    [InlineData("From - x\r\nSubject: a\r\n\r\ntext")]
    public void Without_a_blank_line_the_next_mail_would_not_be_found(string entry) => Assert.Null(Read(entry));

    private static string? Read(string entry)
    {
        byte[] bytes = Encoding.Latin1.GetBytes(entry);
        using Stream? mail = MboxReadback.MboxEntry.Open(new MemoryStream(bytes, 0, bytes.Length, false, true), CancellationToken.None);
        if (mail is null) return null;
        using var reader = new StreamReader(mail, Encoding.Latin1);
        return reader.ReadToEnd();
    }
}
