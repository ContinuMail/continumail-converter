// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Writing;

public class AttachmentWriterTests
{
    [Fact]
    public void ByValue_attachment_round_trips_filename_and_bytes()
    {
        string path = Path.Combine(Path.GetTempPath(), $"attw-{Guid.NewGuid():N}.pst");
        PSTFile? file = null;
        try
        {
            PSTFile.CreateEmptyStore(path);                               // returns void
            try
            {
                file = new PSTFile(path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
                file.BeginSavingChanges();
                PSTFolder inbox = file.TopOfPersonalFolders.CreateChildFolder("Inbox", FolderItemTypeName.Note);
                Note note = Note.CreateNewNote(file, inbox.NodeID);
                note.Subject = "carrier";
                new AttachmentWriter().Write(file, note, new AttachmentSpec(
                    "readme.txt", "text/plain", AttachmentContent.FromBytes(new byte[] { 1, 2, 3, 4 })));
                note.SaveChanges();
                inbox.AddMessage(note);
                inbox.SaveChanges();
                file.EndSavingChanges();
            }
            finally { file?.CloseFile(); file = null; }

            try
            {
                file = new PSTFile(path, FileAccess.Read);
                PSTFolder inbox = file.TopOfPersonalFolders.FindChildFolder("Inbox");
                Note note = Note.GetNote(file, inbox.GetMessage(0).NodeID);
                AttachmentObject att = note.GetAttachmentObject(0);
                Assert.Equal("readme.txt", att.PC.GetStringProperty(PropertyID.PidTagAttachLongFilename));
                Assert.Equal(new byte[] { 1, 2, 3, 4 }, att.PC.GetBytesProperty(PropertyID.PidTagAttachData));
            }
            finally { file?.CloseFile(); file = null; }
        }
        finally { File.Delete(path); }
    }

    private const int Kept = 4 << 20, Streamed = 16 << 20;     // from here in a temporary file, from here in pieces into the PST

    private static byte[] Data(int size)
    {
        var bytes = new byte[size];
        new Random(size).NextBytes(bytes);
        return bytes;
    }

    // Writes the files into one mail and gives the data and the size that the PST has of each.
    private static List<(byte[]? Data, int? Size)> Through(AttachmentWriter writer, CancellationToken ct, params AttachmentSpec[] files)
    {
        string path = Path.Combine(Path.GetTempPath(), $"attw-{Guid.NewGuid():N}.pst");
        try
        {
            PSTFile.CreateEmptyStore(path);
            var file = new PSTFile(path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            try
            {
                file.BeginSavingChanges();
                PSTFolder inbox = file.TopOfPersonalFolders.CreateChildFolder("Inbox", FolderItemTypeName.Note);
                Note note = Note.CreateNewNote(file, inbox.NodeID);
                foreach (AttachmentSpec spec in files) writer.Write(file, note, spec, ct);
                note.SaveChanges();
                inbox.AddMessage(note);
                inbox.SaveChanges();
                file.EndSavingChanges();
            }
            finally { file.CloseFile(); }
            file = new PSTFile(path, FileAccess.Read);
            try
            {
                Note note = Note.GetNote(file, file.TopOfPersonalFolders.FindChildFolder("Inbox").GetMessage(0).NodeID);
                return Enumerable.Range(0, note.AttachmentCount).Select(i => note.GetAttachmentObject(i).PC)
                    .Select(pc => ((byte[]?)pc.GetBytesProperty(PropertyID.PidTagAttachData), pc.GetInt32Property(PropertyID.PidTagAttachSize))).ToList();
            }
            finally { file.CloseFile(); }
        }
        finally { File.Delete(path); }
    }

    private static AttachmentContent InFile(byte[] data, bool ours = true)
    {
        string path = Path.Combine(Path.GetTempPath(), $"attw-{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, data);
        return ours ? AttachmentContent.FromTempFile(path, data.Length) : AttachmentContent.FromExistingFile(path);
    }

    /// <summary>Where a file waits and how it goes into the PST must not be seen there.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3580)]      // the most that the heap holds
    [InlineData(3581)]
    [InlineData(8176)]      // one block
    [InlineData(8177)]
    [InlineData(Kept - 1)]
    [InlineData(Kept)]
    [InlineData(Kept + 1)]
    [InlineData(8 << 20)]   // streaming writes in steps of this size
    [InlineData((8 << 20) + 8177)]
    [InlineData(Streamed - 1)]
    [InlineData(Streamed)]
    [InlineData(Streamed + 1)]
    public void TheSameBytes_WhereverTheFileWaits(int size)
    {
        byte[] data = Data(size);
        var sizes = new HashSet<int?>();
        foreach (AttachmentWriter writer in new[] { new AttachmentWriter(Streamed, false), new AttachmentWriter(Streamed, true), new AttachmentWriter(1, false) })
        {
            using AttachmentContent memory = AttachmentContent.FromBytes(data), ours = InFile(data), user = InFile(data, ours: false);
            try
            {
                var read = Through(writer, default, new AttachmentSpec("a.bin", "application/x-a", memory), new("a.bin", "application/x-a", ours), new("a.bin", "application/x-a", user));
                Assert.Equal(3, read.Count);
                Assert.All(read, r => Assert.True(r.Data.AsSpan().SequenceEqual(data)));
                sizes.UnionWith(read.Select(r => r.Size));
            }
            finally { File.Delete(user.TempPath!); }
        }
        Assert.Single(sizes);
    }

    [Fact]
    public void AFileInTheText_AndOneWithoutBytes_StayWhatTheyAre()
    {
        byte[] data = Data(Kept + 5);
        using AttachmentContent picture = InFile(data), none = InFile([]);
        var read = Through(new AttachmentWriter(Streamed, false), default, new AttachmentSpec("p.png", "image/png", picture, ContentId: "p@x", IsInline: true), new("none.txt", "text/plain", none));
        Assert.True(read[0].Data.AsSpan().SequenceEqual(data));
        Assert.Empty(read[1].Data ?? []);
    }

    [Theory]
    [InlineData(Kept)]
    [InlineData(Streamed)]
    public void TheTemporaryFile_GoesWithItsContent(int size)
    {
        AttachmentContent content = InFile(Data(size));
        Through(new AttachmentWriter(Streamed, false), default, new AttachmentSpec("a.bin", "application/x-a", content));
        Assert.True(File.Exists(content.TempPath));     // the check after writing may still want it
        content.Dispose();
        Assert.False(File.Exists(content.TempPath));
    }

    [Fact]
    public void ALargeFile_StopsWhenTheUserCancels()
    {
        using AttachmentContent content = InFile(Data(Streamed));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => Through(new AttachmentWriter(Streamed, false), stop.Token, new AttachmentSpec("a.bin", "application/x-a", content)));
    }

    [Fact]
    public void ALargeFileThatLostItsEnd_IsNotWritten()
    {
        using AttachmentContent content = InFile(Data(Streamed + 10));
        using (FileStream file = File.OpenWrite(content.TempPath!)) file.SetLength(Streamed);
        Assert.Throws<EndOfStreamException>(() => Through(new AttachmentWriter(Streamed, false), default, new AttachmentSpec("a.bin", "application/x-a", content)));
    }
}
