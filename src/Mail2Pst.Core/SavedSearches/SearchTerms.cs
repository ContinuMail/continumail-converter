// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Text;

namespace Mail2Pst.Core.SavedSearches;

/// <summary>One criterion of a search as Thunderbird writes it, such as <c>subject,contains,invoice</c>.</summary>
/// <param name="At">Where its value begins in the text, with quotes.</param>
internal readonly record struct SearchTerm(string Attribute, string Operator, string Value, int At, int Length);

/// <summary>The criteria of a saved search. They must all hold, or with <see cref="Any"/> one of them.</summary>
/// <param name="Mixed">Some are joined with "and" and others with "or".</param>
internal sealed record SearchTerms(IReadOnlyList<SearchTerm> Terms, bool Any, bool Mixed)
{
    /// <summary>What Thunderbird writes for a search without criteria.</summary>
    private const string All = "ALL";

    /// <summary>Null when the text has another form.</summary>
    public static SearchTerms? Parse(string text)
    {
        if (text.Trim() == All) return new([], false, false);
        var terms = new List<SearchTerm>();
        bool and = false, or = false;
        int at = 0;
        while (true)
        {
            while (at < text.Length && text[at] == ' ') at++;
            if (at == text.Length) break;
            bool isOr = Starts("OR");
            if (!isOr && !Starts("AND")) return null;
            at += isOr ? 2 : 3;
            while (at < text.Length && text[at] == ' ') at++;
            if (at == text.Length || text[at++] != '(') return null;
            // The name of a header is in quotes.
            if (Part(',') is not { } attribute || Part(',') is not { } op) return null;
            int start = at;
            if (Part(')') is not { } value) return null;
            terms.Add(new(attribute, op, value, start, at - 1 - start));
            if (terms.Count > 1) (and, or) = (and || !isOr, or || isOr);       // the word of the first one joins nothing
        }
        return terms.Count == 0 ? null : new(terms, or, and && or);

        bool Starts(string word) => string.CompareOrdinal(text, at, word, 0, word.Length) == 0;

        // Up to the given character, and past it.
        string? Part(char end)
        {
            if (at < text.Length && text[at] == '"')
            {
                var value = new StringBuilder();
                for (int i = at + 1; i < text.Length; i++)
                {
                    if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] is '"' or '\\') value.Append(text[++i]);
                    else if (text[i] != '"') value.Append(text[i]);
                    else if (i + 1 < text.Length && text[i + 1] == end) { at = i + 2; return end == ',' ? $"\"{value}\"" : value.ToString(); }
                    else return null;
                }
                return null;
            }
            int found = text.IndexOf(end, at);
            if (found < 0) return null;
            string plain = text[at..found];
            at = found + 1;
            return plain;
        }
    }

    /// <summary>The same text with other keys for the tags. Null as the answer keeps a key.</summary>
    public static string WithTags(string text, Func<string, string?> key)
    {
        if (Parse(text) is not { } search) return text;
        for (int i = search.Terms.Count - 1; i >= 0; i--)
            if (search.Terms[i] is { Attribute: "tag", Value.Length: > 0 } term && key(term.Value) is { } other)
                text = text[..term.At] + other + text[(term.At + term.Length)..];
        return text;
    }
}
