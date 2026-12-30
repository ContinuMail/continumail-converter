// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Parsing.Mime;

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
            _ when AboutTemporaryFile(ex, fallback, "Your mail files were not changed.") is { } own => own,
            PSTFileFormat.InvalidChecksumException => $"{fallback} The PST file is damaged (checksum mismatch).",
            Reverse.Items.AddressBookException { IsFull: false } => $"{fallback} The address book could not be written. Your PST file was not changed. Check the folder for the result and try again.",
            UnauthorizedAccessException => $"{fallback} Access to a file or folder was denied. Check its permissions.",
            FileNotFoundException or DirectoryNotFoundException => $"{fallback} A file or folder could not be found.",
            IOException when IsAny(ex, 0x80070020, 0x80070021, 11, 35) =>
                $"{fallback} A file is open in another program. Close Outlook or Thunderbird and try again.",
            IOException when IsAny(ex, 0x80070070, 0x80070027, 28, 28) => $"{fallback} The disk is full.",
            _ => $"{fallback} ({ex.GetType().Name})"
        };
    }

    /// <summary>A PST that breaks off or has damaged parts gives errors of many kinds. The user can do the same about all of them.</summary>
    internal static string AboutPst(Exception ex, string text)
    {
        if (AboutTemporaryFile(ex, text[..(text.IndexOf('.') + 1)], "Your PST file was not changed.") is { } own) return own;
        string kind = $"({ex.GetType().Name})";
        bool damaged = ex is PSTFileFormat.InvalidChecksumException || ex is not OutOfMemoryException && text.EndsWith(kind, StringComparison.Ordinal);
        return damaged && !ex.Data.Contains(Key)
            ? $"{text[..(text.IndexOf('.') + 1)]} The PST file may be damaged. Make a copy of it, repair the copy with Outlook's Inbox Repair Tool (scanpst.exe) and try again with that. {kind}" : text;
    }

    /// <summary>The disk or the folder for temporary files is the cause, not the file of the user. Null for any other error.</summary>
    private static string? AboutTemporaryFile(Exception ex, string fallback, string unchanged)
    {
        if (ex is not (RawMessageSpillException or AttachmentSpillException) || ex.Data.Contains(Key)) return null;
        if (ex is RawMessageSpillException { Damaged: true })
            return $"{fallback} A temporary file on this computer was damaged while it was in use. {unchanged} Check the disk that has the folder for temporary files, and try again.";
        return ex.InnerException is { } cause && IsFull(cause) ? $"{fallback} A temporary file could not be written, because the disk with the folder for temporary files is full. {unchanged} Free some space there and try again."
            : $"{fallback} A temporary file could not be written or read. {unchanged} Check the folder for temporary files and try again.";
    }

    /// <summary>A quota that is used up is a full disk for the user: EDQUOT is 122 or 69.</summary>
    internal static bool IsFull(Exception ex) =>
        ex is IOException && (IsAny(ex, 0x80070070, 0x80070027, 28, 28) || !OperatingSystem.IsWindows() && ex.HResult == (OperatingSystem.IsMacOS() ? 69 : 122));

    /// <summary>Linux and macOS give their own numbers: EWOULDBLOCK (11 or 35) and ENOSPC (28).</summary>
    private static bool IsAny(Exception ex, uint one, uint other, int linux, int mac) =>
        OperatingSystem.IsWindows() ? (uint)ex.HResult == one || (uint)ex.HResult == other : ex.HResult == (OperatingSystem.IsMacOS() ? mac : linux);

    // These name only files we wrote, and no saved report repeats them after a cancelled or failed run.
    internal static string ForWarning(string code, string message, string prefix) =>
        code is "staging-cleanup-failed" or "output-cleanup-failed" or "publish-retry" ? message : $"{prefix}: {code}.";
}
