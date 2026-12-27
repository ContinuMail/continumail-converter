// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Contacts;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>
/// Values of a contact that Thunderbird does not show, as lines at the end of its note, such as "Customer ID: 1234". A mark in
/// the card says which lines these are. The import takes each of them out again while it is as it was. A line that the user
/// changed is a text of the user, and what Outlook had stored for it is then not used.
/// </summary>
internal static class NoteLines
{
    internal const string Mark = KeptValues.Prefix + "NOTE:";

    /// <param name="Keys">The values that it says, as in <see cref="ContactValues"/>.</param>
    internal sealed record Line(string Text, IReadOnlyList<string> Keys);

    // The names are those of Outlook.
    private static readonly (string Key, string Label)[] Texts =
    [
        ("A8005", "File As"), ("3A19", "Office Location"), ("3A48", "Spouse/Partner"), ("3A4E", "Manager's Name"), ("3A30", "Assistant's Name"), ("3A43", "Hobbies"), ("A802C", "Phonetic first name"), ("A802D", "Phonetic last name"), ("A802E", "Phonetic company name"),
        ("3A0A", "Initials"), ("3A4A", "Customer ID"), ("3A00", "Account"), ("3A07", "Government ID Number"), ("3A10", "Organizational ID Number"), ("3A47", "Referred By"), ("3A0D", "Location"), ("3A49", "Computer Network Name"), ("3A4C", "FTP Site"),
        ("C8534", "Mileage"), ("C8535", "Billing Information"), ("A802B", "Web Page"), ("3A50", "Personal Web Page"), ("A80D8", "Internet Free-Busy Address"), ("3A0C", "Language"),
        ("A8080", "E-mail Display As"), ("A8090", "E-mail 2 Display As"), ("A80A0", "E-mail 3 Display As"), ("A801A", "Home Address"), ("A801B", "Business Address"), ("A801C", "Other Address"),
    ];
    private static readonly (string Key, string Label)[] Lists = [("S:Keywords", "Categories"), ("3A58", "Children"), ("C8539", "Companies")];
    private static readonly string[] Letters = ["3A15", "3A29", "3A27", "3A28", "3A2A", "3A26", "3A2B"], Private = ["0036", "C8506"], Importance = ["0017", "0026"];

