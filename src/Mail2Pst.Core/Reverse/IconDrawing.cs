// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

namespace Mail2Pst.Core.Reverse;

/// <summary>
/// The icon that Outlook draws for a file inside a formatted mail: a Windows metafile ([MS-WMF]) with two pictures, a
/// mask in black and white and the colours. Only such a drawing is read, because then the picture is the same one.
/// </summary>
internal sealed record IconDrawing(int Width, int Height, byte[] Png)
{
    private const int StretchBlt = 0x0B41;
    private const uint And = 0x008800C6, Invert = 0x00660046;

    // Settings for what is drawn, and notes for programs that make another format of it. They draw nothing.
    private static readonly int[] Settings = [0x0102, 0x0103, 0x0107, 0x0201, 0x0209, 0x020B, 0x020C, 0x0626];
    // A name below the icon: fonts and texts.
    private static readonly int[] Texts = [0x012D, 0x012E, 0x01F0, 0x02FB, 0x0521, 0x0A32];

    /// <param name="named">Whether the drawing can also have the name, which is then not in the picture.</param>
    internal static IconDrawing? Read(byte[]? metafile, bool named)
    {
        if (metafile is null || metafile.Length < 18 || Word(metafile, 0) is not (1 or 2) || Word(metafile, 2) != 9) return null;
        Bitmap? mask = null, colours = null;
        for (int at = 18; ;)
        {
            if (at > metafile.Length - 6) return null;
            long size = 2L * BinaryPrimitives.ReadUInt32LittleEndian(metafile.AsSpan(at));
            int kind = Word(metafile, at + 4);
            if (size < 6 || size > metafile.Length - at) return null;
            ReadOnlySpan<byte> data = metafile.AsSpan(at + 6, (int)size - 6);
            if (kind == 0) break;
            if (kind == StretchBlt)
            {
                if (colours is not null || Bitmap.Read(data, mask is null ? And : Invert, mask is null ? 1 : 24) is not { } picture) return null;
                if (mask is null) mask = picture; else colours = picture;
            }
            else if (!Settings.Contains(kind) && !(named && Texts.Contains(kind))) return null;
            at += (int)size;
        }
        if (mask is null || colours is null || mask.Place != colours.Place) return null;

        int width = mask.Place.Width, height = mask.Place.Height;
        var rows = new byte[height * (1 + 4 * width)];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                ReadOnlySpan<byte> pixel = colours.Row(y).Slice(3 * x, 3);
                Span<byte> to = rows.AsSpan(y * (1 + 4 * width) + 1 + 4 * x, 4);
                if ((mask.Row(y)[x / 8] >> (7 - x % 8) & 1) == 0) (to[0], to[1], to[2], to[3]) = (pixel[2], pixel[1], pixel[0], 255);
                else if (pixel.ContainsAnyExcept((byte)0)) return null;     // mixed with what lies behind it
            }
        return new(width, height, PngPicture.Write(width, height, rows));
    }

    /// <summary>The texts in a drawing that <see cref="Read"/> can read, in their order.</summary>
    internal static IReadOnlyList<byte[]> Words(byte[] metafile)
    {
        const int textOut = 0x0521, extTextOut = 0x0A32, bounds = 6;
        var found = new List<byte[]>();
        for (int at = 18; at <= metafile.Length - 6;)
        {
            long size = 2L * BinaryPrimitives.ReadUInt32LittleEndian(metafile.AsSpan(at));
            int kind = Word(metafile, at + 4);
            if (kind == 0 || size < 6 || size > metafile.Length - at) break;
            ReadOnlySpan<byte> data = metafile.AsSpan(at + 6, (int)size - 6);
            int place = kind == textOut ? 0 : 4, start = kind == textOut ? 2 : 8;
            if (kind is textOut or extTextOut && data.Length >= start)
            {
                if (kind == extTextOut && (Word(data, 6) & bounds) != 0) start += 8;
                int length = Word(data, place);
                if (length > 0) found.Add(length <= data.Length - start ? data.Slice(start, length).ToArray() : throw new System.IO.InvalidDataException("cut off"));
            }
            at += (int)size;
        }
        return found;
    }

    private static int Word(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt16LittleEndian(data[at..]);

    private sealed record Bitmap((int X, int Y, int Width, int Height) Place, byte[] Data, int Stride)
    {
        /// <summary>From the top. The file begins with the lowest one.</summary>
        internal ReadOnlySpan<byte> Row(int y) => Data.AsSpan(Data.Length - (y + 1) * Stride, Stride);

        internal static Bitmap? Read(ReadOnlySpan<byte> data, uint how, int bits)
        {
            const int places = 20, header = 40;
            if (data.Length < places + header || BinaryPrimitives.ReadUInt32LittleEndian(data) != how) return null;
            int[] n = new int[8];
            for (int i = 0; i < n.Length; i++) n[i] = (short)Word(data, 4 + 2 * i);     // height, width, y, x: of the source and of the drawing
            ReadOnlySpan<byte> bitmap = data[places..];
            int width = BinaryPrimitives.ReadInt32LittleEndian(bitmap[4..]), height = BinaryPrimitives.ReadInt32LittleEndian(bitmap[8..]);
            if (n[0] != n[4] || n[1] != n[5] || n[2] != 0 || n[3] != 0 || n[0] is < 1 or > 256 || n[1] is < 1 or > 256 || width != n[1] || height < n[0] || height > 1024 ||
                BinaryPrimitives.ReadInt32LittleEndian(bitmap) != header || Word(bitmap, 14) != bits || BinaryPrimitives.ReadInt32LittleEndian(bitmap[16..]) != 0 ||
                BinaryPrimitives.ReadInt32LittleEndian(bitmap[32..]) != 0) return null;
            ReadOnlySpan<byte> rest = bitmap[header..];
            int stride = (width * bits + 31) / 32 * 4;
            if (bits == 1 && rest.Length == 8 + height * stride)
            {
                if (!rest[..8].SequenceEqual(new byte[] { 0, 0, 0, 0, 255, 255, 255, 0 })) return null;
                rest = rest[8..];
            }
            // The one for a dropped file has no table of colours.
            return rest.Length == height * stride ? new((n[7], n[6], n[5], n[4]), rest.ToArray(), stride) : null;
        }
    }
}
