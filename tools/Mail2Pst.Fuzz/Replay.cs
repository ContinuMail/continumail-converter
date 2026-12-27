// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;

namespace Mail2Pst.Fuzz;

/// <summary>Runs files through a target. Only inputs that reached the parser are counted.</summary>
public static class Replay
{
    /// <returns>0 when every input was tested, 1 after an unexpected exception, 2 when an input could not be tested.</returns>
    public static int Run(IEnumerable<string> files, Action<byte[]> target, TextWriter output, TextWriter error)
    {
        int tested = 0, unexpected = 0, notTested = 0;
        foreach (string file in files)
        {
            byte[] bytes;
            try { bytes = File.ReadAllBytes(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                notTested++;
                error.WriteLine($"NOT TESTED {Path.GetFileName(file)}: {ex.Message}");
                continue;
            }
            try { target(bytes); tested++; }
            catch (FuzzSetupException ex)
            {
                notTested++;
                error.WriteLine($"NOT TESTED {Path.GetFileName(file)}: {ex.Message}");
            }
            catch (Exception ex)
            {
                tested++;
                unexpected++;
                error.WriteLine($"UNEXPECTED {ex.GetType().Name} on {Path.GetFileName(file)}: {ex.Message}");
            }
        }
        output.WriteLine($"{tested} inputs, {unexpected} unexpected exceptions, {notTested} not tested");
        return unexpected > 0 ? 1 : tested == 0 || notTested > 0 ? 2 : 0;
    }
}
