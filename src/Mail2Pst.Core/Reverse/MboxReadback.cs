// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Mail2Pst.Core.Writing;
using MimeKit;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse;

/// <summary>Where one exported mail is, in the PST and in the finished files.</summary>
/// <param name="Reported">Codes of the issues already recorded for it.</param>
internal sealed record WrittenMail(string Path, long Start, long End, uint Folder, int Index, IReadOnlyCollection<string> Reported)
{
    /// <summary>Set when the file must have exactly these bytes. Only for the check, without the bytes.</summary>
    internal Parsing.Mime.KeptSource? Original { get; init; }
    /// <summary>It has an original, and was changed in the PST since.</summary>
    internal bool Changed { get; init; }
    /// <summary>The kinds of signature that it had by its header fields.</summary>
    internal IReadOnlyCollection<string> Signed { get; init; } = [];
}

/// <summary>
/// Opens the mbox files and the PST again and compares every mail. The PST side is read from the raw
/// properties, not through <see cref="PstMailReader"/>, so that a mistake there cannot hide itself.
/// Findings name no content.
/// </summary>
internal static class MboxReadback
{
    internal const string Mismatch = "readback-mismatch", Changed = "content-changed", Omitted = "part-omitted", Added = "part-added",
        Address = "address-changed", Unverified = "unverified";

    internal static string Describe(string code) => code switch
    {
        Changed => "Something in this message differs from the PST.",
        Omitted => "A part of this message was not exported.",
        Added => "The exported message has a part that the PST does not have.",
        Address => "A sender or recipient of this message differs from the PST.",
        Unverified => "This message could not be compared with the PST.",
        _ => "The finished file does not hold this message as it was exported.",
    };

    /// <summary>
    /// Compares mails on other threads while the export goes on. A mail that was handed to the system is never
    /// written again, because the files only grow, and at the end their length must be exactly that of the mails.
    /// </summary>
    internal sealed class Session(string pstPath, Lazy<DirectoryAddresses> directory, bool wait, CancellationToken token) : IDisposable
    {
        private readonly List<WrittenMail> _mails = [];
        private readonly ConcurrentDictionary<int, IReadOnlyCollection<string>> _codes = new();
        private readonly ConcurrentDictionary<int, IReadOnlyDictionary<string, string>> _signatures = new();
        private readonly BlockingCollection<int> _queue = new();
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        private readonly List<Task> _readers = [];
        private static readonly int MaxReaders = Math.Clamp(Environment.ProcessorCount / 2, 1, 6);

        internal void Add(WrittenMail mail)
        {
            lock (_mails) _mails.Add(mail);
            _queue.Add(_mails.Count - 1);
            if (!wait) Start();
        }

        // One reader is enough for a small export. More come when the work piles up.
        private void Start()
        {
            if (_readers.Count < MaxReaders && _queue.Count > 32 * _readers.Count) _readers.Add(Task.Run(Read));
        }

        private void Read()
        {
            using var reader = new Reader(pstPath, directory);
            foreach (int i in _queue.GetConsumingEnumerable(_stop.Token))
            {
                WrittenMail mail;
                lock (_mails) mail = _mails[i];
                IReadOnlyCollection<string> codes = reader.Compare(mail, _stop.Token);
                if (reader.Signatures.Count > 0) _signatures[i] = reader.Signatures;
                _codes[i] = codes.Count == 0 ? [] : codes;       // nearly always, and then all share one
                if (mail.Original is null) continue;
                lock (_mails) _mails[i] = mail with { Original = null };
            }
        }

        /// <summary>What became of the signatures. Only after <see cref="Finish"/>.</summary>
        internal IEnumerable<KeyValuePair<string, string>> Signatures => _signatures.Values.SelectMany(s => s);

