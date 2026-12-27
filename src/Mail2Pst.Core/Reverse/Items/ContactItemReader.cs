// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Writing;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>
/// Reads the contacts and contact groups of one folder (MS-OXOCNTC). A damaged item costs only itself. Every stored value is
/// in the card, follows from other values, or is counted by its kind (<see cref="ContactAccount"/>).
/// </summary>
public static class ContactItemReader
{
    /// <summary>Contacts come first, then groups, and then the cards that only the groups need.</summary>
    public static IEnumerable<ExportedContact> Read(PSTFile file, PSTFolder folder, Action<string, string, IssueOrigin, int> report) =>
        Read(file, folder, report, null, new HashSet<string>(StringComparer.Ordinal));

    /// <param name="directory">The addresses of people in Exchange. Null when nothing is known about them.</param>
    /// <param name="uids">Those in use. Give the same set for all folders of an export.</param>
    /// <param name="mostFiles">Bytes in the files of one contact.</param>
    /// <param name="groupsOfAll">Those of all folders of the export. Null when this folder is all of it.</param>
    /// <param name="inNotes">Whether values that Thunderbird does not show become lines at the end of the note.</param>
    internal static List<ExportedContact> Read(PSTFile file, PSTFolder folder, Action<string, string, IssueOrigin, int> report, Lazy<DirectoryAddresses>? directory, ISet<string> uids, IReadOnlySet<int>? rows = null, long mostFiles = MostFiles, GroupIndex? groupsOfAll = null, bool inNotes = false)
    {
        var context = new Context(file, folder, directory ?? new(() => new DirectoryAddresses()), new Tally(report), groupsOfAll ?? new(file, [(folder, rows)], directory)) { MostFiles = mostFiles, InNotes = inNotes };
        var items = new List<ExportedContact>();
        var groups = new List<(uint Node, MessageObject Item)>();
        int count;
        try { count = folder.MessageCountDirect(); }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { Failed(ex, "folder-unreadable", "The list of the contacts could not be read."); return items; }
        for (int i = 0; i < count; i++)
        {
            if (rows?.Contains(i) == false) continue;
            context.Tally.Next();
            try
            {
                MessageObject item = folder.GetMessage(i);
                StoredText.Prepare(item, folder);
                string kind = item.PC.GetStringProperty(PropertyID.PidTagMessageClass) ?? "";
                if (IsGroupClass(kind)) groups.Add((item.NodeID.Value, item));
                else if (Is(kind, "IPM.Contact")) items.Add(Contact(item, i, kind, context, uids));
                else context.Tally.Add("item-class-unsupported", "item(s) of another kind in a folder for contacts were left out");
            }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { Failed(ex, "contact-unreadable", $"Item {i + 1} of a folder for contacts could not be read ({ex.GetType().Name})."); }
        }
        items.AddRange(new ContactGroupReader(context, items, uids).Read(groups, Failed));
        context.Tally.Finish();
        return items;

        void Failed(Exception ex, string code, string message)
        {
            bool damaged = ex is InvalidChecksumException;
            report(damaged ? code + "-checksum" : code, message, damaged ? IssueOrigin.Source : IssueOrigin.Converter, 1);
        }
    }

    /// <summary>Contacts and groups, also with a form of their own.</summary>
    internal static bool IsContactClass(string kind) => Is(kind, "IPM.Contact") || IsGroupClass(kind);
    internal static bool IsGroupClass(string kind) => Is(kind, "IPM.DistList");
    private static bool Is(string kind, string of) => kind.Equals(of, StringComparison.OrdinalIgnoreCase) || kind.StartsWith(of + ".", StringComparison.OrdinalIgnoreCase);
    private static int MessageCountDirect(this PSTFolder folder) => folder.GetContentsTable()?.RowCount ?? 0;

