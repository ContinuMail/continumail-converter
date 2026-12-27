// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Writing;

/// <summary>The search folders that let reminders ring and fill the To-Do List. What they must hold was read from a PST after Outlook 16 had made them.</summary>
public sealed class ToDoBarTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cm-todo-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static readonly DateTime Day = new(2030, 5, 6, 0, 0, 0, DateTimeKind.Utc);
    private static readonly string LongSubject = "long " + new string('x', 5000);

    private static PlannedMessage Mail(string subject, Action<MailMessage>? change = null, params string[] folder)
    {
        var mail = new MailMessage { Subject = subject, TextBody = "text", From = new() { Email = "a@example.com" }, IsRead = true, ReadStateSource = ReadStateSource.Index };
        change?.Invoke(mail);
        return new() { TargetFolderPath = folder.Length == 0 ? ["Inbox"] : folder, Message = mail };
    }

    private static FollowUpFlag Flag(int status = 2, int colour = 6, bool toDo = true, DateTime? reminder = null) =>
        new(status, status == 1 ? 0 : colour, "Follow up", null, Day, Day, reminder, null, status == 1 ? Day : null, null) { ToDo = toDo };

    private static PlannedTask Task(string subject, TaskStatusKind status = TaskStatusKind.NotStarted, bool rings = false) =>
        new() { TargetFolderPath = ["Tasks"], Task = new() { Subject = subject, Status = status, ReminderSet = rings, ReminderTime = rings ? new(Day) : null } };

    private static PlannedAppointment Event(string subject, bool rings, bool repeats = false) => new()
    {
        TargetFolderPath = ["Calendars", "Work"],
        Appointment = new() { Subject = subject, StartUtc = Day.AddHours(9), EndUtc = Day.AddHours(10), ReminderSet = rings, ReminderMinutesBefore = 15,
            Recurrence = repeats ? new() { Frequency = Mail2Pst.Core.Models.RecurrenceFrequency.Daily, EndKind = RecurrenceEndKind.Count, Count = 3, FirstStartUtc = Day.AddHours(9), FirstStartLocal = Day.AddHours(9) } : null },
    };

    private readonly PstWriter _writer = new();

    private List<string> Write(PlannedMessage[] mails, PlannedTask[]? tasks = null, PlannedAppointment[]? events = null, bool on = true, long? size = null) =>
        _writer.WritePlan(new PstOutputPlan { Name = "A", ToDoBar = on, MaxSizeBytes = size }, mails, [], [], tasks ?? [], [], events ?? [], [], _dir, new ConversionReport());

    private static T Open<T>(string path, Func<PSTFile, T> read)
    {
        var file = new PSTFile(path, FileAccess.Read);
        try { return read(file); }
        finally { file.CloseFile(); }
    }

    private string[] Codes(IReadOnlyList<string> files, bool on = true)
    {
        var report = new ConversionReport();
        PstReadback.Compare(files, _writer.Expected, report, default, toDoBar: on);
        return report.Issues.Select(i => i.Code).ToArray();
    }

    // Name, count, unread and the subjects in the rows of every search folder, with the name of the folder in which each item is.
    private static string[] Shown(PSTFile file)
    {
        TableContext list = file.RootFolder.GetHierarchyTable();
        return Enumerable.Range(0, list.RowCount).Where(r => (list.GetRowID(r) & 0x1F) == 3 && list.GetRowID(r) != 0x2223).Select(r =>
        {
            TableContext rows = file.GetNode(list.GetRowID(r) - 3 + 0x10).TableContext;
            return $"{list.GetStringProperty(r, (PropertyID)0x3001)} {list.GetInt32Property(r, (PropertyID)0x3602)}/{list.GetInt32Property(r, (PropertyID)0x3603)}: " +
                string.Join(", ", Enumerable.Range(0, rows.RowCount).Select(i => $"{rows.GetStringProperty(i, (PropertyID)0x0E05)}/{rows.GetStringProperty(i, (PropertyID)0x0037).TrimStart('\u0001')}"));
        }).ToArray();
    }

    [Fact]
    public void EachItemIsWhereOutlookPutsIt()
    {
        string file = Assert.Single(Write(
        [
            Mail("star", m => m.IsFlagged = true), Mail("dated", m => m.FollowUp = Flag()), Mail("unread", m => { m.FollowUp = Flag(reminder: Day); m.IsRead = false; }),
            Mail("red", m => m.FollowUp = Flag(toDo: false)), Mail("finished", m => m.FollowUp = Flag(1)), Mail("deleted", m => m.FollowUp = Flag(reminder: Day), "Deleted Items"),
            Mail("draft", m => { m.FollowUp = Flag(); m.IsDraft = true; }, "Drafts"), Mail(LongSubject, m => m.FollowUp = Flag(), "Inbox", "Deep"), Mail("plain"),
        ], [Task("open"), Task("done", TaskStatusKind.Complete), Task("rings", rings: true)], [Event("rings", true), Event("quiet", false), Event("series", false, repeats: true)]));

        string[] shown = Open(file, Shown);
        Assert.Equal("Reminders 4/1: Work/rings, Work/series, Tasks/rings, Inbox/unread", shown[0]);
        Assert.Equal("To-Do Search 9/1: Tasks/open, Tasks/done, Tasks/rings, Drafts/draft, Inbox/dated, Inbox/unread, Inbox/red, Inbox/finished, Deep/" + LongSubject, shown[1]);
        Assert.Equal("Tracked Mail Processing 0/0: ", shown[2]);
        Assert.Empty(Codes([file]));
    }

    public static TheoryData<string> Nothing => ["star", "finished", "done", "quiet", "deleted", "off"];

    [Theory, MemberData(nameof(Nothing))]
    public void FileWithNothingToDo_StaysAsItWas(string what)
    {
        bool on = what != "off";
        var file = Write(
            [what == "star" ? Mail("m", m => m.IsFlagged = true) : what == "finished" ? Mail("m", m => m.FollowUp = Flag(1)) : what == "deleted" ? Mail("m", m => m.FollowUp = Flag(), "Deleted Items") : what == "off" ? Mail("m", m => m.FollowUp = Flag()) : Mail("m")],
            what == "done" ? [Task("t", TaskStatusKind.Complete)] : null, what == "quiet" ? [Event("e", false), Event("s", false, true)] : null, on);
        Open(Assert.Single(file), pst =>
        {
            Assert.Empty(Shown(pst));
            Assert.Null(pst.GetNode(0x8022u).PC.GetBytesProperty((PropertyID)0x36DA));
            Assert.Null(pst.GetNode(0x122u).PC.GetBytesProperty((PropertyID)0x36D5));
            Assert.Null(pst.GetNode(0x122u).PC.GetBytesProperty((PropertyID)0x36D9));
            Assert.Null(pst.GetNode(0x261u).DataTree);
            return 0;
        });
        Assert.Empty(Codes(file, on));
    }

    [Fact]
    public void EachPartHasItsOwn()
    {
        var files = Write([Mail("one", m => m.FollowUp = Flag()), Mail("two"), Mail("three", m => m.FollowUp = Flag())], size: 1);
        Assert.Equal(["To-Do Search 1/0: Inbox/one", null, "To-Do Search 1/0: Inbox/three"], files.Select(f => Open(f, Shown).ElementAtOrDefault(1)));
        Assert.Empty(Codes(files));
    }

    // Written by Outlook 16. {n} is a property of this file, and the words that Outlook leaves unused are 0.
    private const string Deleted = "0201090e0201090e";
    private const string RemindersOfOutlook = "00000000020000001000000000000000000000000100000030000000000000000000000003000000400000000000000004000000050000000201090e0201090e0200000000000000700000000000000006000000000000000300070e040000000100000002000000a0000000000000000000000002000000800000000000000008000000000000001f001a000000000003000000020000001f001a001f001a0004000000040000000b00{8503}0b00{8503}0000000002000000c00000000000000008000000000000000b00{8223}0000000004000000040000000b00{8223}0b00{8223}";
    private const string ToDoOfOutlook = "00000000020000001000000000000000000000000300000030000000000000000000000002000000900000000000000002000000000000006000000000000000020000000000000070000000000000000200000000000000800000000000000003000000020001001f001a001f001a0003000000020001001f001a001f001a0003000000020001001f001a001f001a000000000001000000b0000000000000000100000004000000c00000000000000004000000050000000201090e0201090e010000000200000000010000000000000000000002000000a0010000000000000000000002000000c0010000000000000000000002000000e001000000000000000000000300000020010000000000000000000002000000800100000000000001000000020000005001000000000000080000000000000003009010000000000400000004000000030090100300901002000000000000007001000000000000040000000400000003009510030095100800000000000000030095100000000004000000040000000300{8101}0300{8101}08000000000000000300{8101}00000000080000000000000003002b0e00000000060000000100000003002b0e01000000080000000000000003009510000000000400000002000000030095100300951002000000000000000002000000000000010000000200000030020000000000000000000002000000100200000000000004000000050000000b00{8108}0b00{8108}04000000040000000300{8113}0300{8113}03000000020001001f001a001f001a0003000000000001001f001a001f001a00";
    private const string TrackedOfOutlook = "00000000020000001000000000000000000000000100000030000000000000000000000002000000400000000000000004000000050000000201090e0201090e080000000000000002012c0e0000000006000000000000000300070e0c000000";

    [Fact]
    public void CriteriaAreThoseOfOutlook()
    {
        Assert.Contains(Deleted, ToDoOfOutlook);
        Open(Assert.Single(Write([Mail("dated", m => m.FollowUp = Flag())])), file =>
        {
            string store = Convert.ToHexString(file.GetNode(0x21u).PC.GetBytesProperty(PropertyID.PidTagRecordKey)).ToLowerInvariant();
            string Id(int name, Guid set) => Convert.ToHexString(BitConverter.GetBytes((ushort)file.NameToIDMap.GetIDFromName(new PropertyName((PropertyLongID)name, set))!.Value)).ToLowerInvariant();
            string Filled(string text) => text.Replace("{8503}", Id(0x8503, PropertySetGuid.PSETID_Common)).Replace("{8223}", Id(0x8223, PropertySetGuid.PSETID_Appointment))
                .Replace("{8101}", Id(0x8101, PropertySetGuid.PSETID_Task)).Replace("{8108}", Id(0x8108, PropertySetGuid.PSETID_Task)).Replace("{8113}", Id(0x8113, PropertySetGuid.PSETID_Task));
            string deleted = "00000000" + store + "62800000";
            Check(0x80027, RemindersOfOutlook, deleted, "IPM.Schedule", true, true);
            Check(0x80047, ToDoOfOutlook, "IPM.Appointment", "IPM.Activity", "IPM.StickyNote", deleted, 0, 1, 2, 0, true, 2, "IPM.Task.", "IPM.Task");
            Check(0x80067, TrackedOfOutlook, deleted);
            Assert.Equal("010400001000", Hex(0x8022, 0x36DA));
            Assert.Equal("00000000" + store + "23000800", Hex(0x122, 0x36D5));
            Assert.Equal("04801c0001001800" + "00000000" + store + "43000800" + "02801c0001001800" + "00000000" + store + "63000800" + "00000000", Hex(0x122, 0x36D9));
            Assert.Equal(["010400000001", "010400004000050400000c00", "010400004000"], new uint[] { 0x80023, 0x80043, 0x80063 }.Select(n => Hex(n, 0x36DA)));
            Assert.Equal("23220000230008004300080063000800", Data(0x201));
            Assert.Equal("228000006280000082800000", Data(0x261));
            Assert.Equal("", Data(0x1E1) + Data(0xEC1) + Data(0x80026) + Data(0x80046) + Data(0x80066));
            Assert.Equal([0x4003u, 0x4003u, 0x4003u, 0x4003u], new[] { 3, 6, 7, 0x10 }.Select(t => file.Header.AllocateNextNodeID((NodeTypeName)t).nidIndex - 1));
            return 0;

            string Hex(uint node, int id) => Convert.ToHexString(file.GetNode(node).PC.GetBytesProperty((PropertyID)id)).ToLowerInvariant();
            string Data(uint node) => Convert.ToHexString(file.GetNode(node).DataTree?.GetData() ?? []).ToLowerInvariant();
            void Check(uint node, string terms, params object[] values)
            {
                var pc = file.GetNode(node).PC;
                Assert.Equal(Filled(terms), Hex(node, 0x6608));
                Assert.Equal("22800000", Hex(node, 0x6609));
                Assert.Equal("228000008280000062800000", Hex(node, 0x660A));
                Assert.Equal(5, pc.GetInt32Property((PropertyID)0x660B));
                Assert.Equal((0x8001 + values.Length) << 16, pc.GetInt32Property((PropertyID)0x660C));
                Assert.Equal(values, values.Select((v, i) => (object)(v is int ? pc.GetInt32Property((PropertyID)(0x8001 + i))!.Value : v is bool ? pc.GetBooleanProperty((PropertyID)(0x8001 + i))!.Value
                    : (string)v == deleted ? Hex(node, 0x8001 + i) : pc.GetStringProperty((PropertyID)(0x8001 + i)))));
                Assert.Equal(5 + values.Length, pc.GetAllProperties().Count);
            }
        });
    }

    // A change to any value that the feature writes must be found.
    [Fact]
    public void EveryFaultIsFound()
    {
        string good = Assert.Single(Write([Mail("dated", m => { m.FollowUp = Flag(reminder: Day); m.IsRead = false; })], [Task("open")]));
        Assert.Empty(Codes([good]));
        Assert.Contains("readback-mismatch", Codes([good], on: false));
        string bad = Path.Combine(_dir, "bad.pst");
        var missed = new List<string>();
        int tried = 0;

        void Fault(string name, Action<PSTFile> change)
        {
            tried++;
            File.Copy(good, bad, true);
            var file = new PSTFile(bad, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            try { file.BeginSavingChanges(); change(file); file.EndSavingChanges(); }
            finally { file.CloseFile(); }
            if (!Codes([bad]).Contains("readback-mismatch")) missed.Add(name);
        }

        var own = new List<(uint Node, PropertyContextRecord Value)>();
        var cells = new List<(uint Node, int Row, TableColumnDescriptor Column)>();
        Open(good, file =>
        {
            foreach (uint node in new uint[] { 0x122, 0x8022, 0x80023, 0x80043, 0x80063, 0x80027, 0x80047, 0x80067 })
                own.AddRange(file.GetNode(node).PC.GetAllProperties().Where(p => node > 0x80000 || (ushort)p.wPropId is 0x36D5 or 0x36D9 or 0x36DA).Select(p => (node, p)));
            foreach (uint node in new uint[] { 0x12D, 0x80030, 0x80050 })
            {
                TableContext table = file.GetNode(node).TableContext;
                for (int row = 0; row < table.RowCount; row++)
                    if (node != 0x12D || (table.GetRowID(row) & 0x1F) == 3 && table.GetRowID(row) != 0x2223)
                        cells.AddRange(table.Columns.Where(c => table.IsCellInUse(row, c.PropertyID, c.PropertyType) && (ushort)c.PropertyID is not 0x67F3).Select(c => (node, row, c)));
            }
            return 0;
        });

        foreach (var (node, value) in own)
        {
            string name = $"{node:X} {(ushort)value.wPropId:X4}";
            Fault(name + " gone", f => { var n = f.GetNode(node); n.PC.RemoveProperty(value.wPropId); n.SaveChanges(); });
            Fault(name + " other", f =>
            {
                var n = f.GetNode(node);
                if (value.wPropType == PropertyTypeName.PtypBoolean) n.PC.SetBooleanProperty(value.wPropId, !n.PC.GetBooleanProperty(value.wPropId)!.Value);
                else if (value.wPropType == PropertyTypeName.PtypInteger32) n.PC.SetInt32Property(value.wPropId, n.PC.GetInt32Property(value.wPropId)!.Value + 1);
                else if (value.wPropType == PropertyTypeName.PtypString) n.PC.SetStringProperty(value.wPropId, n.PC.GetStringProperty(value.wPropId) + "x");
                else { byte[] bytes = n.PC.GetBytesProperty(value.wPropId); bytes[^1] ^= 1; n.PC.SetBytesProperty(value.wPropId, bytes); }
                n.SaveChanges();
            });
        }
        foreach (var (node, row, column) in cells)
        {
            string name = $"{node:X} row {row} {(ushort)column.PropertyID:X4}";
            Fault(name + " other", f =>
            {
                var table = f.GetNode(node).NamedTableContext;
                int at = table.GetColumnIndexByPropertyTag(column.PropertyID, column.PropertyType);
                if (column.PropertyType == PropertyTypeName.PtypBoolean) table.SetBooleanProperty(row, column.PropertyID, !table.GetBooleanProperty(row, at)!.Value);
                else if (column.PropertyType == PropertyTypeName.PtypInteger32) table.SetInt32Property(row, column.PropertyID, table.GetInt32Property(row, at)!.Value ^ 1);
                else if (column.PropertyType == PropertyTypeName.PtypTime) table.SetDateTimeProperty(row, column.PropertyID, table.GetDateTimeProperty(row, at)!.Value.AddSeconds(1));
                else table.SetStringProperty(row, column.PropertyID, table.GetStringProperty(row, at) + "x");
                table.SaveChanges(new NodeID(node));
            });
            if ((ushort)column.PropertyID is 0x67F2) continue;
            Fault(name + " gone", f =>
            {
                var table = f.GetNode(node).NamedTableContext;
                table.RemoveProperty(row, column.PropertyID, column.PropertyType);
                table.SaveChanges(new NodeID(node));
            });
        }
        foreach (uint node in new uint[] { 0x80030, 0x80050 })
            Fault($"{node:X} without its row", f => { var table = f.GetNode(node).NamedTableContext; table.DeleteRow(0); table.SaveChanges(new NodeID(node)); });
        foreach (uint node in new uint[] { 0x201, 0x261, 0x1E1, 0xEC1, 0x80026, 0x80046, 0x80066 })
            Fault($"{node:X}", f => { var n = f.GetNode(node); n.DataTree ??= new DataTree(f); n.DataTree.AppendData([1, 0, 0, 0]); n.SaveChanges(); });

        Assert.Empty(missed);
        Assert.True(tried > 150, $"{tried} faults");
    }

    // The lists of folders and the rows no longer fit into one block.
    [Fact]
    public void ManyFoldersAndItems_AreAllThere()
    {
        const int folders = 1200;
        PlannedTask[] tasks = Enumerable.Range(0, folders * 2).Select(i => { var task = Task($"t{i}", rings: i % 2 == 0); task.TargetFolderPath = ["Tasks", $"F{i / 2}"]; return task; }).ToArray();
        string file = Assert.Single(Write([], tasks));
        Assert.Empty(Codes([file]));
        Open(file, pst =>
        {
            Assert.Equal((folders, folders * 2), (pst.GetNode(0x80030u).TableContext.RowCount, pst.GetNode(0x80050u).TableContext.RowCount));
            byte[] searched = pst.GetNode(0x261u).DataTree.GetData();
            Assert.True(searched.Length > 4 * folders);
            Assert.Equal(searched.Length, pst.GetNode(0x80047u).PC.GetBytesProperty((PropertyID)0x660A).Length);
            return 0;
        });
    }

    [Fact]
    public void OptionReachesTheFile()
    {
        Assert.True(new ConversionConfig().IncludeToDoBar);
        string source = Path.Combine(_dir, "Inbox");
        File.WriteAllText(source, "From - Mon Jan 01 00:00:00 2024\nFrom: a@example.com\nSubject: s\n\ntext\n");
        ConversionConfig Config(bool on) => new() { IncludeToDoBar = on, Outputs = [new() { Name = "A", Sources = [new() { Type = "mbox", Path = source }] }] };
        Assert.True(Assert.Single(MappingEngine.BuildPlan(Config(true))).ToDoBar);
        Assert.False(Assert.Single(MappingEngine.BuildPlan(Config(false))).ToDoBar);
    }
}
