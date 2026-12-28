// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Text;
using Mail2Pst.Core;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using Microsoft.Data.Sqlite;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>What Outlook shows with a mail and Thunderbird has no place for: into a field of the exported mail, and back.</summary>
public sealed class OutlookValueRoundTripTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(_dir, true); }

    private const string Field = "X-ContinuMail-Outlook-Values";
    /// <summary>What Outlook 16 stored for "Approve;Reject", and for four own fields: a yes/no, a date, a number and a text.</summary>
    private const string RealButtons = "AgEGAAAAAAAAAAVSZXBseQhJUE0uTm90ZQdNZXNzYWdlAlJFBQAAAAAAAAAAAQAAAAAAAAACAAAAZgAAAAIAAAABAAAADFJlcGx5IHRvIEFsbAhJUE0uTm90ZQdNZXNzYWdlAlJFBQAAAAAAAAAAAQAAAAAAAAACAAAAZwAAAAMAAAACAAAAB0ZvcndhcmQISVBNLk5vdGUHTWVzc2FnZQJGVwUAAAAAAAAAAAEAAAAAAAAAAgAAAGgAAAAEAAAAAwAAAA9SZXBseSB0byBGb2xkZXIISVBNLlBvc3QEUG9zdAAFAAAAAAAAAAABAAAAAAAAAAIAAABsAAAACAAAAAQAAAAHQXBwcm92ZQhJUE0uTm90ZQAHQXBwcm92ZQAAAAAAAAAAAAEAAAACAAAAAgAAAAEAAAD/////BAAAAAZSZWplY3QISVBNLk5vdGUABlJlamVjdAAAAAAAAAAAAAEAAAACAAAAAgAAAAIAAAD/////BAEFUgBlAHAAbAB5AAJSAEUADFIAZQBwAGwAeQAgAHQAbwAgAEEAbABsAAJSAEUAB0YAbwByAHcAYQByAGQAAkYAVwAPUgBlAHAAbAB5ACAAdABvACAARgBvAGwAZABlAHIAAAdBAHAAcAByAG8AdgBlAAdBAHAAcAByAG8AdgBlAAZSAGUAagBlAGMAdAAGUgBlAGoAZQBjAHQA";
    private const string RealFields = "AwEEAAAARQAAAAsAAAAAAAgAQgBpAGwAbABhAGIAbABlAAhCaWxsYWJsZQAAAAAEAAAAEQAAAAhCAGkAbABsAGEAYgBsAGUAAAAAAEUAAAAHAAAAAAADAEQAdQBlAANEdWUAAAAABQAAAAcAAAADRAB1AGUAAAAAAEUAAAAFAAAAAAAFAEgAbwB1AHIAcwAFSG91cnMAAAAAAQAAAAsAAAAFSABvAHUAcgBzAAAAAABFAAAACAAAAAAABwBQAHIAbwBqAGUAYwB0AAdQcm9qZWN0AAAAAAAAAAAPAAAAB1AAcgBvAGoAZQBjAHQAAAAAAA==";

    /// <summary>MS-OXOMSG 2.2.1.74, as Outlook 16 writes it: four actions of every mail, then the buttons, then all names once more in Unicode. Without these it cannot open the mail.</summary>
    internal static byte[] Verbs(params string[] buttons)
    {
        var all = new List<(int Type, string Name, string Class, string Form, string Prefix, int Us, int Send, int Id, int Order)>
        {
            (0, "Reply", "IPM.Note", "Message", "RE", 5, 0, 102, 2), (1, "Reply to All", "IPM.Note", "Message", "RE", 5, 0, 103, 3),
            (2, "Forward", "IPM.Note", "Message", "FW", 5, 0, 104, 4), (3, "Reply to Folder", "IPM.Post", "Post", "", 5, 0, 108, 8),
        };
        all.AddRange(buttons.Select((name, i) => (4, name, "IPM.Note", "", name, 0, 2, i + 1, -1)));
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write((short)0x0102); w.Write(all.Count);
        foreach (var v in all)
        {
            w.Write(v.Type); w.Write(v.Name); w.Write(v.Class); w.Write(v.Form); w.Write(v.Prefix);
            w.Write(v.Us); w.Write((byte)0); w.Write(0); w.Write(1); w.Write(v.Send); w.Write(2); w.Write(v.Id); w.Write(v.Order);
        }
        w.Write((short)0x0104);
        foreach (var v in all) foreach (string text in new[] { v.Name, v.Prefix }) { w.Write((byte)text.Length); w.Write(System.Text.Encoding.Unicode.GetBytes(text)); }
        return stream.ToArray();
    }

    [Fact]
    public void TheButtonsOfTheseTests_AreThoseOfOutlook() => Assert.Equal(RealButtons, Convert.ToBase64String(Verbs("Approve", "Reject")));

    /// <summary>Four drafts that Outlook 16 saved. The bytes are read without the code that carries them: with others Outlook shows no buttons and no fields.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhatOutlookSaved_ComesBackByteForByte(bool draft)
    {
        string pst = Pst((file, note) =>
        {
            if (draft) note.PC.SetInt32Property(PropertyID.PidTagMessageFlags, 9);
            note.PC.SetBytesProperty(Common(file, 0x8520), Convert.FromBase64String(RealButtons));
            note.PC.SetBytesProperty(Common(file, 0x8540), Convert.FromBase64String(RealFields));
            note.PC.SetBooleanProperty(Named(file, "Billable"), true);
            note.PC.SetDateTimeProperty(Named(file, "Due"), DateTime.FromFileTimeUtc(134484516000000000));
            note.PC.SetExternalProperty(Named(file, "Hours"), PropertyTypeName.PtypFloating64, BitConverter.GetBytes(2.5));
            note.PC.SetStringProperty(Named(file, "Project"), "Blue");
            foreach (int asks in new[] { 0x0063, 0x0C17, 0x0023 }) note.PC.SetBooleanProperty((PropertyID)asks, true);
            foreach (int time in new[] { 0x000F, 0x3FEF }) note.PC.SetDateTimeProperty((PropertyID)time, DateTime.FromFileTimeUtc(134483616000000000));
        });
        string[] before = Raw(pst);
        Assert.DoesNotContain(before, v => v.EndsWith('='));
        var (root, report) = Export(pst);
        Assert.Equal(RunOutcome.Complete, report.Outcome);
        var (again, import) = Import(root);
        Assert.Empty(Codes(import));
        Assert.Equal(before, Raw(again));

        static string[] Raw(string path)
        {
            var file = new PSTFile(path, FileAccess.Read);
            try
            {
                PropertyContext pc = Assert.Single(Mails(file.TopOfPersonalFolders)).PC;
                string Bytes(string name, PropertyID id) => $"{name} " + (pc.GetRecordByPropertyID(id) is { } r ? $"{r.wPropType} {(r.IsExternal ? Convert.ToHexString(pc.GetExternalRecordData(r)) : r.dwValueHnid)}" : "=");
                return [.. new[] { 0x8520, 0x8540 }.Select(id => Bytes($"{id:X4}", Common(file, id))), .. new[] { "Billable", "Due", "Hours", "Project" }.Select(n => Bytes(n, Named(file, n))),
                    .. new[] { 0x0063, 0x0C17, 0x0023, 0x000F, 0x3FEF }.Select(id => Bytes($"{id:X4}", (PropertyID)id))];
            }
            finally { file.CloseFile(); }
        }
    }

    /// <summary>Thunderbird takes the time of the last server. Outlook can have another one, which must not turn into that.</summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(40, false)]          // a server and a mailbox differ by seconds
    [InlineData(3600, true)]
    [InlineData(-86400, true)]
    public void TimeOfDeliveryInOutlook_ComesBack(int later, bool carried)
    {
        DateTime hop = new(2027, 1, 5, 9, 0, 5, DateTimeKind.Utc), delivered = hop.AddSeconds(later);
        var (root, report) = Export(Pst((_, note) =>
        {
            note.PC.SetStringProperty((PropertyID)0x007D, "Received: from a.example.com by b.example.org; Tue, 5 Jan 2027 10:00:05 +0100\r\nDate: Tue, 5 Jan 2027 09:59:00 +0100\r\nSubject: Two times\r\n\r\n");
            note.PC.SetDateTimeProperty((PropertyID)0x0039, hop.AddSeconds(-65));
            note.PC.SetDateTimeProperty((PropertyID)0x0E06, delivered);
        }));
        Assert.Equal(RunOutcome.Complete, report.Outcome);
        Assert.Equal(carried, Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Any(f => File.ReadAllText(f).Contains(Field, StringComparison.Ordinal)));
        var (again, import) = Import(root);
        Assert.Empty(Codes(import));
        var file = new PSTFile(again, FileAccess.Read);
        try { Assert.Equal(carried ? delivered : hop, Assert.Single(Mails(file.TopOfPersonalFolders)).PC.GetDateTimeProperty((PropertyID)0x0E06)); }
        finally { file.CloseFile(); }
    }

    /// <summary>Outlook sets both with voting buttons. A mail can have them without any.</summary>
    [Fact]
    public void RequestForAnAnswer_ComesBackWithoutButtons()
    {
        var (root, report) = Export(Pst((file, note) => { note.PC.SetBooleanProperty((PropertyID)0x0063, true); note.PC.SetBooleanProperty((PropertyID)0x0C17, true); }));
        Assert.Empty(report.Issues);
        var file = new PSTFile(Import(root).Pst, FileAccess.Read);
        try { Assert.All(new[] { 0x0063, 0x0C17 }, id => Assert.True(Assert.Single(Mails(file.TopOfPersonalFolders)).PC.GetBooleanProperty((PropertyID)id))); }
        finally { file.CloseFile(); }
    }

    private static PropertyID Common(PSTFile file, int id) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, PropertySetGuid.PSETID_Common));
    private static PropertyID Named(PSTFile file, string name) => (PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, name);

    public static TheoryData<string> Kinds => new(All);
    private static readonly string[] All = ["voting", "broken voting", "answer", "companies", "contacts", "billing", "mileage", "deferred", "delivery report", "field"];

    private static void Set(PSTFile file, PropertyContext pc, string kind)
    {
        switch (kind)
        {
            case "voting": pc.SetBytesProperty(Common(file, 0x8520), Verbs("Approve", "Reject")); break;
            case "broken voting": pc.SetBytesProperty(Common(file, 0x8520), Verbs("Approve")[..20]); break;
            case "answer": pc.SetStringProperty(Common(file, 0x8524), "Approve"); break;
            case "companies": pc.SetMultiStringProperty(Common(file, 0x8539), ["Example Ltd", "Æble & Søn"]); break;
            case "contacts": pc.SetMultiStringProperty(Common(file, 0x853A), ["Anna"]); break;
            case "billing": pc.SetStringProperty(Common(file, 0x8535), "A1"); break;
            case "mileage": pc.SetStringProperty(Common(file, 0x8534), "12"); break;
            case "deferred": pc.SetDateTimeProperty((PropertyID)0x000F, new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc)); break;
            case "delivery report": pc.SetBooleanProperty((PropertyID)0x0023, true); break;
            case "field":
                pc.SetStringProperty(Named(file, "Case number"), "77 / Å");
                pc.SetBooleanProperty(Named(file, "Paid"), true);
                pc.SetInt32Property(Named(file, "Hours"), 7);
                pc.SetExternalProperty(Named(file, "Price"), (PropertyTypeName)0x0006, BitConverter.GetBytes(123400L));
                pc.SetExternalProperty(Named(file, "Share"), PropertyTypeName.PtypFloating64, BitConverter.GetBytes(0.25));
                pc.SetDateTimeProperty(Named(file, "Until"), new DateTime(2031, 5, 6, 7, 0, 0, DateTimeKind.Utc));
                pc.SetMultiStringProperty(Named(file, "Words"), ["one", "two"]);
                pc.SetBytesProperty(Common(file, 0x8540), UserFieldWriter.Definition(["Case number", "Paid", "Hours", "Price", "Share", "Until", "Words", "Never set"]));
                break;
        }
    }

    private string Pst(Action<PSTFile, Note> edit)
    {
        string pst = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".pst");
        OddAttachmentTests.WriteMail(pst, (file, note) =>
        {
            note.Subject = "Mail";
            note.PC.SetStringProperty(PropertyID.PidTagInternetMessageId, "<m@example.com>");
            note.PC.SetStringProperty(PropertyID.PidTagBody, "The text.\r\nFrom here on\r\n");
            edit(file, note);
        });
        return pst;
    }

    private (string Root, ExportReport Report) Export(string pst)
    {
        ExportReport report = new PstExportRunner().Run(pst, Path.Combine(_dir, Guid.NewGuid().ToString("N")), false);
        return (report.StagedIn is { } staged ? Path.Combine(staged, Path.GetFileName(report.OutputRoot)) : report.OutputRoot, report);
    }

    private static string Mbox(string root) => Path.Combine(ThunderbirdProfileWriter.MailRoot(root), "Inbox");

    private (string Pst, ConversionReport Report) Import(string root)
    {
        ConversionReport report = new ConversionRunner().Run(ConfigFromDiscovery.Build(MailProfileDiscovery.Discover(root), new() { ProfilePath = root }), Directory.CreateDirectory(Path.Combine(_dir, Guid.NewGuid().ToString("N"))).FullName);
        return (Assert.Single(report.WrittenFiles()), report);
    }

    private static IEnumerable<MessageObject> Mails(PSTFolder folder) =>
        Enumerable.Range(0, folder.MessageCount).Select(folder.GetMessage).Concat(folder.GetChildFolders().SelectMany(Mails));

    /// <summary>The values of every mail, and of the mails that are attached.</summary>
    private static string[] Values(string pst)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        try { return Mails(file.TopOfPersonalFolders).SelectMany(m => Of(m)).ToArray(); }
        finally { file.CloseFile(); }

        static IEnumerable<string> Of(MessageObject m)
        {
            yield return OutlookOnlyValues.Text(OutlookOnlyValues.Of(m, false, false).Values);
            for (int i = 0; i < m.AttachmentCount; i++)
                if (m.GetAttachmentObject(i) is var a && a.PC.GetInt32Property(PropertyID.PidTagAttachMethod) == 5 && a.PC.GetRecordByPropertyID(PropertyID.PidTagAttachData) is not null)
                    foreach (string inner in Of(a.OpenMessage())) yield return inner;
        }
    }

    private static void Edit(string pst, Action<PSTFile, MessageObject> change)
    {
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            file.BeginSavingChanges();
            foreach (MessageObject mail in Mails(file.TopOfPersonalFolders).ToList()) { change(file, mail); mail.SaveChanges(); }
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
    }

    private static string[] Codes(ConversionReport report) => report.Issues.Select(i => i.Code).Distinct().ToArray();

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Value_ComesBackAsItWas(string kind)
    {
        string pst = Pst((file, note) => Set(file, note.PC, kind));
        string before = Assert.Single(Values(pst));
        Assert.NotEmpty(before);
        var (root, report) = Export(pst);
        Assert.Empty(report.Issues);
        Assert.Equal(RunOutcome.Complete, report.Outcome);
        string text = File.ReadAllText(Mbox(root));
        Assert.Contains($"\r\n{Field}: 1 ", text);
        Assert.DoesNotContain("Example Ltd", text);
        Assert.All(text.Split("\r\n"), l => Assert.True(l.Length <= 100));

        var (again, import) = Import(root);
        Assert.Empty(Codes(import));
        Assert.Equal(before, Assert.Single(Values(again)));
        // It is no header field of the mail.
        var file = new PSTFile(again, FileAccess.Read);
        try { Assert.DoesNotContain(Field, Mails(file.TopOfPersonalFolders).Single().PC.GetStringProperty((PropertyID)0x007D) ?? ""); }
        finally { file.CloseFile(); }

        // And once more, from the PST that the import made. That one has a key of its own.
        var (second, secondReport) = Export(again);
        Assert.Empty(secondReport.Issues);
        Assert.Equal(before, Assert.Single(Values(Import(second).Pst)));
    }

    private static string Fold(string text) => text.Replace("\r\n", "\n");

    [Fact]
    public void TagsStarAndReadMarkInThunderbird_ChangeNothing()
    {
        string pst = Pst((file, note) => { foreach (string kind in All) if (kind != "broken voting") Set(file, note.PC, kind); });
        var (root, _) = Export(pst);
        string text = File.ReadAllText(Mbox(root));
        // Thunderbird also writes the line ends of its system when it copies a mail.
        File.WriteAllText(Mbox(root), Fold(System.Text.RegularExpressions.Regex.Replace(text, "X-Mozilla-Status: ....", "X-Mozilla-Status: 0005").Replace("X-Mozilla-Keys: ", "X-Mozilla-Keys: $label1")));
        var (again, _) = Import(root);
        Assert.Equal(Values(pst), Values(again));
    }

    /// <summary>The mail was edited, sent on as a new one, or the values are of another mail or from another export.</summary>
    [Theory]
    [InlineData("text")]
    [InlineData("subject")]
    [InlineData("new identity")]
    [InlineData("received again")]
    [InlineData("other value")]
    [InlineData("no key")]
    [InlineData("other key")]
    public void ValuesThatDoNotFit_AreNotUsed_ButKeptAsText(string change)
    {
        string pst = Pst((file, note) => Set(file, note.PC, "companies"));
        var (root, _) = Export(pst);
        string text = File.ReadAllText(Mbox(root)), key = Directory.EnumerateFiles(root, OriginalKey.FileName, SearchOption.AllDirectories).Single();
        string changed = change switch
        {
            "text" => text.Replace("The text.", "Another text."),
            "subject" => text.Replace("Subject: Mail", "Subject: Fwd: Mail"),
            "new identity" => text.Replace("m@example.com", "n@example.com"),
            "received again" => text.Replace("Subject: Mail", "Received: from a.example.org by b.example.org; Thu, 1 Jan 2026 10:00:00 +0000\r\nSubject: Mail"),
            "other value" => Other(text),
            _ => text,
        };
        if (change is "no key" or "other key") File.Delete(key); else Assert.NotEqual(text, changed);
        if (change == "other key") OriginalKey.Write(key, [OriginalKey.Of("another")]);
        File.WriteAllText(Mbox(root), changed);
        var (again, report) = Import(root);
        Assert.Equal(["outlook-values-not-used"], Codes(report));
        Assert.Equal(IssueOrigin.Notice, report.Issues.Single().Origin);
        Assert.Equal("", Assert.Single(Values(again)));
        string field = FieldIn(changed);
        var (back, exported) = Export(again);
        Assert.Equal(RunOutcome.Complete, exported.Outcome);
        Assert.Equal(field, FieldIn(File.ReadAllText(Mbox(back))));     // nothing is lost, and nobody takes it for a value
        Assert.Equal("", Assert.Single(Values(Import(back).Pst)));

        static string FieldIn(string text) => System.Text.RegularExpressions.Regex.Match(text, $"(?<=\n){Field}:.*\n( .*\n)*").Value.Replace("\r", "");
        static string Other(string text)
        {
            int at = text.IndexOf(Field, StringComparison.Ordinal), line = text.IndexOf("\r\n ", at, StringComparison.Ordinal) + 3;
            return text[..line] + (text[line] == 'A' ? 'B' : 'A') + text[(line + 1)..];
        }
    }

    /// <summary>Two copies of one mail with other values. Each field is only good as a whole and with its own mail.</summary>
    [Theory]
    [InlineData("seal of one and values of the other", "")]
    [InlineData("damaged one first", "A1")]
    [InlineData("one of a changed mail first", "A1")]
    [InlineData("a property that is no such value", "")]
    public void FieldsPutTogether_GiveOnlyWhatWasSealed(string how, string billing)
    {
        string pst = Pst((file, note) => note.PC.SetStringProperty(Common(file, 0x8535), "A1"));
        var (root, _) = Export(pst);
        string text = File.ReadAllText(Mbox(root)), own = FieldOf(text);
        Edit(pst, (file, m) => m.PC.SetStringProperty(Common(file, 0x8535), "B2"));
        string other = FieldOf(File.ReadAllText(Mbox(Export(pst).Root)));
        Edit(pst, (_, m) => m.PC.SetStringProperty(PropertyID.PidTagBody, "Another text."));
        string changed = FieldOf(File.ReadAllText(Mbox(Export(pst).Root)));
        int values = own.IndexOf("\r\n", StringComparison.Ordinal);
        string made = how switch
        {
            "seal of one and values of the other" => own[..values] + other[values..],
            "damaged one first" => own[..values] + "\r\n =\r\n" + own,
            "one of a changed mail first" => changed + own,
            _ => Made(),
        };
        File.WriteAllText(Mbox(root), text.Replace(own, made));
        var (again, report) = Import(root);
        Assert.Equal(["outlook-values-not-used"], Codes(report));
        var read = new PSTFile(again, FileAccess.Read);
        try
        {
            MessageObject m = Mails(read.TopOfPersonalFolders).Single();
            PropertyID? id = read.NameToIDMap.GetIDFromName(new PropertyName((PropertyLongID)0x8535, PropertySetGuid.PSETID_Common));
            Assert.Equal(billing, id is { } known ? m.PC.GetStringProperty(known) ?? "" : "");
            Assert.Equal("Mail", m.Subject);
        }
        finally { read.CloseFile(); }

        static string FieldOf(string text) => System.Text.RegularExpressions.Regex.Match(text, $"(?<=\n){Field}:.*\n( .*\n)*").Value;
        string Made()
        {
            byte[] key = OriginalKey.Read(Directory.EnumerateFiles(root, OriginalKey.FileName, SearchOption.AllDirectories).Single())[0];
            string mail = text[(text.IndexOf(own, StringComparison.Ordinal) + own.Length)..];
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(mail[..^2].Replace("\n>From", "\nFrom")));
            return Field + ":" + OutlookValueField.Of([new MeetingValue(Guid.Empty, 0x0037, null, PropertyTypeName.PtypString, Encoding.Unicode.GetBytes("Other subject"))], key, OutlookValueField.Load(stream), "\r\n");
        }
    }

    /// <summary>Unused values come into a PST as text. Those that Outlook gets there count, and the old ones still do not.</summary>
    [Fact]
    public void NewValuesBesideUnusedOnes_Count()
    {
        var (root, _) = Export(Pst((file, note) => Set(file, note.PC, "companies")));
        File.WriteAllText(Mbox(root), File.ReadAllText(Mbox(root)).Replace("The text.", "Another text."));
        string pst = Import(root).Pst;
        Edit(pst, (file, mail) => Set(file, mail.PC, "billing"));
        var (back, report) = Export(pst);
        Assert.Equal(RunOutcome.Complete, report.Outcome);
        Assert.Equal(Values(pst), Values(Import(back).Pst));
    }

    /// <summary>A mail that came from Thunderbird returns byte for byte, also when Outlook has values for it.</summary>
    [Fact]
    public void MailFromThunderbird_KeepsItsBytes()
    {
        const string mail = "From: a@example.com\nTo: b@example.org\nSubject:  Odd   spaces\nMessage-ID: <t@example.com>\nDate: Thu, 1 Jan 2026 10:00:00 +0000\nX-Odd:none\n\nText\n>From me\n";
        string profile = Path.Combine(_dir, "tb"), box = Path.Combine(Directory.CreateDirectory(Path.Combine(profile, "Mail", "Local Folders")).FullName, "Inbox");
        File.WriteAllText(box, "From - Thu Jan 01 00:00:00 2026\nX-Mozilla-Status: 0001\nX-Mozilla-Status2: 00000000\n" + mail + "\n");
        string pst = Import(profile).Pst;
        Edit(pst, (file, m) => { Set(file, m.PC, "field"); Set(file, m.PC, "voting"); });
        string[] before = Values(pst);
        var (root, report) = Export(pst);
        Assert.Equal(RunOutcome.Complete, report.Outcome);
        string text = File.ReadAllText(report.MboxFiles.Single(f => new FileInfo(f).Length > 0));
        Assert.EndsWith("\n" + mail + "\n", text);
        var (again, import) = Import(root);
        Assert.Empty(Codes(import));
        Assert.Equal(before, Values(again));
        // A later edit in Outlook wins, also when it takes a value away.
        Edit(again, (file, m) => { m.PC.RemoveProperty(Common(file, 0x8520)); m.PC.SetStringProperty(Named(file, "Case number"), "78"); });
        var (third, _) = Export(again);
        string text3 = File.ReadAllText(Directory.EnumerateFiles(third, "Inbox", SearchOption.AllDirectories).Single());
        Assert.EndsWith("\n" + mail + "\n", text3);
        Assert.Equal(Values(again), Values(Import(third).Pst));
        Assert.NotEqual(before, Values(again));
    }

    /// <summary>
    /// A fault of the disk can put other bytes over the start of a mail. What is left of its first line is no field, and the
    /// library reads no mail that starts so. One such mail stopped the conversion of all others.
    /// </summary>
    [Theory]
    [InlineData("Qx7f/92b+k no field here")]
    [InlineData("Qx7f92bk")]
    [InlineData("Qx7f\nW3w/4+=\nb2pkwzilla-Status2: 00000000")]
    [InlineData(": 1")]
    public void MailWithADamagedStart_StopsNoOther_AndKeepsItsValues(string start)
    {
        const string hop = "Received: from a.example.com by b.example.org; Tue, 5 Jan 2027 10:00:05 +0100\n";
        string Entry(string id, string first) => $"From - Tue Jan 05 10:00:00 2027\nX-Mozilla-Status: 0001\nX-Mozilla-Status2: 00000000\n{first}{hop}From: a@example.com\nSubject: {id}\nMessage-ID: <{id}@example.com>\nDate: Tue, 5 Jan 2027 09:59:00 +0100\n\nText {id}\n\n";
        string profile = Path.Combine(_dir, "tb"), box = Path.Combine(Directory.CreateDirectory(Path.Combine(profile, "Mail", "Local Folders")).FullName, "Inbox");
        File.WriteAllText(box, Entry("one", "") + Entry("two", start + "\n") + Entry("three", ""));
        var (pst, report) = Import(profile);
        Assert.DoesNotContain("readback-mismatch", Codes(report));
        Assert.Equal(3, Values(pst).Length);
        Edit(pst, (file, m) => { Set(file, m.PC, "billing"); m.PC.SetDateTimeProperty((PropertyID)0x0E06, new DateTime(2027, 1, 6, 9, 0, 5, DateTimeKind.Utc)); });
        foreach (bool original in new[] { true, false })
        {
            if (!original) Edit(pst, (_, m) => m.PC.RemoveProperty(Mail2Pst.Core.Parsing.Mime.KeptSource.Property));
            string[] before = Values(pst);
            Assert.All(before, Assert.NotEmpty);
            var (root, back) = Export(pst);
            Assert.DoesNotContain(back.Issues, i => i.Code == "outlook-values-omitted");
            Assert.Equal(before, Values(Import(root).Pst));
        }
    }

    /// <summary>The empty lines behind a mail belong to the mail file, and without a text nothing separates them from the mail.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("MIME-Version: 1.0\nContent-Type: text/plain\n\n")]
    [InlineData("MIME-Version: 1.0\nContent-Type: text/html\n\n<p>Hello</p>")]
    public void MailWithoutText_KeepsItsValues(string rest)
    {
        string profile = Path.Combine(_dir, "tb"), box = Path.Combine(Directory.CreateDirectory(Path.Combine(profile, "Mail", "Local Folders")).FullName, "Inbox");
        File.WriteAllText(box, "From - Thu Jan 01 00:00:00 2026\nX-Mozilla-Status: 0001\nX-Mozilla-Status2: 00000000\nFrom: a@example.com\nSubject: Empty\nMessage-ID: <e@example.com>\n" + rest + "\n");
        string pst = Import(profile).Pst;
        Edit(pst, (file, m) => Set(file, m.PC, "billing"));
        foreach (bool original in new[] { true, false })
        {
            if (!original) Edit(pst, (_, m) => m.PC.RemoveProperty(Mail2Pst.Core.Parsing.Mime.KeptSource.Property));
            Assert.Equal(Values(pst), Values(Import(Export(pst).Root).Pst));
        }
    }

    /// <summary>Mail that Outlook 16 made: with pictures in the text, files, attached mails and names in other alphabets.</summary>
    [Fact]
    public void MailOfOutlook_KeepsItsValues()
    {
        string pst = Path.Combine(_dir, "native.pst"), fixtures = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(fixtures, "fixtures", "fidelity-native"))) fixtures = Path.GetDirectoryName(fixtures)!;
        File.Copy(Path.Combine(fixtures, "fixtures", "fidelity-native", "outlook-eml", "input.pst"), pst);
        int count = 0;
        Edit(pst, (file, m) => { Set(file, m.PC, "voting"); m.PC.SetStringProperty(Common(file, 0x8535), "A" + ++count); });
        Assert.True(count > 0);
        var (root, report) = Export(pst);
        Assert.DoesNotContain(report.Issues, i => i.Code == "outlook-values-omitted" || i.Code == MboxReadback.Changed);
        Assert.Equal(Values(pst).Where(v => v.Length > 0).Order(), Values(Import(root).Pst).Where(v => v.Length > 0).Order());
    }

    private string WithAttachedMail(Action<PSTFile, Note> edit) => Pst((file, note) =>
    {
        Set(file, note.PC, "billing");
        note.CreateSubnodeBTreeIfNotExist();
        AttachmentObject att = AttachmentObject.CreateNewAttachmentObject(file, note.SubnodeBTree);
        Note inner = Note.CreateAttachedNote(file, att);
        inner.Subject = "Inside";
        inner.PC.SetStringProperty(PropertyID.PidTagBody, "Inner text");
        inner.PC.SetStringProperty(PropertyID.PidTagInternetMessageId, "<i@example.com>");
        inner.PC.SetStringProperty(PropertyID.PidTagSentRepresentingEmailAddress, "mona@example.com");
        edit(file, inner);
        inner.SaveChanges();
        att.StoreMessage(inner);
        att.SaveChanges(note.SubnodeBTree);
        note.AddAttachment(att);
    });

    [Fact]
    public void AttachedMail_HasItsOwn()
    {
        string pst = WithAttachedMail((file, inner) => { Set(file, inner.PC, "voting"); Set(file, inner.PC, "field"); });
        string[] before = Values(pst);
        Assert.Equal(2, before.Length);
        Assert.All(before, Assert.NotEmpty);
        var (root, report) = Export(pst);
        Assert.Equal(RunOutcome.Complete, report.Outcome);
        Assert.DoesNotContain(report.Issues, i => i.Code.StartsWith("outlook-values", StringComparison.Ordinal));
        var (again, import) = Import(root);
        Assert.Empty(Codes(import));
        Assert.Equal(before, Values(again));

        // The mail around it is given back as it was, with the field of the first export in it.
        var (second, secondReport) = Export(again);
        Assert.Equal(RunOutcome.Complete, secondReport.Outcome);
        Assert.Equal(before, Values(Import(second).Pst));

        // Only the attached mail is changed in Outlook.
        Edit(again, (file, m) =>
        {
            AttachmentObject a = m.GetAttachmentObject(0);
            MessageObject inner = a.OpenMessage();
            inner.PC.SetStringProperty(Named(file, "Case number"), "79");
            inner.SaveChanges();
            a.StoreMessage(inner);
            a.SaveChanges(m.SubnodeBTree);
        });
        string[] changed = Values(again);
        Assert.NotEqual(before, changed);
        var (third, thirdReport) = Export(again);
        Assert.Equal(RunOutcome.Complete, thirdReport.Outcome);
        Assert.Equal(changed, Values(Import(third).Pst));
    }

    private static readonly DateTime Midday = new(2026, 3, 5, 11, 0, 0, DateTimeKind.Utc);

    /// <summary>As Outlook 16 stores a flag. Some of it is in no task: an attached mail is in no list.</summary>
    private static void Flag(PSTFile file, PropertyContext pc, string kind)
    {
        PropertyID Task(int id) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, PropertySetGuid.PSETID_Task));
        if (kind != "reminder only") pc.SetInt32Property(PropertyID.PidTagFlagStatus, kind == "finished" ? 1 : 2);
        if (kind is "dates" or "finished")
        {
            foreach (int id in new[] { 0x8104, 0x8105 }) pc.SetDateTimeProperty(Task(id), Midday.Date);
            foreach (int id in new[] { 0x8516, 0x8517 }) pc.SetDateTimeProperty(Common(file, id), Midday.Date.AddHours(-1));
            pc.SetInt32Property((PropertyID)0x0E2B, 1);
            pc.SetInt32Property(PropertyID.PidTagFollowupIcon, 6);
            pc.SetStringProperty(Common(file, 0x8530), "Call Åse");
            pc.SetStringProperty(Common(file, 0x85A4), "Another title");
            pc.SetDateTimeProperty(Common(file, 0x85A0), Midday.AddSeconds(7));
            pc.SetStringProperty(Common(file, 0x85A1), "5555555");
            pc.SetInt32Property(Task(0x8101), kind == "finished" ? 2 : 0);
            pc.SetExternalProperty(Task(0x8102), PropertyTypeName.PtypFloating64, BitConverter.GetBytes(kind == "finished" ? 1.0 : 0.25));
            pc.SetBooleanProperty(Task(0x811C), kind == "finished");
        }
        if (kind == "finished") { pc.SetDateTimeProperty(Task(0x810F), Midday.Date); pc.SetDateTimeProperty((PropertyID)0x1091, Midday); }
        if (kind is "dates" or "reminder only")
        {
            pc.SetBooleanProperty(Common(file, 0x8503), true);
            pc.SetDateTimeProperty(Common(file, 0x8502), Midday);
            pc.SetDateTimeProperty(Common(file, 0x8560), Midday.AddMinutes(5));
        }
        if (kind == "colour") pc.SetInt32Property(PropertyID.PidTagFollowupIcon, 3);
    }

    /// <summary>The flag of the attached mail, read without the code that carries it.</summary>
    private static string[] FlagInside(string pst)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            PropertyContext pc = Mails(file.TopOfPersonalFolders).First().GetAttachmentObject(0).OpenMessage().PC;
            PropertyID? Of(int id, Guid set) => file.NameToIDMap.GetIDFromName(new PropertyName((PropertyLongID)id, set));
            string One(int id, PropertyID? at) => at is { } known && pc.GetRecordByPropertyID(known) is { } r
                ? $"{id:X4} {r.wPropType} {(r.IsExternal ? Convert.ToHexString(pc.GetExternalRecordData(r) ?? []) : r.dwValueHnid.ToString("X"))}" : $"{id:X4}=";
            return [.. new[] { 0x1090, 0x1091, 0x1095, 0x0E2B }.Select(id => One(id, (PropertyID)id)),
                .. new[] { 0x8502, 0x8503, 0x8516, 0x8517, 0x8530, 0x8560, 0x85A0, 0x85A1, 0x85A4 }.Select(id => One(id, Of(id, PropertySetGuid.PSETID_Common))),
                .. new[] { 0x8101, 0x8102, 0x8104, 0x8105, 0x810F, 0x811C }.Select(id => One(id, Of(id, PropertySetGuid.PSETID_Task)))];
        }
        finally { file.CloseFile(); }
    }

    /// <summary>The list of tasks has no place for it, and Thunderbird does not show it. It is in the file and comes back whole.</summary>
    [Theory]
    [InlineData("dates")]
    [InlineData("finished")]
    [InlineData("reminder only")]
    [InlineData("colour")]
    public void TheFlagOfAnAttachedMail_ComesBackAsItWas(string kind)
    {
        string pst = WithAttachedMail((file, inner) => Flag(file, inner.PC, kind));
        string[] before = FlagInside(pst);
        var (root, report) = Export(pst);
        Assert.Equal(["attached-state-not-shown"], report.Issues.Select(i => i.Code).Distinct());
        var (again, import) = Import(root);
        Assert.Empty(Codes(import));
        Assert.Equal(before, FlagInside(again));
        var (second, _) = Export(again);
        Assert.Equal(before, FlagInside(Import(second).Pst));

        // The flag is cleared in Outlook. The original of the first export must not bring it back.
        Edit(again, (file, m) =>
        {
            AttachmentObject a = m.GetAttachmentObject(0);
            MessageObject inner = a.OpenMessage();
            inner.PC.SetInt32Property(PropertyID.PidTagFlagStatus, 0);
            inner.PC.SetBooleanProperty(Common(file, 0x8503), false);
            inner.SaveChanges();
            a.StoreMessage(inner);
            a.SaveChanges(m.SubnodeBTree);
        });
        var (third, _) = Export(again);
        string[] cleared = FlagInside(Import(third).Pst);
        Assert.Contains("1090=", cleared);
        Assert.Contains("8503=", cleared);
    }

    /// <summary>A star that was set or taken away in the file says something newer than the flag.</summary>
    [Fact]
    public void AStarChangedInTheAttachedMail_Wins()
    {
        var (root, _) = Export(WithAttachedMail((file, inner) => Flag(file, inner.PC, "dates")));
        string text = File.ReadAllText(Mbox(root));
        int at = text.LastIndexOf("X-Mozilla-Status: 0005", StringComparison.Ordinal);
        Assert.True(at > 0);
        File.WriteAllText(Mbox(root), text[..at] + "X-Mozilla-Status: 0001" + text[(at + 22)..]);
        var (again, report) = Import(root);
        Assert.Equal(["outlook-values-not-used"], Codes(report));
        Assert.All(FlagInside(again), v => Assert.EndsWith("=", v));
    }

    /// <summary>A copy of the attached mail in a folder is a mail of its own. Thunderbird gives it no star, and the task of the other one is not its own.</summary>
    [Theory]
    [InlineData("dates")]
    [InlineData("none")]     // only the star
    public void ACopyOfTheAttachedMailInAFolder_HasNoFlag(string kind)
    {
        var (root, _) = Export(WithAttachedMail((file, inner) => { Flag(file, inner.PC, kind); Set(file, inner.PC, "answer"); }));
        string text = File.ReadAllText(Mbox(root));
        int start = text.IndexOf("X-Mozilla-Status: 0005", StringComparison.Ordinal), end = text.IndexOf("\r\n--", start, StringComparison.Ordinal);
        Assert.True(start > 0 && end > start);
        File.AppendAllText(Mbox(root), "From - Thu Jan 01 00:00:00 2026\r\n" + text[start..end].Replace("Status: 0005", "Status: 0001") + "\r\n\r\n");
        var (again, report) = Import(root);
        Assert.Equal(kind == "none" ? [] : ["outlook-values-not-used"], Codes(report));
        var file = new PSTFile(again, FileAccess.Read);
        try
        {
            MessageObject copy = Mails(file.TopOfPersonalFolders).Last();
            Assert.Null(copy.PC.GetInt32Property(PropertyID.PidTagFlagStatus));
            Assert.Equal("Approve", copy.PC.GetStringProperty(Common(file, 0x8524)));      // its other values are right there
        }
        finally { file.CloseFile(); }
    }

    /// <summary>Somebody forwards the exported mail as an attachment. It is the same mail, so its values are right there, and the new mail has none.</summary>
    [Fact]
    public void MailForwardedAsAttachment_KeepsItsValues_AndGivesNoneToTheNewMail()
    {
        var (root, _) = Export(Pst((file, note) => Set(file, note.PC, "companies")));
        string text = File.ReadAllText(Mbox(root)), inner = text[(text.IndexOf("\r\n", StringComparison.Ordinal) + 2)..].TrimEnd().Replace("\r\n>From ", "\r\nFrom ");
        File.AppendAllText(Mbox(root), "From - Thu Jan 01 00:00:00 2026\r\nX-Mozilla-Status: 0001\r\nX-Mozilla-Status2: 00000000\r\nFrom: b@example.org\r\nTo: c@example.org\r\nSubject: Fwd: Mail\r\nMessage-ID: <f@example.org>\r\nDate: Thu, 1 Jan 2026 10:00:00 +0000\r\n" +
            "MIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=b1\r\n\r\n--b1\r\nContent-Type: text/plain\r\n\r\nSee below\r\n--b1\r\nContent-Type: message/rfc822\r\nContent-Disposition: attachment; filename=Mail.eml\r\n\r\n" +
            inner.Replace("\r\nFrom here", "\r\n>From here") + "\r\n\r\n--b1--\r\n\r\n");
        var (again, report) = Import(root);
        Assert.Empty(Codes(report));
        string[] values = Values(again);
        Assert.Equal(3, values.Length);
        Assert.NotEmpty(values[0]);
        Assert.Equal(new[] { values[0], "", values[0] }, values);
    }

    [Fact]
    public void TheRequestOfADraft_IsInItsSettingsOnly()
    {
        var (root, report) = Export(Pst((file, note) => { note.PC.SetInt32Property(PropertyID.PidTagMessageFlags, 9); Set(file, note.PC, "delivery report"); }));
        Assert.Equal(RunOutcome.Complete, report.Outcome);
        string text = File.ReadAllText(Mbox(root));
        Assert.DoesNotContain(Field, text);
        Assert.Contains("DSN=1", text);
    }

    /// <summary>These cannot be written, so the export is not complete.</summary>
    [Theory]
    [InlineData("large")]
    [InlineData("name of ours")]
    [InlineData("form")]
    [InlineData("link")]
    [InlineData("definition")]
    public void ValueThatCannotBeWritten_IsReported(string kind)
    {
        var (_, report) = Export(Pst((file, note) =>
        {
            string name = kind == "name of ours" ? "ContinuMailPriority" : "Mine";
            if (kind == "link") { note.PC.SetBytesProperty(Common(file, 0x8585), [1, 2, 3]); return; }
            if (kind == "form") note.PC.SetExternalProperty(Named(file, name), (PropertyTypeName)0x1003, new byte[8]);
            else if (kind == "name of ours") note.PC.SetInt32Property(Named(file, name), 3);
            else note.PC.SetStringProperty(Named(file, name), new string('x', kind == "large" ? 200_000 : 5));
            byte[] definition = UserFieldWriter.Definition([name]);
            note.PC.SetBytesProperty(Common(file, 0x8540), kind == "definition" ? definition[..15] : definition);
        }));
        var issue = Assert.Single(report.Issues, i => i.Code == "outlook-values-omitted");
        Assert.DoesNotContain("Mine", issue.Message);
        Assert.Equal(RunOutcome.Incomplete, report.Outcome);
        Assert.DoesNotContain(report.Issues, i => i.Code == MboxReadback.Changed);
    }
}
