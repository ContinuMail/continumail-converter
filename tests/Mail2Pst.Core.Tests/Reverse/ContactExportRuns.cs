// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reverse.Items;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

/// <summary>
/// The two steps that tools/fidelity/contacts_back.py needs from this program. It names a folder in M2P_CONTACT_RUN, reads the
/// results with its own code, and without that name nothing happens here.
/// </summary>
public class ContactExportRuns
{
    private static readonly string? Folder = Environment.GetEnvironmentVariable("M2P_CONTACT_RUN");

    /// <summary>From every x.pst in the folder: x.N.sqlite for each folder of contacts, and x.json with what was reported.</summary>
    [Fact]
    public void Export()
    {
        if (Folder is null) return;
        foreach (string pst in Directory.GetFiles(Folder, "*.pst"))
        {
            var file = new PSTFile(pst, FileAccess.Read);
            var report = new List<string[]>(); var books = new List<object>(); var uids = new HashSet<string>();
            try
            {
                var directory = new Lazy<Core.Reverse.DirectoryAddresses>(() => Core.Reverse.DirectoryAddresses.Of(pst, default));
                var waiting = new Stack<PSTFolder>([file.TopOfPersonalFolders]);
                while (waiting.TryPop(out PSTFolder? folder))
                {
                    foreach (PSTFolder child in folder.GetChildFolders()) waiting.Push(child);
                    if (folder.ContainerClass?.StartsWith("IPF.Contact", StringComparison.OrdinalIgnoreCase) != true) continue;
                    string book = $"{Path.ChangeExtension(pst, null)}.{books.Count}.sqlite";
                    ContactExport.Result done = ContactExport.Write(file, folder, book, (code, message, origin, _) => report.Add([code, message, origin.ToString()]), directory, uids, inNotes: Notes);
                    bool holds = ContactReadback.Holds(file, folder, null, book, directory, default, inNotes: Notes);
                    var unseen = new List<string>();
                    for (int i = 0; i < Faults && File.Exists(book); i++) if (Fault(book, new Random(i + 1)) is { } fault && ContactReadback.Holds(file, folder, null, book + ".fault", directory, default, inNotes: Notes)) unseen.Add(fault);
                    books.Add(new { folder = folder.DisplayName, holds, unseen, node = folder.NodeID.Value, book = File.Exists(book) ? Path.GetFileName(book) : null, done.Contacts, done.Groups, done.Cards });
                }
            }
            finally { file.CloseFile(); }
            File.WriteAllText(Path.ChangeExtension(pst, ".json"), JsonSerializer.Serialize(new { books, report }));
        }
    }

    private static readonly bool Notes = Environment.GetEnvironmentVariable("M2P_CONTACT_NOTES") != "0";
    private static readonly int Faults = int.Parse(Environment.GetEnvironmentVariable("M2P_CONTACT_FAULTS") ?? "0");

    /// <summary>With M2P_CONTACT_FAULTS: a copy of the book with one other letter or digit in one value.</summary>
    private static string? Fault(string book, Random r)
    {
        File.Copy(book, book + ".fault", true);
        using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={book}.fault;Pooling=False");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT 'properties', rowid, value, name FROM properties UNION ALL SELECT 'lists', rowid, name, 'name' FROM lists";
        var rows = new List<(string Table, long Row, string Value, string Name)>();
        using (var all = command.ExecuteReader()) while (all.Read()) rows.Add((all.GetString(0), all.GetInt64(1), all.GetString(2), all.GetString(3)));
        if (rows.Count == 0) return null;
        var (table, row, value, name) = rows[r.Next(rows.Count)];
        int[] places = [.. Enumerable.Range(0, value.Length).Where(i => char.IsAsciiLetterOrDigit(value[i]))];
        if (places.Length == 0) return null;
        int at = places[r.Next(places.Length)];
        char other = char.IsAsciiDigit(value[at]) ? (char)('0' + (value[at] - '0' + 1) % 10) : value[at] is 'z' or 'Z' ? (char)(value[at] - 1) : (char)(value[at] + 1);
        command.CommandText = table == "lists" ? "UPDATE lists SET name = $v WHERE rowid = $r" : "UPDATE properties SET value = $v WHERE rowid = $r";
        command.Parameters.AddWithValue("$v", value[..at] + other + value[(at + 1)..]);
        command.Parameters.AddWithValue("$r", row);
        command.ExecuteNonQuery();
        return $"{name}: {value[Math.Max(0, at - 30)..at]}[{value[at]}>{other}]{value[(at + 1)..Math.Min(value.Length, at + 20)]}";
    }

