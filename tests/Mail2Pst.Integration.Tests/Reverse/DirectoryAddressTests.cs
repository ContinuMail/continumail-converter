// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>Exchange names people by their place in its directory. The internet address may be elsewhere in the PST, or nowhere.</summary>
public sealed class DirectoryAddressTests : IDisposable
{
    private const string Mona = "/o=Example/ou=Group/cn=Recipients/cn=mona", Bo = "/o=Example/ou=Group/cn=Recipients/cn=bo";
    private const PropertyID Smtp = (PropertyID)0x39FE, Headers = PropertyID.PidTagTransportMessageHeaders;
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
    public void Dispose() => _dir.Delete(true);

    private sealed record Row(string Name, string? Address, string? Type = "EX", string? Smtp = null, RecipientType Kind = RecipientType.To, byte[]? EntryId = null);

    // [MS-OXCDATA] 2.2.5.2: flags, provider, version, type, and the directory name.
    private static byte[] EntryId(string directoryName) =>
        [.. Convert.FromHexString("00000000DCA740C8C042101AB4B908002B2FE1820100000000000000"), .. Encoding.ASCII.GetBytes(directoryName), 0];

    private (ExportReport Report, string Text, List<MailMessage> Mails) Export(params (string Subject, Row[] People, Action<Note>? Change)[] mails)
    {
        string pst = Path.Combine(_dir.FullName, "t.pst"), output = Path.Combine(_dir.FullName, "out");
        PSTFile.CreateEmptyStore(pst);
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        file.BeginSavingChanges();
        PSTFolder folder = file.TopOfPersonalFolders.CreateChildFolder("Inbox", FolderItemTypeName.Note);
        foreach (var (subject, people, change) in mails)
        {
            Note note = Note.CreateNewNote(file, folder.NodeID);
            note.Subject = subject;
            note.PC.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.Note");
            note.SentRepresentingName = note.SenderName = "Me";
            note.SentRepresentingAddressType = note.SenderAddressType = "SMTP";
            note.SentRepresentingEmailAddress = note.SenderEmailAddress = "me@example.com";
            if (people.Length > 0) note.AddRecipients(people.Select(p => new MessageRecipient(p.Name, p.Address ?? "", false, p.Kind)).ToList());
            for (int i = 0; i < people.Length; i++)
            {
                var table = note.RecipientsTable!;
                if (people[i].Type is { } type) table.SetStringProperty(i, PropertyID.PidTagAddressType, type);
                else table.RemoveProperty(i, PropertyID.PidTagAddressType, PropertyTypeName.PtypString);
                if (people[i].Address is null) table.RemoveProperty(i, PropertyID.PidTagEmailAddress, PropertyTypeName.PtypString);
                table.AddPropertyColumnIfNotExist(Smtp, PropertyTypeName.PtypString);
                if (people[i].Smtp is { } smtp) table.SetStringProperty(i, Smtp, smtp);
                table.SetBytesProperty(i, PropertyID.PidTagEntryId, people[i].EntryId ?? EntryId(people[i].Address ?? "/o=Example/cn=nobody"));
            }
            change?.Invoke(note);
            note.SaveChanges();
            folder.AddMessage(note);
        }
        folder.SaveChanges();
        file.EndSavingChanges();
        file.CloseFile();

        ExportReport report = new PstExportRunner().Run(pst, output, false);
        string mbox = Assert.Single(report.MboxFiles);
        return (report, File.ReadAllText(mbox), new MboxParser().Parse(mbox).Select(r => r.Message!).ToList());
    }

    private static (string Subject, Row[] People, Action<Note>? Change) Mail(string subject, params Row[] people) => (subject, people, null);
    private static Action<Note> Stored(string headers) => note => note.PC.SetStringProperty(Headers, headers);
    private static string[] Codes(ExportReport report) => report.Issues.Select(i => i.Code).Distinct().ToArray();
    private static (string?, string)[] People(IEnumerable<MailAddress> list) => list.Select(a => (a.Name, a.Email)).ToArray();

    /// <summary>Outlook keeps an address that was typed and never looked up as a name only.</summary>
    [Fact]
    public void AddressThatIsOnlyAName_IsUsedAndReported()
    {
        var (report, text, _) = Export(Mail("Typed", new Row("typed@example.com", null, Type: null)));
        Assert.Equal(("recipient-address-inferred", IssueOrigin.Notice), (report.Issues.Single().Code, report.Issues.Single().Origin));
        Assert.Equal(RunOutcome.Complete, report.Outcome);
        Assert.Contains("To: typed@example.com\r\n", text);
    }

