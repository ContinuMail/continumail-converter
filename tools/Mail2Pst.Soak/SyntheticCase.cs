// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;
using Mail2Pst.Fuzz;

static class SyntheticCase
{
    public const int Mutations = 64;

    public static int Run(int seed, string scratch, Action<string> phase)
    {
        var random = new Random(seed);
        string[] labels = ["Malmö", "東京", "Århus", "δοκιμή", "Inbox", "日本語", "Résumé", "📦"];
        int[] sizes = [1, 31, 512, 4095, 4096, 8191, 8192, 16385, 65537];
        var input = new List<PlannedMessage>();
        var payloads = new Dictionary<string, byte[]>();
        int count = random.Next(2, 10);
        for (int i = 0; i < count; i++)
        {
            string label = labels[random.Next(labels.Length)];
            var payload = new byte[sizes[random.Next(sizes.Length)]];
            random.NextBytes(payload);
            string subject = $"Case {seed}-{i} — {label}";
            string stamp = DateTimeOffset.UnixEpoch.AddSeconds(random.Next(1_000_000_000, 1_750_000_000)).ToString("r");
            string header = Convert.ToBase64String(Encoding.UTF8.GetBytes(subject));
            string id = $"{i}.{seed}@example.org";
            string boundary = $"batch-{seed}-{i}";
            string mime = string.Join("\r\n", new[] {
                "From - Tue Feb 10 08:15:00 2026", "From: Sender <from@example.org>",
                "To: to@example.org", "Cc: cc@example.org", "Bcc: hidden@example.org",
                "Reply-To: reply@example.org", $"Message-ID: <{id}>", $"Date: {stamp}",
                $"Received: from sender.example.org by mx.example.org; {stamp}",
                $"Subject: =?UTF-8?B?{header}?=", $"X-Mozilla-Status: 000{i % 2}",
                "MIME-Version: 1.0", $"Content-Type: multipart/mixed; boundary=\"{boundary}\"", "",
                $"--{boundary}", "Content-Type: text/plain; charset=utf-8", "",
                $"Body {label}", ">From quoted line", $"--{boundary}",
                "Content-Type: application/octet-stream; name=\"data.bin\"",
                "Content-Disposition: attachment; filename=\"data.bin\"",
                "Content-Transfer-Encoding: base64", "",
                Convert.ToBase64String(payload, Base64FormattingOptions.InsertLineBreaks),
                $"--{boundary}--", ""
            });
            var bytes = Encoding.UTF8.GetBytes(mime);
            if (i == 0)
            {
                phase("mutations");
                Mutate(random, bytes);
                phase("input");
            }
            string source = Path.Combine(scratch, "source.mbox");
            File.WriteAllBytes(source, bytes);
            var msg = new MboxParser().Parse(source).Single().Message ?? throw new Exception("Input parse failed");
            Check(msg.Subject == subject && msg.Attachments.Single().Content.ReadAllBytes().SequenceEqual(payload), "input");
            payloads.Add(subject, payload);
            input.Add(new PlannedMessage { Message = msg, TargetFolderPath = [i % 2 == 0 ? "Archive" : "Projects", label] });
        }

        phase("pst-write");
        string pst = new PstWriter().WritePlan(new PstOutputPlan { Name = "Sample" },
            input, scratch, new ConversionReport()).Single();
        phase("preview");
        var folders = PstMailReader.InspectFolders(pst);
        Check(folders.Sum(f => f.Count) == count, "preview");
        phase("export");
        string returned = Path.Combine(scratch, "returned");
        var report = new PstExportRunner().Run(pst, returned, includeEmpty: true,
            onProgress: e => { if (e.MessagesExported == count) phase("finalize"); });
        Check(report.MessagesExported == count && report.SkippedCount == 0, "export");
        if (report.WarningCount != 0) throw new InvalidDataException(string.Join(" | ", report.Warnings));
        phase("readback");
        var pending = input.ToDictionary(p => p.Message.Subject!);
        foreach (string path in report.MboxFiles)
        foreach (var result in new MboxParser().Parse(path))
        {
            MailMessage msg = result.Message ?? throw new Exception("Output parse failed");
            if (!pending.Remove(msg.Subject!, out var original)) throw new Exception("Subject or duplicate");
            var before = original.Message;
            Check(FolderOf(Path.Combine(returned, "Mail", "ContinuMail"), path).SequenceEqual(original.TargetFolderPath), "folder");
            Check(msg.From?.Email == "from@example.org" && msg.To.Single().Email == "to@example.org" &&
                msg.Cc.Single().Email == "cc@example.org" && msg.Bcc.Single().Email == "hidden@example.org" &&
                msg.ReplyTo.Single().Email == "reply@example.org", "recipients");
            Check(msg.Date == before.Date && msg.ReceivedDate == before.ReceivedDate &&
                msg.MessageId == before.MessageId && msg.IsRead == before.IsRead, "metadata");
            Check(msg.TextBody?.ReplaceLineEndings().TrimEnd() == before.TextBody?.ReplaceLineEndings().TrimEnd(), "body");
            using var actual = msg.Attachments.Single().Content;
            Check(actual.ReadAllBytes().SequenceEqual(payloads[msg.Subject!]), "attachment");
        }
        Check(pending.Count == 0, "missing");
        return count;
    }

    /// <summary>The folder path of an exported file: "Archive.sbd/Label" is the folder Label in Archive.</summary>
    public static string[] FolderOf(string root, string file)
    {
        string[] parts = Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar);
        for (int i = 0; i < parts.Length - 1; i++)
            if (parts[i].EndsWith(".sbd", StringComparison.Ordinal)) parts[i] = parts[i][..^4];
        return parts;
    }

    static void Check(bool ok, string field)
    {
        if (!ok) throw new InvalidDataException($"Round-trip mismatch in {field}");
    }

    static void Mutate(Random random, byte[] mail)
    {
        byte[] mork = Encoding.ASCII.GetBytes("// <!-- <mdb:mork:z v=\"1.4\"/> -->\n<(80=subject)(81=flags)>\n{1:^80 [1(^80=Test)(^81=1)]}");
        for (int j = 0; j < Mutations; j++)
        {
            byte[] original = j % 2 == 0 ? mork : mail;
            int length = j % 5 == 0 ? random.Next(original.Length) : original.Length;
            byte[] changed = original[..length];
            int edits = random.Next(1, 12);
            for (int k = 0; k < edits && length > 0; k++)
                changed[random.Next(length)] = (byte)random.Next(256);
            if (j % 2 == 0) FuzzTargets.RunMork(changed);
            else FuzzTargets.RunMbox(changed);
        }
    }
}