    /// <param name="asked">The values that Thunderbird does not show.</param>
    internal static List<Line> Of(ContactValues v, ContactRecord c, IReadOnlySet<string> asked)
    {
        var lines = new List<Line>();
        void Add(string label, string? value, params IEnumerable<string> keys)
        {
            value = ContactValues.Clean(value) is { } text ? string.Join(", ", Split(text).Select(l => l.Trim()).Where(l => l.Length > 0)) : "";
            // Who that is in Exchange says nothing to a person.
            if (value.Length == 0 || value.Contains("/o=", StringComparison.OrdinalIgnoreCase)) return;
            lines.Add(new($"{label}: {value}", [.. keys.Where(k => v.Keys.Contains(k))]));
        }
        bool Is(params string[] keys) => keys.Any(asked.Contains);

        foreach (var (key, label) in Texts) if (Is(key)) Add(label, v.Text(key), key);
        foreach (var (key, label) in Lists) if (Is(key)) Add(label, string.Join(", ", v.Texts(key)), key);
        if (Is("3A4D")) Add("Gender", v.Number("3A4D") switch { 1 => "Female", 2 => "Male", _ => null }, "3A4D");
        foreach (var (block, label) in new[] { ("A808", "E-mail"), ("A809", "E-mail 2"), ("A80A", "E-mail 3") })
            // Of another kind than internet mail, such as a fax.
            if (Is(block + "3") && v.Text(block + "2") is { } kind && !kind.Equals("SMTP", StringComparison.OrdinalIgnoreCase) && !kind.Equals("EX", StringComparison.OrdinalIgnoreCase)) Add(label, v.Text(block + "3") is { } address ? $"{address} ({kind})" : null, block + "3");
        if (Is("A8022")) Add("Mailing Address", v.Number("A8022") switch { 1 => "Home", 2 => "Business", 3 => "Other", _ => null }, "A8022");
        if (Is(Letters)) Add("Mailing Address", v.Text("3A15") ?? string.Join(", ", new[] { "3A2B", "3A29", "3A2A", "3A27", "3A28", "3A26" }.Select(v.Text).OfType<string>()), Letters);
        if (Is(Private)) Add("Private", (v.Number("0036") ?? (v.Number("C8506") == 1 ? 2 : 0)) switch { 2 => "Yes", 1 => "Personal", 3 => "Confidential", _ => null }, Private);
        if (Is(Importance)) Add("Importance", (v.Number("0017"), v.Number("0026")) switch { (2, _) or (_, 1) => "High", (0, _) or (_, -1) => "Low", _ => null }, Importance);
        if (v.Keys.Any(k => asked.Contains(k) && ContactAccount.NameOf(k) == "flag")) Add("Flag", Flag(v, c), v.Keys.Where(k => ContactAccount.NameOf(k) == "flag"));
        if (v.Keys.Any(k => asked.Contains(k) && ContactAccount.NameOf(k) == "reminder")) Add("Reminder", Moment(v.Time("C8502") ?? v.Time("C8560")), v.Keys.Where(k => ContactAccount.NameOf(k) == "reminder"));
        // Outlook shows a field when the item has it in its list. Another one is a note of a program.
        Dictionary<string, int> own = Fields(v);
        foreach (string key in v.Keys.Where(k => asked.Contains(k) && k.StartsWith("S:", StringComparison.Ordinal) && !k.StartsWith(ContactValues.Field, StringComparison.Ordinal) && own.ContainsKey(k[2..])).Order(StringComparer.Ordinal)) Add(string.Join(' ', Split(key[2..])), Said(v, key, own[key[2..]]), key);

        return [.. lines.DistinctBy(l => l.Text)];
    }

    /// <summary>What the note says already is not said twice.</summary>
    internal static List<Line> NotIn(string? note, List<Line> lines)
    {
        HashSet<string> there = Split(note ?? "").Select(l => l.Trim()).ToHashSet(StringComparer.Ordinal);
        return lines.FindAll(l => !there.Contains(l.Text.Trim()));
    }