    [Fact]
    public void DirectoryName_IsFoundElsewhereInThePst()
    {
        var (report, _, mails) = Export(
            ("Unknown here", [new("Mona", Mona.ToUpperInvariant()), new("Mona too", null, EntryId: EntryId(Mona))], note =>
            {
                note.SentRepresentingName = note.SenderName = "Mona";
                note.SentRepresentingAddressType = note.SenderAddressType = "EX";
                note.SentRepresentingEmailAddress = note.SenderEmailAddress = Mona;
            }),
            ("Only the entry", [new("Me", "me@example.com", "SMTP")], note =>
            {
                note.SentRepresentingName = note.SenderName = "Mona";
                foreach (int id in new[] { 0x0064, 0x0065, 0x0C1E, 0x0C1F }) note.PC.RemoveProperty((PropertyID)id);
                note.PC.SetBytesProperty((PropertyID)0x0041, EntryId(Mona));
                note.PC.SetBytesProperty((PropertyID)0x0C19, EntryId(Mona));
            }),
            Mail("Known", new Row("Mona", Mona, Smtp: "mona@example.com")));
        Assert.Empty(Codes(report));
        Assert.Equal("mona@example.com", mails[0].From!.Email);
        Assert.Null(mails[0].Sender);
        Assert.Equal([("Mona", "mona@example.com"), ("Mona too", "mona@example.com")], People(mails[0].To));
        Assert.Equal(("Mona", "mona@example.com"), (mails[1].From!.Name, mails[1].From!.Email));
    }

    // The mailbox also names whom it received the mail for.
    [Theory]
    [InlineData(0x0076, 0x5D07)]
    [InlineData(0x0078, 0x5D08)]
    [InlineData(0x0065, 0x5D02)]
    [InlineData(0x0C1F, 0x5D01)]
    public void AddressBesideTheDirectoryName_IsLearned(int name, int smtp)
    {
        var (report, _, mails) = Export(Mail("Unknown here", new Row("Mona", Mona)), ("Known", [], note =>
        {
            note.PC.SetStringProperty((PropertyID)name, Mona);
            note.PC.SetStringProperty((PropertyID)smtp, "mona@example.com");
        }));
        Assert.Equal("mona@example.com", Assert.Single(mails[0].To).Email);
        Assert.Empty(Codes(report));
    }

    /// <summary>Outlook knows To, Cc and Bcc. Another program can store another number, or none. Nobody knows what it means, so the person is in a field of its own.</summary>
    [Fact]
    public void PersonOfAnUnknownKind_IsInAFieldOfItsOwn()
    {
        const PropertyID kind = PropertyID.PidTagRecipientType;
        var (report, text, mails) = Export(("Odd", [new("Me", "me@example.com", "SMTP"), new("Zoë, Ann", "zoe@example.org", "SMTP"), new("Mona", Mona), new("Nobody", "/o=Example/cn=other"), new("Caller", "caller@example.com", "SMTP"), new("Bø", "old@example.org", "SMTP")], note =>
        {
            TableContext table = note.RecipientsTable!;
            table.SetInt32Property(1, kind, 99);
            table.SetInt32Property(2, kind, unchecked((int)0x80000005));
            table.RemoveProperty(3, kind, PropertyTypeName.PtypInteger32);
            table.SetInt32Property(5, kind, 7);       // this one is in the stored field too
            table.SetInt32Property(4, kind, 0);       // the author, who is in From
            note.PC.SetStringProperty(Headers, "X-Outlook-Other-Recipient: Old <old@example.com> (type 7)\r\nX-Outlook-Other-Recipient: =?utf-8?B?QsO4?= <old@example.org> (type 7)\r\nX-Other: 1\r\n");
        }), Mail("Known", new Row("Mona", Mona, Smtp: "mona@example.com")));
        Assert.Equal(["me@example.com"], mails[0].To.Select(a => a.Email));
        Assert.Empty(mails[0].Cc.Concat(mails[0].Bcc));
        Assert.Equal(["X-Outlook-Other-Recipient: Old <old@example.com> (type 7)", "X-Outlook-Other-Recipient: =?utf-8?B?QsO4?= <old@example.org> (type 7)", "X-Outlook-Other-Recipient: =?utf-8?b?Wm/Dqyw=?= Ann <zoe@example.org> (type 99)", "X-Outlook-Other-Recipient: Mona <mona@example.com> (type 5)", "X-Outlook-Other-Recipient: Nobody <> (no type)"],
            text.ReplaceLineEndings("\n").Replace("\n ", " ").Split('\n').Where(l => l.StartsWith("X-Outlook-Other", StringComparison.Ordinal)));
        Assert.Contains("X-Other: 1", text);
        Assert.Equal(["address-not-in-source", "recipient-type-unsupported"], Codes(report).Order(StringComparer.Ordinal));
        Assert.Equal(4, report.Issues.Where(i => i.Code == "recipient-type-unsupported").Sum(i => i.Count));
    }

