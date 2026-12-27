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
/// Reads a finished search folder by [MS-OXOSRCH] 2.2.1.2.8 and [MS-OXCDATA] 2.12, and asks both it and the criteria of
/// Thunderbird about sample mail. They must answer the same for every one. Nothing here comes from <see cref="OutlookSearch"/>,
/// so that a fault there is found. For a text it only shows that the definition asks what the criterion asks: whether every mail
/// gives the same answer is the work of <see cref="TextSearch"/>.
/// </summary>
internal static class SearchCheck
{
    private sealed record Sample(bool Read, bool Flagged, int Verb, int Priority, HashSet<string> Tags)
    {
        public string Subject { get; init; } = "";
        public string Name { get; init; } = "";
        public string Address { get; init; } = "";
    }
    private static readonly string[] Priorities = ["Lowest", "Low", "Normal", "High", "Highest"];
    private const int Reply = 102, ReplyAll = 103, Forward = 104;

    /// <param name="tag">The name of the tag for its key.</param>
    /// <returns>The folders that are searched, or null when the definition finds other mail or cannot be read.</returns>
    public static IReadOnlyList<uint>? Folders(byte[] definition, byte[] store, ushort? keywords, SearchTerms terms, Func<string, string> tag)
    {
        try
        {
            using var from = new BinaryReader(new MemoryStream(definition));
            if (from.ReadUInt32() != 0x1004 || from.ReadUInt32() != 0x48) return null;       // there are folders and a restriction, and nothing else
            if (from.ReadUInt32() != 0 || from.ReadByte() != 0 || from.ReadUInt32() != 0 || from.ReadUInt32() != 0 || from.ReadByte() != 0) return null;
            uint size = from.ReadUInt32(), count = from.ReadUInt32();
            if (size != 8 + 32ul * count) return null;
            from.ReadUInt32();
            for (uint i = 0; i < count; i++) if (from.ReadUInt64() != 24) return null;
            var folders = new List<uint>();
            for (uint i = 0; i < count; i++)
            {
                if (from.ReadUInt32() != 0 || !from.ReadBytes(16).AsSpan().SequenceEqual(store)) return null;
                folders.Add(from.ReadUInt32());
            }
            if (from.ReadUInt32() != 0) return null;
            Func<Sample, bool> found = Condition(from, keywords);
            if (from.ReadUInt32() != 0 || from.BaseStream.Position != definition.Length) return null;
            return Samples(terms, tag).All(m => found(m) == Wanted(terms, tag, m)) ? folders : null;
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException) { return null; }
    }

    private static Func<Sample, bool> Condition(BinaryReader from, ushort? keywords)
    {
        uint kind = from.ReadUInt32();
        if (kind is 0 or 1)
        {
            uint count = from.ReadUInt32();
            if (count > from.BaseStream.Length) throw new InvalidDataException();
            var all = new List<Func<Sample, bool>>();
            for (uint i = 0; i < count; i++) all.Add(Condition(from, keywords));
            return kind == 0 ? m => all.TrueForAll(c => c(m)) : m => all.Exists(c => c(m));
        }
        if (kind == 2) { var inner = Condition(from, keywords); return m => !inner(m); }
        uint how = from.ReadUInt32(), property = from.ReadUInt32();
        if (kind == 6)
        {
            uint mask = from.ReadUInt32();
            if (how > 1) throw new InvalidDataException();
            return m => ((Number(m, property) ?? 0) & mask) != 0 == (how == 1);
        }
        if (kind == 3)
        {
            // [MS-OXCDATA] 2.12.4: how much of the value (0 all, 1 a part, 2 the beginning), and without case.
            Func<Sample, string> field = property switch { 0x0037001F => m => m.Subject, 0x0042001F => m => m.Name, 0x0065001F => m => m.Address, _ => throw new InvalidDataException() };
            if (from.ReadUInt32() != property || how is not (0x10000 or 0x10001 or 0x10002)) throw new InvalidDataException();
            string text = Encoding.Unicode.GetString(from.ReadBytes(from.ReadUInt16()));
            if (text.IndexOf('\0') is var end && (end < 1 || end != text.Length - 1)) throw new InvalidDataException();
            return m => Matches(field(m), text[..end], (int)(how & 0xFFFF));
        }
        if (kind != 4 || how != 4) throw new InvalidDataException();         // "is equal to" is the only comparison that is written
        uint given = from.ReadUInt32();
        if (keywords is { } id && property == ((uint)id << 16 | 0x101F) && given == ((uint)id << 16 | 0x1F))
        {
            string name = Encoding.Unicode.GetString(from.ReadBytes(from.ReadUInt16()));
            if (!name.EndsWith('\0')) throw new InvalidDataException();
            return m => m.Tags.Contains(name[..^1]);
        }
        if (given != property) throw new InvalidDataException();
        uint value = from.ReadUInt32();
        return m => Number(m, property) == value;
    }

    private static bool Matches(string value, string text, int how) => how switch
    {
        0 => value.Equals(text, StringComparison.OrdinalIgnoreCase), 1 => value.Contains(text, StringComparison.OrdinalIgnoreCase), _ => value.StartsWith(text, StringComparison.OrdinalIgnoreCase),
    };

