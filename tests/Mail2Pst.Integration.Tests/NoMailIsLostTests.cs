// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Parsing.Mbox;
using Mail2Pst.Core.Reporting;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace Mail2Pst.Integration.Tests;

/// <summary>Every mail in an mbox file arrives, and a place that cannot be judged is reported.</summary>
public sealed class NoMailIsLostTests(ITestOutputHelper output) : IDisposable
{
    private const string Mark = "From a@example.com Thu Jan  1 00:00:00 2026\n";
    private readonly ITestOutputHelper _output = output;
    private readonly string _dir = Directory.CreateTempSubdirectory("m2p-keep-").FullName;
    public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(_dir, true); }

    private static string Mail(int n, string body = "text", string mark = Mark, string extra = "") =>
        $"{mark}Message-ID: <{n}@example.com>\nStatus: RO\nSubject: s{n}\n{extra}\n{body}\n\n";

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>A Thunderbird index. An index without a size does not say which file it belongs to.</summary>
    private static string Index(long? folderSize, params (long Offset, int Id, int Flags)[] rows) => Index(folderSize, 0, rows);

    private static string Index(long? folderSize, int deletedBytes, params (long Offset, int Id, int Flags)[] rows) =>
        "< <(a=c)> (80=ns:msg:db:row:scope:msgs:all)(96=ns:msg:db:table:kind:msgs)(88=flags)(89=message-id)(CE=storeToken)" +
        "(9F=ns:msg:db:row:scope:dbfolderinfo:all)(A0=ns:msg:db:table:kind:dbfolderinfo)(A3=folderSize)(A4=expungedBytes) >\n" +
        "{1:^80 {(k^96:c)} " + string.Concat(rows.Select((r, i) => $"[{i + 1:X}(^88={r.Flags:x})(^89={r.Id}@example.com)(^CE={r.Offset})] ")) + "}\n" +
        (folderSize is { } size ? $"{{1:^9F {{(k^A0:c)}} [1(^A3={size:x})(^A4={deletedBytes:x})]}}\n" : "");

    private (ConversionReport Report, List<ReadBackMessage> Mails) Convert(byte[] mbox, string? index = null, bool drop = false)
    {
        string path = Path.Combine(_dir, "Inbox"), output = Directory.CreateDirectory(Path.Combine(_dir, Guid.NewGuid().ToString("N"))).FullName;
        File.WriteAllBytes(path, mbox);
        string? msf = index is null ? null : path + ".msf";
        if (index is not null) File.WriteAllText(msf!, index);
        var config = new ConversionConfig
        {
            DropExpunged = drop,
            Outputs = { new OutputGroupConfig { Name = "Out", Sources = { new SourceConfig { Path = path, Type = "mbox", MsfPath = msf } } } },
        };
        var report = new ConversionRunner().Run(config, output);
        return (report, PstReader.Read(report.WrittenFiles()).SelectMany(f => f.Messages).ToList());
    }

    private static int Count(ConversionReport report, string code, IssueOrigin origin) =>
        report.IssueSummary.Where(i => i.Code == code && i.Origin == origin.ToString().ToLowerInvariant()).Sum(i => i.Count);

    private static string Codes(ConversionReport report) => string.Join(" ", report.IssueSummary.Select(i => $"{i.Code}:{i.Count}"));

    [Fact]
    public void StaleIndex_UnlistedMail_IsKept()
    {
        string first = Mail(1), text = first + Mail(2) + Mail(3) + Mail(4);
        var (report, mails) = Convert(Bytes(text), Index(first.Length * 2, (0, 1, 1), (first.Length, 2, 1)));

        Assert.Equal(["s1", "s2", "s3", "s4"], mails.Select(m => m.Subject).Order());
        Assert.Equal(2, Count(report, "unindexed-mail-kept", IssueOrigin.Notice));
        Assert.Equal("complete", report.OutcomeName);
        Assert.Contains("\"count\": 2", report.ToJson());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void IdenticalMail_IsKeptTwice(int listed)
    {
        string mail = Mail(1);
        var rows = new (long, int, int)[] { (0, 1, 1), (mail.Length, 1, 1) }.Take(listed).ToArray();
        var (report, mails) = Convert(Bytes(mail + mail), listed == 0 ? null : Index(mail.Length * 2, rows));

        Assert.Equal(2, mails.Count);
        Assert.Equal(0, report.ExitCode);
    }

    [Theory]
    [InlineData("From the call: we agreed\nAmount: EUR 500", false)]
    [InlineData("From the call: we agreed\nAmount: EUR 500", true)]
    [InlineData("From Anna\nPhone: 1234", false)]
    [InlineData("From Anna\nPhone: 1234", true)]
    [InlineData("From alice@example.com\nI heard nothing", false)]
    public void FromParagraph_StaysInTheText(string paragraph, bool indexed)
    {
        string first = Mail(1, "Hello,\n\n" + paragraph + "\nPlease pay.\n\nFrom Bo\nSize: 2"), text = first + Mail(2);
        var (report, mails) = Convert(Bytes(text), indexed ? Index(text.Length, (0, 1, 1), (first.Length, 2, 1)) : null);

        Assert.Equal(2, mails.Count);
        Assert.Contains((paragraph + "\nPlease pay.\n\nFrom Bo\nSize: 2").Replace("\n", "\r\n"), mails.Single(m => m.Subject == "s1").TextBody!.ReplaceLineEndings("\r\n"));
        Assert.Equal(1, Count(report, "unescaped-from-line", IssueOrigin.Notice));
        Assert.Equal("complete", report.OutcomeName);
    }

    private static readonly string Quoted = Mail(1, "Hello,\n\nFrom alice@example.com\nSubject: Budget discussion\n\nPlease review");

    [Fact]
    public void QuotedMail_IsNeverCutInSilence()
    {
        var (report, mails) = Convert(Bytes(Quoted));
        Assert.Contains("Please review", Assert.Single(mails).TextBody);
        Assert.Equal(1, Count(report, "boundary-unclear", IssueOrigin.Converter));
        Assert.Equal(4, report.ExitCode);

        (report, mails) = Convert(Bytes(Quoted), Index(Quoted.Length, (0, 1, 1)));
        Assert.Contains("Please review", Assert.Single(mails).TextBody);
        Assert.Equal("complete", report.OutcomeName);
        Assert.DoesNotContain(report.Issues, i => i.Code == "boundary-unclear");
    }

    // Thunderbird takes a deleted mail out of the index, but it stays in the file until the folder is compacted.
    // The size of the folder still fits then, as in fixtures/thunderbird/state-appended.msf.
    [Theory]
    [InlineData(100, "")]
    [InlineData(0, "X-Mozilla-Status: 0009\n")]
    public void DeletedMailThatTheIndexLeftOut_IsNoText(int deletedBytes, string status)
    {
        const string mark = "From a@example.com 2024-01-01\n";
        string text = Mail(1, mark: mark) + Mail(2, mark: mark + status);
        var (report, mails) = Convert(Bytes(text), Index(text.Length, deletedBytes, (0, 1, 1)));
        Assert.Equal(["s1", "s2"], mails.Select(m => m.Subject).Order());
        Assert.Equal(1, Count(report, "boundary-unclear", IssueOrigin.Converter));
    }

    [Fact]
    public void PostmarkWithoutAnAddress_IsReportedInAnUnusualFile()
    {
        var (report, mails) = Convert(Bytes(Mail(1, mark: "From a@example.com 2024-01-01\n") + Mail(2, mark: "From MAILER-DAEMON 2024-01-02\n")));
        Assert.Equal(["s1", "s2"], mails.Select(m => m.Subject).Order());
        Assert.Equal(1, Count(report, "boundary-unclear", IssueOrigin.Converter));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    [InlineData(null)]
    public void StaleIndex_UnlistedAmbiguousBoundary_IsReported(int? difference)
    {
        string later = Mail(1) + Mail(2, mark: "From b@example.com 2026-01-01\n");
        foreach (string text in new[] { Quoted, later })
        {
            var (report, _) = Convert(Bytes(text), Index(text.Length + difference, (0, 1, 1)));
            Assert.Equal(1, Count(report, "boundary-unclear", IssueOrigin.Converter));
            Assert.Equal(4, report.ExitCode);
        }
    }

    [Fact]
    public void IndexThatListsAnUnclearPlace_ConfirmsIt()
    {
        string first = Mail(1), text = first + Mail(2, mark: "From b@example.com 2026-01-01\n");
        var (report, mails) = Convert(Bytes(text), Index(null, (0, 1, 1), (first.Length, 2, 1)));
        Assert.Equal(2, mails.Count);
        Assert.Equal("complete", report.OutcomeName);
    }

    [Theory]
    [InlineData("From \n")]
    [InlineData("From -\n")]
    public void BareFromLine_StillSeparates(string mark)
    {
        foreach (string text in new[] { Mail(1, mark: mark) + Mail(2, mark: mark), Mail(1) + Mail(2, mark: mark) })
        {
            var (report, mails) = Convert(Bytes(text));
            Assert.Equal(2, mails.Count);
            Assert.Empty(report.Issues);
        }
    }

    // Nothing shows whether this is a mail with a damaged first line or a line of text.
    [Theory]
    [InlineData(Mark, 1)]
    [InlineData("From b@example.com 2026-01-01\n", 2)]
    public void BareFromLineBeforeSomethingElse_IsReported(string mark, int expected)
    {
        var (report, mails) = Convert(Bytes(Mail(1, mark: mark) + "From \n(text)\nSubject: s2\n\nbody\n"));
        Assert.Equal(4, report.ExitCode);
        Assert.Equal(expected, mails.Count + report.SkippedCount);
    }

    [Theory]
    [InlineData("From a@example.com 2024-01-01\n")]
    [InlineData("From nobody\n")]
    public void UnusualPostmark_IsReported(string mark)
    {
        var (report, mails) = Convert(Bytes(Mail(1, mark: mark) + Mail(2, mark: mark)));
        Assert.Equal(2, mails.Count);
        Assert.Equal(1, Count(report, "boundary-unclear", IssueOrigin.Converter));
        Assert.Empty(Convert(Bytes(Mail(1, mark: mark))).Report.Issues);
    }

    public static IEnumerable<object[]> Files() => new (string Name, string Text, int Mails)[]
    {
        ("two", Mail(1) + Mail(2), 2),
        ("no blank between", Mark + "Subject: a\n\nx\n" + Mark + "Subject: b\n\ny\n", 2),
        ("paragraph", Mail(1, "Hello,\n\nFrom the call: we agreed\nAmount: EUR 500") + Mail(2), 2),
        ("contact", Mail(1, "x\n\nFrom Anna\nPhone: 1234") + Mail(2), 2),
        ("quoted", Quoted + Mail(2), 2),
        ("bare", Mail(1, mark: "From \n") + Mail(2, mark: "From \n"), 2),
        ("dash", Mail(1, mark: "From -\n") + Mail(2, mark: "From -\n"), 2),
        ("odd", Mail(1, mark: "From a@example.com 2024-01-01\n") + Mail(2, mark: "From a@example.com 2024-01-01\n"), 2),
        ("nobody", Mail(1, mark: "From nobody\n") + Mail(2, mark: "From nobody\n"), 2),
        ("no end", Mail(1) + Mark + "Subject: b\n\nlast", 2),
        ("text", new string('x', 60) + "\n\nother text\n" + new string('y', 120) + "\n", 0),
        ("letter", "From the desk of Anna\nHello there\n", 0),
        ("mark only", Mark, 0),
        ("empty", "", 0),
    }.SelectMany(f => new[] { "\n", "\r\n", "\r" }.SelectMany(end => new[] { "", "\uFEFF", "\n\n", "\uFEFF\n" }
        .Select(front => new object[] { f.Name, (front + f.Text).Replace("\n", end), f.Mails })));

    [Theory]
    [MemberData(nameof(Files))]
    public void AllReaders_Agree(string name, string text, int expected) => Agree(name, Bytes(text), expected);

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void AllReaders_Agree_AcrossTheReadBuffer(string end)
    {
        var kinds = Files().Where(f => (int)f[2] == 2 && ((string)f[1]).StartsWith("From") && !((string)f[1]).Contains('\r')).ToList();
        foreach (var kind in kinds)
        {
            string text = ((string)kind[1]).Replace("\n", end);
            int second = text.IndexOf(((string)kind[0]) switch { "bare" => "From " + end + "Message-ID: <2", "dash" => "From -" + end + "Message-ID: <2", _ => "From " }, 5, StringComparison.Ordinal);
            foreach (int back in new[] { -1, 0, 1, 3, 5, 6, 20 })
                foreach (bool oneLine in new[] { false, true })
                {
                    // Text in the first mail puts the second "From " just before the edge.
                    int room = MboxLineReader.BufferSize - back - second, line = 70 + end.Length;
                    var fill = new StringBuilder();
                    for (; !oneLine && room > 2 * line; room -= line) fill.Append('x', 70).Append(end);
                    fill.Append('x', room - end.Length).Append(end);
                    int at = text.IndexOf(end + end, StringComparison.Ordinal) + 2 * end.Length;
                    Agree($"{kind[0]} {back} {oneLine}", Bytes(text.Insert(at, fill.ToString())), 2);
                }
        }
    }

    private void Agree(string name, byte[] data, int expected)
    {
        string root = Directory.CreateDirectory(Path.Combine(_dir, "tree")).FullName, path = Path.Combine(root, "Inbox");
        File.WriteAllBytes(path, data);
        var parser = new MboxParser();
        var offsets = parser.ScanMessageStartOffsets(path);

        Assert.True(expected == offsets.Count, $"{name}: {offsets.Count} mails");
        Assert.Equal(expected, parser.CountMessages(path));
        var results = parser.Parse(path).ToList();
        Assert.All(results, r => Assert.True(r.Success, name + ": " + r.Error));
        Assert.Equal(offsets, results.Select(r => r.Message!.MboxOffset!.Value));
        Assert.Equal(expected, parser.ScanRange(path, 0, long.MaxValue, null).Messages.Count);
        using (var stream = File.OpenRead(path))
            for (int i = 0; i < offsets.Count; i++)
            {
                Assert.Equal(offsets[i], MboxParser.FindBoundaryAtOrAfter(stream, offsets[i], data.Length));
                Assert.Equal(offsets[i], MboxParser.FindBoundaryAtOrAfter(stream, i == 0 ? 0 : offsets[i - 1] + 1, data.Length + 1));
                Assert.Single(parser.ScanRange(path, offsets[i], i + 1 < offsets.Count ? offsets[i + 1] : data.Length, null).Messages);
            }
        if (name != "mark only") Assert.Equal(expected > 0 || data.Length == 0, MailTreeDiscovery.Discover(root).Sources.Any(s => s.Type == "mbox"));
    }

    [Fact]
    public void CrOnlyMbox_IsRead()
    {
        var (report, mails) = Convert(Bytes((Mail(1, "one\nline two") + Mail(2, "three")).Replace('\n', '\r')));
        Assert.Equal(["one\r\nline two", "three"], mails.OrderBy(m => m.Subject).Select(m => m.TextBody!.TrimEnd()));
        Assert.Equal("complete", report.OutcomeName);
    }

    [Fact]
    public void FileWithoutMail_IsReported()
    {
        var (report, mails) = Convert(Bytes(string.Concat(Enumerable.Repeat("other text\n", 19))));
        Assert.Empty(mails);
        Assert.Equal(1, Count(report, "source-without-mail", IssueOrigin.Converter));
        Assert.Equal(4, report.ExitCode);
        Assert.Empty(Convert([]).Report.Issues);
    }

    [Fact]
    public void OnlyDeletedMail_IsNoError()
    {
        var (report, mails) = Convert(Bytes(Mail(1, extra: "X-Mozilla-Status: 0009\n") + Mail(2, extra: "X-Status: D\n")), drop: true);
        Assert.Empty(mails);
        Assert.Equal(2, Count(report, "deleted-mail-excluded", IssueOrigin.Notice));
        Assert.Equal(2, report.EnrichmentSummary.ExpungedDropped);
        Assert.Equal(0, report.ExitCode);
        Assert.Equal("deleted-mail-excluded", Assert.Single(report.IssueSummary).Code);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void DeletedMail_HonoursTheOption(bool drop, bool inTheIndexOnly)
    {
        string first = Mail(1, extra: inTheIndexOnly ? "" : "X-Mozilla-Status: 0009\n"), text = first + Mail(2);
        var (report, mails) = Convert(Bytes(text), inTheIndexOnly ? Index(text.Length, (0, 1, 9), (first.Length, 2, 1)) : null, drop);
        Assert.Equal(drop ? 1 : 2, mails.Count);
        Assert.Equal(1, Count(report, drop ? "deleted-mail-excluded" : "deleted-mail-kept", IssueOrigin.Notice));
        Assert.Equal("complete", report.OutcomeName);
        Assert.Single(report.Issues);
    }

    // Below zero the mail fits, and only the "From " line after it would pass the limit.
    [Theory]
    [InlineData(Mark)]
    [InlineData("From \n")]
    public void MailAfterAnOversizedOne_IsKept(string mark)
    {
        string path = Path.Combine(_dir, "big");
        for (int over = -60; over <= 200; over++)
        {
            string big = Mail(2, "", mark);
            big = Mail(2, new string('x', 1000 - (big.Length - mark.Length) + over), mark);
            File.WriteAllText(path, Mail(1, mark: mark) + big + Mail(3, mark: mark));
            var results = new MboxParser(maxMessageBytes: 1000).Parse(path).ToList();
            Assert.Equal([true, over <= 0, true], results.Select(r => r.Success));
        }
    }

    [Fact]
    public void VeryLongLine_StaysWithinMemory()
    {
        long Peak(int bytes)
        {
            string path = Path.Combine(_dir, "long.mbox"), output = Path.Combine(_dir, "out" + bytes), config = Path.Combine(_dir, "c.json");
            using (var file = new StreamWriter(path))
            {
                file.Write(Mark + "Subject: long\nContent-Type: multipart/mixed; boundary=b\n\n--b\nContent-Type: text/plain\n\ntext\n--b\n" +
                    "Content-Type: application/octet-stream; name=a.bin\nContent-Transfer-Encoding: base64\n\n");
                for (int i = 0; i < bytes / 1000; i++) file.Write(new string('A', 1000));
                file.Write("\n--b--\n\n" + Mail(2));
            }
            File.WriteAllText(config, System.Text.Json.JsonSerializer.Serialize(new
            { outputs = new[] { new { name = "Out", sources = new[] { new { path, type = "mbox" } } } } }));
            // The server collector lets garbage stay for a while. This one shows what the program needs.
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "Mail2Pst.Cli.exe" : "Mail2Pst.Cli"),
                ["convert", "--config", config, "--output", output]) { RedirectStandardOutput = true, Environment = { ["DOTNET_gcServer"] = "0" } };
            using var cli = Process.Start(start)!;
            var drain = cli.StandardOutput.ReadToEndAsync();
            long peak = 0;
            while (!cli.WaitForExit(20))
            {
                cli.Refresh();
                try { peak = Math.Max(peak, cli.PeakWorkingSet64); }
                catch (InvalidOperationException) { }
            }
            Assert.True(cli.ExitCode == 0, drain.Result);
            return peak;
        }
        long small = Peak(1000), large = Peak(200_000_000);
        _output.WriteLine($"{small / 1_000_000} MB and {large / 1_000_000} MB");
        Assert.True(large - small <= 150_000_000, $"{small / 1_000_000} MB and {large / 1_000_000} MB");
    }

    [Theory]
    [InlineData("--02-29", "contact-birthday-without-year", IssueOrigin.Destination, 0)]
    [InlineData("--0229", "contact-birthday-without-year", IssueOrigin.Destination, 0)]
    [InlineData("19900230", "contact-birthday-unreadable", IssueOrigin.Destination, 0)]
    [InlineData("1980", "contact-birthday-unreadable", IssueOrigin.Destination, 0)]
    [InlineData("1980-05", "contact-birthday-unreadable", IssueOrigin.Destination, 0)]
    [InlineData("circa 1800", "contact-birthday-unreadable", IssueOrigin.Destination, 0)]
    [InlineData("15880229", "date-out-of-range")]
    public void OddBirthday_DoesNotStopTheMail(string birthday, string code, IssueOrigin origin = IssueOrigin.Converter, int exit = 4)
    {
        string db = Path.Combine(_dir, "abook.sqlite");
        Sql(db, "CREATE TABLE properties(card TEXT,name TEXT,value TEXT)",
            $"INSERT INTO properties VALUES('c1','_vCard','BEGIN:VCARD\r\nVERSION:4.0\r\nFN:Anna\r\nBDAY:{birthday}\r\nEND:VCARD\r\n')");
        var report = RunWith(o => o.Contacts = [new() { Path = db, Format = "thunderbird-sqlite" }]);
        Assert.Equal((1, 1), (report.ConvertedCount, report.ContactsConverted));
        Assert.Equal(1, Count(report, code, origin));
        Assert.Equal(exit, report.ExitCode);
        if (code != "contact-birthday-unreadable") return;
        // It is in a field that Outlook shows, as it is written, and no date was made up.
        var file = new PSTFileFormat.PSTFile(Assert.Single(report.OutputFiles));
        try
        {
            var contacts = file.TopOfPersonalFolders.GetChildFolders().SelectMany(f => f.GetChildFolders().Prepend(f)).Where(f => f.MessageCount > 0 && f.DisplayName != "Inbox").Select(f => f.GetMessage(0)).ToList();
            var item = Assert.Single(contacts, c => c.PC.GetStringProperty(PSTFileFormat.PropertyID.PidTagMessageClass) == "IPM.Contact");
            ushort? id = PSTFileFormat.PropertyNameToIDMap.ResolveStringNamedProperty(file, 2, "Thunderbird: Birthday");
            Assert.Equal(birthday, item.PC.GetStringProperty((PSTFileFormat.PropertyID)id!.Value));
            Assert.Null(item.PC.GetDateTimeProperty((PSTFileFormat.PropertyID)0x3A42));
        }
        finally { file.CloseFile(); }
    }

    [Fact]
    public void OddEventDate_DoesNotStopTheMail()
    {
        string db = Path.Combine(_dir, "local.sqlite");
        const string place = "item_id TEXT,cal_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,icalString TEXT";
        long start = (new DateTime(1590, 5, 1, 12, 0, 0, DateTimeKind.Utc) - DateTime.UnixEpoch).Ticks / 10;
        Sql(db, "CREATE TABLE cal_events (cal_id TEXT,id TEXT,time_created INTEGER,last_modified INTEGER,title TEXT,priority INTEGER,privacy TEXT,ical_status TEXT,flags INTEGER,event_start INTEGER,event_end INTEGER,event_stamp INTEGER,event_start_tz TEXT,event_end_tz TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,alarm_last_ack INTEGER,offline_journal INTEGER)",
            "CREATE TABLE cal_todos (cal_id TEXT,id TEXT,time_created INTEGER,last_modified INTEGER,title TEXT,priority INTEGER,privacy TEXT,ical_status TEXT,flags INTEGER,todo_entry INTEGER,todo_due INTEGER,todo_completed INTEGER,todo_complete INTEGER,todo_entry_tz TEXT,todo_due_tz TEXT,todo_completed_tz TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,alarm_last_ack INTEGER,todo_stamp INTEGER,offline_journal INTEGER)",
            "CREATE TABLE cal_recurrence (item_id TEXT,cal_id TEXT,icalString TEXT)",
            $"CREATE TABLE cal_attendees ({place})", $"CREATE TABLE cal_alarms ({place})", $"CREATE TABLE cal_attachments ({place})", $"CREATE TABLE cal_relations ({place})",
            "CREATE TABLE cal_properties (item_id TEXT,key TEXT,value BLOB,recurrence_id INTEGER,recurrence_id_tz TEXT,cal_id TEXT)",
            "CREATE TABLE cal_parameters (cal_id TEXT,item_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,key1 TEXT,key2 TEXT,value TEXT)",
            $"INSERT INTO cal_events (cal_id,id,title,flags,event_start,event_end,event_start_tz) VALUES ('c','old','Old',0,{start},{start + 3_600_000_000},'UTC')",
            $"INSERT INTO cal_events (cal_id,id,title,flags,event_start,event_end,event_start_tz) VALUES ('c','new','New',0,{1_750_000_000_000_000},{1_750_003_600_000_000},'UTC')",
            $"INSERT INTO cal_todos (cal_id,id,title,flags,todo_due,todo_due_tz) VALUES ('c','todo','Old task',0,{start},'UTC')");
        var report = RunWith(o => o.Calendars = [new() { StorePath = db, CalId = "c", IncludeAppointments = true, IncludeTasks = true,
            AppointmentFolderPath = ["Calendar"], TaskFolderPath = ["Tasks"] }]);
        Assert.Equal((1, 1, 1, 0, 1), (report.ConvertedCount, report.AppointmentsConverted, report.AppointmentsSkipped, report.TasksConverted, report.TasksSkipped));
        Assert.Equal(2, Count(report, "date-out-of-range", IssueOrigin.Converter));
        Assert.Equal(4, report.ExitCode);
    }

    private ConversionReport RunWith(Action<OutputGroupConfig> add)
    {
        string path = Path.Combine(_dir, "Inbox");
        File.WriteAllText(path, Mail(1));
        var group = new OutputGroupConfig { Name = "Out", Sources = { new SourceConfig { Path = path, Type = "mbox" } } };
        add(group);
        return new ConversionRunner().Run(new ConversionConfig { Outputs = { group } }, Directory.CreateDirectory(Path.Combine(_dir, "o")).FullName);
    }

    private static void Sql(string path, params string[] statements)
    {
        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();
        foreach (string statement in statements)
        {
            using var command = connection.CreateCommand();
            command.CommandText = statement;
            command.ExecuteNonQuery();
        }
    }
}
