// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using static Mail2Pst.Fuzz.Harness;
using Piece = Mail2Pst.Fuzz.PstTarget.Piece;

namespace Mail2Pst.Fuzz;

/// <summary>
/// The copy of a PST to give away, which also writes to the damaged file, and the export of the same file. The PST has what the one of
/// <see cref="PstTarget"/> has not: a list of values with levels in several blocks, a tree of subnodes with levels, data in two
/// levels, folders in folders, named properties, and a chain of subnode lists that an edit can tie together.
/// </summary>
internal static class CleanTarget
{
    internal sealed record Base(byte[] File, List<Piece> Pieces, List<Piece> Lists, List<Piece> Chain, List<Piece> Pages, uint Outer, uint Inner, ulong MailData, ulong MailSub, List<Piece> Attached, Piece FolderTable);

    internal static readonly Lazy<Base>[] Bases = [new(() => Make(true)), new(() => Make(false))];

    private const int ChainLinks = 5, ChainWidth = 100;

    private static Base Make(bool keepOriginals)
    {
        using var scratch = new Scratch();
        var plan = new List<PlannedMessage>();
        void Mail(string subject, string rest, params string[] folder)
        {
            string text = $"From - Thu Jan  1 00:00:00 2026\r\nX-Mozilla-Keys: $label1 own\r\nFrom: Anna <anna@example.com>\r\nTo: bo@example.org\r\nSubject: {subject}\r\nMessage-ID: <{subject}@example.com>\r\nX-Odd: kept\r\nDate: Thu, 1 Jan 2026 10:00:00 +0000\r\nMIME-Version: 1.0\r\n{rest}";
            plan.Add(new PlannedMessage { Message = new MboxParser(keepOriginals: keepOriginals).Parse(scratch.File($"in{plan.Count}", Encoding.ASCII.GetBytes(text))).Single().Message!, TargetFolderPath = folder });
        }
        string file = Convert.ToBase64String([.. Enumerable.Range(0, 9000).Select(i => (byte)(i * 7))], Base64FormattingOptions.InsertLineBreaks);
        Mail("first", "Content-Type: text/plain; charset=us-ascii\r\n\r\none\r\n", "Outer");
        Mail("second", $"Content-Type: multipart/mixed; boundary=m\r\n\r\n--m\r\nContent-Type: text/plain\r\n\r\ntwo\r\n--m\r\nContent-Type: application/octet-stream; name=data.bin\r\nContent-Disposition: attachment; filename=data.bin\r\nContent-Transfer-Encoding: base64\r\n\r\n{file}\r\n" +
            string.Concat(new[] { "one", "two", "three" }.Select(n => $"--m\r\nContent-Type: message/rfc822\r\n\r\nFrom: c@example.net\r\nTo: d@example.org\r\nSubject: inner {n}\r\nX-Odd: inside\r\nMessage-ID: <{n}@example.com>\r\nContent-Type: text/plain\r\n\r\ninside\r\n")) + "--m--\r\n", "Outer");
        Mail("third", "Content-Type: text/plain; charset=us-ascii\r\n\r\nthree\r\n", "Outer", "Inner");
        string pst = new PstWriter().WritePlan(new PstOutputPlan { Name = "Base" }, plan, scratch.Path, new ConversionReport()).Single();

        uint outer, inner, mailId;
        var opened = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            opened.BeginSavingChanges();
            PSTFolder top = opened.TopOfPersonalFolders.FindChildFolder("Outer"), below = top.FindChildFolder("Inner");
            (outer, inner) = (top.NodeID.Value, below.NodeID.Value);
            MessageObject[] mails = [top.GetMessage(0), top.GetMessage(1)];
            MessageObject mail = mails.Single(m => m.AttachmentCount == 0);
            mailId = mails.Single(m => m.AttachmentCount == 4).NodeID.Value;
            // More values than one leaf of the list has room for (447), and more text than one block.
            for (int i = 0; i < 460; i++)
                if (i % 5 == 0) mail.PC.SetStringProperty((PropertyID)(0x6900 + i), $"value {i} {new string('v', 50)}"); else mail.PC.SetInt32Property((PropertyID)(0x6900 + i), i);
            // More subnodes than one SLBLOCK has room for (340).
            for (uint i = 0; i < 345; i++) mail.SubnodeBTree.InsertSubnodeEntry(Empty(i));
            mail.SaveChanges();
            // Lists of subnodes with nothing in them. One edit makes each entry of a list lead to the next one: no loop, and 10^10 ways.
            MessageObject third = below.GetMessage(0);
            for (uint link = 0; link < ChainLinks; link++)
            {
                var list = new SubnodeBTree(opened);
                for (uint i = 0; i < ChainWidth; i++) list.InsertSubnodeEntry(Empty(i));
                list.SaveChanges();
                SubnodeLeafEntry entry = Empty(1000 + link);
                entry.bidSub = list.RootBlock.BlockID;
                third.SubnodeBTree.InsertSubnodeEntry(entry);
            }
            third.SaveChanges();
            opened.EndSavingChanges();
        }
        finally { opened.CloseFile(); }

