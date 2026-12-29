// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Mail2Pst.Core.Contacts;
using Mail2Pst.Core.Discovery;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;
using Microsoft.Data.Sqlite;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Contacts;

/// <summary>No line of a vCard may get lost: it has a place in Outlook, or a field of its own.</summary>
public class ContactFidelityTests
{
    private static (ContactRecord Contact, string[] Codes) Map(string lines, string version = "4.0")
    {
        var warnings = new ForwardWarnings();
        var c = new VCardContactMapper().Map(VCardText.Parse($"BEGIN:VCARD\r\nVERSION:{version}\r\n{lines}\r\nEND:VCARD\r\n")!, "c", warnings);
        return (c, warnings.Classified().Select(w => w.Code).ToArray());
    }
    private static string[] Fields(ContactRecord c) => c.UserFields.Select(f => $"{f.Name}={f.Value}").ToArray();

    [Fact]
    public void Repeated_numbers_take_the_places_that_Outlook_has_and_then_fields()
    {
        var (c, codes) = Map("TEL;TYPE=work:1\r\nTEL;TYPE=work:2\r\nTEL;TYPE=work:3\r\nTEL;TYPE=home:4\r\nTEL;TYPE=home:5\r\nTEL;TYPE=cell:6\r\nTEL;TYPE=cell:7\r\nTEL;TYPE=fax:8\r\n"
            + "TEL;TYPE=\"work,fax\":9\r\nTEL;TYPE=home;TYPE=fax:10\r\nTEL;TYPE=pager:11\r\nTEL;VALUE=uri:tel:+45-12");
        Assert.Equal(("1", "2", "4", "5", "6"), (c.BusinessPhone, c.BusinessPhone2, c.HomePhone, c.HomePhone2, c.MobilePhone));
        Assert.Equal(("8", "9", "10", "11", "+45-12"), (c.OtherFax, c.BusinessFax, c.HomeFax, c.PagerNumber, c.OtherPhone));
        Assert.Equal(new[] { "Business phone 3=3", "Mobile phone 2=7" }, Fields(c));
        Assert.Equal(new[] { "values-in-user-fields" }, codes);
    }

    [Fact]
    public void A_further_number_stands_in_the_free_place_too()
    {
        var (c, _) = Map("TEL;TYPE=cell:6\r\nTEL;TYPE=cell:7");
        Assert.Equal(("6", "7", "Mobile phone 2=7"), (c.MobilePhone, c.OtherPhone, Fields(c).Single()));
    }

    [Fact]
    public void Every_e_mail_address_is_kept_and_the_preferred_one_is_the_first()
    {
        var (c, _) = Map("EMAIL:a@example.com\r\nEMAIL;PREF=1:b@example.com\r\nEMAIL:c@example.com\r\nEMAIL:d@example.com\r\nEMAIL;TYPE=work:e@example.com");
        Assert.Equal(new[] { "b@example.com", "a@example.com", "c@example.com" }, c.Emails);
        Assert.Equal(new[] { "E-mail details=EMAIL;TYPE=work:e@example.com", "E-mail 4=d@example.com", "E-mail 5=e@example.com" }, Fields(c));
    }

    [Fact]
    public void New_parts_of_a_name_and_an_address_are_kept()
    {
        const string name = "N:Lee;Ann;;;;Garcia;Jr.", home = "ADR;TYPE=home:;;Main St 1;Town;;1000;DK;Room 5;Apt 7;3rd floor";
        var (c, codes) = Map($"{name}\r\n{home}\r\nADR;TYPE=work:;;Side St;Town;;2000;DK;;;;;;;;;;;");
        Assert.Equal(("Lee", "Ann", "Main St 1"), (c.Surname, c.GivenName, c.HomeAddress!.Street));
        Assert.Equal(new[] { "Name details=" + name, "Address details=" + home }, Fields(c));
        Assert.Equal(new[] { "values-in-user-fields" }, codes);
    }

