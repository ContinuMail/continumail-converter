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

internal sealed partial class RtfRenderer
{
    // ---- writing ----------------------------------------------------------------------------------------

    private static string Points(long twips) => ((double)twips / Twips).ToString("0.##", CultureInfo.InvariantCulture) + "pt";
    private string? ColorOf(int index) => index >= 0 && index < _colors.Count ? _colors[index] : null;

    // The first entry means no background, also when a program gives it a colour.
    private string? BackOf(int index) => index == 0 ? null : ColorOf(index);

    private string? FamilyOf(int index)
    {
        if (!_fonts.TryGetValue(index, out Font? font) || font.Symbol || font.Name.Length == 0) return null;
        string name = Regex.Replace(font.Name, @"[^\p{L}\p{N} _.-]", "");
        return $"'{name}'" + (font.Family.Length > 0 ? "," + font.Family : "");
    }

    private void Write()
    {
        // Which file stands where is only certain when every place has one.
        // Without a place Outlook draws the files below the text, where mail programs list them.
        if (_places > 0 && (_places != _files.Count || !_files.All(f => f.Complete))) _lost.Add("objattph");
        var runs = Runs(_body).Where(r => r.Text.Any(c => !char.IsWhiteSpace(c))).ToList();
        // The letters that most of the text has stand once, for all of it.
        Format most = runs.GroupBy(r => (r.Format.Font, r.Format.Size)).OrderByDescending(g => g.Sum(r => (long)r.Text.Length)).FirstOrDefault()?.First().Format ?? new Format();
        string letters = (FamilyOf(most.Font) is { } family ? $"font-family:{family};" : "") + $"font-size:{Points(most.Size * Twips / 2)}";

        var html = new StringBuilder("<html><head><meta charset=\"utf-8\"></head><body style=\"").Append(letters).Append("\">\r\n");
        var plain = new StringBuilder();
        Blocks(_body, html, plain, most, letters);
        Html = html.Append("</body></html>\r\n").ToString();
        Plain = plain.ToString().Replace("\n", "\r\n");

        if (HasHalfLetters(Plain)) _lost.Add("u");

        Formatted = _lost.Count > 0 || _places > 0 || Pictures.Count > 0 || _body.Any(b => b is not TextBlock text || text.Format with { Stops = false, LineMultiple = false, Line = IsOneLine(text.Format) ? 0 : text.Format.Line, Align = text.Format.Align == "left" ? null : text.Format.Align, InTable = false } != new Paragraph()) ||
            runs.Select(r => (FamilyOf(r.Format.Font), r.Format.Size)).Distinct().Count() > 1 ||
            runs.Any(r => r.Link is not null || Style(r.Format, r.Format).Length > 0 || Lines(r.Format).Any() || ColorOf(r.Format.Color) is not (null or "#000000"));
    }

    private static bool HasHalfLetters(string text)
    {
        for (int i = 0; i < text.Length; i++)
            if (char.IsSurrogate(text[i]) && !(i + 1 < text.Length && char.IsSurrogatePair(text[i], text[++i]))) return true;
        return false;
    }

    private static IEnumerable<Run> Runs(IEnumerable<Block> blocks) => blocks.SelectMany(b => b is TextBlock text ? text.Runs : ((Table)b).Rows.SelectMany(r => r.Cells).SelectMany(c => Runs(c.Blocks)));

    private void Blocks(List<Block> blocks, StringBuilder html, StringBuilder plain, Format most, string letters)
    {
        foreach (Block block in blocks)
        {
            _check();
            if (block is Table table) WriteTable(table, html, plain, most, letters);
            else WriteText((TextBlock)block, html, plain, most);
        }
    }

    private static bool IsOneLine(Paragraph p) => p.LineMultiple && p.Line == 240;

