// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using MimeKit;

namespace Mail2Pst.Core.Parsing.Mime;

internal static class LineEnds
{
    /// <summary>Mail has CR LF on every system. Without this the library writes the line ends of the computer.</summary>
    internal static readonly FormatOptions CrLf = Make();

    /// <summary>The text of a part with CR LF. The library gives each line the end of the computer: LF on Linux and macOS.</summary>
    internal static string TextOf(TextPart part) => Environment.NewLine == "\r\n" ? part.Text : part.Text.Replace("\n", "\r\n");

    private static FormatOptions Make()
    {
        FormatOptions options = FormatOptions.Default.Clone();
        options.NewLineFormat = NewLineFormat.Dos;
        return options;
    }
}
