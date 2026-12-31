// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Mail2Pst.Core.Parsing.Mime;
using PSTFileFormat;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// Says whether a mail in a PST is still as it was converted, so that its original (<see cref="KeptSource"/>) may stand
/// for it. It covers everything that the mail itself says: texts, people, dates, fields and files. Whether the mail was
/// read, flagged, answered or put into a category is not in it, because the mailbox knows that and not the mail.
/// <para>In doubt a mail counts as changed. Then it is made from what Outlook has.</para>
/// </summary>
internal static class SourceSeal
{
    // The subject begins with a mark that programs write in different ways, so it is taken without it.
    private static readonly int[] OfMail =
    [
        0x001A, 0x0070, 0x0071, 0x1000, 0x1013, 0x1009, 0x1016, 0x3FDE, 0x3FFD, 0x007D,
        0x0042, 0x0064, 0x0065, 0x5D02, 0x0041, 0x003B, 0x0C1A, 0x0C1E, 0x0C1F, 0x5D01, 0x0C19, 0x0C1D, 0x0050, 0x004F,
        0x0039, 0x0E06, 0x0015, 0x1035, 0x1042, 0x1039, 0x1046, 0x0017, 0x0026, 0x0036,
        // Of reports and receipts.
        0x0080, 0x0081, 0x0025, 0x0032, 0x002A, 0x0055, 0x003A, 0x005A, 0x004D, 0x1001, 0x004E, 0x0074, 0x0073, 0x0049,
    ];
    private static readonly int[] OfState = [0x1090, 0x1081];     // flag, answered or forwarded
    private static readonly int[] OfPerson = [0x0C15, 0x3001, 0x3003, 0x3002, 0x39FE];
    private static readonly int[] OfFile = [0x3705, 0x3001, 0x3703, 0x3704, 0x3707, 0x3708, 0x370D, 0x370E, 0x3712, 0x3713, 0x3714, 0x371B, 0x370A, 0x3709, 0x370B, 0x7FFE];

    /// <summary>Everything else that the import writes, and why a change of it leaves the mail as it was.</summary>
    internal static readonly IReadOnlySet<int> State = new HashSet<int>
    {
        0x0037,                                     // the subject, taken without its mark
        0x0E1D, 0x0E07, 0x0E1B, 0x0E08, 0x0E02, 0x0E03, 0x0E04, 0x0E17,     // made from others, or read marks. The mark of a draft is taken from 0E07
        0x0023, 0x0029, 0x1080, 0x1081, 0x1082, 0x1090, 0x1091, 0x1095, 0x0E2B,         // receipts, answered, flag
        0x3007, 0x3008, 0x300B, 0x65E2, 0x65E3, 0x6604,                     // of the store
        (int)KeptSource.Property, (int)Models.BodyLayout.Property, (int)MeetingWriter.Rest, (int)Reverse.OriginalKey.Property, (int)NullCharacters.Property,     // bound to what they are about
    };

    /// <param name="source">Null when it is asked for everything, also the content of the files that the original has.</param>
    /// <param name="attached">
    /// The mail is attached to another one. Its marks, categories and values that only Outlook has are then in its bytes, so a change of them counts.
    /// Outlook does not show whether it was read.
    /// </param>
    internal static byte[] Of(MessageObject mail, KeptSource? source, bool attached = false) => Of(mail, source, attached, []);

