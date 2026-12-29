// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.TestSupport;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse.Items;

/// <summary>A sheet, a document or a file that somebody put into the text of an appointment or a task in Outlook. It lies there inside an object.</summary>
public class AttachedObjectTests
{
    private const string Event = "BEGIN:VEVENT\nUID:x\nSUMMARY:Planning\nDTSTART;TZID=Europe/Paris:20270310T090000\nDTEND;TZID=Europe/Paris:20270310T100000\nEND:VEVENT\n";
    private const string Task = "BEGIN:VTODO\nUID:x\nSUMMARY:Planning\nDUE;TZID=Europe/Paris:20270310T090000\nEND:VTODO\n";
    private static readonly Guid Package = new("0003000C-0000-0000-C000-000000000046"), Excel = new("00020820-0000-0000-C000-000000000046");

    private static CalendarLoop.Result Run(string source, byte[] data, string shown) => CalendarLoop.Run(source, edit: (file, folder) =>
    {
        MessageObject item = folder.GetMessage(0);
        item.CreateSubnodeBTreeIfNotExist();
        AttachmentObject at = AttachmentObject.CreateNewAttachmentObject(file, item.SubnodeBTree);
        at.PC.SetInt32Property(PropertyID.PidTagAttachMethod, 6);
        at.PC.SetStringProperty(PropertyID.PidTagDisplayName, shown);
        at.CreateSubnodeBTreeIfNotExist();
        NodeID id = file.Header.AllocateNextNodeID((NodeTypeName)9);
        var tree = new DataTree(file);
        tree.AppendData(data);
        tree.SaveChanges();
        at.SubnodeBTree.InsertSubnodeEntry(id, tree, null);
        at.PC.SetObjectProperty(PropertyID.PidTagAttachData, id, data.Length);
        at.SaveChanges(item.SubnodeBTree);
        item.AddAttachment(at);
        item.SaveChanges();
    });

    private static string? LineOf(CalendarLoop.Result back) => Assert.Single(back.Events).Lines.SingleOrDefault(l => Ics.NameOf(l) == "ATTACH");
    private static byte[] Sized(byte[] data) => [.. BitConverter.GetBytes(data.Length), .. data];

    // [MS-OLEDS] 2.3.6, as Windows writes a file that was dropped into the text.
    private static byte[] Dropped(string name, byte[] data)
    {
        byte[] ansi = [.. Encoding.ASCII.GetBytes(name), 0], path = [.. Encoding.ASCII.GetBytes(@"C:\" + name), 0];
        return Sized([2, 0, .. ansi, .. path, 0, 0, 3, 0, .. BitConverter.GetBytes(path.Length), .. path, .. BitConverter.GetBytes(data.Length), .. data]);
    }

    [Theory]
    [InlineData(Event)]
    [InlineData(Task)]
    public void A_file_in_the_text_is_a_file_of_the_item(string source)
    {
        byte[] data = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("a note\r\n", 900)));
        CalendarLoop.Result back = Run(source, CompoundFileWriter.Write(Package, ("\u0001Ole10Native", Dropped("note.txt", data))), "OLE Package");
        string line = LineOf(back)!;
        Assert.Contains(("FILENAME", "note.txt"), Ics.Parameters(line));
        Assert.Contains(("FMTTYPE", "text/plain"), Ics.Parameters(line));
        Assert.Equal(data, Convert.FromBase64String(Ics.ValueOf(line)));
        Assert.Equal(["calendar-attachment-inside"], back.Codes);
    }

    [Theory]
    [InlineData(Event)]
    [InlineData(Task)]
    public void An_Excel_sheet_in_the_text_is_a_workbook(string source)
    {
        byte[] data = CompoundFileWriter.Write(Excel, ("Workbook", new byte[5000]));
        CalendarLoop.Result back = Run(source, data, "Microsoft Excel Worksheet");
        string line = LineOf(back)!;
        Assert.Contains(("FILENAME", "Microsoft Excel Worksheet.xls"), Ics.Parameters(line));
        Assert.Contains(("FMTTYPE", "application/vnd.ms-excel"), Ics.Parameters(line));
        Assert.Equal(data, Convert.FromBase64String(Ics.ValueOf(line)));
        Assert.Equal(["calendar-attachment-inside", "calendar-workbook-hidden"], back.Codes.Order());
    }

    [Fact]
    public void An_object_of_an_unknown_program_is_kept_whole()
    {
        byte[] data = CompoundFileWriter.Write(new Guid("11111111-2222-3333-4444-555555555555"), ("Contents", [1, 2, 3]));
        CalendarLoop.Result back = Run(Event, data, "Drawing");
        string line = LineOf(back)!;
        Assert.Contains(("FMTTYPE", "application/x-ole-storage"), Ics.Parameters(line));
        Assert.Equal(data, Convert.FromBase64String(Ics.ValueOf(line)));
        Assert.Contains("calendar-object-not-openable", back.Codes);
    }

    [Fact]
    public void A_damaged_object_is_still_named_as_missing()
    {
        CalendarLoop.Result back = Run(Event, [1, 2, 3], "Drawing");
        Assert.Null(LineOf(back));
        Assert.Contains(back.Issues, i => i.Code == "calendar-attachment-omitted" && i.Text.Contains("an embedded object"));
    }
}
