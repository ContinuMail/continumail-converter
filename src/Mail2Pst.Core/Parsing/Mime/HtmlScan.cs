// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>
/// Goes through HTML once, as a mail program does, and finds which pictures it shows and what is still open at its end.
/// Where programs differ, or a style can hide something, a picture counts as not shown.
/// </summary>
internal sealed class HtmlScan
{
    /// <summary>The links of the pictures that are shown, decoded.</summary>
    internal List<string> Pictures { get; } = [];
    /// <summary>Every link from which a program could take a picture, shown or not, as it is written.</summary>
    internal List<string> Links { get; } = [];
    /// <summary>What must follow so that later text is seen. Null when nothing is needed.</summary>
    internal string? Closing { get; private set; }

    private sealed record Element(string Name, bool Hides, bool HidesText);

    private readonly string _html;
    private readonly List<Element> _open = [];
    private readonly HashSet<string> _hidden = new(StringComparer.OrdinalIgnoreCase);   // ".class", "#id" and "tag" of the style sheets
    private readonly HashSet<string> _perhaps = new(StringComparer.OrdinalIgnoreCase);  // tags that a sheet hides in some places only
    private bool _others;   // a part that Outlook leaves out
    private bool _deep;     // more elements within each other than programs follow
    private const int MostOpen = 500;
    private int _at;

    internal HtmlScan(string html)
    {
        _html = html;
        string? cut = Run();
        if (_others) cut += "<!--<![endif]-->";
        int first = _open.FindIndex(e => e.Hides || e.HidesText);
        for (int i = _open.Count - 1; first >= 0 && i >= first; i--) cut += "</" + _open[i].Name + ">";
        Closing = cut;
    }

    private static HashSet<string> Set(string names) => new(names.Split(' '), StringComparer.Ordinal);
    private static readonly HashSet<string> Void = Set("area base basefont bgsound br col embed frame hr img input keygen link meta param source track wbr");
    private static readonly HashSet<string> Raw = Set("iframe noembed noframes script style textarea title xmp");
    // Programs show none of what is in these, or not all of them do.
    private static readonly HashSet<string> Hiding = Set("audio canvas datalist details dialog frameset math noscript object select svg template video");
    private static readonly HashSet<string> Formatting = Set("a b big code em font i nobr s small strike strong tt u");
    private static readonly HashSet<string> Blocks = Set("address article aside blockquote center dir div dl fieldset figure footer form h1 h2 h3 h4 h5 h6 header hr main menu nav ol p pre section table ul");
    private static readonly string[] Sources = ["src", "background", "srcset", "poster", "data", "xlink:href"];
    private static readonly HashSet<string> Borders = Set("caption object select table td template th");
    private static readonly HashSet<string> Rows = Set("caption table tbody td tfoot th thead tr");

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    // "<!-->" and "<!--->" are whole comments.
    private static readonly Regex CommentEnd = new(@"\G-?>|--!?>", RegexOptions.CultureInvariant);
    private static readonly Regex NotOutlook = new(@"\G\[if\s*!\s*\(?\s*mso", Options), EndIf = new(@"\G\s*(?:<!)?\[endif\]", Options);
    // These read what a sender wrote, however long it is, so they must not go back in it.
    private const RegexOptions Straight = Options | RegexOptions.NonBacktracking;
    private static readonly Regex Hides = new(@"(?:^|[;\s])(?:display\s*:\s*none|visibility\s*:\s*(?:hidden|collapse)|mso-hide\s*:\s*all|opacity\s*:\s*(?:0+(?:\.0*)?|\.0+)\s*(?:[;!]|$))", Straight);
    private static readonly Regex NoHeight = new(@"(?:^|[;\s])(?:max-)?(?:height|width)\s*:\s*0+(?:px|pt|em|%)?\s*(?:[;!]|$)", Straight), Clipped = new(@"overflow\s*:\s*hidden", Straight);
    private static readonly Regex NoLetters = new(@"(?:^|[;\s])font-size\s*:\s*0+(?:px|pt|em|%)?\s*(?:[;!]|$)", Straight);
    private static readonly Regex SheetComment = new(@"/\*.*?(?:\*/|\z)", Options | RegexOptions.Singleline);
    // Of all pictures or blocks only those within another element, or with an attribute.
    private static readonly Regex Partly = new(@"(?:^\s*(?<tag>\w+)\s*[\[:]|[\s>+~](?<tag>\w+)\s*(?:[\[:][^\s>+~]*)?\s*$)", Straight);
    private static readonly Regex Selector = new(@"[.#]?[\w-]+", Options);

