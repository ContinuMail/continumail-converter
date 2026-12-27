// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Contacts;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>
/// Writes a contact as the vCard 4.0 that Thunderbird stores. What the import put into fields goes back to the lines that
/// it came from. A field that says more about a value than Outlook can counts only while that value is still the same.
/// </summary>
public static partial class VCardWriter
{
    /// <param name="Rows">What Thunderbird keeps beside the vCard, by name.</param>
    /// <param name="Outdated">How many fields of the import no longer fit. They are among the rows, as they are.</param>
    internal sealed record Card(string Text, IReadOnlyDictionary<string, string> Rows, int Outdated);

    /// <summary>One line. The value has its escapes.</summary>
    private sealed record Item(string Name, string Value, params (string Key, string Value)[] Parameters)
    {
        public string? Group { get; set; }
        public bool Kept { get; init; }      // from a field with the original line
        public bool PartsAreText { get; init; }     // an address of which Outlook had only the text
        public string Text => VCardText.Unescape(Value).Trim();
    }

    private static readonly (string Row, string Name)[] Messengers =
        [("_GoogleTalk", "Google Talk"), ("_AimScreenName", "AIM"), ("_Yahoo", "Yahoo"), ("_Skype", "Skype"), ("_QQ", "QQ"), ("_MSN", "MSN"), ("_ICQ", "ICQ"), ("_JabberId", "XMPP"), ("_IRC", "IRC")];

    // Places of Outlook, the kind that the line gets, and the name of the field for a further one.
    private static readonly (int Place, string[] Types, string Name)[] Phones =
    [
        (0x3A1A, ["x-primary"], "Primary phone"), (0x3A57, ["main-number", "work"], "Company phone"), (0x3A1E, ["car"], "Car phone"), (0x3A2D, ["isdn"], "ISDN"), (0x3A4B, ["textphone"], "Text phone"),
        (0x3A2E, ["x-assistant"], "Assistant phone"), (0x3A02, ["x-callback"], "Callback phone"), (0x3A1D, ["x-radio"], "Radio phone"), (0x3A2C, ["x-telex"], "Telex"),
    ];

    /// <summary>The vCard alone. <see cref="AddressBookWriter"/> also writes what Thunderbird keeps beside it.</summary>
    public static string Write(ContactRecord contact) => Make(contact).Text;

    internal static Card Make(ContactRecord c)
    {
        // The original lines first, then without their order of preference, then none of them.
        for (int kept = 2; ; kept--)
        {
            Card card = Make(c, kept);
            if (kept == 0 || SaysTheSame(c, card)) return card;
        }
    }