        /// <param name="files">Every file that was made, also the empty ones.</param>
        /// <param name="report">Called on this thread, in the order of the export.</param>
        internal void Finish(IReadOnlyList<string> files, Action<WrittenMail, string> report)
        {
            for (int before = -1; before != _readers.Count;)
            {
                before = _readers.Count;
                Start();
            }
            _queue.CompleteAdding();
            try { Task.WaitAll(_readers.ToArray()); }
            catch (AggregateException ex)
            {
                token.ThrowIfCancellationRequested();
                ExceptionDispatchInfo.Throw(ex.InnerExceptions.FirstOrDefault(e => e is not OperationCanceledException) ?? ex.InnerExceptions[0]);
            }

            // The mails must fill the files from the first byte to the last, without a gap.
            var broken = new HashSet<string>(StringComparer.Ordinal);
            var last = new Dictionary<string, WrittenMail>(StringComparer.Ordinal);
            foreach (WrittenMail mail in _mails)
            {
                if (mail.Start != (last.TryGetValue(mail.Path, out var before) ? before.End : 0)) broken.Add(mail.Path);
                last[mail.Path] = mail;
            }
            foreach (string path in files)
                if ((File.Exists(path) ? new FileInfo(path).Length : -1) != (last.TryGetValue(path, out var end) ? end.End : 0)) broken.Add(path);
            for (int i = 0; i < _mails.Count; i++)
            {
                WrittenMail mail = _mails[i];
                IReadOnlyCollection<string> codes = _codes.TryGetValue(i, out var found) ? found : [Unverified];
                foreach (string code in codes) report(mail, code);
                if (broken.Contains(mail.Path) && ReferenceEquals(last[mail.Path], mail) && !codes.Contains(Mismatch)) report(mail, Mismatch);
            }
            foreach (string path in broken.Where(p => !last.ContainsKey(p))) report(new WrittenMail(path, 0, 0, 0, -1, []), Mismatch);
        }

        // Closes every file, so that the folder can be deleted after a failure.
        public void Dispose()
        {
            _stop.Cancel();
            try { Task.WaitAll(_readers.ToArray()); }
            catch (AggregateException) { }   // already thrown by Finish, or the export itself failed
            _queue.Dispose();
            _stop.Dispose();
        }
    }

    /// <summary>Finds the folders of the PST that have mail nobody accounted for: neither exported, nor skipped, nor reported.</summary>
    internal static IEnumerable<uint> Unaccounted(string pstPath, IReadOnlySet<(uint, int)> known, IReadOnlySet<uint> reported, IReadOnlySet<uint>? selected, CancellationToken token, IReadOnlyDictionary<uint, PstItemFolder>? items = null)
    {
        var pst = new PSTFile(pstPath, FileAccess.Read);
        try
        {
            var seen = new HashSet<uint>();
            var waiting = new Stack<PSTFolder>([pst.TopOfPersonalFolders, .. PstMailReader.OutsideFolders(pst, null)]);
            while (waiting.TryPop(out PSTFolder? folder))
            {
                token.ThrowIfCancellationRequested();
                uint id = folder.NodeID.Value;
                if (!seen.Add(id)) continue;
                bool complete = true;
                try
                {
                    int rows = folder.GetContentsTable()?.RowCount ?? 0;
                    for (int i = 0; i < rows && complete; i++) complete = known.Contains((id, i));
                    if (!complete && selected?.Contains(id) == false && (IsOffered(folder) || items?.ContainsKey(id) == true)) complete = true;   // the user left it out
                }
                catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { complete = false; }
                TableContext? children = null;
                try
                {
                    children = folder.GetHierarchyTable();
                    for (int i = 0; i < (children?.RowCount ?? 0); i++)
                    {
                        var child = new NodeID(children!.GetRowID(i));
                        if (child.nidType != NodeTypeName.NID_TYPE_NORMAL_FOLDER) continue;
                        try { waiting.Push(PSTFolder.GetFolder(pst, child)); }
                        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { complete = false; }
                    }
                }
                catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { complete = false; }
                if (!complete && !reported.Contains(id)) yield return id;
            }
        }
        finally { pst.CloseFile(); }
    }

