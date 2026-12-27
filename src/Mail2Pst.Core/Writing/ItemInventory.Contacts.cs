// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;

namespace Mail2Pst.Core.Writing;

internal static partial class ItemInventory
{
    // ---- Contacts ----

    // Thunderbird uses these rows only for a card without a vCard, or they are its own counters and settings.
    private static readonly Regex OwnRows = new("^(UID|_vCard|_etag|_href|PopularityIndex|LastModifiedDate|RecordKey|DbRowID|Lowercase(Primary|Second)Email|PreferDisplayName|AllowRemoteContent|PhotoType|PhotoName|PhotoURI|PreferMailFormat)$", RegexOptions.Compiled);
    private static readonly Regex VCardRows = new("^((Primary|Second)Email|DisplayName|NickName|Notes|Company|Department|JobTitle|(Birth|Anniversary)(Day|Month|Year)|(Last|First)Name|AdditionalNames|Name(Prefix|Suffix)|(Home|Work)(POBox|Address2?|City|State|ZipCode|Country|Phone)|FaxNumber|PagerNumber|CellularNumber|WebPage[12]|Custom[1-4])$", RegexOptions.Compiled);

    // Where Outlook has the parts of an address: street, town, region, code, country and box.
    private static readonly Dictionary<string, string[]> Places = new()
    {
        ["Business"] = new[] { "A8045", "A8046", "A8047", "A8048", "A8049", "A804A" }, ["Home"] = new[] { "3A5D", "3A59", "3A5C", "3A5B", "3A5A", "3A5E" }, ["Other"] = new[] { "3A63", "3A5F", "3A62", "3A61", "3A60", "3A64" },
    };
    private static readonly string[] Mails = { "A8083", "A8093", "A80A3" }, Own = { "A804F", "A8050", "A8051", "A8052" };
    private static readonly Dictionary<string, string> PlaceOfRow = new()
    {
        ["DisplayName"] = "3001", ["NickName"] = "3A4F", ["Notes"] = "1000", ["Company"] = "3A16", ["Department"] = "3A18", ["JobTitle"] = "3A17", ["LastName"] = "3A11", ["FirstName"] = "3A06",
        ["AdditionalNames"] = "3A44", ["NamePrefix"] = "3A45", ["NameSuffix"] = "3A05", ["HomeCity"] = "3A59", ["HomeState"] = "3A5C", ["HomeZipCode"] = "3A5B", ["HomeCountry"] = "3A5A", ["HomePOBox"] = "3A5E",
        ["WorkCity"] = "A8046", ["WorkState"] = "A8047", ["WorkZipCode"] = "A8048", ["WorkCountry"] = "A8049", ["WorkPOBox"] = "A804A", ["HomePhone"] = "3A09", ["WorkPhone"] = "3A08", ["FaxNumber"] = "3A23",
        ["PagerNumber"] = "3A21", ["CellularNumber"] = "3A1C", ["WebPage1"] = "3A51", ["WebPage2"] = "3A50",
    };

    private static readonly Dictionary<string, string> RowOfItsOwn = new() { ["SpouseName"] = "3A48", ["PhoneticFirstName"] = "A802C", ["PhoneticLastName"] = "A802D" };
    private static readonly Dictionary<string, (string Kind, string Place)> SpecialPhones = new()
    {
        ["car"] = ("Car phone", "3A1E"), ["isdn"] = ("ISDN", "3A2D"), ["textphone"] = ("Text phone", "3A4B"), ["main-number"] = ("Company phone", "3A57"), ["ttytdd"] = ("Text phone", "3A4B"),
        ["company"] = ("Company phone", "3A57"), ["assistant"] = ("Assistant phone", "3A2E"), ["callback"] = ("Callback phone", "3A02"), ["radio"] = ("Radio phone", "3A1D"),
        ["x-assistant"] = ("Assistant phone", "3A2E"), ["x-callback"] = ("Callback phone", "3A02"), ["x-radio"] = ("Radio phone", "3A1D"), ["x-primary"] = ("Primary phone", "3A1A"), ["x-telex"] = ("Telex", "3A2C"),
    };