    /// <summary>With M2P_CONTACT_SEED: one PST with contacts and groups as other programs than ours store them, each with values taken by chance.</summary>
    [Fact]
    public void Make()
    {
        if (Folder is null || Environment.GetEnvironmentVariable("M2P_CONTACT_SEED") is not { } seed) return;
        var r = new Random(int.Parse(seed));
        string path = Path.Combine(Folder, $"outlook-{seed}.pst");
        PSTFile.CreateEmptyStore(path);
        var file = new PSTFile(path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            file.BeginSavingChanges();
            PSTFolder folder = file.TopOfPersonalFolders.CreateChildFolder("Contacts", FolderItemTypeName.Contact), other = file.TopOfPersonalFolders.CreateChildFolder("More", FolderItemTypeName.Contact);
            var people = new List<(NodeID Node, string Name, string?[] Mails)>();
            byte[] store = PSTNode.GetPSTNode(file, new NodeID(0x21)).PC.GetBytesProperty(PropertyID.PidTagRecordKey);
            for (int i = 0; i < 60; i++) people.Add(Person(i < 50 ? folder : other, i));
            var groups = new List<NodeID>();
            for (int i = 0; i < 12; i++) groups.Add(Group(i));
            folder.SaveChanges();
            other.SaveChanges();
            file.EndSavingChanges();

            bool Chance(int percent) => r.Next(100) < percent;
            string Word()
            {
                string[] words = ["Ann", "Bo Lee", "Æble", "漢字", "😀 x", "a;b", "a,b", "a\\b", "a\\nb", "\"q\"", "two\r\nlines", "a: b", " x ", "x=y", "^n", "Jr.", "ʼs", "1", "a\tb", "http://example.com/?a=1,2;3", new('w', 90), "lf\nonly", "e\u0301"];
                return words[r.Next(words.Length)] + (Chance(50) ? r.Next(1000).ToString() : "");
            }
            string Odd() => Chance(4) ? "n\0ul" : Chance(4) ? "half\ud83d" : Chance(4) ? "bell\u0007" : Chance(3) ? "" : Chance(3) ? "   " : Word();
            PropertyID A(int id) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, PropertySetGuid.PSETID_Address));
            PropertyID C(int id) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, PropertySetGuid.PSETID_Common));
            PropertyID S(string name) => (PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, name);
            void Text(PropertyContext pc, PropertyID id, string text) => pc.SetExternalProperty(id, PropertyTypeName.PtypString, MemoryMarshal.AsBytes(text.AsSpan()).ToArray());

            (NodeID, string, string?[]) Person(PSTFolder into, int number)
            {
                ContactMessage item = ContactMessage.CreateNewContact(file, into.NodeID);
                PropertyContext pc = item.PC;
                string name = $"P{number} {Word()}";
                if (Chance(8)) pc.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.Contact.Own");
                if (Chance(90)) Text(pc, PropertyID.PidTagDisplayName, name);
                foreach (int id in new[] { 0x3A45, 0x3A06, 0x3A44, 0x3A11, 0x3A05, 0x3A4F, 0x3A16, 0x3A17, 0x3A18, 0x3A46, 0x3A08, 0x3A1B, 0x3A09, 0x3A2F, 0x3A1C, 0x3A1F, 0x3A21, 0x3A24, 0x3A25, 0x3A23, 0x3A50, 0x3A51, 0x3A0C, 0x1000, 0x3A1A, 0x3A57, 0x3A1E, 0x3A2D, 0x3A4B, 0x3A2E,
                        0x3A02, 0x3A1D, 0x3A2C, 0x3A48, 0x3A4E, 0x3A30, 0x3A19, 0x3A0D, 0x3A43, 0x3A47, 0x3A49, 0x3A4A, 0x3A4C, 0x3A00, 0x3A07, 0x3A5D, 0x3A59, 0x3A5C, 0x3A5B, 0x3A5A, 0x3A5E, 0x3A63, 0x3A5F, 0x3A62, 0x3A61, 0x3A60, 0x3A64, 0x3A29, 0x3A27, 0x3A15, 0x3AFE })
                    if (Chance(25)) Text(pc, (PropertyID)id, Odd());
                foreach (int id in new[] { 0x8005, 0x802B, 0x8062, 0x801A, 0x801B, 0x801C, 0x8045, 0x8046, 0x8047, 0x8048, 0x8049, 0x804A, 0x804F, 0x8050, 0x8051, 0x8052, 0x802C, 0x802D, 0x802E, 0x80D8 })
                    if (Chance(25)) Text(pc, A(id), Odd());
                if (Chance(30)) pc.SetInt32Property(A(0x8022), r.Next(5));
                if (Chance(30)) pc.SetInt32Property(A(0x8006), new[] { -1, 0x3001, 0x8017 }[r.Next(3)]);
                if (Chance(20)) pc.SetInt32Property((PropertyID)0x0036, r.Next(4));
                if (Chance(20)) pc.SetInt32Property((PropertyID)0x0017, r.Next(3));
                if (Chance(20)) pc.SetBooleanProperty(C(0x8506), Chance(50));
                if (Chance(20)) pc.SetBooleanProperty(C(0x8503), Chance(50));
                if (Chance(20)) pc.SetDateTimeProperty(C(0x8502), new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc));
                if (Chance(20)) pc.SetInt16Property((PropertyID)0x3A4D, (short)r.Next(4));
                foreach (var (instant, plain) in new[] { (0x3A42, 0x80DE), (0x3A41, 0x80DF) })
                {
                    var day = new DateTime(r.Next(5) == 0 ? 1604 : r.Next(1900, 2020), r.Next(1, 13), r.Next(1, 29), 0, 0, 0, DateTimeKind.Utc);
                    if (Chance(30)) pc.SetDateTimeProperty((PropertyID)instant, day.AddHours(new[] { -13, -2, -1, 0, 5, 8, 11 }[r.Next(7)]));
                    if (Chance(30)) pc.SetDateTimeProperty(A(plain), day.AddDays(Chance(10) ? 7 : 0));      // sometimes the two do not agree
                }
                if (Chance(25)) pc.SetMultiStringProperty(S("Keywords"), Enumerable.Range(0, r.Next(1, 4)).Select(_ => Word().Trim()).Distinct().ToList());
                if (Chance(15)) pc.SetMultiStringProperty((PropertyID)0x3A58, [Word().Trim(), Word().Trim()]);
                if (Chance(20)) Text(pc, S("Own field " + r.Next(3)), Odd());
                if (Chance(25))
                {
                    pc.SetBytesProperty(C(0x8540), ContactReturnTests.Fields("Unpaid", "Share", "Length", "Whole"));
                    pc.SetBooleanProperty(S("Unpaid"), Chance(50));
                    pc.SetInt32Property(S("Length"), r.Next(3)); pc.SetInt32Property(S("Whole"), r.Next(3));
                    pc.SetExternalProperty(S("Share"), PropertyTypeName.PtypFloating64, BitConverter.GetBytes(r.Next(5) / 8.0));
                }
                if (Chance(10)) pc.SetBooleanProperty(S("Of a program"), Chance(50));
                if (Chance(10)) pc.SetInt32Property((PropertyID)0x3AFD, r.Next(2));
                string[] noted = ["X-ODD", "Phone details", "Label", "E-mail 4", "Birthday", "_x", "Skype", "Business phone 3", "Home address 2", "More values"];
                if (Chance(20)) Text(pc, S("Thunderbird: " + noted[r.Next(noted.Length)]), Odd());
                if (Chance(10)) pc.SetBytesProperty((PropertyID)0x3A71, [1, 2, 3, (byte)r.Next(256)]);
                if (Chance(10)) pc.SetExternalProperty((PropertyID)0x3A72, PropertyTypeName.PtypFloating64, BitConverter.GetBytes(r.NextDouble()));
                if (Chance(10)) pc.SetExternalProperty((PropertyID)0x3A73, (PropertyTypeName)0x1003, [1, 0, 0, 0, 2, 0, 0, 0]);
                if (Chance(50)) OfOutlook(pc);
                var mails = new string?[3];
                for (int i = 0; i < 3; i++)
                {
                    if (!Chance(50)) continue;
                    string mail = $"p{number}.{i}@example.com";
                    int at = 0x8080 + 16 * i, kind = r.Next(6);
                    mails[i] = mail;
                    Text(pc, A(at), Chance(50) ? $"{name} ({mail})" : Odd());
                    Text(pc, A(at + 2), kind == 0 ? "EX" : kind == 1 ? "NOTES" : "SMTP");
                    Text(pc, A(at + 3), kind == 0 ? $"/o=Example/cn=p{number}.{i}" : mail);
                    if (kind == 0 ? Chance(60) : Chance(80)) Text(pc, A(at + 4), mail);
                    if (kind != 0) pc.SetBytesProperty(A(at + 5), ReplyRecipientEntries.BuildOneOffEntryId(mail, mail));
                }
                if (Chance(20)) new AttachmentWriter().Write(file, item, new AttachmentSpec("ContactPicture.jpg", "image/jpeg", AttachmentContent.FromBytes([0xFF, 0xD8, 0xFF, (byte)number]), IsContactPhoto: true));
                if (Chance(15)) new AttachmentWriter().Write(file, item, new AttachmentSpec("file " + number + ".bin", "application/octet-stream", AttachmentContent.FromBytes([1, 2, (byte)number])));
                item.SaveChanges();
                into.AddMessage(item);
                return (item.NodeID, name, mails);
            }

            // What Outlook 16 writes by itself, as it was in a PST of its own. Now and then something else stands in the same place.
            void OfOutlook(PropertyContext pc, bool group = false)
            {
                string? Has(int id) => pc.GetStringProperty((PropertyID)id);
                bool Other() => Chance(6);
                void Say(PropertyID id, string own) => Text(pc, id, Other() ? Word() : own);
                string window = string.Join(' ', new[] { Has(0x3A06), Has(0x3A44), Has(0x3A11), Has(0x3A05) }.Where(n => !string.IsNullOrWhiteSpace(n) && !n.Any(char.IsControl) && n == n.Trim() && !n.Contains('\uFFFD')));
                if (new[] { 0x3A06, 0x3A44, 0x3A11, 0x3A05 }.Any(id => Has(id) is { } n && !window.Contains(n))) window = "";
                if (window.Length > 0 && !group) { Say((PropertyID)0x0037, "\u0001\u0001" + window); Say((PropertyID)0x0070, window); }
                foreach (int id in new[] { 0x0042, 0x0C1A, 0x0065, 0x0C1F }) Say((PropertyID)id, "Unknown");
                foreach (int id in new[] { 0x0064, 0x0C1E }) Say((PropertyID)id, "UNKNOWN");
                foreach (int id in new[] { 0x003B, 0x0C1D }) pc.SetBytesProperty((PropertyID)id, Other() ? "SMTP:A@EXAMPLE.COM\0"u8.ToArray() : "UNKNOWN:UNKNOWN\0"u8.ToArray());
                foreach (int id in new[] { 0x0041, 0x0C19 }) pc.SetBytesProperty((PropertyID)id, [0, 0, 0, 0, .. Convert.FromHexString("812B1FA4BEA310199D6E00DD010F5402"), 0, 0, 0, 0, .. System.Text.Encoding.ASCII.GetBytes(Other() ? "Ann\0SMTP\0a@example.com\0" : "Unknown\0UNKNOWN\0Unknown\0")]);
                if (Has(0x1000) is { Length: > 2 } note && !note.Any(char.IsSurrogate) && !note.Contains('\uFFFD') && !note.Contains('\0')) foreach (int id in new[] { 0x3FD9, 0x6619 }) Say((PropertyID)id, note[..r.Next(1, note.Length)]);
                var time = new DateTime(2026, 12, 26, 11, 0, r.Next(60), DateTimeKind.Utc);
                pc.SetDateTimeProperty((PropertyID)0x0E06, time);
                pc.SetDateTimeProperty(C(0x85BF), Other() ? time.AddDays(1) : time);
                pc.SetBooleanProperty((PropertyID)0x0002, !Chance(20));
                if (Chance(30)) pc.SetBooleanProperty((PropertyID)0x002B, true);
                if (Chance(30)) pc.SetInt32Property((PropertyID)0x1090, 2);
                if (Chance(30)) { pc.SetBooleanProperty((PropertyID)0x0C17, true); pc.SetBooleanProperty((PropertyID)0x0063, true); }
                byte[] random = new byte[16]; r.NextBytes(random);
                if (!Other()) (random[7], random[8]) = ((byte)(random[7] & 15 | 0x40), (byte)(random[8] & 0x3F | 0x80)); else random[7] = 0x20;
                pc.SetBytesProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, file.NameToIDMap.HintOf(PropertySetGuid.PSETID_Common), "InTransitMessageCorrelator"), random);
                pc.SetInt32Property((PropertyID)0x1080, group ? 514 : 512);
                if (group) return;
                if (Chance(40)) Say((PropertyID)0x3A0A, string.Concat(new[] { 0x3A06, 0x3A44, 0x3A11 }.Select(id => Has(id)?.Trim() is { Length: > 0 } n && char.IsAsciiLetterOrDigit(n[0]) ? n[..1] + "." : "")) is { Length: > 0 } made ? made : "Q");
                if (Chance(20)) Text(pc, (PropertyID)0x3A10, "17");
                foreach (var (code, country) in new[] { (0x80DA, (PropertyID)0x3A5A), (0x80DB, A(0x8049)), (0x80DC, (PropertyID)0x3A60) })
                    if (Chance(40)) { Text(pc, country, r.Next(3) switch { 0 => "Denmark", 1 => "Danmark", _ => "Sweden" }); Text(pc, A(code), Chance(70) ? "DK" : Chance(50) ? "SE" : "??"); }
                foreach (var (block, fax) in new[] { (0x80B0, 0x3A23), (0x80C0, 0x3A24), (0x80D0, 0x3A25) })
                {
                    Say(A(block + 2), "FAX");
                    if (window.Length == 0 || Has(fax) is not { } number || string.IsNullOrWhiteSpace(number) || number.Any(char.IsControl) || number.Any(char.IsSurrogate) || number != number.Trim()) continue;
                    string name = Other() ? "Somebody" : window, address = $"{name}@{(Other() ? "+45 99" : number)}";
                    Text(pc, A(block + 3), address); Text(pc, A(block + 4), name);
                    pc.SetBytesProperty(A(block + 5), [0, 0, 0, 0, .. Convert.FromHexString("812B1FA4BEA310199D6E00DD010F5402"), 0, 0, 0, 0x80, .. System.Text.Encoding.Unicode.GetBytes($"{name}\0FAX\0{address}\0")]);
                }
                pc.SetInt32Property((PropertyID)0x3FF1, 2057); pc.SetInt32Property(A(0x8023), 256); pc.SetInt32Property(C(0x8510), 81); pc.SetInt32Property(C(0x8552), 1620625); Text(pc, C(0x8554), "16.0");
                pc.SetExternalProperty(A(0x8026), (PropertyTypeName)0x1003, [0x17, 0x80, 0, 0, 0x37, 0x80, 0, 0]);
                pc.SetExternalProperty(A(0x8027), (PropertyTypeName)0x1003, [0x80, 0x80, 0, 0, (byte)(Other() ? 0x81 : 0x90), 0x80, 0, 0]);
                foreach (int id in new[] { 0x804D, 0x804E }) if (Chance(30)) pc.SetBytesProperty(A(id), [0, 0, 0, 0, .. store, 0x24, 0xED, 0x20, 0]);
            }

            NodeID Group(int number)
            {
                ContactMessage item = ContactMessage.CreateNewContact(file, folder.NodeID);
                PropertyContext pc = item.PC;
                pc.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.DistList");
                Text(pc, A(0x8053), $"G{number} {Word()}");
                if (Chance(50)) Text(pc, (PropertyID)0x1000, Odd());
                if (Chance(20)) Text(pc, S("Own field 1"), Odd());
                if (Chance(50)) OfOutlook(pc, group: true);
                var members = new List<(byte[] Entry, byte[] OneOff)>();
                for (int i = r.Next(7); i > 0; i--)
                {
                    var (node, name, mails) = people[r.Next(people.Count)];
                    int kind = r.Next(6), which = r.Next(3);
                    byte[] Entry(NodeID n) => [0, 0, 0, 0, .. store, .. BitConverter.GetBytes(n.Value)];
                    if (kind <= 2 && mails[which] is { } mail) members.Add((Wrap((byte)(0xC3 + 16 * which), Entry(node)), ReplyRecipientEntries.BuildOneOffEntryId(name, mail)));
                    else if (kind == 3 && groups.Count > 0) members.Add((Wrap(0xB4, Entry(groups[r.Next(groups.Count)])), ReplyRecipientEntries.BuildOneOffEntryId("group", "")));
                    else { byte[] plain = ReplyRecipientEntries.BuildOneOffEntryId($"Guest {r.Next(5)}", "guest@example.org"); members.Add((kind == 4 ? plain : Wrap(0xB5, plain), plain)); }
                }
                byte[][] entries = members.Select(m => m.Entry).ToArray();
                if (members.Count > 0)
                {
                    pc.SetExternalProperty(A(0x8055), (PropertyTypeName)0x1102, List(entries));
                    pc.SetExternalProperty(A(0x8054), (PropertyTypeName)0x1102, List(members.Select(m => m.OneOff).ToArray()));
                    pc.SetInt32Property(A(0x804C), Chance(10) ? 1 : ContactWriter.Checksum(entries));
                }
                item.SaveChanges();
                folder.AddMessage(item);
                return item.NodeID;
            }
        }
        finally { file.CloseFile(); }
    }

    private static byte[] Wrap(byte kind, byte[] entry) => [0, 0, 0, 0, .. Convert.FromHexString("C091ADD3519DCF11A4A900AA0047FAA4"), kind, .. entry];
    private static byte[] List(byte[][] values)
    {
        int at = 4 + 4 * values.Length;
        return [.. BitConverter.GetBytes(values.Length), .. values.SelectMany(v => { byte[] o = BitConverter.GetBytes(at); at += v.Length; return o; }), .. values.SelectMany(v => v)];
    }
}
