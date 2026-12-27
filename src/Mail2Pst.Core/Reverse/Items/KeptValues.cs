// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Contacts;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>
/// The values of Outlook that stand beside a card or a list of Thunderbird, and whether each of them still fits. The seal says
/// which card of which book they belong to, and has a mark of everything in the card that one of them depends on. What
/// somebody changed in Thunderbird wins over the values that depend on it, and the others are used.
/// </summary>
internal static class KeptValues
{
    internal const string Prefix = "X-CONTINUMAIL-", Seal = MeetingValue.Seal, Member = Prefix + "MEMBER:", Link = Prefix + "GROUP:", File = Prefix + "FILE;", OfForm = Prefix + "FORM:";
    /// <summary>A table with the mark of the book. A card in another book is a copy.</summary>
    internal const string BookTable = "continumail_book";

    /// <param name="Outdated">Kinds of values that a change in Thunderbird replaced.</param>
    /// <param name="Unused">Kinds of values that are not of this card, or that cannot be read.</param>
    internal sealed record Found(List<MeetingValue> Values, List<AttachmentSpec> Files, SortedSet<string> Outdated, SortedSet<string> Unused);

    // What a person sees as one thing.
    private static readonly Dictionary<string, HashSet<string>> Parts = new()
    {
        ["name"] = ["3001", "3A45", "3A06", "3A44", "3A11", "3A05", "3A16"],
        ["mail"] = [.. new[] { "A808", "A809", "A80A" }.SelectMany(b => new[] { "0", "2", "3", "4", "5" }.Select(p => b + p)), "A8028", "A8029"],
        ["phone"] = ["3A08", "3A1B", "3A09", "3A2F", "3A1C", "3A1F", "3A21", "3A24", "3A25", "3A23", "3A1A", "3A57", "3A1E", "3A2D", "3A4B", "3A2E", "3A02", "3A1D", "3A2C"],
        ["home"] = ["3A5D", "3A59", "3A5C", "3A5B", "3A5A", "3A5E"],
        ["work"] = ["A8045", "A8046", "A8047", "A8048", "A8049", "A804A"],
        ["other"] = ["3A63", "3A5F", "3A62", "3A61", "3A60", "3A64"],
        ["birthday"] = ["3A42", "A80DE"], ["anniversary"] = ["3A41", "A80DF"], ["page"] = ["3A51", "A802B"], ["notes"] = ["1000"],
    };
    // While one of these is the same, it is the same person.
    private static readonly string[] Person = ["name", "mail", "phone"];

    /// <summary>The parts of the card on which a value of Outlook depends, beside the place that it has itself.</summary>
    private static string[] Needs(string key) => key switch
    {
        "0037" or "0070" or "3A0A" or "A8005" or "A8006" or "A802E" => ["name"],
        "A8027" or "A8028" or "A8029" or ['A', '8', '0', '8' or '9' or 'A', _] => ["mail", "name"],
        ['A', '8', '0', 'B', _] => ["name", "3A23"], ['A', '8', '0', 'C', _] => ["name", "3A24"], ['A', '8', '0', 'D', >= '0' and <= '5'] => ["name", "3A25"],
        "3A19" => [ContactValues.Field + "Business address extension"],
        "A801A" or "A80DA" => ["home"], "A801B" or "A80DB" => ["work"], "A801C" or "A80DC" => ["other"],
        "A8022" or "A80DD" or "3A15" or "3A26" or "3A27" or "3A28" or "3A29" or "3A2A" or "3A2B" => ["home", "work", "other"],
        "1009" or "1013" or "1016" or "3FD9" or "6619" or "1006" or "1007" or "1008" or "1010" or "1011" => ["notes"],
        _ when IsSecond(key, "Category") => ["S:Keywords"], _ when IsSecond(key, "Phonetic first name") => ["A802C"], _ when IsSecond(key, "Phonetic last name") => ["A802D"],
        "A8015" => ["photo"],
        "3A42" or "A80DE" or "A804D" or ContactValues.Field + "Birthday" => ["birthday"], "3A41" or "A80DF" or "A804E" or ContactValues.Field + "Anniversary" => ["anniversary"], "3A51" or "A802B" => ["page"],
        _ => [],
    };

