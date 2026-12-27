// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Mail2Pst.Core.Reverse;

/// <summary>A picture that stands in the text.</summary>
internal sealed record RtfPicture(string ContentId, string ContentType, byte[] Data);

/// <summary>
/// Reads an RTF document and writes it as HTML and as plain text. Every control word is either carried over, known to
/// show nothing, or named in <see cref="Lost"/>. So an empty list proves that nothing visible is missing.
/// </summary>
internal sealed partial class RtfRenderer
{
    private const int Twips = 20;   // in one point

    private sealed record Format
    {
        public bool Bold, Italic, Hidden, Caps, SmallCaps, FromRight;
        public string? Underline, Strike;
        public int Color, Back, Highlight, Font, Size = 24, Script, Raise, Spacing;
    }

    private sealed record Paragraph
    {
        public string? Align;
        public int Left, Right, First, Before, After, Line, Shade;
        public bool LineMultiple, BeforeAuto, AfterAuto, RightToLeft, InTable, List, Stops;
    }

    private sealed class Field { public Field? Outer; public string? Link; public StringBuilder Instruction = new(); public bool Shown; }
    private sealed class Font { public string Name = ""; public string Family = ""; public int? Charset; public int? CodePage; public bool Symbol => Charset == 2; }
    private sealed record Run(Format Format, string Text, string? Link, RtfPicture? Picture = null, string? Size = null, int? File = null);

    private abstract class Block;
    private sealed class TextBlock(Paragraph format, List<Run> runs, bool ended, Format end) : Block
    {
        public Paragraph Format => format;
        public List<Run> Runs => runs;
        public Format End => end;     // of the mark at its end, which gives an empty line its height
        public bool Ended => ended;   // false for the last text of the document, which has no \par
    }
    private sealed class Cell { public List<Block> Blocks = []; }
    private sealed class CellShape { public int Right; public bool Merged, MergedDown, StartsDown; public int Shade; public string? Vertical; public string[] Borders = new string[4]; }
    private sealed class Row { public List<Cell> Cells = []; public RowShape Shape = new(); }
    private sealed class RowShape
    {
        public List<CellShape> Cells = [];
        public int Left;
        public string? Align;
        public bool Lines;   // \trbrdr..: for all of its cells
        private HashSet<int>? _down, _open;
        // The right edges of the cells that go on from the row above, and of those that can go on below.
        public HashSet<int> Down => _down ??= Cells.Where(c => c.MergedDown).Select(c => c.Right).ToHashSet();
        public HashSet<int> Open => _open ??= Cells.Where(c => c.MergedDown || c.StartsDown).Select(c => c.Right).ToHashSet();
    }
    private sealed class Table : Block { public List<Row> Rows = []; }
    private sealed class PictureData { public string? Type; public StringBuilder Hex = new(); public byte[]? Binary; public int Width, Height, ScaleX = 100, ScaleY = 100; }

    private enum Target { Text, Skip, Old, Fonts, FontName, Colors, Instruction, Picture }

    private sealed class State
    {
        public Format Format = new();
        public Paragraph Paragraph = new();
        public Target Target, New;   // {\upr{old text}{\*\ud{new text}}}
        public int Skip = 1;   // \uc
        public Field? Field;
        public PictureData? Picture;
        public bool First = true;   // nothing in this group yet, so a control word can name its destination
        public bool Ignorable;      // {\*
        public State Copy() => new() { Format = Format, Paragraph = Paragraph, Target = Target, New = New, Skip = Skip, Field = Field, Picture = Picture };
    }

    private readonly string _rtf;
    private readonly Action _check;
    private int _at;
    private State _now = new();
    private readonly Stack<State> _outer = new();

    private readonly Dictionary<int, Font> _fonts = new();
    private Font? _font;   // the one that the font table defines now
    private readonly List<string?> _colors = [];
    private int? _red, _green, _blue;
    private int _codePage = 1252, _defaultFont;
    private int _tab = 720;

    private readonly List<byte> _bytes = [];
    private int _toSkip;
    private readonly StringBuilder _text = new();
    private Format _textFormat = new();
    private string? _textLink;

    private readonly List<Block> _body = [];
    private List<Run> _runs = [];
    private Table? _table;
    private Row? _row;
    private Cell? _cell;
    private RowShape _rowShape = new();
    private CellShape _shape = new();
    private int _border = -2;   // of the cell shape: top, right, bottom, left. -1: of the row, -2: of a paragraph
    private (string Style, int Width, int Color) _line;
    private bool _pictureShown;   // {\*\shppict ...}, which has an old copy in {\nonshppict ...}
    private bool _tabbed, _listMark;
    private readonly HashSet<string> _lost = new(StringComparer.Ordinal);