    private static Card Make(ContactRecord c, int kept)
    {
        var fields = new Fields(c.UserFields);
        List<Item> lines = Lines(c, fields);
        var rows = new Dictionary<string, string>(StringComparer.Ordinal);
        int outdated = 0;

        foreach (var (row, name) in Messengers)
            foreach (UserField f in fields.Take($"^{name}$")) AddRow(row, f.Value);
        foreach (UserField f in fields.Take("^Family name$")) AddRow("FamilyName", f.Value);
        foreach (UserField f in fields.Take("^Preferred mail format$")) AddRow("PreferMailFormat", f.Value switch { "Plain text" => "1", "HTML" => "2", _ => f.Value });
        // A name in capitals is one of a vCard, and every other name one of the address book.
        foreach (UserField f in fields.Take(@"^[A-Z][A-Z0-9-]*( \d+)?$"))
            lines.Add(new(f.Name.Split(' ')[0], f.Name.StartsWith("X-", StringComparison.Ordinal) ? Escape(f.Value).Replace("\\,", ",") : Escape(f.Value)));

        foreach (var (name, value) in fields.Take(@"^.+ details( \d+)?$").SelectMany(f => f.Value.Split("\r\n").Select(v => (f.Name, v))))
        {
            VCardLine? raw = name.StartsWith("Photo details", StringComparison.Ordinal) ? null : (VCardText.Parse($"BEGIN:VCARD\r\n{value}\r\nEND:VCARD") ?? []).FirstOrDefault(l => l.Name.Length > 0);
            if (raw is null && name.StartsWith("Photo details", StringComparison.Ordinal) && lines.FindIndex(l => l.Name == "PHOTO") is >= 0 and var photo)
                lines[photo] = lines[photo] with { Parameters = [.. lines[photo].Parameters, .. value.Split(';').Select(p => p.Split('=', 2)).Where(p => p.Length == 2 && Token(p[0])).Select(p => (p[0], p[1]))] };
            else if (raw is not null && kept > 0 && Find(raw) is >= 0 and var at) lines[at] = Original(raw, lines[at], kept == 2);
            else { AddRow(name, value); outdated++; }
        }
        int Find(VCardLine raw)
        {
            string wanted = Meaning(raw, false), text = Meaning(raw, true);
            return lines.FindIndex(l => !l.Kept && Meaning(Read(l), l.PartsAreText) == (l.PartsAreText ? text : wanted));
        }

        Preferred(lines);
        int group = 0;
        foreach (UserField label in fields.Take(@"^Label( \d+)?$"))
            foreach (string value in label.Value.Split("\r\n") is { Length: > UserFieldWriter.MaxAlike } many && many.All(v => v.Contains(": ")) ? many : [label.Value])
            {
                // "the value: its label", and the value can have a colon too.
                Item? of = lines.Where(l => l.Name != "X-ABLABEL" && value.StartsWith((l.Name == "PHOTO" ? "Photo" : l.Text) + ": ", StringComparison.Ordinal)).MaxBy(l => l.Name == "PHOTO" ? 5 : l.Text.Length);
                if (of is null && value.Contains(": ")) { AddRow(label.Name, value); outdated++; continue; }
                string said = of is null ? value : value[((of.Name == "PHOTO" ? "Photo" : of.Text).Length + 2)..];
                if (of is not null && of.Group is null)
                {
                    do group++; while (lines.Exists(l => l.Group == $"ITEM{group}"));
                    of.Group = $"ITEM{group}";
                }
                lines.Insert(of is null ? lines.Count : lines.IndexOf(of) + 1, new("X-ABLABEL", Escape(said)) { Group = of?.Group });
            }

        foreach (UserField f in fields.Take("")) AddRow(f.Name, f.Value);

        var text = new StringBuilder("BEGIN:VCARD\r\nVERSION:4.0\r\n");
        foreach (Item line in lines) Fold(text, Whole(line));
        return new(text.Append(End).ToString(), rows, outdated);

        void AddRow(string name, string value)
        {
            string free = name;
            for (int i = 2; !rows.TryAdd(free, value); i++) free = $"{name} {i}";
        }
    }

    private const string End = "END:VCARD\r\n";

    /// <summary>The card with further lines and its ID at the end.</summary>
    internal static string With(string card, IEnumerable<string> more, string uid)
    {
        var text = new StringBuilder(card, 0, card.Length - End.Length, card.Length + 100);
        foreach (string line in more)
        {
            text.EnsureCapacity((int)Math.Min(int.MaxValue, text.Length + line.Length + line.Length / 74 * 3L + 200));
            Fold(text, line);
        }
        Fold(text, "UID:" + Escape(uid));
        return text.Append(End).ToString();
    }

    /// <summary>The card of these lines.</summary>
    internal static string Folded(IEnumerable<string> lines)
    {
        var text = new StringBuilder();
        foreach (string line in lines) Fold(text, line);
        return text.ToString();
    }