        byte[] bytes = File.ReadAllBytes(pst);
        List<Piece> all = PstTarget.Pieces(bytes).All;
        var blocks = all.Where(p => !p.IsPage).ToDictionary(p => p.Id & ~1UL);
        Dictionary<uint, (ulong Data, ulong Sub)> nodes = Nodes(bytes, all);
        Piece header = new(8, 516, 0, true, 0);
        var maps = new List<Piece>();
        for (int at = 0x4400; at < bytes.Length; at += 253952) maps.Add(new(at, 496, 0, true, at + 496));
        maps.Add(new(0x4600, 496, 0, true, 0x4600 + 496));
        List<Piece> lists = [.. all.Where(p => !p.IsPage && (p.Id & 2) != 0 && bytes[p.At] == 2 && bytes[p.At + 1] == 0)];
        List<Piece> chain = [.. lists.Where(p => U16(bytes, p.At + 2) == ChainWidth)];
        var (data, sub) = nodes[mailId];
        // An attachment that holds a mail: its own list has the node of that mail, which has a list of its own.
        List<Piece> attached = [.. lists.Where(l => l.At != blocks[sub & ~1UL].At && Entries(bytes, l).Any(e => U64(bytes, e + 16) != 0) && Reached(bytes, blocks, sub).Contains(l.Id & ~1UL))];
        var made = new Base(bytes, [header, .. maps, .. all], lists, chain, [.. all.Where(p => p.IsPage)], outer, inner, data, sub, attached, blocks[nodes[outer & ~0x1Fu | 0x0D].Data & ~1UL]);
        if (chain.Count != ChainLinks || attached.Count != 3 || !all.Exists(p => !p.IsPage && (p.Id & 2) != 0 && bytes[p.At] == 2 && bytes[p.At + 1] == 1) || !all.Exists(p => !p.IsPage && (p.Id & 2) != 0 && bytes[p.At] == 1))
            throw new InvalidOperationException("The PST of the harness has not all that it should have.");
        return made;

