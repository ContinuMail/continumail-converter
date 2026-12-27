// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Models;

namespace Mail2Pst.Core.Contacts;

/// <summary>Maps Thunderbird card property dictionaries (SQLite + Mork share key names) to ContactRecord.</summary>
public class ContactPropertyMapper
{
    // Counters, keys and settings of Thunderbird that say nothing about the person.
    private static readonly HashSet<string> Bookkeeping = new(StringComparer.Ordinal)
    {
        "UID", "_vCard", "_etag", "_href", "PopularityIndex", "LastModifiedDate", "RecordKey", "DbRowID", "LowercasePrimaryEmail", "LowercaseSecondEmail", "PreferDisplayName",
        "AllowRemoteContent", "PhotoType", "PhotoName", "PhotoURI",
    };
    // BANISHED_PROPERTIES of Thunderbird: with a vCard, only the vCard says these. Custom1 to 4 are looked at apart.
    private static readonly HashSet<string> InVCard = new(StringComparer.Ordinal)
    {
        "PrimaryEmail", "SecondEmail", "DisplayName", "NickName", "Notes", "Company", "Department", "JobTitle", "BirthDay", "BirthMonth", "BirthYear", "AnniversaryDay", "AnniversaryMonth",
        "AnniversaryYear", "LastName", "FirstName", "AdditionalNames", "NamePrefix", "NameSuffix", "HomePOBox", "HomeAddress2", "HomeAddress", "HomeCity", "HomeState", "HomeZipCode",
        "HomeCountry", "WorkPOBox", "WorkAddress2", "WorkAddress", "WorkCity", "WorkState", "WorkZipCode", "WorkCountry", "HomePhone", "WorkPhone", "FaxNumber", "PagerNumber",
        "CellularNumber", "WebPage1", "WebPage2", "Custom1", "Custom2", "Custom3", "Custom4",
    };
    private static readonly (string Key, string Name)[] Messengers =
        { ("_GoogleTalk", "Google Talk"), ("_AimScreenName", "AIM"), ("_Yahoo", "Yahoo"), ("_Skype", "Skype"), ("_QQ", "QQ"), ("_MSN", "MSN"), ("_ICQ", "ICQ"), ("_JabberId", "XMPP"), ("_IRC", "IRC") };

    /// <param name="folder">Where the address book is. Thunderbird keeps the photos of old cards beside it.</param>
    public ContactRecord Map(IReadOnlyDictionary<string, string> p, string? cardId, List<string>? warnings = null, string? folder = null)
    {
        warnings ??= new ForwardWarnings();
        string? Get(string key) => ContactPropertyMapper.Get(p, key);

        var c = new ContactRecord
        {
            SourceCardId = cardId,
            DisplayName = Get("DisplayName"),
            NamePrefix = Get("NamePrefix"),
            GivenName = Get("FirstName"),
            MiddleName = Get("AdditionalNames"),
            Surname = Get("LastName"),
            NameSuffix = Get("NameSuffix"),
            Nickname = Get("NickName"),
            CompanyName = Get("Company"),
            JobTitle = Get("JobTitle"),
            Department = Get("Department"),
            Webpage = Get("WebPage1"),
            PersonalHomePage = Get("WebPage2"),
            Notes = Get("Notes"),
        };
        var parts = new ContactParts(c, warnings);
        parts.Emails(new[] { Get("PrimaryEmail"), Get("SecondEmail") }.OfType<string>());
        foreach (var (kind, key) in new[] { (PhoneKind.Business, "WorkPhone"), (PhoneKind.Home, "HomePhone"), (PhoneKind.Mobile, "CellularNumber"), (PhoneKind.Fax, "FaxNumber"), (PhoneKind.Pager, "PagerNumber") })
        {
            parts.Phone(kind, Get(key));
        }
        foreach (var (kind, key) in new[] { ("Home", "Home"), ("Business", "Work") })
            parts.Address(kind, new()
            {
                PoBox = Get(key + "POBox"), Extended = Get(key + "Address2"), Street = Get(key + "Address"), City = Get(key + "City"),
                State = Get(key + "State"), PostalCode = Get(key + "ZipCode"), Country = Get(key + "Country"),
            });
        Date(false, "Birth");
        Date(true, "Anniversary");
        Rest(p, c, parts, warnings, folder);
        parts.Finish();
        return c;

        void Date(bool anniversary, string key)
        {
            // Old address books write 0 for a part that is not there.
            string?[] raw = new[] { "Year", "Month", "Day" }.Select(s => Get(key + s)?.Trim()).Select(s => s?.Trim('0').Length > 0 ? s : null).ToArray();
            if (raw.All(r => r is null)) return;
            var (y, m, d) = ContactParts.Parts(raw[0], raw[1], raw[2]);
            parts.Date(anniversary, y, raw[0] is not null && y is null ? null : m, d, string.Join('-', raw.Select(r => r ?? "?")));
        }
    }