    /// <param name="Store">The key of the PST. A member of a group names it.</param>
    internal sealed record Context(PSTFile File, PSTFolder Folder, Lazy<DirectoryAddresses> Directory, Tally Tally, GroupIndex Groups)
    {
        public long MostFiles { get; init; }
        /// <summary>Values that Thunderbird does not show become lines of the note.</summary>
        public bool InNotes { get; init; }
        public Dictionary<ushort, string> Names { get; } = ContactValues.Names(File);
        public byte[]? Store { get; } = KeyOf(File);
        public string Book => KeptValues.BookOf(Store, Folder.NodeID.Value);
        private static byte[]? KeyOf(PSTFile file)
        {
            try { return PSTNode.GetPSTNode(file, new NodeID(0x21)).PC.GetBytesProperty(PropertyID.PidTagRecordKey); }
            catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { return null; }
        }
    }

    /// <summary>Says each thing once for a folder, with how often it is so.</summary>
    internal sealed class Tally(Action<string, string, IssueOrigin, int> report)
    {
        private readonly Dictionary<(string Code, string What, IssueOrigin Origin), (int Times, int Items, int Last)> _found = [];
        private int _item;
        /// <summary>Call it before each contact and each group.</summary>
        public void Next() => _item++;
        public void Add(string code, string what, IssueOrigin origin = IssueOrigin.Converter)
        {
            var (times, items, last) = _found.GetValueOrDefault((code, what, origin), (0, 0, -1));
            _found[(code, what, origin)] = (times + 1, last == _item ? items : items + 1, _item);
        }
        // The text counts what it names: contacts, or files, addresses, members and groups in a group.
        public void Finish() { foreach (var (what, n) in _found) report(what.Code, $"{(what.What.StartsWith("contact(s)", StringComparison.Ordinal) ? n.Items : n.Times)} {what.What}", what.Origin, n.Items); }
    }

    // ---- One contact ----

    private static readonly int[] TextPlaces = [0x3A1A, 0x3A57, 0x3A1E, 0x3A2D, 0x3A4B, 0x3A2E, 0x3A02, 0x3A1D, 0x3A2C, 0x3A48, 0x3A4E, 0x3A30, 0x3A43, 0x802C, 0x802D, 0x80D8];

