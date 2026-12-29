// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Mail2Pst.Core.Msf;
using Mail2Pst.Core.OutlookCategories;

namespace Mail2Pst.Core.Reverse;

/// <param name="OutlookColor">1 to 25 as in Outlook. Null when the category has no colour.</param>
/// <param name="Original">The colour of a Thunderbird tag that this category was made from, while it still has the nearest colour of Outlook.</param>
public sealed record TagEntry(string Key, string Name, int? OutlookColor, string? Original = null)
{
    internal string? Hex => Original ?? (OutlookColor is { } colour ? OlCategoryColorMap.Hex(colour) : null);
}

/// <summary>
/// Gives every category of an export its own Thunderbird key: <c>cmtag</c> and the UTF-8 bytes of the name, with
/// <c>_hh</c> for everything outside a-z and 0-9. The name can thus be read from the mail alone, also when the mail was
/// moved. Every name is written like this, also one that could be a key itself or that Thunderbird has a tag for: the
/// user can have another tag under that key, or a new name for it. The file next to the mail adds the colours.
/// </summary>
public sealed class TagTable
{
    /// <summary>Thunderbird would show the file as a mail folder without the full stop in front.</summary>
    internal const string FileName = ".continumail-tags.json";
    private const string Prefix = "cmtag";
    private const string Separator = "__";      // Encode never writes two in a row
    private const int MaxFileSize = 16 << 20;
    private static readonly UTF8Encoding Strict = new(false, throwOnInvalidBytes: true);

    private readonly Dictionary<string, string?> _keys = new(StringComparer.Ordinal);                   // by name
    private readonly Dictionary<string, string> _colours = new(StringComparer.Ordinal);                // from the mail, by key
    private readonly HashSet<string> _noted = new(StringComparer.Ordinal);      // the keys that a mail noted
    private readonly List<TagEntry> _entries = [];

    public IReadOnlyList<TagEntry> Entries => _entries;

    /// <summary>Null when the name is no text. The same name always gets the same key.</summary>
    public string? KeyFor(string category) => KeyFor(category, null);

    /// <summary>With the note of a mail, which can hold another colour than Outlook's list, or tell tags with one name apart.</summary>
    internal string? KeyFor(string category, TagIdentity? tag)
    {
        if (tag is not null && Encode(category) is { } plain)
        {
            string own = tag.Id is null ? plain : plain + Separator + tag.Id;
            if (tag.Id is null) KeyFor(category, null);
            else if (!_entries.Exists(e => e.Key == own)) _entries.Add(new(own, category, null));
            _noted.Add(own);
            if (tag.Hex is not null) _colours.TryAdd(own, tag.Hex);
            return own;
        }
        if (_keys.TryGetValue(category, out string? key)) return key;
        _keys[category] = key = Encode(category);
        if (key is not null) _entries.Add(new(key, category, null));
        return key;
    }

    internal static string? Encode(string name)
    {
        byte[] bytes;
        try { bytes = Strict.GetBytes(name); }
        catch (EncoderFallbackException) { return null; }
        if (bytes.Length == 0) return null;
        static bool Stays(byte b) => char.IsAsciiLetterLower((char)b) || char.IsAsciiDigit((char)b);
        bool all = bytes.All(Stays);        // then the first one shows that this is a key of ours and no word
        var key = new StringBuilder(Prefix);
        for (int i = 0; i < bytes.Length; i++)
            if (Stays(bytes[i]) && !(all && i == 0)) key.Append((char)bytes[i]);
            else key.Append('_').Append(Convert.ToHexStringLower(bytes, i, 1));
        return key.ToString();
    }

