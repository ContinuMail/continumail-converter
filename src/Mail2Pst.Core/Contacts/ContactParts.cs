// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;

namespace Mail2Pst.Core.Contacts;

internal enum PhoneKind { Business, Home, Mobile, Pager, BusinessFax, HomeFax, Fax, Other, Car, Isdn, TextPhone, Company, Assistant, Callback, Radio, Primary, Telex }

/// <summary>Puts repeated values into the fields that Outlook has for them, and the rest into fields with a name.</summary>
internal sealed class ContactParts
{
    private readonly ContactRecord _c;
    private readonly List<string> _warnings;
    private readonly List<(PhoneKind Kind, string Number)> _phones = new();
    private readonly List<(string Kind, PostalAddress Address)> _addresses = new();

    // MS-OXVCARD 2.1.3.4.1 and 2.1.3.9.5
    private static readonly Dictionary<PhoneKind, (int Place, string Name)> MorePhones = new()
    {
        [PhoneKind.Car] = (0x3A1E, "Car phone"), [PhoneKind.Isdn] = (0x3A2D, "ISDN"), [PhoneKind.TextPhone] = (0x3A4B, "Text phone"), [PhoneKind.Company] = (0x3A57, "Company phone"),
        [PhoneKind.Assistant] = (0x3A2E, "Assistant phone"), [PhoneKind.Callback] = (0x3A02, "Callback phone"), [PhoneKind.Radio] = (0x3A1D, "Radio phone"),
        [PhoneKind.Primary] = (0x3A1A, "Primary phone"), [PhoneKind.Telex] = (0x3A2C, "Telex"),     // only the export writes these
    };

    public ContactParts(ContactRecord contact, List<string> warnings) => (_c, _warnings) = (contact, warnings);

    public void Phone(PhoneKind kind, string? number) { if (!string.IsNullOrWhiteSpace(number)) _phones.Add((kind, number.Trim())); }

    /// <param name="kind">Business, Home or Other.</param>
    public void Address(string kind, PostalAddress address) { if (!address.IsEmpty) _addresses.Add((kind, address)); }

    public void Extra(string name, string? value) { if (!string.IsNullOrWhiteSpace(value)) _c.UserFields.Add(new(name, value)); }

    /// <summary>A further value of a kind that Outlook has room for, under the next free number.</summary>
    public void Again(string name, string value, int from = 2)
    {
        while (_c.UserFields.Exists(f => f.Name == $"{name} {from}")) from++;
        Extra($"{name} {from}", value);
    }

    /// <summary>A text with one place in Outlook. A further one is in a field.</summary>
    public void Place(int place, string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        if (!_c.Places.TryGetValue(place, out string? there)) _c.Places[place] = value;
        else if (there != value) Again(name, value);
    }

    /// <summary>Outlook has room for three addresses. The first one is the preferred one in both programs.</summary>
    public void Emails(IEnumerable<string> addresses)
    {
        foreach (string address in addresses.Where(a => !string.IsNullOrWhiteSpace(a)))
            if (_c.Emails.Count < 3) _c.Emails.Add(address.Trim()); else Again("E-mail", address, 4);
    }

