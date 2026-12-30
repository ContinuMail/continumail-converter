// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing.Mime;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing.Mime;

/// <summary>The original of a mail, kept without its files, comes back byte for byte or not at all.</summary>
public class KeptSourceTests
{
    private static readonly byte[] Seal = new byte[32];

    private static byte[] Data(int size, int seed)
    {
        var bytes = new byte[size];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static string Base64(byte[] data, int line, string end) => string.Join(end, Convert.ToBase64String(data).Chunk(line).Select(c => new string(c)));

    private static string Mail(string end, params (string Encoding, string Content)[] parts) =>
        "Received: from a;" + end + "\tTue, 05 Mar 2024 10:00:00 +0100" + end + "SUBJECT:  odd   spacing " + end + "Content-Type: multipart/mixed; boundary=b" + end + end + "preamble" + end +
        string.Concat(parts.Select(p => "--b" + end + "Content-Type: application/octet-stream" + end + "Content-Transfer-Encoding: " + p.Encoding + end + end + p.Content + end)) + "--b--" + end + "epilogue" + end;

    private static KeptSource? Keep(byte[] mail, params byte[][] files)
    {
        using var stream = new MemoryStream(mail);
        var parser = new SourceParser(MimeKit.ParserOptions.Default, stream);
        using var mime = parser.Read();
        return KeptSource.Of(stream, parser.Leaves, files.Select(f => new MailAttachment { Content = AttachmentContent.FromBytes(f) }).ToList());
    }

    private static byte[]? Back(KeptSource kept, params byte[][] files)
    {
        KeptSource? read = KeptSource.Read(kept.ToBytes(Seal));
        Assert.NotNull(read);
        using var target = new MemoryStream();
        return read.WriteTo(i => i < files.Length ? new MemoryStream(files[i]) : null, target) ? target.ToArray() : null;
    }

    // The export holds one for every mail until it ends, so the bytes must not be in it. It must still find every change.
    [Fact]
    public void WhatTheCheckNeeds_HoldsNoBytes()
    {
        byte[] mail = Encoding.Latin1.GetBytes(Mail("\r\n", ("base64", Base64(Data(3000, 1), 76, "\r\n"))));
        KeptSource kept = Keep(mail)!, check = kept.ForCheck();
        Assert.True(kept.Size > 0);
        Assert.Equal(0, check.Size);
        Assert.Empty(check.Holes);
        Assert.True(check.IsIn(new MemoryStream(mail), out _));
        for (int i = 0; i < mail.Length; i += 97)
        {
            byte[] other = [.. mail];
            other[i] ^= 1;
            Assert.False(check.IsIn(new MemoryStream(other), out _));
        }
        Assert.False(check.IsIn(new MemoryStream(mail[..^1]), out _));
    }

    // The size of the pieces decides the compressed bytes. A buffer from the pool is longer than that.
    [Theory]
    [InlineData(300_000)]
    [InlineData(1_070_000)]
    public void ALongText_IsCompressedInPiecesOf80KB(int size)
    {
        var random = new Random(size);
        var text = new StringBuilder("Subject: a\r\n\r\n");
        while (text.Length < size) text.Append((char)('a' + random.Next(26)), random.Next(1, 4)).Append(random.Next(9) == 0 ? "\r\n" : " the quick brown ");
        byte[] mail = Encoding.ASCII.GetBytes(text.ToString());
        var source = new Pieces(mail);
        byte[] value = KeptSource.Of(source, [], [])!.ToBytes(Seal);
        // Each piece is read, hashed and compressed as one. Other pieces can give the same bytes by chance, so their sizes are compared too.
        Assert.Equal(mail.Chunk(81_920).Select(p => p.Length), source.Sizes);
        Assert.True(value.AsSpan().EndsWith(Compressed(81_920)));

        byte[] Compressed(int piece)
        {
            using var target = new MemoryStream();
            using (var small = new ZLibStream(target, CompressionLevel.Optimal, leaveOpen: true))
                foreach (byte[] some in mail.Chunk(piece)) small.Write(some);
            return target.ToArray();
        }
    }

    /// <summary>A mail that remembers how much was read at a time since the last change of place.</summary>
    private sealed class Pieces(byte[] mail) : MemoryStream
    {
        private int _at;
        internal List<int> Sizes { get; } = [];
        public override long Length => mail.Length;
        public override long Position { get => _at; set { _at = (int)value; Sizes.Clear(); } }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            int size = Math.Min(buffer.Length, mail.Length - _at);
            mail.AsSpan(_at, size).CopyTo(buffer);
            _at += size;
            if (size > 0) Sizes.Add(size);
            return size;
        }
    }

