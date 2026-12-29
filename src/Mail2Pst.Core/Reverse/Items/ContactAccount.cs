// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Contacts;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;

namespace Mail2Pst.Core.Reverse.Items;

/// <summary>
/// Accounts for every stored value of a contact. The finished card is read as the import reads it, and what must then be in
/// the PST is compared with what is there. A value that does not come back that way is kept in the card as it is, and
/// counted by its kind unless it only follows from other values.
/// </summary>
internal sealed class ContactAccount(ContactValues v, ContactItemReader.Tally tally, bool inNotes = false)
{
    // They belong to the PST or are made again by it: keys, sizes, rights, and how it is stored. The time of the last change has its own row.
    private static readonly HashSet<string> Technical =
    [
        "001A", "0071", "300B", "0E07", "0E08", "0E12", "0E13", "0E17", "0E1B", "0E1D", "0E1F", "0E20", "0E23", "0E27", "0FF4", "0FF6", "0FF7", "0FF8", "0FF9", "0FFA", "0FFE", "0FFF", "3008", "6604", "65E2", "65E3", "67F2", "67F3",
    ];
    // The card has them, but nobody has to know, whatever they say.
    private static readonly Dictionary<string, string> Quiet = new()
    {
        ["1080"] = "the icon, which follows from the kind of item", ["3FF1"] = "the language of Outlook", ["3FDE"] = "the code page of the texts", ["3FFD"] = "the code page of the texts", ["1016"] = "which text is the main one",
        ["1006"] = "a sum over the formatted text", ["1007"] = "a sum over the formatted text", ["1008"] = "a sum over the formatted text", ["1010"] = "a sum over the formatted text", ["1011"] = "a sum over the formatted text",
        ["C8510"] = "how a program opens the item", ["C8514"] = "how the icons of files are shown", ["C8552"] = "the version of Outlook", ["C8554"] = "the version of Outlook",
        ["3007"] = "when a program made the item", ["0039"] = "when a program made the item", ["0E06"] = "when a program made the item", ["3FF8"] = "whose program made it", ["3FFA"] = "whose program changed it", ["3FF9"] = "whose program made it", ["3FFB"] = "whose program changed it",
        ["A8006"] = "how the name for the list was made", ["A8026"] = "never used, by MS-OXOCNTC 2.2.1.1.13", ["A8023"] = "for the list of choices of that name, by MS-OXOCNTC 2.2.1.10.18",
        ["A8015"] = "that there is a picture", ["A8028"] = "which of the e-mail addresses there are", ["A8029"] = "which of the e-mail addresses there are", ["A8040"] = "a part of the business card", ["A8041"] = "a part of the business card",
        ["A8082"] = "the kind of the address", ["A8092"] = "the kind of the address", ["A80A2"] = "the kind of the address", ["A8085"] = "the address and its name again", ["A8095"] = "the address and its name again", ["A80A5"] = "the address and its name again",
        ["C8540"] = "the list of the fields of your own", ["3A51"] = "the web page again",
    };