    /// <summary>A day of a year, or a day without one. Everything else is kept as it is written.</summary>
    public void Date(bool anniversary, int? year, int? month, int? day, string raw, bool exact = true)
    {
        string name = anniversary ? "Anniversary" : "Birthday", item = $"[{_c.SourceCardId}] the {name.ToLowerInvariant()}";
        if (year is ContactRecord.NoYear or 0) year = null;
        DateTimeOffset? date = null;
        if (month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year is >= 1 and <= 9999 ? year.Value : ContactRecord.NoYear, month.Value) && year is null or (>= 1 and <= 9999))
            date = new DateTimeOffset(year ?? ContactRecord.NoYear, month!.Value, day!.Value, 0, 0, 0, TimeSpan.Zero);
        if ((anniversary ? _c.Anniversary : _c.Birthday) is not null) { Extra(name, raw); return; }
        if (date is null) { Extra(name, raw); _warnings.Warn("contact-birthday-unreadable", $"{item} is not a whole date, so it is in a field of its own"); return; }
        // An earlier line of the card was no whole date. Nobody knows which of the two is right.
        if (_c.UserFields.Exists(f => f.Name == name)) _warnings.Warn("contact-birthday-unreadable", $"{item} is in the card twice, and one of them is not a whole date", Reporting.IssueOrigin.Converter);
        if (!PstDates.Fits(date.Value.DateTime)) { Extra(name, raw); _warnings.Warn("date-out-of-range", $"{item} is before 1601, so it is in a field of its own"); return; }
        if (year is null) { Extra(name, raw); _warnings.Warn("contact-birthday-without-year", $"{item} has no year. Outlook needs one, so it shows 1604"); }
        else if (!exact) Extra(name, raw);   // it has a time too
        if (anniversary) _c.Anniversary = date; else _c.Birthday = date;
    }

    public static (int?, int?, int?) Parts(string? year, string? month, string? day) => (Number(year), Number(month), Number(day));
    private static int? Number(string? text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : null;

    /// <summary>Gives the numbers and addresses their places. To be called last.</summary>
    public void Finish()
    {
        if (_c.Photo is { ShownByOutlook: false }) _warnings.Warn("contact-photo-not-shown", $"[{_c.SourceCardId}] Outlook does not show photos of this format");
        foreach (var (kind, numbers) in _phones.GroupBy(p => p.Kind).Select(g => (g.Key, g.Select(p => p.Number).ToList())))
        {
            string? second = numbers.ElementAtOrDefault(1);
            int places = 1;
            switch (kind)
            {
                case PhoneKind.Business: (_c.BusinessPhone, _c.BusinessPhone2, places) = (numbers[0], second, 2); break;
                case PhoneKind.Home: (_c.HomePhone, _c.HomePhone2, places) = (numbers[0], second, 2); break;
                case PhoneKind.Mobile: _c.MobilePhone = numbers[0]; break;
                case PhoneKind.Pager: _c.PagerNumber = numbers[0]; break;
                case PhoneKind.BusinessFax: _c.BusinessFax = numbers[0]; break;
                case PhoneKind.HomeFax: _c.HomeFax = numbers[0]; break;
                case PhoneKind.Fax: _c.OtherFax = numbers[0]; break;
                case PhoneKind.Other: _c.OtherPhone = numbers[0]; break;
                default: _c.Places[MorePhones[kind].Place] = numbers[0]; break;
            }
            string name = kind switch { PhoneKind.Business => "Business phone", PhoneKind.Home => "Home phone", PhoneKind.Mobile => "Mobile phone", PhoneKind.Pager => "Pager", PhoneKind.BusinessFax => "Business fax", PhoneKind.HomeFax => "Home fax", PhoneKind.Fax => "Fax", PhoneKind.Other => "Other phone", _ => MorePhones[kind].Name };
            for (int i = places; i < numbers.Count; i++)
            {
                Extra($"{name} {i + 1}", numbers[i]);
                // One of them can also stand where Outlook shows and dials it.
                if (kind is PhoneKind.Business or PhoneKind.Home or PhoneKind.Mobile && !_phones.Exists(p => p.Kind == PhoneKind.Other)) _c.OtherPhone ??= numbers[i];
            }
        }
        foreach (var (kind, all) in _addresses.GroupBy(a => a.Kind).Select(g => (g.Key, g.Select(a => a.Address).ToList())))
        {
            if (kind == "Business") _c.BusinessAddress = all[0]; else if (kind == "Home") _c.HomeAddress = all[0]; else _c.OtherAddress = all[0];
            Extra($"{kind} address extension", all[0].Extended);
            for (int i = 1; i < all.Count; i++)
            {
                Extra($"{kind} address {i + 1}", all[i].ToString());
                if (!_addresses.Exists(a => a.Kind == "Other")) _c.OtherAddress ??= all[i];
            }
        }
        if (_c.UserFields.Count > 0) _warnings.Warn("values-in-user-fields", $"[{_c.SourceCardId}] values that Outlook has no field for are in user-defined fields", Reporting.IssueOrigin.Destination);
    }
}