    [Fact]
    public void Labels_and_details_that_belong_to_nothing_else_are_kept()
    {
        var (c, _) = Map("FN:Ann\r\nitem1.X-ABLABEL:Alone\r\nitem2.TEL;TYPE=cell:5\r\nitem2.X-ABLABEL:One\r\nitem2.X-ABLABEL:Two\r\nREV:20240102\r\nitem3.PHOTO;X-SOURCE=scan:data:image/png;base64,AQI=\r\nitem3.X-ABLABEL:Passport");
        Assert.Equal(new byte[] { 1, 2 }, c.Photo!.Bytes);
        Assert.Equal(new[] { "Changed=20240102", "Label=5: One", "Label=5: Two", "Label=Alone", "Label=Photo: Passport", "Photo details=X-SOURCE=scan" }, Fields(c).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_whole_name_and_company_are_kept()
    {
        var (c, codes) = Map("FN:Ann B. Clark\r\nN:Clark;Ann;Bea,Cee;Dr.;Jr.\\, PhD\r\nNICKNAME:Annie,AC\r\nORG:Acme\\; Sons;Sales;North\r\nTITLE:Boss\r\nROLE:Leader");
        Assert.Equal(("Dr.", "Ann", "Bea Cee", "Clark", "Jr., PhD"), (c.NamePrefix, c.GivenName, c.MiddleName, c.Surname, c.NameSuffix));
        Assert.Equal(("Annie, AC", "Acme; Sons", "Sales; North", "Boss", "Leader"), (c.Nickname, c.CompanyName, c.Department, c.JobTitle, c.Profession));
        Assert.Empty(codes);
    }

    [Fact]
    public void Three_addresses_have_a_place_and_no_part_is_lost()
    {
        var (c, _) = Map("ADR;TYPE=work:PO 1;Floor 2;Street 3\\nBack;C;S;100;Germany\r\nADR;TYPE=home:;;Home 4;H;;200;\r\nADR:;;Other 5;O;;;France\r\nADR;TYPE=work:;;Second 6;W;;400;Norway");
        Assert.Equal(("PO 1", "Floor 2", "Street 3\r\nBack"), (c.BusinessAddress!.PoBox, c.BusinessAddress.Extended, c.BusinessAddress.Street));
        Assert.Equal(("Home 4", "Other 5"), (c.HomeAddress!.Street, c.OtherAddress!.Street));
        Assert.Equal(new[] { "Business address extension=Floor 2", "Business address 2=Second 6\r\n400 W\r\nNorway" }, Fields(c));
    }

    [Fact]
    public void Pages_and_messengers_and_texts_that_repeat_are_kept()
    {
        var (c, _) = Map("URL:https://example.com/plain\r\nURL;TYPE=work:https://example.com/work\r\nURL;TYPE=home:https://example.com/home\r\nIMPP:xmpp:a@example.org\r\nIMPP:matrix:b\r\nTITLE:A\r\nTITLE:B\r\nNOTE:one\\ntwo\r\nNOTE:three\r\nCATEGORIES:Friends,Work\r\nCATEGORIES:friends");
        Assert.Equal(("https://example.com/work", "https://example.com/home", "xmpp:a@example.org", "A"), (c.Webpage, c.PersonalHomePage, c.InstantMessaging, c.JobTitle));
        Assert.Equal("one\r\ntwo\r\nthree", c.Notes);
        Assert.Equal(new[] { "Friends", "Work" }, c.Categories);
        Assert.Equal(new[] { "Job title 2=B", "Category=friends", "IM address 2=matrix:b", "Web page 2=https://example.com/plain" }, Fields(c));
    }

    [Theory]
    [InlineData("20050607", 2005, 6, 7, null)]
    [InlineData("2005-06-07T10:00:00Z", 2005, 6, 7, null)]
    [InlineData("--0607", 1604, 6, 7, "contact-birthday-without-year")]
    [InlineData("--06-07", 1604, 6, 7, "contact-birthday-without-year")]
    [InlineData("16040607", 1604, 6, 7, "contact-birthday-without-year")]   // what iCloud writes for a day without a year
    [InlineData("2005-06", null, 0, 0, "contact-birthday-unreadable")]
    [InlineData("--06", null, 0, 0, "contact-birthday-unreadable")]
    [InlineData("---07", null, 0, 0, "contact-birthday-unreadable")]
    [InlineData("20050230", null, 0, 0, "contact-birthday-unreadable")]
    [InlineData("circa 1800", null, 0, 0, "contact-birthday-unreadable")]
    [InlineData("15000101", null, 0, 0, "date-out-of-range")]
    public void Days(string text, int? year, int month, int day, string? code)
    {
        foreach (bool birthday in new[] { true, false })
        {
            var (c, codes) = Map((birthday ? "BDAY:" : "ANNIVERSARY:") + text);
            Assert.Equal(year is null ? null : new DateTime(year.Value, month, day), (birthday ? c.Birthday : c.Anniversary)?.DateTime);
            Assert.Equal(text == "20050607" ? [] : [(birthday ? "Birthday=" : "Anniversary=") + text], Fields(c));
            Assert.Equal(code is null ? [] : [code], codes.Except(["values-in-user-fields"]));
        }
    }

    /// <summary>Outlook 16 listed it on the page Certificates. Only a certificate belongs there.</summary>
    [Theory]
    [InlineData("KEY:data:application/pkix-cert;base64,{0}", 1)]
    [InlineData("KEY;ENCODING=b;TYPE=X509:{0}", 1)]
    [InlineData("KEY;PREF=2:data:application/pkix-cert;base64,{1}\r\nKEY;PREF=1:data:application/pkix-cert;base64,{0}", 2)]
    [InlineData("KEY:data:application/pgp-keys;base64,mQENBA==", 0)]
    [InlineData("KEY:data:application/pkix-cert;base64,{0}AAAA", 0)]
    [InlineData("KEY:https://example.com/k.cer", 0)]
    public void A_certificate_is_in_its_place(string lines, int count)
    {
        static byte[] Make(string name)
        {
            using RSA rsa = RSA.Create(1024);
            using var made = new CertificateRequest($"CN={name}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), new(2036, 1, 1, 0, 0, 0, TimeSpan.Zero));
            return made.RawData;
        }
        byte[] first = Make("first"), second = Make("second");
        string card = string.Format(lines, Convert.ToBase64String(first).TrimEnd('='), Convert.ToBase64String(second));
        if (!lines.Contains("AAAA")) card = string.Format(lines, Convert.ToBase64String(first), Convert.ToBase64String(second));
        var (c, _) = Map(card);
        Assert.Equal(new[] { first, second }.Take(count), c.Certificates);
        Assert.Equal(count == 0, c.UserFields.Exists(f => f.Name == "Key"));
        Assert.Empty(ItemInventory.Missing($"BEGIN:VCARD\r\nVERSION:4.0\r\n{card}\r\nEND:VCARD", new Dictionary<string, string>(), c));
        if (count == 0) return;
        c.Certificates[0] = second.Append((byte)0).ToArray();
        if (count == 2) c.UserFields.Clear();
        Assert.NotEmpty(ItemInventory.Missing($"BEGIN:VCARD\r\nVERSION:4.0\r\n{card}\r\nEND:VCARD", new Dictionary<string, string>(), c));
    }

    [Fact]
    public void Everything_else_is_in_a_field()
    {
        var (c, _) = Map("GENDER:F\r\nLANG:da\r\nLANG:en\r\nKEY:https://example.com/k\r\nTZ:Europe/Copenhagen\r\nGEO:geo:1\\,2\r\nRELATED;TYPE=friend:urn:x\r\nX-FOO:a\\;b\r\nX-CUSTOM2:two\r\nKIND:org\r\nREV:1\r\n"
            + "item1.TEL:77\r\nitem1.X-ABLabel:_$!<Boat>!$_\r\nitem2.X-ABDATE:20100102\r\nitem2.X-ABLabel:_$!<Anniversary>!$_\r\nno colon");
        Assert.Equal(((short)1, "da", "two", "77", 2010), (c.Gender!.Value, c.Language, c.Custom[1], c.OtherPhone, c.Anniversary!.Value.Year));
        Assert.Equal(new[] { "Changed=1", "Language 2=en", "Key=https://example.com/k", "Time zone=Europe/Copenhagen", "Geographic position=geo:1,2", "Related to=urn:x", "RELATED details=RELATED;TYPE=friend:urn:x",
            "X-FOO=a;b", "KIND=org", "Label=77: Boat", "Unreadable line=no colon" }.Order(), Fields(c).Order());
    }

    [Fact]
    public void The_time_of_the_last_change_is_kept()
    {
        DateTime then = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        Assert.Equal(then, Map("REV:20200102T030405Z").Contact.ModifiedUtc);
        Assert.Equal(then, Map("REV:2020-01-02T03:04:05Z").Contact.ModifiedUtc);
        Assert.Null(Map("REV:1").Contact.ModifiedUtc);
        Assert.Equal(then, new ContactPropertyMapper().Map(new Dictionary<string, string> { ["DisplayName"] = "A", ["LastModifiedDate"] = new DateTimeOffset(then).ToUnixTimeSeconds().ToString() }, "c").ModifiedUtc);
    }

    [Fact]
    public void Old_versions_are_read_like_the_new_one()
    {
        var (c, _) = Map("N;ENCODING=QUOTED-PRINTABLE;CHARSET=UTF-8:S=C3=B8rensen;=C3=85se\r\nTEL;HOME;FAX:1\r\nNOTE;ENCODING=QUOTED-PRINTABLE:a=0D=0Ab=\r\nc=3Dd\r\nPHOTO;ENCODING=BASE64;PNG:iVBORw0K\r\n Ggo=", "2.1");
        Assert.Equal(("Sørensen", "Åse", "1", "a\r\nbc=d"), (c.Surname, c.GivenName, c.HomeFax, c.Notes));
        Assert.Equal(Convert.FromBase64String("iVBORw0KGgo="), c.Photo!.Bytes);
        Assert.Empty(c.UserFields);
        (c, _) = Map("FN:Long\r\n  name\r\nNOTE;X-A=\"q;:\":text\r\nPHOTO;ENCODING=b;TYPE=JPEG:/9j/", "3.0");
        Assert.Equal(("Long name", "text", "image/jpeg"), (c.DisplayName, c.Notes, c.Photo!.MediaType));
        Assert.Equal(new[] { "Note details=NOTE;X-A=\"q;:\":text" }, Fields(c));
    }

    /// <summary>Other programs leave out the = at the end or write signs as %3D. Thunderbird shows these photos.</summary>
    [Theory]
    [InlineData("PHOTO:data:image/png;base64,iVBORw0KGgo")]
    [InlineData("PHOTO:data:image/png;base64,iVBORw0KGgo%3D")]
    [InlineData("PHOTO:data:image/png;base64,iVBORw0K%0AGgo%3d")]
    [InlineData("PHOTO:data:image/png;base64,iVBO Rw0K Ggo=")]
    [InlineData("PHOTO:data:image/png,%89PNG%0D%0A%1A%0A")]
    [InlineData("PHOTO;ENCODING=b;TYPE=PNG:iVBORw0KGgo")]
    public void A_photo_can_be_written_in_other_forms(string line)
    {
        var (c, codes) = Map(line);
        Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], c.Photo!.Bytes);
        Assert.Empty(codes);
    }

    [Theory]
    [InlineData("PHOTO:data:image/png;base64,iVBOR")]       // a letter too many: something is missing
    [InlineData("PHOTO:data:image/png;base64,iV*ORw0KGgo=")]
    [InlineData("PHOTO:data:image/png;base64,iVBORw0=GgoA")]
    [InlineData("PHOTO:data:image/png;base64,")]
    public void A_damaged_photo_is_reported(string line)
    {
        var (c, codes) = Map(line);
        Assert.Null(c.Photo);
        Assert.Contains("contact-photo-encoding", codes);
    }

    [Theory]
    [InlineData("iVBORw0KGgo=", false)] [InlineData("/9j/4A==", false)] [InlineData("R0lGODlh", false)] [InlineData("Qk0=", false)] [InlineData("UklGRgAAAABXRUJQ", true)]
    public void A_photo_that_Outlook_cannot_show_is_kept_and_reported(string data, bool reported)
    {
        var (c, codes) = Map("PHOTO:data:image/x;base64," + data);
        Assert.Equal(Convert.FromBase64String(data), c.Photo!.Bytes);
        Assert.Equal(reported ? ["contact-photo-not-shown"] : [], codes);
    }

    [Fact]
    public void Old_cards_keep_all_their_values_and_their_photo()
    {
        string dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, "Photos"));
            File.WriteAllBytes(Path.Combine(dir, "Photos", "a.png"), new byte[] { 1, 2 });
            var warnings = new ForwardWarnings();
            var c = new ContactPropertyMapper().Map(new Dictionary<string, string>
            {
                ["DisplayName"] = "A", ["WorkPOBox"] = "Box", ["HomeAddress2"] = "Flat", ["HomeAddress"] = "Street", ["WebPage2"] = "https://example.com/me", ["Custom3"] = "3", ["AnniversaryMonth"] = "6",
                ["AnniversaryDay"] = "7", ["AnniversaryYear"] = "2005", ["SpouseName"] = "Sam", ["_Skype"] = "a.skype", ["PhotoName"] = "a.png", ["PhotoType"] = "file", ["PreferMailFormat"] = "2",
                ["PopularityIndex"] = "4", ["FromAnAddOn"] = "kept",
            }, "c", warnings, dir);
            Assert.Equal(("Box", "Flat", "https://example.com/me", "3", 2005, "a.skype"), (c.BusinessAddress!.PoBox, c.HomeAddress!.Extended, c.PersonalHomePage, c.Custom[2], c.Anniversary!.Value.Year, c.InstantMessaging));
            Assert.Equal(new byte[] { 1, 2 }, c.Photo!.Bytes);
            Assert.Equal(new[] { "FromAnAddOn=kept", "Home address extension=Flat", "Preferred mail format=HTML", "Skype=a.skype" }, Fields(c).Order());
            Assert.Equal("Sam", c.Places[0x3A48]);
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>The names and numbers are those of MS-OXVCARD 2.1.3.4.1 and 2.1.3.9, RFC 6350 6.6.6 RFC 7852 and RFC 6715 2.2.</summary>
    [Theory]
    [InlineData("TEL;TYPE=car:1", 0x3A1E, "1")] [InlineData("TEL;TYPE=isdn:1", 0x3A2D, "1")] [InlineData("TEL;TYPE=textphone:1", 0x3A4B, "1")] [InlineData("TEL;TYPE=main-number:1", 0x3A57, "1")]
    [InlineData("X-MS-TEL;TYPE=ASSISTANT:1", 0x3A2E, "1")] [InlineData("X-MS-TEL;TYPE=CALLBACK:1", 0x3A02, "1")] [InlineData("X-MS-TEL;COMPANY:1", 0x3A57, "1")]
    [InlineData("X-MS-TEL;TYPE=RADIO:1", 0x3A1D, "1")] [InlineData("X-MS-TEL;TYPE=TTYTDD:1", 0x3A4B, "1")]
    [InlineData("RELATED;TYPE=spouse;VALUE=text:Sam Lee", 0x3A48, "Sam Lee")] [InlineData("RELATED;TYPE=spouse:Sam Lee", 0x3A48, "Sam Lee")] [InlineData("X-MS-SPOUSE;N:Sam Lee", 0x3A48, "Sam Lee")]
    [InlineData("X-MS-MANAGER;N:Bo", 0x3A4E, "Bo")] [InlineData("X-MS-ASSISTANT;N:Bo", 0x3A30, "Bo")] [InlineData("X-ASSISTANT:Bo", 0x3A30, "Bo")]
    [InlineData("X-SPOUSE-NAME:Eva", 0x3A48, "Eva")] [InlineData("X-EVOLUTION-SPOUSE:Eva", 0x3A48, "Eva")] [InlineData("X-KADDRESSBOOK-X-ManagersName:Bo", 0x3A4E, "Bo")] [InlineData("X-EVOLUTION-ASSISTANT:Bo", 0x3A30, "Bo")]
    [InlineData("FBURL:https://example.com/fb.ifb", 0x80D8, "https://example.com/fb.ifb")]
    [InlineData("HOBBY:Chess, reading", 0x3A43, "Chess, reading")] [InlineData("HOBBY:a\\,b", 0x3A43, "a,b")] [InlineData("X-MS-INTERESTS:Chess", 0x3A43, "Chess")]
    [InlineData("RELATED;TYPE=manager;VALUE=text:Bo", 0x3A4E, "Bo")] [InlineData("RELATED;TYPE=assistant:Bo", 0x3A30, "Bo")]
    [InlineData("item1.X-ABRELATEDNAMES;type=pref:Eva\r\nitem1.X-ABLabel:_$!<Spouse>!$_", 0x3A48, "Eva")] [InlineData("item1.X-ABRELATEDNAMES:Bo\r\nitem1.X-ABLabel:_$!<Manager>!$_", 0x3A4E, "Bo")]
    [InlineData("item1.X-ABRELATEDNAMES:Bo\r\nitem1.X-ABLabel:Assistant", 0x3A30, "Bo")]
    public void Values_with_a_place_in_Outlook_take_it(string line, int place, string value)
    {
        var (c, codes) = Map("FN:A\r\n" + line);
        Assert.Equal(new KeyValuePair<int, string>(place, value), Assert.Single(c.Places));
        Assert.Empty(c.UserFields);
        Assert.Empty(codes);
        Stored(c, place, value, "FN:A\r\n" + line);
    }

