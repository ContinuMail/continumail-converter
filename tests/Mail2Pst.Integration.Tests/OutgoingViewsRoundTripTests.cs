// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using Mail2Pst.TestSupport;
using PSTFileFormat;
using Xunit;
using static Mail2Pst.TestSupport.OutgoingProfile;

namespace Mail2Pst.Integration.Tests;

/// <summary>From a profile on the disk to finished PST files, and what the other commands do with them. tools/fidelity/outgoing.py compares every value.</summary>
public sealed class OutgoingViewsRoundTripTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cm-outgoing-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private OutgoingProfile Profile() => new OutgoingProfile(Path.Combine(_dir, "profile")).Accounts();

    private IReadOnlyList<string> Convert(OutgoingProfile profile, int size = 1000)
    {
        ConversionConfig config = ConfigFromDiscovery.Build(MailProfileDiscovery.Discover(profile.Root));
        config.Outputs[0].MaxSizeMB = size;
        var (files, report) = RoundTripHarness.Convert(config, Path.Combine(_dir, "out"));
        Assert.DoesNotContain(report.Issues, i => i.Code == "readback-mismatch");
        return files;
    }

    private static (string Folder, string Id)[] Views(string pst)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        try { return Of(file.TopOfPersonalFolders, "").ToArray(); }
        finally { file.CloseFile(); }

        static IEnumerable<(string, string)> Of(PSTFolder folder, string above) => folder.GetChildFolders().SelectMany(f => Of(f, above + f.DisplayName + "/").Concat(
            Enumerable.Range(0, f.AssociatedMessageCount).Select(f.GetAssociatedMessage).Where(m => m.PC.GetStringProperty(PropertyID.PidTagMessageClass) == "IPM.Microsoft.FolderDesign.NamedView")
                .Select(m => (above + f.DisplayName, System.Convert.ToHexString(m.PC.GetBytesProperty((PropertyID)0x6842))))));
    }

    [Fact]
    public void AProfileGetsTheViewWhereThunderbirdShowsTheRecipient()
    {
        var profile = Profile().Pref("mail.identity.id3.fcc_folder", OfPop + "Mine")
            .Folder(Local + "/Inbox").Folder(Local + "/Sent").Folder(Local + "/Sent.sbd/2025").Folder(Local + "/Unsent Messages", mails: 0).Folder(Local + "/Archives")
            .Folder(Imap + "/INBOX", Inbox).Folder(Imap + "/Sendt post", Mailbox, SentMail).Folder(Imap + "/Sent", Mailbox, Mailbox).Folder(Pop + "/Inbox").Folder(Pop + "/Mine").Folder(Pop + "/Other").Finish();
        string pst = Assert.Single(Convert(profile));
        Assert.Equal(["Local Folders/Sent", "Local Folders/Sent/2025", "Local Folders/Unsent Messages", "imap.example.com/Sendt post", "pop.example.org/Mine"], Views(pst).Select(v => v.Folder).Order(StringComparer.Ordinal));

        var export = new PstExportRunner().Run(pst, Path.Combine(_dir, "export"), includeEmpty: true);
        Assert.All(export.Issues, i => Assert.Equal("read-state-missing", i.Code));      // the files do not say it
        Assert.Equal(10, export.MessagesExported);      // one in each folder but the empty one
        string copy = Path.Combine(_dir, "copy.pst");
        CleanCopy.Make(pst, copy);
        Assert.Equal(Views(pst), Views(copy));
        if (PstValidatorRunner.ValidatorPath is not null) Assert.Empty(PstValidatorRunner.Run(pst, TimeSpan.FromSeconds(60)).Errors);
    }

    [Fact]
    public void EveryPartOfASplitMailboxHasItsOwnViews()
    {
        var profile = Profile().Folder(Local + "/Inbox").Folder(Local + "/Sent").Folder(Local + "/Drafts").Finish();
        string mail = "From - Tue Dec 01 10:00:00 2026\r\nMessage-ID: <{0}@example.com>\r\nFrom: a@example.com\r\nTo: b@example.org\r\nSubject: s\r\n\r\n" + string.Concat(Enumerable.Repeat(new string('x', 70) + "\r\n", 8000)) + "\r\n";
        foreach (string folder in new[] { "Inbox", "Sent" })
            File.WriteAllText(profile.At(Local + "/" + folder), string.Concat(Enumerable.Range(0, 5).Select(i => mail.Replace("{0}", folder + i))));
        IReadOnlyList<string> files = Convert(profile, size: 2);
        Assert.True(files.Count > 2, files.Count + " parts");
        var views = files.Select(Views).ToList();
        Assert.Equal(["Local Folders/Drafts", "Local Folders/Sent"], views[0].Select(v => v.Folder).Order());
        Assert.Contains(views.Skip(1), v => v.Any(f => f.Folder == "Local Folders/Sent"));
        Assert.All(views.SelectMany(v => v), v => Assert.DoesNotContain("Inbox", v.Folder));
        Assert.Distinct(views.SelectMany(v => v).Select(v => v.Id));
    }
}
