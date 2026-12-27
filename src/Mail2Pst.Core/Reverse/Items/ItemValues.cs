// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Writing;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>
/// The stored values of one item, and an account of them: each one is told in the calendar text, or is known to say nothing
/// of its own, or is left over. Named as in <see cref="ItemReadback.Names"/>.
/// </summary>
internal sealed class ItemValues
{
    private readonly PropertyContext _pc;
    private readonly Dictionary<string, PropertyContextRecord> _values = new(StringComparer.Ordinal);
    private readonly HashSet<string> _told = new(StringComparer.Ordinal);
    private readonly ItemNames _names;
    private readonly ItemValues? _series;

    /// <param name="series">Of a changed date: it has only what is different on that date.</param>
    internal ItemValues(MessageObject item, ItemNames names, ItemValues? series = null)
    {
        (Item, _pc, _names, _series) = (item, item.PC, names, series);
        foreach (PropertyContextRecord record in _pc.GetAllProperties()) _values.TryAdd(names.Of((ushort)record.wPropId), record);
    }

    internal MessageObject Item { get; }
    internal ItemNames Names => _names;
    internal bool Has(string key) => _values.ContainsKey(key);
    internal bool HasOwn(string key) => _values.ContainsKey(key);
    internal IEnumerable<string> Keys => _values.Keys;

    // To read a value for the calendar text is to tell it. What is only looked at is asked for with "see".
    private T? Get<T>(string key, bool see, Func<PropertyContext, PropertyContextRecord, T?> read)
    {
        if (!_values.TryGetValue(key, out PropertyContextRecord? record)) return _series is null ? default : _series.Get(key, see, read);
        T? value = read(_pc, record);
        if (!see && value is not null) _told.Add(key);
        return value;
    }

    internal string? Text(string key, bool see = false) => Get(key, see, (pc, r) => pc.GetStringProperty(r.wPropId));
    internal int? Number(string key, bool see = false) => Get(key, see, (pc, r) => pc.GetInt32Property(r.wPropId));
    internal bool? Flag(string key, bool see = false) => Get(key, see, (pc, r) => pc.GetBooleanProperty(r.wPropId));
    internal double? Real(string key, bool see = false) => Get(key, see, (pc, r) => pc.GetFloat64Property(r.wPropId));
    internal byte[]? Bytes(string key, bool see = false) => Get(key, see, (pc, r) => r.wPropType == PropertyTypeName.PtypBinary ? pc.GetBytesProperty(r.wPropId) ?? [] : throw new System.IO.InvalidDataException("A value of another type."));
    internal DateTime? Time(string key, bool see = false) => Get(key, see, (pc, r) => pc.GetDateTimeProperty(r.wPropId) is { } t ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : (DateTime?)null);
    internal List<string> Texts(string key, bool see = false) => Get(key, see, (pc, r) => StoredText.Names(pc, r, pc.GetExternalRecordData(r))) ?? [];
    /// <summary>HTML, which is stored as bytes or as a text.</summary>
    internal (byte[] Data, bool Unicode)? Html() => Get<(byte[], bool)?>("1013", see: false, (pc, r) => r.wPropType == PropertyTypeName.PtypBinary ? (NullCharacters.Html(pc) ?? [], false) : (Encoding.UTF8.GetBytes(pc.GetStringProperty(r.wPropId) ?? ""), true));

    internal void Tell(params IEnumerable<string> keys) => _told.UnionWith(keys);
    /// <summary>The value is in the calendar text only in part, or not at all.</summary>
    internal void Miss(params IEnumerable<string> keys) => _told.ExceptWith(keys);

