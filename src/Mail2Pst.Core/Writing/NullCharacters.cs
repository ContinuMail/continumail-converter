// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Mail2Pst.Core.Models;
using PSTFileFormat;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// A text in a PST ends at a NUL for every program that reads it with MAPI, so what follows one would be out of sight.
/// The import takes these characters out of all texts of a mail, and out of a subject the other control characters too.
/// A note keeps where they were. It names each text by its place and its hash, so a text that was changed in Outlook, and the
/// same words in another place, stay as they are.
/// </summary>
internal static class NullCharacters
{
    internal const PropertyID Property = (PropertyID)0x6614;
    private const int LargestText = 1 << 28;

    /// <summary>For the names and addresses that are no values of the mail itself.</summary>
    internal const PropertyID OfReceiver = (PropertyID)0x5FF6;

    // Each kind of text, so that the characters of one never come into another.
    private static char PlaceOf(PropertyID id) => (int)id switch { 0x0037 or 0x0E1D => 'T', 0x0070 => 'C', 0x1000 => 'B', 0x1013 => 'H', 0x007D => 'X', 0x1035 => 'M', 0x1042 => 'R', 0x1039 => 'E', (int)BodyLayout.Property => 'L', 0x5FF6 => 'P', 0x3707 => 'F', _ => 'S' };

    /// <summary>For the texts of a file, whose properties have numbers of their own.</summary>
    internal static Func<PropertyID, string, string>? OfFiles(Func<PropertyID, string, string>? restore) => restore is null ? null : (_, text) => restore((PropertyID)0x3707, text);