    private static string? Get(IReadOnlyDictionary<string, string> p, string key) => p.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v) ? v : null;

    /// <summary>What a card has that Thunderbird does not move into a vCard.</summary>
    internal static void Rest(IReadOnlyDictionary<string, string> p, ContactRecord c, ContactParts parts, List<string> warnings, string? folder)
    {
        for (int i = 0; i < 4; i++) c.Custom[i] ??= Get(p, $"Custom{i + 1}");
        if (long.TryParse(p.GetValueOrDefault("LastModifiedDate"), out long changed) && changed is > 0 and < 253402300800) c.ModifiedUtc ??= DateTimeOffset.FromUnixTimeSeconds(changed).UtcDateTime;
        Photo(p, c, parts, warnings, folder);
        foreach (var (key, value) in p.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (Bookkeeping.Contains(key) || InVCard.Contains(key) || (key == "PreferMailFormat" && value is not ("1" or "2"))) continue;
            string? messenger = Messengers.FirstOrDefault(m => m.Key == key).Name;
            if (messenger is not null && !string.IsNullOrWhiteSpace(value)) c.InstantMessaging ??= value;
            if (key == "SpouseName") { parts.Place(0x3A48, "Spouse", value); continue; }
            // Outlook shows these only when it has Japanese as a language, so they are in a field too.
            if (key is "PhoneticFirstName" or "PhoneticLastName") parts.Place(key == "PhoneticFirstName" ? 0x802C : 0x802D, key, value);
            parts.Extra(messenger ?? key switch
            {
                "FamilyName" => "Family name", "PhoneticFirstName" => "Phonetic first name", "PhoneticLastName" => "Phonetic last name",
                "PreferMailFormat" => "Preferred mail format", _ => key,
            }, key == "PreferMailFormat" ? value == "1" ? "Plain text" : "HTML" : value);
        }
    }

    /// <summary>The photo of a card that has none in its vCard: a file in the folder Photos of the profile, or a link.</summary>
    private static void Photo(IReadOnlyDictionary<string, string> p, ContactRecord c, ContactParts parts, List<string> warnings, string? folder)
    {
        string? name = p.GetValueOrDefault("PhotoName"), uri = p.GetValueOrDefault("PhotoURI");
        if (c.Photo is not null || (string.IsNullOrWhiteSpace(name) && (string.IsNullOrWhiteSpace(uri) || uri.StartsWith("chrome:", StringComparison.OrdinalIgnoreCase)))) return;
        if (!string.IsNullOrWhiteSpace(name) && folder is not null && name == Path.GetFileName(name))
        {
            string file = Path.Combine(folder, "Photos", name);
            try
            {
                if (File.Exists(file) && File.ReadAllBytes(file) is { Length: > 0 } bytes)
                {
                    c.Photo = new ContactPhoto { Bytes = bytes, MediaType = "image/" + Path.GetExtension(name).TrimStart('.').ToLowerInvariant().Replace("jpg", "jpeg") };
                    return;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        parts.Extra("Photo", string.IsNullOrWhiteSpace(uri) ? name : uri);
        warnings.Warn("contact-photo-external", $"[{c.SourceCardId}] the photo is only a link, and its file is not in the profile");
    }
}
