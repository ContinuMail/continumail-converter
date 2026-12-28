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
using Mail2Pst.Core.Reverse;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Mail2Pst.Core.Tests.Changes;

/// <summary>A small mailbox with every kind of item, which can be written with small differences.</summary>
internal sealed class MixedSource
{
    /// <summary>A file of these bytes. The number says which.</summary>
    internal static byte[] Bytes(int size, int number)
    {
        var data = new byte[size];
        new Random(number).NextBytes(data);
        return data;
    }

    internal static string Mail(string id, string subject, string body, string more = "", string status = "0001", string keys = "") =>
        $"From - Mon Jan 01 10:00:00 2024\nX-Mozilla-Status: {status}\nX-Mozilla-Status2: 00000000\n{(keys.Length > 0 ? $"X-Mozilla-Keys: {keys}\n" : "")}From: Anna <anna@example.com>\nTo: Bo <bo@example.org>\n{more}Subject: {subject}\n" +
        $"Date: Tue, 05 Mar 2024 10:41:00 +0100\nMessage-ID: <{id}@example.com>\nX-Odd:{id}\n{(more.Contains("Content-Type") ? "" : "Content-Type: text/plain; charset=utf-8\n")}\n{body}\n\n";

    internal static string WithFile(string id, string subject, byte[] file, string more = "", string keys = "") => Mail(id, subject,
        $"--b\nContent-Type: multipart/alternative; boundary=a\n\n--a\nContent-Type: text/plain; charset=utf-8\n\nplain {id}\n--a\nContent-Type: text/html; charset=utf-8\n\n<p>rich <b>{id}</b> \u00e6\u0130\u0131</p>\n--a--\n" +
        $"--b\nContent-Type: application/octet-stream; name={id}.bin\nContent-Disposition: attachment; filename={id}.bin\nContent-Transfer-Encoding: base64\n\n{string.Join('\n', Convert.ToBase64String(file).Chunk(72).Select(c => new string(c)))}\n--b--",
        more + "Content-Type: multipart/mixed; boundary=b\n", keys: keys);

    internal List<string> Inbox { get; } =
    [
        WithFile("offer", "  Offer   one", Bytes(3000, 1), "Cc: Cara <cara@example.org>\nBcc: Dan <dan@example.org>\n", "$label1"),
        Mail("title", "T\u0130TLE \u0131I i", "text of title", keys: "$label2 $label1"),
        Mail("star", "Star", "text of star", "References: <offer@example.com>\nIn-Reply-To: <offer@example.com>\n", "0007"),
        Mail("inner", "Outer", "--b\nContent-Type: text/plain\n\nouter text\n--b\nContent-Type: message/rfc822\n\nFrom: Eve <eve@example.net>\nSubject:  Inner   one\nDate: Mon, 04 Mar 2024 09:00:00 +0100\nX-Odd:inner\n\ninner text\n--b--", "Content-Type: multipart/mixed; boundary=b\n"),
    ];

    internal Dictionary<string, List<string>> Other { get; } = new() { ["Projects"] = [Mail("plan", "Plan", "text of plan")], ["Year"] = [Mail("budget", "Budget", "text of budget", status: "0000")] };

    internal List<string> People { get; } = ["Anna|anna@example.com", "Bo|bo@example.org", "\u0130rem|irem@example.net"];
    internal List<string> Team { get; } = ["Anna", "Bo"];

