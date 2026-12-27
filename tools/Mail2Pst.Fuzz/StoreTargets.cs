// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Text;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Contacts;
using Mail2Pst.Core.Models;
using Microsoft.Data.Sqlite;
using static Mail2Pst.Fuzz.Harness;

namespace Mail2Pst.Fuzz;

/// <summary>Address books and calendars: SQLite files with a few bytes changed, and rows with values of the wrong kind.</summary>
internal static class StoreTargets
{
    private const string BookTables = "CREATE TABLE properties (card TEXT, name TEXT, value TEXT); CREATE TABLE lists (uid TEXT PRIMARY KEY, name TEXT, nickName TEXT, description TEXT); CREATE TABLE list_cards (list TEXT, card TEXT, PRIMARY KEY(list, card))";
    private const string Side = "item_id TEXT, cal_id TEXT, recurrence_id INTEGER, recurrence_id_tz TEXT";
    private const string CalendarTables =
        "CREATE TABLE cal_events (cal_id TEXT,id TEXT,time_created INTEGER,last_modified INTEGER,title TEXT,priority INTEGER,privacy TEXT,ical_status TEXT,flags INTEGER,event_start INTEGER,event_end INTEGER,event_stamp INTEGER,event_start_tz TEXT,event_end_tz TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,alarm_last_ack INTEGER,offline_journal INTEGER);" +
        "CREATE TABLE cal_todos (cal_id TEXT,id TEXT,time_created INTEGER,last_modified INTEGER,title TEXT,priority INTEGER,privacy TEXT,ical_status TEXT,flags INTEGER,todo_entry INTEGER,todo_due INTEGER,todo_completed INTEGER,todo_complete INTEGER,todo_entry_tz TEXT,todo_due_tz TEXT,todo_completed_tz TEXT,recurrence_id INTEGER,recurrence_id_tz TEXT,alarm_last_ack INTEGER,todo_stamp INTEGER,offline_journal INTEGER);" +
        $"CREATE TABLE cal_recurrence (item_id TEXT,cal_id TEXT,icalString TEXT); CREATE TABLE cal_attendees ({Side},icalString TEXT); CREATE TABLE cal_alarms ({Side},icalString TEXT); CREATE TABLE cal_attachments ({Side},icalString TEXT);" +
        $"CREATE TABLE cal_relations ({Side},icalString TEXT); CREATE TABLE cal_properties ({Side},key TEXT,value BLOB); CREATE TABLE cal_parameters ({Side},key1 TEXT,key2 TEXT,value TEXT)";

