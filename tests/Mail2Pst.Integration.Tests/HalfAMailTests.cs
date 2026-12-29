// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Xunit;

namespace Mail2Pst.Integration.Tests;

/// <summary>The end of a mail can be gone while what is left looks whole. The index of Thunderbird knows how long it was.</summary>
public sealed class HalfAMailTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mail2pst-half-").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private const string FromLine = "From - Mon Jan 05 10:15:00 2026\r\n";

    private static string Mail(int id) =>
        $"X-Mozilla-Status: 0001\r\nX-Mozilla-Status2: 00000000\r\nFrom: a@example.com\r\nTo: b@example.com\r\nSubject: Letter {id}\r\nMessage-ID: <{id}@example.com>\r\n" +
        "Date: Mon, 05 Jan 2026 10:00:00 +0000\r\nContent-Type: text/plain\r\n\r\n" + string.Concat(Enumerable.Range(0, 100).Select(i => $"Line {i} of the letter\r\n"));

    /// <param name="Size">What the index says about the length on the server or in the file. Null when it says nothing.</param>
    private sealed record Row(int Id, long Place, long? Size, long? OnDisk = null, string Flags = "1", string? Name = null);

    private static string Index(params Row[] rows)
    {
        static string Hex(long? value) => value?.ToString("x", CultureInfo.InvariantCulture) ?? "";
        return "< <(a=c)> (80=ns:msg:db:row:scope:msgs:all)(96=ns:msg:db:table:kind:msgs)(88=flags)(89=message-id)(8A=size)(8B=storeToken)(8C=offlineMsgSize) >\n{1:^80 {(k^96:c)} "
            + string.Concat(rows.Select(r => $"[{r.Id:X}(^88={r.Flags})(^89={r.Id}@example.com)(^8B={r.Name ?? r.Place.ToString(CultureInfo.InvariantCulture)})"
                + (r.Size is null ? "" : $"(^8A={Hex(r.Size)})") + (r.OnDisk is null ? "" : $"(^8C={Hex(r.OnDisk)})") + "]")) + " }";
    }

    private int Damaged(string type, string path, string index)
    {
        string msf = Path.Combine(_root, "index.msf");
        File.WriteAllText(msf, index);
        var config = new ConversionConfig { Outputs = { new OutputGroupConfig { Name = "Out", Sources = { new SourceConfig { Path = path, Type = type, MsfPath = msf } } } } };
        ConversionReport report = new ConversionRunner().Run(config, Directory.CreateDirectory(Path.Combine(_root, "out")).FullName);
        Assert.Equal(0, report.Skipped.Count);
        return report.Warnings.Count(w => w.Code == "source-data-damaged");
    }

    private int DamagedInFile(string text, params Row[] rows)
    {
        string path = Path.Combine(_root, "Letters");
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes(text));
        return Damaged("mbox", path, Index(rows));
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(36)]        // shorter than the line that begins a mail, so older versions of Thunderbird could mean the same by it
    public void The_last_mail_that_lost_its_end_is_named(int lost)
    {
        string mail = Mail(1);
        Assert.Equal(1, DamagedInFile(FromLine + mail[..^lost], new Row(1, 0, mail.Length)));
    }

    [Fact]
    public void A_mail_that_lost_its_end_before_another_one_is_named()
    {
        string first = FromLine + Mail(1)[..1000] + "\r\n\r\n";
        Assert.Equal(1, DamagedInFile(first + FromLine + Mail(2) + "\r\n", new Row(1, 0, Mail(1).Length), new Row(2, first.Length, Mail(2).Length)));
    }

    [Fact]
    public void A_mail_of_a_mail_server_that_lost_its_end_is_named()
    {
        string mail = Mail(1);
        Assert.Equal(1, DamagedInFile(FromLine + mail[..1000], new Row(1, 0, mail.Length - 60, mail.Length, "81")));
    }

    [Theory]
    [InlineData("\r\n", 0)]
    [InlineData("", 0)]
    [InlineData("\r\n\r\n", 0)]
    [InlineData("\r\n", 33)]     // older versions of Thunderbird count the line that begins the mail
    public void A_whole_mail_is_not_named(string after, int more) =>
        Assert.Equal(0, DamagedInFile(FromLine + Mail(1) + after, new Row(1, 0, Mail(1).Length + more)));

    [Fact]
    public void The_size_that_a_mail_server_announced_proves_nothing() =>     // some servers only estimate it
        Assert.Equal(0, DamagedInFile(FromLine + Mail(1), new Row(1, 0, Mail(1).Length + 5000, null, "81"), new Row(2, 999999, null)));

    [Fact]
    public void The_size_in_the_file_counts_and_not_the_one_of_the_mail_server() =>
        Assert.Equal(0, DamagedInFile(FromLine + Mail(1), new Row(1, 0, Mail(1).Length + 5000, Mail(1).Length, "81")));

    [Fact]
    public void A_row_for_another_place_proves_nothing() =>
        Assert.Equal(0, DamagedInFile(FromLine + Mail(1), new Row(1, 70000, Mail(1).Length + 5000)));

    [Fact]
    public void A_mail_whose_line_ends_were_changed_is_whole() =>
        Assert.Equal(0, DamagedInFile((FromLine + Mail(1)).Replace("\r\n", "\n"), new Row(1, 0, Mail(1).Length)));

    [Fact]
    public void Behind_the_first_mail_the_place_proves_that_the_line_ends_are_the_same()
    {
        string first = (FromLine + Mail(1) + "\r\n").Replace("\r\n", "\n"), second = Mail(2).Replace("\r\n", "\n");
        Assert.Equal(1, DamagedInFile(first + (FromLine.Replace("\r\n", "\n")) + second[..^90], new Row(1, 0, Mail(1).Replace("\r\n", "\n").Length), new Row(2, first.Length, second.Length)));
    }

    [Theory]
    [InlineData(1000, 1)]
    [InlineData(0, 0)]
    public void A_mail_in_a_file_of_its_own_is_compared_too(int lost, int named)
    {
        string folder = Path.Combine(_root, "Maildir"), mail = Mail(1);
        Directory.CreateDirectory(Path.Combine(folder, "cur"));
        Directory.CreateDirectory(Path.Combine(folder, "tmp"));
        File.WriteAllText(Path.Combine(folder, "cur", "1700000000.a.eml"), mail[..^lost]);
        Assert.Equal(named, Damaged(MaildirStore.Type, folder, Index(new Row(1, 0, mail.Length, null, "1", "1700000000.a.eml"))));
    }

    [Fact]
    public void A_mail_that_is_known_to_be_broken_is_named_once()
    {
        string mail = Mail(1).Replace("Content-Type: text/plain\r\n", "MIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=b\r\n").Replace("\r\n\r\nLine 0", "\r\n\r\n--b\r\nContent-Type: text/plain\r\n\r\nLine 0");
        Assert.Equal(1, DamagedInFile(FromLine + mail, new Row(1, 0, mail.Length + 1000)));
    }
}
