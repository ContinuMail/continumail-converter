// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Mail2Pst.Core.SavedSearches;

/// <summary>
/// The definition of a search folder of Outlook (PidTagSearchFolderDefinition, [MS-OXOSRCH] 2.2.1.2), in the form that
/// Outlook 16 writes and accepts. Criteria are translated only when both programs were seen to find exactly the same
/// mail. For text that depends on the mail, see <see cref="TextSearch"/>.
/// </summary>
internal static class OutlookSearch
{
    private const uint Version = 0x1004, Flags = 0x48;
    private const uint And = 0, Or = 1, Not = 2, Content = 3, Compare = 4, Bits = 6, Equal = 4;
    private const uint MessageFlags = 0x0E070003, FlagStatus = 0x10900003, LastVerb = 0x10810003, Importance = 0x00170003;
    private const int IdLength = 24;

    private static byte[] Number(uint value) => BitConverter.GetBytes(value);
    private static byte[] Join(params byte[][] parts) => parts.SelectMany(p => p).ToArray();
    private static byte[] Same(uint tag, uint value) => Join(Number(Compare), Number(Equal), Number(tag), Number(tag), Number(value));
    private static byte[] Opposite(byte[] condition) => Join(Number(Not), condition);
    private static byte[] Several(uint how, params byte[][] conditions) => Join([Number(how), Number((uint)conditions.Length), .. conditions]);

    private static readonly byte[] Unread = Join(Number(Bits), Number(0), Number(MessageFlags), Number(1)), Flagged = Same(FlagStatus, 2),
        Replied = Several(Or, Same(LastVerb, 102), Same(LastVerb, 103)), High = Same(Importance, 2), Normal = Same(Importance, 1), Low = Same(Importance, 0);

    // Highest and High are one value in Outlook, as are Lowest and Low, so only these can be told.
    private static readonly (string Attribute, string Operator, string Value, byte[] Condition)[] Known =
    [
        ("status", "is", "read", Opposite(Unread)), ("status", "isn't", "read", Unread),
        ("status", "is", "flagged", Flagged), ("status", "isn't", "flagged", Opposite(Flagged)),
        ("status", "is", "replied", Replied), ("status", "isn't", "replied", Opposite(Replied)),
        ("priority", "is", "Normal", Normal), ("priority", "isn't", "Normal", Opposite(Normal)),
        ("priority", "is higher than", "Normal", High), ("priority", "is lower than", "Normal", Low),
        ("priority", "is higher than", "Low", Opposite(Low)), ("priority", "is lower than", "High", Opposite(High)),
    ];

    private static byte[] Category(string name, ushort keywords) =>
        Join(Number(Compare), Number(Equal), Number(((uint)keywords << 16) | 0x101F), Number(((uint)keywords << 16) | 0x1F),
            BitConverter.GetBytes((ushort)(2 * name.Length + 2)), Encoding.Unicode.GetBytes(name + "\0"));

    // Without case, in the forms that were measured: PidTagSubject, and PidTagSentRepresentingName or PidTagSentRepresentingEmailAddress.
    private static byte[] Text(SearchTerm term)
    {
        uint how = 0x10000u | term.Operator switch { "contains" or "doesn't contain" => 1u, "begins with" => 2u, _ => 0u };
        byte[] In(uint tag) => Join(Number(Content), Number(how), Number(tag), Number(tag), BitConverter.GetBytes((ushort)(2 * term.Value.Length + 2)), Encoding.Unicode.GetBytes(term.Value + "\0"));
        byte[] found = term.Attribute == "subject" ? In(0x0037001F) : Several(Or, In(0x0042001F), In(0x0065001F));
        return term.Operator is "doesn't contain" or "isn't" ? Opposite(found) : found;
    }

    /// <summary>The criteria for Outlook, or null when it would not find exactly the same mail.</summary>
    /// <param name="category">The category that a tag became, or null when that is not certain.</param>
    /// <param name="text">Whether every mail gives a certain answer to a criterion with text. Without it none does.</param>
    public static byte[]? Translate(SearchTerms search, Func<string, string?> category, ushort keywords, Func<SearchTerm, bool>? text = null)
    {
        if (search.Mixed) return null;
        var conditions = new List<byte[]>();
        foreach (SearchTerm term in search.Terms)
        {
            byte[]? condition = term is { Attribute: "tag", Operator: "contains" or "doesn't contain" }
                ? category(term.Value) is { Length: > 0 and < 256 } name ? term.Operator == "contains" ? Category(name, keywords) : Opposite(Category(name, keywords)) : null
                : TextSearch.IsMeasured(term) ? text?.Invoke(term) == true ? Text(term) : null
                : Known.FirstOrDefault(k => (k.Attribute, k.Operator, k.Value) == (term.Attribute, term.Operator, term.Value)).Condition;
            if (condition is null) return null;
            conditions.Add(condition);
        }
        return conditions.Count == 1 ? conditions[0] : Several(search.Any ? Or : And, [.. conditions]);
    }

