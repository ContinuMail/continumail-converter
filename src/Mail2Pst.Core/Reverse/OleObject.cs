// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml;
using System.Xml.Linq;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse;

/// <summary>
/// An object that Outlook keeps inside a formatted mail: a small file system ([MS-CFB]) that holds the file it was made
/// from. Only kinds that hold the exact file are read. Of every other one the object itself is the file.
/// </summary>
internal sealed record OleObject(string Name, string? Type, long Length, Func<Stream> Open, FileInText InText)
{
    internal const string WholeType = "application/x-ole-storage";

    /// <summary>With the name that Outlook has for it, when there is none inside.</summary>
    internal OleObject Named(string shown) => this with
    {
        Name = Name.Length == 0 && Type != Bitmap ? shown + Ending(shown) : Name,
        InText = InText.IsIcon ? InText : InText with { Name = shown },
    };

    // Outlook only has words such as "Microsoft Word Document", with which Windows cannot open the saved file.
    private string Ending(string shown) =>
        Endings.FirstOrDefault(e => e.Type == Type).Ending is { } ending && !shown.EndsWith(ending, StringComparison.OrdinalIgnoreCase) ? ending : "";

    private static readonly (string Type, string Ending)[] Endings =
    [
        ("application/vnd.openxmlformats-officedocument.wordprocessingml.document", ".docx"), ("application/vnd.ms-word.document.macroEnabled", ".docm"), ("application/msword", ".doc"),
        ("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", ".xlsx"), ("application/vnd.ms-excel.sheet.macroEnabled", ".xlsm"),
        ("application/vnd.ms-excel.sheet.binary.macroEnabled", ".xlsb"), ("application/vnd.ms-excel", ".xls"),
        ("application/vnd.openxmlformats-officedocument.presentationml.presentation", ".pptx"), ("application/vnd.openxmlformats-officedocument.presentationml.slide", ".sldx"),
        ("application/vnd.openxmlformats-officedocument.presentationml.slideshow", ".ppsx"), ("application/vnd.ms-powerpoint.presentation.macroEnabled", ".pptm"), ("application/vnd.ms-powerpoint", ".ppt"),
    ];

    /// <summary>Excel marks a workbook that lies in a mail as hidden, and then opens it without showing a window.</summary>
    internal bool IsWorkbook => Endings.FirstOrDefault(e => e.Type == Type).Ending is ['.', 'x', 'l', ..];

    private const string Bitmap = "image/bmp";
    // [MS-OLEDS]: a file dropped into the text, and a picture from Paint.
    private static readonly Guid Package = new("0003000C-0000-0000-C000-000000000046"), Paint = new("0003000A-0000-0000-C000-000000000046"),
        StaticBitmap = new("00000316-0000-0000-C000-000000000046");

