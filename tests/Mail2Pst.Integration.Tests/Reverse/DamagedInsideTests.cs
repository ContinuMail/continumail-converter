// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reporting;
using PSTFileFormat;
using Xunit;
using static Mail2Pst.Integration.Tests.Reverse.OriginalBytesTests;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>A mail was edited in Outlook, and the original of a mail in it is damaged. The edit must not hide the damage, and is none itself.</summary>
public class DamagedInsideTests
{
    private const string Inner = "From: c@example.com\nSubject: inner\nX-Odd:inside\n\ninner text\n";
    // Other spacing, order and line breaks of the fields than a program writes that makes the mail anew.
    private const string Unusual = "X-First:no space\nsubject:   odd   spacing\nFROM:  \"Example, Cara\"   <c@example.com>\nTo: bo@example.org,\n Dan <dan@example.org>\nX-Folded: one\n\ttwo\nDate: Tue, 5 Mar 2024 10:41:00 +0100 (CET)\nContent-Type: text/plain;\n  charset=\"iso-8859-1\"\nContent-Transfer-Encoding: quoted-printable\n\ninner text=2E \nlast\n";

    private static string Around(string inner, string subject = "outer", string boundary = "m") =>
        $"From: a@example.com\nSubject: {subject}\nContent-Type: multipart/mixed; boundary={boundary}\n\n--{boundary}\n\n{subject} text\n--{boundary}\nContent-Type: message/rfc822\n\n{inner}--{boundary}--\n";

    private static void Inside(MessageObject mail, Action<MessageObject> change)
    {
        AttachmentObject file = mail.GetAttachmentObject(0);
        MessageObject inner = file.OpenMessage();
        change(inner);
        inner.SaveChanges();
        file.StoreMessage(inner);
        file.SaveChanges(mail.SubnodeBTree);
    }

    private static void Edit(MessageObject mail) => mail.PC.SetStringProperty(PropertyID.PidTagBody, "edited in Outlook");

    private static Action<MessageObject> Damage(int at) => mail =>
    {
        byte[] value = mail.PC.GetBytesProperty(KeptSource.Property);
        value[at < 0 ? value.Length + at : at] ^= 0x55;
        mail.PC.SetBytesProperty(KeptSource.Property, value);
    };

    private static (int Returned, int Changed, int Damaged) Counts(Result back) => (back.Report.OriginalsReturned, back.Report.ChangedSinceImport, back.Report.OriginalsDamaged);

    private static void AssertDamaged(Result back)
    {
        Assert.Equal((0, 0, 1), Counts(back));
        Assert.Equal(("original-damaged", IssueOrigin.Source, 1), Assert.Single(back.Report.Issues.Select(i => (i.Code, i.Origin, i.Count))));
        Assert.Equal((3, RunOutcome.SourceDamaged), (back.Report.ExitCode, back.Report.Outcome));
        Assert.Contains("edited in Outlook", back.Text);
    }

    [Theory]
    [InlineData(1)]          // the mark
    [InlineData(10)]         // the seal
    [InlineData(45)]         // the hash
    [InlineData(76)]         // the lengths
    [InlineData(-20)]        // the bytes
    public void InAnEditedMail_ItIsSaid(int at)
    {
        Result back = RoundTrip(Around(Inner), (_, note) => { Inside(note, Damage(at)); Edit(note); });
        AssertDamaged(back);
        Assert.Contains("inner text", back.Text);
    }

    /// <summary>A few bits mean nothing, at the end of the compressed bytes. Then the original comes back all the same.</summary>
    [Fact]
    public void EveryPlaceOfIt_IsSaidOrDoesNoHarm()
    {
        int size = 0;
        RoundTrip(Around(Unusual), (_, note) => Inside(note, mail => size = mail.PC.GetBytesProperty(KeptSource.Property).Length));
        Assert.True(size > 100);
        var missed = new List<int>();
        for (int at = 0; at < size; at += 5)
        {
            Result back = RoundTrip(Around(Unusual), (_, note) => { Inside(note, Damage(at)); Edit(note); });
            if (Counts(back) != (0, 0, 1) && !back.Text.Replace("\r\n", "\n").Contains(Unusual, StringComparison.Ordinal)) missed.Add(at);
        }
        Assert.Empty(missed);
    }

    /// <summary>The mail between them can be edited too. Then only the innermost has an original that still counts.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoLevelsDown_ItIsSaid(bool between)
    {
        Result back = RoundTrip(Around(Around(Inner, "middle", "n")), (_, note) =>
        {
            Inside(note, middle => { Inside(middle, Damage(-20)); if (between) Edit(middle); });
            Edit(note);
        });
        AssertDamaged(back);
        Assert.Contains("inner text", back.Text);
    }

    /// <summary>What was said about these before is right.</summary>
    [Theory]
    [InlineData("outer")]
    [InlineData("inner")]
    [InlineData("both")]
    [InlineData("old original")]        // the inner mail was edited, so nobody needs the damaged bytes of its original
    [InlineData("no original inside")]
    public void AnEdit_IsNoDamage(string what)
    {
        Result back = RoundTrip(Around(Inner), (_, note) =>
        {
            if (what != "outer") Inside(note, inner =>
            {
                if (what != "no original inside") Edit(inner); else inner.PC.RemoveProperty(KeptSource.Property);
                if (what == "old original") Damage(-20)(inner);
            });
            if (what != "inner") Edit(note);
        });
        Assert.Equal((0, 1, 0), Counts(back));
        Assert.Empty(back.Report.Issues);
        Assert.Equal((0, RunOutcome.Complete), (back.Report.ExitCode, back.Report.Outcome));
    }

    [Fact]
    public void WithoutOriginals_NothingIsSaid()
    {
        Result back = RoundTrip(Around(Inner), (_, note) => Edit(note), keep: false);
        Assert.Equal((0, 0, 0), Counts(back));
        Assert.Empty(back.Report.Issues);
    }

    /// <summary>The edit broke the signature, and not the conversion.</summary>
    [Fact]
    public void ASignature_IsStillChangedInOutlook()
    {
        const string signed = "From: a@example.com\nDKIM-Signature: v=1; a=rsa-sha256; d=example.com; s=x; h=from; bh=AAAA; b=AAAA\nSubject: outer\nContent-Type: multipart/mixed; boundary=m\n\n--m\n\nouter text\n--m\nContent-Type: message/rfc822\n\n" + Inner + "--m--\n";
        string edited = RoundTrip(signed, (_, note) => Edit(note)).Report.SignatureText;
        Assert.Equal("dkim: 1 changedInOutlook", edited);
        Result back = RoundTrip(signed, (_, note) => { Inside(note, Damage(-20)); Edit(note); });
        AssertDamaged(back);
        Assert.Equal(edited, back.Report.SignatureText);
    }

    /// <summary>What the damage costs: the fields come back as they were, but there is one more, and the text is written in another way.</summary>
    [Fact]
    public void AnUnusualMail_IsAlmostWhatItWas()
    {
        Result good = RoundTrip(Around(Unusual), (_, note) => Edit(note));
        Assert.Contains(Unusual, good.Text.Replace("\r\n", "\n"));
        Assert.Equal((0, 1, 0), Counts(good));

        Result back = RoundTrip(Around(Unusual), (_, note) => { Inside(note, Damage(-20)); Edit(note); });
        AssertDamaged(back);
        Assert.Contains(Unusual.Replace("Content-Type:", "MIME-Version: 1.0\nContent-Type:").Replace("inner text=2E \n", "inner text.=20\n"), back.Text.Replace("\r\n", "\n"));
    }
}