    /// <summary>The criteria for Thunderbird, or null when they are not of the kinds above.</summary>
    /// <param name="key">The key of the tag for a category, or null when it cannot have one.</param>
    /// <param name="own">The criteria that the search had. Only their texts are taken: about another one the programs can disagree.</param>
    public static string? Back(ReadOnlySpan<byte> restriction, ushort? keywords, Func<string, string?> key, string? own = null)
    {
        var texts = (own is null ? null : SearchTerms.Parse(own))?.Terms.Where(TextSearch.IsMeasured)
            .Select(t => (Condition: Text(t), Term: $"{t.Attribute},{t.Operator},{own!.Substring(t.At, t.Length)}")).ToList() ?? [];
        if (One(restriction, out int length) is { } single && length == restriction.Length) return $"AND ({single})";
        if (restriction.Length < 8) return null;
        uint how = BitConverter.ToUInt32(restriction);
        if (how is not (And or Or)) return null;
        uint count = BitConverter.ToUInt32(restriction[4..]);
        restriction = restriction[8..];
        if (count == 0) return how == And && restriction.IsEmpty ? "ALL" : null;
        var text = new StringBuilder();
        for (uint i = 0; i < count; i++)
        {
            if (One(restriction, out length) is not { } term) return null;
            text.Append(i == 0 ? "" : " ").Append(how == And ? "AND (" : "OR (").Append(term).Append(')');
            restriction = restriction[length..];
        }
        return restriction.IsEmpty ? text.ToString() : null;

        string? One(ReadOnlySpan<byte> from, out int length)
        {
            foreach (var known in Known)
                if (from.StartsWith(known.Condition)) { length = known.Condition.Length; return $"{known.Attribute},{known.Operator},{known.Value}"; }
            foreach (var (condition, term) in texts)
                if (from.StartsWith(condition)) { length = condition.Length; return term; }
            length = 0;
            bool not = from.Length >= 4 && BitConverter.ToUInt32(from) == Not;
            ReadOnlySpan<byte> rest = not ? from[4..] : from;
            if (keywords is not { } id || rest.Length < 20 || BitConverter.ToUInt16(rest[16..]) is var size && (size < 4 || size % 2 != 0 || rest.Length < 18 + size)) return null;
            string name = Encoding.Unicode.GetString(rest[18..(16 + size)]);
            if (!rest.StartsWith(Category(name, id)) || key(name) is not { } tag) return null;
            length = 18 + size + (not ? 4 : 0);
            return $"tag,{(not ? "doesn't contain" : "contains")},{tag}";
        }
    }

    public static byte[] Build(byte[] store, IReadOnlyList<uint> folders, byte[] restriction)
    {
        byte[] list = Join([Number((uint)folders.Count), Number(0), .. folders.SelectMany(_ => new[] { Number(IdLength), Number(0) }),
            .. folders.Select(f => Join(Number(0), store, Number(f)))]);
        return Join(Number(Version), Number(Flags), Number(0), [0], Number(0), Number(0), [0], Number((uint)list.Length), list, Number(0), restriction, Number(0));
    }

    /// <summary>The same definition without the chance bytes that Outlook leaves in its gaps when it stores a search again.</summary>
    public static byte[] Plain(byte[] definition, byte[] store) =>
        definition.AsSpan().StartsWith(Join(Number(Version), Number(Flags))) && Parse(definition, store) is { WithSubfolders: false } search
            ? Build(store, search.Folders, search.Restriction) : definition;

    /// <summary>Null when the definition is damaged, or has what no search of Thunderbird can have, such as a text to look for or folders of another file.</summary>
    public static (IReadOnlyList<uint> Folders, bool WithSubfolders, byte[] Restriction)? Parse(byte[] definition, byte[] store)
    {
        try
        {
            using var from = new BinaryReader(new MemoryStream(definition));
            if (from.ReadUInt32() != Version) return null;
            from.ReadUInt32();                                  // which of the parts are used
            if (from.ReadUInt32() != 0 || from.ReadByte() != 0 || from.ReadUInt32() != 0) return null;
            uint deep = from.ReadUInt32();
            if (deep > 1) return null;
            int names = from.ReadByte();                        // the names of the folders, only to be shown
            from.ReadBytes(2 * (names == 255 ? from.ReadUInt16() : names));
            uint size = from.ReadUInt32(), count = from.ReadUInt32();
            if (count > (uint)definition.Length || size != 8 + (ulong)count * (8 + IdLength)) return null;
            from.ReadUInt32();                                  // a gap: Outlook leaves chance bytes in it, as after each length
            for (uint i = 0; i < count; i++) { if (from.ReadUInt32() != IdLength) return null; from.ReadUInt32(); }
            var folders = new List<uint>();
            for (uint i = 0; i < count; i++)
            {
                if (from.ReadUInt32() != 0 || !from.ReadBytes(16).AsSpan().SequenceEqual(store)) return null;
                folders.Add(from.ReadUInt32());
            }
            if (from.ReadUInt32() != 0) return null;
            int left = definition.Length - (int)from.BaseStream.Position - 4;
            if (left < 4) return null;
            byte[] restriction = from.ReadBytes(left);
            return from.ReadUInt32() == 0 ? (folders, deep == 1, restriction) : null;
        }
        catch (EndOfStreamException) { return null; }
    }
}
