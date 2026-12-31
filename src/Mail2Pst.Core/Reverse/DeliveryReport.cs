// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Parsing;
using MimeKit;
using MimeKit.Utils;

namespace Mail2Pst.Core.Reverse;

/// <summary>What a report says about one person. The receiver rows of such a mail are these people, not the ones it was sent to.</summary>
internal sealed record ReportPerson(string? Address, string? Name)
{
    internal int? Reason { get; init; }
    internal int? Diagnostic { get; init; }
    internal int? Status { get; init; }
    internal string? Details { get; init; }
    internal string? Server { get; init; }
    internal string? Text { get; init; }
    internal DateTimeOffset? Delivered { get; init; }
    internal DateTimeOffset? Reported { get; init; }
    internal int? NdrStatus { get; init; }
    /// <summary>"cc" or "bcc". Nothing for the usual kind.</summary>
    internal string? Kind { get; init; }
    // The table of Outlook is one of failures. A report of success gets no status from it.
    private int? Code(bool failed) => Status ?? (!failed || (Diagnostic ?? Reason) is null ? null : StatusCodes.Of(Reason, Diagnostic));
    /// <summary>Set when the status does not tell the numbers of Outlook.</summary>
    internal bool HasOwnCodes(bool failed) => Code(failed) is { } code ? code is < 200 or > 599 || !StatusCodes.Follow(code, Reason, Diagnostic) : (Reason ?? Diagnostic) is not null;

    /// <summary>The status as mail writes it (RFC 3463). The PST has three digits, and often the whole of it in the details.</summary>
    internal string? FullStatus(bool failed)
    {
        if (Code(failed) is not (>= 200 and <= 599 and var number)) return null;
        foreach (Match m in Regex.Matches(Details ?? "", @"#([245])\.([0-9]{1,3})\.([0-9]{1,3})(?!\d)", RegexOptions.CultureInvariant))
            if (StatusCodes.Short(m.Value[1..]) == number) return m.Value[1..];
        return $"{number / 100}.{number / 10 % 10}.{number % 10}";
    }
}

/// <summary>A mail of the class REPORT.*: somebody did not get a mail, or got or read it ([MS-OXCMAIL] 2.1.3.6).</summary>
/// <param name="Action">For a delivery report "failed", "delayed" and so on. Null for a receipt.</param>
/// <param name="Disposition">For a receipt what was done with the mail.</param>
internal sealed record DeliveryReport(string? Action, string? Disposition)
{
    internal const string Delivery = "delivery-status", Receipt = "disposition-notification";

    internal string? How { get; init; }
    /// <summary>For a receipt: it has an In-Reply-To besides the ID of the mail that asked for it.</summary>
    internal bool RepliesToo { get; init; }
    internal string? Server { get; init; }
    internal string? OriginalId { get; init; }
    internal string? Key { get; init; }
    internal string? Text { get; init; }
    /// <summary>What the PST says about the mail that the report is about, and the returned mail does not.</summary>
    internal IReadOnlyList<(string Field, string Value)> Original { get; init; } = [];
    internal IReadOnlyList<ReportPerson> People { get; init; } = [];
    internal bool IsReceipt => Disposition is not null;
    internal string Type => IsReceipt ? Receipt : Delivery;

