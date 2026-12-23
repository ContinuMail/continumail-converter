// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;

namespace Mail2Pst.Cli;

internal static class AcceptCommand
{
    internal static int Run(string[] args)
    {
        string? partial = CliArgs.Flag(args, "--partial");
        if (args.Length != 2 || string.IsNullOrWhiteSpace(partial))
            return Fail("accept requires --partial <folder>, the 'partial' folder from an 'incomplete' result with outcome 'source-damaged'.");
        try
        {
            CliArgs.WriteJsonLine(new { type = "accepted", command = "accept", outputs = StagedOutput.Accept(partial) });
            return 0;
        }
        catch (Exception ex) { return Fail(UserMessage.ForError(ex, "The output was not accepted.")); }
    }

    private static int Fail(string message)
    {
        CliArgs.WriteJsonLine(new { type = "error", command = "accept", stage = "accept", message, fatal = true });
        Console.Error.WriteLine(message);
        return 1;
    }
}
