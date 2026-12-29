// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Globalization;
using System.Text;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Contacts;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Mork;
using Mail2Pst.Core.Msf;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.SavedSearches;
using static Mail2Pst.Fuzz.Harness;

namespace Mail2Pst.Fuzz;

/// <summary>Settings, the index of a folder, contacts as text, and saved searches.</summary>
internal static class TextTargets
{
    // ---- prefs.js, names of tags, Outlook's list of categories -----------------------------------------

    public static void Settings(byte[] data)
    {
        string text = Text(data);
        // Property "no exception": no text makes a reader of the settings fail.
        var tags = PrefsTagReader.ParseText(text);
        PrefsTagReader.ParseColors(text);
        PrefsAccountReader.ParseText(text);
        CalendarRegistryReader.ParseText(text);
        AddressBookRegistryReader.Parse(text);

        // Property "settings.isolation": a damaged line costs only that line.
        const string kept = "user_pref(\"mailnews.tags.zz9.tag\", \"Kept\");";
        Check(PrefsTagReader.ParseText(text + "\n" + kept).GetValueOrDefault("zz9") == "Kept", "settings.isolation", "a tag after the text is gone");
        if (!text.Contains("zz9")) Check(PrefsTagReader.ParseText(kept + "\n" + text).GetValueOrDefault("zz9") == "Kept", "settings.isolation", "a tag before the text is gone");

        // Property "settings.quote": what is written as a setting is read as the same. NUL has no form that Thunderbird reads.
        string value = text.Replace("\0", "");
        string quoted = PrefsJsEscape.Quote(value);
        Check(PrefsJsEscape.TryUnescape(quoted[1..^1], out string back) && back == value, "settings.quote", $"{Short(value)} became {Short(back)}");
        if (value.Length > 0)
            Check(PrefsTagReader.ParseText($"user_pref(\"mailnews.tags.k.tag\", {quoted});").GetValueOrDefault("k") == value, "settings.quote", "the reader of tags has another value", "tag");

        // Property "settings.escape": the codes mean what they mean in Thunderbird (libpref/parser), read here by other code.
        string raw = text.Split('\r', '\n')[0];
        bool ours = PrefsJsEscape.TryUnescape(raw, out string read), theirs = Unescape(raw) is not null;
        Check(ours == theirs && (!ours || read == Unescape(raw)), "settings.escape", $"{Short(raw)} is {(ours ? Short(read) : "refused")} and should be {Short(Unescape(raw))}");

        // Property "settings.agree": the readers of tags and of accounts take the same value from the same text.
        string line = "\", \"" + raw + "\");";
        bool asTag = PrefsTagReader.ParseText("user_pref(\"mailnews.tags.k.tag" + line).TryGetValue("k", out string? tag);
        string? account = PrefsAccountReader.ParseText("user_pref(\"mail.server.server1.directory-rel\", \"[ProfD]Mail/a\");\nuser_pref(\"mail.server.server1.name" + line).Values.SingleOrDefault()?.Name;
        Check(asTag ? tag == account : string.IsNullOrEmpty(account), "settings.agree", $"tag {Short(tag)}, account {Short(account)}");

        // Property "tags.key": the key of a category gives its name back, and no other key gives one that would be written otherwise.
        if (value.Length > 0) Check(TagTable.Encode(value) is { } key && TagTable.Decode(key) == value, "tags.key", Short(value));
        TagTable.Decode(text);

        // Property "categories.list": a category in Outlook's list has the name that was put in.
        List<string> names = value.Split('\n').Where(n => n.Length > 0 && CategoryListXml.CanHold(n)).Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToList();
        IReadOnlySet<string> listed = CategoryListXml.ReadNames(CategoryListXml.Append("", names.Select((n, i) => (n, i % 25 + 1)).ToList()));
        foreach (string name in names) Check(listed.Contains(name), "categories.list", Short(name));
        try { CategoryListXml.ReadNameToColourIndex(text, true); } catch (FormatException) { }
    }