    // The preview does not offer other folders, so nobody can have left them out.
    internal static bool IsOffered(PSTFolder folder) =>
        folder.PC.GetStringProperty(PropertyID.PidTagContainerClass) is not { Length: > 0 } type || type.StartsWith("IPF.Note", StringComparison.OrdinalIgnoreCase) || type.Equals("IPF.Imap", StringComparison.OrdinalIgnoreCase) || PstMailReader.HoldsMail(folder);

    private sealed class Reader : IDisposable
    {
        private const int InMemory = 4 * 1024 * 1024;
        private readonly PSTFile _pst;
        private readonly MailComparison.Names _names;
        private readonly ParserOptions _options = ParserOptions.Default.Clone();
        private (string Path, FileStream Stream)? _mbox;
        private PSTFolder? _folder;
        private byte[] _mail = [];   // the bytes of the current mail, used again for the next one

        internal Reader(string pstPath, Lazy<DirectoryAddresses> directory)
        {
            PSTFile? pst = null;
            TransientFileRetry.Run(() => pst = new PSTFile(pstPath, FileAccess.Read));
            _pst = pst!;
            _names = MailComparison.Names.Of(_pst) with { Directory = directory };
            _options.MaxHeaderLength = int.MaxValue / 2;
        }

        public void Dispose()
        {
            _mbox?.Stream.Dispose();
            _pst.CloseFile();
        }

        /// <summary>The signatures of the last mail, by kind.</summary>
        internal IReadOnlyDictionary<string, string> Signatures { get; private set; } = NoSignatures;
        private static readonly IReadOnlyDictionary<string, string> NoSignatures = new Dictionary<string, string>();

        internal IReadOnlyCollection<string> Compare(WrittenMail mail, CancellationToken token)
        {
            Signatures = NoSignatures;
            MimeMessage? mime = null;
            Stream? entry = null;
            try
            {
                try
                {
                    entry = Open(mail, token);
                    if (entry is null || mail.Original?.IsIn(entry, out _) == false) return [Mismatch];
                    entry.Position = 0;
                    mime = new Parsing.Mime.SourceParser(_options, entry).Read(token);
                }
                catch (Exception ex) when (ex is FormatException or IOException) { return [Mismatch]; }
                Signatures = SignatureResult.Of(mail, SignatureCheck.Of(entry, mime));
                try
                {
                    if (_folder?.NodeID.Value != mail.Folder) _folder = PSTFolder.GetFolder(_pst, new NodeID(mail.Folder));
                    return new MailComparison(_folder.GetMessage(mail.Index), _folder, mime, _names, mail.Reported, token, exact: mail.Original is not null).Run();
                }
                catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return [Unverified]; }
            }
            finally
            {
                mime?.Dispose();
                entry?.Dispose();
            }
        }

