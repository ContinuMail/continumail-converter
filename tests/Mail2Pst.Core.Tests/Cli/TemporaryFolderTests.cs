// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Cli;

/// <summary>A large mail waits in a temporary file. When that cannot be written, the program stops and says so. It must not
/// blame the PST, and not give another mail than the one that it could have given.</summary>
public sealed class TemporaryFolderTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("mail2pst-temp-");
    public void Dispose() => _folder.Delete(true);

    // Over 16 MB in the file, and over 4 MB for a mail that is made anew.
    private static readonly string Data = string.Concat(Convert.ToBase64String(Enumerable.Range(0, 13_000_000).Select(i => (byte)(i * 31 % 251)).ToArray()).Chunk(72).Select(c => new string(c) + "\n"));
    private static readonly string Mail = "From: \"Example, Anna\" <anna@example.com>\nTo: bo@example.org\nSubject:  odd   spaces\nDate: Tue, 5 Mar 2024 10:41:00 +0100\nMessage-ID: <x1@example.com>\nX-Odd:no space\nMIME-Version: 1.0\n" +
        $"Content-Type: multipart/mixed;\n  boundary=\"b\"\n\npreamble\n--b\nContent-Type: text/plain\n\nHello\n--b\nContent-Type: application/pdf; name=x.pdf\nContent-Transfer-Encoding: base64\n\n{Data}--b--\nepilogue\n";
    private static readonly string Around = "From: cara@example.com\nTo: bo@example.org\nSubject: around\nDate: Tue, 5 Mar 2024 10:42:00 +0100\nMessage-ID: <x2@example.com>\nMIME-Version: 1.0\nContent-Type: multipart/mixed; boundary=\"o\"\n\n" +
        $"--o\nContent-Type: text/plain\n\nSee the mail\n--o\nContent-Type: message/rfc822\n\n{Mail}\n--o--\n";

    private string Mbox(string mail)
    {
        string path = Path.Combine(_folder.FullName, "Inbox");
        File.WriteAllText(path, "From - Tue Mar  5 10:41:00 2024\n" + mail + "\n", Encoding.Latin1);
        return path;
    }

    private string Pst(string kind)
    {
        ParseResult read = Assert.Single(new MboxParser(keepOriginals: kind != "made anew").Parse(Mbox(kind == "attached" ? Around : Mail)));
        string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, [new PlannedMessage { TargetFolderPath = ["Inbox"], Message = read.Message! }], _folder.FullName, new ConversionReport()));
        if (kind == "whole") return pst;
        var file = new PSTFile(pst, FileAccess.ReadWrite);
        try
        {
            file.BeginSavingChanges();
            Note note = Note.GetNote(file, file.TopOfPersonalFolders.FindChildFolder("Inbox").GetMessage(0).NodeID);
            // Only Outlook has the request for a delivery receipt, so the export writes it into a field and needs the finished mail for that.
            if (kind == "made anew") note.PC.SetBooleanProperty((PropertyID)0x0023, true);
            else note.PC.SetStringProperty(PropertyID.PidTagSubject, "changed in Outlook");
            note.SaveChanges();
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
        return pst;
    }

    [Theory]
    [InlineData("whole")]
    [InlineData("attached")]       // to a mail that was changed in Outlook
    [InlineData("made anew")]
    public async Task AnExportThatCannotWriteThere_StopsAndCanBeRunAgain(string kind)
    {
        string pst = Pst(kind);
        byte[] before = File.ReadAllBytes(pst);
        DirectoryInfo result = _folder.CreateSubdirectory("result");
        string[] args = ["export", "--input", pst, "--output", Path.Combine(result.FullName, "mail")];

        var (exit, events, error) = await ExportCommandE2ETests.RunCliAsync(new DirectoryInfo(Path.Combine(_folder.FullName, "gone")), args);
        const string text = "Export failed. A temporary file could not be written or read. Your PST file was not changed. Check the folder for temporary files and try again.";
        Assert.Equal((1, text), (exit, error.Trim()));
        Assert.Equal(text, ExportCommandE2ETests.Events(events)[^1].GetProperty("message").GetString());
        Assert.Empty(result.EnumerateFileSystemInfos());
        Assert.True(before.AsSpan().SequenceEqual(File.ReadAllBytes(pst)));

        DirectoryInfo temporary = _folder.CreateSubdirectory("temporary");
        (exit, events, _) = await ExportCommandE2ETests.RunCliAsync(temporary, args);
        Assert.Equal((0, "complete"), (exit, ExportCommandE2ETests.Events(events)[^1].GetProperty("outcome").GetString()));
        Assert.Empty(temporary.EnumerateFiles("mail2pst-*"));
        string mbox = File.ReadAllText(Path.Combine(ThunderbirdProfileWriter.MailRoot(args[^1]), "Inbox"), Encoding.Latin1);
        if (kind == "made anew") Assert.Contains("X-ContinuMail-Outlook-Values:", mbox, StringComparison.Ordinal);
        else Assert.True((kind == "whole" ? mbox : mbox.Replace("\r\n", "\n")).Contains(Mail, StringComparison.Ordinal), "This is not the original.");
    }

    [Fact]
    public async Task AConversionThatCannotWriteThere_StopsAndCanBeRunAgain()
    {
        string source = Mbox(Mail), config = Path.Combine(_folder.FullName, "config.json");
        byte[] before = File.ReadAllBytes(source);
        File.WriteAllText(config, System.Text.Json.JsonSerializer.Serialize(new { outputs = new[] { new { name = "A", sources = new[] { new { type = "mbox", path = source } } } } }));
        DirectoryInfo result = _folder.CreateSubdirectory("result");
        string[] args = ["convert", "--config", config, "--output", result.FullName];

        var (exit, _, error) = await ExportCommandE2ETests.RunCliAsync(new DirectoryInfo(Path.Combine(_folder.FullName, "gone")), args);
        Assert.Equal((1, "Conversion failed. A temporary file could not be written or read. Your mail files were not changed. Check the folder for temporary files and try again."), (exit, error.Trim()));
        Assert.Empty(result.EnumerateFileSystemInfos());
        Assert.True(before.AsSpan().SequenceEqual(File.ReadAllBytes(source)));

        DirectoryInfo temporary = _folder.CreateSubdirectory("temporary");
        (exit, _, _) = await ExportCommandE2ETests.RunCliAsync(temporary, args);
        Assert.Equal(0, exit);
        Assert.Single(result.EnumerateFiles("*.pst"));
        Assert.Empty(temporary.EnumerateFiles("mail2pst-*"));
    }

    // The app always scans with --keep-going. That is for a mailbox that cannot be read, and this one can.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AScanThatCannotWriteThere_StopsAndCanBeRunAgain(bool keepGoing)
    {
        string large = Mbox(Mail), small = Path.Combine(_folder.FullName, "Small"), gone = Path.Combine(_folder.FullName, "no mailbox");
        byte[] before = File.ReadAllBytes(large);
        File.WriteAllText(small, "From - Tue Mar  5 10:41:00 2024\nFrom: bo@example.org\nSubject: small\n\nHello\n");
        // The mailbox that is not there comes first, so its error is met before the other.
        string[] args = keepGoing ? ["scan", "--input", gone, "--input", small, "--input", large, "--keep-going"] : ["scan", "--input", small, "--input", large];

        var (exit, output, error) = await ExportCommandE2ETests.RunCliAsync(new DirectoryInfo(Path.Combine(_folder.FullName, "gone")), args);
        Assert.Equal((1, "The scan failed. A temporary file could not be written or read. Your mail files were not changed. Check the folder for temporary files and try again.", ""), (exit, error.Trim(), output));

        DirectoryInfo temporary = _folder.CreateSubdirectory("temporary");
        (exit, output, _) = await ExportCommandE2ETests.RunCliAsync(temporary, args);
        Assert.Equal(0, exit);
        using var read = System.Text.Json.JsonDocument.Parse(output);
        Assert.Equal(keepGoing ? [(true, 0), (false, 1), (false, 1)] : [(false, 1), (false, 1)],
            read.RootElement.GetProperty("sources").EnumerateArray().Select(s => (s.GetProperty("failed").GetBoolean(), s.GetProperty("messages").GetInt32())));
        Assert.Empty(temporary.EnumerateFiles("mail2pst-*"));
        Assert.True(before.AsSpan().SequenceEqual(File.ReadAllBytes(large)));
    }

    // One mailbox is held by another program, so its error comes from reading it, as the error of the temporary file does.
    [Fact]
    public async Task AMailboxThatCannotBeRead_OnlyCountsForItself()
    {
        string large = Mbox(Mail), held = Path.Combine(_folder.FullName, "Held");
        File.WriteAllText(held, "From - Tue Mar  5 10:41:00 2024\nFrom: bo@example.org\nSubject: small\n\nHello\n");
        string[] args = ["scan", "--input", held, "--input", large, "--keep-going"];
        using var other = new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var (exit, output, _) = await ExportCommandE2ETests.RunCliAsync(_folder.CreateSubdirectory("temporary"), args);
        Assert.Equal(0, exit);
        using var read = System.Text.Json.JsonDocument.Parse(output);
        Assert.Equal([(true, 0), (false, 1)], read.RootElement.GetProperty("sources").EnumerateArray().Select(s => (s.GetProperty("failed").GetBoolean(), s.GetProperty("messages").GetInt32())));

        string error;
        (exit, output, error) = await ExportCommandE2ETests.RunCliAsync(new DirectoryInfo(Path.Combine(_folder.FullName, "gone")), args);
        Assert.Equal((1, ""), (exit, output));
        Assert.StartsWith("The scan failed. A temporary file ", error, StringComparison.Ordinal);
    }

    // An item attached to a mail gets a folder of its own there. A healthy one must not be left out as damaged.
    [SkippableTheory]
    [InlineData("IPM.Contact", "text/vcard", true)]
    [InlineData("IPM.Contact", "text/vcard", false)]
    [InlineData("IPM.Appointment", "text/calendar", true)]
    [InlineData("IPM.Appointment", "text/calendar", false)]
    [InlineData("IPM.Task", "text/calendar", true)]
    [InlineData("IPM.Task", "text/calendar", false)]
    public async Task AnAttachedItemWithoutAFolderThere_StopsAndCanBeRunAgain(string kind, string type, bool refused)
    {
        string pst = PstWithItem(kind);
        byte[] before = File.ReadAllBytes(pst);
        DirectoryInfo result = _folder.CreateSubdirectory("result");
        string[] args = ["export", "--input", pst, "--output", Path.Combine(result.FullName, "mail")];
        string place = Path.Combine(_folder.FullName, "no folders");

        int exit; string error, events;
        if (refused)
        {
            Directory.CreateDirectory(place);
            Writing.DestinationTests.Close(place, true);
            try
            {
                // An administrator can have rights that go before this, and then there is nothing to see.
                Skip.If(CanMakeFolder(place), "This user may make a folder everywhere.");
                (exit, _, error) = await ExportCommandE2ETests.RunCliAsync(new DirectoryInfo(place), args);
            }
            finally { Writing.DestinationTests.Close(place, false); }
        }
        else
        {
            File.WriteAllText(place, "a file has the name");
            (exit, _, error) = await ExportCommandE2ETests.RunCliAsync(new DirectoryInfo(place), args);
        }
        Assert.Equal((1, "Export failed. A temporary file could not be written or read. Your PST file was not changed. Check the folder for temporary files and try again."), (exit, error.Trim()));
        Assert.Empty(result.EnumerateFileSystemInfos());
        Assert.True(before.AsSpan().SequenceEqual(File.ReadAllBytes(pst)));

        DirectoryInfo temporary = _folder.CreateSubdirectory("temporary");
        (exit, events, _) = await ExportCommandE2ETests.RunCliAsync(temporary, args);
        Assert.Equal(0, exit);
        Assert.DoesNotContain("embedded-message-omitted", events, StringComparison.Ordinal);
        Assert.Empty(temporary.EnumerateDirectories("cm-item-*"));
        Assert.Contains("Content-Type: " + type, File.ReadAllText(Path.Combine(ThunderbirdProfileWriter.MailRoot(args[^1]), "Inbox"), Encoding.Latin1), StringComparison.Ordinal);
    }

    private static bool CanMakeFolder(string place)
    {
        try { Directory.Delete(Directory.CreateDirectory(Path.Combine(place, "try")).FullName); return true; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private string PstWithItem(string kind)
    {
        ParseResult read = Assert.Single(new MboxParser().Parse(Mbox("From: anna@example.com\nSubject: small\n\nHello\n")));
        string pst = Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, [new PlannedMessage { TargetFolderPath = ["Inbox"], Message = read.Message! }], _folder.FullName, new ConversionReport()));
        var file = new PSTFile(pst, FileAccess.ReadWrite);
        try
        {
            file.BeginSavingChanges();
            Note note = Note.GetNote(file, file.TopOfPersonalFolders.FindChildFolder("Inbox").GetMessage(0).NodeID);
            note.CreateSubnodeBTreeIfNotExist();
            AttachmentObject at = AttachmentObject.CreateNewAttachmentObject(file, note.SubnodeBTree);
            at.PC.SetInt32Property(PropertyID.PidTagAttachMethod, (int)AttachMethod.EmbeddedMessage);
            at.PC.SetStringProperty(PropertyID.PidTagDisplayName, "The plan");
            Note item = Note.CreateAttachedNote(file, at);
            item.PC.SetStringProperty(PropertyID.PidTagMessageClass, kind);
            item.PC.SetStringProperty(PropertyID.PidTagSubject, "The plan");
            if (kind == "IPM.Contact") item.PC.SetStringProperty(PropertyID.PidTagDisplayName, "The plan");
            if (kind == "IPM.Appointment")
                foreach (var (name, hour) in new[] { (PropertyLongID.PidLidAppointmentStartWhole, 9), (PropertyLongID.PidLidAppointmentEndWhole, 10) })
                    item.PC.SetDateTimeProperty(file.NameToIDMap.ObtainIDFromName(new PropertyName(name, PropertySetGuid.PSETID_Appointment)), new DateTime(2027, 3, 10, hour, 0, 0, DateTimeKind.Utc));
            item.SaveChanges();
            at.StoreMessage(item);
            at.SaveChanges(note.SubnodeBTree);
            note.AddAttachment(at);
            note.SaveChanges();
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
        return pst;
    }
}
