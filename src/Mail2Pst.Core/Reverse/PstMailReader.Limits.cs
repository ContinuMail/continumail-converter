// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reporting;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse;

public static partial class PstMailReader
{
    // Outlook nests forwarded-as-attachment chains; stop at a depth no real mail reaches.
    internal const int MaxEmbeddedDepth = 16;

    /// <summary>One attachment too many: the budget has already reported it, once for the message.</summary>
    internal sealed class SharedContentLimitException() : Exception("Limit for shared content reached.");

    /// <summary>Lists at most 1,000 warnings for one message, and then how many more there were.</summary>
    internal sealed class WarningCap(Action<string>? sink)
    {
        private const int Max = 1_000;
        private int _count;

        public Action<string> Add => ExportIssues.Sink<string>(Forward);

        private void Forward(string message, string code, IssueOrigin origin)
        {
            if (++_count <= Max) sink?.Report(code, message, origin);
        }

        public void Finish()
        {
            if (_count > Max) sink?.Report("warnings-suppressed", $"The previous message has {_count - Max} more warnings, not listed.");
            _count = 0;
        }
    }

    private sealed class ExportTotal { public long Bytes; }

    // Several attachments or messages can point at the same stored content, so a tiny crafted PST can
    // describe billions of nested emails. Content stored once adds up to at most the size of the file.
    // Allow for a good deal of real sharing on top of that, per message and for the whole export.
    private sealed class ReadBudget(long fileLength, ExportTotal total, Action<string>? sink, CancellationToken token)
    {
        private const int MaxEmbedded = 10_000;
        private const long InMemory = 4 << 20;
        private readonly long _messageLimit = 4 * fileLength + (64L << 20), _exportLimit = 10 * fileLength + (256L << 20);
        private int _embedded;
        private long _content, _attachmentBytes;
        private bool _limitReported;

        public WarningCap Warnings { get; } = new(sink);
        public MetafileDrawing.Limits Drawings { get; } = new();
        public CancellationToken Token => token;

        public bool TryEnterEmbedded(string where)
        {
            token.ThrowIfCancellationRequested();
            if (++_embedded <= MaxEmbedded && !ContentExceeded) return true;
            ReportLimit(where);
            return false;
        }

        // Rows cost time and memory even when they hold nothing. False when there are too many.
        public bool TryAddRow(int cost, string where)
        {
            token.ThrowIfCancellationRequested();
            if (ContentExceeded)
            {
                ReportLimit(where);
                return false;
            }
            Add(ref _content, cost);
            return true;
        }

        public string? Add(string? text)
        {
            Add(ref _content, 2L * (text?.Length ?? 0));
            return text;
        }

        [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(data))]
        public byte[]? Add(byte[]? data)
        {
            Add(ref _content, data?.LongLength ?? 0);
            return data;
        }

        // Small files are read at once. A mail is written only after all of it could be read, so a larger file is
        // read twice: here to find damage, and again while the mail is written.
        public Stream OpenAttachment(Func<Stream> open, string where, ref bool counted)
        {
            token.ThrowIfCancellationRequested();
            if (!counted && AttachmentsExceeded)
            {
                ReportLimit(where);
                throw new SharedContentLimitException();
            }
            Stream data = open();
            if (data is not MemoryStream && (data.Length > InMemory || _attachmentBytes > 8 * InMemory))
            {
                if (!counted) data.CopyTo(Stream.Null);
                data.Position = 0;
            }
            else if (data is not MemoryStream)
            {
                var copy = new byte[data.Length];
                data.ReadExactly(copy);
                if (data.ReadByte() >= 0) throw new InvalidDataException("Invalid data tree length");
                data = new MemoryStream(copy, 0, copy.Length, false, true);
            }
            if (!counted) Add(ref _attachmentBytes, data.Length);
            counted = true;
            return data;
        }

        private void Add(ref long used, long amount)
        {
            used += amount;
            total.Bytes += amount;
        }

        // Once the whole export is over its limit, a message still gets what content stored once can
        // use, so a few crafted messages cost the ordinary ones nothing.
        private bool ContentExceeded => _content > (total.Bytes > _exportLimit ? 4 * fileLength : _messageLimit);
        private bool AttachmentsExceeded => _attachmentBytes > (total.Bytes > _exportLimit ? fileLength : _messageLimit);

        private void ReportLimit(string where)
        {
            if (!_limitReported) sink?.Report("shared-content-limit", $"Omitted {where} and what follows in this message: limit for shared content reached.");
            _limitReported = true;
        }
    }
}