    /// <summary>A stored field that no export wrote. The mail is exported and compared as any other.</summary>
    [Theory]
    [InlineData("\u0667")]
    [InlineData("99999999999")]
    public void PersonOfAKindThatIsNoNumber(string kind)
    {
        var (report, text, _) = Export(("Odd", [new("Me", "me@example.com", "SMTP")], note =>
            note.PC.SetStringProperty(Headers, $"X-Outlook-Other-Recipient: Old <old@example.com> (type {kind})\r\nX-Other: 1\r\n")));
        Assert.Contains("X-Other: 1", text);
        Assert.Contains("X-Outlook-Other-Recipient:", text);
        Assert.Empty(Codes(report));
    }

    [Fact]
    public void PersonOfAnUnknownKind_InADeliveryReport()
    {
        var (report, text, _) = Export(("Undeliverable", [new("Me", "me@example.com", "SMTP"), new("Ann", "ann@example.org", "SMTP")], note =>
        {
            note.PC.SetStringProperty(PropertyID.PidTagMessageClass, "REPORT.IPM.Note.NDR");
            note.RecipientsTable!.SetInt32Property(1, PropertyID.PidTagRecipientType, 99);
        }));
        Assert.Contains("\nX-Outlook-Other-Recipient: Ann <ann@example.org> (type 99)\n", text.ReplaceLineEndings("\n"));
        Assert.DoesNotContain("address-changed", Codes(report));
        Assert.Contains("recipient-type-unsupported", Codes(report));
    }

    [Fact]
    public void DirectoryNameWithTwoAddresses_IsNotUsed()
    {
        var (report, _, mails) = Export(Mail("Unknown here", new Row("Mona", Mona)),
            Mail("Known", new Row("Mona", Mona, Smtp: "mona@example.com"), new Row("Mona", Mona, Smtp: "mona@example.org")));
        Assert.Equal(("Mona", ""), Assert.Single(People(mails[0].To)));
        Assert.Equal(["address-conflict"], Codes(report));
        Assert.Equal(RunOutcome.Incomplete, report.Outcome);
        Assert.Equal(["mona@example.com", "mona@example.org"], mails[1].To.Select(a => a.Email));      // their own
    }

    [Fact]
    public void TwoPeopleWithOneName_AreNotMixed()
    {
        var (report, _, mails) = Export(Mail("Unknown here", new Row("Mona", Bo)), Mail("Known", new Row("Mona", Mona, Smtp: "mona@example.com")));
        Assert.Equal(("Mona", ""), Assert.Single(People(mails[0].To)));
        Assert.Equal(["address-not-in-source"], Codes(report));
    }

    [Fact]
    public void SenderWithOnlyADirectoryName_IsShownByIt()
    {
        var (report, text, _) = Export(("One", [], note =>
        {
            foreach (int id in new[] { 0x0042, 0x0064, 0x0065, 0x0C1A }) note.PC.RemoveProperty((PropertyID)id);
            note.SenderAddressType = "EX";
            note.SenderEmailAddress = Bo;
        }));
        Assert.Equal($"From: {Bo} <>", System.Text.RegularExpressions.Regex.Match(text.Replace("\r", ""), "(?m)^From: .*(\n .*)*").Value.Replace("\n ", " "));
        Assert.DoesNotContain("\nSender:", text);
        Assert.Equal(["address-not-in-source"], Codes(report));
    }