    private void WriteText(TextBlock block, StringBuilder html, StringBuilder plain, Format most)
    {
        Paragraph p = block.Format;
        string text = string.Concat(block.Runs.Select(r => r.File is null ? r.Text : FilePlace));
        var style = new List<string> { p is { Before: 0, After: 0, BeforeAuto: false, AfterAuto: false } ? "margin:0" : $"margin-top:{(p.BeforeAuto ? "1em" : Points(p.Before))};margin-bottom:{(p.AfterAuto ? "1em" : Points(p.After))}" };
        // For text from right to left, "left" in RTF is where a line begins.
        if (p.Left != 0) style.Add($"margin-{(p.RightToLeft ? "right" : "left")}:{Points(p.Left)}");
        if (p.Right != 0) style.Add($"margin-{(p.RightToLeft ? "left" : "right")}:{Points(p.Right)}");
        if (p.First != 0) style.Add($"text-indent:{Points(p.First)}");
        if (p.Align is not (null or "left")) style.Add($"text-align:{p.Align}");
        if (p.RightToLeft) style.Add("direction:rtl");
        if (p.Line != 0 && !IsOneLine(p)) style.Add("line-height:" + (p.LineMultiple ? (Math.Abs((double)p.Line) / 2.4).ToString("0.#", CultureInfo.InvariantCulture) + "%" : Points(p.Line == int.MinValue ? int.MaxValue : Math.Abs(p.Line))));
        if (BackOf(p.Shade) is { } shade) style.Add($"background-color:{shade}");
        // HTML shows several spaces as one.
        if (text.Contains('\t') || text.Contains("  ") || text.StartsWith(' ') || text.EndsWith(' ') || text.Contains(" \n") || text.Contains("\n ")) style.Add($"white-space:pre-wrap;tab-size:{Points(_tab)}");
        html.Append("<p style=\"").AppendJoin(';', style).Append("\">");
        string? link = null;
        foreach (Run run in block.Runs)
        {
            if (run.Link != link)
            {
                if (link is not null) html.Append("</a>");
                if (run.Link is not null) html.Append("<a href=\"").Append(Escape(run.Link)).Append("\">");
                link = run.Link;
            }
            WriteRun(run, html, most);
        }
        if (link is not null) html.Append("</a>");
        if (block.Runs.Count == 0) WriteRun(new Run(block.End with { Underline = null, Strike = null, Script = 0 }, "\n", null), html, most);
        else if (text.EndsWith('\n')) html.Append("<br>");
        html.Append("</p>\r\n");
        plain.Append(text.Replace(FilePlace, " "));
        if (block.Ended) plain.Append('\n');
    }

    private const string FilePlace = "\uFFFC";

    // As Outlook 16 draws it: a field of 96 by 85 on the line of the text, with the icon and the name in small letters below. No link: Thunderbird hides a file that a link in
    // the text leads to, and then leaves it out when the mail is forwarded.
    private static void WriteFile(FileInText file, StringBuilder html)
    {
        if (file is { PictureSize: { } size, ContentId: { } id })
        {
            html.Append($"<img src=\"cid:{id}\" style=\"width:{Points(size.Width)};height:{Points(size.Height)}\">");
            return;
        }
        if (file is { IsIcon: false, Drawing: { } drawing })
        {
            html.Append($"<img src=\"data:image/png;base64,{Convert.ToBase64String(drawing.Png)}\" width=\"{drawing.Width}\" height=\"{drawing.Height}\" alt=\"{Escape(file.Name ?? "")}\">");
            return;
        }
        if (file.Drawing is null && file.Name is null) return;
        html.Append("<span style=\"display:inline-block;vertical-align:bottom;min-width:96px;height:85px;text-align:center;font:11px 'Segoe UI',sans-serif\">");
        if (file.Drawing is { } icon) html.Append($"<img src=\"data:image/png;base64,{Convert.ToBase64String(icon.Png)}\" width=\"{icon.Width}\" height=\"{icon.Height}\" alt=\"\">");
        if (file is { Drawing: not null, Name: not null }) html.Append("<br>");
        html.Append(Escape(file.Name ?? "")).Append("</span>");
    }

    private void WriteRun(Run run, StringBuilder html, Format most)
    {
        if (run.File is { } number)
        {
            if (_places == _files.Count) WriteFile(_files[number], html);
            else html.Append(' ');
            return;
        }
        if (run.Picture is { } picture)
        {
            html.Append("<img src=\"cid:").Append(picture.ContentId).Append('"');
            if (run.Size!.Length > 0) html.Append(" style=\"").Append(run.Size).Append('"');
            html.Append('>');
            return;
        }
        // A line has the colour of the element that draws it, and two lines of different kinds need an element each.
        var styles = Lines(run.Format).Prepend(Style(run.Format, most, colors: true)).Where(s => s.Length > 0).ToList();
        foreach (string style in styles) html.Append("<span style=\"").Append(style).Append("\">");
        html.Append(Escape(run.Text).Replace("\n", "<br>"));
        foreach (string _ in styles) html.Append("</span>");
    }

    private static IEnumerable<string> Lines(Format f)
    {
        if (f.Underline is { } under) yield return "text-decoration:underline" + under;
        if (f.Strike is { } strike) yield return "text-decoration:line-through" + strike;
        if (f.Script != 0) yield return "vertical-align:" + (f.Script > 0 ? "super" : "sub") + ";font-size:smaller";
    }

