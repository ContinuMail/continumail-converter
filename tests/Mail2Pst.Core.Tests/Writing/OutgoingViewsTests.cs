// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using Mail2Pst.TestSupport;
using PSTFileFormat;
using Xunit;
using static Mail2Pst.TestSupport.OutgoingProfile;

namespace Mail2Pst.Core.Tests.Writing;

/// <summary>The view with the recipient. What it must hold was read from a PST in which Outlook 16 had stored one.</summary>
public sealed class OutgoingViewsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cm-views-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private const string Name = "Compact with recipient", Class = "IPM.Microsoft.FolderDesign.NamedView";
    private const string Kind = "0020060000000000C000000000000046";
    private readonly PstWriter _writer = new();
    private PstOutputPlan? _plan;

    private OutgoingProfile Profile() => new OutgoingProfile(Path.Combine(_dir, "profile")).Accounts();

    private static SourceConfig Source(OutgoingProfile profile, string file, params string[]? target) =>
        new() { Type = "mbox", Path = profile.At(file), TargetFolderPath = target?.ToList() };

    // Writes one mail for every source, as the runner does, into the folder of its source.
    private List<string> Write(ConversionConfig config, long? size = null)
    {
        _plan = Assert.Single(MappingEngine.BuildPlan(config));
        _plan.MaxSizeBytes = size;
        var mails = _plan.SourceMappings.Select(m => new PlannedMessage { TargetFolderPath = m.TargetFolderPath, Message = new MailMessage { Subject = Path.GetFileName(m.Source.Path), TextBody = "text", IsRead = true, ReadStateSource = ReadStateSource.Index } });
        return _writer.WritePlan(_plan, mails, _dir, new ConversionReport());
    }

    private static ConversionConfig Config(OutgoingProfile profile, params SourceConfig[] sources) =>
        new() { ProfilePath = profile.Root, Outputs = [new() { Name = "A", MaxSizeMB = 100, Sources = [.. sources] }] };

    private static T Open<T>(string path, Func<PSTFile, T> read)
    {
        var file = new PSTFile(path, FileAccess.Read);
        try { return read(file); }
        finally { file.CloseFile(); }
    }

    private static IEnumerable<(string Path, PSTFolder Folder)> Folders(PSTFolder top, string above = "") =>
        top.GetChildFolders().SelectMany(f => Folders(f, above + f.DisplayName + "/").Prepend((above + f.DisplayName, f)));

    private static MessageObject[] Views(PSTFolder folder) => Enumerable.Range(0, folder.AssociatedMessageCount).Select(folder.GetAssociatedMessage)
        .Where(m => m.PC.GetStringProperty(PropertyID.PidTagMessageClass) == Class).ToArray();

    private static string[] WithView(string path) => Open(path, file => Folders(file.TopOfPersonalFolders)
        .Where(f => Views(f.Folder).Length > 0 | f.Folder.PC.GetBytesProperty((PropertyID)0x36E0) is not null).Select(f => f.Path).Order().ToArray());

    private bool IsAccepted(IReadOnlyList<string> files)
    {
        var report = new ConversionReport();
        PstReadback.Compare(files, _writer.Expected, report, default, _writer.ExpectedCategories, _plan!.ToDoBar, _writer.ExpectedViews);
        Assert.All(report.Issues, i => Assert.Equal("readback-mismatch", i.Code));
        return report.Issues.Count == 0;
    }

    [Fact]
    public void TheItemIsTheOneThatOutlookStores()
    {
        var profile = Profile().Folder(Local + "/Sent").Finish();
        DateTime before = DateTime.UtcNow;
        string pst = Assert.Single(Write(Config(profile, Source(profile, Local + "/Sent", "Sent"))));
        Assert.True(IsAccepted([pst]));
        Open(pst, file =>
        {
            PSTFolder folder = file.TopOfPersonalFolders.FindChildFolder("Sent");
            PropertyContext pc = Assert.Single(Views(folder)).PC;
            string Hex(int id) => Convert.ToHexString(pc.GetExternalRecordData(pc.GetRecordByPropertyID((PropertyID)id)));
            Assert.Equal(new[] { 0x001A, 0x0037, 0x0E07, 0x0E08, 0x0E17, 0x3007, 0x3008, 0x300B, 0x6833, 0x6834, 0x6835, 0x683A, 0x683C, 0x683D, 0x683F, 0x6842, 0x7003 },
                pc.GetAllProperties().Select(p => (int)p.wPropId).Order());
            Assert.Equal(Name, pc.GetStringProperty(PropertyID.PidTagSubject));
            Assert.Equal(new int?[] { 0x49, 0, 0, 8, 0 }, new[] { 0x0E07, 0x0E17, 0x6834, 0x683A, 0x7003 }.Select(p => pc.GetInt32Property((PropertyID)p)));
            Assert.Equal((PropertyTypeName.PtypGuid, Kind), (pc.GetRecordByPropertyID((PropertyID)0x6833).wPropType, Hex(0x6833)));
            Assert.Equal((PropertyTypeName.PtypBinary, Kind), (pc.GetRecordByPropertyID((PropertyID)0x683F).wPropType, Hex(0x683F)));
            Assert.Equal((32, 32), (Hex(0x6842).Length, Hex(0x300B).Length));

            // The bytes of Outlook, with another name and time.
            Assert.Equal("88D3109B3EDA796A6693909F916119E393B93C83B17D18FA", Convert.ToHexString(SHA256.HashData(Convert.FromHexString(Hex(0x6835))))[..48]);
            string xml = Encoding.UTF8.GetString(Convert.FromHexString(Hex(0x683C)));
            DateTime made = pc.GetDateTimeProperty((PropertyID)0x683D)!.Value;
            Assert.Equal(0, made.Ticks % TimeSpan.TicksPerMinute);
            Assert.InRange(made, before.AddMinutes(-1), DateTime.UtcNow);
            Assert.Contains($"<viewtime>{(long)(made - new DateTime(1601, 1, 1)).TotalMinutes}</viewtime>", xml);
            string asOutlook = xml.Replace(Name, "Sent").Replace(XDocument.Parse(xml).Root!.Element("viewtime")!.Value, "224045602");
            Assert.Equal("D17058995C97C7915B1177E801A18891E1243A98388C3CC2", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(asOutlook)))[..48]);

            Assert.Equal("0000000000000000" + Convert.ToHexString(Encoding.Unicode.GetBytes(Name)) + "0000", Convert.ToHexString(folder.PC.GetBytesProperty((PropertyID)0x36E0)));
            TableContext rows = folder.GetAssociatedContentsTable();
            Assert.Equal(new[] { 0x001A, 0x0037, 0x0E07, 0x0E17, 0x3008, 0x67F2, 0x67F3, 0x6833, 0x6834, 0x683A, 0x6842, 0x7003 },
                rows.Columns.Where(c => rows.IsCellInUse(0, c.PropertyID, c.PropertyType)).Select(c => (int)c.PropertyID).Order());
            Assert.Equal(Hex(0x6842), Convert.ToHexString(rows.GetBytesProperty(0, (PropertyID)0x6842)));
            Assert.Equal(Kind, Convert.ToHexString(rows.GetBytesProperty(0, rows.GetColumnIndexByPropertyTag((PropertyID)0x6833, PropertyTypeName.PtypGuid))));
            return 0;
        });
    }

    // Outlook has the columns twice. This reads the binary ones as they were found: no document describes them.
    [Fact]
    public void BothDescriptionsOfTheColumnsAgree()
    {
        var profile = Profile().Folder(Local + "/Sent").Finish();
        var (bytes, xml) = Open(Assert.Single(Write(Config(profile, Source(profile, Local + "/Sent", "Sent")))), file =>
        {
            PropertyContext pc = Assert.Single(Views(file.TopOfPersonalFolders.FindChildFolder("Sent"))).PC;
            return (pc.GetBytesProperty((PropertyID)0x6835), XDocument.Parse(Encoding.UTF8.GetString(pc.GetBytesProperty((PropertyID)0x683C))));
        });
        var columns = xml.Root!.Elements("column").Where(c => c.Element("heading") is not null).ToList();
        string[] shown = columns.Select(c => c.Element("heading")!.Value).ToArray();
        Assert.Equal(["Importance", "Reminder", "Icon", "Flag Status", "Attachment", "To", "Subject", "Received", "Size", "Categories"], shown);
        Assert.Equal(10, bytes[0x74]);
        int at = 0x78;
        string[] stored = ["Importance", "Reminder", "Icon", "Flag Status", "Attachment", "Subject", "Received", "Size", "Categories", "To"];
        foreach (string heading in stored)
        {
            int found = bytes.AsSpan(at).IndexOf([(byte)heading.Length, .. Encoding.ASCII.GetBytes(heading)]);
            Assert.True(found > 0, heading);
            at += found + 1 + heading.Length;
            Assert.Equal(columns[Array.IndexOf(shown, heading)].Element("width")!.Value, BitConverter.ToInt32(bytes, at + 10).ToString());
            found = bytes.AsSpan(at).IndexOf([(byte)heading.Length, .. Encoding.Unicode.GetBytes(heading)]);
            Assert.InRange(found, 1, 30);
            at += found + 1 + heading.Length * 2;
        }
        Assert.True(bytes.AsSpan().IndexOf(new byte[] { 0x1E, 0, 0, 0, 0x04, 0x0E }) > 0);      // To: PidTagDisplayTo
        Assert.Equal(-1, bytes.AsSpan().IndexOf(new byte[] { 0x1E, 0, 0, 0, 0x42, 0 }));        // From: PidTagSentRepresentingName
        // Then their order on the screen, as numbers of the stored ones, and the column that sorts them.
        int[] numbers = Enumerable.Range(0, 14).Select(i => BitConverter.ToInt32(bytes, at + 4 + i * 4)).ToArray();
        Assert.Equal([10, .. shown.Select(h => Array.IndexOf(stored, h)), 1, Array.IndexOf(stored, "Received")], numbers[..13]);
        Assert.Equal("Received", xml.Root.Element("orderby")!.Element("order")!.Element("heading")!.Value);
    }

    [Fact]
    public void OnlyOutgoingFoldersHaveIt()
    {
        var profile = Profile().Folder(Local + "/Sent").Folder(Local + "/Sent.sbd/2025").Folder(Local + "/Inbox").Folder(Local + "/Archives").Folder(Imap + "/Sendt post", SentMail).Folder(Imap + "/Sent").Finish();
        string pst = Assert.Single(Write(Config(profile, Source(profile, Local + "/Sent", "Local", "Sent"), Source(profile, Local + "/Sent.sbd/2025", "Local", "Sent", "2025"),
            Source(profile, Local + "/Inbox", "Local", "Inbox"), Source(profile, Local + "/Archives", "Local", "Archives"), Source(profile, Imap + "/Sendt post", "A", "Sendt post"), Source(profile, Imap + "/Sent", "A", "Sent"))));
        Assert.Equal(["A/Sendt post", "Local/Sent", "Local/Sent/2025"], WithView(pst));
        Assert.True(IsAccepted([pst]));
        string[] ids = Open(pst, file => Folders(file.TopOfPersonalFolders).SelectMany(f => Views(f.Folder)).SelectMany(v => new[] { 0x6842, 0x300B }.Select(p => Convert.ToHexString(v.PC.GetBytesProperty((PropertyID)p)))).ToArray());
        Assert.Equal(6, ids.Distinct().Count());
    }

    [Theory]
    [InlineData("renamed", "Old mail/2025")]
    [InlineData("both outgoing", "Mine")]
    [InlineData("with other mail", "")]
    [InlineData("other mail beside it in another case", "Mine")]
    [InlineData("second folder of the name", "Mine")]
    [InlineData("in the folder above", "Mine")]
    [InlineData("in the folder above, with other mail", "")]
    [InlineData("at the top", "")]
    [InlineData("flatten", "")]
    [InlineData("flatten only outgoing", "Imported Mail")]
    [InlineData("deleted items", "Deleted Items")]
    [InlineData("junk", "")]
    [InlineData("junk stays", "Junk Email")]
    public void TheTargetFolderDecides(string scenario, string expected)
    {
        var profile = Profile().Folder(Local + "/Sent").Folder(Local + "/Drafts").Folder(Local + "/Inbox").Finish();
        SourceConfig Sent(params string[]? to) => Source(profile, Local + "/Sent", to);
        SourceConfig Other(params string[]? to) => Source(profile, Local + "/Inbox", to);
        ConversionConfig config = Config(profile, scenario switch
        {
            "renamed" => [Sent("Old mail", "2025"), Other("Sent")],
            "both outgoing" => [Sent("Mine"), Source(profile, Local + "/Drafts", "Mine")],
            "with other mail" => [Sent("Mine"), Other("Mine")],
            "other mail beside it in another case" => [Sent("Mine"), Other("MINE")],
            "second folder of the name" => [Sent(FolderSegment.Numbered("Mine", 2)), Other("Mine")],
            "in the folder above" => [Sent("Mine", FolderSegment.InFolderAbove("Mine"))],
            "in the folder above, with other mail" => [Sent("Mine", FolderSegment.InFolderAbove("Mine")), Other("Mine")],
            "at the top" => [Sent(FolderSegment.InFolderAbove("Top"))],
            "flatten" => [Sent(null), Other(null)],
            "flatten only outgoing" => [Sent(null)],
            "deleted items" => [Sent("Deleted Items")],
            _ => [Sent("Junk Email")],
        });
        if (scenario.StartsWith("flatten")) config.Outputs[0].FolderMapping = FolderMappingMode.Flatten;
        config.JunkHandling = scenario == "junk" ? JunkHandlingMode.Folder : JunkHandlingMode.Off;
        string pst = Assert.Single(Write(config));
        Assert.Equal(expected.Length == 0 ? [] : new[] { expected }, WithView(pst));
        Assert.True(IsAccepted([pst]));
        if (scenario == "second folder of the name")
            Assert.EndsWith("Sent", Open(pst, f => Folders(f.TopOfPersonalFolders).Single(x => Views(x.Folder).Length > 0).Folder.GetMessage(0).PC.GetStringProperty(PropertyID.PidTagSubject)));
    }

    [Fact]
    public void EveryPartAndEveryEmptyFolderHasIt()
    {
        var profile = Profile().Folder(Local + "/Sent").Folder(Local + "/Drafts").Folder(Local + "/Inbox").Finish();
        List<string> files = Write(Config(profile, Source(profile, Local + "/Sent", "Sent"), Source(profile, Local + "/Inbox", "Inbox"), Source(profile, Local + "/Drafts", "Drafts")), size: 1);
        Assert.Equal(3, files.Count);
        Assert.Equal(["Drafts", "Sent"], WithView(files[0]));      // the empty ones are made with the first part
        Assert.Empty(WithView(files[1]));
        Assert.Equal(["Drafts"], WithView(files[2]));
        Assert.True(IsAccepted(files));
        Assert.False(IsAccepted([files[0], files[2], files[1]]));
    }

    [Fact]
    public void AFolderThatIsNotThereIsFound()
    {
        var profile = Profile().Folder(Local + "/Sent").Finish();
        string pst = Assert.Single(Write(Config(profile, Source(profile, Local + "/Sent", "Sent"))));
        IReadOnlySet<uint> expected = Assert.Single(_writer.ExpectedViews);
        Assert.True(Open(pst, f => OutgoingViews.IsRight(f, expected)));
        Assert.False(Open(pst, f => OutgoingViews.IsRight(f, new HashSet<uint>(expected) { 0x9002 })));
    }

    [Theory]
    [InlineData("nothing", true)]
    [InlineData("no name on the folder", false)]
    [InlineData("other name on the folder", false)]
    [InlineData("name on another folder", false)]
    [InlineData("view in another folder", false)]
    [InlineData("two views", false)]
    [InlineData("class", false)]
    [InlineData("subject", false)]
    [InlineData("columns", false)]
    [InlineData("xml", false)]
    [InlineData("time", false)]
    [InlineData("id", false)]
    [InlineData("no id", false)]
    [InlineData("id of another view", false)]
    [InlineData("search key of another view", false)]
    [InlineData("kind", false)]
    [InlineData("number", false)]
    [InlineData("no version", false)]
    [InlineData("row", false)]
    [InlineData("time in the row", false)]
    [InlineData("kind in the row", false)]
    public void ADamagedViewIsFound(string damage, bool right)
    {
        var profile = Profile().Folder(Local + "/Sent").Folder(Local + "/Drafts").Folder(Local + "/Inbox").Finish();
        string pst = Assert.Single(Write(Config(profile, Source(profile, Local + "/Sent", "Sent"), Source(profile, Local + "/Inbox", "Inbox"), Source(profile, Local + "/Drafts", "Drafts"))));
        var file = new PSTFile(pst, FileAccess.ReadWrite);
        try
        {
            file.BeginSavingChanges();
            PSTFolder sent = file.TopOfPersonalFolders.FindChildFolder("Sent"), inbox = file.TopOfPersonalFolders.FindChildFolder("Inbox"), drafts = file.TopOfPersonalFolders.FindChildFolder("Drafts");
            MessageObject view = sent.GetAssociatedMessage(0), other = drafts.GetAssociatedMessage(0);
            TableContext rows = sent.GetAssociatedContentsTable();
            byte[] Changed(int id) { byte[] value = view.PC.GetBytesProperty((PropertyID)id).ToArray(); value[value.Length / 2] ^= 1; return value; }
            switch (damage)
            {
                case "no name on the folder": sent.PC.RemoveProperty((PropertyID)0x36E0); break;
                case "other name on the folder": sent.PC.SetBytesProperty((PropertyID)0x36E0, [.. new byte[8], .. Encoding.Unicode.GetBytes("Compact\0")]); break;
                case "name on another folder": inbox.PC.SetBytesProperty((PropertyID)0x36E0, sent.PC.GetBytesProperty((PropertyID)0x36E0)); break;
                case "view in another folder": case "two views":
                    PSTFolder folder = damage == "two views" ? sent : inbox;
                    MessageObject added = MessageObject.CreateNewAssociatedMessage(file, FolderItemTypeName.Note, folder.NodeID);
                    added.PC.SetStringProperty(PropertyID.PidTagMessageClass, Class);
                    added.PC.SetStringProperty(PropertyID.PidTagSubject, Name);
                    added.SaveChanges();
                    folder.AddAssociatedMessage(added);
                    break;
                case "class": view.PC.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.Microsoft.FolderDesign"); break;
                case "subject": view.PC.SetStringProperty(PropertyID.PidTagSubject, "Compact"); break;
                case "columns": view.PC.SetBytesProperty((PropertyID)0x6835, Changed(0x6835)); break;
                case "xml": view.PC.SetBytesProperty((PropertyID)0x683C, Changed(0x683C)); break;
                case "time": view.PC.SetDateTimeProperty((PropertyID)0x683D, view.PC.GetDateTimeProperty((PropertyID)0x683D)!.Value.AddMinutes(1)); break;
                case "id": view.PC.SetBytesProperty((PropertyID)0x6842, Changed(0x6842)); break;
                case "no id": view.PC.RemoveProperty((PropertyID)0x6842); break;
                case "id of another view":
                    view.PC.SetBytesProperty((PropertyID)0x6842, other.PC.GetBytesProperty((PropertyID)0x6842));
                    rows.SetBytesProperty(0, (PropertyID)0x6842, other.PC.GetBytesProperty((PropertyID)0x6842));
                    break;
                case "search key of another view": view.PC.SetBytesProperty(PropertyID.PidTagSearchKey, other.PC.GetBytesProperty(PropertyID.PidTagSearchKey)); break;
                case "kind": view.PC.SetExternalProperty((PropertyID)0x6833, PropertyTypeName.PtypGuid, new byte[16]); break;
                case "number": view.PC.SetInt32Property((PropertyID)0x6834, 1); break;
                case "no version": view.PC.RemoveProperty((PropertyID)0x683A); break;
                case "row": rows.SetStringProperty(0, PropertyID.PidTagSubject, "Compact"); break;
                case "time in the row": rows.SetDateTimeProperty(0, PropertyID.PidTagLastModificationTime, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)); break;
                case "kind in the row": rows.SetGuidProperty(0, (PropertyID)0x6833, new byte[16]); break;
            }
            // SaveChanges of an item writes the time of now, and that alone would be found.
            view.PC.SaveChanges(view.NodeID);
            if (damage is not ("view in another folder" or "two views")) rows.SaveChanges(sent.GetAssociatedContentsTableNodeID());
            sent.PC.SaveChanges(sent.NodeID);
            inbox.PC.SaveChanges(inbox.NodeID);
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }
        Assert.Equal(right, IsAccepted([pst]));
    }
}