    /// <summary>The class of the item that the report is about, when it is no ordinary mail.</summary>
    internal static string? AboutClass(string type)
    {
        string about = Regex.Replace(type["REPORT".Length..], @"\.(?:IPNRN|IPNNRN|NDR|(?:(?:Expanded|Relayed|Delayed)\.)?DR)$", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return about.Length < 2 || about.Equals(".IPM.Note", StringComparison.OrdinalIgnoreCase) ? null : about[1..];
    }

    /// <summary>What the class stands for ([MS-OXCMAIL] 2.1.3.6.1.1 and 2.1.3.6.2.1). Null when it is no such report.</summary>
    internal static DeliveryReport? OfClass(string? type)
    {
        if (type?.StartsWith("REPORT.", StringComparison.OrdinalIgnoreCase) != true) return null;
        string name = type.ToUpperInvariant();
        return name.EndsWith(".IPNRN", StringComparison.Ordinal) ? new(null, "displayed") : name.EndsWith(".IPNNRN", StringComparison.Ordinal) ? new(null, "deleted")
            : name.EndsWith(".NDR", StringComparison.Ordinal) ? new("failed", null) : name.EndsWith(".EXPANDED.DR", StringComparison.Ordinal) ? new("expanded", null)
            : name.EndsWith(".RELAYED.DR", StringComparison.Ordinal) ? new("relayed", null) : name.EndsWith(".DELAYED.DR", StringComparison.Ordinal) ? new("delayed", null)
            : name.EndsWith(".DR", StringComparison.Ordinal) ? new("delivered", null) : null;
    }

    /// <summary>The fields for programs, with one block for each person. A field that the PST does not know is left out.</summary>
    internal IEnumerable<IReadOnlyList<(string Field, string Value)>> Blocks(string? receiptFrom, string? receiptName)
    {
        var first = new List<(string, string)>();
        void Add(List<(string, string)> block, string field, string? value, string before = "") { if (!string.IsNullOrWhiteSpace(value)) block.Add((field, before + value)); }
        Add(first, "Reporting-MTA", Server, "dns; ");
        if (IsReceipt)
        {
            Add(first, "Final-Recipient", receiptFrom, "rfc822; ");
            Add(first, "Original-Message-ID", OriginalId);
            // The standard asks for both halves. Nobody may guess whether a person or a program sent it.
            if (string.IsNullOrWhiteSpace(How)) Add(first, "X-Disposition-Type", Disposition);
            else Add(first, "Disposition", $"{How}; {Disposition}");
            if (!string.Equals(receiptName, receiptFrom, StringComparison.OrdinalIgnoreCase)) Add(first, "X-Display-Name", receiptName);
        }
        Add(first, "X-MSExch-Correlation-Key", Key);
        foreach (var (field, value) in Original) Add(first, field, value);
        yield return first;
        foreach (ReportPerson person in People)
        {
            var block = new List<(string, string)>();
            Add(block, "Final-Recipient", person.Address, "rfc822; ");
            Add(block, "Action", Action);
            Add(block, "Status", person.FullStatus(Action == "failed"));
            Add(block, "Remote-MTA", person.Server, "dns; ");
            if (person.Delivered is { } time) Add(block, "Last-Attempt-Date", DateUtils.FormatDate(time));
            Add(block, "X-Supplementary-Info", person.Details);
            if (person.HasOwnCodes(Action == "failed"))
            {
                Add(block, "X-Outlook-Status-Code", person.Status?.ToString(CultureInfo.InvariantCulture));
                Add(block, "X-Outlook-Reason-Code", person.Reason?.ToString(CultureInfo.InvariantCulture));
                Add(block, "X-Outlook-Diagnostic-Code", person.Diagnostic?.ToString(CultureInfo.InvariantCulture));
            }
            Add(block, "X-Outlook-NDR-Status-Code", person.NdrStatus?.ToString(CultureInfo.InvariantCulture));
            Add(block, "X-Recipient-Type", person.Kind);
            if (person.Reported is { } reported) Add(block, "X-Report-Date", DateUtils.FormatDate(reported));
            if (!string.Equals(person.Name, person.Address, StringComparison.OrdinalIgnoreCase)) Add(block, "X-Display-Name", person.Name);
            Add(block, "X-Report-Text", person.Text);
            yield return block;
        }
    }

    internal MimePart ToPart(string? receiptFrom, string? receiptName)
    {
        var text = new StringBuilder();
        foreach (var block in Blocks(receiptFrom, receiptName).Where(b => b.Count > 0))
        {
            foreach (var (field, value) in block) text.Append(field).Append(':').Append(Line(field.Length + 1, value)).Append("\r\n");
            text.Append("\r\n");
        }
        return new MimePart("message", Type) { Content = new MimeContent(new MemoryStream(Encoding.ASCII.GetBytes(text.ToString()))), ContentTransferEncoding = ContentEncoding.SevenBit };
    }

    // Plain ASCII stays as it is. A line is broken before a space, which keeps every character.
    private static string Line(int at, string value)
    {
        const int most = 76, word = 45;
        IEnumerable<string> words;
        if (value.All(c => c is >= ' ' and <= '~') && value.Trim() == value && !value.Contains("=?", StringComparison.Ordinal)) words = value.Split(' ');
        else
        {
            var encoded = new List<string>();
            var bytes = new List<byte>();
            foreach (Rune rune in value.EnumerateRunes())
            {
                byte[] more = Encoding.UTF8.GetBytes(rune.ToString());
                if (bytes.Count + more.Length > word) Close();
                bytes.AddRange(more);
            }
            Close();
            words = encoded;
            void Close() { encoded.Add("=?utf-8?B?" + Convert.ToBase64String(bytes.ToArray()) + "?="); bytes.Clear(); }
        }
        var line = new StringBuilder();
        foreach (string part in words)
        {
            // An empty word is one of several spaces. A line of nothing but spaces would end the block.
            if (line.Length > 0 && part.Length > 0 && line[^1] is not (' ' or '\n') && at + 1 + part.Length > most) { line.Append("\r\n"); at = 0; }
            line.Append(' ').Append(part);
            at += 1 + part.Length;
        }
        return line.ToString();
    }

    /// <summary>The value of a field that <see cref="ToPart"/> wrote.</summary>
    internal static string Decode(string value) => value.Contains("=?", StringComparison.Ordinal) ? Rfc2047.DecodeText(Encoding.ASCII.GetBytes(value)) : value;
}

/// <summary>How the numbers of Outlook and of mail belong together ([MS-OXCMAIL] 2.1.3.6.1.2 and 2.2.3.7.1.3).</summary>
internal static class StatusCodes
{
    private static readonly int[] ByReason = [540, 510, 565, 565, 520, 530, 443];
    private static readonly int[] ByDiagnostic =
    [
        510, 514, 445, 446, 510, 447, 530, 560, 563, 562, 560, 554, 560, 534, 560, 561, 553, 555, 533, 562, 560, 560, 464, 464, 464, 464, 573, 446, 572, 571,
        524, 561, 513, 510, 513, 511, 510, 530, 530, 510, 516, 510, 510, 516, 500, 500, 570, 500, 512,
    ];

