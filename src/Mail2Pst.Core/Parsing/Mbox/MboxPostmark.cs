// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Mail2Pst.Core.Parsing.Mbox;

/// <summary>What a line says about where a mail begins.</summary>
internal enum Boundary { Mail, Text, Unclear }

/// <summary>
/// The only rule for where a mail begins in an mbox file. A "From " line is certain when it is a full postmark
/// (the asctime form, e.g. "From sender@host Mon Jan  1 00:00:00 2020", with an optional time zone before the
/// year), when the index lists it, or when it is bare and a header follows. Text can look like the rest.
/// </summary>
internal static class MboxPostmark
{
    private static readonly Regex EnvelopePostmark = new Regex(
        @"^From \S+ (Mon|Tue|Wed|Thu|Fri|Sat|Sun) (Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)\s+\d{1,2} \d{2}:\d{2}:\d{2}(\s+\S+)? \d{4}\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex Time = new Regex(@"\d{1,2}:\d{2}", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>How much of the next line the rule needs.</summary>
    internal const int LookAhead = 1024;

    /// <param name="line">The line with its line end.</param>
    /// <param name="previousBlank">The line before is empty, or this is the first line.</param>
    /// <param name="next">What follows the line, up to <see cref="LookAhead"/> bytes.</param>
    /// <param name="listed">True when an index has a mail here, false only when an index that covers this place has none.</param>
    internal static Boundary Classify(ReadOnlySpan<byte> line, bool previousBlank, ReadOnlySpan<byte> next, bool? listed)
    {
        if (!IsFromLine(line)) return Boundary.Text;
        if (listed == true || IsEnvelopePostmark(line)) return Boundary.Mail;
        if (!previousBlank) return Boundary.Text;
        bool header = IsHeader(next);
        if (IsBare(line) && header) return Boundary.Mail;
        // Thunderbird writes this field first in every mail, so it can be one that the index no longer lists.
        if (listed == false) return header && next.IndexOf("X-Mozilla-Status:"u8) >= 0 ? Boundary.Unclear : Boundary.Text;
        if (IsBare(line)) return Boundary.Unclear;
        if (header && IsDamagedMark(line)) return Boundary.Mail;
        return header && !IsProse(line) ? Boundary.Unclear : Boundary.Text;
    }

    internal static bool IsFromLine(ReadOnlySpan<byte> line) => line.StartsWith("From "u8);

    /// <summary>"From " or "From -", as Thunderbird writes it.</summary>
    internal static bool IsBare(ReadOnlySpan<byte> line)
    {
        var rest = line[5..].Trim(" \t\r\n"u8);
        return rest.IsEmpty || rest.SequenceEqual("-"u8);
    }

    /// <summary>"From - " and a date, as Thunderbird writes it, with some of the date damaged. Three of its five parts are left.</summary>
    internal static bool IsDamagedMark(ReadOnlySpan<byte> line)
    {
        if (!line.StartsWith("From - "u8)) return false;
        string date = Encoding.Latin1.GetString(line[7..]);
        return DateParts.Count(part => part.IsMatch(date)) >= 3;
    }

    private static readonly Regex[] DateParts = new[]
        { @"\b(Mon|Tue|Wed|Thu|Fri|Sat|Sun)\b", @"\b(Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)\b", @"(?<![\d:])\d{1,2}(?![\d:])", @"\b\d{2}:\d{2}:\d{2}\b", @"(?<![\d:])\d{4}(?![\d:])" }
        .Select(p => new Regex(p, RegexOptions.Compiled | RegexOptions.CultureInvariant)).ToArray();

    /// <summary>Words without an address or a time, such as "From the call: we agreed".</summary>
    internal static bool IsProse(ReadOnlySpan<byte> line)
    {
        if (IsBare(line)) return false;
        var rest = line[5..].Trim(" \t\r\n"u8);
        int space = rest.IndexOfAny((byte)' ', (byte)'\t');
        return !(space < 0 ? rest : rest[..space]).Contains((byte)'@') && !Time.IsMatch(Encoding.Latin1.GetString(rest));
    }

    internal static bool IsHeader(ReadOnlySpan<byte> line)
    {
        int name = 0;
        while (name < line.Length && line[name] is > (byte)' ' and < 127 and not (byte)':') name++;
        int colon = name;
        while (colon < line.Length && line[colon] is (byte)' ' or (byte)'\t') colon++;
        return name > 0 && colon < line.Length && line[colon] == (byte)':';
    }

    /// <summary>Whether a field that every mail has is among the first lines, before an empty one.</summary>
    /// <param name="toNextMark">Stop at a line with "From " too.</param>
    internal static bool HasUsualField(ReadOnlySpan<byte> lines, bool toNextMark = false)
    {
        while (lines.Length > 0 && lines[0] is not ((byte)'\r' or (byte)'\n') && !(toNextMark && IsFromLine(lines)))
        {
            if (IsHeader(lines) && Usual.Contains(Encoding.ASCII.GetString(lines[..lines.IndexOf((byte)':')]).Trim())) return true;
            int end = lines.IndexOfAny((byte)'\r', (byte)'\n');
            if (end < 0) return false;
            lines = lines[(end + (lines[end..].StartsWith("\r\n"u8) ? 2 : 1))..];
        }
        return false;
    }

    /// <summary>
    /// Whether three different fields that every mail has stand together somewhere in a text. That is the head of a mail when one of them is a
    /// field that only programs write. People and mailing lists also put From, To, Subject and Date over a text.
    /// </summary>
    internal static bool HoldsMail(ReadOnlySpan<byte> text)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (text.Length > 0)
        {
            int end = text.IndexOf((byte)'\n');
            ReadOnlySpan<byte> line = end < 0 ? text : text[..end];
            if (line.Trim(" \t\r"u8).IsEmpty) found.Clear();
            else if (IsHeader(line) && Encoding.ASCII.GetString(line[..line.IndexOf((byte)':')]).Trim() is var name && Usual.Contains(name) && found.Add(name) && found.Count >= 3 && found.Overlaps(OfPrograms)) return true;
            text = end < 0 ? default : text[(end + 1)..];
        }
        return false;
    }

