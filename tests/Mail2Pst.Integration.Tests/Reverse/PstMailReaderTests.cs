// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Mapping;                   // PstOutputPlan (streaming test)
using Mail2Pst.Core.Models;                    // MailMessage / MailAttachment / AttachmentContent (streaming test)
using Mail2Pst.Core.OutlookCategories;         // StarCategory (category/flag recovery test)
using Mail2Pst.Core.Reporting;                 // ConversionReport (streaming test)
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;                   // PstWriter / PlannedMessage (streaming test)
using Mail2Pst.Integration.Tests;              // RoundTripHarness / RepoPaths live in the parent namespace
using Mail2Pst.TestSupport;
using PSTFileFormat;   // synthetic-PST construction for the non-mail-container recursion test
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

public class PstMailReaderTests
{
    private static (IReadOnlyList<string> outputs, string dir) ConvertProfile(ConversionConfig config)
    {
        string dir = Path.Combine(Path.GetTempPath(), "m2p-reverse-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var (outputs, _) = RoundTripHarness.Convert(config, dir);
        return (outputs, dir);
    }

    [Fact]
    public void Read_EngineWrittenPst_RecoversKnownPayload()
    {
        using GeneratedProfile profile = new ThunderbirdProfileBuilder()
            .WithAccount("alice@example.com", "imap.example.com")
            .WithFolder("Inbox", messageCount: 2)
            .WithFolder("Sent", messageCount: 1)
            .Build();
        var config = new ConversionConfig { Outputs = { new()
        {
            Name = "Archive", MaxSizeMB = 50_000, FolderMapping = FolderMappingMode.Mirror, IncludeEmptyFolders = true,
            Sources = profile.Folders.Select(f => new SourceConfig { Type = "mbox", Path = f.FilePath }).ToList(),
        }}};
        var (outputs, dir) = ConvertProfile(config);
        try
        {
            IReadOnlyList<PstMailFolder> folders = PstMailReader.ReadAllForTests(Assert.Single(outputs));
            Dictionary<string, int> byLeaf = folders.ToDictionary(f => f.Path[^1], f => f.Messages.Count);
            Assert.Equal(2, byLeaf["Inbox"]);
            Assert.Equal(1, byLeaf["Sent"]);

            // ThunderbirdProfileBuilder writes: Subject "Generated message N", From sender@example.com,
            // To alice@example.com, Message-ID <gen-N@example.com>, body "Synthetic body N", a Date header.
            PstMailMessage m = folders.First(f => f.Path[^1] == "Inbox").Messages[0];
            Assert.StartsWith("Generated message", m.Subject);
            Assert.Equal("sender@example.com", m.FromAddress);
            Assert.Contains(m.Recipients, r => r.Address == "alice@example.com" && r.Kind == PstRecipientKind.To);
            Assert.NotNull(m.Date);
            Assert.StartsWith("<gen-", m.MessageId);
            Assert.Contains("Synthetic body", m.PlainBody);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Read_PstWithContactFolder_WarnsAndSkips_ButStillReturnsMailFolders()
    {
        string mbox = RepoPaths.ResolveAgainstRepoRoot(Path.Combine("fixtures", "sample.mbox"));
        string abook = RepoPaths.ResolveAgainstRepoRoot(
            Path.Combine("tests", "Mail2Pst.Core.Tests", "Contacts", "fixtures", "sample-abook.mab"));
        var config = new ConversionConfig { Outputs = { new()
        {
            Name = "Archive", MaxSizeMB = 50_000, FolderMapping = FolderMappingMode.Mirror, IncludeEmptyFolders = false,
            Sources = { new SourceConfig { Type = "mbox", Path = mbox } },
            Contacts = { new ContactSourceConfig { Path = abook, Format = "thunderbird-mab" } },
        }}};
        var (outputs, dir) = ConvertProfile(config);
        try
        {
            var warnings = new List<string>();
            IReadOnlyList<PstMailFolder> folders = PstMailReader.ReadAllForTests(Assert.Single(outputs), warnings.Add);
            Assert.Contains(warnings, w => w.Contains("not a mail folder"));   // contact folder skipped + warned
            Assert.Contains(folders, f => f.Messages.Count > 0);               // mail folder still returned
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Read_MboxWithAttachment_RecoversVisibleAttachmentPayload()
    {
        string mbox = RepoPaths.ResolveAgainstRepoRoot(Path.Combine("fixtures", "mbox-with-attachments.mbox"));
        var config = new ConversionConfig { Outputs = { new()
        {
            Name = "Archive", MaxSizeMB = 50_000, FolderMapping = FolderMappingMode.Mirror, IncludeEmptyFolders = false,
            Sources = { new SourceConfig { Type = "mbox", Path = mbox } },
        }}};
        var (outputs, dir) = ConvertProfile(config);
        try
        {
            // Read attachment payload DURING enumeration (OpenRead is PST-bound).
            bool sawVisibleAttachmentWithBytes = false;
            foreach (PstMailItem item in PstMailReader.EnumerateMessages(Assert.Single(outputs)))
                foreach (PstAttachment a in item.Message.Attachments)
                    if (!a.IsInline)
                    {
                        using Stream s = a.OpenRead();
                        Assert.False(string.IsNullOrEmpty(a.FileName));
                        if (s.ReadByte() != -1) sawVisibleAttachmentWithBytes = true;
                    }
            Assert.True(sawVisibleAttachmentWithBytes, "expected at least one visible attachment with non-empty bytes");
        }
        finally { Directory.Delete(dir, true); }
    }

    // OpenRead reads PidTagAttachData via PropertyContext.GetBytesProperty, which dispatches through
    // GetExternalRecordData -> GetExternalPropertyBytes. The forward AttachmentWriter has TWO write paths
    // for that property: SetBytesProperty (small, heap-inline) and SetExternalProperty (large, subnode /
    // XXBlock streaming). The tests above only exercise the small path; this one forces the streaming path
    // (StreamingThresholdBytes = 1, a >XXBlock-boundary payload) and byte-compares the recovered bytes, so
    // we prove OpenRead round-trips the streamed encoding too. Mirrors StreamingAttachmentAcceptanceTests.
    [Fact]
    public void Read_StreamedAttachment_RecoversPayloadBytes()
    {
        // 9 MB > the 8,347,696 B XXBlock boundary — exercises the full XXBlock streaming machinery.
        const int size = 9_000_000;
        byte[] payload = new byte[size];
        for (int i = 0; i < size; i++) payload[i] = (byte)((i * 31 + 7) & 0xFF);

        using AttachmentContent content = AttachmentContent.FromBytes(payload);
        var msg = new MailMessage
        {
            MessageId = "<stream-readback@test>",
            Subject = "Streaming attachment read-back",
            Attachments = new List<MailAttachment>
            {
                new() { FileName = "large.bin", MimeType = "application/octet-stream", Content = content },
            },
        };

        string dir = Path.Combine(Path.GetTempPath(), "m2p-reverse-stream-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var plan = new PstOutputPlan { Name = "Stream", MaxSizeBytes = 100L * 1024 * 1024, IncludeEmptyFolders = false };
            PlannedMessage[] planned = [ new() { Message = msg, TargetFolderPath = new[] { "Inbox" } } ];
            var writer = new PstWriter { StreamingThresholdBytes = 1 };   // force the SetExternalProperty path
            List<string> outputs = writer.WritePlan(plan, planned, dir, new ConversionReport());
            string pst = Assert.Single(outputs);

            byte[]? recovered = null;
            foreach (PstMailItem item in PstMailReader.EnumerateMessages(pst))
                foreach (PstAttachment a in item.Message.Attachments)
                    if (!a.IsInline)
                    {
                        using Stream s = a.OpenRead();
                        using var ms = new MemoryStream();
                        s.CopyTo(ms);
                        recovered = ms.ToArray();
                    }

            Assert.NotNull(recovered);
            Assert.Equal(payload, recovered);   // exact byte-equality across the streamed encode/decode
        }
        finally { Directory.Delete(dir, true); }
    }

    // MailCategoryComposer.Compose appends the synthetic "Star" category (StarCategory.Name) when
    // IsFlagged is true, alongside any real Thunderbird tags — so a flagged message's recovered
    // Categories includes "Work" AND "Star". This also covers M2 (In-Reply-To / References recovery).
    [Fact]
    public void Read_MessageWithCategoriesFlagAndThreading_RecoversAll()
    {
        var msg = new MailMessage
        {
            MessageId = "<threaded@test>",
            Subject = "Threaded, flagged, categorized message",
            InReplyTo = "<parent@example.com>",
            References = "<root@example.com> <parent@example.com>",
            IsFlagged = true,
            Categories = new List<string> { "Work" },
        };

        string dir = Path.Combine(Path.GetTempPath(), "m2p-reverse-cat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var plan = new PstOutputPlan { Name = "Cat", MaxSizeBytes = 100L * 1024 * 1024, IncludeEmptyFolders = false };
            PlannedMessage[] planned = [ new() { Message = msg, TargetFolderPath = new[] { "Inbox" } } ];
            var writer = new PstWriter();
            List<string> outputs = writer.WritePlan(plan, planned, dir, new ConversionReport());
            string pst = Assert.Single(outputs);

            PstMailItem item = Assert.Single(PstMailReader.EnumerateMessages(pst));
            PstMailMessage m = item.Message;

            Assert.Equal("<parent@example.com>", m.InReplyTo);
            Assert.Equal("<root@example.com> <parent@example.com>", m.References);
            Assert.Contains("Work", m.Categories);
            Assert.Contains(StarCategory.Name, m.Categories);
        }
        finally { Directory.Delete(dir, true); }
    }

    // PstWriter.WriteMessage writes both SenderName/SentRepresentingName from message.From.Name when
    // present (PstWriter.cs ~722); the reader must recover it via PidTagSentRepresentingName so a later
    // plan can emit "From: Name <addr>".
    [Fact]
    public void Read_MessageWithFromDisplayName_RecoversFromNameAndAddress()
    {
        var msg = new MailMessage
        {
            MessageId = "<fromname@test>",
            Subject = "Message with sender display name",
            From = new Mail2Pst.Core.Models.MailAddress { Name = "John Doe", Email = "john@example.com" },
        };

        string dir = Path.Combine(Path.GetTempPath(), "m2p-reverse-fromname-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var plan = new PstOutputPlan { Name = "FromName", MaxSizeBytes = 100L * 1024 * 1024, IncludeEmptyFolders = false };
            PlannedMessage[] planned = [ new() { Message = msg, TargetFolderPath = new[] { "Inbox" } } ];
            var writer = new PstWriter();
            List<string> outputs = writer.WritePlan(plan, planned, dir, new ConversionReport());
            string pst = Assert.Single(outputs);

            PstMailItem item = Assert.Single(PstMailReader.EnumerateMessages(pst));
            PstMailMessage m = item.Message;

            Assert.Equal("John Doe", m.FromName);
            Assert.Equal("john@example.com", m.FromAddress);
        }
        finally { Directory.Delete(dir, true); }
    }

    // AttachmentWriter.Write sets PidTagAttachContentLocation whenever AttachmentSpec.ContentLocation is
    // non-empty (AttachmentWriter.cs ~55); the reader must recover it so a later plan (MimeReconstructor)
    // can restore Content-Location on the reassembled MIME part.
    [Fact]
    public void Read_MessageWithAttachmentContentLocation_RecoversContentLocation()
    {
        var msg = new MailMessage
        {
            MessageId = "<contentloc@test>",
            Subject = "Message with attachment Content-Location",
            Attachments = new List<MailAttachment>
            {
                new()
                {
                    FileName = "inline.png", MimeType = "image/png",
                    Content = AttachmentContent.FromBytes(new byte[] { 1, 2, 3 }),
                    ContentLocation = "https://example.com/inline.png",
                },
            },
        };

        string dir = Path.Combine(Path.GetTempPath(), "m2p-reverse-contentloc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var plan = new PstOutputPlan { Name = "ContentLoc", MaxSizeBytes = 100L * 1024 * 1024, IncludeEmptyFolders = false };
            PlannedMessage[] planned = [ new() { Message = msg, TargetFolderPath = new[] { "Inbox" } } ];
            var writer = new PstWriter();
            List<string> outputs = writer.WritePlan(plan, planned, dir, new ConversionReport());
            string pst = Assert.Single(outputs);

            PstMailItem item = Assert.Single(PstMailReader.EnumerateMessages(pst));
            PstAttachment att = Assert.Single(item.Message.Attachments);

            Assert.Equal("https://example.com/inline.png", att.ContentLocation);
        }
        finally { Directory.Delete(dir, true); }
    }

    // EnumerateFolders is the structure authority for the export runner: it must include EMPTY mail
    // folders (which EnumerateMessages never yields), so MboxTreeWriter can honor --include-empty and
    // structural parents.
    [Fact]
    public void EnumerateFolders_IncludesEmptyFolders_ThatMessageStreamOmits()
    {
        using GeneratedProfile profile = new ThunderbirdProfileBuilder()
            .WithAccount("alice@example.com", "imap.example.com")
            .WithFolder("Inbox", messageCount: 2)
            .WithFolder("Archive", messageCount: 0)   // empty leaf
            .Build();
        var config = new ConversionConfig { Outputs = { new()
        {
            Name = "Archive", MaxSizeMB = 50_000, FolderMapping = FolderMappingMode.Mirror, IncludeEmptyFolders = true,
            Sources = profile.Folders.Select(f => new SourceConfig { Type = "mbox", Path = f.FilePath }).ToList(),
        }}};
        var (outputs, dir) = ConvertProfile(config);
        try
        {
            string pst = Assert.Single(outputs);

            var folderLeaves = PstMailReader.EnumerateFolders(pst).Select(p => p[^1]).ToList();
            Assert.Contains("Inbox", folderLeaves);
            Assert.Contains("Archive", folderLeaves);   // EMPTY folder IS present in the structure authority

            var messageBearingLeaves = PstMailReader.EnumerateMessages(pst)
                .Select(i => i.FolderPath[^1]).Distinct().ToList();
            Assert.Contains("Inbox", messageBearingLeaves);
            Assert.DoesNotContain("Archive", messageBearingLeaves);   // empty folder yields no items
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("IPM.Note", false)]
    [InlineData("IPM.Schedule.Meeting.Request", false)]
    [InlineData("REPORT.IPM.Note.NDR", false)]
    [InlineData("IPM.Post", false)]
    [InlineData("IPM.Document", true)]
    [InlineData("IPM.Contact", true)]
    public void MixedFolderFilter_KeepsMailClasses(string messageClass, bool skipped) =>
        Assert.Equal(skipped, PstMailReader.IsUnsupportedClass(messageClass, mailFolder: false));

    [Fact]
    public void LegacyAnsiHeader_ReportsUnsupportedArchiveAndReleasesFile()
    {
        string path = Path.GetTempFileName();
        try
        {
            var header = new byte[1024];
            "!BDN"u8.CopyTo(header);
            "SM"u8.CopyTo(header.AsSpan(8));
            header[10] = 14;
            header[12] = 19;
            File.WriteAllBytes(path, header);
            Assert.Contains("ANSI", Assert.Throws<InvalidDataException>(() => PstMailReader.InspectFolders(path)).Message);
            Assert.Throws<InvalidDataException>(() => PstMailReader.EnumerateMessages(path).ToList());
            using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ReleaseGate_UsesRealRowsAndPreservesRootMailAndIndexLikeNames()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string pst = Path.Combine(dir.FullName, "folders.pst");
            PSTFile.CreateEmptyStore(pst);
            var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            try
            {
                file.BeginSavingChanges();
                var top = file.TopOfPersonalFolders;
                void Add(PSTFolder folder, string subject)
                {
                    var note = Note.CreateNewNote(file, folder.NodeID);
                    note.Subject = subject;
                    if (subject == "contact")
                        note.PC.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.Contact.Custom");
                    if (subject == "stale")
                    {
                        note.AddRecipient(new MessageRecipient("draft@example.org", "original@example.org", false, RecipientType.Bcc));
                        var rows = note.RecipientsTable!;
                        rows.RemoveProperty(0, PropertyID.PidTagAddressType, PropertyTypeName.PtypString);
                        rows.RemoveProperty(0, PropertyID.PidTagEmailAddress, PropertyTypeName.PtypString);
                    }
                    note.PC.SetStringProperty(PropertyID.PidTagSenderEmailAddress, "fallback@example.com");
                    if (subject == "root")
                        note.PC.SetStringProperty(PropertyID.PidTagTransportMessageHeaders, "From: author@example.com\r\n");
                    note.SaveChanges();
                    folder.AddMessage(note);
                    folder.SaveChanges();
                }
                var inbox = top.CreateChildFolder("Inbox", FolderItemTypeName.Note);
                Add(inbox, "stale");
                Add(inbox, "contact");
                inbox.PC.SetInt32Property(PropertyID.PidTagContentCount, 0);
                inbox.SaveChanges();
                Add(top.CreateChildFolder("Inbox.MSF", FolderItemTypeName.Note), "reserved");
                var custom = top.CreateChildFolder("Root Mail", FolderItemTypeName.Note);
                custom.PC.SetStringProperty(PropertyID.PidTagContainerClass, "IPF.Note.Custom");
                Add(custom, "custom");
                Add(top, "root");
                file.EndSavingChanges();
            }
            finally { file.CloseFile(); }

            var warnings = new List<string>();
            var preview = PstMailReader.InspectFolders(pst, warnings.Add);
            Assert.Equal(2, preview.Single(f => f.Path.Last() == "Inbox").Count);
            Assert.Contains(warnings, w => w.Contains("count"));
            Assert.Equal(4, preview.Count);
            Assert.Equal(4, preview.Select(f => f.Path.Single()).Distinct().Count());
            var report = new PstExportRunner().Run(pst, Path.Combine(dir.FullName, "out"), false);
            Assert.Equal(1, report.SkippedCount);
            Assert.Equal(4, report.MboxFiles.Count);
            Assert.DoesNotContain(report.MboxFiles, path => path.EndsWith(".msf", StringComparison.OrdinalIgnoreCase));
            var messages = report.MboxFiles.Select(path =>
                Assert.Single(new Mail2Pst.Core.Parsing.MboxParser().Parse(path)).Message!.Subject);
            Assert.Equal(new[] { "custom", "reserved", "root", "stale" }, messages.OrderBy(s => s));
            foreach (var item in PstMailReader.EnumerateMessages(pst))
            {
                using var mime = new MimeReconstructor().Reconstruct(item.Message);
                if (item.Message.Subject == "stale")
                {
                    Assert.Equal("draft@example.org", Assert.Single(mime.Bcc.Mailboxes).Address);
                    Assert.Empty(mime.To);
                    Assert.Empty(mime.Cc);
                }
                Assert.Equal(item.Message.Subject == "root" ? "author@example.com" : "fallback@example.com",
                    Assert.Single(mime.From.Mailboxes).Address);
            }
            var selected = new HashSet<uint> { preview.Single(f => f.Path.Single() == "Inbox").Id };
            Assert.Equal("stale", Assert.Single(PstMailReader.EnumerateMessages(pst, selected: selected)).Message.Subject);
        }
        finally { dir.Delete(true); }
    }

    private static void WriteExchangeFixture(string pst)
    {
        PSTFile.CreateEmptyStore(pst);
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            file.BeginSavingChanges();
            var root = file.TopOfPersonalFolders.CreateChildFolder("Test", FolderItemTypeName.Note);
            var folder = root.CreateChildFolder("Mixed", FolderItemTypeName.Note);
            var note = Note.CreateNewNote(file, folder.NodeID);
            note.Subject = "Mixed recipients";
            note.Body = "Synthetic data";
            note.SentRepresentingName = "S\u00f8ren";
            note.SentRepresentingEmailAddress = "/o=Test/cn=Author";
            note.PC.SetStringProperty((PropertyID)0x5D02, "author@example.org");
            note.AddRecipient(new MessageRecipient("Zo\u00eb", "zoe@example.org", false));
            note.AddRecipient(new MessageRecipient("Ren\u00e9", "/o=Test/cn=Rene", false, RecipientType.Cc));
            note.AddRecipient(new MessageRecipient("Private", "/o=Test/cn=Private", false, RecipientType.Bcc));
            note.AddRecipient(new MessageRecipient("Unknown", "unknown@example.org", false));
            note.AddRecipient(new MessageRecipient("Directory", "/o=Test/cn=Unresolved", false));
            var table = note.RecipientsTable!;
            const PropertyID smtp = (PropertyID)0x39FE;
            table.AddPropertyColumnIfNotExist(smtp, PropertyTypeName.PtypString);
            table.RemoveProperty(0, PropertyID.PidTagRecipientFlags, PropertyTypeName.PtypInteger32);
            foreach (int row in new[] { 1, 2, 4 })
                table.SetStringProperty(row, PropertyID.PidTagAddressType, "EX");
            table.SetStringProperty(1, smtp, "rene@example.org");
            table.SetStringProperty(2, smtp, "private@example.org");
            table.SetInt32Property(2, PropertyID.PidTagRecipientType, unchecked((int)0x80000003));
            table.SetInt32Property(3, PropertyID.PidTagRecipientType, 99);
            note.SaveChanges();
            folder.AddMessage(note);
            folder.SaveChanges();
            root.SaveChanges();
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
    }

    [Fact]
    public void MixedExchange_SparseRowsAndResendFlagsPreserveRoles()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string pst = Path.Combine(dir.FullName, "mixed.pst");
            WriteExchangeFixture(pst);
            var warnings = new List<string>();
            var item = Assert.Single(PstMailReader.EnumerateMessages(pst, warnings.Add));
            var mime = new MimeReconstructor(warnings.Add).Reconstruct(item.Message);
            Assert.Equal("author@example.org", Assert.Single(mime.From.Mailboxes).Address);
            Assert.Equal("zoe@example.org", Assert.Single(mime.To.Mailboxes).Address);
            Assert.Equal("rene@example.org", Assert.Single(mime.Cc.Mailboxes).Address);
            Assert.Equal("Ren\u00e9", Assert.Single(mime.Cc.Mailboxes).Name);
            Assert.Equal("private@example.org", Assert.Single(mime.Bcc.Mailboxes).Address);
            Assert.Contains(warnings, w => w.Contains("99"));
            Assert.Contains(warnings, w => w.Contains("to address"));
            Assert.DoesNotContain(warnings, w => w.Contains("/o="));
        }
        finally { dir.Delete(true); }
    }

    // Outlook stores a clear-signed message as one attachment holding the whole signed MIME entity.
    // The folding and spacing below are unusual on purpose: the signed part must come out byte for byte.
    internal const string SignedEntity =
        "MIME-Version: 1.0\r\n" +
        "Content-Type: multipart/signed; protocol=\"application/pkcs7-signature\";\r\n\tmicalg=sha-256; boundary=\"----sig\"\r\n" +
        "\r\n" +
        "This is an S/MIME signed message\r\n" +
        "\r\n" +
        "------sig\r\n" +
        "Content-Type:  multipart/mixed;\r\n\tboundary=\"mix\"\r\n" +
        "\r\n" +
        "--mix\r\n" +
        "Content-Type: text/html; charset=utf-8\r\n" +
        "\r\n" +
        "<p>Signed  body</p>   \r\n" +
        "--mix\r\n" +
        "Content-Type: image/png; name=\"logo.png\"\r\n" +
        "Content-Disposition: attachment; filename=\"logo.png\"\r\n" +
        "Content-Transfer-Encoding: base64\r\n" +
        "\r\n" +
        "iVBORw0KGgo=\r\n" +
        "--mix--\r\n" +
        "\r\n" +
        "------sig\r\n" +
        "Content-Type: application/pkcs7-signature; name=\"smime.p7s\"\r\n" +
        "Content-Transfer-Encoding: base64\r\n" +
        "Content-Disposition: attachment; filename=\"smime.p7s\"\r\n" +
        "\r\n" +
        "MIAGCSqGSIb3DQEHAqCAMIACAQEx\r\n" +
        "------sig--\r\n";

    internal static string SignedContent(string text)
    {
        text = text.Replace("\r\n", "\n");
        int start = text.IndexOf("------sig\n", StringComparison.Ordinal) + "------sig\n".Length;
        return text[start..text.IndexOf("\n------sig\n", start, StringComparison.Ordinal)];
    }

    [Fact]
    public void ClearSignedSmimeItem_ExportsAsSignedMessageWithIntactContent()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string pst = Path.Combine(dir.FullName, "signed.pst");
            PSTFile.CreateEmptyStore(pst);
            var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            try
            {
                file.BeginSavingChanges();
                PSTFolder folder = file.TopOfPersonalFolders.CreateChildFolder("Inbox", FolderItemTypeName.Note);
                Note note = Note.CreateNewNote(file, folder.NodeID);
                note.Subject = "Signed";
                note.PC.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.Note.SMIME.MultipartSigned");
                note.PC.SetStringProperty(PropertyID.PidTagSenderEmailAddress, "signer@example.com");
                note.PC.SetStringProperty(PropertyID.PidTagInternetMessageId, "<signed@example.com>");
                note.CreateSubnodeBTreeIfNotExist();
                var att = AttachmentObject.CreateNewAttachmentObject(file, note.SubnodeBTree);
                att.PC.SetStringProperty(PropertyID.PidTagAttachLongFilename, "smime.p7m");
                att.PC.SetStringProperty(PropertyID.PidTagAttachMimeTag, "multipart/signed");
                att.PC.SetInt32Property(PropertyID.PidTagAttachMethod, (int)AttachMethod.ByValue);
                att.PC.SetBytesProperty(PropertyID.PidTagAttachData, System.Text.Encoding.ASCII.GetBytes(SignedEntity));
                att.SaveChanges(note.SubnodeBTree);
                note.AddAttachment(att);
                note.SaveChanges();
                folder.AddMessage(note);
                folder.SaveChanges();
                file.EndSavingChanges();
            }
            finally { file.CloseFile(); }

            var report = new PstExportRunner().Run(pst, Path.Combine(dir.FullName, "out"), false);
            Assert.Empty(report.Warnings);
            string mbox = Assert.Single(report.MboxFiles);
            using (var stream = File.OpenRead(mbox))
            {
                var parser = new MimeKit.MimeParser(stream, MimeKit.MimeFormat.Mbox);
                using var parsed = parser.ParseMessage();
                Assert.True(parser.IsEndOfStream);
                Assert.Equal("Signed", parsed.Subject);
                Assert.Equal("signed@example.com", parsed.MessageId);
                Assert.Equal("signer@example.com", Assert.Single(parsed.From.Mailboxes).Address);
                Assert.True(parsed.Body.ContentType.IsMimeType("multipart", "signed"));
                var types = new List<string>();
                using (var it = new MimeKit.MimeIterator(parsed))
                    while (it.MoveNext()) types.Add(it.Current.ContentType.MimeType);
                Assert.Equal(new[] { "multipart/signed", "multipart/mixed", "text/html", "image/png", "application/pkcs7-signature" }, types);
            }
            Assert.Equal(SignedContent(SignedEntity), SignedContent(File.ReadAllText(mbox)));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void EmbeddedMessageAttachment_ExportsAsAttachedEmail()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string pst = Path.Combine(dir.FullName, "embedded.pst");
            PSTFile.CreateEmptyStore(pst);
            var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            try
            {
                file.BeginSavingChanges();
                PSTFolder folder = file.TopOfPersonalFolders.CreateChildFolder("Inbox", FolderItemTypeName.Note);
                Note note = Note.CreateNewNote(file, folder.NodeID);
                note.Subject = "Outer";
                note.PC.SetStringProperty(PropertyID.PidTagBody, "See attached");
                note.PC.SetStringProperty(PropertyID.PidTagSenderEmailAddress, "outer@example.com");
                note.CreateSubnodeBTreeIfNotExist();
                var att = AttachmentObject.CreateNewAttachmentObject(file, note.SubnodeBTree);
                att.PC.SetInt32Property(PropertyID.PidTagAttachMethod, (int)AttachMethod.EmbeddedMessage);
                att.PC.SetStringProperty(PropertyID.PidTagDisplayName, "Inner subject");
                att.CreateSubnodeBTreeIfNotExist();
                // An embedded message is a message object stored in the attachment's subnodes.
                var inner = ModifiedAppointmentInstance.CreateNewModifiedInstance(file, att.SubnodeBTree);
                inner.PC.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.Note");
                inner.PC.SetStringProperty(PropertyID.PidTagSubject, "Inner subject");
                inner.PC.SetStringProperty(PropertyID.PidTagBody, "Inner body");
                inner.PC.SetStringProperty(PropertyID.PidTagSenderEmailAddress, "inner@example.com");
                inner.PC.SetStringProperty(PropertyID.PidTagInternetMessageId, "<inner@example.com>");
                inner.SaveChanges(att.SubnodeBTree);
                att.PC.SetObjectProperty(PropertyID.PidTagAttachData, inner.SubnodeID, inner.DataTree.TotalDataLength);
                att.SaveChanges(note.SubnodeBTree);
                note.AddAttachment(att);
                // A recurring meeting's exception is also an embedded object, but internal to the meeting.
                var exception = AttachmentObject.CreateNewExceptionAttachmentObject(file, note.SubnodeBTree);
                var instance = ModifiedAppointmentInstance.CreateNewModifiedInstance(file, exception.SubnodeBTree);
                instance.PC.SetStringProperty(PropertyID.PidTagSubject, "Exception");
                instance.SaveChanges(exception.SubnodeBTree);
                exception.PC.SetObjectProperty(PropertyID.PidTagAttachData, instance.SubnodeID, instance.DataTree.TotalDataLength);
                exception.SaveChanges(note.SubnodeBTree);
                note.AddAttachment(exception);
                note.SaveChanges();
                folder.AddMessage(note);
                folder.SaveChanges();
                file.EndSavingChanges();
            }
            finally { file.CloseFile(); }

            var report = new PstExportRunner().Run(pst, Path.Combine(dir.FullName, "out"), false);
            Assert.Empty(report.Warnings);
            using var stream = File.OpenRead(Assert.Single(report.MboxFiles));
            using var outer = new MimeKit.MimeParser(stream, MimeKit.MimeFormat.Mbox).ParseMessage();
            Assert.Equal("Outer", outer.Subject);
            Assert.Equal("See attached", outer.TextBody.Trim());
            var attached = Assert.IsType<MimeKit.MessagePart>(Assert.Single(outer.Attachments));
            Assert.Equal("Inner subject.eml", attached.ContentDisposition.FileName);
            Assert.Equal("Inner subject", attached.Message.Subject);
            Assert.Equal("inner@example.com", attached.Message.MessageId);
            Assert.Equal("inner@example.com", Assert.Single(attached.Message.From.Mailboxes).Address);
            Assert.Equal("Inner body", attached.Message.TextBody.Trim());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void MissingAttachmentData_WarnsAndOmitsMissingPartButPreservesEmptyFile()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string pst = Path.Combine(dir.FullName, "attachments.pst");
            PSTFile.CreateEmptyStore(pst);
            var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            try
            {
                file.BeginSavingChanges();
                PSTFolder folder = file.TopOfPersonalFolders.CreateChildFolder("Mail", FolderItemTypeName.Note);
                Note note = Note.CreateNewNote(file, folder.NodeID);
                note.Subject = "Two attachments";
                note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, new byte[] { 1, 2, 3 });
                note.CreateSubnodeBTreeIfNotExist();
                foreach (string name in new[] { "missing.bin", "empty.bin" })
                {
                    var att = AttachmentObject.CreateNewAttachmentObject(file, note.SubnodeBTree);
                    att.PC.SetStringProperty(PropertyID.PidTagAttachLongFilename, name);
                    att.PC.SetInt32Property(PropertyID.PidTagAttachMethod, (int)AttachMethod.ByValue);
                    att.PC.SetStringProperty(PropertyID.PidTagAttachContentId, "file@example.org");
                    if (name == "empty.bin")
                        att.PC.SetBytesProperty(PropertyID.PidTagAttachData, Array.Empty<byte>());
                    att.SaveChanges(note.SubnodeBTree);
                    note.AddAttachment(att);
                }
                note.SaveChanges();
                folder.AddMessage(note);
                folder.SaveChanges();
                file.EndSavingChanges();
            }
            finally { file.CloseFile(); }

            var warnings = new List<string>();
            using var items = PstMailReader.EnumerateMessages(pst, warnings.Add).GetEnumerator();
            Assert.True(items.MoveNext());
            var kept = Assert.Single(items.Current.Message.Attachments);
            Assert.Equal("empty.bin", kept.FileName);
            Assert.False(kept.IsInline);
            Assert.Contains(warnings, w => w.Contains("RTF"));
            using var data = kept.OpenRead();
            Assert.Equal(0, data.Length);
            Assert.Contains(warnings, w => w.Contains("attachment", StringComparison.OrdinalIgnoreCase));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void RtfOnlyBody_IsConvertedInsteadOfDropped()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string pst = Path.Combine(dir.FullName, "rtf.pst");
            PSTFile.CreateEmptyStore(pst);
            var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            try
            {
                file.BeginSavingChanges();
                PSTFolder folder = file.TopOfPersonalFolders.CreateChildFolder("Mail", FolderItemTypeName.Note);
                Note note = Note.CreateNewNote(file, folder.NodeID);
                note.Subject = "RTF only";
                // [MS-OXRTFCP] 3.1.1 sample: "{\rtf1\ansi\ansicpg1252\pard hello world}".
                note.PC.SetBytesProperty(PropertyID.PidTagRtfCompressed, Convert.FromHexString(
                    "2d0000002b0000004c5a4675f1c5c7a703000a007263706731323542320af32068656c090020627705b06c647d0a800fa0"));
                note.SaveChanges();
                folder.AddMessage(note);
                folder.SaveChanges();
                file.EndSavingChanges();
            }
            finally { file.CloseFile(); }

            var warnings = new List<string>();
            var message = Assert.Single(PstMailReader.EnumerateMessages(pst, warnings.Add)).Message;
            Assert.Contains("hello world", message.PlainBody);
            Assert.Equal(65001, message.InternetCodepage);
            Assert.Contains("hello world", System.Text.Encoding.UTF8.GetString(message.HtmlBody!));
            Assert.Contains(warnings, w => w.Contains("formatting may differ"));
            Assert.DoesNotContain(warnings, w => w.Contains("empty body"));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(0, 1252)]
    [InlineData(1250, 1250)]
    public void MessageCodepage_ZeroInheritsFolderOtherwiseUsesMessage(int page, int expected)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string pst = Path.Combine(dir.FullName, "codepage.pst");
            PSTFile.CreateEmptyStore(pst);
            var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            try
            {
                file.BeginSavingChanges();
                PSTFolder folder = file.TopOfPersonalFolders.CreateChildFolder("Mail", FolderItemTypeName.Note);
                folder.PC.SetInt32Property((PropertyID)0x3FFD, 1252);
                Note note = Note.CreateNewNote(file, folder.NodeID);
                note.Subject = "Synthetic legacy message";
                note.PC.SetInt32Property((PropertyID)0x3FFD, page);
                note.SaveChanges();
                folder.AddMessage(note);
                folder.SaveChanges();
                file.EndSavingChanges();
            }
            finally { file.CloseFile(); }

            Assert.Equal(expected, Assert.Single(PstMailReader.EnumerateMessages(pst)).Message.MessageCodepage);
        }
        finally { dir.Delete(true); }
    }

