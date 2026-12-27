// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Calendar;
using Mail2Pst.Core.Models;

namespace Mail2Pst.Core.Contacts;

/// <summary>
/// Maps the vCard of a contact to the fields of Outlook. What Outlook has no field for goes into user-defined fields, so
/// that no line gets lost: a value under its name, and a line that says more than its value as "details".
/// </summary>
internal class VCardContactMapper
{
    // Marks for the exchange of cards, which no program shows.
    private static readonly HashSet<string> Bookkeeping = new() { "VERSION", "UID", "PRODID", "CLIENTPIDMAP" };
    // What the mapping reads itself, or what only says how the value is written.
    private static readonly HashSet<string> Understood = new() { "VALUE", "ENCODING", "CHARSET", "PID", "PREF", "TYPE", "X-APPLE-OMIT-YEAR", "MEDIATYPE" };

    /// <param name="rows">What the address book has beside the vCard. Thunderbird uses only what a vCard cannot hold.</param>
    public ContactRecord Map(List<VCardLine> card, string cardId, List<string> warnings, IReadOnlyDictionary<string, string>? rows = null, string? folder = null)
    {
        var c = new ContactRecord { SourceCardId = cardId };
        var parts = new ContactParts(c, warnings);
        var labels = card.Where(l => l is { Group: not null, Name: "X-ABLABEL" }).GroupBy(l => l.Group!).ToDictionary(g => g.Key, g => LabelOf(g.First()));
        var emails = new List<VCardLine>();
        var notes = new List<string>();
        var nicknames = new List<string>();
        var pages = new List<(bool Home, bool Work, string Text)>();
        bool name = false;

        // The preferred one of several gets the field of Outlook. Lines without a preference stay in their order.
        foreach (VCardLine line in card.OrderBy(l => l.Name is "TEL" or "ADR" or "URL" or "IMPP" or "EMAIL" or "LANG" or "KEY" ? l.Preference : 0))
        {
            string text = line.Text.Trim();
            if (text.Length == 0 || Bookkeeping.Contains(line.Name) || (line.Name == "KIND" && text.Equals("individual", StringComparison.OrdinalIgnoreCase))) continue;
            string[] types = line.Types.Where(t => t is not ("pref" or "voice" or "internet" or "text")).ToArray(), known = Array.Empty<string>();
            string details = line.Name;
            bool more = false;
            // The person that a line names: one of the types, or the label that Apple gives it.
            string? relation = line.Name == "X-ABRELATEDNAMES" ? line.Group is { } named && labels.GetValueOrDefault(named)?.ToLowerInvariant() is { } apple && Relations.Contains(apple) ? apple : null
                : line.Name == "RELATED" && IsName(line) ? Relations.FirstOrDefault(r => types.Contains(r)) : null;
            switch (line.Name)
            {
                case "FN": First(c.DisplayName, v => c.DisplayName = v, "Display name"); details = "Display name"; break;
                case "N":
                    if (name) { parts.Again("Name", line.Value); break; }
                    name = true;
                    string?[] n = Components(line.Value, " ");
                    (c.Surname, c.GivenName, c.MiddleName, c.NamePrefix, c.NameSuffix) = (n[0], n[1], n[2], n[3], n[4]);
                    more = n.Skip(5).Any(p => p is not null);   // RFC 9554 has parts behind these
                    details = "Name";
                    break;
                case "NICKNAME": nicknames.AddRange(VCardText.Split(line.Value, ',').Select(v => VCardText.Unescape(v).Trim()).Where(v => v.Length > 0)); more = VCardText.Split(line.Value, ',').Any(v => VCardText.Unescape(v).Contains(", ")); details = "Nickname"; break;
                case "ORG":
                    string?[] org = Components(line.Value, null);
                    string? units = Null(string.Join("; ", org.Skip(1).Where(u => u is not null)));
                    if (c.CompanyName is null && c.Department is null) (c.CompanyName, c.Department) = (org[0], units);
                    else parts.Again("Company", string.Join("; ", org.Where(o => o is not null)));
                    // The units share one field, so where one ends must be told by the "; ".
                    List<string> written = VCardText.Split(line.Value, ';').Select(o => VCardText.Unescape(o).Trim()).ToList();
                    more = written.Count > 2 && written.Skip(1).Any(o => o.Length == 0 || o.Contains(';')) || written.Count > 1 && c.CompanyName != org[0];
                    details = "Company";
                    break;
                case "TITLE": First(c.JobTitle, v => c.JobTitle = v, "Job title"); details = "Job title"; break;
                case "ROLE": First(c.Profession, v => c.Profession = v, "Profession"); details = "Profession"; break;
                case "EMAIL": emails.Add(line); details = "E-mail"; break;
                case "X-MS-TEL" when types.Select(t => t switch { "assistant" => PhoneKind.Assistant, "callback" => PhoneKind.Callback, "company" => PhoneKind.Company, "radio" => PhoneKind.Radio, "ttytdd" => PhoneKind.TextPhone, _ => (PhoneKind?)null }).FirstOrDefault(k => k is not null) is { } special:
                    parts.Phone(special, text);
                    known = new[] { special == PhoneKind.TextPhone ? "ttytdd" : special.ToString().ToLowerInvariant() };
                    details = "Phone";
                    break;
                case "TEL":
                    if (text.StartsWith("tel:", StringComparison.OrdinalIgnoreCase)) text = text[4..];
                    bool home = types.Contains("home"), work = types.Contains("work");
                    PhoneKind kind = types.Contains("fax") ? work ? PhoneKind.BusinessFax : home ? PhoneKind.HomeFax : PhoneKind.Fax
                        : types.Contains("pager") ? PhoneKind.Pager : types.Contains("cell") ? PhoneKind.Mobile
                        : types.Contains("car") ? PhoneKind.Car : types.Contains("isdn") ? PhoneKind.Isdn : types.Contains("textphone") ? PhoneKind.TextPhone : types.Contains("main-number") ? PhoneKind.Company
                        : work ? PhoneKind.Business : home ? PhoneKind.Home : PhoneKind.Other;
                    // Kinds that a vCard has no name for. The export of a PST gives them one.
                    if (kind == PhoneKind.Other && types.Select(OwnKind).FirstOrDefault(k => k is not null) is { } unnamed) kind = unnamed;
                    parts.Phone(kind, text);
                    known = kind switch
                    {
                        PhoneKind.Business => new[] { "work" }, PhoneKind.Home => new[] { "home" }, PhoneKind.Mobile => new[] { "cell" }, PhoneKind.Pager => new[] { "pager" },
                        PhoneKind.BusinessFax => new[] { "fax", "work" }, PhoneKind.HomeFax => new[] { "fax", "home" }, PhoneKind.Fax => new[] { "fax" },
                        PhoneKind.Car => new[] { "car" }, PhoneKind.Isdn => new[] { "isdn" }, PhoneKind.TextPhone => new[] { "textphone" }, PhoneKind.Company => new[] { "main-number", "work" },
                        PhoneKind.Other => known, _ => new[] { "x-" + kind.ToString().ToLowerInvariant() },
                    };
                    details = "Phone";
                    break;
                case "ADR":
                    string?[] a = Components(line.Value, "\r\n");
                    string place = types.Contains("work") ? "Business" : types.Contains("home") ? "Home" : "Other";
                    parts.Address(place, new() { PoBox = a[0], Extended = a[1], Street = a[2], City = a[3], State = a[4], PostalCode = a[5], Country = a[6] });
                    known = place == "Business" ? new[] { "work" } : new[] { "home" };
                    more = a.Skip(7).Any(p => p is not null);
                    details = "Address";
                    break;
                case "URL": pages.Add((types.Contains("home"), types.Contains("work"), text)); known = new[] { types.Contains("home") ? "home" : "work" }; details = "Web page"; break;
                case "IMPP": case "X-MS-IMADDRESS": First(c.InstantMessaging, v => c.InstantMessaging = v, "IM address"); details = "IM address"; break;
                case "LANG": First(c.Language, v => c.Language = v, "Language"); details = "Language"; break;
                case "BDAY": Date(false); details = "Birthday"; break;
                case "ANNIVERSARY": case "X-ANNIVERSARY": case "X-MS-ANNIVERSARY": Date(true); details = "Anniversary"; break;
                case "X-ABDATE" when line.Group is { } g && labels.GetValueOrDefault(g) == "Anniversary": Date(true); details = "Anniversary"; break;
                case "NOTE": notes.Add(line.Text); details = "Note"; break;
                case "CATEGORIES":
                    var (names, exact) = TagIdentity.Divide(VCardText.Split(line.Value, ',').Select(v => VCardText.Unescape(v).Trim()).ToList());
                    foreach (string whole in exact) parts.Extra("Category", whole);
                    foreach (string category in names)
                        if (category.Length == 0 || c.Categories.Contains(category)) continue;
                        else if (c.Categories.Contains(category, StringComparer.OrdinalIgnoreCase)) parts.Extra("Category", category);   // the same one in Outlook
                        else c.Categories.Add(category);
                    details = "Categories";
                    break;
                case "GENDER":
                    c.Gender = text.ToUpperInvariant() switch { "F" => 1, "M" => 2, _ => null };
                    if (c.Gender is null) parts.Extra("Gender", text);
                    break;
                case "REV":
                    if (DateTime.TryParseExact(line.Text.Trim(), new[] { "yyyyMMdd'T'HHmmss'Z'", "yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFF'Z'" }, System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out DateTime changed)) c.ModifiedUtc = changed;
                    else parts.Extra("Changed", text);
                    continue;
                case "PHOTO":
                    Photo(line, c, parts, warnings);
                    parts.Extra("Photo details", string.Join(";", line.Parameters.Where(p => p.Key is not ("TYPE" or "ENCODING" or "VALUE" or "MEDIATYPE" or "PREF")).Select(p => $"{p.Key}={p.Value}")));
                    if (line.Group is { } pictured && labels.TryGetValue(pictured, out string? caption)) parts.Extra("Label", $"Photo: {caption}");
                    continue;
                case "X-CUSTOM1": case "X-CUSTOM2": case "X-CUSTOM3": case "X-CUSTOM4":
                    ref string? custom = ref c.Custom[line.Name[^1] - '1'];
                    if (custom is null) custom = text; else parts.Again($"Custom {line.Name[^1]}", text);
                    break;
                case "X-ABLABEL":
                    // The first one of a group stands with the line that it belongs to.
                    VCardLine? of = line.Group is null ? null : card.Find(l => l.Group == line.Group && l.Name != "X-ABLABEL");
                    if (of is null) parts.Extra("Label", LabelOf(line));
                    else if (LabelOf(line) != labels[line.Group!]) parts.Extra("Label", $"{(of.Name == "PHOTO" ? "Photo" : of.Text.Trim())}: {LabelOf(line)}");
                    continue;
                case "TZ": parts.Extra("Time zone", text); break;
                case "GEO": parts.Extra("Geographic position", text); break;
                case "RELATED" or "X-ABRELATEDNAMES" when relation is not null: Related(relation); known = new[] { relation }; details = "Related to"; break;
                case "X-MS-CHILD": case "X-CHILD": c.Children.Add(text); known = new[] { "n" }; break;
                // The names of Outlook, Evolution and KAddressBook, and those without a program in them
                case var own when Regex.Match(own, "^X-(?:MS-|EVOLUTION-|KADDRESSBOOK-X-)?(SPOUSE|MANAGER|ASSISTANT)(?:S?-?NAME)?$") is { Success: true } who:
                    Related(who.Groups[1].Value.ToLowerInvariant());
                    known = new[] { "n" };
                    break;
                case "X-PHONETIC-FIRST-NAME": case "X-PHONETIC-LAST-NAME":
                    parts.Place(line.Name == "X-PHONETIC-FIRST-NAME" ? 0x802C : 0x802D, line.Name, text);
                    parts.Extra(line.Name == "X-PHONETIC-FIRST-NAME" ? "Phonetic first name" : "Phonetic last name", text);
                    break;
                case "HOBBY": case "X-MS-INTERESTS": parts.Place(0x3A43, "Hobbies", text); details = "Hobbies"; break;
                case "FBURL": parts.Place(0x80D8, "Free/busy address", text); details = "Free/busy address"; break;
                case "RELATED": parts.Extra("Related to", text); break;
                case "KEY":
                    if (Certificate(line) is { } certificate) { if (!c.Certificates.Exists(k => k.AsSpan().SequenceEqual(certificate))) c.Certificates.Add(certificate); known = new[] { "x509" }; }
                    else parts.Extra("Key", text);
                    details = "Key";
                    break;
                case "": parts.Extra("Unreadable line", line.Raw); continue;
                default: parts.Extra(line.Name, text); break;
            }
            // The place in Outlook does not say this about the value.
            bool ranked = line.Preference <= 100 && line.Name is not "EMAIL" && card.Count(l => l.Name == line.Name) > 1;
            if (more || ranked || types.Except(known).Any() || line.Parameters.Exists(p => !Understood.Contains(p.Key))) parts.Extra($"{details} details", line.Raw);
            if (line.Group is { } group && labels.TryGetValue(group, out string? label) && line.Name != "X-ABDATE" && !(line.Name == "X-ABRELATEDNAMES" && relation is not null)) parts.Extra("Label", $"{text}: {label}");
            else if (line.Name == "X-ABDATE" && line.Group is { } dated && labels.GetValueOrDefault(dated) is { } said && said != "Anniversary") parts.Extra("Label", $"{text}: {said}");

            void Related(string to)
            {
                if (to == "child") c.Children.Add(text);
                else parts.Place(to switch { "spouse" => 0x3A48, "manager" => 0x3A4E, _ => 0x3A30 }, char.ToUpperInvariant(to[0]) + to[1..], text);
            }

            void First(string? there, Action<string> put, string field) { if (there is null) put(text); else parts.Again(field, text); }

            void Date(bool anniversary)
            {
                // 19800229, 1980-02-29, --0229, --02-29, and with a time behind it
                Match m = Regex.Match(text, @"^(\d{4}|-)-?(\d{2})-?(\d{2})(T.*)?$");
                bool written = m.Success && !line.Values("VALUE").Any(v => v.Equals("text", StringComparison.OrdinalIgnoreCase));
                var (y, mo, d) = written ? ContactParts.Parts(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value) : (null, null, null);
                if (y is not null && line.Values("X-APPLE-OMIT-YEAR").FirstOrDefault() == m.Groups[1].Value) y = null;
                parts.Date(anniversary, y, mo, d, text, exact: !m.Groups[4].Success);
            }
        }

        parts.Emails(emails.Select(e => Regex.Replace(e.Text.Trim(), "^mailto:", "", RegexOptions.IgnoreCase)));
        c.Nickname = Null(string.Join(", ", nicknames));
        c.Notes = Null(string.Join("\r\n", notes));
        // Outlook has a page for the work and a personal one. A page without a kind takes the first, which Outlook shows.
        foreach (var page in pages.OrderBy(p => !p.Work))
            if (page.Home) { if (c.PersonalHomePage is null) c.PersonalHomePage = page.Text; else parts.Again("Personal web page", page.Text); }
            else { if (c.Webpage is null) c.Webpage = page.Text; else parts.Again("Web page", page.Text); }
        if (rows is not null) ContactPropertyMapper.Rest(rows, c, parts, warnings, folder);
        parts.Finish();
        return c;
    }