        // The mail without its separator line and quote marks. Null when a program would not find exactly this mail here.
        private Stream? Open(WrittenMail mail, CancellationToken token)
        {
            if (_mbox?.Path != mail.Path)
            {
                _mbox?.Stream.Dispose();
                _mbox = null;
                _mbox = (mail.Path, new FileStream(mail.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1));
            }
            FileStream file = _mbox.Value.Stream;
            long length = mail.End - mail.Start;
            file.Position = mail.Start;
            Stream bytes;
            if (length <= InMemory)
            {
                if (_mail.Length < length) _mail = new byte[Math.Max(length, Math.Min(2 * _mail.Length, InMemory))];
                file.ReadExactly(_mail, 0, (int)length);
                bytes = new MemoryStream(_mail, 0, (int)length, false, true);
            }
            else bytes = new Section(file, mail.Start, length);
            return MboxEntry.Open(bytes, token);
        }
    }

    // Part of a file that stays open.
    private sealed class Section(FileStream file, long start, long length) : ReadOnlyStream(length)
    {
        protected override int ReadAt(long position, Span<byte> buffer) => RandomAccess.Read(file.SafeFileHandle, buffer, start + position);
    }

    /// <summary>One mail of an mbox file as programs see it: the separator line is gone and so are the quote marks in front of "From ".</summary>
    internal sealed class MboxEntry : ReadOnlyStream
    {
        private readonly Stream _bytes;
        private readonly long _first;
        private readonly List<long> _marks;   // places of the quote marks, counted in the original

        private MboxEntry(Stream bytes, long first, long end, List<long> marks) : base(end - first - marks.Count) => (_bytes, _first, _marks) = (bytes, first, marks);

        internal static MboxEntry? Open(Stream bytes, CancellationToken token)
        {
            var marks = new List<long>();
            long first = -1, at = 0, lineStart = 0;
            bool atStart = true;
            int quotes = 0, matched = 0;       // at the start of a line: how many '>', then how much of "From "
            uint tail = 0;
            // Bytes that are in memory already are not copied again.
            byte[]? buffer = bytes is MemoryStream memory && memory.TryGetBuffer(out ArraySegment<byte> all) && all.Offset == 0 ? all.Array! : null;
            bool copied = buffer is null;
            buffer ??= new byte[81920];
            for (int read; (read = copied ? bytes.Read(buffer, 0, buffer.Length) : at == 0 ? (int)bytes.Length : 0) > 0; at += read)
            {
                token.ThrowIfCancellationRequested();
                for (int i = 0; i < read; i++)
                {
                    if (!atStart)
                    {
                        int line = buffer.AsSpan(i, read - i).IndexOf((byte)'\n');
                        if (line < 0) break;
                        i += line;
                        lineStart = at + i + 1;
                        if (first < 0) first = lineStart;
                        (atStart, quotes, matched) = (true, 0, 0);
                        continue;
                    }
                    byte b = buffer[i];
                    if (b == '>' && matched == 0) { quotes++; continue; }
                    if (b != "From "u8[matched])
                    {
                        if (first < 0) return null;   // no separator line
                        atStart = false;
                        i--;                          // it may end the line
                        continue;
                    }
                    if (++matched < 5) continue;
                    if (quotes == 0 && lineStart > 0) return null;   // another mail would start here
                    if (quotes > 0) marks.Add(lineStart);
                    atStart = false;
                }
                foreach (byte b in buffer.AsSpan(Math.Max(0, read - 4), Math.Min(4, read))) tail = tail << 8 | b;
            }
            // A blank line must come before the next separator. It is not part of the mail.
            int blankLine = (tail & 0xFFFFFF) == 0x0A0D0A ? 2 : (tail & 0xFFFF) == 0x0A0A ? 1 : 0;
            return first < 0 || blankLine == 0 ? null : new MboxEntry(bytes, first, at - blankLine, marks);
        }

        protected override int ReadAt(long position, Span<byte> buffer)
        {
            // How many marks are before this place: each moves what follows by one.
            int low = 0, high = _marks.Count;
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (_marks[middle] - _first - middle <= position) low = middle + 1;
                else high = middle;
            }
            long original = _first + position + low;
            if (low < _marks.Count) buffer = buffer[..(int)Math.Min(buffer.Length, _marks[low] - original)];
            _bytes.Position = original;
            return _bytes.Read(buffer);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _bytes.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>A stream that needs only one method.</summary>
    internal abstract class ReadOnlyStream(long length) : Stream
    {
        private long _position;
        protected abstract int ReadAt(long position, Span<byte> buffer);

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => _position = value; }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (_position >= length || buffer.IsEmpty) return 0;
            int read = ReadAt(_position, buffer[..(int)Math.Min(buffer.Length, length - _position)]);
            _position += read;
            return read;
        }
        public override long Seek(long offset, SeekOrigin origin) =>
            _position = offset + origin switch { SeekOrigin.Current => _position, SeekOrigin.End => length, _ => 0 };
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