    internal const string Z = ";TZID=Europe/Oslo:";
    internal List<string> Items { get; } =
    [
        $"BEGIN:VEVENT\nUID:series\nSUMMARY:Weekly\nDESCRIPTION:Text of all\nDTSTART{Z}20270301T090000\nDTEND{Z}20270301T100000\nRRULE:FREQ=WEEKLY;COUNT=5\nEND:VEVENT\n" +
            $"BEGIN:VEVENT\nUID:series\nRECURRENCE-ID{Z}20270308T090000\nSUMMARY:Moved\nDESCRIPTION:Text of one\nDTSTART{Z}20270309T110000\nDTEND{Z}20270309T120000\nEND:VEVENT\n",
        $"BEGIN:VEVENT\nUID:divided\nSUMMARY:Lesson\nCATEGORIES:School\nDTSTART{Z}20270302T090000\nDTEND{Z}20270302T100000\nRRULE:FREQ=WEEKLY;COUNT=4\nEND:VEVENT\n" +
            $"BEGIN:VEVENT\nUID:divided\nRECURRENCE-ID{Z}20270309T090000\nSUMMARY:Lesson of another kind\nCATEGORIES:Other\nDTSTART{Z}20270309T090000\nDTEND{Z}20270309T100000\nEND:VEVENT\n",
        $"BEGIN:VEVENT\nUID:one\nSUMMARY:Dentist\nLOCATION:Town\nDTSTART{Z}20270310T090000\nDTEND{Z}20270310T100000\nBEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:x\nTRIGGER:-PT15M\nEND:VALARM\nEND:VEVENT\n",
        "BEGIN:VEVENT\nUID:day\nSUMMARY:Holiday\nDTSTART;VALUE=DATE:20270405\nDTEND;VALUE=DATE:20270406\nEND:VEVENT\n",
        "BEGIN:VTODO\nUID:todo\nSUMMARY:Shopping\nDUE;VALUE=DATE:20270311\nEND:VTODO\n",
    ];

    internal ConversionConfig Write(string directory, Action<ConversionConfig>? change = null)
    {
        Directory.CreateDirectory(directory);
        SourceConfig Folder(string name, List<string> mails, params string[] path)
        {
            string file = Path.Combine(directory, name);
            File.WriteAllText(file, string.Concat(mails), new UTF8Encoding(false));
            return new() { Type = "mbox", Path = file, TargetFolderPath = [.. path] };
        }
        string book = Path.Combine(directory, "abook.sqlite"), calendar = Path.Combine(directory, "home.ics");
        File.Delete(book);
        using (var db = new SqliteConnection($"Data Source={book};Pooling=False"))
        {
            db.Open();
            using SqliteCommand make = db.CreateCommand();
            make.CommandText = "CREATE TABLE properties (card TEXT, name TEXT, value TEXT); CREATE TABLE lists (uid TEXT PRIMARY KEY, name TEXT, nickName TEXT, description TEXT); CREATE TABLE list_cards (list TEXT, card TEXT, PRIMARY KEY(list, card)); INSERT INTO lists VALUES ('l1','Team','','');" +
                string.Concat(People.Select((p, i) => $"INSERT INTO properties VALUES ('c{i}','DisplayName','{p.Split('|')[0]}'), ('c{i}','PrimaryEmail','{p.Split('|')[1]}');")) +
                string.Concat(Team.Select(t => $"INSERT INTO list_cards VALUES ('l1','c{People.FindIndex(p => p.StartsWith(t + "|", StringComparison.Ordinal))}');"));
            make.ExecuteNonQuery();
        }
        File.WriteAllText(calendar, ("BEGIN:VCALENDAR\nVERSION:2.0\nPRODID:-//Example//EN\n" + string.Concat(Items) + "END:VCALENDAR\n").Replace("\n", "\r\n"), new UTF8Encoding(false));
        ConversionConfig config = new()
        {
            Outputs =
            [
                new()
                {
                    Name = "Mail",
                    Sources = [Folder("Inbox", Inbox, "Inbox"), .. Other.Select(o => Folder(o.Key, o.Value, o.Key == "Year" ? ["Projects", o.Key] : [o.Key]))],
                    Contacts = [new() { Path = book, Format = "thunderbird-sqlite", TargetFolderPath = ["Contacts"] }],
                    Calendars = [new() { StorePath = calendar, IncludeAppointments = true, IncludeTasks = true, AppointmentFolderPath = ["Home"], TaskFolderPath = ["Tasks"] }],
                },
            ],
        };
        change?.Invoke(config);
        return config;
    }

    internal static List<string> ToPst(ConversionConfig config, string output)
    {
        Directory.CreateDirectory(output);
        ConversionReport report = new ConversionRunner().Run(config, output);
        Assert.True(report.Outcome <= RunOutcome.CompleteWithLimitations, report.ToSummary());
        return [.. report.OutputFiles];
    }

    internal static ExportReport Export(string pst, string output)
    {
        ExportReport report = new PstExportRunner().Run(pst, output, false);
        Assert.True(report.Outcome <= RunOutcome.CompleteWithLimitations, report.ToSummary());
        Assert.DoesNotContain(report.Issues, i => i.Code == "calendar-event-apart");        // nothing was edited, so all parts are there
        return report;
    }
}
