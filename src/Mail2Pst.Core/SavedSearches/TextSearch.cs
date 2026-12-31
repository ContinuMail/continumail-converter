// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using MimeKit;

namespace Mail2Pst.Core.SavedSearches;

/// <summary>
/// A criterion that looks for text in the subject or the author. Outlook and the versions of Thunderbird agree about ASCII
/// and disagree about other letters. So the answer for one mail is certain only when the text stands there in ASCII, or
/// when it could not be found whatever the other characters are taken for. The measured answers are in
/// tools/fidelity/text_hits.json, and tools/fidelity/textsearch.py has the same rule again.
/// </summary>
/// <param name="mail">As it was written into the PST.</param>
internal sealed partial class TextSearch(MailMessage mail)
{
    /// <summary>Outlook can cut a longer value in its list. A text must be found before that place, or nowhere.</summary>
    private const int Short = 200;
    /// <summary>Every mail is asked about every text.</summary>
    public const int MostTexts = 32;

    private List<Header>? _fields;
    private bool _encrypted;

    /// <summary>Whether the criterion is of a kind that was seen to find the same in ASCII.</summary>
    public static bool IsMeasured(SearchTerm term) =>
        term is { Attribute: "subject" or "from", Operator: "contains" or "doesn't contain" or "is" or "isn't" or "begins with", Value: { Length: > 0 and <= Short } text }
        && text[0] != ' ' && text[^1] != ' ' && text.All(c => IsPlain(c) && c is not ('"' or '\\'));

