// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Mail2Pst.Core.Tests.Discovery;
using Microsoft.Data.Sqlite;
using PSTFileFormat;
using Xunit;
using static Mail2Pst.Core.Tests.Cli.ExportCommandE2ETests;

namespace Mail2Pst.Core.Tests.Cli;

/// <summary>Parts of a profile that were left out while the run said "complete". Each test starts at the profile itself.</summary>
public sealed class ForgottenContentE2ETests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    public void Dispose() { SqliteConnection.ClearAllPools(); root.Delete(true); }

    private const string Mail = "From - Mon Jan  1 10:00:00 2024\r\nX-Mozilla-Status: 0001\r\nX-Mozilla-Status2: 00000000\r\nFrom: a@example.org\r\n" +
        "Date: Mon, 01 Jan 2024 10:00:00 +0000\r\nMessage-ID: <{0}@example.org>\r\nSubject: {0}\r\n\r\nBody\r\n\r\n";

    private string Profile(string prefs)
    {
        string profile = root.CreateSubdirectory("profile").FullName;
        Put("Mail/Local Folders/Inbox", string.Format(Mail, "local"));
        File.WriteAllText(Path.Combine(profile, "prefs.js"), prefs);
        return profile;
    }

    private void Put(string file, string content)
    {
        string path = Path.Combine(root.FullName, "profile", file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string Calendar(string id, string type, bool cached = false) =>
        $"user_pref(\"calendar.registry.{id}.name\", \"{id}\");\nuser_pref(\"calendar.registry.{id}.type\", \"{type}\");\n" + (cached ? $"user_pref(\"calendar.registry.{id}.cache.enabled\", true);\n" : "");

    private async Task<(int Exit, JsonElement Last, Dictionary<string, int> Folders)> Convert(params string[] input)
    {
        string output = Directory.CreateDirectory(Path.Combine(root.FullName, "out")).FullName;
        var run = await RunCliAsync(["convert", .. input, "--output", output]);
        JsonElement last = Events(run.stdout).Last();
        var folders = new Dictionary<string, int>();
        var pst = new PSTFile(Directory.GetFiles(output, "*.pst", SearchOption.AllDirectories).Single(), FileAccess.Read);
        try { Walk(pst.TopOfPersonalFolders, ""); } finally { pst.CloseFile(); }
        return (run.exit, last, folders);

        void Walk(PSTFolder parent, string above)
        {
            foreach (PSTFolder child in parent.GetChildFolders()) { folders[above + child.DisplayName] = child.MessageCount; Walk(child, above + child.DisplayName + "/"); }
        }
    }

    private static string[] Issues(JsonElement last, string about) => last.GetProperty("issues").EnumerateArray()
        .Where(i => i.GetProperty("code").GetString()!.Contains(about)).Select(i => $"{i.GetProperty("code").GetString()} {i.GetProperty("origin").GetString()} {i.GetProperty("count").GetInt32()}").ToArray();

    [Fact]
    public async Task EmptyCalendarOfTheProfile_IsAnEmptyFolder()
    {
        string profile = Profile(Calendar("Filled", "storage") + Calendar("Home", "storage"));
        DiscoverCalendarsTests.MakeCalStore(Path.Combine(Directory.CreateDirectory(Path.Combine(profile, "calendar-data")).FullName, "local.sqlite"), "Filled");
        var (exit, last, folders) = await Convert("--profile", profile);
        Assert.Equal(1, folders["Calendars/Filled"]);
        Assert.Equal(0, folders["Calendars/Home"]);
        Assert.Equal(0, exit);
        Assert.Empty(Issues(last, "calendar"));
    }

    /// <summary>Nobody knows whether such a calendar is empty, or was never loaded.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ServerCalendarWithNothingStoredHere_IsReported(bool config)
    {
        string profile = Profile(Calendar("Filled", "storage") + Calendar("Work", "caldav", cached: true));
        string data = Directory.CreateDirectory(Path.Combine(profile, "calendar-data")).FullName;
        DiscoverCalendarsTests.MakeCalStore(Path.Combine(data, "local.sqlite"), "Filled");
        DiscoverCalendarsTests.MakeCalStore(Path.Combine(data, "cache.sqlite"), "", addEvent: false);
        string[] input = ["--profile", profile];
        if (config)     // as the app does it
        {
            string file = Path.Combine(root.FullName, "config.json");
            File.WriteAllText(file, JsonSerializer.Serialize(new
            {
                profilePath = profile,
                outputs = new[] { new { name = "Out", sources = new[] { new { path = Path.Combine(profile, "Mail/Local Folders/Inbox"), type = "mbox", targetFolderPath = new[] { "Inbox" } } },
                    calendars = new[] { new { storePath = Path.Combine(data, "cache.sqlite"), calId = "Work", includeAppointments = true, appointmentFolderPath = new[] { "Calendars", "Work" } } } } },
            }));
            input = ["--config", file];
        }
        var (exit, last, folders) = await Convert(input);
        Assert.Equal(["profile-calendar-nothing-stored unavailable 1"], Issues(last, "calendar"));
        Assert.Equal(4, exit);
        Assert.Equal(0, folders["Calendars/Work"]);
    }

    /// <summary>As Thunderbird 162 stores it when something is deleted while the server cannot be reached: it is hidden, and goes away with the next sync.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatWasDeletedOffline_DoesNotComeBack(bool otherTask)
    {
        string profile = Profile(Calendar("Filled", "storage"));
        string store = Path.Combine(Directory.CreateDirectory(Path.Combine(profile, "calendar-data")).FullName, "local.sqlite");
        DiscoverCalendarsTests.MakeCalStore(store, "Filled");
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={store};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                INSERT INTO cal_events (cal_id,id,title,flags,event_start,event_end,event_start_tz,recurrence_id,offline_journal) VALUES
                  ('Filled','gone','Gone',0,1782810000000000,1782811800000000,'UTC',NULL,4),
                  ('Filled','row','Series',16,1782810000000000,1782811800000000,'UTC',NULL,4), ('Filled','row','Moved',0,1782896400000000,1782898200000000,'UTC',1782896400000000,4),
                  ('Filled','new','New',0,1782810000000000,1782811800000000,'UTC',NULL,1), ('Filled','edited','Edited',0,1782810000000000,1782811800000000,'UTC',NULL,2);
                INSERT INTO cal_todos (cal_id,id,title,flags,offline_journal) VALUES ('Filled','job','Job',0,4), ('Filled','kept','Kept',0,1);
                """ + (otherTask ? "" : "DELETE FROM cal_todos WHERE id = 'kept';");
            cmd.ExecuteNonQuery();
        }
        var (exit, last, _) = await Convert("--profile", profile);
        Assert.Equal(["calendar-item-deleted-offline notice 3"], Issues(last, "calendar-item"));
        Assert.Equal((3, otherTask ? 1 : 0), (last.GetProperty("appointmentsConverted").GetInt32(), last.GetProperty("tasksConverted").GetInt32()));
        Assert.Equal(0, exit);
    }

    [Theory]
    [InlineData("profile", true)]
    [InlineData("config", true)]
    [InlineData("--no-contacts", false)]
    public async Task AddressBookWhoseFileIsGone_IsReported(string how, bool reported)
    {
        string profile = Profile("user_pref(\"ldap_2.servers.Old.filename\", \"impab.sqlite\");\n");
        string book = Path.Combine(profile, "abook.sqlite");
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={book};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TABLE properties(card TEXT,name TEXT,value TEXT)";
            cmd.ExecuteNonQuery();
        }
        string[] input = how == "--no-contacts" ? ["--profile", profile, how] : ["--profile", profile];
        if (how == "config")     // as the app does it
        {
            string file = Path.Combine(root.FullName, "config.json");
            File.WriteAllText(file, JsonSerializer.Serialize(new
            {
                profilePath = profile,
                outputs = new[] { new { name = "Out", sources = new[] { new { path = Path.Combine(profile, "Mail/Local Folders/Inbox"), type = "mbox", targetFolderPath = new[] { "Inbox" } } },
                    contacts = new[] { new { path = book, format = "thunderbird-sqlite", targetFolderPath = new[] { "Contacts", "Own" } } } } },
            }));
            input = ["--config", file];
        }
        var (exit, last, _) = await Convert(input);
        Assert.Equal(reported ? ["profile-addressbook-file-missing unavailable 1"] : [], Issues(last, "addressbook"));
        Assert.Equal(reported ? 4 : 0, exit);
    }

    [Fact]
    public async Task CalendarFileThatIsGone_IsReported()
    {
        var (exit, last, _) = await Convert("--profile", Profile(Calendar("Home", "storage")));
        Assert.Equal(["profile-calendar-nothing-stored unavailable 1"], Issues(last, "calendar"));
        Assert.Equal(4, exit);
    }

    /// <summary>Outlook shows a text up to the first NUL. It was stored with it, and the run was called complete.</summary>
    [Fact]
    public async Task TextWithANul_IsWholeInEveryKindOfItem_AndStandsInAFieldAsItWas()
    {
        string profile = Profile(Calendar("Home", "storage"));
        string store = Path.Combine(Directory.CreateDirectory(Path.Combine(profile, "calendar-data")).FullName, "local.sqlite");
        DiscoverCalendarsTests.MakeCalStore(store, "Home", addTodo: true);
        Run(store, "UPDATE cal_events SET title = 'E' || char(0) || 'vent\\x'; UPDATE cal_todos SET title = 'T' || char(0) || 'odo\\x';");
        Run(Path.Combine(profile, "abook.sqlite"), """
            CREATE TABLE properties (card TEXT, name TEXT, value TEXT);
            CREATE TABLE lists (uid TEXT PRIMARY KEY, name TEXT, nickName TEXT, description TEXT);
            CREATE TABLE list_cards (list TEXT, card TEXT, PRIMARY KEY(list, card));
            INSERT INTO properties VALUES ('m', '_vCard', 'BEGIN:VCARD' || char(10) || 'FN:C' || char(0) || 'ontact\\x' || char(10) || 'EMAIL:bo@example.com' || char(10) || 'END:VCARD');
            INSERT INTO lists VALUES ('l', 'L' || char(0) || 'ist\x', '', '');
            INSERT INTO list_cards VALUES ('l', 'm');
            """);
        var (exit, last, _) = await Convert("--profile", profile);
        Assert.Equal(0, exit);
        Assert.Equal(["control-characters-hidden notice 4"], Issues(last, "control"));

        var texts = new List<string>();
        var pst = new PSTFile(Directory.GetFiles(root.FullName, "*.pst", SearchOption.AllDirectories).Single(), FileAccess.Read);
        try { Walk(pst.TopOfPersonalFolders); } finally { pst.CloseFile(); }
        Assert.DoesNotContain(texts, t => t.Contains('\0'));
        foreach (string name in new[] { "Event", "Todo", "Contact", "List" })
        {
            Assert.Contains(name + "\\x", texts);
            Assert.Contains($"{name[0]}\\0{name[1..]}\\\\x", texts);
        }

        void Walk(PSTFolder folder)
        {
            for (int i = 0; i < folder.MessageCount; i++)
            {
                var pc = folder.GetMessage(i).PC;
                foreach (var record in pc.GetAllProperties().Where(r => r.wPropType == PropertyTypeName.PtypString)) texts.Add(pc.GetStringProperty(record.wPropId));
            }
            foreach (PSTFolder child in folder.GetChildFolders()) Walk(child);
        }
        static void Run(string path, string sql)
        {
            using var connection = new SqliteConnection($"Data Source={path}");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
    }

    /// <summary>The name of a file does not prove that it is the calendar. What it has is converted, but the run is not called complete.</summary>
    [Fact]
    public async Task CalendarFileFromAnotherPlace_IsConverted_AndNotCalledComplete()
    {
        string profile = Profile(Calendar("Home", "ics") + "user_pref(\"calendar.registry.Home.uri\", \"file:///C:/no/such/folder/home.ics\");\n");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(profile, "Calendars")).FullName, "home.ics"),
            "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//x//EN\r\nBEGIN:VEVENT\r\nUID:e1\r\nDTSTAMP:20270101T000000Z\r\nSUMMARY:One\r\nDTSTART:20270104T090000Z\r\nDTEND:20270104T100000Z\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n");
        var (exit, last, folders) = await Convert("--profile", profile);
        Assert.Equal(["profile-calendar-file-moved source 1"], Issues(last, "calendar"));
        Assert.Equal(("source-damaged", 3), (last.GetProperty("outcome").GetString(), exit));
        Assert.Equal(1, folders["Calendars/Home"]);
    }

    // On macOS only programs of .NET respect this lock, and a database is read there without it. So nobody may read the file either.
    private static FileStream Hold(string path)
    {
        var hold = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (OperatingSystem.IsMacOS()) File.SetUnixFileMode(path, UnixFileMode.None);
        return hold;
    }

    /// <summary>Another program can hold the file. That stopped the run before any mail was converted.</summary>
    [Theory]
    [InlineData("local.sqlite", false)]
    [InlineData("cache.sqlite", false)]
    [InlineData("local.sqlite", true)]
    [InlineData("cache.sqlite", true)]
    public async Task CalendarFileThatCannotBeOpened_IsReported_AndTheRestIsConverted(string held, bool config)
    {
        string profile = Profile(Calendar("Home", "storage") + Calendar("Work", "caldav", cached: true));
        string data = Directory.CreateDirectory(Path.Combine(profile, "calendar-data")).FullName;
        DiscoverCalendarsTests.MakeCalStore(Path.Combine(data, "local.sqlite"), "Home");
        DiscoverCalendarsTests.MakeCalStore(Path.Combine(data, "cache.sqlite"), "Work");
        SqliteConnection.ClearAllPools();
        string[] input = ["--profile", profile];
        if (config)     // the app asked for the calendars while the file was held, so the config has only the other one
        {
            string other = held == "local.sqlite" ? "cache.sqlite" : "local.sqlite", id = held == "local.sqlite" ? "Work" : "Home";
            string file = Path.Combine(root.FullName, "config.json");
            File.WriteAllText(file, JsonSerializer.Serialize(new
            {
                profilePath = profile,
                outputs = new[] { new { name = "Out", sources = new[] { new { path = Path.Combine(profile, "Mail/Local Folders/Inbox"), type = "mbox", targetFolderPath = new[] { "Inbox" } } },
                    calendars = new[] { new { storePath = Path.Combine(data, other), calId = id, includeAppointments = true, appointmentFolderPath = new[] { "Calendars", id } } } } },
            }));
            input = ["--config", file];
        }
        using var hold = Hold(Path.Combine(data, held));
        var (exit, last, folders) = await Convert(input);
        Assert.Equal(["profile-calendar-store-read-failed converter 1"], Issues(last, "calendar"));
        Assert.Equal(4, exit);
        Assert.Equal(1, folders.Single(f => f.Key.EndsWith("Inbox", StringComparison.Ordinal)).Value);
        Assert.Equal(1, folders[held == "local.sqlite" ? "Calendars/Work" : "Calendars/Home"]);
        Assert.False(folders.ContainsKey(held == "local.sqlite" ? "Calendars/Home" : "Calendars/Work"));     // an empty folder would say that the calendar is empty
    }

    [Theory]
    [InlineData("abook.sqlite", "address-book-read-failed")]
    [InlineData("history.sqlite", "address-book-read-failed")]
    [InlineData("Mail/Local Folders/Inbox.msf", "msf-read-failed")]
    [InlineData("Mail/Local Folders/Sent", "profile-unreadable")]
    public async Task AnyOtherFileThatCannotBeOpened_IsReported_AndTheRestIsConverted(string held, string code)
    {
        string profile = Profile("user_pref(\"mail.shell.checkDefaultClient\", false);\n");
        Put("Mail/Local Folders/Sent", string.Format(Mail, "s1"));
        if (held.EndsWith(".msf", StringComparison.Ordinal)) Put(held, "// <!-- <mdb:mork:z v=\"1.4\"/> -->\n");
        if (held.EndsWith(".sqlite", StringComparison.Ordinal))
        {
            using var db = new SqliteConnection("Data Source=" + Path.Combine(profile, held));
            db.Open();
            using var make = db.CreateCommand();
            make.CommandText = "CREATE TABLE properties (card TEXT, name TEXT, value TEXT); CREATE TABLE lists (uid TEXT, name TEXT, nickName TEXT, description TEXT); CREATE TABLE list_cards (list TEXT, card TEXT); INSERT INTO properties VALUES ('c1','DisplayName','Anna');";
            make.ExecuteNonQuery();
            SqliteConnection.ClearAllPools();
        }
        using var hold = Hold(Path.Combine(profile, held));
        var (exit, last, folders) = await Convert("--profile", profile);
        Assert.Equal([$"{code} converter 1"], Issues(last, ""));
        Assert.Equal(4, exit);
        Assert.Equal(1, folders["Local Folders/Inbox"]);
    }

    private const string News = "user_pref(\"mail.server.server2.type\", \"nntp\");\nuser_pref(\"mail.server.server2.hostname\", \"news.example.com\");\n" +
        "user_pref(\"mail.server.server2.directory-rel\", \"[ProfD]News/news.example.com\");\n";

    [Fact]
    public async Task StoredMessagesOfANewsgroup_AreConverted()
    {
        string profile = Profile(News);
        Put("News/news.example.com.rc", "comp.test: 1-2\n");
        Put("News/newsrc-news.example.com", "comp.test: 1-2\n");
        Put("News/news.example.com/hostinfo.dat", "# News host information file.\n");
        Put("News/news.example.com/comp.test", string.Format(Mail, "n1") + string.Format(Mail, "n2"));
        var (exit, last, folders) = await Convert("--profile", profile);
        Assert.Equal(2, folders["news.example.com/comp.test"]);
        Assert.Equal(1, folders["Local Folders/Inbox"]);
        Assert.Equal(3, last.GetProperty("converted").GetInt32());
        Assert.Empty(Issues(last, "profile-"));
        Assert.Equal(["folder-list-missing notice 1"], Issues(last, "folder-"));     // only the index says how many there are
        Assert.Equal(0, exit);
    }

    /// <summary>Thunderbird keeps only the list of a newsgroup, unless the user asks for more.</summary>
    [Fact]
    public async Task NewsgroupThatWasNotDownloaded_IsNamedAndIsNoError()
    {
        string profile = Profile(News);
        Put("News/news.example.com/comp.test.msf", TestSupport.FolderStateProfiles.Index(3));
        var (exit, last, folders) = await Convert("--profile", profile);
        Assert.Equal(["mail-not-on-this-computer notice 3"], Issues(last, "mail-not"));
        Assert.Equal(0, exit);
        Assert.Equal(0, folders["news.example.com/comp.test"]);
    }

    [Fact]
    public async Task NewsServerWithNothingHere_IsNoError()
    {
        string profile = Profile(News);
        Directory.CreateDirectory(Path.Combine(profile, "News", "news.example.com"));
        Assert.Equal(0, (await Convert("--profile", profile)).Exit);
    }

    /// <summary>A mail folder of the user, or an exported one, can be called News.</summary>
    [Fact]
    public void FolderCalledNews_IsNoStore()
    {
        string tree = Path.Combine(root.FullName, "News", "old");
        Directory.CreateDirectory(tree);
        File.WriteAllText(Path.Combine(root.FullName, "News", "Letters"), string.Format(Mail, "a"));
        Assert.Equal("Letters", Assert.Single(Mail2Pst.Core.Discovery.MailProfileDiscovery.Discover(Path.Combine(root.FullName, "News")).Sources).DisplayName);
        Assert.False(Mail2Pst.Core.Parsing.FolderWithoutMail.IsInNewsStore(Path.Combine(tree, "x.msf")));
    }
}
