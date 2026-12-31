// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using Mail2Pst.Cli;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Parsing.Mbox;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>A large mail waits in a temporary file on its way out of the PST. The export must not hand on what a damaged file says.</summary>
[Collection("Console output")]
public sealed class DamagedTemporaryMailTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("m2p-damaged-");
    public void Dispose() { KeptMail.OnDisk.Value = null; _folder.Delete(true); }

    private const string Damaged = "Export failed. A temporary file on this computer was damaged while it was in use. Your PST file was not changed. Check the disk that has the folder for temporary files, and try again.";
    private const string Mail = "From: anna@example.com\nTo: bo@example.org\nSubject:  odd   spaces\nDate: Tue, 5 Mar 2024 10:41:00 +0100\nMessage-ID: <x1@example.com>\nX-Odd:no space\nMIME-Version: 1.0\n" +
        "Content-Type: multipart/mixed;\n  boundary=\"b\"\n\npreamble\n--b\nContent-Type: text/plain\n\nHello  there\n--b\nContent-Type: application/pdf; name=x.pdf\nContent-Transfer-Encoding: base64\n\nAAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8gISIjJCUmJygpKissLS4v\nMDEyMzQ1Njc4OTo7PD0+Pw==\n--b--\nepilogue\n";
    private const string Around = "From: cara@example.com\nTo: bo@example.org\nSubject: around\nDate: Tue, 5 Mar 2024 10:42:00 +0100\nMessage-ID: <x2@example.com>\nMIME-Version: 1.0\nContent-Type: multipart/mixed; boundary=\"o\"\n\n" +
        "--o\nContent-Type: text/plain\n\nSee the mail\n--o\nContent-Type: message/rfc822\n\n" + Mail + "\n--o--\n";
    private const string Signed = "From: cara@example.com\nTo: bo@example.org\nSubject: signed\nDate: Tue, 5 Mar 2024 10:42:00 +0100\nMessage-ID: <x3@example.com>\nMIME-Version: 1.0\nContent-Type: multipart/mixed; boundary=list\n\n" +
        "--list\nContent-Type: multipart/signed; protocol=\"application/pgp-signature\"; micalg=pgp-sha256; boundary=\"s\"\n\n--s\nContent-Type: multipart/mixed; boundary=\"in\"\n\n--in\nContent-Type: text/plain\n\nsigned text\n--in\nContent-Type: message/rfc822\n\n" + Mail +
        "\n--in--\n\n--s\nContent-Type: application/pgp-signature; name=\"signature.asc\"\n\n-----BEGIN PGP SIGNATURE-----\nabcd\n-----END PGP SIGNATURE-----\n\n--s--\n\n--list\nContent-Type: text/plain\n\nfooter of the list\n--list--\n";

    // whole: the original. attached: the original in a mail that was changed in Outlook. inside: the original in an original.
    // signed: the original in a signed part of a mail that was changed in Outlook. made anew: with a value that only Outlook has.
    private string Pst(string kind)
    {
        string source = Path.Combine(_folder.FullName, "Inbox");
        File.WriteAllText(source, "From - Tue Mar  5 10:41:00 2024\n" + (kind is "attached" or "inside" ? Around : kind == "signed" ? Signed : Mail) + "\n", Encoding.Latin1);
        ParseResult read = Assert.Single(new MboxParser(keepOriginals: kind != "made anew").Parse(source));
        string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, [new PlannedMessage { TargetFolderPath = ["Inbox"], Message = read.Message! }], _folder.FullName, new ConversionReport()));
        if (kind is "whole" or "inside") return pst;
        var file = new PSTFile(pst, FileAccess.ReadWrite);
        try
        {
            file.BeginSavingChanges();
            Note note = Note.GetNote(file, file.TopOfPersonalFolders.FindChildFolder("Inbox").GetMessage(0).NodeID);
            if (kind == "made anew") note.PC.SetBooleanProperty((PropertyID)0x0023, true);
            else note.PC.SetStringProperty(PropertyID.PidTagSubject, "changed in Outlook");
            note.SaveChanges();
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
        return pst;
    }

    private readonly List<string> _files = [];

    /// <param name="before">Gets the temporary file with the number <paramref name="which"/>, or null to keep every mail in memory.</param>
    private (int Exit, string Message, byte[] Mbox) Export(string pst, Action<string>? before, int which = 0)
    {
        DirectoryInfo result = _folder.CreateSubdirectory("result");
        string output = Path.Combine(result.FullName, "mail");
        var text = new StringWriter();
        TextWriter original = Console.Out;
        int exit;
        _files.Clear();
        KeptMail.OnDisk.Value = before is null ? null : (100, path =>
        {
            int number;
            lock (_files) { number = _files.Count; _files.Add(path); }
            if (number == which) before(path);
        });
        Console.SetOut(text);
        try { exit = ExportCommand.Run(["--input", pst, "--output", output]); }
        finally { Console.SetOut(original); KeptMail.OnDisk.Value = null; }
        Assert.Equal(before is not null, _files.Count > which);
        Assert.DoesNotContain(_files, File.Exists);      // an open one could not be deleted
        using JsonDocument last = JsonDocument.Parse(text.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[^1]);
        byte[] mbox = [];
        if (exit == 0) mbox = File.ReadAllBytes(Path.Combine(ThunderbirdProfileWriter.MailRoot(output), "Inbox"));
        else Assert.Empty(result.EnumerateFileSystemInfos());
        result.Delete(true);
        return (exit, last.RootElement.TryGetProperty("message", out JsonElement said) ? said.GetString()! : "", mbox);
    }

    // The check of the finished files makes some of the originals again. Those do not go into the export.
    [Theory]
    [InlineData("whole", 0)]
    [InlineData("attached", 0)]
    [InlineData("inside", 0)]       // the mail inside
    [InlineData("inside", 1)]       // the mail around it
    [InlineData("signed", 0)]
    [InlineData("made anew", 0)]
    public void EveryDamage_StopsTheExport(string kind, int which)
    {
        string pst = Pst(kind);
        byte[] good = Export(pst, null).Mbox;
        long size = 0;
        var whole = Export(pst, path => size = new FileInfo(path).Length, which);
        Assert.Equal((0, ""), (whole.Exit, whole.Message));
        Assert.Equal(good, whole.Mbox);

        var missed = new List<string>();
        void Try(string what, Action<FileStream> damage)
        {
            var (exit, message, _) = Export(pst, path => { using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite); damage(file); }, which);
            if ((exit, message) != (1, Damaged)) missed.Add($"{what}: {exit} {message}");
        }
        const int Step = 37;
        for (long at = 0; at < size; at = at == size - 1 ? size : Math.Min(at + Step, size - 1))
        {
            long place = at;
            Try($"byte {at}", f => { f.Position = place; int old = f.ReadByte(); f.Position = place; f.WriteByte((byte)(old ^ 1 << (int)(place % 8))); });
        }
        Try("empty", f => f.SetLength(0));
        Try("one byte less", f => f.SetLength(size - 1));
        Try("longer", f => { f.Position = size; f.WriteByte((byte)'\n'); });
        Assert.Empty(missed);
    }

    // The file is there and can be opened, but a part of it cannot be read.
    [Theory]
    [InlineData("whole")]
    [InlineData("attached")]
    [InlineData("inside")]
    [InlineData("signed")]
    [InlineData("made anew")]
    public void AFileThatCannotBeRead_IsNoDamageOfThePst(string kind)
    {
        if (!OperatingSystem.IsWindows()) return;       // elsewhere a lock does not stop a reader
        string pst = Pst(kind);
        FileStream? other = null;
        try
        {
            var (exit, message, _) = Export(pst, path =>
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();   // the test ended above
                other = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                other.Lock(0, 50);
            });
            Assert.Equal((1, "Export failed. A temporary file could not be written or read. Your PST file was not changed. Check the folder for temporary files and try again."), (exit, message));
        }
        finally { other?.Dispose(); }
    }

    /// <summary>The file is damaged too, but that is not why the export stops.</summary>
    [Theory]
    [InlineData("cancelled")]
    [InlineData("full disk")]
    [InlineData("damaged PST")]
    public void AnErrorBeforeTheEndOfTheMail_IsTheOneThatIsSaid(string what)
    {
        Exception first = what switch
        {
            "cancelled" => new OperationCanceledException(),
            "full disk" => new IOException("full", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28),
            _ => new InvalidDataException("damaged"),
        };
        string pst = Pst("whole");
        var files = new List<string>();
        DirectoryInfo result = _folder.CreateSubdirectory("result");
        KeptMail.OnDisk.Value = (100, path => { files.Add(path); using var file = new FileStream(path, FileMode.Open); file.SetLength(file.Length - 1); });
        // The mail says nothing about being read. That is reported between its first and its last read.
        Exception? thrown = Record.Exception(() => new PstExportRunner().Run(pst, Path.Combine(result.FullName, "mail"), includeEmpty: true, onWarning: _ => throw first));
        Assert.Same(first, thrown);
        Assert.False(File.Exists(Assert.Single(files)));
        Assert.Empty(result.EnumerateFileSystemInfos());
    }

    /// <summary>Nobody has to read the mail to its end, and closing says nothing.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(200)]
    public void TheCheck_LooksAtTheWholeFile(int read)
    {
        string path = "";
        Stream Open(Action<FileStream> damage)
        {
            KeptMail.OnDisk.Value = (100, name => { path = name; using var file = new FileStream(name, FileMode.Open); damage(file); });
            SpillableMessageBuffer buffer = KeptMail.Buffer(100);
            buffer.Write(new byte[200]);
            Stream mail = KeptMail.Read(buffer);
            mail.ReadExactly(new byte[read]);
            return mail;
        }
        void Closed(Stream mail)
        {
            mail.Dispose();
            Assert.False(File.Exists(path));
            mail.Dispose();
        }

        Stream good = Open(_ => { });
        KeptMail.Check(good);
        Closed(good);

        Stream bad = Open(file => { file.Position = 199; file.WriteByte(1); });
        Assert.True(Assert.Throws<RawMessageSpillException>(() => KeptMail.Check(bad)).Damaged);
        Closed(bad);

        Closed(Open(file => { file.Position = 199; file.WriteByte(1); }));
    }
}
