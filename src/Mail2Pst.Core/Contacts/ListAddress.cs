// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Mail2Pst.Core.Contacts;

/// <summary>
/// Texts with which Thunderbird finds its own mailing list again. When the user picks a list, Thunderbird writes
/// "name &lt;description&gt;", or "name &lt;name&gt;" without a description, reads that as an address, and looks for a list that says
/// the same. With some texts it reads something else, and the mail goes to an address that is none. The rule is what was measured
/// in the write window of Thunderbird 162 and 153 ESR, and what their parser does with each character and with several at once.
/// </summary>
internal static partial class ListAddress
{
    // Thunderbird breaks the line at 900 characters. The name and the description together stay well below that. It counts
    // characters and not bytes: 790 Chinese ones, which are 2370 bytes, were found in the write window of 162 and 153 ESR.
    // Without a description the name stands there twice, and the ESR counts both when it writes the name in quotes.
    private const int Longest = 800, LongestQuoted = 400;
    // So much stays free beside a long name: for its number, and for the first words of the notes.
    private const int Number = 8, Least = 20;

    /// <summary>For a group without a name. Thunderbird needs one.</summary>
    internal const string Unnamed = "Contact group";

    /// <param name="Changes">What was changed in it, in words for the report. Empty when nothing was.</param>
    /// <param name="IsCut">The end is missing.</param>
    internal sealed record Text(string Value, string Changes, bool IsCut);

    /// <summary>The notes as they can be the description, with as little change as possible. They are cut before the name is.</summary>
    internal static Text? Description(string name, string? notes)
    {
        if (string.IsNullOrEmpty(notes)) return null;
        // What the description says decides how the name is written, so the longer way counts.
        int beside = new[] { "x", "x, @" }.Max(about => Name(name, about) is var text && text.IsCut ? Longest - Number - Least : text.Value.Length);
        Text text = Nearest(notes, false, Describes, t => t.Length <= Longest - Number - beside);
        return text.Value.Length == 0 ? null : text;
    }

    /// <param name="description">As the list has it. With one, more names work.</param>
    /// <param name="number">Of a list that Thunderbird would take for another one. It stands after the name.</param>
    internal static Text Name(string name, string? description, int number = 1)
    {
        string end = number > 1 ? $" ({number})" : "";
        Text text = Nearest(name, true, t => Names(t + end, description), t => string.IsNullOrEmpty(description) ? FitsAlone(t + end) : t.Length <= Longest - Number - Least);
        return text with { Value = (text.Value.Length == 0 ? Unnamed : text.Value) + end };
    }

    /// <summary>Whether Thunderbird finds a list with these texts.</summary>
    internal static bool IsFound(string name, string? description) =>
        Names(name, description) && (string.IsNullOrEmpty(description) ? FitsAlone(name) : Describes(description) && name.Length + description.Length <= Longest);

    private static bool FitsAlone(string name) => name.Length <= Longest && (name.Length <= LongestQuoted || name.IndexOfAny(['.', ',', ':', '(', ')', '[', ']', '"', '<', '>', '@']) < 0);

    private static bool Describes(string text) =>
        IsPlain(text) && text.IndexOfAny(['<', '>']) < 0 && (!text.Contains('@') || StartsWithMailbox().IsMatch(text)) && !(text.Contains('"') && (text.IndexOfAny([',', '\\']) >= 0 || text[0] == '"' && text[^1] == '"'));

    private static bool Names(string name, string? description)
    {
        if (!IsPlain(name) || name.Contains('\\')) return false;
        int odd = name.Count(c => c is '"' or '<' or '>' or '@');
        return odd == 0 || odd == 1 && !name.Contains(',') && (string.IsNullOrEmpty(description) ? StartsWithMailbox().IsMatch(name) : name[0] != '"' && description.IndexOfAny([',', '@', '"']) < 0);
    }

    private static bool IsPlain(string text) =>
        text.Length > 0 && text[0] != ' ' && text[^1] != ' ' && !text.Contains(';') && !text.Contains("  ", StringComparison.Ordinal) && !EncodedWord().IsMatch(text) && text.EnumerateRunes().All(r => !IsBlank(r) && !IsInvisible(r));