    public string Html { get; private set; } = "";
    public string Plain { get; private set; } = "";
    /// <summary>What the HTML does not show as the RTF does: control words, or a kind of content.</summary>
    public IReadOnlyCollection<string> Lost => _lost;
    /// <summary>The text has more than one kind of letters, or anything else that plain text cannot show.</summary>
    public bool Formatted { get; private set; }
    public List<RtfPicture> Pictures { get; } = [];

    private readonly IReadOnlyList<FileInText> _files;
    private int _places;
    private bool _placeholder;

    private RtfRenderer(string rtf, Action check, IReadOnlyList<FileInText> files) => (_rtf, _check, _files) = (rtf, check, files);

    /// <param name="files">In the order in which they stand in the text.</param>
    public static RtfRenderer Read(string rtf, Action check, IReadOnlyList<FileInText>? files = null)
    {
        var renderer = new RtfRenderer(rtf, check, files ?? []);
        renderer.Parse();
        renderer.Write();
        return renderer;
    }

    // ---- reading ----------------------------------------------------------------------------------------

    private void Parse()
    {
        for (int step = 0; _at < _rtf.Length; step++)
        {
            if ((step & 0xFFF) == 0) _check();
            char c = _rtf[_at++];
            switch (c)
            {
                case '{': Flush(); _toSkip = 0; _outer.Push(_now); _now = _now.Copy(); break;
                case '}':
                    Flush();
                    _toSkip = 0;
                    if (_outer.Count == 0) return;
                    EndGroup(_now, _outer.Peek());
                    if (_outer.Count == 1) { End(); return; }   // what follows the document is no part of it
                    _now = _outer.Pop();
                    break;
                case '\\': Control(); break;
                case '\r' or '\n' or '\0': break;
                default:
                    if (_toSkip > 0) _toSkip--;
                    else Byte(c);
                    break;
            }
        }
        _lost.Add("end");   // cut off
        Flush();
        End();
    }

    private void Byte(char c)
    {
        _now.First = false;
        switch (_now.Target)
        {
            case Target.Picture: _now.Picture?.Hex.Append(c); return;
            case Target.Colors:
                if (c != ';') return;
                _colors.Add(_red is null && _green is null && _blue is null ? null : $"#{_red & 255 ?? 0:x2}{_green & 255 ?? 0:x2}{_blue & 255 ?? 0:x2}");
                _red = _green = _blue = null;
                return;
            case Target.Skip or Target.Old: return;
        }
        if (c == '\t') Text("\t");
        else _bytes.Add((byte)c);
    }

    // Letters of several bytes can stand in a row of \'hh, so the bytes wait until something else comes.
    private void Flush()
    {
        if (_bytes.Count == 0) return;
        byte[] bytes = [.. _bytes];
        _bytes.Clear();
        Font? font = _now.Target == Target.Text ? _fonts.GetValueOrDefault(_now.Format.Font) : null;
        if (font?.Symbol == true)
        {
            foreach (byte b in bytes) Text(Symbol(font, b));
            return;
        }
        int page = font?.CodePage ?? (font?.Charset is { } charset and not 1 ? PageOf(charset) : _codePage);
        Text(Decode(bytes, page));
    }