    private static List<Item> Lines(ContactRecord c, Fields fields)
    {
        var l = new List<Item>();
        void Add(string name, string? text, params string[] types) { if (!string.IsNullOrWhiteSpace(text)) l.Add(new(name, Escape(text), types.Length == 0 ? [] : [("TYPE", string.Join(',', types))])); }
        IEnumerable<string> Again(string name, int from = 2) => fields.Numbered(name, from);

        Add("FN", c.DisplayName);
        foreach (string further in Again("Display name")) Add("FN", further);
        string[] name = new[] { c.Surname, c.GivenName, c.MiddleName, c.NamePrefix, c.NameSuffix }.Select(p => Part(p ?? "")).ToArray();
        if (name.Any(p => p.Length > 0)) l.Add(new("N", string.Join(';', name)));
        foreach (string further in Again("Name")) l.Add(new("N", OneLine(further)));
        if (!string.IsNullOrWhiteSpace(c.Nickname)) l.Add(new("NICKNAME", string.Join(',', c.Nickname.Split(", ").Select(Escape))));
        Company(c.CompanyName, c.Department);
        foreach (string further in Again("Company")) { string[] units = further.Split("; ", 2); Company(units[0], units.ElementAtOrDefault(1)); }
        void Company(string? company, string? units)
        {
            // Thunderbird does not escape a semicolon in the only part when it saves the card, and then reads two.
            if (!string.IsNullOrWhiteSpace(company) || !string.IsNullOrWhiteSpace(units)) l.Add(new("ORG", string.Join(';', (units?.Split("; ") ?? (company!.Contains(';') ? [""] : [])).Prepend(company ?? "").Select(Part))));
        }
        foreach (string title in Again("Job title").Prepend(c.JobTitle ?? "")) Add("TITLE", title);
        foreach (string role in Again("Profession").Prepend(c.Profession ?? "")) Add("ROLE", role);
        foreach (string mail in c.Emails.Concat(Again("E-mail", 4))) Add("EMAIL", mail);

        // The import also shows one of the numbers that have no place as the other phone.
        var over = new List<string>();
        void Phone(string field, string[] types, params string?[] numbers)
        {
            List<string> further = Again(field, numbers.Length + 1).ToList();
            if (field is "Business phone" or "Home phone" or "Mobile phone") over.AddRange(further);
            foreach (string? number in numbers.Concat(further))
                if (!string.IsNullOrWhiteSpace(number)) l.Add(new("TEL", Escape(number), types.Length == 0 ? [("VALUE", "TEXT")] : [("VALUE", "TEXT"), ("TYPE", string.Join(',', types))]));
        }
        Phone("Business phone", ["work"], c.BusinessPhone, c.BusinessPhone2);
        Phone("Home phone", ["home"], c.HomePhone, c.HomePhone2);
        Phone("Mobile phone", ["cell"], c.MobilePhone);
        Phone("Pager", ["pager"], c.PagerNumber);
        Phone("Business fax", ["work", "fax"], c.BusinessFax);
        Phone("Home fax", ["home", "fax"], c.HomeFax);
        Phone("Fax", ["fax"], c.OtherFax);
        Phone("Other phone", [], c.OtherPhone is { } other && over.Contains(other) ? null : c.OtherPhone);
        foreach (var (place, types, field) in Phones) Phone(field, types, c.Places.GetValueOrDefault(place));

        bool copied = false;
        foreach (var (kind, type, address) in new[] { ("Business", "work", c.BusinessAddress), ("Home", "home", c.HomeAddress), ("Other", "", c.OtherAddress) })
        {
            string? extension = fields.First(kind + " address extension");
            if (address is not null && !(kind == "Other" && copied))
            {
                bool above = !string.IsNullOrEmpty(extension) && (address.Street == extension || address.Street?.StartsWith(extension + "\r\n", StringComparison.Ordinal) == true);
                if (above) Address(address, extension, address.Street![extension!.Length..].TrimStart('\r', '\n'));
                else { if (extension is not null) fields.Return(kind + " address extension", extension); Address(address, address.Extended, address.Street); }
            }
            else if (extension is not null) fields.Return(kind + " address extension", extension);
            foreach (string further in Again(kind + " address"))
                if (!copied && kind != "Other" && c.OtherAddress is { } same && same.ToString() == further) { copied = true; Address(same, same.Extended, same.Street, true); }
                else Address(new() { Street = further }, null, further, true);

            void Address(PostalAddress a, string? extended, string? street, bool text = false) =>
                l.Add(new("ADR", string.Join(';', Part(a.PoBox ?? ""), Part(extended ?? ""), Street(street ?? ""), Part(a.City ?? ""), Part(a.State ?? ""), Part(a.PostalCode ?? ""), Part(a.Country ?? "")),
                    type.Length == 0 ? [] : [("TYPE", type)]) { PartsAreText = text });
        }

        foreach (string page in Again("Web page").Prepend(c.Webpage ?? "")) Add("URL", page, "work");
        foreach (string page in Again("Personal web page").Prepend(c.PersonalHomePage ?? "")) Add("URL", page, "home");
        Add("URL", c.Places.GetValueOrDefault(0x3A4C));        // the FTP site
        // The name in a messenger is also shown as the address for messages.
        if (!Messengers.Any(m => fields.Has(m.Name, c.InstantMessaging))) Add("IMPP", c.InstantMessaging);
        foreach (string further in Again("IM address")) Add("IMPP", further);
        foreach (string language in Again("Language").Prepend(c.Language ?? "")) Add("LANG", language);

        Day("BDAY", c.Birthday, "Birthday");
        Day("ANNIVERSARY", c.Anniversary, "Anniversary");
        void Day(string line, DateTimeOffset? day, string field)
        {
            string? raw = fields.First(field);
            Item? now = day is not { } d ? null : new(line, d.Year == ContactRecord.NoYear ? $"--{d:MMdd}" : d.ToString("yyyyMMdd", CultureInfo.InvariantCulture), ("VALUE", "DATE"));
            Item? was = raw is null ? null : new(line, Escape(raw));
            string stored = was is null ? "" : Meaning(Read(was), false);
            if (now is not null && stored == Meaning(Read(now), false)) now = raw!.StartsWith("1604", StringComparison.Ordinal) ? now : was;                            // with a time, or in another form
            else if (now is null && was is not null && stored.Length == 0) now = was with { Parameters = Regex.IsMatch(raw!, @"^[\d-]+$") ? [] : [("VALUE", "TEXT")] };   // no whole day
            else if (raw is not null) fields.Return(field, raw);
            if (now is not null) l.Add(now);
        }

        Add("GENDER", c.Gender switch { 1 => "F", 2 => "M", _ => null });
        foreach (UserField f in fields.Take(@"^Gender( \d+)?$")) Add("GENDER", f.Value);
        Add("NOTE", c.Notes);
        List<string> categories = TagIdentity.Exact(c.Categories, fields.Take(@"^Category( \d+)?$").Select(f => f.Value).ToList());
        if (categories.Count > 0) l.Add(new("CATEGORIES", string.Join(',', categories.Select(Escape))));
        for (int i = 0; i < 4; i++)
            foreach (string custom in Again($"Custom {i + 1}").Prepend(c.Custom[i] ?? "")) Add($"X-CUSTOM{i + 1}", custom);
        foreach (var (place, relation) in new[] { (0x3A48, "Spouse"), (0x3A4E, "Manager"), (0x3A30, "Assistant") })
            foreach (string person in Again(relation).Prepend(c.Places.GetValueOrDefault(place) ?? "")) Related(relation.ToLowerInvariant(), person);
        foreach (string child in c.Children) Related("child", child);
        void Related(string type, string? who) { if (!string.IsNullOrWhiteSpace(who)) l.Add(new("RELATED", Escape(who), ("TYPE", type), ("VALUE", "TEXT"))); }
        foreach (UserField f in fields.Take(@"^Related to( \d+)?$")) l.Add(new("RELATED", Escape(f.Value), Uri(f.Value) ? [] : [("VALUE", "TEXT")]));
        foreach (var (place, line, field) in new[] { (0x802C, "X-PHONETIC-FIRST-NAME", "Phonetic first name"), (0x802D, "X-PHONETIC-LAST-NAME", "Phonetic last name") })
        {
            string? there = c.Places.GetValueOrDefault(place);
            Add(line, there);
            if (there is not null && fields.Has(field, there)) fields.First(field);
        }
        foreach (string hobby in Again("Hobbies").Prepend(c.Places.GetValueOrDefault(0x3A43) ?? "")) Add("HOBBY", hobby);
        foreach (string address in Again("Free/busy address").Prepend(c.Places.GetValueOrDefault(0x80D8) ?? "")) Add("FBURL", address);
        foreach (UserField f in fields.Take(@"^Time zone( \d+)?$")) Add("TZ", f.Value);
        foreach (UserField f in fields.Take(@"^Geographic position( \d+)?$")) Add("GEO", f.Value);
        foreach (UserField f in fields.Take(@"^Changed$")) Add("REV", f.Value);
        foreach (byte[] certificate in c.Certificates) l.Add(new("KEY", Escape("data:application/pkix-cert;base64," + Convert.ToBase64String(certificate))));
        foreach (UserField f in fields.Take(@"^Key( \d+)?$")) l.Add(new("KEY", Escape(f.Value), Uri(f.Value) ? [] : [("VALUE", "TEXT")]));
        if (c.Photo is { Bytes.Length: > 0 } photo) l.Add(new("PHOTO", Escape($"data:{ContactWriter.KindOf(photo).Mime};base64,{Convert.ToBase64String(photo.Bytes)}")));
        foreach (UserField f in fields.Take(@"^Photo( \d+)?$"))
            if (VCardText.Parse($"BEGIN:VCARD\r\n{f.Value}\r\nEND:VCARD") is [{ Name: "PHOTO" } raw]) l.Add(new("PHOTO", OneLine(raw.Value), Clean(raw.Parameters, true).ToArray()) { Kept = true, Group = raw.Group });
            else if (Uri(f.Value)) Add("PHOTO", f.Value);
            else fields.Return("PhotoName", f.Value);
        return l;
    }