        static SubnodeLeafEntry Empty(uint number) => new() { nid = new NodeID(0x100000 + (number << 5) | 0x1F), bidData = new BlockID(0), bidSub = new BlockID(0) };
    }

    private static ulong U64(byte[] b, int at) => BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(at));
    private static int U16(byte[] b, int at) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(at));

    private static IEnumerable<int> Entries(byte[] file, Piece list) => Enumerable.Range(0, U16(file, list.At + 2)).Select(i => list.At + 8 + i * 24);

    private static HashSet<ulong> Reached(byte[] file, Dictionary<ulong, Piece> blocks, ulong from)
    {
        var seen = new HashSet<ulong>();
        var todo = new Stack<ulong>([from & ~1UL]);
        while (todo.TryPop(out ulong id))
            if (id != 0 && seen.Add(id) && blocks.TryGetValue(id, out Piece? p) && (id & 2) != 0 && file[p.At] == 2)
                for (int i = 0; i < U16(file, p.At + 2); i++) todo.Push(U64(file, file[p.At + 1] == 0 ? p.At + 8 + i * 24 + 16 : p.At + 8 + i * 16 + 8) & ~1UL);
        return seen;
    }

    private static Dictionary<uint, (ulong Data, ulong Sub)> Nodes(byte[] file, IEnumerable<Piece> pages)
    {
        var nodes = new Dictionary<uint, (ulong, ulong)>();
        foreach (Piece page in pages.Where(p => p.IsPage && file[p.At + 496] == 0x81 && file[p.At + 491] == 0))
            for (int i = 0; i < file[page.At + 488]; i++) nodes[(uint)U64(file, page.At + i * 32)] = (U64(file, page.At + i * 32 + 8), U64(file, page.At + i * 32 + 16));
        return nodes;
    }

    // ---- the damage ------------------------------------------------------------------------------------

    /// <summary>As in <see cref="PstTarget.Changed"/>, and the kinds from 0xF0 on are damage that chance does not make: see <see cref="Tie"/>.</summary>
    internal static byte[] FileOf(byte[] data)
    {
        Base good = Bases[data[0] & 1].Value;
        bool right = (data[0] & 6) != 6;
        byte[] file = good.File;
        ReadOnlySpan<byte> changes = data.AsSpan(1);
        for (int n = 0; n < 16 && changes.Length >= 8; n++, changes = changes[8..])
            file = changes[4] < 0xF0 ? PstTarget.Changed(file, good.Pieces, changes[..8], right) : Tie([.. file], good, changes, right);
        return file;
    }

    private static readonly int[] HeaderFields = [8, 10, 24, 32, 184, 192, 200, 208, 216, 224, 232, 240, 248, 513, 516];

    private static byte[] Tie(byte[] file, Base good, ReadOnlySpan<byte> change, bool right)
    {
        int which = change[0] | change[1] << 8, value = change[5] | change[6] << 8;
        Piece piece = good.Lists[which % good.Lists.Count];
        void Put(int at, ulong number) => BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(at), number);
        switch (change[4] % 8)
        {
            // A subnode has its own list, or that of the whole mail.
            case 0:
                List<int> entries = [.. Entries(file, piece)];
                if (entries.Count > 0) Put(entries[value % entries.Count] + 16, (value & 0x100) == 0 ? piece.Id : good.MailSub);
                break;
            // The mail in the attachments is the mail that they are attached to, or has its attachments. With all there are 3^depth ways.
            case 1:
                foreach (Piece attached in good.Attached.Take(which % 2 == 0 ? 1 : 3))
                {
                    int entry = Entries(file, attached).First(e => U64(file, e + 16) != 0);
                    if (value % 2 == 0) Put(entry + 8, good.MailData);
                    Put(entry + 16, good.MailSub);
                    Right(file, attached, right);
                }
                return file;
            // Many ways and no loop. With an odd value the last list leads to the first one.
            case 2:
                for (int i = 0; i < good.Chain.Count; i++)
                {
                    if (i + 1 == good.Chain.Count && value % 2 == 0) break;
                    foreach (int e in Entries(file, good.Chain[i])) Put(e + 16, good.Chain[(i + 1) % good.Chain.Count].Id);
                    Right(file, good.Chain[i], right);
                }
                return file;
            // A page of an index is its own child.
            case 3:
                List<Piece> above = [.. good.Pages.Where(p => file[p.At + 491] > 0)];
                if (above.Count == 0) return file;
                piece = above[which % above.Count];
                int child = piece.At + value % Math.Max(1, (int)file[piece.At + 488]) * file[piece.At + 490];
                Put(child + 8, piece.Id);
                Put(child + 16, (ulong)piece.At);
                break;
            // A folder is in itself.
            case 4:
                piece = good.FolderTable;
                byte[] table = file[piece.At..(piece.At + piece.Length)];
                PSTEncryptionUtils.CryptPermute(table, table.Length, false);
                Span<byte> from = stackalloc byte[4], to = stackalloc byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(from, good.Inner);
                BinaryPrimitives.WriteUInt32LittleEndian(to, value % 2 == 0 ? good.Outer : 0x122);
                for (int at = 0; at + 4 <= table.Length; at++) if (table.AsSpan(at, 4).SequenceEqual(from)) to.CopyTo(table.AsSpan(at));
                PSTEncryptionUtils.CryptPermute(table, table.Length, true);
                table.CopyTo(file, piece.At);
                break;
            // A block that leads to blocks leads to itself, whatever its kind is.
            case 5:
                List<Piece> trees = [.. good.Pieces.Where(p => !p.IsPage && (p.Id & 2) != 0)];
                piece = trees[which % trees.Count];
                int width = file[piece.At] == 1 ? 8 : file[piece.At + 1] == 0 ? 24 : 16;
                int first = piece.At + 8 + value % Math.Max(1, U16(file, piece.At + 2)) * width + (width == 8 ? 0 : 8);
                if (first + 8 <= piece.At + piece.Length) Put(first, piece.Id);
                break;
            // The parent of a node.
            case 6:
                List<Piece> leaves = [.. good.Pages.Where(p => file[p.At + 496] == 0x81 && file[p.At + 491] == 0)];
                piece = leaves[which % leaves.Count];
                int node = piece.At + value % Math.Max(1, (int)file[piece.At + 488]) * 32;
                BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(node + 24), (value & 0x100) == 0 ? (uint)U64(file, node) : good.Inner);
                break;
            default:
                piece = good.Pieces[0];
                int field = HeaderFields[which % HeaderFields.Length];
                Put(field, (value % 8) switch { 0 => 0, 1 => ulong.MaxValue, 2 => long.MaxValue, 3 => (ulong)file.Length, 4 => (ulong)file.Length - 512, 5 => 0x4400 + 253952UL * 1_000_000, 6 => U64(file, field) + (ulong)change[6], _ => 0x4400 });
                break;
        }
        Right(file, piece, right);
        return file;
    }

    /// <summary>Puts the checksum of a piece right. The header has two (2.2.2.6).</summary>
    internal static void Right(byte[] file, Piece piece, bool right)
    {
        if (!right) return;
        if (piece.At == 8)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), PSTCRCCalculation.ComputeCRC(file[8..479], 471));
            BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(524), PSTCRCCalculation.ComputeCRC(file[8..524], 516));
        }
        else BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(piece.Trailer + 4), PSTCRCCalculation.ComputeCRC(file[piece.At..(piece.At + piece.Length)], piece.Length));
    }

    // ---- the properties --------------------------------------------------------------------------------

    /// <summary>The first byte says which PST (1), whether the checksums stay wrong (6), and whether the export runs too (8).</summary>
    public static void Run(byte[] data)
    {
        if (data.Length < 1) return;
        byte[] file = FileOf(data);
        using var scratch = new Scratch();
        string source = scratch.File("a.pst", file), folder = Path.Combine(scratch.Path, "to"), copy = Path.Combine(folder, "copy.pst");
        Directory.CreateDirectory(folder);
        bool whole = file.AsSpan().SequenceEqual(Bases[data[0] & 1].Value.File), made = false;
        try { CleanCopy.Make(source, copy); made = true; }
        // Property "no exception": only an error that says that the PST is damaged. One of the disk would send the user the wrong way.
        catch (Exception ex) when (!whole && MimeReconstructor.IsDamage(ex)) { }

        // Property "clean.source": the source is only read.
        Check(File.ReadAllBytes(source).AsSpan().SequenceEqual(file), "clean.source", "the source is not as it was");
        // Property "clean.left": after an error nothing is there, and after success only the copy.
        string[] there = [.. Directory.EnumerateFileSystemEntries(folder).Select(f => Path.GetFileName(f)!)];
        Check(there.SequenceEqual(made ? ["copy.pst"] : []), "clean.left", string.Join(", ", there));
        if (made)
        {
            // Property "clean.same": each mail has the values, people and files that it had, but for the private ones.
            string[] before = Mails(source), after = Mails(copy);
            int other = Enumerable.Range(0, Math.Max(before.Length, after.Length)).FirstOrDefault(i => before.ElementAtOrDefault(i) != after.ElementAtOrDefault(i), -1);
            Check(other < 0, "clean.same", $"line {other} of {before.Length} and {after.Length}: {Short(before.ElementAtOrDefault(Math.Max(0, other)))} is {Short(after.ElementAtOrDefault(Math.Max(0, other)))}");
            // Property "clean.sound": the checksum of every page and block of the copy is right. A wrong one in the source may stay.
            if ((data[0] & 6) != 6)
                foreach (Piece p in PstTarget.Pieces(File.ReadAllBytes(copy)).All) Check(Sound(copy, p), "clean.sound", $"{(p.IsPage ? "page" : "block")} at {p.At}");
        }
        if ((data[0] & 8) == 0) return;
        // Each address of a directory is looked for in every attached mail. With the ways of Tie that never ended.
        if (HasDoublingMails(data))
        {
            // The export itself stops at 10,000 attached mails for each mail. That is meant so, and more than one input may cost here.
            try { DirectoryAddresses.Of(source, default); } catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { }
            return;
        }
        // The same file for the export. PstTarget says what it must give; here it must only end.
        try { new PstExportRunner().Run(source, Path.Combine(scratch.Path, "out"), includeEmpty: true); }
        catch (Exception ex) when (!whole && MimeReconstructor.IsDamage(ex)) { }
    }

    private static bool HasDoublingMails(byte[] data) =>
        Enumerable.Range(0, Math.Min(16, (data.Length - 1) / 8)).Any(i => data[1 + i * 8 + 4] >= 0xF0 && data[1 + i * 8 + 4] % 8 == 1 && (data[1 + i * 8] & 1) == 1);

    private static bool Sound(string path, Piece p)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read);
        byte[] data = new byte[p.Length], trailer = new byte[16];
        file.Position = p.At;
        file.ReadExactly(data);
        file.Position = p.Trailer;
        file.ReadExactly(trailer);
        return BinaryPrimitives.ReadUInt32LittleEndian(trailer.AsSpan(4)) == PSTCRCCalculation.ComputeCRC(data, data.Length);
    }

    // The private values, and the sizes that change with them.
    private static readonly HashSet<int> Changing = [(int)KeptSource.Property, (int)BodyLayout.Property, (int)MeetingWriter.Rest, (int)NullCharacters.Property, (int)OriginalKey.Property,
        (int)PropertyID.PidTagMessageSize, (int)PropertyID.PidTagAttachSize, (int)PropertyID.MessageTotalAttachmentSize, (int)PropertyID.PidTagAttachData];

    /// <summary>One line for each value. What cannot be read is a line too: it must be the same in the copy.</summary>
    private static string[] Mails(string path)
    {
        var lines = new List<string>();
        void Try(string where, Action read) { try { read(); } catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { lines.Add($"{where} {ex.GetType().Name}"); } }
        var pst = new PSTFile(path, FileAccess.Read);
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            foreach (uint id in Nodes(bytes, PstTarget.Pieces(bytes).All).Keys.Where(n => (n & 0x1F) == 4).Order()) Try($"{id:X}", () => Mail(pst.GetMessage(new NodeID(id)), $"{id:X}", 0));
        }
        finally { pst.CloseFile(); }
        return [.. lines];

        void Values(PropertyContext pc, string where)
        {
            foreach (PropertyContextRecord r in pc.GetAllProperties().Where(r => !Changing.Contains((int)r.wPropId) && (int)r.wPropId < 0x8000).OrderBy(r => r.wPropId))
                Try($"{where} {(int)r.wPropId:X}", () => lines.Add($"{where} {(int)r.wPropId:X} {(int)r.wPropType:X} {(r.IsExternal ? Convert.ToHexString(SHA256.HashData(pc.GetExternalRecordData(r) ?? [])) : r.dwValueHnid.ToString("X"))}"));
        }

        void Mail(MessageObject mail, string where, int depth)
        {
            if (depth > 20) return;
            Try(where, () => Values(mail.PC, where));
            Try(where + " people", () => lines.Add($"{where} people {mail.RecipientsTable?.RowCount}"));
            Try(where + " files", () =>
            {
                for (int i = 0; i < mail.AttachmentCount; i++)
                {
                    AttachmentObject file = mail.GetAttachmentObject(i);
                    Try($"{where}/{i}", () => Values(file.PC, $"{where}/{i}"));
                    if (file.OpenMailNode() is { } inside) Mail(inside, $"{where}/{i}/mail", depth + 1);
                    else lines.Add($"{where}/{i} {Convert.ToHexString(SHA256.HashData(file.PC.GetBytesProperty(PropertyID.PidTagAttachData) ?? []))}");
                }
            });
        }
    }

    /// <summary>An undamaged file, each kind of damage of <see cref="Tie"/> in both files, and damage to the header, the maps and the rest.</summary>
    internal static IEnumerable<byte[]> FirstInputs()
    {
        for (byte which = 0; which < 2; which++)
        {
            yield return [(byte)(which | 8)];
            for (int kind = 0; kind < 8; kind++)
                for (int i = 0; i < (kind == 7 ? HeaderFields.Length : 4); i++) yield return [(byte)(which | 8), (byte)i, 0, 0, 0, (byte)(0xF0 + kind), (byte)(kind == 1 ? i / 2 : i + 1), (byte)(i % 2), 0];
        }
        for (int i = 0; i < 40; i++) yield return [(byte)(i % 16), (byte)(i < 12 ? i % 4 : i * 7), 0, (byte)(i * 13), (byte)(i % 3), (byte)(i % 10), (byte)i, (byte)(i * 3), 0];
    }
}
