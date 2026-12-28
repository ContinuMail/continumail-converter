// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Msf;

namespace Mail2Pst.Core.Discovery;

/// <summary>Tells a file that the user put beside the mail, such as a zip or a note, from a mail file that is damaged.</summary>
internal static partial class ForeignFile
{
    public const string Code = "foreign-file";
    private const int LongestText = 1 << 20;

    /// <summary>True only when it is certain. Anything else can be a folder whose mail is lost.</summary>
    /// <param name="index">The index of Thunderbird for this file. Thunderbird makes one for every file there, also for a zip.</param>
    public static bool IsCertain(string path, long size, string? index)
    {
        if (index is not null && MsfFolderSummary.Read(index) is not { SaysEmpty: true, IsSearch: false }) return false;
        string ending = Path.GetExtension(path).ToLowerInvariant();
        if (size == 0) return false;
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (ending is ".txt" or ".log" or ".csv" or ".md" or ".json" or ".xml" or ".ini") return size <= LongestText && IsTextWithoutMail(file);
        Span<byte> first = stackalloc byte[8];
        first = first[..file.ReadAtLeast(first, first.Length, throwOnEndOfStream: false)];
        return ending switch
        {
            ".zip" or ".docx" or ".xlsx" or ".pptx" or ".odt" or ".ods" or ".odp" => first.StartsWith("PK\x03\x04"u8),
            ".pdf" => first.StartsWith("%PDF-"u8),
            ".png" => first.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G']),
            ".jpg" or ".jpeg" => first.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]),
            ".gif" => first.StartsWith("GIF8"u8),
            ".rar" => first.StartsWith("Rar!"u8),
            ".7z" => first.StartsWith((ReadOnlySpan<byte>)[(byte)'7', (byte)'z', 0xBC, 0xAF]),
            ".gz" or ".tgz" => first.StartsWith((ReadOnlySpan<byte>)[0x1F, 0x8B]),
            ".doc" or ".xls" or ".ppt" => first.StartsWith((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0]),
            _ => false,
        };
    }

    private static bool IsTextWithoutMail(Stream file)
    {
        byte[] all = new byte[LongestText + 1];
        int length = file.ReadAtLeast(all, all.Length, throwOnEndOfStream: false);
        if (length > LongestText || all.AsSpan(0, length).Contains((byte)0)) return false;
        return !TraceOfMail().IsMatch(Encoding.Latin1.GetString(all, 0, length));
    }

    [GeneratedRegex(@"^(>*From |(From|To|Cc|Date|Subject|Message-ID|Received|Return-Path|MIME-Version|Content-[A-Za-z-]+|X-[A-Za-z-]+)[ \t]*:)",
        RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TraceOfMail();
}