    private static bool Uri(string text) => UriForm().IsMatch(text);

    // ---- What a line means ----

    private static VCardLine Read(Item line) => new(line.Group, line.Name, line.Parameters.ToList(), line.Value, Whole(line));

    /// <summary>What the import makes of a line that is alone in its card. Two lines that mean the same can stand for each other.</summary>
    private static string Meaning(VCardLine line, bool textOnly)
    {
        ContactRecord c = new VCardContactMapper().Map([line], "", new ForwardWarnings());
        if (line.Name is "ADR") c.UserFields.Clear();
        IEnumerable<string> said = ItemReadback.Expected(c).Where(l => Says(l) && !(l.StartsWith("S:Thunderbird: ", StringComparison.Ordinal) && DetailField().IsMatch(l[..l.IndexOf('=')])));
        if (line.Name is "BDAY" or "ANNIVERSARY" or "X-ANNIVERSARY" or "X-MS-ANNIVERSARY") said = said.Where(l => !l.StartsWith("S:", StringComparison.Ordinal));
        if (textOnly) said = said.Where(l => l.StartsWith("A801", StringComparison.Ordinal));
        return string.Join('\n', said);
    }

    /// <summary>Not what every contact has, and not what only follows from other values.</summary>
    private static bool Says(string line) => Key(line) is not ("001A" or "1080" or "0017" or "0E07" or "0E17" or "0026" or "3FDE" or "0037" or "0070" or "A8005" or "A8006" or "A8022" or "fields" or "3008" or "S:" + ContactWriter.UidName);
    private static string Key(string line) => line[..line.IndexOf('=')];

