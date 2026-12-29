// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Models;
using MimeKit;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>
/// Compares a converted message with its original. It walks the original on its own and never asks the mapper what
/// should be there, so a mistake in the mapper cannot hide itself. Findings name no content.
/// </summary>
internal static class MailInventory
{
    /// <param name="raw">The mail as it is in the file.</param>
    /// <param name="contents">False when the files were only measured, as in a scan. Then lengths are compared.</param>
    internal static void Compare(MimeMessage original, MailMessage mapped, List<string> warnings, bool contents = true, Func<Stream>? raw = null, ProtectedMail.Source? source = null)
    {
        source ??= new(null);
        // A part that could not be read has its own warning.
        int known = warnings.Classified().Count(w => w.Code is "embedded-message-omitted" or "attachment-decode-failed");
        int omitted = 0, changed = 0, added = 0;
        bool guessed = mapped.HeadersGuessed;
        bool unreadable = mapped.HeadersLost || People.Append(HeaderId.Subject).Any(field => original.Headers.Where(h => h.Id == field).Any(h => !CharsetCheck.HeaderFits(h.RawValue, h.Value)));
        var text = new Body(mapped.TextBody);
        var html = new Body(mapped.HtmlBody);
        var files = mapped.Attachments;
        var used = new bool[files.Count];
        var unmatched = new List<MimeEntity>();
        var described = new List<MimeEntity>();
        int strangers = 0;
        int next = 0;
        HashSet<MimeEntity> exact = contents ? CopiedExactly(original.Body, mapped, source) : [];

        string? shown = null;   // the text of the HTML without any space
        var leaves = Leaves(original.Body).ToList();
        // How many parts with this name did not become a file. One of them can be the body.
        var bodies = leaves.Select(l => NameOf(l.Part)).OfType<string>().GroupBy(n => n).ToDictionary(g => g.Key, g => g.Count());
        foreach (MailAttachment stored in files)
            if (bodies.ContainsKey(stored.FileName ?? "")) bodies[stored.FileName!]--;
        MimeEntity? receipt = mapped.Receipt is null ? null : ReceiptForm.Of(original)?.Part, meeting = mapped.Meeting is null ? null : MeetingForm.Of(original)?.Part;
        bool noOther = !leaves.Any(l => l.Part is TextPart { IsAttachment: false } t && (t.IsPlain || t.IsHtml) && !MimeMessageMapper.IsLink(t));
        Dictionary<string, int> names = leaves.SelectMany(l => LinkNames(l.Part)).GroupBy(n => n).ToDictionary(g => g.Key, g => g.Count());
        foreach (var (leaf, version) in leaves)
        {
            // The note has the part itself.
            if ((leaf == receipt || leaf == meeting) && (!contents || mapped.Layout?.Contains(Raw(leaf), StringComparison.Ordinal) == true)) continue;
            if (leaf is Multipart undivided)   // no usable boundary
            {
                if (!text.Take(Judge(TextDecoder.Decode(undivided)))) omitted++;
                continue;
            }
            string? name = NameOf(leaf);
            string? address = MimeMessageMapper.LinkOf(leaf);
            bool linked = address is not null && MimeMessageMapper.IsLink(leaf);
            if (address is not null && !linked && Reverse.PstMailReader.LinkTo(address) is not null)
                warnings.Warn("attachment-link-omitted", "A part of this message has a file and the address of another one. The PST has the file.");
            bool shared = false;
            bool attached = leaf.ContentDisposition?.Disposition.Equals(ContentDisposition.Attachment, StringComparison.OrdinalIgnoreCase) == true;
            bool file = leaf is MessagePart || name is not null || attached;
            // A named text can be the body. Then the note about the arrangement has its name.
            if (!attached && name is not null && leaf is TextPart && bodies[name] > 0 &&
                (mapped.Protected?.File.IsMail == true || mapped.Layout?.Contains(name, StringComparison.Ordinal) == true)) (file, shared) = (false, true);
            if (name is not null && leaf.Headers.Any(h => h.Id is HeaderId.ContentType or HeaderId.ContentDisposition && !CharsetCheck.HeaderFits(h.RawValue, name))) unreadable = true;
            DecodedText? decoded = !file && !linked && leaf is TextPart readable && (readable.IsHtml || readable.IsPlain) ? TextDecoder.Decode(readable) : null;
            if (decoded is not null && leaf is TextPart { IsHtml: true } rich && html.Take(TextOf(rich, decoded)))
            {
                Judge(decoded);
                if (shared) bodies[name!]--;
                continue;
            }
            if (decoded is not null && leaf is TextPart { IsPlain: true } plain && text.Take(TextOf(plain, decoded)))
            {
                Judge(decoded);
                if (shared) bodies[name!]--;
                // Outlook shows only the HTML, so other text of the mail must be in it too.
                if (!version && !string.IsNullOrWhiteSpace(mapped.HtmlBody) &&
                    !(shown ??= NoSpace(Writing.PstWriter.HtmlToPlainText(mapped.HtmlBody))).Contains(NoSpace(TextOf(plain, decoded)), StringComparison.Ordinal)) omitted++;
                continue;
            }
            // Outlook shows no other text of this mail, so it must show this one.
            if (noOther && !file && leaf is TextPart strange && BodyMapper.IsOtherText(strange))
            {
                if (!text.Take(Judge(TextDecoder.Decode(strange))) && !version) omitted++;
                if (contents && mapped.Layout?.Contains(Raw(leaf), StringComparison.Ordinal) != true) strangers++;
                continue;
            }
            // One of several versions need not be shown, as long as another one is.
            // The note has it. It can be a file too. A scan makes no note.
            if (!file && !leaf.ContentType.IsMimeType("text", "x-moz-deleted") && leaf is TextPart other && (!(other.IsPlain || other.IsHtml) || (version && !(string.IsNullOrEmpty(mapped.TextBody) && string.IsNullOrEmpty(mapped.HtmlBody)))) &&
                (contents ? mapped.Layout?.Contains(Raw(leaf), StringComparison.Ordinal) == true : version)) { described.Add(leaf); continue; }
            if (linked)
            {
                int link = next;
                while (link < files.Count && !(files[link].Link == address && (name is null || files[link].FileName == name))) link++;
                if (link < files.Count) { used[link] = true; next = link + 1; continue; }
            }
            byte[]? hash;
            long length;
            try { (hash, length) = Fingerprint(leaf, contents); }
            catch (Exception ex) when (ex is not (OutOfMemoryException or AttachmentSpillException)) { unmatched.Add(leaf); continue; }
            // Files that a link cannot tell apart may be in another order, so that Outlook shows the one that Thunderbird shows.
            bool anywhere = LinkNames(leaf).Any(n => names[n] > 1);
            int at = anywhere ? 0 : next;
            while (at < files.Count && (used[at] || !Same(files[at], hash, length) || (anywhere && name is not null && files[at].FileName != name))) at++;
            if (at == files.Count) { unmatched.Add(leaf); continue; }
            used[at] = true;
            files[at].Sha256 = hash;
            if (name is not null && files[at].FileName != name) changed++;
            if (!anywhere) next = at + 1;
        }

        foreach (MimeEntity leaf in described)
        {
            if (!used.Contains(false)) break;
            var (hash, length) = Fingerprint(leaf, contents);
            for (int at = 0; at < files.Count; at++)
                if (!used[at] && Same(files[at], hash, length)) { used[at] = true; files[at].Sha256 = hash; break; }
        }

        string Judge(DecodedText decoded)
        {
            guessed |= decoded.Guessed;
            unreadable |= decoded.Lost;
            return decoded.Text;
        }

        foreach (MimeEntity leaf in unmatched)
        {
            // The same name or kind is still there, so the part was altered rather than left out.
            string? name = NameOf(leaf);
            int at = 0;
            while (at < files.Count && (used[at] || files[at].MimeType != StatedType.Of(leaf) || (name is not null && files[at].FileName != name))) at++;
            if (at < files.Count) { used[at] = true; changed++; }
            else if (leaf is TextPart { IsPlain: true } && text.HasRest) { text.Clear(); changed++; }
            else if (leaf is TextPart { IsHtml: true } && html.HasRest) { html.Clear(); changed++; }
            else if (known > 0) known--;
            else omitted++;
        }
        added += used.Count(u => !u);
        // Text made from HTML has no counterpart in the original.
        if (string.IsNullOrEmpty(mapped.HtmlBody) && text.HasRest) added++;

        // Outlook takes everything out of a mail that is stored as it was signed.
        bool whole = mapped.Protected?.File is { IsMail: true } && (!contents || IsStoredWhole(original.Body!, mapped.Protected.File, raw));
        if (whole) omitted = 0; else changed += strangers;
        // With the original of Outlook the parts are made by our own export.
        if (contents && !whole && mapped.Original is not ({ Rtf: not null } or { Bodies: not null }) && original.Body is { } body && 
            (mapped.Layout is { } noted && !ProtectedMail.IsNote(noted) && BodyLayout.TreeOf(noted) is null ||   // too deep for its own reader
             !FieldsAreKept(body, exact, BodyLayout.TreeOf(mapped.Layout) ?? BodyLayout.Usual(mapped.TextBody, mapped.HtmlBody, files.Select(f => f.IsInline).ToList()), top: true)))
            warnings.Warn("part-fields-omitted", "Some of what the parts of this message say about themselves is not in the PST, such as a description or the date of a file.");

        // The library drops an end of a line that stands in an encoded word, and the mapper makes a space of it.
        if (Collapse(original.Subject) != Collapse(mapped.Subject) &&
            Collapse(original.Headers.FirstOrDefault(h => h.Id == HeaderId.Subject) is { } subject ? MimeKit.Utils.Rfc2047.DecodeText(subject.RawValue) : null) != Collapse(mapped.Subject)) changed++;
        if (omitted > 0) warnings.Warn("part-omitted", $"{omitted} part(s) of this message were not converted.");
        if (changed > 0) warnings.Warn("content-changed", $"{changed} part(s) of this message differ from the original.");
        if (added > 0) warnings.Warn("part-added", $"{added} part(s) of the converted message are not in the original.");

        // Outlook knows a protected mail by its class. In any other mail the protected part must come back as it was.
        if (contents && !whole && !(ProtectedMail.IsCms(original.Body) ? mapped.Protected?.File == files.FirstOrDefault() : ProtectedMail.Groups(original.Body).All(exact.Contains)))
            warnings.Warn("protected-mail-changed", "This message is signed or encrypted. It was converted as an ordinary message with files, so its signature cannot be checked, or it cannot be opened, as before.");
        if (mapped.Meeting is null && leaves.Where(l => IsInvitation(l.Part)).Select(l => l.Part).ToList() is { Count: > 0 } calendars)
            warnings.Warn("meeting-mail-changed", "This message is an invitation, a cancellation or an answer to one. It was converted as an ordinary message with a calendar file.",
                // In a damaged mail nobody can tell whether the calendar file still has the whole meeting.
                calendars.TrueForAll(IsWholeFile) && !warnings.Classified().Any(w => w.Code == "source-data-damaged") ? Reporting.IssueOrigin.Destination : null);

        if (unreadable) warnings.Warn("charset-unsupported", "Some letters of this message are lost or may be wrong, because they fit no known character set.");
        if (guessed) warnings.Warn("charset-guessed", "The character set of some text is not named, or the name is wrong. It was read in the one that fits best.", Reporting.IssueOrigin.Source);
        if (mapped.Date is null && !string.IsNullOrWhiteSpace(original.Headers[HeaderId.Date]))
            warnings.Warn("date-unreadable", "The date of this message could not be read.", Reporting.IssueOrigin.Source);
        MailDate.Reading? last = MimeMessageMapper.LastHop(original, out bool skipped), expires = MailDate.Of(original, "Expires") ?? MailDate.Of(original, "Expiry-Date");
        // Some programs write a word, or a number such as 0 for "at once". That is no date.
        if (skipped || last is null && Unreadable("Delivery-Date") || expires is null && (Unreadable("Expires") || Unreadable("Expiry-Date")))
            warnings.Warn("date-unreadable", "A time of delivery or an expiry date of this message could not be read. It is in the stored internet headers.", Reporting.IssueOrigin.Source);
        if (new[] { MailDate.Of(original, "Date"), last ?? MailDate.Of(original, "Delivery-Date"), expires }.Any(d => d is { ZoneCertain: false }))
            warnings.Warn("date-zone-uncertain", "A date of this message has no time zone, or one that is not certain, so its time can be wrong by some hours.", Reporting.IssueOrigin.Source);

        // The PST has it as a file of its own that opens as a calendar, and it says everything that the mail says of the meeting.
        bool IsWholeFile(MimeEntity part)
        {
            var (hash, length) = Fingerprint(part, contents);
            if (!mapped.StoredFiles.Select(f => f.File).Any(f => !f.IsInline && CalendarFile.IsName(f.FileName) && !CalendarFile.IsPerhapsPicture(f, mapped.HtmlBody) && Same(f, hash, length))) return false;
            using var bytes = new MemoryStream();
            WriteFile(part, bytes);
            return CalendarFile.SaysOnce(part.Headers[HeaderId.ContentType]) && CalendarFile.IsWhole(bytes.ToArray(), part.ContentType.Charset, part.ContentType.Parameters["method"]);
        }

        bool Unreadable(string field) => original.Headers[field] is { } value && value.Any(char.IsAsciiDigit) && value.Any(c => char.IsLetter(c) || c == ':') && MailDate.Read(value) is null;

        if (MimeMessageMapper.ParseLastHop(original) is { } hop && MimeMessageMapper.ParseHeaderDate(original, "Delivery-Date") is { } delivery &&
            !MimeMessageMapper.IsSameDelivery(hop, delivery) && !(mapped.ReceivedDate is { } own && MimeMessageMapper.IsSameDelivery(own, delivery)))
            warnings.Warn("delivery-date-differs", "A PST shows one time of delivery. The other one is only in the stored internet headers.", Reporting.IssueOrigin.Notice);   // Thunderbird uses the same one: that of the top Received line

        var from = mapped.From is null ? mapped.AdditionalFrom : mapped.AdditionalFrom.Prepend(mapped.From);
        if (!(Agrees(original, HeaderId.From, from) && Agrees(original, HeaderId.To, mapped.To) &&
              Agrees(original, HeaderId.Cc, mapped.Cc) && Agrees(original, HeaderId.Bcc, mapped.Bcc) &&
              Agrees(original, HeaderId.ReplyTo, mapped.ReplyTo) &&
              Agrees(original, HeaderId.Sender, mapped.Sender is null ? [] : [mapped.Sender], firstOnly: warnings.Classified().Any(w => w.Code == MimeMessageMapper.SeveralSenders)) &&
              (mapped.Sender is not null || original.Headers[HeaderId.Sender]?.Trim() is null or "" or "<>" || NamesNobody(original))))
            warnings.Warn("address-changed", "A sender or recipient of this message differs from the original.");
    }