    private const string Fax = "name or number for faxes";
    private static readonly Dictionary<string, string> Kinds = new()
    {
        ["A8005"] = "file as", ["A8022"] = "address for letters", ["0036"] = "private", ["C8506"] = "private", ["0017"] = "importance", ["0026"] = "importance",
        ["1090"] = "flag", ["1091"] = "flag", ["1095"] = "flag", ["0E2B"] = "flag", ["C8530"] = "flag", ["C8516"] = "flag", ["C8517"] = "flag", ["C85A0"] = "flag", ["C85A1"] = "flag", ["C85A4"] = "flag",
        ["T8101"] = "flag", ["T8102"] = "flag", ["T8104"] = "flag", ["T8105"] = "flag", ["T810F"] = "flag", ["T811C"] = "flag",
        ["C8501"] = "reminder", ["C8502"] = "reminder", ["C8503"] = "reminder", ["C8560"] = "reminder",
        ["A8080"] = "name of an e-mail address", ["A8090"] = "name of an e-mail address", ["A80A0"] = "name of an e-mail address", ["A8084"] = "e-mail address in another form", ["A8094"] = "e-mail address in another form", ["A80A4"] = "e-mail address in another form",
        ["A8083"] = "e-mail address in another form", ["A8093"] = "e-mail address in another form", ["A80A3"] = "e-mail address in another form",
        ["0037"] = "title of the window", ["0070"] = "title of the window", ["3A0A"] = "initials", ["3A10"] = "employee number", ["A80DA"] = "country code", ["A80DB"] = "country code", ["A80DC"] = "country code", ["A80DD"] = "country code",
        ["0042"] = "sender", ["0C1A"] = "sender", ["0065"] = "sender", ["0C1F"] = "sender", ["0064"] = "sender", ["0C1E"] = "sender", ["003B"] = "sender", ["0C1D"] = "sender", ["0041"] = "sender", ["0C19"] = "sender",
        ["A80B0"] = Fax, ["A80B2"] = Fax, ["A80B3"] = Fax, ["A80B4"] = Fax, ["A80B5"] = Fax, ["A80C0"] = Fax, ["A80C2"] = Fax, ["A80C3"] = Fax, ["A80C4"] = Fax, ["A80C5"] = Fax, ["A80D0"] = Fax, ["A80D2"] = Fax, ["A80D3"] = Fax, ["A80D4"] = Fax, ["A80D5"] = Fax,
        ["3A19"] = "office", ["3A0D"] = "place", ["3A00"] = "account", ["3A07"] = "government ID", ["3A43"] = "hobbies", ["3A47"] = "referred by", ["3A49"] = "computer", ["3A4A"] = "customer ID", ["3A4C"] = "FTP site",
        ["A802E"] = "reading of the company name", ["C8534"] = "mileage", ["C8535"] = "billing", ["C8539"] = "companies", ["C853A"] = "linked contacts", ["C8586"] = "linked contacts", ["C8585"] = "linked contacts", ["C8584"] = "linked contacts",
        ["3A70"] = "certificate", ["3A4D"] = "gender", ["1000"] = "text of the notes", ["1009"] = "formatted notes", ["1013"] = "formatted notes",
        ["3A42"] = "birthday", ["A80DE"] = "birthday", ["3A41"] = "anniversary", ["A80DF"] = "anniversary",
        ["A801A"] = "whole address as text", ["A801B"] = "whole address as text", ["A801C"] = "whole address as text", ["3A15"] = "address for letters",
        ["3A29"] = "address for letters", ["3A27"] = "address for letters", ["3A28"] = "address for letters", ["3A2A"] = "address for letters", ["3A26"] = "address for letters", ["3A2B"] = "address for letters",
    };
    private static readonly HashSet<string> Numbers = ["3A08", "3A1B", "3A09", "3A2F", "3A1C", "3A1F", "3A21", "3A24", "3A25", "3A23", "3A1A", "3A57", "3A1E", "3A2D", "3A4B", "3A2E", "3A02", "3A1D", "3A2C"];
    private static readonly HashSet<string> Mails = ["A8080", "A8083", "A8084", "A8090", "A8093", "A8094", "A80A0", "A80A3", "A80A4"];
    // Outlook takes the same for granted when they are missing.
    private static readonly HashSet<string> Usual = ["0017", "0026", "0E07", "0E17", "1080", "3008", "3FDE"];
    private const string PlainPage = "web page without http:// or https://", OddText = "characters that no text can have", OtherValues = "other values of Outlook";
    // These are in the card, but the window of a contact in Thunderbird does not show them.
    private static readonly (Func<ContactRecord, bool> Has, string Kind, string Key)[] Unseen =
    [
        (c => c.Categories.Count > 0, "categories", "S:Keywords"), (c => c.Places.ContainsKey(0x3A48), "spouse", "3A48"), (c => c.Places.ContainsKey(0x3A4E), "manager", "3A4E"), (c => c.Places.ContainsKey(0x3A30), "assistant", "3A30"), (c => c.Places.ContainsKey(0x3A43), "hobbies", "3A43"), (c => c.Children.Count > 0, "children", "3A58"),
        (c => c.Gender is not null, "gender", "3A4D"), (c => c.Language is not null, "language", "3A0C"), (c => c.Certificates.Count > 0, "certificate", "3A70"), (c => c.Places.ContainsKey(0x80D8), "free/busy address", "A80D8"),
        (c => IsPlainPage(c.Webpage), PlainPage, "A802B"), (c => IsPlainPage(c.PersonalHomePage), PlainPage, "3A50"),
        (c => c.Places.ContainsKey(0x802C), "reading of the name", "A802C"), (c => c.Places.ContainsKey(0x802D), "reading of the name", "A802D"),
    ];