    /// <summary>Every value that nothing accounts for. No value is null when it cannot be written as a line.</summary>
    internal IEnumerable<(string Key, MeetingValue? Value)> Left()
    {
        foreach (var (key, record) in _values)
        {
            if (_told.Contains(key) || ItemNames.SaysNothing(key) && !IsOwnList(key) || key != "P8205" && _series?._values.TryGetValue(key, out PropertyContextRecord? same) == true && IsSame(_pc, record, _series._pc, same)) continue;
            MeetingValue? value = Whole(record);
            if (value is null || IsInstead(key, value) || key == "C8501" && Flag("C8503", see: true) == true || !value.IsNothing && !(value.Name is null && record.IsExternal && value.Data.Length == 0) && !ItemNames.IsUsual(key, value)) yield return (key, value);
        }
    }

    // Nothing in place of what the series has: it is another value on this date.
    private bool IsInstead(string key, MeetingValue value) => value.IsBlank && _series?._values.TryGetValue(key, out PropertyContextRecord? there) == true && _series.Whole(there) is not { IsBlank: true };

    /// <summary>Whether a value that is left over says anything to a person. Zero does so only in a field that somebody made.</summary>
    internal bool Tells(string key, MeetingValue? value) => value is not { IsBlank: true } || IsInstead(key, value) || value.Name is not null && value.Set == PropertySetGuid.PS_PUBLIC_STRINGS && value.Data.Length > 0;

    /// <summary>The list of the user's own fields. Those of the import have a list of their own, which it makes again.</summary>
    private bool IsOwnList(string key) => key == "C8540" && _pc.GetBytesProperty(_values[key].wPropId) is { } list && KeptItemValues.IsForeignList(list);

    private MeetingValue? Whole(PropertyContextRecord record) => _names.Name((ushort)record.wPropId) is var name
        && (MeetingValue.DataOf(_pc, record) ?? (record.wPropType is MeetingValue.ManyNumbers or MeetingValue.ManyBinary or PropertyTypeName.PtypMultiString8 ? _pc.GetExternalRecordData(record) : null)) is { } data
                ? new(name?.PropertySetGuid ?? Guid.Empty, name is null ? (ushort)record.wPropId : name.IsStringIdentifier ? 0 : (int)(uint)name.PropertyLongID, name?.IsStringIdentifier == true ? name.PropertyStringName : null, MeetingValue.TypeOf(record), data) : null;

    /// <summary>It is an appointment that nobody is invited to.</summary>
    internal bool NoGuests { get; set; }

    /// <summary>Why a value that is left over says nothing that the user entered or could see. Null when that is not proven.</summary>
    /// <param name="note">The text of the item in the calendar file.</param>
    internal string? OwnReason(string key, string? note)
    {
        MeetingValue? Of(string k) => _values.TryGetValue(k, out PropertyContextRecord? record) ? Whole(record) : _series?._values.TryGetValue(k, out record) == true ? _series.Whole(record!) : null;
        bool Repeats(string other) => Of(key) is { Type: PropertyTypeName.PtypTime } one && Of(other) is { Type: PropertyTypeName.PtypTime } two && one.Data.AsSpan().SequenceEqual(two.Data);
        return key switch
        {
            // PidTagReplyRequested. Outlook 16 sets it in every appointment, together with 0063, which is used for the guests of a meeting.
            "0C17" when NoGuests && Flag(key, see: true) == true => "there are no guests to ask",
            "0C17" when Has("P8217") && Flag(key, see: true) == true && ((Number("P8217", see: true) & 1) == 0 || Flag("0063", see: true) == true) => "asks the guests for an answer, which is used, or there are no guests",
            // PidLidTaskOwnership 0: the task was not given to anybody, so nobody sent it. In tasks of Outlook 16 both are the time of the first save.
            "0039" or "0E06" when Number("T8129", see: true) == 0 => "when Outlook saved the task first",
            "T811F" when Number("T8129", see: true) == 0 && Text(key, see: true) == "Unknown" => "says that there is no account",
            // PidLidToDoOrdinalDate and PidLidToDoSubOrdinal, the place in the To-Do List. Outlook 16 gives each new task the time of the first save and this text.
            "C85A0" when Repeats("0E06") || Repeats("0039") => "repeats when Outlook saved the task first",
            "C85A1" when Text(key, see: true) == "5555555" => "the value of each new task",
            // The formatted text has other spaces and lines than the start that Outlook made of it.
            "3FD9" or "6619" when _values[key].wPropType == PropertyTypeName.PtypString && note is not null && Text(key, see: true) is { } start && Letters(note).StartsWith(Letters(start), StringComparison.Ordinal) => "repeats the start of the text",
            "C8540" => "the list of fields whose values are kept by themselves",
            _ => OutlookOwnValues.Reason(key, Of, note),
        };
    }