    private static Text Nearest(string text, bool name, Func<string, bool> works, Func<string, bool> fits)
    {
        if (fits(text) && works(text)) return new(text, "", false);
        string own = text;
        var changes = new List<string>();
        void Step(string what, Func<string, string> change)
        {
            string then = change(text);
            if (then != text) changes.Add(what);
            text = then;
        }
        Step("line breaks", InOneLine);
        Step("invisible characters", t => string.Concat(t.EnumerateRunes().Where(r => !IsInvisible(r))));
        Step("blanks", OneBlank);
        Step("semicolons", t => t.Replace(';', ','));
        Step("encoded words", t => EncodedWord().IsMatch(t) ? t.Replace("=?", "= ?", StringComparison.Ordinal) : t);
        if (name) Step("backslashes", t => t.Replace('\\', '/'));
        else Step("angle brackets", Round);
        if (!works(text)) Step("quotation marks", t => t.Replace('"', '\''));
        if (!works(text)) Step("angle brackets", Round);
        if (!works(text)) Step("@", t => OneBlank(t.Replace("@", " at ", StringComparison.Ordinal)));
        if (fits(text)) return new(text, string.Join(", ", changes), false);

        int end = Math.Min(text.Length - 1, Longest);
        while (end > 0 && !fits(text[..end] + "\u2026")) end--;
        int word = text.LastIndexOf(' ', end);
        if (word > end / 2) end = word;
        else if (end > 0 && char.IsHighSurrogate(text[end - 1])) end--;
        text = text[..end].TrimEnd(' ', ',');
        return new(text + "\u2026", own.StartsWith(text, StringComparison.Ordinal) ? "" : string.Join(", ", changes), true);
    }

    private static string Round(string text) => text.Replace('<', '(').Replace('>', ')');
    private static string OneBlank(string text) => Blanks().Replace(string.Concat(text.EnumerateRunes().Select(r => IsBlank(r) ? " " : r.ToString())), " ").Trim(' ');

    /// <summary>
    /// A line that starts like a new item or sentence gets a comma before it, or a full stop after an empty line, unless a mark
    /// is there already. Any other line is only the rest of the one before.
    /// </summary>
    private static string InOneLine(string text)
    {
        var all = new StringBuilder();
        bool empty = false;
        foreach (string line in LineEnds().Split(text).Select(l => l.Trim()))
        {
            if (line.Length == 0) { empty = all.Length > 0; continue; }
            if (all.Length > 0) all.Append(!char.IsLetterOrDigit(all[^1]) && all[^1] is not (')' or '"' or '\'') || !char.IsUpper(line[0]) && !char.IsDigit(line[0]) ? " " : empty ? ". " : ", ");
            all.Append(line);
            empty = false;
        }
        return LineEnds().IsMatch(text) ? all.ToString() : text;
    }

    // Thunderbird makes a blank of the first and drops the second (sanitizeHeader in jsmime). All of them were tried.
    private static bool IsBlank(Rune r) => r.Value is < 0x20 or >= 0x7F and <= 0xA0 or 0x1680 or >= 0x2000 and <= 0x200A or 0x2028 or 0x2029 or 0x202F or 0x205F or 0x2800 or 0x3000;
    private static bool IsInvisible(Rune r) => r.Value is 0xAD or 0x34F or 0x61C or 0x6DD or 0x70F or 0x8E2 or 0x17B4 or 0x17B5 or >= 0x180B and <= 0x180E or 0x200B or 0x200C or 0x200E or 0x200F or >= 0x202A and <= 0x202E
        or >= 0x2060 and <= 0x2064 or >= 0x2066 and <= 0x206F or >= 0xFE00 and <= 0xFE0D or 0xFEFF or >= 0xFFF9 and <= 0xFFFB or 0x110BD or 0x110CD or >= 0x13430 and <= 0x13438 or >= 0x1BCA0 and <= 0x1BCA3 or >= 0x1D173 and <= 0x1D17A
        or 0xE0001 or >= 0xE0020 and <= 0xE007F or >= 0xE0100 and <= 0xE01EF;

    [GeneratedRegex(@"\r\n|[\n\r\v\f\u0085\u2028\u2029]")] private static partial Regex LineEnds();
    [GeneratedRegex(" {2,}")] private static partial Regex Blanks();
    [GeneratedRegex(@"=\?.*\?=", RegexOptions.Singleline)] private static partial Regex EncodedWord();
    [GeneratedRegex(@"^(?!.* \.)[A-Za-z0-9._+-]*@[A-Za-z0-9][^@,()""\\\[\]:<>]*\z")] private static partial Regex StartsWithMailbox();
}
