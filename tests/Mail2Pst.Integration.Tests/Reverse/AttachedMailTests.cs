// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;
using static Mail2Pst.Integration.Tests.Reverse.OriginalBytesTests;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>Attached mail is a message of Outlook at every level, and each level has its own original.</summary>
public class AttachedMailTests
{
    private const string Level3 = "FROM: Dee <dee@example.net>\nsubject:  Level   three\nMessage-ID: <l3@example.net>\nX-Odd:none\n\nDeepest text A\nSecond line";
    private const string Level2 = "X-Mozilla-Status: 0001\nFrom: Mid <mid@example.net>\nTo: Cara <cara@example.org>\nSubject: Level two\nX-Other:kept\nContent-Type: multipart/mixed; boundary=n2\n\nbefore\n--n2\n\nMiddle text A\n" +
        "--n2\nContent-Type: text/plain; name=a.txt\nContent-Disposition: attachment\n\nfile of two\n--n2\nContent-Type: message/rfc822\n\n" + Level3 + "\n--n2--\nafter";
    private const string Outer = "From: anna@example.com\nTo: bo@example.org\nSubject: Level one\nMessage-ID: <l1@example.com>\nContent-Type: multipart/mixed; boundary=m1\n\n--m1\n\nTop text A\n" +
        "--m1\nContent-Type: message/rfc822; name=\"offer.eml\"\nContent-Disposition: attachment; filename=\"offer.eml\"\n\n" + Level2 + "\n--m1--\n";

    // A file that is written again comes in base64.
    private static string Base64(string content) => Convert.ToBase64String(Encoding.ASCII.GetBytes(content));

    // The mail in the attachment. Saves it with everything around it.
    private static void Inside(MessageObject mail, int index, Action<MessageObject> change)
    {
        AttachmentObject file = mail.GetAttachmentObject(index);
        MessageObject inner = file.OpenMessage();
        change(inner);
        inner.SaveChanges();
        file.SaveChanges(mail.SubnodeBTree);
    }

    [Fact]
    public void EveryLevel_IsAMessageOfOutlook()
    {
        Result back = RoundTrip(Outer, (_, note) =>
        {
            Assert.Equal(1, note.AttachmentCount);
            PropertyContext file = note.GetAttachmentObject(0).PC;
            Assert.Equal((5, "offer.eml", "offer.eml"), (file.GetInt32Property(PropertyID.PidTagAttachMethod), file.GetStringProperty(PropertyID.PidTagDisplayName), file.GetStringProperty(PropertyID.PidTagAttachLongFilename)));
            MessageObject two = note.GetAttachmentObject(0).OpenMessage();
            Assert.Equal(("Level two", "Middle text A", "mid@example.net", 1, 2), (two.Subject, two.Body, two.PC.GetStringProperty(PropertyID.PidTagSentRepresentingEmailAddress), two.RecipientCount, two.AttachmentCount));
            Assert.Equal((1, "a.txt"), (two.GetAttachmentObject(0).PC.GetInt32Property(PropertyID.PidTagAttachMethod), two.GetAttachmentObject(0).PC.GetStringProperty(PropertyID.PidTagAttachLongFilename)));
            PropertyContext deep = two.GetAttachmentObject(1).PC;
            Assert.Equal((5, " Level   three", null), (deep.GetInt32Property(PropertyID.PidTagAttachMethod), deep.GetStringProperty(PropertyID.PidTagDisplayName), deep.GetStringProperty(PropertyID.PidTagAttachLongFilename)));
            MessageObject three = two.GetAttachmentObject(1).OpenMessage();
            Assert.Equal((" Level   three", "Deepest text A\r\nSecond line"), (three.Subject, three.Body));
            foreach (MessageObject mail in new[] { note, two, three }) Assert.NotNull(KeptSource.Read(mail.PC.GetBytesProperty(KeptSource.Property)));
        });
        Assert.EndsWith(Escaped(Outer), back.Text);       // also the state in the attached mail
        Assert.Equal(1, back.Report.OriginalsReturned);
        Assert.Empty(back.Report.Issues);
        Assert.Empty(back.Import.Issues);
    }

