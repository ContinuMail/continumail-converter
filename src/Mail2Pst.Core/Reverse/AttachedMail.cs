// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Mail2Pst.Core.Parsing.Mime;
using Mail2Pst.Core.Reporting;
using MimeKit;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse;

/// <summary>A mail or another item that is attached to an appointment or a task, as the file that it is everywhere else.</summary>
/// <param name="IsWhole">Whether the file says all that the PST has of the mail.</param>
internal sealed record AttachedMail(string Name, byte[] File, bool IsWhole)
{
    internal string Type { get; init; } = "message/rfc822";

    /// <summary>Null when the attachment cannot be read. An item without a file of its own kind is never whole. The same PST gives the same bytes every time.</summary>
    internal static AttachedMail? Of(MessageObject item, int index, PSTFolder folder, Lazy<DirectoryAddresses> directory, CancellationToken token)
    {
        var lost = new HashSet<string>(StringComparer.Ordinal);
        Action<string> sink = ExportIssues.Sink<string>((_, code, origin) => { if (origin is IssueOrigin.Converter or IssueOrigin.Source) lost.Add(code); });
        try
        {
            if (item.GetAttachmentObject(index).OpenMailNode() is { } other)
            {
                StoredText.Prepare(other, folder);
                if (Items.AttachedItem.Of(other, folder, directory, check: true, out bool holds, token) is { } made)
                {
                    PropertyContext pc = item.GetAttachmentObject(index).PC;
                    string shown = PstMailReader.EmbeddedName(pc.GetStringProperty(PropertyID.PidTagDisplayName), pc.GetStringProperty(PropertyID.PidTagAttachLongFilename), pc.GetStringProperty(PropertyID.PidTagAttachFilename), other.Subject, ours: false);
                    return new((shown.Length > 0 ? shown : "item") + made.Ending, made.File, holds && made.Issues.All(i => i.Origin is not (IssueOrigin.Converter or IssueOrigin.Source))) { Type = made.Type };
                }
            }
            if (PstMailReader.ReadAttachedMail(item, index, folder, directory, sink, token) is not { } read) return null;
            using MimeEntity part = MimeReconstructor.AttachedPart(read, $"{PstMailReader.StoreOf(item.File)} {item.NodeID.Value}/{index}", sink);
            using var bytes = new MemoryStream();
            if (part is MessagePart { Message: { } message }) message.WriteTo(LineEnds.CrLf, bytes, token);
            else if (part is MimePart { Content: { } content }) content.DecodeTo(bytes, token);
            else return null;
            byte[] file = bytes.ToArray();
            // The second check of every mail, from the raw values of the PST.
            MessageObject inner = item.GetAttachmentObject(index).OpenMailNode();
            using (MimeMessage written = new SourceParser(PartFields.NoLimit, new MemoryStream(file)).Read(token))
                lost.UnionWith(new MailComparison(inner, folder, written, MailComparison.Names.Of(item.File) with { Directory = directory }, lost, token, attached: true, asSource: read.EmbeddedMessage!.Kept is not null).Run());
            return new(part.ContentDisposition?.FileName is { Length: > 0 } name ? name : "Email.eml", file, lost.Count == 0);
        }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return null; }
    }
}
