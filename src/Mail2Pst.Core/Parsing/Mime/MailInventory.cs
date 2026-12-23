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
    /// <param name="contents">False when the files were only measured, as in a scan. Then lengths are compared.</param>
    internal static void Compare(MimeMessage original, MailMessage mapped, List<string> warnings, bool contents = true)
    {
        // A part that could not be read has its own warning.
        int known = warnings.Classified().Count(w => w.Code is "embedded-message-omitted" or "attachment-decode-failed");
        int omitted = 0, changed = 0, added = 0;
        bool unreadable = People.Append(HeaderId.Subject).Any(field => original.Headers.Where(h => h.Id == field).Any(h => !CharsetCheck.HeaderFits(h.RawValue, h.Value)));
        var text = new Body(mapped.TextBody);
        var html = new Body(mapped.HtmlBody);
        var files = mapped.Attachments;
        var used = new bool[files.Count];
        var unmatched = new List<MimeEntity>();
        int next = 0;

        string? shown = null;   // the text of the HTML without any space
        var leaves = Leaves(original.Body).ToList();
        // How many parts with this name did not become a file. One of them can be the body.
        var bodies = leaves.Select(l => NameOf(l.Part)).OfType<string>().GroupBy(n => n).ToDictionary(g => g.Key, g => g.Count());
        foreach (MailAttachment stored in files)
            if (bodies.ContainsKey(stored.FileName ?? "")) bodies[stored.FileName!]--;
        foreach (var (leaf, version) in leaves)
        {
            if (leaf is Multipart undivided)   // no usable boundary
            {
                if (!text.Take(undivided.Preamble)) omitted++;
                unreadable |= !CharsetCheck.Fits(undivided);
                continue;
            }
            string? name = NameOf(leaf);
            bool shared = false;
            bool attached = leaf.ContentDisposition?.Disposition.Equals(ContentDisposition.Attachment, StringComparison.OrdinalIgnoreCase) == true;
            bool file = leaf is MessagePart || name is not null || attached;
            // A named text can be the body. Then the note about the arrangement has its name.
            if (!attached && name is not null && leaf is TextPart && bodies[name] > 0 &&
                mapped.Layout?.Contains(name, StringComparison.Ordinal) == true) (file, shared) = (false, true);
            if (name is not null && leaf.Headers.Any(h => h.Id is HeaderId.ContentType or HeaderId.ContentDisposition && !CharsetCheck.HeaderFits(h.RawValue, name))) unreadable = true;
            if (!file && leaf is TextPart { IsHtml: true } rich && html.Take(TextOf(rich)))
            {
                unreadable |= !CharsetCheck.Fits(rich, rich.Text);
                if (shared) bodies[name!]--;
                continue;
            }
            if (!file && leaf is TextPart { IsPlain: true } plain && text.Take(TextOf(plain)))
            {
                unreadable |= !CharsetCheck.Fits(plain, plain.Text);
                if (shared) bodies[name!]--;
                // Outlook shows only the HTML, so other text of the mail must be in it too.
                if (!version && !string.IsNullOrWhiteSpace(mapped.HtmlBody) &&
                    !(shown ??= NoSpace(Writing.PstWriter.HtmlToPlainText(mapped.HtmlBody))).Contains(NoSpace(TextOf(plain)), StringComparison.Ordinal)) omitted++;
                continue;
            }
            // One of several versions need not be shown, as long as another one is.
            if (!file && leaf is TextPart other && (!(other.IsPlain || other.IsHtml) || (version && !(string.IsNullOrEmpty(mapped.TextBody) && string.IsNullOrEmpty(mapped.HtmlBody)))) &&
                mapped.Layout is { } layout && layout.Contains(Raw(leaf), StringComparison.Ordinal)) continue;
            byte[]? hash;
            long length;
            try { (hash, length) = Fingerprint(leaf, contents); }
            catch (Exception ex) when (ex is not (OutOfMemoryException or AttachmentSpillException)) { unmatched.Add(leaf); continue; }
            int at = next;
            while (at < files.Count && !Same(files[at], hash, length)) at++;
            if (at == files.Count) { unmatched.Add(leaf); continue; }
            used[at] = true;
            files[at].Sha256 = hash;
            if (name is not null && files[at].FileName != name) changed++;
            next = at + 1;
        }

        foreach (MimeEntity leaf in unmatched)
        {
            // The same name or kind is still there, so the part was altered rather than left out.
            string? name = NameOf(leaf);
            int at = 0;
            while (at < files.Count && (used[at] || files[at].MimeType != leaf.ContentType.MimeType || (name is not null && files[at].FileName != name))) at++;
            if (at < files.Count) { used[at] = true; changed++; }
            else if (leaf is TextPart { IsPlain: true } && text.HasRest) { text.Clear(); changed++; }
            else if (leaf is TextPart { IsHtml: true } && html.HasRest) { html.Clear(); changed++; }
            else if (known > 0) known--;
            else omitted++;
        }
        added += used.Count(u => !u);
        // Text made from HTML has no counterpart in the original.
        if (string.IsNullOrEmpty(mapped.HtmlBody) && text.HasRest) added++;

        if (Collapse(original.Subject) != Collapse(mapped.Subject)) changed++;
        if (omitted > 0) warnings.Warn("part-omitted", $"{omitted} part(s) of this message were not converted.");
        if (changed > 0) warnings.Warn("content-changed", $"{changed} part(s) of this message differ from the original.");
        if (added > 0) warnings.Warn("part-added", $"{added} part(s) of the converted message are not in the original.");

        if (unreadable) warnings.Warn("charset-unsupported", "Some text of this message does not fit the character set that the message names, or names none that is known. It may be wrong.");
        if (mapped.Date is null && !string.IsNullOrWhiteSpace(original.Headers[HeaderId.Date]))
            warnings.Warn("date-unreadable", "The date of this message could not be read.", Reporting.IssueOrigin.Source);

        if (MimeMessageMapper.ParseLastHop(original) is { } hop && MimeMessageMapper.ParseHeaderDate(original, "Delivery-Date") is { } delivery &&
            !MimeMessageMapper.IsSameDelivery(hop, delivery))
            warnings.Warn("delivery-date-differs", "A PST shows one time of delivery. The other one is only in the stored internet headers.", Reporting.IssueOrigin.Destination);

        var from = mapped.From is null ? mapped.AdditionalFrom : mapped.AdditionalFrom.Prepend(mapped.From);
        if (!(Agrees(original, HeaderId.From, original.From, from) && Agrees(original, HeaderId.To, original.To, mapped.To) &&
              Agrees(original, HeaderId.Cc, original.Cc, mapped.Cc) && Agrees(original, HeaderId.Bcc, original.Bcc, mapped.Bcc) &&
              Agrees(original, HeaderId.ReplyTo, original.ReplyTo, mapped.ReplyTo) &&
              Agrees(original, HeaderId.Sender, original.Sender is null ? [] : [original.Sender], mapped.Sender is null ? [] : [mapped.Sender]) &&
              (original.Sender is not null || original.Headers[HeaderId.Sender]?.Trim() is null or "" or "<>")))
            warnings.Warn("address-changed", "A sender or recipient of this message differs from the original.");
    }

    private static readonly HeaderId[] People = [HeaderId.From, HeaderId.Sender, HeaderId.ReplyTo, HeaderId.To, HeaderId.Cc, HeaderId.Bcc];

    private static string? NameOf(MimeEntity part) =>
        (part.ContentDisposition?.FileName is { Length: > 0 } name ? name : part.ContentType.Name) is { Length: > 0 } found ? found : null;

    private static string NoSpace(string text) => Regex.Replace(text, @"\s+", "");

    private static bool Agrees(MimeMessage original, HeaderId field, InternetAddressList parsed, IEnumerable<MailAddress> mapped) =>
        parsed.Mailboxes.Select(a => (a.Address, a.Name ?? "")).SequenceEqual(mapped.Select(a => (a.Email, a.Name ?? "")), AddressComparer.Instance) &&
        original.Headers.Where(h => h.Id == field).All(h => HoldsEverything(Encoding.Latin1.GetString(h.RawValue), parsed));

    // A blank name counts as none.
    private sealed class AddressComparer : IEqualityComparer<(string, string)>
    {
        internal static readonly AddressComparer Instance = new();
        public bool Equals((string, string) x, (string, string) y) => x.Item1 == y.Item1 && x.Item2.Trim() == y.Item2.Trim();
        public int GetHashCode((string, string) value) => value.Item1.GetHashCode();
    }

    /// <summary>Whether every person in the field is in the parsed list. A parser may leave out what it does not
    /// understand without saying so, and then the mapper has no chance to notice.</summary>
    internal static bool HoldsEverything(string field, InternetAddressList parsed)
    {
        string all = Letters(string.Concat(parsed.Select(Everything)));
        // Quoted names, comments and encoded words can hold any character and are not addresses.
        string bare = Regex.Replace(field, @"""(?:\\.|[^""\\])*""|\((?:\\.|[^()\\])*\)|=\?[^?\s]*\?[bqBQ]\?[^?\s]*\?=", " ");
        return bare.Split(',', ';').All(piece =>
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
    private static IEnumerable<(MimeEntity Part, bool Version)> Leaves(MimeEntity? entity, bool version = false) => entity switch
    {
        null => [],
        Multipart { Count: 0 } empty => string.IsNullOrWhiteSpace(empty.Preamble) ? [] : [(empty, version)],
        Multipart group => group.SelectMany(part => Leaves(part, version || group is MultipartAlternative)),
        _ => [(entity, version)],
    };

    private static string TextOf(TextPart part)
    {
        string text = part.Text ?? "";
        return part.IsFlowed && part.ContentType.Parameters["delsp"]?.Equals("yes", StringComparison.OrdinalIgnoreCase) == true
            ? new MimeKit.Text.FlowedToText { DeleteSpace = true }.Convert(text) : text;   // RFC 3676 4.1
    }

    private static string Raw(MimeEntity part)
    {
        using var stream = new MemoryStream();
        part.WriteTo(stream);
        return Encoding.Latin1.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    private static (byte[]? Hash, long Length) Fingerprint(MimeEntity leaf, bool contents)
    {
        using var hash = contents ? SHA256.Create() : null;
        var counter = new CountingStream();
        using (var stream = hash is null ? (Stream)counter : new CryptoStream(counter, hash, CryptoStreamMode.Write, leaveOpen: true))
        {
            if (leaf is MessagePart { Message: { } message }) message.WriteTo(stream);
            else if (leaf is MimePart { Content: { } content }) content.DecodeTo(stream);
        }
        return (hash?.Hash, counter.BytesWritten);
    }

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
