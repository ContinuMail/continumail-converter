// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Reporting;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests;

/// <summary>
/// A mail that a folder lists and does not have can be in another folder of the account. It is taken from there
/// only when the ID that the mail server gave it, the index and the bytes all say that it is the same mail.
/// </summary>
public sealed class MailInOtherFolderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cm-other-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);
    private const string Account = "imap.example.com", Inbox = "INBOX", All = "[Gmail].sbd/All Mail";

    private sealed record Mail(string Id, string Subject, string Body)
    {
        public string Text => $"Message-ID: <{Id}>\r\nDate: Tue, 01 Dec 2026 10:00:00 +0000\r\nFrom: bo@example.org\r\nTo: alice@example.com\r\nSubject: {Subject}\r\n\r\n{Body}\r\n";
    }

    /// <summary>What the index of a folder says about one mail. <see cref="File"/> is what the file has for it, or null.</summary>
    private sealed record Row(Mail Mail, string? Gmail, string? File = null)
    {
        public int Flags { get; init; } = 1;
        public long? Size { get; init; }
        public string? Subject { get; init; }
        public string Extra { get; init; } = "";
        public int Shift { get; init; }
        public bool Listed { get; init; } = true;
        public bool NoId { get; init; }
    }

    private static Row Stored(Mail mail, string? gmail) => new(mail, gmail, mail.Text) { Flags = 0x81 };

    private readonly List<(string Path, string Account)> _folders = [];

    private void Folder(string name, params Row[] rows) => FolderIn(Account, name, false, rows);

    private void FolderIn(string account, string name, bool maildir, params Row[] rows)
    {
        string path = Path.Combine(_dir, "ImapMail", account, name.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var file = new StringBuilder();
        var index = new StringBuilder("// <!-- <mdb:mork:z v=\"1.4\"/> -->\n< <(a=c)> (80=ns:msg:db:row:scope:msgs:all)(81=ns:msg:db:table:kind:msgs)" +
            "(82=ns:msg:db:row:scope:dbfolderinfo:all)(83=ns:msg:db:table:kind:dbfolderinfo)(88=flags)(89=message-id)(8A=numMsgs)(8C=UIDValidity)(8D=storeToken)" +
            "(8E=X-GM-MSGID)(8F=size)(90=subject)(91=sender)(92=date)(93=pseudoHdr)(94=keywords) >\n");
        index.Append($"{{1:^82 {{(k^83:c)(s=9)}} [1(^8A={rows.Length:x})(^88=4)(^8C=7)] }}\n{{1:^80 {{(k^81:c)(s=9)}}\n");
        for (int i = 0; i < rows.Length; i++)
        {
            Row row = rows[i];
            string place = "";
            if (row.File is { } text)
            {
                if (maildir)
                {
                    string at = $"17000000{i:00}.eml";
                    Directory.CreateDirectory(Path.Combine(path, "cur"));
                    File.WriteAllText(Path.Combine(path, "cur", at), "X-Mozilla-Status: 0001\r\nX-Mozilla-Status2: 00000000\r\n" + text);
                    place = $"(^8D={at})";
                }
                else
                {
                    place = $"(^8D={file.Length + row.Shift})";
                    file.Append("From - Tue Dec 01 10:00:00 2026\r\nX-Mozilla-Status: 0001\r\nX-Mozilla-Status2: 00000000\r\n").Append(text.Replace("\nFrom ", "\n>From ")).Append("\r\n");
                }
            }
            if (!row.Listed) continue;
            index.Append($" [{i + 1:x}(^88={row.Flags:x})(^89={(row.NoId ? "md5:0123456789abcdef" : row.Mail.Id)}){(row.Gmail is null ? "" : $"(^8E={row.Gmail})")}(^8F={row.Size ?? row.Mail.Text.Length:x})" +
                $"(^90={row.Subject ?? row.Mail.Subject})(^91=bo@example.org)(^92=6a2d5e20){place}{row.Extra}]\n");
        }
        File.WriteAllText(path + ".msf", index.Append("}\n").ToString());
        if (file.Length > 0) File.WriteAllText(path, file.ToString());
        _folders.Add((path, account + "/" + name.Replace(".sbd", "")));
    }

    /// <summary>Converts all folders, or only one, and reads the PST.</summary>
    private (ConversionReport Report, Dictionary<string, List<(string Subject, string Body, bool Read)>> Mail) Convert(string? only = null)
    {
        string output = Path.Combine(_dir, "out");
        Directory.CreateDirectory(output);
        var group = new OutputGroupConfig { Name = "Mail", FolderMapping = FolderMappingMode.Mirror, IncludeEmptyFolders = true };
        foreach (var (path, target) in _folders.Where(f => only is null || f.Path.EndsWith(only, StringComparison.Ordinal)))
            group.Sources.Add(new SourceConfig
            {
                Type = File.Exists(path) ? "mbox" : Directory.Exists(Path.Combine(path, "cur")) ? "maildir" : "index",
                Path = File.Exists(path) || Directory.Exists(Path.Combine(path, "cur")) ? path : path + ".msf", MsfPath = path + ".msf", TargetFolderPath = [.. target.Split('/')],
            });
        ConversionReport report = new ConversionRunner().Run(new ConversionConfig { Outputs = [group] }, output);
        var file = new PSTFile(report.OutputFiles.Count > 0 ? report.OutputFiles[0] : Directory.GetFiles(Assert.Single(report.Partials).DirectoryPath, "*.pst").Single());
        try
        {
            var found = new Dictionary<string, List<(string, string, bool)>>();
            foreach (PSTFolder account in file.TopOfPersonalFolders.GetChildFolders()) Read(account, "");
            return (report, found);
            void Read(PSTFolder folder, string above)
            {
                string name = above + folder.DisplayName;
                found[name] = Enumerable.Range(0, folder.MessageCount).Select(i => ((MailFolder)folder).GetNote(i)).Select(n => (n.Subject, (n.Body ?? "").Trim(), n.PC.GetInt32Property(PropertyID.PidTagMessageFlags) is { } f && (f & 1) != 0)).ToList();
                foreach (PSTFolder below in folder.GetChildFolders()) Read(below, name + "/");
            }
        }
        finally { file.CloseFile(); }
    }

    private static int Count(ConversionReport report, string code) => report.Issues.Where(i => i.Code == code).Sum(i => i.Count);
    private const string Taken = "mail-taken-from-other-folder", Possible = "possible-copy-elsewhere", Missing = "mail-not-on-this-computer";
    private static readonly Mail Hello = new("hello@example.com", "Hello", "The text");
    private const string InboxPath = Account + "/INBOX", AllPath = Account + "/[Gmail]/All Mail";

    [Theory, InlineData(false), InlineData(true)]
    public void SameMailInAllMail_ComesIntoEachFolderThatListsIt(bool maildir)
    {
        Folder(Inbox, new Row(Hello, "1278455344230334865") { Flags = 0 });       // unread here
        Folder("Work", new Row(Hello, "1278455344230334865"));
        FolderIn(Account, All, maildir, Stored(new("other@example.com", "Other", "x"), "77"), Stored(Hello, "1278455344230334865"));
        var (report, mail) = Convert();
        Assert.Equal((RunOutcome.Complete, 2, 0), (report.Outcome, Count(report, Taken), Count(report, Missing)));
        Assert.Equal([("Hello", "The text", false)], mail[InboxPath]);
        Assert.Equal([("Hello", "The text", true)], mail[Account + "/Work"]);
        Assert.Equal(["Other", "Hello"], mail[AllPath].Select(m => m.Subject));
        Assert.Equal(4, report.ConvertedCount);
    }

    [Fact]
    public void OnlyTheMissingOnes_AreTaken_BesideThoseInTheFile()
    {
        Mail own = new("own@example.com", "Own", "mine");
        Folder(Inbox, Stored(own, "5"), new Row(Hello, "6"), new Row(new("gone@example.com", "Gone", "y"), "7"));
        Folder(All, Stored(own, "5"), Stored(Hello, "6"));
        var (report, mail) = Convert(only: Inbox);           // the other folder is read, although it is not converted
        Assert.Equal((RunOutcome.SourceIncomplete, 1, 1, 0), (report.Outcome, Count(report, Taken), Count(report, Missing), Count(report, Possible)));
        Assert.Equal(["Own", "Hello"], mail[InboxPath].Select(m => m.Subject));
        Assert.Equal(1, report.Unavailable.Messages);
    }

    // Two mails with one Message-ID, such as a copy from a mailing list or a used ID. Each folder keeps both, and each its own text.
    [Fact]
    public void OneMessageId_OnTwoMails_KeepsThemApart()
    {
        Mail second = Hello with { Body = "Another text" };
        Folder(Inbox, new Row(second, "12") { Flags = 0 }, new Row(Hello, "11"));
        Folder("Work", Stored(Hello, "11"), new Row(second, "12"));
        Folder(All, Stored(Hello, "11"), Stored(second, "12"));
        var (report, mail) = Convert();
        Assert.Equal((RunOutcome.Complete, 3), (report.Outcome, Count(report, Taken)));
        Assert.Equal([("Hello", "Another text", false), ("Hello", "The text", true)], mail[InboxPath]);
        Assert.Equal(["The text", "Another text"], mail[Account + "/Work"].Select(m => m.Body));
    }

    // A line of text that begins with "From " is protected in the file, and the mail server counted it without that.
    [Fact]
    public void ProtectedFromLine_IsTheSameMail()
    {
        Mail mail = Hello with { Body = "One\r\n\r\nFrom here on\r\n\r\nTwo\r\n\r\n" };
        Folder(Inbox, new Row(mail, "9"));
        Folder(All, Stored(mail, "9"), Stored(new("other@example.com", "Other", "x"), "77"));
        Assert.Equal((RunOutcome.Complete, 1), Convert() is var r ? (r.Report.Outcome, Count(r.Report, Taken)) : default);
    }

    public static TheoryData<string, int> NotProven => new()
    {
        { "only the Message-ID", 1 }, { "another ID of the server", 1 }, { "no valid ID", 1 }, { "another size in the index", 1 },
        { "shorter in the file", 1 }, { "same length, another Message-ID in the file", 1 }, { "wrong place", 1 }, { "placeholder here", 1 }, { "placeholder there", 1 },
        { "not stored there", 0 }, { "deleted there", 0 }, { "another subject there", 1 }, { "a third folder disagrees", 1 }, { "listed twice here", 2 }, { "another account", 0 },
        { "no Message-ID", 0 }, { "size unknown to the index", 1 },
    };

    [Theory, MemberData(nameof(NotProven))]
    public void WhatIsNotProven_IsNotTaken(string why, int possible)
    {
        Row here = new(Hello, "8"), there = Stored(Hello, "8");
        switch (why)
        {
            case "only the Message-ID": here = here with { Gmail = null }; there = there with { Gmail = null }; break;
            case "another ID of the server": there = there with { Gmail = "9" }; break;
            case "no valid ID": here = here with { Gmail = "0" }; there = there with { Gmail = "0" }; break;
            // A file was detached in Thunderbird, and the new mail got the ID of the old one.
            case "another size in the index": here = here with { Size = Hello.Text.Length - 2 }; break;
            case "shorter in the file": there = there with { File = Hello.Text[..^4] + "\r\n" }; break;
            case "same length, another Message-ID in the file": there = there with { File = Hello.Text.Replace("hello@", "jello@") }; break;
            case "wrong place": there = there with { Shift = 3 }; break;
            case "placeholder here": here = here with { Extra = "(^93=1)" }; break;
            case "placeholder there": there = there with { Extra = "(^93=1)" }; break;
            case "not stored there": there = there with { Flags = 1 }; break;
            case "deleted there": there = there with { Flags = 0x89 }; break;
            case "another subject there": there = there with { Subject = "Hallo" }; break;
            case "a third folder disagrees": Folder("Third", Stored(Hello, "8") with { Subject = "Hallo" }); break;
            case "no Message-ID": here = here with { NoId = true }; there = there with { NoId = true }; break;
            case "size unknown to the index": here = here with { Size = 0 }; there = there with { Size = 0 }; break;
        }
        Folder(Inbox, why == "listed twice here" ? [here, here] : [here]);
        FolderIn(why == "another account" ? "imap.example.org" : Account, All, false, there);
        var (report, mail) = Convert(only: Inbox);
        int missing = why == "listed twice here" ? 2 : 1;
        Assert.Equal((RunOutcome.SourceIncomplete, 0, missing, possible), (report.Outcome, Count(report, Taken), Count(report, Missing), Count(report, Possible)));
        Assert.Empty(mail[InboxPath]);
        Assert.Equal(0, report.ConversionErrors);
    }

    // The whole way, as a user goes it: the profile, a complete result, and the same bytes back.
    [Fact]
    public async System.Threading.Tasks.Task Profile_IsComplete_AndGivesTheSameBytesBack()
    {
        Mail mail = Hello with { Body = "One\r\nFrom here on  \r\n\r\nTwo" };
        Folder(Inbox, new Row(mail, "9"));
        Folder(All, Stored(mail, "9"));
        string output = Path.Combine(_dir, "out"), back = Path.Combine(_dir, "back");
        var run = await Cli.ExportCommandE2ETests.RunCliAsync("convert", "--profile", _dir, "--output", output);
        var last = Cli.ExportCommandE2ETests.Events(run.stdout).Last();
        Assert.Equal((0, "complete", 2), (run.exit, last.GetProperty("outcome").GetString(), last.GetProperty("converted").GetInt32()));
        Assert.Equal(0, last.GetProperty("unavailable").GetProperty("messages").GetInt32());
        Assert.DoesNotContain("hello@example.com", run.stdout + string.Concat(Directory.GetFiles(output, "*report*").Select(File.ReadAllText)));
        run = await Cli.ExportCommandE2ETests.RunCliAsync("export", "--input", last.GetProperty("outputs")[0].GetString()!, "--output", back);
        Assert.Equal(0, run.exit);
        string expected = mail.Text.Replace("\nFrom ", "\n>From ");
        var files = Directory.GetFiles(back, "*", SearchOption.AllDirectories).Where(f => Path.GetFileName(f) is "INBOX" or "All Mail").ToList();
        Assert.Equal(2, files.Count);
        Assert.All(files, f => Assert.Contains(expected, File.ReadAllText(f)));
    }

    // The file has the mail already, and the index is older. It must not come twice.
    [Fact]
    public void MailThatIsInTheFile_IsNotTakenAgain()
    {
        Folder(Inbox, new Row(Hello, "8", Hello.Text));      // not marked as stored
        Folder(All, Stored(Hello, "8"));
        var (report, mail) = Convert();
        Assert.Equal((0, 0), (Count(report, Taken), Count(report, Missing)));
        Assert.Single(mail[InboxPath]);
    }

    // The tags, the star and the read state are those of the folder that lists the mail.
    [Fact]
    public void State_IsThatOfTheFolderThatListsIt()
    {
        Folder(Inbox, new Row(Hello, "8") { Flags = 4, Extra = "(^94=\\$label1)" });
        Folder(All, Stored(Hello, "8") with { Extra = "(^94=\\$label2)" });
        var (report, mail) = Convert();
        Assert.Equal(1, Count(report, Taken));
        Assert.False(Assert.Single(mail[InboxPath]).Read);
        Assert.True(Assert.Single(mail[AllPath]).Read);
        Assert.Contains("Important", Categories(report, InboxPath));
        Assert.DoesNotContain("Work", Categories(report, InboxPath));
    }

    private static string[] Categories(ConversionReport report, string folder)
    {
        var file = new PSTFile(Assert.Single(report.OutputFiles));
        try
        {
            PSTFolder at = file.TopOfPersonalFolders;
            foreach (string part in folder.Split('/')) at = at.FindChildFolder(part);
            Note note = ((MailFolder)at).GetNote(0);
            PropertyID keywords = (PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, "Keywords");
            return note.PC.GetRecordByPropertyID(keywords) is { } record ? [.. PropertyContext.DeserializeMultiString(note.PC.GetExternalRecordData(record))] : [];
        }
        finally { file.CloseFile(); }
    }
}