    private static string Letters(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));

    // Then the series accounts for it.
    private static bool IsSame(PropertyContext pc, PropertyContextRecord one, PropertyContext other, PropertyContextRecord two) =>
        MeetingValue.DataOf(pc, one) is { } data && MeetingValue.DataOf(other, two) is { } there && one.wPropType == two.wPropType && data.AsSpan().SequenceEqual(there);
}

/// <summary>The names of the values in one PST, and what is known about them.</summary>
internal sealed class ItemNames
{
    private readonly Dictionary<ushort, string> _short;
    private readonly Dictionary<ushort, PropertyName> _full = new();

    internal ItemNames(PSTFile file)
    {
        _short = ItemReadback.Names(file);
        foreach (var (name, id) in file.NameToIDMap.m_map) _full[id] = name;
        File = file;
    }

    internal PSTFile File { get; }
    internal Dictionary<ushort, string> Short => _short;
    internal string Of(ushort id) => id < 0x8000 ? $"{id:X4}" : _short.GetValueOrDefault(id, $"{id:X4}");
    internal PropertyName? Name(ushort id) => id < 0x8000 ? null : _full.GetValueOrDefault(id);

    // What follows from other values, belongs to the PST itself, or is a note of Outlook that it shows nowhere.
    private static readonly Dictionary<string, string> Technical = new()
    {
        ["001A"] = "the kind of item, looked at before", ["0002"] = "how the mail server may deliver it", ["0E1D"] = "the title again", ["0070"] = "the title again", ["003D"] = "the beginning of the title",
        ["1080"] = "the icon, which follows from the kind", ["0E07"] = "read, sent, has files", ["0E08"] = "a size", ["0E20"] = "a size", ["6604"] = "a size", ["0E17"] = "a state inside Outlook", ["0E1B"] = "has files",
        ["0E1F"] = "about the formatted text", ["1016"] = "which text is the main one, used", ["3FDE"] = "the code page of the text, used", ["3FFD"] = "the code page of the text, used", ["3FF1"] = "the language of Outlook", ["1006"] = "a checksum of the text", ["1007"] = "a length of the text", ["1008"] = "a mark of the text", ["1010"] = "a count of the text", ["1011"] = "a count of the text",
        ["0026"] = "follows from the importance", ["0E02"] = "names of the people again", ["0E03"] = "names of the people again", ["0E04"] = "names of the people again",
        ["300B"] = "a key of the item", ["0FF6"] = "a key of the item", ["0FF9"] = "a key of the item", ["0FFF"] = "a key of the item", ["0E09"] = "a key of the folder", ["0071"] = "a key of the conversation", ["3013"] = "a key of the conversation", ["3016"] = "about the conversation",
        ["67F2"] = "the row", ["67F3"] = "the row", ["0FF4"] = "rights", ["0FF7"] = "rights", ["0FFE"] = "the kind of object", ["0E0F"] = "a state inside Outlook", ["0E23"] = "a number of the server", ["0E2F"] = "a state inside Outlook",
        ["65E0"] = "a key of the server", ["65E1"] = "a key of the server", ["65E2"] = "a key of the server", ["65E3"] = "a key of the server", ["65E4"] = "a key of the server", ["65C6"] = "a number of the server", ["6705"] = "a key of the server", ["6709"] = "a time of the server", ["340F"] = "what the store can do", ["340D"] = "what the store can do", ["35DF"] = "about the store",
        ["0E27"] = "rights", ["3FEA"] = "about delivery", ["10F4"] = "hidden", ["10F5"] = "read only", ["10F6"] = "a state inside Outlook", ["10F2"] = "a state inside Outlook", ["10F3"] = "a name for the web", ["1095"] = "a state of the list of tasks",
        ["C8510"] = "how Outlook opens the item", ["C8514"] = "how Outlook shows files", ["C8552"] = "the version of Outlook", ["C8554"] = "the version of Outlook", ["C8580"] = "the account", ["C8581"] = "the account", ["C8582"] = "a number of the account", ["C85EB"] = "a state inside Outlook", ["C8578"] = "a header", ["C85BF"] = "a state of the list of tasks",
        ["1009"] = "looked at with the text", ["0063"] = "asks for answers, used", ["P8228"] = "which date it is, used", ["C8506"] = "private, which the class says", ["6605"] = "a number of the server",
        ["C8502"] = "the date of the reminder, which follows from the start", ["P8235"] = "the start or the first day again", ["P8236"] = "the end or the last day again", ["P8241"] = "a kind that is always the same", ["P8231"] = "the kind of the pattern again", ["P8232"] = "the pattern in words", ["P8234"] = "the name of the zone in words",
        ["P8202"] = "when the version was made", ["P8203"] = "the version before", ["P8204"] = "what an update changed", ["P8206"] = "used for the text", ["P822B"] = "used for the people", ["P8213"] = "the length again", ["P8223"] = "repeats, which the pattern says", ["P8238"] = "names of the people again", ["P823B"] = "names of the people again", ["P823C"] = "names of the people again", ["P823A"] = "how Outlook fills in the place", ["P825D"] = "who cannot get mail",
        ["P820F"] = "the start again", ["P8210"] = "the start again", ["P8211"] = "the end again", ["P8212"] = "the start again", ["P8237"] = "a key of the item", ["P8200"] = "how Outlook sends", ["P8257"] = "about proposals", ["P8259"] = "a count of proposals", ["P8224"] = "how an invitation is shown when it is accepted",
        ["M0001"] = "when a guest answered", ["M001A"] = "when the organizer changed it", ["M0005"] = "repeats, which the pattern says", ["M000A"] = "one date, which the key says", ["M0024"] = "the kind of item", ["M0026"] = "the kind of invitation", ["M0002"] = "the place again", ["M0004"] = "an answer without a text",
        ["M000D"] = "the start again", ["M000E"] = "the start again", ["M000F"] = "the end again", ["M0010"] = "the end again",
        ["T8107"] = "a state inside Outlook", ["T8108"] = "a state inside Outlook", ["T8109"] = "whether a date is still to come, which the state says", ["T8112"] = "a count of versions", ["T8115"] = "when the version was made", ["T811A"] = "what happened last", ["T811E"] = "a state inside Outlook", ["T8120"] = "a state inside Outlook", ["T8124"] = "a state inside Outlook", ["T8126"] = "repeats, which the pattern says", ["T812C"] = "a state inside Outlook",
        ["S:" + ItemMark.PropertyName] = "used", ["S:" + PstWriter.UnknownReadMarker] = "about a mail", ["C8540"] = "the list of the fields of your own",
    };