    // The buffers are used again, and can hold the bytes of the mail before.
    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    public void TheMailBefore_ChangesNothing(string end)
    {
        byte[] file = Data(400, 1), text = Encoding.ASCII.GetBytes($"one{end}two{end}{new string('x', 300)}"), large = Data(300_000, 2);
        byte[] small = Encoding.Latin1.GetBytes(Mail(end, ("base64", Base64(file, 76, end)), ("7bit", Encoding.ASCII.GetString(text)), ("base64", Convert.ToBase64String(file))));
        byte[] value = Keep(small, file, text, file)!.ToBytes(Seal);
        byte[] big = Encoding.Latin1.GetBytes(Mail(end, ("base64", Base64(large, 76, end))));
        Assert.Equal(big, Back(Keep(big, large)!, large));
        KeptSource again = Keep(small, file, text, file)!;
        Assert.Equal(3, again.Holes.Count);
        Assert.Equal(value, again.ToBytes(Seal));
        Assert.Equal(small, Back(again, file, text, file));
    }

    public static TheoryData<string, int, int> Shapes()
    {
        var all = new TheoryData<string, int, int>();
        foreach (string end in new[] { "\r\n", "\n" })
            foreach (int line in new[] { 76, 72, 64, 60, 100_000 })
                foreach (int size in new[] { 300, 570, 5700, 100_001 }) all.Add(end, line, size);
        return all;
    }

    // A few bytes of zlib can stand for terabytes. Nothing that long was ever imported.
    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void AValueThatClaimsMoreThanAnImportTakes_IsNotRead(int more, bool read)
    {
        using var target = new MemoryStream();
        using (var writer = new BinaryWriter(target, Encoding.ASCII, leaveOpen: true))
        {
            writer.Write("CMK2"u8);
            writer.Write(new byte[32 + 8 + 32]);
            writer.Write7BitEncodedInt64(Mail2Pst.Core.Parsing.MboxParser.DefaultMaxMessageBytes + more);
            writer.Write7BitEncodedInt64(0);
            writer.Write7BitEncodedInt(0);
        }
        byte[] value = target.ToArray();
        System.Security.Cryptography.SHA256.HashData([.. value.AsSpan(4, 32), .. value.AsSpan(44)]).AsSpan(0, 8).CopyTo(value.AsSpan(36));
        Assert.Equal(read, KeptSource.Read(value) is not null);
    }

