// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mail2Pst.Core.Parsing.Mime;
using PSTFileFormat;

namespace Mail2Pst.Core.Writing;

/// <summary>Writes what Outlook 16 itself stores for an invitation, a cancellation or an answer.</summary>
internal static class MeetingWriter
{
    /// <summary>Proves that the meeting is still the one of the calendar text in the note about the arrangement.</summary>
    internal const string Mark = "ContinuMailMeeting";

    /// <summary>What the calendar text says and Outlook has no field for: the ID and the subject it belongs to, the title, and lines.</summary>
    internal const PropertyID Rest = (PropertyID)0x6612;     // private to the store, because it can have another title than the one shown

    private static string? RestOf(MessageObject note) => note.PC.GetStringProperty(Rest);
    private static string SubjectOf(MessageObject note) => note.PC.GetStringProperty((PropertyID)0x0037) is { } text ? text is ['\u0001', _, ..] ? text[2..] : text : "";

    /// <summary>The title counts as long as the subject is the same. Nothing counts for another meeting.</summary>
    internal static (string? Title, string[] Lines) RestOf(MessageObject note, byte[]? id)
    {
        try
        {
            if (RestOf(note) is { } text && id is not null && System.Text.Json.JsonSerializer.Deserialize<string[]>(text) is [var meeting, var subject, var title, .. var lines] && meeting == Convert.ToHexString(id))
                return (subject == SubjectOf(note) ? title : null, lines);
        }
        catch (System.Text.Json.JsonException) { }
        return (null, []);
    }

    private static readonly (int Id, Guid Set, bool Marked)[] Places =
    [
        (0x820D, PropertySetGuid.PSETID_Appointment, true), (0x820E, PropertySetGuid.PSETID_Appointment, true), (0x8208, PropertySetGuid.PSETID_Appointment, true),
        (0x8201, PropertySetGuid.PSETID_Appointment, true), (0x8215, PropertySetGuid.PSETID_Appointment, true), (0x8223, PropertySetGuid.PSETID_Appointment, true),
        (0x8216, PropertySetGuid.PSETID_Appointment, true), (0x8217, PropertySetGuid.PSETID_Appointment, true), (0x8224, PropertySetGuid.PSETID_Appointment, true),
        (0x8250, PropertySetGuid.PSETID_Appointment, true), (0x8251, PropertySetGuid.PSETID_Appointment, true), (0x8257, PropertySetGuid.PSETID_Appointment, true),
        (0x0003, PropertySetGuid.PSETID_Meeting, true), (0x0023, PropertySetGuid.PSETID_Meeting, true), (0x001A, PropertySetGuid.PSETID_Meeting, true), (0x0001, PropertySetGuid.PSETID_Meeting, true), (0x0002, PropertySetGuid.PSETID_Meeting, true),
        (0x825E, PropertySetGuid.PSETID_Appointment, true), (0x825F, PropertySetGuid.PSETID_Appointment, true),
        // Outlook changes these when the invitation is answered. The invitation is still the same.
        (0x8205, PropertySetGuid.PSETID_Appointment, false), (0x8218, PropertySetGuid.PSETID_Appointment, false),
    ];

