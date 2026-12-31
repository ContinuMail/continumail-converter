// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mail2Pst.Core.Parsing.Mime;
using MimeKit;
using Org.BouncyCastle.Cms;
using Org.BouncyCastle.X509;

namespace Mail2Pst.Core.Reverse;

/// <summary>What the bytes of a mail say about its signatures. Nothing is fetched, and nobody's identity is checked.</summary>
internal static class SignatureCheck
{
    internal const string Smime = "smime", Pgp = "pgp", Dkim = "dkim";

    /// <summary>The worst one counts for a mail with several.</summary>
    internal enum State
    {
        /// <summary>The content is the one that was signed with the certificate in the mail.</summary>
        Verified,
        /// <summary>There is no key, or the signature cannot be read. For DKIM the content fits.</summary>
        Unavailable,
        /// <summary>The content is not the one that was signed.</summary>
        Invalid,
    }

    /// <param name="mail">The bytes that <paramref name="mime"/> was read from.</param>
    internal static Dictionary<string, State> Of(Stream mail, MimeMessage mime)
    {
        var found = new Dictionary<string, State>();
        void Add(string kind, State state) => found[kind] = found.TryGetValue(kind, out State before) && before > state ? before : state;

        Within(mail, mime.Body, 0, Add);
        if (mime.Headers.Contains(HeaderId.DkimSignature)) Add(Dkim, CheckDkim(mail, mime.Headers));
        return found;
    }

    private const int MostLevels = 20;

    // Also what is signed can hold a signature, and that one counts too.
    private static void Within(Stream mail, MimeEntity? entity, int level, Action<string, State> add)
    {
        if (entity is Multipart group)
        {
            if (group.ContentType.IsMimeType("multipart", "signed"))
            {
                // Without a name in the group the second part says what it is.
                string? protocol = group.ContentType.Parameters["protocol"]?.Trim().ToLowerInvariant() ?? (group.Count > 1 ? group[1].ContentType.MimeType.ToLowerInvariant() : null);
                if (protocol == "application/pgp-signature") add(Pgp, State.Unavailable);
                else if (protocol is "application/pkcs7-signature" or "application/x-pkcs7-signature")
                    add(Smime, SignedPart(mail, group) is { } signed && group.Count == 2 && group[1] is MimePart { Content: { } signature }
                        ? CheckCms(signature, new Part(mail, signed.Start, signed.End)) : State.Unavailable);
            }
            foreach (MimeEntity part in group) Within(mail, part, level, add);
        }
        else if (entity is MimePart { Content: { } content } part && ProtectedMail.IsCms(part) && Cms(content) is { } cms && cms.GetSignerInfos().Count > 0)
        {
            add(Smime, cms.SignedContent is null ? State.Unavailable : CheckCms(cms));
            if (cms.SignedContent is null) return;
            if (level == MostLevels) { add(Smime, State.Unavailable); return; }
            using var inner = new MemoryStream();
            try
            {
                cms.SignedContent.Write(inner);
                inner.Position = 0;
                using MimeMessage inside = new SourceParser(ParserOptions.Default, inner).Read();
                Within(inner, inside.Body, level + 1, add);
            }
            catch (Exception ex) when (ex is FormatException or IOException or CmsException) { }     // what was signed is no mail
        }
    }

    // ---- S/MIME ----------------------------------------------------------------------------------------

    private static CmsSignedData? Cms(IMimeContent content, CmsTypedData? signed = null)
    {
        using var bytes = new MemoryStream();
        content.DecodeTo(bytes);
        try { return signed is null ? new CmsSignedData(bytes.ToArray()) : new CmsSignedData(signed, bytes.ToArray()); }
        catch (Exception ex) when (ex is CmsException or IOException or ArgumentException or InvalidCastException or InvalidOperationException) { return null; }
    }

    private static State CheckCms(IMimeContent signature, CmsTypedData signed) => Cms(signature, signed) is { } cms ? CheckCms(cms) : State.Unavailable;