    [Theory]
    [InlineData("TEL;TYPE=car:1\r\nTEL;TYPE=car:2", "Car phone 2=2")]
    [InlineData("TEL;TYPE=\"car,work\":1", "Phone details=TEL;TYPE=\"car,work\":1")]
    [InlineData("RELATED;TYPE=spouse;VALUE=text:A\r\nRELATED;TYPE=spouse;VALUE=text:B", "Spouse 2=B")]
    [InlineData("RELATED;TYPE=\"spouse,emergency\";VALUE=text:A", "Related to details=RELATED;TYPE=\"spouse,emergency\";VALUE=text:A")]
    [InlineData("HOBBY:Chess\r\nHOBBY:Golf", "Hobbies 2=Golf")] [InlineData("HOBBY;LEVEL=high:Chess", "Hobbies details=HOBBY;LEVEL=high:Chess")]
    [InlineData("FBURL:https://example.com/a\r\nFBURL:https://example.com/b", "Free/busy address 2=https://example.com/b")]
    public void What_the_place_cannot_hold_is_in_a_field(string lines, string field)
    {
        var (c, codes) = Map("FN:A\r\n" + lines);
        Assert.Single(c.Places);
        Assert.Contains(field, Fields(c));
        Assert.Equal(new[] { "values-in-user-fields" }, codes);
        Stored(c, c.Places.Keys.Single(), c.Places.Values.Single(), "FN:A\r\n" + lines);
    }

