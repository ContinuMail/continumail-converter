// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using PSTFileFormat;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// One value that Outlook has about a meeting, as its bytes. The export writes those that the calendar text cannot say as
/// lines of their own, and the import puts them back. A seal over the whole text proves that nobody changed it since.
/// </summary>
/// <param name="Set">The property set. Empty for a value without a name.</param>
/// <param name="Type">0 for one that Outlook does not have, although the text alone would give it one.</param>
internal sealed record MeetingValue(Guid Set, int Id, string? Name, PropertyTypeName Type, byte[] Data)
{
    internal const string Line = "X-CONTINUMAIL-VALUE:", Seal = "X-CONTINUMAIL-SEAL:";
    private static readonly Guid Appointment = PropertySetGuid.PSETID_Appointment, Shared = PropertySetGuid.PSETID_Meeting, General = PropertySetGuid.PSETID_Common, Public = PropertySetGuid.PS_PUBLIC_STRINGS;

    // When the meeting begins and ends, a second time.
    private static readonly int[] Copies = [0x0060, 0x0061];
    // Who got the mail, and for whom: entry, name, kind of address, address, search key, internet address.
    private static readonly int[] Reader = [0x003F, 0x0040, 0x0075, 0x0076, 0x0051, 0x5D07, 0x0043, 0x0044, 0x0077, 0x0078, 0x0052, 0x5D08];
    internal static bool IsReader(Guid set, int id) => set == Guid.Empty && Reader.Contains(id);

    /// <summary>As Outlook 16 stores it.</summary>
    internal static IEnumerable<MeetingValue> OfReader(string name, string address) =>
        [Of(Guid.Empty, 0x003F, ReplyRecipientEntries.BuildOneOffEntryId(name, address)), Of(Guid.Empty, 0x0040, name), Of(Guid.Empty, 0x0075, "SMTP"), Of(Guid.Empty, 0x0076, address)];

    // The reminder: minutes before the start, the start, whether it is on, and when it comes.
    private static readonly int[] Alarm = [0x8501, 0x8502, 0x8503, 0x8560];
    private const int Usual = 0x5AE980E1;      // the minutes that this user has set for all

    /// <summary>The minutes of a reminder. Those that the user has set for all are 15 in a calendar file ([MS-OXCICAL] 2.1.3.1.1.20.62).</summary>
    internal static int? Minutes(int? stored) => stored == Usual ? 15 : stored;

    /// <summary>The minutes before the start at which Outlook reminds of an invitation. Null when it does not, or when the calendar text cannot say it.</summary>
    internal static int? ReminderOf(MessageObject note)
    {
        PropertyContext pc = note.PC;
        PropertyID? Id(int id) => note.File.NameToIDMap.GetIDFromName(new PropertyName((PropertyLongID)id, id == 0x820D ? Appointment : General));
        if (pc.GetInt32Property(PropertyID.PidTagFlagStatus) is not (null or 0) || !string.Equals(pc.GetStringProperty(PropertyID.PidTagMessageClass), Parsing.Mime.MeetingForm.Prefix + "Request", StringComparison.OrdinalIgnoreCase) ||
            Id(0x8503) is not { } on || pc.GetBooleanProperty(on) != true || Id(0x8560) is not { } signal || pc.GetDateTimeProperty(signal) is not { } at || Id(0x820D) is not { } begin || pc.GetDateTimeProperty(begin) is not { } start || at > start ||
            (start - at).Ticks % TimeSpan.TicksPerMinute != 0 || (start - at).TotalMinutes > 1_000_000 || Id(0x8502) is { } own && pc.GetDateTimeProperty(own) is { } said && said != start) return null;
        int minutes = (int)(start - at).TotalMinutes;
        return Id(0x8501) is { } before && pc.GetInt32Property(before) is { } number && number != minutes && number != Usual ? null : minutes;
    }

    // The text itself says these.
    private static readonly HashSet<(Guid, int)> Never = [(Appointment, 0x8215), (Appointment, 0x8223), (Appointment, 0x8257), (Shared, 0x000A)];

    internal (Guid, int, string?) Key => (Set, Id, Name);
    internal bool Says(MeetingValue? other) => other is not null && Key == other.Key && Type == other.Type && Data.AsSpan().SequenceEqual(other.Data);

    /// <summary>Links and numbers of an online meeting have names of their own.</summary>
    internal static bool IsOnline(string name) => !name.StartsWith("ContinuMail", StringComparison.Ordinal) && (name.Contains("Meeting", StringComparison.OrdinalIgnoreCase) || name.Contains("Skype", StringComparison.OrdinalIgnoreCase));

