// SPDX-License-Identifier: GPL-3.0-or-later

using System.Diagnostics;
using System.Text.Json;

internal static class Program
{
    static int Main(string[] args)
    {
        if (args.Length != 1 || !File.Exists(args[0]))
            throw new ArgumentException("Pass the path to the packaged mail2pst-cli.exe.");

        var dir = Directory.CreateTempSubdirectory("continumail-smoke-");
        try
        {
            string pst = ConvertMail(Path.GetFullPath(args[0]), dir.FullName);
            // End the COM apartment before trying to remove the detached PST.
            Exception failure = null;
            var thread = new Thread(() =>
            {
                try { Inspect(pst); }
                catch (Exception ex) { failure = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (failure != null) throw new InvalidOperationException("Outlook check failed.", failure);
        }
        finally
        {
            // Outlook can hold the detached store until COM references are released.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var timer = Stopwatch.StartNew();
            foreach (FileInfo file in dir.GetFiles())
            {
                while (true)
                {
                    try { file.Delete(); break; }
                    catch (IOException) when (timer.Elapsed < TimeSpan.FromMinutes(6))
                    {
                        Thread.Sleep(500);
                    }
                }
            }
            dir.Delete();
        }
        Console.WriteLine("Outlook metadata checks passed and temporary files were removed.");
        return 0;
    }

    static string ConvertMail(string cli, string dir)
    {
        string path = Path.Combine(dir, "synthetic.mbox");
        string config = Path.Combine(dir, "config.json");
        File.WriteAllText(path, """
            From sender@example.org Mon Jan 01 10:00:00 2024
            Received: from first.example.org by last.example.org; Mon, 1 Jan 2024 13:15:00 +0200
            Received: from sender.example.org by first.example.org; Mon, 1 Jan 2024 10:30:00 +0000
            From: Søren <sender@example.org>
            To: Team <team@example.org>
            Cc: Copy <copy@example.org>
            Reply-To: Zoë <one@example.org>, 二 <two@example.org>
            Date: Mon, 1 Jan 2024 10:00:00 +0000
            Message-ID: <first@example.org>
            Subject: Møde 東京
            X-Mozilla-Status: 0001
            Content-Type: text/plain; charset=utf-8

            Første besked.

            From sender@example.org Mon Jan 01 11:00:00 2024
            From: sender@example.org
            To: team@example.org
            Date: Mon, 1 Jan 2024 11:00:00 +0000
            Message-ID: <second@example.org>
            Subject: Unread
            X-Mozilla-Status: 0000

            Second message.

            """.ReplaceLineEndings("\r\n"));
        var source = new { path, type = "mbox", targetFolderPath = new[] { "År", "東京" } };
        var group = new { name = "Smoke", sources = new[] { source } };
        File.WriteAllText(config, JsonSerializer.Serialize(new { outputs = new[] { group } }));
        using var process = Process.Start(new ProcessStartInfo(cli)
        {
            UseShellExecute = false,
            ArgumentList = { "convert", "--config", config, "--output", dir }
        });
        process.WaitForExit();
        Require(process.ExitCode == 0, "CLI exit status");
        return Directory.GetFiles(dir, "*.pst").Single();
    }

    static void Require(bool ok, string field)
    {
        if (!ok) throw new InvalidDataException($"Failed check for {field}");
    }

    static void Inspect(string path)
    {
        bool alreadyRunning = Process.GetProcessesByName("OUTLOOK").Length > 0;
        dynamic app = Activator.CreateInstance(Type.GetTypeFromProgID("Outlook.Application", true));
        dynamic ns = app.GetNamespace("MAPI");
        dynamic root = null;
        try
        {
            ns.AddStoreEx(path, 2);
            foreach (dynamic store in ns.Stores)
            {
                if (!string.Equals(store.FilePath, path, StringComparison.OrdinalIgnoreCase)) continue;
                root = store.GetRootFolder();
                break;
            }
            Require(root != null, "temporary store");
            dynamic folder = root.Folders["År"].Folders["東京"];
            Require(folder.Items.Count == 2, "message count");
            dynamic first = folder.Items.Find("[Subject] = 'Møde 東京'");
            dynamic second = folder.Items.Find("[Subject] = 'Unread'");
            Require(first != null && second != null, "subjects");
            Require(!first.UnRead && second.UnRead, "read flags");
            Require(first.SenderName == "Søren" && first.Body.Contains("Første besked."), "Unicode sender and body");
            Require(first.Recipients.Count == 2 && first.To == "Team" && first.CC == "Copy", "To and Cc");
            Require(first.ReplyRecipients.Count == 2, "Reply-To count");
            Require(first.ReplyRecipients[1].Address == "one@example.org" &&
                    first.ReplyRecipients[2].Address == "two@example.org", "Reply-To addresses");
            var sent = new DateTime(2024, 1, 1, 10, 0, 0, DateTimeKind.Utc);
            Require(((DateTime)first.SentOn).ToUniversalTime() == sent, "sent date");
            Require(((DateTime)first.ReceivedTime).ToUniversalTime() == sent.AddMinutes(75), "delivery date");
            Require(second.SentOn == second.ReceivedTime, "delivery date fallback");
            string headers = first.PropertyAccessor.GetProperty("http://schemas.microsoft.com/mapi/proptag/0x007D001F");
            Require(headers.Contains("Received: from first.example.org") &&
                    !headers.Contains("X-Mozilla-", StringComparison.OrdinalIgnoreCase), "transport headers");
        }
        finally
        {
            if (root != null) ns.RemoveStore(root);
            if (!alreadyRunning && app.Explorers.Count == 0 && app.Inspectors.Count == 0) app.Quit();
        }
    }
}
