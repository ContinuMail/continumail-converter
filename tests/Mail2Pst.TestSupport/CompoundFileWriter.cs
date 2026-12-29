// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;

namespace Mail2Pst.TestSupport;

/// <summary>Writes the small part of [MS-CFB] that an embedded object needs, laid out as Outlook writes it.</summary>
public static class CompoundFileWriter
{
    private const uint End = 0xFFFFFFFE, Free = 0xFFFFFFFF;

    public static byte[] Write(Guid program, params (string Name, byte[] Data)[] streams)
    {
        var small = new MemoryStream();
        var smallTable = new List<uint>();
        var body = new List<byte[]>();
        var table = new List<uint>();
        uint Add(byte[] data)
        {
            if (data.Length == 0) return End;
            uint first = (uint)body.Count;
            for (int at = 0; at < data.Length; at += 512)
            {
                var sector = new byte[512];
                data.AsSpan(at, Math.Min(512, data.Length - at)).CopyTo(sector);
                body.Add(sector);
                table.Add(at + 512 < data.Length ? (uint)body.Count : End);
            }
            return first;
        }
        var starts = new List<uint>();
        foreach (var (_, data) in streams)
        {
            if (data.Length >= 4096) { starts.Add(Add(data)); continue; }
            starts.Add(data.Length == 0 ? End : (uint)smallTable.Count);
            for (int at = 0; at < data.Length; at += 64)
            {
                var piece = new byte[64];
                data.AsSpan(at, Math.Min(64, data.Length - at)).CopyTo(piece);
                small.Write(piece);
                smallTable.Add(at + 64 < data.Length ? (uint)smallTable.Count + 1 : End);
            }
        }
        uint smallStart = Add(small.ToArray());
        uint smallTableStart = Add(Pad(smallTable));
        var folder = new MemoryStream();
        Entry("Root Entry", 5, streams.Length > 0 ? 1 : Free, Free, program, smallStart, small.Length);
        for (int i = 0; i < streams.Length; i++)
            Entry(streams[i].Name, 2, Free, i + 1 < streams.Length ? (uint)i + 2 : Free, Guid.Empty, starts[i], streams[i].Data.Length);
        while (folder.Length % 512 != 0) folder.Write(new byte[128]);
        uint folderStart = Add(folder.ToArray());
        uint tableStart = (uint)body.Count;
        table.Add(0xFFFFFFFD);
        body.Add(Pad(table));
        if (body[^1].Length != 512) throw new InvalidOperationException("The object is too large for one table.");

        var header = new byte[512];
        new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.CopyTo(header, 0);
        void Put(int at, uint value) => BitConverter.GetBytes(value).CopyTo(header, at);
        Put(24, 0x0003003E); Put(28, 0x0009FFFE); header[32] = 6;
        Put(44, 1); Put(48, folderStart); Put(56, 4096); Put(60, smallTableStart); Put(64, smallTable.Count > 0 ? 1u : 0); Put(68, End);
        for (int at = 76; at < 512; at += 4) Put(at, Free);
        Put(76, tableStart);
        return [.. header, .. body.SelectMany(b => b)];

        static byte[] Pad(List<uint> list)
        {
            if (list.Count == 0) return [];
            while (list.Count % 128 != 0) list.Add(Free);
            return list.SelectMany(BitConverter.GetBytes).ToArray();
        }
        void Entry(string name, byte type, uint child, uint right, Guid id, uint start, long size)
        {
            var e = new byte[128];
            Encoding.Unicode.GetBytes(name).CopyTo(e, 0);
            BitConverter.GetBytes((short)(2 * name.Length + 2)).CopyTo(e, 64);
            e[66] = type; e[67] = 1;
            BitConverter.GetBytes(Free).CopyTo(e, 68); BitConverter.GetBytes(right).CopyTo(e, 72); BitConverter.GetBytes(child).CopyTo(e, 76);
            id.ToByteArray().CopyTo(e, 80);
            BitConverter.GetBytes(start).CopyTo(e, 116); BitConverter.GetBytes(size).CopyTo(e, 120);
            folder.Write(e);
        }
    }
}