    private static PhoneKind? OwnKind(string type) => type switch
    {
        "x-assistant" => PhoneKind.Assistant, "x-callback" => PhoneKind.Callback, "x-radio" => PhoneKind.Radio, "x-primary" => PhoneKind.Primary, "x-telex" => PhoneKind.Telex, _ => null,
    };

    // RFC 6350 has only the first two. Outlook has a place for each.
    private static readonly string[] Relations = { "spouse", "child", "manager", "assistant" };

    /// <summary>A relation is an address of a card, or a name.</summary>
    private static bool IsName(VCardLine line) => line.Values("VALUE").Any(v => v.Equals("text", StringComparison.OrdinalIgnoreCase)) || !Regex.IsMatch(line.Text.Trim(), @"^[A-Za-z][A-Za-z0-9+.-]*:\S");

    private static string LabelOf(VCardLine line) => Regex.Replace(line.Text, @"^_\$!<(.*)>!\$_$", "$1");

    private static void Photo(VCardLine line, ContactRecord c, ContactParts parts, List<string> warnings)
    {
        string text = line.Value.Trim();
        byte[]? bytes = null;
        string type = line.Types.FirstOrDefault(t => t != "pref") ?? line.Values("MEDIATYPE").FirstOrDefault() ?? "jpeg";
        if (text.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) IcalDataUri.TryDecode(VCardText.Unescape(text), out type, out bytes);
        else if (line.Values("ENCODING").Any(e => e.ToUpperInvariant() is "B" or "BASE64"))
            try { bytes = Convert.FromBase64String(Regex.Replace(text, @"\s", "")); } catch (FormatException) { }
        else
        {
            parts.Extra("Photo", line.Text);
            warnings.Warn("contact-photo-external", $"[{c.SourceCardId}] the photo is only a link to an external place");
            return;
        }
        if (bytes is not { Length: > 0 } || c.Photo is not null)
        {
            parts.Extra("Photo", line.Raw);
            if (c.Photo is null) warnings.Warn("contact-photo-encoding", $"[{c.SourceCardId}] the photo could not be read");
            return;
        }
        c.Photo = new ContactPhoto { Bytes = bytes, MediaType = type.Contains('/') ? type : $"image/{type.Replace("jpg", "jpeg")}" };
    }

