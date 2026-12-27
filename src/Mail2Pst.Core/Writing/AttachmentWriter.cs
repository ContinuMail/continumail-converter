// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.IO;
using System.Threading;
using Mail2Pst.Core.Models;
using PSTFileFormat;

namespace Mail2Pst.Core.Writing;

public sealed record AttachmentSpec(
    string FileName, string MimeType, AttachmentContent Content,
    string? ContentId = null, string? ContentLocation = null,
    bool IsInline = false, bool IsContactPhoto = false, string? Charset = null)
{
    /// <summary>What Outlook had of it before it was exported.</summary>
    internal Reverse.OriginalFile? Original { get; init; }
    /// <summary>Where the file is, when the mail has only a link to it.</summary>
    internal string? Link { get; init; }
    /// <summary>The mail gave no name, so the one here is ours.</summary>
    internal bool NameMadeUp { get; init; }
    /// <summary>What ties a file of an appointment or a task to its text.</summary>
    internal Calendar.PictureLink? Picture { get; init; }
    /// <summary>When the file was made and changed, if the source says so.</summary>
    internal DateTime? Created { get; init; }
    internal DateTime? Modified { get; init; }
    /// <summary>The whole signed mail. Outlook gives it a type and nothing else.</summary>
    internal bool IsMail { get; init; }
}

/// <summary>Shared by-value attachment writer for mail, contacts, and calendar. Extracted from
/// PstWriter.WriteAttachment (streaming/PERMUTE path) + ContactWriter.WriteContactPhoto —
/// behavior-preserving.</summary>
public sealed class AttachmentWriter
{
    private const int ATT_MHTML_REF = 4;                 // MS-OXCMSG PidTagAttachFlags
    private const int ATT_INVISIBLE_IN_HTML = 0x1;
    internal const int ByWebReference = 7;
    /// <summary>Holds the name that we gave a file without one. A name that the user gives it in Outlook differs from this.</summary>
    internal const string MadeUpName = "ContinuMailMadeUpName";
    internal const PropertyID TextAttachmentCharset = (PropertyID)0x371B;   // PidTagTextAttachmentCharset
    private readonly long _streamingThresholdBytes;
    private readonly bool _streamingDisabled;

    public AttachmentWriter() : this(16L * 1024 * 1024,
        Environment.GetEnvironmentVariable("MAIL2PST_NO_ATTACH_STREAM") is { Length: > 0 }) { }

    public AttachmentWriter(long streamingThresholdBytes, bool streamingDisabled)
    {
        _streamingThresholdBytes = streamingThresholdBytes;
        _streamingDisabled = streamingDisabled;
    }

