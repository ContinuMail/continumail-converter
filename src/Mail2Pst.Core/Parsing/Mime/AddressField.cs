// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using MimeKit;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>
/// Reads people who have a name but no address: <c>Name &lt;&gt;</c>. Thunderbird shows them, and the export writes them
/// for people whom a PST knows only by name. MimeKit writes that form too, but leaves it out when it reads a field.
/// </summary>
internal static partial class AddressField
{
    private static readonly System.Globalization.IdnMapping Idn = new() { AllowUnassigned = true };

    // Mail writes a domain with letters outside ASCII in its other spelling (RFC 5890). Both are the same domain.
    internal static string OnWire(string? address)
    {
        int at = address?.LastIndexOf('@') ?? -1;
        if (at < 0 || System.Text.Ascii.IsValid(address.AsSpan(at))) return address ?? "";
        try { return address![..(at + 1)] + Idn.GetAscii(address[(at + 1)..]); }
        catch (ArgumentException) { return address!; }
    }

    // Stands for the empty address while the field is parsed. It never leaves this class.
    private const string Nobody = "continumail-no-address@example.com";

    [GeneratedRegex(@"(?<!<)<\s*>(?!>)")]
    private static partial Regex Empty();
    [GeneratedRegex(@"\G=\?[^?\s]*\?[bqBQ]\?[^?\r\n]*\?=")]
    private static partial Regex EncodedWord();

    /// <summary>
    /// Where the quoted names, the comments and, when asked for, the encoded words of a field are. They can hold any
    /// character. A field can be very long, so nothing is searched twice: once a quote or a comment has no end, the
    /// later ones count as plain text.
    /// </summary>
    internal static List<(int Start, int End)> Literals(string text, bool words)
    {
        var found = new List<(int, int)>();
        bool quotes = true, comments = true;
        for (int i = 0; i < text.Length; i++)
        {
            int end = -1;
            if (text[i] == '"' && quotes) end = End(i, '"', ref quotes);
            else if (text[i] == '(' && comments) end = End(i, ')', ref comments);
            else if (words && text[i] == '=' && EncodedWord().Match(text, i) is { Success: true } word) end = i + word.Length;
            if (end < 0) continue;
            found.Add((i, end));
            i = end - 1;
        }
        return found;

        int End(int start, char close, ref bool open)
        {
            for (int i = start + 1; i < text.Length; i++)
            {
                if (text[i] == '\\') i++;
                else if (text[i] == close) return i + 1;
                else if (text[i] == '(' && close == ')') return -1;   // the inner one is the comment
            }
            open = false;
            return -1;
        }
    }

    /// <summary>Reads a field as the library does, but with every encoded name as one name.</summary>
    internal static bool TryParse(byte[] raw, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out InternetAddressList? people) =>
        InternetAddressList.TryParse(HasOpenWord(raw) ? Encoding.Latin1.GetBytes(WithClosedWords(Encoding.Latin1.GetString(raw))) : raw, out people);

    /// <summary>The people as Outlook has them. It has no groups, and takes the name of one for a part of the first name in it.</summary>
    internal static IEnumerable<(string Address, string Name)> WithoutGroups(InternetAddressList people) =>
        people.SelectMany(one => one is GroupAddress group
            ? group.Members.Mailboxes.Select((m, i) => (m.Address, i == 0 && !string.IsNullOrWhiteSpace(m.Name) ? $"{group.Name}: {m.Name}" : m.Name ?? ""))
            : new InternetAddressList { one }.Mailboxes.Select(m => (m.Address, m.Name ?? "")));

    /// <summary>The people of stored header fields.</summary>
    internal static List<MailboxAddress> Mailboxes(IEnumerable<Header> stored, HeaderId id)
    {
        using var mail = new MimeMessage();
        mail.Headers.RemoveAll(id);
        foreach (Header field in stored.Where(h => h.Id == id)) mail.Headers.Add(field.Clone());
        return Mailboxes(mail, id);
    }

    /// <summary>The people of a field in their order. An address is empty when the field has only the name.</summary>
    internal static List<MailboxAddress> Mailboxes(MimeMessage mime, HeaderId id)
    {
        var fields = mime.Headers.Where(h => h.Id == id).ToList();
        if (fields.Any(f => HasEmpty(f.RawValue) || System.Array.IndexOf(f.RawValue, (byte)';') >= 0 || HasOpenWord(f.RawValue) || HasOnlyName(f.RawValue)))
        {
            var people = new List<MailboxAddress>();
            foreach (Header field in fields)
            {
                List<string> pieces = Pieces(field);
                foreach (string piece in pieces)
                    if (PeopleIn(piece) is { } some) people.AddRange(some);
                    else if (pieces.Count == 1) return Known();
            }
            return people;
        }
        return Known();

        List<MailboxAddress> Known() => id switch
        {
            HeaderId.From => mime.From.Mailboxes.ToList(),
            // The library gives only the first of several.
            HeaderId.Sender => fields is [var one] && one.RawValue.Count(b => b == (byte)'@') > 1 && InternetAddressList.TryParse(one.RawValue, out var all) && all.Mailboxes.ToList() is { Count: > 1 } several ? several
                : mime.Sender is null ? [] : [mime.Sender],
            HeaderId.ReplyTo => mime.ReplyTo.Mailboxes.ToList(),
            HeaderId.To => mime.To.Mailboxes.ToList(),
            HeaderId.Cc => mime.Cc.Mailboxes.ToList(),
            _ => mime.Bcc.Mailboxes.ToList(),
        };
    }