    /// <param name="card">The vCard, or null when the contact was made from the rows.</param>
    public static List<string> Missing(string? card, IReadOnlyDictionary<string, string> rows, ContactRecord c) => Checked(() => Look(card, rows, c));

    private static List<string> Look(string? card, IReadOnlyDictionary<string, string> rows, ContactRecord c)
    {
        if (See(c, c.UserFields) is not { } i) return new();
        List<Line> lines = card is null ? new() : Lines(card);
        lines.RemoveAll(l => l.Name.StartsWith(Reverse.Items.KeptValues.Prefix, StringComparison.Ordinal));       // KeptItemValues accounts for each
        foreach (var (key, value) in rows)
        {
            if (string.IsNullOrWhiteSpace(value) || OwnRows.IsMatch(key)) continue;
            bool there;
            if (key.StartsWith("Custom", StringComparison.Ordinal) && key.Length == 7 && key[6] is >= '1' and <= '4')
                there = i.Is(Own[key[6] - '1'], value) || lines.Exists(l => l.Name == "X-" + key.ToUpperInvariant() && Plain(l.Value).Length > 0);   // the vCard counts
            else if (VCardRows.IsMatch(key))
            {
                if (card is not null) continue;
                if (PlaceOfRow.TryGetValue(key, out string? place)) there = i.Is(place, value);
                else if (key is "PrimaryEmail" or "SecondEmail") there = i.Is(Mails[key == "PrimaryEmail" || string.IsNullOrWhiteSpace(rows.GetValueOrDefault("PrimaryEmail")) ? 0 : 1], value);
                else if (key.StartsWith("Home", StringComparison.Ordinal)) there = Within(i["3A5D"], value);
                else if (key.StartsWith("Work", StringComparison.Ordinal)) there = Within(i["A8045"], value);
                else
                {
                    string kind = key.StartsWith("Birth", StringComparison.Ordinal) ? "Birth" : "Anniversary";
                    string?[] parts = new[] { "Year", "Month", "Day" }.Select(p => rows.GetValueOrDefault(kind + p)?.Trim()).ToArray();
                    there = value.Trim('0', ' ').Length == 0 || (Date(string.Concat(parts.Zip(new[] { 4, 2, 2 }, (p, n) => (p ?? "").PadLeft(n, '0')))) is { } day
                        ? i[kind == "Birth" ? "A80DE" : "A80DF"] == $"{day:yyyy-MM-dd}T00:00:00" : i.InOne(kind == "Birth" ? "Birthday" : "Anniversary", new[] { value.Trim() }));
                }
            }
            else if (card is null && RowOfItsOwn.TryGetValue(key, out string? own)) there = i.Is(own, value);
            else there = i.Anywhere(value) || i.Anywhere(value.Trim()) || i.Has(value);
            i.Need(there, "a row of the address book");
        }
        if (card is null) return i.Missing;

        // The first of a kind has the place in Outlook that is for it, and more of them have fields.
        var used = new Dictionary<string, int>();
        bool At(string kind, string value, params string[] keys)
        {
            int n = used[kind] = used.GetValueOrDefault(kind) + 1;
            return n <= keys.Length ? i.Is(keys[n - 1], value) : i.In(kind, value);
        }
        static int Rank(Line l) => int.TryParse(l.Of("PREF"), out int pref) && pref is > 0 and <= 100 ? pref : Types(l).Contains("pref") ? 1 : 101;
        foreach (Line l in lines.OrderBy(l => l.Name is "TEL" or "ADR" or "URL" or "IMPP" or "EMAIL" or "LANG" ? Rank(l) : 0).ThenBy(l => l.Name == "URL" && !Types(l).Contains("work")).ToList())
        {
            string value = Plain(l.Value); HashSet<string> types = Types(l);
            if (value.Length == 0 || l.Name is "VERSION" or "UID" or "PRODID" or "CLIENTPIDMAP" || (l.Name == "KIND" && value.Equals("individual", NoCase))) continue;
            bool raw = i.Has(l.Whole), there;   // the whole line is in a field. That does not replace the place of a value.
            switch (l.Name)
            {
                case "FN": there = At("Display name", value, "3001"); break;
                case "N":
                    used["Name"] = used.GetValueOrDefault("Name") + 1;
                    there = used["Name"] > 1 ? i.In("Name", l.Value) : Divide(l.Value, ';').Take(5).Select(p => string.Join(' ', Divide(p, ',').Select(Plain).Where(v => v.Length > 0))).Zip(new[] { "3A11", "3A06", "3A44", "3A45", "3A05" }, (v, k) => v.Length == 0 || i.Is(k, v)).All(ok => ok)
                        && (raw || Divide(l.Value, ';').Skip(5).All(p => Plain(p).Length == 0));
                    break;
                case "ORG":
                    List<string> units = Divide(l.Value, ';').Select(Plain).ToList(); string[] named = units.Skip(1).Where(u => u.Length > 0).ToArray();
                    if (units.All(u => u.Length == 0)) continue;
                    used["Company"] = used.GetValueOrDefault("Company") + 1;
                    there = used["Company"] > 1 ? i.In("Company", string.Join("; ", units.Where(u => u.Length > 0))) : (units[0].Length == 0 ? i["3A16"] is null : i.Is("3A16", units[0])) && (named.Length == 0 ? i["3A18"] is null : i.Is("3A18", string.Join("; ", named)));
                    there &= raw || units.Count < 3 || (named.Length == units.Count - 1 && !Array.Exists(named, u => u.Contains(';')));   // where a unit ends
                    break;
                case "TITLE": there = At("Job title", value, "3A17"); break;
                case "ROLE": there = At("Profession", value, "3A46"); break;
                case "EMAIL": there = Regex.Replace(value, "^mailto:", "", RegexOptions.IgnoreCase).Trim() is var mail && (mail.Length == 0 || At("E-mail", mail, Mails)); break;
                case "TEL":
                    if (value.StartsWith("tel:", NoCase)) value = value[4..].Trim();
                    if (value.Length == 0) continue;
                    there = types.Contains("fax") ? types.Contains("work") ? At("Business fax", value, "3A24") : types.Contains("home") ? At("Home fax", value, "3A25") : At("Fax", value, "3A23") : types.Contains("pager") ? At("Pager", value, "3A21")
                        : types.Contains("cell") ? At("Mobile phone", value, "3A1C")
                        : new[] { "car", "isdn", "textphone", "main-number" }.FirstOrDefault(types.Contains) is { } phone ? At(SpecialPhones[phone].Kind, value, SpecialPhones[phone].Place) : types.Contains("work") ? At("Business phone", value, "3A08", "3A1B") : types.Contains("home") ? At("Home phone", value, "3A09", "3A2F")
                        : types.FirstOrDefault(t => t.StartsWith("x-", StringComparison.Ordinal) && SpecialPhones.ContainsKey(t)) is { } unnamed ? At(SpecialPhones[unnamed].Kind, value, SpecialPhones[unnamed].Place) : At("Other phone", value, "3A1F");
                    break;
                case "ADR":
                    List<string> a = Divide(l.Value, ';').Select(p => string.Join("\r\n", Divide(p, ',').Select(Plain).Where(v => v.Length > 0))).ToList(); while (a.Count < 7) a.Add("");
                    if (a.Take(7).All(p => p.Length == 0)) { there = raw || a.All(p => p.Length == 0); break; }
                    string where = types.Contains("work") ? "Business" : types.Contains("home") ? "Home" : "Other", street = string.Join("\r\n", new[] { a[1], a[2] }.Where(p => p.Length > 0));
                    used[where] = used.GetValueOrDefault(where) + 1;
                    there = (used[where] > 1 ? i.InOne(where + " address", a.Take(7).Where(p => p.Length > 0)) : new[] { street, a[3], a[4], a[5], a[6], a[0] }.Zip(Places[where], (v, k) => v.Length == 0 || i.Is(k, v)).All(ok => ok))
                        && (raw || a.Skip(7).All(p => p.Length == 0));
                    break;
                case "URL": there = types.Contains("home") ? At("Personal web page", value, "3A50") : At("Web page", value, "3A51"); break;
                case "X-MS-TEL" when types.FirstOrDefault(t => t is "ttytdd" or "company" or "assistant" or "callback" or "radio") is { } special: there = At(SpecialPhones[special].Kind, value, SpecialPhones[special].Place); break;
                case "RELATED" when types.Contains("spouse") && Name(): there = Once("Spouse", "3A48"); break;
                case "RELATED" when !types.Contains("child") && types.Contains("manager") && Name(): there = Once("Manager", "3A4E"); break;
                case "RELATED" when !types.Contains("child") && types.Contains("assistant") && Name(): there = Once("Assistant", "3A30"); break;
                case "X-ABRELATEDNAMES" when AppleLabel(l) is "Spouse" or "Manager" or "Assistant": there = Once(AppleLabel(l), AppleLabel(l) switch { "Spouse" => "3A48", "Manager" => "3A4E", _ => "3A30" }); break;
                case "X-ABRELATEDNAMES" when AppleLabel(l) == "Child": case "RELATED" when types.Contains("child") && Name(): case "X-MS-CHILD" or "X-CHILD": there = (i["3A58"] ?? "").Split('\0').Any(k => Same(k, value)); break;
                case "X-SPOUSE" or "X-SPOUSE-NAME" or "X-MS-SPOUSE" or "X-EVOLUTION-SPOUSE" or "X-KADDRESSBOOK-X-SPOUSENAME": there = Once("Spouse", "3A48"); break;
                case "X-MANAGER" or "X-MANAGER-NAME" or "X-MS-MANAGER" or "X-EVOLUTION-MANAGER" or "X-KADDRESSBOOK-X-MANAGERSNAME": there = Once("Manager", "3A4E"); break;
                case "X-ASSISTANT" or "X-ASSISTANT-NAME" or "X-MS-ASSISTANT" or "X-EVOLUTION-ASSISTANT" or "X-KADDRESSBOOK-X-ASSISTANTSNAME": there = Once("Assistant", "3A30"); break;
                case "X-PHONETIC-FIRST-NAME" or "X-PHONETIC-LAST-NAME": there = i.Has(value) && i[l.Name == "X-PHONETIC-FIRST-NAME" ? "A802C" : "A802D"] is not null; break;
                case "HOBBY" or "X-MS-INTERESTS": there = Once("Hobbies", "3A43"); break;
                case "FBURL": there = Once("Free/busy address", "A80D8"); break;
                case "IMPP" or "X-MS-IMADDRESS": there = At("IM address", value, "A8062"); break;
                case "LANG": there = At("Language", value, "3A0C"); break;
                case "X-CUSTOM1" or "X-CUSTOM2" or "X-CUSTOM3" or "X-CUSTOM4": there = At("Custom " + l.Name[^1], value, Own[l.Name[^1] - '1']); break;
                case "CATEGORIES": there = Divide(l.Value, ',').Select(Plain).Where(v => v.Length > 0).All(v => (i["S:Keywords"] ?? "").Split('\0').Any(k => Same(k, v)) || i.In("Category", v)); break;
                case "NICKNAME":
                    there = i.Is("3A4F", string.Join(", ", lines.Where(o => o.Name == "NICKNAME").SelectMany(o => Divide(o.Value, ',')).Select(Plain).Where(v => v.Length > 0)));
                    break;
                case "NOTE": there = Within(i["1000"], value); break;
                case "BDAY": there = Day("Birthday", "A80DE"); break;
                case "ANNIVERSARY" or "X-ANNIVERSARY" or "X-MS-ANNIVERSARY": there = Day("Anniversary", "A80DF"); break;
                case "X-ABDATE" when lines.Find(o => o.Group is not null && o.Group == l.Group && o.Name == "X-ABLABEL") is { } label && Plain(label.Value) is "Anniversary" or "_$!<Anniversary>!$_": there = Day("Anniversary", "A80DF"); break;
                case "GENDER": there = i.Has(value) || i["3A4D"] == value.ToUpperInvariant() switch { "F" => "1", "M" => "2", _ => "" }; break;
                case "REV": there = i.Has(value) || i["3008"]?.Replace("-", "").Replace(":", "") is { } stamp && Regex.Replace(value, @"[-:]|\.\d+|Z", "").StartsWith(stamp, StringComparison.Ordinal); break;
                case "KEY": there = raw || i.Has(value) || (value.StartsWith("data:", NoCase) ? Data(value) : Bytes(Regex.Replace(value, @"\s", ""))) is { } key509 && i.All("certificate ").Any(k => k.StartsWith(Convert.ToHexString(SHA256.HashData(key509)) + "|", StringComparison.Ordinal)); break;
                case "PHOTO": there = raw || i.Has(value) || i["photo"] is { } hash && (value.StartsWith("data:", NoCase) ? Data(value) : Bytes(Regex.Replace(value, @"\s", ""))) is { } bytes && hash == Convert.ToHexString(SHA256.HashData(bytes)); break;
                case "X-ABLABEL": there = i.Mentions(Regex.Replace(value, @"^_\$!<(.*)>!\$_$", "$1")) || lines.Exists(o => o.Group == l.Group && (o.Name == "X-ABDATE" || (o.Name == "X-ABRELATEDNAMES" && AppleLabel(o) is "Spouse" or "Manager" or "Assistant" or "Child" && Regex.Replace(value, @"^_\$!<(.*)>!\$_$", "$1").Equals(AppleLabel(o), NoCase)))); break;
                default: there = raw || i.Has(value); break;
            }
            i.Need(there, l.Name0);
            // The way the value is written is no value of the contact.
            if (!raw) foreach (var (key, stated) in l.Parameters)
                if (stated.Length > 0 && !(key is "VALUE" or "ENCODING" or "CHARSET" or "PID" or "MEDIATYPE" or "X-APPLE-OMIT-YEAR" || (key == "PREF" && (l.Name == "EMAIL" || lines.Count(o => o.Name == l.Name) == 1)) || (l.Name == "PHOTO" && key == "TYPE") || (l.Name == "KEY" && key == "TYPE" && stated.Equals("X509", NoCase)) || (key == "TYPE" && stated.Split(',').All(t => Said(l, t.Trim().ToLowerInvariant()))))
                    && !i.Mentions($"{key}={stated}")) i.Need(false, l.Name0 + " parameter");

            // Apple says in a second line of the group what the first one is.
            string AppleLabel(Line of) => of.Group is null || lines.Find(o => o.Group == of.Group && o.Name == "X-ABLABEL") is not { } said ? "" : Regex.Replace(Plain(said.Value), @"^_\$!<(.*)>!\$_$", "$1") is { Length: > 1 } text ? char.ToUpperInvariant(text[0]) + text[1..].ToLowerInvariant() : "";

            // The same value twice is one value.
            bool Once(string kind, string key) => (used[kind] = used.GetValueOrDefault(kind) + 1) > 1 && i.In(kind, value) || i.Is(key, value);
            bool Name() => l.Of("VALUE")?.Equals("text", NoCase) == true || !Regex.IsMatch(value, @"^[A-Za-z][A-Za-z0-9+.-]*:\S");

            // The first day has the place. One without a year, or that is no day, is also as text in a field.
            bool Day(string kind, string key)
            {
                int n = used[kind] = used.GetValueOrDefault(kind) + 1;
                Match m = Regex.Match(value, @"^(\d{4})-?(\d{2})-?(\d{2})(T.*)?$");
                DateTime? day = m.Success && l.Of("VALUE")?.Equals("text", NoCase) != true && l.Of("X-APPLE-OMIT-YEAR") != m.Groups[1].Value ? Date(m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value) : null;
                bool placed = day is { } d && i[key] == $"{d:yyyy-MM-dd}T00:00:00";
                return (placed || n > 1 || day is null) && ((placed && !m.Groups[4].Success) || i.In(kind, value));
            }
        }
        return i.Missing;

        static HashSet<string> Types(Line l) => l.Parameters.Where(p => p.Key == "TYPE").SelectMany(p => p.Value.ToLowerInvariant().Split(',')).Select(t => t.Trim()).ToHashSet();
        static DateTime? Date(string digits) => DateTime.TryParseExact(digits, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime d) && d.Year >= 1601 ? d : null;
        static bool Same(string a, string b) => a.Replace("\r\n", "\n") == b.Replace("\r\n", "\n");

        // What the place in Outlook tells by itself.
        static bool Said(Line l, string type) => type is "pref" or "voice" or "internet" or "text" || (l.Name == "TEL" && type is "work" or "home" or "cell" or "fax" or "pager" or "car" or "isdn" or "textphone" or "main-number" or "x-assistant" or "x-callback" or "x-radio" or "x-primary" or "x-telex") ||
            (l.Name == "X-MS-TEL" && SpecialPhones.ContainsKey(type)) || (l.Name == "RELATED" && type is "spouse" or "child" or "manager" or "assistant") || (l.Name.StartsWith("X-MS-", StringComparison.Ordinal) && type == "n") || (l.Name is "ADR" or "URL" && type is "work" or "home");
    }