    /// <summary>Only a name is a name. A link to another card is none.</summary>
    [Theory]
    [InlineData("RELATED;TYPE=spouse:urn:uuid:f81d4fae-7dec-11d0-a765-00a0c91e6bf6")] [InlineData("RELATED;TYPE=friend;VALUE=text:Bo")]
    public void Other_relations_stay_a_field(string line)
    {
        var (c, _) = Map(line);
        Assert.Empty(c.Places);
        Assert.Contains(c.UserFields, f => f.Name == "Related to");
    }

    /// <summary>Outlook has no place for a brother, and a second manager has none left. The label says who it is.</summary>
    [Fact]
    public void Other_names_of_an_Apple_card_stay_fields()
    {
        const string lines = "FN:A\r\nitem1.X-ABRELATEDNAMES:Bo\r\nitem1.X-ABLABEL:_$!<Brother>!$_\r\nitem2.X-ABRELATEDNAMES:Cy\r\nitem2.X-ABLABEL:_$!<Manager>!$_\r\nitem3.X-ABRELATEDNAMES:Di\r\nitem3.X-ABLABEL:_$!<Manager>!$_\r\nX-ABRELATEDNAMES:Ed";
        var (c, codes) = Map(lines);
        Assert.Equal(new KeyValuePair<int, string>(0x3A4E, "Cy"), Assert.Single(c.Places));
        Assert.Equal(new[] { "Label=Bo: Brother", "Manager 2=Di", "X-ABRELATEDNAMES=Bo", "X-ABRELATEDNAMES=Ed" }, Fields(c).Order(StringComparer.Ordinal));
        Assert.Equal(new[] { "values-in-user-fields" }, codes);
        Stored(c, 0x3A4E, "Cy", lines);
    }