    /// <summary>The name in an encoded key. Null for every key that <see cref="KeyFor"/> does not make.</summary>
    internal static string? Decode(string key)
    {
        if (IdOf(key) is not null) key = key[..^10];
        if (!key.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var bytes = new List<byte>(key.Length);
        for (int i = Prefix.Length; i < key.Length; i++)
        {
            if (key[i] != '_') { if (key[i] > 0x7F) return null; bytes.Add((byte)key[i]); continue; }
            if (i + 2 >= key.Length || !char.IsAsciiHexDigit(key[i + 1]) || !char.IsAsciiHexDigit(key[i + 2])) return null;
            bytes.Add(Convert.ToByte(key.Substring(i + 1, 2), 16));
            i += 2;
        }
        try
        {
            string name = Strict.GetString(bytes.ToArray());
            return Encode(name) == key ? name : null;
        }
        catch (DecoderFallbackException) { return null; }
    }

    /// <summary>What tells this key of ours apart from others with the same name. Null when it has no such part.</summary>
    internal static string? IdOf(string key) =>
        key.Length > Prefix.Length + 10 && key.StartsWith(Prefix, StringComparison.Ordinal) && key.AsSpan(key.Length - 10, 2) is Separator && TagIdentity.IdForm().IsMatch(key[^8..]) ? key[^8..] : null;

    /// <summary>What the key itself says. A key that is not ours is taken as the name.</summary>
    internal static string NameOf(string key) => Decode(key) ?? MsfTagDefaults.BuiltinLabels.GetValueOrDefault(key, key);

    /// <summary>
    /// Stands for "no colour" in the settings. Thunderbird can show a tag without one, but does not import it. This grey
    /// can be read on a light and on a dark background. It is known again by its capital and small letters: Thunderbird
    /// keeps them, and writes every colour that the user chooses in small letters, also this one.
    /// </summary>
    internal const string NoColour = "#7D7d7F";

    internal static bool IsNoColour(string key, string colour) =>
        colour == NoColour && Decode(key) is not null;

    internal void Colour(IReadOnlyDictionary<string, int> colours, IReadOnlyDictionary<string, string>? originals = null, IReadOnlySet<string>? shared = null)
    {
        for (int i = 0; i < _entries.Count; i++)
            // 0 is a category that has no colour in Outlook. A colour that Outlook has now counts, unless it is the one that Outlook showed for the tag.
            if (_colours.TryGetValue(_entries[i].Key, out string? hex) && OlCategoryColorMap.TryNearestIndex(hex, out int own) &&
                (!Has(_entries[i].Name, out int now) || now == own || Ours(_entries[i].Name)))
                _entries[i] = _entries[i] with { OutlookColor = own, Original = hex.Equals(OlCategoryColorMap.Hex(own), StringComparison.OrdinalIgnoreCase) ? null : hex };
            else if (_noted.Contains(_entries[i].Key) && Ours(_entries[i].Name)) continue;     // a tag without a colour
            else if (Has(_entries[i].Name, out int colour)) _entries[i] = _entries[i] with { OutlookColor = colour == 0 ? null : colour, Original = (originals?.GetValueOrDefault(_entries[i].Name) ?? originals?.GetValueOrDefault(TagIdentity.Shown(_entries[i].Name))) };

        // The colour of another tag with this name, which the import gave to both.
        bool Ours(string name) => shared is not null && (shared.Contains(name) || shared.Contains(TagIdentity.Shown(name)));
        // Outlook's list has the name that Outlook got.
        bool Has(string name, out int colour) => colours.TryGetValue(name, out colour) || colours.TryGetValue(TagIdentity.Shown(name), out colour);
    }

    public void Write(string path)
    {
        using var file = new FileStream(path, FileMode.CreateNew);
        using var json = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true });
        json.WriteStartObject();
        json.WriteNumber("schemaVersion", 1);
        json.WriteStartArray("tags");
        foreach (TagEntry entry in _entries)
        {
            json.WriteStartObject();
            json.WriteString("key", entry.Key);
            json.WriteString("name", entry.Name);
            if (entry.Hex is { } colour) json.WriteString("color", colour);
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteEndObject();
    }

    /// <summary>
    /// Null when the file is damaged or of another version. Where the file and a key disagree about a name, the key
    /// counts, because it is in the mail.
    /// </summary>
    public static TagTable? Read(string path)
    {
        try
        {
            if (new FileInfo(path).Length > MaxFileSize) return null;
            using JsonDocument json = JsonDocument.Parse(File.ReadAllBytes(path));
            if (json.RootElement.GetProperty("schemaVersion").GetInt32() != 1) return null;
            var table = new TagTable();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement tag in json.RootElement.GetProperty("tags").EnumerateArray())
            {
                string? key = tag.GetProperty("key").GetString(), name = tag.GetProperty("name").GetString();
                if (key is null || name is null || !seen.Add(key)) return null;
                int? colour = null;
                string? original = null;
                if (tag.TryGetProperty("color", out JsonElement hex))
                {
                    if (hex.GetString() is not { } text || !OlCategoryColorMap.TryNearestIndex(text, out int index)) return null;
                    (colour, original) = (index, text is ['#', ..] && !text.Equals(OlCategoryColorMap.Hex(index), StringComparison.OrdinalIgnoreCase) ? text : null);
                }
                table._entries.Add(new(key, NameOf(key), colour, original));
            }
            return table;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The table of the export that a mail file belongs to: next to the file, or above its subfolders.</summary>
    internal static string? PathFor(string mailFile)
    {
        string? folder = Path.GetDirectoryName(Path.GetFullPath(mailFile));
        while (folder is not null && folder.EndsWith(".sbd", StringComparison.OrdinalIgnoreCase)) folder = Path.GetDirectoryName(folder);
        return folder is not null && Path.Combine(folder, FileName) is var path && File.Exists(path) ? path : null;
    }
}
