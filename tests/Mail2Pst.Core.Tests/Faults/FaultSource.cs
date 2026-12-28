// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mail2Pst.Core.Config;
using Microsoft.Data.Sqlite;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Faults;

/// <summary>A small source with something of every kind, and the tools to change a finished PST so that it stays a valid one.</summary>
internal static class FaultSource
{
    internal const string Inbox = "Inbox", Sent = "Sent", Empty = "Empty", Projects = "Projects", Year = "2026";

    internal static string Mail(string subject, string body, string more = "", string status = "0001", string id = "") =>
        "From - Mon Jan  1 10:00:00 2024\r\nX-Mozilla-Status: " + status + "\r\nX-Mozilla-Status2: 00000000\r\n" +
        $"From: Anna <anna@example.com>\r\nTo: Bo <bo@example.org>\r\nDate: Mon, 01 Jan 2024 10:00:00 +0000\r\nMessage-ID: <{(id.Length > 0 ? id : subject.Replace(' ', '.'))}@example.com>\r\nSubject: {subject}\r\nMIME-Version: 1.0\r\n" +
        more + (more.Contains("Content-Type") ? "" : "Content-Type: text/plain; charset=utf-8\r\n") + "\r\n" + body + "\r\n\r\n";

    private static string File_(string name, string content, string more = "") =>
        $"--b\r\nContent-Type: application/octet-stream; name=\"{name}\"\r\nContent-Transfer-Encoding: base64\r\nContent-Disposition: attachment; filename=\"{name}\"\r\n{more}\r\n{Convert.ToBase64String(Encoding.ASCII.GetBytes(content))}\r\n";

    private const string Mixed = "Content-Type: multipart/mixed; boundary=b\r\n";

    internal static readonly string[] InboxMail =
    [
        Mail("Report", "First text", id: "report1"),
        Mail("Report", "Other text", id: "report2"),
        Mail("Copies", "Text", "Cc: Cara <cara@example.org>\r\nBcc: Dan <dan@example.org>\r\n", status: "0003"),
        Mail("Files", "--b\r\nContent-Type: text/plain\r\n\r\nSee the files\r\n" + File_("a.bin", "AAAA") + File_("a.bin", "BBBB") + "--b--", Mixed),
        Mail("Nested", "--b\r\nContent-Type: text/plain\r\n\r\nSee the mail\r\n--b\r\nContent-Type: message/rfc822\r\n\r\nFrom: eve@example.com\r\nSubject: Inner\r\n\r\nInner text\r\n--b--", Mixed),
        Mail("Pictures", "--b\r\nContent-Type: text/html; charset=utf-8\r\n\r\n<p>x</p><img src=\"cid:p1\"><img src=\"cid:p2\">\r\n" +
            "--b\r\nContent-Type: image/png; name=\"1.png\"\r\nContent-ID: <p1>\r\nContent-Disposition: inline; filename=\"1.png\"\r\nContent-Transfer-Encoding: base64\r\n\r\nAQID\r\n" +
            "--b\r\nContent-Type: image/png; name=\"2.png\"\r\nContent-ID: <p2>\r\nContent-Disposition: inline; filename=\"2.png\"\r\nContent-Transfer-Encoding: base64\r\n\r\nBAUG\r\n--b--", "Content-Type: multipart/related; boundary=b\r\n"),
    ];

    private const string Calendar = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\n" +
        "BEGIN:VEVENT\r\nUID:series\r\nSUMMARY:Weekly\r\nDTSTART:20270301T090000Z\r\nDTEND:20270301T100000Z\r\nRRULE:FREQ=WEEKLY;COUNT=5\r\nEND:VEVENT\r\n" +
        "BEGIN:VEVENT\r\nUID:series\r\nRECURRENCE-ID:20270308T090000Z\r\nSUMMARY:Weekly moved\r\nDTSTART:20270309T110000Z\r\nDTEND:20270309T120000Z\r\nEND:VEVENT\r\n" +
        "BEGIN:VEVENT\r\nUID:one\r\nSUMMARY:Dentist\r\nDTSTART:20270310T090000Z\r\nDTEND:20270310T100000Z\r\nBEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-PT15M\r\nEND:VALARM\r\nEND:VEVENT\r\n" +
        "BEGIN:VTODO\r\nUID:todo\r\nSUMMARY:Shopping\r\nDUE:20270311T120000Z\r\nEND:VTODO\r\nEND:VCALENDAR\r\n";