    /// <summary>The object of an appointment, a task or a changed date; null when it is damaged or none.</summary>
    internal static OleObject? Of(AttachmentObject file, CancellationToken token)
    {
        try
        {
            return file.PC.GetRecordByPropertyID(PropertyID.PidTagAttachData)?.wPropType == PropertyTypeName.PtypObject && file.AttachedNode is { DataTree: { } tree }
                ? Read(tree.OpenRead, file.PC.DecodeString8, token)?.Named(PstMailReader.FirstText(file.PC.GetStringProperty(PropertyID.PidTagAttachLongFilename), file.PC.GetStringProperty(PropertyID.PidTagAttachFilename), file.PC.GetStringProperty(PropertyID.PidTagDisplayName))) : null;
        }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return null; }
    }

    /// <param name="looks">Without it, only the file is read and not what the text shows.</param>
    /// <param name="decode">Decodes text in the code page of the mail; null when it is not known.</param>
    public static OleObject? Read(Func<Stream> open, Func<byte[], string>? decode, CancellationToken token = default, MetafileDrawing.Limits? looks = null)
    {
        try
        {
            if (Find(open, decode, token, looks) is not { } found) return null;
            if (found.Data is not { } data)
            {
                using Stream whole = open();
                return new(found.Name, found.Type, whole.Length, open, found.InText);
            }
            return new(found.Name, found.Type, data.Count, () =>
                Find(open, decode, token) is { Data: { } again } ? new MemoryStream(again.Array!, again.Offset, again.Count, false, true) : throw new InvalidDataException("The embedded object changed."), found.InText);
        }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return null; }
    }

    // Without data, the file is the object itself.
    private static (string Name, string? Type, ArraySegment<byte>? Data, FileInText InText)? Find(Func<Stream> open, Func<byte[], string>? decode, CancellationToken token, MetafileDrawing.Limits? looks = null)
    {
        using Stream source = open();
        var file = new CompoundFile(source, token);
        var drawn = looks is not null ? Drawn(file, looks) : default;
        FileInText other = drawn.Look is { } picture ? new(null, picture, IsIcon: false) : new(null, null, Complete: false);
        (string Name, string? Type, ArraySegment<byte> Data)? inside = null;
        try { inside = Inside(file, decode); }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { }
        if (inside is not { } found)
            return ("", Documents.FirstOrDefault(d => file.Program == d.Program && file.Stream(d.Stream) is not null).Type ?? WholeType, null, other);
        FileInText shown = found.Type == Bitmap && drawn.Size is { } size ? new(null, null, size)
            : file.Program == Package && drawn.Icon is not null && found.Name.Length > 0 ? Caption(drawn.Words ?? [], found.Name) is { } name ? new(name, drawn.Icon) : new(null, null, Complete: false) : other;
        return (found.Name, found.Type, found.Data, shown);
    }

    // Outlook shows the words that are drawn below the icon. Those are bytes in a code page that the drawing does not
    // clearly say, and a long name is on two lines. When they fit the name of the file, that is what they say. Null when
    // nobody can tell.
    private static string? Caption(IReadOnlyList<byte[]> drawn, string name)
    {
        if (drawn.Sum(d => d.Length) == 0) return name;
        if (drawn.All(d => Array.TrueForAll(d, b => b < 0x80 && b != '?')))
        {
            string words = string.Join(' ', drawn.Select(Encoding.ASCII.GetString));
            return Known(words) == Known(name) ? name : words.Trim();
        }
        // The question mark stands where the code page has no letter.
        string known = Known(string.Concat(drawn.Select(d => string.Concat(d.Where(b => b < 0x80).Select(b => (char)b)))));
        return known == Known(name) && name.Any(c => c >= 0x80) ? name : null;
        static string Known(string text) => string.Concat(text.Where(c => c is > ' ' and < (char)0x7F && c != '?'));
    }

    // The programs of Office 97 to 2003 keep their own file in the mail.
    private static readonly (Guid Program, string Stream, string Type)[] Documents =
    [
        (new("00020906-0000-0000-C000-000000000046"), "WordDocument", "application/msword"),
        (new("00020820-0000-0000-C000-000000000046"), "Workbook", "application/vnd.ms-excel"),
        (new("64818D10-4F9B-11CF-86EA-00AA00B929E8"), "PowerPoint Document", "application/vnd.ms-powerpoint"),
    ];

    // OLEPresentationStream ([MS-OLEDS] 2.3.4): what the text shows. The size of the content is given in 1/100 mm.
    private static ((int Width, int Height)? Size, IconDrawing? Look, IconDrawing? Icon, IReadOnlyList<byte[]>? Words) Drawn(CompoundFile file, MetafileDrawing.Limits looks)
    {
        const int start = 12, header = 28, metafile = 3, content = 1, icon = 4;
        try
        {
            if (file.Program == StaticBitmap && file.Stream("\u0003MailStream") is { Length: >= 12 } place &&
                BinaryPrimitives.ReadInt32LittleEndian(place.AsSpan(4)) is > 0 and <= 1 << 20 and var across && BinaryPrimitives.ReadInt32LittleEndian(place.AsSpan(8)) is > 0 and <= 1 << 20 and var down)
                return ((Twips(across), Twips(down)), null, null, null);
            if (file.Stream("\u0002OlePres000") is not { } stream || stream.Length < start + header) return default;
            int Number(int at) => BinaryPrimitives.ReadInt32LittleEndian(stream.AsSpan(at));
            if (Number(0) != -1 || Number(4) != metafile || Number(8) != 4) return default;
            int width = Number(start + 16), height = Number(start + 20), length = Number(start + 24);
            if (length < 0 || length > stream.Length - start - header) return default;
            if (Number(start) is not (content or icon) || width is < 1 or > 1 << 20 || height is < 1 or > 1 << 20) return default;
            byte[] drawing = stream[(start + header)..(start + header + length)];
            IconDrawing? look = MetafileDrawing.Draw(drawing, width, height, looks);
            return Number(start) == content ? ((Twips(width), Twips(height)), look, null, null) : (null, look, IconDrawing.Read(drawing, named: true), IconDrawing.Words(drawing));
        }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return default; }
        static int Twips(int hundredths) => (int)Math.Round(hundredths * 1440 / 2540.0);
    }

    private static (string Name, string? Type, ArraySegment<byte> Data)? Inside(CompoundFile file, Func<byte[], string>? decode)
    {
        if (file.Stream("Package") is { } office) return OfficeType(office) is { } type ? ("", type, office) : null;
        if (file.Program == StaticBitmap)
            return file.Stream("CONTENTS") is { Length: > 14 } picture && picture[0] == 'B' && picture[1] == 'M' && BinaryPrimitives.ReadInt32LittleEndian(picture.AsSpan(2)) == picture.Length
                ? ("", Bitmap, picture) : null;
        if (file.Program != Package && file.Program != Paint || file.Stream("\u0001Ole10Native") is not { } native) return null;
        var reader = new Reader(native);
        int all = reader.Number();
        if (all < 0 || all > native.Length - 4) return null;
        if (file.Program == Paint)
        {
            // A bitmap states its own length. Paint leaves some empty bytes after it.
            if (all <= 14 || native[4] != 'B' || native[5] != 'M' || BinaryPrimitives.ReadInt32LittleEndian(native.AsSpan(6)) is var length && (length <= 14 || length > all) ||
                native.AsSpan(4 + length, all - length).ContainsAnyExcept((byte)0)) return null;
            return ("", "image/bmp", new ArraySegment<byte>(native, 4, length));
        }

        const int embedded = 3;
        if (reader.Short() != 2) return null;
        byte[] label = reader.Text(), path = reader.Text();
        reader.Short();
        if (reader.Short() != embedded) return null;
        reader.Take(reader.Number());   // the path of a temporary copy
        ArraySegment<byte> data = reader.Take(reader.Number());
        string name = FileName(reader.Wide(3)) ?? FileName(Decoded(path)) ?? FileName(Decoded(label)) ?? "";
        return (name, null, data);

        string? Decoded(byte[] text) => text.All(b => b < 0x80) ? Encoding.ASCII.GetString(text) : decode?.Invoke(text);
        // The code page puts a question mark where it has no letter.
        static string? FileName(string? path) => path?[(path.LastIndexOfAny(['\\', '/']) + 1)..] is { Length: > 0 } name && !name.Contains('?') ? name : null;
    }

    // An Office file names its own type.
    private static string? OfficeType(byte[] data)
    {
        using var zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read);
        if (zip.GetEntry("[Content_Types].xml") is not { } entry) return null;
        using Stream text = entry.Open();
        using var reader = XmlReader.Create(text, new XmlReaderSettings { MaxCharactersInDocument = 1 << 20 });
        var main = XDocument.Load(reader).Descendants().Select(e => (string?)e.Attribute("ContentType") ?? "")
            .Select(t => t.EndsWith(".main+xml", StringComparison.Ordinal) ? t[..^9] : t.EndsWith(".main", StringComparison.Ordinal) ? t[..^5] : "")
            .Where(t => t.Length > 0).Distinct().ToList();
        return main.Count == 1 ? main[0] : null;
    }

    private sealed class Reader(byte[] data)
    {
        private int _at;
        public ArraySegment<byte> Take(int count)
        {
            if (count < 0 || count > data.Length - _at) throw new InvalidDataException("cut off");
            _at += count;
            return new(data, _at - count, count);
        }
        public int Number() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        public short Short() => BinaryPrimitives.ReadInt16LittleEndian(Take(2));
        public byte[] Text()
        {
            int end = Array.IndexOf(data, (byte)0, _at);
            byte[] text = Take(end - _at).ToArray();
            _at++;
            return text;
        }

        // Newer versions repeat the three texts in Unicode after the file. Null when they are not there.
        public string? Wide(int number)
        {
            string? text = null;
            for (int i = 0; i < number; i++)
            {
                if (data.Length - _at < 4 || Number() is var length && (length <= 0 || length > (data.Length - _at) / 2)) return null;
                text = Encoding.Unicode.GetString(Take(2 * length)).TrimEnd('\0');
            }
            return text;
        }
    }

    private sealed class CompoundFile
    {
        private const uint LastSector = 0xFFFFFFF9;
        private readonly Stream _source;
        private readonly CancellationToken _token;
        private readonly int _sector;
        private readonly uint[] _next, _nextSmall;
        private readonly byte[] _small;
        private readonly Dictionary<string, (uint Start, long Size)> _streams = new(StringComparer.OrdinalIgnoreCase);

        public Guid Program { get; }

        public CompoundFile(Stream source, CancellationToken token)
        {
            (_source, _token) = (source, token);
            byte[] header = At(0, 512);
            if (BinaryPrimitives.ReadUInt64BigEndian(header) != 0xD0CF11E0A1B11AE1) throw new InvalidDataException("no compound file");
            _sector = Number(header, 30) & 0xFFFF;
            if (_sector is not (9 or 12)) throw new InvalidDataException("sector size");
            _sector = 1 << _sector;

            // The list of the tables starts in the header and goes on in sectors of its own.
            var tables = Enumerable.Range(0, 109).Select(i => Sector(header, 76 + 4 * i)).ToList();
            uint more = Sector(header, 68);
            for (long left = source.Length / _sector; more <= LastSector; left--)
            {
                if (left <= 0) throw new InvalidDataException("loop");
                byte[] list = SectorAt(more);
                for (int i = 0; i < _sector - 4; i += 4) tables.Add(Sector(list, i));
                more = Sector(list, _sector - 4);
            }
            tables.RemoveAll(t => t > LastSector);
            if (tables.Count > source.Length / _sector) throw new InvalidDataException("tables");
            _next = tables.SelectMany(t => Numbers(SectorAt(t))).ToArray();
            _nextSmall = Numbers(Chain(Sector(header, 60), null)).ToArray();

            byte[] folder = Chain(Sector(header, 48), null);
            Program = new Guid(folder.AsSpan(80, 16));
            _small = Sector(folder, 116) > LastSector ? [] : Chain(Sector(folder, 116), Size(folder, 0));
            // Only what lies directly in the object. An object inside it may hold the same names.
            var seen = new HashSet<uint>();
            var open = new Stack<uint>([Sector(folder, 76)]);
            while (open.TryPop(out uint number))
            {
                if (number > LastSector || !seen.Add(number)) continue;
                int at = checked((int)number * 128), length = folder[at + 64] - 2;
                if (folder[at + 66] == 2 && length is >= 0 and <= 62)
                    _streams[Encoding.Unicode.GetString(folder, at, length)] = (Sector(folder, at + 116), Size(folder, at));
                open.Push(Sector(folder, at + 68));
                open.Push(Sector(folder, at + 72));
            }
        }

        public byte[]? Stream(string name)
        {
            if (!_streams.TryGetValue(name, out var stream)) return null;
            if (stream.Size == 0) return [];
            if (stream.Size >= 4096) return Chain(stream.Start, stream.Size);
            var data = new byte[stream.Size];
            uint at = stream.Start;
            for (int done = 0; done < data.Length; done += 64, at = _nextSmall[at])
                _small.AsSpan(checked((int)at * 64), Math.Min(64, data.Length - done)).CopyTo(data.AsSpan(done));
            return data;
        }

        private long Size(byte[] folder, int at) => _sector == 512 ? Sector(folder, at + 120) : BinaryPrimitives.ReadInt64LittleEndian(folder.AsSpan(at + 120));

        // Without a size, the whole chain.
        private byte[] Chain(uint start, long? size)
        {
            if (size is < 0 || size > _source.Length) throw new InvalidDataException("size");
            using var data = new MemoryStream();
            for (uint at = start; size is null ? at <= LastSector : data.Length < size; at = _next[at])
            {
                _token.ThrowIfCancellationRequested();
                if (data.Length > _source.Length) throw new InvalidDataException("loop");
                data.Write(SectorAt(at), 0, (int)Math.Min(_sector, (size ?? long.MaxValue) - data.Length));
            }
            return data.ToArray();
        }

        private byte[] SectorAt(uint number) => At((number + 1L) * _sector, _sector);

        private byte[] At(long offset, int count)
        {
            var data = new byte[count];
            _source.Position = offset <= _source.Length ? offset : throw new EndOfStreamException();
            _source.ReadExactly(data);
            return data;
        }

        private static int Number(byte[] data, int at) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at));
        private static uint Sector(byte[] data, int at) => (uint)Number(data, at);
        private static IEnumerable<uint> Numbers(byte[] data) => Enumerable.Range(0, data.Length / 4).Select(i => Sector(data, 4 * i));
    }
}
