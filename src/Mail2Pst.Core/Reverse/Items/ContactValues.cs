// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Writing;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>All stored values of an item under short names: the number, "A" and "C" for the sets of contacts and of all items, and "S:" for a name.</summary>
internal sealed class ContactValues
{
    internal const string Field = "S:Thunderbird: ";
    private readonly PropertyContext _pc;
    private readonly Dictionary<string, PropertyContextRecord> _all = new(StringComparer.Ordinal);
    private readonly Dictionary<ushort, PropertyName> _named;

    public ContactValues(MessageObject item, Dictionary<ushort, string> names)
    {
        _pc = item.PC;
        _named = item.File.NameToIDMap.m_map.GroupBy(n => (ushort)n.Value).ToDictionary(g => g.Key, g => g.First().Key);
        foreach (PropertyContextRecord record in _pc.GetAllProperties())
            _all[(ushort)record.wPropId >= 0x8000 ? names.GetValueOrDefault((ushort)record.wPropId, $"?{(ushort)record.wPropId:X4}") : $"{(ushort)record.wPropId:X4}"] = record;
    }

    internal static Dictionary<ushort, string> Names(PSTFile file)
    {
        file.NameToIDMap.GetIDFromName(new PropertyName("x", Guid.Empty));   // reads the map
        var names = new Dictionary<ushort, string>();
        foreach (var (name, id) in file.NameToIDMap.m_map)
        {
            Guid set = name.PropertySetGuid;
            names[id] = name.IsStringIdentifier ? (set == PropertySetGuid.PS_PUBLIC_STRINGS ? "S:" : $"S:{set}:") + name.PropertyStringName
                : (set == PropertySetGuid.PSETID_Address ? "A" : set == PropertySetGuid.PSETID_Common ? "C" : set == PropertySetGuid.PSETID_Task ? "T" : $"{set}:") + ((uint)name.PropertyLongID).ToString("X4", CultureInfo.InvariantCulture);
        }
        return names;
    }

    public IEnumerable<string> Keys => _all.Keys;
    public bool Has(string key, PropertyTypeName type) => _all.TryGetValue(key, out var r) && r.wPropType == type;
    private bool IsText(string key) => Has(key, PropertyTypeName.PtypString) || Has(key, PropertyTypeName.PtypString8);

    /// <summary>The text as it is stored, also with half of a character pair, which a decoder would replace.</summary>
    public string? Raw(string key)
    {
        if (Has(key, PropertyTypeName.PtypString8)) return _pc.GetStringProperty(_all[key].wPropId);
        if (!Has(key, PropertyTypeName.PtypString)) return null;
        string text = new(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(_pc.GetExternalRecordData(_all[key]) ?? []));
        return key == "0037" && text is ['\u0001', _, ..] ? text[2..] : text;       // how long its "Re:" is
    }
    /// <summary>The text as a vCard can hold it. Null for a blank one.</summary>
    public string? Text(string key) => Clean(Raw(key));

    public int? Number(string key) => !_all.TryGetValue(key, out var r) ? null : r.wPropType switch
    {
        PropertyTypeName.PtypInteger32 => (int)r.dwValueHnid, PropertyTypeName.PtypInteger16 => (short)r.dwValueHnid, PropertyTypeName.PtypBoolean => (int)(r.dwValueHnid & 1), _ => null,
    };
    public DateTime? Time(string key) => Has(key, PropertyTypeName.PtypTime) ? _pc.GetDateTimeProperty(_all[key].wPropId) : null;
    public byte[]? Bytes(string key) => !_all.TryGetValue(key, out var r) || r.wPropType is PropertyTypeName.PtypObject ? null : r.wPropType == PropertyTypeName.PtypBinary ? _pc.GetBytesProperty(r.wPropId) : _pc.GetExternalRecordData(r);

    public List<string> RawTexts(string key) => Has(key, PropertyTypeName.PtypMultiString) || Has(key, PropertyTypeName.PtypMultiString8) ? StoredText.Names(_pc, _all[key], _pc.GetExternalRecordData(_all[key])) : [];
    public IEnumerable<string> Texts(string key) => RawTexts(key).Select(Clean).OfType<string>().Select(t => t.Trim());

    /// <summary>The value as a line that brings it back unchanged. Null for one that has no such form, or none at all.</summary>
    public MeetingValue? Whole(string key)
    {
        PropertyContextRecord r = _all[key];
        ushort id = (ushort)r.wPropId;
        PropertyName? name = id >= 0x8000 ? _named.GetValueOrDefault(id) : null;
        if (id >= 0x8000 && name is null) return null;
        byte[]? data = MeetingValue.DataOf(_pc, r) ?? (r.wPropType is MeetingValue.ManyNumbers or MeetingValue.ManyBinary or PropertyTypeName.PtypMultiString8 ? _pc.GetExternalRecordData(r) : null);
        return data is null ? null : new(name?.PropertySetGuid ?? Guid.Empty, name is null ? id : name.IsStringIdentifier ? 0 : (int)name.PropertyLongID, name?.IsStringIdentifier == true ? name.PropertyStringName : null, MeetingValue.TypeOf(r), data);
    }

    /// <summary>The values of a list of binary values.</summary>
    internal static List<byte[]> Many(byte[]? data)
    {
        if (data is null || data.Length < 4) return [];
        int count = BitConverter.ToInt32(data);
        if (count < 0 || count > (data.Length - 4) / 4) throw new System.IO.InvalidDataException("A list of values is damaged.");
        int[] at = Enumerable.Range(0, count).Select(i => BitConverter.ToInt32(data, 4 + 4 * i)).Append(data.Length).ToArray();
        return Enumerable.Range(0, count).Select(i => at[i] >= 0 && at[i] <= at[i + 1] && at[i + 1] <= data.Length ? data[at[i]..at[i + 1]] : throw new System.IO.InvalidDataException("A list of values is damaged.")).ToList();
    }

    /// <summary>Without what a text of a vCard cannot have: control characters, and half of a character pair. Outlook has \v for a line break in a paragraph.</summary>
    internal static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        bool clean = true;
        for (int i = 0; clean && i < text.Length; i++)
            if (char.IsSurrogatePair(text, i)) i++;
            else clean = !(char.IsControl(text[i]) && text[i] is not ('\t' or '\r' or '\n') || char.IsSurrogate(text[i]));
        if (clean) return text;
        var kept = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
            if (char.IsSurrogatePair(text, i)) kept.Append(text, i++, 2);
            else if (text[i] == '\v') kept.Append("\r\n");
            else if (char.IsSurrogate(text[i])) kept.Append('\uFFFD');
            else if (!char.IsControl(text[i]) || text[i] is '\t' or '\r' or '\n') kept.Append(text[i]);
        return string.IsNullOrWhiteSpace(kept.ToString()) ? null : kept.ToString();
    }
}