    [Fact]
    public void AnEditOutside_LeavesTheAttachedMailExact()
    {
        Result back = RoundTrip(Outer, (_, note) => note.Body = "Top text B");
        Assert.Equal(1, back.Report.ChangedSinceImport);
        Assert.Contains("Top text B", back.Text);
        Assert.DoesNotContain("Top text A", back.Text);
        Assert.Contains("\n\n" + Level2 + "\n--", back.Text.Replace("\r\n", "\n"));
        Assert.Contains("offer.eml", back.Text);
    }

    [Fact]
    public void AnEditInTheMiddle_WinsAndTheDeepestStaysExact()
    {
        Result back = RoundTrip(Outer, (_, note) => Inside(note, 0, two => ((Note)two).Body = "Middle text B"));
        string text = back.Text.Replace("\r\n", "\n");
        Assert.Equal((0, 1), (back.Report.OriginalsReturned, back.Report.ChangedSinceImport));
        Assert.Contains("Middle text B", text);
        Assert.DoesNotContain("Middle text A", text);
        Assert.Contains("\n\n" + Level3 + "\n--", text);
        Assert.Contains(Base64("file of two"), text);
        Assert.Contains("Top text A", text);
    }

    [Theory]
    [InlineData(0)]     // the text
    [InlineData(1)]     // the subject
    [InlineData(2)]     // a category, which is in the bytes of an attached mail
    public void AnEditAtTheDeepestLevel_IsNeverUndone(int what)
    {
        Result back = RoundTrip(Outer, (file, note) => Inside(note, 0, two => Inside(two, 1, three =>
        {
            if (what == 0) ((Note)three).Body = "Deepest text B";
            else if (what == 1) three.PC.SetStringProperty(PropertyID.PidTagSubject, "Level B");
            else three.PC.SetMultiStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, "Keywords"), ["Invoice"]);
        })));
        string text = back.Text.Replace("\r\n", "\n");
        Assert.Equal((0, 1), (back.Report.OriginalsReturned, back.Report.ChangedSinceImport));
        if (what < 2) Assert.DoesNotContain(Level3, text);      // a category is a line before the mail, and the rest of it is as it was
        if (what == 0) { Assert.Contains("Deepest text B", text); Assert.DoesNotContain("Deepest text A", text); }
        if (what == 1) { Assert.Contains("subject: Level B", text); Assert.DoesNotContain("Level   three", text); }
        if (what == 2) Assert.Contains("X-Mozilla-Keys: " + Core.Reverse.TagTable.Encode("Invoice"), text);
    }

    [Fact]
    public void AFileInTheAttachedMail_IsProvenToo()
    {
        Result back = RoundTrip(Outer, (_, note) => Inside(note, 0, two =>
        {
            AttachmentObject file = two.GetAttachmentObject(0);
            file.PC.SetBytesProperty(PropertyID.PidTagAttachData, "file of NEW"u8.ToArray());
            file.SaveChanges(two.SubnodeBTree);
        }));
        Assert.Contains(Base64("file of NEW"), back.Text);
        Assert.DoesNotContain(Base64("file of two"), back.Text);
        Assert.DoesNotContain("file of two", back.Text);
        // The deepest one had no name, and nothing makes one up.
        Assert.Contains(Level3, back.Text.Replace("\r\n", "\n"));
        Assert.DoesNotContain("three.eml", back.Text);
    }

    // Nothing was known about its state, so nothing may be said.
    [Fact]
    public void WithoutOriginals_TheAttachedMailIsMadeWithoutAState()
    {
        const string mail = "From: a@example.com\nSubject: x\nContent-Type: multipart/mixed; boundary=m\n\n--m\n\ntext\n--m\nContent-Type: message/rfc822\n\nFrom: Dee <dee@example.net>\nSubject: inner\n\ninner text\n--m--\n";
        Result back = RoundTrip(mail, keep: false);
        string inner = back.Text[back.Text.IndexOf("message/rfc822", StringComparison.Ordinal)..];
        Assert.Contains("inner text", inner);
        Assert.Contains("Subject: inner", inner);
        Assert.DoesNotContain("X-Mozilla", inner);
        Assert.Empty(back.Report.Issues);
    }

    // Without originals the arrangement still counts, also when the attached mail says that it was read.
    [Theory]
    [InlineData("X-Mozilla-Status: 0001\n")]
    [InlineData("")]
    public void WithoutOriginals_TheArrangementAndTheMissingNameStay(string state)
    {
        string mail = "From: a@example.com\nSubject: x\nContent-Type: multipart/mixed; boundary=m\n\npreamble\n--m\n\ntext\n--m\nContent-Type: message/rfc822\n\n" + state + "From: Dee <dee@example.net>\nSubject: inner\n\ninner text\n--m--\nepilogue\n";
        Result back = RoundTrip(mail, keep: false);
        Assert.Contains("preamble", back.Text);
        Assert.Contains("epilogue", back.Text);
        Assert.DoesNotContain("inner.eml", back.Text);
        Assert.Contains("inner text\n--", back.Text.Replace("\r\n", "\n"));      // no line that the mail did not have
        Assert.Empty(back.Report.Issues);
    }

    // The library would leave out such a line. Without an original only a file has it.
    [Fact]
    public void WithoutOriginals_AMailThatWouldLoseALineStaysAFile()
    {
        const string mail = "From: a@example.com\nSubject: x\nContent-Type: multipart/mixed; boundary=m\n\n--m\n\ntext\n--m\nContent-Type: message/rfc822\n\nthis is no field\nFrom: Dee <dee@example.net>\nSubject: inner\n\ninner text\n--m--\n";
        Result back = RoundTrip(mail, (_, note) => Assert.Equal(1, note.GetAttachmentObject(0).PC.GetInt32Property(PropertyID.PidTagAttachMethod)), keep: false);
        Assert.Contains("this is no field", back.Text);
    }

    // The signature counts every byte, also those of the mail in it.
    [Fact]
    public void AttachedMailInASignedPart_ComesBackByteForByteAfterAnEditOutside()
    {
        string part = "Content-Type: multipart/mixed; boundary=\"in\"\n\n--in\nContent-Type: text/plain\n\nsigned text\n--in\nContent-Type: message/rfc822\n\n" + Level3 + "\n--in--\n";
        string signed = "Content-Type: multipart/signed; protocol=\"application/pgp-signature\"; micalg=pgp-sha256; boundary=\"s\"\n\n--s\n" + part + "\n--s\nContent-Type: application/pgp-signature; name=\"signature.asc\"\n\n-----BEGIN PGP SIGNATURE-----\nabcd\n-----END PGP SIGNATURE-----\n--s--\n";
        string mail = "From: a@example.com\nSubject: old\nContent-Type: multipart/mixed; boundary=list\n\n--list\n" + signed + "\n--list\nContent-Type: text/plain\n\nfooter of the list\n--list--\n";      // signed as a whole it would be one file
        Assert.EndsWith(Escaped(mail), RoundTrip(mail).Text);
        Result back = RoundTrip(mail, (_, note) => note.PC.SetInt32Property(PropertyID.PidTagImportance, 2));
        Assert.Contains("--s\n" + part + "\n--s\n", back.Text.Replace("\r\n", "\n"));
        back = RoundTrip(mail, (_, note) => Inside(note, Enumerable.Range(0, note.AttachmentCount).First(i => note.GetAttachmentObject(i).PC.GetInt32Property(PropertyID.PidTagAttachMethod) == 5), three => ((Note)three).Body = "Deepest text B"));
        Assert.Contains("Deepest text B", back.Text);
        Assert.DoesNotContain("Deepest text A", back.Text);
    }

    // Found when every test mail of the corpus was attached to another one.
    [Theory]
    [InlineData("Content-Type: multipart/mixed; boundary=wanted\n\n--other\nContent-Type: text/plain\n\nText behind a wrong boundary\n--other--\n", true)]
    [InlineData("X-Mozilla-Draft-Info: internal/draft; vcard=0; receipt=0\nContent-Type: text/plain; charset=utf-8\n\nnot sent\n", true)]
    [InlineData("X-Mozilla-Draft-Info: internal/draft; vcard=0; receipt=0\nContent-Type: text/plain; charset=utf-8\n\nnot sent\n", false)]
    [InlineData("\n", true)]
    [InlineData("\n", false)]
    public void OddAttachedMail_ComesBackWithoutAReport(string inner, bool keep)
    {
        if (inner.Length > 1) inner = "From: Dee <dee@example.net>\nSubject: odd\n" + inner;
        string mail = "From: a@example.com\nSubject: x\nContent-Type: multipart/mixed; boundary=m\n\n--m\nContent-Type: text/plain; charset=utf-8\n\ntext\n--m\nContent-Type: message/rfc822\n\n" + inner + "\n--m--\n";
        Result back = RoundTrip(mail, keep: keep);
        Assert.Empty(back.Report.Issues);
        if (keep) Assert.EndsWith(Escaped(mail), back.Text);
        else if (inner.Length > 1) Assert.Contains(inner.Split('\n')[2], back.Text);
    }

    // The parts of a large PST are planned with it.
    [Fact]
    public void TheEstimate_CountsTheAttachedMailAsAMail()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "From - Mon Jan 01 00:00:00 2024\n" + Outer.Replace("Deepest text A", string.Concat(Enumerable.Repeat("0123456789 text of the deepest mail\n", 20_000))));
            long planned = PstWriter.EstimateMessageSize(new MboxParser(measureOnly: true, keepOriginals: true).Parse(path).Single().Message!);
            var real = new MboxParser(keepOriginals: true).Parse(path).Single().Message!;
            long written = PstWriter.EstimateMessageSize(real);
            Assert.InRange(planned, written * 0.8, written * 2.0);
            Assert.True(written > 2 * 20_000 * 35);
            foreach (var file in real.OwnedFiles) file.Content.Dispose();
        }
        finally { File.Delete(path); }
    }

    // What is no mail, or too deep for the way back, stays a file with every byte.
    [Fact]
    public void WhatIsNoMail_StaysAFile()
    {
        const string mail = "From: a@example.com\nSubject: x\nContent-Type: multipart/mixed; boundary=m\n\n--m\n\ntext\n--m\nContent-Type: message/rfc822\n\n\nonly text\n--m\nContent-Type: text/rfc822-headers\n\nFrom: Dee <dee@example.net>\nSubject: inner\n--m--\n";
        Result back = RoundTrip(mail, (_, note) =>
        {
            Assert.Equal(2, note.AttachmentCount);
            for (int i = 0; i < 2; i++) Assert.Equal(1, note.GetAttachmentObject(i).PC.GetInt32Property(PropertyID.PidTagAttachMethod));
        });
        Assert.Equal(Escaped(mail), back.First);
    }

    [Fact]
    public void TheSeventeenthLevel_StaysAFile()
    {
        string mail = "From: a@example.com\nSubject: 0\n\ndeepest";
        for (int i = 1; i <= 18; i++) mail = $"From: a@example.com\nSubject: {i}\nContent-Type: multipart/mixed; boundary=b{i}x\n\n--b{i}x\nContent-Type: message/rfc822\n\n{mail}\n--b{i}x--";
        int levels = 0;
        Result back = RoundTrip(mail + "\n", (_, note) =>
        {
            for (MessageObject at = note; at.GetAttachmentObject(0) is var file && file.PC.GetInt32Property(PropertyID.PidTagAttachMethod) == 5; at = file.OpenMessage()) levels++;
        });
        Assert.Equal(16, levels);
        Assert.Equal(Escaped(mail + "\n"), back.First);
        Assert.Empty(back.Report.Issues);
    }
}
