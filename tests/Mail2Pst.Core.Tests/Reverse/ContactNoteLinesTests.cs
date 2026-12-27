// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Contacts;
using Mail2Pst.Core.Reporting;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Reverse.Items;
using Mail2Pst.Core.Writing;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

// Values that Thunderbird has no place for, as lines at the end of the note, and the way back.
public sealed partial class ContactReturnTests
{
    private readonly List<string> _told = [];

    private string Noted(string pst)
    {
        string book = Path.Combine(_dir, $"{Guid.NewGuid():N}.sqlite");
        _told.Clear();
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            PSTFolder folder = file.TopOfPersonalFolders.FindChildFolder("Contacts");
            ContactExport.Write(file, folder, book, (code, text, _, _) => _told.Add($"{code} {text}"), null, new HashSet<string>(), inNotes: true);
            Assert.True(ContactReadback.Holds(file, folder, null, book, null, default, inNotes: true));
        }
        finally { file.CloseFile(); }
        return book;
    }

    private static string Note(string book) => VCardText.Parse(Card(book))!.Find(l => l.Name == "NOTE")?.Text.Replace("\r\n", "\n") ?? "";
    private static void Note(string book, Func<string, string> change)
    {
        string before = Note(book), after = change(before);
        Assert.NotEqual(before, after);
        Edit(book, "^NOTE:.*\n", after.Length == 0 ? "" : $"NOTE:{VCardWriter.Escape(after).Replace("$", "$$")}\r\n");
    }

    // What Outlook 16 wrote for a contact with a field of every type: Both (combination), Empty, Length (duration), My words, Number, Paid, Price, Share (percent), Sum (formula), Text, Unpaid, When and Whole
    private const string OfOutlook =
        "03010D0000006D000000080000000000040042006F007400680004426F74680E5B546578745D205B57686F6C655D00000007000000090000000442006F00740068000000000045000000080000000000050045006D0070007400" +
        "790005456D70747900000000000000000B0000000545006D00700074007900000000004500000003000000000006004C0065006E00670074006800064C656E67746800000000060000000D000000064C0065006E006700740068" +
        "00000000004500000008200000000008004D007900200077006F00720064007300084D7920776F726473000000000D00000011000000084D007900200077006F00720064007300000000004500000005000000000006004E0075" +
        "006D00620065007200064E756D62657200000000010000000D000000064E0075006D0062006500720000000000450000000B00000000000400500061006900640004506169640000000004000000090000000450006100690064" +
        "00000000004500000006000000000005005000720069006300650005507269636500000000030000000B000000055000720069006300650000000000450000000500000000000500530068006100720065000553686172650000" +
        "0000020000000B0000000553006800610072006500000000004D0000000800000000000300530075006D000353756D0A5B4E756D6265725D2A32000000080000000700000003530075006D000000000045000000080000000000" +
        "04005400650078007400045465787400000000000000000900000004540065007800740000000000450000000B0000000000060055006E00700061006900640006556E7061696400000000040000000D0000000655006E007000" +
        "610069006400000000004500000007000000000004005700680065006E00045768656E000000000500000009000000045700680065006E0000000000450000000300000000000500570068006F006C0065000557686F6C650000" +
        "00000E0000000B00000005570068006F006C00650000000000";

    /// <summary>The list with only these of them.</summary>
    internal static byte[] Fields(params string[] names)
    {
        byte[] all = Convert.FromHexString(OfOutlook);
        var one = new Dictionary<string, byte[]>();
        for (int at = 6; at < all.Length;)
        {
            int start = at, length = BitConverter.ToUInt16(all, at + 10);
            string name = Encoding.Unicode.GetString(all, at + 12, 2 * length);
            at += 12 + 2 * length;
            for (int text = 0; text < 5; text++) at += 1 + all[at];
            at += 4;
            while (BitConverter.ToInt32(all, at) is > 0 and var size) at += 4 + size;
            at += 4;
            one[name] = all[start..at];
        }
        Assert.Equal(13, one.Count);
        return [3, 1, .. BitConverter.GetBytes(names.Length), .. names.SelectMany(n => one[n])];
    }

    private string Rich(string? note = "My own note\r\nof two lines") => Contact([("3001", "Ann"), ("3A08", "1"), .. note is null ? Array.Empty<(string, object)>() : [("1000", note)], ("3A4A", "1234"), ("3A48", "Kim"), ("0036", 2), ("C8506", true), ("S:Keywords", new[] { "Red", "Blue" })]);
    private const string RichLines = "Spouse/Partner: Kim\nCustomer ID: 1234\nCategories: Red, Blue\nPrivate: Yes";

    [Theory]
    [InlineData("3A4A", "1234", "Customer ID: 1234")]
    [InlineData("3A47", "Bo\r\n and Kim\r\n", "Referred By: Bo, and Kim")]
    [InlineData("3A48", "Kim", "Spouse/Partner: Kim")]
    [InlineData("A8005", "Boss, the", "File As: Boss, the")]
    [InlineData("3A4C", "example", "FTP Site: example")]
    [InlineData("A802B", "www.example.com", "Web Page: www.example.com")]
    [InlineData("3A50", "home.example.com", "Personal Web Page: home.example.com")]
    [InlineData("A802D", "an", "Phonetic last name: an")]
    [InlineData("3A4D", 1, "Gender: Female")]
    [InlineData("0017", 2, "Importance: High")]
    [InlineData("0036", 2, "Private: Yes")]
    [InlineData("A8022", 2, "Mailing Address: Business")]
    [InlineData("3A0C", "da", "Language: da")]
    [InlineData("C8535", "7; a\\b", "Billing Information: 7; a\\b")]
    [InlineData("3A0A", "/o=Org/cn=ann", null)]
    [InlineData("S:Own", "of a program", null)]
    [InlineData("A80DA", "DK", null)]
    public void A_value_without_a_place_is_a_line_of_the_note(string key, object value, string? line)
    {
        if (key == "3A4D") value = Convert.ToInt16(value);
        string pst = Pst((f, folder) => { ContactMessage item = Item(f, folder, "IPM.Contact", ("3001", "Ann"), ("3A08", "1"), ("1000", "Mine")); if (value is short s) item.PC.SetInt16Property((PropertyID)0x3A4D, s); else Set(f, item.PC, (key, value)); item.SaveChanges(); }), book = Noted(pst);
        Assert.Equal(line is null ? "Mine" : "Mine\n\n" + line, Note(book));
        Assert.Equal(line is null ? [key == "A80DA" ? "contact-values-internal" : "contact-values-kept"] : ["contact-values-in-notes"], _told.Select(t => t.Split(' ')[0]));
        Assert.Equal(Same(pst), Same(Import(book)));
        Assert.Empty(_said);
    }

    [Fact]
    public void A_fax_a_flag_a_reminder_and_own_fields_are_lines()
    {
        var day = new DateTime(2027, 3, 4, 0, 0, 0, DateTimeKind.Utc);
        string pst = Contact(("3001", "Ann"), ("A8082", "FAX"), ("A8083", "Ann@+45 1"), ("1090", 2), ("C8530", "Call"), ("C8503", true), ("C8502", day.AddHours(9)), ("C8560", day.AddHours(9)),
            ("C8540", Fields("Text", "Paid")), ("S:Text", "Large"), ("S:Paid", true), ("S:Program", "hidden")), book = Noted(pst);
        Assert.Equal($"E-mail: Ann@+45 1 (FAX)\nFlag: Call\nReminder: {NoteLines.Moment(day.AddHours(9))}\nPaid: Yes\nText: Large", Note(book));
        Assert.Equal(Same(pst), Same(Import(book)));
        Assert.Empty(_said);
    }

    /// <summary>The values are those that Outlook 16 stored for the list above, and the lines say what it shows.</summary>
    [Fact]
    public void An_own_field_of_every_type_is_a_line_as_Outlook_shows_it()
    {
        var when = new DateTime(2027, 3, 4, 9, 0, 0, DateTimeKind.Utc);
        string Made(bool paid, double share, int length, double number) => Pst((f, folder) =>
        {
            ContactMessage item = Item(f, folder, "IPM.Contact", ("3001", "Own Fields"), ("3A08", "1"), ("1000", "My note"), ("C8540", Convert.FromHexString(OfOutlook)), ("S:Both", "Large 7"), ("S:Empty", ""), ("S:Length", length), ("S:My words", new[] { "one", "two" }),
                ("S:Paid", paid), ("S:Unpaid", !paid), ("S:Sum", "25"), ("S:Text", "Large"), ("S:When", when), ("S:Whole", length == 1 ? 0 : 7));
            foreach (var (key, type, data) in new[] { ("S:Share", PropertyTypeName.PtypFloating64, BitConverter.GetBytes(share)), ("S:Number", PropertyTypeName.PtypFloating64, BitConverter.GetBytes(number)), ("S:Price", (PropertyTypeName)6, BitConverter.GetBytes(995000L)) }) item.PC.SetExternalProperty(Id(f, key), type, data);
            item.SaveChanges();
        });
        foreach (var (pst, said) in new[]
        {
            (Made(true, 0.25, 90, 12.5), new[] { "90 minutes", "12.5", "Yes", "25%", "No", "7" }), (Made(false, 0, 0, 0), ["0 minutes", "0", "No", "0%", "Yes", "7"]), (Made(false, 1.005, 1, -1), ["1 minute", "-1", "No", "100.5%", "Yes", "0"]),
        })
        {
            string book = Noted(pst);
            Assert.Equal($"My note\n\nBoth: Large 7\nLength: {said[0]}\nMy words: one, two\nNumber: {said[1]}\nPaid: {said[2]}\nPrice: 99.5\nShare: {said[3]}\nSum: 25\nText: Large\nUnpaid: {said[4]}\nWhen: {NoteLines.Moment(when)}\nWhole: {said[5]}", Note(book));
            Assert.Equal(["contact-values-in-notes"], _told.Select(t => t.Split(' ')[0]));
            Assert.Equal(Same(pst), Same(Import(book)));        // the empty one too
            Assert.Empty(_said);
        }
    }

    /// <summary>A missing importance is the ordinary one, so the low one, which is 0, must not go away.</summary>
    [Theory]
    [InlineData("0017", 0, "contact-values-in-notes", "Importance: Low")]
    [InlineData("S:Own", false, "contact-values-kept", "")]
    [InlineData("S:Own", 0, "contact-values-kept", "")]
    [InlineData("3A72", 0, "", "")]     // nobody sees it, but it comes back
    [InlineData("0036", 0, "", "", false)]
    public void Zero_and_No_are_kept_where_they_say_something(string key, object value, string code, string line, bool stays = true)
    {
        string pst = Pst((f, folder) => Item(f, folder, "IPM.Contact", ("3001", "Ann"), ("3A08", "1"), (key, value))), book = Noted(pst);
        Assert.Equal(line, Note(book));
        Assert.Equal(code, string.Join(" ", _told.Select(t => t.Split(' ')[0])));
        Assert.Equal(stays, Values(Import(book)).Single().ContainsKey(key));
        Assert.Empty(_said);
        // A group has no lines
        book = Noted(Pst((f, folder) => Item(f, folder, "IPM.DistList", ("3001", "Ann"), ("A8053", "Ann"), (key, value))));
        Assert.Equal(code.Length > 0 ? "group-values-kept" : "", string.Join(" ", _told.Select(t => t.Split(' ')[0])));
        Assert.Equal(stays, Values(Import(book)).Single().ContainsKey(key));
    }

    [Fact]
    public void An_unchanged_note_comes_back_exactly()
    {
        foreach (string? note in new[] { null, "My own note\r\nof two lines", "ends with lines\r\n\r\n", "Private: No" })
        {
            string pst = Rich(note), book = Noted(pst);
            Assert.EndsWith(RichLines, Note(book));
            Assert.Equal(["contact-values-in-notes 1 contact(s) got lines at the end of the note, with values that Thunderbird has no place for"], _told);
            string back = Import(book);
            Assert.Equal(Same(pst), Same(back));
            // Not once more below the first ones. The card came from Thunderbird now, and what it had there without showing it is no news.
            Assert.EndsWith("Customer ID: 1234\nPrivate: Yes", Note(Noted(back)));
            Assert.Single(Regex.Matches(Note(Noted(back)), "Customer ID"));
            Assert.Empty(_said);
        }
    }

    [Fact]
    public void A_formatted_note_comes_back_with_its_format()
    {
        string pst = Contact(Bo), book = Noted(pst);
        Assert.Equal("Line 1\n\nHobbies: Chess\nReferred By: Kim\nCategories: Red, red\nChildren: Ida\nPrivate: Yes\nImportance: High\nFlag: Follow up", Note(book).Replace("Line 1\n\n\n", "Line 1\n\n"));
        Assert.Equal(Same(pst), Same(Import(book)));
        Assert.Empty(_said);
    }

    [Fact]
    public void Without_the_choice_the_note_stays_as_it_is()
    {
        string book = Export(Rich());
        Assert.Equal("My own note\nof two lines", Note(book));
        Assert.DoesNotContain(NoteLines.Mark, Card(book));
        Assert.DoesNotContain("contact-values-in-notes", _lost);
    }

    [Theory]
    [InlineData("3A72", "17", "contact-values-internal", IssueOrigin.Notice, RunOutcome.Complete)]
    [InlineData("3001", "An\u0007n", "contact-values-internal", IssueOrigin.Notice, RunOutcome.Complete)]
    [InlineData("3A4A", "1234", "contact-values-kept", IssueOrigin.Destination, RunOutcome.CompleteWithLimitations)]
    [InlineData("3A48", "Kim", "contact-values-not-shown", IssueOrigin.Destination, RunOutcome.CompleteWithLimitations)]
    [InlineData("3A4A", "1234", "group-values-kept", IssueOrigin.Destination, RunOutcome.CompleteWithLimitations)]
    [InlineData("3A72", "17", "group-values-internal", IssueOrigin.Notice, RunOutcome.Complete)]
    public void A_value_that_can_mean_something_is_a_limitation_and_an_internal_one_a_notice(string key, string value, string code, IssueOrigin origin, RunOutcome outcome)
    {
        string pst = Pst((f, folder) =>
        {
            if (code[0] == 'g') Item(f, folder, "IPM.DistList", ("3001", "Team"), ("A8053", "Team"), (key, value));
            else Item(f, folder, "IPM.Contact", [.. new (string, object)[] { ("3001", "Ann"), ("3A08", "1") }.Where(p => p.Item1 != key), (key, value)]);
        });
        var file = new PSTFile(pst, FileAccess.Read);
        var said = new ExportReport(_dir);
        try { ContactExport.Write(file, file.TopOfPersonalFolders.FindChildFolder("Contacts"), Path.Combine(_dir, "b.sqlite"), (c, text, o, items) => { _told.Add($"{c} {o}"); said.RecordWarning(text, c, o, items); }, null, new HashSet<string>()); }
        finally { file.CloseFile(); }
        Assert.Equal([$"{code} {origin}"], _told);
        Assert.Equal(outcome, said.Outcome);
    }

    [Fact]
    public void A_text_of_the_user_beside_the_lines_stays()
    {
        string pst = Rich();
        foreach (var (change, note) in new (Func<string, string>, string)[]
        {
            (n => n + "\nA new line", "My own note\r\nof two lines\r\n\r\nA new line"),
            (n => "First\n" + n, "First\r\nMy own note\r\nof two lines"),
            (n => n.Replace("Customer ID", "Between\nCustomer ID"), "My own note\r\nof two lines\r\n\r\nBetween"),
        })
        {
            string book = Noted(pst);
            Note(book, change);
            SortedDictionary<string, string> back = Values(Import(book)).Single();
            Assert.Equal((note, "1234", "Kim", true), (Text(back, "1000"), Text(back, "3A4A"), Text(back, "3A48"), back.ContainsKey("0036")));
            Assert.DoesNotContain(_said, w => w.Code == "contact-values-outdated");
        }
    }

    [Fact]
    public void A_line_that_was_changed_or_deleted_wins()
    {
        string pst = Rich();
        foreach (string with in new[] { "Customer ID: 99", "" })
        {
            string book = Noted(pst);
            Note(book, n => n.Replace("Customer ID: 1234\n", with.Length == 0 ? "" : with + "\n"));
            SortedDictionary<string, string> back = Values(Import(book)).Single();
            Assert.Equal("My own note\r\nof two lines" + (with.Length == 0 ? "" : "\r\n\r\n" + with), Text(back, "1000"));
            Assert.Equal((false, "Kim"), (back.ContainsKey("3A4A"), Text(back, "3A48")));
            Assert.Contains(_said, w => w.Code == "contact-values-outdated" && w.Message.Contains("customer ID"));
        }
        // Also one that the card has in a line of its own
        string other = Noted(pst);
        Note(other, n => n.Replace("Partner: Kim", "Partner: Bo").Replace("Red, Blue", "Red"));
        SortedDictionary<string, string> now = Values(Import(other)).Single();
        Assert.Equal((false, false, "1234"), (now.ContainsKey("3A48"), now.ContainsKey("S:Keywords"), Text(now, "3A4A")));
        Assert.Contains(_said, w => w.Code == "contact-values-outdated" && w.Message.Contains("spouse") && w.Message.Contains("categories"));
        // And when the whole note is gone
        other = Noted(pst);
        Note(other, _ => "");
        now = Values(Import(other)).Single();
        Assert.Equal((false, false, false), (now.ContainsKey("1000"), now.ContainsKey("3A4A"), now.ContainsKey("3A48")));
    }

    [Fact]
    public void A_line_that_was_moved_is_a_text_of_the_user_and_its_value_stays()
    {
        string book = Noted(Rich());
        Note(book, n => "Customer ID: 1234\n" + n.Replace("Customer ID: 1234\n", ""));
        string back = Import(book);
        SortedDictionary<string, string> now = Values(back).Single();
        Assert.Equal(("Customer ID: 1234\r\nMy own note\r\nof two lines", "1234"), (Text(now, "1000"), Text(now, "3A4A")));
        Assert.DoesNotContain(_said, w => w.Code == "contact-values-outdated");
        Assert.Single(Regex.Matches(Note(Noted(back)), "Customer ID"));     // the note says it already
        Assert.DoesNotContain(_told, t => t.Contains("customer ID"));
    }

    [Fact]
    public void A_copy_of_the_card_keeps_the_lines()
    {
        string book = Noted(Rich());
        Run(book, "UPDATE properties SET card='11111111-2222-4333-8444-555555555555'");
        Edit(book, "^UID:.*$", "UID:11111111-2222-4333-8444-555555555555");
        SortedDictionary<string, string> back = Values(Import(book)).Single();
        Assert.Equal("My own note\r\nof two lines\r\n\r\n" + RichLines.Replace("\n", "\r\n"), Text(back, "1000"));
        Assert.False(back.ContainsKey("3A4A"));
    }

    [Fact]
    public void Another_value_in_a_line_does_not_pass_the_check()
    {
        string pst = Rich(), book = Noted(pst);
        Note(book, n => n.Replace("1234", "1235"));
        var file = new PSTFile(pst, FileAccess.Read);
        try
        {
            PSTFolder folder = file.TopOfPersonalFolders.FindChildFolder("Contacts");
            Assert.False(ContactReadback.Holds(file, folder, null, book, null, default, inNotes: true));
            Assert.False(ContactReadback.Holds(file, folder, null, Noted(pst), null, default));
            Assert.False(ContactReadback.Holds(file, folder, null, Export(pst), null, default, inNotes: true));
        }
        finally { file.CloseFile(); }
    }
}