    // Each part is compared with its own place in the note. One that was left out has its own warning.
    private static bool FieldsAreKept(MimeEntity part, HashSet<MimeEntity> exact, BodyLayout.Node? note, bool top)
    {
        if (MimeMessageMapper.IsWholeFile(part) || exact.Contains(part) || note is BodyLayout.File { Original: not null }) return true;   // stored with its header
        if (top && part is Multipart { Count: 0, Preamble: null or "" }) return true;     // a mail without a body: all its fields are in the stored header
        if (note is BodyLayout.Raw copy) return copy.Content == Raw(part);
        bool body = part is TextPart { IsAttachment: false } text && (text.IsPlain || text.IsHtml), group = part is Multipart;
        // Without an exact copy it comes back as an ordinary one, and that has its own warning.
        bool other = ProtectedMail.IsGroup(part);
        var headers = top ? [] : part.Headers.Where(h => PartFields.IsKept(h, file: !group && !body && part is not MessagePart)).ToList();
        var type = other ? [] : part.ContentType.Parameters.Where(p => PartFields.IsKept(part, p)).ToList();
        var placed = part.ContentDisposition?.Parameters.Where(p => !p.Name.Equals("filename", StringComparison.OrdinalIgnoreCase)).ToList() ?? [];
        bool unusual = part.ContentDisposition is { } way && !PartFields.IsUsual(way);
        if (headers.Count + type.Count + placed.Count > 0 || unusual || MalformedType.SpellingOf(part) is not null)
        {
            if (note?.Fields is not { } fields) return false;
            using MimeEntity said = PartFields.Load("X-Mozilla-Start: x\r\n" + fields + "\r\n");
            var lines = said.Headers.Select(PartFields.Plain).ToHashSet();
            if (PartFields.SpellingIn(said) != MalformedType.SpellingOf(part)) return false;
            if (!headers.All(h => lines.Contains(PartFields.Plain(h))) || !type.All(p => said.ContentType.Parameters[p.Name] == p.Value) ||
                !placed.All(p => said.ContentDisposition?.Parameters[p.Name] == p.Value) || unusual && said.ContentDisposition?.Disposition != part.ContentDisposition!.Disposition) return false;
        }
        if (part is not Multipart all) return true;
        var kept = note as BodyLayout.Group;
        if (all.Count > 0 && !(Has(all.Preamble, kept?.Preamble) && (Reverse.OriginalFormat.IsIn(all, out _) || Has(all.Epilogue, kept?.Epilogue)))) return false;
        int at = 0;
        foreach (MimeEntity child in all)
        {
            BodyLayout.Node? own = kept is not null && at < kept.Parts.Count && (all.Count == kept.Parts.Count || Fits(child, kept.Parts[at])) ? kept.Parts[at++] : null;
            if (own is null && kept is not null && child is not Multipart) continue;
            if (!FieldsAreKept(child, exact, own, top: false)) return false;
        }
        return true;

        static bool Has(string? value, string? stored) => string.IsNullOrWhiteSpace(value) || value == stored;
        static bool Fits(MimeEntity child, BodyLayout.Node node) => node switch
        {
            BodyLayout.Group => child is Multipart { Count: > 0 },
            BodyLayout.Exact => ProtectedMail.IsGroup(child),
            BodyLayout.Raw copy => copy.Content == Raw(child),
            BodyLayout.Text => child is TextPart,
            _ => child is not Multipart,
        };
    }

