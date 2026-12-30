// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using MimeKit;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse.Items;

/// <summary>A mail that somebody attached to an appointment or a task in Outlook.</summary>
public class AttachedMailTests
{
    private const string Event = "BEGIN:VEVENT\nUID:x\nSUMMARY:Planning\nDTSTART;TZID=Europe/Paris:20270310T090000\nDTEND;TZID=Europe/Paris:20270310T100000\nEND:VEVENT\n";
    private const string Task = "BEGIN:VTODO\nUID:x\nSUMMARY:Planning\nDUE;TZID=Europe/Paris:20270310T090000\nEND:VTODO\n";

    private static CalendarLoop.Result Run(string source, Action<PSTFile, MessageObject> fill) => CalendarLoop.Run(source, edit: (file, folder) =>
    {
        MessageObject item = folder.GetMessage(0);
        item.CreateSubnodeBTreeIfNotExist();
        AttachmentObject at = AttachmentObject.CreateNewAttachmentObject(file, item.SubnodeBTree);
        at.PC.SetInt32Property(PropertyID.PidTagAttachMethod, (int)AttachMethod.EmbeddedMessage);
        at.PC.SetStringProperty(PropertyID.PidTagDisplayName, "The plan");
        Note inner = Note.CreateAttachedNote(file, at);
        inner.PC.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.Note");
        inner.PC.SetStringProperty(PropertyID.PidTagSubject, "The plan");
        inner.PC.SetStringProperty(PropertyID.PidTagBody, "Bring the plan, Zoë.");
        inner.PC.SetStringProperty(PropertyID.PidTagSenderEmailAddress, "anna@example.com");
        inner.PC.SetStringProperty(PropertyID.PidTagInternetMessageId, "<plan@example.com>");
        fill(file, inner);
        inner.SaveChanges();
        at.StoreMessage(inner);
        at.SaveChanges(item.SubnodeBTree);
        item.AddAttachment(at);
        item.SaveChanges();
    });

    private static string? LineOf(CalendarLoop.Result back) => Assert.Single(back.Events).Lines.SingleOrDefault(l => Ics.NameOf(l) == "ATTACH");
    private static MimeMessage MailIn(string line) => MimeMessage.Load(new MemoryStream(Convert.FromBase64String(Ics.ValueOf(line))));

    [Theory]
    [InlineData(Event)]
    [InlineData(Task)]
    public void It_is_a_mail_in_the_calendar_file(string source)
    {
        CalendarLoop.Result back = Run(source, (_, _) => { });
        string line = LineOf(back)!;
        Assert.Contains(("FMTTYPE", "message/rfc822"), Ics.Parameters(line));
        Assert.Contains(("FILENAME", "The plan.eml"), Ics.Parameters(line));
        MimeMessage mail = MailIn(line);
        Assert.Equal(("The plan", "Bring the plan, Zoë.", "plan@example.com", "anna@example.com"), (mail.Subject, mail.TextBody?.Trim(), mail.MessageId, mail.From.Mailboxes.Single().Address));
        Assert.Equal(["calendar-attachment-inside"], back.Codes);
    }

    /// <summary>The check of the file makes it again and compares the bytes, so the boundaries must not be left to chance.</summary>
    [Fact]
    public void A_formatted_mail_is_the_same_each_time()
    {
        MimeMessage mail = MailIn(LineOf(Run(Event, (_, inner) => inner.PC.SetBytesProperty(PropertyID.PidTagHtml, "<p>Bring the plan</p>"u8.ToArray())))!);
        Assert.Contains("Bring the plan", mail.HtmlBody);
        Assert.IsAssignableFrom<Multipart>(mail.Body);
    }

    [Fact]
    public void What_is_missing_in_the_mail_is_said()
    {
        CalendarLoop.Result back = Run(Event, (file, mail) =>
        {
            mail.CreateSubnodeBTreeIfNotExist();
            AttachmentObject at = AttachmentObject.CreateNewAttachmentObject(file, mail.SubnodeBTree);
            at.PC.SetInt32Property(PropertyID.PidTagAttachMethod, (int)AttachMethod.ByValue);
            at.PC.SetStringProperty(PropertyID.PidTagAttachLongFilename, "gone.txt");
            at.SaveChanges(mail.SubnodeBTree);
            mail.AddAttachment(at);
        });
        Assert.Equal("The plan", MailIn(LineOf(back)!).Subject);
        Assert.Contains(back.Issues, i => i.Code == "calendar-attachment-omitted" && i.Text.Contains("a part of an attached email"));
    }

    /// <summary>With all its values, as when it is attached to a mail.</summary>
    [Theory]
    [InlineData("IPM.Contact", Event, "text/vcard", "The plan.vcf", "FN:The plan")]
    [InlineData("IPM.Task", Task, "text/calendar", "The plan.ics", "SUMMARY:The plan")]
    public void A_contact_or_a_task_is_a_file_of_its_own_kind(string kind, string source, string type, string name, string line)
    {
        CalendarLoop.Result back = Run(source, (_, item) =>
        {
            item.PC.SetStringProperty(PropertyID.PidTagMessageClass, kind);
            if (kind == "IPM.Contact") item.PC.SetStringProperty(PropertyID.PidTagDisplayName, "The plan");
        });
        string file = LineOf(back)!;
        Assert.Contains(("FMTTYPE", type), Ics.Parameters(file));
        Assert.Contains(("FILENAME", name), Ics.Parameters(file));
        string text = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(Ics.ValueOf(file)));
        Assert.Contains(line, text.Split("\r\n"));
        Assert.Contains("Zo\u00EB", text);
        Assert.Equal(["calendar-attachment-inside"], back.Codes);
    }

    /// <summary>The title, the text and the files have a place in a mail, as when the item is attached to a mail. The other values do not, and that is said.</summary>
    [Theory]
    [InlineData("IPM.StickyNote", Event)]
    [InlineData("IPM.Appointment", Event)]      // without a time
    [InlineData("IPM.DistList", Task)]
    public void Another_kind_of_item_has_its_title_and_text(string kind, string source)
    {
        CalendarLoop.Result back = Run(source, (_, item) => item.PC.SetStringProperty(PropertyID.PidTagMessageClass, kind));
        MimeMessage mail = MailIn(LineOf(back)!);
        Assert.Equal(("The plan", "Bring the plan, Zoë."), (mail.Subject, mail.TextBody?.Trim()));
        Assert.Contains(back.Issues, i => i.Code == "calendar-attachment-omitted" && i.Text.Contains("a part of an attached email or item"));
    }
}
