// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using MimeKit;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

/// <summary>Whatever goes wrong between the PST and the finished mbox files must be found.</summary>
public class MboxReadbackTests
{
    // Changes the rebuilt mail, as a fault in the reconstructor would.
    private sealed class Faulty(Action<string>? warn, Action<MimeMessage>? fault) : IMimeReconstructor
    {
        private readonly MimeReconstructor _real = new(warn);
        string? IMimeReconstructor.ValueField(PstMailMessage m, string? key, Func<MimeMessage> written, string end) => _real.ValueField(m, key, written, end);
        public MimeMessage Reconstruct(PstMailMessage message)
        {
            MimeMessage mime = _real.Reconstruct(message);
            fault?.Invoke(mime);
            return mime;
        }
    }

    private static MailMessage Mail() => new()
    {
        Subject = "Re: Secret æøå", TextBody = "Hello\r\nFrom here\r\n>From there", HtmlBody = "<p>Hello</p><img src=\"cid:p\">",
        From = new() { Name = "Anna", Email = "anna@example.com" }, Sender = new() { Email = "office@example.com" },
        To = { new() { Name = "Bo", Email = "bo@example.org" }, new() { Email = "root" } }, Cc = { new() { Name = "Cara", Email = "cara@example.org" } },
        Bcc = { new() { Email = "dan@example.org" } }, ReplyTo = { new() { Name = "Desk", Email = "desk@example.com" } },
        Date = new DateTimeOffset(2024, 3, 5, 10, 41, 0, TimeSpan.FromHours(1)), ReceivedDate = new DateTimeOffset(2024, 3, 5, 10, 42, 7, TimeSpan.Zero),
        MessageId = "<m@example.com>", InReplyTo = "<p@example.com>", References = "<r@example.com> <p@example.com>",
        TransportHeaders = "X-One: 1\r\nX-Two: a\r\n folded\r\nX-One: 2\r\n", IsRead = false, IsReplied = true, IsForwarded = true, IsFlagged = true,
        Importance = MailImportance.High, Sensitivity = 2, ReadReceiptRequested = true, Expires = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero), Categories = { "Work", "Later" },
        Attachments =
        {
            new() { FileName = "p.png", MimeType = "image/png", ContentId = "p", IsInline = true, Content = AttachmentContent.FromBytes([1, 2, 3]) },
            new() { FileName = "n.txt", MimeType = "text/plain", Charset = "utf-8", ContentLocation = "n", Content = AttachmentContent.FromBytes(new byte[20_000]) },
            new() { FileName = "empty", MimeType = "application/pdf", Content = AttachmentContent.FromBytes([]) },
        },
    };

    // It is one for each mail, and a large PST has a million of them.
    [Fact]
    public void WhatWasCompared_IsNotKeptToTheEnd()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, [new PlannedMessage { TargetFolderPath = ["Inbox"], Message = Mail() }], dir.FullName, new ConversionReport()));
            string mbox = Path.Combine(dir.FullName, "Inbox");
            byte[] mail = Encoding.ASCII.GetBytes("Subject: other\n\nx\n"), all = [.. "From - \n"u8, .. mail, .. "\n"u8];
            System.IO.File.WriteAllBytes(mbox, [.. all, .. all]);
            using var session = new MboxReadback.Session(pst, new(() => null!), wait: false, default);
            WeakReference original = Add();
            session.Add(new WrittenMail(mbox, all.Length, 2 * all.Length, 0, 0, []));      // the reader goes on to this one
            for (int i = 0; i < 200 && original.IsAlive; i++)
            {
                System.Threading.Thread.Sleep(50);
                GC.Collect();
            }
            Assert.False(original.IsAlive);
            var found = new List<string>();
            session.Finish([mbox], (_, code) => found.Add(code));
            Assert.Equal([MboxReadback.Mismatch, MboxReadback.Unverified], found);      // it was compared: the original has one byte more. No folder has number 0.

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            WeakReference Add()
            {
                var kept = Mail2Pst.Core.Parsing.Mime.KeptSource.Of(new MemoryStream([.. mail, 1]), [], [])!;
                session.Add(new WrittenMail(mbox, 0, all.Length, 0, 0, []) { Original = kept });
                return new WeakReference(kept);
            }
        }
        finally { dir.Delete(true); }
    }

    private static (string Code, string Item)[] Export(Action<MimeMessage>? fault, Action<string>? afterwards, params MailMessage[] mails)
    {
        foreach (MailMessage mail in mails) mail.ReadStateSource = ReadStateSource.Header;   // else each has a notice
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var planned = mails.Select((m, i) => new PlannedMessage { TargetFolderPath = new[] { i % 2 == 0 ? "Inbox" : "Sent" }, Message = m }).ToArray();
            string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, planned, dir.FullName, new ConversionReport()));
            var runner = new PstExportRunner(warn => new Faulty(warn, fault)) { BeforeReadback = folder => afterwards?.Invoke(Path.Combine(ThunderbirdProfileWriter.MailRoot(folder), "Inbox")) };
            string output = Path.Combine(dir.FullName, "out");
            ExportReport report = runner.Run(pst, output, false);
            Assert.DoesNotContain(report.Warnings, w => w.Contains("Secret") || w.Contains("example"));
            Assert.Equal(report.Outcome <= RunOutcome.CompleteWithLimitations, Directory.Exists(output));
            // These categories have no colour, which has its own report and says nothing about the files.
            return report.Issues.Where(i => i.Code != "tag-without-colour").Select(i => (i.Code, i.ItemReference)).ToArray();
        }
        finally { dir.Delete(true); }
    }

    private static string[] Codes(Action<MimeMessage>? fault, params MailMessage[] mails) =>
        Export(fault, null, mails.Length > 0 ? mails : [Mail()]).Select(i => i.Code).ToArray();

    [Fact]
    public void GmailHistoryMarkerMustSurviveSerialization()
    {
        var mail = new MailMessage { TextBody = "x", TransportHeaders = "X-Gmail-Labels: Draft,OldTag\r\n" };
        Assert.Empty(Codes(null, mail));
        Assert.Contains("content-changed", Codes(m => m.Headers.Remove("X-ContinuMail-Historical-Gmail-Labels"), mail));
    }

    [Theory]
    [InlineData("Expires", "Sat, 11 Apr 2020 12:00:00 +0000")]
    [InlineData("Disposition-Notification-To", "old@example.org")]
    [InlineData("X-Mozilla-Draft-Info", "internal/draft")]
    public void UnexpectedMarksAreDetected(string name, string value) =>
        Assert.Contains("content-changed", Codes(m => m.Headers.Add(name, value), new MailMessage { TextBody = "x" }));

    [Fact]
    public void FaithfulFiles_RaiseNothing() => Assert.Empty(Codes(null, Mail(), new MailMessage(), new MailMessage { IsDraft = true, TextBody = "" },
        new MailMessage { HtmlBody = "" }, new MailMessage { TextBody = "No line break at the end" }, new MailMessage { TextBody = "Two\r\n\r\n" },
        new MailMessage { HtmlBody = "<p>æ</p>", TextBody = "From the start\n>>From a quote\nlast" }, Mail()));

    // Enough messages for several readers at once.
    [Fact]
    public void ManyMessages_AreAllCompared()
    {
        var many = Enumerable.Range(0, 400).Select(i => new MailMessage { Subject = $"m{i}", TextBody = $"Text {i}" }).ToArray();
        Assert.Empty(Codes(null, many));
        // Number 237 is the 119th mail in its folder.
        Assert.Equal(new[] { ("content-changed", "message #119") }, Export(m => { if (m.Subject == "m237") m.Body = new TextPart("plain") { Text = "Text 23" }; }, null, many));
    }

    private static MimePart File(MimeMessage m, string name) => m.BodyParts.OfType<MimePart>().Single(p => p.FileName == name);
    private static Multipart Mixed(MimeMessage m) => (Multipart)m.Body!;
    private static void Text(MimeMessage m, string kind, Func<string, string> change)
    {
        TextPart part = m.BodyParts.OfType<TextPart>().First(p => p.ContentType.MediaSubtype == kind && !p.IsAttachment);
        part.Text = change(part.Text);
    }

    private static readonly (string Name, string Code, Action<MimeMessage> Do)[] All =
    [
        ("subject", "content-changed", m => m.Subject += "."), ("no subject", "content-changed", m => m.Headers.Remove("Subject")),
        ("text", "content-changed", m => Text(m, "plain", t => t.Replace("Hello", "Helo"))), ("text end", "content-changed", m => Text(m, "plain", t => t + "x")),
        ("html", "content-changed", m => Text(m, "html", t => t.Replace("Hello", "Helo"))),
        ("author", "address-changed", m => m.From.Mailboxes.First().Address = "eve@example.com"), ("author name", "address-changed", m => m.From[0].Name = "Eve"),
        ("second author", "address-changed", m => m.From.Add(new MailboxAddress("", "eve@example.com"))), ("sender", "address-changed", m => m.Sender = null),
        ("recipient", "address-changed", m => m.To.Mailboxes.First().Address = "eve@example.org"), ("recipient name", "address-changed", m => m.To[0].Name = null),
        ("lost recipient", "address-changed", m => m.Cc.Clear()), ("blind made visible", "address-changed", m => { m.Cc.AddRange(m.Bcc); m.Bcc.Clear(); }),
        ("reply", "address-changed", m => m.ReplyTo.Clear()), ("date", "content-changed", m => m.Date = m.Date.AddSeconds(1)), ("no date", "content-changed", m => m.Headers.Remove("Date")),
        ("received", "content-changed", m => m.Headers.Remove("Delivery-Date")), ("id", "content-changed", m => m.Headers.Remove("Message-Id")),
        ("parent", "content-changed", m => m.Headers.Remove("In-Reply-To")), ("references", "content-changed", m => m.References.RemoveAt(0)),
        ("lost header", "content-changed", m => m.Headers.Remove("X-Two")), ("changed header", "content-changed", m => m.Headers["X-Two"] = "b"),
        ("header order", "content-changed", m => { Header first = m.Headers.First(h => h.Field == "X-One"); m.Headers.Remove(first); m.Headers.Add(first); }),
        ("added header", "part-added", m => m.Headers.Add("X-Three", "3")),
        ("importance", "content-changed", m => { m.Headers.Remove("Importance"); m.Headers.Remove("X-Priority"); }), ("sensitivity", "content-changed", m => m.Headers["Sensitivity"] = "Personal"),
        ("receipt", "content-changed", m => m.Headers.Remove("Disposition-Notification-To")), ("expiry", "content-changed", m => m.Headers.Remove("Expires")),
        ("lost file", "part-omitted", m => Mixed(m).RemoveAt(2)), ("extra file", "part-added", m => Mixed(m).Add(new MimePart("text", "plain") { FileName = "new.txt", Content = new MimeContent(new MemoryStream([1])) })),
        ("extra text", "part-added", m => Mixed(m).Add(new TextPart("plain") { Text = "Sent by a machine" })),
        ("file order", "content-changed", m => { MimeEntity last = Mixed(m)[2]; Mixed(m).RemoveAt(2); Mixed(m).Insert(1, last); }),
        ("file name", "content-changed", m => File(m, "n.txt").FileName = "m.txt"), ("file type", "content-changed", m => File(m, "n.txt").ContentType.MediaSubtype = "html"),
        ("file byte", "content-changed", m => File(m, "p.png").Content = new MimeContent(new MemoryStream([1, 2, 4]))), ("content id", "content-changed", m => File(m, "p.png").ContentId = "q"),
        ("inline", "content-changed", m => File(m, "p.png").ContentDisposition!.Disposition = "attachment"), ("charset", "content-changed", m => File(m, "n.txt").ContentType.Charset = "latin1"),
        ("location", "content-changed", m => File(m, "n.txt").ContentLocation = null),
    ];

    public static TheoryData<string> Faults => new(All.Select(f => f.Name));

    [Theory, MemberData(nameof(Faults))]
    public void AnyChangeWhileRebuilding_IsDetected(string fault)
    {
        var (_, code, change) = All.Single(f => f.Name == fault);
        Assert.Equal(new[] { code }, Codes(change));
    }

    private static Action<string> Edit(Func<string, string> change) => path =>
    {
        string before = System.IO.File.ReadAllText(path, Encoding.Latin1), after = change(before);
        Assert.NotEqual(before, after);
        System.IO.File.WriteAllText(path, after, Encoding.Latin1);
    };

    public static TheoryData<string, string, string, string> Edits => new()
    {
        { "text byte", "Hello\r\n", "Hellp\r\n", "content-changed" },
        { "file byte", "AQID", "AQIE", "content-changed" },
        { "read", "X-Mozilla-Status: 1006", "X-Mozilla-Status: 1007", "content-changed" },
        { "star", "X-Mozilla-Status: 1006", "X-Mozilla-Status: 1002", "content-changed" },
        { "replied", "X-Mozilla-Status: 1006", "X-Mozilla-Status: 1004", "content-changed" },
        { "forwarded", "X-Mozilla-Status: 1006", "X-Mozilla-Status: 0006", "content-changed" },
        { "deleted", "X-Mozilla-Status: 1006", "X-Mozilla-Status: 100e", "content-changed" },
        { "category", "Keys: cmtag_57ork cmtag_4cater", "Keys: cmtag_57ork             ", "content-changed" },
        { "quote mark lost", "\r\n>From here", "\r\nFrom here", "readback-mismatch" },
        { "separator", "From - Tue", "Form - Tue", "readback-mismatch" },
    };

    [Theory, MemberData(nameof(Edits))]
    public void ChangedByteInStagedMbox_IsDetected(string name, string from, string to, string code)
    {
        Assert.NotEmpty(name);
        Assert.Equal(new[] { code }, Export(null, Edit(t => t.Replace(from, to)), Mail()).Select(i => i.Code).Distinct());
    }

    [Fact]
    public void AddedOrCutBytesInStagedMbox_AreDetected()
    {
        Assert.Contains("readback-mismatch", Export(null, Edit(t => t + "more\r\n"), Mail()).Select(i => i.Code));
        Assert.Contains("readback-mismatch", Export(null, Edit(t => t[..^40]), Mail()).Select(i => i.Code));
        Assert.Contains("readback-mismatch", Export(null, System.IO.File.Delete, Mail()).Select(i => i.Code));
    }

    [Theory]
    [InlineData("  Budget   2024 \tfinal  ")]
    [InlineData("Two  spaces in a subject that is so long that it has to be  folded somewhere, and then again  after that")]
    [InlineData("Et meget langt emne med æøå og  to mellemrum, som skal deles over flere linjer i filen, og så lidt til 😀")]
    [InlineData("=?utf-8?Q?looks_encoded?=")]
    public void AnySubject_IsComparedAsWritten(string subject)
    {
        Assert.Empty(Codes(null, new MailMessage { Subject = subject }));
        Assert.Equal(new[] { "content-changed" }, Codes(m => m.Subject = m.Subject!.Replace("  ", " ") + ".", new MailMessage { Subject = subject }));
    }

    // The library lists the fields of the body apart from the others.
    [Fact]
    public void ContentFieldBetweenOthers_IsNoDifference()
    {
        MailMessage mail = new() { Subject = "a", TextBody = "b", TransportHeaders = "X-One: 1\r\nContent-Language: da\r\nX-Two: 2\r\n" };
        Assert.Empty(Codes(null, mail));
        Assert.Equal(new[] { "content-changed" }, Codes(m => m.Headers.Remove("Content-Language"), mail));
        Assert.Equal(new[] { "content-changed" }, Codes(m => m.Headers.Remove("X-Two"), mail));
    }

    // A domain with other letters has a second spelling, which mail uses. Everything else in an address must stay.
    [Fact]
    public void DomainWithOtherLetters_IsTheSameInBothSpellings()
    {
        MailMessage Mail(string domain) => new()
        {
            From = new() { Name = "Anna", Email = "anna@" + domain }, Sender = new() { Email = "office@" + domain }, To = { new() { Email = "bo@" + domain } },
            ReplyTo = { new() { Name = "Desk", Email = "desk@" + domain } },
        };
        Assert.Empty(Codes(null, Mail("blåbær.example.com"), Mail("xn--blbr-roah.example.com")));
        Assert.Equal(new[] { "address-changed" }, Codes(m => m.To.Mailboxes.Single().Address = "bo@example.com", Mail("blåbær.example.com")));
        Assert.Equal(new[] { "address-changed" }, Codes(m => m.To.Mailboxes.Single().Address = "BO@blåbær.example.com", Mail("blåbær.example.com")));
    }

    [Fact]
    public void PeopleOnlyInTheStoredHeaders_AreReported() =>
        Assert.Equal(new[] { "stored-value-unverified" }, Codes(null, new MailMessage { TransportHeaders = "To: old@example.com\r\n" }));

    [Fact]
    public void SenderThatThePstDoesNotName_IsDetected() =>
        Assert.Equal(new[] { "address-changed" }, Codes(m => m.Sender = new MailboxAddress("Eve", "eve@example.com"),
            new MailMessage { From = new() { Name = "Anna", Email = "anna@example.com" } }));

    [Fact]
    public void StoredSender_IsNotConfirmedByAMissingName() =>
        Assert.Contains("address-changed", Codes(m => m.Sender = new MailboxAddress("", "old@example.com"), new MailMessage
            { From = new() { Name = "Mona", Email = "mona@example.com" }, Sender = new() { Name = "", Email = "/O=X/CN=1" }, TransportHeaders = "Sender: old@example.com\r\n" }));

    [Fact]
    public void DeliveryTimeThatNoReceivedFieldHas_IsCompared()
    {
        MailMessage mail = new() { Date = new(2024, 1, 1, 9, 0, 0, TimeSpan.Zero), ReceivedDate = new(2024, 3, 1, 10, 0, 0, TimeSpan.Zero),
            TransportHeaders = "Received: from a.example.com; Mon, 1 Jan 2024 10:00:00 +0000\r\n" };
        Assert.Empty(Codes(null, mail));
        Assert.Equal(new[] { "content-changed" }, Codes(m => m.Headers.Remove("Delivery-Date"), mail));
        // What the export said about another field does not explain it.
        mail.From = new() { Name = "Anna", Email = "anna@example.com" };
        mail.TransportHeaders = "From: Other <anna@example.com>\r\n" + mail.TransportHeaders;
        Assert.Contains("content-changed", Codes(m => m.Headers.Remove("Delivery-Date"), mail));
        // The old value is gone, which the export says once.
        mail.TransportHeaders = "Delivery-Date: Mon, 1 Jan 2024 10:00:00 +0000\r\n";
        mail.From = null;
        Assert.Equal(new[] { "stored-value-unverified" }, Codes(null, mail));
    }

    // The import takes the time of the last server. Another Delivery-Date is part of the mail and stays.
    [Fact]
    public void DeliveryDateOfTheMail_Stays() =>
        Assert.Empty(Codes(m => Assert.StartsWith("Fri, 1 Mar", m.Headers["Delivery-Date"]), new MailMessage { ReceivedDate = new(2024, 1, 1, 10, 0, 0, TimeSpan.Zero),
            TransportHeaders = "Delivery-Date: Fri, 1 Mar 2024 10:00:00 +0000\r\nReceived: from a.example.com; Mon, 1 Jan 2024 10:00:00 +0000\r\n" }));

    [Fact]
    public void NamedBody_KeepsItsName()
    {
        const string source = "From: a@example.com\r\nMIME-Version: 1.0\r\nContent-Type: text/html; charset=utf-8; name=\"mail.html\"\r\n\r\n<p>Hi</p>";
        using var mime = MimeMessage.Load(new MemoryStream(Encoding.ASCII.GetBytes(source)));
        MailMessage Mapped() => new Mail2Pst.Core.Parsing.Mime.MimeMessageMapper().Map(mime, new SourceReference(), new List<string>());
        string? name = null;
        Assert.Empty(Codes(m => name = ((MimePart)m.Body!).FileName, Mapped()));
        Assert.Equal("mail.html", name);
        Assert.Equal(new[] { "content-changed" }, Codes(m => ((MimePart)m.Body!).FileName = null, Mapped()));
    }

    [Fact]
    public void CommasBetweenReferences_AreKept() => Assert.Empty(Codes(null, new MailMessage { References = "<a@example.com> , <b@example.com>" }));

    // The key in the file must give the name back, or the category has become another one.
    [Theory]
    [InlineData("Work stuff", "cmtag_57ork_20stuff", "cmtag_57ork_20staff")]
    [InlineData("Kundemøde", "cmtag_4bundem_c3_b8de", "cmtag_4bundemoede    ")]
    [InlineData("Home", "cmtag_48ome", "cmtag_68ome")]
    public void CategoryUnderAnotherName_IsReported(string category, string key, string other)
    {
        var mail = new MailMessage { Subject = "a", Categories = { category } };
        Assert.Empty(Codes(null, mail));
        Assert.Equal(new[] { "content-changed" }, Export(null, Edit(t => t.Replace("Keys: " + key, "Keys: " + other)), mail).Select(i => i.Code));
    }

    private const string AsksForReceipt = "Received: from a.example by b.example; Tue, 05 Mar 2024 11:48:05 +0100\r\nDisposition-Notification-To: Anna <anna@example.com>\r\n";

    /// <summary>Outlook clears its own mark once a receipt request is answered. The mail still has the request, and
    /// Thunderbird has a mark that it was answered, so it does not ask again.</summary>
    [Fact]
    public void AnsweredReceiptRequest_KeepsTheRequestAndTheAnswer()
    {
        var answered = new MailMessage { TextBody = "x", ReadReceiptRequested = false, TransportHeaders = AsksForReceipt };
        string text = "";
        Assert.Empty(Export(null, inbox => text = System.IO.File.ReadAllText(inbox), answered));
        Assert.Contains("X-Mozilla-Status2: 00800000\r\n", text);
        Assert.Contains(AsksForReceipt, text);
        Assert.Contains("content-changed", Codes(m => m.Headers.Remove("Disposition-Notification-To"), answered));
        Export(null, inbox => text = System.IO.File.ReadAllText(inbox), new MailMessage { TextBody = "x", TransportHeaders = AsksForReceipt, ReadReceiptRequested = true });
        Assert.Contains("X-Mozilla-Status2: 00000000\r\n", text);
        // Nobody can answer the user's own sent mail or a draft. There somebody removed the request.
        foreach (var own in new MailMessage[] { new() { TextBody = "x", ReadReceiptRequested = false, TransportHeaders = "Disposition-Notification-To: a@example.com\r\n" }, new() { TextBody = "x", IsDraft = true, ReadReceiptRequested = false, TransportHeaders = AsksForReceipt } })
        {
            Export(null, inbox => text = System.IO.File.ReadAllText(inbox), own);
            Assert.DoesNotContain("Disposition-Notification-To", text);
            Assert.Contains("X-Mozilla-Status2: 00000000\r\n", text);
        }
    }

    [Fact]
    public void LostAnswerToAReceiptRequest_IsDetected() => Assert.Contains("content-changed", Export(null,
        inbox => System.IO.File.WriteAllText(inbox, System.IO.File.ReadAllText(inbox).Replace("Status2: 00800000", "Status2: 00000000")),
        new MailMessage { TextBody = "x", ReadReceiptRequested = false, TransportHeaders = AsksForReceipt }).Select(i => i.Code));
}
