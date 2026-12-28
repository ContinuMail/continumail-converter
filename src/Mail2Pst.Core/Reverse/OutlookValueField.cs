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
using Mail2Pst.Core.Writing;
using MimeKit;

namespace Mail2Pst.Core.Reverse;

/// <summary>
/// The field of an exported mail that holds <see cref="OutlookOnlyValues"/>. It stands among the lines in which the mailbox
/// keeps its own state, so the mail itself stays as it is. Its seal is over the values and the whole mail, with the key
/// that lies beside the mailboxes (<see cref="OriginalKey"/>). So the values count only for the very mail that they were
/// written for, and nobody can send some.
/// </summary>
internal static class OutlookValueField
{
    internal const string Field = "X-ContinuMail-Outlook-Values";
    private const string Version = "1";
    private const int LineLength = 76;
    /// <summary>Of the values as text. A field far larger than any other could stop a mail program.</summary>
    internal const int Most = 256 << 10;

    internal static bool Is(string field) => field.Equals(Field, StringComparison.OrdinalIgnoreCase);

    /// <summary>What stands behind the colon, with an end of line. Null when it is too large.</summary>
    /// <param name="mail">The finished mail, as a program reads it from the file.</param>
    internal static string? Of(IEnumerable<MeetingValue> values, byte[] key, MimeMessage mail, string end)
    {
        byte[] data = Encoding.UTF8.GetBytes(string.Join('\n', values.Select(v => v.ToLine())));
        if (data.Length > Most) return null;
        var text = new StringBuilder().Append(' ').Append(Version).Append(' ').Append(Convert.ToHexString(Seal(key, data, Digest(mail)))).Append(end);
        foreach (char[] line in Convert.ToBase64String(data).Chunk(LineLength)) text.Append(' ').Append(line).Append(end);
        return text.ToString();
    }

    /// <summary>
    /// The values that one of the keys proves, and the field that has them. Must come before anything else changes the mail.
    /// </summary>
    internal static (IReadOnlyList<MeetingValue> Values, Header Field, byte[] Key)? Read(MimeMessage mail, Func<IReadOnlyList<byte[]>>? keys)
    {
        byte[]? digest = null;
        IReadOnlyList<byte[]>? known = null;
        foreach (Header field in mail.Headers.Where(h => Is(h.Field)))
        {
            if ((known ??= keys?.Invoke() ?? []).Count == 0) return null;
            if (Encoding.Latin1.GetString(field.RawValue).Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries) is not [Version, var seal, var text]) continue;
            try
            {
                byte[] data = Convert.FromBase64String(text), stated = Convert.FromHexString(seal);
                digest ??= Digest(mail);
                if (known.FirstOrDefault(k => CryptographicOperations.FixedTimeEquals(stated, Seal(k, data, digest))) is not { } key) continue;
                var values = Encoding.UTF8.GetString(data).Split('\n').Select(MeetingValue.Parse).ToList();
                if (values.TrueForAll(v => v is not null && OutlookOnlyValues.IsKnown(v))) return (values!, field, key);
            }
            catch (FormatException) { }
        }
        return null;
    }

    // Another number than that of the other seals with this key.
    private static byte[] Seal(byte[] key, byte[] data, byte[] digest) => HMACSHA256.HashData(key, (byte[])[.. "values"u8, .. SHA256.HashData(data), .. digest]);

    // The read mark, the tags and the like change without a change of the mail.
    private static byte[] Digest(MimeMessage mail) => OriginalFormat.Digest(mail,
        field => !Is(field) && !KeptSource.IsState(field) && !field.StartsWith("X-Mozilla-", StringComparison.OrdinalIgnoreCase));

    /// <summary>The mail as the import will read it.</summary>
    /// <remarks>
    /// In the mailbox it has fields before it. Without one the library does not read a mail whose first line is no field,
    /// or leaves the line out. So it gets one here, too.
    /// </remarks>
    internal static MimeMessage Load(Stream mail)
    {
        if (StartsWithField(mail)) return new SourceParser(PartFields.NoLimit, mail).Read();
        MimeMessage read = new SourceParser(PartFields.NoLimit, new WithField(mail)).Read();
        read.Headers.RemoveAt(0);
        return read;
    }

    /// <summary>The fields alone, with the same care.</summary>
    /// <exception cref="FormatException">There are none.</exception>
    internal static HeaderList Fields(Stream mail, ParserOptions options)
    {
        if (StartsWithField(mail)) return HeaderList.Load(options, mail);
        HeaderList read = HeaderList.Load(options, new WithField(mail));
        read.RemoveAt(0);
        return read;
    }

    // An empty mail has nothing that could be left out.
    private static bool StartsWithField(Stream mail)
    {
        long start = mail.Position;
        int length = 0, next;
        while ((next = mail.ReadByte()) is > ' ' and <= '~' and not ':') length++;
        mail.Position = start;
        return length == 0 ? next < 0 : next == ':';
    }

    private sealed class WithField(Stream mail) : MboxReadback.ReadOnlyStream(First.Length + mail.Length - mail.Position)
    {
        private static ReadOnlySpan<byte> First => "X-First: 1\r\n"u8;
        private readonly long _start = mail.Position;

        protected override int ReadAt(long position, Span<byte> buffer)
        {
            if (position < First.Length)
            {
                int length = Math.Min(buffer.Length, First.Length - (int)position);
                First.Slice((int)position, length).CopyTo(buffer);
                return length;
            }
            mail.Position = _start + position - First.Length;
            return mail.Read(buffer);
        }
    }
}
