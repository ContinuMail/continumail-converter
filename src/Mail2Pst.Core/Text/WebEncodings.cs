// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Mail2Pst.Core.Text;

/// <summary>
/// The character sets as Thunderbird reads them (the Encoding Standard of the WHATWG). .NET follows older tables: it has
/// no name for half of the Korean syllables in euc-kr, none for the letters of Hong Kong in big5, and it does not know
/// iso-8859-10, -14 and -16 at all. This comes before the tables of .NET, so the mail parser uses it too.
/// WebEncodings.txt has only what differs. The code page keeps its number.
/// </summary>
internal sealed class WebEncodings : EncodingProvider
{
    internal static readonly WebEncodings Instance = new();

    private static readonly Dictionary<int, (string Table, int Base)> Pages = new()
    {
        [949] = ("euc-kr", 949), [51949] = ("euc-kr", 949), [936] = ("gb18030", 54936), [51936] = ("gb18030", 54936), [54936] = ("gb18030", 54936), [950] = ("big5", 950),
        [932] = ("shift_jis", 932), [51932] = ("euc-jp", 51932), [28597] = ("iso-8859-7", 28597), [28598] = ("iso-8859-8", 28598), [38598] = ("iso-8859-8", 38598),
        [10000] = ("macintosh", 10000), [10007] = ("x-mac-cyrillic", 10007), [10017] = ("x-mac-cyrillic", 10017),
        [28600] = ("iso-8859-10", 0), [28604] = ("iso-8859-14", 0), [28606] = ("iso-8859-16", 0),
    };

