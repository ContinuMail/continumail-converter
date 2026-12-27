// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using Microsoft.Data.Sqlite;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>Contacts, appointments and tasks of a PST come out beside its mail, as address books and calendars of the exported profile.</summary>
public sealed class ItemExportTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("m2p-items-").FullName;
    public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(_dir, true); }

    private string Out => Path.Combine(_dir, "out");
    private string Prefs => File.ReadAllText(Path.Combine(Out, "prefs.js"));
    private static readonly DateTime Day = new(2027, 3, 1, 9, 0, 0, DateTimeKind.Utc);

    private static PlannedContact Contact(string name, params string[] folder) => new() { Contact = new ContactRecord { DisplayName = name }, TargetFolderPath = folder };
    private static PlannedAppointment Event(string name, params string[] folder) =>
        new() { Appointment = new AppointmentRecord { Subject = name, StartUtc = Day, EndUtc = Day.AddHours(1), TimeZone = TimeZoneInfo.Utc, SourceId = name }, TargetFolderPath = folder };
    private static PlannedTask Job(string name, params string[] folder) => new() { Task = new TaskRecord { Subject = name, SourceId = name }, TargetFolderPath = folder };

    /// <summary>Every item goes into its folder. Mail comes last.</summary>
    private string Pst(PlannedContact[] contacts, PlannedAppointment[] events, PlannedTask[] tasks, params string[] mail)
    {
        string pst = Path.Combine(_dir, "Out.pst");
        PSTFile.CreateEmptyStore(pst);
        Edit(pst, file =>
        {
            foreach (PlannedContact c in contacts) Into(file, c.TargetFolderPath, FolderItemTypeName.Contact, f => new ContactWriter().WriteContact(file, f, c.Contact));
            foreach (PlannedAppointment e in events) Into(file, e.TargetFolderPath, FolderItemTypeName.Appointment, f => new AppointmentWriter().WriteAppointment(file, f, e.Appointment));
            foreach (PlannedTask t in tasks) Into(file, t.TargetFolderPath, FolderItemTypeName.Task, f => new TaskWriter().WriteTask(file, f, t.Task));
            foreach (string name in mail) Put(file, At(file, [name], FolderItemTypeName.Note), "Mail in " + name, "IPM.Note");
        });
        return pst;
    }

    private static void Into(PSTFile file, IReadOnlyList<string> path, FolderItemTypeName type, Action<PSTFolder> put)
    {
        PSTFolder folder = At(file, path, type);
        put(folder);
        folder.SaveChanges();
    }

    /// <summary>A folder has the class of the first thing that is put in it.</summary>
    private static PSTFolder At(PSTFile file, IReadOnlyList<string> path, FolderItemTypeName type)
    {
        PSTFolder folder = file.TopOfPersonalFolders;
        foreach (string name in path)
        {
            PSTFolder? child = folder.FindChildFolder(name);
            if (child is null) { child = folder.CreateChildFolder(name, type); folder.SaveChanges(); }
            folder = child;
        }
        return folder;
    }

    private static void Put(PSTFile file, PSTFolder folder, string subject, string kind)
    {
        Note note = Note.CreateNewNote(file, folder.NodeID);
        note.Subject = subject;
        note.PC.SetStringProperty(PropertyID.PidTagMessageClass, kind);
        note.SaveChanges();
        folder.AddMessage(note);
        folder.SaveChanges();
    }

    private static void Edit(string pst, Action<PSTFile> edit)
    {
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try { file.BeginSavingChanges(); edit(file); file.EndSavingChanges(); }
        finally { file.CloseFile(); }
    }

    private ExportReport Run(string pst, IReadOnlySet<uint>? selected = null) => new PstExportRunner().Run(pst, Out, true, selected: selected);

    private string[] Cards(string book)
    {
        using var db = new SqliteConnection($"Data Source={Path.Combine(Out, book)};Mode=ReadOnly");
        db.Open();
        using SqliteCommand command = db.CreateCommand();
        command.CommandText = "SELECT value FROM properties WHERE name = 'DisplayName' ORDER BY value";
        using SqliteDataReader rows = command.ExecuteReader();
        var all = new List<string>();
        while (rows.Read()) all.Add(rows.GetString(0));
        return all.ToArray();
    }

    /// <summary>The settings of one kind, by the end of their name.</summary>
    private ILookup<string, string> Settings(string start) => Prefs.Split('\n').Where(l => l.StartsWith($"user_pref(\"{start}", StringComparison.Ordinal))
        .Select(l => l[10..^2].Split(", ", 2)).ToLookup(p => p[0].Trim('"').Split('.')[^1], p => p[1].Trim('"'));

    private string[] Titles(string calendar) => File.ReadAllLines(Path.Combine(Out, "Calendars", calendar)).Where(l => l.StartsWith("SUMMARY:")).Select(l => l[8..]).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void EachFolder_BecomesAnAddressBookOrACalendar()
    {
        string pst = Pst([Contact("Ann", "Contacts"), Contact("Bo", "Contacts", "Club")], [Event("Lunch", "Calendar")], [Job("Paint", "Jobs")], "Inbox");

        ExportReport report = Run(pst);

        Assert.DoesNotContain(report.Issues, i => i.Code is "non-mail-folder-excluded" or "item-class-unsupported" or "readback-mismatch");
        Assert.Equal((1, 2, 1, 1), (report.MessagesExported, report.ContactsExported, report.AppointmentsExported, report.TasksExported));
        ILookup<string, string> books = Settings("ldap_2.servers.");
        Assert.Equal(["Club", "Contacts"], books["description"].Order());
        Assert.Equal(["Ann", "Bo"], books["filename"].SelectMany(Cards).Order());
        Assert.Equal(["Lunch"], Titles("Calendar.ics"));
        Assert.Equal(["Paint"], Titles("Jobs.ics"));
        ILookup<string, string> calendars = Settings("calendar.registry.");
        Assert.Equal(["Calendar", "Jobs"], calendars["name"].Order());
        Assert.All(calendars["type"], t => Assert.Equal("ics", t));
        Assert.Equal(["Calendar.ics", "Jobs.ics"], calendars["uri"].Select(u => Path.GetRelativePath(Path.Combine(Out, "Calendars"), new Uri(u).LocalPath)).Order());
    }

    /// <summary>Outlook lets every kind of item into every folder.</summary>
    [Theory]
    [InlineData("IPF.Contact")]
    [InlineData("IPF.Appointment")]
    [InlineData("IPF.Task")]
    [InlineData("IPF.Note")]
    public void AMixedFolder_LosesNothing(string type)
    {
        string pst = Pst([Contact("Ann", "Rest")], [Event("Lunch", "Rest")], [Job("Paint", "Rest")], "Rest");
        Edit(pst, f =>
        {
            PSTFolder rest = f.TopOfPersonalFolders.FindChildFolder("Rest");
            rest.PC.SetStringProperty(PropertyID.PidTagContainerClass, type);
            rest.SaveChanges();
        });

        ExportReport report = Run(pst);

        Assert.DoesNotContain(report.Issues, i => i.Code is "non-mail-folder-excluded" or "item-class-unsupported" or "readback-mismatch" || i.Code.StartsWith("calendar-other"));
        Assert.Equal((1, 1, 1, 1), (report.MessagesExported, report.ContactsExported, report.AppointmentsExported, report.TasksExported));
        Assert.Equal(["Ann"], Settings("ldap_2.servers.")["filename"].SelectMany(Cards));
        Assert.Equal(["Lunch", "Paint"], Titles("Rest.ics"));
    }

    /// <summary>Notes and the journal have no place in Thunderbird. Beside items that are exported they are still named.</summary>
    [Fact]
    public void AKindWithoutAPlace_IsStillReported()
    {
        string pst = Pst([], [Event("Lunch", "Calendar")], []);
        Edit(pst, f => Put(f, f.TopOfPersonalFolders.FindChildFolder("Calendar"), "Yellow", "IPM.StickyNote"));

        ExportReport report = Run(pst);

        Assert.Equal(1, report.AppointmentsExported);
        Assert.Contains(report.Issues, i => i.Code == "notes-left-out" && i.Origin == IssueOrigin.Unsupported);
    }

    /// <summary>When only notes and journal entries are missing, the user may keep the result. It is still not complete, and says how many are missing.</summary>
    [Theory]
    [InlineData("IPM.StickyNote", FolderItemTypeName.StickyNote)]
    [InlineData("IPM.Activity", FolderItemTypeName.StickyNote)]
    [InlineData("IPM.StickyNote", FolderItemTypeName.Note)]
    public void NotesAlone_MayBeLeftOut(string kind, FolderItemTypeName folder)
    {
        string pst = Pst([], [Event("Lunch", "Calendar")], [], "Inbox");
        Edit(pst, f => { foreach (string name in new[] { "One", "Two", "Three" }) Put(f, At(f, ["Own"], folder), name, kind); });

        ExportReport report = Run(pst);

        Assert.Equal((RunOutcome.SourceIncomplete, "incomplete", 4), (report.Outcome, report.OutcomeName, report.ExitCode));
        Assert.Equal(new IssueCount("notes-left-out", "unsupported", 3), Assert.Single(report.IssueSummary, i => i.Origin != "notice"));
        Assert.Equal((1, 1), (report.MessagesExported, report.AppointmentsExported));
        Assert.False(Directory.Exists(Out));
        Assert.Single(report.Partials).SetReport(ReportFiles.Write(Out + ".export-report", report.ToJson(), report.ToSummary()));      // as the command line does
        string kept = Assert.Single(StagedOutput.Accept(Assert.Single(report.AcceptablePartials)));
        Assert.EndsWith("(partial)", kept);
        Assert.True(File.Exists(Path.Combine(kept, "prefs.js")));
    }

    /// <summary>Beside a loss of another kind the notes excuse nothing.</summary>
    [Theory]
    [InlineData("IPM.Other")]
    [InlineData("IPM.StickyNotes")]
    [InlineData("")]
    public void NotesBesideAnotherLoss_AreHeldBack(string other)
    {
        string pst = Pst([], [], [], "Inbox");
        Edit(pst, f => { Put(f, At(f, ["Own"], FolderItemTypeName.StickyNote), "Yellow", "IPM.StickyNote"); Put(f, At(f, ["Own"], FolderItemTypeName.StickyNote), "Else", other); });

        ExportReport report = Run(pst);

        Assert.Equal(RunOutcome.Incomplete, report.Outcome);
        Assert.Empty(report.AcceptablePartials);
        Assert.Equal(1, report.IssueSummary.Single(i => i.Code == "notes-left-out").Count);
        Assert.Contains(report.IssueSummary, i => i.Origin == "converter");
    }

    /// <summary>Outlook gives a finished task the midnight of its computer. Other programs write the moment, and the check must not take that for another day.</summary>
    [Fact]
    public void TaskFinishedAtAnyHour_IsNotADifference()
    {
        string pst = Pst([], [], []);
        Edit(pst, f =>
        {
            PSTFolder jobs = At(f, ["Jobs"], FolderItemTypeName.Task);
            for (int hour = 0; hour < 24; hour++)
            {
                Note task = Note.CreateNewNote(f, jobs.NodeID);
                PropertyID Id(int id) => f.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, PropertySetGuid.PSETID_Task));
                task.Subject = "Done " + hour;
                task.PC.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.Task");
                task.PC.SetInt32Property(Id(0x8101), 2);
                task.PC.SetExternalProperty(Id(0x8102), PropertyTypeName.PtypFloating64, BitConverter.GetBytes(1.0));
                task.PC.SetBooleanProperty(Id(0x811C), true);
                task.PC.SetDateTimeProperty(Id(0x810F), new DateTime(2026, 7, 14, hour, 0, 0, DateTimeKind.Utc));
                task.SaveChanges();
                jobs.AddMessage(task);
            }
            jobs.SaveChanges();
        });

        ExportReport report = Run(pst);

        Assert.DoesNotContain(report.Issues, i => i.Code == "readback-mismatch");
        Assert.Equal(24, report.TasksExported);
        string[] lines = File.ReadAllLines(Path.Combine(Out, "Calendars", "Jobs.ics"));
        Assert.Equal(Enumerable.Range(0, 24).Select(h => $"COMPLETED:20260714T{h:00}0000Z"), lines.Where(l => l.StartsWith("COMPLETED", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
    }

    /// <summary>A finished calendar is read again. One that is not what the PST says is not handed over.</summary>
    [Theory]
    [InlineData("SUMMARY:Lunch", "SUMMARY:Lunck", true)]
    [InlineData("DTSTART:20270301T090000Z", "DTSTART:20270301T093000Z", true)]
    [InlineData("END:VCALENDAR", "", true)]
    [InlineData("END:VCALENDAR", "END:VCALENDAR", false)]
    public void ACalendarThatDiffersFromThePst_IsWithheld(string from, string to, bool withheld)
    {
        string pst = Pst([], [Event("Lunch", "Calendar")], []);
        ExportReport report;
        ItemExport.BeforeReading.Value = path =>
        {
            string text = File.ReadAllText(path);
            Assert.Contains(from, text);
            File.WriteAllText(path, text.Replace(from, to));
        };
        try { report = Run(pst); }
        finally { ItemExport.BeforeReading.Value = null; }

        Assert.Equal(withheld ? 1 : 0, report.Issues.Count(i => i.Code == "readback-mismatch" && i.Origin == IssueOrigin.Converter));
        Assert.Equal(!withheld, File.Exists(Path.Combine(Out, "Calendars", "Calendar.ics")));
    }

    [Theory]
    [InlineData("UPDATE properties SET value=replace(value,'Ann','Eve')", true, false)]
    [InlineData("UPDATE properties SET value=replace(value,'Ann','Eve')", true, true)]
    [InlineData("UPDATE properties SET value=replace(value,'ann@','eve@')", true, false)]
    [InlineData("UPDATE properties SET value=replace(value,'ann@','eve@')", true, true)]
    [InlineData("DELETE FROM properties", true, false)]
    [InlineData("DELETE FROM properties", true, true)]
    [InlineData("UPDATE properties SET value=value", false, false)]
    [InlineData("UPDATE properties SET value=value", false, true)]
    public void AnAddressBookThatDiffersFromThePst_IsWithheld(string change, bool withheld, bool mixed)
    {
        string pst = Pst([new() { Contact = new() { DisplayName = "Ann Example", GivenName = "Ann", Surname = "Example", Emails = { "ann@example.com" } }, TargetFolderPath = ["People"] }], mixed ? [Event("Lunch", "People")] : [], [], mixed ? ["People"] : []);
        ExportReport report;
        ItemExport.BeforeReading.Value = path =>
        {
            if (!path.EndsWith(".sqlite", StringComparison.Ordinal)) return;
            using var db = new SqliteConnection($"Data Source={path};Pooling=False");
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = change;
            Assert.True(command.ExecuteNonQuery() > 0);
        };
        try { report = Run(pst); }
        finally { ItemExport.BeforeReading.Value = null; }

        Assert.Equal(withheld ? 1 : 0, report.Issues.Count(i => i.Code == "readback-mismatch" && i.Origin == IssueOrigin.Converter));
        Assert.Equal(!withheld, File.Exists(Path.Combine(Out, "abook-1.sqlite")));
    }

    /// <summary>One text speaks for many items, so the result has their number.</summary>
    [Fact]
    public void TheResult_CountsItems()
    {
        string pst = Pst([], [Event("Lunch", "Calendar")], []);
        Edit(pst, f => { foreach (string name in new[] { "One", "Two", "Three" }) Put(f, f.TopOfPersonalFolders.FindChildFolder("Calendar"), name, "IPM.Appointment"); });

        ExportReport report = Run(pst);

        Assert.Equal(1, report.AppointmentsExported);
        Assert.Equal(3, report.IssueSummary.Single(i => i.Code == "calendar-item-without-start").Count);
    }

    [Fact]
    public void ASelection_CountsForItemsToo()
    {
        string pst = Pst([Contact("Ann", "Contacts")], [Event("Lunch", "Calendar")], [], "Inbox");
        PstItemFolder contacts = PstMailReader.InspectItemFolders(pst).Single(f => f.Contacts > 0);

        ExportReport report = Run(pst, new HashSet<uint> { contacts.Id });

        Assert.Equal((0, 1, 0), (report.MessagesExported, report.ContactsExported, report.AppointmentsExported));
        Assert.False(Directory.Exists(Path.Combine(Out, "Calendars")));
        Assert.DoesNotContain(report.Issues, i => i.Code is "non-mail-folder-excluded" or "readback-mismatch");
    }

    [Fact]
    public void ThePreview_OffersEveryFolderOnce()
    {
        string pst = Pst([Contact("Ann", "Contacts"), Contact("Bo", "Inbox")], [Event("Lunch", "Calendar")], [Job("Paint", "Jobs")], "Inbox", "Contacts");

        var warnings = new List<string>();
        IReadOnlyList<PstFolderInfo> offered = PstMailReader.InspectAllFolders(pst, warnings.Add);

        Assert.Equal(["Calendar 0 0 1 0", "Contacts 1 1 0 0", "Inbox 1 1 0 0", "Jobs 0 0 0 1"],
            offered.Select(f => $"{f.Path[^1]} {f.Count} {f.Contacts} {f.Appointments} {f.Tasks}").Order(StringComparer.Ordinal));
        Assert.DoesNotContain(warnings, w => w.Contains("non-mail"));
        ExportReport report = Run(pst, offered.Select(f => f.Id).ToHashSet());
        Assert.Equal((2, 2, 1, 1), (report.MessagesExported, report.ContactsExported, report.AppointmentsExported, report.TasksExported));
    }

    private const string Colours = "<?xml version=\"1.0\"?><categories default=\"Work\" xmlns=\"CategoryList.xsd\"><category name=\"Work\" color=\"3\" keyboardShortcut=\"0\" /></categories>";

    private string EmptyOnes()
    {
        string pst = Pst([Contact("Ann", "Contacts", "Friends")], [], [], "Inbox");
        Edit(pst, f =>
        {
            PSTFolder top = f.TopOfPersonalFolders;
            PSTFolder Make(PSTFolder parent, string name, FolderItemTypeName type) { PSTFolder made = parent.CreateChildFolder(name, type); parent.SaveChanges(); return made; }
            Make(top, "Nobody", FolderItemTypeName.Contact);
            Make(top, "Free", FolderItemTypeName.Appointment);
            Make(top, "Done", FolderItemTypeName.Task);
            void Set(PSTFolder folder, Action<PropertyContext> set) { set(folder.PC); folder.SaveChanges(); }
            Set(Make(top, "Hidden", FolderItemTypeName.Contact), pc => pc.SetBooleanProperty((PropertyID)0x10F4, true));
            Set(Make(top, "Recipient Cache", FolderItemTypeName.Contact), pc => pc.SetStringProperty(PropertyID.PidTagContainerClass, "IPF.Contact.RecipientCache"));
        });
        return pst;
    }

    /// <summary>An empty folder is a folder of the user, as it is with mail. Hidden ones and those of programs are not.</summary>
    [Fact]
    public void EmptyContactsAndCalendars_AreKept()
    {
        string pst = EmptyOnes();
        Assert.Equal(["Contacts", "Done", "Free", "Friends", "Inbox", "Nobody"], PstMailReader.InspectAllFolders(pst).Select(f => f.Path[^1]).Order(StringComparer.Ordinal));

        ExportReport report = Run(pst);

        Assert.Equal(RunOutcome.Complete, report.Outcome);
        Assert.Equal((1, 0, 0), (report.ContactsExported, report.AppointmentsExported, report.TasksExported));
        Assert.Equal(["Contacts", "Friends", "Nobody"], Settings("ldap_2.servers.")["description"].Order(StringComparer.Ordinal));
        Assert.Equal(["Done", "Free"], Settings("calendar.registry.")["name"].Order(StringComparer.Ordinal));
        Assert.All(["abook-2.sqlite", "abook-3.sqlite"], b => Assert.Empty(Cards(b)));
        Assert.All(["Done", "Free"], n => Assert.EndsWith("END:VCALENDAR\r\n", File.ReadAllText(Path.Combine(Out, "Calendars", n + ".ics"))));
        Assert.Empty(report.Issues);
    }

    [Fact]
    public void EmptyContactsAndCalendars_LeftOutAsChosen_AreCounted()
    {
        ExportReport report = new PstExportRunner().Run(EmptyOnes(), Out, false);

        Assert.Equal(["Friends"], Settings("ldap_2.servers.")["description"]);
        Assert.False(Directory.Exists(Path.Combine(Out, "Calendars")));
        Assert.Equal(4, Assert.Single(report.Issues, i => i.Code == "empty-folders-omitted").Count);
    }

    [Fact]
    public void AnEmptyFolder_CanBeChosenAlone()
    {
        string pst = EmptyOnes();
        PstFolderInfo free = PstMailReader.InspectAllFolders(pst).Single(f => f.Path[^1] == "Free");

        Run(pst, new HashSet<uint> { free.Id });

        Assert.Equal(["Free"], Settings("calendar.registry.")["name"]);
        Assert.DoesNotContain("ldap_2", Prefs);
    }

    /// <summary>The import puts its folders for contacts, calendars and tasks into three folders for mail. Thunderbird had none with these names.</summary>
    [Theory]
    [InlineData("Contacts", FolderItemTypeName.Contact, "", false)]
    [InlineData("Calendars", FolderItemTypeName.Appointment, "", false)]
    [InlineData("Tasks", FolderItemTypeName.Task, "", false)]
    [InlineData("Contacts", FolderItemTypeName.Task, "", true)]
    [InlineData("People", FolderItemTypeName.Contact, "", true)]
    [InlineData("Contacts", FolderItemTypeName.Contact, "mail in it", true)]
    [InlineData("Contacts", FolderItemTypeName.Contact, "mail folder below", true)]
    [InlineData("Contacts", FolderItemTypeName.Contact, "inside another", true)]
    [InlineData("Contacts", FolderItemTypeName.Contact, "nothing below", true)]
    public void TheFoldersThatTheImportMakesAround_AreNoMailFolders(string name, FolderItemTypeName type, string more, bool isFolder)
    {
        string pst = Pst([], [], [], "Inbox");
        Edit(pst, f =>
        {
            PSTFolder top = more == "inside another" ? At(f, ["Old"], FolderItemTypeName.Note) : f.TopOfPersonalFolders, around = top.CreateChildFolder(name, FolderItemTypeName.Note);
            top.SaveChanges();
            if (more != "nothing below") around.CreateChildFolder("Mine", type);
            if (more == "mail folder below") around.CreateChildFolder("Letters", FolderItemTypeName.Note);
            around.SaveChanges();
            if (more == "mail in it") Put(f, around, "Hello", "IPM.Note");
        });
        Assert.Equal(isFolder, PstMailReader.InspectAllFolders(pst).Any(f => f.Path[^1] == name));
        ExportReport report = Run(pst);
        Assert.Empty(report.Issues);
        Assert.Equal(isFolder, Directory.EnumerateFiles(Path.Combine(Out, "Mail"), name, SearchOption.AllDirectories).Any());
    }

    /// <summary>The import puts the colours of the tags into a folder "Calendar" of its own. There was no such calendar.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheFolderForTheColours_IsNoCalendar(bool more)
    {
        string pst = Pst([], [], [], "Inbox");
        Edit(pst, f =>
        {
            PSTFolder calendar = f.TopOfPersonalFolders.CreateChildFolder("Calendar", FolderItemTypeName.Appointment);
            f.TopOfPersonalFolders.SaveChanges();
            CategoryListFaiWriter.Stamp(f, calendar, System.Text.Encoding.UTF8.GetBytes(Colours), null);
            if (!more) return;
            MessageObject view = MessageObject.CreateNewAssociatedMessage(f, FolderItemTypeName.Note, calendar.NodeID);
            view.PC.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.Configuration.Calendar");
            view.SaveChanges();
            calendar.AddAssociatedMessage(view);
            calendar.SaveChanges();
        });
        Run(pst);
        Assert.Equal(more, Prefs.Contains("calendar.registry."));      // Outlook writes more into its own
    }

    /// <summary>A deleted appointment must not ring, and a deleted contact must not be proposed as a recipient.</summary>
    [Fact]
    public void DeletedItems_AreKeptButSwitchedOff()
    {
        string pst = Pst([Contact("Ann", "Contacts"), Contact("Old", "Bin")], [Event("Lunch", "Calendar"), Event("Past", "Bin")], []);
        Edit(pst, f =>
        {
            uint bin = f.TopOfPersonalFolders.FindChildFolder("Bin").NodeID.Value;
            PSTNode store = f.GetNode(0x21);
            byte[] id = store.PC.GetBytesProperty((PropertyID)0x35E3);
            BitConverter.GetBytes(bin).CopyTo(id, 20);
            store.PC.SetBytesProperty((PropertyID)0x35E3, id);
            store.SaveChanges();
        });

        Run(pst);

        string prefs = Prefs;
        Assert.Single(Settings("calendar.registry.")["disabled"], "true");
        string calendar = prefs.Split('\n').Single(l => l.Contains(".name\", \"Bin\"")).Split('.')[2];
        Assert.Contains($"calendar.registry.{calendar}.disabled\", true", prefs);
        string book = prefs.Split('\n').Single(l => l.Contains(".description\", \"Bin\"")).Split('.')[2];
        Assert.Contains($"ldap_2.servers.{book}.enable_autocomplete\", false", prefs);
    }

    [Fact]
    public void FoldersWithOneName_KeepTheirPlaceInTheName()
    {
        string pst = Pst([], [Event("A", "Calendars", "Home"), Event("B", "Calendar", "Work"), Event("C", "Other", "Work")], [Job("T", "Tasks", "Home")]);

        Run(pst);

        Assert.Equal(["Calendar", "Calendar / Work", "Calendars", "Home", "Home (tasks)", "Other", "Other / Work", "Tasks"], Settings("calendar.registry.")["name"].Order(StringComparer.Ordinal));
        Assert.Equal(8, Directory.GetFiles(Path.Combine(Out, "Calendars")).Length);
    }

    /// <summary>A calendar is opened where it is, so a withheld or accepted export must name its own folder.</summary>
    [Fact]
    public void AWithheldExport_NamesTheFolderThatItIsIn()
    {
        string pst = Pst([], [Event("Lunch", "Calendar")], [], "Inbox");
        Edit(pst, f => Put(f, f.TopOfPersonalFolders.FindChildFolder("Calendar"), "Yellow", "IPM.StickyNote"));

        ExportReport report = Run(pst);

        string profile = Path.Combine(report.StagedIn!, "out");
        string line = File.ReadAllLines(Path.Combine(profile, "prefs.js")).Single(l => l.Contains(".uri\""));
        Assert.True(File.Exists(new Uri(line.Split('"')[3]).LocalPath));
    }

    [Fact]
    public void AnAddress_IsAsGeckoWritesIt()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Equal("file:///srv/a%20b/Calendars/x.ics", ThunderbirdProfileWriter.Address("/srv/a b", "Calendars/x.ics")); return; }
        Assert.Equal("file:///C:/a%20b/Calendars/x%231.ics", ThunderbirdProfileWriter.Address(@"C:\a b", "Calendars/x#1.ics"));
        Assert.Equal("file://///server/share/Calendars/x.ics", ThunderbirdProfileWriter.Address(@"\\server\share", "Calendars/x.ics"));
    }

    [Theory]
    [InlineData("Calendar")]
    [InlineData("50 % # ø & 100%25")]
    public void AnAddress_FollowsTheFolder(string name)
    {
        string pst = Pst([], [Event("Lunch", name)], []);
        Run(pst);
        string moved = Path.Combine(_dir, "moved (partial) %41 æ");

        ThunderbirdProfileWriter.Relocate(Out, moved);
        Directory.Move(Out, moved);

        string line = File.ReadAllLines(Path.Combine(moved, "prefs.js")).Single(l => l.Contains(".uri\""));
        Assert.True(File.Exists(new Uri(line.Split('"')[3]).LocalPath), line);
        Assert.Contains($".name\", \"{name}\"", File.ReadAllText(Path.Combine(moved, "prefs.js")));
    }
}