    private static readonly string[] OfPrograms = ["Message-ID", "Received", "Return-Path", "MIME-Version"];
    private static readonly HashSet<string> Usual = new(StringComparer.OrdinalIgnoreCase) { "From", "To", "Subject", "Date", "Message-ID", "Received", "Return-Path", "MIME-Version" };

    internal static bool IsEnvelopePostmark(ReadOnlySpan<byte> line)
    {
        // From lines are ASCII; decode and drop the trailing newline before matching.
        string text = Encoding.ASCII.GetString(line).TrimEnd('\r', '\n');
        return EnvelopePostmark.IsMatch(text);
    }
}

/// <summary>What the start of a mailbox file says about all of it, because one program writes one kind.</summary>
internal sealed class MboxShape
{
    private const int EndSample = 64 * 1024;
    private const int MaxBlankStart = 1024 * 1024;

    /// <summary>Where the first mail begins, after a byte order mark and empty lines. -1 when the file does not begin with a mail.</summary>
    public long Start { get; private init; } = -1;
    /// <summary>Lines end with a carriage return only, as on old Macs.</summary>
    public bool CrOnly { get; private init; }
    /// <summary>The mails begin with a full or a bare postmark, so another kind of "From " line is text.
    /// Otherwise a line that looks like prose can be a postmark too, such as "From MAILER-DAEMON 2024-01-02".</summary>
    private bool KnownMarks { get; init; }
    /// <summary>The file does not begin with a mail, but a certain one follows. What stands before it counts as a mail that may not be readable.</summary>
    public bool StartIsDamaged { get; private init; }