    private static bool IsPlainPage(string? p) => !string.IsNullOrWhiteSpace(p) && !KeptValues.IsWholeAddress(p) && !Regex.IsMatch(p.Trim(), "^(?!https?:)[a-z][a-z0-9+-]*:", RegexOptions.IgnoreCase);
    /// <summary>The kind of a value that a line of the note says.</summary>
    internal static string KindOf(string key) => Unseen.FirstOrDefault(u => u.Key == key).Kind ?? NameOf(key);

    /// <summary>Kinds that Outlook shows nowhere, so nobody misses them.</summary>
    private static bool IsInternal(ContactValues v, string kind, string key) => kind is OtherValues or "title of the window" or "sender" or "country code"
        || kind == "e-mail address in another form" && v.Text(key)?.Contains("/o=", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>What is kept and not shown: a known limitation when it can mean something to a person, and otherwise only a notice.</summary>
    /// <param name="what">"contact" or "contact group".</param>
    internal static void Report(ContactValues v, ContactItemReader.Tally tally, string what, IReadOnlyCollection<(string Kind, string Key)> kinds)
    {
        var (known, quiet) = what == "contact" ? ("contact-values-kept", "contact-values-internal") : ("group-values-kept", "group-values-internal");
        foreach (string kind in kinds.Where(k => k.Kind != OddText && !IsInternal(v, k.Kind, k.Key)).Select(k => k.Kind).Distinct()) tally.Add(known, ContactItemReader.Sentence(kind, what), Reporting.IssueOrigin.Destination);
        if (kinds.Any(k => k.Kind == OddText)) tally.Add(quiet, what + "(s) with control characters in a text, which is shown without them. They are kept", Reporting.IssueOrigin.Notice);
        if (kinds.Any(k => k.Kind != OddText && IsInternal(v, k.Kind, k.Key))) tally.Add(quiet, what + "(s) with internal values that Outlook does not show either. They are kept", Reporting.IssueOrigin.Notice);
    }

    internal static bool IsTechnical(string key) => Technical.Contains(key);
    internal static bool IsQuiet(string key) => Quiet.ContainsKey(key);
    internal static bool IsUsual(string key) => Usual.Contains(key);
    /// <summary>The value says no more than a missing one.</summary>
    internal static bool IsBlank(ContactValues v, string key) => key switch
    {
        _ when v.Has(key, PSTFileFormat.PropertyTypeName.PtypObject) => false,        // it cannot be kept, and that is said
        // The user made it, so "No" and 0 are answers.
        _ when key.StartsWith("S:", StringComparison.Ordinal) => v.Whole(key) is null && v.Bytes(key) is null or { Length: 0 },
        "0017" => v.Number(key) == 1,
        "C8501" when v.Number("C8503") == 1 => false,       // at the moment itself
        _ when v.Number(key) == 0 => ZeroIsNothing.Contains(key),
        _ => IsEmptyOne(v, key),
    };

    // Each program takes 0 or No for granted when they are missing (MS-OXCMSG, MS-OXOCNTC and MS-OXORMDR).
    private static readonly HashSet<string> ZeroIsNothing =
        ["0023", "0026", "0029", "0036", "0E01", "0E2B", "1080", "1090", "1095", "3A4D", "A8015", "A8022", "A8025", "A8029", "A8063", "C8501", "C8503", "C8506", "C850E", "C8510", "C8514", "C8518"];

    private static bool IsEmptyOne(ContactValues v, string key) => v.Raw(key) is { } text ? string.IsNullOrWhiteSpace(text) : v.Number(key) is null && (v.Time(key) is { Year: >= 4500 } || v.Bytes(key) is null or { Length: 0 });

    /// <summary>It comes back as it is, but there is nothing in it to tell: an empty field, or the zero of a value that nobody sees.</summary>
    internal static bool SaysNothing(ContactValues v, string key) => IsBlank(v, key) || IsEmptyOne(v, key) || v.Number(key) == 0 && key is not ("0017" or "C8501") && !key.StartsWith("S:", StringComparison.Ordinal);
    // A named value of another program can have a private name, and a number cannot.
    internal static string NameOf(string key) => Kinds.GetValueOrDefault(key) ?? (key.StartsWith("S:", StringComparison.Ordinal) && !key.EndsWith(":InTransitMessageCorrelator", StringComparison.Ordinal) ? "field of its own" : OtherValues);

    private readonly Dictionary<string, string?> _decided = [];

    /// <summary>What the reader already knows about a value. Null: it is kept, and says nothing more than the others.</summary>
    public void Kind(string key, string? kind) => _decided[key] = kind;

    /// <summary>The lines for the card.</summary>
    /// <param name="files">The lines with its files. They are sealed with the others, and are not in the result.</param>
    /// <param name="owner">The book and the card.</param>
    public List<string> Finish(ContactRecord c, string itemClass, IReadOnlyList<string> files, string owner)
    {
        var (card, lines, back) = KeptValues.Again(c);
        List<string> expected = ItemReadback.Expected(back);
        ILookup<string, string> made = Made(expected);
        var said = expected.Select(Form).ToHashSet(StringComparer.Ordinal);
        var texts = lines.Select(l => Form(l.Text)).Concat(card.Rows.Values.Select(Form)).ToHashSet(StringComparer.Ordinal);
        bool SaidAs(IEnumerable<string> keys, string value) => keys.Any(k => said.Contains(k + "=" + Form(value)));

        var kept = new List<string>();
        var kinds = new List<(string Kind, string Key)>();
        var told = new HashSet<string>();
        if (!itemClass.Equals("IPM.Contact", StringComparison.OrdinalIgnoreCase)) { Tell("001A", "form of its own"); Keep("001A"); }
        bool imported = v.Raw("S:" + ContactWriter.UidName) is not null;
        bool reminder = v.Number("C8503") == 1;
        bool moved = false;
        foreach (string key in v.Keys.OrderBy(k => k == "C8540"))
        {
            if (Technical.Contains(key) || key == "S:" + ContactWriter.UidName || key == "3007" && imported && !v.Keys.Contains("0E06")) continue;      // the import has no time of creation to give
            if (_decided.TryGetValue(key, out string? decided)) { if (decided is not null) Tell(key, decided); Keep(key); continue; }
            // The import can number its fields in another way. It is another thing when it has a place for the value now.
            if (key.StartsWith(ContactValues.Field, StringComparison.Ordinal) && Same(key) && !(v.Raw(key) is { } field && HasPlace(key, field)) || key == "C8540" && !moved && Same(key)) continue;
            // The import shows one of the numbers that have only a field as the other phone too, and which one says nothing.
            if (key == "3A1F" && imported && Same(key) && c.UserFields.Exists(f => f.Value == c.OtherPhone)) continue;
            moved |= key.StartsWith(ContactValues.Field, StringComparison.Ordinal);
            if (!IsOtherLetter(key) && IsExact(v, key, made) || IsEmpty(key) && !made.Contains(key)) continue;
            Keep(key);
            if (key is "3A19" or "3A4C") told.Add(key);        // a change in Thunderbird can move them to another place, and then it is said
            if (SaysNothing(v, key) || Same(key)) continue;        // the card says it, only in another form or place
            if (Quiet.ContainsKey(key) || OutlookOwnValues.Reason(key, k => v.Keys.Contains(k) ? v.Whole(k) : null, c.Notes) is not null || Follows(key) || !reminder && Kinds.GetValueOrDefault(key) == "reminder") continue;
            Tell(key, v.Raw(key) is { } raw && ContactValues.Clean(raw) != raw && (ContactValues.Clean(raw) is not { } clean || SaidAs([key], clean) || IsShown(key, clean) || !Kinds.ContainsKey(key) && texts.Contains(Form(clean))) ? OddText
                : NameOf(key));
        }
        // Thunderbird did not show them before either.
        List<(string Kind, string Key)> unseen = imported ? [] : [.. Unseen.Where(u => u.Has(c)).Select(u => (u.Kind, u.Key))];
        // Outlook lists it by this text. Thunderbird takes the name, the company or an address, and otherwise its list has an empty line.
        if (!imported && v.Text("A8005") is not null && ContactWriter.Name(c) is null && string.IsNullOrWhiteSpace(c.CompanyName) && c.Emails.Count == 0) unseen.Add(("name for the list", "A8005"));
        List<NoteLines.Line> notes = inNotes ? NoteLines.Of(v, c, kinds.Concat(unseen).Where(k => k.Kind != OddText).Select(k => k.Key).ToHashSet(StringComparer.Ordinal)) : [];
        HashSet<string> shown = notes.SelectMany(n => n.Keys).ToHashSet(StringComparer.Ordinal);
        notes = NoteLines.NotIn(c.Notes, notes);
        if (notes.Count > 0) { kept.Add(NoteLines.MarkOf(c.Notes, notes)); tally.Add("contact-values-in-notes", "contact(s) got lines at the end of the note, with values that Thunderbird has no place for", Reporting.IssueOrigin.Notice); }
        // An empty line in the list of Thunderbird is one, whatever the note says.
        Report(v, tally, "contact", kinds.FindAll(k => !shown.Contains(k.Key)));
        foreach (string kind in unseen.Where(k => !shown.Contains(k.Key) || k.Kind == "name for the list").Select(k => k.Kind).Distinct()) NotShown(kind);
        if (card.Outdated > 0) tally.Add("contact-form-outdated", "contact(s) were changed in Outlook, so what the import had noted about the old value is kept only beside the card", Reporting.IssueOrigin.Notice);
        kept.AddRange(Absent(v, expected, kept).ToList());
        bool any = kept.Count + files.Count > 0;
        if (any || !imported) kept.AddRange(KeptValues.LinesForForm(lines));
        if (kept.Count + files.Count > 0) kept.Add(KeptValues.SealOf(owner, [.. kept, .. files], told, expected));
        return kept;

        void NotShown(string kind) => tally.Add("contact-values-not-shown", $"contact(s) with a value that is in the card, but that Thunderbird does not show: {kind}", Reporting.IssueOrigin.Destination);

        void Tell(string key, string kind) { kinds.Add((kind, key)); told.Add(key); }

        void Keep(string key)
        {
            if (v.Whole(key) is { } whole) kept.Add(whole.ToLine());
            else tally.Add("contact-values-omitted", $"contact(s) have a value of a form that cannot be kept ({(key.StartsWith("S:", StringComparison.Ordinal) ? "with a name" : key)})");
        }

        bool Same(string key) => key switch
        {
            _ when IsOtherLetter(key) => false,
            "3A42" or "A80DE" => c.Birthday is { } born && Fits(v.Time(key), born) && said.Contains($"A80DE={born:yyyy-MM-dd}T00:00:00"),
            "3A41" or "A80DF" => c.Anniversary is { } wed && Fits(v.Time(key), wed) && said.Contains($"A80DF={wed:yyyy-MM-dd}T00:00:00"),
            "S:Keywords" => said.Contains(Form(key + "=" + string.Join("\0", TagIdentity.Divide(v.RawTexts(key).ToList()).Categories))),
            "3A58" => said.Contains(Form(key + "=" + string.Join("\0", v.RawTexts(key)))),
            "3A70" => ContactValues.Many(v.Bytes(key)).All(k => ContactItemReader.CertificateIn(k) is { } one && expected.Exists(l => l.StartsWith("certificate ", StringComparison.Ordinal) && l.Contains(Convert.ToHexString(SHA256.HashData(one))))),
            "A8028" => said.Contains("A8028=" + string.Join(',', System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(v.Bytes(key)).ToArray())),
            "3A19" or "3A4C" or "A8045" => v.Raw(key) is { } text && IsShown(key, text),
            "C8540" => ItemReadback.FieldNames(v.Bytes(key)!).All(n => ("S:" + n).StartsWith(ContactValues.Field, StringComparison.Ordinal)),
            "A8085" or "A8095" or "A80A5" => said.Contains(Form($"{key}={ItemReadback.OneOff(v.Bytes(key))}")),
            _ when v.Raw(key) is { } text => SaidAs([key], text) || Numbers.Contains(key) && (SaidAs(Numbers, text) || lines.Exists(l => l.Name == "TEL" && Form(l.Text) == Form(text))) || Mails.Contains(key) && key[^1] != '0' && SaidAs(Mails, text)
                || key.StartsWith(ContactValues.Field, StringComparison.Ordinal) && (SaidAsField(text) || text.Split("\r\n").All(part => SaidAsField(part))),
            _ when v.Number(key) is { } number => SaidAs([key], number.ToString(CultureInfo.InvariantCulture)),
            _ => false,
        };
        // The import has another place for these.
        bool IsShown(string key, string text) => key switch
        {
            "3A19" => c.BusinessAddress?.Extended is { } extended && Form(extended) == Form(text),
            "A8045" => c.BusinessAddress?.Street is { } street && Form(street) == Form(text),
            "3A4C" => KeptValues.IsWholeAddress(text) && lines.Exists(l => l.Name == "URL" && Form(l.Text) == Form(text)),
            _ => false,
        };
        // The import takes another address for letters than Outlook has.
        bool IsOtherLetter(string key) => key is "3A15" or "3A26" or "3A27" or "3A28" or "3A29" or "3A2A" or "3A2B" && !IsEmpty("A8022") && !Same("A8022");
        bool HasPlace(string key, string text)
        {
            bool IsField(string part) => expected.Exists(l => l.StartsWith(ContactValues.Field, StringComparison.Ordinal) && Field(l[..l.IndexOf('=')], l[(l.IndexOf('=') + 1)..]) == Field(key, part));
            return expected.Exists(l => !l.StartsWith(ContactValues.Field, StringComparison.Ordinal) && Form(l[(l.IndexOf('=') + 1)..]) == Form(text)) && !IsField(text) && !text.Split("\r\n").All(IsField);
        }
        // A line that the import had noted is a line of the card again, or it is beside it.
        bool SaidAsField(string part) => texts.Contains(Form(part)) || expected.Exists(l => l.StartsWith(ContactValues.Field, StringComparison.Ordinal) && Form(l).EndsWith("=" + Form(part), StringComparison.Ordinal)) || lines.Exists(l => Matches(l, part));

        bool IsEmpty(string key) => IsBlank(v, key);

        bool Follows(string key)
        {
            string text = v.Text(key)?.Trim() ?? "";
            switch (key)
            {
                case "A8005":
                    string first = c.GivenName ?? "", middle = c.MiddleName ?? "", last = c.Surname ?? "", company = c.CompanyName ?? "";
                    string turned = Join(", ", last, Join(" ", first, middle)), straight = Join(" ", first, middle, last);
                    return new[] { c.DisplayName, turned, Join(" ", turned, c.NameSuffix), Join(", ", last, first), straight, Join(" ", c.NamePrefix, straight, c.NameSuffix), company, Join("\r\n", company, turned), Join("\r\n", turned, company), $"{turned} ({company})", $"{company} ({turned})", $"{straight} ({company})", $"{company} ({straight})", c.Emails.FirstOrDefault() }
                        .Any(f => !string.IsNullOrEmpty(f) && Form(f) == Form(text));
                case "A8080" or "A8090" or "A80A0":
                    // "Ann Lee (ann@example.com)"
                    string mail = v.Text(key[..^1] + "3") ?? "", smtp = v.Text(key[..^1] + "4") ?? "";
                    string name = text.EndsWith($"({mail})", StringComparison.OrdinalIgnoreCase) ? text[..^(mail.Length + 2)].Trim() : text.EndsWith($"({smtp})", StringComparison.OrdinalIgnoreCase) ? text[..^(smtp.Length + 2)].Trim() : text;
                    return name.Length == 0 || new[] { c.DisplayName, Window(), v.Text("A8005"), mail, smtp, c.CompanyName }.Any(n => n is not null && name.Equals(n.Trim(), StringComparison.OrdinalIgnoreCase));
                case "A8083" or "A8093" or "A80A3": return DirectoryAddresses.IsDirectoryName(text) && SaidAs(Mails, v.Text(key[..^1] + "4") ?? "\0");
                case "A8084" or "A8094" or "A80A4": return text == v.Text(key[..^1] + "3") || text == v.Text(key[..^1] + "0");
                // MS-OXOCNTC 2.2.1.11.1: the names without the title, or the company. A new name leaves the first one behind in 0070.
                case "0037": return text == Window() || text == c.DisplayName?.Trim() || text == v.Text("A8005")?.Trim();
                case "0070": return Words(text).All(Words(Join(" ", c.DisplayName, Window(), v.Text("0037"))).Contains);
                case "3A0A": string letters = string.Concat(text.Where(char.IsLetterOrDigit)); return new[] { string.Concat(new[] { c.GivenName, c.MiddleName, c.Surname }.Select(n => n?.Trim()[..1])), string.Concat(Words(Join(" ", c.GivenName, c.MiddleName, c.Surname)).Select(w => w[..1])) }
                    .Any(n => n.Equals(letters, StringComparison.OrdinalIgnoreCase));
                case "A80DA": return IsCodeOf(text, c.HomeAddress?.Country);
                case "A80DB": return IsCodeOf(text, c.BusinessAddress?.Country);
                case "A80DC": return IsCodeOf(text, c.OtherAddress?.Country);
                case "A80DD": return IsCodeOf(text, Letters()?.Country);
                // MS-OXOCNTC 2.2.1.5.3: which item of the calendar has the day. The value is the key of the PST and a number, and the day is in the card.
                case "A804D": return c.Birthday is not null && v.Bytes(key) is { Length: 24 } && v.Raw(key) is null;
                case "A804E": return c.Anniversary is not null && v.Bytes(key) is { Length: 24 } && v.Raw(key) is null;
                // No document has it. It lists places of e-mail addresses, and the addresses are in the card.
                case "A8027": return v.Has(key, (PSTFileFormat.PropertyTypeName)0x1003) && System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>(v.Bytes(key)).ToArray().All(n => n is 0x8080 or 0x8090 or 0x80A0);
                case ['A', '8', '0', 'B' or 'C' or 'D', '0' or '2' or '3' or '4' or '5']: return IsOfFax(key);
                case "A801A": return IsMadeOf(text, c.HomeAddress);
                case "A801B": return IsMadeOf(text, c.BusinessAddress);
                case "A801C": return IsMadeOf(text, c.OtherAddress);
                case "3A15": return IsMadeOf(text, Letters());
                case "3A29": return Letters()?.Street is { } s && Form(s) == Form(text);
                case "3A27": return Letters()?.City == text;
                case "3A28": return Letters()?.State == text;
                case "3A2A": return Letters()?.PostalCode == text;
                case "3A26": return Letters()?.Country == text;
                case "3A2B": return Letters()?.PoBox == text;
                default: return false;
            }
        }
        string Window() => Join(" ", c.GivenName, c.MiddleName, c.Surname, c.NameSuffix) is { Length: > 0 } names ? names : c.CompanyName ?? "";

        // MS-OXOCNTC 2.2.1.2: Outlook makes an address for faxes of each number, so that one can write to it.
        bool IsOfFax(string key)
        {
            string text = v.Text(key)?.Trim() ?? "", address = $"{v.Text(key[..4] + "4")?.Trim()}@{(key[3] switch { 'B' => c.OtherFax, 'C' => c.BusinessFax, _ => c.HomeFax })?.Trim()}";
            bool IsName(string? name) => name is not null && (name == Window() || name == c.DisplayName?.Trim());
            return key[4] switch
            {
                '2' => text == "FAX",
                '3' => text == address && address[^1] != '@',
                '5' => ContactGroupReader.OneOff(v.Bytes(key)) is { Type: "FAX" } entry && IsName(entry.Name) && entry.Address == address,
                _ => IsName(text),
            };
        }
        // Which address the mailing one is a copy of. That it is another one than usual is said by A8022.
        PostalAddress? Letters() => v.Number("A8022") switch { 1 => c.HomeAddress, 2 => c.BusinessAddress, 3 => c.OtherAddress, _ => null };
    }

    internal static ILookup<string, string> Made(List<string> expected) => expected.ToLookup(l => l.StartsWith("certificate ", StringComparison.Ordinal) ? "3A70" : l[..l.IndexOf('=')]);

    /// <summary>The import would write the same bytes.</summary>
    internal static bool IsExact(ContactValues v, string key, ILookup<string, string> made) =>
        v.Whole(key) is { IsWhole: true } whole && (key == "C8540" ? "fields" : key) is var line && made.Contains(line) && ItemReadback.LinesOf(whole).SequenceEqual(made[line])
        && !(key == "0037" && whole.Data is [1, 0, _, _, ..])        // a mark in front of it, which the import does not write
        && (key is not ("A8085" or "A8095" or "A80A5") || ContactGroupReader.OneOff(whole.Data) is { } entry && whole.Data.AsSpan().SequenceEqual(ReplyRecipientEntries.BuildOneOffEntryId(entry.Name, entry.Address)));

    // A field of the import can come back with another number, and it never has a name that Outlook refuses.
    internal static string Field(string key, string value)
    {
        string name = UserFieldWriter.NameOf(key[ContactValues.Field.Length..], []).TrimEnd("0123456789".ToCharArray()).TrimEnd();
        // The original line can say which address was the first. That is a value of its own, and in Outlook the user can have changed it since.
        if (name.EndsWith("E-mail details", StringComparison.Ordinal)) value = Regex.Replace(value, @"(?<=^EMAIL(;[^:""]*)?);PREF=[0-9]+(?=[;:])", "", RegexOptions.IgnoreCase | RegexOptions.Multiline);
        // Quotes around a parameter that does not need them say nothing, and the export writes it without. Those after the colon are a part of the value.
        if (name.EndsWith(" details", StringComparison.Ordinal)) value = Regex.Replace(value, """(?<=^[^:"\r\n]*(?:"[^"\r\n]*"[^:"\r\n]*)*)(?:(?<=;TYPE)="([^";:\r\n]*)"|="([^";:,\r\n]*)")(?=[;:])""", "=$1$2", RegexOptions.IgnoreCase | RegexOptions.Multiline);
        return name + "=" + Form(value);
    }

    /// <summary>What the import would add to an item that did not have it.</summary>
    internal static IEnumerable<string> Absent(ContactValues v, List<string> expected, List<string> kept)
    {
        HashSet<string> fields = v.Keys.Where(k => k.StartsWith(ContactValues.Field, StringComparison.Ordinal)).Select(k => Field(k, v.Raw(k) ?? "")).ToHashSet(StringComparer.Ordinal);
        HashSet<string> own = kept.Select(MeetingValue.Parse).OfType<MeetingValue>().Select(KeptValues.KeyOf).ToHashSet(StringComparer.Ordinal);
        foreach (string line in expected)
        {
            int at = line.IndexOf('=');
            string key = line[..at];
            if (own.Contains(key) || Usual.Contains(key) || key == "S:" + ContactWriter.UidName || (key.StartsWith(ContactValues.Field, StringComparison.Ordinal) ? fields.Contains(Field(key, line[(at + 1)..])) : v.Keys.Contains(key))) continue;
            if (KeptValues.Absent(key) is { } absent) yield return absent.ToLine();
        }
    }

    private static string Join(string between, params string?[] parts) => string.Join(between, parts.Where(p => !string.IsNullOrEmpty(p)));

    /// <summary>The moment is on the day that the card has, on some clock.</summary>
    private static bool Fits(DateTime? stored, DateTimeOffset day) => stored is { } at && (at - day.DateTime).Duration() <= TimeSpan.FromHours(14);

    /// <summary>The import reads a value without blanks around it, and Thunderbird has one kind of line end.</summary>
    private static string Form(string text)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        int equals = text.IndexOf('=');
        return equals < 0 ? text.Trim() : string.Concat(text.AsSpan(0, equals + 1), text.AsSpan(equals + 1).Trim());
    }

