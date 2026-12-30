// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Parsing.Mbox;
using Mail2Pst.Core.Scanning;
using Mail2Pst.Core.Writing;
using MimeKit;

namespace Mail2Pst.Core.Parsing;

public class MboxParser : IMailSourceParser
{
    private static readonly ParserOptions MboxOptions = CreateMboxOptions();

    private static readonly MimeComplianceOptions DamageOptions = new()
    {
        Context = MimeComplianceContext.Storage,
        EnabledValidators = MimeComplianceValidators.Base64 | MimeComplianceValidators.QuotedPrintable | MimeComplianceValidators.UUEncode,
    };

    private static ParserOptions CreateMboxOptions()
    {
        // Archived mail can have folded headers beyond MimeKit's 16 KiB default.
        // Keep a finite per-header allocation bound without changing global defaults.
        var options = ParserOptions.Default.Clone();
        options.MaxHeaderLength = MaxHeaderBytes;
        return options;
    }

    private readonly MimeMessageMapper _mapper;
    private readonly long _rawSpillThreshold;
    private readonly bool _measureOnly;
    private readonly bool _keepOriginals;

    /// <summary>All header fields of a mail together. More than this is no mail that anyone sent.</summary>
    internal const int MaxHeaderBytes = 16 * 1024 * 1024;

    /// <summary>Largest a single message may be before it is skipped. 1900 MiB — safely under
    /// Array.MaxLength (~2 GiB) with headroom for MemoryStream capacity-doubling, so the
    /// per-message buffer cannot reach the ~2 GiB overflow point.</summary>
    public const long DefaultMaxMessageBytes = 1900L * 1024 * 1024;

    /// <summary>Convert-path raw-message spill threshold (16 MiB): a message larger than this spills to
    /// a temp file during conversion so parse-side peak RAM stays bounded. Used by the convert parser in
    /// <see cref="ParserRegistry"/>; scan uses its own tighter 4 MiB threshold.</summary>
    public const long DefaultRawSpillThreshold = 16L * 1024 * 1024;

    private readonly long _maxMessageBytes;