    // LOAD-BEARING for the folder-gap fix: EnumerateFolders must RECURSE THROUGH a non-mail container and
    // return its mail descendants with their FULL path (and include an empty mail leaf), while NOT returning
    // the non-mail container itself. The forward writer forces intermediate folders to mail (Note) type, so
    // this tree is built directly with the vendored API (Begin/EndSavingChanges bracket per AssociatedMessageTests).
    [Fact]
    public void EnumerateFolders_RecursesThroughNonMailContainer_ReturnsMailDescendantsWithFullPath()
    {
        string pst = Path.Combine(Path.GetTempPath(), "m2p-synth-" + Guid.NewGuid().ToString("N") + ".pst");
        PSTFile.CreateEmptyStore(pst);
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            file.BeginSavingChanges();
            PSTFolder top = file.TopOfPersonalFolders;
            PSTFolder container = top.CreateChildFolder("Container", FolderItemTypeName.Contact);  // NON-mail parent
            PSTFolder mail = container.CreateChildFolder("Mail", FolderItemTypeName.Note);          // mail child
            Note note = Note.CreateNewNote(file, mail.NodeID);
            note.Subject = "hello from a nested mail folder";
            note.SaveChanges();
            mail.AddMessage(note);
            mail.SaveChanges();                                                    // flush the contents-table update
            mail.CreateChildFolder("EmptyChild", FolderItemTypeName.Note);         // empty mail leaf
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }

