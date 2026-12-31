// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Mail2Pst.Core;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Diagnostics;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Progress;
using Mail2Pst.Core.Reporting;
using MimeKit.Text;
using PSTFileFormat;

namespace Mail2Pst.Core.Writing;

public partial class PstWriter
{
    private static readonly string[] ThreadingPrefixes = { "Re:", "Fwd:", "FW:", "AW:", "SV:", "TR:" };

    /// <summary>Outlook 16 shows 255 characters of a subject, and two of them are its mark for the prefix. It keeps and searches all.</summary>
    private const int ShownSubjectLength = 253;

    /// <summary>The subject and the topic as they are stored.</summary>
    internal static (string Subject, string Topic) Titles(MailMessage message)
    {
        string subject = SanitizeSubject(message.Subject);
        return (subject, MessageObject.TopicOf(SanitizeSubject(message.ThreadTopic ?? StripThreadingPrefixes(subject))));
    }

    /// <summary>
    /// Strips C0 control characters (0x00–0x1F) except tab, and DEL. A leading 0x01 collides with the subject prefix of
    /// MS-PST, so raw control bytes from a mangled source header make scanpst reject the row in the folder.
    /// The length is not limited: see <see cref="NodeStorageHelper.MaximumUnsharedLength"/>.
    /// </summary>
    private static string SanitizeSubject(string? subject)
    {
        string text = subject ?? string.Empty;
        if (text.Length == 0) return text;
        int keep = 0;
        Span<char> buffer = text.Length <= 512 ? stackalloc char[text.Length] : new char[text.Length];
        foreach (char c in text)
        {
            if ((c >= 0x20 && c != 0x7F) || c == '\t')
            {
                buffer[keep++] = c;
            }
        }
        return keep == text.Length ? text : new string(buffer[..keep]);
    }

    /// <summary>Marks a mail that was both answered and forwarded. Only the answer fits in Outlook's own field.</summary>
    internal const string ForwardedMarker = "ContinuMailForwarded";
    internal const string ReplyMarker = "ContinuMailWroteReplyTo";
    internal const string DraftMarker = "ContinuMailWroteDraft";
    /// <summary>The source did not say whether the mail was read. A PST has no field for that.</summary>
    internal const string UnknownReadMarker = "ContinuMailReadStateUnknown";

    /// <summary>The priority of Thunderbird, 1 highest to 5 lowest. It counts as long as Outlook's own level agrees.</summary>
    internal const string PriorityMarker = "ContinuMailPriority";
    internal static bool Agrees(int priority, int? importance) => priority is 1 or 2 && importance == 2 || priority is 4 or 5 && importance == 0 || priority == 3 && importance == 1;

    // [MS-PST] 2.5.3.1.1: one to three characters that are not digits, a colon and a space.
    internal static int SubjectPrefixLength(string subject)
    {
        int colon = subject.IndexOf(':');
        return colon is >= 1 and <= 3 && colon + 1 < subject.Length && subject[colon + 1] == ' ' &&
            subject.AsSpan(0, colon).IndexOfAnyInRange('0', '9') < 0 && !subject.AsSpan(0, colon).Contains(' ') ? colon + 2 : 0;
    }

    private static string StripThreadingPrefixes(string? subject)
    {
        if (string.IsNullOrEmpty(subject)) return string.Empty;
        ReadOnlySpan<char> current = subject.AsSpan().Trim();   // no copies: a long subject can repeat the mark many times
        bool any = false, stripped;
        do
        {
            stripped = false;
            foreach (string prefix in ThreadingPrefixes)
            {
                if (current.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    current = current[prefix.Length..].Trim();
                    any = stripped = true;
                    break;
                }
            }
        } while (stripped);
        return any ? current.ToString() : subject;
    }

    /// <summary>The text that a reader of the page sees, for programs that show no HTML: each paragraph and each row on a line of its own, and nothing
    /// of comments, styles and scripts. Word puts whole pages of its own values in comments.</summary>
    internal static string HtmlToPlainText(string html)
    {
        var text = new StringBuilder();
        var tokenizer = new HtmlTokenizer(new StringReader(html));
        HtmlTagId hidden = HtmlTagId.Unknown;
        bool gap = false;       // white space that shows only between two words
        int kept = 0;           // inside <pre>, where every space shows
        while (tokenizer.ReadNextToken(out HtmlToken? token))
        {
            if (token is HtmlTagToken tag)
            {
                if (hidden != HtmlTagId.Unknown) { if (tag.Id == hidden && tag.IsEndTag) hidden = HtmlTagId.Unknown; continue; }
                if (tag.Id is HtmlTagId.Style or HtmlTagId.Script or HtmlTagId.Title) { if (!tag.IsEndTag && !tag.IsEmptyElement) hidden = tag.Id; continue; }
                if (tag.Id == HtmlTagId.Pre) kept = Math.Max(0, kept + (tag.IsEndTag ? -1 : 1));
                if (tag.Id == HtmlTagId.Br) { if (!tag.IsEndTag) NewLine(); }
                else if (Lines.Contains(tag.Id)) { if (text.Length > 0 && text[^1] != '\n') NewLine(); gap = false; }
                else if (tag.Id is HtmlTagId.TD or HtmlTagId.TH && tag.IsEndTag) { text.Append('\t'); gap = false; }
            }
            else if (token is HtmlDataToken data and not HtmlCDataToken && hidden == HtmlTagId.Unknown && data is not HtmlScriptDataToken)
                foreach (char c in data.Data)
                {
                    if (kept == 0 && c is ' ' or '\t' or '\r' or '\n' or '\f') { gap = true; continue; }
                    if (gap && text.Length > 0 && text[^1] is not ('\n' or '\t')) text.Append(' ');
                    gap = false;
                    text.Append(c);
                }
        }
        return Regex.Replace(text.ToString(), @"[ \t]+(?=\r?\n)", "").Trim();

        void NewLine() { text.Append("\r\n"); gap = false; }
    }

    private static readonly HashSet<HtmlTagId> Lines =
    [
        HtmlTagId.P, HtmlTagId.Div, HtmlTagId.H1, HtmlTagId.H2, HtmlTagId.H3, HtmlTagId.H4, HtmlTagId.H5, HtmlTagId.H6, HtmlTagId.UL, HtmlTagId.OL, HtmlTagId.LI, HtmlTagId.DL, HtmlTagId.DT, HtmlTagId.DD,
        HtmlTagId.Table, HtmlTagId.TR, HtmlTagId.BlockQuote, HtmlTagId.Pre, HtmlTagId.HR, HtmlTagId.Center, HtmlTagId.Address, HtmlTagId.Form,
        HtmlTagId.Section, HtmlTagId.Article, HtmlTagId.Header, HtmlTagId.Footer, HtmlTagId.Aside, HtmlTagId.Nav, HtmlTagId.Main, HtmlTagId.Figure, HtmlTagId.Body,
    ];
}