    /// <param name="known">
    /// Attached mails that are sealed already, by their blocks. In a damaged PST many files can be one stored mail, and those in it too.
    /// One without a seal is not done yet, so it is attached to itself.
    /// </param>
    private static byte[] Of(MessageObject mail, KeptSource? source, bool attached, Dictionary<(ulong, ulong), byte[]?> known)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        return NullCharacters.AsStored(mail.PC, () => OfStored(mail, source, attached, known));
    }

    private static byte[] OfAttached(MessageObject mail, Dictionary<(ulong, ulong), byte[]?> known)
    {
        var blocks = (mail.DataTree?.RootBlock?.BlockID.Value ?? 0, mail.SubnodeBTree?.RootBlock?.BlockID.Value ?? 0);
        if (known.TryGetValue(blocks, out byte[]? seal)) return seal ?? throw new InvalidDataException("A mail is attached to itself.");
        if (blocks.Item1 == 0) return Of(mail, null, true, known);
        known[blocks] = null;
        return known[blocks] = Of(mail, null, true, known);
    }

    private static byte[] OfStored(MessageObject mail, KeptSource? source, bool attached, Dictionary<(ulong, ulong), byte[]?> known)
    {
        using var seal = new Seal();
        PropertyContext pc = mail.PC;
        foreach (int id in OfMail) seal.Add(pc, id);
        string subject = pc.GetStringProperty(PropertyID.PidTagSubject) ?? "";
        seal.Add(subject.StartsWith('\u0001') && subject.Length > 1 ? subject[2..] : subject);
        bool draft = ((pc.GetInt32Property(PropertyID.PidTagMessageFlags) ?? 0) & 8) != 0;
        seal.Add(draft);
        // A draft says in its text what it will ask for. For a mail that was sent these are marks of the mailbox.
        if (draft) foreach (int id in new[] { 0x0029, 0x0023 }) seal.Add(pc.GetBooleanProperty((PropertyID)id) == true);
        if (pc.GetStringProperty(PropertyID.PidTagMessageClass)?.StartsWith(MeetingForm.Prefix, StringComparison.OrdinalIgnoreCase) == true) { seal.Add(MeetingWriter.Values(mail)); seal.Add(MeetingWriter.ReminderIn(mail)); }

        if (attached)
        {
            foreach (int id in OfState) seal.Add(pc, id);
            if (PropertyNameToIDMap.ResolveStringNamedProperty(mail.File, 2, "Keywords") is { } words) seal.Add(pc, words); else seal.Add((string?)null);
            string values = Reverse.OutlookOnlyValues.Text(Reverse.OutlookOnlyValues.Of(mail, draft, attached).Values);
            if (values.Length > 0) seal.Add(values);
        }

        int people = mail.RecipientCount;
        seal.Add(people);
        for (int row = 0; row < people; row++)
        {
            var table = mail.RecipientsTable!;
            foreach (int id in OfPerson)
                seal.Add(id == 0x0C15 ? table.GetInt32Property(row, (PropertyID)id)?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : table.ContainsPropertyColumn((PropertyID)id, PropertyTypeName.PtypString) ? table.GetStringProperty(row, (PropertyID)id) : null);
        }

        var inOriginal = source?.Holes.Select(h => h.File).ToHashSet() ?? [];
        int files = mail.AttachmentCount;
        seal.Add(files);
        for (int i = 0; i < files; i++)
        {
            AttachmentObject file = mail.GetAttachmentObject(i);
            foreach (int id in OfFile) seal.Add(file.PC, id);
            // The original itself proves the content of a file that was taken out of it.
            if (inOriginal.Contains(i)) continue;
            if (file.PC.GetInt32Property(PropertyID.PidTagAttachMethod) == (int)AttachMethod.EmbeddedMessage && file.AttachedNode is not null)
            {
                seal.Add(OfAttached(file.OpenMessage(), known));
                continue;
            }
            if (file.PC.GetRecordByPropertyID(PropertyID.PidTagAttachData) is not { } data) { seal.Add((string?)null); continue; }
            using Stream content = data.wPropType == PropertyTypeName.PtypObject ? (file.AttachedNode ?? throw new InvalidDataException("The content of an attached file is missing.")).DataTree.OpenRead()
                : data.IsExternal ? file.PC.OpenExternalRecordData(data) : new MemoryStream(file.PC.GetBytesProperty(PropertyID.PidTagAttachData) ?? []);
            seal.Add(SHA256.HashData(content));
        }
        return seal.Finish();
    }

    // Every value has its length in front, and a missing one differs from an empty one.
    private sealed class Seal : IDisposable
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        internal void Add(PropertyContext pc, int id)
        {
            if (pc.GetRecordByPropertyID((PropertyID)id) is not { } record) { Add((string?)null); return; }
            Add((int)record.wPropType);
            switch (record.wPropType)
            {
                case PropertyTypeName.PtypString: Add(pc.GetStringProperty((PropertyID)id) ?? ""); break;
                case PropertyTypeName.PtypBinary: Add(pc.GetBytesProperty((PropertyID)id) ?? []); break;
                case PropertyTypeName.PtypTime: Add(pc.GetDateTimeProperty((PropertyID)id)?.Ticks ?? 0); break;
                case PropertyTypeName.PtypBoolean: Add((record.dwValueHnid & 1) != 0); break;
                case PropertyTypeName.PtypInteger16: Add((short)record.dwValueHnid); break;
                case PropertyTypeName.PtypInteger32: Add((int)record.dwValueHnid); break;
                default: Add(pc.GetExternalRecordData(record) ?? []); break;
            }
        }

        internal void Add(string? value)
        {
            Add(value?.Length ?? -1);
            _hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(value.AsSpan()));
        }
        internal void Add(byte[] value)
        {
            Add(value.Length);
            _hash.AppendData(value);
        }
        internal void Add(long value) => _hash.AppendData(BitConverter.GetBytes(value));
        internal void Add(bool value) => Add(value ? 1 : 0);
        internal byte[] Finish() => _hash.GetHashAndReset();
        public void Dispose() => _hash.Dispose();
    }
}
