// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Cli;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Scanning;

namespace Mail2Pst.Cli;

internal static class ScanCommand
{
    internal static int Run(string[] args)
    {
        List<string> inputPaths = CliArgs.Flags(args, "--input");
        string? inputListPath = CliArgs.Flag(args, "--input-list");
        string sourceType = CliArgs.Flag(args, "--type") ?? "mbox";
        bool streaming = CliArgs.HasFlag(args, "--progress");
        // One file that cannot be read then only counts for itself.
        bool keepGoing = CliArgs.HasFlag(args, "--keep-going");

        // --input-list: one path per line, used verbatim (blank lines ignored). Lets
        // callers with hundreds of sources stay under the Windows 32,767-char
        // command-line limit.
        if (CliArgs.HasFlag(args, "--input-list") && inputListPath is null)
        {
            Console.Error.WriteLine("--input-list requires a file path.");
            return 1;
        }
        if (inputListPath is not null)
        {
            if (!File.Exists(inputListPath))
            {
                Console.Error.WriteLine($"Input list file not found: {inputListPath}");
                return 1;
            }
            string[] listLines;
            try
            {
                listLines = File.ReadAllLines(inputListPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Cannot read input list file: {ex.Message}");
                return 1;
            }
            foreach (string line in listLines)
            {
                if (!string.IsNullOrWhiteSpace(line)) inputPaths.Add(line);
            }
        }

        // The same source given twice (across --input and --input-list) is almost
        // certainly accidental — scan it once and say so. Dedupe key = canonical full path
        // (Path.GetFullPath; symlinks/hardlinks are NOT resolved); case-insensitive on
        // Windows/macOS (deliberate simplification matching the common platform default),
        // case-sensitive on Linux.
        StringComparer pathComparer = OperatingSystem.IsLinux()
            ? StringComparer.Ordinal
            : StringComparer.OrdinalIgnoreCase;
        var seen = new HashSet<string>(pathComparer);
        var deduped = new List<string>(inputPaths.Count);
        foreach (string inputPath in inputPaths)
        {
            string canonical;
            try { canonical = Path.GetFullPath(inputPath); }
            catch (Exception ex) when (ex is ArgumentException or PathTooLongException or NotSupportedException)
            {
                canonical = inputPath; // let the existing not-found validation surface it
            }
            if (seen.Add(canonical)) deduped.Add(inputPath);
            else Console.Error.WriteLine($"Warning: duplicate input ignored: {inputPath}");
        }
        inputPaths = deduped;

        if (inputPaths.Count == 0)
        {
            Console.Error.WriteLine("Usage: continumail-convert scan --input <path> [--input <path> ...] [--input-list <file>] [--type mbox] [--keep-going]");
            return 1;
        }

        foreach (string inputPath in inputPaths)
        {
            if (!keepGoing && !File.Exists(inputPath) && !Directory.Exists(Path.Combine(inputPath, "cur")))
            {
                Console.Error.WriteLine($"Input file not found: {inputPath}");
                return 1;
            }
        }

        try
        {
            var scanRunner = new ScanRunner();

            Action<ScanProgress>? onProgress = streaming
                ? p => CliArgs.WriteJsonLine(new { type = "scanProgress", bytes = p.Bytes, totalBytes = p.TotalBytes })
                : null;

            ScanReport report = scanRunner.Scan(inputPaths, sourceType, onProgress, keepGoing);

            static string? Iso(DateTimeOffset? d) =>
                d?.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

            var output = new
            {
                type = "scan",
                totals = new
                {
                    messages = report.Totals.Messages,
                    bytes = report.Totals.Bytes,
                    sourceBytes = report.Totals.SourceBytes,
                    sources = report.Totals.Sources,
                },
                sources = report.Sources.Select(s => new
                {
                    id = s.Id,
                    path = s.Path,
                    displayName = s.DisplayName,
                    messages = s.Messages,
                    bytes = s.EstimatedBytes,
                    sourceBytes = s.SourceBytes,
                    dateFrom = Iso(s.DateFrom),
                    dateTo = Iso(s.DateTo),
                    warnings = s.Warnings,
                    skipped = s.Skipped,
                    deleted = s.Deleted,
                    failed = s.Failed,
                    modified = s.Modified?.ToString("O", CultureInfo.InvariantCulture),
                }),
                skipped = report.Skipped.Select(s => new { source = s.SourcePath, identifier = s.Identifier, reason = s.Reason }),
                warnings = report.Warnings.Select(w => new { source = w.SourcePath, identifier = w.Identifier, reason = w.Reason }),
            };

            Console.WriteLine(CliEventSerializer.Serialize(output, indented: !streaming));

            return 0;
        }
        catch (NotSupportedException ex)
        {
            Console.Error.WriteLine($"Unsupported source type '{sourceType}': {ex.Message}");
            return 1;
        }
        catch (Exception ex) when (ex is RawMessageSpillException or AttachmentSpillException)
        {
            Console.Error.WriteLine(UserMessage.ForError(ex, "The scan failed."));
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Fatal error: {ex.Message}");
            return 1;
        }
    }
}
