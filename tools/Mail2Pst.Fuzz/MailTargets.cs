// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Net;
using System.Text;
using Mail2Pst.Core;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reverse;
using static Mail2Pst.Fuzz.Harness;

namespace Mail2Pst.Fuzz;

/// <summary>Mail as it comes, mail that is built here from known values, and RTF.</summary>
internal static class MailTargets
{
    private static readonly byte[] FromLine = "From - Thu Jan  1 00:00:00 2026\n"u8.ToArray();

    private static byte[] Plain(string subject, string text) => Encoding.ASCII.GetBytes(
        $"From: a@example.com\nTo: b@example.org\nSubject: {subject}\nMessage-ID: <{subject}@example.com>\nDate: Thu, 1 Jan 2026 10:00:00 +0000\nMIME-Version: 1.0\nContent-Type: text/plain; charset=us-ascii\n\n{text}\n");

    /// <summary>The input is a mail between two good ones.</summary>
    public static void Mail(byte[] data)
    {
        using var scratch = new Scratch();
        string path = scratch.File("Inbox", [.. FromLine, .. Plain("first", "one"), (byte)'\n', .. FromLine, .. data, (byte)'\n', (byte)'\n', .. FromLine, .. Plain("last", "two")]);
        // Property "no exception": what is wrong with a mail is said in its result.
        List<ParseResult> results = new MboxParser(keepOriginals: true).Parse(path).ToList();
        try
        {
            NoFault(results);
            // Property "mail.isolation": a damaged mail costs only itself.
            foreach (var (result, subject, text) in new[] { (results.FirstOrDefault(), "first", "one"), (results.LastOrDefault(), "last", "two") })
                Check(result is { Success: true, Message: { } mail } && mail.Subject == subject && mail.TextBody?.Trim() == text && mail.Attachments.Count == 0, "mail.isolation", $"the {subject} mail is {Short(result?.Message?.Subject ?? result?.Error)}", subject);

            // Property "mail.scan": a scan counts the mails that a conversion makes.
            List<ParseResult> scan = new MboxParser(measureOnly: true).Parse(path).ToList();
            Check(scan.Count == results.Count && scan.Zip(results).All(p => p.First.Success == p.Second.Success), "mail.scan", $"{results.Count} mails, {scan.Count} in the scan");

            // Property "mail.original": the bytes that are kept are the bytes of the mail. The lines of Thunderbird's own state are no part of them.
            if (results.Count != 3 || results[1].Message is not { Kept: { } kept } middle) return;
            if ( Text(data).Contains("X-Mozilla", StringComparison.OrdinalIgnoreCase) || Text(data).Contains("X-ContinuMail", StringComparison.OrdinalIgnoreCase)) return;
            List<MailAttachment> files = middle.StoredFiles.Select(f => f.File).ToList();
            using Stream? open = KeptMail.Open(kept, i => files[i].Content.OpenRead());
            Check(open is not null, "mail.original", "it does not open", "open");
            using var bytes = new MemoryStream();
            open!.CopyTo(bytes);
            Check(new ReadOnlySpan<byte>(bytes.ToArray()).TrimEnd("\r\n"u8).SequenceEqual(new ReadOnlySpan<byte>(Unquoted(data)).TrimEnd("\r\n"u8)), "mail.original", $"{data.Length} bytes became {bytes.Length}");
        }
        finally { foreach (MailAttachment file in results.SelectMany(r => r.Message?.OwnedFiles ?? [])) file.Content.Dispose(); }
    }

    /// <summary>In an mbox file a line that begins with "From " has a ">" more than in the mail (mboxrd).</summary>
    internal static byte[] Unquoted(byte[] mail) => Encoding.Latin1.GetBytes(System.Text.RegularExpressions.Regex.Replace(Encoding.Latin1.GetString(mail), "(^|\n)>(>*From )", "$1$2"));

    /// <summary>A mail in an exported file, without the line that begins it and the lines for Thunderbird's own state that follow.</summary>
    internal static byte[] Exported(byte[] file) => Encoding.Latin1.GetBytes(System.Text.RegularExpressions.Regex.Replace(Encoding.Latin1.GetString(Unquoted(file)), "^From [^\n]*\n(X-Mozilla-(Status2?|Keys):[^\n]*\n)*", ""));

    private static readonly string[] Charsets = ["utf-8", "iso-8859-1", "windows-1252", "koi8-r", "shift_jis", "gb18030", "iso-8859-7", "windows-1256", "big5", "euc-kr", "us-ascii", "utf-16le"];

    /// <summary>What a built mail has. The mail is written by the code below and not by a mail library.</summary>
    internal sealed record Built(string Subject, string Text, string? Html, string Charset, List<(string Name, byte[] Bytes)> Files, byte[] Bytes);