    private string Decode(byte[] bytes, int page)
    {
        if (bytes.AsSpan().IndexOfAnyExceptInRange((byte)0, (byte)0x7F) < 0) return Encoding.ASCII.GetString(bytes);
        try { return Mail2Pst.Core.Text.WebEncodings.OfWindows(page, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(bytes); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            _lost.Add("character set");
            return Encoding.GetEncoding(1252).GetString(bytes);
        }
    }

    private int PageOf(int charset) => charset switch
    {
        0 => 1252, 77 => 10000, 128 => 932, 129 => 949, 130 => 1361, 134 => 936, 136 => 950, 161 => 1253, 162 => 1254, 163 => 1258,
        177 => 1255, 178 => 1256, 186 => 1257, 204 => 1251, 222 => 874, 238 => 1250, 254 => 437, 255 => 850, _ => _codePage,
    };

    // The two fonts whose letters are signs. The ones that mail programs use, and the Greek letters.
    private const string Greek = "ΑΒΧΔΕΦΓΗΙϑΚΛΜΝΟΠΘΡΣΤΥςΩΞΨΖ", SmallGreek = "αβχδεφγηιϕκλμνοπθρστυϖωξψζ";
    private string Symbol(Font font, int code)
    {
        if (code == 0x20) return " ";
        if (font.Name.Equals("Symbol", StringComparison.OrdinalIgnoreCase))
        {
            if (code is >= 'A' and <= 'Z') return Greek[code - 'A'].ToString();
            if (code is >= 'a' and <= 'z') return SmallGreek[code - 'a'].ToString();
            if (code is >= '0' and <= '9' || code < 0x80 && "!#%&()+,./:;<=>?[]{}|_".Contains((char)code)) return ((char)code).ToString();
            if (code switch { 0xB7 => "•", 0xAE => "→", 0xAC => "←", 0xAB => "↔", 0xDE => "⇒", 0xB3 => "≥", 0xA3 => "≤", 0xB1 => "±", 0xB9 => "≠", 0xBB => "≈", 0xA5 => "∞", 0xB0 => "°", 0xB4 => "×", 0xB8 => "÷", 0xE5 => "∑", 0xD6 => "√", 0x2D => "−", _ => null } is { } sign) return sign;
        }
        else if (font.Name.Equals("Wingdings", StringComparison.OrdinalIgnoreCase) &&
            code switch { 0x4A => "☺", 0x4B => "😐", 0x4C => "☹", 0xA7 => "▪", 0x6E => "■", 0x6C => "●", 0x6F => "□", 0x71 => "❑", 0x76 => "❖", 0xD8 => "➢", 0xFC => "✔", 0xFB => "✘", 0xFE => "☑", 0xE0 => "→", 0xDF => "←", 0xA8 => "◻", _ => null } is { } picture) return picture;
        _lost.Add("symbol");
        return "";
    }

    private void Text(string text)
    {
        _now.First = false;
        switch (_now.Target)
        {
            case Target.Fonts or Target.FontName:
                if (_font is null) return;
                int end = text.IndexOf(';');
                _font.Name += end < 0 ? text : text[..end];
                if (end >= 0) { _font.Name = RealName(_font.Name.Trim(), _font.Charset); _font = null; }
                return;
            case Target.Instruction: _now.Field?.Instruction.Append(text); return;
            case Target.Text: break;
            default: return;
        }
        if (_placeholder && text.Length > 0)
        {
            _placeholder = false;
            if (text[0] == ' ') text = text[1..];
        }
        if (text.Length == 0) return;
        if (_now.Format.Hidden) { _lost.Add("v"); return; }
        if (_now.Format.FromRight && text.Any(char.IsLetterOrDigit)) _lost.Add("rtlch");
        string? link = _now.Field?.Link;
        Show(_now.Field);
        if (_text.Length > 0 && (_textFormat != _now.Format || _textLink != link)) EndRun();
        (_textFormat, _textLink) = (_now.Format, link);
        _text.Append(text);
        if (text.Contains('\t')) _tabbed = true;
    }

    // A font stands in the table once for each script, with the script in its name.
    private static string RealName(string name, int? charset)
    {
        string? script = charset switch { 161 => " Greek", 162 => " Tur", 163 => " (Vietnamese)", 177 => " (Hebrew)", 178 => " (Arabic)", 186 => " Baltic", 204 => " Cyr", 238 => " CE", _ => null };
        return script is not null && name.EndsWith(script, StringComparison.Ordinal) ? name[..^script.Length] : name;
    }

    private static void Show(Field? field)
    {
        for (; field is { Shown: false }; field = field.Outer) field.Shown = true;
    }

    private void EndRun()
    {
        if (_text.Length > 0) _runs.Add(new Run(_textFormat, _text.ToString(), _textLink));
        _text.Clear();
    }

    private void Control()
    {
        if (_at >= _rtf.Length) return;
        char c = _rtf[_at];
        if (!char.IsAsciiLetterLower(c) && !char.IsAsciiLetterUpper(c))
        {
            _at++;
            if (c == '\'')
            {
                if (_at + 2 > _rtf.Length || !int.TryParse(_rtf.AsSpan(_at, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int code)) { _lost.Add("'"); return; }
                _at += 2;
                if (_toSkip > 0) _toSkip--;
                else if (_now.Target is not (Target.Skip or Target.Old or Target.Picture)) { _now.First = false; _bytes.Add((byte)code); }
                return;
            }
            if (c is '\\' or '{' or '}') { if (_toSkip > 0) _toSkip--; else Byte(c); return; }
            if (c == '*') { _now.Ignorable = _now.First; return; }
            Flush();
            if (_toSkip > 0) { _toSkip--; return; }
            if (c == '~') Text("\u00A0");
            else if (c == '_') Text("\u2011");
            else if (c == '-') Text("\u00AD");
            else if (c is '\r' or '\n') EndParagraph();
            else if (c is not (':' or '|')) _lost.Add(c.ToString());
            return;
        }

        int start = _at;
        while (_at < _rtf.Length && char.IsAsciiLetter(_rtf[_at])) _at++;
        string word = _rtf[start.._at];
        int digits = _at;
        if (_at < _rtf.Length && _rtf[_at] == '-') _at++;
        while (_at < _rtf.Length && char.IsAsciiDigit(_rtf[_at])) _at++;
        int? value = null;
        if (_at > digits)
        {
            if (int.TryParse(_rtf.AsSpan(digits, _at - digits), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int number)) value = number;
            else if (_rtf[digits] == '-' && _at == digits + 1) _at--;
        }
        if (_at < _rtf.Length && _rtf[_at] == ' ') _at++;

        if (word == "bin")
        {
            int length = Math.Clamp(value ?? 0, 0, _rtf.Length - _at);
            if (_now.Target == Target.Picture && _now.Picture is not null) _now.Picture.Binary = Encoding.Latin1.GetBytes(_rtf.Substring(_at, length));
            _at += length;
            return;
        }
        if (_toSkip > 0) { _toSkip--; return; }
        if (word == "u")
        {
            Flush();
            int code = (value ?? 0) & 0xFFFF;
            Font? font = _now.Target == Target.Text ? _fonts.GetValueOrDefault(_now.Format.Font) : null;
            Text(font?.Symbol == true && (code & 0xFF00) == 0xF000 ? Symbol(font, code & 0xFF) : ((char)code).ToString());
            _toSkip = _now.Skip;
            return;
        }
        Flush();
        bool first = _now.First, ignorable = _now.Ignorable;
        (_now.First, _now.Ignorable) = (false, false);
        if (_now.Target == Target.Old && first && word == "ud") { _now.Target = _now.New; return; }
        if (_now.Target is Target.Skip or Target.Old) return;
        if (first && Destination(word, ignorable)) return;
        Word(word, value);
    }

    // ---- groups -----------------------------------------------------------------------------------------

    // These say how the document was made, or repeat what stands elsewhere. They show nothing.
    private static readonly HashSet<string> Silent = new(StringComparer.Ordinal)
    {
        "stylesheet", "info", "generator", "themedata", "colorschememapping", "latentstyles", "datastore", "datafield", "listtable", "listoverridetable", "rsidtbl",
        "revtbl", "xmlnstbl", "mmathPr", "pgptbl", "defchp", "defpap", "panose", "falt", "wgrffmtfilter", "pnseclvl", "filetbl", "fchars", "lchars", "userprops",
        "docvar", "pn", "listpicture", "bkmkstart", "bkmkend", "blipuid", "picprop", "nesttableprops", "nonesttables", "ftnsep", "ftnsepc", "aftnsep", "aftnsepc", "fname",
        "objclass", "objname", "objdata", "passwordhash", "wptools", "xe", "tc", "protusertbl", "company",
    };

    private bool Destination(string word, bool ignorable)
    {
        switch (word)
        {
            case "fonttbl": _now.Target = Target.Fonts; return true;
            case "colortbl": _now.Target = Target.Colors; _colors.Clear(); return true;
            case "field": _now.Field = new Field { Outer = _now.Field, Link = _now.Field?.Link }; return true;
            case "fldinst": _now.Target = Target.Instruction; return true;
            case "fldrslt": _now.Target = Target.Text; return true;
            case "pict": EndRun(); _now.Target = Target.Picture; _now.Picture = new PictureData(); return true;
            case "shppict": _pictureShown = true; return true;
            case "nonshppict": if (_pictureShown) _now.Target = Target.Skip; _pictureShown = false; return true;
            case "upr": (_now.New, _now.Target) = (_now.Target, Target.Old); return true;
            case "listtext" or "pntext": _listMark = true; return true;
            case "object": _lost.Add(word); return true;
            case "result": return true;
        }
        if (word == "pn") _outer.Peek().Paragraph = _outer.Peek().Paragraph with { List = true };   // its mark stands in \pntext
        if (Silent.Contains(word)) { _now.Target = Target.Skip; return true; }
        if (!ignorable && word is not ("header" or "headerl" or "headerr" or "headerf" or "footer" or "footerl" or "footerr" or "footerf" or
            "footnote" or "annotation" or "shp" or "do" or "mmath")) return false;
        if (ignorable && Known(word)) return false;   // {\*\cs10 ...}
        _lost.Add(word);
        _now.Target = Target.Skip;
        return true;
    }

    private void EndGroup(State ended, State outer)
    {
        if (ended.Picture is { } picture && picture != outer.Picture) EndPicture(picture);
        if (ended.Target == Target.Instruction && outer.Target != Target.Instruction && ended.Field is { } instruction) Instruct(instruction, ended);
        if (ended.Target == Target.FontName) _font = null;
        if (ended.Field is { Shown: false } field && field != outer.Field) _lost.Add("field");
    }

    private void Instruct(Field field, State state)
    {
        string text = field.Instruction.ToString().Trim();
        var parts = Regex.Matches(text, "\"(?<quoted>(?:[^\"\\\\]|\\\\.)*)\"|(?<word>\\S+)").ToList();
        string Part(int i) => i < parts.Count ? parts[i].Groups["quoted"] is { Success: true } q ? Regex.Replace(q.Value, @"\\(.)", "$1") : parts[i].Value : "";
        string? After(string name) => parts.FindIndex(p => p.Value.Equals(name, StringComparison.OrdinalIgnoreCase)) is >= 0 and var i ? Part(i + 1) : null;
        if (Part(0).Equals("HYPERLINK", StringComparison.OrdinalIgnoreCase))
        {
            string address = parts.Count > 1 && !Part(1).StartsWith('\\') ? Part(1) : "";
            if (address.Length == 0) _lost.Add("field");   // a place in the same text
            else field.Link = address + (After(@"\l") is { Length: > 0 } place ? "#" + place : "");
        }
        else if (Part(0).Equals("SYMBOL", StringComparison.OrdinalIgnoreCase) && int.TryParse(Part(1), out int code) && After(@"\f") is { } name)
        {
            var kept = (_now.Target, _now.Field);
            (_now.Target, _now.Field) = (Target.Text, field);
            Text(Symbol(new Font { Name = name }, code & 0xFF));
            (_now.Target, _now.Field) = kept;
        }
    }

    private void EndPicture(PictureData picture)
    {
        byte[] data = picture.Binary ?? [];
        if (picture.Binary is null)
        {
            string hex = picture.Hex.Replace(" ", "").ToString();
            try { data = Convert.FromHexString(hex.AsSpan(0, hex.Length / 2 * 2)); }
            catch (FormatException) { data = []; }
        }
        bool whole = picture.Type == "image/png" ? data.AsSpan().StartsWith("\u0089PNG"u8[1..]) || data.AsSpan().StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47 })
            : picture.Type == "image/jpeg" && data.AsSpan().StartsWith(new byte[] { 0xFF, 0xD8 });
        if (!whole || _now.Format.Hidden) { _lost.Add("picture"); return; }
        var file = new RtfPicture($"rtf{Pictures.Count + 1}{Models.BodyLayout.GeneratedId}", picture.Type!, data);
        Pictures.Add(file);
        string size = picture.Width > 0 && picture.Height > 0
            ? $"width:{Points((long)picture.Width * picture.ScaleX / 100)};height:{Points((long)picture.Height * picture.ScaleY / 100)}" : "";
        Show(_now.Field);
        EndRun();
        _runs.Add(new Run(_now.Format, "", _now.Field?.Link, file, size));
    }

