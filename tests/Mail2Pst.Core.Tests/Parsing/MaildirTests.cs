// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Msf;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Scanning;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing;

/// <summary>Folders in which Thunderbird keeps every mail in a file of its own. The profile was made by Thunderbird 162.</summary>
public sealed class MaildirTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cm-maildir-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private const string Account = "Mail/maria.example.com/";

    private string Profile()
    {
        string profile = Path.Combine(_dir, "profile");
        if (!Directory.Exists(profile)) ZipFile.ExtractToDirectory(Path.Combine(AppContext.BaseDirectory, "fixtures", "thunderbird-maildir", "profile.zip"), profile);
        return profile;
    }

    private string Archive => Path.Combine(Profile(), Account, "Archive");
    private string ArchiveFile(int number) => Directory.GetFiles(Path.Combine(Archive, "cur")).Single(f => f.Contains($"Q{number}."));

    private static string Text(string subject, string more = "", string body = "Text\r\n") =>
        $"From: a@example.com\r\nTo: b@example.org\r\nSubject: {subject}\r\nMessage-ID: <{subject}@example.com>\r\nDate: Tue, 05 Mar 2024 10:00:00 +0100\r\n{more}\r\n{body}";

    private string Folder(params (string Name, string Content)[] files)
    {
        string folder = Path.Combine(_dir, "Box");
        foreach (string part in new[] { "cur", "tmp" }) Directory.CreateDirectory(Path.Combine(folder, part));
        foreach (var (name, content) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, name))!);
            File.WriteAllText(Path.Combine(folder, name), content, Encoding.Latin1);
        }
        return folder;
    }

    private static List<ParseResult> Read(string folder) => ParserRegistry.Get("maildir", keepOriginals: true).Parse(folder).ToList();
    private static byte[] Original(MailMessage mail)
    {
        var target = new MemoryStream();
        Assert.True(mail.Kept!.WriteTo(i => mail.StoredFiles.ElementAt(i).File.Content.OpenRead(), target));
        return target.ToArray();
    }

    /// <summary>Every mail of a folder with its state, as the conversion takes it over.</summary>
    private static (Dictionary<string, MailMessage> Mails, SourceEnrichmentContext? Index) Apply(string folder, string? msf)
    {
        var options = new MsfEnrichmentOptions { TagResolver = new DefaultMsfTagResolver(), DropExpunged = true };
        var index = SourceEnrichmentContext.TryCreate(new SourceConfig { Path = folder, Type = "maildir", MsfPath = msf }, options, new ConversionReport());
        var mails = new Dictionary<string, MailMessage>();
        foreach (MailMessage mail in Read(folder).Where(r => r.Success).Select(r => r.Message!))
        {
            index?.Found(mail);
            if ((index?.Judge(mail) ?? SourceEnrichmentContext.Judge(mail, true)) == OrphanVerdict.DropDeleted || index?.Apply(mail) == false) continue;
            string name = mail.Subject!;
            while (!mails.TryAdd(name, mail)) name += "'";
        }
        return (mails, index);
    }

    [Theory]
    [InlineData("Text\r\n")]
    [InlineData("Text\r\n\r\n\r\n")]
    [InlineData("no end")]
    [InlineData("")]
    [InlineData("\r\nFrom here is text\r\n>From there too\r\n\r\nFrom - Tue Mar 05 11:00:00 2024\r\nSubject: also text\r\n\r\nx")]
    public void EveryByteOfTheFile_IsTheMail(string body)
    {
        string text = Text("a", body: body);
        foreach (string content in new[] { text, text.Replace("\r\n", "\n") })
        {
            MailMessage mail = Assert.Single(Read(Folder(("cur/1.eml", content)))).Message!;
            Assert.Equal(Encoding.Latin1.GetBytes(content), Original(mail));
        }
    }

    [Fact]
    public void Mails_ComeInTheOrderOfTheirDelivery()
    {
        string folder = Folder(("cur/1700000000.M5P1Q10.HOST.eml", Text("third")), ("cur/1700000000.M5P1Q9.HOST.eml", Text("second")),
            ("cur/999999999.M9P1Q1.HOST.eml", Text("first")), ("cur/other", Text("last")));
        Assert.Equal(["first", "second", "third", "last"], Read(folder).Select(r => r.Message!.Subject));
        Assert.Equal(4, ParserRegistry.Get("maildir").CountMessages(folder));
    }

    /// <summary>A name with digits of another script tells no time, as any other name.</summary>
    [Fact]
    public void AMailWithOtherDigitsInItsName_ComesLast()
    {
        string folder = Folder(("cur/1700000000.M5P1Q10.HOST.eml", Text("first")), ("cur/\u0661\u0667.eml", Text("last")));
        Assert.Equal(["first", "last"], Read(folder).Select(r => r.Message!.Subject));
    }

    [Fact]
    public void EveryMailFile_IsRead_AndNoOther()
    {
        string folder = Folder(("cur/a", Text("noext")), ("cur/.b.eml", Text("dot")), ("cur/3,S=5;2,FS", Text("marks")), ("new/4.eml", Text("new")),
            ("tmp/5.eml", Text("tmp")), ("cur/below/6.eml", Text("below")), ("7.eml", Text("loose")));
        Assert.Equal(["dot", "marks", "new", "noext"], Read(folder).Select(r => r.Message!.Subject).Order(StringComparer.Ordinal));
        Assert.Equal(3, MaildirStore.NotRead(folder));
    }

    [Fact]
    public void AFileThatCannotBeRead_IsReported_AndTheOthersAreRead()
    {
        string folder = Folder(("cur/1.eml", Text("one")), ("cur/2.eml", ""), ("cur/3.eml", Text("three")), ("cur/4.eml", Text("four")));
        using var locked = new FileStream(Path.Combine(folder, "cur/3.eml"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        List<ParseResult> read = Read(folder);
        Assert.Equal([true, false, false, true], read.Select(r => r.Success));
        Assert.Equal(["message-parse-failed", "message-read-failed"], read.Where(r => !r.Success).Select(r => r.ErrorCode));
    }

    [Fact]
    public void AFileThatGoesAwayMeanwhile_IsReported()
    {
        string folder = Folder(("cur/1.eml", Text("one")), ("cur/2.eml", Text("two")));
        using IEnumerator<ParseResult> mails = ParserRegistry.Get("maildir").Parse(folder).GetEnumerator();
        Assert.True(mails.MoveNext());
        File.Delete(Path.Combine(folder, "cur/2.eml"));
        Assert.True(mails.MoveNext());
        Assert.Equal((false, "message-read-failed"), (mails.Current.Success, mails.Current.ErrorCode));
    }

    [Fact]
    public void ALineOfAnMbox_BeforeTheMail_IsNoPartOfIt()
    {
        MailMessage mail = Assert.Single(Read(Folder(("cur/1.eml", "From - Tue Mar 05 11:00:00 2024\r\n" + Text("a"))))).Message!;
        Assert.Equal(("a", null), (mail.Subject, mail.Kept));     // and the run says that this original is not kept
    }

    [Fact]
    public void TheIndexOfThunderbird_GivesEveryMailItsState()
    {
        var (mails, index) = Apply(Archive, Archive + ".msf");
        Assert.Equal(16, mails.Count);
        Assert.Equal(["M1", "M13", "M16"], mails.Where(m => m.Value.IsRead).Select(m => m.Key).Order(StringComparer.Ordinal));
        Assert.Equal(["M2"], mails.Where(m => m.Value.IsFlagged).Select(m => m.Key));
        Assert.Equal(["M3"], mails.Where(m => m.Value.IsReplied).Select(m => m.Key));
        Assert.Equal(["M4"], mails.Where(m => m.Value.IsForwarded).Select(m => m.Key));
        Assert.Contains(mails["M5"].TagKeys, t => t.Key == "$label1");
        Assert.Equal((MailImportance.High, true), (mails["M6"].Importance, mails["M7"].IsJunk));
        // Two mails with one Message-ID, of which one was read, and one mail without any.
        Assert.Equal((true, false), (mails["M13"].IsRead, mails["M13'"].IsRead));
        Assert.All(mails.Values, m => Assert.Equal(ReadStateSource.Index, m.ReadStateSource));
        Assert.Equal((0, 0), (index!.NotInFile, index.Result.Unassigned));
    }

    [Fact]
    public void AListedMailWithoutItsFile_IsMissing_AndAnUnlistedFileIsKept()
    {
        File.Delete(ArchiveFile(3));
        File.WriteAllText(Path.Combine(Archive, "cur", "1900000000.eml"), Text("unlisted"));
        Directory.CreateDirectory(Path.Combine(Archive, "new"));
        File.WriteAllText(Path.Combine(Archive, "new", "1900000001.eml"), Text("fresh"));
        var (mails, index) = Apply(Archive, Archive + ".msf");
        Assert.Equal((17, 1, 0), (mails.Count, index!.NotInFile, index.Result.Unassigned));
        Assert.True(mails["M1"].IsRead);
        Assert.Equal([OrphanVerdict.KeepUnindexed, OrphanVerdict.KeepUnindexed, OrphanVerdict.Keep], new[] { "unlisted", "fresh", "M1" }.Select(s => index.Judge(mails[s])));
    }

    private const string Dict = "< <(a=c)> (80=ns:msg:db:row:scope:msgs:all)(96=ns:msg:db:table:kind:msgs)(88=flags)(89=message-id)(A0=storeToken) >\n";

    private static string Index(string folder, params (string Flags, string Id, string? File)[] rows)
    {
        File.WriteAllText(folder + ".msf", Dict + "{1:^80 {(k^96:c)} " + string.Concat(rows.Select((r, i) => $"[{i + 1}(^88={r.Flags})(^89={r.Id}){(r.File is null ? "" : $"(^A0={r.File})")}]")) + "}");
        return folder + ".msf";
    }

    // The index names the file of each mail. No other file can stand in for one that is gone, whatever its Message-ID.
    [Theory]
    [InlineData("new")]        // another mail
    [InlineData("no id")]
    [InlineData("same id")]    // a copy, or another mail that says that it is the same
    [InlineData("empty")]      // and this one cannot be read
    public void AFileThatTheIndexDoesNotKnow_DoesNotHideAMissingMail(string kind)
    {
        foreach (string gone in new[] { "md5:abc", "gone@example.com" })
        {
            string text = kind switch
            {
                "new" => Text("other"),
                "no id" => Text("other").Replace("Message-ID: <other@example.com>\r\n", ""),
                "same id" => Text("other").Replace("<other@", "<gone@"),
                _ => "",
            };
            string folder = Folder(("cur/1.eml", Text("a")), ("cur/3.eml", text));
            var (mails, index) = Apply(folder, Index(folder, ("1", "a@example.com", "1.eml"), ("5", gone, "2.eml")));
            Assert.Equal(1, index!.Missing(kind == "empty" ? 1 : 0));
            Assert.True(mails["a"].IsRead);
            // What the index says of the mail that is gone is not said of this one.
            if (kind != "empty") Assert.Equal((false, ReadStateSource.None, OrphanVerdict.KeepUnindexed), (mails["other"].IsFlagged, mails["other"].ReadStateSource, index.Judge(mails["other"])));
        }
    }

    [Fact]
    public void AListedFileThatCannotBeRead_IsNotAlsoMissing()
    {
        string folder = Folder(("cur/1.eml", ""));
        Assert.Equal(0, Apply(folder, Index(folder, ("1", "a@example.com", "1.eml"))).Index!.Missing(1));
        Assert.Equal(1, Apply(folder, Index(folder, ("1", "a@example.com", "1.eml"), ("1", "b@example.com", null))).Index!.Missing(1));
    }

    [Fact]
    public void AStateBelongsToTheFileThatTheIndexNames()
    {
        string folder = Folder(("cur/1.eml", Text("one", "X-A: 1\r\n")), ("cur/2.eml", Text("two").Replace("<two@", "<one@")), ("new/3.eml", Text("three").Replace("<three@", "<one@")));
        var (mails, index) = Apply(folder, Index(folder, ("5", "one@example.com", "1.eml")));
        Assert.Equal([(true, true), (false, false), (false, false)], new[] { "one", "two", "three" }.Select(m => (mails[m].IsRead, mails[m].IsFlagged)));
        Assert.Equal([OrphanVerdict.Keep, OrphanVerdict.KeepUnindexed, OrphanVerdict.KeepUnindexed], new[] { "one", "two", "three" }.Select(m => index!.Judge(mails[m])));
    }

    [Fact]
    public void AMailThatTheIndexKnowsByItsId_IsNotCalledUnlisted()
    {
        string folder = Folder(("cur/1.eml", Text("a")), ("cur/2.eml", Text("b")));
        var (mails, index) = Apply(folder, Index(folder, ("1", "a@example.com", "1.eml"), ("4", "b@example.com", null)));
        Assert.Equal((true, OrphanVerdict.Keep, 0), (mails["b"].IsFlagged, index!.Judge(mails["b"]), index.NotInFile));
    }

    // Thunderbird writes these lines when it saves a mail, and never again where every mail has a file.
    [Theory]
    [InlineData("0000", false, ReadStateSource.None)]
    [InlineData("0001", true, ReadStateSource.Header)]
    public void ALineThatSaysUnread_IsNoProofHere(string status, bool read, ReadStateSource source)
    {
        string text = $"X-Mozilla-Status: {status}\r\nX-Mozilla-Status2: 00000000\r\n" + Text("a");
        MailMessage mail = Assert.Single(Read(Folder(("cur/1.eml", text)))).Message!;
        Assert.Equal((read, source), (mail.IsRead, mail.ReadStateSource));
        // Without a state of Thunderbird the label of Gmail says it.
        mail = Assert.Single(Read(Folder(("cur/1.eml", text.Replace("Subject:", "X-Gmail-Labels: Inbox,Unread\r\nSubject:"))))).Message!;
        Assert.Equal((read, read ? ReadStateSource.Header : ReadStateSource.Gmail), (mail.IsRead, mail.ReadStateSource));
    }

    [Fact]
    public void AByteOrderMark_CostsNoField()
    {
        ParseResult one = Assert.Single(Read(Folder(("cur/1.eml", "\u00EF\u00BB\u00BF" + Text("a")))));
        Assert.Equal(("a@example.com", "a", null), (one.Message!.From?.Email, one.Message.Subject, one.Message.Kept));
        Assert.Contains(one.Warnings.Classified(), w => w.Code == "source-data-damaged");
    }

    [Fact]
    public void AnEmptyLineFirst_IsReported_AndEveryByteIsKept()
    {
        ParseResult one = Assert.Single(Read(Folder(("cur/1.eml", "\r\n" + Text("a")))));
        Assert.Null(one.Message!.Subject);       // so it is in Thunderbird too: what follows is the text
        Assert.Contains(one.Warnings.Classified(), w => w.Code == "source-data-damaged");
        Assert.Equal("\r\n" + Text("a"), Encoding.Latin1.GetString(Original(one.Message)));
    }

    // It can only be read with other line ends, so nobody may say that every byte came back.
    [Fact]
    public void AFileWithOnlyCarriageReturns_HasNoOriginal()
    {
        MailMessage mail = Assert.Single(Read(Folder(("cur/1.eml", Text("a").Replace("\r\n", "\r"))))).Message!;
        Assert.Equal(("a", null), (mail.Subject, mail.Kept));
    }

    [Fact]
    public void AFolderWithoutItsPartForMail_CannotBeRead()
    {
        string folder = Folder();
        Directory.Delete(Path.Combine(folder, "cur"));
        Assert.Throws<DirectoryNotFoundException>(() => Read(folder));
    }

    [Fact]
    public void ALinkBelow_IsAFileThatWasNotRead()
    {
        string folder = Folder(("cur/1.eml", Text("a")), ("tmp/below/2.eml", Text("b"))), outside = Path.Combine(_dir, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "9.eml"), Text("c"));
        if (OperatingSystem.IsWindows())
        {
            using var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", Path.Combine(folder, "tmp", "below", "link"), outside]) { CreateNoWindow = true, RedirectStandardOutput = true })!;
            made.WaitForExit();
        }
        else Directory.CreateSymbolicLink(Path.Combine(folder, "tmp", "below", "link"), outside);
        Assert.Equal(2, MaildirStore.NotRead(folder));
        Directory.Delete(Path.Combine(folder, "tmp", "below", "link"));      // the link, not what it leads to
        Assert.True(File.Exists(Path.Combine(outside, "9.eml")));
    }

    [Theory]
    [InlineData(true, "new/1.eml")]
    [InlineData(true, "cur/1.eml", ".DS_Store")]
    [InlineData(true, "cur/1.eml", "cur/cur/2.eml", "tmp/x")]       // one file is not where a mail belongs
    [InlineData(false, "cur/cur/1.eml", "cur/tmp/x", "tmp/cur/2.eml")]      // folders with these names
    [InlineData(false, "new/1.eml", "Inbox/cur/2.eml")]
    [InlineData(false, "cur/1.eml", "notes.txt")]
    public void AFolderOfMail_IsKnownByItsParts(bool mail, params string[] files)
    {
        string folder = Path.Combine(_dir, "Any");
        foreach (string file in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, file))!);
            File.WriteAllText(Path.Combine(folder, file), Text("x"));
        }
        Assert.Equal(mail, MaildirStore.Is(folder));
    }

    // Labels need a look at the whole folder. One is enough, however many parts are read side by side.
    [Fact]
    public void Scan_LooksForTheLanguageOnce()
    {
        string folder = Folder(("cur/1.eml", Text("a", "X-Gmail-Labels: Posteingang,Ungelesen\r\n")), ("cur/2.eml", Text("b", "X-Gmail-Labels: Posteingang,Arbeit\r\n")));
        var context = new MboxParser.FolderContext(folder);
        List<MaildirStore.MailFile> files = MaildirStore.Files(folder);
        MaildirParser.ForScan.ScanFiles(context, folder, files, 0, 1, _ => { });
        Mail2Pst.Core.Parsing.Mime.GmailLabels.Found known = context.Labels();
        MaildirParser.ForScan.ScanFiles(context, folder, files, 1, 2, _ => { });
        Assert.Same(known, context.Labels());
    }

    [Fact]
    public void WithoutAnIndex_OnlyWhatStandsInTheMailCounts()
    {
        var (mails, _) = Apply(Archive, null);
        Assert.Equal(["M16"], mails.Where(m => m.Value.IsRead).Select(m => m.Key));
        Assert.Equal(["$label2"], mails["M16"].MozillaKeywords);
        Assert.Equal(ReadStateSource.None, mails["M1"].ReadStateSource);
    }

    [Fact]
    public void AMailThatIsMarkedAsDeleted_IsDeleted_UnlessTheIndexListsIt()
    {
        string marked = "X-Mozilla-Status: 0009\r\nX-Mozilla-Status2: 00000000\r\n";
        File.WriteAllText(ArchiveFile(1), marked + File.ReadAllText(ArchiveFile(1)));
        File.WriteAllText(Path.Combine(Archive, "cur", "1900000000.eml"), marked + Text("gone"));
        var (mails, _) = Apply(Archive, Archive + ".msf");
        Assert.DoesNotContain("gone", mails.Keys);
        Assert.Equal((false, false), (mails["M0"].IsExpunged, mails["M0"].IsRead));
    }

    [Fact]
    public void TwoRowsForOneFile_ThatDiffer_AreNoState()
    {
        const string dict = "< <(a=c)> (80=ns:msg:db:row:scope:msgs:all)(96=ns:msg:db:table:kind:msgs)(88=flags)(89=message-id)(A0=storeToken) >\n";
        string folder = Folder(("cur/1.eml", Text("a")), ("cur/2.eml", Text("b")));
        File.WriteAllText(folder + ".msf", dict + "{1:^80 {(k^96:c)} [1(^88=1)(^89=a@example.com)(^A0=1.eml)] [2(^88=0)(^89=a@example.com)(^A0=1.eml)] [3(^88=1)(^89=b@example.com)(^A0=2.eml)] [4(^88=1)(^89=b@example.com)(^A0=2.eml)]}");
        var (mails, index) = Apply(folder, folder + ".msf");
        Assert.Equal((ReadStateSource.None, true), (mails["a"].ReadStateSource, mails["b"].IsRead));
        Assert.Equal((0, 1), (index!.NotInFile, index.Result.Unassigned));
    }

    [Fact]
    public void AnIndexWithPlacesOfAnMbox_IsJoinedByMessageId()
    {
        const string dict = "< <(a=c)> (80=ns:msg:db:row:scope:msgs:all)(96=ns:msg:db:table:kind:msgs)(88=flags)(89=message-id)(A0=storeToken) >\n";
        string folder = Folder(("cur/1.eml", Text("a")), ("cur/2.eml", Text("b")));
        File.WriteAllText(folder + ".msf", dict + "{1:^80 {(k^96:c)} [1(^88=1)(^89=b@example.com)(^A0=0)] [2(^88=4)(^89=a@example.com)(^A0=512)]}");
        var (mails, index) = Apply(folder, folder + ".msf");
        Assert.Equal((false, true, true, false), (mails["a"].IsRead, mails["a"].IsFlagged, mails["b"].IsRead, mails["b"].IsFlagged));
        Assert.Equal(0, index!.NotInFile);
    }

    [Fact]
    public void MailOfAServer_ThatIsNotOnThisComputer_IsMissing_AndTheOtherKeepsItsState()
    {
        const string dict = "< <(a=c)> (80=ns:msg:db:row:scope:msgs:all)(96=ns:msg:db:table:kind:msgs)(88=flags)(89=message-id)(A0=storeToken) >\n";
        string folder = Folder(("cur/1.eml", Text("a").Replace("Message-ID: <a@example.com>\r\n", "")));
        File.WriteAllText(folder + ".msf", dict + "{1:^80 {(k^96:c)} [1(^88=81)(^89=md5:x)(^A0=1.eml)] [2(^88=0)(^89=z@example.com)]}");
        var (mails, index) = Apply(folder, folder + ".msf");
        Assert.Equal((true, ReadStateSource.Index, 1, 0), (mails["a"].IsRead, mails["a"].ReadStateSource, index!.NotInFile, index.Result.Unassigned));
    }

    [Fact]
    public void Discovery_FindsEveryFolder_WithItsNameAndItsMail()
    {
        DiscoveryResult found = MailProfileDiscovery.Discover(Profile());
        var folders = found.Sources.Where(s => s.Type == "maildir").ToDictionary(s => string.Join("/", s.TargetFolderPath.Skip(1).Select(FolderSegment.Name)), s => (s.State, s.ListedMessages));
        Assert.Equal((FolderState.Ok, null), folders["Archive"]);
        Assert.Equal((FolderState.Ok, null), folders["Ærø & Ål"]);
        Assert.Equal((FolderState.Ok, null), folders["With mail and sub"]);
        foreach (string empty in new[] { "Empty", "cur", "Backup.dat", "Case", "Inbox", "With mail and sub/Below", "With mail and sub/Below/Deeper", "a/b: c?" })
            Assert.Equal((FolderState.Empty, 0), folders[empty]);
        Assert.Equal(12, folders.Count);
        Assert.All(found.Sources.Where(s => s.Type == "maildir"), s => Assert.NotNull(s.MsfPath));
        Assert.Contains(found.Sources, s => s.Type == "mbox");      // Local Folders
        Assert.DoesNotContain(found.Warnings, w => w.Code is "maildir" or "orphan-msf" or "unexpected-subdirectory");
    }

    [Fact]
    public void AFolderOfItsOwn_IsOneSource()
    {
        DiscoveredSource only = Assert.Single(MailTreeDiscovery.Discover(Archive).Sources);
        Assert.Equal(("maildir", Path.GetFullPath(Archive), Path.GetFullPath(Archive) + ".msf"), (only.Type, only.Path, only.MsfPath));
        Assert.Equal(["Archive"], only.TargetFolderPath);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("/.")]
    public void AFolderOfItsOwn_ComesWithItsIndexAndTheFoldersBelowIt(string end)
    {
        string folder = Folder(("cur/1.eml", Text("a")), ("../Box.sbd/Sub/cur/2.eml", Text("b")), ("../Box.sbd/Sub/tmp/x", ""), ("../Other/cur/3.eml", Text("c")));
        Index(folder, ("1", "a@example.com", "1.eml"));
        DiscoveryResult found = MailProfileDiscovery.Discover(folder + end);
        Assert.Equal(["Box", "Box/Sub"], found.Sources.Select(s => string.Join("/", s.TargetFolderPath)));
        Assert.Equal(Path.GetFullPath(folder) + ".msf", found.Sources[0].MsfPath);
    }

    // "Mail" is also the name of the folder in which a profile has its accounts.
    [Theory]
    [InlineData("Mail")]
    [InlineData("ImapMail")]
    public void AFolderOfMailWithTheNameOfAStore_IsAFolder(string name)
    {
        string account = Path.Combine(_dir, "mail.example.com");
        foreach (string folder in new[] { "Inbox", name, "Sent" })
            foreach (string part in new[] { "cur", "tmp" }) Directory.CreateDirectory(Path.Combine(account, folder, part));
        File.WriteAllText(Path.Combine(account, name, "cur", "1.eml"), Text("a"));
        Assert.Equal(new[] { "Inbox", name, "Sent" }.Order(StringComparer.OrdinalIgnoreCase), MailProfileDiscovery.Discover(account).Sources.Select(s => s.TargetFolderPath[^1]));
        DiscoveredSource own = Assert.Single(MailProfileDiscovery.Discover(Path.Combine(account, name)).Sources);
        Assert.Equal(("maildir", name), (own.Type, own.TargetFolderPath[^1]));
    }

    [Fact]
    public void AFolderWithFilesInOtherPlaces_IsNotCalledEmpty()
    {
        string folder = Folder(("tmp/2.eml", Text("a")), ("cur/below/3.eml", Text("b")));
        Assert.Equal(FolderState.NotRead, Assert.Single(MailTreeDiscovery.Discover(folder).Sources).State);
        Directory.Delete(Path.Combine(folder, "cur", "below"), true);
        File.Delete(Path.Combine(folder, "tmp", "2.eml"));
        Assert.Equal(FolderState.Empty, Assert.Single(MailTreeDiscovery.Discover(folder).Sources).State);
    }

    [Fact]
    public void LabelsOfGmail_AreReadInTheLanguageOfTheWholeFolder()
    {
        // Only the first mail has the German word for unread. Because of it the second one is known to be read.
        string first = Text("a", "X-Gmail-Labels: Posteingang,Ungelesen\r\n"), second = Text("b", "X-Gmail-Labels: Posteingang,Arbeit\r\n");
        string mbox = Path.Combine(_dir, "Box.mbox");
        File.WriteAllText(mbox, $"From a\r\n{first}\r\nFrom b\r\n{second}");
        var expected = ParserRegistry.Get("mbox").Parse(mbox).Select(r => (r.Message!.IsRead, r.Message.IsFlagged, r.Message.ReadStateSource)).ToList();
        Assert.Equal([(false, true), (true, true)], expected.Select(e => (e.IsRead, e.ReadStateSource != ReadStateSource.None)));
        Assert.Equal(expected, Read(Folder(("cur/1.eml", first), ("cur/2.eml", second))).Select(r => (r.Message!.IsRead, r.Message.IsFlagged, r.Message.ReadStateSource)));
        Assert.Equal(ReadStateSource.None, Assert.Single(Read(Folder(("cur/1.eml", second), ("cur/2.eml", second)))[..1]).Message!.ReadStateSource);
    }

    [Fact]
    public void Scan_CountsTheMailOfAFolder()
    {
        ScanReport report = new ScanRunner().Scan([Archive, Folder(("cur/1.eml", Text("a")), ("cur/2.eml", ""))], "mbox");
        Assert.Equal([16, 2], report.Sources.Select(s => s.Messages));
        Assert.Equal([0, 1], report.Sources.Select(s => s.Skipped));
        Assert.Equal(Directory.GetFiles(Path.Combine(Archive, "cur")).Sum(f => new FileInfo(f).Length), report.Sources[0].SourceBytes);
    }
}