    private static readonly HeaderId[] People = [HeaderId.From, HeaderId.Sender, HeaderId.ReplyTo, HeaderId.To, HeaderId.Cc, HeaderId.Bcc];

    internal static string? NameOf(MimeEntity part) =>
        (part.ContentDisposition?.FileName is { Length: > 0 } name ? name : part.ContentType.Name) is { Length: > 0 } found ? found : null;

    private static string NoSpace(string text) => Regex.Replace(text, @"\s+", "");

    /// <param name="firstOnly">There are more, and that has a warning of its own.</param>
    private static bool Agrees(MimeMessage original, HeaderId field, IEnumerable<MailAddress> mapped, bool firstOnly = false)
    {
        List<MailboxAddress> people = AddressField.Mailboxes(original, field);
        // A group without members is in the parsed list only.
        InternetAddressList parsed = field switch
        {
            HeaderId.From => original.From, HeaderId.To => original.To, HeaderId.Cc => original.Cc, HeaderId.Bcc => original.Bcc, HeaderId.ReplyTo => original.ReplyTo,
            _ => new InternetAddressList(people),
        };
        return (firstOnly ? people.Take(1) : people).Select(a => (a.Address, a.Name ?? "")).SequenceEqual(mapped.Select(a => (a.Email, a.Name ?? "")), AddressComparer.Instance) &&
            original.Headers.Where(h => h.Id == field).All(h => HoldsEverything(Encoding.Latin1.GetString(h.RawValue), parsed.Concat(people)));
    }

