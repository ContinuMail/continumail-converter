// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Writing;
using MimeKit;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse;

/// <summary>
/// What Outlook shows with a mail, and Thunderbird has no place for. The export puts it into a field that no program shows
/// (<see cref="OutlookValueField"/>), and the import puts it back.
/// </summary>
/// <param name="Values">As they are in the PST.</param>
/// <param name="Omitted">The kinds of those that cannot be written, never the values themselves.</param>
internal sealed record OutlookOnlyValues(IReadOnlyList<MeetingValue> Values, IReadOnlyList<string> Omitted)
{
    private const int OwnButton = 4;     // MS-OXOMSG 2.2.1.74.2. The others are Reply, Forward and such, which every mail can have
    internal const int Buttons = 0x8520, Answer = 0x8524, Fields = 0x8540, Deferred = 0x000F, DeliveryReceipt = 0x0023;
    // Outlook 16 writes the time a second time, and two requests for an answer with voting buttons. The number and the unit say the time as "in 3 days" (MS-OXOMSG 2.2.3).
    private const int SendTime = 0x3FEF;
    /// <summary>The time of delivery, when the last server says another one. Thunderbird shows that of the server.</summary>
    internal const int Delivered = 0x0E06;
    private static readonly int[] SendIn = [0x3FEB, 0x3FEC], Asks = [0x0063, 0x0C17];

    private static readonly (int Id, string What)[] Common =
    [
        (Answer, "answer to a vote"), (0x8539, "companies"), (0x853A, "contacts"), (0x8535, "billing information"), (0x8534, "mileage"),
    ];
    // Number, key and names of the contacts themselves. They are of one store and mean nothing in another.
    private static readonly int[] Links = [0x8585, 0x8584];

    // The follow-up flag. Only an attached mail has it here: the one of a mail in a folder is a task in the calendar file.
    private const int Status = 0x1090, Colour = 0x1095, ToDo = 0x0E2B, Rings = 0x8503, Title = 0x85A4;
    private static readonly int[] FlagOwn = [Status, 0x1091, Colour, ToDo], FlagCommon = [0x8530, 0x8502, Rings, 0x8560, 0x8516, 0x8517, Title, 0x85A0, 0x85A1], FlagTask = [0x8101, 0x8102, 0x811C, 0x810F, 0x8104, 0x8105];

    internal static bool IsFlag(MeetingValue value) => value.Name is { } name ? value.Set == PropertySetGuid.PS_PUBLIC_STRINGS && name == FollowUpTime.PropertyName
        : (value.Set == Guid.Empty ? FlagOwn : value.Set == PropertySetGuid.PSETID_Common ? FlagCommon : value.Set == PropertySetGuid.PSETID_Task ? FlagTask : []).Contains(value.Id);

    /// <summary>Whether these values say that the mail has the mark that Thunderbird shows as a star.</summary>
    internal static bool IsStarred(IEnumerable<MeetingValue> values) => values.Any(v => v.Set == Guid.Empty && v.Id == Status && v.Data.Length >= 4 && BitConverter.ToInt32(v.Data) == FollowUpFlag.Flagged);

