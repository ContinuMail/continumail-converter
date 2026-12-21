// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Text;
using System.Text.RegularExpressions;
using MimeKit.Text;
using MimeKit.Tnef;

namespace Mail2Pst.Core.Reverse;

/// <summary>A message body recovered from PidTagRtfCompressed.</summary>
/// <param name="Html">The HTML body.</param>
/// <param name="Plain">Plain text rendered from the RTF; null when the original HTML was recovered.</param>
/// <param name="Encapsulated">True when the RTF wrapped the original HTML ([MS-OXRTFEX]) and it was recovered.</param>
internal sealed record RtfBody(string Html, string? Plain, bool Encapsulated);

/// <summary>
/// Converts Outlook's compressed RTF body ([MS-OXRTFCP]) for messages that have no plain or HTML body.
/// Received HTML mail usually wraps the original HTML, which is recovered unchanged. Other RTF is
/// rendered to HTML and plain text, which approximates the original formatting.
/// </summary>
internal static class RtfBodyConverter
{
    public static RtfBody? Convert(byte[] compressed, Action<string>? warn)
    {
        string rtf;
        try
        {
            var filter = new RtfCompressedToRtf();
            byte[] output = filter.Flush(compressed, 0, compressed.Length, out int index, out int length);
            if (filter.CompressionMode == RtfCompressionMode.Unknown || length == 0) return null;
            if (filter.CompressionMode == RtfCompressionMode.Compressed && !filter.IsValidCrc32)
                warn?.Invoke("RTF body checksum mismatch. Converted the readable content.");
            // RTF is 7-bit text; other bytes are escaped. Latin-1 maps any stray byte one to one.
            rtf = Encoding.Latin1.GetString(output, index, length);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IndexOutOfRangeException or FormatException)
        {
            return null;
        }
        if (!rtf.StartsWith("{\\rtf", StringComparison.Ordinal)) return null;

        var html = new RtfToHtml { ExtractEncapsulatedHtml = true };
        bool encapsulated = DeclaresHtml(rtf);
        if (!encapsulated) html.OutputHtmlFragment = false;
        var htmlText = new StringWriter();
        html.Convert(new StringReader(rtf), htmlText);
        if (encapsulated) return new RtfBody(htmlText.ToString(), null, true);

        var plain = new StringWriter();
        new RtfToText().Convert(new StringReader(rtf), plain);
        return new RtfBody(htmlText.ToString(), plain.ToString(), false);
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