    /// <summary>Whether the text has only parts of the address, in any order. Outlook leaves out the country when it is its own.</summary>
    private static bool IsMadeOf(string text, PostalAddress? a)
    {
        if (a is null) return false;
        foreach (string part in new[] { a.Extended, a.Street, a.City, a.State, a.PostalCode, a.Country, a.PoBox }.OfType<string>().OrderByDescending(p => p.Length))
            if (text.IndexOf(part, StringComparison.Ordinal) is >= 0 and var at) text = text.Remove(at, part.Length).Insert(at, "\n");
        return !text.Any(char.IsLetterOrDigit);
    }

    private static HashSet<string> Words(string text) => text.Split([' ', '\r', '\n', '\t', ','], StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

    /// <summary>"DK" beside "Denmark" or "Danmark".</summary>
    private static bool IsCodeOf(string code, string? country)
    {
        if (country is null || code.Length != 2 || !code.All(char.IsAsciiLetter)) return false;
        try { return new RegionInfo(code) is var region && new[] { region.EnglishName, region.NativeName, code }.Contains(country.Trim(), StringComparer.OrdinalIgnoreCase); }
        catch (ArgumentException) { return false; }
    }

    /// <summary>The line of the card is the one that the import had noted.</summary>
    private static bool Matches(VCardLine line, string raw) => VCardText.Parse($"BEGIN:VCARD\r\n{raw}\r\nEND:VCARD") is [var was] && was.Name == line.Name && was.Text.Trim() == line.Text.Trim()
        && was.Parameters.Where(p => p.Key is not ("PREF" or "ENCODING" or "CHARSET" or "VALUE")).All(p => line.Values(p.Key).Contains(p.Value));
}