    // ---- control words ----------------------------------------------------------------------------------

    // Language, layout hints for Word, spelling and settings of the page. A mail shows none of them.
    private static readonly HashSet<string> Harmless = new((
        "rtf ansi adeff adeflang stshfdbch stshfloch stshfhich stshfbi deflang deflangfe themelang themelangfe themelangcs nouicompat viewkind viewscale viewzk " +
        "lang langfe langnp langfenp noproof kerning cgrid nowidctlpar widctlpar wrapdefault aspalpha aspnum faauto adjustright rin lin itap noqfpromote " +
        "fcs af afs alang loch hich dbch ab ai s cs ts ltrpar sectd linex headery footery colsx endnhere sectdefaultcl sftnbj sbknone sbkpage sbkcol sbkeven sbkodd " +
        "pararsid insrsid charrsid delrsid styrsid sectrsid tblrsid rsidroot paperw paperh margl margr margt margb margmirror gutter ltrsect rtlsect widowctrl nowidowctrl ftnbj aenddoc hyphhotz hyphauto hyphpar " +
        "trackmoves trackformatting donotembedsysfont relyonvml donotembedlingdata grfdocevents validatexml showplaceholdtext ignoremixedcontent saveinvalidxml " +
        "showxmlerrors noxlattoyen expshrtn noultrlspc dntblnsbdb nospaceforul formshade horzdoc dgmargin dghspace dgvspace dghorigin dgvorigin dghshow dgvshow jexpand " +
        "pgbrdrhead pgbrdrfoot splytwnine ftnlytwnine htmautsp nolnhtadjtbl useltbaln alntblind lytcalctblwd lyttblrtgr lnbrkrule nobrkwrptbl snaptogridincell " +
        "allowfieldendsel wrppunct asianbrkrule newtblstyruls nogrowautofit usenormstyforlist noindnmbrts felnbrelev nocxsptable indrlsweleven noafcnsttbl afelev utinl hwelev " +
        "spltpgpar notcvasp notbrkcnstfrctbl notvatxbx krnprsnet cachedcolbal fet nofeaturethrottle ilfomacatclnup noextrasprl prcolbl cvmme sprstsp sprsspbf sprslnsp " +
        "keep keepn sbys level outlinelevel hyphlast hyphcaps hyphconsec flddirty fldedit fldlock fldpriv fromtext fromhtml htmlrtf mac pc pca " +
        "trowd irow irowband lastrow ts tsrowd trftsWidth trftsWidthB trftsWidthA trwWidth trwWidthB trwWidthA trautofit trhdr trkeep trkeepfollow tbllkhdrrows tbllklastrow tbllkhdrcols tbllklastcol " +
        "tbllkborder tbllkshading tbllkfont tbllkcolor tbllkbestfit tbllknorowband tbllknocolband tblind tblindtype clftsWidth clwWidth clNoWrap cltxlrtb clshdrawnil trrh ltrrow " +
        "trpaddl trpaddr trpaddt trpaddb trpaddfl trpaddfr trpaddft trpaddfb clpadl clpadr clpadt clpadb clpadfl clpadfr clpadft clpadfb yts ilvl ls " +
        "picw pich picbpp bliptag blipupi piccropt piccropb piccropl piccropr shplid sbasedon snext wbmbitspixel wbmplanes wbmwidthbytes objattph " +
        "ctint cshade cmaindarkone cmainlightone cmaindarktwo cmainlighttwo caccentone caccenttwo caccentthree caccentfour caccentfive caccentsix chyperlink cfollowedhyperlink " +
        "cbackgroundone ctextone cbackgroundtwo ctexttwo fprq fbidi flomajor fhimajor fdbmajor fbimajor flominor fhiminor fdbminor fbiminor ftnil fttruetype").Split(' '), StringComparer.Ordinal);