        try
        {
            List<IReadOnlyList<string>> folders = PstMailReader.EnumerateFolders(pst).ToList();
            var joined = folders.Select(p => string.Join("/", p)).ToList();

            Assert.Contains("Container/Mail", joined);            // mail descendant, FULL path through the non-mail parent
            Assert.Contains("Container/Mail/EmptyChild", joined); // empty mail leaf included
            Assert.DoesNotContain("Container", joined);           // the non-mail container itself is NOT a mail folder

            // The message under the non-mail parent still streams with its full path.
            PstMailItem item = Assert.Single(PstMailReader.EnumerateMessages(pst));
            Assert.Equal(new[] { "Container", "Mail" }, item.FolderPath);
        }
        finally { File.Delete(pst); }
    }

    [Fact]
    public void EnumerateMessages_OnSkipped_CleanPst_RecordsNoSkips_StreamsAll()
    {
        using GeneratedProfile profile = new ThunderbirdProfileBuilder()
            .WithAccount("alice@example.com", "imap.example.com")
            .WithFolder("Inbox", messageCount: 2)
            .Build();
        var config = new ConversionConfig { Outputs = { new()
        {
            Name = "Archive", MaxSizeMB = 50_000, FolderMapping = FolderMappingMode.Mirror, IncludeEmptyFolders = false,
            Sources = profile.Folders.Select(f => new SourceConfig { Type = "mbox", Path = f.FilePath }).ToList(),
        }}};
        var (outputs, dir) = ConvertProfile(config);
        try
        {
            var skips = new List<ExportSkip>();
            int count = PstMailReader.EnumerateMessages(Assert.Single(outputs), onWarning: null, onSkipped: skips.Add).Count();
            Assert.Equal(2, count);
            Assert.Empty(skips);
        }
        finally { Directory.Delete(dir, true); }
    }
}