    // One name can belong to two people. The directory says that they are two.
    [Theory]
    [InlineData("EX", Mona, "John Smith <>")]
    [InlineData("SMTP", "john@example.com", "John Smith <john@example.com>")]
    public void SenderWithTheNameOfTheAuthor_IsKept(string type, string address, string author)
    {
        var (report, text, _) = Export(("Two", [], note =>
        {
            note.SentRepresentingName = note.SenderName = "John Smith";
            note.SentRepresentingAddressType = type;
            note.SentRepresentingEmailAddress = address;
            note.SenderAddressType = "EX";
            note.SenderEmailAddress = Bo;
        }));
        Assert.Contains("\nFrom: " + author, text.Replace("\r", ""));
        Assert.Contains("\nSender: John Smith <>\n", text.Replace("\r", ""));
        Assert.Equal(["address-not-in-source"], Codes(report));
    }

    [Fact]
    public void EmptyAddressBesideTheAuthor_DoesNotStopTheSearch()
    {
        var (report, _, mails) = Export(Mail("Known", new Row("Mona", Mona, Smtp: "mona@example.com")), ("Empty", [], note =>
        {
            note.SentRepresentingName = note.SenderName = "Mona";
            note.SentRepresentingAddressType = note.SenderAddressType = "EX";
            note.SentRepresentingEmailAddress = note.SenderEmailAddress = Mona;
            note.PC.SetStringProperty((PropertyID)0x5D02, "");
        }));
        Assert.Empty(Codes(report));
        Assert.Equal("mona@example.com", mails[1].From!.Email);
    }

    [Fact]
    public void PersonWithoutAddress_KeepsTheName()
    {
        var (report, text, _) = Export(("Names", [new("Søren, B", Bo), new("Known", "known@example.com", "SMTP"), new("Cara", Bo, Kind: RecipientType.Cc), new("Dan", Bo, Kind: RecipientType.Bcc)], note =>
        {
            note.SentRepresentingName = "Mona";
            note.SenderName = "Secretary";
            note.SentRepresentingAddressType = note.SenderAddressType = "EX";
            note.SentRepresentingEmailAddress = Mona;
            note.SenderEmailAddress = Bo;
            byte[] entry = EntryId(Mona);
            note.PC.SetBytesProperty((PropertyID)0x004F, [.. BitConverter.GetBytes(1), .. BitConverter.GetBytes(entry.Length + 4), .. BitConverter.GetBytes(entry.Length), .. entry]);
            note.PC.SetStringProperty((PropertyID)0x0050, "Desk; first floor");
        }));
        foreach (string field in new[] { "From: Mona <>", "Sender: Secretary <>", "Cc: Cara <>", "Bcc: Dan <>", "Reply-To: \"Desk; first floor\" <>" }) Assert.Contains("\n" + field + "\n", text.Replace("\r", ""));
        Assert.Contains("<known@example.com>", text);
        Assert.DoesNotContain("/o=", text);
        Assert.Equal(["address-not-in-source"], Codes(report));
        Assert.Equal(IssueOrigin.Source, report.Issues[0].Origin);
        Assert.All(report.Warnings, w => Assert.DoesNotContain("Mona", w));
    }

    // Nobody can send the receipt, so this is a loss and not only a missing address.
    [Fact]
    public void ReceiptForSomebodyWithoutAddress_IsReported()
    {
        var (report, text, _) = Export(("Receipt", [new("Known", "known@example.com", "SMTP")], note =>
        {
            foreach (int id in new[] { 0x0064, 0x0065, 0x0C1E, 0x0C1F }) note.PC.RemoveProperty((PropertyID)id);
            note.PC.SetBooleanProperty(PropertyID.PidTagReadReceiptRequested, true);
        }));
        Assert.DoesNotContain("Disposition-Notification-To", text);
        Assert.Equal(["address-not-in-source", "content-changed"], Codes(report));
    }

    [Fact]
    public void PersonWithNeitherNameNorAddress_MakesTheExportIncomplete()
    {
        var (report, _, mails) = Export(Mail("Nothing", new Row("", Bo)));
        Assert.Empty(mails[0].To);
        Assert.Equal(["address-reconstruction-failed"], Codes(report));
        Assert.Equal(RunOutcome.Incomplete, report.Outcome);
    }

    [Fact]
    public void ReplyEntryOfTheDirectory_IsFound()
    {
        byte[] entry = EntryId(Mona);
        var (report, _, mails) = Export(("Reply", [new("Mona", Mona, Smtp: "mona@example.com")], note =>
        {
            note.PC.SetBytesProperty((PropertyID)0x004F, [.. BitConverter.GetBytes(1), .. BitConverter.GetBytes(entry.Length + 4), .. BitConverter.GetBytes(entry.Length), .. entry]);
            note.PC.SetStringProperty((PropertyID)0x0050, "Mona");
        }));
        Assert.Equal(("Mona", "mona@example.com"), Assert.Single(People(mails[0].ReplyTo)));
        Assert.Empty(Codes(report));
    }