    /// <summary>Returns false when a text cannot be put back, because the same place has the same text without these characters.</summary>
    internal static bool TakeOut(MailMessage mail)
    {
        var notes = new Dictionary<string, string>();
        var whole = new List<(char Place, string Text)>();      // texts that had none. Their keys are needed only when another text had some
        bool unclear = false;

        string? Text(char place, string? text, bool title = false)
        {
            if (text is null) return null;
            string clean = Clean(text, title, out string note);
            if (note.Length == 0) { whole.Add((place, text)); return text; }
            string key = KeyOf(place, clean);
            // A note that fits two texts would change one of them into what it never was.
            if (clean.Length == 0 || notes.TryGetValue(key, out string? other) && other != note) { unclear = true; whole.Add((place, clean)); }
            notes[key] = note;
            return clean;
        }
        void Person(char place, MailAddress? person)
        {
            if (person is null) return;
            person.Name = Text(place, person.Name);
            person.Email = Text(place, person.Email)!;
        }

        mail.Subject = Text('T', mail.Subject, title: true);
        mail.ThreadTopic = Text('C', mail.ThreadTopic, title: true);
        mail.TextBody = Text('B', mail.TextBody);
        if (mail.HtmlBody?.Contains('\0') == true)      // stored as bytes, and the note counts these
            mail.HtmlBody = Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(Text('H', Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(mail.HtmlBody)))!));
        mail.TransportHeaders = Text('X', mail.TransportHeaders);
        mail.MessageId = Text('M', mail.MessageId);
        mail.InReplyTo = Text('R', mail.InReplyTo);
        mail.References = Text('E', mail.References);
        mail.Layout = Text('L', mail.Layout);
        foreach (MailAddress person in mail.To.Concat(mail.Cc).Concat(mail.Bcc).Concat(mail.ReplyTo).Concat(mail.AdditionalFrom)) Person('P', person);
        Person('S', mail.From);
        Person('S', mail.Sender);
        foreach (MailAttachment file in mail.StoredFiles.Select(f => f.File))
        {
            file.FileName = Text('F', file.FileName)!;
            file.MimeType = Text('F', file.MimeType)!;
            file.ContentId = Text('F', file.ContentId);
            file.ContentLocation = Text('F', file.ContentLocation);
            file.Charset = Text('F', file.Charset);
            file.Link = Text('F', file.Link);
        }
        if (notes.Count > 0) foreach (var (place, text) in whole) unclear |= notes.Remove(KeyOf(place, text));
        mail.NullCharacters = notes.Count == 0 ? null : string.Join('\n', notes.Select(n => n.Key + n.Value));
        return !unclear;
    }

    private static readonly SearchValues<char> OutOfTitles = SearchValues.Create([.. Enumerable.Range(0, ' ').Select(c => (char)c).Where(c => c != '\t'), '\x7F']);

    // For each run of characters that goes: how many stay since the last one, "x" and how many, or "c" and which one.
    private static string Clean(string text, bool title, out string note)
    {
        bool Goes(char c) => c == '\0' || title && (c < ' ' && c != '\t' || c == '\x7F');
        note = "";
        if (title ? !text.AsSpan().ContainsAny(OutOfTitles) : !text.Contains('\0')) return text;
        var clean = new StringBuilder(text.Length);
        var places = new StringBuilder();
        for (int i = 0, last = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (!Goes(c)) { clean.Append(c); continue; }
            int run = 1;
            while (c == '\0' && i + 1 < text.Length && text[i + 1] == '\0') { run++; i++; }
            places.Append(' ').Append(clean.Length - last);
            if (run > 1) places.Append('x').Append(run);
            if (c != '\0') places.Append('c').Append((int)c);
            last = clean.Length;
        }
        note = places.ToString();
        return clean.ToString();
    }

    private static string KeyOf(char place, ReadOnlySpan<char> text) => place + Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(text)), 0, 12);

    /// <summary>Puts the characters back into every text that is still as it was stored. Null when the mail had none.</summary>
    internal static Func<PropertyID, string, string>? ReaderOf(PropertyContext pc)
    {
        if (pc.GetRecordByPropertyID(Property) is null || pc.GetStringProperty(Property) is not { } note) return null;
        var notes = new Dictionary<string, string>();
        foreach (string line in note.Split('\n'))
            if (line.IndexOf(' ') is > 0 and var end) notes[line[..end]] = line[end..];
        return (id, text) =>
        {
            char place = PlaceOf(id);
            // The mark before a subject is no part of it.
            int mark = place is 'T' or 'C' && text.Length > 1 && text[0] == '\u0001' ? 2 : 0;
            return notes.TryGetValue(KeyOf(place, text.AsSpan(mark)), out string? places) ? string.Concat(text.AsSpan(0, mark), Whole(text[mark..], places)) : text;
        };
    }

    private static string Whole(string clean, string places)
    {
        var text = new StringBuilder(clean.Length);
        int at = 0;
        foreach (string place in places.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] sign = place.Split('c'), run = sign[0].Split('x');
            if (!Number(run[0], out int stay) || stay > clean.Length - at) return clean;      // somebody changed the note
            int times = 1, code = 0;
            if (run.Length > 1 && !Number(run[1], out times) || sign.Length > 1 && !Number(sign[1], out code) || code > 0x7F || times > LargestText - text.Length - stay) return clean;
            text.Append(clean, at, stay).Append((char)code, times);
            at += stay;
        }
        return text.Append(clean, at, clean.Length - at).ToString();

        static bool Number(string digits, out int number) => int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    internal static byte[]? Html(PropertyContext pc)
    {
        byte[]? html = pc.GetBytesProperty(PropertyID.PidTagHtml);
        return html is not null && pc.Restore is { } restore ? Encoding.Latin1.GetBytes(restore(PropertyID.PidTagHtml, Encoding.Latin1.GetString(html))) : html;
    }

    /// <summary>Runs something on the texts as they are stored.</summary>
    internal static T AsStored<T>(PropertyContext pc, Func<T> read)
    {
        var restore = pc.Restore;
        pc.Restore = null;
        try { return read(); }
        finally { pc.Restore = restore; }
    }
}
