// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using Mail2Pst.Core.Config;

namespace Mail2Pst.Core.Reporting;

/// <summary>Text the command line may show. Raw exception and warning text can quote mail, so only messages
/// we wrote ourselves, holding nothing but the user's own paths and settings, pass through unchanged.</summary>
internal static class UserMessage
{
    private const string Key = "ShowToUser";

    /// <summary>Marks an exception whose message holds no mail content.</summary>
    internal static T Shown<T>(this T ex) where T : Exception
    {
        ex.Data[Key] = true;
        return ex;
    }

    internal static string ForError(Exception ex, string fallback)
    {
        if (ex is ConfigValidationException || ex.Data.Contains(Key)) return ex.Message;
        return ex switch
        {
            PSTFileFormat.InvalidChecksumException => $"{fallback} The PST file is damaged (checksum mismatch).",
            UnauthorizedAccessException => $"{fallback} Access to a file or folder was denied. Check its permissions.",
            FileNotFoundException or DirectoryNotFoundException => $"{fallback} A file or folder could not be found.",
            IOException when (uint)ex.HResult is 0x80070020 or 0x80070021 =>
                $"{fallback} A file is open in another program. Close Outlook or Thunderbird and try again.",
            IOException when (uint)ex.HResult is 0x80070070 or 0x80070027 => $"{fallback} The disk is full.",
            _ => $"{fallback} ({ex.GetType().Name})"
        };
    }

    // These name only files we wrote, and no saved report repeats them after a cancelled or failed run.
    internal static string ForWarning(string code, string message, string prefix) =>
        code is "staging-cleanup-failed" or "output-cleanup-failed" or "publish-retry" ? message : $"{prefix}: {code}.";
}
