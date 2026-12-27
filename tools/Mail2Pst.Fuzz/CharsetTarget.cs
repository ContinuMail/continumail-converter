// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Text;
using static Mail2Pst.Fuzz.Harness;

namespace Mail2Pst.Fuzz;

/// <summary>The character sets of WebEncodings, read in one piece and in random small pieces. A file and the mail parser come in pieces.</summary>
internal static class CharsetTarget
{
    /// <summary>Every page that WebEncodings has.</summary>
    internal static readonly int[] Pages = [949, 51949, 936, 51936, 54936, 950, 932, 51932, 28597, 28598, 38598, 10000, 10007, 10017, 28600, 28604, 28606, 50220, 50221];

    // No table has this one, so it is only where something was damaged.
    private const string Mark = "\uFDD0";

    /// <summary>The input is the page, a seed for the pieces, and the bytes of the text.</summary>
    public static void Run(byte[] data)
    {
        if (data.Length < 3) return;
        int page = Pages[data[0] % Pages.Length];
        var random = new Random(data[1] | data[2] << 8);
        byte[] bytes = data[3..];
        var set = Encoding.GetEncoding(page, EncoderFallback.ReplacementFallback, new DecoderReplacementFallback(Mark));
        string whole = set.GetString(bytes);

        // Property "charset.length": the length that is asked first is the length of the text.
        Check(set.GetCharCount(bytes) == whole.Length && whole.Length <= set.GetMaxCharCount(bytes.Length), "charset.length", $"{page}: {set.GetCharCount(bytes)} and {whole.Length}");

        // Property "charset.pieces": the text is the same in pieces of any size, also empty ones. Asking for a length changes nothing.
        Decoder decoder = set.GetDecoder();
        Same("charset.pieces", InPieces(decoder), "first");
        // The end of one text says nothing about the next one.
        Same("charset.pieces", InPieces(decoder), "again");

        // Property "charset.reset": a text that was left half read leaves nothing behind.
        decoder.GetChars(bytes, 0, random.Next(bytes.Length + 1), new char[set.GetMaxCharCount(bytes.Length)], 0, false);
        decoder.Reset();
        Same("charset.reset", InPieces(decoder));

        // Property "charset.convert": the same with too little room for the letters, as the mail parser and streams do it.
        Same("charset.convert", Converted(set.GetDecoder()));
        using (var reader = new StreamReader(new Slow(bytes, random), set, false, 128)) Same("charset.convert", reader.ReadToEnd(), "reader");

        // Property "charset.strict": with the fallback that refuses, exactly the damaged texts are refused, whole and in pieces.
        var strict = Encoding.GetEncoding(page, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        string? all = Refused(() => strict.GetString(bytes)), parts = Refused(() => InPieces(strict.GetDecoder()));
        string? wanted = whole.Contains(Mark) ? null : whole;
        Check(all == wanted, "charset.strict", $"{page}: {Short(all)} and {Short(wanted)}");
        Check(parts == wanted, "charset.strict", $"{page}: {Short(parts)} and {Short(wanted)}", "pieces");

        // Property "charset.isolation": damage does not reach the next line. In iso-2022-jp a line can begin in another table.
        if (page is 50220 or 50221) return;
        // The two pages above are read by a decoder of .NET, which does not listen to this.
        Decoder told = set.GetDecoder();
        told.Fallback = DecoderFallback.ExceptionFallback;
        Check(Refused(() => InPieces(told)) == wanted, "charset.strict", $"{page}: the fallback of the decoder is not used", "decoder");
        Check(set.GetString([.. bytes, .. "\nkept"u8]).EndsWith("\nkept", StringComparison.Ordinal), "charset.isolation", $"{page}: the line after it is damaged");

        void Same(string property, string text, string kind = "") => Check(text == whole, property, $"{page}: {Short(text)} and in one piece {Short(whole)}", kind);

        string InPieces(Decoder from)
        {
            var text = new StringBuilder();
            for (int at = 0; ;)
            {
                int size = Math.Min(random.Next(5), bytes.Length - at);
                // The end is in the last piece, or in an empty one after it.
                bool last = at + size == bytes.Length && random.Next(2) == 0;
                int length = from.GetCharCount(bytes, at, size, last);
                var chars = new char[length + 1];
                int read = from.GetChars(bytes, at, size, chars, 1, last);
                Check(read == length, "charset.length", $"{page}: {length} were promised and {read} came", "piece");
                text.Append(chars, 1, read);
                at += size;
                if (last) return text.ToString();
            }
        }

        string Converted(Decoder from)
        {
            var text = new StringBuilder();
            // One damaged letter can be a few marks.
            var chars = new char[random.Next(8, 24)];
            for (int at = 0; ;)
            {
                int size = Math.Min(random.Next(40), bytes.Length - at);
                bool last = at + size == bytes.Length && random.Next(2) == 0;
                from.Convert(bytes, at, size, chars, 0, chars.Length, last, out int used, out int made, out bool completed);
                Check(completed == (used == size), "charset.convert", $"{page}: {used} of {size} bytes were read, completed is {completed}", "completed");
                text.Append(chars, 0, made);
                at += used;
                if (last && completed) return text.ToString();
            }
        }
    }

    private static string? Refused(Func<string> read)
    {
        try { return read(); }
        catch (DecoderFallbackException) { return null; }
    }

    /// <summary>A stream that gives a few bytes at a time.</summary>
    private sealed class Slow(byte[] bytes, Random random) : MemoryStream(bytes)
    {
        // The one for a span comes here too, because this is no plain MemoryStream.
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, random.Next(1, 7)));
    }
}
