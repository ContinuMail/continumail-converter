// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Models;
using PSTFileFormat;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// Writes contacts and mailing lists as Outlook 16 stores them (IPM.Contact and IPM.DistList, MS-OXOCNTC). One writer is
/// for one conversion, because a mailing list points to the contacts that were written before it.
/// </summary>
public class ContactWriter
{
    private const PropertyTypeName ManyNumbers = (PropertyTypeName)0x1003, ManyBinary = (PropertyTypeName)0x1102;
    private const int HomePhone2 = 0x3A2F, BusinessPhone2 = 0x3A1B, OtherPhone = 0x3A1F, HomeFax = 0x3A25, OtherFax = 0x3A23, Suffix = 0x3A05, Prefix = 0x3A45, Language = 0x3A0C, Gender = 0x3A4D,
        Anniversary = 0x3A41, MailingBox = 0x3A2B, MailingAddress = 0x3A15, IconIndex = 0x1080, Children = 0x3A58, CertificatesOfUser = 0x3A70;
    private readonly Dictionary<ContactRecord, (PSTFile File, NodeID Node)> _written = new();
    private readonly Dictionary<ContactGroup, (PSTFile File, NodeID Node)> _groups = new();

    public void WriteContact(PSTFile file, PSTFolder folder, ContactRecord c)
    {
        ContactMessage msg = ContactMessage.CreateNewContact(file, folder.NodeID);
        PropertyContext pc = msg.PC;
        AppointmentWriter.NeverSent(pc);
        void Text(int id, string? value) { if (!string.IsNullOrEmpty(value)) pc.SetStringProperty((PropertyID)id, value); }
        PropertyID Id(int lid) => Named(file, lid);
        void Own(int lid, string? value) { if (!string.IsNullOrEmpty(value)) pc.SetStringProperty(Id(lid), value); }

        string? name = Name(c);
        pc.SetInt32Property((PropertyID)IconIndex, 0x200);
        Text((int)PropertyID.PidTagSubject, name ?? c.CompanyName);
        Text((int)PropertyID.PidTagConversationTopic, MessageObject.TopicOf(name ?? c.CompanyName));        // ScanPST gives an item without it no row in its folder
        Text((int)PropertyID.PidTagDisplayName, name);
        Text(Prefix, c.NamePrefix);
        Text((int)PropertyID.PidTagGivenName, c.GivenName);
        Text((int)PropertyID.PidTagMiddleName, c.MiddleName);
        Text((int)PropertyID.PidTagSurname, c.Surname);
        Text(Suffix, c.NameSuffix);
        Text((int)PropertyID.PidTagNickname, c.Nickname);
        Text((int)PropertyID.PidTagCompanyName, c.CompanyName);
        Text((int)PropertyID.PidTagTitle, c.JobTitle);
        Text((int)PropertyID.PidTagDepartmentName, c.Department);
        Text((int)PropertyID.PidTagProfession, c.Profession);
        Text((int)PropertyID.PidTagBusinessTelephoneNumber, c.BusinessPhone);
        Text(BusinessPhone2, c.BusinessPhone2);
        Text((int)PropertyID.PidTagHomeTelephoneNumber, c.HomePhone);
        Text(HomePhone2, c.HomePhone2);
        Text((int)PropertyID.PidTagMobileTelephoneNumber, c.MobilePhone);
        Text(OtherPhone, c.OtherPhone);
        Text((int)PropertyID.PidTagPagerTelephoneNumber, c.PagerNumber);
        Text((int)PropertyID.PidTagBusinessFaxNumber, c.BusinessFax);
        Text(HomeFax, c.HomeFax);
        Text(OtherFax, c.OtherFax);
        Text((int)PropertyID.PidTagPersonalHomePage, c.PersonalHomePage);
        foreach (var (place, text) in c.Places) if (place < 0x8000) Text(place, text); else Own(place, text);
        if (c.Certificates.Count > 0) pc.SetExternalProperty((PropertyID)CertificatesOfUser, ManyBinary, Serialize(c.Certificates.Select((k, i) => CertificateValue(k, i == 0)).ToList()));
        if (c.Children.Count > 0) pc.SetMultiStringProperty((PropertyID)Children, c.Children);
        // Outlook keeps the page of the work in two places, and shows the second one.
        Text((int)PropertyID.PidTagBusinessHomePage, c.Webpage);
        Own(0x802B, c.Webpage);
        Own(0x8062, c.InstantMessaging);
        Text(Language, c.Language);
        if (c.Gender is { } gender) pc.SetInt16Property((PropertyID)Gender, gender);
        Text((int)PropertyID.PidTagBody, c.Notes);

        // The list of contacts shows and sorts by this. It is the name that Thunderbird shows.
        string? fileAs = ListedName(c);
        Own(0x8005, fileAs);
        if (fileAs is not null) pc.SetInt32Property(Id(0x8006), name is null && fileAs == c.CompanyName ? (int)PropertyID.PidTagCompanyName : -1);   // -1 is a text of its own. With the number of the name, the box "File as" stays empty.

        // Outlook wants midnight of this computer, and has the plain day in a second place.
        if (c.Birthday is { } born) { pc.SetDateTimeProperty(PropertyID.PidTagBirthday, Midnight(born)); pc.SetDateTimeProperty(Id(0x80DE), Day(born)); }
        if (c.Anniversary is { } wed) { pc.SetDateTimeProperty((PropertyID)Anniversary, Midnight(wed)); pc.SetDateTimeProperty(Id(0x80DF), Day(wed)); }

        WriteAddresses(c, Text, Own);
        if ((c.BusinessAddress is not null ? 2 : c.HomeAddress is not null ? 1 : c.OtherAddress is not null ? 3 : 0) is > 0 and int mailing) pc.SetInt32Property(Id(0x8022), mailing);
        WriteEmails(pc, c.Emails, Own, Id);
        for (int i = 0; i < 4; i++) Own(0x804F + i, c.Custom[i]);
        if (c.Categories.Count > 0) pc.SetMultiStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, "Keywords"), c.Categories);
        UserFieldWriter.Write(file, pc, c.UserFields);

        WriteUid(file, pc, c.Uid);

        if (c.Photo is { Bytes.Length: > 0 } photo) WriteContactPhoto(file, msg, photo);
        foreach (AttachmentSpec own in c.FilesOfOutlook) new AttachmentWriter().Write(file, msg, own);
        WriteAgain(file, pc, c.OfOutlook);

        msg.SourceModified = c.ModifiedUtc is { Year: >= 1601 } ? c.ModifiedUtc : null;
        msg.SaveChanges();
        folder.AddMessage(msg);
        _written[c] = (file, msg.NodeID);
    }

    // The values that Outlook had before, in place of what the card alone gives.
    private static void WriteAgain(PSTFile file, PropertyContext pc, List<MeetingValue> values)
    {
        foreach (MeetingValue value in values)
            if (value is { Id: 0x8540, Name: null, Type: PropertyTypeName.PtypBinary }) UserFieldWriter.Add(file, pc, value.Data);
            else value.Write(file, pc);
    }

    internal const string UidName = "ContinuMailUid";

    /// <summary>For the way back. Thunderbird itself makes only short ones.</summary>
    internal static bool IsUid(string? uid) => !string.IsNullOrWhiteSpace(uid) && uid.Length <= 255 && !uid.Any(ch => char.IsControl(ch) || char.IsSurrogate(ch));
    private static void WriteUid(PSTFile file, PropertyContext pc, string? uid)
    {
        if (IsUid(uid)) pc.SetStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, UidName), uid);
    }

    /// <summary>The name that is shown, or the parts of the name. Nothing is made up when there is neither.</summary>
    internal static string? Name(ContactRecord c)
    {
        if (!string.IsNullOrWhiteSpace(c.DisplayName)) return c.DisplayName;
        string parts = string.Join(' ', new[] { c.NamePrefix, c.GivenName, c.MiddleName, c.Surname, c.NameSuffix }.Where(p => !string.IsNullOrWhiteSpace(p)));
        return parts.Length > 0 ? parts : null;
    }

    /// <summary>What stands for the contact in a list: its name, or the first other value that says who it is.</summary>
    internal static string? ListedName(ContactRecord c) =>
        new[] { Name(c), c.Nickname, c.CompanyName, c.Emails.FirstOrDefault(), c.MobilePhone, c.HomePhone, c.BusinessPhone, c.OtherPhone, c.PagerNumber, c.BusinessFax, c.HomeFax, c.OtherFax, c.InstantMessaging, c.Webpage, c.PersonalHomePage }
            .Concat(PlacesThatName.Select(p => c.Places.GetValueOrDefault(p)))
            .FirstOrDefault(v => !string.IsNullOrEmpty(v));

    // The phones: car, ISDN, company, assistant, callback, radio and for the deaf.
    private static readonly int[] PlacesThatName = { 0x3A1E, 0x3A2D, 0x3A57, 0x3A2E, 0x3A02, 0x3A1D, 0x3A4B };

    private static DateTime Day(DateTimeOffset d) => new(d.Year, d.Month, d.Day, 0, 0, 0, DateTimeKind.Utc);
    private static DateTime Midnight(DateTimeOffset d) => Reverse.FollowUpReturn.MidnightOf(Day(d)) is var local && PstDates.Fits(local) ? local : Day(d);

    private static void WriteAddresses(ContactRecord c, Action<int, string?> text, Action<int, string?> own)
    {
        // The flat stands above the street, because Outlook has no field for it.
        static string Street(PostalAddress a) => PostalAddress.Lines(a.Extended, a.Street);
        if (c.HomeAddress is { } home)
        {
            text(0x3A5D, Street(home)); text(0x3A59, home.City); text(0x3A5C, home.State); text(0x3A5B, home.PostalCode); text(0x3A5A, home.Country); text(0x3A5E, home.PoBox);
            own(0x801A, home.ToString());
        }
        if (c.OtherAddress is { } other)
        {
            text(0x3A63, Street(other)); text(0x3A5F, other.City); text(0x3A62, other.State); text(0x3A61, other.PostalCode); text(0x3A60, other.Country); text(0x3A64, other.PoBox);
            own(0x801C, other.ToString());
        }
        if (c.BusinessAddress is { } work)
        {
            own(0x8045, Street(work)); own(0x8046, work.City); own(0x8047, work.State); own(0x8048, work.PostalCode); own(0x8049, work.Country); own(0x804A, work.PoBox);
            own(0x801B, work.ToString());
        }
        // Outlook makes the first address the one for letters, and keeps a copy of it.
        if ((c.BusinessAddress ?? c.HomeAddress ?? c.OtherAddress) is { } mail)
        {
            text(0x3A29, Street(mail)); text(0x3A27, mail.City); text(0x3A28, mail.State); text(0x3A2A, mail.PostalCode); text(0x3A26, mail.Country); text(MailingBox, mail.PoBox);
            text(MailingAddress, mail.ToString());
        }
    }

    private static void WriteEmails(PropertyContext pc, List<string> emails, Action<int, string?> own, Func<int, PropertyID> id)
    {
        int count = Math.Min(emails.Count, 3);
        if (count == 0) return;
        for (int i = 0; i < count; i++)
        {
            int block = 0x8080 + i * 0x10;
            own(block, emails[i]); own(block + 2, "SMTP"); own(block + 3, emails[i]); own(block + 4, emails[i]);
            pc.SetBytesProperty(id(block + 5), ReplyRecipientEntries.BuildOneOffEntryId(emails[i], emails[i]));
        }
        // Without these two, the address book of Outlook does not list the contact.
        pc.SetExternalProperty(id(0x8028), ManyNumbers, Enumerable.Range(0, count).SelectMany(BitConverter.GetBytes).ToArray());
        pc.SetInt32Property(id(0x8029), (1 << count) - 1);
    }

    /// <summary>Takes the place of a group that is written later in this file, so that other groups can name it.</summary>
    internal void Reserve(PSTFile file, ContactGroup group) => _groups[group] = (file, file.Header.AllocateNextNodeID(NodeTypeName.NID_TYPE_NORMAL_MESSAGE));
    /// <summary>Whether another group of this file can name it.</summary>
    internal bool IsIn(PSTFile file, ContactGroup group) => _groups.TryGetValue(group, out var there) && ReferenceEquals(there.File, file);

    /// <summary>The address of a group in a group, as Outlook has it beside the link.</summary>
    internal const string GroupType = "UNKNOWN", GroupAddress = "Unknown";

    /// <summary>A mailing list. A member points to its contact, and carries the name and address for the case that the contact is not there.</summary>
    public void WriteGroup(PSTFile file, PSTFolder folder, ContactGroup group)
    {
        if (!IsIn(file, group)) Reserve(file, group);
        ContactMessage msg = ContactMessage.CreateNewContact(file, folder.NodeID, _groups[group].Node);
        PropertyContext pc = msg.PC;
        AppointmentWriter.NeverSent(pc);
        pc.SetStringProperty(PropertyID.PidTagMessageClass, "IPM.DistList");
        pc.SetInt32Property((PropertyID)IconIndex, 0x202);
        pc.SetStringProperty(PropertyID.PidTagSubject, group.Name);
        pc.SetStringProperty(PropertyID.PidTagConversationTopic, MessageObject.TopicOf(group.Name));
        pc.SetStringProperty(PropertyID.PidTagDisplayName, group.Name);
        pc.SetStringProperty(Named(file, 0x8005), group.Name);
        pc.SetInt32Property(Named(file, 0x8006), -1);
        pc.SetStringProperty(Named(file, 0x8053), group.Name);
        if (!string.IsNullOrEmpty(group.Description)) pc.SetStringProperty(PropertyID.PidTagBody, group.Description);

        byte[]? store = PSTNode.GetPSTNode(file, new NodeID(0x21)).PC.GetBytesProperty(PropertyID.PidTagRecordKey);
        var members = new List<byte[]>();
        var addresses = new List<byte[]>();
        var fields = new List<UserField>();
        if (!string.IsNullOrEmpty(group.Nickname)) fields.Add(new("Nickname", group.Nickname));
        foreach (ContactRecord member in group.Members)
        {
            if (member.Inner is { } inner)
            {
                // The type says a group, and as for each entry that is no contact the next bits are 3.
                if (store is null || !IsIn(file, inner)) throw new InvalidOperationException("A group in a group is not in this PST.");
                addresses.Add(ReplyRecipientEntries.BuildOneOffEntryId(GroupName(inner), GroupAddress, GroupType));
                members.Add(Wrap(0xB4, new byte[4].Concat(store).Concat(BitConverter.GetBytes(_groups[inner].Node.Value)).ToArray()));
                continue;
            }
            // Outlook 16 lists a member that has only a name, and opens its contact.
            if (IsNameless(member)) { fields.Add(new("Member without address", "")); continue; }
            byte[] address = ReplyRecipientEntries.BuildOneOffEntryId(MemberName(member), member.Emails.FirstOrDefault() ?? "");
            addresses.Add(address);
            // MS-OXOCNTC 2.2.2.2.1.1: a contact with its first address, or a plain address. Outlook sets the highest bit in both.
            members.Add(store is not null && _written.TryGetValue(member, out var there) && ReferenceEquals(there.File, file)
                ? Wrap(0xC3, new byte[4].Concat(store).Concat(BitConverter.GetBytes(there.Node.Value)).ToArray())
                : Wrap(0xB5, address));
        }
        if (members.Count > 0)
        {
            pc.SetExternalProperty(Named(file, 0x8055), ManyBinary, Serialize(members));
            pc.SetExternalProperty(Named(file, 0x8054), ManyBinary, Serialize(addresses));
            pc.SetInt32Property(Named(file, 0x804C), Checksum(members));
        }
        UserFieldWriter.Write(file, pc, UserFieldWriter.Join([.. fields, .. group.UserFields]));
        WriteUid(file, pc, group.Uid);
        WriteAgain(file, pc, group.OfOutlook);
        msg.SaveChanges();
        folder.AddMessage(msg);
    }

    /// <summary>The name that the group has in the PST. The export can have changed it for Thunderbird, and then its own one comes back.</summary>
    internal static string GroupName(ContactGroup group) =>
        group.OfOutlook.Find(v => v is { Type: PropertyTypeName.PtypString, Id: 0x3001, Name: null } && v.Set == Guid.Empty) is { } own ? Encoding.Unicode.GetString(own.Data).TrimEnd('\0') : group.Name;

    internal static string MemberName(ContactRecord member) => Name(member) ?? member.Emails.FirstOrDefault() ?? ListedName(member) ?? "";
    /// <summary>A member of which nothing can be shown.</summary>
    internal static bool IsNameless(ContactRecord member) => member.Emails.Count == 0 && string.IsNullOrWhiteSpace(ListedName(member));

    /// <summary>MS-OXOABK 2.2.4.36: settings of a tag, a length and data. Outlook 16 listed a contact's certificate from version 1, encoding 1, default and the certificate for encryption.</summary>
    internal static byte[] CertificateValue(byte[] certificate, bool isDefault)
    {
        static byte[] Setting(ushort tag, byte[] data) => BitConverter.GetBytes(tag).Concat(BitConverter.GetBytes((ushort)(data.Length + 4))).Concat(data).ToArray();
        byte[] one = { 1, 0, 0, 0 };
        return Setting(1, one).Concat(Setting(6, one)).Concat(isDefault ? Setting(0x20, one) : Array.Empty<byte>()).Concat(Setting(3, certificate)).ToArray();
    }

    private static readonly byte[] WrappedUid = Convert.FromHexString("C091ADD3519DCF11A4A900AA0047FAA4");
    private static byte[] Wrap(byte kind, byte[] entry) => new byte[4].Concat(WrappedUid).Append(kind).Concat(entry).ToArray();

    private static byte[] Serialize(List<byte[]> values)
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write(values.Count);
        int offset = 4 + 4 * values.Count;
        foreach (byte[] value in values) { w.Write(offset); offset += value.Length; }
        foreach (byte[] value in values) w.Write(value);
        return stream.ToArray();
    }

    /// <summary>CRC-32 over all members that starts with 0 and is not inverted. Outlook uses the plain addresses if it does not fit.</summary>
    internal static int Checksum(IEnumerable<byte[]> members)
    {
        uint crc = 0;
        foreach (byte b in members.SelectMany(m => m))
        {
            crc ^= b;
            for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320 : 0);
        }
        return (int)crc;
    }

    private static void WriteContactPhoto(PSTFile file, ContactMessage msg, ContactPhoto photo)
    {
        var (extension, mime) = KindOf(photo);
        new AttachmentWriter().Write(file, msg, new AttachmentSpec("ContactPicture" + extension, mime, AttachmentContent.FromBytes(photo.Bytes), IsContactPhoto: true));
        msg.PC.SetBooleanProperty(Named(file, 0x8015), true); // PidLidHasPicture
    }

    // The first bytes say what a picture is. Some programs write a wrong type.
    internal static (string Extension, string Mime) KindOf(ContactPhoto photo)
    {
        ReadOnlySpan<byte> b = photo.Bytes;
        if (b.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47 })) return (".png", "image/png");
        if (b.StartsWith(new byte[] { 0xFF, 0xD8 })) return (".jpg", "image/jpeg");
        if (b.StartsWith("GIF8"u8)) return (".gif", "image/gif");
        if (b.StartsWith("RIFF"u8)) return (".webp", "image/webp");
        return photo.MediaType.Trim().ToLowerInvariant() switch
        {
            "image/png" => (".png", "image/png"), "image/gif" => (".gif", "image/gif"), "image/bmp" => (".bmp", "image/bmp"), "image/tiff" => (".tiff", "image/tiff"),
            "image/svg+xml" => (".svg", "image/svg+xml"), "image/webp" => (".webp", "image/webp"), _ => (".jpg", string.IsNullOrWhiteSpace(photo.MediaType) ? "image/jpeg" : photo.MediaType),
        };
    }

    private static PropertyID Named(PSTFile file, int lid) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)lid, PropertySetGuid.PSETID_Address));
}
