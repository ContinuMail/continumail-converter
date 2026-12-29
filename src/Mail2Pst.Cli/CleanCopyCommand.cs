// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Threading;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;

namespace Mail2Pst.Cli;

/// <summary>Makes a copy of a PST to give away: without the kept originals and without edited or deleted content.</summary>
internal static class CleanCopyCommand
{
    private const string Command = "clean-copy";

    internal static int Run(string[] args, CancellationToken token = default)
    {
        string? input = CliArgs.Flag(args, "--input"), output = CliArgs.Flag(args, "--output");
        if (string.IsNullOrWhiteSpace(input) || string.IsNullOrWhiteSpace(output)) return Fail("clean-copy requires --input <path.pst> and --output <new.pst>.");
        if (!File.Exists(input)) return Fail($"Input PST not found: {input}");
        try
        {
            // The copy is as large as the PST.
            output = Destination.Check(output, new FileInfo(input).Length);
            CliArgs.WriteJsonLine(new { type = "started", command = Command, input, output });
            CleanCopy.Result made = CleanCopy.Make(input, output, token);
            CliArgs.WriteJsonLine(new { type = "done", command = Command, outputs = new[] { Path.GetFullPath(output) }, mailsCleaned = made.Mails, bytesWiped = made.Wiped, leftovers = CleanCopy.Leftovers(output) });
            return 0;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            CliArgs.WriteJsonLine(new { type = "cancelled", command = Command });
            return 2;
        }
        catch (Exception ex) { return Fail(UserMessage.AboutPst(ex, Destination.Explain(ex, output, "The copy was not made."))); }
    }

    private static int Fail(string message)
    {
        CliArgs.WriteJsonLine(new { type = "error", command = Command, stage = Command, message, fatal = true });
        Console.Error.WriteLine(message);
        return 1;
    }
}
