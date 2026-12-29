// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse;

/// <summary>Why nobody knows the internet address of a person.</summary>
internal enum AddressGap
{
    /// <summary>Every place in the PST that can have it was read.</summary>
    NotInSource,
    /// <summary>The PST has two addresses for the same person.</summary>
    Conflict,
    /// <summary>Something that can have it could not be read.</summary>
    Damaged,
}

/// <summary>
/// The internet addresses of people whom Exchange names by their place in its directory. That name is the identity of
/// the person, so an address beside it in one mail also holds for the others. The name to show is no identity: two
/// people can have the same one.
/// </summary>
internal sealed class DirectoryAddresses
{
    private readonly Table _known = new();
    private bool _damaged;

    /// <summary>Null when the PST does not tell the address, or tells two.</summary>
    internal string? Find(string directoryName) =>
        _known.Has(directoryName, out string? found) ? found : null;

    /// <summary>Why <see cref="Find"/> has no address for this name.</summary>
    internal AddressGap WhyNot(string directoryName) =>
        _known.Has(directoryName, out string? found) && found is null ? AddressGap.Conflict : _damaged ? AddressGap.Damaged : AddressGap.NotInSource;

    // Who received the mails, each with the person it was for, and who called the meetings that nobody else did.
    private readonly Dictionary<(string By, string For), int> _received = [];
    private readonly HashSet<string> _called = new(StringComparer.OrdinalIgnoreCase);
    private PropertyID? _state;