    // Returns what closes an unfinished comment, tag or raw text at the end.
    private string? Run()
    {
        while ((_at = _html.IndexOf('<', _at)) >= 0)
        {
            char next = _at + 1 < _html.Length ? _html[_at + 1] : ' ';
            if (string.CompareOrdinal(_html, _at, "<!--", 0, 4) == 0)
            {
                int start = _at + 4;
                Match end = CommentEnd.Match(_html, start);
                if (!end.Success) return "-->";
                // As one comment it holds what others than Outlook leave out, and it ends here.
                if (!NotOutlook.IsMatch(_html, start) || _html.IndexOf("[endif]", start, end.Index - start, StringComparison.OrdinalIgnoreCase) < 0) Condition(start);
                _at = end.Index + end.Length;
            }
            else if (next is '!' or '?' || next == '/' && !(_at + 2 < _html.Length && char.IsAsciiLetter(_html[_at + 2])))
            {
                Condition(_at + 2);
                int end = _html.IndexOf('>', _at);
                if (end < 0) return ">";
                _at = end + 1;
            }
            else if (next == '/')
            {
                _at += 2;
                var (name, _, cut) = Tag();
                Close(name);
                if (cut is not null) return cut;
            }
            else if (char.IsAsciiLetter(next))
            {
                _at++;
                var (name, values, cut) = Tag();
                if (name == "plaintext") { _at = _html.Length; return null; }     // nothing ends it, and it shows everything
                Open(name, values, whole: cut is null);
                if (cut is null && Raw.Contains(name)) cut = Skip(name);
                else if (cut is not null && Raw.Contains(name)) cut += "</" + name + ">";
                if (cut is not null) return cut;
            }
            else _at++;
        }
        return null;
    }

    private void Condition(int at)
    {
        if (NotOutlook.IsMatch(_html, at)) _others = true;
        else if (EndIf.IsMatch(_html, at)) _others = false;
    }