    /// <summary>The certificate that Outlook has a page for. Null for a link, a key of PGP and everything else.</summary>
    private static byte[]? Certificate(VCardLine line)
    {
        string text = VCardText.Unescape(line.Value.Trim());
        byte[]? bytes = null;
        if (text.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) IcalDataUri.TryDecode(text, out _, out bytes);
        else if (line.Values("ENCODING").Any(e => e.ToUpperInvariant() is "B" or "BASE64"))
            try { bytes = Convert.FromBase64String(Regex.Replace(text, @"\s", "")); } catch (FormatException) { }
        if (bytes is not [0x30, ..]) return null;
        try
        {
            using X509Certificate2 found = X509CertificateLoader.LoadCertificate(bytes);
            return found.RawData.AsSpan().SequenceEqual(bytes) && bytes.Length <= ushort.MaxValue - 4 ? bytes : null;
        }
        catch (CryptographicException) { return null; }
    }

    /// <summary>The parts of a value with ; between them, at least seven.</summary>
    /// <param name="join">What goes between the values of a part, or null if a part has one value.</param>
    private static string?[] Components(string value, string? join)
    {
        var found = VCardText.Split(value, ';').Select(p => Null(string.Join(join, (join is null ? new() { p } : VCardText.Split(p, ',')).Select(v => VCardText.Unescape(v).Trim()).Where(v => v.Length > 0)))).ToList();
        while (found.Count < 7) found.Add(null);
        return found.ToArray();
    }

    private static string? Null(string s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