    // A word that Word() carries over. Only asked for the rare {\*\word, where the group can be ignored instead.
    private static bool Known(string word) => Harmless.Contains(word) || word is "b" or "i" or "ul" or "f" or "fs" or "cf" or "plain" or "pard";

    private void Word(string word, int? value)
    {
        int n = value ?? 0;
        bool on = value != 0;
        switch (_now.Target)
        {
            case Target.Fonts or Target.FontName:
                if (word == "f") { _now.Target = Target.FontName; _fonts[n] = _font = new Font(); }
                else if (_font is null) return;
                else if (word == "fcharset") _font.Charset = n;
                else if (word == "cpg") _font.CodePage = n;
                else if (word is "froman" or "fswiss" or "fmodern" or "fscript" or "fdecor") _font.Family = word switch { "froman" => "serif", "fswiss" => "sans-serif", "fmodern" => "monospace", "fscript" => "cursive", _ => "fantasy" };
                return;
            case Target.Colors:
                if (word == "red") _red = n; else if (word == "green") _green = n; else if (word == "blue") _blue = n;
                return;
            case Target.Picture:
                switch (word)
                {
                    case "pngblip": _now.Picture!.Type = "image/png"; break;
                    case "jpegblip": _now.Picture!.Type = "image/jpeg"; break;
                    case "picwgoal": _now.Picture!.Width = n; break;
                    case "pichgoal": _now.Picture!.Height = n; break;
                    case "picscalex": _now.Picture!.ScaleX = n; break;
                    case "picscaley": _now.Picture!.ScaleY = n; break;
                    case "piccropt" or "piccropb" or "piccropl" or "piccropr": if (n != 0) _lost.Add("piccrop"); break;
                }
                return;
            case Target.Instruction: return;
        }

        if (Letters(word, n, on) || Paragraphs(word, n, on) || Tables(word, n)) return;
        switch (word)
        {
            case "ansicpg": if (n > 0) _codePage = n; break;
            case "mac": _codePage = 10000; break;
            case "pc": _codePage = 437; break;
            case "pca": _codePage = 850; break;
            case "deff": _defaultFont = n; _now.Format = _now.Format with { Font = n }; break;
            case "deftab": if (n > 0) _tab = n; break;
            case "uc": _now.Skip = Math.Clamp(n, 0, 100); break;
            case "objattph":     // a file stands here, and the next letter is a space in its place
                if (_now.Format.Hidden) { _lost.Add("v"); break; }
                EndRun();
                _runs.Add(new Run(_now.Format, "", null, File: _places++));
                _placeholder = true;
                break;
            case "revised" or "deleted": if (on) _lost.Add(word); break;
            default: if (!Harmless.Contains(word)) _lost.Add(word); break;
        }
    }

