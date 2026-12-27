// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;

namespace Mail2Pst.Core.Models;

/// <summary>Normalized, source-agnostic contact. Produced by every IAddressBookReader.</summary>
public class ContactRecord
{
    public string? DisplayName { get; set; }
    public string? NamePrefix { get; set; }
    public string? GivenName { get; set; }
    public string? MiddleName { get; set; }
    public string? Surname { get; set; }
    public string? NameSuffix { get; set; }
    public string? Nickname { get; set; }
    public string? CompanyName { get; set; }
    public string? JobTitle { get; set; }
    public string? Department { get; set; }
    public string? Profession { get; set; }       // vCard ROLE
    /// <summary>The preferred one first. Outlook has three, so there are never more.</summary>
    public List<string> Emails { get; set; } = new();
    public string? BusinessPhone { get; set; }
    public string? BusinessPhone2 { get; set; }
    public string? HomePhone { get; set; }
    public string? HomePhone2 { get; set; }
    public string? MobilePhone { get; set; }
    public string? OtherPhone { get; set; }
    public string? PagerNumber { get; set; }
    public string? BusinessFax { get; set; }
    public string? HomeFax { get; set; }
    public string? OtherFax { get; set; }
    public PostalAddress? HomeAddress { get; set; }
    public PostalAddress? BusinessAddress { get; set; }
    public PostalAddress? OtherAddress { get; set; }
    public string? Webpage { get; set; }           // of the work, or without a kind
    public string? PersonalHomePage { get; set; }  // vCard URL TYPE=home
    public string? InstantMessaging { get; set; }
    public string? Language { get; set; }
    /// <summary>1 = female, 2 = male, as in Outlook.</summary>
    public short? Gender { get; set; }
    /// <summary>Only the day counts. The year is <see cref="NoYear"/> when the source has none.</summary>
    public DateTimeOffset? Birthday { get; set; }
    public DateTimeOffset? Anniversary { get; set; }
    /// <summary>A leap year. Thunderbird and Apple use it for the same purpose.</summary>
    internal const int NoYear = 1604;
    public string? Notes { get; set; }
    public ContactPhoto? Photo { get; set; }
    public List<string> Categories { get; set; } = new();
    /// <summary>Other texts that Outlook has a place for: the number of the property, from 0x8000 on in PSETID_Address, and its text.</summary>
    public SortedDictionary<int, string> Places { get; } = new();
    public List<string> Children { get; } = new();
    /// <summary>X.509 certificates, each as its DER bytes. The first one is the default.</summary>
    public List<byte[]> Certificates { get; } = new();
    /// <summary>The four free fields that both programs have.</summary>
    public string?[] Custom { get; } = new string?[4];
    /// <summary>Everything that Outlook has no field for.</summary>
    public List<UserField> UserFields { get; set; } = new();

    /// <summary>Identity for warnings: source card id or best-effort fallback.</summary>
    public DateTime? ModifiedUtc { get; set; }
    public string? SourceCardId { get; set; }
    /// <summary>The name that Thunderbird gave the card for good. The export gives it back.</summary>
    public string? Uid { get; set; }
    /// <summary>Values and files that Outlook had before an export, and that still fit.</summary>
    internal List<Writing.MeetingValue> OfOutlook { get; } = [];
    internal List<Writing.AttachmentSpec> FilesOfOutlook { get; } = [];
    /// <summary>The lines that an export put behind the note. Null when they are not all there as they were.</summary>
    internal IReadOnlyList<Reverse.Items.NoteLines.Line>? NoteLines { get; set; } = [];
    /// <summary>The name and the first address, as Thunderbird compares them with its lists when this card is in a list.</summary>
    internal (string Name, string Address)? AsMember { get; set; }
    /// <summary>The export made the card to link a list. Unchanged, it says nothing beside that.</summary>
    internal bool IsLink { get; set; }
    internal bool WasLink { get; set; }
    /// <summary>It was one, and still has nothing but a name and an address, whatever they are now.</summary>
    internal bool IsBareLink { get; set; }
    /// <summary>The list that Thunderbird takes this member for.</summary>
    internal ContactGroup? Inner { get; set; }
    /// <summary>The same in a PST.</summary>
    internal uint InnerNode { get; set; }
}

/// <summary>A mailing list of an address book.</summary>
public class ContactGroup
{
    public string Name { get; set; } = "";
    public string? Nickname { get; set; }
    public string? Description { get; set; }
    public List<ContactRecord> Members { get; } = new();
    /// <summary>What Outlook has no field for, beside the nickname and members without an address.</summary>
    public List<UserField> UserFields { get; set; } = new();
    public string? SourceId { get; set; }
    public string? Uid { get; set; }
    internal List<Writing.MeetingValue> OfOutlook { get; } = [];
    /// <summary>What a member must say so that Thunderbird takes it for this list: its name, and its description or else the name again.</summary>
    internal (string Name, string Address)? AsList { get; set; }
}
