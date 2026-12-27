// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mail2Pst.Core.Models;
using PSTFileFormat;
using RecurrenceFrequency = Mail2Pst.Core.Models.RecurrenceFrequency;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// What a contact, a contact group, an appointment or a task must look like in a finished PST, and what is really there.
/// Both sides are lists of "property=value". The stored side has every property of the item, so a value that nobody asked
/// for is found like one that is missing. Rules for repeats, time zones and changed dates are decoded here by the documents
/// of Microsoft (MS-OXOCAL, MS-OXOCNTC), and not by the code that wrote them.
/// </summary>
internal static partial class ItemReadback
{
    private static readonly Guid Appointments = new("00062002-0000-0000-C000-000000000046"), Tasks = new("00062003-0000-0000-C000-000000000046"), Contacts = new("00062004-0000-0000-C000-000000000046"),
        Common = new("00062008-0000-0000-C000-000000000046"), Meetings = new("6ED8DA90-450B-101B-98DA-00AA003F1305");
    private static readonly DateTime Epoch = new(1601, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // The properties of a changed date. All are compared.
    private static readonly HashSet<string> OfDate =
    [
        "0002", "0017", "001A", "0026", "0037", "0060", "0061", "0070", "0E02", "0E03", "0E04", "0E07", "1000", "1013", "1016", "3FDE", "0039", "0041", "0042", "0064", "0065", "0C19", "0C1A", "0C1E", "0C1F", "0E06", "P8201", "P8205", "P8206", "P8207", "P8208", "P820D", "P820E", "P8213", "P8214", "P8215",
        "P8217", "P8218", "P8228", "P8229", "P825A", "P8235", "P8236", "P825E", "P825F", "C8501", "C8502", "C8503", "C8516", "C8517",
    ];

    public static UInt128 Hash(int part, uint folder, IEnumerable<string> lines)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string line in lines.Prepend($"{part}/{folder}"))
        {
            byte[] text = Encoding.Unicode.GetBytes(line);   // and not UTF-8, which has no form for half a surrogate pair
            hash.AppendData(BitConverter.GetBytes(text.Length));
            hash.AppendData(text);
        }
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(hash.GetHashAndReset());
    }

    // ---- What is there ----

    /// <summary>The numbers of the named properties of a file, with a short name for each.</summary>
    public static Dictionary<ushort, string> Names(PSTFile file)
    {
        file.NameToIDMap.GetIDFromName(new PropertyName("x", Guid.Empty));   // reads the map
        var names = new Dictionary<ushort, string>();
        foreach (var (name, id) in file.NameToIDMap.m_map)
        {
            string key = NameOf(name.PropertySetGuid, name.IsStringIdentifier ? 0 : (int)name.PropertyLongID, name.IsStringIdentifier ? name.PropertyStringName : null);
            names[id] = names.ContainsValue(key) ? $"{key} of {name.PropertySetGuid}" : key;
        }
        return names;
    }
    private static string NameOf(Guid set, int id, string? name)
    {
        if (name is not null) return "S:" + name;
        string prefix = set == Guid.Empty ? "" : PrefixOf(set);
        return $"{prefix}{id:X4}";
    }

    internal static string PrefixOf(Guid set) => set == Appointments ? "P" : set == Tasks ? "T" : set == Contacts ? "A" : set == Common ? "C" : set == Meetings ? "M" : $"{set}:";

    public static List<string> Stored(MessageObject item, Dictionary<ushort, string> names, byte[]? store, Func<uint, string?> textsOfContact)
    {
        var l = new Lines();
        PropertyContext pc = item.PC;
        string kind = pc.GetStringProperty(PropertyID.PidTagMessageClass) ?? "";
        string Key(PropertyID id) => (ushort)id >= 0x8000 ? names.GetValueOrDefault((ushort)id, $"{(ushort)id:X4}") : $"{(ushort)id:X4}";
        var values = pc.GetAllProperties().ToDictionary(r => Key(r.wPropId), r => r);
        byte[]? Bytes(string key) => values.TryGetValue(key, out var r) ? r.wPropType == PropertyTypeName.PtypBinary ? pc.GetBytesProperty(r.wPropId) : pc.GetExternalRecordData(r) : null;
        DateTime Time(string key) => values.TryGetValue(key, out var r) ? pc.GetDateTimeProperty(r.wPropId) ?? Epoch : Epoch;
        // Outlook would show one date of it. No item expects this line.
        void Large(byte[] pattern, int limit = SeriesSize.Limit) { if (pattern.Length > limit) l.Add("pattern of too many bytes"); }

        foreach (var (key, record) in values)
        {
            if (DerivedValues.NotCompared.ContainsKey(key) && !(key == "3007" && !Reverse.Items.ContactItemReader.IsContactClass(kind) || key == "3008" && !kind.StartsWith("IPM.DistList", StringComparison.OrdinalIgnoreCase))) continue;
            switch (key)
            {
                case "0041" or "0C19": l.Text(key, OneOff(Bytes(key))); continue;
                case "3A41" or "3A42" or "C8516" or "C8517" or "T810F" when kind != "IPM.Appointment": l.Add($"{key}={DayOf(Time(key))}"); continue;
                case "A8085" or "A8095" or "A80A5": l.Text(key, OneOff(Bytes(key))); continue;
                case "A8028": l.Text(key, string.Join(",", System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(Bytes(key)).ToArray())); continue;
                case "A8054" or "A804C": continue;   // with the members
                case "A8055": Members(Bytes(key)!, Bytes("A8054"), (int)values["A804C"].dwValueHnid, store, textsOfContact, l); continue;
                case "C8540": l.Text("fields", string.Join("\0", FieldNames(Bytes(key)!))); continue;
                case "S:Keywords" or "3A58": l.Add(key + "=" + string.Join("\0", PropertyContext.DeserializeMultiString(Bytes(key)!))); continue;
                case "3A70": { int n = 0; foreach (byte[] one in Many(Bytes(key)!)) l.Add($"certificate {n++}={Certificate(one)}"); continue; }
                case "T8116": Pattern(Bytes(key)!, 0, l, task: true); Large(Bytes(key)!, SeriesSize.TaskLimit); continue;
                case "P8216": Series(Bytes(key)!, l); Large(Bytes(key)!); continue;
                case "P825E": l.Text("zone at start", ZoneName(Bytes(key)!)); l.Number("offset at start", Offset(Bytes(key)!, Time("P820D"))); continue;
                case "P825F": l.Text("zone at end", ZoneName(Bytes(key)!)); l.Number("offset at end", Offset(Bytes(key)!, Time("P820E"))); continue;
                case "P8260": l.Text("zone of repeats", ZoneName(Bytes(key)!)); l.Add("offsets of repeats=" + Offsets(Time("P820D"), t => Offset(Bytes(key)!, t))); continue;
                case "P8233": l.Number("offset of old repeats", Clock(Bytes(key)!, 0, 14, 32, Time("P820D"))); continue;
                case "0037" when pc.GetStringProperty(record.wPropId) is { } s: l.Add("0037=" + (s is ['\u0001', _, ..] ? s[2..] : s)); continue;
            }
            l.Add($"{key}={Value(pc, record)}");
        }
        if (Reverse.Items.ContactItemReader.IsContactClass(kind)) AddSubject(); else if (kind == "IPM.Appointment") AddSubject();
        void AddSubject() { if (!values.ContainsKey("0037")) l.Add("0037="); }

        if ((DerivedValues.WrongInPeople(item, names) ?? DerivedValues.WrongInFiles(item, names)) is { } wrong) l.Add($"contradicts itself={wrong}");
        Inside(item, "");
        l.Sort(StringComparer.Ordinal);
        return l;

        // The people and files of the item, and of each date of a series that is different.
        void Inside(MessageObject of, string date)
        {
            if (of.RecipientCount > 0)
            {
                var table = of.RecipientsTable;
                for (int i = 0; i < of.RecipientCount; i++)
                    l.Add($"{date}person {i}={table.GetStringProperty(i, PropertyID.PidTagDisplayName)}|{table.GetStringProperty(i, PropertyID.PidTagEmailAddress)}|{table.GetInt32Property(i, PropertyID.PidTagRecipientType)}|"
                        + $"{table.GetInt32Property(i, (PropertyID)0x5FFF)}|{((table.GetInt32Property(i, (PropertyID)0x5FFD) ?? 0) & ~1) switch { 0 => "", 2 => "organizer", 0x10 => "own answer", 0x20 => "not on this date", var other => $"{other}" }}");
            }
            int files = 0;
            for (int i = 0; i < of.AttachmentCount; i++)
            {
                AttachmentObject attachment = of.GetAttachmentObject(i);
                PropertyContext a = attachment.PC;
                int method = a.GetInt32Property(PropertyID.PidTagAttachMethod) ?? 0;
                if (method == 5)
                {
                    Note one = attachment.OpenMessage();
                    string day = Changed(one, a, names, l, item.PC.GetBooleanProperty((PropertyID)names.FirstOrDefault(n => n.Value == "P8215").Key) == true) + " ";
                    foreach (string shown in new[] { "0E04", "0E03", "0E02" }) l.Text(day + shown, one.PC.GetStringProperty((PropertyID)Convert.ToUInt16(shown, 16)));
                    Inside(one, day);
                    continue;
                }
                if (a.GetAllProperties().Exists(p => Key(p.wPropId) == "S:" + AttachmentWriter.MadeUpName)) l.Add($"{date}name of file {files}=ours");
                bool isPhoto = a.GetBooleanProperty(PropertyID.PidTagAttachmentContactPhoto) == true && a.GetStringProperty(PropertyID.PidTagAttachLongFilename)?.StartsWith("ContactPicture.", StringComparison.Ordinal) == true;
                if (!isPhoto && Calendar.PictureLink.Of(a) is { } picture) l.Add($"{date}link of file {files}={picture}");
                string content = a.GetBytesProperty(PropertyID.PidTagAttachData) is { } bytes ? Hash(bytes) : "";
                if (isPhoto) { l.Add("photo=" + content); l.Text("type of photo", a.GetStringProperty(PropertyID.PidTagAttachMimeTag)); }
                else l.Add($"{date}file {files++}={a.GetStringProperty(PropertyID.PidTagAttachLongFilename)}|{a.GetStringProperty(PropertyID.PidTagAttachMimeTag)}|{method}|{a.GetStringProperty(PropertyID.PidTagAttachLongPathname)}|{content}");
            }
        }
    }

    // The day that begins at this moment on this computer. Where the clock skips midnight, a day begins later.
    private static string DayOf(DateTime utc)
    {
        DateTime Clock(DateTime t) => TimeZoneInfo.ConvertTimeFromUtc(t, TimeZoneInfo.Local);
        DateTime clock = Clock(utc);
        return clock.ToString(clock.TimeOfDay == default || utc > Epoch && Clock(utc.AddMinutes(-1)).Date < clock.Date ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }

    private static string Value(PropertyContext pc, PropertyContextRecord r) => r.wPropType switch
    {
        PropertyTypeName.PtypString => pc.GetStringProperty(r.wPropId) ?? "",
        PropertyTypeName.PtypTime => Stamp(pc.GetDateTimeProperty(r.wPropId) ?? Epoch),
        PropertyTypeName.PtypBinary => Convert.ToHexString(pc.GetBytesProperty(r.wPropId) ?? []),
        PropertyTypeName.PtypFloating64 => (pc.GetFloat64Property(r.wPropId) ?? 0).ToString(CultureInfo.InvariantCulture),
        PropertyTypeName.PtypBoolean => (r.dwValueHnid & 1).ToString(CultureInfo.InvariantCulture),
        PropertyTypeName.PtypInteger16 => ((short)r.dwValueHnid).ToString(CultureInfo.InvariantCulture),
        PropertyTypeName.PtypInteger32 or PropertyTypeName.PtypFloating32 or PropertyTypeName.PtypErrorCode => ((int)r.dwValueHnid).ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToHexString(pc.GetExternalRecordData(r)),
    };

    /// <summary>The same text for a value that is to be written.</summary>
    internal static string TextOf(MeetingValue v) => KeptItemValues.NameOf(v) switch
    {
        "0041" or "0C19" => OneOff(v.Data) ?? "",
        "C8540" => string.Join("\0", FieldNames(v.Data)),
        _ => v.Type switch
        {
            PropertyTypeName.PtypString => Encoding.Unicode.GetString(v.Data),
            PropertyTypeName.PtypTime => Stamp(DateTime.FromFileTimeUtc(BitConverter.ToInt64(v.Data))),
            PropertyTypeName.PtypFloating64 => BitConverter.ToDouble(v.Data).ToString(CultureInfo.InvariantCulture),
            PropertyTypeName.PtypBoolean => (v.Data[0] & 1).ToString(CultureInfo.InvariantCulture),
            PropertyTypeName.PtypInteger16 => BitConverter.ToInt16(v.Data).ToString(CultureInfo.InvariantCulture),
            PropertyTypeName.PtypInteger32 => BitConverter.ToInt32(v.Data).ToString(CultureInfo.InvariantCulture),
            _ => Convert.ToHexString(v.Data),
        },
    };

    // MS-OXCDATA 2.2.5.1: flags, the mark of a plain address, version, flags, and three texts.
    internal static string? OneOff(byte[]? entry)
    {
        if (entry is null || entry.Length < 24 || Convert.ToHexString(entry, 4, 16) != "812B1FA4BEA310199D6E00DD010F5402") return "another form: " + Convert.ToHexString(entry ?? []);
        return string.Join('|', Encoding.Unicode.GetString(entry, 24, entry.Length - 24).Split('\0').Take(3));
    }

    // MS-OXOABK 2.2.4.36: each setting is a tag, the length of all of it, and data. Tag 3 is the certificate.
    private static string Certificate(byte[] value)
    {
        string hash = ""; var others = new List<string>();
        for (int at = 0; at < value.Length;)
        {
            int tag = BitConverter.ToUInt16(value, at), length = BitConverter.ToUInt16(value, at + 2);
            if (length < 4 || at + length > value.Length) return "damaged";
            byte[] data = value[(at + 4)..(at + length)];
            if (tag == 3) hash += Hash(data); else others.Add($"{tag}:{(data.Length == 4 ? BitConverter.ToInt32(data) : Hash(data))}");
            at += length;
        }
        return $"{hash}|{string.Join(' ', others)}";
    }

    private static List<byte[]> Many(byte[] data)
    {
        int count = BitConverter.ToInt32(data);
        int[] at = Enumerable.Range(0, count).Select(i => BitConverter.ToInt32(data, 4 + 4 * i)).Append(data.Length).ToArray();
        return Enumerable.Range(0, count).Select(i => data[at[i]..at[i + 1]]).ToList();
    }

    internal const string GroupMark = "\u0001group";

    // A member is a contact of this file, a group of it or a plain address, and the plain address stands in a second list in any case.
    private static void Members(byte[] data, byte[]? plain, int checksum, byte[]? store, Func<uint, string?> textsOfContact, Lines l)
    {
        List<byte[]> members = Many(data), addresses = plain is null ? new() : Many(plain);
        bool agree = members.Count == addresses.Count && (uint)checksum == Crc(members.SelectMany(m => m));
        for (int i = 0; i < addresses.Count; i++)
        {
            string? address = OneOff(addresses[i]);
            l.Add($"member {i}={address}");
            if (i >= members.Count) continue;
            byte[] entry = members[i][21..];
            if ((members[i][20] & 0x0F) == 4)
            {
                // The text of a group starts with a mark and its ID. That of a contact does not have the mark.
                string[] group = store is not null && entry.AsSpan(4, 16).SequenceEqual(store) ? textsOfContact(BitConverter.ToUInt32(entry, 20))?.Split('\0') ?? [] : [];
                l.Add($"member {i} is {(group is [GroupMark, var uid, ..] ? uid : "no group")}");
                agree &= members[i][20] == 0xB4;
                continue;
            }
            agree &= (members[i][20] & 0x0F) == 3
                ? store is not null && entry.AsSpan(4, 16).SequenceEqual(store) && textsOfContact(BitConverter.ToUInt32(entry, 20))?.Split('\0').Contains(address!.EndsWith("|SMTP|", StringComparison.Ordinal) ? address[..^6] : address.Split('|')[^1]) == true
                : OneOff(entry) == address;
        }
        l.Flag("members agree", agree);
    }

    // MS-OXOCFG 2.2.7.1.3: of each field, the number of characters and the name stand after the first ten bytes.
    internal static IEnumerable<string> FieldNames(byte[] data) => Fields(data).Select(f => f.Name);

    internal const int PercentField = 2, DurationField = 6;
    /// <param name="data">The definition of the fields.</param>
    /// <returns>Each name, and the kind that Outlook shows it as (the internal type after the five texts).</returns>
    internal static IEnumerable<(string Name, int Kind)> Fields(byte[] data)
    {
        int at = 6;
        for (int i = BitConverter.ToInt32(data, 2); i > 0; i--)
        {
            int length = BitConverter.ToUInt16(data, at + 10);
            string name = Encoding.Unicode.GetString(data, at + 12, 2 * length);
            at += 12 + 2 * length;
            for (int text = 0; text < 5; text++) at += 1 + data[at];   // the name again, a formula, a rule and its texts
            int kind = BitConverter.ToInt32(data, at);
            at += 4;
            for (int size = BitConverter.ToInt32(data, at); size != 0; size = BitConverter.ToInt32(data, at)) at += 4 + size;
            at += 4;
            yield return (name, kind);
        }
    }

    // The checksum of ISO 8802-3, but from 0 and not turned around at the end (MS-OXOCNTC 2.2.2.2.3). Divides bit by bit, from the high end.
    internal static uint Crc(IEnumerable<byte> data, uint crc = 0)
    {
        static uint Turned(uint v, int bits) { uint t = 0; for (int i = 0; i < bits; i++) t |= (v >> i & 1) << bits - 1 - i; return t; }
        crc = Turned(crc, 32);
        foreach (byte b in data)
            for (uint bits = Turned(b, 8), i = 8; i-- > 0;) crc = (crc >> 31 ^ bits >> (int)i & 1) != 0 ? crc << 1 ^ 0x04C11DB7 : crc << 1;
        return Turned(crc, 32);
    }

    // MS-OXOCAL 2.2.1.44.1.1: where the first date stands in the rhythm, counted from the first day of 1601.
    internal static bool InStep(byte[] series)
    {
        var l = new Lines();
        Pattern(series, 0, l);
        return !l.Contains(OutOfStep);
    }
    private const string OutOfStep = "repeat is out of step=1";
    private static uint Step(int often, uint every, uint week, DateTime first)
    {
        long days = (first - Epoch).Days;
        if (often == 0x200A) return (uint)(days * 1440 % every);
        if (often == 0x200B) return (uint)((days - ((long)first.DayOfWeek - week + 7) % 7) % (7 * every) * 1440);
        return (uint)(Epoch.AddMonths((int)(((first.Year - 1601) * 12 + first.Month - 1) % every)) - Epoch).Days * 1440;
    }

    private static DateTime Minutes(uint value) => Epoch.AddMinutes(value);

    // MS-OXOCAL 2.2.1.44.1. Gives the place where the pattern ends.
    private static int Pattern(byte[] data, int at, Lines l, bool task = false)
    {
        uint Four() { at += 4; return BitConverter.ToUInt32(data, at - 4); }
        int Two() { at += 2; return BitConverter.ToUInt16(data, at - 2); }
        Two(); Two();
        int often = Two(), type = Two(); Two(); uint step = Four();
        uint every = Four(); Four();
        string which = "";
        if (type == 1) which = $"days {Four()}";
        else if (type is 2 or 4) which = $"day {Four()}";
        else if (type == 3) which = $"days {Four()} number {Four()}";
        uint end = Four(), count = Four(), week = Four();
        if (type == 1) which += $" week from {week}";
        var left = Enumerable.Range(0, (int)Four()).Select(_ => Four()).ToList();
        // A task has no other place that says to which day a date was moved.
        var moved = Enumerable.Range(0, (int)Four()).Select(_ => Four()).ToList();
        uint first = Four(), last = Four();
        string kind = often switch { 0x200A => "day", 0x200B => "week", 0x200C => "month", 0x200D => "year", _ => "?" };
        l.Add($"repeat={kind} every {(often == 0x200A ? every / 1440 : every)} {which}".TrimEnd());
        l.Add("repeat ends=" + (end is 0x2023 or 0xFFFFFFFF ? "never" : end == 0x2022 ? $"after {count} on {Minutes(last):yyyy-MM-dd}" : $"on {Minutes(last):yyyy-MM-dd} with {count}"));
        if (every == 0 || step != Step(often, every, week, Minutes(first))) l.Add(OutOfStep);
        l.Add($"repeat starts={Minutes(first):yyyy-MM-dd}");
        foreach (uint day in left) l.Add($"left out {Minutes(day):yyyy-MM-dd}=1");
        if (task) foreach (uint day in moved) l.Add($"moved to {Minutes(day):yyyy-MM-dd HH:mm}=1");
        return at;
    }

    // MS-OXOCAL 2.2.1.44.5: the pattern, the time of day, and what is different on some dates.
    private static void Series(byte[] data, Lines l, bool empty = false)
    {
        int at = Pattern(data, 0, l) + 8;
        uint Four() { at += 4; return BitConverter.ToUInt32(data, at - 4); }
        int Two() { at += 2; return BitConverter.ToUInt16(data, at - 2); }
        uint from = Four(), to = Four();
        l.Number("clock start", from); l.Number("clock length", to - from);
        var changes = new List<(string Key, int Flags)>();
        for (int i = Two(); i > 0; i--)
        {
            DateTime start = Minutes(Four()), end = Minutes(Four());
            string key = $"date {Minutes(Four()):yyyy-MM-dd HH:mm}";
            int flags = Two();
            changes.Add((key, flags));
            l.Add($"{key} moved={Stamp(start)}|{Stamp(end)}");
            void Skip() { Two(); int size = Two(); at += size; }
            if ((flags & 0x1) != 0) Skip();
            if ((flags & 0x2) != 0) l.Number($"{key} state", Four());
            if ((flags & 0x4) != 0) l.Number($"{key} minutes", (int)Four());
            if ((flags & 0x8) != 0) l.Number($"{key} reminder", Four());
            if ((flags & 0x10) != 0) Skip();
            if ((flags & 0x20) != 0) l.Number($"{key} busy", Four());
            if ((flags & 0x40) != 0) l.Number($"{key} files", Four());
            if ((flags & 0x80) != 0) l.Number($"{key} all day", Four());
            if ((flags & 0x100) != 0) Four();
        }
        void Block() { int size = (int)Four(); at += size; }
        Block();
        foreach (var (key, flags) in changes)
        {
            Block();
            Block();
            if ((flags & 0x11) == 0) continue;
            at += 12;
            string Wide() { int length = Two(); at += 2 * length; return Encoding.Unicode.GetString(data, at - 2 * length, 2 * length); }
            if ((flags & 0x1) != 0) Said("subject", Wide());
            if ((flags & 0x10) != 0) Said("location", Wide());
            void Said(string what, string text) { if (empty) l.Add($"{key} {what}={text}"); else l.Text($"{key} {what}", text); }
            Block();
        }
    }

    /// <summary>One date of a series that is different. What is null is as in the series.</summary>
    internal sealed record Different(DateTime Was, DateTime Start, DateTime End, string? Subject, string? Place, long? Busy, long? WholeDay);

    /// <summary>The first dates of a series, found by looking at each day by itself, those that are taken out, and those that are different.</summary>
    /// <remarks>Days and weeks come round again within 400 dates. Months do when each step has met each weekday and each leap year, in 28 years or more.</remarks>
    internal static (List<DateTime> Dates, DateTime Last, bool Ends, int? Count, HashSet<DateTime> Out, List<Different> Changed) DatesOf(byte[] data)
    {
        var l = new Lines();
        Series(data, l, empty: true);
        string Said(string start) => l.Single(x => x.StartsWith(start, StringComparison.Ordinal))[start.Length..];
        DateTime Day(string text) => DateTime.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        string[] repeat = Said("repeat=").Split(' '), ends = Said("repeat ends=").Split(' ');
        long After(string word) => Array.IndexOf(repeat, word, 1) is >= 0 and var i ? long.Parse(repeat[i + 1], CultureInfo.InvariantCulture) : -1;
        long every = After("every"), mask = After("days"), day = After("day"), number = After("number"), week = After("from");
        bool even = week >= 0 || mask < 0 && day < 0;
        int most = even ? 400 : int.MaxValue, months = (int)Math.Clamp(every, 1, 4800), years = even ? 3000 : Math.Min(400, 336 / (int)System.Numerics.BigInteger.GreatestCommonDivisor(336, months) * months / 12);
        DateTime first = Day(Said("repeat starts=")), last = ends[0] == "on" ? Day(ends[1]) : first.AddYears(Math.Min(years, 9990 - first.Year));
        int? count = ends[0] == "after" ? int.Parse(ends[1], CultureInfo.InvariantCulture) : null;
        TimeSpan clock = TimeSpan.FromMinutes(long.Parse(Said("clock start="), CultureInfo.InvariantCulture));
        bool Named(DateTime d) => (mask & 1L << (int)d.DayOfWeek) != 0;
        bool Has(DateTime d)
        {
            int passed = (d.Year - first.Year) * 12 + d.Month - first.Month, length = DateTime.DaysInMonth(d.Year, d.Month);
            if (mask < 0 && day < 0) return (d - first).Days % every == 0;
            if (week >= 0)
            {
                DateTime Begin(DateTime of) { while ((int)of.DayOfWeek != week) of = of.AddDays(-1); return of; }
                return Named(d) && (Begin(d) - Begin(first)).Days / 7 % Math.Max(1, every) == 0;
            }
            if (passed % every != 0) return false;
            if (mask < 0) return d.Day == day || d.Day == length && day > length;
            var named = Enumerable.Range(1, length).Select(n => new DateTime(d.Year, d.Month, n)).Where(Named).ToList();
            return named.Count > 0 && (number == 5 ? named[^1] : named.ElementAtOrDefault((int)number - 1)) == d;
        }
        var dates = new List<DateTime>();
        for (DateTime d = first; d <= last && dates.Count < Math.Min(most, count ?? int.MaxValue); d = d.AddDays(1)) if (Has(d)) dates.Add(d + clock);
        var changed = new List<Different>();
        foreach (string line in l.Where(x => x.StartsWith("date ", StringComparison.Ordinal) && x.Contains(" moved=")))
        {
            string key = line[..line.IndexOf(" moved=", StringComparison.Ordinal)];
            string[] times = line[(key.Length + 7)..].Split('|');
            string? About(string what) => l.Find(x => x.StartsWith($"{key} {what}=", StringComparison.Ordinal))?[(key.Length + what.Length + 2)..];
            changed.Add(new(DateTime.ParseExact(key[5..], "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), DateTime.Parse(times[0], CultureInfo.InvariantCulture), DateTime.Parse(times[1], CultureInfo.InvariantCulture),
                About("subject"), About("location"), About("busy") is { } busy ? long.Parse(busy, CultureInfo.InvariantCulture) : null,
                About("all day") is { } whole ? long.Parse(whole, CultureInfo.InvariantCulture) : null));
        }
        return (dates, last, ends[0] == "on", count, l.Where(x => x.StartsWith("left out ", StringComparison.Ordinal)).Select(x => Day(x[9..19]) + clock).ToHashSet(), changed);
    }

    // The item that Outlook opens for a date that is different.
    private static string Changed(MessageObject date, PropertyContext holder, Dictionary<ushort, string> names, Lines l, bool wholeDays)
    {
        PropertyContext pc = date.PC;
        DateTime? replaces = holder.GetDateTimeProperty(PropertyID.PidTagExceptionReplaceTime);
        PropertyID Id(string key) => key.Length == 4 ? (PropertyID)Convert.ToUInt16(key, 16) : (PropertyID)names.FirstOrDefault(n => n.Value == key).Key;
        string? Text(string key) => pc.GetStringProperty(Id(key));
        DateTime? Time(string key) => pc.GetDateTimeProperty(Id(key));
        string key = $"date utc {Stamp(pc.GetDateTimeProperty(Id("P8228")) ?? Epoch)}";
        // MS-OXOCAL 2.2.10.1.6, 2.2.1.30 and 2.2.1.31: the same times stand in other places too.
        string subject = pc.GetStringProperty(PropertyID.PidTagSubject) is { } raw ? raw is ['\u0001', _, ..] ? raw[2..] : raw : "";
        DateTime? start = pc.GetDateTimeProperty(Id("P820D")), end = pc.GetDateTimeProperty(Id("P820E"));
        bool text = pc.GetStringProperty(PropertyID.PidTagBody) is not null, web = pc.GetRecordByPropertyID(PropertyID.PidTagHtml) is not null;
        string? wrong = replaces != pc.GetDateTimeProperty(Id("P8228")) ? "7FF9"
            : new[] { "P8235", "C8516", "C8502" }.FirstOrDefault(k => Time(k) != Time("0060")) ?? new[] { "P8236", "C8517" }.FirstOrDefault(k => Time(k) != Time("0061"))
            ?? (start is not { } begins || end is not { } ends || pc.GetInt32Property(Id("P8213")) != AppointmentWriter.LengthOf(begins, ends, pc.GetBooleanProperty(Id("P8215")) ?? wholeDays) || pc.GetInt32Property(Id("P8214")) != 0 ? "P8213"
            : Text("001A") != "IPM.OLE.CLASS.{00061055-0000-0000-C000-000000000046}" || pc.GetBooleanProperty((PropertyID)0x0002) != true || pc.GetInt32Property((PropertyID)0x0026) != 0 || (Text("0070") ?? "") != subject ? "0070"
            : pc.GetInt32Property((PropertyID)0x0E07) != (date.AttachmentCount > 0 ? 17 : 1) ? "0E07"
            : (pc.GetBooleanProperty(Id("P8206")) == true) != text || pc.GetInt32Property((PropertyID)0x3FDE) != (text ? 65001 : null) || pc.GetInt32Property((PropertyID)0x1016) != (web ? 3 : null) ? "P8206"
            : pc.GetBytesProperty(Id("P825E")) is not { } from || !from.AsSpan().SequenceEqual(pc.GetBytesProperty(Id("P825F"))) ? "P825F"
            // Outlook would show the date as a file of the series.
            : holder.GetInt32Property((PropertyID)0x7FFD) != 2 || holder.GetBooleanProperty((PropertyID)0x7FFE) != true || holder.GetBooleanProperty((PropertyID)0x7FFF) != false || holder.GetInt32Property((PropertyID)0x7FFA) != 0 ? "7FFE"
            : holder.GetStringProperty(PropertyID.PidTagDisplayName) != "Untitled" || holder.GetInt32Property(PropertyID.PidTagAttachFlags) != 0 || holder.GetRecordByPropertyID((PropertyID)0x3702) is null || holder.GetStringProperty((PropertyID)0x3702) is { Length: > 0 } ? "3001"
            : DerivedValues.WrongInPeople(date, names) ?? DerivedValues.WrongInFiles(date, names));
        if (wrong is not null) l.Add($"{key} contradicts itself={wrong}");
        // Only a value that an export had kept can be here.
        foreach (PropertyContextRecord r in pc.GetAllProperties())
            if (DerivedValues.Name(r.wPropId, names) is var other && !OfDate.Contains(other) && !DerivedValues.NotCompared.ContainsKey(other)) l.Add($"{key} {other}={Value(pc, r)}");
        l.Add($"{key} own={pc.GetInt32Property(Id("C8501"))}|{pc.GetBooleanProperty(Id("C8503"))}|{pc.GetBooleanProperty(Id("P8215"))}|{Stamp(holder.GetDateTimeProperty((PropertyID)0x7FFB) ?? Epoch)}|{Stamp(holder.GetDateTimeProperty((PropertyID)0x7FFC) ?? Epoch)}|{(pc.GetBytesProperty(Id("P825E")) is { } zoned ? ZoneName(zoned) : null)}");
        l.Add($"{key} item={Stamp(start ?? Epoch)}|{Stamp(end ?? Epoch)}|{subject}|{Text("P8208")}"
            + $"|{pc.GetInt32Property(Id("P8205"))}|{pc.GetInt32Property(PropertyID.PidTagImportance)}|{pc.GetInt32Property(Id("P8201")) ?? 0}");
        foreach (string zone in new[] { "P825E", "P825F" })
            if (pc.GetBytesProperty(Id(zone)) is { } rules && (zone == "P825E" || !rules.AsSpan().SequenceEqual(pc.GetBytesProperty(Id("P825E"))))) l.Number($"{key} offset", Offset(rules, pc.GetDateTimeProperty(Id("P820D")) ?? Epoch));
        l.Add($"{key} in the calendar={Stamp(Time("0060") ?? Epoch)}|{Stamp(Time("0061") ?? Epoch)}");
        string?[] meeting = new[] { "P8217", "P8218", "P8207" }.Select(k => pc.GetInt32Property(Id(k))?.ToString(CultureInfo.InvariantCulture)).ToArray();
        if (meeting.Any(v => v is not null)) l.Add($"{key} answer={string.Join("|", meeting)}");
        foreach (string k in new[] { "0042", "0C1A", "0064", "0C1E", "0065", "0C1F" }) l.Text($"{key} {k}", Text(k));
        foreach (string k in new[] { "0041", "0C19" }) if (pc.GetBytesProperty(Id(k)) is { } entry) l.Add($"{key} {k}={OneOff(entry)}");
        foreach (string k in new[] { "0039", "0E06" }) l.Time($"{key} {k}", Time(k));
        foreach (string k in new[] { "P8229", "P825A" }) if (pc.GetBooleanProperty(Id(k)) is { } yes) l.Flag($"{key} {k}", yes);
        if (pc.GetStringProperty(PropertyID.PidTagBody) is { } body) l.Add($"{key} text={body}|{(pc.GetBytesProperty(PropertyID.PidTagHtml) is { } html ? Encoding.UTF8.GetString(html) : "")}");
        return key;
    }

    // MS-OXOCAL 2.2.1.41: the rule of the year says when the clocks change. Gives the minutes that the zone is ahead of UTC.
    private static string ZoneName(byte[] data) => Encoding.Unicode.GetString(data, 8, 2 * BitConverter.ToUInt16(data, 6));

    internal static long Offset(byte[] data, DateTime utc)
    {
        int name = BitConverter.ToUInt16(data, 6), at = 8 + 2 * name, count = BitConverter.ToUInt16(data, at);
        at += 2;
        for (int i = 0; i < count; i++, at += 66)
        {
            if ((BitConverter.ToUInt16(data, at + 4) & 2) == 0 && i < count - 1) continue;   // not the rule that counts
            return Clock(data, at + 22, at + 34, at + 50, utc);
        }
        return 0;
    }

    // At the start and in the middle of every month of its year.
    private static string Offsets(DateTime start, Func<DateTime, long> offset) =>
        string.Join(" ", Enumerable.Range(1, 12).Select(m => new DateTime(start.Year, m, 15, 12, 0, 0, DateTimeKind.Utc)).Prepend(start).Select(offset));

    // One rule can say this: no change in the year of the start, or one to and one back. Otherwise it has the offset of the start.
    private static bool Regular(TimeZoneInfo zone, DateTime start)
    {
        var year = Enumerable.Range(0, 366).Select(d => zone.GetUtcOffset(new DateTime(start.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(d))).ToList();
        return year.Zip(year.Skip(1)).Count(p => p.First != p.Second) is 0 or 2 && year[0] == year[^1];
    }

    // Three numbers of minutes, and the two dates when the clocks change.
    private static long Clock(byte[] data, int numbers, int standardFrom, int daylightFrom, DateTime utc)
    {
        int bias = BitConverter.ToInt32(data, numbers), standard = BitConverter.ToInt32(data, numbers + 4), daylight = BitConverter.ToInt32(data, numbers + 8);
        DateTime clock = utc.AddMinutes(-bias - standard);
        DateTime? toStandard = Change(standardFrom, clock.Year), toDaylight = Change(daylightFrom, clock.Year);
        if (toStandard is not { } off || toDaylight is not { } on) return -bias - standard;
        off = off.AddMinutes(daylight - standard);   // told in summer time
        bool summer = on < off ? clock >= on && clock < off : clock >= on || clock < off;
        return -bias - (summer ? daylight : standard);

        DateTime? Change(int p, int year)
        {
            int N(int i) => BitConverter.ToUInt16(data, p + 2 * i);
            int fixedYear = N(0), month = N(1), weekday = N(2), week = N(3);
            if (month == 0) return null;
            TimeSpan time = new(0, N(4), N(5), N(6), N(7));
            if (fixedYear != 0) return new DateTime(year, month, week) + time;
            var day = new DateTime(year, month, 1);
            day = day.AddDays((weekday - (int)day.DayOfWeek + 7) % 7 + 7 * (week - 1));
            while (day.Month != month) day = day.AddDays(-7);
            return day + time;
        }
    }
}
