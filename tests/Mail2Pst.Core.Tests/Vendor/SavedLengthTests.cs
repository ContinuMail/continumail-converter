// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.IO;
using System.Linq;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Vendor;

/// <summary>The size of a mail counts all that lies below it. It must be what is in the blocks.</summary>
public class SavedLengthTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"m2p-length-{Guid.NewGuid():N}.pst");
    private readonly PSTFile _file;

    public SavedLengthTests()
    {
        PSTFile.CreateEmptyStore(_path);
        _file = new PSTFile(_path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        _file.BeginSavingChanges();
    }

    public void Dispose() { _file.CloseFile(); File.Delete(_path); }

    // One block, a full one, two, a list of blocks and a list of lists; with a few recipients and with a node for their rows.
    [Theory]
    [InlineData(0, 1)]
    [InlineData(2_000, 3)]
    [InlineData(4_088, 3)]
    [InlineData(4_089, 60)]
    [InlineData(300_000, 400)]
    [InlineData(4_500_000, 1)]
    public void The_size_of_a_mail_is_the_length_of_its_blocks(int letters, int recipients)
    {
        Note note = Note.CreateNewNote(_file, _file.TopOfPersonalFolders.NodeID);
        note.AddRecipients(Enumerable.Range(0, recipients).Select(i => new MessageRecipient($"Person {i}", $"p{i}@example.com", false)).ToList());
        note.PC.SetStringProperty(PropertyID.PidTagBody, new string('x', letters));
        note.SaveChanges();
        int read = note.SubnodeBTree.GetDataLengthOfAllSubnodes();
        if (letters > 2_000) Assert.True(read > 2 * letters);
        Assert.Equal(note.DataTree.TotalDataLength + read, note.PC.GetInt32Property(PropertyID.PidTagMessageSize));
    }

    // The attached mail has a list of its own below it, and so has the attachment that holds it.
    [Fact]
    public void The_size_of_a_mail_counts_what_lies_below_a_mail_in_it()
    {
        Note note = Note.CreateNewNote(_file, _file.TopOfPersonalFolders.NodeID);
        note.CreateSubnodeBTreeIfNotExist();
        AttachmentObject held = AttachmentObject.CreateNewAttachmentObject(_file, note.SubnodeBTree);
        held.PC.SetInt32Property(PropertyID.PidTagAttachMethod, (int)AttachMethod.EmbeddedMessage);
        Note inner = Note.CreateAttachedNote(_file, held);
        inner.PC.SetStringProperty(PropertyID.PidTagBody, new string('x', 3_000));
        inner.SaveChanges();
        held.StoreMessage(inner);
        held.SaveChanges(note.SubnodeBTree);
        note.AddAttachment(held);
        note.SaveChanges();
        int read = note.SubnodeBTree.GetDataLengthOfAllSubnodes();
        Assert.True(read > 6_000, $"{read} bytes");
        Assert.Equal(note.DataTree.TotalDataLength + read, note.PC.GetInt32Property(PropertyID.PidTagMessageSize));
    }
}