    internal static Built Build(Fields from, int most = 3)
    {
        CodePages.Register();
        byte how = from.Byte();
        string charset = Charsets[from.Byte() % Charsets.Length];
        Encoding encoding = Encoding.GetEncoding(charset);
        string subject = string.Join(' ', from.Line().Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (subject.Length > 200) subject = subject[..200].TrimEnd('\uD800', ' ');
        if (subject.Length > 0 && char.IsHighSurrogate(subject[^1])) subject = subject[..^1];
        // Only what the character set can say. A mark at the start or a byte 0x80 to 0x9F in iso-8859-1 would be something else.
        string text = Fitting(from.Plain()), html = Fitting(from.Plain());
        var files = new List<(string, byte[])>();
        for (int i = 0; i < most && !from.AtEnd; i++)
        {
            string name = string.Concat(from.Line().Where(c => c is not ('/' or '\\' or '"' or ':' or '*' or '?' or '<' or '>' or '|'))).Trim(' ', '.');
            files.Add((name.Length is > 0 and < 60 ? name : $"file{i}.bin", from.Bytes()));
        }

        var mail = new MemoryStream();
        void Line(string line) => mail.Write(Encoding.ASCII.GetBytes(line + "\r\n"));
        Line("From: Anna <anna@example.com>"); Line("To: Bo <bo@example.org>"); Line("Message-ID: <built@example.com>"); Line("Date: Thu, 1 Jan 2026 10:00:00 +0000");
        Line("Subject: " + (subject.Length == 0 ? "" : string.Join("\r\n ", Words(subject)))); Line("MIME-Version: 1.0");
        bool both = (how & 1) != 0, mixed = files.Count > 0;
        if (mixed) { Line("Content-Type: multipart/mixed; boundary=\"=_m\""); Line(""); Line("--=_m"); }
        if (both) { Line("Content-Type: multipart/alternative; boundary=\"=_a\""); Line(""); Line("--=_a"); }
        Body("plain", text);
        if (both) { Line("--=_a"); Body("html", $"<html><body><p>{WebUtility.HtmlEncode(html)}</p></body></html>"); Line("--=_a--"); }
        foreach (var (name, bytes) in files)
        {
            Line("--=_m"); Line("Content-Type: application/octet-stream");
            Line("Content-Disposition: attachment; filename*=utf-8''" + Uri.EscapeDataString(name)); Line("Content-Transfer-Encoding: base64"); Line("");
            Line(Convert.ToBase64String(bytes, Base64FormattingOptions.InsertLineBreaks));
        }
        if (mixed) Line("--=_m--");
        return new(subject, text, both ? html : null, charset, files, mail.ToArray());

        void Body(string kind, string content)
        {
            byte[] bytes = encoding.GetBytes(content.Replace("\n", "\r\n"));
            Line($"Content-Type: text/{kind}; charset={charset}");
            // A line end of quoted-printable is one byte for each letter, so it does not fit utf-16.
            if ((how & 6) != 0 || charset == "utf-16le" || bytes.Contains((byte)0)) { Line("Content-Transfer-Encoding: base64"); Line(""); Line(Convert.ToBase64String(bytes, Base64FormattingOptions.InsertLineBreaks)); return; }
            Line("Content-Transfer-Encoding: quoted-printable"); Line("");
            var line = new StringBuilder();
            for (int i = 0; i < bytes.Length; i++)
            {
                if (bytes[i] == '\r' && i + 1 < bytes.Length && bytes[i + 1] == '\n') { Line(line.ToString()); line.Clear(); i++; continue; }
                line.Append(bytes[i] is > 0x20 and < 0x7F and not (byte)'=' ? ((char)bytes[i]).ToString() : $"={bytes[i]:X2}");
                if (line.Length > 72) { Line(line + "="); line.Clear(); }
            }
            Line(line.ToString());
        }

        string Fitting(string said)
        {
            string kept = string.Concat(said.EnumerateRunes().Where(r => r.Value is '\n' or '\t' or (>= 0x20 and not 0xFEFF and not 0xFFFE and not 0xFFFD and not (>= 0xE000 and < 0xF900))).Select(r => r.ToString()).Where(c => encoding.GetString(encoding.GetBytes(c)) == c));
            return encoding.GetString(encoding.GetBytes(kept)) == kept ? kept : string.Concat(kept.Where(char.IsAscii));
        }

        // 45 bytes in each word, and no character over two of them (RFC 2047).
        static IEnumerable<string> Words(string subject)
        {
            var word = new List<byte>();
            foreach (Rune rune in subject.EnumerateRunes())
            {
                byte[] one = Encoding.UTF8.GetBytes(rune.ToString());
                if (word.Count + one.Length > 42) { yield return $"=?utf-8?B?{Convert.ToBase64String(word.ToArray())}?="; word.Clear(); }
                word.AddRange(one);
            }
            yield return $"=?utf-8?B?{Convert.ToBase64String(word.ToArray())}?=";
        }
    }

    /// <summary>The input gives the values of a mail, so what must come out is known.</summary>
    public static void Values(byte[] data)
    {
        Built built = Build(new Fields(data));
        using var scratch = new Scratch();
        ParseResult result = new MboxParser(keepOriginals: true).Parse(scratch.File("Inbox", [.. FromLine, .. built.Bytes])).Single();
        try
        {
            NoFault([result]);
            Check(result.Message is not null, "text.read", Short(result.Error));
            MailMessage mail = result.Message!;
            // Property "text.same": the values of a mail without a fault are read as they were written.
            Check((mail.Subject ?? "") == built.Subject, "text.same", $"{Short(built.Subject)} became {Short(mail.Subject)}", "subject");
            Check(Even(mail.TextBody) == Even(built.Text), "text.same", $"{built.Charset}: {Short(built.Text)} became {Short(mail.TextBody)}", "text");
            Check(built.Html is null || Even(mail.HtmlBody).Contains(Even(WebUtility.HtmlEncode(built.Html))), "text.same", $"{built.Charset}: {Short(built.Html)} became {Short(mail.HtmlBody)}", "html");
            Check(mail.Attachments.Select(a => a.FileName).SequenceEqual(built.Files.Select(f => f.Name)), "text.same", $"{Short(string.Join('|', built.Files.Select(f => f.Name)))} became {Short(string.Join('|', mail.Attachments.Select(a => a.FileName)))}", "names");
            Check(mail.Attachments.Zip(built.Files).All(p => p.First.Content.ReadAllBytes().AsSpan().SequenceEqual(p.Second.Bytes)), "text.same", "the bytes of a file", "files");
            // Property "text.false-alarm": such a mail has no damage.
            Check(!result.Warnings.Exists(w => w.Contains("damaged", StringComparison.OrdinalIgnoreCase)), "text.false-alarm", Short(string.Join('|', result.Warnings)));
        }
        finally { foreach (MailAttachment file in result.Message?.OwnedFiles ?? []) file.Content.Dispose(); }
    }

    internal static string Even(string? text) => (text ?? "").Replace("\r\n", "\n").TrimEnd('\n');

    // ---- RTF ---------------------------------------------------------------------------------------------

    public static void Rtf(byte[] data)
    {
        // Property "no exception": first as the bytes of the property, then as RTF in a container that is right.
        RtfBodyConverter.Convert(data, null);
        if (RtfBodyConverter.Convert(Container([.. "{\\rtf1"u8, .. data]), null) is { } body) RtfBodyConverter.HasContent(body);

        var from = new Fields(data);
        byte how = from.Byte();
        string text = string.Concat(from.Plain().Where(c => c is not ('\uFFFD' or '\uFEFF') && (c < 0xE000 || c >= 0xF900))).Replace("\t", " ");
        // Property "rtf.text": text that is written by the rules of RTF is read as it was, in the plain text and in the HTML.
        RtfBody? read = RtfBodyConverter.Convert(Container(Encoding.ASCII.GetBytes($"{{\\rtf1\\ansi\\ansicpg1252\\deff0\\uc1{{\\fonttbl{{\\f0 Arial;}}}}\\pard\\plain\\f0\\fs20 {(how % 2 == 1 ? "\\b " : "")}{Escaped(text)}\\par}}")), null);
        Check(read is not null && Words(read.Plain) == Words(text), "rtf.text", $"{Short(text)} became {Short(read?.Plain)}", "plain");
        string shown = System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace(read!.Html ?? "", @"(?is)<(style|title|head)\b.*?</\1>", ""), "(?i)<(br|/p|/div)[^>]*>", "\n");
        Check(Words(WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(shown, "<[^>]*>", ""))) == Words(text), "rtf.text", $"{Short(text)} became {Short(shown)}", "html");