    private static ExportedContact Contact(MessageObject item, int row, string kind, Context context, ISet<string> uids)
    {
        var v = new ContactValues(item, context.Names);
        var account = new ContactAccount(v, context.Tally, context.InNotes);
        string? T(string key) => v.Text(key);
        var c = new ContactRecord
        {
            DisplayName = T("3001"), NamePrefix = T("3A45"), GivenName = T("3A06"), MiddleName = T("3A44"), Surname = T("3A11"), NameSuffix = T("3A05"), Nickname = T("3A4F"),
            CompanyName = T("3A16"), JobTitle = T("3A17"), Department = T("3A18"), Profession = T("3A46"),
            BusinessPhone = T("3A08"), BusinessPhone2 = T("3A1B"), HomePhone = T("3A09"), HomePhone2 = T("3A2F"), MobilePhone = T("3A1C"), OtherPhone = T("3A1F"), PagerNumber = T("3A21"),
            BusinessFax = T("3A24"), HomeFax = T("3A25"), OtherFax = T("3A23"),
            Webpage = T("A802B") ?? T("3A51"), PersonalHomePage = T("3A50"), InstantMessaging = T("A8062"), Language = T("3A0C"), Gender = v.Number("3A4D") is 1 or 2 ? (short)v.Number("3A4D")! : null,
            HomeAddress = Address("A801A", "3A5D", "3A59", "3A5C", "3A5B", "3A5A", "3A5E"),
            BusinessAddress = Address("A801B", "A8045", "A8046", "A8047", "A8048", "A8049", "A804A"),
            OtherAddress = Address("A801C", "3A63", "3A5F", "3A62", "3A61", "3A60", "3A64"),
            Birthday = Day("3A42", "A80DE"), Anniversary = Day("3A41", "A80DF"),
            ModifiedUtc = v.Time("3008"),
        };
        foreach (int place in TextPlaces)
            if (T((place >= 0x8000 ? "A" : "") + place.ToString("X4")) is { } text) c.Places[place] = text;
        for (int i = 0; i < 4; i++) c.Custom[i] = T("A" + (0x804F + i).ToString("X4"));
        c.Categories.AddRange(v.Texts("S:Keywords").Distinct());
        c.Children.AddRange(v.Texts("3A58"));
        foreach (string key in v.Keys.Where(k => k.StartsWith(ContactValues.Field, StringComparison.Ordinal))) if (T(key) is { } text) c.UserFields.Add(new(key[ContactValues.Field.Length..], text));
        foreach (byte[] certificate in ContactValues.Many(v.Bytes("3A70"))) if (CertificateIn(certificate) is { } one && !c.Certificates.Exists(k => k.AsSpan().SequenceEqual(one))) c.Certificates.Add(one);
        // RFC 6350 6.3.1: the second part of an address narrows it down, such as a suite. Thunderbird shows it below the street.
        if (T("3A19") is { } office && !string.IsNullOrWhiteSpace(office) && !c.UserFields.Exists(f => f.Name == "Business address extension")) (c.BusinessAddress ??= new()).Extended = office;
        if (T("3A4C") is { } site && KeptValues.IsWholeAddress(site) && site != c.Webpage && site != c.PersonalHomePage) c.Places[0x3A4C] = site;
        c.Notes = Notes();
        string?[] mails = [Mail("A808"), Mail("A809"), Mail("A80A")];
        c.Emails.AddRange(mails.OfType<string>());
        List<int> files = Files();

        var exported = new ExportedContact { NodeId = item.NodeID.Value, Contact = c, Uid = UidOf(v, item, context, uids), Book = context.Book, IsFirstMail = mails[0] is not null, Files = files.Count == 0 ? null : () => LinesOf(Again(), files) };
        c.Uid = exported.Uid;
        exported.Kept.AddRange(account.Finish(c, kind, [.. LinesOf(item, files)], KeptValues.OwnerOf(context.Book, c.Uid)));
        return exported;

        // The item of now would hold on to its files until all contacts are written.
        MessageObject Again()
        {
            MessageObject same = context.Folder.GetMessage(row);
            StoredText.Prepare(same, context.Folder);
            return same;
        }

        PostalAddress? Address(string whole, string street, string city, string state, string zip, string country, string box)
        {
            var a = new PostalAddress { Street = T(street), City = T(city), State = T(state), PostalCode = T(zip), Country = T(country), PoBox = T(box) };
            if (a.IsEmpty && T(whole) is { } text) a = new() { Street = text };
            return a.IsEmpty ? null : a;
        }

        DateTimeOffset? Day(string instant, string plain)
        {
            DateTime? day = ContactDay.Of(v.Time(instant), v.Time(plain), out bool unclear);
            if (unclear) context.Tally.Add("contact-day-unclear", "contact(s) have a birthday or an anniversary that can be one of two days");
            return day is { } d ? new DateTimeOffset(d.Year, d.Month, d.Day, 0, 0, 0, TimeSpan.Zero) : null;
        }

        string? Notes()
        {
            string? plain = v.Text("1000"), web = v.Bytes("1013") is { Length: > 0 } page ? v.Has("1013", PropertyTypeName.PtypBinary) ? Encoding.UTF8.GetString(page) : v.Text("1013") : null;
            RtfBody? rtf = null;
            if (v.Bytes("1009") is { Length: > 0 } packed)
            {
                rtf = RtfBodyConverter.Convert(packed, null);
                if (rtf is null) account.Kind("1009", "notes with a format that could not be read");
                else if (rtf.Formatted || rtf.Encapsulated || rtf.Pictures.Count > 0 || rtf.Lost.Count > 0 || !string.IsNullOrWhiteSpace(plain) && !StoredText.SameText(plain, rtf)) account.Kind("1009", "formatted notes");
                else account.Kind("1009", null);
            }
            if (web is not null) account.Kind("1013", "formatted notes");
            StoredText.Body body = StoredText.Choose(plain, web, rtf, v.Number("1016"));
            string? shown = !string.IsNullOrWhiteSpace(body.Plain) ? body.Plain : web is not null ? RtfBodyConverter.TextIn(new RtfBody(web, null, true)) : body.Rtf is { } used ? RtfBodyConverter.TextIn(used) : null;
            return string.IsNullOrWhiteSpace(shown) ? null : ContactValues.Clean(rtf is not null && string.IsNullOrWhiteSpace(plain) ? WithoutLastEnd(shown) : shown);
        }

        string? Mail(string block)
        {
            string? type = T(block + "2"), address = T(block + "3"), smtp = T(block + "4");
            byte[]? entry = v.Bytes(block + "5");
            if (address is null && smtp is null && entry is null) return null;
            if (type is null or "SMTP" || type.Equals("SMTP", StringComparison.OrdinalIgnoreCase))
            {
                if (address is not null && !DirectoryAddresses.IsDirectoryName(address)) return address;
                if (address is null) return PstMailReader.IsMailbox(smtp) ? smtp : ContactGroupReader.OneOff(entry) is { Type: "SMTP", Address.Length: > 0 } typed ? typed.Address : null;
            }
            else if (!type.Equals("EX", StringComparison.OrdinalIgnoreCase)) { account.Kind(block + "3", "address of another kind"); return null; }
            if (PstMailReader.IsMailbox(smtp)) return smtp;
            var (found, _) = DirectoryAddresses.Resolve(context.Directory, address, () => entry, () => null);
            if (found is null) context.Tally.Add("contact-address-unresolved", "address(es) of contacts are names in Exchange, and nothing in the PST says the e-mail address");
            return found;
        }

        // The places of those that a card can take.
        List<int> Files()
        {
            var kept = new List<int>();
            int all = item.AttachmentCount; long size = 0;
            for (int i = 0; i < all; i++)
            {
                PropertyContext a = item.GetAttachmentObject(i).PC;
                string name = a.GetStringProperty(PropertyID.PidTagAttachLongFilename) ?? a.GetStringProperty((PropertyID)0x3704) ?? "";
                long? length = LengthOf(a);
                bool picture = a.GetBooleanProperty(PropertyID.PidTagAttachmentContactPhoto) == true || name.StartsWith("ContactPicture.", StringComparison.OrdinalIgnoreCase);
                if (picture && c.Photo is null && length > 0 && a.GetBytesProperty(PropertyID.PidTagAttachData) is { } data)
                {
                    c.Photo = new() { Bytes = data, MediaType = a.GetStringProperty(PropertyID.PidTagAttachMimeTag) ?? "" };
                    if (!c.Photo.ShownByOutlook && ContactWriter.KindOf(c.Photo).Extension is not (".webp" or ".svg")) context.Tally.Add("contact-photo-unknown", "contact(s) have a picture of a format that Thunderbird may not show");
                }
                else if (length is { } own && size + own <= context.MostFiles)
                {
                    size += own;
                    kept.Add(i);
                    if (kept.Count == 1) context.Tally.Add("contact-values-kept", Sentence("attached file"), IssueOrigin.Destination);
                }
                else context.Tally.Add("contact-file-omitted", $"file(s) attached to contacts were left out: a link, an item or an object, or more than {context.MostFiles >> 20} MB in one contact");
            }
            return kept;
        }
    }