    /// <summary>The fields that the user made. Outlook has a list of them in the item.</summary>
    private static Dictionary<string, int> Fields(ContactValues v)
    {
        try { return v.Bytes("C8540") is { Length: > 0 } list ? ItemReadback.Fields(list).DistinctBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(f => f.Name, f => f.Kind, StringComparer.OrdinalIgnoreCase) : []; }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException) { return []; }
    }

    private static string? Said(ContactValues v, string key, int kind) =>
        (kind == ItemReadback.PercentField ? Percent(v, key) : kind == ItemReadback.DurationField && v.Number(key) is { } minutes ? minutes == 1 ? "1 minute" : string.Create(CultureInfo.InvariantCulture, $"{minutes} minutes") : null)
        ?? v.Text(key) ?? (v.Has(key, PropertyTypeName.PtypBoolean) ? v.Number(key) == 1 ? "Yes" : "No" : null) ?? v.Number(key)?.ToString(CultureInfo.InvariantCulture) ?? Moment(v.Time(key))
        ?? (v.Has(key, PropertyTypeName.PtypFloating64) ? BitConverter.ToDouble(v.Bytes(key)).ToString(CultureInfo.InvariantCulture) : v.Has(key, (PropertyTypeName)0x0006) ? (BitConverter.ToInt64(v.Bytes(key)) / 10000m).ToString(CultureInfo.InvariantCulture) : null)
        ?? (v.Texts(key).ToList() is { Count: > 0 } many ? string.Join(", ", many) : null);

    /// <summary>Outlook stores 25% as 0.25.</summary>
    private static string? Percent(ContactValues v, string key)
    {
        if (!v.Has(key, PropertyTypeName.PtypFloating64) || BitConverter.ToDouble(v.Bytes(key)) is var share && !double.IsFinite(share)) return null;
        return (Math.Abs(share) < 1e9 && (Math.Abs(share) > 1e-9 || share == 0) ? ((decimal)share * 100).ToString("0.####################", CultureInfo.InvariantCulture) : (share * 100).ToString(CultureInfo.InvariantCulture)) + "%";
    }

    /// <summary>On the clock of this computer, and which one that is.</summary>
    internal static string? Moment(DateTime? utc)
    {
        if (utc is not { Year: > 1601 and < 4500 } at) return null;
        DateTimeOffset here = TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)), TimeZoneInfo.Local);
        return here.ToString("yyyy-MM-dd HH:mm '(UTC'zzz')'", CultureInfo.InvariantCulture);
    }

    // MS-OXOFLAG 2.2: the dates of the task are days, and the common ones are the same as moments.
    private static string? Flag(ContactValues v, ContactRecord c)
    {
        static string? Day(DateTime? day) => day is { Year: > 1601 and < 4500 } d ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
        string? start = Day(v.Time("T8104")), due = Day(v.Time("T8105")), done = Day(v.Time("T810F"));
        bool completed = v.Number("1090") == 1 || v.Number("T811C") == 1;
        if (!completed && v.Number("1090") is not 2 && start is null && due is null && v.Text("C8530") is null) return null;
        string? title = v.Text("C85A4") is { } t && t != c.DisplayName && t != v.Text("0037") && t != v.Text("A8005") ? t : null;
        return string.Join(", ", new[] { v.Text("C8530") ?? "Follow up", title is null ? null : $"\"{title}\"", start is null ? null : "start " + start, due is null ? null : "due " + due, completed ? done is null ? "completed" : "completed " + done : null }.OfType<string>());
    }

    /// <summary>For the readback: the lines are those of the PST, and one that says a single text says exactly that one.</summary>
    internal static bool Hold(ContactValues v, IReadOnlyList<Line>? found, IEnumerable<string> kept)
    {
        List<Line> wanted = Read(kept)?.Lines ?? [];
        return found is not null && found.Select(l => l.Text).SequenceEqual(wanted.Select(l => l.Text)) && wanted.TrueForAll(l => l.Keys.Count > 0
            && (l.Keys is not [var key] || v.Text(key) is not { } text || Regex.Replace(l.Text, @"[\s,]", "").EndsWith(Regex.Replace(text, @"[\s,]", ""), StringComparison.Ordinal) || key.StartsWith("A80", StringComparison.Ordinal) && key.EndsWith('3')));
    }

    // ---- In the card ----

    private static string[] Split(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
    private static string Hash(string line) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(line.Trim())))[..12];

    /// <summary>The mark: the last lines of the note itself, so that a line which was moved above them can be told, and the lines of ours.</summary>
    internal static string MarkOf(string? note, IReadOnlyList<Line> lines) =>
        Mark + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new[] { Split(note ?? "").Where(l => !string.IsNullOrWhiteSpace(l)).TakeLast(8).Select(Hash).ToArray() }.Concat(lines.Select(l => l.Keys.Prepend(l.Text).ToArray()))));

    private static (HashSet<string> Above, List<Line> Lines)? Read(IEnumerable<string> kept)
    {
        if (kept.Where(l => l.StartsWith(Mark, StringComparison.Ordinal)).ToList() is not [var mark]) return null;
        try { return JsonSerializer.Deserialize<string[][]>(Convert.FromBase64String(mark[Mark.Length..])) is [var above, .. var lines] && lines.All(l => l.Length > 0 && l[0].Length > 0) ? ([.. above], [.. lines.Select(l => new Line(l[0], l[1..]))]) : null; }
        catch (Exception ex) when (ex is FormatException or JsonException) { return null; }
    }

    private static string Added(bool hasNote, IEnumerable<Line> lines) => (hasNote ? "\n\n" : "") + string.Join('\n', lines.Select(l => l.Text));

    /// <summary>The card with the lines behind its first note. Everything else in it stays as it is.</summary>
    internal static string Put(string card, IReadOnlyList<string> kept)
    {
        if (Read(kept) is not { } mark) return card;
        List<string> lines = [.. card.Replace("\r\n ", "").Split("\r\n", StringSplitOptions.RemoveEmptyEntries)];
        int at = lines.FindIndex(l => Regex.IsMatch(l, @"^([A-Za-z0-9-]+\.)?NOTE[;:]"));
        if (at >= 0) lines[at] += VCardWriter.Escape(Added(true, mark.Lines)); else lines.Insert(lines.Count - 1, "NOTE:" + VCardWriter.Escape(Added(false, mark.Lines)));
        return VCardWriter.Folded(lines);
    }

    /// <param name="Whole">All lines were there as the export wrote them.</param>
    /// <param name="Gone">The values whose line was changed or deleted.</param>
    internal sealed record Taken(IReadOnlyList<Line> Lines, bool Whole, HashSet<string> Gone);

    /// <summary>Takes the lines out of the note, and out of the card what the user replaced. Null when the card has no such lines.</summary>
    internal static Taken? Take(List<VCardLine> card, IEnumerable<string> kept)
    {
        if (Read(kept) is not { } mark) return null;
        int at = card.FindIndex(l => l.Name == "NOTE");
        VCardLine? note = at < 0 ? null : card[at];
        if (note is not null)
            foreach (bool hasNote in new[] { true, false })
                if (VCardWriter.Escape(Added(hasNote, mark.Lines)) is var added && (hasNote ? note.Value.EndsWith(added, StringComparison.Ordinal) : note.Value == added)) { Set(note.Value[..^added.Length]); return new(mark.Lines, true, []); }

        List<string> text = [.. Split(note?.Text ?? "")];
        // What was moved into or above the note itself is a text of the user. It still says the same, so its value counts.
        int from = text.FindLastIndex(l => l.Length > 0 && mark.Above.Contains(Hash(l))) + 1, first = -1;
        var gone = new List<Line>();
        var ours = new List<int>();
        foreach (Line line in mark.Lines)
            if (text.FindIndex(from, l => l == line.Text) is >= 0 and var place) { ours.Add(place); from = place + 1; }
            else if (!text.Contains(line.Text)) gone.Add(line);
        foreach (int place in Enumerable.Reverse(ours)) text.RemoveAt(first = place);
        if (first > 0 && text.Skip(first).All(string.IsNullOrWhiteSpace) && text[first - 1].Length == 0) text.RemoveAt(first - 1);
        if (ours.Count > 0) Set(VCardWriter.Escape(string.Join('\n', text)));
        HashSet<string> keys = gone.SelectMany(l => l.Keys).ToHashSet(StringComparer.Ordinal);
        card.RemoveAll(l => PlaceOf(l) is { } key && keys.Contains(key));
        return new(mark.Lines, gone.Count == 0 && ours.Count == mark.Lines.Count, keys);

        void Set(string value)
        {
            if (string.IsNullOrWhiteSpace(VCardText.Unescape(value))) card.RemoveAt(at);
            else card[at] = note! with { Value = value, Raw = note.Raw[..^note.Value.Length] + value };
        }
    }

    /// <summary>The value that a line of the card says, when no window of Thunderbird shows that line.</summary>
    private static string? PlaceOf(VCardLine l) => l.Name switch
    {
        "CATEGORIES" => "S:Keywords", "HOBBY" => "3A43", "GENDER" => "3A4D", "LANG" => "3A0C", "FBURL" => "A80D8", "X-PHONETIC-FIRST-NAME" => "A802C", "X-PHONETIC-LAST-NAME" => "A802D",
        "URL" => l.Types.Contains("home") ? "3A50" : "A802B",
        "RELATED" => l.Types.FirstOrDefault() switch { "spouse" => "3A48", "manager" => "3A4E", "assistant" => "3A30", "child" => "3A58", _ => null },
        _ => null,
    };
}
