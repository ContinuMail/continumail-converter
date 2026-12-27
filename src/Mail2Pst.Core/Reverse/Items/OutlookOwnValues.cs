// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Buffers.Binary;
using System.Text;
using Mail2Pst.Core.Writing;
using PSTFileFormat;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>
/// Values that Outlook writes by itself into contacts, groups, appointments and tasks. Each one is judged by what it is and
/// not by its name alone, because another program can have something to say in the same place. Keys are named as in
/// <see cref="ItemReadback.Names"/>, where a named value can also have its set before the name.
/// </summary>
internal static class OutlookOwnValues
{
    /// <summary>Why the value holds nothing that the user entered or could see. Null when that is not proven.</summary>
    /// <param name="of">Every value of the item by its key. Null for one that it does not have.</param>
    /// <param name="note">The text of the item.</param>
    internal static string? Reason(string key, Func<string, MeetingValue?> of, string? note)
    {
        if (of(key) is not { } value) return null;
        string? text = value.Type == PropertyTypeName.PtypString ? Encoding.Unicode.GetString(value.Data).TrimEnd('\0') : null;
        switch (key)
        {
            // MS-OXOMSG 2.2.1.48 to 2.2.1.58: who sent the item, and for whom. Outlook 16 has these words in an item that nobody sent.
            case "0042" or "0C1A" or "0065" or "0C1F" when text == "Unknown":
            case "0064" or "0C1E" when text == "UNKNOWN":
            case "003B" or "0C1D" when Bytes(value) is { } search && search.SequenceEqual("UNKNOWN:UNKNOWN\0"u8):
            case "0041" or "0C19" when Bytes(value) is { Length: 48 } entry && entry[..24].SequenceEqual(OneOff) && entry[24..].SequenceEqual("Unknown\0UNKNOWN\0Unknown\0"u8):
                return "says that nobody sent the item";
            // No document has 3FD9, and 6619 only as a binary value (MS-OXPROPS). As texts both have the start of the text, for the list.
            case "3FD9" or "6619" when text is not null && note is not null && Lines(note).StartsWith(Lines(text), StringComparison.Ordinal):
                return "repeats the start of the text";
            // MS-OXOFLAG 2.2.1.11: set equal to the time of delivery. With it a program can see that the flag is not of the sender.
            case "C85BF" when value.Type == PropertyTypeName.PtypTime && of("0E06") is { } delivered && value.Data.AsSpan().SequenceEqual(delivered.Data):
                return "repeats the time of delivery";
            // MS-OXOMSG 2.2.1.42: set from the sensitivity. 1 is personal, and 2 is private.
            case "002B" when IsTrue(value) && Number(of("0036")) is 1 or 2:
                return "follows from private";
            // MS-OXCMSG 2.2.1.36: a mail may be sent on by a rule. Outlook 16 turns it off together with 002B when an item is private.
            case "0002" when IsTrue(value) || Number(of("0036")) == 2:
                return "the usual value, or follows from private";
            // MS-OXOFLAG 2.2.1.4 and 2.2.1.5: true for an item with a flag.
            case "0C17" or "0063" when IsTrue(value) && Number(of("1090")) is > 0:
                return "follows from the flag";
            // No document has it. It is a UUID of version 4, and RFC 9562 5.4 makes those of random numbers alone.
            case var name when name.StartsWith("S:", StringComparison.Ordinal) && name.EndsWith(":InTransitMessageCorrelator", StringComparison.Ordinal) && Bytes(value) is { Length: 16 } id && id[7] >> 4 == 4 && id[8] >> 6 == 2:
                return "a random number";
            default:
                return null;
        }
    }

    // MS-OXCDATA 2.2.5.1: an address outside of any address book, here with texts of one byte.
    private static ReadOnlySpan<byte> OneOff => [0, 0, 0, 0, 0x81, 0x2B, 0x1F, 0xA4, 0xBE, 0xA3, 0x10, 0x19, 0x9D, 0x6E, 0, 0xDD, 1, 0x0F, 0x54, 2, 0, 0, 0, 0];

    private static byte[]? Bytes(MeetingValue value) => value.Type == PropertyTypeName.PtypBinary ? value.Data : null;
    private static int? Number(MeetingValue? value) => value is { Type: PropertyTypeName.PtypInteger32 or PropertyTypeName.PtypInteger16 } ? BinaryPrimitives.ReadInt32LittleEndian(value.Data) : null;
    private static bool IsTrue(MeetingValue value) => value.Type == PropertyTypeName.PtypBoolean && value.Data[0] == 1;
    private static string Lines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n');
}
