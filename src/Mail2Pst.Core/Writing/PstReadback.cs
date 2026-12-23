// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using PSTFileFormat;

namespace Mail2Pst.Core.Writing;

/// <summary>What a finished PST must hold for one message: 16 bytes instead of the message itself.</summary>
internal readonly record struct ExpectedMail(UInt128 Fingerprint, SourceReference Source);

/// <summary>
/// Reopens the finished PST files and compares every message with what should have been written. The stored side is
/// read from the raw properties, not through the reader of the export, so both cannot share a mistake.
/// </summary>
internal static class PstReadback
{
    internal static void Compare(IReadOnlyList<string> files, IReadOnlyList<ExpectedMail> expected, ConversionReport report, CancellationToken token)
    {
        var found = new Dictionary<UInt128, int>();
        // The files are closed, so several readers can share the work. Each has its own handle.
        int readers = expected.Count < 200 ? 1 : Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        foreach (string path in files)
        {
            var parts = new List<UInt128>[readers];
            try { Parallel.For(0, readers, new ParallelOptions { CancellationToken = token }, n => parts[n] = Read(path, n, readers, token)); }
            catch (AggregateException ex) { ExceptionDispatchInfo.Throw(ex.InnerExceptions.FirstOrDefault(e => e is not OperationCanceledException) ?? ex.InnerExceptions[0]); }
            foreach (UInt128 key in parts.SelectMany(p => p)) found[key] = found.GetValueOrDefault(key) + 1;
        }
        foreach (ExpectedMail mail in expected)
        {
            if (found.GetValueOrDefault(mail.Fingerprint) is > 0 and var left) found[mail.Fingerprint] = left - 1;
            else report.RecordWarning(mail.Source, "This message in the finished PST differs from what was converted.", "readback-mismatch");
        }
    }

    // Reads every message whose number falls to this reader.
    private static List<UInt128> Read(string path, int reader, int readers, CancellationToken token)
    {
        var found = new List<UInt128>();
        PSTFile? pst = null;
        try
        {
            TransientFileRetry.Run(() => pst = new PSTFile(path, FileAccess.Read));
            ushort? keywords = PropertyNameToIDMap.ResolveStringNamedProperty(pst!, 2, "Keywords");
            ushort? layout = PropertyNameToIDMap.ResolveStringNamedProperty(pst!, 2, BodyLayout.PropertyName);
            ushort? forwarded = PropertyNameToIDMap.ResolveStringNamedProperty(pst!, 2, PstWriter.ForwardedMarker);
            Visit(pst!.TopOfPersonalFolders);

            void Visit(PSTFolder folder)
            {
                for (int i = reader; i < folder.MessageCount; i += readers)
                {
                    token.ThrowIfCancellationRequested();
                    MessageObject message = folder.GetMessage(i);
                    if (message.PC.GetStringProperty(PropertyID.PidTagMessageClass) is not { } type || !type.StartsWith("IPM.Note", StringComparison.Ordinal)) continue;
                    var (with, without) = OfStored(message, folder.NodeID.Value, keywords, layout, forwarded);
                    found.Add(with);
                    found.Add(without);
                }
                foreach (PSTFolder child in folder.GetChildFolders()) Visit(child);
            }
        }
        finally { pst?.CloseFile(); }
        return found;
    }

    // Only one large file at a time is in memory, however many readers there are.
    private static readonly object LargeFile = new();
    private static byte[] HashOf(PropertyContext attachment)
    {
        if (attachment.GetInt32Property(PropertyID.PidTagAttachSize) is > 16 * 1024 * 1024) lock (LargeFile) return Hash();
        return Hash();
        byte[] Hash() => SHA256.HashData(attachment.GetBytesProperty(PropertyID.PidTagAttachData) ?? []);
    }

    internal static UInt128 Of(MailMessage m, uint folder, string subject)
    {
        using var f = new Fields();
        f.Add(folder);
        f.Add(subject);
        f.Add(m.TextBody ?? (m.HtmlBody is null ? "" : null));
        f.Add(m.HtmlBody is null ? null : Encoding.UTF8.GetBytes(m.HtmlBody));
        Person(m.From);
        Person(m.Sender ?? m.From);
        f.Add(Ticks(m.IsDraft ? null : m.Date));
        f.Add(Ticks(m.IsDraft ? null : m.ReceivedDate ?? m.Date));
        foreach (var (list, kind) in new[] { (m.To, 1), (m.Cc, 2), (m.Bcc, 3) })
            foreach (MailAddress a in list) { f.Add(kind); f.Add(a.Name ?? a.Email); f.Add(a.Email); }
        f.Add("|");
        List<MailAddress> reply = ReplyRecipientEntries.Usable(m.ReplyTo);
        f.Add(reply.Count == 0 ? null : Convert.ToHexString(ReplyRecipientEntries.BuildFlatEntryList(reply)));
        f.Add(m.MessageId);
        f.Add(m.InReplyTo);
        f.Add(m.References);
        f.Add(m.TransportHeaders);
        f.Add((int)m.Importance);
        f.Add(m.Sensitivity);
        f.Add(m.ReadReceiptRequested);
        f.Add(Ticks(m.Expires));
        f.Add(m.IsRead);
        f.Add(m.IsDraft);
        f.Add(m.IsReplied ? 102 : m.IsForwarded ? 104 : 0);
        f.Add(m.IsReplied && m.IsForwarded);
        f.Add(m.IsFlagged ? 2 : 0);
        f.Add(m.Layout);
        foreach (string category in m.Categories) f.Add(category);
        f.Add("|");
        foreach (MailAttachment a in m.Attachments)
        {
            if (a.Sha256 is null) { using Stream content = a.Content.OpenRead(); a.Sha256 = SHA256.HashData(content); }
            f.File(a.FileName, a.MimeType, a.ContentId, a.ContentLocation, a.Charset, a.IsInline, a.Sha256);
        }
        if (m.ThreadIndex is not null) f.Add(Convert.ToHexString(m.ThreadIndex));
        return f.Finish();

        void Person(MailAddress? a)
        {
            bool address = !string.IsNullOrWhiteSpace(a?.Email);
            f.Add(a?.Name ?? (address ? a!.Email : null));
            f.Add(address ? a!.Email : null);
        }
        static long Ticks(DateTimeOffset? time) => time is { } t ? Math.Max(t.UtcTicks, PstWriter.MinFileTime.Ticks) : 0;
    }

