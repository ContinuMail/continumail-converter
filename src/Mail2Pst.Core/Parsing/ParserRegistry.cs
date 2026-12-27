// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System;
using System.Collections.Generic;

namespace Mail2Pst.Core.Parsing;

public static class ParserRegistry
{
    private static readonly Dictionary<string, IMailSourceParser> Parsers =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["mbox"] = new MboxParser(rawSpillThreshold: MboxParser.DefaultRawSpillThreshold),
            [MaildirStore.Type] = new MaildirParser(new MboxParser(rawSpillThreshold: MboxParser.DefaultRawSpillThreshold)),
        };

    // The same, and every mail has its original with it.
    private static readonly Dictionary<string, IMailSourceParser> KeepingParsers =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["mbox"] = new MboxParser(rawSpillThreshold: MboxParser.DefaultRawSpillThreshold, keepOriginals: true),
            [MaildirStore.Type] = new MaildirParser(new MboxParser(rawSpillThreshold: MboxParser.DefaultRawSpillThreshold, keepOriginals: true)),
        };

    private static readonly Dictionary<string, IMailSourceParser> ScanParsers =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["mbox"] = new MboxParser(measureOnly: true, rawSpillThreshold: 4L * 1024 * 1024),
            [MaildirStore.Type] = new MaildirParser(new MboxParser(measureOnly: true, rawSpillThreshold: 4L * 1024 * 1024)),
        };

    public static IMailSourceParser Get(string sourceType, bool keepOriginals = false)
    {
        if ((keepOriginals ? KeepingParsers : Parsers).TryGetValue(sourceType, out IMailSourceParser? parser))
        {
            return parser;
        }
        if (FolderWithoutMail.Is(sourceType)) return new FolderWithoutMail();

        throw new NotSupportedException($"Unsupported source type: '{sourceType}'");
    }

    /// <summary>Resolves the measure-only parser for scan (length-only attachments, no retained bytes,
    /// no temp files). Same unsupported-type contract as <see cref="Get"/>.</summary>
    public static IMailSourceParser GetForScan(string sourceType)
    {
        if (ScanParsers.TryGetValue(sourceType, out IMailSourceParser? parser))
            return parser;
        throw new NotSupportedException($"Unsupported source type: '{sourceType}'");
    }
}
