// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
// Writes one synthetic PST with candidate structures. Usage: native-probe <out.pst> <signed-entity.eml>
// Known limit: attached messages are also left as ordinary items in the store, so ScanPST reports
// reference counts and sizes for this file. Use it to see what Outlook accepts, not as a fixture.
using System.Text;
using PSTFileFormat;

string path = args[0];
PSTFile.CreateEmptyStore(path);
var file = new PSTFile(path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
file.BeginSavingChanges();
PSTFolder folder = file.TopOfPersonalFolders.CreateChildFolder("Probe", FolderItemTypeName.Note);
DateTime sent = new(2024, 5, 1, 9, 0, 0, DateTimeKind.Utc);
var common = new Guid("00062008-0000-0000-C000-000000000046");
var appointment = new Guid("00062002-0000-0000-C000-000000000046");
var meeting = new Guid("6ED8DA90-450B-101B-98DA-00AA003F1305");

Note New(string subject, bool recipient = true, bool date = true, string cls = "IPM.Note", string? body = "probe body")
{
    Note n = Note.CreateNewNote(file, folder.NodeID);
    n.Subject = subject;
    n.PC.SetStringProperty(PropertyID.PidTagMessageClass, cls);
    n.InternetCodepage = 65001;
    n.SenderName = "Anna Author"; n.SenderAddressType = "SMTP"; n.SenderEmailAddress = "anna@example.com";
    n.SentRepresentingName = "Anna Author"; n.SentRepresentingAddressType = "SMTP"; n.SentRepresentingEmailAddress = "anna@example.com";
    if (body is not null) n.Body = body;
    // Note.CreateNewNote fills in the current time; a message without a date must have none.
    if (date) { n.ClientSubmitTime = sent; n.MessageDeliveryTime = sent; }
    else { n.PC.RemoveProperty((PropertyID)0x0039); n.PC.RemoveProperty((PropertyID)0x0E06); }
    n.PC.SetInt32Property(PropertyID.PidTagMessageFlags, 1);
    if (recipient) n.AddRecipient(new MessageRecipient("Bob", "bob@example.com", false));
    return n;
}
void Add(Note n) { n.SaveChanges(); folder.AddMessage(n); }
PropertyID Named(PropertyLongID id, Guid set) => file.NameToIDMap.ObtainIDFromName(new PropertyName(id, set));
void Attach(Note n, string name, string mime, byte[] data)
{
    n.CreateSubnodeBTreeIfNotExist();
    var a = AttachmentObject.CreateNewAttachmentObject(file, n.SubnodeBTree);
    a.PC.SetStringProperty(PropertyID.PidTagAttachLongFilename, name);
    a.PC.SetStringProperty(PropertyID.PidTagAttachFilename, name);
    a.PC.SetStringProperty(PropertyID.PidTagDisplayName, name);
    a.PC.SetStringProperty(PropertyID.PidTagAttachMimeTag, mime);
    a.PC.SetInt32Property(PropertyID.PidTagAttachMethod, (int)AttachMethod.ByValue);
    a.PC.SetInt32Property(PropertyID.PidTagRenderingPosition, -1);
    a.PC.SetInt32Property(PropertyID.PidTagAttachSize, 0);
    int size = a.PC.GetTotalLengthOfAllProperties() + data.Length;
    a.PC.SetBytesProperty(PropertyID.PidTagAttachData, data);
    a.PC.SetInt32Property(PropertyID.PidTagAttachSize, size);
    a.SaveChanges(n.SubnodeBTree);
    n.AddAttachment(a);
}
void Embed(Note outer, Note inner)
{
    inner.SaveChanges();
    outer.CreateSubnodeBTreeIfNotExist();
    var a = AttachmentObject.CreateNewAttachmentObject(file, outer.SubnodeBTree);
    a.PC.SetStringProperty(PropertyID.PidTagDisplayName, inner.PC.GetStringProperty(PropertyID.PidTagConversationTopic) ?? "message");
    a.PC.SetInt32Property(PropertyID.PidTagAttachMethod, (int)AttachMethod.EmbeddedMessage);
    a.PC.SetInt32Property(PropertyID.PidTagRenderingPosition, -1);
    a.CreateSubnodeBTreeIfNotExist();
    NodeID id = file.Header.AllocateNextNodeID(NodeTypeName.NID_TYPE_NORMAL_MESSAGE);
    a.SubnodeBTree.InsertSubnodeEntry(id, inner.DataTree, inner.SubnodeBTree);
    int size = inner.DataTree.TotalDataLength;
    a.PC.SetInt32Property(PropertyID.PidTagAttachSize, 0);
    a.PC.SetInt32Property(PropertyID.PidTagAttachSize, a.PC.GetTotalLengthOfAllProperties() + size);
    a.PC.SetObjectProperty(PropertyID.PidTagAttachData, id, size);
    a.SaveChanges(outer.SubnodeBTree);
    outer.AddAttachment(a);
}

Add(New("control"));
{ Note inner = New("inner mail"); Attach(inner, "inner.txt", "text/plain", "inner file"u8.ToArray()); Note n = New("embedded"); Embed(n, inner); Add(n); }
{ Note a = New("level 3"), b = New("level 2"), n = New("embedded nested"); Embed(b, a); Embed(n, b); Add(n); }
{ Note n = New("empty html", body: ""); n.PC.SetBytesProperty(PropertyID.PidTagHtml, []); n.PC.SetInt32Property(PropertyID.PidTagNativeBody, 3); Add(n); }
{ Note n = New("on behalf"); n.SentRepresentingName = "The Boss"; n.SentRepresentingEmailAddress = "boss@example.com"; Add(n); }
Add(New("no date", date: false));
{ Note n = New("verb without time"); n.PC.SetInt32Property(PropertyID.PidTagLastVerbExecuted, 102); Add(n); }
{ Note n = New("draft", date: false); n.PC.SetInt32Property(PropertyID.PidTagMessageFlags, 1 | 8); Add(n); }
{ Note n = New("flag only"); n.PC.SetInt32Property(PropertyID.PidTagFlagStatus, 2); Add(n); }
{ Note n = New("star property"); n.PC.SetInt32Property((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, "ContinuMailStar"), 1); Add(n); }
Add(New("no recipient, no table", recipient: false));
{ Note n = New("no recipient, table", recipient: false); n.CreateRecipientsTableIfNotExist(); Add(n); }
{
    Note n = New("Undeliverable: Offer", cls: "REPORT.IPM.Note.NDR", body: null);
    n.PC.SetStringProperty((PropertyID)0x1001, "The address was not found");
    Embed(n, New("Offer")); Add(n);
}
{
    Note n = New("Planning", cls: "IPM.Schedule.Meeting.Request");
    n.PC.SetDateTimeProperty(Named((PropertyLongID)0x820D, appointment), sent.AddDays(7));
    n.PC.SetDateTimeProperty(Named((PropertyLongID)0x820E, appointment), sent.AddDays(7).AddHours(1));
    n.PC.SetStringProperty(Named((PropertyLongID)0x8208, appointment), "Room 5");
    byte[] goid = [.. Convert.FromHexString("040000008200E00074C5B7101A82E00800000000000000000000000000000000000000001000000000112233445566778899AABBCCDDEEFF")];
    n.PC.SetBytesProperty(Named((PropertyLongID)0x0003, meeting), goid);
    n.PC.SetBytesProperty(Named((PropertyLongID)0x0023, meeting), goid);
    Add(n);
}
{ Note n = New("signed", cls: "IPM.Note.SMIME.MultipartSigned", body: null); Attach(n, "smime.p7m", "multipart/signed", File.ReadAllBytes(args[1])); Add(n); }
folder.SaveChanges();
file.EndSavingChanges();
file.CloseFile();
Console.WriteLine($"wrote {folder.MessageCount} items");