    // Stands behind "<" or "</", and goes behind the ">".
    private (string Name, Dictionary<string, string> Values, string? Cut) Tag()
    {
        int start = _at, end = _html.Length;
        while (_at < end && !IsSpace(_html[_at]) && _html[_at] is not ('/' or '>')) _at++;
        string name = _html[start.._at].ToLowerInvariant();
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            while (_at < end && (IsSpace(_html[_at]) || _html[_at] == '/')) _at++;
            if (_at == end) return (name, values, ">");
            if (_html[_at] == '>') { _at++; return (name, values, null); }
            start = _at++;
            while (_at < end && !IsSpace(_html[_at]) && _html[_at] is not ('/' or '>' or '=')) _at++;
            string key = _html[start.._at], value = "";
            while (_at < end && IsSpace(_html[_at])) _at++;
            if (_at < end && _html[_at] == '=')
            {
                _at++;
                while (_at < end && IsSpace(_html[_at])) _at++;
                if (_at < end && _html[_at] is '"' or '\'')
                {
                    char quote = _html[_at++];
                    int close = _html.IndexOf(quote, _at);
                    if (close < 0)
                    {
                        values.TryAdd(key, _html[_at..]);
                        _at = end;
                        return (name, values, quote + ">");
                    }
                    value = _html[_at..close];
                    _at = close + 1;
                }
                else
                {
                    start = _at;
                    while (_at < end && !IsSpace(_html[_at]) && _html[_at] != '>') _at++;
                    value = _html[start.._at];
                }
            }
            values.TryAdd(key, value);
        }
    }

    private static bool IsSpace(char c) => c is ' ' or '\t' or '\r' or '\n' or '\f';

    // Tags do not count in these. Goes to the end tag, or returns what is missing.
    private string? Skip(string name)
    {
        int start = _at;
        bool comment = false, inner = false;   // a script within a comment within a script
        int seen = start;
        for (int at = start; ; at++)
        {
            at = _html.IndexOf('<', at);
            if (at < 0) break;
            if (comment && _html.IndexOf("-->", seen, at - seen, StringComparison.Ordinal) >= 0) comment = inner = false;
            seen = at;
            if (name == "script" && string.CompareOrdinal(_html, at, "<!--", 0, 4) == 0) { comment = true; continue; }
            bool ends = at + 1 < _html.Length && _html[at + 1] == '/';
            int behind = at + (ends ? 2 : 1) + name.Length;
            if (behind > _html.Length || string.Compare(_html, behind - name.Length, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) != 0 ||
                behind < _html.Length && !IsSpace(_html[behind]) && _html[behind] is not ('/' or '>')) continue;
            if (!ends) { inner |= comment; continue; }
            if (inner) { inner = false; continue; }
            if (name == "style") Read(_html[start..at]);
            _at = at;
            return null;
        }
        _at = _html.Length;
        return (comment ? "-->" : "") + "</" + name + ">";
    }

    // Which elements the style sheet hides.
    private void Read(string sheet)
    {
        sheet = SheetComment.Replace(sheet, " ");
        for (int at = 0; sheet.IndexOf('{', at) is >= 0 and var open;)
        {
            string selectors = sheet[at..open].Trim();
            int end = open;
            // Outlook knows no @media, and elsewhere the size of the window decides.
            if (selectors.StartsWith('@')) for (int depth = 0; end < sheet.Length && (depth += sheet[end] switch { '{' => 1, '}' => -1, _ => 0 }) > 0;) end++;
            else end = sheet.IndexOf('}', open) is >= 0 and var found ? found : sheet.Length;
            at = Math.Min(end + 1, sheet.Length);
            if (selectors.StartsWith('@') || !Hides.IsMatch(sheet[(open + 1)..end])) continue;
            foreach (string selector in selectors.Split(','))
            {
                if (Partly.Match(selector) is { Success: true } some) { _perhaps.Add(some.Groups["tag"].Value); continue; }
                var last = Selector.Matches(selector.Trim().Split([' ', '>', '+', '~', '\t', '\r', '\n'])[^1]).Select(m => m.Value).ToList();
                _hidden.UnionWith(last.Exists(s => s[0] is '.' or '#') ? last.Where(s => s[0] is '.' or '#') : last);
            }
        }
    }

    private void Open(string name, Dictionary<string, string> values, bool whole)
    {
        // These end by themselves.
        if (Blocks.Contains(name)) End("p");
        if (name is "li" or "dt" or "dd" or "option") End(name);
        if (name is "td" or "th" or "tr") { End("td"); End("th"); }
        if (name == "tr") End("tr");

        string style = WebUtility.HtmlDecode(values.GetValueOrDefault("style", ""));
        foreach (string key in Sources) if (values.TryGetValue(key, out string? source)) Links.Add(source);
        if (style.Contains("url", StringComparison.OrdinalIgnoreCase)) Links.Add(style);
        bool hides = Hiding.Contains(name) && !(name is "details" or "dialog" && values.ContainsKey("open")) || values.ContainsKey("hidden") || Hides.IsMatch(style) || NoHeight.IsMatch(style) && Clipped.IsMatch(style) ||
            _hidden.Count > 0 && (_hidden.Contains(name) || values.TryGetValue("id", out string? id) && _hidden.Contains("#" + id.Trim()) ||
                values.TryGetValue("class", out string? classes) && classes.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Any(c => _hidden.Contains("." + c)));
        if (whole && name is "img" or "body" && !hides && !_others && !_deep && !_open.Exists(e => e.Hides) &&
            values.TryGetValue(name == "img" ? "src" : "background", out string? link) &&
            !(name == "img" && (IsNothing("width") || IsNothing("height") || NoHeight.IsMatch(style))))
            Pictures.Add(WebUtility.HtmlDecode(link));
        if (_open.Count >= MostOpen) _deep = true;
        else if (!Void.Contains(name) && !Raw.Contains(name)) _open.Add(new(name, hides, _perhaps.Contains(name) || NoLetters.IsMatch(style)));

        bool IsNothing(string size) => values.TryGetValue(size, out string? value) && value.Trim() is "0" or "0px" or "0%";
    }

    // Ends the element when nothing stands between that has an end of its own.
    private void End(string name)
    {
        for (int i = _open.Count - 1; i >= 0; i--)
        {
            if (_open[i].Name == name) { _open.RemoveRange(i, _open.Count - i); return; }
            if (Borders.Contains(_open[i].Name) || _open[i].Name is "ul" or "ol" or "dl" or "div" or "tr") return;
        }
    }

    private void Close(string name)
    {
        int at = _open.FindLastIndex(e => e.Name == name);
        if (at < 0) return;
        if (Formatting.Contains(name)) { _open.RemoveAt(at); return; }
        if (!Rows.Contains(name) && _open.FindIndex(at + 1, e => Borders.Contains(e.Name)) >= 0) return;
        _open.RemoveRange(at, _open.Count - at);
    }
}
