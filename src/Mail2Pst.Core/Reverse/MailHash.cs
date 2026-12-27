// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Security.Cryptography;

namespace Mail2Pst.Core.Reverse;

/// <summary>
/// SHA-256 of one mail in an mbox file, without the line that begins it, the X-Mozilla lines and the empty lines at the
/// end. Reading, marking, moving and compacting change only those.
/// </summary>
internal static class MailHash
{
    /// <param name="buffer">For a caller that reads many.</param>
    /// <param name="quoted">Lines of text that begin with "From " are marked, as in an mbox file. The hash is always that of the marked text.</param>
    internal static string Of(Stream file, long length, byte[]? buffer = null, bool quoted = true)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var line = new MemoryStream();
        bool first = true, header = true;
        int empty = 0;
        buffer ??= new byte[1 << 16];
        while (length > 0)
        {
            int read = file.Read(buffer, 0, (int)Math.Min(buffer.Length, length));
            if (read == 0) break;
            length -= read;
            ReadOnlySpan<byte> rest = buffer.AsSpan(0, read);
            while (!rest.IsEmpty)
            {
                int newline = rest.IndexOf((byte)'\n');
                line.Write(newline < 0 ? rest : rest[..newline]);
                rest = newline < 0 ? default : rest[(newline + 1)..];
                if (newline >= 0) Line();
            }
        }
        if (line.Length > 0) Line();
        return Convert.ToHexStringLower(hash.GetHashAndReset());

        void Line()
        {
            ReadOnlySpan<byte> text = line.GetBuffer().AsSpan(0, (int)line.Length);
            if (text is [.. var before, (byte)'\r']) text = before;
            bool skip = quoted && first && text.StartsWith("From "u8) || header && text.StartsWith("X-Mozilla-"u8);
            first = false;
            if (text.IsEmpty) { header = false; empty++; }
            else if (!skip)
            {
                for (; empty > 0; empty--) hash.AppendData("\n"u8);
                if (!quoted && text.TrimStart((byte)'>').StartsWith("From "u8)) hash.AppendData(">"u8);
                hash.AppendData(text);
                hash.AppendData("\n"u8);
            }
            line.SetLength(0);
        }
    }
}
