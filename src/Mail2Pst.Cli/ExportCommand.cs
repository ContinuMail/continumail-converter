// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Writing;

namespace Mail2Pst.Cli;

/// <summary>
/// The reverse `export` subcommand: reads one PST and writes a Thunderbird-importable mbox tree under
/// --output. Mirrors the forward <see cref="ConvertCommand"/> and reuses the same JSON-Lines contract
/// (via <see cref="CliArgs.WriteJsonLine"/> → CliEventSerializer, so every event carries schemaVersion).
/// Every event is tagged command="export" so a consumer can discriminate it from the forward stream.
/// Preview returns folder IDs and a file stamp for a subsequent selection.
/// </summary>
internal static class ExportCommand
{

    private sealed record Selection(string Stamp, HashSet<uint> Ids);
    private static string Stamp(string path)
    {
        var file = new FileInfo(path);
        return $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
    }

    internal static int RunInteractive(string[] args) => Interruptible(token => Run(args, token), !CliArgs.HasFlag(args, "--preview"));

    /// <summary>Ctrl+C or a line with "cancel" stops the command in order.</summary>
    internal static int Interruptible(Func<CancellationToken, int> run, bool listen = true)
    {
        using var source = new CancellationTokenSource();
        void Interrupt(object? sender, ConsoleCancelEventArgs e) { e.Cancel = true; source.Cancel(); }
        Console.CancelKeyPress += Interrupt;
        var reader = new Thread(() =>
        {
            try
            {
                while (Console.ReadLine() is string line)
                    if (line.Trim().Equals("cancel", StringComparison.OrdinalIgnoreCase))
                    {
                        source.Cancel();
                        return;
                    }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }) { IsBackground = true };
        if (listen) reader.Start();
        try { return run(source.Token); }
        finally { Console.CancelKeyPress -= Interrupt; }
    }

    internal static int Run(string[] args, CancellationToken token = default)
    {
        string? input = CliArgs.Flag(args, "--input");
        string? output = CliArgs.Flag(args, "--output");
        bool includeEmpty = !CliArgs.HasFlag(args, "--skip-empty");     // --include-empty of older versions is the default now
        bool followUp = !CliArgs.HasFlag(args, "--no-follow-up-calendar");
        bool inNotes = !CliArgs.HasFlag(args, "--no-contact-values-in-notes");

        bool preview = CliArgs.HasFlag(args, "--preview");
        if (string.IsNullOrWhiteSpace(input) || (!preview && string.IsNullOrWhiteSpace(output)))
        {
            const string msg = "export requires --input <path.pst> and --output <dir>.";
            CliArgs.WriteJsonLine(new { type = "error", command = "export", stage = "export", message = msg, fatal = true });
            Console.Error.WriteLine(msg);
            Console.Error.WriteLine("Usage:");
            Console.Error.WriteLine("  continumail-convert export --input <path.pst> --output <dir> [--skip-empty] [--no-follow-up-calendar] [--no-contact-values-in-notes]");
            return 1;
        }

        if (!File.Exists(input))
        {
            string msg = $"Input PST not found: {input}";
            CliArgs.WriteJsonLine(new { type = "error", command = "export", stage = "export", message = msg, fatal = true });
            Console.Error.WriteLine(msg);
            return 1;
        }



        var runner = new PstExportRunner { FollowUpCalendar = followUp, ContactValuesInNotes = inNotes };
        ExportReport report;
        IReadOnlyList<string> leftovers = Array.Empty<string>();
        try
        {
            if (preview)
            {
                string stamp = Stamp(input);
                var warnings = new List<string>();
                var folders = PstMailReader.InspectAllFolders(input, warnings.Add, token);
                CliArgs.WriteJsonLine(new { type = "preview", command = "export", folders, warnings, stamp });
                return 0;
            }

            HashSet<uint>? selected = null;
            if (CliArgs.HasFlag(args, "--selection"))
            {
                string path = CliArgs.Flag(args, "--selection") ?? throw new ArgumentException("Missing selection file.").Shown();
                var selection = JsonSerializer.Deserialize<Selection>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (selection?.Ids is not { Count: > 0 } || selection.Stamp != Stamp(input))
                    throw new ArgumentException("No folders selected or the PST has changed. Preview it again.").Shown();
                selected = selection.Ids;
            }
            output = Destination.Check(output!, 0);
            CliArgs.WriteJsonLine(new { type = "started", command = "export", input, outputDirectory = output, includeEmpty, followUpCalendar = followUp });
            string target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output!));
            leftovers = StagedOutput.FindLeftovers(Path.GetDirectoryName(target) ?? target, Path.GetFileName(target));
            var progressGate = new ExportProgressGate(TimeSpan.FromMilliseconds(100));
            report = runner.Run(
                input, output!, includeEmpty,
                onWarning: ExportIssues.Sink<string>((w, code, _) => CliArgs.WriteJsonLine(BuildWarningEvent(w, code))),
                onProgress: p => { if (progressGate.ShouldEmit(p)) CliArgs.WriteJsonLine(BuildProgressEvent(p)); },
                onSkipped: ExportIssues.Sink<ExportSkip>((s, code, _) => CliArgs.WriteJsonLine(BuildSkippedEvent(s, code))), selected: selected, token: token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            CliArgs.WriteJsonLine(new { type = "cancelled", command = "export", leftovers });
            return 2;
        }
        catch (Exception ex)
        {
            string message = UserMessage.AboutPst(ex, Destination.Explain(ex, output ?? ".", "Export failed."));
            CliArgs.WriteJsonLine(new { type = "error", command = "export", stage = "export", message, fatal = true,
                partial = (ex.Data["Partials"] as string[])?.FirstOrDefault(), leftovers });
            Console.Error.WriteLine(message);
            return 1;
        }

        // Reports go BESIDE the tree, never inside it: a PST folder can legally be named "export-report.json".
        string reportJsonPath;
        string[] outputs = report.StagedIn is null ? new[] { report.OutputRoot } : Array.Empty<string>();
        try
        {
            reportJsonPath = ReportFiles.Write(Path.TrimEndingDirectorySeparator(report.OutputRoot) + ".export-report", report.ToJson(), report.ToSummary());
            foreach (var staged in report.Partials) staged.SetReport(reportJsonPath);
        }
        catch (Exception ex)
        {
            string message = UserMessage.ForError(ex, "Export report could not be saved.");
            CliArgs.WriteJsonLine(new
            {
                type = "error", command = "export", stage = "report", message, fatal = true,
                outputs, partial = report.StagedIn, leftovers,
                outputDirectory = report.OutputRoot, outputPreserved = Directory.Exists(report.StagedIn ?? report.OutputRoot),
            });
            Console.Error.WriteLine($"Report write failed (mbox tree preserved): {message}");
            return 1;
        }

        CliArgs.WriteJsonLine(new
        {
            type = report.ExitCode == 0 ? "done" : "incomplete", command = "export",
            outcome = report.OutcomeName,
            issues = report.IssueSummary,
            messagesExported = report.MessagesExported,
            contactsExported = report.ContactsExported,
            appointmentsExported = report.AppointmentsExported,
            tasksExported = report.TasksExported,
            followUpTasks = report.FollowUpTasks,
            originals = report.Originals,
            signatures = report.Signatures,
            foldersWritten = report.FoldersWritten,
            mboxFileCount = report.MboxFiles.Count,
            skipped = report.SkippedCount,
            foldersUnreadable = report.FoldersUnreadable,
            warnings = report.WarningCount,
            outputs,
            partial = report.StagedIn,
            acceptablePartials = report.AcceptablePartials,
            leftovers,
            outputDirectory = report.OutputRoot,
            report = reportJsonPath,
            elapsedMs = (long)report.Elapsed.TotalMilliseconds,
        });
        return report.ExitCode;
    }

    // Event factories: one place that owns the discriminated wire shape of each streamed event, so a
    // skip and a warning are provably disjoint and each is unit-testable without a PST.
    internal static object BuildWarningEvent(string message, string code = "unclassified") =>
        new { type = "warning", command = "export", message = UserMessage.ForWarning(code, message, "Export warning"), code };

    internal static object BuildProgressEvent(ExportProgress p) =>
        new { type = "progress", command = "export", messagesExported = p.MessagesExported, currentFolder = p.CurrentFolder };

    internal static object BuildSkippedEvent(ExportSkip s, string code = "unclassified") =>
        new { type = "skipped", command = "export", folderPath = FidelityReport.HideAddresses(s.FolderPath), messageIndex = s.MessageIndex, reason = code };
}