    public void Write(PSTFile file, MessageObject owner, AttachmentSpec spec, CancellationToken ct = default)
    {
        owner.CreateSubnodeBTreeIfNotExist();
        AttachmentObject att = AttachmentObject.CreateNewAttachmentObject(file, owner.SubnodeBTree);
        if (spec.Original is { Object: { } content } held)
        {
            WriteObject(file, att, held, content);
            att.SaveChanges(owner.SubnodeBTree);
            owner.AddAttachment(att);
            return;
        }

        if (!spec.IsMail)
        {
            att.PC.SetStringProperty(PropertyID.PidTagAttachLongFilename, spec.FileName);
            att.PC.SetStringProperty(PropertyID.PidTagAttachFilename, spec.FileName);
            att.PC.SetStringProperty(PropertyID.PidTagDisplayName, spec.Original is { Shown: { Length: > 0 } shown } ? shown : spec.FileName);
            att.PC.SetStringProperty(PropertyID.PidTagAttachExtension, Path.GetExtension(spec.FileName));
        }
        if (spec.MimeType.Length > 0) att.PC.SetStringProperty(PropertyID.PidTagAttachMimeTag, spec.MimeType);
        if (spec.NameMadeUp) att.PC.SetStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, MadeUpName), spec.FileName);
        // Outlook 16 hides every link but one to an https address. An entry without content shows the name, and Outlook
        // says that the file is not there when the user opens it.
        att.PC.SetInt32Property(PropertyID.PidTagAttachMethod, spec.Link?.StartsWith("https:", StringComparison.OrdinalIgnoreCase) == true ? ByWebReference : (int)AttachMethod.ByValue);
        if (spec.Link is not null) att.PC.SetStringProperty(PropertyID.PidTagAttachLongPathname, spec.Link);

        // >2 GB guard so PidTagAttachSize's (int) cast below can never overflow. Mail already
        // pre-flights this in PstWriter's measure phase (skips the message); this is the shared-writer
        // backstop for calendar/contact callers that have no such preflight.
        if (spec.Content.Length > int.MaxValue)
            throw new AttachmentTooLargeException(spec.FileName, spec.Content.Length);

        if (!string.IsNullOrEmpty(spec.ContentId))
            att.PC.SetStringProperty(PropertyID.PidTagAttachContentId, spec.ContentId);
        if (!string.IsNullOrEmpty(spec.ContentLocation))
            att.PC.SetStringProperty(PropertyID.PidTagAttachContentLocation, spec.ContentLocation);

        if (spec.Picture is { } picture)
        {
            if (picture.Id is { } id) att.PC.SetStringProperty(PropertyID.PidTagAttachContentId, id);
            if (picture.Location is { } location) att.PC.SetStringProperty(PropertyID.PidTagAttachContentLocation, location);
            if (picture.Flags != 0) att.PC.SetInt32Property(PropertyID.PidTagAttachFlags, picture.Flags);
            if (picture.Hidden) att.PC.SetBooleanProperty(PropertyID.PidTagAttachmentHidden, true);
        }

        // Outlook marks a picture in the text this way, and not as hidden.
        if (spec.IsInline)
            att.PC.SetInt32Property(PropertyID.PidTagAttachFlags, ATT_INVISIBLE_IN_HTML | ATT_MHTML_REF);
        if (!string.IsNullOrEmpty(spec.Charset))
            att.PC.SetStringProperty(TextAttachmentCharset, spec.Charset);
        if (spec.Created is { } created) att.PC.SetDateTimeProperty(PropertyID.PidTagCreationTime, created);
        if (spec.Modified is { } modified) att.PC.SetDateTimeProperty(PropertyID.PidTagLastModificationTime, modified);
        if (spec.IsContactPhoto)
        {
            att.PC.SetBooleanProperty(PropertyID.PidTagAttachmentContactPhoto, true);
            att.PC.SetBooleanProperty(PropertyID.PidTagAttachmentHidden, false);
        }

        // scanpst validates two attachment invariants (2026-07-07 root-cause, class 2):
        //  - PidTagRenderingPosition must be present; -1 = not rendered inline in the RTF body.
        //  - PidTagAttachSize must be the attachment OBJECT size (all PC properties including the
        //    payload), not the raw payload length. Measure the non-payload properties BEFORE the
        //    payload is written — with the 4-byte PidTagAttachSize slot already present as a
        //    placeholder — so multi-GB streamed payloads are never materialized just to be measured.
        att.PC.SetInt32Property(PropertyID.PidTagRenderingPosition, spec.Original?.Position ?? -1);
        if (spec.Original?.Hidden == true) att.PC.SetBooleanProperty(PropertyID.PidTagAttachmentHidden, true);
        if (spec.Original?.Icon is { } icon) att.PC.SetBytesProperty(PropertyID.PidTagAttachRendering, icon);
        att.PC.SetInt32Property(PropertyID.PidTagAttachSize, 0);
        long objectSize = att.PC.GetTotalLengthOfAllProperties() + spec.Content.Length;
        if (objectSize > int.MaxValue)
            throw new AttachmentTooLargeException(spec.FileName, spec.Content.Length);

        if (spec.Link is not null)
        {
            att.PC.SetInt32Property(PropertyID.PidTagAttachSize, (int)objectSize);
            att.SaveChanges(owner.SubnodeBTree);
            owner.AddAttachment(att);
            return;
        }

        bool canStream = spec.Content.Length >= _streamingThresholdBytes
            && file.Header.bCryptMethod == bCryptMethodName.NDB_CRYPT_PERMUTE
            && !_streamingDisabled;
        if (canStream)
        {
            using Stream s = spec.Content.OpenRead();
            att.PC.SetExternalProperty(PropertyID.PidTagAttachData, PropertyTypeName.PtypBinary,
                s, spec.Content.Length, ct);
        }
        else
        {
            att.PC.SetBytesProperty(PropertyID.PidTagAttachData, spec.Content.ReadAllBytes());
        }
        att.PC.SetInt32Property(PropertyID.PidTagAttachSize, (int)objectSize);

        att.SaveChanges(owner.SubnodeBTree);
        owner.AddAttachment(att);
    }

    // As Outlook 16 stores an object inside the text: the whole compound file in a node of its own, and no file name.
    private static void WriteObject(PSTFile file, AttachmentObject att, Reverse.OriginalFile held, byte[] content)
    {
        att.PC.SetStringProperty(PropertyID.PidTagDisplayName, held.Shown ?? "");
        att.PC.SetInt32Property(PropertyID.PidTagAttachMethod, (int)AttachMethod.Storage);
        att.PC.SetBytesProperty(PropertyID.PidTagAttachTag, Convert.FromHexString("2A864886F714030A030201"));    // the format of an OLE 2 storage
        att.PC.SetInt32Property(PropertyID.PidTagRenderingPosition, held.Position);
        if (!string.IsNullOrEmpty(held.ContentId)) att.PC.SetStringProperty(PropertyID.PidTagAttachContentId, held.ContentId);
        if (held.Hidden) att.PC.SetBooleanProperty(PropertyID.PidTagAttachmentHidden, true);
        if (held.Icon is { } icon) att.PC.SetBytesProperty(PropertyID.PidTagAttachRendering, icon);
        att.PC.SetInt32Property(PropertyID.PidTagAttachSize, 0);
        att.PC.SetInt32Property(PropertyID.PidTagAttachSize, att.PC.GetTotalLengthOfAllProperties() + content.Length);
        att.CreateSubnodeBTreeIfNotExist();
        NodeID node = file.Header.AllocateNextNodeID((NodeTypeName)0x09);
        var data = new DataTree(file);
        data.AppendData(content);
        data.SaveChanges();
        att.SubnodeBTree.InsertSubnodeEntry(node, data, null);
        att.PC.SetObjectProperty(PropertyID.PidTagAttachData, node, content.Length);
    }
}