    internal static int Of(int? reason, int? diagnostic) => diagnostic is null or -1
        ? reason is { } r && r >= 0 && r < ByReason.Length ? ByReason[r] : 540
        : diagnostic is { } d && d >= 0 && d < ByDiagnostic.Length ? ByDiagnostic[d] : 500;

    /// <summary>The three digits that a PST has of a status. Greater numbers become 0.</summary>
    internal static int Short(string status)
    {
        int[] parts = status.Split('.').Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToArray();
        return parts[0] * 100 + (parts[1] > 9 ? 0 : parts[1]) * 10 + (parts[2] > 9 ? 0 : parts[2]);
    }

    /// <summary>Whether reason and diagnostic are the ones that belong to the status, so that they come back with it.</summary>
    internal static bool Follow(int status, int? reason, int? diagnostic)
    {
        int subject = status / 10 % 10, detail = status % 10, d = -1, r = 0;
        switch (subject, detail)
        {
            case (1, 1): (d, r) = (35, 1); break;
            case (1, 2): d = 48; break;
            case (1, 3): d = 32; break;
            case (1, 4): d = 1; break;
            case (1, 6): d = 40; break;
            case (1, _): d = 0; break;
            case (2, 2 or 3): d = 13; break;
            case (2, 4): d = 30; break;
            case (2, _): d = 38; break;
            case (3, 2): break;
            case (3, 3 or 5): d = 18; break;
            case (3, 4): d = 13; break;
            case (3, _): d = 38; break;
            case (4, 0 or 4): break;
            case (4, 3): r = 6; break;
            case (4, 6 or 8): d = 3; break;
            case (4, 7): d = 5; break;
            case (4, _): d = 2; break;
            case (5, 3): d = 16; break;
            case (5, 4): d = 11; break;
            case (5, _): d = 17; break;
            case (6, 2): d = 9; break;
            case (6, 3): d = 8; break;
            case (6, 4): d = 25; break;
            case (6, 5): r = 2; break;
            case (6, _): d = 15; break;
            case (7, 1): d = 29; break;
            case (7, 2): d = 28; break;
            case (7, 3): d = 26; break;
            case (7, _): d = 46; break;
        }
        // Exchange writes 0 where the table has another reason.
        return (diagnostic is null || diagnostic == d) && (reason is null or 0 || reason == r);
    }
}