    /// <summary>The bytes of a file that is stored as it is. Null for a link, an attached item or an object, and when the content is missing.</summary>
    internal static long? LengthOf(PropertyContext file)
    {
        if (file.GetInt32Property(PropertyID.PidTagAttachMethod) is not (1 or null) || file.GetRecordByPropertyID(PropertyID.PidTagAttachData) is not { wPropType: PropertyTypeName.PtypBinary } record) return null;
        using Stream content = file.OpenExternalRecordData(record);
        return content.Length;
    }

    private static IEnumerable<string> LinesOf(MessageObject item, List<int> files)
    {
        foreach (int i in files)
        {
            PropertyContext a = item.GetAttachmentObject(i).PC;
            string name = a.GetStringProperty(PropertyID.PidTagAttachLongFilename) ?? a.GetStringProperty((PropertyID)0x3704) ?? "";
            yield return KeptValues.LineOf(ContactValues.Clean(name) ?? "", ContactValues.Clean(a.GetStringProperty(PropertyID.PidTagAttachMimeTag)), a.GetDateTimeProperty(PropertyID.PidTagCreationTime), a.GetDateTimeProperty(PropertyID.PidTagLastModificationTime), a.GetBytesProperty(PropertyID.PidTagAttachData)!);
        }
    }

    /// <summary>In RTF the last line has an end as every other. Outlook shows no empty line after it.</summary>
    internal static string WithoutLastEnd(string text) => text.EndsWith("\r\n", StringComparison.Ordinal) ? text[..^2] : text.EndsWith('\n') ? text[..^1] : text;