    private static State CheckCms(CmsSignedData cms)
    {
        var worst = State.Verified;
        try
        {
            ICollection<SignerInformation> signers = cms.GetSignerInfos().GetSigners();
            if (signers.Count == 0) return State.Unavailable;
            var certificates = cms.GetCertificates();
            foreach (SignerInformation signer in signers)
            {
                X509Certificate? certificate = certificates.EnumerateMatches(signer.SignerID).FirstOrDefault();
                // The key alone: when the certificate ended does not matter for the content.
                State state = certificate is null ? State.Unavailable : signer.Verify(certificate.GetPublicKey()) ? State.Verified : State.Invalid;
                if (state > worst) worst = state;
            }
            return worst;
        }
        catch (CmsException ex) when (ex.InnerException is null) { return State.Invalid; }      // the content has another digest
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException)) { return State.Unavailable; }     // an unknown method
    }

    // The first part between its boundary lines, as it is in the file. The library could write it differently.
    private static (long Start, long End)? SignedPart(Stream mail, Multipart group)
    {
        if (string.IsNullOrEmpty(group.Boundary) || SourceParser.PlaceOf(group) is not { } place) return null;
        byte[] mark = Encoding.UTF8.GetBytes("--" + group.Boundary);
        long start = -1;
        foreach (var (at, line, next, crlf) in Lines(mail, place.Start, mark.Length + 256))
        {
            if (at >= place.End) return null;
            if (!line.Span.StartsWith(mark) || line.Span[mark.Length..].IndexOfAnyExcept((byte)' ', (byte)'\t') >= 0) continue;
            if (start >= 0) return (start, Math.Max(start, at - crlf));
            start = next;
        }
        return null;
    }

    /// <param name="keep">Longer lines are cut to this.</param>
    /// <returns>Each line without its end, where the next one starts, and how long the end of the line before it is.</returns>
    private static IEnumerable<(long At, ReadOnlyMemory<byte> Line, long Next, int EndBefore)> Lines(Stream mail, long from, int keep)
    {
        var buffer = new byte[81920];
        var line = new byte[keep];
        int kept = 0, endBefore = 0;
        long at = from, position = from;
        byte last = 0;
        mail.Position = from;
        for (int read; (read = mail.Read(buffer, 0, buffer.Length)) > 0;)
            for (int i = 0; i < read;)
            {
                int end = buffer.AsSpan(i, read - i).IndexOf((byte)'\n');
                int length = end < 0 ? read - i : end;
                int take = Math.Min(length, keep - kept);
                buffer.AsSpan(i, take).CopyTo(line.AsSpan(kept));
                kept += take;
                if (length > 0) last = buffer[i + length - 1];
                position += length;
                i += length;
                if (end < 0) continue;
                (i, position) = (i + 1, position + 1);
                bool cr = last == '\r' && position - 1 > at;
                yield return (at, line.AsMemory(0, cr && kept == position - 1 - at ? kept - 1 : kept), position, endBefore);
                (at, kept, endBefore, last) = (position, 0, cr ? 2 : 1, 0);
            }
        if (position > at) yield return (at, line.AsMemory(0, kept), position, endBefore);
    }

    // A signature is over lines that end in CRLF.
    private sealed class Part(Stream mail, long start, long end) : CmsTypedData
    {
        public Org.BouncyCastle.Asn1.DerObjectIdentifier ContentType => Org.BouncyCastle.Asn1.Cms.CmsObjectIdentifiers.Data;     // RFC 8551 2.4.1
        public void Write(Stream target)
        {
            using var lines = new ProtectedMail.CrLfStream(target);
            var buffer = new byte[81920];
            mail.Position = start;
            for (long left = end - start; left > 0;)
            {
                int read = mail.Read(buffer, 0, (int)Math.Min(left, buffer.Length));
                if (read <= 0) throw new EndOfStreamException();
                lines.Write(buffer.AsSpan(0, read));
                left -= read;
            }
        }
        public object GetContent() => this;
    }

    // ---- DKIM (RFC 6376) -------------------------------------------------------------------------------

    private static State CheckDkim(Stream mail, HeaderList headers)
    {
        var worst = State.Invalid;
        var made = new Dictionary<(bool, HashAlgorithmName, long), byte[]>();
        foreach (Header header in headers.Where(h => h.Id == HeaderId.DkimSignature))
        {
            var tags = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string tag in header.Value.Split(';'))
                if (tag.IndexOf('=') is > 0 and var at) tags[tag[..at].Trim()] = string.Concat(tag[(at + 1)..].Where(c => !char.IsWhiteSpace(c)));
            string method = tags.GetValueOrDefault("a", "").ToLowerInvariant();
            HashAlgorithmName? hash = method.EndsWith("-sha256", StringComparison.Ordinal) ? HashAlgorithmName.SHA256 : method.EndsWith("-sha1", StringComparison.Ordinal) ? HashAlgorithmName.SHA1 : null;
            string way = tags.GetValueOrDefault("c", "simple/simple").ToLowerInvariant();
            way = way.IndexOf('/') is >= 0 and var slash ? way[(slash + 1)..] : "simple";
            long most = long.MaxValue;
            var stated = new byte[64];
            if (hash is not { } algorithm || way is not ("simple" or "relaxed") || !tags.TryGetValue("bh", out string? value) ||
                !Convert.TryFromBase64String(value, stated, out int size) || tags.TryGetValue("l", out string? length) && !long.TryParse(length, out most))
            {
                worst = State.Unavailable;
                continue;
            }
            var key = (way == "relaxed", algorithm, most);
            if (!made.TryGetValue(key, out byte[]? body)) made[key] = body = HashBody(mail, way == "relaxed", algorithm, most);
            if (body.AsSpan().SequenceEqual(stated.AsSpan(0, size))) return State.Unavailable;
        }
        return worst;
    }

    private static byte[] HashBody(Stream mail, bool relaxed, HashAlgorithmName algorithm, long most)
    {
        using var hash = IncrementalHash.CreateHash(algorithm);
        long done = 0;
        void Add(ReadOnlySpan<byte> bytes)
        {
            if (most - done < bytes.Length) bytes = bytes[..(int)Math.Max(0, most - done)];
            hash.AppendData(bytes);
            done += bytes.Length;
        }

        var buffer = new byte[81920];
        var output = new byte[2 * buffer.Length + 8];
        int breaks = 0;                     // line ends that count only when something follows
        bool space = false, any = false, ret = false, inBody = false, empty = true;
        mail.Position = 0;
        for (int read; (read = mail.Read(buffer, 0, buffer.Length)) > 0;)
        {
            int used = 0;
            ReadOnlySpan<byte> data = buffer.AsSpan(0, read);
            while (data.Length > 0)
            {
                if (!inBody)
                {
                    // The header ends at the first empty line.
                    byte b = data[0];
                    data = data[1..];
                    if (b == '\n') { if (empty) inBody = true; empty = true; }
                    else if (b != '\r') { empty = false; data = data.IndexOf((byte)'\n') is >= 0 and var skip ? data[skip..] : []; }
                    continue;
                }
                int stop = relaxed ? data.IndexOfAny("\n\r \t"u8) : data.IndexOfAny((byte)'\n', (byte)'\r');
                if (stop < 0) stop = data.Length;
                if (stop > 0)
                {
                    Before();
                    // Room for what stands before the next piece.
                    data[..stop].CopyTo(output.AsSpan(used));
                    used += stop;
                    data = data[stop..];
                    if (used > buffer.Length) { Add(output.AsSpan(0, used)); used = 0; }
                    continue;
                }
                byte c = data[0];
                data = data[1..];
                if (c == '\n') { breaks++; space = ret = false; }
                else if (c == '\r') { if (ret) Before(); ret = true; }
                else { if (ret) Before(); space = true; }
            }
            Add(output.AsSpan(0, used));

            void Before()
            {
                if (breaks > 0)
                {
                    Add(output.AsSpan(0, used));
                    used = 0;
                    for (; breaks > 0; breaks--) Add("\r\n"u8);
                }
                if (space) { output[used++] = (byte)' '; space = false; }
                if (ret) { output[used++] = (byte)'\r'; ret = false; }     // not the end of a line
                any = true;
            }
        }
        if (any || !relaxed) Add("\r\n"u8);
        return hash.GetHashAndReset();
    }
}