    // The library gives a message without a conversation index one of its own, and the file does not say which it is.
    // So there is a fingerprint with the index and one without. The original decides which of them must be there.
    private static (UInt128 With, UInt128 Without) OfStored(MessageObject m, uint folder, ushort? keywords, ushort? layout, ushort? forwarded)
    {
        PropertyContext pc = m.PC;
        string? Text(int id) => pc.GetStringProperty((PropertyID)id);
        string? Hex(int id) => pc.GetBytesProperty((PropertyID)id) is { } b ? Convert.ToHexString(b) : null;
        long Ticks(int id) => pc.GetDateTimeProperty((PropertyID)id)?.Ticks ?? 0;
        int Number(int id) => pc.GetInt32Property((PropertyID)id) ?? 0;

        using var f = new Fields();
        f.Add(folder);
        string subject = Text(0x0037) ?? "";
        f.Add(subject.StartsWith('\u0001') && subject.Length > 1 ? subject[2..] : subject);
        f.Add(Text(0x1000));
        f.Add(pc.GetBytesProperty(PropertyID.PidTagHtml));
        f.Add(Text(0x0042));   // the author, then who sent it
        f.Add(Text(0x0065));
        f.Add(Text(0x0C1A));
        f.Add(Text(0x0C1F));
        f.Add(Ticks(0x0039));
        f.Add(Ticks(0x0E06));
        if (m.RecipientCount > 0)
        {
            var table = m.RecipientsTable;
            foreach (int row in Enumerable.Range(0, m.RecipientCount).OrderBy(r => table.GetInt32Property(r, PropertyID.PidTagRecipientType)))
            {
                f.Add(table.GetInt32Property(row, PropertyID.PidTagRecipientType) ?? 0);
                f.Add(table.GetStringProperty(row, PropertyID.PidTagDisplayName));
                f.Add(table.GetStringProperty(row, PropertyID.PidTagEmailAddress));
            }
        }
        f.Add("|");
        f.Add(Hex(0x004F));
        f.Add(Text(0x1035));
        f.Add(Text(0x1042));
        f.Add(Text(0x1039));
        f.Add(Text(0x007D));
        f.Add(Number(0x0017));
        f.Add(Number(0x0036));
        f.Add(pc.GetBooleanProperty(PropertyID.PidTagReadReceiptRequested) ?? false);
        f.Add(Ticks(0x0015));
        int flags = Number(0x0E07);
        f.Add((flags & 1) != 0);
        f.Add((flags & 8) != 0);
        f.Add(Number(0x1081));
        f.Add(forwarded is { } mark && pc.GetBooleanProperty((PropertyID)mark) == true);
        f.Add(Number(0x1090));
        f.Add(layout is { } note ? Text(note) : null);
        if (keywords is { } id && pc.GetRecordByPropertyID((PropertyID)id) is { } record)
            foreach (string category in PropertyContext.DeserializeMultiString(pc.GetExternalRecordData(record))) f.Add(category);
        f.Add("|");
        for (int i = 0; i < m.AttachmentCount; i++)
        {
            PropertyContext a = m.GetAttachmentObject(i).PC;
            string? Part(int property) => a.GetStringProperty((PropertyID)property);
            f.File(Part(0x3707), Part(0x370E), Part(0x3712), Part(0x3713), Part(0x371B), a.GetInt32Property(PropertyID.PidTagAttachFlags) == 5,
                HashOf(a));
        }
        UInt128 without = f.Current();
        f.Add(Hex(0x0071));
        return (f.Finish(), without);
    }

    // Every value is written with its length, so that no two different messages give the same bytes.
    // An empty text and a missing one look the same in Outlook and count as equal.
    private sealed class Fields : IDisposable
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        internal void Add(string? value)
        {
            Add(value?.Length ?? 0);
            _hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(value.AsSpan()));
        }
        internal void Add(byte[]? value)
        {
            Add(value?.Length ?? 0);
            _hash.AppendData(value ?? []);
        }
        internal void Add(long value) => _hash.AppendData(BitConverter.GetBytes(value));
        internal void Add(bool value) => Add(value ? 1 : 0);

        internal void File(string? name, string? type, string? id, string? location, string? charset, bool inline, byte[] sha256)
        {
            Add(name); Add(type); Add(id); Add(location); Add(charset); Add(inline);
            _hash.AppendData(sha256);
        }

        internal UInt128 Current() => System.Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(_hash.GetCurrentHash());
        internal UInt128 Finish() => System.Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(_hash.GetHashAndReset());
        public void Dispose() => _hash.Dispose();
    }
}
