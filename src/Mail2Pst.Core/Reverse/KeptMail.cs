// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Threading;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Parsing.Mbox;
using Mail2Pst.Core.Parsing.Mime;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse;

/// <summary>Opens the original of a mail in the PST, as long as the mail and everything in it is as it was converted.</summary>
internal static class KeptMail
{
    /// <summary>For tests: a mail over this size goes to disk, and what happens to its file before it is read.</summary>
    internal static AsyncLocal<(long Above, Action<string> Before)?> OnDisk { get; } = new();

    /// <summary>Null when the stored files do not make the original again.</summary>
    /// <param name="verified">As in <see cref="Buffer"/>.</param>
    internal static Stream? Open(KeptSource kept, Func<int, Stream?> file, bool verified = true)
    {
        SpillableMessageBuffer buffer = Buffer(MboxParser.DefaultRawSpillThreshold, verified);
        Opened? inside = null;
        bool whole = false;
        try
        {
            bool fits = kept.WriteTo(Next, new Target(buffer));
            // Also when it does not fit, because a damaged file of ours can be the reason.
            Done();
            if (!fits) return null;
            Stream mail = Read(buffer);
            whole = true;
            return mail;
        }
        finally
        {
            inside?.TakeBack();
            if (!whole) buffer.Dispose();
        }

        // An attached mail can wait in a file of its own. Whoever asks for the next one has read this one without an error.
        Stream? Next(int index)
        {
            Done();
            Stream? content = file(index);
            if (content is Opened mail) (inside = mail).Lend();
            return content;
        }

        void Done()
        {
            if (inside is null) return;
            inside.Check();
            inside.TakeBack();
            inside = null;
        }
    }

    /// <summary>The bytes of an attached mail. Null when it has no original or was changed, at any level.</summary>
    /// <param name="verified">Only when the bytes go into the export.</param>
    internal static Stream? Open(MessageObject mail, int depth = 1, bool verified = false)
    {
        if (depth > PstMailReader.MaxEmbeddedDepth) return null;
        return KeptSource.Read(mail.PC.GetBytesProperty(KeptSource.Property)) is { } kept && Writing.SourceSeal.Of(mail, kept, attached: true).AsSpan().SequenceEqual(kept.Seal)
            ? Open(kept, i => FileOf(mail, i, depth, verified), verified) : null;
    }

    /// <summary>Whether an original is there, in this mail or in one below it, that is damaged. An edit is no damage.</summary>
    internal static bool IsDamaged(MessageObject mail, int depth) => IsDamaged(mail, depth, []);

    // Many attachments can be one stored mail, and those in it too. Each is looked at once.
    private static bool IsDamaged(MessageObject mail, int depth, HashSet<(ulong, ulong)> seen)
    {
        try { if (KeptSource.IsDamaged(mail.PC.GetBytesProperty(KeptSource.Property))) return true; }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return true; }
        if (depth >= PstMailReader.MaxEmbeddedDepth) return false;
        for (int i = 0; i < mail.AttachmentCount; i++)
            if (mail.GetAttachmentObject(i) is var file && file.PC.GetInt32Property(PropertyID.PidTagAttachMethod) == (int)AttachMethod.EmbeddedMessage && file.AttachedNode is { } node &&
                seen.Add((node.DataTree?.RootBlock?.BlockID.Value ?? 0, node.SubnodeBTree?.RootBlock?.BlockID.Value ?? 0)) && IsDamaged(file.OpenMessage(), depth + 1, seen)) return true;
        return false;
    }

    /// <summary>The stored bytes of a file. An attached mail is one too when it still has its original.</summary>
    internal static Stream? FileOf(MessageObject mail, int index, int depth, bool verified)
    {
        if (index >= mail.AttachmentCount) return null;
        AttachmentObject file = mail.GetAttachmentObject(index);
        if (file.PC.GetRecordByPropertyID(PropertyID.PidTagAttachData) is not { } data) return null;
        if (data.wPropType == PropertyTypeName.PtypBinary) return file.PC.OpenExternalRecordData(data);
        return file.PC.GetInt32Property(PropertyID.PidTagAttachMethod) == (int)AttachMethod.EmbeddedMessage && file.AttachedNode is not null ? Open(file.OpenMessage(), depth + 1, verified) : null;
    }

    internal sealed class Target(SpillableMessageBuffer buffer) : ProtectedMail.Taker
    {
        public override void Write(ReadOnlySpan<byte> bytes) => buffer.Write(bytes);
    }

    /// <summary>A place for a mail that goes into the export.</summary>
    /// <param name="verified">Whether <see cref="Check"/> will be asked.</param>
    internal static SpillableMessageBuffer Buffer(long threshold, bool verified = true) => new(OnDisk.Value?.Above ?? threshold, verified);

    /// <summary>The bytes from their start. The stream takes its storage along when it is closed.</summary>
    internal static Stream Read(SpillableMessageBuffer buffer)
    {
        if (OnDisk.Value is { } test && buffer.SpilledToDisk) { buffer.OpenRead().Dispose(); test.Before(buffer.TempPathForTest!); }
        return new Opened(buffer, buffer.OpenRead());
    }

    /// <summary>To be called after the last read of a mail that goes into the export. The export would take a damaged file for the
    /// mail and say nothing. It looks at the whole file, also when only a part was read. Closing the stream does not look, because an
    /// error from there would take the place of the one that ended the reading.</summary>
    /// <exception cref="RawMessageSpillException">The file on disk is not what was written, or cannot be read.</exception>
    internal static void Check(Stream mail) => (mail as Opened)?.Check();

    private sealed class Opened(SpillableMessageBuffer buffer, Stream bytes) : Stream
    {
        // While it is lent, the reader that closes it does not own it.
        private bool _lent;
        public void Lend() => _lent = true;
        public void TakeBack() { _lent = false; Dispose(); }
        public void Check() => buffer.Verify();
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => bytes.Length;
        public override long Position { get => bytes.Position; set => bytes.Position = value; }
        public override int Read(byte[] target, int offset, int count) => Read(target.AsSpan(offset, count));
        public override int Read(Span<byte> target)
        {
            try { return bytes.Read(target); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new RawMessageSpillException("Failed to read the temp file of a mail.", ex); }
        }
        public override long Seek(long offset, SeekOrigin origin) => bytes.Seek(offset, origin);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] source, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing && !_lent) { bytes.Dispose(); buffer.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