/// <summary>What became of a signature on its way through the PST.</summary>
internal static class SignatureResult
{
    /// <summary>The names in the report. Exact bytes alone are never called verified.</summary>
    internal const string Verified = "verified", CannotBeChecked = "cannotBeChecked", InvalidBefore = "invalidBefore",
        ChangedInOutlook = "changedInOutlook", BrokenByConversion = "brokenByConversion";
    internal static readonly string[] All = [Verified, CannotBeChecked, InvalidBefore, ChangedInOutlook, BrokenByConversion];

    /// <param name="found">What the finished file has.</param>
    internal static IReadOnlyDictionary<string, string> Of(WrittenMail mail, Dictionary<string, SignatureCheck.State> found)
    {
        var results = new Dictionary<string, string>();
        string lost = mail.Changed ? ChangedInOutlook : BrokenByConversion;
        foreach (var (kind, state) in found)
            // An S/MIME or PGP part is only written with the bytes that the PST has. DKIM covers the mail around it as well.
            results[kind] = kind == SignatureCheck.Dkim && mail.Changed ? ChangedInOutlook : state switch
            {
                SignatureCheck.State.Verified => Verified,
                SignatureCheck.State.Unavailable => CannotBeChecked,
                _ => kind != SignatureCheck.Dkim || mail.Original is not null ? InvalidBefore : lost,
            };
        foreach (string kind in mail.Signed) results.TryAdd(kind, lost);
        return results;
    }

    /// <summary>The kinds of signature that the stored header fields name.</summary>
    internal static IReadOnlyCollection<string> Named(PstMailMessage mail)
    {
        // A list puts its own text around a signed mail. Then only the file with the signature says that there is one.
        var kinds = new HashSet<string>();
        foreach (PstAttachment file in mail.Attachments)
            if (file.ContentType?.ToLowerInvariant() is { } type)
                if (type is "application/pkcs7-signature" or "application/x-pkcs7-signature") kinds.Add(SignatureCheck.Smime);
                else if (type == "application/pgp-signature") kinds.Add(SignatureCheck.Pgp);
        string headers = mail.TransportHeaders ?? "";
        bool Has(string text) => headers.Contains(text, StringComparison.OrdinalIgnoreCase);
        if (Has("multipart/signed") && Has("pgp-signature")) kinds.Add(SignatureCheck.Pgp);
        else if (Has("multipart/signed") && Has("pkcs7-signature") || Has("pkcs7-mime") && Has("signed-data")) kinds.Add(SignatureCheck.Smime);
        if (headers.StartsWith("DKIM-Signature:", StringComparison.OrdinalIgnoreCase) || Has("\nDKIM-Signature:")) kinds.Add(SignatureCheck.Dkim);
        return kinds;
    }
}
