// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Text;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using Mail2Pst.Fuzz;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Integration.Tests.Reverse;

/// <summary>
/// The program on mails that lie in themselves, or so deep in each other that the stack is used up. It costs that mail and no other one.
/// Each run is a process of its own: without the repair it ends with a stack overflow.
/// </summary>
[Collection("Alone")]
public sealed class MailInItselfTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static string Plain(string subject) => $"From: a@example.com\r\nTo: b@example.org\r\nSubject: {subject}\r\nX-Odd:kept\r\nMessage-ID: <{subject}@example.com>\r\nDate: Thu, 1 Jan 2026 10:00:00 +0000\r\n\r\ntext of {subject}\r\n";

    private static string Holder(string inner) => "From: a@example.com\r\nTo: b@example.org\r\nSubject: holder\r\nX-Odd:kept\r\nMessage-ID: <holder@example.com>\r\nContent-Type: multipart/mixed; boundary=m\r\n\r\n--m\r\nContent-Type: text/plain\r\n\r\nx\r\n--m\r\nContent-Type: message/rfc822\r\n\r\n" + inner + "\r\n--m--\r\n";

    private string Mbox(params string[] mails)
    {
        string path = Path.Combine(_dir, "source");
        File.WriteAllText(path, string.Concat(mails.Select(m => "From - Thu Jan  1 00:00:00 2026\r\nX-Mozilla-Status: 0001\r\nX-Mozilla-Status2: 00000000\r\n" + m + "\r\n")), Encoding.Latin1);
        return path;
    }

    private string Pst() => Assert.Single(new PstWriter().WritePlan(new PstOutputPlan { Name = "A" }, new MboxParser(keepOriginals: true).Parse(Mbox(Plain("first"), Holder(Plain("inner")), Plain("last")))
        .Select(m => new PlannedMessage { TargetFolderPath = ["Inbox"], Message = m.Message! }), _dir, new ConversionReport()));

    // The limit is only there for a program that never ends. Linux gives it 8 MB of stack and Windows 1.5 MB, so there it goes deeper into the
    // chain: 47 seconds instead of 8 on the same computer, and more when other tests run beside it.
    private static (int Code, string Output) Cli(params string[] args) => Guard.Run(args, TimeSpan.FromMinutes(5), typeof(Mail2Pst.Cli.CleanCopyCommand).Assembly.Location);

    private void ExportKeepsTheOthers(string pst)
    {
        string to = Path.Combine(_dir, "out");
        var (code, output) = Cli("export", "--input", pst, "--output", to);
        Assert.Equal(4, code);              // not complete
        Assert.Contains("\"outcome\":\"incomplete\"", output);
        Assert.Contains("\"code\":\"embedded-depth-limit\"", output);
        Assert.Contains("\"messagesExported\":3,", output);
        Assert.Contains("\"returnedExactly\":2,", output);
        byte[] all = File.ReadAllBytes(Assert.Single(Directory.GetFiles(_dir, "Inbox", SearchOption.AllDirectories)));
        foreach (string mail in new[] { Plain("first"), Plain("last") }) Assert.True(all.AsSpan().IndexOf(Encoding.Latin1.GetBytes("\r\n" + mail)) > 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MailInItself_CostsOnlyItself(bool ownValues)
    {
        string pst = Pst();
        CleanCopyTests.MakeLoop(pst, 1, ownValues);
        ExportKeepsTheOthers(pst);
    }

    [Fact]
    public void CleanCopyOfIt_IsNotMade()
    {
        string pst = Pst();
        CleanCopyTests.MakeLoop(pst, 1);
        byte[] before = File.ReadAllBytes(pst);
        var (code, output) = Cli("clean-copy", "--input", pst, "--output", Path.Combine(_dir, "copy.pst"));
        Assert.Equal(1, code);
        Assert.Contains("The PST file is damaged.", output);
        Assert.Empty(Directory.GetFiles(_dir, "copy.pst*"));
        Assert.Equal(before, File.ReadAllBytes(pst));
    }

    [Fact]
    public void LengthOfANodeInItself_IsAnError()
    {
        string pst = Path.Combine(_dir, "node.pst");
        PSTFile.CreateEmptyStore(pst);
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        file.BeginSavingChanges();
        var tree = new SubnodeBTree(file);
        tree.InsertSubnodeEntry(new SubnodeLeafEntry { nid = new NodeID(0x41), bidData = new BlockID(0), bidSub = tree.RootBlock.BlockID });
        tree.SaveChanges();
        file.EndSavingChanges();
        file.CloseFile();
        var (code, output) = Guard.Run(["guard", "40", "lengths", pst, tree.RootBlock.BlockID.Value.ToString()], TimeSpan.FromSeconds(90), Harness.FuzzReplayTests.Program);
        Assert.Equal((1, "InsufficientExecutionStackException"), (code, output.Trim()));
    }

    [Fact]
    public void ChainThatUsesUpTheStack_CostsOnlyItself()
    {
        string pst = Pst();
        MakeChain(pst, 20_000);
        ExportKeepsTheOthers(pst);
    }

    // The values of the inner mail at every level (its original says nothing of files, so each is looked into), and lists of subnodes of its own for each: no mail is the same as another.
    private static void MakeChain(string pst, int levels)
    {
        var file = new PSTFile(pst, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        try
        {
            file.BeginSavingChanges();
            MessageObject holder = file.TopOfPersonalFolders.FindChildFolder("Inbox").GetMessage(1);
            AttachmentObject attachment = holder.GetAttachmentObject(0);
            List<SubnodeLeafEntry> mail = Entries(holder), inFile = Entries(attachment);
            int at = mail.FindIndex(e => e.nid.nidType == NodeTypeName.NID_TYPE_ATTACHMENT), inner = inFile.FindIndex(e => e.nid.Value == attachment.AttachedNode.SubnodeID.Value);
            BlockID below = inFile[inner].bidSub;
            for (int i = 0; i < levels; i++)
            {
                BlockID held = List(file, inFile, inner, inFile[inner].bidData, below);
                below = List(file, mail, at, mail[at].bidData, held);
                if (i % 500 == 499) { file.EndSavingChanges(); file.BeginSavingChanges(); }
            }
            SubnodeLeafEntry top = mail[at];
            BlockID last = List(file, inFile, inner, inFile[inner].bidData, below);
            holder.SubnodeBTree.UpdateSubnodeEntry(top.nid, new DataTree(file, file.FindBlockByBlockID(top.bidData)), new SubnodeBTree(file, file.FindBlockByBlockID(last)));
            holder.SubnodeBTree.SaveChanges();
            file.NodeBTree.UpdateNodeEntry(holder.NodeID, holder.DataTree, holder.SubnodeBTree);
            file.EndSavingChanges();
        }
        finally { file.CloseFile(); }

        static List<SubnodeLeafEntry> Entries(Node node) => ((SubnodeLeafBlock)node.SubnodeBTree.RootBlock).rgentries;
        static BlockID List(PSTFile file, List<SubnodeLeafEntry> like, int changed, BlockID data, BlockID sub)
        {
            var tree = new SubnodeBTree(file);
            for (int i = 0; i < like.Count; i++)
                tree.InsertSubnodeEntry(new SubnodeLeafEntry { nid = like[i].nid, bidData = i == changed ? data : like[i].bidData, bidSub = i == changed ? sub : like[i].bidSub });
            tree.SaveChanges();
            return tree.RootBlock.BlockID;
        }
    }

    // The import seals each attached mail too. This is a mail that anybody can send.
    [Theory]
    [InlineData(200)]
    [InlineData(5000)]
    public void MailsInMails_DoNotEndTheImport(int levels)
    {
        var deep = new StringBuilder();
        for (int i = 0; i < levels; i++) deep.Append("Subject: d\r\nContent-Type: message/rfc822\r\n\r\n");
        string mbox = Mbox(Plain("first"), Holder(deep + "Subject: end\r\n\r\nend\r\n"), Plain("last")), to = Path.Combine(_dir, "to");
        string config = Path.Combine(_dir, "config.json");
        File.WriteAllText(config, "{\"outputs\":[{\"name\":\"P\",\"folderMapping\":\"mirror\",\"sources\":[{\"path\":" + System.Text.Json.JsonSerializer.Serialize(mbox) + ",\"type\":\"mbox\"}]}]}");
        var (code, output) = Cli("convert", "--config", config, "--output", to);
        Assert.True(code == 4, output[^Math.Min(1500, output.Length)..]);
        Assert.Contains("\"code\":\"attached-email-fallback\"", output);      // it is a file in its mail
        Assert.Contains("\"converted\":3,", output);
    }
}