    /// <summary>Whether all programs surely give the same answer about this mail.</summary>
    public bool IsCertain(SearchTerm term)
    {
        if (mail.NullCharacters is not null) return false;        // they are out of the stored fields too
        if (_fields is null)
        {
            var body = new List<(string Name, string Value)>();
            _fields = StoredHeaders.Parse(mail.TransportHeaders ?? "", out _, body);
            _encrypted = body.Exists(f => f.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) &&
                (f.Value.Contains("encrypted", StringComparison.OrdinalIgnoreCase) || f.Value.Contains("pkcs7-mime", StringComparison.OrdinalIgnoreCase)));
        }
        var how = term.Operator switch { "contains" or "doesn't contain" => How.Contains, "begins with" => How.Begins, _ => How.Is };
        return term.Attribute == "subject" ? Subject(how, term.Value) : Author(how, term.Value, term.Operator == "contains");
    }

    private enum How { Contains, Begins, Is }

    private bool Subject(How how, string text)
    {
        // Thunderbird puts the subject from inside an encrypted mail into its index once the mail was read.
        if (_encrypted || !Field(HeaderId.Subject, out string? raw) || (raw is null ? string.IsNullOrEmpty(mail.Subject) ? [""] : null : Shown(raw)) is not { } shown) return false;
        string stored = PstWriter.Titles(mail).Subject;
        var values = shown.SelectMany(s => new[] { s, s.Trim(' ', '\t') }).Distinct().ToList();
        // Thunderbird keeps "Re: " apart, for several of them and for the words of some languages too, and puts one before the rest.
        foreach (string whole in values.ToList())
        {
            string rest = whole;
            for (int i = 0; Reply().Match(rest) is { Success: true } mark; i++)
            {
                if (i == 20) return false;
                rest = rest[mark.Length..];
                values.Add("Re: " + rest);
            }
        }
        values.Add(stored);
        if (stored.Length > Short) values.Add(stored[..Short]);
        // Outlook keeps such a word apart as well. No text over both parts was measured, nor how it sees the beginning.
        if (PstWriter.SubjectPrefixLength(stored) is > 0 and var prefix)
            if (how != How.Contains) values.Add(stored[prefix..]);
            else if (Has(how, text, stored) && !Has(how, text, stored[..prefix]) && !Has(how, text, stored[prefix..])) return false;
        return values.TrueForAll(v => Has(how, text, v)) || !values.Exists(v => CanHave(how, text, v));
    }

    /// <param name="wholeField">Thunderbird looks in the field as it is, and for the other operators in the name and the address.</param>
    private bool Author(How how, string text, bool wholeField)
    {
        // Without an author Thunderbird takes the sender. Without an address the PST lacks one of the two values.
        if (mail.From is not { Email: { Length: > 0 and <= Short } address } author || string.IsNullOrWhiteSpace(address) || author.Name is { Length: > Short }
            || !Field(HeaderId.From, out string? raw) || raw is null || Shown(raw) is not { } shown || !wholeField && !Readings(raw).All(r => IsSimple(r, author))) return false;
        string name = author.Name ?? address;
        if (Has(how, text, name) || Has(how, text, address)) return how != How.Contains || shown.TrueForAll(s => Has(how, text, s));
        return !CanHave(how, text, name) && !CanHave(how, text, address) && (how != How.Contains || !shown.Exists(s => CanHave(how, text, s)));
    }

    /// <summary>One name and one address, so that every program takes the field apart in the same way.</summary>
    private static bool IsSimple(string field, MailAddress author) =>
        OneAuthor().Match(BeforeAddress().Replace(field, " <")) is { Success: true } parts && parts.Groups["address"].Value == author.Email
        && !parts.Groups["quoted"].Value.Contains("=?", StringComparison.Ordinal)
        && (parts.Groups["quoted"].Success ? parts.Groups["quoted"].Value : Decoded(parts.Groups["name"].Value)) is { } name
        && name == (author.Name ?? "") && !name.Contains("  ", StringComparison.Ordinal);

    // False when there are several: programs differ in which one counts.
    private bool Field(HeaderId id, out string? raw)
    {
        var all = _fields!.FindAll(h => h.Id == id);
        raw = all.Count == 1 ? Encoding.UTF8.GetString(all[0].RawValue) : null;
        return all.Count < 2;
    }

    // A new line and the space around it, or only behind it: one space. Or all but the end of the line (RFC 5322 2.2.3), or that with a space for a tab.
    private static IEnumerable<string> Readings(string raw)
    {
        raw = raw.Trim(' ', '\t', '\r', '\n');
        return new[] { NewLine().Replace(raw, " "), NextLine().Replace(raw, " "), LineEnd().Replace(raw, ""), LineEnd().Replace(raw.Replace("\n\t", "\n "), "") }.Distinct();
    }

    /// <summary>What programs can make of the field. Null when they could read the encoded words in different ways.</summary>
    private static List<string>? Shown(string raw)
    {
        List<string?> all = Readings(raw).Select(Decoded).Distinct().ToList();
        if (all.Contains(null)) return null;
        return all!;
    }

    private static string? Decoded(string text)
    {
        if (text.Contains("=?", StringComparison.Ordinal))
        {
            if (Word().Replace(text, "").Contains("=?", StringComparison.Ordinal) || !Word().Matches(text).All(IsSound)) return null;
            text = MimeKit.Utils.Rfc2047.DecodeText(Encoding.UTF8.GetBytes(text));
        }
        return text.Any(c => char.IsControl(c) && c != '\t' || c == '\uFFFD') ? null : text;

        static bool IsSound(Match word)
        {
            string content = word.Groups["text"].Value;
            if (word.Groups["form"].Value is "b" or "B" ? content.Length == 0 || !Convert.TryFromBase64String(content, new byte[content.Length], out _) : BadEscape().IsMatch(content)) return false;
            try { return Encoding.GetEncoding(word.Groups["charset"].Value, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetCharCount(HeaderText.Find(word.Value).Single().Bytes) >= 0; }
            catch (DecoderFallbackException) { return false; }      // damaged, or a letter that is divided over two words
        }
    }

    private static bool IsPlain(char c) => c is >= ' ' and <= '~';

    /// <summary>The text stands there in ASCII, and no mark behind it changes its last letter.</summary>
    private static bool Has(How how, string text, string value)
    {
        for (int at = 0; at + text.Length <= value.Length && (at == 0 || how == How.Contains); at++)
        {
            int end = at + text.Length;
            if (!Same(text, value.AsSpan(at, text.Length))) continue;
            if (end == value.Length || how != How.Is && (IsPlain(value[end]) || char.GetUnicodeCategory(value[end])
                is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.OtherLetter or UnicodeCategory.DecimalDigitNumber)) return true;
        }
        return false;
    }

    /// <summary>The text could be found if each character that is not plain ASCII stood for any others, or for none.</summary>
    private static bool CanHave(How how, string text, string value)
    {
        int first = value.AsSpan().IndexOfAnyExceptInRange(' ', '~'), last = value.AsSpan().LastIndexOfAnyExceptInRange(' ', '~');
        if (first < 0) return Has(how, text, value);
        if (how == How.Contains) return true;
        if (how == How.Begins && text.Length <= first) return Same(text, value.AsSpan(0, text.Length));
        if (text.Length < first || !Same(text.AsSpan(0, first), value.AsSpan(0, first))) return false;
        if (how == How.Begins) return true;
        // The plain pieces between the others stand in this order, and the last one at the end.
        int at = first, end = text.Length - (value.Length - last - 1);
        if (end < at || !Same(text.AsSpan(end), value.AsSpan(last + 1))) return false;
        foreach (string piece in NotPlain().Split(value[first..(last + 1)]))
        {
            int found = text.AsSpan(at, end - at).IndexOf(piece, StringComparison.OrdinalIgnoreCase);
            if (found < 0) return false;
            at += found + piece.Length;
        }
        return true;
    }

    // Some other letters are equal to ASCII without case, such as the long s.
    private static bool Same(ReadOnlySpan<char> a, ReadOnlySpan<char> b) => Ascii.EqualsIgnoreCase(a, b);

    [GeneratedRegex(@"^\s*[^\s:]{1,5}\s*(?:\[\d+\]|\(\d+\))?\s*:\s*")] private static partial Regex Reply();
    [GeneratedRegex(@"[ \t]*\r?\n[ \t]*")] private static partial Regex NewLine();
    [GeneratedRegex(@"(?<![^\s""(])=\?(?<charset>utf-8|us-ascii|iso-8859-(?:1|2|9|15)|windows-125[0-8])\?(?<form>[bq])\?(?<text>[^?\s]*)\?=(?![^\s"")<,])", RegexOptions.IgnoreCase)] private static partial Regex Word();
    [GeneratedRegex(@"[\r\n]+[ \t]*")] private static partial Regex NextLine();
    [GeneratedRegex(@"[\r\n]+")] private static partial Regex LineEnd();
    [GeneratedRegex(@"[ \t]+<")] private static partial Regex BeforeAddress();
    [GeneratedRegex("[^ -~]+")] private static partial Regex NotPlain();
    [GeneratedRegex("=(?![0-9A-Fa-f]{2})")] private static partial Regex BadEscape();
    [GeneratedRegex(@"^(?:(?:""(?<quoted>[^""\\]*)""|(?<name>[^""\\,;:()<>@\[\]]*?)) ?<(?<address>[^\s<>""\\,;:()\[\]]+)>|(?<address>[^\s<>""\\,;:()\[\]]+))$")] private static partial Regex OneAuthor();
}