    /// <param name="attached">Whether the mail is attached to another one.</param>
    internal static OutlookOnlyValues Of(MessageObject note, bool draft, bool attached)
    {
        PropertyContext pc = note.PC;
        PropertyID? Id(int id) => note.File.NameToIDMap.GetIDFromName(new PropertyName((PropertyLongID)id, PropertySetGuid.PSETID_Common));
        PropertyContextRecord? Record(PropertyID? id) => id is { } known ? pc.GetRecordByPropertyID(known) : null;
        // Zeros only, or nothing: an empty text, or a list of none.
        bool Says(PropertyID? id) => Record(id) is { } record && (!record.IsExternal || (pc.GetExternalRecordData(record) ?? []).AsSpan().ContainsAnyExcept((byte)0));

        var values = new List<MeetingValue>();
        var omitted = new List<string>();
        void Take(PropertyID id, Guid set, int number, string? name, string what)
        {
            if (Record(id) is not { } record) return;
            if (MeetingValue.DataOf(pc, record) is { } data) values.Add(new(set, number, name, MeetingValue.TypeOf(record), data));
            else if (!omitted.Contains(what)) omitted.Add(what);
        }
        void Named(int id, string what) => Take(Id(id)!.Value, PropertySetGuid.PSETID_Common, id, null, what);

        if (Record(Id(Buttons)) is not null && HasButtons(pc.GetBytesProperty(Id(Buttons)!.Value) ?? [])) Named(Buttons, "voting buttons");
        foreach (var (id, what) in Common) if (Says(Id(id))) Named(id, what);
        if (Links.Any(id => Says(Id(id)))) omitted.Add("link to a contact");
        if (pc.GetDateTimeProperty((PropertyID)Deferred) is not null) Take((PropertyID)Deferred, Guid.Empty, Deferred, null, "time before which it is not sent");
        if (pc.GetDateTimeProperty((PropertyID)SendTime) is not null || SendIn.Any(id => pc.GetInt32Property((PropertyID)id) > 0))
            foreach (int id in SendIn.Append(SendTime)) Take((PropertyID)id, Guid.Empty, id, null, "time before which it is not sent");
        // MeetingWriter has those of a meeting.
        if (pc.GetStringProperty(PropertyID.PidTagMessageClass)?.StartsWith(Parsing.Mime.MeetingForm.Prefix, StringComparison.OrdinalIgnoreCase) != true)
            foreach (int id in Asks) if (pc.GetBooleanProperty((PropertyID)id) == true) Take((PropertyID)id, Guid.Empty, id, null, "request for an answer");
        // The settings of a draft have it.
        if (!draft && pc.GetBooleanProperty((PropertyID)DeliveryReceipt) == true) Take((PropertyID)DeliveryReceipt, Guid.Empty, DeliveryReceipt, null, "request for a delivery receipt");
        if (Record(Id(Fields)) is not null && pc.GetBytesProperty(Id(Fields)!.Value) is { Length: > 0 } definition) OwnFields(definition);
        if (DeliveredOtherwise()) Take((PropertyID)Delivered, Guid.Empty, Delivered, null, "time of delivery");
        if (attached) FollowUp();
        return new(values, omitted);

        bool DeliveredOtherwise()
        {
            string? headers;
            try { headers = pc.GetStringProperty((PropertyID)0x007D); }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return false; }      // reported with the headers. Without them the mail has no other time
            if (pc.GetDateTimeProperty((PropertyID)Delivered) is not { } time || headers is null || !headers.Contains("Received:", StringComparison.OrdinalIgnoreCase)) return false;
            ReadOnlySpan<char> fields = headers.AsSpan().TrimEnd();       // often 30 KB, and in every mail
            byte[] bytes = new byte[System.Text.Encoding.UTF8.GetByteCount(fields) + 4];
            "\r\n\r\n"u8.CopyTo(bytes.AsSpan(System.Text.Encoding.UTF8.GetBytes(fields, bytes)));
            MimeMessage mail = OutlookValueField.Load(new MemoryStream(bytes));
            return Parsing.Mime.MimeMessageMapper.ParseLastHop(mail) is not null && !Parsing.Mime.MimeMessageMapper.IsLastHop(mail, new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)));
        }

        void FollowUp()
        {
            const string what = "follow-up flag of an attached mail";
            PropertyID? OfTask(int id) => note.File.NameToIDMap.GetIDFromName(new PropertyName((PropertyLongID)id, PropertySetGuid.PSETID_Task));
            int status = pc.GetInt32Property((PropertyID)Status) ?? 0;
            bool rings = Id(Rings) is { } on && pc.GetBooleanProperty(on) == true;
            if (status == 0 && !rings) return;                                       // Outlook leaves the old values behind when the flag is cleared
            if (MeetingValue.ReminderOf(note) is not null) return;                    // the calendar text of the invitation has it
            PropertyID? times = PropertyNameToIDMap.ResolveStringNamedProperty(note.File, 2, FollowUpTime.PropertyName) is { } own ? (PropertyID)own : null;
            // A mark and nothing else is the star.
            if (status == FollowUpFlag.Flagged && !rings && !Says((PropertyID)0x1091) && Number(Colour) == 0 && (Number(ToDo) & 1) == 0 && Record(times) is null &&
                !new[] { 0x8530, 0x8516, 0x8517, Title }.Any(id => Says(Id(id))) && !new[] { 0x8104, 0x8105, 0x810F }.Any(id => Says(OfTask(id)))) return;
            foreach (int id in FlagOwn) Take((PropertyID)id, Guid.Empty, id, null, what);
            foreach (int id in FlagCommon) if (Record(Id(id)) is not null) Named(id, what);
            foreach (int id in FlagTask) if (OfTask(id) is { } known) Take(known, PropertySetGuid.PSETID_Task, id, null, what);
            if (times is { } kept) Take(kept, PropertySetGuid.PS_PUBLIC_STRINGS, 0, FollowUpTime.PropertyName, what);

            int Number(int id) => pc.GetInt32Property((PropertyID)id) ?? 0;
        }

        void OwnFields(byte[] definition)
        {
            const string what = "fields of your own";
            List<string> names;
            try { names = ItemReadback.FieldNames(definition).Distinct(StringComparer.Ordinal).ToList(); }
            catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException) { omitted.Add(what); return; }
            int before = values.Count;
            foreach (string name in names)
                if (PropertyNameToIDMap.ResolveStringNamedProperty(note.File, 2, name) is { } id && Record((PropertyID)id) is not null)
                {
                    if (IsOurs(name)) omitted.Add(what); else Take((PropertyID)id, PropertySetGuid.PS_PUBLIC_STRINGS, 0, name, what);
                }
            if (values.Count > before) Named(Fields, what);
        }
    }

    /// <summary>A name that this program or Outlook uses for something else.</summary>
    internal static bool IsOurs(string name) => name.StartsWith("ContinuMail", StringComparison.OrdinalIgnoreCase) || name.Equals("Keywords", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a value from a mail is of one of these kinds.</summary>
    internal static bool IsKnown(MeetingValue value) => IsFlag(value) || (value.Name is { } name ? value.Set == PropertySetGuid.PS_PUBLIC_STRINGS && !IsOurs(name)
        : value.Set == PropertySetGuid.PSETID_Common ? value.Id is Buttons or Fields || Common.Any(c => c.Id == value.Id)
        : value.Set == Guid.Empty && (value.Id is Deferred or DeliveryReceipt or SendTime or Delivered || SendIn.Contains(value.Id) || Asks.Contains(value.Id)));

    /// <summary>In doubt there are some.</summary>
    internal static bool HasButtons(byte[] data)
    {
        if (data.Length == 0) return false;
        try
        {
            using var r = new BinaryReader(new MemoryStream(data));
            r.ReadUInt16();
            for (uint left = r.ReadUInt32(); left > 0; left--)
            {
                if (r.ReadUInt32() == OwnButton) return true;
                for (int text = 0; text < 4; text++) Skip(r, r.ReadByte());      // name, class, nothing, name
                Skip(r, 29);
            }
            return false;
        }
        catch (EndOfStreamException) { return true; }

        static void Skip(BinaryReader r, int count) { if (r.ReadBytes(count).Length != count) throw new EndOfStreamException(); }
    }

    /// <summary>The name of a value as in <see cref="ItemReadback.Names"/>.</summary>
    internal static string NameOf(MeetingValue value) => value.Name is { } name ? "S:" + name : (value.Set == Guid.Empty ? "" : value.Set == PropertySetGuid.PSETID_Task ? "T" : "C") + value.Id.ToString("X4", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>For comparing.</summary>
    internal static string Text(IEnumerable<MeetingValue>? values) => string.Join('\n', (values ?? []).Select(v => v.ToLine()).Order(StringComparer.Ordinal));
}