    // Mail files from elsewhere can have such people as well.
    [Fact]
    public void NamesComeBackOnImport()
    {
        string mbox = Path.Combine(_dir.FullName, "Names"), output = Path.Combine(_dir.FullName, "out");
        const string fields = "From: Mona <>\nSender: Secretary <>\nReply-To: Desk <>\nTo: =?utf-8?b?U8O4cmVu?= <>, Known <known@example.com>, \"a <> b\" <q@example.com>\nCc: Cara < >,\n Eve <eve@example.com>\nBcc: Dan <>\n";
        File.WriteAllText(mbox, "From - Wed Dec 23 00:00:00 2026\nX-Mozilla-Status: 0001\n" + fields + "Subject: Names\nDate: Wed, 23 Dec 2026 00:00:00 +0000\n\nx\n");
        var parsed = Assert.Single(new MboxParser().Parse(mbox));
        Assert.Empty(parsed.Warnings);
        Check(parsed.Message!);

        string pst = Assert.Single(new Mail2Pst.Core.Writing.PstWriter().WritePlan(new Mail2Pst.Core.Mapping.PstOutputPlan { Name = "A" },
            [new() { TargetFolderPath = ["Inbox"], Message = parsed.Message! }], _dir.FullName, new ConversionReport()));
        ExportReport report = new PstExportRunner().Run(pst, output, false);
        Assert.Equal(["address-not-in-source"], Codes(report));
        Check(Assert.Single(new MboxParser().Parse(Assert.Single(report.MboxFiles))).Message!);

        static void Check(MailMessage mail)
        {
            Assert.Equal(("Mona", ""), (mail.From!.Name, mail.From.Email));
            Assert.Equal(("Secretary", ""), (mail.Sender!.Name, mail.Sender.Email));
            Assert.Equal([("Desk", "")], People(mail.ReplyTo));
            Assert.Equal([("Søren", ""), ("Known", "known@example.com"), ("a <> b", "q@example.com")], People(mail.To));
            Assert.Equal([("Cara", ""), ("Eve", "eve@example.com")], People(mail.Cc));
            Assert.Equal([("Dan", "")], People(mail.Bcc));
        }
    }

    // Mail servers write an empty group in many ways. It is not a person with that name.
    [Theory]
    [InlineData("undisclosed-recipients: <>")]
    [InlineData("\"Undisclosed recipients:\" <>")]
    [InlineData("undisclosed-recipients:;")]
    [InlineData("<>")]
    public void EmptyGroup_IsNobody(string field)
    {
        string mbox = Path.Combine(_dir.FullName, "Group");
        File.WriteAllText(mbox, $"From - Wed Dec 23 00:00:00 2026\nFrom: a@example.com\nTo: {field}\nSubject: x\n\nx\n");
        var parsed = Assert.Single(new MboxParser().Parse(mbox));
        Assert.Empty(parsed.Message!.To);
        Assert.Empty(parsed.Warnings);
    }

    // Outlook keeps "undisclosed-recipients:;" as a person whose name ends with the colon.
    [Fact]
    public void EmptyGroupInThePst_StaysOne()
    {
        var (report, text, _) = Export(Mail("Group", new Row("Undisclosed recipients:", null, null)));
        Assert.Matches("(?m)^To: \"?Undisclosed recipients\"?: ?;", text);
        Assert.Empty(Codes(report));
    }

    // ---- Other places where the PST has the address of the same person ------------------------------------------

    private static readonly Action<Note> WrongType = note =>
    {
        note.PC.RemoveProperty((PropertyID)0x0065);
        note.PC.SetInt32Property((PropertyID)0x0065, 7);
    };

    private static byte[] Key(string value) => [.. Encoding.ASCII.GetBytes(value), 0];
    private const PropertyID SearchKey = (PropertyID)0x300B;

    private static void SetKey(Note note, int row, byte[] key)
    {
        note.RecipientsTable!.AddPropertyColumnIfNotExist(SearchKey, PropertyTypeName.PtypBinary);
        note.RecipientsTable!.SetBytesProperty(row, SearchKey, key);
    }

