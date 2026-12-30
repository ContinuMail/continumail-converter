// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Mail2Pst.Cli;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Reverse.Items;
using Mail2Pst.Core.Writing;
using Microsoft.Data.Sqlite;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>SQLite writes the address books and has errors of its own kind. They come from the disk, and the PST is not to blame.</summary>
[Collection("Console output")]
public sealed class AddressBookErrorTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("m2p-book-");
    public void Dispose() { AddressBookWriter.AtStart.Value = null; _folder.Delete(true); }

    private const string Full = "PRAGMA max_page_count = 2", Closed = "PRAGMA query_only = 1";
    private const string Check = " A temporary file could not be written or read. Your PST file was not changed. Check the folder for temporary files and try again.";

    private const string FullText = "Export failed. A temporary file could not be written, because the disk with the folder for temporary files is full. Your PST file was not changed. Free some space there and try again.";

    private (int Exit, string Outcome, string Message) Export(string pst, string? atStart)
    {
        var text = new StringWriter();
        TextWriter original = Console.Out;
        int exit;
        AddressBookWriter.AtStart.Value = atStart;
        Console.SetOut(text);
        try { exit = ExportCommand.Run(["--input", pst, "--output", Path.Combine(_folder.FullName, "result", "mail")]); }
        finally { Console.SetOut(original); AddressBookWriter.AtStart.Value = null; }
        using JsonDocument last = JsonDocument.Parse(text.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[^1]);
        string Of(string name) => last.RootElement.TryGetProperty(name, out JsonElement value) ? value.GetString()! : "";
        return (exit, Of("outcome"), Of("message"));
    }

    private bool NothingLeft => !_folder.CreateSubdirectory("result").EnumerateFileSystemInfos().Any();

    [Theory]
    [InlineData(Full, "Export failed. The disk is full.")]
    [InlineData(Closed, "Export failed. The address book could not be written. Your PST file was not changed. Check the folder for the result and try again.")]
    public void ABookThatCannotBeWritten_IsNoDamageOfThePst(string error, string text)
    {
        string pst = Path.Combine(_folder.FullName, "a.pst");
        PSTFile.CreateEmptyStore(pst);
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        file.BeginSavingChanges();
        PSTFolder people = file.TopOfPersonalFolders.CreateChildFolder("People", FolderItemTypeName.Contact);
        new ContactWriter().WriteContact(file, people, new ContactRecord { DisplayName = "Jane" });
        people.SaveChanges();
        file.EndSavingChanges();
        file.CloseFile();

        Assert.Equal((1, "", text), Export(pst, error));
        Assert.True(NothingLeft);
        Assert.Equal((0, "complete", ""), Export(pst, null));
    }

    // The mail has a contact that is whole. In the other case it has one more, whose bytes are not in the PST.
    private string MailWithContact(bool damaged, string kind = "IPM.Contact")
    {
        string pst = Path.Combine(_folder.FullName, "m.pst");
        OddAttachmentTests.WriteMail(pst, (file, note) =>
        {
            AttachmentObject at = AttachmentObject.CreateNewAttachmentObject(file, note.SubnodeBTree);
            at.PC.SetInt32Property(PropertyID.PidTagAttachMethod, (int)AttachMethod.EmbeddedMessage);
            at.PC.SetStringProperty(PropertyID.PidTagDisplayName, "Jane");
            Note jane = Note.CreateAttachedNote(file, at);
            jane.PC.SetStringProperty(PropertyID.PidTagMessageClass, kind);
            if (kind == "IPM.Appointment")
            {
                jane.PC.SetDateTimeProperty(PropertyNames.PidLidAppointmentStartWhole, new DateTime(2027, 3, 1, 9, 0, 0, DateTimeKind.Utc));
                jane.PC.SetDateTimeProperty(PropertyNames.PidLidAppointmentEndWhole, new DateTime(2027, 3, 1, 10, 0, 0, DateTimeKind.Utc));
            }
            jane.PC.SetStringProperty(PropertyID.PidTagSubject, "Jane");
            jane.PC.SetStringProperty(PropertyID.PidTagDisplayName, "Jane");
            jane.SaveChanges();
            at.StoreMessage(jane);
            at.SaveChanges(note.SubnodeBTree);
            note.AddAttachment(at);
            if (!damaged) return;
            AttachmentObject bad = AttachmentObject.CreateNewAttachmentObject(file, note.SubnodeBTree);
            bad.PC.SetInt32Property(PropertyID.PidTagAttachMethod, (int)AttachMethod.EmbeddedMessage);
            bad.PC.SetStringProperty(PropertyID.PidTagDisplayName, "Bo");
            bad.PC.SetObjectProperty(PropertyID.PidTagAttachData, file.Header.AllocateNextNodeID(NodeTypeName.NID_TYPE_NORMAL_MESSAGE), 100);
            bad.SaveChanges(note.SubnodeBTree);
            note.AddAttachment(bad);
        });
        return pst;
    }

    [Theory]
    [InlineData(Full, false, FullText)]
    [InlineData(Full, true, FullText)]
    [InlineData(Closed, false, "Export failed." + Check)]
    public void AnAttachedContactThatCannotBeWritten_StopsTheExport(string error, bool damaged, string text)
    {
        string pst = MailWithContact(damaged);
        Assert.Equal((1, "", text), Export(pst, error));
        Assert.True(NothingLeft);
    }

    public static TheoryData<string, Exception, string> Closings => new()
    {
        { "IPM.Appointment", new IOException("full", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28), FullText },
        { "IPM.Task", new IOException("full", OperatingSystem.IsWindows() ? unchecked((int)0x80070070) : 28), FullText },
        { "IPM.Contact", new UnauthorizedAccessException(), "Export failed." + Check },
        { "IPM.Task", new UnauthorizedAccessException(), "Export failed." + Check },
    };

    [Theory]
    [MemberData(nameof(Closings), DisableDiscoveryEnumeration = true)]
    public void AnAttachedItemThatCannotBeWritten_StopsTheExport(string kind, Exception error, string text)
    {
        string pst = MailWithContact(damaged: false, kind);
        AttachedItem.BeforeWriting.Value = () => throw error;
        try { Assert.Equal((1, "", text), Export(pst, null)); }
        finally { AttachedItem.BeforeWriting.Value = null; }
        Assert.True(NothingLeft);
        Assert.Equal(0, Export(pst, null).Exit);
    }

    // The PST lies on a disk too, and an error while reading it is none of the temporary file.
    [Fact]
    public void AnotherErrorInAnAttachedItem_StaysWhatItIs()
    {
        string pst = MailWithContact(damaged: false, "IPM.Task");
        AttachedItem.BeforeWriting.Value = () => throw new IOException("device", 7);
        try { Assert.DoesNotContain("temporary", Export(pst, null).Message, StringComparison.Ordinal); }
        finally { AttachedItem.BeforeWriting.Value = null; }
    }

    [Fact]
    public void ADamagedContactInAMail_IsLeftOutAndSaid()
    {
        ExportReport report = new PstExportRunner().Run(MailWithContact(damaged: true), Path.Combine(_folder.FullName, "result", "mail"), false);
        Assert.Equal("embedded-message-omitted", Assert.Single(report.Issues).Code);
        Assert.Contains("Jane.vcf", File.ReadAllText(Assert.Single(report.MboxFiles)), StringComparison.Ordinal);
    }

    [Fact]
    public void AFolderThatIsNotThere_IsNoDamageOfThePst()
    {
        var error = Assert.ThrowsAny<IOException>(() => AddressBookWriter.Write(Path.Combine(_folder.FullName, "gone", "abook.sqlite"), []));
        Assert.False(MimeReconstructor.IsDamage(error));
        Assert.Equal("Export failed. The address book could not be written. Your PST file was not changed. Check the folder for the result and try again.", UserMessage.AboutPst(error, UserMessage.ForError(error, "Export failed.")));
    }

    // Two lists with one ID are a mistake of ours and not of the disk.
    [Fact]
    public void AnotherErrorOfSqlite_StaysWhatItIs()
    {
        AddressBookWriter.AtStart.Value = "CREATE TABLE lists (uid TEXT)";
        Assert.Throws<SqliteException>(() => AddressBookWriter.Write(Path.Combine(_folder.FullName, "abook.sqlite"), []));
    }
}
