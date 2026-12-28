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
using Mail2Pst.Core.Discovery;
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
            Console.Error.WriteLine("  --no-originals               do not keep the original form of mail; it then comes back to Thunderbird as an equal mail, not byte for byte");
            Console.Error.WriteLine("  --no-deleted-mail            leave out mail that was deleted in Thunderbird but is still in the mail file");
            Console.Error.WriteLine("  --no-contacts                no contacts");
            Console.Error.WriteLine("  --no-appointments            no appointments");
            Console.Error.WriteLine("  --no-tasks                   no tasks");
            Console.Error.WriteLine("  --no-saved-searches          exclude saved searches and record the exclusion");
            Console.Error.WriteLine("  --no-todo-bar                no reminders and no To-Do List in Outlook for the items of the PST");
            Console.Error.WriteLine("  --detached-files-from <dir>  put files that you detached into this folder back into their mail");
            return 1;
        }

        string outputDir = resolved.OutputDir!;
        ConversionConfig config = resolved.Config!;

        bool onFat;
        try
        {
            long mail = MailBytes(config);
            // A mailbox can hold deleted mail, and a PST holds files without the text form that mail gives them. Less than a
            // quarter of the size is never enough.
            outputDir = Destination.Check(outputDir, config.DropExpunged ? 0 : mail / 4, resolved.Discovery?.Root ?? config.ProfilePath);
            Directory.CreateDirectory(outputDir);
            onFat = Destination.IsFat(outputDir) && mail > Destination.FatPartMB << 20;
            if (Destination.IsFat(outputDir))
                foreach (OutputGroupConfig group in config.Outputs) group.MaxSizeMB = Math.Min(group.MaxSizeMB ?? long.MaxValue, Destination.FatPartMB);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            string message = ex.Data.Count > 0 ? ex.Message : $"Failed to create output directory: {ex.Message}";
            CliArgs.WriteJsonLine(new { type = "error", stage = "convert", message, fatal = true });
            Console.Error.WriteLine(message);
            return 1;
        }

        CliArgs.WriteJsonLine(new { type = "started", input = resolved.InputLabel, outputDirectory = outputDir, deletedMail = config.DropExpunged ? "excluded" : "included" });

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
            }, cts.Token, precomputedTotalMessages: resolved.ExpectedTotal, skipTasks: resolved.NoTasks, skipAppointments: resolved.NoAppointments, prepare: r =>
            {
                RecordDiscovery(resolved, r);
                if (onFat) r.RecordIssue(new("output-split-for-drive", IssueOrigin.Notice, "", "The drive cannot hold files of 4 GB, so a larger PST is split into parts."));
            });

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
            var colourPlan = BuildColourPlan(report);

            CliArgs.WriteJsonLine(new
            {
                type = report.ExitCode == 0 ? "done" : "incomplete",
                outcome = report.OutcomeName,
                issues = report.IssueSummary,
                // additive (schemaVersion stays 1): what is not on this computer, apart from what the conversion did wrong
                unavailable = report.Unavailable,
                conversionErrors = report.ConversionErrors,
                acceptablePartials = report.AcceptablePartials,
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
            string message = Destination.Explain(ex, outputDir, "Conversion failed.");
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

    private static long MailBytes(ConversionConfig config)
    {
        long total = 0;
        foreach (string path in config.Outputs.SelectMany(o => o.Sources).Select(s => s.Path).Distinct(StringComparer.OrdinalIgnoreCase))
            try { if (File.Exists(path)) total += new FileInfo(path).Length; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }      // reported when it is read
        return total;
    }

    // Runs before the conversion, because what discovery left out decides whether anything is published.
    private static void RecordDiscovery(ConvertResolution resolved, ConversionReport report)
    {
        if (resolved.Discovery is { } discovery)
        {
            // The run itself reports the folders that it makes without their mail.
            var folders = discovery.Sources.Where(s => !s.IsReadable).Select(s => s.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Most skips have a matching warning. Count each omitted entry once.
            foreach (var skip in discovery.Skipped)
            {
                if (skip.Code == "metadata-files-skipped" || folders.Contains(skip.Path)) continue;
                if (skip.Code == "orphan-msf") continue;        // the index of a folder that is reported itself
                report.RecordSourceSkipped("", "Profile entry skipped.", "profile-" + skip.Code);
            }
            // Every other warning is an issue too. A new code counts as a loss until someone decides otherwise.
            var skipped = discovery.Skipped.Select(s => (s.Code, s.Path)).ToHashSet();
            var storesRead = resolved.Config!.Outputs.SelectMany(o => o.Calendars).Select(c => Path.GetFullPath(c.StorePath))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            bool calendars = !resolved.NoTasks || !resolved.NoAppointments;
            foreach (var warning in discovery.Warnings)
            {
                if (skipped.Contains((warning.Code, warning.Path)) || folders.Contains(warning.Path)) continue;
                if (warning.Code.Contains("calendar", StringComparison.Ordinal) && !calendars) continue;
                if (warning.Code.StartsWith("addressbook", StringComparison.Ordinal) && resolved.NoContacts) continue;
                // The run read this store itself and recorded the same warnings.
                if (warning.Code == "calendar-reader-warning" && storesRead.Contains(Path.GetFullPath(warning.Path))) continue;
                // Imported in full, only without a name or an account to file it under.
                bool harmless = warning.Code is "unregistered-calendar" or "calendar-ambiguous-account" or "addressbook-ambiguous-account"
                    or "calendar-reminders-off" or "settings-missing" or "addressbook-not-in-profile" or "account-folder-shared" or "folder-read-once" or "place-files-left-out" or "removed-account-folder" or "foreign-file";   // a server for looking people up, with nothing of the user in it
                report.RecordIssue(new("profile-" + warning.Code, harmless ? IssueOrigin.Notice : OriginOf(warning, resolved.Config!), "", warning.Message));
            }
        }
        else RecordFolderNames(resolved.Config!, report);
        if (resolved.Discovery is { } own) RecordAccountsWithoutAFolder(own, IssueOrigin.Unavailable, report);
    }

    private static void RecordAccountsWithoutAFolder(DiscoveryResult found, IssueOrigin origin, ConversionReport report, Func<string, bool>? taken = null)
    {
        // A place that is not there now, such as a drive that is not connected, is no fault of the run. The old folder of the account must not pass for it.
        foreach (AccountNote note in found.AccountNotes.Where(n => n.State == FolderState.NoFolder || n.Result == PlaceResult.NotFound))
            report.RecordIssue(new(ConversionReport.AccountNotHere, note.AccountId is null || origin == IssueOrigin.Unavailable ? origin : taken?.Invoke(note.AccountId) == true ? IssueOrigin.Unavailable : IssueOrigin.Notice, "", "Thunderbird has an account whose mail is not on this computer."));
    }

    private const string NothingStored = "calendar-nothing-stored", NotStored = "calendar-not-in-profile", FileNotRead = "calendar-file-not-read", BookMissing = "addressbook-file-missing";

    // The name that Outlook shows is a nearer one. Nothing is missing while the PST has the exact one.
    private static IssueOrigin OriginOf(DiscoveryWarning warning, ConversionConfig config) =>
        warning.Code == "invalid-folder-name" && Mail2Pst.Core.Writing.OriginalFolderNames.AreKept(config, warning) ? IssueOrigin.Notice : OriginOfName(warning.Code);

    private static IssueOrigin OriginOfName(string code) => code switch
    {
        "folder-name-recovered" or "folder-name-may-differ" => IssueOrigin.Notice,
        "folder-name-unverified" or "calendar-file-moved" => IssueOrigin.Source,      // converted, but nothing proves that it is the right one
        NotStored => IssueOrigin.Destination,       // Thunderbird shows it, and only its server has it
        NothingStored or FileNotRead or BookMissing or "settings-unreadable" or "settings-damaged" or "place-file-unreadable" => IssueOrigin.Unavailable,
        _ => IssueOrigin.Converter,
    };

    /// <summary>
    /// The app looks for the folders in a run of its own and sends a config with their names. What is not sure about
    /// those names belongs in the report of this run. Where the config gives a folder another name, nothing is said.
    /// </summary>
    private static void RecordFolderNames(ConversionConfig config, ConversionReport report)
    {
        if (string.IsNullOrWhiteSpace(config.ProfilePath) || !Directory.Exists(config.ProfilePath)) return;
        DiscoveryResult found;
        try { found = MailProfileDiscovery.Discover(config.ProfilePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }       // its files are read, and reported, later
        var sources = config.Outputs.SelectMany(o => o.Sources.Select(s => (Output: o, Source: s, Path: Path.GetFullPath(s.Path)))).ToList();
        bool Taken(string account) => sources.Any(s => IsAtOrBelow(s.Path, account));
        // Who takes all accounts expects all mail. Who takes only some of them hears about the rest, and gets the result.
        // The app can leave out empty folders, so an account that has no others does not count.
        IssueOrigin rest = found.Sources.Where(s => s.State != FolderState.Empty && s.AccountId is not null).All(s => Taken(s.AccountId!)) ? IssueOrigin.Converter : IssueOrigin.Notice;
        // The old folder of an account that is elsewhere now must not pass for the account.
        var moved = found.AccountNotes.Where(n => n.State == FolderState.Moved && n.Result is PlaceResult.Unknown or PlaceResult.Unreadable && (n.AccountId is null || Taken(n.AccountId)))
            .Select(n => n.AccountId is null ? rest : IssueOrigin.Converter).ToList();
        if (moved.Count > 0)
            report.RecordIssue(new("profile-custom-mail-location", moved.Contains(IssueOrigin.Converter) ? IssueOrigin.Converter : IssueOrigin.Notice, "", "Thunderbird keeps the mail of an account in another folder, which was not read."));
        RecordAccountsWithoutAFolder(found, rest == IssueOrigin.Converter ? IssueOrigin.Unavailable : rest, report, Taken);
        // The run reports the folders that it makes itself. Of the other places that were not read, it knows nothing.
        var folders = found.Sources.Where(s => !s.IsReadable).Select(s => s.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var skip in found.Skipped.Where(s => s.Code is "symlink-skipped" or "unreadable" or "unexpected-subdirectory" && !folders.Contains(s.Path)))
        {
            string? account = found.Accounts.Select(a => a.Id).FirstOrDefault(a => IsAtOrBelow(skip.Path, a));
            if (account is null && skip.Code == "symlink-skipped" && Directory.Exists(skip.Path)) continue;      // an account, reported above
            if (account is not null && !Taken(account)) continue;
            report.RecordIssue(new("profile-" + skip.Code, account is null ? rest : IssueOrigin.Converter, "", "Profile entry skipped."));
        }
        // Nobody knows what these settings said, so mail can be missing. That an account shares its folder is only good to know.
        foreach (var warning in found.Warnings)
            if (warning.Code is "settings-unreadable" or "settings-damaged")
                report.RecordIssue(new("profile-" + warning.Code, rest == IssueOrigin.Converter ? IssueOrigin.Unavailable : IssueOrigin.Notice, "", warning.Message));
            else if (warning.Code == "settings-missing" && rest == IssueOrigin.Converter || warning.Code is "account-folder-shared" or "folder-read-once" or "place-files-left-out" or "place-file-unreadable" && Taken(warning.Path) || warning.Code == "removed-account-folder" && !Taken(warning.Path))      // it was in the list when the user chose
                report.RecordIssue(new("profile-" + warning.Code, warning.Code == "place-file-unreadable" ? IssueOrigin.Unavailable : IssueOrigin.Notice, "", warning.Message));
        foreach (var warning in found.Warnings)
        {
            if (warning.Code is not ("folder-name-recovered" or "folder-name-unverified" or "folder-name-may-differ" or "invalid-folder-name" or "duplicate-target-folder-path")
                || warning.TargetFolderPath is not { Count: > 0 } target) continue;
            string path = Path.GetFullPath(warning.Path);
            bool used = warning.Code == "duplicate-target-folder-path"
                ? sources.Where(s => warning.RelatedPaths?.Any(r => string.Equals(Path.GetFullPath(r), s.Path, StringComparison.OrdinalIgnoreCase)) == true)
                    .GroupBy(s => (s.Output, FolderPathKey.Join(s.Source.TargetFolderPath ?? []).ToUpperInvariant())).Any(g => g.Count() > 1)
                : sources.Any(s => s.Source.TargetFolderPath?.Any(p => Shown(p) == Shown(target[^1])) == true && (string.Equals(s.Path, path, StringComparison.OrdinalIgnoreCase)
                    || s.Path.StartsWith(path + ".sbd" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)));
            if (used) report.RecordIssue(new("profile-" + warning.Code, OriginOf(warning, config), "", warning.Message));
        }

        // Thunderbird does not show a file that lies beside the accounts, but the user can have put mail in it.
        foreach (var warning in found.Warnings.Where(w => w.Code is "foreign-file" or "unexpected-file-in-store-root"))
            if (found.Accounts.Select(a => a.Id).FirstOrDefault(a => IsAtOrBelow(warning.Path, a)) is not { } account || Taken(account))
                report.RecordIssue(new("profile-" + warning.Code, IssueOrigin.Notice, "", warning.Message));

        // The config cannot name the calendars of a file that could not be read. When it does name one, the run reads the file again and reports it.
        var stores = config.Outputs.SelectMany(o => o.Calendars).Select(c => Path.GetFullPath(c.StorePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var warning in found.Warnings.Where(w => w.Code == MailProfileDiscovery.StoreReadFailed && !stores.Contains(Path.GetFullPath(w.Path))))
            report.RecordIssue(new("profile-" + warning.Code, IssueOrigin.Converter, "", warning.Message));

        // The same for address books.
        if (config.Outputs.Any(o => o.Contacts.Count > 0))
            foreach (var warning in found.Warnings.Where(w => w.Code == BookMissing))
                report.RecordIssue(new("profile-" + BookMissing, OriginOfName(BookMissing), "", warning.Message));

        // Without a calendar in the config, the user did not ask for any.
        if (config.Outputs.Any(o => o.Calendars.Count > 0))
            foreach (var warning in found.Warnings.Where(w => w.Code == NothingStored))
                report.RecordIssue(new("profile-" + NothingStored, OriginOfName(NothingStored), "", warning.Message));

        // Where no calendar has an entry, the config can lack them all without a choice of the user.
        if (config.Outputs.Any(o => o.Calendars.Count > 0) || found.Calendars.All(c => c.EventCount + c.TaskCount == 0))
            foreach (var warning in found.Warnings.Where(w => w.Code is NotStored or FileNotRead))
                report.RecordIssue(new("profile-" + warning.Code, OriginOfName(warning.Code), "", warning.Message));

        static bool IsAtOrBelow(string path, string folder) =>
            (Path.GetFullPath(path) + Path.DirectorySeparatorChar).StartsWith(Path.GetFullPath(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        // A second folder with one name has a number in the config, and a PST cannot hold some characters.
        static string Shown(string segment) => Mail2Pst.Core.Writing.OriginalFolderNames.Shown(FolderSegment.Name(segment));
    }

    private static object[] BuildColourPlan(ConversionReport report)
    {
        var list = new List<object>();
        foreach (var c in report.UsedColours)
            list.Add(new { name = c.Name, hex = c.Hex, outlookColor = c.OutlookColor, action = c.Action });
        return list.ToArray();
    }
}