    private bool Letters(string word, int n, bool on)
    {
        Format f = _now.Format;
        Format? to = word switch
        {
            "plain" => new Format { Font = _defaultFont },
            "b" => f with { Bold = on },
            "i" => f with { Italic = on },
            "ul" => f with { Underline = on ? "" : null },
            "uld" => f with { Underline = on ? " dotted" : null },
            "uldash" => f with { Underline = on ? " dashed" : null },
            "uldb" => f with { Underline = on ? " double" : null },
            "ulwave" => f with { Underline = on ? " wavy" : null },
            "ulnone" => f with { Underline = null },
            "strike" => f with { Strike = on ? "" : null },
            "striked" => f with { Strike = on ? " double" : null },
            "cf" => f with { Color = n },
            "highlight" => f with { Highlight = n },
            "cb" or "chcbpat" => f with { Back = n },
            // Letters from right to left have words of their own for size, weight and font.
            "rtlch" => f with { FromRight = true },
            "ltrch" => f with { FromRight = false },
            "f" => f with { Font = n },
            "fs" => f with { Size = n > 0 ? n : 24 },
            "super" => f with { Script = on ? 1 : 0 },
            "sub" => f with { Script = on ? -1 : 0 },
            "nosupersub" => f with { Script = 0 },
            "up" => f with { Raise = n },
            "dn" => f with { Raise = -n },
            "v" => f with { Hidden = on },
            "caps" => f with { Caps = on },
            "scaps" => f with { SmallCaps = on },
            "expndtw" => f with { Spacing = n },
            "expnd" => f,   // the same in another unit, always beside \expndtw
            _ => null,
        };
        if (to is not null) { _now.Format = to; return true; }
        // These are formatting only when they are switched on.
        if (word is "outl" or "shad" or "embo" or "impr" or "chshdng" or "chcfpat" or "ulc" or "charscalex" or "animtext" or "accnone")
        {
            if (word == "charscalex" ? n != 100 : on && !(word is "chshdng" or "chcfpat" or "ulc" && n == 0)) _lost.Add(word);
            return true;
        }
        string? sign = word switch
        {
            "tab" => "\t", "line" or "lbr" => "\n", "lquote" => "‘", "rquote" => "’", "ldblquote" => "“", "rdblquote" => "”", "bullet" => "•", "endash" => "–", "emdash" => "—",
            "enspace" => "\u2002", "emspace" => "\u2003", "qmspace" => "\u2005", "zwj" => "\u200D", "zwnj" => "\u200C", "zwbo" => "\u200B", "zwnbo" => "\u2060", "ltrmark" => "\u200E", "rtlmark" => "\u200F",
            _ => null,
        };
        if (sign is null) return false;
        Text(sign);
        return true;
    }