    /// <summary>The short name of a value, as in <see cref="ContactValues"/>.</summary>
    internal static string KeyOf(MeetingValue v) => v.Set == Guid.Empty ? v.Id.ToString("X4", CultureInfo.InvariantCulture)
        : v.Name is not null ? (v.Set == PropertySetGuid.PS_PUBLIC_STRINGS ? "S:" : $"S:{v.Set}:") + v.Name
        : (v.Set == PropertySetGuid.PSETID_Address ? "A" : v.Set == PropertySetGuid.PSETID_Common ? "C" : v.Set == PropertySetGuid.PSETID_Task ? "T" : $"{v.Set}:") + v.Id.ToString("X4", CultureInfo.InvariantCulture);

    // The import has these in a field too, because it cannot know that the place of Outlook has them all.
    private static bool IsSecond(string key, string name) => key.StartsWith(ContactValues.Field + name, StringComparison.Ordinal);

    /// <summary>What Outlook does not have, although the import would make it.</summary>
    internal static MeetingValue? Absent(string key) => key.StartsWith(ContactValues.Field, StringComparison.Ordinal) ? new(PropertySetGuid.PS_PUBLIC_STRINGS, 0, key[2..], 0, [])
        : Regex.Match(key, "^([AC]?)([0-9A-F]{4})$") is { Success: true } m
        ? new(m.Groups[1].Value switch { "A" => PropertySetGuid.PSETID_Address, "C" => PropertySetGuid.PSETID_Common, _ => Guid.Empty }, Convert.ToInt32(m.Groups[2].Value, 16), null, 0, []) : null;

    /// <summary>The book of a folder. It is the same in every export of the PST.</summary>
    internal static string BookOf(byte[]? store, uint folder) => Hash([.. store ?? [], .. BitConverter.GetBytes(folder)], 32);
    internal static string OwnerOf(string? book, string uid) => $"{book}/{uid}";

    internal static string SealOf(string owner, IReadOnlyList<string> lines, IEnumerable<string> told, IReadOnlyList<string> expected)
    {
        string[] parts = [.. lines.Select(MeetingValue.Parse).OfType<MeetingValue>().Select(KeyOf).SelectMany(k => Needs(k).Append(k)).Concat(Person).Distinct().Order(StringComparer.Ordinal)
            .Where(p => MarkOf(p, expected) is not null).Select(p => $"{Uri.EscapeDataString(p)}={MarkOf(p, expected)}"), .. told.Order(StringComparer.Ordinal).Select(k => "!" + Uri.EscapeDataString(k))];
        return Seal + string.Join('/', parts.Prepend(Whole(owner, parts, lines)));
    }

    /// <summary>For a card that only a list needs. While it is as the export wrote it, it is no contact.</summary>
    internal static string MemberOf(string owner, IEnumerable<string> expected) => Member + OfCard(owner, expected);
    /// <summary>For a card that stands for a list in a list.</summary>
    internal static string LinkOf(string owner, IEnumerable<string> expected) => Link + OfCard(owner, expected);
    private static string OfCard(string owner, IEnumerable<string> expected) =>
        Whole(owner, [], [.. expected.Where(l => !l.StartsWith("3008=", StringComparison.Ordinal) && !l.StartsWith($"S:{ContactWriter.UidName}=", StringComparison.Ordinal))]);