    private static List<Line> Lines(string card)
    {
        string text = Regex.Replace(card, "\r\n?", "\n");
        // In quoted-printable a = at the end of a line says that the value goes on.
        if (text.Contains("QUOTED-PRINTABLE", NoCase)) text = Regex.Replace(text, "(?im)^[^:\n]*QUOTED-PRINTABLE[^:\n]*:(.*=\n)+", m => m.Value.Replace("=\n", ""));
        int inner = 0;   // a card can hold another one, whose lines count as its own
        return Unfold(text).Split('\n').Where(l => l.Trim().Length > 0).Select(Read).SkipWhile(l => l.Name != "BEGIN").Skip(1).TakeWhile(l => l.Name == "BEGIN" ? ++inner > 0 : l.Name != "END" || inner-- > 0)
            .Select(l => l.Parameters.Exists(p => p.Value.Equals("QUOTED-PRINTABLE", NoCase)) ? l with { Value = Printed(l) } : l).ToList();
    }

    /// <summary>The value of a line in quoted-printable, with the escapes that a line without it has.</summary>
    private static string Printed(Line l)
    {
        Encoding letters = Encoding.UTF8;
        if (l.Of("CHARSET") is { Length: > 0 } set && Regex.IsMatch(set, "^utf-?7$", RegexOptions.IgnoreCase)) return Parsing.Mime.TextDecoder.Named(Convert.FromHexString(Regex.Replace(l.Value, "=([0-9A-Fa-f]{2})|(.)", m => m.Groups[1].Success ? m.Groups[1].Value : ((int)m.Value[0]).ToString("X2"), RegexOptions.Singleline)), set)?.Text.Replace("\\", "\\\\").Replace("\\\\;", "\\;").Replace("\r\n", "\\n").Replace("\n", "\\n") ?? l.Value;
        try { if (l.Of("CHARSET") is { Length: > 0 } named) letters = Encoding.GetEncoding(named); } catch (ArgumentException) { }
        return Regex.Replace(l.Value, "(=[0-9A-Fa-f]{2})+", m => letters.GetString(Convert.FromHexString(m.Value.Replace("=", "")))).Replace("\\", "\\\\").Replace("\\\\;", "\\;").Replace("\r\n", "\\n").Replace("\n", "\\n");
    }
}