    /// <summary>The import reads the values of Outlook from the card again, each in its place.</summary>
    private static bool SaysTheSame(ContactRecord c, Card card)
    {
        ContactRecord back = new VCardContactMapper().Map(VCardText.Parse(card.Text)!, "", new ForwardWarnings(), card.Rows);
        return Values(c).SetEquals(Values(back));
        static HashSet<string> Values(ContactRecord of) => ItemReadback.Expected(of).Where(l => Says(l) && !l.StartsWith("S:Thunderbird: ", StringComparison.Ordinal) && !(Key(l) is "3A1F" or "A801C" or "3A63" or "3A5F" or "3A62" or "3A61" or "3A60" or "3A64")).ToHashSet();
    }

    /// <summary>The line as it was. Its value is that of the PST, because the two mean the same.</summary>
    private static Item Original(VCardLine raw, Item now, bool order) => new(raw.Name, raw.Name == "KEY" ? now.Value : OneLine(raw.Value), Clean(raw.Parameters, order).Where(p => raw.Name != "KEY" || p.Key != "VALUE").ToArray()) { Group = raw.Group, Kept = true };

    private static IEnumerable<(string Key, string Value)> Clean(IEnumerable<(string Key, string Value)> parameters, bool order) =>
        parameters.Where(p => Token(p.Key) && !(p.Key == "CHARSET" || p.Key == "ENCODING" && p.Value.ToUpperInvariant() is not ("B" or "BASE64")) && (order || p.Key != "PREF"));

    /// <summary>Thunderbird takes the address with PREF=1 as the first one, and Outlook has them in order.</summary>
    private static void Preferred(List<Item> lines)
    {
        static int Of(Item i) => Read(i).Preference;
        int[] mails = Enumerable.Range(0, lines.Count).Where(i => lines[i].Name == "EMAIL").ToArray();
        if (mails.Length == 0) return;
        // The import keeps the original line when the first address says more than its value. Without one it is as Thunderbird writes it, with PREF=1.
        bool inOrder = mails.Zip(mails.Skip(1)).All(p => Of(lines[p.First]) <= Of(lines[p.Second]))
            && (lines[mails[0]].Kept || Of(lines[mails[0]]) == 1 && mails.Skip(1).All(i => Of(lines[i]) > 1));
        if (inOrder) return;
        foreach (int i in mails)
            lines[i] = lines[i] with { Parameters = [.. i == mails[0] ? new[] { ("PREF", "1") } : [], .. lines[i].Parameters.Where(p => p.Key != "PREF" && !(p.Key == "TYPE" && p.Value.Equals("pref", StringComparison.OrdinalIgnoreCase)))] };
    }