    internal static bool SaysNothing(string key) => Technical.ContainsKey(key);

    /// <summary>What every item has, unless somebody chose otherwise.</summary>
    internal static bool IsUsual(string key, MeetingValue value) => key switch
    {
        "0036" => false,
        "0017" => value.Data[0] == 1,
        "T8113" => value.Data[0] is 0 or 1,
        "P8207" => (value.Data[0] & ~0x9) == 0,
        "C85A4" or "C85A0" or "C85A1" => false,
        "S:x-ms-exchange-organization-authas" or "S:X-MS-Exchange-Organization-AuthAs" => true,
        _ => false,
    };

    // Words for the report. The values themselves are never in it.
    private static readonly Dictionary<string, string> Words = new()
    {
        ["C8534"] = "mileage", ["C8535"] = "billing information", ["C8539"] = "companies", ["C853A"] = "contacts", ["C8585"] = "links to contacts", ["C8584"] = "links to contacts", ["C8586"] = "links to contacts", ["P8214"] = "a colour label", ["P8216"] = "the repeat pattern", ["P820E"] = "an end that is before the start", ["P8215"] = "whether it is for whole days", ["T8104"] = "the time of day of a task", ["T8105"] = "the time of day of a task, or an end that is before the start",
        ["P8205"] = "shown as out of office or working elsewhere", ["0036"] = "marked as personal", ["C851C"] = "a sound of its own", ["C851E"] = "a sound of its own", ["C851F"] = "a sound of its own", ["P8218"] = "your own answer", ["P8229"] = "whether the invitation was sent", ["M0003"] = "the ID that Outlook gave it", ["M0023"] = "the ID that Outlook gave it", ["C8560"] = "a reminder put off", ["C8501"] = "a reminder",
        ["P8209"] = "a meeting workspace", ["P8240"] = "an online meeting", ["P8241"] = "an online meeting", ["P8242"] = "an online meeting", ["P8243"] = "an online meeting", ["P8244"] = "an online meeting", ["P8246"] = "an online meeting", ["P8247"] = "an online meeting", ["P8248"] = "an online meeting", ["P8249"] = "an online meeting",
        ["P8250"] = "another time that was proposed", ["P8251"] = "another time that was proposed", ["P8256"] = "another time that was proposed", ["3FFA"] = "who changed it last", ["3FF8"] = "who made it", ["3FFB"] = "who changed it last", ["3FF9"] = "who made it", ["0039"] = "when it was sent", ["0E06"] = "when it arrived",
        ["0042"] = "who sent it", ["0C1A"] = "who sent it", ["0065"] = "who sent it", ["0C1F"] = "who sent it", ["0064"] = "who sent it", ["0C1E"] = "who sent it", ["003B"] = "who sent it", ["0C1D"] = "who sent it", ["0041"] = "who sent it", ["0C19"] = "who sent it",
        ["0C17"] = "whether an answer is asked for", ["002B"] = "whether it may be sent on",
        ["1090"] = "a flag", ["1091"] = "a flag", ["C8530"] = "a flag", ["C85A4"] = "a flag", ["C85A0"] = "a place in the list of tasks", ["C85A1"] = "a place in the list of tasks",
        ["T8101"] = "waiting for somebody else, or put off", ["T8102"] = "a percentage with decimals", ["T811C"] = "whether it is finished", ["T8116"] = "how a finished task was repeated", ["T8123"] = "a place in the list of tasks", ["T8127"] = "a role", ["T8103"] = "a team task", ["T8119"] = "a report to send", ["T811B"] = "a copy to update", ["C8503"] = "a reminder without a time",
        ["T8110"] = "hours of work", ["T8111"] = "hours of work", ["T811F"] = "the owner", ["T8121"] = "who gave the task", ["T8122"] = "who changed it last", ["T8129"] = "who owns it", ["T812A"] = "the answer to the task", ["T8113"] = "the state of a task that was given", ["C8518"] = "the state of a task that was given",
    };

    /// <summary>Outlook shows it nowhere, so nobody misses it. A field that somebody made always is among the public names.</summary>
    internal static bool IsInternal(string key, MeetingValue value) => !Words.ContainsKey(key) && !(value.Name is { } name && (value.Set == PropertySetGuid.PS_PUBLIC_STRINGS || MeetingValue.IsOnline(name)));

    internal static string Say(string key) => Words.TryGetValue(key, out string? words) ? words : key.StartsWith("S:" + UserFieldWriter.Prefix, StringComparison.Ordinal) ? "a value that the import had kept in a field"
        : key.StartsWith("S:", StringComparison.Ordinal) ? MeetingValue.IsOnline(key[2..]) ? "an online meeting" : "a field of your own or of another program" : "a value whose meaning is not known";
}