    private static List<string> Pieces(Header field) => Pieces(WithClosedWords(Encoding.Latin1.GetString(field.RawValue))).ConvertAll(WithEmpty);

    // Null when it cannot be read.
    private static List<MailboxAddress>? PeopleIn(string piece)
    {
        if (!InternetAddressList.TryParse(Encoding.Latin1.GetBytes(WithoutEmpty(piece)), out var list)) return null;
        var people = new List<MailboxAddress>();
        foreach (MailboxAddress person in list.Mailboxes)
        {
            if (person.Address != Nobody) people.Add(person);
            else if (!string.IsNullOrWhiteSpace(person.Name) && !IsEmptyGroup(person.Name)) people.Add(new MailboxAddress(person.Name, string.Empty));
        }
        return people;
    }

    [GeneratedRegex(@"(?<head>=\?[^?\s]{1,40}\?[qQ]\?)(?<text>[^?\r\n]{1,10000})\?=")]
    private static partial Regex QuotedWord();
    [GeneratedRegex(@"[;<>():"",@ \t]")]
    private static partial Regex Special();

    // Some programs leave characters in an encoded name that have a meaning in the field: =?utf-8?q?a;b?=. Thunderbird
    // finds the encoded words first. So must we, or a name with a comma and an address in it becomes two wrong people.
    private static string WithClosedWords(string text) => !text.Contains("=?") ? text : QuotedWord().Replace(text,
        word => word.Groups["head"].Value + Special().Replace(word.Groups["text"].Value, m => $"={(int)m.Value[0]:X2}") + "?=");

    private static bool HasOpenWord(byte[] raw) => raw.AsSpan().IndexOf("=?"u8) >= 0 &&
        QuotedWord().Matches(Encoding.Latin1.GetString(raw)).Any(word => Special().IsMatch(word.Groups["text"].Value));

    /// <summary>
    /// Outlook and others write <c>a@example.com; b@example.com</c>. A semicolon belongs only at the end of a group,
    /// and MimeKit stops reading there. Every other one stands between two people, and then a comma can be part of a
    /// name: <c>Smith, Bob; Doe, Eve &lt;eve@example.com&gt;</c>.
    /// </summary>
    private static List<string> Pieces(string text)
    {
        if (!text.Contains(';')) return [text];
        var pieces = new List<string>();
        List<(int Start, int End)> literals = Literals(text, words: true);
        bool group = false, angle = false, named = false;
        int next = 0, from = 0;
        for (int i = 0; i < text.Length; i++)
        {
            while (next < literals.Count && literals[next].End <= i) next++;
            if (next < literals.Count && literals[next].Start <= i) { i = literals[next].End - 1; continue; }
            if (text[i] is '<' or '>') angle = text[i] == '<';
            else if (text[i] == ':' && !angle) group = named = true;
            else if (text[i] == ';' && !angle)
            {
                if (!group) Add(i);
                group = false;
            }
        }
        Add(text.Length);
        return pieces;

        void Add(int end)
        {
            string piece = text[from..end];
            // A name alone, with its commas.
            if (!named && !piece.Contains('@') && !piece.Contains('<') && !string.IsNullOrWhiteSpace(piece) && ReferenceEquals(WithEmpty(piece), piece)) piece = piece.TrimEnd() + $" <{Nobody}>";
            if (!string.IsNullOrWhiteSpace(piece)) pieces.Add(piece);
            from = end + 1;
            named = false;
        }
    }

    private static bool HasOnlyName(byte[] raw)
    {
        // Nearly every field has an address between any two commas and no quotes.
        if (!raw.AsSpan().Contains((byte)'"') && EachHasAnAddress(raw)) return false;
        string text = Encoding.Latin1.GetString(raw);
        return !ReferenceEquals(WithEmpty(text), text);
    }

    private static bool EachHasAnAddress(ReadOnlySpan<byte> raw)
    {
        while (true)
        {
            int comma = raw.IndexOf((byte)',');
            if (!(comma < 0 ? raw : raw[..comma]).Contains((byte)'@')) return false;
            if (comma < 0) return true;
            raw = raw[(comma + 1)..];
        }
    }

