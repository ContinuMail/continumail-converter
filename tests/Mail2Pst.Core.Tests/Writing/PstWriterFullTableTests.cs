// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Writing;

/// <summary>The table of a folder has at most 65,536 blocks, about a million mails. Then the PST goes on in another part. Here the limit is small.</summary>
public sealed class PstWriterFullTableTests : IDisposable
{
    private const int Most = 60;
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly PstWriter _writer = new(checkIntervalMessages: 50) { MostBlocks = Most };
    public void Dispose() => Directory.Delete(_dir, true);

    private static string Subject(int i) => $"{i:D4} " + new string((char)('a' + i % 26), 200 + i * 37 % 1400);      // up to 3,200 bytes

    private static PlannedMessage Mail(int i, params string[] path) => new()
    {
        TargetFolderPath = path,
        Message = new() { Subject = Subject(i), TextBody = "x", IsFlagged = i % 7 == 0, FollowUp = i % 5 == 0 ? new(2, 6, "Follow up", null, null, null, null, null, null, null) { ToDo = true } : null, ReadStateSource = ReadStateSource.Index },
    };

    // Of every part: the folder and subject of each item, and the size of the largest table.
    private static (List<string> Items, int Largest) Read(string path)
    {
        var file = new PSTFile(path, FileAccess.Read);
        try
        {
            var items = new List<string>();
            int largest = 0;
            foreach (NodeTypeName type in new[] { NodeTypeName.NID_TYPE_CONTENTS_TABLE, NodeTypeName.NID_TYPE_SEARCH_CONTENTS_TABLE })
                for (uint index = 0x400; index < 0x2000; index++)
                    if (file.FindNodeEntryByNodeID(new NodeID(type, index).Value) is not null && file.GetNode(new NodeID(type, index)).TableContext is { } table)
                        largest = Math.Max(largest, table.Heap.DataTree.DataBlockCount);
            Visit(file.TopOfPersonalFolders);
            return (items, largest);

            void Visit(PSTFolder folder)
            {
                for (int i = 0; i < folder.MessageCount; i++) items.Add(folder.DisplayName + ":" + folder.GetMessage(i).PC.GetStringProperty(PropertyID.PidTagSubject).TrimStart('\u0001')[..4]);
                foreach (PSTFolder child in folder.GetChildFolders()) Visit(child);
            }
        }
        finally { file.CloseFile(); }
    }

    private List<(List<string> Items, int Largest)> Check(List<string> files)
    {
        var report = new ConversionReport();
        PstReadback.Compare(files, _writer.Expected, report, default, _writer.ExpectedCategories, true, _writer.ExpectedViews);
        Assert.Empty(report.Issues);
        var parts = files.ConvertAll(Read);
        Assert.All(parts, p => Assert.InRange(p.Largest, 1, Most));
        Assert.All(parts, p => Assert.NotEmpty(p.Items));
        return parts;
    }

    [Fact]
    public void AFullFolder_GoesOnInTheNextPart()
    {
        var mails = Enumerable.Range(0, 900).Select(i => i < 700 ? Mail(i, "Big", "Inside") : Mail(i, "Small")).ToList();
        List<string> files = _writer.WritePlan(new PstOutputPlan { Name = "A", ToDoBar = true }, mails, _dir, new ConversionReport());
        Assert.InRange(files.Count, 3, 20);
        Assert.Equal(Enumerable.Range(1, files.Count).Select(i => $"A-{i}.pst"), files.Select(Path.GetFileName));
        var parts = Check(files);
        // Each mail once, in its folder and in its order. Only a full part ends.
        Assert.Equal(Enumerable.Range(0, 900).Select(i => $"{(i < 700 ? "Inside" : "Small")}:{i:D4}"), parts.SelectMany(p => p.Items));
        Assert.All(parts.SkipLast(1), p => Assert.InRange(p.Largest, Most - 20, Most));
    }

    [Fact]
    public void OneFullFolder_DoesNotEndThePartForAnother()
    {
        // As many as just fill the first folder. The other one has room.
        int full = 0;
        for (int count = 50; full == 0 && count < 250; count++)
            if (new PstWriter { MostBlocks = Most }.WritePlan(new PstOutputPlan { Name = $"T{count}" }, Enumerable.Range(0, count).Select(i => Mail(i, "Big")), _dir, new ConversionReport()).Count > 1) full = count - 1;
        List<string> files = _writer.WritePlan(new PstOutputPlan { Name = "A", ToDoBar = true }, Enumerable.Range(0, full + 20).Select(i => Mail(i, i < full ? "Big" : "Small")), _dir, new ConversionReport());
        Assert.Single(files);
        Assert.Equal(full + 20, Check(files)[0].Items.Count);
    }

    // No folder is full, but the To-Do List has the rows of all of them.
    [Fact]
    public void AFullToDoList_GoesOnInTheNextPart()
    {
        var tasks = Enumerable.Range(0, 400).Select(i => new PlannedTask { TargetFolderPath = ["Tasks", $"List {i % 10}"], Task = new() { SourceId = $"t{i}", Subject = Subject(i), DueDate = new DateTimeOffset(2024, 5, 1, 0, 0, 0, TimeSpan.Zero) } }).ToList();
        List<string> files = _writer.WritePlan(new PstOutputPlan { Name = "A", ToDoBar = true }, [], [], [], tasks, [], [], [], _dir, new ConversionReport());
        Assert.InRange(files.Count, 2, 20);
        Assert.Equal(tasks.Select(t => t.Task.Subject[..4]), Check(files).SelectMany(p => p.Items).Select(t => t[^4..]).Order());
        files = new PstWriter { MostBlocks = Most }.WritePlan(new PstOutputPlan { Name = "B" }, [], [], [], tasks, [], [], [], _dir, new ConversionReport());
        Assert.Single(files);      // without the list there is room
    }

    // Groups that name each other must be in one part, wherever the table is full.
    [Fact]
    public void LinkedGroups_StayTogether()
    {
        var seams = new HashSet<string>();
        for (int contacts = 90; contacts < 150; contacts += 2)
        {
            var groups = Enumerable.Range(0, 3).Select(i => new ContactGroup { Name = "Group " + Subject(i), Uid = "g" + i }).ToArray();
            for (int i = 0; i < 3; i++) groups[i].Members.Add(new() { DisplayName = "Link", Emails = { "Link" }, Inner = groups[(i + 1) % 3] });
            PlannedContact[] all = [.. Enumerable.Range(0, contacts).Select(i => new PlannedContact { TargetFolderPath = ["Contacts"], Contact = new() { DisplayName = Subject(i), Emails = { $"p{i}@example.com" } } }),
                .. groups.Select(g => new PlannedContact { TargetFolderPath = ["Contacts"], Group = g })];
            var report = new ConversionReport();
            List<string> files = _writer.WritePlan(new PstOutputPlan { Name = $"A{contacts}", ToDoBar = true }, [], all, [], [], [], [], [], _dir, report);
            Assert.Empty(report.Issues);
            var parts = Check(files);
            Assert.Equal(contacts + 3, parts.Sum(p => p.Items.Count));
            Assert.Equal(3, parts[^1].Items.Count(i => i == "Contacts:Grou"));
            seams.Add(files.Count + (parts[^1].Items.Count == 3 ? " groups alone" : ""));
        }
        Assert.Contains(seams, s => s.EndsWith("alone"));
    }
}