    /// <summary>What the text gives by itself, without the values beside it.</summary>
    internal static List<MeetingValue> FromText(MeetingForm form)
    {
        Guid own = PropertySetGuid.PSETID_Appointment, shared = PropertySetGuid.PSETID_Meeting;
        var values = new List<MeetingValue>
        {
            MeetingValue.Of(Guid.Empty, 0x0060, form.Start), MeetingValue.Of(Guid.Empty, 0x0061, form.End),
            MeetingValue.Of(own, 0x820D, form.Start), MeetingValue.Of(own, 0x820E, form.End), MeetingValue.Of(own, 0x8213, form.WholeDays ? AppointmentWriter.LengthOf(form.Start, form.End, true) : (int)(form.End - form.Start).TotalMinutes),
            MeetingValue.Of(own, 0x8201, form.Sequence), MeetingValue.Of(own, 0x8217, form.StateFlags), MeetingValue.Of(own, 0x8205, form.Busy), MeetingValue.Of(own, 0x8218, form.Response),
            MeetingValue.Of(own, 0x8215, form.WholeDays), MeetingValue.Of(own, 0x8223, form.Repeats), MeetingValue.Of(own, 0x8229, true),
            MeetingValue.Of(shared, 0x0003, form.GlobalId), MeetingValue.Of(shared, 0x0023, Calendar.GlobalObjectIdCodec.ToCleanGlobalObjectId(form.GlobalId)),
            MeetingValue.Of(shared, 0x0005, form.Original is not null || form.Repeats), MeetingValue.Of(shared, 0x000A, form.Original is not null),
            MeetingValue.Of(shared, form.IsAnswer ? 0x0001 : 0x001A, form.Stamp),   // when the guest, or the organiser, wrote it
        };
        if (form.Location.Length > 0) values.AddRange([MeetingValue.Of(own, 0x8208, form.Location), MeetingValue.Of(shared, 0x0002, form.Location)]);
        if (form.Original is { } original) values.Add(MeetingValue.Of(own, 0x8228, original));
        if (form.Proposed is { } other)
            values.AddRange([MeetingValue.Of(own, 0x8257, true), MeetingValue.Of(own, 0x8250, other.Start), MeetingValue.Of(own, 0x8251, other.End), MeetingValue.Of(own, 0x8256, (int)(other.End - other.Start).TotalMinutes)]);
        if (form.Clocks is var (from, to)) values.AddRange([MeetingValue.Of(own, 0x825E, from.Data()), MeetingValue.Of(own, 0x825F, to.Data())]);
        if (form.Pattern is { } series) values.AddRange(series.Values());
        if (form.Reminder is { } before)
        {
            Guid common = PropertySetGuid.PSETID_Common;
            values.AddRange([MeetingValue.Of(common, 0x8501, before), MeetingValue.Of(common, 0x8502, form.Start), MeetingValue.Of(common, 0x8503, true), MeetingValue.Of(common, 0x8560, form.Start.AddMinutes(-before))]);
        }
        if (form.IntendedBusy is { } busy) values.Add(MeetingValue.Of(own, 0x8224, busy));
        return values;
    }

    /// <summary>All that the PST must have about the meeting.</summary>
    internal static List<MeetingValue> All(MeetingForm form)
    {
        var values = FromText(form).ToDictionary(v => v.Key);
        foreach (MeetingValue value in form.Beside) values[value.Key] = value;
        return [.. values.Values.Where(v => v.Type != 0)];
    }

    /// <summary>Of a meeting, and compared as a part of it.</summary>
    internal static bool IsOwn(PropertyID id) => (int)id is 0x0060 or 0x0061 or 0x0062 or 0x0063 or 0x0C17 || MeetingValue.IsReader(Guid.Empty, (int)id);

    /// <summary>What the calendar text says and Outlook has no field for.</summary>
    internal static string? RestOf(MeetingForm form, string subject) => form.Title == subject && form.Kept.Count == 0 ? null
        : System.Text.Json.JsonSerializer.Serialize<string[]>([Convert.ToHexString(form.GlobalId), subject, form.Title, .. form.Kept]);

