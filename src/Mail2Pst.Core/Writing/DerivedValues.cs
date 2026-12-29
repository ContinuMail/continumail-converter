// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Parsing.Mime;
using PSTFileFormat;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// Many values of a PST repeat another one or are the same for every item. <see cref="PstReadback"/> and <see cref="ItemReadback"/>
/// compare the others with what was converted. Here it is checked that these agree with them, and that there is no value that nobody knows.
/// </summary>
internal static class DerivedValues
{
    /// <summary>What no check compares, and why nothing is lost by that. Named as in <see cref="ItemReadback.Names"/>.</summary>
    internal static readonly IReadOnlyDictionary<string, string> NotCompared = new Dictionary<string, string>
    {
        ["0071"] = "made by chance for each item. That of a mail with a Thread-Index is compared",
        ["300B"] = "made by chance for each item and each person",
        ["0E08"] = "a size, counted by the writer", ["0E20"] = "a size, counted by the writer", ["6604"] = "a size, counted by the writer",
        ["3007"] = "the time of the conversion for mail, contacts and groups, because the source has none. That of tasks, appointments and files of a mail is compared",
        ["3008"] = "the time of the conversion for mail and groups, because the source has none. That of other items is compared",
        ["67F2"] = "the number of the row", ["67F3"] = "the version of the row",
    };

    // Compared by PstReadback, or below.
    private static readonly HashSet<string> OfMail =
    [
        "001A", "0037", "0070", "0E1D", "0080", "0081", "1046", "1000", "1009", "1013", "1016", "3FDE", "0042", "0064", "0065", "0C1A", "0C1E", "0C1F", "0039", "0E06", "0E02", "0E03", "0E04", "004F", "0050",
        "1035", "1042", "1039", "007D", "0017", "0026", "0036", "0023", "0029", "0015", "0E07", "0E17", "1080", "1081", "1090", "1091", "1095", "0E2B",
        Name(Models.BodyLayout.Property), Name(NullCharacters.Property), Name(KeptSource.Property), Name(Reverse.OriginalKey.Property), Name(MeetingWriter.Rest),
        "C8510", "C8530", "C85A4", "C85A0", "C85A1", "C8516", "C8517", "C8502", "C8560", "C8503", "T8101", "T8102", "T8104", "T8105", "T810F", "T811C", "S:Keywords",
        "S:" + PstWriter.ForwardedMarker, "S:" + PstWriter.ReplyMarker, "S:" + PstWriter.DraftMarker, "S:" + PstWriter.UnknownReadMarker, "S:" + PstWriter.PriorityMarker, "S:" + TagIdentity.PropertyName,
        "S:" + AuthorsMark.PropertyName, "S:" + AuthorsMark.ReplyName, "S:" + AuthorsMark.ShortenedName, "S:" + Reverse.FollowUpTime.PropertyName,
    ];
    private static readonly HashSet<string> OfPerson = ["0C15", "0FFE", "0FFF", "3001", "3002", "3003", "3900", "5FF6", "5FF7", "5FFD", "5FFF"];
    private static readonly HashSet<string> OfFile =
    [
        "3001", "3701", "3702", "3703", "3704", "3705", "3707", "3708", "3709", "370A", "370B", "370D", "370E", "3712", "3713", "3714", "371B", "7FF9", "7FFA", "7FFB", "7FFC", "7FFD", "7FFE", "7FFF",
        "S:" + AttachmentWriter.MadeUpName,
    ];

    private static string Name(PropertyID id) => $"{(ushort)id:X4}";
    internal static string Name(PropertyID id, IReadOnlyDictionary<ushort, string> names) => (ushort)id >= 0x8000 ? names.GetValueOrDefault((ushort)id, Name(id)) : Name(id);

    /// <summary>The value of this mail that contradicts another one or that is not known. Null when there is none.</summary>
    /// <param name="compared">Other values that PstReadback compares.</param>
    internal static string? WrongInMail(MessageObject mail, IReadOnlyDictionary<ushort, string> names, IReadOnlySet<string> compared)
    {
        PropertyContext pc = mail.PC;
        string? Text(int id) => pc.GetStringProperty((PropertyID)id);
        int? Number(int id) => pc.GetInt32Property((PropertyID)id);
        bool meeting = Text(0x001A)?.StartsWith(Parsing.Mime.MeetingForm.Prefix, StringComparison.Ordinal) == true;
        double? done = null; bool? isDone = null; bool open = false;
        foreach (PropertyContextRecord record in pc.GetAllProperties())
        {
            string key = Name(record.wPropId, names);
            if (key == "C8510") open = (int)record.dwValueHnid == 369;
            if (key == "T8102") done = pc.GetFloat64Property(record.wPropId);
            if (key == "T811C") isDone = pc.GetBooleanProperty(record.wPropId);
            // MeetingWriter compares everything about a meeting.
            if (!OfMail.Contains(key) && !compared.Contains(key) && !NotCompared.ContainsKey(key) && !(meeting && ((ushort)record.wPropId >= 0x8000 || MeetingWriter.IsOwn(record.wPropId)))) return key;
        }
        if (!compared.Contains("T8102") && done != (isDone is { } yes ? yes ? 1 : 0 : null)) return "T8102";
        // Two letters before the subject say how long its "Re:" is, MS-PST 2.5.3.1.1.1.
        if (Text(0x0037) is not ['\u0001', var prefix, ..] subject || prefix == 0 || subject.Length < prefix + 1 || Text(0x0E1D) != subject[(prefix + 1)..]) return "0E1D";
        if (!open || Number(0x1080) is null) return open ? "1080" : "C8510";
        if (Number(0x0026) != Number(0x0017) - 1) return "0026";
        if (Number(0x0E17) != 0) return "0E17";
        if ((Number(0x0E07) & ~(1 | 8)) != (mail.AttachmentCount > 0 ? 16 : 0)) return "0E07";
        foreach (var (kind, address) in new[] { (0x0064, 0x0065), (0x0C1E, 0x0C1F) })
            if (Text(kind) != (Text(address) is null ? null : "SMTP")) return Name((PropertyID)kind);
        return WrongInPeople(mail, names, 1) ?? WrongInFiles(mail, names, mail: true);
    }

