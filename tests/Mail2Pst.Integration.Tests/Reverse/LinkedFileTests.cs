// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Text;
using Mail2Pst.Core;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Microsoft.Data.Sqlite;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>
/// Files that Thunderbird detached from a mail, deleted from it, or that were only ever linked to. The parts are as
/// Thunderbird 162 writes them. Outlook 16 hides every linked file but one with an https address.
/// </summary>
public sealed class LinkedFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private string[] _warnings = [];
    public void Dispose() { SqliteConnection.ClearAllPools(); Directory.Delete(_dir, true); }

    private const string Note = "You deleted an attachment from this message. The original MIME headers for the attachment were:\n";
    private const string Date = "date=\"Thu Dec 24 02:49:42 2026\"";

    private static string Detached(string type, string name, string url) =>
        $"Content-Type: {type}\nContent-Disposition: attachment; filename=\"{name}\"\nX-Mozilla-External-Attachment-URL: {url}\n" +
        $"X-Mozilla-Altered: AttachmentDetached; {Date}\n\n{Note}Content-Type: {type}\nContent-Disposition: inline; filename=\"{name}\"\nContent-ID: <p1@example.com>\n\n";

    private static readonly string Deleted =
        $"Content-Type: text/x-moz-deleted; name=\"Deleted: note one.txt\"\nContent-Transfer-Encoding: 8bit\nContent-Disposition: inline; filename=\"Deleted: note one.txt\"\n" +
        $"X-Mozilla-Altered: AttachmentDeleted; {Date}\n\n{Note}Content-Type: text/plain; name=\"note one.txt\"\nContent-Description: my note\n\n";

    private static string Feed(string url) =>
        $"Content-Type: audio/mpeg; name=\"Episode 1\"; size=1234\nX-Mozilla-External-Attachment-URL: {url}\nContent-Disposition: attachment; filename=\"1.mp3\"\n\nThis MIME attachment is stored separately from the message.\n";

    private sealed record Stored(int? Method, string? Name, string? Type, string? Path, byte[]? Data);

    private (string Pst, FidelityIssue[] Issues) Import(params string[] parts) => Import(null, parts);

    private (string Pst, FidelityIssue[] Issues) Import(string? detachedFiles, string[] parts)
    {
        string root = Directory.CreateDirectory(Path.Combine(_dir, Guid.NewGuid().ToString("N"))).FullName, mail = Directory.CreateDirectory(Path.Combine(root, "Mail", "Local Folders")).FullName;
        File.WriteAllText(Path.Combine(mail, "Inbox"),
            "From - Thu Dec 24 00:00:00 2026\nX-Mozilla-Status: 0001\nFrom: a@example.com\nTo: b@example.com\nSubject: links\nMessage-ID: <l@example.com>\nDate: Wed, 23 Dec 2026 00:00:00 +0000\n" +
            "MIME-Version: 1.0\nContent-Type: multipart/mixed; boundary=\"b1\"\n\n--b1\nContent-Type: text/plain\n\nsee the file\n" + string.Concat(parts.Select(p => "--b1\n" + p + "\n")) + "--b1--\n\n", new UTF8Encoding(false));
        ConversionReport report = new ConversionRunner().Run(ConfigFromDiscovery.Build(MailProfileDiscovery.Discover(root), new() { ProfilePath = root, DetachedFilesFolder = detachedFiles }), Directory.CreateDirectory(Path.Combine(_dir, Guid.NewGuid().ToString("N"))).FullName);
        _warnings = report.Warnings.Select(w => w.Reason).ToArray();
        return (Assert.Single(report.WrittenFiles()), report.Issues.ToArray());
    }

    private static string Address(string path) => new Uri(path).AbsoluteUri;

    [Theory]
    [InlineData("#1.txt")]
    [InlineData("?1.txt")]
    public void DetachedFile_IsNotTakenFromAFileWithAShorterName(string rest)
    {
        string folder = Directory.CreateDirectory(Path.Combine(_dir, "saved")).FullName, path = Path.Combine(folder, "a");
        File.WriteAllText(path, "another file");
        var (pst, issues) = Import(folder, [Detached("text/plain", "a.txt", Address(path) + rest)]);
        Assert.Null(Assert.Single(Files(pst)).Data);
        Assert.Equal(["attachment-link-not-openable"], issues.Select(i => i.Code));
    }

    [Fact]
    public void DetachedFile_ThatIsMissingIsTheOneInTheReport()
    {
        string folder = Directory.CreateDirectory(Path.Combine(_dir, "saved")).FullName, two = Path.Combine(folder, "two.txt");
        File.WriteAllText(two, "2");
        var (_, issues) = Import(folder, [Detached("text/plain", "one.txt", Address(Path.Combine(folder, "one.txt"))), Detached("text/plain", "two.txt", Address(two))]);
        Assert.Contains("#1 ", Assert.Single(_warnings, w => w.Contains("Attachment #")));
        Assert.Contains("detached-file-added", issues.Select(i => i.Code));
    }

    [Fact]
    public void DetachedFile_ThatGoesBackLeavesTheOtherPartsAsTheyWere()
    {
        string folder = Directory.CreateDirectory(Path.Combine(_dir, "saved")).FullName, path = Path.Combine(folder, "a.txt");
        File.WriteAllText(path, "the file");
        var (pst, _) = Import(folder, ["Content-Type: application/pdf; name=\"b.pdf\"\nContent-Description: The offer\nContent-Transfer-Encoding: base64\n\naGVsbG8=\n",
            Detached("text/plain", "a.txt", Address(path)).Replace("X-Mozilla-Altered", "Content-Description: my file\nX-Mozilla-Altered")]);

        var (mbox, codes) = Export(pst);

        Assert.Empty(codes);
        Assert.Contains("Content-Description: The offer", mbox);
        Assert.Contains("Content-Description: my file", mbox);
        Assert.DoesNotContain("X-Mozilla-External-Attachment-URL", mbox);
    }

    [Fact]
    public void DetachedFileOfASignedMail_IsInTheExport()
    {
        string folder = Directory.CreateDirectory(Path.Combine(_dir, "saved")).FullName, path = Path.Combine(folder, "a.txt");
        File.WriteAllText(path, "the file that was detached");
        const string signature = "Content-Type: application/pgp-signature; name=\"signature.asc\"\n\n-----BEGIN PGP SIGNATURE-----\n\nabcd\n-----END PGP SIGNATURE-----\n";
        string signed = "Content-Type: multipart/signed; micalg=pgp-sha256; protocol=\"application/pgp-signature\"; boundary=\"s\"\n\n--s\nContent-Type: multipart/mixed; boundary=\"i\"\n\n--i\nContent-Type: text/plain\n\nsigned text\n--i\n" +
            Detached("text/plain", "a.txt", Address(path)) + "\n--i--\n\n--s\n" + signature + "\n--s--\n";
        var (pst, issues) = Import(folder, [signed]);
        Assert.Equal(["detached-file-added"], issues.Select(i => i.Code));

        var (mbox, codes) = Export(pst);

        Assert.Empty(codes);
        Assert.DoesNotContain("X-Mozilla-External-Attachment-URL", mbox);
        Assert.Contains("filename=\"a.txt\"", mbox.Replace("filename=a.txt", "filename=\"a.txt\""));
        Assert.True(mbox.Contains("protocol=\"application/pgp-signature\""), mbox);
    }

    [Fact]
    public void DetachedFile_GoesBackOnlyWhenTheUserNamesItsFolder()
    {
        string folder = Directory.CreateDirectory(Path.Combine(_dir, "saved", "2024")).FullName, path = Path.Combine(folder, "a æ.txt");
        File.WriteAllText(path, "the file");
        string part = Detached("text/plain", "a.txt", Address(path));

        var (pst, issues) = Import(part);
        Assert.Null(Assert.Single(Files(pst)).Data);
        Assert.Equal(["attachment-link-not-openable"], issues.Select(i => i.Code));

        (pst, issues) = Import(Path.Combine(_dir, "saved"), [part]);
        Stored file = Assert.Single(Files(pst));
        Assert.Equal((1, "a.txt", "text/plain", null), (file.Method, file.Name, file.Type, file.Path));
        Assert.Equal("the file", Encoding.UTF8.GetString(file.Data!));
        Assert.Equal([("detached-file-added", IssueOrigin.Notice, 1)], issues.Select(i => (i.Code, i.Origin, i.Count)));
        Assert.Equal("the file", File.ReadAllText(path));

        var (mbox, codes) = Export(pst);
        Assert.True(mbox.Contains("the file") || mbox.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes("the file"))));
        Assert.DoesNotContain("X-Mozilla-External-Attachment-URL", mbox);
        Assert.Empty(codes);
    }

    /// <summary>Any sender can write such an address. Nothing outside the folder is read, and nothing is fetched.</summary>
    [Theory]
    [InlineData("outside")]
    [InlineData("dots")]
    [InlineData("neighbour")]
    [InlineData("missing")]
    [InlineData("folder")]
    [InlineData("link")]
    [InlineData("stream")]
    [InlineData("server")]
    [InlineData("web")]
    public void OtherAddress_StaysALink(string kind)
    {
        string saved = Directory.CreateDirectory(Path.Combine(_dir, "saved")).FullName, other = Directory.CreateDirectory(Path.Combine(_dir, "saved2")).FullName;
        File.WriteAllText(Path.Combine(other, "secret.txt"), "secret");
        File.WriteAllText(Path.Combine(saved, "own.txt"), "own");
        Directory.CreateDirectory(Path.Combine(saved, "sub"));
        if (kind == "link")
            LinkFolder(Path.Combine(saved, "way"), other);
        string address = kind switch
        {
            "outside" or "neighbour" => Address(Path.Combine(other, "secret.txt")),
            "dots" => Address(saved) + "/%2E%2E/saved2/secret.txt",
            "missing" => Address(Path.Combine(saved, "gone.txt")),
            "folder" => Address(Path.Combine(saved, "sub")),
            "link" => Address(Path.Combine(saved, "way", "secret.txt")),
            "stream" => Address(Path.Combine(saved, "own.txt")) + ":hidden",
            "server" => "file://///localhost/C$/secret.txt",
            _ => "http://example.com/secret.txt",
        };
        var (pst, issues) = Import(saved, [Detached("text/plain", "a.txt", address)]);
        if (kind == "link" && OperatingSystem.IsWindows()) Cmd("rmdir", Path.Combine(saved, "way"));   // removes only the link
        Assert.Null(Assert.Single(Files(pst)).Data);
        Assert.Equal(["attachment-link-not-openable"], issues.Select(i => i.Code));
    }

    // Windows allows a symbolic link only to some users, but everybody can make a junction.
    private static void LinkFolder(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        Cmd("mklink", "/J", link, target);
        Assert.True(File.Exists(Path.Combine(link, "secret.txt")));
    }

    private static void Cmd(params string[] command)
    {
        using var run = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", .. command]) { CreateNoWindow = true, RedirectStandardOutput = true })!;
        run.WaitForExit();
    }

    private static Stored[] Files(string pst)
    {
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            var found = new List<Stored>();
            void Visit(PSTFolder folder)
            {
                for (int i = 0; i < folder.MessageCount; i++)
                    for (int a = 0, n = folder.GetMessage(i).AttachmentCount; a < n; a++)
                    {
                        AttachmentObject stored = folder.GetMessage(i).GetAttachmentObject(a);
                        PropertyContext pc = stored.PC;
                        found.Add(new(pc.GetInt32Property(PropertyID.PidTagAttachMethod), pc.GetStringProperty(PropertyID.PidTagAttachLongFilename), pc.GetStringProperty(PropertyID.PidTagAttachMimeTag),
                            pc.GetStringProperty(PropertyID.PidTagAttachLongPathname), pc.GetRecordByPropertyID(PropertyID.PidTagAttachData) is null ? null
                                : pc.GetInt32Property(PropertyID.PidTagAttachMethod) == 5 ? Encoding.UTF8.GetBytes(stored.OpenMessage().Body) : pc.GetBytesProperty(PropertyID.PidTagAttachData)));
                    }
                foreach (PSTFolder child in folder.GetChildFolders()) Visit(child);
            }
            Visit(file.TopOfPersonalFolders);
            return found.ToArray();
        }
        finally { file.CloseFile(); }
    }

    private (string Mbox, string[] Codes) Export(string pst)
    {
        ExportReport report = new PstExportRunner().Run(pst, Path.Combine(_dir, Guid.NewGuid().ToString("N")), false);
        string root = report.StagedIn is { } staged ? Directory.GetDirectories(staged).Single() : report.OutputRoot;
        return (File.ReadAllText(Directory.GetFiles(root, "Inbox", SearchOption.AllDirectories).Single()).Replace("\r\n", "\n"), report.Issues.Select(i => i.Code).Distinct().ToArray());
    }

    [Fact]
    public void WebLink_IsALinkInOutlook()
    {
        const string url = "https://example.com/pod/1.mp3?a=1&b=%C3%B8#top";
        var (pst, issues) = Import(Feed(url));
        Assert.Equal(new Stored(7, "1.mp3", "audio/mpeg", url, null), Assert.Single(Files(pst)));
        Assert.Empty(issues);
        // Thunderbird opens a web link only in a feed.
        var (mbox, codes) = Export(pst);
        Assert.Contains(Feed(url), mbox);
        Assert.Equal(["attachment-link-not-openable"], codes);
    }

    [Theory]
    [InlineData("application/pdf", "møller 字.pdf", "file:///C:/share/m%C3%B8ller%20%E5%AD%97.pdf", false)]
    [InlineData("message/rfc822", "inner.eml", "file:///C:/share/inner.eml", false)]
    [InlineData("image/png; name=\"p.png\"", "p.png", "file:///srv/share/p.png", false)]
    [InlineData("text/plain", "a.txt", "file://///server/share/a.txt", true)]
    [InlineData("text/plain", "a.txt", "http://example.com/a.txt", true)]
    public void DetachedFile_KeepsItsNameAndLink(string type, string name, string url, bool blockedInThunderbird)
    {
        var (pst, issues) = Import(Detached(type, name, url));
        // Thunderbird's own words in place of the file are not the file.
        Assert.Equal(new Stored(1, name, type.Split(';')[0], url, null), Assert.Single(Files(pst)));
        Assert.Equal(["attachment-link-not-openable"], issues.Select(i => i.Code));
        Assert.Equal(IssueOrigin.Converter, issues[0].Origin);
        Assert.DoesNotContain(name, issues[0].Message);

        var (mbox, codes) = Export(pst);
        Assert.Contains(Detached(type, name, url), mbox);
        Assert.Equal(blockedInThunderbird ? ["attachment-link-not-openable"] : [], codes);
    }

    [Fact]
    public void DeletedAttachment_SaysThatItIsGone()
    {
        var (pst, issues) = Import(Deleted);
        Stored file = Assert.Single(Files(pst));
        Assert.Equal((1, "Deleted: note one.txt"), (file.Method, file.Name));
        Assert.StartsWith("You deleted an attachment", Encoding.UTF8.GetString(file.Data!));
        Assert.Empty(issues);
        var (mbox, codes) = Export(pst);
        Assert.Contains(Deleted, mbox);
        Assert.Empty(codes);
    }

    [Fact]
    public void SeveralLinks_StayInOrder()
    {
        string first = Detached("text/plain", "same.txt", "file:///C:/a/same.txt"), second = Detached("text/plain", "same.txt", "file:///C:/b/same.txt"), third = Feed("https://example.com/1.mp3");
        const string real = "Content-Type: text/plain; name=\"same.txt\"\nContent-Disposition: attachment; filename=\"same.txt\"\n\nreal\n";
        var (pst, _) = Import(first, real, second, Deleted, third);
        Assert.Equal(["file:///C:/a/same.txt", null, "file:///C:/b/same.txt", null, "https://example.com/1.mp3"], Files(pst).Select(f => f.Path));
        string mbox = Export(pst).Mbox;
        int at = 0;
        foreach (string part in new[] { first, second, Deleted, third }) Assert.True((at = mbox.IndexOf(part, at, StringComparison.Ordinal)) >= 0);
    }

    // No address at all: Thunderbird does not open it either, so the part is an ordinary file.
    [Fact]
    public void AddressThatLeadsNowhere_IsReported()
    {
        var (pst, issues) = Import(Feed("javascript:alert(1)"));
        Assert.StartsWith("This MIME attachment", Encoding.UTF8.GetString(Assert.Single(Files(pst)).Data!));
        Assert.Contains("attachment-link-not-openable", issues.Select(i => i.Code));
    }

    // The address is only stored. Nothing asks whether the file is there.
    [Fact]
    public void LinkTarget_IsNeverOpened()
    {
        string target = Path.Combine(_dir, "target.txt");
        File.WriteAllText(target, "what the file holds now");
        using var locked = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var (pst, _) = Import(Detached("text/plain", "target.txt", new Uri(target).AbsoluteUri));
        Assert.Null(Assert.Single(Files(pst)).Data);
        Assert.DoesNotContain("holds now", Export(pst).Mbox);
        using var server = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        server.Start();
        Export(Import(Feed($"http://127.0.0.1:{((System.Net.IPEndPoint)server.LocalEndpoint).Port}/a.txt")).Pst);
        Assert.False(server.Pending());
    }

    // Any sender can add the field. Only the words that a mail program puts in place of a file may be left out.
    [Theory]
    [InlineData("Content-Type: application/pdf; name=\"c.pdf\"\nContent-Transfer-Encoding: base64\nContent-Disposition: attachment; filename=\"c.pdf\"\nX-Mozilla-External-Attachment-URL: https://example.com/x\n\nJVBERi0xLjcg\n", "%PDF-1.7 ")]
    [InlineData("Content-Type: text/plain; name=\"c.txt\"\nContent-Disposition: attachment; filename=\"c.txt\"\nX-Mozilla-External-Attachment-URL: https://example.com/x\n\nREAL CONTENT", "REAL CONTENT")]
    [InlineData("Content-Type: text/plain; name=\"c.txt\"\nContent-Disposition: attachment; filename=\"c.txt\"\nX-Mozilla-External-Attachment-URL: file:///C:/c.txt\nX-Mozilla-Altered: AttachmentDetached; date=\"x\"\n\nREAL CONTENT", "REAL CONTENT")]
    [InlineData("Content-Type: message/rfc822; name=\"c.eml\"\nContent-Disposition: attachment; filename=\"c.eml\"\nX-Mozilla-External-Attachment-URL: https://example.com/x\n\nSubject: inner\nFrom: a@example.com\n\nREAL CONTENT", "REAL CONTENT")]
    public void FileThatIsThere_IsNotReplacedByItsLink(string part, string content)
    {
        var (pst, issues) = Import(part);
        Stored file = Assert.Single(Files(pst));
        Assert.Equal((part.Contains("message/rfc822") ? 5 : 1, null), (file.Method, file.Path));
        Assert.Contains(content, Encoding.UTF8.GetString(file.Data!));
        Assert.Equal(["attachment-link-omitted"], issues.Select(i => i.Code));
        Assert.Equal(IssueOrigin.Converter, issues[0].Origin);
    }

    // Thunderbird writes the words for a file of a feed in the language of the user.
    [Theory]
    [InlineData("Content-Type: audio/mpeg; name=\"1.mp3\"\nContent-Disposition: attachment; filename=\"1.mp3\"\nX-Mozilla-External-Attachment-URL: https://example.com/1.mp3\n\nDieser Anhang wird getrennt gespeichert.\n")]
    [InlineData("Content-Type: audio/mpeg; name=\"1.mp3\"\nContent-Disposition: attachment; filename=\"1.mp3\"\nX-Mozilla-External-Attachment-URL: https://example.com/1.mp3\n\n")]
    [InlineData("Content-Type: text/plain; name=\"1.mp3\"\nContent-Disposition: attachment; filename=\"1.mp3\"\nX-Mozilla-External-Attachment-URL: https://example.com/1.mp3\n\nThis MIME attachment is stored separately from the message.\n")]
    public void WordsInAnotherLanguage_AreNotTheFile(string part)
    {
        var (pst, issues) = Import(part);
        Assert.Equal((7, "https://example.com/1.mp3", null), Files(pst).Select(f => (f.Method, f.Path, f.Data)).Single());
        Assert.Empty(issues);
        Assert.Contains(part.TrimEnd(), Export(pst).Mbox);
    }

    [Theory]
    [InlineData("Content-Type: text/plain; name=\"a.txt\"\nContent-Disposition: inline; filename=\"a.txt\"")]
    [InlineData("Content-Type: text/plain")]
    [InlineData("Content-Type: text/html\nContent-Disposition: inline")]
    public void LinkedTextThatIsNoAttachment_KeepsItsLink(string head)
    {
        string part = $"{head}\nX-Mozilla-External-Attachment-URL: file:///C:/a/a.txt\nX-Mozilla-Altered: AttachmentDetached; {Date}\n\n{Note}Content-Type: text/plain\n\n";
        var (pst, _) = Import(part);
        Assert.Equal("file:///C:/a/a.txt", Assert.Single(Files(pst)).Path);
        var (mbox, codes) = Export(pst);
        Assert.Contains(part, mbox);
        Assert.Empty(codes);
    }

    [Fact]
    public void TextOfTheMailWithALink_IsReported()
    {
        var (pst, issues) = Import("Content-Type: text/plain\nX-Mozilla-External-Attachment-URL: https://example.com/x\n\nmore text\n");
        Assert.Empty(Files(pst));
        Assert.Equal(["attachment-link-omitted"], issues.Select(i => i.Code));
    }

    [Theory]
    [InlineData("Content-Type: audio/mpeg; name=\"1.mp3\"\nContent-Disposition: attachment")]
    [InlineData("Content-Type: audio/mpeg\nContent-Disposition: attachment")]
    [InlineData("Content-Type: message/rfc822; name=\"1.eml\"\nContent-Disposition: attachment")]
    public void LinkWithoutAFileName_IsNoChange(string head)
    {
        string part = $"{head}\nX-Mozilla-External-Attachment-URL: file:///C:/a/1.mp3\nX-Mozilla-Altered: AttachmentDetached; {Date}\n\n{Note}Content-Type: audio/mpeg\n\n";
        var (mbox, codes) = Export(Import(part).Pst);
        Assert.Contains(part, mbox);
        Assert.Empty(codes);
    }

    [Fact]
    public void DeletedAttachmentWithoutAName_IsNoChange()
    {
        string part = $"Content-Type: text/x-moz-deleted\nContent-Disposition: inline\nX-Mozilla-Altered: AttachmentDeleted; {Date}\n\n{Note}Content-Type: text/plain\n\n";
        var (pst, issues) = Import(part);
        Assert.Empty(issues);
        var (mbox, codes) = Export(pst);
        Assert.Contains(part, mbox);
        Assert.Empty(codes);
    }

    [Fact]
    public void LinkedPictureInTheText_IsNoChange()
    {
        string part = $"Content-Type: image/png\nContent-Disposition: attachment; filename=\"p.png\"\nContent-ID: <p1>\nX-Mozilla-External-Attachment-URL: file:///C:/a/p.png\nX-Mozilla-Altered: AttachmentDetached; {Date}\n\n{Note}Content-Type: image/png\n\n";
        var (mbox, codes) = Export(Import("Content-Type: text/html\n\n<p>x<img src=\"cid:p1\"></p>\n", part).Pst);
        Assert.Contains(part, mbox);
        Assert.Empty(codes);
    }

    // The address may be written over several lines (RFC 5322 2.2.3). The line break is no part of it.
    [Fact]
    public void FoldedLink_IsOneLine()
    {
        var (pst, _) = Import("Content-Type: audio/mpeg; name=\"1.mp3\"\nContent-Disposition: attachment; filename=\"1.mp3\"\nX-Mozilla-External-Attachment-URL: https://example.com/aaa/\n bbb.txt\n\nThis MIME attachment is stored separately from the message.\n");
        Assert.DoesNotContain("\n", Assert.Single(Files(pst)).Path);
    }

    [Theory]
    [InlineData(2, "C:/a/b#c%41.txt", "file:///C:/a/b%23c%2541.txt")]
    [InlineData(2, @"C:\a/b.txt", "file:///C:/a/b.txt")]
    [InlineData(4, @"\\server\share\dir/file.txt", "file://///server/share/dir/file.txt")]
    [InlineData(4, "//server/share/50%25.txt", "file://///server/share/50%2525.txt")]
    [InlineData(4, @"\\srv@SSL\DavWWWRoot\a.txt", "file://///srv%40SSL/DavWWWRoot/a.txt")]
    [InlineData(4, @"\\srv@8080\DavWWWRoot\a.txt", "file://///srv%408080/DavWWWRoot/a.txt")]
    [InlineData(4, @"\\a b@SSL\x\a.txt", null)]
    public void PathOfWindows_LeadsToTheSameFile(int method, string path, string? url)
    {
        Assert.Equal(url, PstMailReader.LinkTo(path));
        if (url is null) return;
        string pst = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".pst");
        OddAttachmentTests.WriteMail(pst, (f, n) => OddAttachmentTests.Attach(f, n, null, pc =>
        {
            pc.SetStringProperty(PropertyID.PidTagAttachLongFilename, "a.txt");
            pc.SetStringProperty(PropertyID.PidTagAttachLongPathname, path);
        }, method));
        var report = new PstExportRunner().Run(pst, Path.Combine(_dir, Guid.NewGuid().ToString("N")), false);
        Assert.DoesNotContain("content-changed", report.Issues.Select(i => i.Code));
    }

    // Outlook opens the address of such a file. Thunderbird would hide the content behind it, so the content is exported.
    [Theory]
    [InlineData(7, "https://example.com/doc.docx")]
    [InlineData(2, @"C:\a\doc.docx")]
    [InlineData(4, @"\\srv\s\doc.docx")]
    public void OutlookLinkWithContent_IsReported(int method, string path)
    {
        string pst = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".pst");
        OddAttachmentTests.WriteMail(pst, (f, n) => OddAttachmentTests.Attach(f, n, [1, 2, 3], pc =>
        {
            pc.SetStringProperty(PropertyID.PidTagAttachLongFilename, "doc.docx");
            pc.SetStringProperty(PropertyID.PidTagAttachLongPathname, path);
        }, method));
        FidelityIssue issue = Assert.Single(new PstExportRunner().Run(pst, Path.Combine(_dir, Guid.NewGuid().ToString("N")), false).Issues, i => i.Code == "attachment-link-omitted");
        Assert.Equal(IssueOrigin.Converter, issue.Origin);
    }
}