    /// <summary>The link with which one joins an online meeting. Thunderbird shows it when it is there as URL.</summary>
    internal static string? LinkIn(IReadOnlyList<MeetingValue>? values)
    {
        foreach (string name in new[] { "SkypeTeamsMeetingUrl", "OnlineMeetingExternalLink" })
            if (values?.FirstOrDefault(v => v.Set == Public && v.Name == name && v.Type == PropertyTypeName.PtypString) is { } value && Encoding.Unicode.GetString(value.Data) is var link &&
                !link.AsSpan().ContainsAnyExceptInRange('!', '~') && !link.Contains('\\') && Uri.TryCreate(link, UriKind.Absolute, out Uri? uri) && uri.Scheme is "http" or "https") return link;
        return null;
    }

    internal static MeetingValue Of(Guid set, int id, object value) => value switch
    {
        bool yes => new(set, id, null, PropertyTypeName.PtypBoolean, BitConverter.GetBytes(yes ? 1u : 0u)),
        int number => new(set, id, null, PropertyTypeName.PtypInteger32, BitConverter.GetBytes(number)),
        DateTime time => new(set, id, null, PropertyTypeName.PtypTime, BitConverter.GetBytes(DateTime.SpecifyKind(time, DateTimeKind.Utc).ToFileTimeUtc())),
        string text => new(set, id, null, PropertyTypeName.PtypString, Encoding.Unicode.GetBytes(text)),
        byte[] data => new(set, id, null, PropertyTypeName.PtypBinary, data),
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    // For these, no or zero is the same as a missing value. Everywhere else it is a value, above all in a field that somebody made.
    private static readonly HashSet<string> ZeroIsNothing =
    [
        "0023", "0029", "0E01", "002B", "0063", "0C17",                 // nothing is asked for or forbidden: MS-OXOMSG 2.2.1.20, 2.2.1.29, 2.2.3.8, 2.2.1.42, 2.2.1.46, 2.2.1.45
        "0036", "C8506", "C850E", "C8510",                              // not private, may be archived, no flags: MS-OXCMSG 2.2.1.13, 2.2.1.15, 2.2.1.33, 2.2.1.16
        "1090", "1095", "0E2B",                                         // no flag: MS-OXOFLAG 2.2.1.1, 2.2.1.2, 2.2.1.6
        "C8501", "C8503", "C851C",                                      // no reminder, and none of its own kind: MS-OXORMDR 2.2.1.3, 2.2.1.1, 2.2.1.5
        "P8201", "P8207", "P8214", "P8217", "P8218",                    // first version, no flags, no colour, no meeting, no answer: MS-OXOCAL 2.2.1.1, 2.2.1.3, 2.2.1.50, 2.2.1.10, 2.2.1.11
        "P8223", "P8231", "M0005", "M000A",                             // does not repeat, and is no date of a series: MS-OXOCAL 2.2.1.12, 2.2.1.45, 2.2.1.13, 2.2.1.35
        "P8229", "P823A", "P825A",                                      // nothing was sent, the place is no room, others may propose a time: MS-OXOCAL 2.2.4.4, 2.2.4.8, 2.2.1.26
        "P8256", "P8257", "P8259",                                      // no other time was proposed: MS-OXOCAL 2.2.7.5, 2.2.7.6, 2.2.4.6
        "P8240", "P8244",                                               // no online meeting: MS-OXOCAL 2.2.1.56.2, 2.2.1.56.1
        "C8518", "T8103", "T8119", "T811B", "T8129", "T812A",           // not given to anybody: MS-OXOTASK 2.2.2.2.1, 2.2.2.2.36, 2.2.2.2.17, 2.2.2.2.19, 2.2.2.2.29, 2.2.2.2.30
    ];

    /// <summary>Says no more than a missing value.</summary>
    internal bool IsNothing => IsBlank && (IsZero ? KeptItemValues.NameOf(this) is { } key && ZeroIsNothing.Contains(key) : Name is null);
    /// <param name="key">Its name as in <see cref="ItemReadback.Names"/>.</param>
    internal static bool IsNothingIn(PropertyContext pc, PropertyContextRecord record, string key) =>
        DataOf(pc, record) is { } data && new MeetingValue(Guid.Empty, 0, null, TypeOf(record), data) is { IsBlank: true } value && (value.IsZero ? ZeroIsNothing.Contains(key) : !key.StartsWith("S:", StringComparison.Ordinal));
    /// <summary>No, zero or an empty text.</summary>
    internal bool IsBlank => IsZero || Type == PropertyTypeName.PtypString && Data.Length == 0;
    private bool IsZero => Type is PropertyTypeName.PtypBoolean or PropertyTypeName.PtypInteger16 or PropertyTypeName.PtypInteger32 && !Data.AsSpan().ContainsAnyExcept((byte)0);

    /// <summary>What Outlook has about the meeting. Null when a value has a form that cannot be written as a line.</summary>
    internal static List<MeetingValue>? AllOf(MessageObject note)
    {
        PropertyContext pc = note.PC;
        note.File.NameToIDMap.GetIDFromName(new PropertyName("x", Guid.Empty));   // reads the map
        var names = new Dictionary<ushort, PropertyName>();
        foreach (var (name, id) in note.File.NameToIDMap.m_map) names[id] = name;
        var all = new List<MeetingValue>();
        bool reminds = ReminderOf(note) is not null;
        foreach (PropertyContextRecord record in pc.GetAllProperties())
        {
            Guid set = Guid.Empty;
            int id = (ushort)record.wPropId;
            string? called = null;
            if (id >= 0x8000)
            {
                if (!names.TryGetValue((ushort)id, out PropertyName? name)) continue;
                set = name.PropertySetGuid;
                if (name.IsStringIdentifier)
                {
                    (id, called) = (0, name.PropertyStringName);
                    if (!IsOnline(called!)) continue;     // a name of this kind is a text
                    if (set != Public && set != Shared && set != Appointment) return null;
                }
                else if (set == Appointment || set == Shared || set == General && reminds && Alarm.Contains((int)(uint)name.PropertyLongID)) id = (int)(uint)name.PropertyLongID;
                else continue;
            }
            else if (!Copies.Contains(id) && !Reader.Contains(id)) continue;
            if (record.wPropType is Currency or PropertyTypeName.PtypMultiString || DataOf(pc, record) is not { } data) return null;
            all.Add(new(set, id, called, TypeOf(record), data));
        }
        return all;
    }

    internal const PropertyTypeName Currency = (PropertyTypeName)0x0006, ManyNumbers = (PropertyTypeName)0x1003, ManyBinary = (PropertyTypeName)0x1102;

    /// <summary>The bytes of a value. Null when it has a form that cannot be written as a line.</summary>
    internal static byte[]? DataOf(PropertyContext pc, PropertyContextRecord record) => record.wPropType switch
    {
        PropertyTypeName.PtypBoolean => BitConverter.GetBytes(pc.GetBooleanProperty(record.wPropId) == true ? 1u : 0u),
        PropertyTypeName.PtypInteger16 => BitConverter.GetBytes(record.dwValueHnid & 0xFFFF),
        PropertyTypeName.PtypInteger32 or PropertyTypeName.PtypFloating32 or PropertyTypeName.PtypErrorCode => BitConverter.GetBytes(record.dwValueHnid),
        PropertyTypeName.PtypString8 => pc.GetStringProperty(record.wPropId) is { } old ? Encoding.Unicode.GetBytes(old) : null,
        PropertyTypeName.PtypString or PropertyTypeName.PtypTime or PropertyTypeName.PtypBinary or PropertyTypeName.PtypGuid or PropertyTypeName.PtypInteger64 or PropertyTypeName.PtypFloating64
            or Currency or PropertyTypeName.PtypMultiString => pc.GetExternalRecordData(record) ?? [],
        _ => null,
    };
    internal static PropertyTypeName TypeOf(PropertyContextRecord record) => record.wPropType == PropertyTypeName.PtypString8 ? PropertyTypeName.PtypString : record.wPropType;

    /// <summary>The values that the text alone would not bring back as they are.</summary>
    internal static List<MeetingValue> Beside(IEnumerable<MeetingValue> stored, IReadOnlyList<MeetingValue> fromText)
    {
        var said = fromText.ToDictionary(v => v.Key);
        var beside = new List<MeetingValue>();
        foreach (MeetingValue value in stored)
            if (said.Remove(value.Key, out MeetingValue? same) ? !value.Says(same) : !value.IsNothing) beside.Add(value);
        beside.AddRange(said.Values.Where(v => !v.IsNothing).Select(v => v with { Type = 0, Data = [] }));
        return beside;
    }

    internal string ToLine() => $"{Line}{Set:N}/{(Name is null ? Id.ToString("X4", CultureInfo.InvariantCulture) : "=" + Uri.EscapeDataString(Name))}/{(int)Type:X4}/{Convert.ToBase64String(Data)}";

    /// <summary>Null for a line that the export does not write about a meeting.</summary>
    internal static MeetingValue? Read(string line) => Parse(line) is { } value && value.Type is not (Currency or PropertyTypeName.PtypMultiString or PropertyTypeName.PtypMultiString8 or ManyNumbers or ManyBinary) && !Never.Contains((value.Set, value.Id)) &&
        (value.Name is { } name ? (value.Set == Public || value.Set == Shared || value.Set == Appointment) && IsOnline(name)
            : value.Set == Appointment || value.Set == Shared || value.Set == Guid.Empty && (Copies.Contains(value.Id) || Reader.Contains(value.Id)) || value.Set == General && Alarm.Contains(value.Id)) ? value : null;

    /// <summary>Null for a line that says no value.</summary>
    internal static MeetingValue? Parse(string line)
    {
        if (!line.StartsWith(Line, StringComparison.Ordinal) || line[Line.Length..].Split('/', 4) is not [var set, var which, var type, var text] || !Guid.TryParseExact(set, "N", out Guid guid) ||
            !int.TryParse(type, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int kind)) return null;
        string? name = which.StartsWith('=') ? Uri.UnescapeDataString(which[1..]) : null;
        int id = 0;
        if (name is null && (!int.TryParse(which, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out id) || id is < 1 or > 0xFFFF)) return null;
        var data = new byte[text.Length];
        if (!Convert.TryFromBase64String(text, data, out int length)) return null;
        var value = new MeetingValue(guid, id, name, (PropertyTypeName)kind, data[..length]);
        bool fits = value.Type switch
        {
            0 => length == 0,
            PropertyTypeName.PtypBoolean or PropertyTypeName.PtypInteger16 or PropertyTypeName.PtypInteger32 or PropertyTypeName.PtypFloating32 or PropertyTypeName.PtypErrorCode => length == 4,
            PropertyTypeName.PtypTime or PropertyTypeName.PtypInteger64 or PropertyTypeName.PtypFloating64 or Currency => length == 8,
            PropertyTypeName.PtypGuid => length == 16,
            PropertyTypeName.PtypString => length % 2 == 0,
            ManyNumbers => length % 4 == 0,
            PropertyTypeName.PtypBinary or PropertyTypeName.PtypMultiString or PropertyTypeName.PtypMultiString8 or ManyBinary => true,
            _ => false,
        };
        return fits && value.ToLine() == line ? value : null;
    }

    internal static string SealOf(IEnumerable<string> lines) => Seal + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines.Where(l => !l.StartsWith(Seal, StringComparison.Ordinal))))));

    /// <summary>Takes the lines out of a calendar text. Null when it was changed since the export. Empty when it has none.</summary>
    internal static List<MeetingValue>? Take(List<string> lines)
    {
        if (!lines.Exists(l => l.StartsWith("X-CONTINUMAIL-", StringComparison.Ordinal))) return [];
        if (lines.Where(l => l.StartsWith(Seal, StringComparison.Ordinal)).ToList() is not [var seal] || seal != SealOf(lines)) return null;
        var values = lines.Where(l => l.StartsWith(Line, StringComparison.Ordinal)).Select(Read).ToList();
        lines.RemoveAll(l => l.StartsWith(Line, StringComparison.Ordinal) || l.StartsWith(Seal, StringComparison.Ordinal));
        if (values.Contains(null) || values.Select(v => v!.Key).Distinct().Count() < values.Count) return null;
        return values!;
    }

    /// <summary>Not a text with half of a character pair, which a decoder replaces.</summary>
    internal bool IsWhole => Type != PropertyTypeName.PtypString || Encoding.Unicode.GetBytes(Encoding.Unicode.GetString(Data)).AsSpan().SequenceEqual(Data);

    internal void Write(PSTFile file, PropertyContext pc)
    {
        PropertyID id = Set == Guid.Empty ? (PropertyID)Id : Name is null ? file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)Id, Set)) : (PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, file.NameToIDMap.HintOf(Set), Name);
        if (pc.GetRecordByPropertyID(id) is { } old && (Type == 0 || old.wPropType != Type)) pc.RemoveProperty(id);
        switch (Type)
        {
            case 0: break;
            // Half of a character pair has no text, and Outlook can have it.
            case PropertyTypeName.PtypString when IsWhole: pc.SetStringProperty(id, Encoding.Unicode.GetString(Data)); break;
            case PropertyTypeName.PtypBinary: pc.SetBytesProperty(id, Data); break;
            case PropertyTypeName.PtypBoolean or PropertyTypeName.PtypInteger16 or PropertyTypeName.PtypInteger32 or PropertyTypeName.PtypFloating32 or PropertyTypeName.PtypErrorCode: pc.SetInternalProperty(id, Type, BitConverter.ToUInt32(Data)); break;
            default: pc.SetExternalProperty(id, Type, Data); break;
        }
    }

    /// <summary>For the check of what was written.</summary>
    internal static string Text(IEnumerable<MeetingValue> values) => string.Join('\n', values.Where(v => v.Type != 0 && !v.IsNothing).Select(v => v.ToLine()).Order(StringComparer.Ordinal));
}