    /// <summary>Writes the source into this folder.</summary>
    internal static ConversionConfig Write(string directory)
    {
        SourceConfig Folder(string[] path, params string[] mails)
        {
            string file = Path.Combine(directory, path[^1]);
            File.WriteAllText(file, string.Concat(mails), new UTF8Encoding(false));
            return new() { Type = "mbox", Path = file, TargetFolderPath = [.. path] };
        }
        string book = Path.Combine(directory, "abook.sqlite"), calendar = Path.Combine(directory, "home.ics");
        using (var db = new SqliteConnection($"Data Source={book};Pooling=False"))
        {
            db.Open();
            using SqliteCommand make = db.CreateCommand();
            make.CommandText = """
                CREATE TABLE properties (card TEXT, name TEXT, value TEXT);
                CREATE TABLE lists (uid TEXT PRIMARY KEY, name TEXT, nickName TEXT, description TEXT);
                CREATE TABLE list_cards (list TEXT, card TEXT, PRIMARY KEY(list, card));
                INSERT INTO properties VALUES ('c1','DisplayName','Anna'), ('c1','PrimaryEmail','anna@example.com'), ('c1','CellularNumber','1234'),
                    ('c2','DisplayName','Bo'), ('c2','PrimaryEmail','bo@example.org');
                INSERT INTO lists VALUES ('l1','Team','','');
                INSERT INTO list_cards VALUES ('l1','c1'), ('l1','c2');
                """;
            make.ExecuteNonQuery();
        }
        File.WriteAllText(calendar, Calendar, new UTF8Encoding(false));
        return new()
        {
            Outputs =
            [
                new()
                {
                    Name = "Mail",
                    Sources = [Folder([Inbox], InboxMail), Folder([Sent], Mail("Report", "Sent text", id: "report3")), Folder([Empty]), Folder([Projects], Mail("Plan", "Plan text")), Folder([Projects, Year], Mail("Budget", "Budget text"))],
                    Contacts = [new() { Path = book, Format = "thunderbird-sqlite", TargetFolderPath = ["Contacts"] }],
                    Calendars = [new() { StorePath = calendar, IncludeAppointments = true, IncludeTasks = true, AppointmentFolderPath = ["Home"], TaskFolderPath = ["Tasks"] }],
                },
            ],
        };
    }

    internal static string HashOf(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));

    internal static Dictionary<string, string> HashesOf(string directory) =>
        Directory.GetFiles(directory, "*", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(directory, f), HashOf);

    internal static void Edit(string pst, Action<PSTFile> edit)
    {
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            file.BeginSavingChanges();
            edit(file);
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
    }

    internal static PSTFolder At(PSTFile file, params string[] path) => path.Aggregate(file.TopOfPersonalFolders, (folder, name) => folder.FindChildFolder(name) ?? throw new InvalidOperationException("No folder " + name));

    internal static MessageObject Item(PSTFolder folder, string subject, int number = 0) =>
        Enumerable.Range(0, folder.MessageCount).Select(folder.GetMessage).Where(m => (m.PC.GetStringProperty(PropertyID.PidTagSubject) ?? "").TrimStart('\u0001').EndsWith(subject, StringComparison.Ordinal) || m.PC.GetStringProperty(PropertyID.PidTagDisplayName) == subject).ElementAt(number);

    /// <summary>Changes one item and its row in the folder, so that only a comparison with the source can find it.</summary>
    internal static void Change(PSTFile file, string folder, string subject, Action<MessageObject> change, int number = 0)
    {
        PSTFolder parent = At(file, folder);
        MessageObject item = Item(parent, subject, number);
        // Else the library writes the time of now, which is a fault of its own.
        item.SourceModified = item.PC.GetDateTimeProperty(PropertyID.PidTagLastModificationTime);
        change(item);
        item.SaveChanges();
        parent.UpdateMessage(item);
        parent.SaveChanges();
    }

    /// <summary>Changes one attachment.</summary>
    internal static void ChangeFile(PSTFile file, string subject, int index, Action<PropertyContext> change) => Change(file, Inbox, subject, m =>
    {
        AttachmentObject attachment = m.GetAttachmentObject(index);
        change(attachment.PC);
        attachment.SaveChanges(m.SubnodeBTree);
    });

    /// <summary>Lets one item have exactly the content of another one, and its row too.</summary>
    internal static void Replace(PSTFile file, uint item, DataTree data, SubnodeBTree? subnodes)
    {
        file.NodeBTree.UpdateNodeEntry(new NodeID(item), data, subnodes);
        file.BlockBTree.IncrementBlockEntryReferenceCount(data.RootBlock.BlockID);
        if (subnodes?.RootBlock is { } root) file.BlockBTree.IncrementBlockEntryReferenceCount(root.BlockID);
        InRow(file, item);
    }

    private static void InRow(PSTFile file, uint item)
    {
        MessageObject now = file.GetMessage(new NodeID(item));
        PSTFolder folder = PSTFolder.GetFolder(file, now.ParentNodeID);
        folder.UpdateMessage(now);
        folder.SaveChanges();
    }

    /// <summary>Exchanges two items with their rows.</summary>
    internal static void Swap(PSTFile file, MessageObject a, MessageObject b)
    {
        file.NodeBTree.UpdateNodeEntry(a.NodeID, b.DataTree, b.SubnodeBTree);
        file.NodeBTree.UpdateNodeEntry(b.NodeID, a.DataTree, a.SubnodeBTree);
        InRow(file, a.NodeID.Value);
        InRow(file, b.NodeID.Value);
    }

    internal static void NoPartialFolder(string output) => Assert.Empty(Directory.GetDirectories(output, "*.partial-*"));
}
