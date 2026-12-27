// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Mork;
using Mail2Pst.Core.Parsing;

namespace Mail2Pst.Fuzz;

/// <summary>The input never reached the parser, so nothing was tested.</summary>
public sealed class FuzzSetupException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// One target per fuzzed parser. Each runs the parser over the input bytes and swallows ONLY the
/// whitelisted graceful exceptions (MorkFormatException / FormatException / IOException) — the
/// documented "degrade to a skip" contract. Any other exception type escapes, so libFuzzer (or the
/// replay driver) records it as a crash: that is the bug class we are hunting.
/// </summary>
public static class FuzzTargets
{
    // The documented "degrade to a skip" outcomes. Anything else escaping the target is a finding.
    private static bool IsGraceful(Exception ex) =>
        ex is MorkFormatException or FormatException or IOException;

    public static void RunMork(ReadOnlySpan<byte> data)
    {
        // MorkReader is byte-friendly via Parse(Stream); no temp file needed.
        using var ms = new MemoryStream(data.ToArray());
        try
        {
            _ = MorkReader.Parse(ms);
        }
        catch (Exception ex) when (IsGraceful(ex)) { /* graceful: malformed/hostile Mork -> skip */ }
    }

    public static List<ParseResult> RunMbox(ReadOnlySpan<byte> data) =>
        RunMbox(data, Path.Combine(Path.GetTempPath(), "mail2pst-fuzz"), createDir: true);

    public static List<ParseResult> RunMbox(ReadOnlySpan<byte> data, string dir, bool createDir = false)
    {
        // MboxParser.Parse is path-based, so spill the input to a scratch file per iteration.
        string path = Path.Combine(dir, $"{Guid.NewGuid():N}.mbox");
        try
        {
            // Draining the enumerable is what actually runs the parse. Per-message FormatException and
            // IOException are turned into ParseResult.Failed inside the parser, so an IOException that
            // gets here comes from the scratch file: the input was not tested.
            if (createDir) Directory.CreateDirectory(dir);
            File.WriteAllBytes(path, data.ToArray());
            return new MboxParser().Parse(path).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new FuzzSetupException("The scratch file could not be used: " + ex.Message, ex);
        }
        catch (FormatException) { return []; }
        finally
        {
            try { File.Delete(path); } catch { /* best-effort cleanup */ }
        }
    }
}