    /// <summary>A name without its end can be the beginning of a longer one, and so another person.</summary>
    [Fact]
    public void DirectoryEntryWithoutItsEnd_NamesNobody()
    {
        byte[] cut = EntryId(Mona + "lisa")[..^5];
        var (report, _, mails) = Export(("Cut", [new("Mona Lisa", null, null, EntryId: cut)], null), Mail("Known", new Row("Mona", Mona, Smtp: "mona@example.com")));
        Assert.Equal([("Mona Lisa", "")], People(mails[0].To));
        Assert.Contains("address-reconstruction-failed", Codes(report));
    }

    [Fact]
    public void OneOffEntryWithoutItsEnd_GivesNoAddress()
    {
        var (report, _, mails) = Export(("Cut", [new("Bo", null, null, EntryId: Typed("Bo\0SMTP\0bo@example.com"))], null));
        Assert.Equal([("Bo", "")], People(mails[0].To));
        Assert.NotEmpty(Codes(report));
    }

    private static byte[] Typed(string fields, string kind = "812B1FA4BEA310199D6E00DD010F5402") => [0, 0, 0, 0, .. Convert.FromHexString(kind), 0, 0, 0, 0x80, .. Encoding.Unicode.GetBytes(fields)];

    [Fact]
    public void EntryOfAnotherKind_GivesNoAddress()
    {
        var (_, _, mails) = Export(("Kinds", [new("Bo", null, null, EntryId: Typed("Bo\0FAX\0bo@example.com\0")), new("Eve", null, null, EntryId: Typed("Eve\0SMTP\0eve@example.com\0", "00112233445566778899AABBCCDDEEFF")),
            new("Ann", "+45 1234", "FAX", EntryId: Typed("Ann\0SMTP\0ann@example.com\0"))], null));
        Assert.Equal([("Bo", ""), ("Eve", ""), ("Ann", "")], People(mails[0].To));
    }

    [Fact]
    public void SameAddressInCapitals_IsNoConflict()
    {
        var (report, _, mails) = Export(Mail("Unknown here", new Row("Mona", Mona)), Mail("One", new Row("Mona", Mona, Smtp: "mona@example.com")), Mail("Two", new Row("Mona", Mona, Smtp: "MONA@example.com")));
        Assert.Equal([("Mona", "mona@example.com")], People(mails[0].To));
        Assert.Empty(Codes(report));
    }

    [Fact]
    public void KeyOfAnAuthor_HasTheAddressForOthers()
    {
        var (report, _, mails) = Export(Mail("Unknown here", new Row("Mona", Mona)), ("From", [new("Me", "me@example.com", "SMTP")], note =>
        {
            note.SentRepresentingName = note.SenderName = "Mona";
            note.SentRepresentingAddressType = note.SenderAddressType = "EX";
            note.SentRepresentingEmailAddress = note.SenderEmailAddress = Mona;
            note.PC.SetBytesProperty((PropertyID)0x003B, Key("SMTP:mona@example.com"));
        }));
        Assert.Equal([("Mona", "mona@example.com")], People(mails[0].To));
        Assert.Empty(Codes(report));
    }

    [Fact]
    public void KeyThatContradictsAKnownAddress_IsAConflict()
    {
        var (report, _, mails) = Export(Mail("Unknown here", new Row("Mona", Mona)), Mail("One", new Row("Mona", Mona, Smtp: "mona@example.com")),
            ("Two", [new("Mona", Mona)], note => SetKey(note, 0, Key("SMTP:other@example.org"))));
        Assert.Equal([("Mona", "")], People(mails[0].To));
        Assert.Equal([("Mona", "mona@example.com")], People(mails[1].To));      // it stands beside the name in this mail
        Assert.Equal([("Mona", "")], People(mails[2].To));
        Assert.Contains("address-conflict", Codes(report));
    }

