// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Buffers.Binary;
using System.Text;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using static Mail2Pst.Fuzz.Harness;

namespace Mail2Pst.Fuzz;

/// <summary>
/// The reader of a PST and the export. The input is a list of changes to the inside of a good PST. The checksums are put right
/// after that, so the damage reaches the code behind them.
/// </summary>
internal static class PstTarget
{
    /// <summary>A block or page: where it is, how long its data is, and its number.</summary>
    internal sealed record Piece(int At, int Length, ulong Id, bool IsPage, int Trailer);
    private sealed record Base(byte[] File, List<Piece> All, List<Piece> Middle, byte[] Before, byte[] After, int Mails);

    private static readonly Lazy<Base>[] Bases = [new(() => Make(false)), new(() => Make(true))];

    // Three mails in one folder. The first and the last are kept as they were, so what the export must give is known from the input alone.
    private static Base Make(bool keepMiddle)
    {
        string[] mails =
        [
            Mail("first", "Content-Type: text/plain; charset=us-ascii\r\n\r\none\r\n"),
            Mail("middle", "Content-Type: multipart/mixed; boundary=\"m\"\r\n\r\n--m\r\nContent-Type: multipart/alternative; boundary=\"a\"\r\n\r\n--a\r\nContent-Type: text/plain; charset=utf-8\r\n\r\ntwo\r\n--a\r\nContent-Type: text/html; charset=utf-8\r\n\r\n" +
                $"<p>two {new string('x', 9000)}</p>\r\n--a--\r\n--m\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=\"data.bin\"\r\nContent-Transfer-Encoding: base64\r\n\r\n{Convert.ToBase64String(Enumerable.Range(0, 9000).Select(i => (byte)(i * 7)).ToArray(), Base64FormattingOptions.InsertLineBreaks)}\r\n" +
                $"--m\r\nContent-Type: message/rfc822\r\n\r\n{Mail("inner", "Content-Type: text/plain; charset=us-ascii\r\n\r\ninside\r\n")}--m--\r\n"),
            Mail("last", "Content-Type: text/plain; charset=us-ascii\r\n\r\nthree\r\n"),
        ];
        using var scratch = new Scratch();
        var plan = new List<PlannedMessage>();
        for (int i = 0; i < mails.Length; i++)
        {
            string path = scratch.File($"in{i}", Encoding.ASCII.GetBytes("From - Thu Jan  1 00:00:00 2026\r\n" + mails[i]));
            plan.Add(new PlannedMessage { Message = new MboxParser(keepOriginals: i != 1 || keepMiddle).Parse(path).Single().Message!, TargetFolderPath = ["Folder"] });
        }
        string pst = new PstWriter().WritePlan(new PstOutputPlan { Name = "Base" }, plan, scratch.Path, new ConversionReport()).Single();
        byte[] file = File.ReadAllBytes(pst);
        var (all, middle) = Pieces(file);
        byte[] exported = Export(pst, scratch, out ExportReport report);
        if (report.MessagesExported != 3 || !Trimmed(exported).EndsWith(Trimmed(Encoding.ASCII.GetBytes(mails[2]))))
            throw new InvalidOperationException("The good PST of the harness is not exported as it should be.");
        return new Base(file, all, middle, Encoding.ASCII.GetBytes(mails[0]), Encoding.ASCII.GetBytes(mails[2]), 3);

        static string Mail(string subject, string rest) => $"From: Anna <anna@example.com>\r\nTo: bo@example.org\r\nSubject: {subject}\r\nMessage-ID: <{subject}@example.com>\r\nDate: Thu, 1 Jan 2026 10:00:00 +0000\r\nMIME-Version: 1.0\r\n{rest}";
    }

    private static ReadOnlySpan<byte> Trimmed(byte[] bytes) => new ReadOnlySpan<byte>(bytes).TrimEnd("\r\n"u8);

    private static byte[] Export(string pst, Scratch scratch, out ExportReport report)
    {
        string to = Path.Combine(scratch.Path, "out" + Guid.NewGuid().ToString("N"));
        report = new PstExportRunner().Run(pst, to, includeEmpty: true);
        return report.MboxFiles.Count == 0 ? [] : report.MboxFiles.Select(File.ReadAllBytes).SelectMany(b => b).ToArray();
    }

    // ---- the inside of the file, read by the letter of [MS-PST] and not with the product's reader -----------

    internal static (List<Piece> All, List<Piece> Middle) Pieces(byte[] file)
    {
        ulong U64(int at) => BinaryPrimitives.ReadUInt64LittleEndian(file.AsSpan(at));
        int U16(int at) => BinaryPrimitives.ReadUInt16LittleEndian(file.AsSpan(at));
        var all = new List<Piece>();
        var blocks = new Dictionary<ulong, Piece>();
        var nodes = new List<(uint Id, ulong Data, ulong Sub)>();
        void Page(int at, bool isBlocks)
        {
            all.Add(new(at, 496, U64(at + 504), true, at + 496));
            for (int i = 0; i < file[at + 488]; i++)
            {
                int entry = at + i * file[at + 490];
                if (file[at + 491] > 0) Page((int)U64(entry + 16), isBlocks);
                else if (isBlocks)
                {
                    int start = (int)U64(entry + 8), length = U16(entry + 16);
                    var block = new Piece(start, length, U64(entry), false, start + (length + 16 + 63) / 64 * 64 - 16);
                    blocks[block.Id & ~1UL] = block;
                    all.Add(block);
                }
                else nodes.Add(((uint)U64(entry), U64(entry + 8), U64(entry + 16)));
            }
        }
        Page((int)U64(240), true);
        Page((int)U64(224), false);

        var middle = new List<Piece>();
        void Take(ulong id, bool isSub)
        {
            if ((id & ~1UL) == 0 || !blocks.TryGetValue(id & ~1UL, out Piece? block)) return;
            middle.Add(block);
            if ((id & 2) == 0) return;   // a block with data. The others are lists of blocks (type 1) or of subnodes (type 2).
            int level = file[block.At + 1], count = U16(block.At + 2);
            for (int i = 0; i < count; i++)
                if (!isSub) Take(U64(block.At + 8 + i * 8), false);
                else if (level == 0) { Take(U64(block.At + 8 + i * 24 + 8), false); Take(U64(block.At + 8 + i * 24 + 16), true); }
                else Take(U64(block.At + 8 + i * 16 + 8), true);
        }
        // The second mail: messages have type 4, and are numbered in the order in which they were made.
        var (_, data, sub) = nodes.Where(n => (n.Id & 0x1F) == 4).OrderBy(n => n.Id).ElementAt(1);
        Take(data, false);
        Take(sub, true);
        return (all, middle);
    }