    /// <summary>
    /// The address of the user, when all of the PST agrees: nearly every mail was received by one person for themselves,
    /// and nobody else called one of the user's own meetings. An answer or a meeting at the wrong person would be worse
    /// than none, so in doubt this is null.
    /// </summary>
    internal string? Owner
    {
        get
        {
            string? Known(string person) => IsDirectoryName(person) ? Find(person) : person;
            int all = 0;
            var mails = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var ((by, forWhom), count) in _received)
            {
                all += count;
                if (Known(by) is { } address && address.Equals(Known(forWhom), StringComparison.OrdinalIgnoreCase)) mails[address] = mails.GetValueOrDefault(address) + count;
            }
            if (mails.Count == 0) return null;
            var (owner, own) = mails.MaxBy(m => m.Value);
            // Some mail of others gets into most mailboxes, such as what a colleague moved there.
            return own >= 3 && own >= all * 0.95 && _called.All(c => owner.Equals(Known(c), StringComparison.OrdinalIgnoreCase)) ? owner : null;
        }
    }

    // Each of these values can be missing or damaged alone.
    private void LearnOwner(MessageObject item) => Try(() =>
    {
        if (_state is { } id && item.PC.GetInt32Property(id) is { } state && (state & 3) == 1)
        {
            if (Person(0x0065, 0x5D02, 0x0041, 0x003B) is { } organizer) _called.Add(organizer);
            return;
        }
        if (Person(0x0076, 0x5D07, 0x003F, 0x0051) is not { } by) return;
        var mail = (by.ToUpperInvariant(), (Person(0x0078, 0x5D08, 0x0043, 0x0052) ?? by).ToUpperInvariant());
        _received[mail] = _received.GetValueOrDefault(mail) + 1;

        // The directory name comes first: it is the person, and it can have two addresses.
        string? Person(int name, int smtp, int entry, int key)
        {
            string? known = item.PC.GetStringProperty((PropertyID)name);
            if (IsDirectoryName(known) || PstMailReader.IsMailbox(known)) return known;
            if (NameIn(item.PC.GetBytesProperty((PropertyID)entry)) is { } place) return place;
            if (item.PC.GetStringProperty((PropertyID)smtp) is { } address && PstMailReader.IsMailbox(address)) return address;
            var stored = InKey(item.PC.GetBytesProperty((PropertyID)key));
            return stored.Address ?? stored.Name;
        }
    });

    private sealed class Table
    {
        private readonly Dictionary<string, string?> _addresses = new(StringComparer.OrdinalIgnoreCase);

        internal bool Has(string name, out string? address) => _addresses.TryGetValue(name, out address);

        internal void Learn(string? directoryName, string? smtp)
        {
            if (!IsDirectoryName(directoryName) || !PstMailReader.IsMailbox(smtp)) return;
            if (!_addresses.TryAdd(directoryName!, smtp) && !string.Equals(_addresses[directoryName!], smtp, StringComparison.OrdinalIgnoreCase)) _addresses[directoryName!] = null;
        }
    }

    internal static bool IsDirectoryName(string? name) => name?.StartsWith("/o=", StringComparison.OrdinalIgnoreCase) == true;

    private static readonly byte[] Exchange = Convert.FromHexString("DCA740C8C042101AB4B908002B2FE182");

    /// <summary>The directory name in an entry ID ([MS-OXCDATA] 2.2.5.2), or null for one of another kind.</summary>
    internal static string? NameIn(ReadOnlySpan<byte> entryId) => NameIn(entryId, out _);

    // Without its end the name can be the beginning of a longer one, which is another person.
    private static string? NameIn(ReadOnlySpan<byte> entryId, out bool cut)
    {
        cut = false;
        const int header = 28;
        if (entryId.Length <= header || !entryId[4..20].SequenceEqual(Exchange)) return null;
        ReadOnlySpan<byte> name = entryId[header..];
        int end = name.IndexOf((byte)0);
        if (cut = end < 0) return null;
        string text = Encoding.Latin1.GetString(name[..end]);
        return IsDirectoryName(text) ? text : null;
    }

    private static readonly byte[] OneOff = Convert.FromHexString("812B1FA4BEA310199D6E00DD010F5402");

    /// <summary>The address in an entry ID that somebody typed or that came with the mail ([MS-OXCDATA] 2.2.5.1).</summary>
    private static string? AddressIn(ReadOnlySpan<byte> entryId)
    {
        const int header = 24;
        if (entryId.Length <= header || !entryId[4..20].SequenceEqual(OneOff)) return null;
        bool unicode = (entryId[23] & 0x80) != 0;
        // The name, the type and the address. Only an old name can have letters outside ASCII, and it is not used.
        string[] parts = (unicode ? Encoding.Unicode : Encoding.Latin1).GetString(entryId[header..]).Split('\0');
        return parts.Length >= 4 && parts[1].Equals("SMTP", StringComparison.OrdinalIgnoreCase) && PstMailReader.IsMailbox(parts[2]) ? parts[2] : null;
    }

    // The type and the address of the person, often in capitals: SMTP:NAME@EXAMPLE.COM or EX:/O=EXAMPLE/CN=NAME.
    private static (string? Name, string? Address) InKey(byte[]? searchKey)
    {
        string key = searchKey is null ? "" : Encoding.Latin1.GetString(searchKey).TrimEnd('\0');
        if (key.StartsWith("SMTP:", StringComparison.OrdinalIgnoreCase) && PstMailReader.IsMailbox(key[5..])) return (null, key[5..]);
        return key.StartsWith("EX:", StringComparison.OrdinalIgnoreCase) && IsDirectoryName(key[3..]) ? (key[3..], null) : default;
    }

    /// <summary>
    /// The internet address of a person whose own properties do not have one: from the identity of the same person in
    /// the entry ID or the search key, or from another place in the PST with the same directory name. A name to show is
    /// never used, not even when only one person in the mail has it.
    /// </summary>
    internal static (string? Address, AddressGap Gap) Resolve(Lazy<DirectoryAddresses> directory, string? address, Func<byte[]?> entryId, Func<byte[]?> searchKey)
    {
        bool blank = string.IsNullOrWhiteSpace(address);
        if (!blank && !IsDirectoryName(address)) return default;   // an address of another kind, such as a fax number
        byte[]? entry = blank ? entryId() : null;
        bool cut = false;
        string? name = blank ? NameIn(entry, out cut) : address;
        if (name is not null)
        {
            if (directory.Value.Find(name) is { } known) return (known, default);
            if (directory.Value.WhyNot(name) == AddressGap.Conflict) return (null, AddressGap.Conflict);
        }
        if (AddressIn(entry) is { } typed) return (typed, default);
        var key = InKey(searchKey());
        if (key.Address is not null) return (key.Address, default);
        if (name is null && key.Name is not null && directory.Value.Find(name = key.Name) is { } same) return (same, default);
        return (null, name is null ? cut ? AddressGap.Damaged : AddressGap.NotInSource : directory.Value.WhyNot(name));
    }

    /// <summary>Reads the people of every item, because a second address for the same name can be anywhere.</summary>
    internal static DirectoryAddresses Of(string pstPath, CancellationToken token)
    {
        var found = new DirectoryAddresses();
        found.Read(pstPath, (item, folder, contacts) => { found.LearnFrom(item, folder, contacts, depth: 0, []); found.LearnOwner(item); }, token);
        return found;
    }

    private void Read(string pstPath, Action<MessageObject, PSTFolder, (PropertyID, PropertyID)[]> learn, CancellationToken token)
    {
        var pst = new PSTFile(pstPath, FileAccess.Read);
        try
        {
            var contacts = new List<(PropertyID, PropertyID)>();
            Try(() =>
            {
                foreach (int block in new[] { 0x8080, 0x8090, 0x80A0 })
                    if (Id(block + 3) is { } address && Id(block + 4) is { } smtp) contacts.Add((address, smtp));
            });
            PropertyID? Id(int number) => pst.NameToIDMap.GetIDFromName(new PropertyName((PropertyLongID)number, PropertySetGuid.PSETID_Address));
            Try(() => _state = pst.NameToIDMap.GetIDFromName(new PropertyName((PropertyLongID)0x8217, PropertySetGuid.PSETID_Appointment)));
            var places = contacts.ToArray();
            var seen = new HashSet<uint>();
            var waiting = new Stack<PSTFolder>([pst.TopOfPersonalFolders, .. PstMailReader.OutsideFolders(pst, null)]);
            while (waiting.TryPop(out PSTFolder? folder))
            {
                if (!seen.Add(folder.NodeID.Value)) continue;
                int items = 0;
                Try(() => items = folder.GetContentsTable()?.RowCount ?? 0);
                for (int i = 0; i < items; i++)
                {
                    token.ThrowIfCancellationRequested();
                    int index = i;
                    Try(() => learn(folder.GetMessage(index), folder, places));
                }
                Try(() => { foreach (PSTFolder child in folder.GetChildFolders()) waiting.Push(child); });
            }
        }
        finally { pst.CloseFile(); }
    }

    // The export itself reports what is damaged. Here it only means that an address may be missing.
    private void Try(Action read)
    {
        try { read(); }
        catch (Exception ex) when (MimeReconstructor.IsDamage(ex)) { _damaged = true; }
    }

    // Who wrote it, sent it, received it, and for whom: the directory name, the address and the search key.
    private static readonly (int Name, int Smtp, int Key)[] People =
        [(0x0065, 0x5D02, 0x003B), (0x0C1F, 0x5D01, 0x0C1D), (0x0076, 0x5D07, 0x0051), (0x0078, 0x5D08, 0x0052)];

    // One person that cannot be read must not hide the others, because their address may be another one.
    private void LearnPeople(MessageObject item, PSTFolder folder)
    {
        StoredText.Prepare(item, folder);
        foreach (var (name, smtp, key) in People)
            Try(() =>
            {
                if (item.PC.GetStringProperty((PropertyID)name) is not { } known || !IsDirectoryName(known)) return;
                _known.Learn(known, item.PC.GetStringProperty((PropertyID)smtp));
                _known.Learn(known, InKey(item.PC.GetBytesProperty((PropertyID)key)).Address);
            });
        int rows = 0;
        Try(() => rows = item.RecipientCount);
        for (int i = 0; i < rows; i++)
        {
            int row = i;
            Try(() =>
            {
                if (StoredText.Column(item, row, PropertyID.PidTagEmailAddress) is not { } known || !IsDirectoryName(known)) return;
                _known.Learn(known, StoredText.Column(item, row, (PropertyID)0x39FE));
                _known.Learn(known, InKey(PstMailReader.SearchKey(item.RecipientsTable!, row)).Address);
            });
        }
    }

    // The people of the item, those of a contact, and those of attached mail. Many files can be one stored mail, and those in it too: each is read once.
    private void LearnFrom(MessageObject item, PSTFolder folder, (PropertyID Address, PropertyID Smtp)[] contacts, int depth, HashSet<(ulong, ulong)> seen)
    {
        LearnPeople(item, folder);
        // The SMTP address that belongs to the address of a contact ([MS-OXOCNTC] 2.2.1.2.4).
        foreach (var (address, smtp) in contacts) Try(() => _known.Learn(item.PC.GetStringProperty(address), item.PC.GetStringProperty(smtp)));
        if (depth >= PstMailReader.MaxEmbeddedDepth) return;
        int files = 0;
        Try(() => files = item.AttachmentCount);
        for (int i = 0; i < files; i++)
        {
            int index = i;
            Try(() =>
            {
                AttachmentObject file = item.GetAttachmentObject(index);
                if (file.PC.GetInt32Property(PropertyID.PidTagAttachMethod) != (int)AttachMethod.EmbeddedMessage || file.AttachedNode is not { } node) return;
                if (!seen.Add((node.DataTree?.RootBlock?.BlockID.Value ?? 0, node.SubnodeBTree?.RootBlock?.BlockID.Value ?? 0))) return;
                LearnFrom(new MessageObject(new PSTNode(item.File, node.SubnodeID, node.DataTree, node.SubnodeBTree)), folder, contacts, depth + 1, seen);
            });
        }
    }
}
