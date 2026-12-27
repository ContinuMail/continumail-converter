/* Copyright (C) 2012-2016 ROM Knowledgeware. All rights reserved.
 * 
 * You can redistribute this program and/or modify it under the terms of
 * the GNU Lesser Public License as published by the Free Software Foundation,
 * either version 3 of the License, or (at your option) any later version.
 * 
 * Maintainer: Tal Aloni <tal@kmrom.com>
 */
using System;
using System.Collections.Generic;
using System.Text;

namespace PSTFileFormat
{
    public class AttachmentObject : Subnode
    {
        public AttachmentObject(Subnode subnode)
            : base(subnode.File, subnode.SubnodeID, subnode.DataTree, subnode.SubnodeBTree)
        {
        }

        public Subnode AttachedNode
        {
            get
            {
                PropertyContext pc = this.PC;
                if (pc != null)
                {
                    Subnode subnode = pc.GetObjectProperty(PropertyID.PidTagAttachData);
                    return subnode;
                }
                return null;
            }
        }

        public void StoreModifiedInstance(ModifiedAppointmentInstance modifiedInstance, TimeZoneInfo timezone)
        {
            PC.SetDateTimeProperty(PropertyID.PidTagExceptionReplaceTime, modifiedInstance.ExceptionReplaceTime); // [ContinuMail 2026] was the new start
            PC.SetDateTimeProperty(PropertyID.PidTagExceptionStartTime, modifiedInstance.GetStartDTZone(timezone));
            PC.SetDateTimeProperty(PropertyID.PidTagExceptionEndTime, modifiedInstance.GetEndDTZone(timezone));
            // ContinuMail modification: always use the sub-object's on-disk size, regardless of
            // WriterCompatibilityMode. scanpst recomputes exactly this for the PtypObject record
            // and PidTagAttachSize; the upstream pre-Outlook2007SP2 formula undercounts, yielding
            // "sub-object with invalid size" + "missing or invalid PR_ATTACH_SIZE" (RepairRequired).
            // Valid here because modifiedInstance.SaveChanges (which flushes the PC) always runs
            // before StoreModifiedInstance. Guarded by ExceptionInstanceSizeFidelityTests.
            int dataSize = modifiedInstance.DataTree.TotalDataLength;
            // The length must include the message size as well, so we add it as placeholder
            PC.SetInt32Property(PropertyID.PidTagAttachSize, 0);
            int attachmentSize = this.PC.GetTotalLengthOfAllProperties() + dataSize;

            PC.SetObjectProperty(PropertyID.PidTagAttachData, modifiedInstance.SubnodeID, dataSize);
            PC.SetInt32Property(PropertyID.PidTagAttachSize, attachmentSize);
        }

        /// <summary>[ContinuMail 2026] The message in this attachment. Save it, and then the attachment.</summary>
        public Note OpenMessage()
        {
            Subnode node = AttachedNode;
            Note mail = new Note(new PSTNode(File, node.SubnodeID, node.DataTree, node.SubnodeBTree));
            mail.Holder = SubnodeBTree;
            return mail;
        }

        /// <summary>[ContinuMail 2026] The same, or null when this holds no message.</summary>
        public MessageObject OpenMailNode()
        {
            if (PC?.GetInt32Property(PropertyID.PidTagAttachMethod) != (int)AttachMethod.EmbeddedMessage) return null;
            Subnode node = AttachedNode;
            return node?.PC == null ? null : OpenMessage();
        }

        /// <summary>[ContinuMail 2026] Makes this the attachment of a message that was saved. Its size is the one that the message has itself.</summary>
        public void StoreMessage(MessageObject message)
        {
            int size = message.PC.GetInt32Property(PropertyID.PidTagMessageSize) ?? 0;
            PC.SetInt32Property(PropertyID.PidTagAttachMethod, (int)AttachMethod.EmbeddedMessage);
            PC.SetInt32Property(PropertyID.PidTagAttachSize, 0);
            PC.SetInt32Property(PropertyID.PidTagAttachSize, checked(PC.GetTotalLengthOfAllProperties() + size));
            PC.SetObjectProperty(PropertyID.PidTagAttachData, message.NodeID, size);
        }

        public static AttachmentObject CreateNewAttachmentObject(PSTFile file, SubnodeBTree subnodeBTree)
        {
            PropertyContext pc = PropertyContext.CreateNewPropertyContext(file);
            pc.SaveChanges();

            NodeID pcNodeID = file.Header.AllocateNextNodeID(NodeTypeName.NID_TYPE_ATTACHMENT);
            subnodeBTree.InsertSubnodeEntry(pcNodeID, pc.DataTree, pc.SubnodeBTree);

            Subnode subnode = new Subnode(file, pcNodeID, pc.DataTree, pc.SubnodeBTree);
            return new AttachmentObject(subnode);
        }

        public static AttachmentObject CreateNewExceptionAttachmentObject(PSTFile file, SubnodeBTree subnodeBTree)
        {
            AttachmentObject attachment = CreateNewAttachmentObject(file, subnodeBTree);
            attachment.PC.SetStringProperty(PropertyID.PidTagDisplayName, "Untitled");
            attachment.PC.SetStringProperty(PropertyID.PidTagAttachEncoding, String.Empty);
            //attachment.PC.SetBytesProperty(PropertyID.PidTagAttachRendering, AppointmentAttachRendering);

            attachment.PC.SetInt32Property(PropertyID.PidTagAttachMethod, (int)AttachMethod.EmbeddedMessage);
            attachment.PC.SetInt32Property(PropertyID.PidTagAttachFlags, 0);
            attachment.PC.SetInt32Property(PropertyID.PidTagAttachmentFlags, (int)AttachmentFlags.afException);
            attachment.PC.SetInt32Property(PropertyID.PidTagAttachmentLinkId, 0);
            attachment.PC.SetInt32Property(PropertyID.PidTagRenderingPosition, -1);

            attachment.PC.SetBooleanProperty(PropertyID.PidTagAttachmentHidden, true);
            attachment.PC.SetBooleanProperty(PropertyID.PidTagAttachmentContactPhoto, false);

            attachment.CreateSubnodeBTreeIfNotExist();

            return attachment;
        }
    }
}