    /// <summary>Each eight bytes of the input are one change: which piece (2), where in it (2), how (1), with what (3).</summary>
    internal static byte[] Changed(byte[] good, List<Piece> pieces, ReadOnlySpan<byte> changes, bool rightChecksums)
    {
        byte[] file = [.. good];
        for (int n = 0; n < 32 && changes.Length >= 8; n++, changes = changes[8..])
        {
            Piece piece = pieces[(changes[0] | changes[1] << 8) % pieces.Count];
            if (piece.Length < 8) continue;
            bool crypt = !piece.IsPage && (piece.Id & 2) == 0;
            byte[] data = file[piece.At..(piece.At + piece.Length)];
            if (crypt) PSTEncryptionUtils.CryptPermute(data, data.Length, false);
            int where = (changes[2] | changes[3] << 8) % (data.Length - 7), value = changes[5] | changes[6] << 8;
            Span<byte> at = data.AsSpan(where);
            switch (changes[4] % 10)
            {
                case 0: at[0] = changes[5]; break;
                case 1: at[0] ^= (byte)(1 << changes[5] % 8); break;
                case 2: BinaryPrimitives.WriteUInt16LittleEndian(at, (ushort)value); break;
                case 3: BinaryPrimitives.WriteUInt32LittleEndian(at, (value % 5) switch { 0 => 0, 1 => uint.MaxValue, 2 => 0x7FFFFFFF, 3 => 0x80000000, _ => (uint)value }); break;
                case 4: BinaryPrimitives.WriteUInt32LittleEndian(at, BinaryPrimitives.ReadUInt32LittleEndian(at) + (uint)(short)value); break;
                case 5: data.AsSpan(value % (data.Length - 7), 8).CopyTo(at); break;
                case 6: at[..Math.Min(at.Length, changes[5] + 1)].Fill(changes[6]); break;
                case 7: BinaryPrimitives.WriteUInt64LittleEndian(at, (value % 4) switch { 0 => 0, 1 => ulong.MaxValue, 2 => 0x7FF0000000000000, _ => (ulong)value << 40 }); break;
                case 8: data.AsSpan(8).CopyTo(data); break;
                // The number of another block: loops, and data of the wrong kind.
                default: BinaryPrimitives.WriteUInt64LittleEndian(at, pieces[value % pieces.Count].Id); break;
            }
            if (crypt) PSTEncryptionUtils.CryptPermute(data, data.Length, true);
            data.CopyTo(file, piece.At);
            CleanTarget.Right(file, piece, rightChecksums);
        }
        return file;
    }

    /// <summary>The PST that an input stands for, to look at with other tools and with the program itself.</summary>
    internal static byte[] FileOf(byte[] data)
    {
        Base good = Bases[data[0] & 1].Value;
        return Changed(good.File, (data[0] & 2) == 0 ? good.Middle : good.All, data.AsSpan(1), (data[0] & 12) != 12);
    }

    /// <summary>The first byte says which PST, whether only the mail in the middle is damaged, and whether the checksums are put right.</summary>
    public static void Run(byte[] data)
    {
        if (data.Length < 9) return;
        Base good = Bases[data[0] & 1].Value;
        bool onlyMiddle = (data[0] & 2) == 0;
        using var scratch = new Scratch();
        string pst = scratch.File("a.pst", FileOf(data));

        byte[] exported;
        ExportReport report;
        try { exported = Export(pst, scratch, out report); }
        // Property "no exception": only a PST whose own structure is damaged may be refused, and with an error that says so.
        catch (Exception ex) when (!onlyMiddle && MimeReconstructor.IsDamage(ex)) { return; }
        if (!onlyMiddle) return;

        // Property "pst.isolation": a damaged mail costs only itself. The other two are exported byte for byte.
        ReadOnlySpan<byte> all = Trimmed(exported);
        Check(MailTargets.Exported(exported).AsSpan().StartsWith(Trimmed(good.Before)), "pst.isolation", "the first mail is not as it was", "first");
        Check(all.EndsWith(Trimmed(good.After)), "pst.isolation", "the last mail is not as it was", "last");
        // Property "pst.all": each mail is exported or named as left out.
        Check(report.MessagesExported + report.SkippedCount == good.Mails, "pst.all", $"{report.MessagesExported} exported and {report.SkippedCount} left out of {good.Mails}");
        Check(report.SkippedCount == 0 || report.ExitCode != 0, "pst.all", "a mail is left out and the run is called complete", "outcome");
    }
}
