// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Parsing.Mbox;
using Mail2Pst.Core.Parsing.Mime;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse;

/// <summary>Opens the original of a mail in the PST, as long as the mail and everything in it is as it was converted.</summary>
internal static class KeptMail
{
    /// <summary>Null when the stored files do not make the original again.</summary>
    internal static Stream? Open(KeptSource kept, Func<int, Stream?> file)
    {
        var buffer = new SpillableMessageBuffer(MboxParser.DefaultRawSpillThreshold);
        try
        {
            if (kept.WriteTo(file, new Target(buffer))) return new Opened(buffer, buffer.OpenRead());
        }
        catch { buffer.Dispose(); throw; }
        buffer.Dispose();
        return null;
    }

    /// <summary>The bytes of an attached mail. Null when it has no original or was changed, at any level.</summary>
    internal static Stream? Open(MessageObject mail, int depth = 1)
    {
        if (depth > PstMailReader.MaxEmbeddedDepth) return null;
        return KeptSource.Read(mail.PC.GetBytesProperty(KeptSource.Property)) is { } kept && Writing.SourceSeal.Of(mail, kept, attached: true).AsSpan().SequenceEqual(kept.Seal)
            ? Open(kept, i => FileOf(mail, i, depth)) : null;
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
    internal static Stream? FileOf(MessageObject mail, int index, int depth)
    {
        if (index >= mail.AttachmentCount) return null;
        AttachmentObject file = mail.GetAttachmentObject(index);
        if (file.PC.GetRecordByPropertyID(PropertyID.PidTagAttachData) is not { } data) return null;
        if (data.wPropType == PropertyTypeName.PtypBinary) return file.PC.OpenExternalRecordData(data);
        return file.PC.GetInt32Property(PropertyID.PidTagAttachMethod) == (int)AttachMethod.EmbeddedMessage && file.AttachedNode is not null ? Open(file.OpenMessage(), depth + 1) : null;
    }

    internal sealed class Target(SpillableMessageBuffer buffer) : ProtectedMail.Taker
    {
        public override void Write(ReadOnlySpan<byte> bytes) => buffer.Write(bytes);
    }

    // Takes its storage along when it is closed.
    private sealed class Opened(SpillableMessageBuffer buffer, Stream bytes) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => bytes.Length;
        public override long Position { get => bytes.Position; set => bytes.Position = value; }
        public override int Read(byte[] target, int offset, int count) => bytes.Read(target, offset, count);
        public override int Read(Span<byte> target) => bytes.Read(target);
        public override long Seek(long offset, SeekOrigin origin) => bytes.Seek(offset, origin);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] source, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { bytes.Dispose(); buffer.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