    internal static void Write(PSTFile file, Note note, MeetingForm form)
    {
        PropertyContext pc = note.PC;
        pc.SetBooleanProperty((PropertyID)0x0063, form.Asks);
        pc.SetBooleanProperty((PropertyID)0x0C17, form.Asks);
        if (form.Owner is { } owner) pc.SetInt32Property((PropertyID)0x0062, owner);
        foreach (MeetingValue value in All(form)) value.Write(file, pc);
        if (RestOf(form, SubjectOf(note)) is { } rest) pc.SetStringProperty(Rest, rest);
        pc.SetStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, Mark), MarkOf(note) + AllOf(note) + Text(MeetingValue.ReminderOf(note)));
    }

    internal static bool Fits(MessageObject note) => MarkIn(note) is { Length: >= 128 } mark && mark[..64] == MarkOf(note) && ReminderIn(note) == mark[128..];

    /// <summary>The import wrote the subject as it came. Only Outlook itself puts the title of the meeting there.</summary>
    internal static bool IsImported(MessageObject note) => MarkIn(note) is not null;

    /// <summary>Outlook has nothing about the meeting that the import did not take from the calendar text.</summary>
    internal static bool Unchanged(MessageObject note) => Fits(note) && MarkIn(note)![64..128] == AllOf(note);

    /// <summary>The reminder that counts for the text: one that was closed is still in the invitation.</summary>
    internal static string ReminderIn(MessageObject note) => MeetingValue.ReminderOf(note) is { } minutes ? Text(minutes) : MarkIn(note) is { Length: >= 128 } mark ? mark[128..] : "";

    private static string? MarkIn(MessageObject note) => PropertyNameToIDMap.ResolveStringNamedProperty(note.File, 2, Mark) is { } id ? note.PC.GetStringProperty((PropertyID)id) : null;

    private static string AllOf(MessageObject note) => MeetingValue.AllOf(note) is { } all ? Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(MeetingValue.Text(all.Where(v => v.Set != PropertySetGuid.PSETID_Common))))) : new string('0', 64);

    private static string MarkOf(MessageObject note)
    {
        PropertyContext pc = note.PC;
        var all = new List<string?> { Values(note, marked: true), pc.GetBooleanProperty((PropertyID)0x0063) == true ? "asks" : "", pc.GetBooleanProperty((PropertyID)0x0C17) == true ? "asks" : "" };
        foreach (int id in new[] { 0x001A, 0x0037, 0x0042, 0x0065, 0x0C1A, 0x0C1F, 0x1035, 0x007D }) all.Add(pc.GetStringProperty((PropertyID)id));
        if (note.RecipientCount > 0)
        {
            var table = note.RecipientsTable;
            // Outlook can sort them in another way.
            all.AddRange(Enumerable.Range(0, note.RecipientCount).Select(r => $"{table.GetInt32Property(r, PropertyID.PidTagRecipientType)} {table.GetStringProperty(r, PropertyID.PidTagEmailAddress)} {table.GetStringProperty(r, PropertyID.PidTagDisplayName)}{(table.ContainsPropertyColumn((PropertyID)0x5FFD, PropertyTypeName.PtypInteger32) && ((table.GetInt32Property(r, (PropertyID)0x5FFD) ?? 0) & 2) != 0 ? " organiser" : "")}{(table.ContainsPropertyColumn(PropertyID.PidTagRecipientTrackStatus, PropertyTypeName.PtypInteger32) && table.GetInt32Property(r, PropertyID.PidTagRecipientTrackStatus) is { } said and not 0 ? $" {said}" : "")}").Order(StringComparer.Ordinal));
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(System.Text.Json.JsonSerializer.Serialize(all))));
    }

    /// <summary>The meeting as it is in the PST.</summary>
    internal static string Values(MessageObject note, bool marked = false) => string.Join('|', Places.Where(p => p.Marked || !marked).Select(p =>
    {
        if (note.File.NameToIDMap.GetIDFromName(new PropertyName((PropertyLongID)p.Id, p.Set)) is not { } id || note.PC.GetRecordByPropertyID(id) is not { } record) return "";
        return record.wPropType switch
        {
            PropertyTypeName.PtypInteger32 => Text(note.PC.GetInt32Property(id)),
            PropertyTypeName.PtypBoolean => note.PC.GetBooleanProperty(id) == true ? "yes" : "no",
            PropertyTypeName.PtypTime => Text(note.PC.GetDateTimeProperty(id)?.Ticks),
            PropertyTypeName.PtypBinary => Convert.ToHexString(note.PC.GetBytesProperty(id) ?? []),
            _ => System.Text.Json.JsonSerializer.Serialize(note.PC.GetStringProperty(id)),
        };
    }));

    private static string Text(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";
}