    public MboxParser(long tempFileThresholdBytes = 4L * 1024 * 1024, bool measureOnly = false,
                      long rawSpillThreshold = long.MaxValue, long maxMessageBytes = DefaultMaxMessageBytes, bool keepOriginals = false)
    {
        if (tempFileThresholdBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(tempFileThresholdBytes), tempFileThresholdBytes, "Temp-file threshold must be non-negative.");
        if (maxMessageBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxMessageBytes), maxMessageBytes, "Max message size must be positive.");
        _rawSpillThreshold = rawSpillThreshold;
        _measureOnly = measureOnly;
        _keepOriginals = keepOriginals;
        _maxMessageBytes = maxMessageBytes;
        _mapper = new MimeMessageMapper(tempFileThresholdBytes, measureOnly);
    }

    public IEnumerable<ParseResult> Parse(string path, Action<long>? onBytesRead = null) => Parse(path, onBytesRead, null);

    public IEnumerable<ParseResult> Parse(string path, Action<long>? onBytesRead, Func<long, bool?>? listed)
    {
        using FileStream stream = File.OpenRead(path);

        int index = 0;
        bool plainFromLine = false;
        var context = new FolderContext(path);
        foreach (MessageChunk chunk in EnumerateMessageChunks(stream, materialize: true, onBytesRead, listed: listed))
        {
            index++;
            var sourceRef = new SourceReference
            {
                SourcePath = path,
                Identifier = $"message #{index}",
            };

            if (chunk.IsOversized)
            {
                yield return ParseResult.Failed(sourceRef,
                    $"message exceeds the maximum size of {_maxMessageBytes} bytes and was skipped " +
                    $"(read ~{chunk.Bytes} bytes)", "message-size-limit");
                continue;
            }

            var (message, warnings, failure, code) = ReadMail(chunk, sourceRef, context.Keys, context.Labels);
            if (message is null)
            {
                yield return ParseResult.Failed(sourceRef, failure!, code!);
                continue;
            }
            if (chunk.HasPlainFromLine && !plainFromLine)
            {
                plainFromLine = true;
                warnings.Warn("unescaped-from-line", "A line of text begins with \"From \" and is not protected, as mbox files need it. It was kept as text.", Reporting.IssueOrigin.Notice);
            }
            message.MboxOffset = chunk.Offset;
            message.LongestStoredSize = LongestSize(chunk);
            message.MayHoldAnother = message.HoldsAnother || chunk.HasOtherMark || chunk.Unclear > 0;
            message.HoldsAnother |= chunk.HasOtherMark;
            message.IdsInside = chunk.OtherIds ?? [];
            yield return ParseResult.Ok(message, warnings.Count > 0 ? warnings : null);
        }
    }

    /// <summary>What is the same for all mail of a folder. Each is read only when a mail needs it.</summary>
    internal sealed class FolderContext
    {
        private readonly Lazy<GmailLabels.Found> _labels;
        private readonly Lazy<IReadOnlyList<byte[]>> _keys;

        public FolderContext(string path)
        {
            // It takes a second look at the whole file.
            _labels = new(() =>
            {
                if (Directory.Exists(path)) return GmailLabels.LanguageOf(MaildirStore.Files(path));
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return GmailLabels.LanguageOf(file);
            });
            _keys = new(() => Reverse.OriginalKey.Near(path));
        }

        internal FolderContext(Func<GmailLabels.Found> labels) => (_labels, _keys) = (new(labels), new(() => []));

        public GmailLabels.Found Labels() => _labels.Value;
        public IReadOnlyList<byte[]> Keys() => _keys.Value;
    }

    /// <summary>A file that holds one mail and nothing else. Its lines are taken as they are.</summary>
    internal ParseResult ParseFile(string path, SourceReference sourceRef, FolderContext context, out long size)
    {
        size = 0;
        MessageChunk chunk = default;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            size = stream.Length;
            if (size == 0) return ParseResult.Failed(sourceRef, "The file of this message is empty.", "message-parse-failed");
            // There is only one. To stop before the end would close its buffer.
            foreach (MessageChunk whole in EnumerateMessageChunks(stream, materialize: true, single: true)) chunk = whole;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ParseResult.Failed(sourceRef, "The file of this message could not be read.", "message-read-failed");
        }
        if (chunk.IsOversized)
            return ParseResult.Failed(sourceRef, $"message exceeds the maximum size of {_maxMessageBytes} bytes and was skipped", "message-size-limit");
        if (chunk.Buffer is null) return ParseResult.Failed(sourceRef, "The file of this message has only empty lines.", "message-parse-failed");
        var (message, warnings, failure, code) = ReadMail(chunk, sourceRef, context.Keys, context.Labels, single: true);
        if (message is null) return ParseResult.Failed(sourceRef, failure!, code!);
        message.LongestStoredSize = LongestSize(chunk);
        return ParseResult.Ok(message, warnings.Count > 0 ? warnings : null);
    }

    // With the line that begins the mail, because older versions of Thunderbird count it. The line ends of a file can have been
    // changed after Thunderbird wrote it. Then no mail but the first is at the place that the index says.
    private static long LongestSize(MessageChunk mail) => mail.End - mail.Offset + (mail.Offset == 0 ? mail.BareLines : 0);

    // The MIME parser leaves the contents where they are, so the buffer stays open until everything is taken over.
    private (MailMessage? Message, List<string> Warnings, string? Failure, string? Code) ReadMail(MessageChunk chunk, SourceReference sourceRef, Func<IReadOnlyList<byte[]>> keys, Func<GmailLabels.Found>? gmail = null, bool single = false)
    {
        using SpillableMessageBuffer raw = chunk.Buffer!;   // null only for an oversized mail, which the callers handle
        if (!single) raw.RemoveSeparator();
        var mail = ReadFrom(raw, chunk, sourceRef, keys, gmail, single);
        // Also when it failed: a damaged file can be the reason.
        try { raw.Verify(); }
        catch
        {
            foreach (MailAttachment file in mail.Message?.OwnedFiles ?? []) file.Content.Dispose();
            throw;
        }
        return mail;
    }

    private (MailMessage? Message, List<string> Warnings, string? Failure, string? Code) ReadFrom(SpillableMessageBuffer raw, MessageChunk chunk, SourceReference sourceRef, Func<IReadOnlyList<byte[]>> keys, Func<GmailLabels.Found>? gmail, bool single)
    {
        using Stream content = raw.OpenRead();
        var damage = new DamageLog();
        var warnings = new ForwardWarnings();
        MimeMessage mime;
        try { mime = ParseMimeMessage(content, damage); }
        catch (Exception ex) when (ex is FormatException or IOException)
        {
            // Expected, per-message parse failures (malformed MIME / stream error): a skip. Any other exception,
            // and RawMessageSpillException, propagates so it surfaces loudly instead of silently dropping mail.
            // MimeKit exposes the limit only in its FormatException diagnostic. Keep this adapter local to the parser.
            return (null, warnings, ex.Message, ex is IOException ? "message-read-failed" :
                ex.Message.EndsWith($"exceeds the maximum header length of {MboxOptions.MaxHeaderLength} bytes.",
                    StringComparison.Ordinal) ? "header-size-limit" : "message-parse-failed");
        }
        // After an empty line everything is text, also what looks like the fields.
        if (chunk.HasBadFirstLine || chunk.BeginsWithEmptyLine && content.Length > 2 || DamageLog.HasTextAmongFields(mime)) damage.Note();
        damage.Report(warnings);
        if (chunk.HasLargeHeader) warnings.Warn("header-size-limit", $"The header fields of this message are over {MaxHeaderBytes} bytes. The largest were left out.");
        for (int i = 0; i < chunk.Unclear; i++)
            warnings.Warn("boundary-unclear", "A line looks like the start of a mail and like text. The file does not say which.");
        try { return (WithStrayLines(Convert(mime, content, raw.OpenRead, sourceRef, warnings, gmail, keys, !chunk.HasBadFirstLine && !chunk.HasLargeHeader && !chunk.HasOtherLineEnds, 0, single)), warnings, null, null); }
        // A fault of ours, met by one mail. It is reported as not converted, and all other mail still is. The text of the
        // error can hold words of the mail. A full disk and the like concern all mail, so they go on.
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or IndexOutOfRangeException or NullReferenceException or ArithmeticException or InvalidCastException or KeyNotFoundException or NotSupportedException)
        {
            return (null, warnings, $"This message could not be converted ({ex.GetType().Name}).", "message-parse-failed");
        }

        MailMessage WithStrayLines(MailMessage message)
        {
            if (chunk.StrayLines is not { } lines) return message;
            string text = MimeMessageMapper.StoredLines(lines.ToArray()) + "\r\n";
            message.MeasuredHeaderChars += text.Length;
            if (!_measureOnly) message.TransportHeaders = text + message.TransportHeaders;
            return message;
        }
    }

    /// <param name="content">Where <paramref name="mime"/> was read from.</param>
    /// <param name="keep">The mail is whole, so its bytes can be kept.</param>
    /// <param name="depth">So many mails is this one inside of.</param>
    private MailMessage Convert(MimeMessage mime, Stream content, Func<Stream> open, SourceReference sourceRef, List<string> warnings, Func<GmailLabels.Found>? gmail, Func<IReadOnlyList<byte[]>>? keys, bool keep, int depth, bool single = false)
    {
        Stream? again = null;
        using var source = new ProtectedMail.Source(() => ParseMimeMessage(again = open(), new DamageLog()));
        var measured = new List<(MessagePart Part, long Size)>();
        MailMessage? message = null;
        try
        {
            message = _mapper.Map(mime, sourceRef, warnings, gmail, keys, source, Attached, depth > 0, single);
            MailInventory.Compare(mime, message, warnings, contents: !_measureOnly, raw: open, source);
            if (depth == 0 && !_measureOnly) TextBehindEnd.Look(mime.Body, message, warnings);
            // A file in which every line ends in CR alone is a way to store mail, so the mail counts with usual line ends.
            if (_measureOnly)
            {
                // They have no bytes to read again. Reading them changes them, so they come after the comparison.
                message.FileBytes = message.Attachments.Sum(f => f.Content.Length);
                foreach (var (part, size) in measured)
                {
                    // Only few mails are read a second time, so their bytes are looked up when that happens.
                    SpillableMessageBuffer? bytes = null;
                    MailMessage inner;
                    try { inner = Convert(part.Message!, Stream.Null, () => (bytes ??= BytesOf(part)).OpenRead(), sourceRef, warnings, null, keys, false, depth + 1); }
                    catch (FormatException) when (bytes is not null) { continue; }     // it begins with a line that is no field, so it stays a file, see Attached
                    finally { bytes?.Dispose(); }
                    message.AttachedSize += PstWriter.EstimateMessageSize(inner) - size;
                    message.FileBytes += inner.FileBytes - size;
                }
                message.KeptSize = Math.Max(0, content.Length - message.FileBytes * 4 / 3) / 3;
            }
            else if (_keepOriginals && keep)
                message.KeptSize = (message.Kept = KeptSource.Of(content, SourceParser.LeavesOf(mime), message.StoredFiles.Select(f => f.File).ToList(), depth > 0, message.ValueField))?.Size ?? 0;
            return message;
        }
        catch
        {
            foreach (MailAttachment file in message?.OwnedFiles ?? []) file.Content.Dispose();
            throw;
        }
        finally { again?.Dispose(); }

        SpillableMessageBuffer BytesOf(MessagePart part)
        {
            var bytes = new SpillableMessageBuffer(_rawSpillThreshold);
            try
            {
                using var target = new BufferedStream(new Reverse.KeptMail.Target(bytes));
                SourceParser.WriteTo(part, target);
                target.Flush();
                return bytes;
            }
            catch { bytes.Dispose(); throw; }
        }

        // Null when it is no mail that Outlook could show, or when the export would not go so deep. Then it is a file with every byte.
        MailMessage? Attached(MessagePart part, AttachmentContent bytes)
        {
            if (part.Message is not { Headers.Count: > 0 }) return null;
            if (depth >= Reverse.PstMailReader.MaxEmbeddedDepth)
            {
                warnings.Warn("attached-email-fallback", $"An attached mail lies inside more than {Reverse.PstMailReader.MaxEmbeddedDepth} others. It was kept as a file.");
                return null;
            }
            if (_measureOnly) { measured.Add((part, bytes.Length)); return null; }
            using Stream mail = bytes.OpenRead();
            MimeMessage inner;
            try { inner = ParseMimeMessage(mail, new DamageLog()); }     // the damage is known from the outer mail
            catch (FormatException) { return null; }
            // Reading it for the texts changes it.
            bool same = SourceParser.Same(mail, inner);
            mail.Position = 0;
            MailMessage read = Convert(inner, mail, bytes.OpenRead, sourceRef, warnings, null, keys, true, depth + 1);
            if (read.Kept is not null || same) return read;
            // Only the file has the lines that a mail program would leave out.
            foreach (MailAttachment file in read.OwnedFiles) file.Content.Dispose();
            return null;
        }
    }

    /// <summary>
    /// Parses only the messages whose start ("From ") boundary falls in <c>[startOffset, endOffset)</c>
    /// and returns a structured per-message record for each. Used by the range-parallel scan: a file is
    /// split into message-aligned windows, each parsed independently, then merged. No "message #N"
    /// identifier is assigned here — that is rendered only at merge.
    ///
    /// <paramref name="startOffset"/> is always a real boundary offset (or 0); the stream seeks there
    /// and the shared boundary engine runs over the window (stopping at the first boundary &gt;=
    /// <paramref name="endOffset"/>). Measure-only + spill is used (this instance is the scan parser),
    /// so per-message data is derived IDENTICALLY to <see cref="Parse"/> / ScanRunner:
    /// <see cref="PstWriter.EstimateMessageSize"/>, the PST writer's sent time (Date with Received fallback), and the mapper warnings; a
    /// per-message <see cref="FormatException"/>/<see cref="IOException"/> becomes a skip
    /// (<see cref="RangeMessage.SkipReason"/>) and anything else (incl. spill) propagates.
    /// </summary>
    public virtual RangeScanResult ScanRange(string path, long startOffset, long endOffset, Action<long>? onBytesRead)
    {
        using FileStream stream = File.OpenRead(path);
        var messages = new List<RangeMessage>();
        var keys = new Lazy<IReadOnlyList<byte[]>>(() => Reverse.OriginalKey.Near(path));
        foreach (MessageChunk chunk in EnumerateMessageChunks(stream, materialize: true, onBytesRead, startOffset, endOffset))
        {
            // Same sourceRef shape as Parse, minus the rendered "message #N" identifier
            // (assigned only at merge in the range-merge step).
            var sourceRef = new SourceReference { SourcePath = path };

            if (chunk.IsOversized)
            {
                messages.Add(new RangeMessage(0, null,
                    $"message exceeds the maximum size of {_maxMessageBytes} bytes and was skipped " +
                    $"(read ~{chunk.Bytes} bytes)",
                    Array.Empty<string>()));
                continue;
            }

            var (message, warnings, error, _) = ReadMail(chunk, sourceRef, () => keys.Value);
            if (message is null)
            {
                messages.Add(new RangeMessage(0, null, error!, Array.Empty<string>()));
                continue;
            }

            long estimatedBytes = PstWriter.EstimateMessageSize(message);
            DateTimeOffset? date = message.Date ?? message.ReceivedDate;

            // Mirror ScanRunner: release measured attachment content immediately.
            foreach (MailAttachment attachment in message.OwnedFiles)
                attachment.Content.Dispose();

            messages.Add(new RangeMessage(
                estimatedBytes, date, null,
                warnings.Count > 0 ? warnings : Array.Empty<string>()) { IsDeleted = message.IsExpunged });
        }

        return new RangeScanResult(startOffset, messages);
    }

    /// <summary>
    /// Parses one message's raw bytes (via stream) into a <see cref="MimeMessage"/>. Per
    /// MimeKit, throws <see cref="FormatException"/> for malformed MIME and
    /// <see cref="IOException"/> for stream errors; <see cref="Parse"/> treats
    /// only those as a per-message skip and lets anything else propagate.
    /// Virtual so tests can substitute the parse step.
    /// </summary>
    protected virtual MimeMessage ParseMimeMessage(Stream s, DamageLog damage)
    {
        // Source: the contents stay in the stream, so a large file is not copied into memory.
        var entityParser = new SourceParser(MboxOptions, s)
        {
            ComplianceLogger = damage,
            ComplianceOptions = DamageOptions,
        };
        return entityParser.Read();
    }

    public int CountMessages(string path)
    {
        using FileStream stream = File.OpenRead(path);
        // Same boundary engine as Parse — for a given file state the count never
        // drifts from the messages Parse yields. (ConversionRunner reads the file twice:
        // count here, then Parse during conversion; external mutation of the file between
        // the two passes can still diverge — an accepted, out-of-scope limitation.)
        return EnumerateMessageChunks(stream, materialize: false).Count();
    }

    /// <summary>
    /// Byte offset of each message's "From " boundary line, in the SAME order/count as <see cref="Parse"/>
    /// (shared boundary engine). Boundary-only: no MIME parsing. Used to align .msf live offsets to
    /// physical messages for uncompacted-copy filtering.
    /// </summary>
    public IReadOnlyList<long> ScanMessageStartOffsets(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return EnumerateMessageChunks(stream, materialize: false).Select(c => c.Offset).ToList();
    }

    /// <summary>Where each mail begins and ends in the file, with the line that begins it.</summary>
    internal IEnumerable<(long Start, long End)> Places(string path, Func<long, bool?>? listed)
    {
        using FileStream stream = File.OpenRead(path);
        long? start = null;
        foreach (MessageChunk chunk in EnumerateMessageChunks(stream, materialize: false, listed: listed))
        {
            if (start is { } before) yield return (before, chunk.Offset);
            start = chunk.Offset;
        }
        if (start is { } last) yield return (last, stream.Length);
    }

    /// <summary>One mail, without the contents of its files and without its original. Null when it cannot be read.</summary>
    internal MailMessage? ReadAt(string path, long start, long end)
    {
        using FileStream stream = File.OpenRead(path);
        foreach (MessageChunk chunk in EnumerateMessageChunks(stream, materialize: true, startAbsolute: start, endOffset: end))
        {
            if (chunk.IsOversized) return null;
            if (ReadMail(chunk, new SourceReference { SourcePath = path }, () => []).Message is not { } mail) return null;
            foreach (MailAttachment attachment in mail.OwnedFiles) attachment.Content.Dispose();
            mail.MboxOffset = start;
            return mail;
        }
        return null;
    }

    /// <summary>The mail that begins at this place, if it has exactly as many bytes as the mail server counted. Null when not, or when
    /// anything about it is unclear.</summary>
    internal ParseResult? ReadExact(string path, long start, long octets, SourceReference sourceRef, FolderContext context)
    {
        using FileStream stream = File.OpenRead(path);
        if (start >= stream.Length || !Msf.SourceEnrichmentContext.IsFromLine(stream, start)) return null;
        stream.Position = 0;
        foreach (MessageChunk chunk in EnumerateMessageChunks(stream, materialize: true, startAbsolute: start, endOffset: start + 1))
        {
            using SpillableMessageBuffer? raw = chunk.Buffer;
            if (raw is null || chunk.Offset != start || chunk.HasBadFirstLine || chunk.HasLargeHeader || chunk.Unclear > 0) return null;
            raw.RemoveSeparator();      // only once, whoever asks
            using (Stream content = raw.OpenRead())
                if (OctetsOf(content) != octets) return null;
            var (message, warnings, _, _) = ReadMail(chunk, sourceRef, context.Keys, context.Labels);
            return message is null ? null : ParseResult.Ok(message, warnings.Count > 0 ? warnings : null);
        }
        return null;
    }

    /// <summary>The length of a mail as a mail server counts it: every line ends in CR and LF, and what Thunderbird wrote before it is left out.</summary>
    internal static long OctetsOf(Stream mail)
    {
        long total = 0, line = 0;
        bool own = true, cr = false;                    // still in the lines of Thunderbird; the last byte was CR
        var start = new List<byte>(20);
        var buffer = new byte[1 << 16];
        for (int read; (read = mail.Read(buffer)) > 0;)
            foreach (byte b in buffer.AsSpan(0, read))
            {
                if (b == '\n')
                {
                    if (cr) line--;
                    own = own && IsOwn(start);
                    if (!own) total += line + 2;
                    line = 0;
                    cr = false;
                    start.Clear();
                    continue;
                }
                line++;
                cr = b == '\r';
                if (own && start.Count < 20) start.Add(b);
            }
        return total + line;

        static bool IsOwn(List<byte> start)
        {
            string text = Encoding.Latin1.GetString(start.ToArray());
            return text.StartsWith("X-Mozilla-Status:", StringComparison.OrdinalIgnoreCase) || text.StartsWith("X-Mozilla-Status2:", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("X-Mozilla-Keys:", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// THE single source of truth for "where do messages begin and end" in an mbox stream. Walks the stream once,
    /// line by line, with the rule in <see cref="MboxPostmark"/> and <see cref="MboxShape"/>, and yields once per
    /// message that has content. The marker line is not part of the message. In-body lines stored as ">From "
    /// (mboxrd) are un-escaped here. A file without any marker line holds no mail. Text before the first marker is
    /// yielded as a message, so that it is reported.
    ///
    /// With <paramref name="materialize"/> every chunk that is not oversized has a buffer, which the caller disposes.
    /// Without it the caller only counts.
    ///
    /// Windowing (for range-parallel scan, see <see cref="ScanRange"/>): reading begins at
    /// <paramref name="startAbsolute"/>, and a marker at or after <paramref name="endOffset"/> begins the NEXT
    /// window's first message, so the engine yields the message before it and stops.
    /// With <paramref name="single"/> the stream is one mail without marker line and quoting.
    /// </summary>
    private IEnumerable<MessageChunk> EnumerateMessageChunks(
        Stream stream, bool materialize, Action<long>? onBytesRead = null,
        long startAbsolute = 0, long endOffset = long.MaxValue, Func<long, bool?>? listed = null, bool single = false)
    {
        // For one mail that was found before it does not matter how the file begins.
        MboxShape shape = MboxShape.Read(stream, search: !single && !(startAbsolute > 0 && endOffset == startAbsolute + 1));
        // A byte order mark and empty lines before the first mail are no content.
        // In a file of its own the empty lines are the end of the header fields, as Thunderbird reads it.
        var lines = new MboxLineReader(stream, single ? 0 : Math.Max(startAbsolute, shape.Start), shape.CrOnly);
        SpillableMessageBuffer? current = null;
        MessageChunk mail = new(null, lines.Offset, 0, false);
        bool previousBlank = true, hasContent = false, anyMail = single || startAbsolute > 0;
        bool inHeaders = true, skipField = false, stray = false;
        OtherMailFinder other = default;
        (long, uint) field = default;
        try
        {
            while (lines.Read())
            {
                Boundary kind = default;
                bool begins = !single && shape.BeginsMail(lines, previousBlank, listed, out kind);
                bool fromLine = !single && previousBlank && lines.IsFirst && MboxPostmark.IsFromLine(lines.Current);
                previousBlank = lines.IsFirst && lines.IsLast && IsBlankLine(lines.Current);

                if (begins)
                {
                    if (hasContent)
                    {
                        onBytesRead?.Invoke(lines.Offset);
                        yield return mail with { Buffer = current, End = lines.Offset, OtherIds = other.Ids };
                        current = null;   // the caller owns it now
                        hasContent = false;
                    }
                    if (lines.Offset >= endOffset) yield break;
                    anyMail = inHeaders = true;
                    other = default;
                    skipField = stray = false;
                    mail = new(null, lines.Offset, 0, false) { Unclear = kind == Boundary.Unclear ? 1 : 0 };
                    continue;
                }

                if (kind == Boundary.Unclear) mail = mail with { Unclear = mail.Unclear + 1 };
                else if (fromLine) mail = mail with { HasPlainFromLine = true };
                if (!anyMail && !hasContent && previousBlank) continue;
                bool firstLine = !hasContent;
                if (firstLine && previousBlank) mail = mail with { BeginsWithEmptyLine = true };
                hasContent = true;
                mail = mail with { Bytes = mail.Bytes + lines.Current.Length, BareLines = mail.BareLines + (lines.Current.EndsWith("\n"u8) && !lines.Current.EndsWith("\r\n"u8) ? 1 : 0) };
                if (mail.IsOversized) continue;
                if (mail.Bytes > _maxMessageBytes)
                {
                    // Keep reading for the next mail, but hold nothing more of this one.
                    mail = mail with { IsOversized = true };
                    current?.Dispose();
                    current = null;
                }
                else if (materialize)
                {
                    current ??= new SpillableMessageBuffer(_rawSpillThreshold, verified: !_measureOnly);     // a scan writes nothing
                    // A byte order mark belongs to the file. The first field comes right after it.
                    int mark = firstLine && lines.IsFirst && lines.Current.StartsWith("\uFEFF"u8) && MboxPostmark.IsHeader(lines.Current[3..]) ? 3 : 0;
                    if (mark > 0) mail = mail with { HasBadFirstLine = true };
                    if (inHeaders && lines.IsFirst)
                    {
                        if (previousBlank) inHeaders = false;
                        else if (firstLine && mark == 0 && IsStrayLine(lines))
                        {
                            skipField = stray = true;
                            mail = mail with { HasBadFirstLine = true, StrayLines = new() };
                        }
                        else if (lines.Current[0] is not ((byte)' ' or (byte)'\t') && !(stray && !MboxPostmark.IsHeader(lines.Current)))   // the start of a field, not more of it
                        {
                            stray = false;
                            field = current.Mark();
                            skipField = firstLine && mark == 0 && single && MboxPostmark.IsFromLine(lines.Current);
                            if (skipField) mail = mail with { HasBadFirstLine = true };
                        }
                    }
                    // The parser reads over the line of an mbox file in front of the fields, and does not say so.
                    bool postmark = !stray && firstLine && inHeaders && mark == 0 && lines.IsLast && lines.Current.TrimStart((byte)'>').StartsWith("From "u8) && MboxPostmark.IsHeader(lines.PeekNext(MboxPostmark.LookAhead));
                    if (postmark) mail = mail with { StrayLines = new() };
                    if ((stray || postmark) && inHeaders) mail.StrayLines!.Write(Unescaped(lines, !single, 0));
                    if (inHeaders && !skipField && current.Length + lines.Current.Length > MaxHeaderBytes)
                    {
                        current.Return(field);
                        skipField = true;
                        mail = mail with { HasLargeHeader = true };
                    }
                    if (!single && !inHeaders && lines.IsFirst && other.Begins(lines.Current, previousBlank)) mail = mail with { HasOtherMark = true };
                    if (!inHeaders || !skipField) WriteUnescaped(lines, shape.CrOnly, current, !single, mark);
                }
            }

            if (hasContent && anyMail)
            {
                onBytesRead?.Invoke(lines.Offset);
                yield return mail with { Buffer = current, End = lines.Offset, OtherIds = other.Ids, HasOtherLineEnds = single && shape.CrOnly };
                current = null;
            }
        }
        finally { current?.Dispose(); }
    }

    /// <summary>Back-seek window for <see cref="FindBoundaryAtOrAfter"/>'s context bootstrap.</summary>
    private const int BoundaryBackWindow = 64 * 1024;

    /// <summary>
    /// Discovery helper for the byte-range splitter (<see cref="Scanning.MboxMessageSplitter"/>): returns the
    /// absolute offset of the first REAL message boundary at offset &gt;= <paramref name="target"/>, decided by
    /// the SAME rule (<see cref="MboxShape.BeginsMail"/>) that the parse engine uses — so a
    /// split offset can never disagree with where <see cref="Parse"/>/<see cref="ScanRange"/> would begin a
    /// message (the byte-identity guarantee depends on the two notions of "boundary" being one and the same).
    ///
    /// Context bootstrap: seeks back up to <see cref="BoundaryBackWindow"/> before <paramref name="target"/>
    /// to a clean line start, then refuses to accept any boundary until at least one full line has been observed
    /// since that clean start, so <c>previousLineWasBlank</c> reflects a line actually read (not assumed). When the
    /// back-window reaches BOF the scan starts with <c>previousLineWasBlank = true</c> (the engine's BOF rule).
    ///
    /// Returns <c>null</c> if no boundary is found before <c>target + <paramref name="scanCap"/></c>.
    /// </summary>
    internal static long? FindBoundaryAtOrAfter(Stream stream, long target, long scanCap)
    {
        MboxShape shape = MboxShape.Read(stream);
        long first = Math.Max(0, shape.Start);          // after a byte order mark and empty lines
        long backStart = Math.Max(first, target - BoundaryBackWindow);
        var lines = new MboxLineReader(stream, backStart, shape.CrOnly);

        if (backStart > first)
            while (lines.Read() && !lines.IsLast) { }   // the rest of a line whose start was not seen
        bool previousBlank = backStart == first;            // the start of the file counts as an empty line before
        bool contextEstablished = backStart == first;

        while (lines.Read() && lines.Offset < target + scanCap)
        {
            if (contextEstablished && lines.Offset >= target && shape.BeginsMail(lines, previousBlank, null, out _))
                return lines.Offset;
            previousBlank = lines.IsFirst && lines.IsLast && IsBlankLine(lines.Current);
            contextEstablished |= lines.IsLast;         // one full line observed since the clean start
        }
        return null;
    }

    // Lines that are no fields, right before the fields. The parser would give up the whole mail for them. More than one can be
    // text that has no fields at all, so then a field that every mail has must follow.
    private static bool IsStrayLine(MboxLineReader lines)
    {
        if (MboxPostmark.IsHeader(lines.Current)) return false;
        if (lines.Current[0] is not ((byte)' ' or (byte)'\t') && lines.IsLast && MboxPostmark.IsHeader(lines.PeekNext(MboxPostmark.LookAhead)))
            return !lines.Current.TrimStart((byte)'>').StartsWith("From "u8);
        if (lines.Current[0] == (byte)':') return false;    // the parser takes it
        var next = lines.PeekNext(MboxLineReader.BufferSize / 2);
        if (!lines.IsLast) next = next[(next.IndexOfAny((byte)'\r', (byte)'\n') + 1)..].TrimStart((byte)'\n');
        return MboxPostmark.HasUsualField(next);
    }

    // mboxrd un-escaping: a body line that originally matched ^>*From  was stored with one extra leading '>' to
    // distinguish it from a real envelope boundary. Take exactly one away. Every other line stays as it is.
    private static ReadOnlySpan<byte> Unescaped(MboxLineReader lines, bool quoted, int from)
    {
        ReadOnlySpan<byte> line = lines.Current[from..];
        return quoted && lines.IsFirst && line[0] == (byte)'>' && line.TrimStart((byte)'>').StartsWith("From "u8) ? line[1..] : line;
    }

    private static void WriteUnescaped(MboxLineReader lines, bool crOnly, SpillableMessageBuffer destination, bool quoted, int from)
    {
        ReadOnlySpan<byte> line = Unescaped(lines, quoted, from);
        if (crOnly && lines.IsLast && line[^1] == (byte)'\r')
        {
            destination.Write(line[..^1]);
            destination.Write("\n"u8);   // the MIME parser knows no other line end
        }
        else destination.Write(line);
    }

    private static bool IsBlankLine(ReadOnlySpan<byte> line)
    {
        foreach (byte b in line)
        {
            if (b != (byte)'\r' && b != (byte)'\n')
            {
                return false;
            }
        }

        return true;
    }
}