    private string Style(Format f, Format most, bool colors = false)
    {
        var style = new List<string>();
        if (f.Font != most.Font && FamilyOf(f.Font) is { } family && family != FamilyOf(most.Font)) style.Add("font-family:" + family);
        if (f.Size != most.Size) style.Add("font-size:" + Points(f.Size * Twips / 2));
        if (f.Bold) style.Add("font-weight:bold");
        if (f.Italic) style.Add("font-style:italic");
        if (colors && ColorOf(f.Color) is { } color) style.Add("color:" + color);
        if ((BackOf(f.Highlight) ?? BackOf(f.Back)) is { } back) style.Add("background-color:" + back);
        if (f.Raise != 0) style.Add("vertical-align:" + Points(f.Raise * Twips / 2));
        if (f.Caps) style.Add("text-transform:uppercase");
        if (f.SmallCaps) style.Add("font-variant:small-caps");
        if (f.Spacing != 0) style.Add("letter-spacing:" + Points(f.Spacing));
        return string.Join(';', style);
    }

    private void WriteTable(Table table, StringBuilder html, StringBuilder plain, Format most, string letters)
    {
        // Rows can have their edges at other places, so the columns are the spaces between all edges.
        var edges = new SortedSet<int>();
        RowShape? before = null;
        foreach (Row row in table.Rows)
        {
            if (row.Shape == before) continue;   // rows can share one
            before = row.Shape;
            edges.Add(before.Left);
            foreach (CellShape shape in before.Cells) edges.Add(shape.Right);
        }
        var column = edges.Select((edge, i) => (edge, i)).ToDictionary(e => e.edge, e => e.i);

        // Some programs show a table with letters of its own.
        html.Append("<table style=\"border-collapse:collapse;").Append(letters);
        if (table.Rows.FirstOrDefault()?.Shape.Align is { } align) html.Append(align == "center" ? ";margin-left:auto;margin-right:auto" : ";margin-left:auto");
        else if (edges.Count > 0 && edges.Min > 0) html.Append(";margin-left:").Append(Points(edges.Min));
        html.Append("\">\r\n");
        for (int r = 0; r < table.Rows.Count; r++)
        {
            Row row = table.Rows[r];
            html.Append("<tr>");
            List<CellShape> shapes = row.Shape.Cells;
            int left = row.Shape.Left;
            if (edges.Count > 0 && left > edges.Min) html.Append($"<td{Span("colspan", column[left])}></td>");
            for (int c = 0; c < row.Cells.Count; c++)
            {
                CellShape? shape = c < shapes.Count ? shapes[c] : null;
                int right = shape?.Right ?? left;
                // The cells that were joined with this one have no text of their own.
                var joined = new List<Cell> { row.Cells[c] };
                while (c + 1 < row.Cells.Count && c + 1 < shapes.Count && shapes[c + 1].Merged) { c++; right = shapes[c].Right; joined.Add(row.Cells[c]); }
                int down = 1;
                if (shape is { StartsDown: true, MergedDown: false }) while (r + down < table.Rows.Count && table.Rows[r + down].Shape.Down.Contains(right)) down++;
                bool below = shape?.MergedDown == true && r > 0 && table.Rows[r - 1].Shape.Open.Contains(right);
                var inner = new StringBuilder();
                foreach (Cell cell in joined) Blocks(cell.Blocks, inner, plain, most, letters);
                if (below) { if (joined.Any(j => j.Blocks.Count > 0)) _lost.Add("clvmrg"); }
                else
                {
                    var style = new List<string> { "padding:0 5.4pt", $"vertical-align:{shape?.Vertical ?? "top"}" };
                    if (right > left) style.Add("width:" + Points(right - left));
                    if (shape is not null)
                    {
                        for (int side = 0; side < 4; side++) if (shape.Borders[side] is { } line) style.Add($"border-{(side switch { 0 => "top", 1 => "right", 2 => "bottom", _ => "left" })}:{line}");
                        if (BackOf(shape.Shade) is { } shade) style.Add("background-color:" + shade);
                    }
                    int columns = shape is not null && column.TryGetValue(left, out int from) ? column[right] - from : 1;
                    html.Append("<td").Append(Span("colspan", columns)).Append(Span("rowspan", down)).Append(" style=\"").AppendJoin(';', style).Append("\">")
                        .Append(inner.Length > 0 ? inner.ToString() : "<br>").Append("</td>");
                }
                left = right;
                if (c + 1 < row.Cells.Count) plain.Append('\t');
            }
            html.Append("</tr>\r\n");
            plain.Append('\n');
        }
        html.Append("</table>\r\n");
        static string Span(string name, int count) => count > 1 ? $" {name}=\"{count}\"" : "";
    }

    private static string Escape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
}