    /// <summary>
    /// Bytes in the files of one contact. A card is one text in the address book, and Thunderbird reads all cards when it starts.
    /// So much is known to work: its parser, SQLite and the way back give the same bytes again.
    /// </summary>
    internal const int MostFiles = 128 << 20;

    internal static string Sentence(string kind, string what = "contact") => $"{what}(s) with a value that Thunderbird has no place for: {kind}";

    // MS-OXOABK 2.2.4.36: each setting is a tag, the length of all of it, and data. Tag 3 is the certificate.
    internal static byte[]? CertificateIn(byte[] value)
    {
        byte[]? found = null;
        for (int at = 0; at + 4 <= value.Length;)
        {
            int tag = BitConverter.ToUInt16(value, at), length = BitConverter.ToUInt16(value, at + 2);
            if (length < 4 || at + length > value.Length) return null;
            if (tag == 3) found = value[(at + 4)..(at + length)];
            at += length;
        }
        return found;
    }

    /// <summary>The one that Thunderbird gave it, or one that is the same in every export of this PST.</summary>
    internal static string UidOf(ContactValues v, MessageObject item, Context context, ISet<string> uids)
    {
        string uid = v.Raw("S:" + ContactWriter.UidName) is { } own && ContactWriter.IsUid(own) ? own
            : Made(v.Bytes("300B") is { Length: 16 } key ? key : [.. context.Store ?? [], .. BitConverter.GetBytes(item.NodeID.Value)]);
        // A copy in Outlook has the values of the first one.
        for (int i = 0; !uids.Add(uid); i++) uid = Made([.. Encoding.UTF8.GetBytes(uid), .. BitConverter.GetBytes(item.NodeID.Value), .. BitConverter.GetBytes(i)]);
        return uid;
    }

    internal static string Made(ReadOnlySpan<byte> from)
    {
        byte[] hash = SHA256.HashData(from)[..16];
        (hash[6], hash[8]) = ((byte)(hash[6] & 0x0F | 0x80), (byte)(hash[8] & 0x3F | 0x80));     // version 8: made by a rule of its own
        return new Guid(hash, bigEndian: true).ToString();
    }
}

/// <summary>
/// The day of a birthday. Outlook stores midnight on the computer where it was typed, as a moment in UTC, and newer versions
/// the plain day beside it. On another computer the moment alone can seem to be the day before.
/// </summary>
internal static class ContactDay
{
    internal static DateTime? Of(DateTime? instant, DateTime? plain, out bool unclear)
    {
        unclear = false;
        if (instant is { Year: >= 4500 }) instant = null;       // this is how Outlook says "none"
        if (plain is { Year: >= 4500 }) plain = null;
        if (instant is not { } at) return plain?.Date;
        // No clock is more than 14 hours away from UTC.
        if (plain is { } day)
        {
            if (day.TimeOfDay == default && (at - day).Duration() <= TimeSpan.FromHours(14)) return day.Date;
            unclear = true;
        }
        DateTime here = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(at, DateTimeKind.Utc), TimeZoneInfo.Local);
        if (FollowUpReturn.MidnightOf(here.Date) == at) return here.Date;
        TimeSpan time = at.TimeOfDay;
        // West of Greenwich midnight is in the morning of UTC, and east of it in the evening before. In New Zealand it is before noon. 11:59 is a time that MS-OXOCNTC names for a day.
        unclear |= time >= TimeSpan.FromHours(10) && time <= TimeSpan.FromHours(14) && time != new TimeSpan(11, 59, 0);
        return time < TimeSpan.FromHours(12) ? at.Date : at.Date.AddDays(1);
    }
}
