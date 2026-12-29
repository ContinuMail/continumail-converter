// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.IO;
using System.Linq;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Vendor;

/// <summary>What a reader asks for again in a file that is only read. The answer stays the same, only the work is done once.</summary>
public class ReadOnceTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"m2p-once-{Guid.NewGuid():N}.pst");
    private PSTFile? _file;

    public void Dispose() { _file?.CloseFile(); File.Delete(_path); }

    // One mail in a file that is only read then.
    private MessageObject Stored(int recipients, params (PropertyID Id, string Text)[] texts)
    {
        PSTFile.CreateEmptyStore(_path);
        var file = new PSTFile(_path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        NodeID id;
        try
        {
            file.BeginSavingChanges();
            Note note = Note.CreateNewNote(file, file.TopOfPersonalFolders.NodeID);
            note.AddRecipients(Enumerable.Range(0, recipients).Select(i => new MessageRecipient($"Person {i}", $"p{i}@example.com", false)).ToList());
            foreach ((PropertyID key, string text) in texts) note.PC.SetStringProperty(key, text);
            note.SaveChanges();
            id = note.NodeID;
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
        _file = new PSTFile(_path, FileAccess.Read);
        return _file.GetMessage(id);
    }

    private static long Each(Action work)
    {
        work();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 50; i++) work();
        return (GC.GetAllocatedBytesForCurrentThread() - before) / 50;
    }

    [Fact]
    public void A_table_that_is_not_there_is_looked_up_once()
    {
        MessageObject mail = Stored(0, (PropertyID.PidTagBody, new string('b', 9000)));
        Assert.NotNull(mail.SubnodeBTree);
        Assert.Equal((0, 0), (mail.RecipientCount, mail.AttachmentCount));
        long each = Each(() => _ = mail.RecipientCount + mail.AttachmentCount);
        Assert.Equal((0, 0), (mail.RecipientCount, mail.AttachmentCount));
        Assert.Null(mail.GetRecipient(0));
        Assert.True(each == 0, $"{each} bytes for each question");
    }
}