    // Written from the rules of the parser in Thunderbird, not from ours: \" \' \\ \n \r \xHH \uHHHH, no NUL, and only whole pairs.
    private static string? Unescape(string raw)
    {
        var text = new StringBuilder();
        char high = '\0';
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '\0') return null;         // Thunderbird 162.0 and 153.9.0 stop reading the file here
            bool code = false;
            if (c == '\\')
            {
                if (++i == raw.Length) return null;
                const string plain = "\"'\\nr", means = "\"'\\\n\r";
                if (plain.IndexOf(raw[i]) is >= 0 and var at) c = means[at];
                else if (raw[i] is 'x' or 'u')
                {
                    int digits = raw[i] == 'x' ? 2 : 4, number = 0;
                    for (int d = 0; d < digits; d++)
                    {
                        if (++i == raw.Length || !char.IsAsciiHexDigit(raw[i])) return null;
                        number = number * 16 + Convert.ToInt32(raw[i].ToString(), 16);
                    }
                    if (number == 0) return null;
                    (c, code) = ((char)number, true);
                }
                else return null;
            }
            if (code && char.IsSurrogate(c))
            {
                if (char.IsHighSurrogate(c) == (high != '\0')) return null;
                if (char.IsHighSurrogate(c)) { high = c; continue; }
                text.Append(high).Append(c);
                high = '\0';
                continue;
            }
            if (high != '\0') return null;
            text.Append(c);
        }
        return high == '\0' ? text.ToString() : null;
    }

    // ---- .msf --------------------------------------------------------------------------------------------

    public static void Index(byte[] data)
    {
        // Property "no exception": a damaged index is refused with MorkFormatException and nothing else.
        try { MsfMessageReader.Read(MorkReader.Parse(new MemoryStream(data))); } catch (MorkFormatException) { }

        var from = new Fields(data);
        using var scratch = new Scratch();
        // Property "msf.name": the name that the export writes for a folder is the one that is read. A folder has a name, and Thunderbird has no NUL in it.
        string name = from.Text().Replace("\0", "");
        if (name.Length > 0)
        {
            string? read = MsfFolderName.Read(scratch.File("a.msf", MsfIndexWriter.Build(name)), "a", out bool readable);
            Check(readable && read == name, "msf.name", $"{Short(name)} became {Short(read)}");
        }
        // Property "msf.search": the same for a saved search.
        string terms = from.Text().Replace("\0", ""), scope = from.Text().Replace("\0", "");
        if (terms.Length > 0 && scope.Trim('|').Length > 0)
        {
            SavedSearch? search = SavedSearch.Read(scratch.File("b.msf", MsfIndexWriter.Search("n", terms, scope, true)));
            Check(search is { Online: true } && search.Terms == terms && search.Folders.SequenceEqual(scope.Split('|', StringSplitOptions.RemoveEmptyEntries)), "msf.search", $"{Short(terms)} became {Short(search?.Terms)}");
        }

        // Property "msf.rows": every value that is written for a mail is read, also when a later group of changes sets it. Written here by other code.
        string[] columns = ["flags", "keywords", "message-id", "storeToken", "priority", "label", "junkscore", "msgOffset"];
        var rows = new SortedDictionary<int, Dictionary<string, string>>();
        var index = new StringBuilder("// <!-- <mdb:mork:z v=\"1.4\"/> -->\n< <(a=c)> // (f=iso-8859-1)\n (80=ns:msg:db:row:scope:msgs:all)(81=ns:msg:db:table:kind:msgs)");
        for (int i = 0; i < columns.Length; i++) index.Append($"({0x90 + i:X}={columns[i]})");
        index.Append(">\n{1:^80 {(k^81:c)(s=9)} }\n");
        for (int n = 0; n < 12 && !from.AtEnd; n++)
        {
            int id = from.Byte() % 5 + 1, column = from.Byte() % columns.Length;
            string value = columns[column] switch
            {
                "flags" => from.Number(65536).ToString("x"), "priority" or "label" or "junkscore" or "msgOffset" => from.Number(65536).ToString(CultureInfo.InvariantCulture),
                _ => from.Text(),
            };
            if (!rows.TryGetValue(id, out var row)) rows[id] = row = [];
            row[columns[column]] = value;
            string change = $"{{1:^80 [{id:X}(^{0x90 + column:X}={Cell(value)})]}}\n";
            index.Append(n % 3 == 2 ? $"@$${{{n:X}{{@\n{change}@$$}}{n:X}}}@\n" : change);
        }
        List<MsfMessage> mails = MsfMessageReader.Read(MorkReader.Parse(new MemoryStream(Encoding.ASCII.GetBytes(index.ToString())))).Messages.ToList();
        Check(mails.Count == rows.Count, "msf.rows", $"{rows.Count} rows became {mails.Count}", "count");
        foreach (var (id, row) in rows)
        {
            MsfMessage mail = mails.Single(m => m.RowId == id.ToString("X"));
            void Same(string column, string got, string none = "") { string put = row.GetValueOrDefault(column) ?? ""; if (put.Length == 0) put = none; Check(put == got, "msf.rows", $"{column}: {Short(put)} became {Short(got)}", column); }
            Same("flags", ((uint)mail.RawFlags).ToString("x"), "0");
            Same("message-id", mail.MessageId ?? "");
            Same("storeToken", mail.StoreName ?? "");
            Same("priority", mail.Priority?.ToString(CultureInfo.InvariantCulture) ?? "");
            Same("junkscore", mail.JunkScore?.ToString(CultureInfo.InvariantCulture) ?? "");
            Same("msgOffset", mail.MsgOffset?.ToString(CultureInfo.InvariantCulture) ?? "");
            Check((row.GetValueOrDefault("keywords") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct().SequenceEqual(mail.Keywords), "msf.rows", "keywords", "keywords");
        }

        static string Cell(string value)
        {
            var text = new StringBuilder();
            foreach (byte b in Encoding.UTF8.GetBytes(value))
                if (b is < 0x20 or > 0x7E or (byte)'$') text.Append('$').Append(b.ToString("X2"));
                else text.Append((char)b is ')' or '\\' ? "\\" : "").Append((char)b);
            return text.ToString();
        }
    }

    // ---- vCard -------------------------------------------------------------------------------------------

    public static void Card(byte[] data)
    {
        string text = Text(data);
        List<VCardLine>? lines;
        try { if ((lines = VCardText.Parse(text)) is null && (lines = VCardText.Parse(text = "BEGIN:VCARD\r\n" + text + "\r\nEND:VCARD")) is null) return; }
        catch (FormatException) { return; }      // Bytes that are not in the set that the card names. The reader reports the card.

        // Property "vcard.fold": where a line is folded says nothing (RFC 6350, 3.2). In 2.1 it can, with quoted-printable.
        // The word itself can be folded.
        string whole = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n ", "").Replace("\n\t", "");
        if (!whole.Contains("QUOTED-PRINTABLE", StringComparison.OrdinalIgnoreCase) && data.Length > 0)
        {
            int every = data[^1] % 60 + 2;
            var folded = new StringBuilder();
            foreach (string line in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                for (int i = 0; i < line.Length; i++)
                    folded.Append(i > 1 && i % every == 0 && !char.IsLowSurrogate(line[i]) ? "\r\n " : "").Append(line[i]);
                folded.Append("\r\n");
            }
            List<VCardLine>? again = VCardText.Parse(folded.ToString());
            Check(again is not null && again.Select(l => (l.Group, l.Name, l.Value)).SequenceEqual(lines.Select(l => (l.Group, l.Name, l.Value))), "vcard.fold", $"folded after {every}");
        }

        // Property "vcard.escape": text that is written with the escapes of RFC 6350 is read as it was.
        string plain = text.Replace("\r\n", "\n").Replace('\r', '\n'), written = plain.Replace("\\", "\\\\").Replace(",", "\\,").Replace(";", "\\;").Replace("\n", "\\n");
        Check(VCardText.Unescape(written).Replace("\r\n", "\n") == plain && VCardText.Split(written, ';').Count == 1 && VCardText.Split(written, ',').Count == 1, "vcard.escape", Short(plain));

        // Property "vcard.nothing-lost": what a line says is somewhere in the contact, or there is a warning.
        var warnings = new List<string>();
        ContactRecord card = new VCardContactMapper().Map(lines, "c1", warnings);
        if (warnings.Count > 0) return;
        List<string> all = Strings(card).Concat(card.Places.Values.OfType<string>()).Select(Even).ToList();   // a car phone has only a place in Outlook
        foreach (VCardLine line in lines)
        {
            IEnumerable<string> parts = line.Name switch
            {
                "FN" or "NOTE" or "TITLE" or "ROLE" or "URL" or "IMPP" or "LANG" or "TZ" or "GEO" or "RELATED" or "KEY" => [line.Text],
                "EMAIL" => [Without(line.Text.Trim(), "mailto:")],
                "TEL" => [Without(line.Text.Trim(), "tel:")],
                "NICKNAME" or "CATEGORIES" => VCardText.Split(line.Value, ',').Select(VCardText.Unescape),
                "N" or "ORG" or "ADR" => VCardText.Split(line.Value, ';').SelectMany(p => line.Name == "ORG" ? [p] : VCardText.Split(p, ',')).Select(VCardText.Unescape),
                "" => VCardText.Unescape(line.Raw).Any(char.IsLetterOrDigit) && !(line.Raw.IndexOf(':') == line.Raw.Length - 1) ? [line.Raw] : [],   // "item1.:" and ".;a:" say nothing
                _ when line.Name.StartsWith("X-", StringComparison.Ordinal) && line.Name is not ("X-ABLABEL" or "X-ABDATE" or "X-ANNIVERSARY") => [line.Text],
                _ => [],
            };
            foreach (string part in parts)
                if (Even(part) is { Length: > 0 } value)
                    Check(all.Exists(s => s.Contains(value, StringComparison.Ordinal)) || all.Exists(s => s.Contains(Even(line.Raw), StringComparison.Ordinal)),
                        "vcard.nothing-lost", $"{line.Name}: {Short(part)}", line.Name.StartsWith("X-", StringComparison.Ordinal) ? "X" : line.Name);
        }

        static string Without(string text, string start) => text.StartsWith(start, StringComparison.OrdinalIgnoreCase) ? text[start.Length..] : text;
    }

    // White space at the ends and the kind of line end are not looked at.
    private static string Even(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    internal static IEnumerable<string> Strings(object? value) => value switch
    {
        null => [],
        string text => [text],
        byte[] => [],
        System.Collections.IEnumerable list => list.Cast<object?>().SelectMany(Strings),
        _ when value.GetType().Namespace == "Mail2Pst.Core.Models" && !value.GetType().IsEnum => value.GetType().GetProperties().Where(p => p.GetIndexParameters().Length == 0).SelectMany(p => Strings(p.GetValue(value))),
        _ => [],
    };

    // ---- Saved searches ----------------------------------------------------------------------------------

    public static void Search(byte[] data)
    {
        using var scratch = new Scratch();
        // Property "no exception", for the list of a profile.
        SavedSearch.ReadList(scratch.File("raw.dat", data), out _);

        // Property "search.list": every search of a list is read as it is written, whatever the one before it says.
        var from = new Fields(data);
        var put = new List<(string Address, string Terms, string[] Folders, bool Online)>();
        for (int n = 0; n < 6 && !from.AtEnd; n++)
            put.Add(("mailbox://nobody@Local%20Folders/s" + n, from.Line(), from.Line().Split('|', StringSplitOptions.RemoveEmptyEntries), from.Byte() % 2 == 1));
        string list = "version=1\n" + string.Concat(put.Select(s => $"uri={s.Address}\nsearchFolderFlag=0\nscope={string.Join('|', s.Folders)}\nterms={s.Terms}\nsearchOnline={(s.Online ? "true" : "false")}\n"));
        IReadOnlyList<SavedSearch> read = SavedSearch.ReadList(scratch.File("virtualFolders.dat", Utf8.GetBytes(list)), out bool valid);
        Check(valid && read.Count == put.Count, "search.list", $"{put.Count} became {read.Count}", "count");
        foreach (var (was, got) in put.Zip(read))
            Check(was.Address == got.Address && was.Terms == got.Terms && was.Folders.SequenceEqual(got.Folders) && was.Online == got.Online, "search.list", $"{Short(was.Terms)} became {Short(got.Terms)}");

        foreach (string text in put.Select(s => s.Terms).Prepend(Text(data)))
        {
            // Property "search.keep": with no other key for a tag, the text stays as it is.
            Check(SearchTerms.WithTags(text, _ => null) == text, "search.keep", Short(text));
            if (SearchTerms.Parse(text) is not { } terms) continue;
            // Property "search.agree": criteria that Outlook gets come back as the same ones. The order and "and" or "or" count.
            if (OutlookSearch.Translate(terms, key => key.Contains('\0') || key.Contains('"') || key.Contains(')') ? null : "n" + key, 0x8001, _ => true) is not { } restriction) continue;
            string? back = OutlookSearch.Back(restriction, 0x8001, name => name[1..], text);
            SearchTerms? again = back is null ? null : SearchTerms.Parse(back);
            Check(again is not null && again.Terms.Select(t => (t.Attribute, t.Operator, t.Value)).SequenceEqual(terms.Terms.Select(t => (t.Attribute, t.Operator, t.Value))) &&
                (terms.Terms.Count < 2 || again.Any == terms.Any), "search.agree", $"{Short(text)} became {Short(back)}");
            // Property "search.definition": the definition that is stored is read as it was built.
            byte[] store = data.Length >= 16 ? data[..16] : new byte[16];
            uint[] folders = Enumerable.Range(0, data.Length % 5).Select(i => (uint)(0x8022 + 32 * i)).ToArray();
            Check(OutlookSearch.Parse(OutlookSearch.Build(store, folders, restriction), store) is { } parsed && parsed.Folders.SequenceEqual(folders) && parsed.Restriction.AsSpan().SequenceEqual(restriction), "search.definition", Short(text));
        }

        // Property "no exception", for a definition and criteria that something else wrote.
        OutlookSearch.Parse(data, new byte[16]);
        OutlookSearch.Back(data, 0x8001, name => name);
    }
}
