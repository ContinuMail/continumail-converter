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
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;
using RecurrenceFrequency = Mail2Pst.Core.Models.RecurrenceFrequency;

namespace Mail2Pst.Core.Tests.Writing;

/// <summary>Takes away or changes every value of an item in the finished PST, also those of its people, files and changed dates. The check has to see it each time.</summary>
public class DerivedValuesTests
{
    private static readonly DateTime Start = new(2027, 6, 10, 8, 0, 0, DateTimeKind.Utc);

    private static AppointmentAttendee Person(string name, AttendeeKind kind = AttendeeKind.Required, AttendeeResponse answer = AttendeeResponse.Accepted) =>
        new() { DisplayName = name, Email = name.ToLowerInvariant() + "@example.com", Kind = kind, Response = answer };

    private static CalendarAttachment File(string name) => new(CalendarAttachmentKind.InlineBytes, name, "text/plain", [1, 2], null, null);

    private static AppointmentRecord Series() => new()
    {
        Subject = "Series", StartUtc = Start, EndUtc = Start.AddHours(1), Organizer = Person("Ann"), Attendees = [Person("Bo"), Person("Cy", AttendeeKind.Optional)], WasSent = true, Attachments = [File("all.txt")],
        TimeZone = TimeZoneInfo.Utc, OriginatingTimeZoneId = "UTC", CreatedUtc = Start.AddDays(-9), ModifiedUtc = Start.AddDays(-8),
        Recurrence = new() { Frequency = RecurrenceFrequency.Daily, Interval = 1, EndKind = RecurrenceEndKind.Count, Count = 5, LastDay = Start.Date.AddDays(4), FirstStartUtc = Start, FirstStartLocal = Start },
        Exceptions =
        [
            new() { OriginalInstance = new(Start.AddDays(2), Start.AddDays(2), "UTC", false), NewStartUtc = Start.AddDays(2).AddHours(1), NewEndUtc = Start.AddDays(2).AddHours(3), Subject = "Other", Location = "There", Body = "x", BodyHtml = "<b>x</b>", BusyStatus = 3, Importance = 2,
                    ReminderSet = true, ReminderMinutesBefore = 20, Sequence = 2, HasFiles = true, Attachments = [File("own.txt")], Attendees = [Person("Bo", answer: AttendeeResponse.Declined), Person("Di")] },
        ],
    };

    private static MailMessage Mail(string text)
    {
        string path = Path.GetTempFileName();
        try
        {
            System.IO.File.WriteAllText(path, "From - Tue Mar 05 10:00:00 2024\n" + text);
            return Assert.Single(new MboxParser().Parse(path).ToList()).Message!;
        }
        finally { System.IO.File.Delete(path); }
    }

    private const string From = "From: Anna Example <anna@example.com>\nTo: Bo Example <bo@example.org>\nCc: cy@example.org\nReply-To: Desk <desk@example.com>\nMessage-ID: <m@example.com>\nDate: Tue, 5 Mar 2024 10:00:00 +0100\n";

    private static object Item(string kind)
    {
        switch (kind)
        {
            case "series": return Series();
            case "contact": return new ContactRecord { DisplayName = "Ann", Emails = { "ann@example.com" }, ModifiedUtc = Start, Photo = new() { Bytes = [0xFF, 0xD8, 3] } };
            case "meeting":
                return Mail(From + "Subject: Invitation: Budget\nMIME-Version: 1.0\nContent-Type: multipart/alternative; boundary=a\n\n--a\nContent-Type: text/plain\n\nCome.\n--a\nContent-Type: text/calendar; charset=utf-8; method=REQUEST\n\n" +
                    "BEGIN:VCALENDAR\nVERSION:2.0\nMETHOD:REQUEST\nBEGIN:VEVENT\nUID:u@example.com\nDTSTAMP:20240305T090000Z\nDTSTART:20240312T130000Z\nDTEND:20240312T140000Z\nSEQUENCE:3\nSUMMARY:Budget\nPRIORITY:1\nLOCATION:Room\nORGANIZER;CN=Anna Example:mailto:anna@example.com\n" +
                    "ATTENDEE;PARTSTAT=TENTATIVE;RSVP=TRUE:mailto:bo@example.org\nATTENDEE;ROLE=OPT-PARTICIPANT;RSVP=TRUE:mailto:cy@example.org\nEND:VEVENT\nEND:VCALENDAR\n--a--\n");
            default:
                MailMessage mail = Mail(From + "Subject: Re: Plan\nImportance: high\nMIME-Version: 1.0\nContent-Type: multipart/mixed; boundary=a\n\n--a\nContent-Type: text/plain\n\nHello\n--a\nContent-Type: text/plain; name=note.txt\nContent-Disposition: attachment; filename=note.txt\n\nnote\n" +
                    "--a\nContent-Type: message/rfc822\n\n" + From + "Subject: Fwd: Inner\nContent-Type: text/plain\n\nInside\n--a--\n");
                mail.FollowUp = new FollowUpFlag(FollowUpFlag.Finished, 0, "Follow up", null, null, null, Start.Date, null, null, null) { ToDo = true };
                return mail;
        }
    }