    /// <param name="flags">What PidTagRecipientFlags must be. Null when it is compared by itself.</param>
    internal static string? WrongInPeople(MessageObject item, IReadOnlyDictionary<ushort, string> names, int? flags = null)
    {
        var shown = new Dictionary<int, List<string>>();
        if (item.RecipientCount > 0)
        {
            RecipientsTable table = item.RecipientsTable;
            for (int row = 0; row < item.RecipientCount; row++)
            {
                foreach (TableColumnDescriptor column in table.Columns)
                    if (Name(column.PropertyID, names) is var key && !OfPerson.Contains(key) && !NotCompared.ContainsKey(key) && table.IsCellInUse(row, column.PropertyID, column.PropertyType)) return "person " + key;
                string name = table.GetStringProperty(row, PropertyID.PidTagDisplayName) ?? "", address = table.GetStringProperty(row, PropertyID.PidTagEmailAddress) ?? "";
                int? Number(int id) => table.GetInt32Property(row, (PropertyID)id);
                if (table.GetStringProperty(row, (PropertyID)0x3002) != "SMTP" || (table.GetStringProperty(row, (PropertyID)0x5FF6) ?? "") != name || (Number(0x0FFE), Number(0x3900)) != (6, 0)
                    || (flags is { } right ? Number(0x5FFD) != right : (Number(0x5FFD) & 1) != 1)) return "person";
                // Outlook sends to this one, whatever the row says beside it.
                foreach (int entry in new[] { 0x0FFF, 0x5FF7 })
                    if (ItemReadback.OneOff(table.GetBytesProperty(row, (PropertyID)entry)) != $"{name}|SMTP|{address}") return "person " + Name((PropertyID)entry);
                if (((Number(0x5FFD) ?? 0) & (int)RecipientFlags.ExceptionalDeleted) == 0) (shown.TryGetValue(Number(0x0C15) ?? 0, out var list) ? list : shown[Number(0x0C15) ?? 0] = []).Add(name);
            }
        }
        foreach (var (kind, line) in new[] { (1, 0x0E04), (2, 0x0E03), (3, 0x0E02) })
            if ((item.PC.GetStringProperty((PropertyID)line) ?? "") != string.Join("; ", (shown.GetValueOrDefault(kind) ?? []).SkipWhile(n => n.Length == 0))) return Name((PropertyID)line);
        return null;
    }

    /// <param name="mail">The name shown, the place and the kind are compared by PstReadback.</param>
    internal static string? WrongInFiles(MessageObject item, IReadOnlyDictionary<ushort, string> names, bool mail = false)
    {
        for (int i = 0; i < item.AttachmentCount; i++)
        {
            PropertyContext pc = item.GetAttachmentObject(i).PC;
            foreach (PropertyContextRecord record in pc.GetAllProperties())
                if (Name(record.wPropId, names) is var key && !OfFile.Contains(key) && !NotCompared.ContainsKey(key)) return "file " + key;
            int? method = pc.GetInt32Property(PropertyID.PidTagAttachMethod);
            if (!mail && pc.GetInt32Property(PropertyID.PidTagRenderingPosition) != -1) return "file 370B";
            if (method is (int)AttachMethod.EmbeddedMessage or (int)AttachMethod.Storage) continue;
            // Windows chooses the program by the first, and old programs show the second.
            string? name = pc.GetStringProperty(PropertyID.PidTagAttachLongFilename);
            if ((pc.GetStringProperty(PropertyID.PidTagAttachExtension) ?? "") != (Path.GetExtension(name) ?? "")) return "file 3703";
            if (pc.GetStringProperty(PropertyID.PidTagAttachFilename) != name) return "file 3704";
            if (!mail && pc.GetStringProperty(PropertyID.PidTagDisplayName) != name) return "file 3001";
            if (pc.GetBooleanProperty(PropertyID.PidTagAttachmentContactPhoto) == true && (method != (int)AttachMethod.ByValue || pc.GetBooleanProperty(PropertyID.PidTagAttachmentHidden) != false)) return "file 7FFE";
        }
        return null;
    }
}