    // Over all of them with a line end between two. A line with a file is large, so they are not put together for that.
    private static string Whole(string owner, string[] parts, IEnumerable<string> lines)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(MemoryMarshal.AsBytes(owner.AsSpan()));
        foreach (string text in parts.Concat(lines.Order(StringComparer.Ordinal)))
        {
            hash.AppendData(MemoryMarshal.AsBytes("\n".AsSpan()));
            hash.AppendData(MemoryMarshal.AsBytes(text.AsSpan()));
        }
        return Convert.ToHexString(hash.GetHashAndReset())[..32];
    }
    private static string Hash(byte[] data, int length) => Convert.ToHexString(SHA256.HashData(data))[..length];

    /// <summary>What the import makes of a part of the card. Null when the card does not have it.</summary>
    private static string? MarkOf(string part, IReadOnlyList<string> expected)
    {
        // The fields of the user are put together, so they never stand against each other.
        if (part == "C8540") return null;
        string all = string.Join('\n', expected.Where(l => l.IndexOf('=') is var at && (l.StartsWith("certificate ", StringComparison.Ordinal) ? "3A70" : l[..at]) is var key && (Parts.TryGetValue(part, out var keys) ? keys.Contains(key) : key == part)));
        return all.Length == 0 ? null : Hash(Encoding.Unicode.GetBytes(all), 12);
    }

    /// <summary>The lines are as the export wrote them, for this card of this book, and it is still the same person.</summary>
    internal static bool Fits(string owner, IReadOnlyList<string> lines, IReadOnlyList<string> expected, bool group = false)
    {
        if (lines.Where(l => l.StartsWith(Seal, StringComparison.Ordinal)).ToList() is not [var one]) return false;
        string[] seal = one[Seal.Length..].Split('/');
        if (seal[0] != Whole(owner, seal[1..], lines.Where(l => !l.StartsWith(Seal, StringComparison.Ordinal) && !l.StartsWith(Member, StringComparison.Ordinal) && !l.StartsWith(Link, StringComparison.Ordinal)))) return false;
        string? Then(string part) => seal.Skip(1).FirstOrDefault(s => s.StartsWith(part + "=", StringComparison.Ordinal))?[(part.Length + 1)..];
        return group || Person.Any(p => Then(p) is { } then && then == MarkOf(p, expected)) || Person.All(p => Then(p) is null && MarkOf(p, expected) is null);
    }

    /// <param name="lines">Those of the export, without folding.</param>
    /// <param name="expected">What the import makes of the rest of the card.</param>
    /// <param name="replaced">Values that the user changed in the note.</param>
    internal static Found Take(string owner, IReadOnlyList<string> lines, IReadOnlyList<string> expected, bool group = false, IReadOnlySet<string>? replaced = null)
    {
        var found = new Found([], [], new((replaced ?? new HashSet<string>()).Select(ContactAccount.KindOf), StringComparer.Ordinal), new(StringComparer.Ordinal));
        List<string> body = lines.Where(l => !l.StartsWith(Seal, StringComparison.Ordinal) && !l.StartsWith(Member, StringComparison.Ordinal) && !l.StartsWith(Link, StringComparison.Ordinal)).ToList();
        if (body.Count == 0) return found;
        string[]? seal = lines.Where(l => l.StartsWith(Seal, StringComparison.Ordinal)).ToList() is [var one] ? one[Seal.Length..].Split('/') : null;
        var then = new Dictionary<string, string>(); var told = new HashSet<string>();
        foreach (string part in seal?.Skip(1) ?? [])
            if (part.StartsWith('!')) told.Add(Uri.UnescapeDataString(part[1..]));
            else if (part.Split('=') is [var name, var mark]) then[Uri.UnescapeDataString(name)] = mark;
        bool Same(string part) => then.GetValueOrDefault(part) == MarkOf(part, expected);
        bool fits = seal is not null && Fits(owner, lines, expected, group);

        foreach (string line in body)
        {
            if (line.StartsWith(OfForm, StringComparison.Ordinal) || line.StartsWith(NoteLines.Mark, StringComparison.Ordinal)) continue;
            if (line.StartsWith(File, StringComparison.Ordinal))
            {
                if (fits && FileOf(line) is { } file) found.Files.Add(file); else found.Unused.Add("attached file");
                continue;
            }
            if (MeetingValue.Parse(line) is not { } value || !CanStand(value)) { found.Unused.Add("other values of Outlook"); continue; }
            string key = KeyOf(value);
            bool says = seal is not null ? told.Contains(key) : value.Type != 0 && !ContactAccount.IsQuiet(key);
            if (!fits) { if (says) found.Unused.Add(ContactAccount.NameOf(key)); }
            else if (replaced?.Contains(key) == true) found.Outdated.Add(ContactAccount.KindOf(key));
            // It is one of the web pages in the card, and the import does not know which one.
            else if (key == "3A4C" && Kept(key) is { } site && IsWholeAddress(site) ? expected.Any(l => IsPage(l) && Form(l[(l.IndexOf('=') + 1)..]) == Form(site)) : Needs(key).Append(key).All(Same)) found.Values.Add(value);
            else if (says) found.Outdated.Add(ContactAccount.NameOf(key));
        }
        return found;

        string? Kept(string key) => body.Select(MeetingValue.Parse).FirstOrDefault(v => v is { Type: PropertyTypeName.PtypString } && KeyOf(v) == key) is { } one ? Encoding.Unicode.GetString(one.Data) : null;
        static bool IsPage(string line) => line.Split('=')[0] is "3A51" or "3A50" or "A802B" || line.StartsWith(ContactValues.Field + "Web page", StringComparison.Ordinal) || line.StartsWith(ContactValues.Field + "Personal web page", StringComparison.Ordinal);
    }

    /// <summary>Thunderbird shows only these as a web page.</summary>
    internal static bool IsWholeAddress(string text) => text.Contains("://", StringComparison.Ordinal) && Uri.TryCreate(text.Trim(), UriKind.Absolute, out Uri? uri) && uri.Scheme is "ftp" or "ftps" or "sftp" or "http" or "https" && uri.Host.Length > 0;

    /// <summary>
    /// When Thunderbird saves a card from its form, it puts the box and the second part of an address into the street, and writes
    /// a department or a nickname of several parts as one (adr.mjs, org.mjs and nickname.mjs of 162), whatever the user changed.
    /// So these lines stand beside the card too.
    /// </summary>
    internal static IEnumerable<string> LinesForForm(IEnumerable<VCardLine> lines) =>
        lines.Where(l => l.Name is "ADR" or "ORG" or "NICKNAME" && !Formed(l).Is).Select(l => OfForm + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{l.Name}{string.Concat(l.Types.Select(t => $";TYPE={t}"))}:{l.Value}")));

    /// <summary>Gives a line its parts back while the form has only put them together.</summary>
    internal static bool UndoForm(List<VCardLine> lines, IEnumerable<string> kept)
    {
        bool undone = false;
        foreach (string line in kept.Where(l => l.StartsWith(OfForm, StringComparison.Ordinal)))
        {
            var data = new byte[line.Length];
            if (!Convert.TryFromBase64String(line[OfForm.Length..], data, out int length) || VCardText.Parse($"BEGIN:VCARD\n{Encoding.UTF8.GetString(data, 0, length)}\nEND:VCARD") is not [{ Name: "ADR" or "ORG" or "NICKNAME" } was]) continue;
            int Find(bool formed) => lines.FindIndex(l => l.Name == was.Name && l.Types.SequenceEqual(was.Types) && Formed(l) == (Formed(was).Text, formed));
            int at = Find(false) >= 0 ? -1 : Find(true);
            if (at < 0) continue;
            string value = was.Name == "ADR" ? string.Join(';', VCardText.Split(was.Value, ';').Take(3).Concat(VCardText.Split(lines[at].Value, ';').Skip(3))) : was.Value;
            lines[at] = lines[at] with { Value = value, Raw = lines[at].Raw[..^lines[at].Value.Length] + value };
            undone = true;
        }
        return undone;
    }

    /// <summary>What the form makes of the line, and whether the line is like that already.</summary>
    private static (string Text, bool Is) Formed(VCardLine l)
    {
        List<string> parts = VCardText.Split(l.Value, l.Name == "NICKNAME" ? ',' : ';').Select(p => l.Name == "ADR" ? string.Join('\n', VCardText.Split(p, ',').Select(VCardText.Unescape)) : VCardText.Unescape(p).Trim()).ToList();
        if (l.Name == "NICKNAME") return (string.Join(',', parts), parts.Count == 1);
        if (l.Name == "ORG") return (parts[0] + "\n" + string.Join(", ", parts.Skip(1)), parts.Count <= 2);
        while (parts.Count < 3) parts.Add("");
        return (string.Join('\n', $"{parts[0]}\n{parts[2]}\n{parts[1]}".Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)), string.IsNullOrWhiteSpace(parts[0] + parts[1]));
    }

    /// <summary>The export writes no other ones, and a wrong one here could damage the PST.</summary>
    private static bool CanStand(MeetingValue v)
    {
        string key = KeyOf(v);
        if (key == "001A" ? v.Type != PropertyTypeName.PtypString || !ContactItemReader.IsContactClass(Encoding.Unicode.GetString(v.Data)) : ContactAccount.IsTechnical(key) || key == "S:" + ContactWriter.UidName) return false;
        if (v.Type == 0) return true;
        try { ItemReadback.LinesOf(v); return true; }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException or System.IO.IOException or System.IO.InvalidDataException or InvalidCastException or CryptographicException) { return false; }
    }

    /// <summary>The line as the export wrote it, also when a program added how the value is written.</summary>
    internal static string LineOf(VCardLine line)
    {
        string Said(string key) => line.Values(key).FirstOrDefault() is { } value ? $";{key}={value}" : "";
        string head = $"{line.Name}{(line.Name + ";" == File ? string.Concat(OfFile.Select(Said)) : "")}:";
        return line.Raw.Length == head.Length + line.Value.Length && line.Raw.StartsWith(head, StringComparison.Ordinal) && line.Raw.EndsWith(line.Value, StringComparison.Ordinal) ? line.Raw : head + line.Value;
    }

    /// <summary>The card without the lines that have a file, which can be most of it.</summary>
    internal static string WithoutFiles(string card)
    {
        int from = 0;
        StringBuilder? rest = null;
        for (int at = 0; (at = card.IndexOf("\n" + File, at, StringComparison.Ordinal)) >= 0;)
        {
            (rest ??= new()).Append(card, from, ++at - from);
            do at = card.IndexOf('\n', at) is >= 0 and var end ? end + 1 : card.Length; while (at < card.Length && card[at] is ' ' or '\t');
            from = at--;
        }
        return rest?.Append(card, from, card.Length - from).ToString() ?? card;
    }
    private static readonly string[] OfFile = ["X-NAME", "X-TYPE", "X-CREATED", "X-MODIFIED"];
    internal static string LineOf(string name, string? type, DateTime? created, DateTime? modified, byte[] data)
    {
        string head = File + string.Join(';', new[] { name, string.IsNullOrWhiteSpace(type) ? null : type, created?.ToFileTimeUtc().ToString(CultureInfo.InvariantCulture), modified?.ToFileTimeUtc().ToString(CultureInfo.InvariantCulture) }
            .Zip(OfFile, (v, k) => v is null ? null : $"{k}={Uri.EscapeDataString(v)}").OfType<string>()) + ":";
        return string.Create(head.Length + (data.Length + 2) / 3 * 4, (head, data), static (line, of) =>
        {
            of.head.CopyTo(line);
            Convert.TryToBase64Chars(of.data, line[of.head.Length..], out _);
        });
    }
    private static AttachmentSpec? FileOf(string line)
    {
        int head = line.IndexOf(':') + 1;        // the export writes no colon in front of the content
        if (VCardText.Parse($"BEGIN:VCARD\n{line[..head]}\nEND:VCARD") is not [var one] || one.Values("X-NAME").FirstOrDefault() is not { } name) return null;
        ReadOnlySpan<char> content = line.AsSpan(head);
        var data = new byte[content.Length / 4 * 3 - (content.EndsWith("==") ? 2 : content.EndsWith("=") ? 1 : 0)];
        string? Said(string key) => one.Values(key).FirstOrDefault() is { } value ? Uri.UnescapeDataString(value) : null;
        DateTime? Time(string key) => long.TryParse(Said(key), NumberStyles.None, CultureInfo.InvariantCulture, out long at) && at <= DateTime.MaxValue.ToFileTimeUtc() ? DateTime.FromFileTimeUtc(at) : null;
        return !Convert.TryFromBase64Chars(content, data, out int length) || length != data.Length ? null
            : new(Uri.UnescapeDataString(name), Said("X-TYPE") ?? "", AttachmentContent.FromBytes(data)) { Created = Time("X-CREATED"), Modified = Time("X-MODIFIED") };
    }

    // They only follow from other values, or one part of the card is in all of them.
    private static readonly HashSet<string> Following = ["0037", "0070", "3001", "A8005", "A8006", "A8053", "A8022", "3A15", "3A26", "3A27", "3A28", "3A29", "3A2A", "3A2B", "A801A", "A801B", "A801C", "3A42", "A80DE", "3A41", "A80DF",
        "1000", "A8015", ContactValues.Field + "Birthday", ContactValues.Field + "Anniversary", .. Parts["mail"]];

    /// <summary>Gives the contact what it had. The result is how many fields of ours are left.</summary>
    internal static int Put(Found found, ContactRecord c, IReadOnlyList<string> expected)
    {
        c.FilesOfOutlook.AddRange(found.Files);
        List<UserField> fields = c.UserFields;
        Put(found, expected, c.OfOutlook, second => c.UserFields = second.Count == 0 ? fields : Without(fields, second), () => ItemReadback.Expected(c));
        return c.UserFields.Count;
    }
    internal static void Put(Found found, ContactGroup g, IReadOnlyList<string> expected) => Put(found, expected, g.OfOutlook, _ => { }, () => ItemReadback.Expected(g));

    /// <summary>A text as a card can have it.</summary>
    private static string Form(string text) => (ContactValues.Clean(text) ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();

    private static List<UserField> Without(List<UserField> fields, HashSet<string?> second)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return fields.Where(f => !second.Contains(UserFieldWriter.NameOf(f.Name, used))).ToList();
    }

    /// <summary>A place that Outlook had empty is emptied again only when its value has another place. A new value can have taken that one.</summary>
    private static void Put(Found found, IReadOnlyList<string> expected, List<MeetingValue> values, Action<HashSet<string?>> without, Func<List<string>> result)
    {
        while (true)
        {
            ILookup<bool, MeetingValue> parts = found.Values.ToLookup(v => v.Type == 0 && KeyOf(v).StartsWith(ContactValues.Field, StringComparison.Ordinal));
            values.Clear();
            values.AddRange(parts[false]);
            without(parts[true].Select(v => v.Name).ToHashSet());
            HashSet<string> there = result().Select(l => l[(l.IndexOf('=') + 1)..]).SelectMany(l => l.Split('\0').Append(l)).Select(Form).ToHashSet(StringComparer.Ordinal);
            // The import puts the office and the street together.
            bool IsThere(string key, string text) => there.Contains(text) || key == "A8045" && text.Split('\n').All(part => there.Any(t => t.Split('\n').Contains(part)));
            if (found.Values.RemoveAll(v => v.Type == 0 && !Following.Contains(KeyOf(v)) && expected.FirstOrDefault(l => l.StartsWith(KeyOf(v) + "=", StringComparison.Ordinal)) is { } line && !IsThere(KeyOf(v), Form(line[(KeyOf(v).Length + 1)..]))) == 0) return;
        }
    }

    /// <summary>Says which kinds of values are not in the new PST.</summary>
    internal static void Report(Found found, List<string> warnings, string what)
    {
        if (found.Outdated.Count > 0) warnings.Warn("contact-values-outdated", $"{what} was changed in Thunderbird, so what Outlook had stored about the old value is not used: {string.Join(", ", found.Outdated)}", Reporting.IssueOrigin.Notice);
        if (found.Unused.Count > 0) warnings.Warn("contact-values-not-used", $"{what} has values of Outlook that belong to another one or were damaged, so they are not used: {string.Join(", ", found.Unused)}");
    }

    /// <summary>A contact as the export writes it, and what the import makes of that.</summary>
    internal static (VCardWriter.Card Card, List<VCardLine> Lines, ContactRecord Back) Again(ContactRecord c)
    {
        VCardWriter.Card card = VCardWriter.Make(c);
        List<VCardLine> lines = VCardText.Parse(card.Text)!;
        return (card, lines, new VCardContactMapper().Map(lines, "", new ForwardWarnings(), card.Rows));
    }
}