    [Fact]
    public void Children_are_a_list()
    {
        const string card = "FN:A\r\nRELATED;TYPE=child;VALUE=text:Bo\r\nX-MS-CHILD:Cy\r\nitem1.X-ABRELATEDNAMES:Di\r\nitem1.X-ABLABEL:_$!<Child>!$_";
        var (c, codes) = Map(card);
        Assert.Equal(new[] { "Bo", "Cy", "Di" }, c.Children);
        Assert.Empty(codes);
        Stored(c, 0x3A58, null, card);
    }

    /// <summary>Outlook shows the reading of a name only with a Japanese keyboard, so it is in a field too.</summary>
    [Fact]
    public void The_reading_of_a_name_of_an_old_card_takes_its_place()
    {
        var rows = new Dictionary<string, string> { ["DisplayName"] = "A", ["PhoneticFirstName"] = "Ah", ["PhoneticLastName"] = "Bee" };
        var c = new ContactPropertyMapper().Map(rows, "c");
        Assert.Equal(("Ah", "Bee"), (c.Places[0x802C], c.Places[0x802D]));
        Assert.Equal(new[] { "Phonetic first name=Ah", "Phonetic last name=Bee" }, Fields(c));
        Assert.Empty(ItemInventory.Missing(null, rows, c));
        c.Places.Clear();
        Assert.NotEmpty(ItemInventory.Missing(null, rows, c));
    }

