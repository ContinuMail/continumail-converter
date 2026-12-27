// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mail2Pst.Core.Models;
using MimeKit;

namespace Mail2Pst.Core.Reverse;

/// <summary>What Outlook keeps of one file beside its content.</summary>
/// <param name="Kind">One of the constants below.</param>
/// <param name="Index">Its place among the files of the mail in Outlook.</param>
/// <param name="Shown">What Outlook calls it.</param>
/// <param name="Position">Its place in the text; -1 for none.</param>
/// <param name="Icon">PidTagAttachRendering.</param>
/// <param name="Object">The object that the file was taken from.</param>
internal sealed record OriginalFile(string Kind, int Index, string? Shown = null, int Position = -1, bool Hidden = false, byte[]? Icon = null,
    string? ContentId = null, byte[]? Object = null)
{
    internal const string File = "file", Mail = "mail", Embedded = "object", Picture = "picture";
}

/// <summary>The texts of a mail beside its RTF, as the PST has them.</summary>
/// <param name="Html">PidTagHtml.</param>
/// <param name="Plain">PidTagBody in UTF-16, because a text can hold signs that no other form can.</param>
/// <param name="Page">PidTagInternetCodepage, for the HTML.</param>
internal sealed record StoredBodies(byte[]? Html, byte[]? Plain, int? Page)
{
    internal string? Text => Plain is null ? null : new string(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, char>(Plain));
    internal bool Same(StoredBodies? other) => other is not null && Page == other.Page && Equal(Html, other.Html) && Equal(Plain, other.Plain);
    private static bool Equal(byte[]? a, byte[]? b) => (a is null) == (b is null) && a.AsSpan().SequenceEqual(b);
}

/// <summary>
/// A mail in Outlook's own format (RTF), and the objects in it, as they were before the export. HTML and files cannot hold
/// all of that. It stands after the last part of the exported mail (RFC 2046, "epilogue"), which mail programs do not
/// show. Thunderbird leaves it out when it deletes a file, so nothing deleted stays in it.
/// </summary>
/// <param name="Native">PidTagNativeBody.</param>
/// <param name="Files">One for every file of the exported mail, in its order.</param>
/// <param name="Bodies">Only when the texts of the mail differ, because Outlook shows one of them and keeps all.</param>
internal sealed record OriginalFormat(byte[]? Rtf, int? Native, IReadOnlyList<OriginalFile> Files, StoredBodies? Bodies = null)
{
    internal const long Most = 64L << 20;
    internal const string Mark = "ContinuMail-Original: ", Version = "1";

    /// <summary>The key that fits. It does not go into the mail.</summary>
    internal byte[]? SealedWith { get; init; }

    /// <summary>What it adds to a PST.</summary>
    internal long Size => (Rtf?.Length ?? 0) + (Bodies?.Html?.Length ?? 0) + (Bodies?.Plain?.Length ?? 0) + Files.Sum(f => (long)(f.Icon?.Length ?? 0) + (f.Object?.Length ?? 0));

    /// <summary>Puts it after the last part. The mail has to be finished, because the seal is for all of it.</summary>
    /// <returns>False when it is too large.</returns>
    internal bool AddTo(Multipart mail, byte[] key, long most)
    {
        if (Size > most) return false;
        var packed = new MemoryStream();
        using (var deflate = new DeflateStream(packed, CompressionLevel.Optimal, leaveOpen: true)) JsonSerializer.Serialize(deflate, this);
        byte[] data = packed.ToArray();
        mail.Epilogue = $"{Mark}{Version}\n{Convert.ToHexString(Seal(key, data, Digest(mail)))}\n{Convert.ToBase64String(data, Base64FormattingOptions.InsertLineBreaks).Replace("\r\n", "\n")}\n";
        return true;
    }

    internal static bool IsIn(MimeEntity? body, out string text)
    {
        text = (body as Multipart)?.Epilogue?.TrimStart() ?? "";
        return text.StartsWith(Mark, StringComparison.Ordinal);
    }

