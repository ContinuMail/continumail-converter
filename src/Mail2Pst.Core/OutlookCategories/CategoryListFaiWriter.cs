// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using PSTFileFormat;

namespace Mail2Pst.Core.OutlookCategories;

/// <summary>
/// Writes the Outlook master category list into a PST's Calendar folder as the
/// <c>IPM.Configuration.CategoryList</c> associated (FAI) message, carrying the master-list XML in
/// <c>PidTagRoamingXmlStream</c> (MS-OXOCFG §2.2.5.1.1). Classic Outlook reads the list of any PST whose top
/// folder names its calendar (PidTagIpmAppointmentEntryId, MS-OXOSFLD 2.2.3), also of one that is only added to a
/// profile. Without that it uses the list of the primary store. Idempotent: a second stamp updates the existing
/// FAI's stream rather than appending a duplicate.
/// </summary>
public static class CategoryListFaiWriter
{
    public const string CategoryListMessageClass = "IPM.Configuration.CategoryList";

    // Outlook locates the config message by subject; PidTagSubject is derived from prefix + normalized
    // subject, so set the normalized subject (0x0E1D) too. 0x0E1D is not in the vendored enum — cast.
    private const PropertyID PidTagNormalizedSubject = (PropertyID)0x0E1D;

    /// <summary>PidTagIpmAppointmentEntryId of the top folder.</summary>
    internal const PropertyID CalendarOfStore = (PropertyID)0x36D0;

    internal static byte[] EntryId(PSTFile file, PSTFolder folder) =>
        [0, 0, 0, 0, .. PSTNode.GetPSTNode(file, new NodeID(0x21)).PC.GetBytesProperty(PropertyID.PidTagRecordKey), .. BitConverter.GetBytes(folder.NodeID.Value)];

    /// <summary>Upsert the CategoryList FAI carrying <paramref name="xmlBytes"/> into
    /// <paramref name="calendarFolder"/>'s associated contents table. Caller owns the open/save
    /// lifecycle (must be inside BeginSavingChanges).</summary>
    public static void Stamp(PSTFile file, PSTFolder calendarFolder, byte[] xmlBytes, string? originalColours = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(calendarFolder);
        ArgumentNullException.ThrowIfNull(xmlBytes);

        PSTFolder root = file.RootFolder;
        root.PC.SetBytesProperty(CalendarOfStore, EntryId(file, calendarFolder));
        root.SaveChanges();

        // Upsert: if a CategoryList FAI already exists (matched by BOTH class and subject — Outlook
        // locates it by subject, so a message with the class but a different subject is not ours),
        // update its stream + mod-time in place rather than appending a duplicate.
        for (int i = 0; i < calendarFolder.AssociatedMessageCount; i++)
        {
            MessageObject existing = calendarFolder.GetAssociatedMessage(i);
            if (existing is not null
                && string.Equals(existing.PC.GetStringProperty(PropertyID.PidTagMessageClass),
                       CategoryListMessageClass, StringComparison.OrdinalIgnoreCase)
                && string.Equals(existing.PC.GetStringProperty(PropertyID.PidTagSubject),
                       CategoryListMessageClass, StringComparison.OrdinalIgnoreCase))
            {
                existing.PC.SetBytesProperty(PropertyID.PidTagRoamingXmlStream, xmlBytes);
                existing.PC.SetDateTimeProperty(PropertyID.PidTagLastModificationTime, DateTime.UtcNow);
                if (originalColours is not null || PropertyNameToIDMap.ResolveStringNamedProperty(file, 2, OriginalColours.PropertyName) is not null)
                {
                    var id = (PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, OriginalColours.PropertyName);
                    if (originalColours is not null) existing.PC.SetStringProperty(id, originalColours);
                    else if (existing.PC.GetRecordByPropertyID(id) is not null) existing.PC.RemoveProperty(id);     // they were for the old list
                }
                existing.SaveChanges();
                return;
            }
        }

        // Insert: create a fresh config message. CreateNewAssociatedMessage seeds the required PC
        // properties (flags/status/creation+mod time/search key) and allocates the node with
        // NID_TYPE_ASSOC_MESSAGE — scanpst rejects a NORMAL_MESSAGE nid in an associated contents
        // table ("bad RowID" + orphan recovery). We override class/subject/stream. The
        // MSGFLAG_ASSOCIATED flag is guaranteed by AddAssociatedMessage, so we do not set it here.
        MessageObject fai = MessageObject.CreateNewAssociatedMessage(file, FolderItemTypeName.Note, calendarFolder.NodeID);
        fai.PC.SetStringProperty(PropertyID.PidTagMessageClass, CategoryListMessageClass);
        fai.PC.SetStringProperty(PropertyID.PidTagSubject, CategoryListMessageClass);
        fai.PC.SetStringProperty(PidTagNormalizedSubject, CategoryListMessageClass);
        fai.PC.SetBytesProperty(PropertyID.PidTagRoamingXmlStream, xmlBytes);
        if (originalColours is not null)
            fai.PC.SetStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, OriginalColours.PropertyName), originalColours);
        fai.SaveChanges();

        calendarFolder.AddAssociatedMessage(fai);
    }
}
