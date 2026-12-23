// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Mail2Pst.Core;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Progress;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;

namespace Mail2Pst.Cli;

internal static class ConvertCommand
{
    internal static int Run(string[] args)
    {
        ConvertResolution resolved = ConvertInput.Resolve(args);
        if (resolved.Error is not null)
        {
            CliArgs.WriteJsonLine(new { type = "error", stage = "convert", message = resolved.Error, fatal = true });
            Console.Error.WriteLine(resolved.Error);
            Console.Error.WriteLine("Usage:");
            Console.Error.WriteLine("  continumail-convert convert --config <config.json> --output <dir>");
            Console.Error.WriteLine("  continumail-convert convert --profile <dir> [--config <options.json>] --output <dir>");
            return 1;
        }

        string outputDir = resolved.OutputDir!;
        ConversionConfig config = resolved.Config!;

        try
        {
            Directory.CreateDirectory(outputDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            CliArgs.WriteJsonLine(new { type = "error", stage = "convert", message = $"Failed to create output directory: {ex.Message}", fatal = true });
            Console.Error.WriteLine($"Failed to create output directory: {ex.Message}");
            return 1;
        }

        CliArgs.WriteJsonLine(new { type = "started", input = resolved.InputLabel, outputDirectory = outputDir });

        // Output PSTs are built from scratch by PSTFile.CreateEmptyStore — no template seed
        // is copied or read, so nothing needs to be extracted here.
        var runner = new ConversionRunner();

        using var cts = new CancellationTokenSource();

        // Trigger 1 (the Tauri-on-Windows path): a "cancel" line on stdin. Background,
        // non-blocking, and quiet when stdin is closed/redirected/non-interactive.
        var stdinReader = new Thread(() =>
        {
            try
            {
                string? line;
                while ((line = Console.In.ReadLine()) is not null)
                {
                    if (string.Equals(line.Trim(), "cancel", StringComparison.OrdinalIgnoreCase))
                    {
                        cts.Cancel();
                        return;
                    }
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }) { IsBackground = true };
        stdinReader.Start();

        // Trigger 2: Ctrl+C / SIGINT. e.Cancel = true prevents the runtime's hard exit
        // so cleanup can run.
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        // Trigger 3: SIGTERM (graceful termination from a parent process / manual CLI).
        // PosixSignal.SIGTERM is supported cross-platform by the .NET runtime — on Windows
        // it maps to the native termination path — so no #if/OS guard is needed here.
        // ctx.Cancel = true requests a graceful stop.
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
        {
            ctx.Cancel = true;
            cts.Cancel();
        });

        IReadOnlyList<string> completed = Array.Empty<string>();
        string[] kept = Array.Empty<string>();
        var leftovers = StagedOutput.FindLeftovers(outputDir);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            var report = runner.Run(config, outputDir, evt =>
            {
                switch (evt)
                {
                    case ScanEvent s:
                        CliArgs.WriteJsonLine(new { type = "scan", totalMessages = s.TotalMessages });
                        break;
                    case ProgressEvent p:
                        CliArgs.WriteJsonLine(new { type = "progress", converted = p.Converted, total = p.TotalMessages,
                            warnings = p.Warnings, skipped = p.Skipped, bytes = p.EstimatedOutputBytes,
                            // CurrentSource is a contact or calendar item id, which can hold an address.
                            currentSource = "", currentFolder = p.CurrentFolder,
                            // additive, non-breaking (schemaVersion stays 1):
                            contactsConverted = p.ContactsConverted,
                            contactsTotal = p.ContactsTotal,
                            phase = p.Phase,
                            appointmentsConverted = p.AppointmentsConverted,
                            appointmentsTotal = p.AppointmentsTotal,
                            tasksConverted = p.TasksConverted,
                            tasksTotal = p.TasksTotal });
                        break;
                    case WarningEvent w:
                        CliArgs.WriteJsonLine(new { type = "warning", source = "", identifier = FidelityReport.SafeReference(w.Identifier),
                            reason = UserMessage.ForWarning(w.Code, w.Reason, "Conversion warning"), code = w.Code });
                        break;
                }
            }, cts.Token, precomputedTotalMessages: resolved.ExpectedTotal, skipTasks: resolved.NoTasks, skipAppointments: resolved.NoAppointments, prepare: r => RecordDiscovery(resolved, r));

            stopwatch.Stop();

            if (report.Cancelled)
            {
                // Terminal and mutually exclusive with `done`: do not write the success
                // reports. Surface what was deleted and what completed parts remain.
                CliArgs.WriteJsonLine(new
                {
                    type = "cancelled",
                    deleted = report.DeletedFiles,
                    outputs = report.OutputFiles,
                    partial = report.Partials.FirstOrDefault()?.DirectoryPath,
                    partials = report.Partials.Select(p => p.DirectoryPath),
                    leftovers,
                    converted = report.ConvertedCount,
                    skipped = report.SkippedCount,
                    sourcesSkipped = report.SourcesSkipped,
                    warnings = report.WarningCount,
                    elapsedMs = stopwatch.ElapsedMilliseconds,
                });
                return 2;
            }

            completed = report.OutputFiles;
            kept = report.Partials.Select(p => p.DirectoryPath).ToArray();
            string reportJsonPath = ReportFiles.Write(Path.Combine(outputDir, "conversion-report"), report.ToJson(), report.ToSummary());
            foreach (var staged in report.Partials) staged.SetReport(reportJsonPath);

            // Built from the report's GLOBAL union of calendar/task category names across all output
            // groups; each PST only bakes its own per-plan subset, so for a multi-output config this
            // reported plan can list names/colours not present in a given individual PST's FAI
            // (single-output configs are identical). Unchanged from prior behavior.
            var colourPlan = BuildColourPlan(config.ProfilePath, report.CalendarCategoryNames);

            CliArgs.WriteJsonLine(new
            {
                type = report.ExitCode == 0 ? "done" : "incomplete",
                outcome = report.OutcomeName,
                issues = report.IssueSummary,
                converted = report.ConvertedCount,
                skipped = report.SkippedCount,
                sourcesSkipped = report.SourcesSkipped,
                warnings = report.WarningCount,
                outputs = report.OutputFiles,
                partial = report.Partials.FirstOrDefault()?.DirectoryPath,
                partials = report.Partials.Select(p => p.DirectoryPath),
                leftovers,
                outputDirectory = outputDir,
                report = reportJsonPath,
                elapsedMs = stopwatch.ElapsedMilliseconds,
                enrichment = report.EnrichmentSummary,
                colourPlan = colourPlan,
                // additive contact summary fields (non-breaking; schemaVersion stays 1):
                contactsConverted = report.ContactsConverted,
                contactsSkipped = report.ContactsSkipped,
                contactWarnings = report.ContactWarningCount,
                // additive appointment/task summary fields (non-breaking; schemaVersion stays 1):
                appointmentsConverted = report.AppointmentsConverted,
                appointmentsSkipped = report.AppointmentsSkipped,
                appointmentWarnings = report.AppointmentWarningCount,
                tasksConverted = report.TasksConverted,
                tasksSkipped = report.TasksSkipped,
                taskWarnings = report.TaskWarningCount,
            });

            return report.ExitCode;
        }
        catch (ConfigValidationException ex)
        {
            // Describes the caller's own configuration, never mail content.
            CliArgs.WriteJsonLine(new { type = "error", stage = "convert", message = ex.Message, fatal = true, outputs = completed, leftovers });
            Console.Error.WriteLine($"Config error: {ex.Message}");
            return 1;
        }
        catch (Exception ex)
        {
            string message = UserMessage.ForError(ex, "Conversion failed.");
            var outputs = ex.Data["CompletedOutputs"] as string[] ?? completed;
            var partials = ex.Data["Partials"] as string[] ?? kept;
            CliArgs.WriteJsonLine(new { type = "error", stage = "convert", message, fatal = true, outputs,
                partial = partials.FirstOrDefault(), partials, leftovers,
                unverifiedOutputs = ex.Data["UnverifiedOutputs"] as string[] ?? Array.Empty<string>() });
            Console.Error.WriteLine(message);
            return 1;
        }
        finally
        {
            // No temp template to clean up — output is created from scratch.
        }
    }

    // Runs before the conversion, because what discovery left out decides whether anything is published.
    private static void RecordDiscovery(ConvertResolution resolved, ConversionReport report)
    {
        if (resolved.Discovery is { } discovery)
        {
            // Most skips have a matching warning. Count each omitted entry once.
            foreach (var skip in discovery.Skipped)
            {
                if (skip.Code == "metadata-files-skipped") continue;
                // Mail that was never downloaded is only on the server. Nothing stored on this computer is missing.
                if (skip.Code == "orphan-msf" && Path.GetRelativePath(discovery.Root, skip.Path).StartsWith("ImapMail" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    && discovery.Warnings.Any(w => w.Code == skip.Code && w.Path == skip.Path))   // no such warning: the folder is a Maildir
                {
                    report.RecordIssue(new("profile-orphan-msf", IssueOrigin.Notice, "", "An IMAP folder has no downloaded mail. Its mail is only on the server."));
                    continue;
                }
                report.RecordSourceSkipped("", "Profile entry skipped.", "profile-" + skip.Code);
            }
            // Every other warning is an issue too. A new code counts as a loss until someone decides otherwise.
            var skipped = discovery.Skipped.Select(s => (s.Code, s.Path)).ToHashSet();
            var storesRead = resolved.Config!.Outputs.SelectMany(o => o.Calendars).Select(c => Path.GetFullPath(c.StorePath))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool calendars = !resolved.NoTasks || !resolved.NoAppointments;
            foreach (var warning in discovery.Warnings)
            {
                if (skipped.Contains((warning.Code, warning.Path))) continue;
                if (warning.Code.Contains("calendar", StringComparison.Ordinal) && !calendars) continue;
                // The run read this store itself and recorded the same warnings.
                if (warning.Code == "calendar-reader-warning" && storesRead.Contains(Path.GetFullPath(warning.Path))) continue;
                // Imported in full, only without a name or an account to file it under.
                bool harmless = warning.Code is "unregistered-calendar" or "calendar-ambiguous-account" or "addressbook-ambiguous-account";
                report.RecordIssue(new("profile-" + warning.Code, harmless ? IssueOrigin.Notice : IssueOrigin.Converter, "", warning.Message));
            }
        }
    }

    private static object[] BuildColourPlan(string? profilePath, IReadOnlyList<string> calendarCategoryNames)
    {
        var plan = Mail2Pst.Core.OutlookCategories.CategoryFaiPlanner.BuildPlan(profilePath, calendarCategoryNames);
        var list = new List<object>();
        foreach (var c in plan)
            list.Add(new { name = c.Name, hex = c.Hex, outlookColor = c.OutlookColor, action = c.Action });
        return list.ToArray();
    }
}
