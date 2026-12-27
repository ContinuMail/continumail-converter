// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using PSTFileFormat;

namespace Mail2Pst.Core.Calendar;

/// <summary>What ties a file of an appointment or a task to its place in the formatted text. A calendar file has nothing for it, so it is a
/// parameter of our own on the line of the file: <c>Content-ID/Content-Location/flags/hidden</c>.</summary>
/// <param name="Flags">PidTagAttachFlags (MS-OXCMSG 2.2.2.18).</param>
/// <param name="Hidden">PidTagAttachmentHidden: Outlook does not list the file.</param>
internal sealed partial record PictureLink(string? Id, string? Location, int Flags = 0, bool Hidden = false)
{
    internal const string Parameter = "X-CONTINUMAIL-PICTURE";
    private const int AllFlags = 7;

    // In the source of a page. A link that only opens a file is not one of these.
    [GeneratedRegex("""\b(?:src|background|poster)\s*=\s*(?:"(?<u>[^"]*)"|'(?<u>[^']*)'|(?<u>[^\s"'>]+))|\burl\(\s*(?:"(?<u>[^"]*)"|'(?<u>[^']*)'|(?<u>[^\s"')]+))""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Places();

    /// <summary>The links to pictures in a page, as they are meant.</summary>
    internal static string[] In(string? page) => string.IsNullOrEmpty(page) ? [] : [.. Places().Matches(page).Select(m => WebUtility.HtmlDecode(m.Groups["u"].Value).Trim()).Distinct()];

    internal static bool IsCid(string place) => place.StartsWith("cid:", StringComparison.OrdinalIgnoreCase);

    internal bool Fits(string place) => !IsCid(place) ? place == Location
        : Id is not null && (Id.Equals(place[4..], StringComparison.OrdinalIgnoreCase) || Id.Equals(Uri.UnescapeDataString(place[4..]), StringComparison.OrdinalIgnoreCase));

    internal static PictureLink? Of(PropertyContext file) => new PictureLink(Sound(file.GetStringProperty(PropertyID.PidTagAttachContentId)), Sound(file.GetStringProperty(PropertyID.PidTagAttachContentLocation)),
        (file.GetInt32Property(PropertyID.PidTagAttachFlags) ?? 0) & AllFlags, file.GetBooleanProperty(PropertyID.PidTagAttachmentHidden) == true).OrNothing();

    /// <summary>For a file that no text shows. Hidden, nobody would find it.</summary>
    internal PictureLink? InSight() => (this with { Flags = 0, Hidden = false }).OrNothing();

    private PictureLink? OrNothing() => Id is null && Location is null && Flags == 0 && !Hidden ? null : this;

    private static string? Sound(string? text) => string.IsNullOrEmpty(text) || text.Any(char.IsControl) || Uri.UnescapeDataString(Uri.EscapeDataString(text)) != text ? null : text;

    public override string ToString() => $"{Uri.EscapeDataString(Id ?? "")}/{Uri.EscapeDataString(Location ?? "")}/{Flags.ToString(CultureInfo.InvariantCulture)}/{(Hidden ? 1 : 0)}";

    /// <summary>Anybody can write one. Only what we would write ourselves says anything.</summary>
    internal static PictureLink? Read(string? text)
    {
        if (text?.Split('/') is not [var id, var location, [>= '0' and <= '7' and var flags], "0" or "1"] || text.Any(c => c > '~')) return null;
        return new PictureLink(Sound(Uri.UnescapeDataString(id)), Sound(Uri.UnescapeDataString(location)), flags - '0', text[^1] == '1').OrNothing() is { } link && link.ToString() == text ? link : null;
    }
}