    /// <summary>A file with these tables and rows. A cell is of the kind that its type says.</summary>
    private static byte[] Database(string tables, IEnumerable<(string Table, (string Column, object? Value)[] Cells)> rows)
    {
        using var scratch = new Scratch();
        string path = Path.Combine(scratch.Path, "new.sqlite");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode = OFF; PRAGMA synchronous = OFF; BEGIN; " + tables;
            command.ExecuteNonQuery();
            foreach (var (table, cells) in rows)
            {
                command.Parameters.Clear();
                command.CommandText = $"INSERT OR IGNORE INTO {table} ({string.Join(',', cells.Select(c => c.Column))}) VALUES ({string.Join(',', cells.Select((_, i) => "$" + i))})";
                for (int i = 0; i < cells.Length; i++) command.Parameters.AddWithValue("$" + i, cells[i].Value ?? DBNull.Value);
                command.ExecuteNonQuery();
            }
            command.Parameters.Clear();
            command.CommandText = "COMMIT";
            command.ExecuteNonQuery();
        }
        return File.ReadAllBytes(path);
    }

    /// <summary>A value of any kind that a cell of SQLite can have, whatever the column says.</summary>
    private static object? Cell(Fields from)
    {
        byte kind = from.Byte();
        byte[] bytes = from.Bytes();
        long number = 0;
        foreach (byte b in bytes.Take(8)) number = number << 8 | b;
        return (kind % 8) switch { 0 => null, 1 => number, 2 => BitConverter.Int64BitsToDouble(number) is var real && double.IsNaN(real) ? 0.5 : real, 3 => bytes, 4 => 1_782_810_000_000_000 + number % 100_000_000_000_000, _ => Text(bytes) };
    }

    /// <summary>Changes a few bytes: each four bytes of the input are a place, how, and with what.</summary>
    private static byte[] Changed(byte[] file, byte[] data)
    {
        file = [.. file];
        for (int i = 0; i + 4 <= data.Length && i < 256; i += 4)
        {
            int at = (data[i] | data[i + 1] << 8) % file.Length;
            file[at] = (data[i + 2] % 3) switch { 0 => data[i + 3], 1 => (byte)(file[at] ^ data[i + 3]), _ => (byte)(file[at] + data[i + 3]) };
        }
        return file;
    }

    // SQLite says in these ways that a file is damaged. The conversion then leaves out the store, and says so.
    private static bool IsRefusal(Exception ex) => ex is SqliteException or IOException;

    // ---- address books -----------------------------------------------------------------------------------

    private static IEnumerable<(string, (string, object?)[])> GoodCard(string id, string name) =>
        new[] { ("DisplayName", name), ("PrimaryEmail", id + "@example.com"), ("_vCard", $"BEGIN:VCARD\r\nVERSION:4.0\r\nUID:{id}\r\nFN:{name}\r\nEMAIL;PREF=1:{id}@example.com\r\nTEL;TYPE=CELL:+45 12 34 56 78\r\nEND:VCARD\r\n") }
            .Select(p => ("properties", new (string, object?)[] { ("card", id), ("name", p.Item1), ("value", p.Item2) }));

    private static readonly Lazy<byte[]> Book = new(() => Database(BookTables,
        [.. Enumerable.Range(0, 12).SelectMany(i => GoodCard("c" + i, "Person " + i)), ("lists", [("uid", "l1"), ("name", "Team"), ("nickName", ""), ("description", "x")]), ("list_cards", [("list", "l1"), ("card", "c1")])]));

    private static readonly string[] CardNames = ["_vCard", "DisplayName", "FirstName", "LastName", "PrimaryEmail", "SecondEmail", "WorkPhone", "BirthYear", "BirthMonth", "BirthDay", "PhotoName", "PhotoURI", "Notes", "Custom1", "PreferDisplayName", "LastModifiedDate"];

    public static void Contacts(byte[] data)
    {
        if (data.Length < 2) return;
        using var scratch = new Scratch();
        List<ContactReadResult> Read(byte[] file) => new SqliteAddressBookReader().Read(new AddressBook { DisplayName = "B", Path = scratch.File("abook.sqlite", file), Format = AddressBookFormat.ThunderbirdSqlite }).ToList();
        if (data[0] % 2 == 0)
        {
            // Property "no exception", for a damaged file: refused as a whole, or read as far as it goes.
            try { Read(Changed(Book.Value, data[1..])); } catch (Exception ex) when (IsRefusal(ex)) { }
            return;
        }

        var from = new Fields(data[1..]);
        var odd = new List<(string, (string, object?)[])>();
        for (int n = 0; n < 16 && !from.AtEnd; n++)
        {
            byte what = from.Byte();
            object? id = (what & 0xC0) == 0xC0 ? Cell(from) : "odd" + (what >> 6);
            odd.Add((what % 16) switch
            {
                14 => ("lists", [("uid", Cell(from)), ("name", Cell(from)), ("nickName", Cell(from)), ("description", null)]),
                15 => ("list_cards", [("list", Cell(from)), ("card", id)]),
                _ => ("properties", [("card", id), ("name", what % 16 == 13 ? Cell(from) : CardNames[from.Byte() % CardNames.Length]), ("value", Cell(from))]),
            });
        }
        List<ContactReadResult> results = Read(Database(BookTables, [.. GoodCard("good1", "First Person"), .. odd, .. GoodCard("good2", "Last Person")]));
        // Property "contacts.isolation": a value of the wrong kind costs at most its own contact.
        foreach (var (id, name) in new[] { ("good1", "First Person"), ("good2", "Last Person") })
            Check(results.Count(r => r.Contact is { } c && c.DisplayName == name && c.Emails.Count == 1 && c.Emails[0] == id + "@example.com" && c.MobilePhone == "+45 12 34 56 78" && r.Warnings.Count == 0) == 1, "contacts.isolation", $"{name} is not as it was");
        // Property "contacts.all": each contact is in the result, as a contact or as a loss that is said.
        int cards = odd.Where(o => o.Item1 == "properties").Select(o => o.Item2[0].Item2).OfType<string>().Distinct().Count();
        Check(results.Count(r => r.Group is null) >= cards + 2, "contacts.all", $"{cards + 2} contacts became {results.Count(r => r.Group is null)}");
    }

    // ---- calendars ---------------------------------------------------------------------------------------

    private const long Monday = 1_782_810_000_000_000;

    private static IEnumerable<(string, (string, object?)[])> Good(string id) =>
    [
        ("cal_events", [("cal_id", "c"), ("id", id), ("title", "Event " + id), ("flags", 0L), ("event_start", Monday), ("event_end", Monday + 1_800_000_000), ("event_start_tz", "Europe/Copenhagen"), ("event_end_tz", "Europe/Copenhagen"), ("time_created", Monday), ("last_modified", Monday)]),
        ("cal_properties", [("cal_id", "c"), ("item_id", id), ("key", "LOCATION"), ("value", "Room")]),
        ("cal_recurrence", [("cal_id", "c"), ("item_id", id), ("icalString", "RRULE:FREQ=WEEKLY;COUNT=3\r\n")]),
        ("cal_todos", [("cal_id", "c"), ("id", id + "t"), ("title", "Task " + id), ("flags", 0L), ("todo_due", Monday), ("todo_due_tz", "UTC"), ("time_created", Monday), ("last_modified", Monday)]),
    ];

    private static readonly Lazy<byte[]> Store = new(() => Database(CalendarTables, Enumerable.Range(0, 6).SelectMany(i => Good("g" + i))));
    private static readonly string[] EventColumns = ["title", "priority", "privacy", "ical_status", "flags", "event_start", "event_end", "event_start_tz", "event_end_tz", "recurrence_id", "recurrence_id_tz", "alarm_last_ack", "time_created", "last_modified"];
    private static readonly string[] TaskColumns = ["title", "priority", "privacy", "ical_status", "flags", "todo_entry", "todo_due", "todo_completed", "todo_complete", "todo_entry_tz", "todo_due_tz", "todo_completed_tz", "recurrence_id", "alarm_last_ack"];
    private static readonly string[] SideTables = ["cal_attendees", "cal_alarms", "cal_attachments", "cal_relations"];
    private static readonly string[] Keys = ["DESCRIPTION", "LOCATION", "CATEGORIES", "PERCENT-COMPLETE", "TRANSP", "X-MOZ-SNOOZE-TIME", "SEQUENCE", "ORGANIZER", "STATUS", "CLASS", "GEO"];

    public static void Calendar(byte[] data)
    {
        if (data.Length < 2) return;
        using var scratch = new Scratch();
        CalendarReadResult Read(byte[] file) => new SqliteCalendarReader().Read(scratch.File("local.sqlite", file));
        if (data[0] % 2 == 0)
        {
            try { Map(Read(Changed(Store.Value, data[1..]))); } catch (Exception ex) when (IsRefusal(ex)) { }
            return;
        }

        var from = new Fields(data[1..]);
        var odd = new List<(string, (string, object?)[])>();
        for (int n = 0; n < 16 && !from.AtEnd; n++)
        {
            byte what = from.Byte();
            string id = "odd" + (what >> 6);
            (string, object?)[] Item(string[] columns, string key) => [("cal_id", "c"), (key, id), .. Enumerable.Range(0, from.Byte() % 6 + 1).Select(_ => columns[from.Byte() % columns.Length]).Distinct().ToArray().Select(c => (c, Cell(from)))];
            odd.Add((what % 8) switch
            {
                0 or 1 => ("cal_events", Item(EventColumns, "id")),
                2 => ("cal_todos", Item(TaskColumns, "id")),
                3 => ("cal_recurrence", [("cal_id", "c"), ("item_id", id), ("icalString", Cell(from))]),
                4 => ("cal_properties", [("cal_id", "c"), ("item_id", id), ("key", Keys[from.Byte() % Keys.Length]), ("value", Cell(from))]),
                5 => ("cal_parameters", [("cal_id", "c"), ("item_id", id), ("key1", Keys[from.Byte() % Keys.Length]), ("key2", Cell(from)), ("value", Cell(from))]),
                6 => (SideTables[from.Byte() % SideTables.Length], [("cal_id", "c"), ("item_id", id), ("icalString", Cell(from))]),
                _ => (SideTables[from.Byte() % SideTables.Length], [("cal_id", "c"), ("item_id", id), ("recurrence_id", Cell(from)), ("recurrence_id_tz", Cell(from)), ("icalString", Cell(from))]),
            });
        }
        CalendarReadResult read = Read(Database(CalendarTables, [.. Good("good1"), .. odd, .. Good("good2")]));
        var (events, tasks) = Map(read);
        // Property "calendar.isolation": a value of the wrong kind costs at most its own item.
        foreach (string id in new[] { "good1", "good2" })
        {
            var (made, said) = events.GetValueOrDefault(id);
            Check(made is { Location: "Room", IsAllDay: false } && made.Subject == "Event " + id && made.StartUtc == DateTimeOffset.UnixEpoch.AddTicks(Monday * 10).UtcDateTime && made.EndUtc - made.StartUtc == TimeSpan.FromMinutes(30) && made.Recurrence is { } && said!.Count == 0, "calendar.isolation", $"event {id} is not as it was: {Short(string.Join('|', said ?? []))}", "event");
            Check(tasks.GetValueOrDefault(id + "t").Item1 is { } task && task.Subject == "Task " + id, "calendar.isolation", $"task {id} is not as it was", "task");
        }
        // Property "calendar.all": each event is in the result or in a warning.
        foreach (string id in odd.Where(o => o.Item1 is "cal_events" or "cal_todos").Select(o => o.Item2[1].Item2 as string ?? "").Distinct())
            Check(events.ContainsKey(id) || tasks.ContainsKey(id) || read.Warnings.Exists(w => w.Contains(id, StringComparison.Ordinal)), "calendar.all", id);
    }

    private static (Dictionary<string, (AppointmentRecord?, IReadOnlyList<string>)>, Dictionary<string, (TaskRecord?, IReadOnlyList<string>)>) Map(CalendarReadResult read)
    {
        var events = new Dictionary<string, (AppointmentRecord?, IReadOnlyList<string>)>();
        var tasks = new Dictionary<string, (TaskRecord?, IReadOnlyList<string>)>();
        // A group can have only rows that could not be read. It has no item, and says what is left out.
        foreach (RawEventGroup group in read.Calendars.SelectMany(c => c.EventGroups).Where(g => g.Master is not null || g.Overrides.Count > 0))
            try { events[group.Master?.Id ?? group.Overrides.FirstOrDefault()?.Id ?? ""] = (CalendarEventMapper.Map(group, out var said), said); } catch (Exception ex) when (IsTooFar(ex)) { events[group.Master?.Id ?? group.Overrides.FirstOrDefault()?.Id ?? ""] = (null, [ex.Message]); }
        foreach (RawTodoGroup group in read.Calendars.SelectMany(c => c.TodoGroups).Where(g => g.Master is not null || g.Overrides.Count > 0))
            try { tasks[group.Master?.Id ?? group.Overrides.FirstOrDefault()?.Id ?? ""] = (CalendarTaskMapper.Map(group, out var said), said); } catch (Exception ex) when (IsTooFar(ex)) { tasks[group.Master?.Id ?? group.Overrides.FirstOrDefault()?.Id ?? ""] = (null, [ex.Message]); }
        return (events, tasks);
        // A time that no calendar has. The conversion leaves out the item, and says so.
        static bool IsTooFar(Exception ex) => ex is OverflowException or ArgumentOutOfRangeException;
    }
}
