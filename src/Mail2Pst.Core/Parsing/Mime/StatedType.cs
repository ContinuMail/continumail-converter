// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Text.RegularExpressions;
using MimeKit;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>The type of a file as its field says it. A dot may stand before the slash too (RFC 2045 5.1), and some programs put the
/// name of the file there. The library reads such a type as application/octet-stream.</summary>
internal static partial class StatedType
{
    // White space and comments, also one inside another (RFC 5322 3.2.2).
    private const string Between = @"(?>\s|\((?>[^()\\]|\\.|(?<open>\()|(?<-open>\)))*(?(open)(?!))\))*";

    [GeneratedRegex("^" + Between + @"(?<main>[A-Za-z0-9!#$%&'*+^_`{|}~-]*\.[A-Za-z0-9!#$%&'*+.^_`{|}~-]*)" + Between + "/" + Between + @"(?<sub>[A-Za-z0-9!#$%&'*+.^_`{|}~-]+)" + Between + "(;|$)", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex WithDot();

    internal static string Of(MimeEntity entity) =>
        entity.ContentType.IsMimeType("application", "octet-stream") && Read(entity.Headers[HeaderId.ContentType]) is { } type ? type.MimeType : entity.ContentType.MimeType;

    /// <summary>Null when the value is no such type.</summary>
    internal static ContentType? Read(string? value) =>
        value is not null && WithDot().Match(value) is { Success: true } found ? new(found.Groups["main"].Value, found.Groups["sub"].Value) : null;
}