    private bool Paragraphs(string word, int n, bool on)
    {
        Paragraph p = _now.Paragraph;
        Paragraph? to = word switch
        {
            "pard" => new Paragraph(),
            "ql" => p with { Align = "left" },
            "qc" => p with { Align = "center" },
            "qr" => p with { Align = "right" },
            "qj" => p with { Align = "justify" },
            "li" => p with { Left = n },
            "ri" => p with { Right = n },
            "fi" => p with { First = n },
            "sb" => p with { Before = n },
            "sa" => p with { After = n },
            "sbauto" => p with { BeforeAuto = on },
            "saauto" => p with { AfterAuto = on },
            "sl" => p with { Line = n },
            "slmult" => p with { LineMultiple = n == 1 },
            "rtlpar" => p with { RightToLeft = true },
            "ltrpar" => p with { RightToLeft = false },
            "intbl" => p with { InTable = true },
            "ls" => p with { List = n > 0 },
            "cbpat" => p with { Shade = n },
            "tx" or "tb" or "tqr" or "tqc" or "tqdec" => p with { Stops = true },
            _ => null,
        };
        if (to is not null)
        {
            if (word == "ls" && _now.Paragraph.List) return true;
            _now.Paragraph = to;
            return true;
        }
        if (word is "shading" or "cfpat") { if (n != 0) _lost.Add(word); return true; }
        if (word is "par" or "sect") { EndParagraph(); return true; }
        return false;
    }

    // ---- tables -----------------------------------------------------------------------------------------