        // Property "rtf.wrapped": HTML that Outlook wrapped in RTF comes out as it was ([MS-OXRTFEX]).
        string inside = text.Replace("\n", " ").Trim();
        if (inside.Length == 0) return;
        string wrapped = $"{{\\rtf1\\ansi\\ansicpg1252\\fromhtml1 \\deff0{{\\fonttbl{{\\f0 Arial;}}}}{{\\*\\htmltag64 <p>}}\\htmlrtf {{\\htmlrtf0 {Escaped(WebUtility.HtmlEncode(inside))}\\htmlrtf }}\\htmlrtf0 {{\\*\\htmltag72 </p>}}}}";
        RtfBody? html = RtfBodyConverter.Convert(Container(Encoding.ASCII.GetBytes(wrapped)), null);
        Check(html is { Encapsulated: true, Html: { } own } && WebUtility.HtmlDecode(own).Trim() == $"<p>{inside}</p>", "rtf.wrapped", $"{Short(inside)} became {Short(html?.Html)}");

        static string Words(string? text) => string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        static string Escaped(string text) => string.Concat(text.Select(c => c switch { '\\' or '{' or '}' => "\\" + c, '\n' => "\\line ", < (char)0x80 => c.ToString(), _ => $"\\u{(short)c}?" }));
    }

    // [MS-OXRTFCP] 2.1.3.1: sizes, "MELA" for text that is not compressed, and no checksum.
    private static byte[] Container(byte[] rtf) => [.. BitConverter.GetBytes(rtf.Length + 12), .. BitConverter.GetBytes(rtf.Length), .. "MELA"u8, 0, 0, 0, 0, .. rtf];
}