    /// <param name="search">Look through the whole file for a mail when it does not begin with one.</param>
    public static MboxShape Read(Stream stream, bool search = true)
    {
        stream.Seek(0, SeekOrigin.Begin);
        var sample = new byte[EndSample];
        var read = sample.AsSpan(0, stream.ReadAtLeast(sample, sample.Length, throwOnEndOfStream: false));
        bool crOnly = !read.Contains((byte)'\n') && read.Contains((byte)'\r');

        var lines = new MboxLineReader(stream, read.StartsWith("\uFEFF"u8) ? 3 : 0, crOnly);
        while (lines.Read() && lines.Offset < MaxBlankStart)
        {
            var line = lines.Current;
            if (line.Trim(" \t\r\n"u8).IsEmpty) continue;
            if (!MboxPostmark.IsFromLine(line)) break;
            bool known = MboxPostmark.IsBare(line) || MboxPostmark.IsEnvelopePostmark(line);
            if (!known && !MboxPostmark.IsHeader(lines.PeekNext(MboxPostmark.LookAhead))) break;
            return new MboxShape { Start = lines.Offset, CrOnly = crOnly, KnownMarks = known };
        }
        return (search ? FirstCertainMail(stream, crOnly) : null) ?? new MboxShape { CrOnly = crOnly };
    }

    /// <summary>Null when the file has no certain mail.</summary>
    private static MboxShape? FirstCertainMail(Stream stream, bool crOnly)
    {
        var lines = new MboxLineReader(stream, 0, crOnly);
        bool onlyEmptyLines = true;
        for (bool previousBlank = false; lines.Read(); previousBlank = lines.IsFirst && lines.IsLast && lines.Current.Trim("\r\n"u8).IsEmpty)
        {
            if (!lines.IsFirst || !MboxPostmark.IsFromLine(lines.Current))
            {
                onlyEmptyLines = onlyEmptyLines && lines.Current.Trim(" \t\r\n"u8).IsEmpty;
                continue;
            }
            // A damaged mark of Thunderbird shows the kind as well.
            bool known = MboxPostmark.IsBare(lines.Current) || MboxPostmark.IsEnvelopePostmark(lines.Current) || MboxPostmark.IsDamagedMark(lines.Current);
            long place = lines.Offset;
            bool certain = MboxPostmark.Classify(lines.Current, previousBlank, lines.PeekNext(MboxPostmark.LookAhead), null) == Boundary.Mail;
            if (certain && MboxPostmark.HasUsualField(lines.PeekNext(MboxLineReader.BufferSize / 2), toNextMark: true))
                return new MboxShape { CrOnly = crOnly, KnownMarks = known, Start = onlyEmptyLines ? place : -1, StartIsDamaged = !onlyEmptyLines };
            onlyEmptyLines = false;
        }
        return null;
    }

    /// <summary>Whether the file at this place is a mailbox with a damaged start. One that cannot be read is reported when its mail is read.</summary>
    public static bool IsDamagedAtStart(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return file.Length > 0 && Read(file).StartIsDamaged;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Whether a mail begins at the current line. <paramref name="kind"/> says how certain that is.</summary>
    public bool BeginsMail(MboxLineReader lines, bool previousBlank, Func<long, bool?>? listed, out Boundary kind)
    {
        kind = Boundary.Text;
        if (!lines.IsFirst || !MboxPostmark.IsFromLine(lines.Current)) return false;
        long place = lines.Offset;
        if (place == Start) kind = Boundary.Mail;
        else
        {
            var next = lines.PeekNext(MboxPostmark.LookAhead);
            bool? known = listed?.Invoke(place);
            kind = MboxPostmark.Classify(lines.Current, previousBlank, next, known);
            if (kind == Boundary.Text && !KnownMarks && previousBlank && known is null && MboxPostmark.IsHeader(next)) kind = Boundary.Unclear;
        }
        return kind == Boundary.Mail || (kind == Boundary.Unclear && !KnownMarks);
    }
}