    // Files that are not in the mail as they are stay in the search for each of the others.
    [Fact]
    public void AMailWithThousandsOfFiles_IsNotSearchedForEach()
    {
        byte[][] files = [.. Enumerable.Range(0, 3000).Select(i => Encoding.ASCII.GetBytes($"Same start of every file, long enough to be the same {i} = {new string('x', 300)}"))];
        byte[] mail = Encoding.ASCII.GetBytes(Mail("\r\n", [.. files.Select((f, i) => i % 3 == 0 ? ("base64", Base64(f, 76, "\r\n")) : ("quoted-printable", Encoding.ASCII.GetString(f).Replace("=", "=3D")))]));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        KeptSource kept = Keep(mail, files)!;
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(6), clock.Elapsed.ToString());
        Assert.Equal(1000, kept.Holes.Count);
        Assert.Equal(mail, Back(kept, files));
    }

    [Theory, MemberData(nameof(Shapes))]
    public void AFileInBase64_IsStoredOnce(string end, int line, int size)
    {
        byte[] file = Data(size, 1), mail = Encoding.Latin1.GetBytes(Mail(end, ("base64", Base64(file, line, end))));
        KeptSource kept = Keep(mail, file)!;
        Assert.Single(kept.Holes);
        Assert.True(kept.ToBytes(Seal).Length < 600);
        Assert.Equal(mail, Back(kept, file));
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    public void ThreeFilesWithOneNameAndSize_KeepTheirPlaces(string end)
    {
        byte[][] files = [Data(3000, 1), Data(3000, 2), Data(3000, 3)];
        byte[] mail = Encoding.Latin1.GetBytes(Mail(end, files.Select(f => ("base64", Base64(f, 76, end))).ToArray()));
        KeptSource kept = Keep(mail, files)!;
        Assert.Equal([0, 1, 2], kept.Holes.Select(h => h.File));
        Assert.Equal(mail, Back(kept, files));
        // Another order in the PST is found by the content.
        Assert.Equal(mail, Back(Keep(mail, files[2], files[0], files[1])!, files[2], files[0], files[1]));
        // Exchanged afterwards: not the original any more.
        Assert.Null(Back(kept, files[1], files[0], files[2]));
        Assert.Null(Back(kept, files[0], files[1]));
    }

    [Theory]
    [InlineData("odd")]         // lines that no length makes
    [InlineData("space")]       // white space behind a line
    [InlineData("tail")]        // something after the padding
    [InlineData("mixed")]       // two kinds of line ends
    public void OddBase64_IsKeptAsItIs(string kind)
    {
        byte[] file = Data(3000, 4);
        string text = kind switch
        {
            "odd" => Base64(file, 75, "\r\n"),
            "space" => Base64(file, 76, " \r\n"),
            "tail" => Base64(file, 76, "\r\n") + "\r\nnot base64 at all!",
            _ => Base64(file[..1500], 76, "\r\n") + "\n" + Base64(file[1500..], 76, "\r\n"),
        };
        byte[] mail = Encoding.Latin1.GetBytes(Mail("\r\n", ("base64", text)));
        Assert.Equal(mail, Back(Keep(mail, file)!, file));
    }

    [Theory]
    [InlineData("\r\n", "\r\n")]
    [InlineData("\n", "\n")]
    [InlineData("\n", "\r\n")]      // the file was stored with other line ends
    public void AFileAsItIs_IsStoredOnce(string inMail, string inFile)
    {
        string lines = string.Concat(Enumerable.Range(0, 400).Select(i => $"line {i * 7919 % 1000}\n"));
        byte[] mail = Encoding.Latin1.GetBytes(Mail(inMail, ("8bit", lines.Replace("\n", inMail)))), file = Encoding.Latin1.GetBytes(lines.Replace("\n", inFile));
        KeptSource kept = Keep(mail, file)!;
        Assert.Single(kept.Holes);
        Assert.Equal(mail, Back(kept, file));
    }

    [Fact]
    public void FilesInAnAttachedMail_AreFound()
    {
        byte[] file = Data(4000, 5);
        string inner = Mail("\r\n", ("base64", Base64(file, 76, "\r\n"))).Replace("boundary=b", "boundary=c").Replace("--b", "--c");
        byte[] mail = Encoding.Latin1.GetBytes("Content-Type: multipart/mixed; boundary=b\r\n\r\n--b\r\nContent-Type: message/rfc822\r\n\r\n" + inner + "\r\n--b--\r\n");
        KeptSource kept = Keep(mail, file)!;
        Assert.Single(kept.Holes);
        Assert.Equal(mail, Back(kept, file));
    }

    [Fact]
    public void StateOfTheMailbox_IsNotPartOfTheMail()
    {
        string state = "X-Mozilla-Status: 0001\r\nX-Mozilla-Status2: 00000000\r\nX-Mozilla-Keys:   \r\n",
            rest = "Subject: x\r\nX-Mozilla-Draft-Info: internal\r\nX-Mozilla-Statusx: 1\r\n\r\nX-Mozilla-Status: 0001 in the text\r\n";
        foreach (string mail in new[] { state + rest, "From-Odd: 1\r\n" + state.Replace("   \r\n", " a\r\n b\r\n") + rest })
            Assert.Equal(mail[..mail.IndexOf("X-Mozilla-Status:")] + rest, Encoding.Latin1.GetString(Back(Keep(Encoding.Latin1.GetBytes(mail))!)!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\r\n")]
    [InlineData("no header at all")]
    [InlineData("Subject: only a header")]
    [InlineData("Subject: x\n\n\0\u0001\u00ff\r\r\n\n\r\n")]
    public void SmallAndOddMail_ComesBack(string mail)
    {
        byte[] bytes = Encoding.Latin1.GetBytes(mail);
        using var stream = new MemoryStream(bytes);
        Assert.Equal(bytes, Back(KeptSource.Of(stream, [], [])!));
    }

    [Fact]
    public void ADamagedNote_GivesNothing()
    {
        byte[] file = Data(3000, 6), mail = Encoding.Latin1.GetBytes(Mail("\r\n", ("base64", Base64(file, 76, "\r\n")))), note = Keep(mail, file)!.ToBytes(Seal);
        var random = new Random(7);
        for (int i = 0; i < note.Length; i++)
        {
            byte[] bad = (byte[])note.Clone();
            bad[i] ^= (byte)random.Next(1, 256);
            if (KeptSource.Read(bad) is not { } read) continue;
            using var target = new MemoryStream();
            if (read.WriteTo(_ => new MemoryStream(file), target)) Assert.Equal(mail, target.ToArray());
            Assert.True(target.Length <= mail.Length + (1 << 20));
            KeptSource.Read(note[..i])?.WriteTo(_ => new MemoryStream(file), Stream.Null);
        }
        Assert.Null(KeptSource.Read([]));
        Assert.Null(KeptSource.Read(null));
    }
}
