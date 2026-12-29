// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing.Mbox;
using Mail2Pst.Core.Reporting;
using MimeKit;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>
/// No program shows what stands behind the last boundary of a mail (RFC 2046, 5.1.1). When the line before the next mail is
/// damaged, the next mail is there, so the user has to know.
/// </summary>
internal static class TextBehindEnd
{
    internal const string Code = "text-behind-end";

    internal static void Look(MimeEntity? body, MailMessage message, List<string> warnings)
    {
        bool damaged = false, text = false;
        foreach (string behind in All(body))
        {
            if (MboxPostmark.HoldsMail(Encoding.UTF8.GetBytes(behind))) message.HoldsAnother = true;
            else if (DamageLog.IsHole(behind) || HasPart(behind)) damaged = true;
            else text = true;
        }
        if (damaged && !warnings.Classified().Any(w => w.Code == DamageLog.Code)) warnings.Warn(DamageLog.Code, DamageLog.Text, IssueOrigin.Source);
        if (text) warnings.Warn(Code, "Text stands behind the end of this mail, where Outlook and Thunderbird do not show it. It is kept in the PST.", IssueOrigin.Notice);
    }

    /// <summary>A line with a boundary, and under it what a part says about itself.</summary>
    private static bool HasPart(string text)
    {
        string[] lines = text.Split('\n');
        return lines.Zip(lines.Skip(1)).Any(l => l.First.StartsWith("--", StringComparison.Ordinal) && l.Second.StartsWith("Content-", StringComparison.OrdinalIgnoreCase) && l.Second.Contains(':'));
    }

    private static IEnumerable<string> All(MimeEntity? body)
    {
        if (body is not Multipart group) yield break;
        // Nothing but line ends, or the note of our own export, is no text. The next mail can stand behind that note.
        if (!string.IsNullOrWhiteSpace(group.Epilogue) && (!Reverse.OriginalFormat.IsIn(group, out _) || MboxPostmark.HoldsMail(Encoding.UTF8.GetBytes(group.Epilogue)))) yield return group.Epilogue;
        foreach (string inner in group.SelectMany(All)) yield return inner;
    }
}