    // A group without members, such as undisclosed-recipients:;
    private static bool NamesNobody(MimeMessage mail) =>
        mail.Headers.Where(h => h.Id == HeaderId.Sender).All(h => InternetAddressList.TryParse(h.RawValue, out var list) && list.All(a => a is GroupAddress { Members.Count: 0 }));

    // A blank name counts as none.
    private sealed class AddressComparer : IEqualityComparer<(string, string)>
    {
        internal static readonly AddressComparer Instance = new();
        public bool Equals((string, string) x, (string, string) y) => x.Item1 == y.Item1 && x.Item2.Trim() == y.Item2.Trim();
        public int GetHashCode((string, string) value) => value.Item1.GetHashCode();
    }

    /// <summary>Whether every person in the field is in the parsed list. A parser may leave out what it does not
    /// understand without saying so, and then the mapper has no chance to notice.</summary>
    internal static bool HoldsEverything(string field, IEnumerable<InternetAddress> parsed)
    {
        string all = Letters(string.Concat(parsed.Select(Everything)));
        // Quoted names, comments and encoded words can hold any character and are not addresses.
        var bare = new StringBuilder();
        int at = 0;
        foreach (var (start, end) in AddressField.Literals(field, words: true))
        {
            bare.Append(field, at, start - at).Append(' ');
            at = end;
        }
        bare.Append(field, at, field.Length - at);
        // The old form names the servers on the way before the address, and they do not count (RFC 5322 4.4).
        return Regex.Replace(bare.ToString(), @"<[\s,]*@[^<>:;]*:", "<").Split(',', ';').All(piece =>
        {
            int open = piece.LastIndexOf('<'), close = piece.LastIndexOf('>');
            string person = open >= 0 && close > open ? piece[(open + 1)..close] : piece[(piece.LastIndexOf(':') + 1)..];
            return all.Contains(Letters(person), StringComparison.OrdinalIgnoreCase);
        });

        static string Everything(InternetAddress address) => address is GroupAddress group
            ? group.Name + "|" + string.Concat(group.Members.Select(Everything)) : address.Name + "|" + (address as MailboxAddress)?.Address + "|";
        static string Letters(string value) => Regex.Replace(value, @"[^\x21\x23-\x26\x2A-\x3A\x3D\x3F-\x5B\x5D-\x7E]", "");
    }