    // The key names the person exactly. In real mailboxes it was always the shown address.
    [Fact]
    public void SearchKey_HasTheAddress()
    {
        var (report, _, mails) = Export(("Keys", [new("Mona", Mona), new("Bo", null, null, EntryId: [1, 2])], note =>
        {
            note.SentRepresentingName = note.SenderName = "Cara";
            foreach (int id in new[] { 0x0064, 0x0065, 0x0C1E, 0x0C1F }) note.PC.RemoveProperty((PropertyID)id);
            note.PC.SetBytesProperty((PropertyID)0x003B, Key("SMTP:CARA@EXAMPLE.COM"));
            note.PC.SetBytesProperty((PropertyID)0x0C1D, Key("SMTP:CARA@EXAMPLE.COM"));
            SetKey(note, 0, Key("SMTP:MONA@EXAMPLE.COM"));
            SetKey(note, 1, Key("smtp:bo@example.com"));
        }));
        Assert.Equal(("Cara", "CARA@EXAMPLE.COM"), (mails[0].From!.Name, mails[0].From!.Email));
        Assert.Equal([("Mona", "MONA@EXAMPLE.COM"), ("Bo", "bo@example.com")], People(mails[0].To));
        Assert.Empty(Codes(report));
    }

    [Fact]
    public void SearchKeyWithADirectoryName_LeadsToTheAddress()
    {
        var (report, _, mails) = Export(("Key", [new("Mona", null, null, EntryId: [1, 2])], note => SetKey(note, 0, Key("EX:" + Mona.ToUpperInvariant()))),
            Mail("Known", new Row("Mona", Mona, Smtp: "mona@example.com")));
        Assert.Equal([("Mona", "mona@example.com")], People(mails[0].To));
        Assert.Empty(Codes(report));
    }

    [Theory]
    [InlineData("SMTP:nobody")]
    [InlineData("FAX:mona@example.com")]
    [InlineData("SMTP:")]
    public void SearchKeyWithoutAnAddress_IsNotUsed(string key)
    {
        var (report, _, mails) = Export(("Key", [new("Mona", null, null, EntryId: [1, 2])], note => SetKey(note, 0, Key(key))));
        Assert.Equal([("Mona", "")], People(mails[0].To));
        Assert.Equal(["address-not-in-source"], Codes(report));
    }

    [Fact]
    public void OneOffEntry_HasTheAddress()
    {
        byte[] entry = Mail2Pst.Core.Writing.ReplyRecipientEntries.BuildOneOffEntryId("Mona", "mona@example.com");
        var (report, _, mails) = Export(("Entry", [new("Mona", null, null, EntryId: entry)], note =>
        {
            foreach (int id in new[] { 0x0064, 0x0065, 0x0C1E, 0x0C1F }) note.PC.RemoveProperty((PropertyID)id);
            note.PC.SetBytesProperty((PropertyID)0x0041, entry);
            note.PC.SetBytesProperty((PropertyID)0x0C19, entry);
        }));
        Assert.Equal([("Mona", "mona@example.com")], People(mails[0].To));
        Assert.Equal("mona@example.com", mails[0].From!.Email);
        Assert.Empty(Codes(report));
    }

