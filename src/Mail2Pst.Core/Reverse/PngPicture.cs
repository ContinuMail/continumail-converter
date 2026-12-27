// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;

namespace Mail2Pst.Core.Reverse;

internal static class PngPicture
{
    /// <summary>Not compressed, so that the same picture is always the same text.</summary>
    /// <param name="rows">From the top: a zero, then red, green, blue and alpha of every point.</param>
    internal static byte[] Write(int width, int height, byte[] rows)
    {
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 13, 10, 26, 10]);
        byte[] size = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(size, width);
        BinaryPrimitives.WriteInt32BigEndian(size.AsSpan(4), height);
        (size[8], size[9]) = (8, 6);    // eight bits for each of red, green, blue and alpha
        Chunk("IHDR"u8, size);
        using var data = new MemoryStream();
        data.Write([0x78, 0x01]);
        const int most = 0xFFFF;
        for (int at = 0; at < rows.Length; at += most)
        {
            int length = Math.Min(most, rows.Length - at);
            data.Write([(byte)(at + length == rows.Length ? 1 : 0), (byte)length, (byte)(length >> 8), (byte)~length, (byte)(~length >> 8)]);
            data.Write(rows, at, length);
        }
        (uint a, uint b) = (1, 0);
        foreach (byte value in rows) { a = (a + value) % 65521; b = (b + a) % 65521; }
        byte[] check = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(check, b << 16 | a);
        data.Write(check);
        Chunk("IDAT"u8, data.ToArray());
        Chunk("IEND"u8, []);
        return png.ToArray();

        void Chunk(ReadOnlySpan<byte> kind, byte[] content)
        {
            byte[] number = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(number, content.Length);
            png.Write(number);
            byte[] all = [.. kind, .. content];
            png.Write(all);
            uint crc = uint.MaxValue;
            foreach (byte value in all)
            {
                crc ^= value;
                for (int i = 0; i < 8; i++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320 : crc >> 1;
            }
            BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
            png.Write(number);
        }
    }
}