    // Names that Thunderbird knows and neither .NET nor the mail parser.
    private static readonly Dictionary<string, int> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["866"] = 866, ["csibm866"] = 866, ["unicode11utf8"] = 65001, ["unicode20utf8"] = 65001, ["x-unicode20utf8"] = 65001, ["iso88591"] = 28591, ["cp819"] = 28591, ["ibm819"] = 28591,
        ["iso88592"] = 28592, ["iso88593"] = 28593, ["iso88594"] = 28594, ["iso88595"] = 28595, ["iso88596"] = 28596, ["iso-8859-6-e"] = 28596, ["iso-8859-6-i"] = 28596, ["csiso88596e"] = 28596, ["csiso88596i"] = 28596,
        ["iso88597"] = 28597, ["sun_eu_greek"] = 28597, ["iso88598"] = 28598, ["iso-8859-8-e"] = 28598, ["csiso88598e"] = 28598, ["csiso88598i"] = 38598, ["iso88599"] = 28599,
        ["iso-8859-10"] = 28600, ["iso8859-10"] = 28600, ["iso885910"] = 28600, ["iso_8859-10"] = 28600, ["iso-ir-157"] = 28600, ["csisolatin6"] = 28600, ["l6"] = 28600, ["latin6"] = 28600, ["iso885913"] = 28603,
        ["iso-8859-14"] = 28604, ["iso8859-14"] = 28604, ["iso885914"] = 28604, ["iso_8859-14"] = 28604, ["iso885915"] = 28605, ["iso-8859-16"] = 28606, ["iso_8859-16"] = 28606, ["koi8_r"] = 20866,
        ["mac"] = 10000, ["csmacintosh"] = 10000, ["x-mac-roman"] = 10000, ["iso8859-11"] = 874, ["iso885911"] = 874, ["x-cp1252"] = 1252, ["x-cp1253"] = 1253, ["x-cp1254"] = 1254, ["x-cp1255"] = 1255,
        ["x-cp1256"] = 1256, ["x-cp1257"] = 1257, ["x-cp1258"] = 1258, ["gb_2312"] = 936, ["ms932"] = 932, ["windows-31j"] = 932,
    };

    private readonly Lazy<ILookup<string, (int Code, string Letters)>> _differences = new(() => ReadDifferences().ToLookup(d => d.Table, d => (d.Code, d.Letters)));
    private readonly Dictionary<string, Table> _tables = new();
    private Encoding? _iso2022;

    public override Encoding? GetEncoding(string name)
    {
        if (Names.TryGetValue(name.Trim(), out int page)) return Encoding.GetEncoding(page);
        // A name that .NET knows too gives the same table as its number.
        return CodePagesEncodingProvider.Instance.GetEncoding(name) is { } known ? GetEncoding(known.CodePage) : null;
    }

    public override Encoding? GetEncoding(int page)
    {
        if (page is 50220 or 50221) { lock (_tables) return _iso2022 ??= new Japanese(Net(50220), TableOf("euc-jp", 51932)); }
        if (!Pages.TryGetValue(page, out var known)) return null;
        lock (_tables) return new Web(page, known.Base == 0 ? null : Net(page), TableOf(known.Table, known.Base), known.Table);
    }

    /// <summary>True for a table that is known to the last code. A character for private use in it is meant.</summary>
    internal static bool Knows(Encoding encoding) => encoding is Web;

    /// <summary>The table of Windows, for text that a program of Windows stored under the number of a code page.</summary>
    internal static Encoding OfWindows(int page, EncoderFallback encoder, DecoderFallback decoder) =>
        CodePagesEncodingProvider.Instance.GetEncoding(page, encoder, decoder) ?? Encoding.GetEncoding(page, encoder, decoder);

    private static Encoding Net(int page) => CodePagesEncodingProvider.Instance.GetEncoding(page)!;

    // A line is a table, the first code and its letters. After "=" it is one code with all that follows.
    private static IEnumerable<(string Table, int Code, string Letters)> ReadDifferences()
    {
        using var reader = new StreamReader(typeof(WebEncodings).Assembly.GetManifestResourceStream("Mail2Pst.Core.Text.WebEncodings.txt")!, new UTF8Encoding(false, true));
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith('#')) continue;
            string[] parts = line.Split(' ', 3);
            int code = Convert.ToInt32(parts[1].TrimEnd('='), 16);
            if (parts[1].EndsWith('=')) { yield return (parts[0], code, parts[2]); continue; }
            foreach (Rune letter in parts[2].EnumerateRunes()) yield return (parts[0], code++, letter.ToString());
        }
    }

    private Table TableOf(string name, int page)
    {
        if (!_tables.TryGetValue(name, out Table? table)) _tables[name] = table = new Table(name, page == 0 ? null : Net(page), _differences.Value[name]);
        return table;
    }

    /// <summary>What one, two or three bytes stand for. Null: nothing.</summary>
    private sealed class Table
    {
        internal readonly string?[] One = new string?[256];
        internal readonly string?[]? Two, Three;      // from 8140 and from 8FA1A1
        internal readonly Encoding? Four;             // the rest of Unicode in gb18030

        internal Table(string name, Encoding? net, IEnumerable<(int Code, string Letters)> differences)
        {
            var strict = net is null ? null : (Encoding)net.Clone();
            if (strict is not null) strict.DecoderFallback = DecoderFallback.ExceptionFallback;
            // A sign that is no letter marks what means nothing. Thousands of exceptions took a second at every start.
            var marked = net is null ? null : (Encoding)net.Clone();
            if (marked is not null) marked.DecoderFallback = new DecoderReplacementFallback("\uFFFF");
            for (int i = 0; i < 256; i++) One[i] = i < 0x80 ? ((char)i).ToString() : Of((byte)i);
            if (name is "euc-kr" or "gb18030" or "big5" or "shift_jis" or "euc-jp")
            {
                Two = new string?[126 * 191];
                for (int n = 0; n < Two.Length; n++) Two[n] = One[0x81 + n / 191] is null ? Of((byte)(0x81 + n / 191), (byte)(0x40 + n % 191)) : null;
            }
            if (name == "euc-jp") { Three = new string?[94 * 94]; for (int n = 0; n < Three.Length; n++) Three[n] = Of(0x8F, (byte)(0xA1 + n / 94), (byte)(0xA1 + n % 94)); }
            if (name == "gb18030") Four = strict;
            foreach (var (code, letters) in differences)
                if (code < 0x100) One[code] = letters;
                else if (code < 0x10000) Two![((code >> 8) - 0x81) * 191 + (code & 0xFF) - 0x40] = letters;
                else Three![((code >> 8 & 0xFF) - 0xA1) * 94 + (code & 0xFF) - 0xA1] = letters;

            string? Of(params byte[] bytes)
            {
                // .NET has characters for private use where a code means nothing. In these sets some are real.
                return marked?.GetString(bytes) is { } text && !text.Contains('\uFFFF') && !text.Any(c => c is >= '\uE000' and <= '\uF8FF' && !(name switch
                    {
                        "gb18030" => true,
                        "shift_jis" => c <= '\uE757',
                        "macintosh" or "x-mac-cyrillic" => c == '\uF8FF',
                        _ => false,
                    })) && !(bytes.Length > 1 && text.Any(c => c is >= '\u0080' and <= '\u009F')) ? text : null;
            }
        }

        /// <summary>How many bytes the letter at the start has, and the letter. 0 when more bytes must come first.</summary>
        internal (int Length, string? Letter) Next(ReadOnlySpan<byte> bytes, bool last)
        {
            byte lead = bytes[0];
            if (One[lead] is { } one) return (1, one);
            if (Two is null || lead is < 0x81 or > 0xFE) return (1, null);
            if (bytes.Length < 2) return (last ? 1 : 0, null);
            byte next = bytes[1];
            if (Four is not null && next is >= 0x30 and <= 0x39)
            {
                if (bytes.Length < 4 && (bytes.Length < 3 || bytes[2] is >= 0x81 and <= 0xFE)) return (last ? bytes.Length : 0, null);
                if (bytes[2] is < 0x81 or > 0xFE || bytes[3] is < 0x30 or > 0x39) return (1, null);
                try { return (4, Four.GetString(bytes[..4])); } catch (DecoderFallbackException) { return (1, null); }
            }
            if (Three is not null && lead == 0x8F && next is >= 0xA1 and <= 0xFE)
            {
                if (bytes.Length < 3) return (last ? bytes.Length : 0, null);
                byte third = bytes[2];
                return third is >= 0xA1 and <= 0xFE ? (3, Three[(next - 0xA1) * 94 + third - 0xA1]) : (third < 0x80 ? 2 : 3, null);
            }
            string? two = next is >= 0x40 and <= 0xFE ? Two[(lead - 0x81) * 191 + next - 0x40] : null;
            return (two is null && next < 0x80 ? 1 : 2, two);     // an ASCII letter after a damaged byte stays
        }
    }

    /// <summary>All that .NET asks of a character set, on top of a way to read whole bytes. Writing is left to .NET.</summary>
    private abstract class Reading(int page, Encoding? net) : Encoding(page, new EncoderReplacementFallback("?"), new DecoderReplacementFallback("\uFFFD"))
    {
        protected Encoding? Written => net;
        internal abstract int Read(ReadOnlySpan<byte> bytes, bool last, StringBuilder text);

        private string All(byte[] bytes, int index, int count) { var text = new StringBuilder(count); Read(bytes.AsSpan(index, count), true, text); return text.ToString(); }
        public override int GetCharCount(byte[] bytes, int index, int count) => All(bytes, index, count).Length;
        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex) { string text = All(bytes, byteIndex, byteCount); text.CopyTo(0, chars, charIndex, text.Length); return text.Length; }
        public override string GetString(byte[] bytes, int index, int count) => All(bytes, index, count);
        public override int GetMaxCharCount(int byteCount) => (byteCount + 4) * Math.Max(2, DecoderFallback.MaxCharCount);
        public override Decoder GetDecoder() => new Pieces(this);

        protected virtual byte[] Bytes(char[] chars, int index, int count) { var copy = (Encoding)net!.Clone(); copy.EncoderFallback = EncoderFallback; return copy.GetBytes(chars, index, count); }
        public override int GetByteCount(char[] chars, int index, int count) => Bytes(chars, index, count).Length;
        public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex) { byte[] all = Bytes(chars, charIndex, charCount); all.CopyTo(bytes, byteIndex); return all.Length; }
        public override int GetMaxByteCount(int charCount) => net?.GetMaxByteCount(charCount) ?? (charCount + 1) * Math.Max(1, EncoderFallback.MaxCharCount);

        protected void Damaged(ReadOnlySpan<byte> bytes, int at, StringBuilder text)
        {
            DecoderFallbackBuffer other = DecoderFallback.CreateFallbackBuffer();
            if (other.Fallback(bytes.ToArray(), at)) while (other.Remaining > 0) text.Append(other.GetNextChar());
        }
    }

    /// <summary>A letter can be divided over two blocks of a file. What is not whole yet waits for the next block.</summary>
    private abstract class Waiting : Decoder
    {
        protected byte[] Left = [];
        protected abstract string Take(byte[] all, bool flush, bool keep);
        private string Take(byte[] bytes, int index, int count, bool flush, bool keep) => Take([.. Left, .. bytes.AsSpan(index, count)], flush, keep);
        public override int GetCharCount(byte[] bytes, int index, int count) => GetCharCount(bytes, index, count, false);
        public override int GetCharCount(byte[] bytes, int index, int count, bool flush) => Take(bytes, index, count, flush, keep: false).Length;
        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex) => GetChars(bytes, byteIndex, byteCount, chars, charIndex, false);
        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex, bool flush)
        {
            if (GetCharCount(bytes, byteIndex, byteCount, flush) > chars.Length - charIndex) throw new ArgumentException("There is no room for the text.", nameof(chars));
            string text = Take(bytes, byteIndex, byteCount, flush, keep: true);
            text.CopyTo(0, chars, charIndex, text.Length);
            return text.Length;
        }
        // The one of .NET fails for an empty piece, with which the mail parser ends each text.
        public override void Convert(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex, int charCount, bool flush, out int bytesUsed, out int charsUsed, out bool completed)
        {
            for (bytesUsed = byteCount; ; bytesUsed /= 2)
            {
                bool all = bytesUsed == byteCount;
                if (!all && bytesUsed == 0) throw new ArgumentException("There is no room for one letter.", nameof(chars));
                if (GetCharCount(bytes, byteIndex, bytesUsed, flush && all) <= charCount)
                {
                    charsUsed = GetChars(bytes, byteIndex, bytesUsed, chars, charIndex, flush && all);
                    completed = all;
                    return;
                }
                if (bytesUsed == 0) throw new ArgumentException("There is no room for one letter.", nameof(chars));
            }
        }
        public override void Reset() => Left = [];
    }

    private sealed class Pieces(Reading set) : Waiting
    {
        protected override string Take(byte[] all, bool flush, bool keep)
        {
            var text = new StringBuilder(all.Length);
            var own = (Reading)set.Clone();
            if (Fallback is { } fallback) own.DecoderFallback = fallback;
            int read = own.Read(all, flush, text);
            if (keep) Left = all[read..];
            return text.ToString();
        }
    }

    private sealed class Web(int page, Encoding? net, Table table, string name) : Reading(page, net)
    {
        public override string WebName => Written?.WebName ?? name;
        public override string HeaderName => WebName;
        public override string BodyName => WebName;
        public override string EncodingName => Written?.EncodingName ?? name;
        public override bool IsSingleByte => table.Two is null;

        internal override int Read(ReadOnlySpan<byte> bytes, bool last, StringBuilder text)
        {
            int at = 0;
            while (at < bytes.Length)
            {
                int plain = bytes[at..].IndexOfAnyInRange((byte)0x80, (byte)0xFF);
                if (plain != 0) { text.Append(Latin1.GetString(plain < 0 ? bytes[at..] : bytes.Slice(at, plain))); at = plain < 0 ? bytes.Length : at + plain; continue; }
                var (length, letter) = table.Next(bytes[at..], last);
                if (length == 0) break;
                if (letter is null) Damaged(bytes.Slice(at, length), at, text); else text.Append(letter);
                at += length;
            }
            return at;
        }

        // Only for the sets that .NET does not have.
        protected override byte[] Bytes(char[] chars, int index, int count)
        {
            if (Written is not null) return base.Bytes(chars, index, count);
            var bytes = new List<byte>(count);
            for (int i = index; i < index + count; i++)
            {
                int code = Array.IndexOf(table.One, chars[i].ToString());
                if (code >= 0) { bytes.Add((byte)code); continue; }
                EncoderFallbackBuffer other = EncoderFallback.CreateFallbackBuffer();
                if (other.Fallback(chars[i], i)) while (other.Remaining > 0) bytes.Add((byte)Math.Max(0, Array.IndexOf(table.One, other.GetNextChar().ToString())));
            }
            return [.. bytes];
        }
    }

    // iso-2022-jp switches between tables, which .NET does well. Some signs are in its table twice, and .NET has them once.
    private sealed class Japanese : Reading
    {
        private readonly Dictionary<int, (byte, byte)> _twice = [];
        internal Japanese(Encoding net, Table table) : base(net.CodePage, net)
        {
            foreach (int row in (int[])[0xAD, 0xFC])
                for (int second = 0xA1; second < 0xFF; second++)
                    if (table.Two![(row - 0x81) * 191 + second - 0x40] is { } sign && Array.IndexOf(table.Two, sign, 0, (0xAD - 0x81) * 191) is >= 0 and var at)
                        _twice[(row & 0x7F) << 8 | second & 0x7F] = ((byte)(at / 191 + 0x81 & 0x7F), (byte)(at % 191 + 0x40 & 0x7F));
        }
        public override string WebName => Written!.WebName;
        public override string HeaderName => WebName;
        public override string BodyName => WebName;
        public override string EncodingName => Written!.EncodingName;

        internal override int Read(ReadOnlySpan<byte> bytes, bool last, StringBuilder text)
        {
            bool two = false;
            text.Append(Lenient().GetString(Once(bytes, true, ref two, out int read)));
            return read;
        }

        private Encoding Lenient() { var copy = (Encoding)Written!.Clone(); copy.DecoderFallback = DecoderFallback; return copy; }
        public override Decoder GetDecoder() => new Switching(this, Lenient().GetDecoder());

        /// <summary>The same text with the code that .NET knows for each sign.</summary>
        private byte[] Once(ReadOnlySpan<byte> bytes, bool last, ref bool two, out int read)
        {
            byte[] once = bytes.ToArray();
            int i = 0;
            while (i < once.Length)
            {
                int left = once.Length - i, length = once[i] == 0x1B ? left > 2 && once[i + 1] == '$' && once[i + 2] == '(' ? 4 : 3 : two && once[i] is not ((byte)'\r' or (byte)'\n') ? 2 : 1;
                if (left < length && !last) break;
                if (length > 2) two = left > 1 && once[i + 1] == '$';
                else if (length == 2 && left > 1 && _twice.TryGetValue(once[i] << 8 | once[i + 1], out var same)) (once[i], once[i + 1]) = same;
                i += Math.Min(length, left);
            }
            read = i;
            return once[..i];
        }

        private sealed class Switching(Japanese set, Decoder net) : Waiting
        {
            private bool _two;
            protected override string Take(byte[] all, bool flush, bool keep)
            {
                if (Fallback is { } fallback && net.Fallback != fallback) net.Fallback = fallback;
                bool two = _two;
                byte[] once = set.Once(all, flush, ref two, out int read);
                var chars = new char[net.GetCharCount(once, 0, once.Length, flush)];
                if (!keep) return new string(chars);       // only the length is asked
                net.GetChars(once, 0, once.Length, chars, 0, flush);
                Left = all[read..];
                _two = !flush && two;
                return new string(chars);
            }
            public override void Reset() { base.Reset(); _two = false; net.Reset(); }
        }
    }
}