    // PidLidEmail1OriginalDisplayName is the SMTP address that belongs to the address of a contact ([MS-OXOCNTC] 2.2.1.2.4).
    [Theory]
    [InlineData(0x8080)]
    [InlineData(0x8090)]
    [InlineData(0x80A0)]
    public void ContactOfTheSameEntry_HasTheAddress(int block)
    {
        var (_, _, mails) = Export(Mail("Unknown here", new Row("Mona", Mona)), ("Mona", [], note =>
        {
            note.PC.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.Contact");
            foreach (var (id, value) in new[] { (0, "Someone else"), (2, "EX"), (3, Mona), (4, "mona@example.com") })
                note.PC.SetStringProperty(note.File.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)(block + id), PropertySetGuid.PSETID_Address)), value);
        }));
        Assert.Equal([("Mona", "mona@example.com")], People(mails[0].To));
    }

    [Fact]
    public void KeyOfTheSameEntryInAnotherMail_HasTheAddress()
    {
        var (report, _, mails) = Export(Mail("Unknown here", new Row("Mona", Mona)),
            ("Known", [new("Mona", Mona)], note => SetKey(note, 0, Key("SMTP:mona@example.com"))));
        Assert.Equal([("Mona", "mona@example.com")], People(mails[0].To));
        Assert.Empty(Codes(report));
    }

    [Fact]
    public void AttachedMail_HasTheAddress()
    {
        var (_, _, mails) = Export(Mail("Unknown here", new Row("Mona", Mona)), ("Outside", [], note => OddAttachmentTests.AttachMail(note.File, note, "Inside", _ => { }, inner =>
        {
            inner.SetStringProperty((PropertyID)0x0065, Mona);
            inner.SetStringProperty((PropertyID)0x5D02, "mona@example.com");
        })));
        Assert.Equal([("Mona", "mona@example.com")], People(mails[0].To));
    }

    [Fact]
    public void AddressesThatDisagreeInOtherPlaces_AreNotUsed()
    {
        var (report, _, mails) = Export(Mail("Unknown here", new Row("Mona", Mona)),
            ("One", [new("Mona", Mona)], note => SetKey(note, 0, Key("SMTP:mona@example.com"))),
            ("Two", [new("Mona", Mona)], note => SetKey(note, 0, Key("SMTP:mona@example.org"))));
        Assert.Equal([("Mona", "")], People(mails[0].To));
        Assert.Equal(["address-conflict"], Codes(report));
    }

    // The second row of the damaged item disagrees with the good mail. One unreadable row may not hide that.
    [Fact]
    public void DamagedDirectoryEntry_DoesNotHideAConflict()
    {
        var (report, _, mails) = Export(Mail("Unknown here", new Row("Mona", Mona)), Mail("Good", new Row("Mona", Mona, Smtp: "mona@example.com")),
            ("Damaged", [new("Mona", Mona, Smtp: "mona@example.org")], WrongType));
        Assert.Equal([("Mona", "")], People(mails[0].To));
        Assert.Contains("address-conflict", Codes(report));
    }

    /// <summary>When something could not be read, nobody can say that the PST does not have the address.</summary>
    [Fact]
    public void UnreadableItem_LeavesTheAddressInDoubt()
    {
        var (report, _, mails) = Export(Mail("Unknown here", new Row("Mona", Mona)), ("Damaged", [], WrongType));
        Assert.Equal([("Mona", "")], People(mails[0].To));
        Assert.Contains("address-reconstruction-failed", Codes(report));
        Assert.DoesNotContain("address-not-in-source", Codes(report));
    }

    // The header names somebody with the same name. Nothing proves that it is the same person.
    [Fact]
    public void UniqueNameInTheHeader_GivesNoAddress()
    {
        var (report, text, mails) = Export(("Header", [new("Mona Unique", Mona)], Stored("To: Mona Unique <mona@example.com>\r\n")));
        Assert.Equal([("Mona Unique", "")], People(mails[0].To));
        Assert.DoesNotContain("mona@example.com", text);
        Assert.Contains("address-not-in-source", Codes(report));
    }

    // ---- What the stored internet headers say is old --------------------------------------------------------

    [Fact]
    public void ReplacedPersonWithTheSameName_OldAddressIsNotUsed()
    {
        var (report, _, mails) = Export(("Replaced", [new("Mona", Bo)], note =>
        {
            Stored("From: Mona <old@example.com>\r\nSender: Mona <old@example.com>\r\nTo: Mona <old@example.com>\r\n")(note);
            note.SentRepresentingName = note.SenderName = "Mona";
            note.SentRepresentingAddressType = note.SenderAddressType = "EX";
            note.SentRepresentingEmailAddress = note.SenderEmailAddress = Bo;
        }));
        Assert.Equal(("Mona", ""), (mails[0].From!.Name, mails[0].From!.Email));
        Assert.Equal(("Mona", ""), Assert.Single(People(mails[0].To)));
        Assert.Contains("address-not-in-source", Codes(report));
    }

    [Fact]
    public void RemovedRecipient_StaysAway()
    {
        var (_, text, mails) = Export(("Removed", [new("Mona", Mona, Smtp: "mona@example.com")], Stored("To: mona@example.com, Old <old@example.com>\r\nCc: old@example.com\r\n")));
        Assert.Equal(["mona@example.com"], mails[0].To.Select(a => a.Email));
        Assert.Empty(mails[0].Cc);
        Assert.DoesNotContain("old@example.com", text);
    }

    [Fact]
    public void ChangedAddress_Wins()
    {
        var (_, text, mails) = Export(("Changed", [new("Mona", "new@example.com", "SMTP")], Stored("To: Mona <old@example.com>\r\n")));
        Assert.Equal(["new@example.com"], mails[0].To.Select(a => a.Email));
        Assert.DoesNotContain("old@example.com", text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DeletedBcc_StaysAway(bool others)
    {
        var (_, text, mails) = Export(("Blind", others ? [new("Mona", "mona@example.com", "SMTP")] : [], Stored("Bcc: Old <old@example.com>\r\n")));
        Assert.Empty(mails[0].Bcc);
        Assert.DoesNotContain("old@example.com", text);
    }
}
