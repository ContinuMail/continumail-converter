// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using Mail2Pst.Core.Models;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>A contact or a contact group of a PST, as it goes into an address book of Thunderbird.</summary>
public sealed class ExportedContact
{
    /// <summary>0 for a card that only a group needs: its member is no contact of the folder.</summary>
    public uint NodeId { get; init; }
    public ContactRecord? Contact { get; init; }
    /// <summary>Its members are the contacts of the same reading.</summary>
    public ContactGroup? Group { get; init; }
    public string Uid { get; internal set; } = "";
    /// <summary>The mark of the address book, which the kept values name.</summary>
    internal string Book { get; init; } = "";
    /// <summary>The first address of the card is also the first one in Outlook. A group writes to that one.</summary>
    internal bool IsFirstMail { get; init; }
    /// <summary>What Thunderbird has no place for: whole lines of a vCard.</summary>
    internal List<string> Kept { get; } = [];
    /// <summary>The lines with its files. They are large, so they are made when the card is written, and the PST must still be open.</summary>
    internal Func<IEnumerable<string>>? Files { get; init; }
}