    // Version: one of several versions of the same text.
    // The protected parts that the note gives back with every byte. It is worked out the way the export does it.
    private static HashSet<MimeEntity> CopiedExactly(MimeEntity? body, MailMessage mapped, ProtectedMail.Source source)
    {
        List<Multipart> groups = ProtectedMail.Groups(body).ToList();
        if (groups.Count == 0) return [];
        var copies = BodyLayout.Exacts(BodyLayout.TreeOf(mapped.Layout)).Select(e => Hash(s => ProtectedMail.Expand(e, i => mapped.Attachments[i].Content.OpenRead(), s))).OfType<string>().ToHashSet();
        return groups.Where(g => source.Of(g, body) is { } there && Hash(s => { ProtectedMail.WriteTo(there, s); return true; }) is { } hash && copies.Contains(hash)).ToHashSet<MimeEntity>(ReferenceEqualityComparer.Instance);

        static string? Hash(Func<Stream, bool> write)
        {
            using var hash = SHA256.Create();
            using (var bytes = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write)) if (!write(bytes)) return null;
            return Convert.ToHexString(hash.Hash!);
        }
    }

    // The bytes come from the file itself, not from the parser that the mapper used too.
    private static bool IsStoredWhole(MimeEntity body, MailAttachment stored, Func<Stream>? raw)
    {
        using Stream copy = stored.Content.OpenRead();
        if (!ProtectedMail.IsCompleteSigned((Multipart)body, copy)) return false;
        if (raw is null) return true;
        copy.Position = 0;
        using Stream source = raw();
        return HashOf(source).AsSpan().SequenceEqual(HashOf(copy));

        static byte[] HashOf(Stream stream)
        {
            using var hash = new Reverse.LineHash(skipHeaders: true);
            stream.CopyTo(hash);
            return hash.Finish();
        }
    }

    private static bool IsInvitation(MimeEntity part) => part.ContentType.IsMimeType("text", "calendar") && part.ContentDisposition?.IsAttachment != true &&
        part.ContentType.Parameters["method"]?.Trim().ToUpperInvariant() is "REQUEST" or "CANCEL" or "REPLY" or "COUNTER" or "DECLINECOUNTER" or "REFRESH" or "ADD";

    internal static IEnumerable<(MimeEntity Part, bool Version)> Leaves(MimeEntity? entity, bool version = false) => entity switch
    {
        null => [],
        Multipart { Count: 0 } empty => string.IsNullOrWhiteSpace(empty.Preamble) ? [] : [(empty, version)],
        Multipart group => group.SelectMany(part => Leaves(part, version || group is MultipartAlternative)),
        _ => [(entity, version)],
    };

    private static string TextOf(TextPart part, DecodedText decoded)
    {
        string text = decoded.Text;
        return part.IsFlowed && part.ContentType.Parameters["delsp"]?.Equals("yes", StringComparison.OrdinalIgnoreCase) == true
            ? Unflowed(text) : text;
    }

    // RFC 3676 in steps over the whole text. The mapper goes line by line, so neither repeats a mistake of the other.
    internal static string Unflowed(string text)
    {
        const string words = "\uFFFE", alone = "\uFFFF", soft = "\uFDD0";   // where the words of a line start, the end of a signature line, a line that goes on
        text = Regex.Replace(text.Replace("\r\n", "\n"), "^(>*) ?", "$1" + words, RegexOptions.Multiline);
        text = Regex.Replace(text, $"^(>*{words}-- )$", "$1" + alone, RegexOptions.Multiline);
        text = Regex.Replace(text, " $", soft, RegexOptions.Multiline);
        text = Regex.Replace(text, $"(?<=^(>*){words}[^\n]*){soft}\n\\1{words}(?!-- {alone})", "", RegexOptions.Multiline);
        return text.Replace(">" + words, "> ").Replace(words, "").Replace(alone, "").Replace(soft, "");
    }

    private static string Raw(MimeEntity part) => BodyMapper.RawOf(part);

    /// <summary>The bytes that the file of this part has.</summary>
    internal static void WriteFile(MimeEntity leaf, Stream stream)
    {
        if (MimeMessageMapper.IsWholeFile(leaf)) leaf.WriteTo(LineEnds.CrLf, stream);
        else if (leaf is MessagePart mail) SourceParser.WriteTo(mail, stream);
        else if (leaf is MimePart { Content: { } content }) content.DecodeTo(stream);
    }

    private static (byte[]? Hash, long Length) Fingerprint(MimeEntity leaf, bool contents)
    {
        using var hash = contents ? SHA256.Create() : null;
        var counter = new CountingStream();
        using (var stream = hash is null ? (Stream)counter : new CryptoStream(counter, hash, CryptoStreamMode.Write, leaveOpen: true))
        {
            WriteFile(leaf, stream);
        }
        return (hash?.Hash, counter.BytesWritten);
    }

    private static IEnumerable<string> LinkNames(MimeEntity part) =>
        new[] { part.ContentId is { Length: > 0 } id ? "cid:" + id : null, part.Headers[HeaderId.ContentLocation]?.Trim() }.Where(n => !string.IsNullOrEmpty(n)).OfType<string>().Distinct();

    private static bool Same(MailAttachment file, byte[]? hash, long length)
    {
        if (file.Content.Length != length) return false;
        if (hash is null) return true;
        using Stream stream = file.Content.OpenRead();
        return SHA256.HashData(stream).AsSpan().SequenceEqual(hash);
    }

    private static string Collapse(string? value) => Regex.Replace(value ?? "", @"\s+", " ").Trim();

    // The converted text. Every original text is taken out of it, in order, so that the rest shows what was added.
    private sealed class Body(string? value)
    {
        private readonly string _value = Unify(value);
        private readonly StringBuilder _rest = new();
        private int _at;

        internal bool HasRest => !string.IsNullOrWhiteSpace(_rest.ToString()) || !string.IsNullOrWhiteSpace(_value[_at..]);
        internal void Clear() { _rest.Clear(); _at = _value.Length; }

        internal bool Take(string? original)
        {
            string part = Unify(original);
            int found = _value.IndexOf(part, _at, StringComparison.Ordinal);
            if (found < 0) return false;
            _rest.Append(_value, _at, found - _at);
            _at = found + part.Length;
            return true;
        }

        private static string Unify(string? text) => (text ?? "").Replace("\r\n", "\n");
    }
}