    [Fact]
    public void The_reading_of_a_name_in_a_vCard_takes_its_place()
    {
        const string card = "BEGIN:VCARD\r\nVERSION:4.0\r\nFN:A\r\nX-PHONETIC-FIRST-NAME:Ah\r\nX-PHONETIC-LAST-NAME:Bee\r\nEND:VCARD\r\n";
        var (c, _) = Map("FN:A\r\nX-PHONETIC-FIRST-NAME:Ah\r\nX-PHONETIC-LAST-NAME:Bee");
        Assert.Equal(("Ah", "Bee"), (c.Places[0x802C], c.Places[0x802D]));
        Assert.Equal(new[] { "Phonetic first name=Ah", "Phonetic last name=Bee" }, Fields(c));
        Assert.Empty(ItemInventory.Missing(card, new Dictionary<string, string>(), c));
        c.Places.Clear();
        Assert.NotEmpty(ItemInventory.Missing(card, new Dictionary<string, string>(), c));
    }

    [Fact]
    public void A_card_with_only_a_car_phone_has_a_name_in_the_list() => Assert.Equal("1", ContactWriter.ListedName(Map("TEL;TYPE=car:1").Contact));

    /// <summary>Writes the contact, looks at the number of the property, and asks both checks.</summary>
    private static void Stored(ContactRecord c, int place, string? value, string card)
    {
        string text = $"BEGIN:VCARD\r\nVERSION:4.0\r\n{card}\r\nEND:VCARD\r\n";
        Assert.Empty(ItemInventory.Missing(text, new Dictionary<string, string>(), c));
        c.ModifiedUtc = new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        string dir = Directory.CreateTempSubdirectory().FullName;
        PSTFile? file = null;
        try
        {
            string path = Path.Combine(dir, "a.pst");
            PSTFile.CreateEmptyStore(path);
            file = new PSTFile(path, FileAccess.ReadWrite);
            file.BeginSavingChanges();
            PSTFolder folder = file.TopOfPersonalFolders.CreateChildFolder("Contacts", FolderItemTypeName.Contact);
            new ContactWriter().WriteContact(file, folder, c);
            folder.SaveChanges();
            file.EndSavingChanges();
            file.CloseFile();
            file = new PSTFile(path);
            MessageObject item = file.TopOfPersonalFolders.FindChildFolder("Contacts").GetMessage(0);
            var id = place < 0x8000 ? (PropertyID)place : file.NameToIDMap.GetIDFromName(new PropertyName((PropertyLongID)place, PropertySetGuid.PSETID_Address))!.Value;
            if (value is null) Assert.Equal(c.Children, PropertyContext.DeserializeMultiString(item.PC.GetExternalRecordData(item.PC.GetAllProperties().Single(p => p.wPropId == id))));
            else Assert.Equal(value, item.PC.GetStringProperty(id));
            Assert.Equal(ItemReadback.Expected(c).Order(StringComparer.Ordinal), ItemReadback.Stored(item, ItemReadback.Names(file), null, _ => null).Order(StringComparer.Ordinal));
        }
        finally { file?.CloseFile(); Directory.Delete(dir, true); }
        if (value is null) c.Children.Clear(); else c.Places.Clear();
        Assert.NotEmpty(ItemInventory.Missing(text, new Dictionary<string, string>(), c));
    }