    private readonly record struct Place(string Name, Func<MessageObject, MessageObject> Item, int File, int Row);

    // The item, its files and people, and the same of an item inside.
    private static IEnumerable<Place> Places(MessageObject item, string name, Func<MessageObject, MessageObject> to)
    {
        yield return new(name, to, -1, -1);
        for (int row = 0; row < item.RecipientCount; row++) yield return new($"{name} person {row}", to, -1, row);
        for (int i = 0; i < item.AttachmentCount; i++)
        {
            int at = i;
            yield return new($"{name} file {i}", to, i, -1);
            if (item.GetAttachmentObject(i) is var file && file.PC.GetInt32Property(PropertyID.PidTagAttachMethod) == 5)
                foreach (Place inner in Places(file.OpenMessage(), $"{name} item in file {i}", m => to(m).GetAttachmentObject(at).OpenMessage()).ToList()) yield return inner;
        }
    }

    private static T Open<T>(string path, bool write, Func<PSTFile, MessageObject, T> look)
    {
        var file = new PSTFile(path, write ? FileAccess.ReadWrite : FileAccess.Read, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            if (write) file.BeginSavingChanges();
            T result = look(file, file.TopOfPersonalFolders.FindChildFolder("Items").GetMessage(0));
            if (write) file.EndSavingChanges();
            return result;
        }
        finally { file.CloseFile(); }
    }

    private static bool Change(PropertyContext pc, PropertyID id, bool gone)
    {
        PropertyContextRecord record = pc.GetRecordByPropertyID(id);
        if (gone) { pc.RemoveProperty(id); return true; }
        switch (record.wPropType)
        {
            case PropertyTypeName.PtypString: pc.SetStringProperty(id, pc.GetStringProperty(id) + "x"); return true;
            case PropertyTypeName.PtypInteger32: pc.SetInt32Property(id, pc.GetInt32Property(id)!.Value ^ 4); return true;
            case PropertyTypeName.PtypBoolean: pc.SetBooleanProperty(id, !pc.GetBooleanProperty(id)!.Value); return true;
            case PropertyTypeName.PtypTime: pc.SetDateTimeProperty(id, pc.GetDateTimeProperty(id)!.Value.AddDays(1)); return true;
            case PropertyTypeName.PtypBinary when pc.GetBytesProperty(id) is { } data: if (data.Length == 0) data = new byte[11]; data[Math.Min(10, data.Length - 1)] ^= 64; pc.SetBytesProperty(id, data); return true;
            default: return false;
        }
    }

    private static bool Change(TableContext table, int row, TableColumnDescriptor column, bool gone)
    {
        if (!table.IsCellInUse(row, column.PropertyID, column.PropertyType)) return false;
        if (gone) { table.RemoveProperty(row, column.PropertyID, column.PropertyType); return true; }
        switch (column.PropertyType)
        {
            case PropertyTypeName.PtypString: table.SetStringProperty(row, column.PropertyID, table.GetStringProperty(row, column.PropertyID) + "x"); return true;
            case PropertyTypeName.PtypInteger32: table.SetInt32Property(row, column.PropertyID, table.GetInt32Property(row, column.PropertyID)!.Value ^ 4); return true;
            case PropertyTypeName.PtypBinary when table.GetBytesProperty(row, column.PropertyID) is { Length: > 5 } data: data[^5] ^= 1; table.SetBytesProperty(row, column.PropertyID, data); return true;
            default: return false;
        }
    }

    [Theory]
    [InlineData("mail")] [InlineData("meeting")] [InlineData("series")] [InlineData("contact")]
    public void Every_value_is_compared_or_named(string kind)
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            object item = Item(kind);
            var writer = new PstWriter();
            string path = Assert.Single(writer.WritePlan(new PstOutputPlan { Name = "A" }, item is MailMessage m ? [new() { TargetFolderPath = ["Items"], Message = m }] : [], item is ContactRecord c ? [new() { TargetFolderPath = ["Items"], Contact = c }] : [], [], [], [],
                item is AppointmentRecord a ? [new() { TargetFolderPath = ["Items"], Appointment = a }] : [], [], dir, new ConversionReport()));
            bool Seen(string file)
            {
                var report = new ConversionReport();
                try { PstReadback.Compare([file], writer.Expected, report, default); } catch (Exception ex) when (ex is not Xunit.Sdk.XunitException) { return true; }
                return report.Issues.Any(i => i.Code == "readback-mismatch");
            }
            Assert.False(Seen(path));

            List<(Place Place, int At, string Key)> values = Open(path, false, (file, stored) =>
            {
                Dictionary<ushort, string> names = ItemReadback.Names(file);
                return Places(stored, "item", x => x).SelectMany(p =>
                {
                    MessageObject owner = p.Item(stored);
                    IEnumerable<PropertyID> ids = p.Row >= 0 ? owner.RecipientsTable.Columns.Select(x => x.PropertyID) : (p.File >= 0 ? owner.GetAttachmentObject(p.File).PC : owner.PC).GetAllProperties().Select(r => r.wPropId);
                    return ids.Select((id, at) => (p, at, DerivedValues.Name(id, names)));
                }).ToList();
            });
            Assert.True(values.Count > 20);
            if (kind != "contact") Assert.Contains(values, v => v.Place.Name.Contains("item in file") || kind == "meeting");