    // ---- How a line is written ----

    /// <summary>As Thunderbird does it: a semicolon has a meaning only in a value with parts.</summary>
    internal static string Escape(string text) => text.Replace("\\", "\\\\").Replace(",", "\\,").Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\\n");
    private static string Part(string text) => Escape(text).Replace(";", "\\;");
    private static string OneLine(string value) => value.Replace("\r\n", "\\n").Replace("\r", "\\n").Replace("\n", "\\n");

    /// <summary>Thunderbird keeps the lines of a street as a list.</summary>
    private static string Street(string text)
    {
        string[] lines = text.Replace("\r\n", "\n").Split('\n');
        return lines.All(l => l.Length > 0 && l == l.Trim()) ? string.Join(',', lines.Select(Part)) : Part(text);
    }

    private static bool Token(string name) => name.Length > 0 && name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-');

    private static string Whole(Item line)
    {
        var text = new StringBuilder(line.Group is null ? "" : line.Group.ToLowerInvariant() + ".").Append(line.Name);
        foreach (var (key, value) in line.Parameters)
        {
            string said = value.Replace("^", "^^").Replace("\r\n", "\n").Replace("\n", "^n").Replace("\"", "^'");
            text.Append(';').Append(key).Append('=').Append(said.AsSpan().ContainsAny(";:") || key != "TYPE" && said.Contains(',') ? $"\"{said}\"" : said);
        }
        return text.Append(':').Append(line.Value).ToString();
    }

    /// <summary>At most 75 bytes, and never in the middle of a character.</summary>
    private static void Fold(StringBuilder text, string line)
    {
        int bytes = 0;
        for (int i = 0; i < line.Length;)
        {
            int plain = line.AsSpan(i, Math.Min(75 - bytes, line.Length - i)).IndexOfAnyExceptInRange('\0', '\x7F');
            if (plain < 0) plain = Math.Min(75 - bytes, line.Length - i);
            if (plain > 0) { text.Append(line, i, plain); (i, bytes) = (i + plain, bytes + plain); continue; }
            int length = char.IsSurrogatePair(line, i) ? 2 : 1, size = length == 2 ? 4 : line[i] < 0x80 ? 1 : line[i] < 0x800 ? 2 : 3;
            if (bytes + size > 75) { text.Append("\r\n "); bytes = 1; }
            text.Append(line, i, length);
            (i, bytes) = (i + length, bytes + size);
        }
        text.Append("\r\n");
    }

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.-]*:\S+$")] private static partial Regex UriForm();
    [GeneratedRegex(@" details( \d+)?$")] private static partial Regex DetailField();

    /// <summary>The fields of the import that were not looked at yet.</summary>
    private sealed class Fields(IEnumerable<UserField> all)
    {
        private readonly List<UserField> _rest = all.Where(f => !string.IsNullOrWhiteSpace(f.Value)).ToList();
        private readonly List<UserField> _returned = [];

        public bool Has(string name, string? value) => _rest.Exists(f => f.Name == name && f.Value == value);

        public string? First(string name)
        {
            int at = _rest.FindIndex(f => f.Name == name);
            if (at < 0) return null;
            string value = _rest[at].Value;
            _rest.RemoveAt(at);
            return value;
        }

        /// <summary>It does not fit. The address book keeps it under its own name.</summary>
        public void Return(string name, string value) => _returned.Add(new(name, value));

        public IEnumerable<string> Numbered(string name, int from) =>
            Take($@"^{Regex.Escape(name)} ([1-9]\d{{0,5}})$", from).Select(f => f.Value);

        /// <summary>In the order of their numbers. An empty pattern takes all that is left.</summary>
        public List<UserField> Take(string pattern, int from = 0)
        {
            if (_rest.Count == 0) return pattern.Length == 0 ? [.. _returned] : [];
            static int Number(UserField f) => int.TryParse(f.Name[(f.Name.LastIndexOf(' ') + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : 0;
            List<UserField> found = _rest.Where(f => Regex.IsMatch(f.Name, pattern) && Number(f) >= from).ToList();
            _rest.RemoveAll(found.Contains);
            if (pattern.Length == 0) return [.. found, .. _returned];
            return found.OrderBy(Number).ToList();
        }
    }
}