    // What a mail like this has in Outlook. Null when it has no such property.
    private static uint? Number(Sample m, uint property) => property switch
    {
        0x0E070003 => m.Read ? uint.MaxValue : uint.MaxValue - 1,           // PidTagMessageFlags: mfRead, beside others that must not count
        0x10900003 => m.Flagged ? 2 : null,                                 // PidTagFlagStatus, followupFlagged
        0x10810003 => m.Verb == 0 ? null : (uint)m.Verb,                    // PidTagLastVerbExecuted
        0x00170003 => m.Priority < 2 ? 0u : m.Priority == 2 ? 1u : 2u,      // PidTagImportance
        _ => throw new InvalidDataException(),
    };

    private static bool Wanted(SearchTerms terms, Func<string, string> tag, Sample m)
    {
        return terms.Any ? terms.Terms.Any(One) : terms.Terms.All(One);
        bool One(SearchTerm t) => (t.Attribute, t.Operator) switch
        {
            ("status", "is" or "isn't") => t.Operator == "is" == t.Value switch
            {
                "read" => m.Read, "flagged" => m.Flagged, "replied" => m.Verb is Reply or ReplyAll, _ => throw new InvalidDataException(),
            },
            ("priority", _) when Array.IndexOf(Priorities, t.Value) is >= 0 and var other => t.Operator switch
            {
                "is" => m.Priority == other, "isn't" => m.Priority != other, "is higher than" => m.Priority > other, "is lower than" => m.Priority < other, _ => throw new InvalidDataException(),
            },
            ("tag", "contains") => m.Tags.Contains(tag(t.Value)),
            ("tag", "doesn't contain") => !m.Tags.Contains(tag(t.Value)),
            ("subject", _) => Text(t, m.Subject),
            ("from", _) => Text(t, m.Name, m.Address),
            _ => throw new InvalidDataException(),
        };
        static bool Text(SearchTerm t, params string[] values) => t.Operator switch
        {
            "contains" => values.Any(v => Matches(v, t.Value, 1)), "doesn't contain" => !values.Any(v => Matches(v, t.Value, 1)),
            "is" => values.Any(v => Matches(v, t.Value, 0)), "isn't" => !values.Any(v => Matches(v, t.Value, 0)),
            "begins with" => values.Any(v => Matches(v, t.Value, 2)), _ => throw new InvalidDataException(),
        };
    }

    // Texts that a criterion finds and texts that it just misses, alone and with those of the other criteria.
    private static List<string> Texts(SearchTerms terms, string attribute)
    {
        var asked = terms.Terms.Where(t => t.Attribute == attribute).ToList();
        var found = new List<string> { "" };
        if (asked.Count == 0) return found;
        string all = string.Join(' ', asked.Where(t => t.Operator is "contains" or "is" or "begins with").OrderBy(t => t.Operator == "contains").Select(t => t.Value).Distinct());
        found.Add(all);
        foreach (string text in asked.Select(t => t.Value).Distinct())
        {
            found.AddRange([text, text.ToUpperInvariant(), text.ToLowerInvariant(), "~" + text, text + "~", text[1..], text[..^1], all + text]);
            // Each letter counts.
            for (int i = 0; i < text.Length; i++) found.Add(text[..i] + '\u0001' + text[(i + 1)..]);
        }
        return found.Distinct().ToList();
    }

    // Every state, each with the tags that fulfil all criteria or none, and with one of them the other way round.
    private static IEnumerable<Sample> Samples(SearchTerms terms, Func<string, string> tag)
    {
        var asked = terms.Terms.Where(t => t.Attribute == "tag").ToList();
        var names = asked.Select(t => tag(t.Value)).ToHashSet();
        var sets = new List<HashSet<string>> { new(), names };
        foreach (bool with in new[] { true, false })
        {
            var some = asked.Where(t => t.Operator == "contains" == with).Select(t => tag(t.Value)).ToHashSet();
            sets.Add(some);
            foreach (string name in names) { var other = new HashSet<string>(some); if (!other.Remove(name)) other.Add(name); sets.Add(other); }
        }
        var states = (from tags in sets from read in new[] { false, true } from flagged in new[] { false, true } from verb in new[] { 0, Reply, ReplyAll, Forward }
            from priority in Enumerable.Range(0, Priorities.Length) select new Sample(read, flagged, verb, priority, tags)).ToList();
        List<string> subjects = Texts(terms, "subject"), authors = Texts(terms, "from");
        if (subjects.Count == 1 && authors.Count == 1) return states;
        // Where the text decides, one state that fulfils the rest and one that does not are enough.
        var few = states.Where(m => m.Verb is 0 or Reply && m.Priority is 1 or 2 or 3).ToList();
        string subject = subjects.Count > 1 ? subjects[1] : "", author = authors.Count > 1 ? authors[1] : "";
        return states.SelectMany(m => new[] { m, m with { Subject = subject, Name = author }, m with { Subject = subject, Address = author } })
            .Concat(few.SelectMany(m => subjects.SelectMany(t => new[] { m with { Subject = t }, m with { Subject = t, Name = author } })))
            .Concat(few.SelectMany(m => authors.SelectMany(t => new[] { m with { Name = t }, m with { Address = t }, m with { Subject = subject, Name = t }, m with { Subject = subject, Address = t } })));
    }
}