            var unseen = new List<string>();
            string copy = Path.Combine(dir, "copy.pst");
            foreach (var (place, at, key) in values.Where(v => !DerivedValues.NotCompared.ContainsKey(v.Key)))
                foreach (bool gone in new[] { true, false })
                {
                    if (key == "P8233" && !gone) continue;   // the old form of the zone: what counts in it is compared, and UTC has no change of the clock
                    System.IO.File.Copy(path, copy, true);
                    bool changed = Open(copy, true, (_, stored) =>
                    {
                        // From the outside to the inside, and saved the other way.
                        MessageObject owner = place.Item(stored);
                        AttachmentObject? file = place.File >= 0 ? owner.GetAttachmentObject(place.File) : null;
                        bool done = place.Row >= 0 ? Change(owner.RecipientsTable, place.Row, owner.RecipientsTable.Columns[at], gone) : Change((file?.PC ?? owner.PC), (file?.PC ?? owner.PC).GetAllProperties()[at].wPropId, gone);
                        if (!done) return false;
                        file?.SaveChanges(owner.SubnodeBTree);
                        if (place.Name.StartsWith("item in", StringComparison.Ordinal) || place.Name.Contains(" item in file ")) { Inner(stored, owner, place.Name); return true; }
                        owner.SourceModified = owner.PC.GetDateTimeProperty(PropertyID.PidTagLastModificationTime) is { } time ? time : null;
                        owner.SaveChanges();
                        return true;
                    });
                    if (changed && !Seen(copy)) unseen.Add($"{place.Name}: {key} {(gone ? "missing" : "changed")}");
                }
            Assert.True(unseen.Count == 0, $"{unseen.Count}: " + string.Join(", ", unseen));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Odd_names_are_no_contradiction()
    {
        string[] names = ["", " ", "a", "a.", ".x", "a;b", "a|b", "a\0b", "a\u0001b", "\uD83D\uDE00", "a/b.txt", "a.b.txt ", "Re: x", "\u0001\u0001", new string('n', 3000) + ".txt"];
        var mails = names.SelectMany(n => new[] { true, false }.Select(empty => new MailMessage
        {
            Subject = n, TextBody = n, From = new() { Name = n, Email = empty ? "" : n + "@example.com" }, To = { new() { Name = n, Email = empty ? "" : n + "@example.com" }, new() { Email = n } }, Cc = { new() { Name = n, Email = n } }, ReplyTo = { new() { Name = n, Email = "a@example.com" } },
            IsDraft = empty, Attachments = { new() { FileName = n, MimeType = "text/plain", NameMadeUp = empty, Content = AttachmentContent.FromBytes([1]) } },
        })).ToList();
        // A calendar is read as UTF-8 and has no such characters.
        var visits = names.Where(n => n.Length > 0 && !n.Any(c => c < ' ')).Select(n =>
        {
            AppointmentRecord a = Series();
            (a.Subject, a.Organizer, a.Attendees, a.Attachments, a.Exceptions[0].Subject) = (n, new() { DisplayName = n, Email = n }, [new() { DisplayName = n, Email = n + "@example.com" }, new() { DisplayName = n }], [File(n)], n[..Math.Min(n.Length, 2_000)]);     // a longer one is no date of a series (SeriesSize)
            (a.Exceptions[0].Attendees, a.Exceptions[0].Attachments) = ([new() { DisplayName = n, Email = "x" + n }], [File(n)]);
            return a;
        }).ToList();
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var writer = new PstWriter(); var report = new ConversionReport();
            var files = writer.WritePlan(new PstOutputPlan { Name = "A" }, mails.Select(m => new PlannedMessage { TargetFolderPath = ["Mail"], Message = m }).ToArray(), [], [], [], [], visits.Select(a => new PlannedAppointment { TargetFolderPath = ["Items"], Appointment = a }).ToList(), [], dir, report);
            Assert.Equal(mails.Count + visits.Count, writer.Expected.Count);
            PstReadback.Compare(files, writer.Expected, report, default);
            Assert.DoesNotContain(report.Issues, i => i.Code == "readback-mismatch");
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void Inner(MessageObject outer, MessageObject inner, string name)
    {
        int at = int.Parse(name[(name.IndexOf("file ", StringComparison.Ordinal) + 5)..].Split(' ')[0]);
        AttachmentObject holder = outer.GetAttachmentObject(at);
        inner.SourceModified = inner.PC.GetDateTimeProperty(PropertyID.PidTagLastModificationTime);
        inner.Holder = holder.SubnodeBTree;
        inner.SaveChanges();
        holder.StoreMessage(inner);
        holder.SaveChanges(outer.SubnodeBTree);
        outer.SourceModified = outer.PC.GetDateTimeProperty(PropertyID.PidTagLastModificationTime);
        outer.SaveChanges();
    }
}