    [Fact]
    public void Lists_and_cards_without_a_name_are_read()
    {
        string db = Path.Combine(Path.GetTempPath(), $"m2p-lists-{Guid.NewGuid():N}.sqlite");
        try
        {
            using (var conn = new SqliteConnection($"Data Source={db}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE properties (card TEXT, name TEXT, value TEXT);
                    CREATE TABLE lists (uid TEXT PRIMARY KEY, name TEXT, nickName TEXT, description TEXT);
                    CREATE TABLE list_cards (list TEXT, card TEXT, PRIMARY KEY(list, card));
                    INSERT INTO properties VALUES ('p', '_vCard', 'BEGIN:VCARD' || char(10) || 'TEL;TYPE=cell:99' || char(10) || 'END:VCARD'),
                        ('m', '_vCard', 'BEGIN:VCARD' || char(10) || 'FN:Bo' || char(10) || 'EMAIL:bo@example.com' || char(10) || 'END:VCARD'),
                        ('m', '_Skype', 'bo.skype'), ('e', 'PopularityIndex', '0');
                    INSERT INTO lists VALUES ('l', 'Team', 'tm', 'text');
                    INSERT INTO list_cards VALUES ('l', 'p'), ('l', 'm'), ('l', 'gone'), ('l', 'e');
                    """;
                cmd.ExecuteNonQuery();
            }
            var results = new SqliteAddressBookReader().Read(new AddressBook { DisplayName = "B", Path = db, Format = AddressBookFormat.ThunderbirdSqlite }).ToList();
            Assert.Equal("99", results[0].Contact!.MobilePhone);
            Assert.Null(results[0].Contact!.DisplayName);
            Assert.Equal(new[] { "Skype=bo.skype" }, Fields(results[1].Contact!));
            Assert.Equal("the card is empty", results[2].Error);
            ContactGroup group = results[3].Group!;
            Assert.Equal(("Team", "tm", "text"), (group.Name, group.Nickname, group.Description));
            Assert.Equal(new[] { results[0].Contact, results[1].Contact }, group.Members);
            Assert.Equal("group-member-missing", Assert.Single(results[3].Warnings.Classified()).Code);   // the empty card, not the deleted one
            Assert.Equal(4, AddressBookContactCounter.TryCount(new DiscoveredAddressBook { Format = "thunderbird-sqlite", Path = db }));
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(db); }
    }
}