    /// <summary>
    /// Somebody with only a name, as <c>Carl Carlsen</c> or <c>"Carlsen, Carl"</c>, gets the empty address, which says the same. A
    /// name before <c>Name &lt;address&gt;</c> is a part of that name, as MimeKit reads it. Before an address that stands alone, and behind
    /// the last one, a comma ends a name when each name there has two words or more. A single word is an address on this computer.
    /// </summary>
    private static string WithEmpty(string text)
    {
        // What stands between two commas. Where: the end of its last character.
        var people = new List<(int Where, bool Address, bool Alone, bool Quoted, bool Name)>();
        List<(int Start, int End)> literals = Literals(text, words: true);
        int next = 0, where = 0;
        bool angle = false, address = false, quoted = false, plain = false, word = false, gap = false, several = false, brackets = false;
        for (int i = 0; i < text.Length; i++)
        {
            if (next < literals.Count && literals[next].Start == i)
            {
                quoted |= text[i] == '"';
                word |= text[i] == '=';
                i = where = literals[next++].End;
                i--;
                gap = true;
            }
            else if (text[i] == ',' && !angle) End();
            else if (text[i] is ':' or ';' && !angle) return text;      // a group
            else if (char.IsWhiteSpace(text[i])) gap = true;
            else
            {
                if (text[i] is '<' or '>') angle = text[i] == '<';
                brackets |= text[i] is '<' or '>';
                address |= brackets || text[i] == '@';
                several |= plain && gap;
                plain = true;
                gap = false;
                where = i + 1;
            }
        }
        End();
        if (angle) return text;

        var ends = new List<int>();
        bool last = true, open = true;      // only names follow; the name that follows has an end already
        for (int i = people.Count - 1; i >= 0; i--)
        {
            var one = people[i];
            if (one.Where == 0) continue;
            if (one.Address) last = open = one.Alone;      // a name before an address that stands alone has no other end than its comma
            else if (one.Quoted) { ends.Add(one.Where); open = true; }
            else if (last && open)
            {
                int first = i;
                while (first > 0 && people[first - 1] is { Where: > 0, Address: false, Quoted: false }) first--;
                var beside = people.GetRange(first, i - first + 1);
                // Each has a first and a last name, so they are several people. With a single word among them it is one name with a comma.
                if (beside.All(p => p.Name)) ends.AddRange(beside.Select(p => p.Where));
                else if (beside.Any(p => p.Name)) ends.Add(one.Where);
                open = false;
            }
        }
        if (ends.Count == 0) return text;
        var result = new StringBuilder(text.Length + ends.Count * 3);
        int at = 0;
        foreach (int end in ends.Order()) { result.Append(text, at, end - at).Append(" <>"); at = end; }
        return result.Append(text, at, text.Length - at).ToString();

        void End()
        {
            people.Add((where, address, address && !brackets && !several && !quoted && !word, quoted && !plain && !word, several || word || quoted));
            where = 0;
            address = quoted = plain = word = gap = several = brackets = false;
        }
    }

    [GeneratedRegex(@"[^\s<>,;:""()\[\]@]+@[^\s<>,;:""()\[\]@]+")]
    private static partial Regex Address();

    /// <summary>Whether a field that no program could read well has an address that is not among its people.</summary>
    internal static bool LeavesOut(MimeMessage mime, HeaderId id, List<MailboxAddress> people)
    {
        foreach (Header field in mime.Headers.Where(h => h.Id == id))
        {
            if (System.Array.IndexOf(field.RawValue, (byte)';') >= 0 && Pieces(field) is { Count: > 1 } pieces && pieces.Any(p => !p.Contains(':') && PeopleIn(p) is not { Count: > 0 })) return true;
            // Nearly every field has as many as were read.
            if (field.RawValue.Count(b => b == (byte)'@') <= people.Sum(p => p.Address.Count(c => c == '@'))) continue;
            string text = Encoding.UTF8.GetString(field.RawValue);
            var plain = new StringBuilder();
            int at = 0;
            foreach (var (start, end) in Literals(text, words: true)) { plain.Append(text, at, start - at).Append(' '); at = end; }
            plain.Append(text, at, text.Length - at);
            var known = people.SelectMany(p => Address().Matches($"{p.Address} {p.Name}")).Select(Bare).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (Match found in Address().Matches(plain.ToString()))
                if (!known.Contains(Bare(found))) return true;
        }
        return false;
        static string Bare(Match address) => address.Value.Trim('.', '\'');
    }

    internal static string WithoutEmpty(string text) 
    {
        List<(int Start, int End)> literals = Literals(text, words: false);
        int next = 0;
        return Empty().Replace(text, m =>
        {
            while (next < literals.Count && literals[next].End <= m.Index) next++;
            return next < literals.Count && literals[next].Start <= m.Index ? m.Value : $"<{Nobody}>";
        });
    }

    /// <summary>Whether a name without an address is <c>undisclosed-recipients:</c> or the like, and so names nobody.</summary>
    internal static bool IsEmptyGroup(string? name) => name?.TrimEnd().EndsWith(':') == true;

    // Nearly every field has none, and this runs six times for each mail.
    private static bool HasEmpty(byte[] raw)
    {
        for (int i = System.Array.IndexOf(raw, (byte)'<'); i >= 0 && i < raw.Length - 1; i = System.Array.IndexOf(raw, (byte)'<', i + 1))
        {
            int next = i + 1;
            while (next < raw.Length && raw[next] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') next++;
            if (next < raw.Length && raw[next] == '>') return true;
        }
        return false;
    }
}
