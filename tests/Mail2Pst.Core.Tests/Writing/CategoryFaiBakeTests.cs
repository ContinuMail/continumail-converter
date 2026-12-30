// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.OutlookCategories;
using Microsoft.Data.Sqlite;
using MimeKit;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Writing;

public class CategoryFaiBakeTests
{
    // A PST with a colour that Outlook does not have is kept back, in a folder of its own.
    private static string[] Written(string directory) => Directory.GetFiles(directory, "*.pst", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();

    private static string ReadList(string path)
    {
        var file = new PSTFile(path, FileAccess.Read);
        try
        {
            var calendar = file.TopOfPersonalFolders.FindChildFolder("Calendar");
            if (calendar == null || calendar.AssociatedMessageCount == 0) return "";
            return Encoding.UTF8.GetString(calendar.GetAssociatedMessage(0).PC.GetBytesProperty(PropertyID.PidTagRoamingXmlStream));
        }
        finally { file.CloseFile(); }
    }

    [Theory]
    [InlineData("outputs")]
    [InlineData("split")]
    [InlineData("conflict")]
    public void OnlyCategoriesUsedInThisPartArePublished(string mode)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var config = new ConversionConfig();
            foreach (string label in new[] { "Private", "Business" })
            {
                var folder = dir.CreateSubdirectory(label).FullName;
                string path = Path.Combine(folder, label + ".mbox");
                string name = mode == "conflict" ? "Shared" : label, key = new Mail2Pst.Core.Reverse.TagTable().KeyFor(name)!;
                File.Move(WriteLargeMbox(folder, 1, mode == "split" ? 700 : 1, key), path);
                string colour = label == "Private" ? "#d6252e" : "#4ab63f";
                File.WriteAllText(Path.Combine(folder, ".continumail-tags.json"),
                    $$"""{"schemaVersion":1,"tags":[{"key":"{{key}}","name":"{{name}}","color":"{{colour}}"},{"key":"cmtag_45xcluded","name":"Excluded","color":"#d6252e"}]}""");
                if (config.Outputs.Count == 0 || mode == "outputs")
                    config.Outputs.Add(new() { Name = label, MaxSizeMB = mode == "split" ? 1 : 100 });
                config.Outputs[^1].Sources.Add(new() { Path = path, Type = "mbox" });
            }
            string output = dir.CreateSubdirectory("out").FullName;
            var report = new ConversionRunner().Run(config, output);
            if (mode == "conflict")
            {
                Assert.Contains(report.Issues, i => i.Code == "category-color-conflict");
                Assert.Contains("Shared", ReadList(Assert.Single(report.OutputFiles)));
                return;
            }
            Assert.Equal(2, report.OutputFiles.Count);
            string first = ReadList(report.OutputFiles[0]), second = ReadList(report.OutputFiles[1]);
            Assert.Contains("Private", first);
            Assert.Contains("Business", second);
            Assert.DoesNotContain("Business", first);
            Assert.DoesNotContain("Private", second);
            Assert.DoesNotContain("Excluded", first + second);
            // One name, in two tables. Without a word nobody would know that a tag of the user is gone.
            var omitted = Assert.Single(report.Issues, i => i.Code == "unused-categories-omitted");
            Assert.Equal((1, Mail2Pst.Core.Reporting.IssueOrigin.Notice), (omitted.Count, omitted.Origin));
        }
        finally { dir.Delete(true); }
    }

    // A profile whose prefs.js gives one mail tag a colour. No tagged messages are needed — the
    // mail-tag colour comes from the tag DEFINITION in prefs.js.
    private static string WriteProfileWithColouredTag(string root)
    {
        string profile = Path.Combine(root, "profile");
        Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(profile, "prefs.js"),
            "user_pref(\"mailnews.tags.$label1.tag\", \"Important\");\n" +
            "user_pref(\"mailnews.tags.$label1.color\", \"#FF0000\");\n");
        return profile;
    }

    private static ConversionConfig MailOnlyConfig(string? profilePath, string groupName = "Personal", int maxSizeMB = 100)
    {
        string mbox = Path.Combine(AppContext.BaseDirectory, "fixtures", "sample.mbox");
        return new ConversionConfig
        {
            ProfilePath = profilePath,
            Outputs = new List<OutputGroupConfig>
            {
                new()
                {
                    Name = groupName,
                    MaxSizeMB = maxSizeMB,
                    FolderMapping = FolderMappingMode.Mirror,
                    Sources = new List<SourceConfig> { new() { Type = "mbox", Path = mbox } },
                },
            },
        };
    }

    [Fact]
    public void Mail_only_conversion_with_coloured_tag_bakes_fai_into_a_created_calendar_folder()
    {
        string root = Path.Combine(Path.GetTempPath(), $"bake-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string outDir = Path.Combine(root, "out");
        Directory.CreateDirectory(outDir);
        try
        {
            var config = MailOnlyConfig(WriteProfileWithColouredTag(root));
            config.IncludeAllCategories = true;
            new ConversionRunner().Run(config, outDir);
            string pst = Written(outDir)[0];

            var file = new PSTFile(pst, FileAccess.Read, WriterCompatibilityMode.Outlook2007RTM);
            PSTFolder calendar = file.TopOfPersonalFolders.FindChildFolder("Calendar");
            Assert.NotNull(calendar);                                   // created for the FAI (mail-only store)
            Assert.Equal(1, calendar!.AssociatedMessageCount);
            MessageObject fai = calendar.GetAssociatedMessage(0);
            Assert.Equal(CategoryListFaiWriter.CategoryListMessageClass,
                fai.PC.GetStringProperty(PropertyID.PidTagMessageClass));
            Assert.Contains("name=\"Important\"",
                Encoding.UTF8.GetString(fai.PC.GetBytesProperty(PropertyID.PidTagRoamingXmlStream)));
            file.CloseFile();
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // -----------------------------------------------------------------------
    // Appointment case — the fixed EnsureCalendarFolder must host the FAI in a dedicated
    // TOP-LEVEL "Calendar" folder, separate from the appointment's own nested event tree
    // (default ["Calendars", CalId] per MappingEngine). This is the case that exposed the
    // original direct-child-only scan bug (the event folder is a grandchild of the root).
    // -----------------------------------------------------------------------

    [Fact]
    public void Appointment_conversion_bakes_fai_into_dedicated_top_level_Calendar_separate_from_events()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"m2p-bakeappt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string dbPath = MakeCalStoreWithCategorisedAppointment();
        string outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(outDir);
        try
        {
            var report = RunAppointmentConvertWith(dbPath, "test-cal", outDir);
            Assert.Equal(1, report.AppointmentsConverted);
            Assert.Contains("Meeting", report.CalendarCategoryNames);

            string pst = Written(outDir)[0];
            var file = new PSTFile(pst, FileAccess.Read, WriterCompatibilityMode.Outlook2007RTM);

            // 1. The FAI host: a dedicated top-level "Calendar" folder (IPF.Appointment), with
            //    exactly the one baked FAI whose XML mentions the appointment's category.
            PSTFolder calendar = file.TopOfPersonalFolders.FindChildFolder("Calendar");
            Assert.NotNull(calendar);
            Assert.Equal(PSTFolder.GetContainerClass(FolderItemTypeName.Appointment), calendar!.ContainerClass);
            Assert.Equal(1, calendar.AssociatedMessageCount);
            MessageObject fai = calendar.GetAssociatedMessage(0);
            Assert.Equal(CategoryListFaiWriter.CategoryListMessageClass,
                fai.PC.GetStringProperty(PropertyID.PidTagMessageClass));
            Assert.Contains("name=\"Meeting\"",
                Encoding.UTF8.GetString(fai.PC.GetBytesProperty(PropertyID.PidTagRoamingXmlStream)));

            // 2. The nested event tree exists separately — "Calendar" (FAI host) and
            //    "Calendars" (events) are distinct folders.
            PSTFolder calendarsRoot = file.TopOfPersonalFolders.FindChildFolder("Calendars");
            Assert.NotNull(calendarsRoot);

            file.CloseFile();
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>
    /// A minimal Thunderbird calendar SQLite store with one event carrying a CATEGORIES
    /// property, so mapping produces a categorised AppointmentRecord (drives a colour plan).
    /// Schema mirrors ConversionRunnerCalendarAttachmentTests.CreateCalSchema.
    /// </summary>
    private static string MakeCalStoreWithCategorisedAppointment()
    {
        string path = Path.Combine(Path.GetTempPath(), $"cal-bakefai-{Guid.NewGuid():N}.sqlite");
        using var conn = new SqliteConnection($"Data Source={path}");
        conn.Open();

        void X(string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        X("CREATE TABLE cal_events (cal_id TEXT,id TEXT,time_created INTEGER,last_modified INTEGER,title TEXT,priority INTEGER,privacy TEXT,ical_status TEXT,flags INTEGER,event_start INTEGER,event_end INTEGER,event_stamp INTEGER,event_start_tz TEXT,event_end_tz TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,alarm_last_ack INTEGER,offline_journal INTEGER);");
        X("CREATE TABLE cal_todos (cal_id TEXT,id TEXT,time_created INTEGER,last_modified INTEGER,title TEXT,priority INTEGER,privacy TEXT,ical_status TEXT,flags INTEGER,todo_entry INTEGER,todo_due INTEGER,todo_completed INTEGER,todo_complete INTEGER,todo_entry_tz TEXT,todo_due_tz TEXT,todo_completed_tz TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,alarm_last_ack INTEGER,todo_stamp INTEGER,offline_journal INTEGER);");
        X("CREATE TABLE cal_recurrence (item_id TEXT,cal_id TEXT,icalString TEXT);");
        X("CREATE TABLE cal_attendees (item_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,cal_id TEXT,icalString TEXT);");
        X("CREATE TABLE cal_alarms (cal_id TEXT,item_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,icalString TEXT);");
        X("CREATE TABLE cal_attachments (item_id TEXT,cal_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,icalString TEXT);");
        X("CREATE TABLE cal_relations (cal_id TEXT,item_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,icalString TEXT);");
        X("CREATE TABLE cal_properties (item_id TEXT,key TEXT,value BLOB,recurrence_id INTEGER,recurrence_id_tz TEXT,cal_id TEXT);");
        X("CREATE TABLE cal_parameters (cal_id TEXT,item_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,key1 TEXT,key2 TEXT,value TEXT);");

        long start = MicrosFor(2026, 7, 9, 9, 0);
        long end = MicrosFor(2026, 7, 9, 10, 0);
        X($"INSERT INTO cal_events (cal_id,id,title,flags,event_start,event_end,event_start_tz) " +
          $"VALUES ('test-cal','bakefai-01@example.com','Categorised Event',0,{start},{end},'UTC');");
        X("INSERT INTO cal_properties (item_id,cal_id,key,value,recurrence_id,recurrence_id_tz) " +
          "VALUES ('bakefai-01@example.com','test-cal','CATEGORIES','Meeting,Suppliers',NULL,NULL);");

        return path;
    }

    // No ProfilePath: CategoryFaiPlanner hash-resolves a colour from the category name alone.
    private static Mail2Pst.Core.Reporting.ConversionReport RunAppointmentConvertWith(
        string dbPath, string calId, string outputDir)
    {
        var config = new ConversionConfig
        {
            Outputs = new List<OutputGroupConfig>
            {
                new()
                {
                    Name = "Out",
                    Sources = new List<SourceConfig>(),
                    Calendars = new List<CalendarSourceConfig>
                    {
                        new()
                        {
                            StorePath = dbPath,
                            CalId = calId,
                            IncludeAppointments = true,
                            IncludeTasks = false,
                            AppointmentFolderPath = new[] { "Calendars", "TestCal" },
                        },
                    },
                },
            },
        };
        return new ConversionRunner().Run(config, outputDir);
    }

    private static long MicrosFor(int year, int month, int day, int hour = 0, int minute = 0) =>
        new DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.Zero)
            .ToUnixTimeMilliseconds() * 1000L;

    // -----------------------------------------------------------------------
    // A star is a native flag, so mail without tags needs no category list and no folder to hold one.
    // -----------------------------------------------------------------------

    [Fact]
    public void Mail_conversion_without_categories_adds_no_calendar_folder()
    {
        string root = Path.Combine(Path.GetTempPath(), $"bake-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string outDir = Path.Combine(root, "out");
        Directory.CreateDirectory(outDir);
        try
        {
            var config = MailOnlyConfig(profilePath: null);
            new ConversionRunner().Run(config, outDir);
            string pst = Written(outDir)[0];

            var file = new PSTFile(pst, FileAccess.Read, WriterCompatibilityMode.Outlook2007RTM);
            Assert.Null(file.TopOfPersonalFolders.FindChildFolder("Calendar"));
            file.CloseFile();
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // -----------------------------------------------------------------------
    // Task + appointment categories — proves that BOTH calendar-item kinds (not just mail
    // tags) feed into the same top-level "Calendar" FAI. A single CalendarSourceConfig with
    // IncludeTasks + IncludeAppointments both on, pointed at a store with one categorised
    // todo ("Suppliers") and one categorised event ("Meeting"). No profile needed —
    // CategoryFaiPlanner hash-resolves a colour from the category name alone.
    // -----------------------------------------------------------------------

    [Fact]
    public void Task_and_appointment_categories_are_baked()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"m2p-bakeboth-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string dbPath = MakeCalStoreWithTaskAndAppointmentCategories();
        string outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(outDir);
        try
        {
            var config = new ConversionConfig
            {
                Outputs = new List<OutputGroupConfig>
                {
                    new()
                    {
                        Name = "Out",
                        Sources = new List<SourceConfig>(),
                        Calendars = new List<CalendarSourceConfig>
                        {
                            new()
                            {
                                StorePath = dbPath,
                                CalId = "test-cal",
                                IncludeAppointments = true,
                                IncludeTasks = true,
                                AppointmentFolderPath = new[] { "Calendars", "TestCal" },
                                TaskFolderPath = new[] { "Tasks", "TestTasks" },
                            },
                        },
                    },
                },
            };
            var report = new ConversionRunner().Run(config, outDir);
            Assert.Equal(1, report.AppointmentsConverted);
            Assert.Equal(1, report.TasksConverted);
            Assert.Contains("Meeting", report.CalendarCategoryNames);
            Assert.Contains("Suppliers", report.CalendarCategoryNames);

            string pst = Written(outDir)[0];
            var file = new PSTFile(pst, FileAccess.Read, WriterCompatibilityMode.Outlook2007RTM);
            PSTFolder calendar = file.TopOfPersonalFolders.FindChildFolder("Calendar");
            Assert.NotNull(calendar);
            Assert.Equal(1, calendar!.AssociatedMessageCount);
            MessageObject fai = calendar.GetAssociatedMessage(0);
            string xml = Encoding.UTF8.GetString(fai.PC.GetBytesProperty(PropertyID.PidTagRoamingXmlStream));
            Assert.Contains("name=\"Meeting\"", xml);
            Assert.Contains("name=\"Suppliers\"", xml);
            file.CloseFile();
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
        }
    }

    /// <summary>
    /// A calendar SQLite store with one categorised event ("Meeting") and one categorised
    /// todo ("Suppliers") on the same cal_id — so a single CalendarSourceConfig with both
    /// IncludeAppointments and IncludeTasks on yields one of each kind, each with a distinct
    /// category, proving both flow into the same baked FAI.
    /// </summary>
    private static string MakeCalStoreWithTaskAndAppointmentCategories()
    {
        string path = Path.Combine(Path.GetTempPath(), $"cal-bakefai-both-{Guid.NewGuid():N}.sqlite");
        using var conn = new SqliteConnection($"Data Source={path}");
        conn.Open();

        void X(string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        X("CREATE TABLE cal_events (cal_id TEXT,id TEXT,time_created INTEGER,last_modified INTEGER,title TEXT,priority INTEGER,privacy TEXT,ical_status TEXT,flags INTEGER,event_start INTEGER,event_end INTEGER,event_stamp INTEGER,event_start_tz TEXT,event_end_tz TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,alarm_last_ack INTEGER,offline_journal INTEGER);");
        X("CREATE TABLE cal_todos (cal_id TEXT,id TEXT,time_created INTEGER,last_modified INTEGER,title TEXT,priority INTEGER,privacy TEXT,ical_status TEXT,flags INTEGER,todo_entry INTEGER,todo_due INTEGER,todo_completed INTEGER,todo_complete INTEGER,todo_entry_tz TEXT,todo_due_tz TEXT,todo_completed_tz TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,alarm_last_ack INTEGER,todo_stamp INTEGER,offline_journal INTEGER);");
        X("CREATE TABLE cal_recurrence (item_id TEXT,cal_id TEXT,icalString TEXT);");
        X("CREATE TABLE cal_attendees (item_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,cal_id TEXT,icalString TEXT);");
        X("CREATE TABLE cal_alarms (cal_id TEXT,item_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,icalString TEXT);");
        X("CREATE TABLE cal_attachments (item_id TEXT,cal_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,icalString TEXT);");
        X("CREATE TABLE cal_relations (cal_id TEXT,item_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,icalString TEXT);");
        X("CREATE TABLE cal_properties (item_id TEXT,key TEXT,value BLOB,recurrence_id INTEGER,recurrence_id_tz TEXT,cal_id TEXT);");
        X("CREATE TABLE cal_parameters (cal_id TEXT,item_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,key1 TEXT,key2 TEXT,value TEXT);");

        long start = MicrosFor(2026, 7, 9, 9, 0);
        long end = MicrosFor(2026, 7, 9, 10, 0);
        X($"INSERT INTO cal_events (cal_id,id,title,flags,event_start,event_end,event_start_tz) " +
          $"VALUES ('test-cal','bakefai-both-event-01@example.com','Categorised Event',0,{start},{end},'UTC');");
        X("INSERT INTO cal_properties (item_id,cal_id,key,value,recurrence_id,recurrence_id_tz) " +
          "VALUES ('bakefai-both-event-01@example.com','test-cal','CATEGORIES','Meeting',NULL,NULL);");

        long due = MicrosFor(2026, 7, 31);
        X($"INSERT INTO cal_todos (cal_id,id,title,flags,todo_due) " +
          $"VALUES ('test-cal','bakefai-both-todo-01@example.com','Categorised Task',0,{due});");
        X("INSERT INTO cal_properties (item_id,cal_id,key,value,recurrence_id,recurrence_id_tz) " +
          "VALUES ('bakefai-both-todo-01@example.com','test-cal','CATEGORIES','Suppliers',NULL,NULL);");

        return path;
    }

    // -----------------------------------------------------------------------
    // Cross-group union — a multi-output-group conversion must bake the SAME global union of
    // categories into EVERY output PST, not just the categories that group's own sources
    // produced. Outlook renders the master category list from whichever store is primary, so
    // whichever PST the user makes primary must carry every category from every group. This is
    // the case that would FAIL under the old per-group FAI computation (each group only got its
    // own subset).
    // -----------------------------------------------------------------------

    [Fact]
    public void Explicit_opt_in_shares_the_union_between_groups()
    {
        string root = Path.Combine(Path.GetTempPath(), $"bake-union-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string outDir = Path.Combine(root, "out");
        Directory.CreateDirectory(outDir);
        string dbPath = MakeCalStoreWithCategorisedAppointment();
        try
        {
            var config = new ConversionConfig
            {
                ProfilePath = WriteProfileWithColouredTag(root),
                IncludeAllCategories = true,
                Outputs = new List<OutputGroupConfig>
                {
                    new()
                    {
                        Name = "Mail",
                        FolderMapping = FolderMappingMode.Mirror,
                        Sources = new List<SourceConfig>
                        {
                            new() { Type = "mbox", Path = Path.Combine(AppContext.BaseDirectory, "fixtures", "sample.mbox") },
                        },
                    },
                    new()
                    {
                        Name = "Cal",
                        Sources = new List<SourceConfig>(),
                        Calendars = new List<CalendarSourceConfig>
                        {
                            new()
                            {
                                StorePath = dbPath,
                                CalId = "test-cal",
                                IncludeAppointments = true,
                                IncludeTasks = false,
                                AppointmentFolderPath = new[] { "Calendars", "TestCal" },
                            },
                        },
                    },
                },
            };

            new ConversionRunner().Run(config, outDir);

            string mailPst = Written(outDir).Single(f => Path.GetFileName(f) == "Mail.pst");
            string calPst = Written(outDir).Single(f => Path.GetFileName(f) == "Cal.pst");
            Assert.True(File.Exists(mailPst));
            Assert.True(File.Exists(calPst));

            foreach (string pst in new[] { mailPst, calPst })
            {
                var file = new PSTFile(pst, FileAccess.Read, WriterCompatibilityMode.Outlook2007RTM);
                PSTFolder calendar = file.TopOfPersonalFolders.FindChildFolder("Calendar");
                Assert.NotNull(calendar);
                Assert.Equal(1, calendar!.AssociatedMessageCount);
                MessageObject fai = calendar.GetAssociatedMessage(0);
                string xml = Encoding.UTF8.GetString(fai.PC.GetBytesProperty(PropertyID.PidTagRoamingXmlStream));
                Assert.Contains("name=\"Important\"", xml);   // mail tag (from the "Mail" group's profile)
                Assert.Contains("name=\"Meeting\"", xml);     // calendar category (from the "Cal" group)
                file.CloseFile();
            }
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
            try { if (File.Exists(dbPath)) File.Delete(dbPath); } catch { }
        }
    }

    // -----------------------------------------------------------------------
    // Multi-PST split — every part with a coloured tag gets its own "Calendar" FAI.
    // -----------------------------------------------------------------------

    // Build a small mbox of `count` messages, each carrying a ~`attachKB` KB attachment, so a
    // small MaxSizeMB cap forces the output PST to split into multiple parts. Mirrors
    // SplitRoundTripTests.WriteLargeMbox (tests/Mail2Pst.Integration.Tests/SplitRoundTripTests.cs).
    private static string WriteLargeMbox(string dir, int count, int attachKB, string key = "$label1")
    {
        string path = Path.Combine(dir, "large.mbox");
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        var blob = new byte[attachKB * 1024];
        new Random(1234).NextBytes(blob);

        for (int i = 0; i < count; i++)
        {
            var msg = new MimeMessage();
            msg.From.Add(new MailboxAddress("Sender", "sender@example.com"));
            msg.To.Add(new MailboxAddress("Recipient", "recipient@example.com"));
            msg.Subject = $"Large message {i}";
            msg.Headers.Add("X-Mozilla-Keys", key);
            msg.Date = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(i);
            msg.MessageId = $"large{i}@example.com";

            var body = new TextPart("plain") { Text = $"Body of message {i}." };
            var attachment = new MimePart("application", "octet-stream")
            {
                Content = new MimeContent(new MemoryStream(blob)),
                ContentDisposition = new ContentDisposition(ContentDisposition.Attachment) { FileName = $"blob{i}.bin" },
                ContentTransferEncoding = ContentEncoding.Base64,
            };
            msg.Body = new Multipart("mixed") { body, attachment };

            byte[] from = Encoding.ASCII.GetBytes($"From sender@example.com Mon Jan  1 00:{i:D2}:00 2024\r\n");
            fs.Write(from, 0, from.Length);
            msg.WriteTo(fs);
            fs.WriteByte((byte)'\r'); fs.WriteByte((byte)'\n');
        }
        return path;
    }

    [Fact]
    public void Size_split_bakes_the_fai_into_every_part()
    {
        string root = Path.Combine(Path.GetTempPath(), $"bake-split-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string outDir = Path.Combine(root, "out");
        Directory.CreateDirectory(outDir);
        try
        {
            // Keep minimal: smallest count/size that deterministically yields >=2 parts (as in
            // SplitRoundTripTests) with attachments large enough to blow through MaxSizeMB=1.
            string mbox = WriteLargeMbox(root, count: 6, attachKB: 700); // ~4.2 MB of attachments
            var config = new ConversionConfig
            {
                ProfilePath = WriteProfileWithColouredTag(root),
                Outputs = new List<OutputGroupConfig>
                {
                    new()
                    {
                        Name = "Archive",
                        MaxSizeMB = 1,
                        FolderMapping = FolderMappingMode.Mirror,
                        Sources = new List<SourceConfig> { new() { Type = "mbox", Path = mbox } },
                    },
                },
            };

            new ConversionRunner().Run(config, outDir);
            string[] parts = Written(outDir);
            Assert.True(parts.Length >= 2, $"expected a split (>=2 parts), got {parts.Length}");

            foreach (string pst in parts)
            {
                var file = new PSTFile(pst, FileAccess.Read, WriterCompatibilityMode.Outlook2007RTM);
                PSTFolder calendar = file.TopOfPersonalFolders.FindChildFolder("Calendar");
                Assert.True(calendar is not null, $"part '{pst}' has no top-level Calendar folder");
                Assert.Equal(1, calendar!.AssociatedMessageCount);
                MessageObject fai = calendar.GetAssociatedMessage(0);
                string xml = Encoding.UTF8.GetString(fai.PC.GetBytesProperty(PropertyID.PidTagRoamingXmlStream));
                Assert.Contains("name=\"Important\"", xml);
                file.CloseFile();
            }
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
