// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using Microsoft.Data.Sqlite;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Reporting;

/// <summary>Codes that the documents name and that no other test asks for. Each comes out of a whole run, with a source that causes it.</summary>
public sealed class NamedCodesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("m2p-codes-").FullName;
    public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(_dir, true); }

    private static string[] Codes(ConversionReport report) => report.Issues.Select(i => i.Code).Order().ToArray();
    private static string[] Codes(ExportReport report) => report.Issues.Select(i => i.Code).Order().ToArray();

    // ---- Mail to Outlook ----

    private const string Head = "From: Bo Example <bo@example.org>\nTo: Anna Example <anna@example.com>\nSubject: x\nDate: Tue, 05 Mar 2024 10:41:00 +0100\nMIME-Version: 1.0\n";

    private ConversionReport Import(string mail, string status = "0001")
    {
        string source = Path.Combine(_dir, "Inbox"), target = Path.Combine(_dir, Guid.NewGuid().ToString("N"));
        File.WriteAllText(source, $"From - Mon Jan 01 00:00:00 2024\nX-Mozilla-Status: {status}\n" + mail);
        return new ConversionRunner().Run(new ConversionConfig { Outputs = { new OutputGroupConfig { Name = "A", Sources = { new SourceConfig { Path = source, Type = "mbox" } } } } }, target);
    }

    private static string Nested(int depth) => depth == 0 ? "Subject: inmost\n\nText\n" : $"Subject: {depth}\nMIME-Version: 1.0\nContent-Type: message/rfc822\n\n{Nested(depth - 1)}";

    [Fact]
    public void Mail_inside_too_many_others_is_a_file()
    {
        Assert.DoesNotContain("attached-email-fallback", Codes(Import(Head + "Content-Type: message/rfc822\n\n" + Nested(15))));
        Assert.Contains("attached-email-fallback", Codes(Import(Head + "Content-Type: message/rfc822\n\n" + Nested(16))));
    }

    [Fact]
    public void A_field_with_an_address_that_cannot_be_read_is_named() =>
        Assert.Contains("address-list-partial", Codes(Import(Head.Replace("<anna@example.com>", "<anna@example.com>; Broken <<cleo@example.net; Dan <dan@example.net>") + "\nText\n")));

    [Fact]
    public void Text_with_too_many_tabs_is_named()
    {
        string Mail(int lines) => Head + "Content-Type: multipart/mixed; boundary=\"b\"\n\n--b\nContent-Type: text/html\n\n<p>Text</p>\n--b\nContent-Type: text/plain\n\n"
            + string.Concat(Enumerable.Repeat("a\tb\n", lines)) + "\n--b--\n";
        Assert.DoesNotContain("text-tabs-omitted", Codes(Import(Mail(100_000))));
        Assert.Contains("text-tabs-omitted", Codes(Import(Mail(120_000))));
    }

    [Fact]
    public void Mail_without_its_original_bytes_is_named()
    {
        string cur = Directory.CreateDirectory(Path.Combine(_dir, "Maildir", "cur")).FullName;
        File.WriteAllText(Path.Combine(cur, "1.eml"), (Head + "\nText\n").Replace('\n', '\r'));     // no mail program ends a line like this
        Assert.Contains("original-not-kept", Codes(new ConversionRunner().Run(new ConversionConfig { Outputs = { new OutputGroupConfig { Name = "A", Sources = { new SourceConfig { Path = Path.Combine(_dir, "Maildir"), Type = "maildir" } } } } }, Path.Combine(_dir, "pst"))));
    }

    [Fact]
    public void Mail_that_was_answered_and_forwarded_is_named() => Assert.Contains("forwarded-mark-hidden", Codes(Import(Head + "\nText\n", status: "1003")));

    // ---- Contacts and calendars to Outlook ----

    private ConversionReport Store(string name, string sql, Func<string, OutputGroupConfig> output)
    {
        string path = Path.Combine(_dir, name);
        using (var store = new SqliteConnection($"Data Source={path}"))
        {
            store.Open();
            using var command = store.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        return new ConversionRunner().Run(new ConversionConfig { Outputs = { output(path) } }, Path.Combine(_dir, "pst"));
    }

    /// <summary>A card in which nobody ever wrote anything costs nothing. One with a value that we cannot place, or that we cannot read, does.</summary>
    [Theory]
    [InlineData("('b','PopularityIndex','0')", true)]
    [InlineData("('b','_vCard','BEGIN:VCARD' || char(10) || 'VERSION:4.0' || char(10) || 'UID:b' || char(10) || 'END:VCARD')", true)]
    [InlineData("('b','_vCard','BEGIN:VCARD' || char(10) || 'VERSION:4.0' || char(10) || 'N:;;;;' || char(10) || 'FN:' || char(10) || 'EMAIL:' || char(10) || 'END:VCARD')", true)]
    [InlineData("('b','_vCard','')", true)]
    [InlineData("('b','_vCard','not a card, but words')", false)]
    [InlineData("('b','_vCard','BEGIN:VCARD')", false)]
    [InlineData("('b','_vCard','BEGIN:VCARD' || char(10) || 'VERSION:4.0' || char(10) || 'FN:')", false)]        // cut off
    [InlineData("('b','_vCard','BEGIN:VCARD' || char(10) || 'TEL;TYPE=secret-12345:' || char(10) || 'END:VCARD')", false)]
    [InlineData("(NULL,'DisplayName','Bo')", false)]
    public void An_empty_contact_is_named(string rows, bool empty)
    {
        ConversionReport report = Store("abook.sqlite", "CREATE TABLE properties(card TEXT,name TEXT,value TEXT); INSERT INTO properties VALUES('a','DisplayName','Anna')," + rows,
            path => new() { Name = "A", Contacts = [new() { Path = path, Format = "thunderbird-sqlite" }] });
        if (empty) Assert.Equal(1, report.ContactsConverted);
        Assert.Equal(empty ? (RunOutcome.CompleteWithLimitations, true) : (RunOutcome.Incomplete, false), (report.Outcome, Codes(report).Contains("contact-empty")));
    }

    /// <summary>The index of the address book has the name that the card does not have.</summary>
    [Theory]
    [InlineData("TEL;TYPE=cell:99")]
    [InlineData("VERSION:4.0")]
    public void A_card_without_a_name_gets_the_one_of_the_index(string line)
    {
        ConversionReport report = Store("abook.sqlite", $"CREATE TABLE properties(card TEXT,name TEXT,value TEXT); INSERT INTO properties VALUES('b','DisplayName','Bo'),('b','_vCard','BEGIN:VCARD' || char(10) || '{line}' || char(10) || 'END:VCARD')",
            path => new() { Name = "A", Contacts = [new() { Path = path, Format = "thunderbird-sqlite" }] });
        Assert.Equal(1, report.ContactsConverted);
        Assert.Equal((RunOutcome.CompleteWithLimitations, true), (report.Outcome, Codes(report).Contains("vcard-identity-fallback")));
    }

    private const string Tables = """
        CREATE TABLE cal_events (cal_id TEXT,id TEXT,time_created INTEGER,last_modified INTEGER,title TEXT,priority INTEGER,privacy TEXT,ical_status TEXT,flags INTEGER,event_start INTEGER,event_end INTEGER,event_stamp INTEGER,event_start_tz TEXT,event_end_tz TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,alarm_last_ack INTEGER,offline_journal INTEGER);
        CREATE TABLE cal_todos (cal_id TEXT,id TEXT,time_created INTEGER,last_modified INTEGER,title TEXT,priority INTEGER,privacy TEXT,ical_status TEXT,flags INTEGER,todo_entry INTEGER,todo_due INTEGER,todo_completed INTEGER,todo_complete INTEGER,todo_entry_tz TEXT,todo_due_tz TEXT,todo_completed_tz TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,alarm_last_ack INTEGER,todo_stamp INTEGER,offline_journal INTEGER);
        CREATE TABLE cal_recurrence (item_id TEXT,cal_id TEXT,icalString TEXT);
        CREATE TABLE cal_attendees (item_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,cal_id TEXT,icalString TEXT);
        CREATE TABLE cal_alarms (cal_id TEXT,item_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,icalString TEXT);
        CREATE TABLE cal_attachments (item_id TEXT,cal_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,icalString TEXT);
        CREATE TABLE cal_relations (cal_id TEXT,item_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,icalString TEXT);
        CREATE TABLE cal_properties (item_id TEXT,key TEXT,value BLOB,recurrence_id INTEGER,recurrence_id_tz TEXT,cal_id TEXT);
        CREATE TABLE cal_parameters (cal_id TEXT,item_id TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,key1 TEXT,key2 TEXT,value TEXT);
        """;

    /// <param name="start">Null when the store has none.</param>
    [Theory]
    [InlineData("event-start-substituted", false, null, 8, null)]
    [InlineData("recurrence-parse-failed", false, "2026-03-02T09:00", 0, "RRULE:FREQ=NEVER")]
    [InlineData("series-dates-unchecked", false, "2026-03-02T09:00", 0, "RRULE:FREQ=DAILY;INTERVAL=1000")]
    [InlineData("recurrence-cut-short", false, "2026-03-02T09:00", 0, "RRULE:FREQ=MONTHLY;INTERVAL=5;BYMONTH=1,2,4,5,7,8,10,11;BYMONTHDAY=4,5,8,16,21,22,23")]
    [InlineData("recurrence-cut-short", true, "2026-03-02T09:00", 0, "RRULE:FREQ=MONTHLY;INTERVAL=5;BYMONTH=1,2,4,5,7,8,10,11;BYMONTHDAY=4,5,8,16,21,22,23")]
    [InlineData("recurrence-end-added", true, "2026-03-02T09:00", 0, "RRULE:FREQ=HOURLY")]      // the hours that are another day here in summer no longer end early
    [InlineData("item-value-missing", false, "2026-03-02T09:00", 0, "BEGIN:VALARM\r\nTRIGGER:-PT99999999999H\r\nEND:VALARM")]     // no program can read this time
    public void An_item_of_a_calendar_is_named(string code, bool task, string? start, int flags, string? line)
    {
        string at = start is null ? "NULL" : ((DateTime.Parse(start, System.Globalization.CultureInfo.InvariantCulture) - DateTime.UnixEpoch).Ticks / 10).ToString();
        string[] codes = Codes(Store("local.sqlite", Tables + (task
            ? $"INSERT INTO cal_todos (cal_id,id,title,flags,todo_entry,todo_due,todo_entry_tz,todo_due_tz) VALUES ('c','e','E',{flags},{at},{at},'UTC','UTC');"
            : $"INSERT INTO cal_events (cal_id,id,title,flags,event_start,event_end,event_start_tz,event_end_tz) VALUES ('c','e','E',{flags},{at},{at}{(start is null ? "" : "+3600000000")},'UTC','UTC');")
            + (line is null ? "" : $"INSERT INTO {(line[0] == 'B' ? "cal_alarms" : "cal_recurrence")} (item_id,cal_id,icalString) VALUES ('e','c','{line}');"),
            path => new() { Name = "A", Calendars = [new() { StorePath = path, CalId = "c", IncludeAppointments = !task, IncludeTasks = task, AppointmentFolderPath = ["Calendar"], TaskFolderPath = ["Tasks"] }] }));
        Assert.True(codes.Contains(code), string.Join(" ", codes));
    }

    /// <summary>The rule of a task that cannot repeat in Outlook is in a field, so nothing is lost. A rule that nobody can read still holds the result back.</summary>
    [Theory]
    [InlineData("task-completed-recurrence", "'COMPLETED'", "1772442000000000", "RRULE:FREQ=WEEKLY", true)]
    [InlineData("task-recurrence-anchor-missing", "NULL", "NULL", "RRULE:FREQ=WEEKLY", true)]
    [InlineData("task-recurrence-parse-failed", "NULL", "1772442000000000", "RRULE:FREQ=NEVER", false)]
    public void A_task_that_cannot_repeat_in_Outlook_is_published(string code, string status, string at, string rule, bool published)
    {
        ConversionReport report = Store("local.sqlite", Tables + $"INSERT INTO cal_todos (cal_id,id,title,flags,ical_status,todo_due,todo_due_tz) VALUES ('c','e','E',0,{status},{at},'UTC'); INSERT INTO cal_recurrence (item_id,cal_id,icalString) VALUES ('e','c','{rule}');",
            path => new() { Name = "A", Calendars = [new() { StorePath = path, CalId = "c", IncludeTasks = true, TaskFolderPath = ["Tasks"] }] });
        Assert.Contains(code, Codes(report));
        Assert.Equal(published ? RunOutcome.CompleteWithLimitations : RunOutcome.Incomplete, report.Outcome);
        if (!published) return;
        var file = new PSTFile(Assert.Single(report.OutputFiles));
        try
        {
            MessageObject task = file.TopOfPersonalFolders.FindChildFolder("Tasks").GetMessage(0);
            ushort? field = PropertyNameToIDMap.ResolveStringNamedProperty(file, 2, "Thunderbird: Repeat rule");
            Assert.Equal(rule, task.PC.GetStringProperty((PropertyID)field!.Value));
        }
        finally { file.CloseFile(); }
    }

    /// <summary>A damaged card can have lost its name, and then the index does not say what else is gone.</summary>
    [Theory]
    [InlineData("'BEGIN:VCARD' || char(10) || 'VERSION:4.0' || char(10) || 'FN:'")]
    [InlineData("'BEGIN:VCARD' || char(10) || 'TEL;TYPE=cell:99'")]
    [InlineData("'BEGIN:VCARD' || char(10) || 'words' || char(10) || 'END:VCARD'")]
    [InlineData("'BEGIN:VCARD' || char(10) || 'NOTE:a' || char(1) || 'b' || char(10) || 'END:VCARD'")]
    public void A_damaged_card_with_the_name_of_the_index_is_held_back(string card)
    {
        ConversionReport report = Store("abook.sqlite", $"CREATE TABLE properties(card TEXT,name TEXT,value TEXT); INSERT INTO properties VALUES('b','DisplayName','Bo'),('b','_vCard',{card})",
            path => new() { Name = "A", Contacts = [new() { Path = path, Format = "thunderbird-sqlite" }] });
        Assert.Equal(1, report.ContactsConverted);
        Assert.Equal(RunOutcome.Incomplete, report.Outcome);
    }

    /// <summary>Of two birthdays nobody knows which one Thunderbird shows. When the first is no whole date, Outlook would show the other one.</summary>
    [Theory]
    [InlineData("BDAY:1985-04", "BDAY:19900101", false)]
    [InlineData("ANNIVERSARY:1985", "ANNIVERSARY:19900101", false)]
    [InlineData("BDAY:1985-04", "ANNIVERSARY:19900101", true)]
    [InlineData("BDAY:1985-04", "NOTE:x", true)]
    public void Two_birthdays_are_held_back(string one, string two, bool published)
    {
        ConversionReport report = Store("abook.sqlite", $"CREATE TABLE properties(card TEXT,name TEXT,value TEXT); INSERT INTO properties VALUES('b','_vCard','BEGIN:VCARD' || char(10) || 'VERSION:4.0' || char(10) || 'FN:Bo' || char(10) || '{one}' || char(10) || '{two}' || char(10) || 'END:VCARD')",
            path => new() { Name = "A", Contacts = [new() { Path = path, Format = "thunderbird-sqlite" }] });
        Assert.Contains("contact-birthday-unreadable", Codes(report));
        Assert.Equal(published ? RunOutcome.CompleteWithLimitations : RunOutcome.Incomplete, report.Outcome);
    }

    // ---- Mail back to Thunderbird ----

    private ExportReport Export(MailMessage mail, Action<PSTFile, Note>? change = null)
    {
        string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, [new PlannedMessage { TargetFolderPath = ["Inbox"], Message = mail }], _dir, new ConversionReport()));
        if (change is not null)
        {
            var file = new PSTFile(pst, FileAccess.ReadWrite);
            try
            {
                file.BeginSavingChanges();
                Note note = Note.GetNote(file, file.TopOfPersonalFolders.FindChildFolder("Inbox").GetMessage(0).NodeID);
                change(file, note);
                note.SaveChanges();
                file.EndSavingChanges();
            }
            finally { file.CloseFile(); }
        }
        return new PstExportRunner().Run(pst, Path.Combine(_dir, "out"), false);
    }

    [Fact]
    public void An_attached_mail_that_is_none_stays_a_file()
    {
        var mail = new MailMessage { Subject = "x", TextBody = "Text" };
        mail.Attachments.Add(new MailAttachment { FileName = "a.eml", MimeType = "message/rfc822", Content = AttachmentContent.FromBytes("no field at all"u8.ToArray()) });
        Assert.Contains("attached-email-fallback", Codes(Export(mail)));
    }
}