    private bool Tables(string word, int n)
    {
        switch (word)
        {
            case "trowd": _rowShape = new(); _shape = new(); _border = -2; return true;
            case "trleft": _rowShape.Left = n; return true;
            case "trgaph": return true;
            case "trql": _rowShape.Align = null; return true;
            case "trqc": _rowShape.Align = "center"; return true;
            case "trqr": _rowShape.Align = "right"; return true;
            case "cellx": EndBorder(); _shape.Right = n; _rowShape.Cells.Add(_shape); _shape = new(); _border = -2; return true;
            case "clmgf": return true;
            case "clmrg": _shape.Merged = true; return true;
            case "clvmgf": _shape.StartsDown = true; return true;
            case "clvmrg": _shape.MergedDown = true; return true;
            case "clvertalt": _shape.Vertical = null; return true;
            case "clvertalc": _shape.Vertical = "middle"; return true;
            case "clvertalb": _shape.Vertical = "bottom"; return true;
            case "clcbpat": _shape.Shade = n; return true;
            case "clcfpat" or "clshdng": if (n != 0) _lost.Add(word); return true;
            case "clcbpatraw" or "clcfpatraw" or "clshdngraw" or "rawclcbpat": return true;
            case "clbrdrt": Border(0); return true;
            case "clbrdrr": Border(1); return true;
            case "clbrdrb": Border(2); return true;
            case "clbrdrl": Border(3); return true;
            case "trbrdrt" or "trbrdrr" or "trbrdrb" or "trbrdrl" or "trbrdrh" or "trbrdrv": Border(-1); return true;
            case "brdrt" or "brdrb" or "brdrl" or "brdrr" or "brdrbtw" or "box": Border(-2); return true;
            case "brdrnone" or "brdrnil" or "brdrtbl": _line.Style = ""; return true;
            case "brdrs" or "brdrth": SetLine("solid"); return true;
            case "brdrdb": SetLine("double"); return true;
            case "brdrdot": SetLine("dotted"); return true;
            case "brdrdash" or "brdrdashsm": SetLine("dashed"); return true;
            case "brdrw": _line.Width = n; return true;
            case "brdrcf": _line.Color = n; return true;
            case "brsp": return true;
            case "cell": EndCell(); return true;
            case "row": EndRow(); return true;
            case "nestcell" or "nestrow": _lost.Add("table in a table"); EndParagraph(); return true;
        }
        return false;

        void Border(int side) { EndBorder(); _border = side; _line = ("", 10, 0); }
        void SetLine(string style) { if (_border == -2) _lost.Add("brdr"); else if (_border == -1) _rowShape.Lines = true; _line.Style = style; }
    }

    private void EndBorder()
    {
        if (_border >= 0 && _line.Style.Length > 0) _shape.Borders[_border] = $"{Points(_line.Width)} {_line.Style} {ColorOf(_line.Color) ?? "#000000"}";
    }

    private void EndCell()
    {
        EndText(ended: false, always: false);
        _table ??= Open();
        _row ??= new Row();
        _row.Cells.Add(_cell ?? new Cell());
        _cell = null;
        Table Open() { var table = new Table(); _body.Add(table); return table; }
    }

    private void EndRow()
    {
        if (_row is null || _table is null) return;
        _row.Shape = _rowShape;
        if (_rowShape.Cells.Count != _row.Cells.Count) _lost.Add("row");
        // Most programs repeat the lines of the row in its cells.
        if (_rowShape.Lines && !_rowShape.Cells.Exists(c => c.Borders.Any(b => b is not null))) _lost.Add("trbrdr");
        _table.Rows.Add(_row);
        _row = null;
    }

    // ---- paragraphs -------------------------------------------------------------------------------------

    private void EndParagraph()
    {
        if (_now.Target == Target.Text) EndText(ended: true, always: true);
    }

    private void EndText(bool ended, bool always)
    {
        EndRun();
        if (_runs.Count > 0 || always)
        {
            Paragraph format = _now.Paragraph;
            if (format.List && !_listMark) _lost.Add("list");
            if (format.RightToLeft && format.Align == "left") _lost.Add("ql");   // left, or where the line begins
            if (format.Stops && _tabbed) _lost.Add("tx");
            if (format.Line > 0 && !format.LineMultiple) _lost.Add("sl");   // at least this height
            var block = new TextBlock(format, _runs, ended, _now.Format);
            if (format.InTable || _row is not null) (_cell ??= new Cell()).Blocks.Add(block);
            else { _table = null; _body.Add(block); }
            _runs = [];
        }
        _tabbed = _listMark = false;
    }

    private void End()
    {
        EndText(ended: false, always: false);
        // A row without an end. Its text is kept.
        if (_cell is not null) { _lost.Add("row"); EndCell(); }
        if (_row is not null) { _lost.Add("row"); foreach (Cell cell in _row.Cells) _body.AddRange(cell.Blocks); _row = null; }
    }
}