    /// <summary>
    /// Null unless one of the keys shows that this export wrote both the original and the mail around it. Anybody can send
    /// a mail that looks like one of ours, so nothing is unpacked before that.
    /// </summary>
    internal static OriginalFormat? Read(MimeEntity? body, IReadOnlyList<byte[]> keys)
    {
        if (keys.Count == 0 || !IsIn(body, out string text)) return null;
        // MimeKit breaks a line of more than 78 letters, so the seal has its own.
        if (text[Mark.Length..].Split('\n', 3, StringSplitOptions.TrimEntries) is not [Version, var seal, var packed]) return null;
        try
        {
            byte[] data = Convert.FromBase64String(packed), stated = Convert.FromHexString(seal), digest = Digest(body!);
            if (keys.FirstOrDefault(k => CryptographicOperations.FixedTimeEquals(stated, Seal(k, data, digest))) is not { } own) return null;
            using var inflate = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress);
            using var all = new MemoryStream();
            inflate.CopyTo(all);
            return JsonSerializer.Deserialize<OriginalFormat>(all.GetBuffer().AsSpan(0, (int)all.Length)) is { Files: not null } found && found.Files.All(f => f is not null) ? found with { SealedWith = own } : null;
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or JsonException or NotSupportedException) { return null; }
    }

    private static byte[] Seal(byte[] key, byte[] data, byte[] digest) => HMACSHA256.HashData(key, (byte[])[.. SHA256.HashData(data), .. digest]);

    // Everything that the mail says besides its own fields: the fields of every part and what is in it.
    private static byte[] Digest(MimeEntity body) => Digest(null, null, body);
    /// <summary>The same with the fields of the mail itself.</summary>
    /// <param name="counts">Whether a field of the mail is part of it.</param>
    internal static byte[] Digest(MimeMessage mail, Func<string, bool> counts) => Digest(mail.Headers, counts, mail.Body);

    private static byte[] Digest(HeaderList? own, Func<string, bool>? counts, MimeEntity? body)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (own is not null) Fields(own.Where(h => counts!(h.Field)).ToList());
        if (body is not null) Entity(body);
        else hash.AppendData([0, 0, 0, 0, 3, .. Lines(Stream.Null)]);     // as an empty text
        return hash.GetHashAndReset();

        void Entity(MimeEntity part)
        {
            Fields(part.Headers);
            switch (part)
            {
                case Multipart group:
                    hash.AppendData([1, .. BitConverter.GetBytes(group.Count)]);
                    foreach (MimeEntity inside in group) Entity(inside);
                    break;
                case MessagePart { Message: { } mail }:
                    hash.AppendData([2]);
                    Fields(mail.Headers);
                    if (mail.Body is { } text) Entity(text);
                    break;
                case MimePart { Content: { } content } file:
                    using (Stream data = content.Open())
                        hash.AppendData([3, .. file.ContentTransferEncoding == ContentEncoding.Base64 ? SHA256.HashData(data) : Lines(data)]);
                    break;
                // Whether a mail without text has an empty one depends on the empty lines behind it, and these belong to the mail file.
                case MimePart: hash.AppendData([3, .. Lines(Stream.Null)]); break;
                default: hash.AppendData([4]); break;
            }
        }

        void Fields(IList<Header> fields)
        {
            hash.AppendData(BitConverter.GetBytes(fields.Count));
            foreach (Header field in fields)
            {
                // Where a long field is broken is up to the program that writes it.
                byte[] value = [.. field.RawValue.Where(b => b is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))];
                hash.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(field.Field.ToLowerInvariant())));
                hash.AppendData(SHA256.HashData(value));
            }
        }

        // The end of a line, and one after the last, belong to the mail file.
        static byte[] Lines(Stream data)
        {
            using var lines = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[1 << 16], kept = new byte[1 << 16];
            long ends = 0;
            for (int read; (read = data.Read(buffer)) > 0;)
            {
                int count = 0;
                foreach (byte b in buffer.AsSpan(0, read))
                    if (b == '\n') ends++;
                    else if (b != '\r')
                    {
                        if (ends > 0)
                        {
                            lines.AppendData(kept, 0, count);
                            count = 0;
                            lines.AppendData([(byte)'\n', .. BitConverter.GetBytes(ends)]);
                            ends = 0;
                        }
                        kept[count++] = b;
                    }
                lines.AppendData(kept, 0, count);
            }
            return lines.GetHashAndReset();
        }
    }

    /// <summary>The mail as it was in Outlook. Null when its files are not those that the export wrote.</summary>
    /// <param name="contents">False when the mail is only measured.</param>
    internal StoredFormat? For(MailMessage mail, bool contents)
    {
        const int plainText = 1;
        if (Files.Count != mail.Attachments.Count || Native == plainText && Rtf is not null && Bodies is null) return null;
        var stored = new List<(MailAttachment File, OriginalFile Original)>();
        foreach (var (file, now) in Files.Zip(mail.Attachments))
        {
            switch (file.Kind)
            {
                case OriginalFile.Picture when Rtf is not null: continue;      // it is in the text
                case OriginalFile.File:
                case OriginalFile.Mail when now.MimeType.Equals("message/rfc822", StringComparison.OrdinalIgnoreCase):
                case OriginalFile.Embedded when file.Object is { } data && (!contents || Holds(data, now)): break;
                default: return null;
            }
            stored.Add((now, file));
        }
        return new(Rtf, Native, stored.OrderBy(f => f.Original.Index).ToList(), Bodies);

        static bool Holds(byte[] data, MailAttachment file)
        {
            if (OleObject.Read(() => new MemoryStream(data, false), null) is not { } held) return false;
            if (file.Sha256 is null) { using Stream content = file.Content.OpenRead(); file.Sha256 = SHA256.HashData(content); }
            using Stream inside = held.Open();
            return file.Sha256.AsSpan().SequenceEqual(SHA256.HashData(inside));
        }
    }
}

/// <summary>How a mail goes into the PST when its original is still valid.</summary>
/// <param name="Rtf">Takes the place of the HTML. Null when the mail was no RTF and only its objects come back.</param>
/// <param name="Files">Those that Outlook had. The pictures in an RTF are in its text.</param>
/// <param name="Bodies">Take the place of all texts of the mail.</param>
internal sealed record StoredFormat(byte[]? Rtf, int? Native, IReadOnlyList<(MailAttachment File, OriginalFile Original)> Files, StoredBodies? Bodies = null);
