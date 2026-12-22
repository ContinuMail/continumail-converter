// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Reporting;
using MimeKit.Text;
using MimeKit.Tnef;

namespace Mail2Pst.Core.Reverse;

/// <summary>A message body recovered from PidTagRtfCompressed.</summary>
/// <param name="Html">The HTML body.</param>
/// <param name="Plain">Plain text rendered from the RTF; null when the original HTML was recovered.</param>
/// <param name="Encapsulated">True when the RTF wrapped the original HTML ([MS-OXRTFEX]) and it was recovered.</param>
/// <param name="HasPicture">True when the RTF holds a picture or object that the conversion may drop.</param>
internal sealed record RtfBody(string Html, string? Plain, bool Encapsulated, bool HasPicture = false);

/// <summary>
/// Converts Outlook's compressed RTF body ([MS-OXRTFCP]) for messages that have no plain or HTML body.
/// Received HTML mail usually wraps the original HTML, which is recovered unchanged. Other RTF is
/// rendered to HTML and plain text, which approximates the original formatting.
/// </summary>
internal static class RtfBodyConverter
{
    public static RtfBody? Convert(byte[] compressed, Action<string>? warn, CancellationToken token = default)
    {
        string rtf;
        try
        {
            var filter = new RtfCompressedToRtf();
            // MimeKit takes quadratic time for large input in one call: a minute for 8 MB. Pass it in slices.
            const int slice = 4096;
            var text = new StringBuilder();
            for (int at = 0; ; at += slice)
            {
                token.ThrowIfCancellationRequested();
                bool last = compressed.Length - at <= slice;
                byte[] output = last
                    ? filter.Flush(compressed, at, compressed.Length - at, out int index, out int length)
                    : filter.Filter(compressed, at, slice, out index, out length);
                // RTF is 7-bit text; other bytes are escaped. Latin-1 maps any stray byte one to one.
                text.Append(Encoding.Latin1.GetString(output, index, length));
                if (last) break;
            }
            if (filter.CompressionMode == RtfCompressionMode.Unknown || text.Length == 0) return null;
            if (filter.CompressionMode == RtfCompressionMode.Compressed && !filter.IsValidCrc32)
                warn?.Report("rtf-checksum-mismatch", "RTF body checksum mismatch. Converted the readable content.", IssueOrigin.Source);
            // Uncompressed RTF has no checksum. Compare its size with the header ([MS-OXRTFCP] 2.1.3.1.1).
            if (filter.CompressionMode == RtfCompressionMode.Uncompressed &&
                BinaryPrimitives.ReadUInt32LittleEndian(compressed.AsSpan(4)) > compressed.Length - 16)
                warn?.Report("rtf-length-mismatch", "RTF body is truncated. Converted the readable content.", IssueOrigin.Source);
            rtf = text.ToString();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IndexOutOfRangeException or FormatException)
        {
            return null;
        }
        if (!rtf.StartsWith("{\\rtf", StringComparison.Ordinal)) return null;

        var htmlText = new StringWriter();
        if (DeclaresHtml(rtf))
        {
            new RtfToHtml { ExtractEncapsulatedHtml = true }.Convert(new StringReader(rtf), htmlText);
            if (!string.IsNullOrWhiteSpace(htmlText.ToString())) return new RtfBody(htmlText.ToString(), null, true);
            // It declares HTML but holds none. Render the RTF text instead of exporting an empty body.
            htmlText = new StringWriter();
        }
        new RtfToHtml { ExtractEncapsulatedHtml = false, OutputHtmlFragment = false }.Convert(new StringReader(rtf), htmlText);

        var plain = new StringWriter();
        new RtfToText().Convert(new StringReader(rtf), plain);
        return new RtfBody(htmlText.ToString(), plain.ToString(), false, Regex.IsMatch(rtf, @"\\(pict|object)(?![a-z])"));
    }

    private static readonly string[] VisibleTags = { "<img", "<v:imagedata", "<input", "<object", "background=" };

    /// <summary>True when the body shows anything: text, a picture or a form field.</summary>
    public static bool HasContent(RtfBody body)
    {
        if (body.Plain is not null) return body.HasPicture || !string.IsNullOrWhiteSpace(body.Plain);
        if (VisibleTags.Any(t => body.Html.Contains(t, StringComparison.OrdinalIgnoreCase))) return true;
        return !string.IsNullOrWhiteSpace(WebUtility.HtmlDecode(TextOf(body.Html)));
    }

    // Removes tags, comments and the content of hidden elements in one pass. A regular expression
    // rescans to the end for every unclosed <style>, which takes minutes on crafted input.
    private static string TextOf(string html)
    {
        var hidden = new List<(string Open, string Close)>
            { ("<!--", "-->"), ("<style", "</style"), ("<script", "</script"), ("<title", "</title") };
        var text = new StringBuilder();
        int at = 0;
        while (at < html.Length)
        {
            int tag = html.IndexOf('<', at);
            if (tag < 0) break;
            text.Append(html, at, tag - at);
            int from = tag;
            int kind = hidden.FindIndex(h => IsAt(html, tag, h.Open));
            if (kind >= 0)
            {
                string name = hidden[kind].Close;
                int close = html.IndexOf(name, tag, StringComparison.OrdinalIgnoreCase);
                while (close >= 0 && !IsAt(html, close, name))
                    close = html.IndexOf(name, close + 1, StringComparison.OrdinalIgnoreCase);
                if (close >= 0) from = close;
                else hidden.RemoveAt(kind);   // never closed: no later one is either
            }
            int end = html.IndexOf('>', from);
            if (end < 0) { at = tag; break; }
            at = end + 1;
        }
        return text.Append(html, at, html.Length - at).ToString();
    }

    // True when the text is there as a whole name: <style>, but not <stylesheet>.
    private static bool IsAt(string html, int at, string text)
    {
        if (string.Compare(html, at, text, 0, text.Length, StringComparison.OrdinalIgnoreCase) != 0) return false;
        int next = at + text.Length;
        return !char.IsLetter(text[^1]) || next == html.Length || html[next] is '>' or '/' || char.IsWhiteSpace(html[next]);
    }

    // [MS-OXRTFEX] 2.2.3.1: \fromhtml1 appears in the document header, before any text.
    private static bool DeclaresHtml(string rtf)
    {
        string head = rtf.Length > 2048 ? rtf[..2048] : rtf;
        int text = Regex.Match(head, @"\\pard|\\plain|\\par\b").Index;
        Match m = Regex.Match(head, @"\\fromhtml1(?![0-9])");
        return m.Success && (text == 0 || m.Index < text);
    }
}
