// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Mail2Pst.Core.Reverse;

/// <summary>
/// What a program left as the look of its object in a mail: a Windows metafile ([MS-WMF]). Outlook lets Windows draw it,
/// and so does this. Other systems cannot, and then there is no picture.
/// </summary>
internal static class MetafileDrawing
{
    private const int MostPoints = 4_000_000;

    /// <summary>For all drawings of one mail. A few bytes can order Windows to paint a large picture again and again.</summary>
    internal sealed class Limits
    {
        private long _points = 40_000_000, _painted = 10_000_000_000;
        internal bool Allow(long points, int commands) => (_points -= points) >= 0 && (_painted -= points * commands) >= 0;
    }

    /// <param name="width">In 1/100 mm.</param>
    internal static IconDrawing? Draw(byte[] metafile, int width, int height, Limits limits)
    {
        int across = Points(width), down = Points(height);
        if (!OperatingSystem.IsWindows() || across < 1 || down < 1 || (long)across * down > MostPoints || Commands(metafile) is not { } commands || !limits.Allow((long)across * down, commands)) return null;
        IntPtr file = SetMetaFileBitsEx((uint)metafile.Length, metafile), dc = CreateCompatibleDC(IntPtr.Zero), bitmap = IntPtr.Zero;
        try
        {
            if (file == IntPtr.Zero || dc == IntPtr.Zero) return null;
            byte[] header = new byte[40];
            BinaryPrimitives.WriteInt32LittleEndian(header, header.Length);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), across);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), -down);     // from the top
            (header[12], header[14]) = (1, 32);
            bitmap = CreateDIBSection(dc, header, 0, out IntPtr bits, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero) return null;
            IntPtr before = SelectObject(dc, bitmap);
            const int anisotropic = 8;
            const uint white = 0x00FF0062;
            bool drawn = PatBlt(dc, 0, 0, across, down, white) && SetMapMode(dc, anisotropic) != 0 &&
                SetViewportExtEx(dc, across, down, IntPtr.Zero) && PlayMetaFile(dc, file) && GdiFlush();
            byte[] points = new byte[4 * across * down];
            Marshal.Copy(bits, points, 0, points.Length);
            SelectObject(dc, before);
            if (!drawn) return null;
            var rows = new byte[down * (1 + 4 * across)];
            for (int y = 0, from = 0; y < down; y++)
                for (int x = 0, to = y * (1 + 4 * across) + 1; x < across; x++, from += 4, to += 4)
                    (rows[to], rows[to + 1], rows[to + 2], rows[to + 3]) = (points[from + 2], points[from + 1], points[from], 255);
            return new(across, down, PngPicture.Write(across, down, rows));
        }
        finally
        {
            if (dc != IntPtr.Zero) DeleteDC(dc);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
            if (file != IntPtr.Zero) DeleteMetaFile(file);
        }
        static int Points(int hundredths) => (int)Math.Min(MostPoints + 1L, (hundredths * 96L + 1270) / 2540);
    }

    // The mail can come from anybody. Windows only gets a file whose records all fit, without commands for a printer.
    private static int? Commands(byte[] file)
    {
        const int header = 18, escape = 0x0626, comment = 15;
        if (file.Length < header || Word(0) is not (1 or 2) || Word(2) != 9) return null;
        int count = 0;
        for (int at = header; at <= file.Length - 6; count++)
        {
            long size = 2L * BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(at));
            if (size < 6 || size > file.Length - at) return null;
            int kind = Word(at + 4);
            if (kind == 0) return count;
            if (kind == escape && (size < 10 || Word(at + 6) != comment || Word(at + 8) > size - 10)) return null;
            at += (int)size;
        }
        return null;
        int Word(int at) => BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(at));
    }

    [DllImport("gdi32")] private static extern IntPtr SetMetaFileBitsEx(uint size, byte[] data);
    [DllImport("gdi32")] private static extern bool DeleteMetaFile(IntPtr file);
    [DllImport("gdi32")] private static extern bool PlayMetaFile(IntPtr dc, IntPtr file);
    [DllImport("gdi32")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32")] private static extern IntPtr CreateDIBSection(IntPtr dc, byte[] header, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr item);
    [DllImport("gdi32")] private static extern bool DeleteObject(IntPtr item);
    [DllImport("gdi32")] private static extern int SetMapMode(IntPtr dc, int mode);
    [DllImport("gdi32")] private static extern bool SetViewportExtEx(IntPtr dc, int x, int y, IntPtr old);
    [DllImport("gdi32")] private static extern bool PatBlt(IntPtr dc, int x, int y, int width, int height, uint how);
    [DllImport("gdi32")] private static extern bool GdiFlush();
}
