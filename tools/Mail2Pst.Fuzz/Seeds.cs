// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Text;

namespace Mail2Pst.Fuzz;

/// <summary>Small synthetic inputs to begin with. They are made here, so no file with mail in it is kept in the repository.</summary>
public static class Seeds
{
    private const string S = "\u001E";   // the end of a field
    private const string Mork = "// <!-- <mdb:mork:z v=\"1.4\"/> -->\n< <(a=c)> // (f=iso-8859-1)\n (80=ns:msg:db:row:scope:msgs:all)(81=ns:msg:db:table:kind:msgs)(82=flags)(83=message-id)>\n{1:^80 {(k^81:c)(s=9)} [1(^82=1)(^83=a@example.com)]}\n@$${1{@\n{1:^80 [1(^82=5)]}\n@$$}1}@\n";
    private const string Vcard = "BEGIN:VCARD\r\nVERSION:4.0\r\nUID:c1\r\nFN:Anna \u00C5berg\r\nN:\u00C5berg;Anna;Marie;Dr.;Jr.\r\nNICKNAME:An,Ann\r\nEMAIL;PREF=1;TYPE=work:anna@example.com\r\nEMAIL;TYPE=home:anna@example.org\r\nTEL;TYPE=\"cell,voice\":tel:+45-12-34-56-78\r\nADR;TYPE=home:;;Main Street 1;Aarhus;;8000;Denmark\r\nORG:Example;Sales\r\nTITLE:Lead\r\nBDAY:19800229\r\nANNIVERSARY:--0301\r\nURL:https://example.com/\r\nNOTE:one\\, two\\nthree\r\nCATEGORIES:Friends,Work\r\nX-CUSTOM1;VALUE=TEXT:own\r\nitem1.X-ABLABEL:Boat\r\nitem1.TEL:12345678\r\nIMPP:xmpp:anna@example.com\r\nEND:VCARD\r\n";
    private const string Old = "BEGIN:VCARD\r\nVERSION:2.1\r\nN;CHARSET=UTF-8;ENCODING=QUOTED-PRINTABLE:=C3=85berg;Bo\r\nTEL;HOME;FAX:12345678\r\nPHOTO;ENCODING=BASE64;JPEG:/9j/4AAQ\r\n\r\nEND:VCARD\r\n";

    public static IEnumerable<byte[]> For(string target) => target switch
    {
        "mork" => Texts(Mork, "// <!-- <mdb:mork:z v=\"1.4\"/> -->\n< <(a=c)>(80=subject)>\n{1:^80 [1(^80=T$C3$A5\\)x)][-2]}"),
        "mbox" or "mail" => Texts(
            Header("text/plain; charset=utf-8") + "Hello \u00E5\r\n>From here\r\n",
            Header("multipart/mixed; boundary=\"b\"") + "--b\r\nContent-Type: text/html; charset=iso-8859-1\r\nContent-Transfer-Encoding: quoted-printable\r\n\r\n<p>=E5=\r\n</p>\r\n--b\r\nContent-Type: image/png; name=\"a.png\"\r\nContent-ID: <p1@example.com>\r\nContent-Transfer-Encoding: base64\r\n\r\niVBORw0KGgo=\r\n--b\r\nContent-Type: message/rfc822\r\n\r\nSubject: inner\r\n\r\nx\r\n--b--\r\n",
            Header("multipart/alternative; boundary=b") + "--b\r\nContent-Type: text/plain; format=flowed; delsp=yes\r\n\r\none \r\ntwo\r\n--b\r\nContent-Type: text/calendar; method=REQUEST; charset=utf-8\r\n\r\n" + Event("REQUEST") + "\r\n--b--\r\n",
            Header("multipart/signed; protocol=\"application/pkcs7-signature\"; boundary=b") + "--b\r\nContent-Type: text/plain\r\n\r\nsigned\r\n--b\r\nContent-Type: application/pkcs7-signature; name=smime.p7s\r\nContent-Transfer-Encoding: base64\r\n\r\nMAA=\r\n--b--\r\n",
            Header("multipart/encrypted; protocol=\"application/pgp-encrypted\"; boundary=b") + "--b\r\nContent-Type: application/pgp-encrypted\r\n\r\nVersion: 1\r\n--b\r\nContent-Type: application/octet-stream\r\n\r\n-----BEGIN PGP MESSAGE-----\r\n--b--\r\n",
            Header("text/x-moz-deleted; name=\"Deleted: a.bin\"") + "\r\n",
            Header("text/plain") + "one\r\n\r\nFrom somebody else\r\nSubject: b\r\n\r\ntwo\r\n",      // a new mail or text: nobody can tell
            "begin 644 a.txt\r\n#0V%T\r\n`\r\nend\r\n", "Subject: =?iso-2022-jp?B?GyRCJCIbKEI=?= =?utf-8?q?a_b?=\r\nX-Mozilla-Status: 0001\r\nX-Mozilla-Keys: $label1 own\r\n\r\nx"),
        "settings" => Texts("user_pref(\"mailnews.tags.k1.tag\", \"R\\u00f8d \\\"x\\\" \\\\ \\n\");\r\nuser_pref(\"mailnews.tags.k1.color\", \"#FF0000\");", "\\x41\\u00e5\\uD83D\\uDCE6'\\'",
            "user_pref(\"mail.server.server1.directory-rel\", \"[ProfD]Mail/a\");\nuser_pref(\"mail.server.server1.name\", \"A\");\nuser_pref(\"calendar.registry.c1.name\", \"B\");\nuser_pref(\"ldap_2.servers.x.filename\", \"a.sqlite\");",
            "<?xml version=\"1.0\"?><categories default=\"x\" xmlns=\"CategoryList.xsd\"><category name=\"Red\" color=\"0\" keyboardShortcut=\"0\"/></categories>", "a&utf7,b+-\u2028\uD83D\uDCE6\uFFFF"),
        "msf" => Texts(Mork, $"Folder \u00E5 (1)$\\{S}AND (subject,contains,x){S}mailbox://nobody@Local%20Folders/Inbox|mailbox://nobody@Local%20Folders/Sent{S}\u0001\u0000\u0005\u0000\u0001\u0001$label1 own{S}\u0002\u0002a@example.com{S}\u0001\u0003cur/x{S}"),
        "vcard" => Texts(Vcard, Old, Vcard.Replace("4.0", "3.0").Replace("PREF=1", "TYPE=PREF"), "N:a\\;b;c\r\nFN:x\r\nX-MOZ:1\r\nEMAIL:mailto:b@example.com", "BDAY;VALUE=text:circa 1800\r\nFN:x\r\nADR:Box;Ext;Street\\, 2;A,B;Region;1;DK"),
        "search" => Texts($"OR (subject,contains,x) OR (from,is,a@example.com){S}mailbox://nobody@Local%20Folders/Inbox{S}\u0001AND (tag,contains,$label1) AND (date,is after,1-Jan-2026){S}x|y{S}\u0000",
            "AND (body,doesn't contain,\"a) b\") AND (size,is greater than,20) AND (status,isn't,read)", $"ALL{S}x{S}", "OR (status,is,read) OR (status,is,flagged) OR (priority,is,Normal)", "AND (attachment,is,true) AND (priority,is higher than,Normal) AND (to or cc,begins with,b)", "uri=mailbox://a\nscope=b\nterms=AND (subject,is,x)\nsearchOnline=true\n"),
        "ical" => Texts($"RRULE:FREQ=WEEKLY;BYDAY=MO,WE;UNTIL=20261231T225959Z\nEXDATE;TZID=Europe/Copenhagen:20260112T090000,20260119T090000{S}\u0010\u0000\u0001\u0000",
            "ATTENDEE;CN=\"Bo; B\";ROLE=REQ-PARTICIPANT;PARTSTAT=ACCEPTED;RSVP=TRUE:mailto:bo@example.com\nORGANIZER;CN=Anna:mailto:anna@example.com", "BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER;VALUE=DURATION:-PT15M\r\nDESCRIPTION:x\r\nEND:VALARM", "BEGIN:VALARM\r\nTRIGGER;VALUE=DATE-TIME:20260101T090000Z\r\nEND:VALARM",
            "ATTACH;FMTTYPE=text/plain;ENCODING=BASE64;VALUE=BINARY:eA==", "ATTACH:data:text/plain;base64,eA==", "ATTACH;FILENAME=a.txt:file:///C:/a.txt", "a,b\\,c,d", $"\u00C5sa \"O^\n B\"{S}asa.b{S}\u0080\u0051\u0001\u0001", "BEGIN:VTIMEZONE\r\nTZID:Custom\r\nEND:VTIMEZONE", "040000008200E00074C5B7101A82E008"),
        "series" => new[]
        {
            "RRULE:FREQ=DAILY;INTERVAL=3;COUNT=10", "RRULE:FREQ=WEEKLY;BYDAY=MO,TU,FR;INTERVAL=2;WKST=SU", "RRULE:FREQ=MONTHLY;BYDAY=2TU;COUNT=20", "RRULE:FREQ=MONTHLY;BYDAY=-1FR", "RRULE:FREQ=MONTHLY;BYMONTHDAY=31", "RRULE:FREQ=MONTHLY;BYMONTHDAY=-1;INTERVAL=2",
            "RRULE:FREQ=YEARLY;BYMONTH=2;BYMONTHDAY=29", "RRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=4TH", "RRULE:FREQ=WEEKLY;UNTIL=20301231T230000Z;BYDAY=SU", "RRULE:FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1", "RRULE:FREQ=DAILY;BYDAY=SA,SU;BYMONTH=1,7", "RRULE:FREQ=YEARLY",
            "RRULE:FREQ=MONTHLY;BYDAY=FR;BYMONTHDAY=13", "RRULE:FREQ=WEEKLY;COUNT=5\nEXDATE:20260112T090000Z\nRDATE:20260113T090000Z", "RRULE:FREQ=HOURLY;INTERVAL=5;COUNT=9", "RRULE:FREQ=YEARLY;BYMONTH=3,9;BYMONTHDAY=1,15;COUNT=9",
        }.SelectMany((rule, i) => new[] { Series((byte)i, 9000 + i * 97, i * 61, rule), Series((byte)(0x81 + i), 12000 + i * 31, 0, rule) }),
        "meeting" => new[] { "REQUEST", "CANCEL", "REPLY", "PUBLISH" }.SelectMany((m, i) => Texts((char)i + Event(m), (char)i + Event(m).Replace("LOCATION:Room", "LOCATION:Room\\, 2\\nup").Replace("SEQUENCE:0", "SEQUENCE:3").Replace("TRANSP:OPAQUE\r\n", "")))
            .Concat(Texts($"\u0000\u0001x{S}\u0001\u0002\u0003\u0004{S}\u0001\u0082y{S}\u0001{S}\u0002\u0084\u00E5{S}text{S}\u0000\u0003z{S}\u0005{S}")),
        "text" => Built(),
        "roundtrip" => Built().Select((b, i) => (byte[])[(byte)i, .. b]).Concat(Built().Select((b, i) => (byte[])[(byte)(i + 1), .. b])),
        "rtf" => Texts($"\u0001Hello \u00E5 \u6771 \\{{x}}\nnext{S}", "\\ansi\\ansicpg1252{\\fonttbl{\\f0\\fcharset128 MS Gothic;}{\\f1\\fcharset204 Arial;}}\\f0 \\'82\\'a0\\f1 \\'c0\\par\\u-10179?\\u-8936?}",
            "\\ansi\\fromhtml1{\\*\\htmltag64 <p>}\\htmlrtf \\b\\htmlrtf0 a{\\*\\htmltag84 &amp;}\\'e5{\\*\\htmltag72 </p>}}", "\\ansi\\trowd\\cellx1000\\cellx2000 a\\cell b\\cell\\row{\\field{\\*\\fldinst HYPERLINK \"https://example.com/\"}{\\fldrslt link}}{\\pict\\pngblip 89504e47}{\\*\\pn\\pnlvlblt}\\bullet\\tab x}", "\\mac\\uc2\\u229ab\\bin3 xyz\\'e5}"),
        "contacts-db" => Texts($"\u0001\u0000\u0000\u0005BEGIN:VCARD\r\nFN:Odd\r\nEND:VCARD{S}\u0001\u0003\u0001\u0007{S}\u0041\u0001\u0003ab{S}\u000E\u0005l{S}\u0005n{S}\u0000{S}\u000F\u0005l{S}\u0005odd0{S}", "\u0000\u0010\u0000\u0000\u0005\u0064\u0004\u0001\u0001"),
        "calendar-db" => Texts($"\u0001\u0000\u0003\u0000\u0005\u0006\u0007\u0005Odd{S}\u0004\u0001{S}\u0004\u0002{S}\u0005Europe/Paris{S}\u0003\u0005RRULE:FREQ=DAILY{S}\u0004\u0000\u0003text{S}\u0006\u0001\u0005BEGIN:VALARM\r\nTRIGGER:-PT5M\r\nEND:VALARM{S}", "\u0000\u0010\u0000\u0000\u0005\u0064\u0004\u0001\u0001", $"\u0001\u0002\u0002\u0000\u0006\u0008\u0005T{S}\u0004\u0001{S}\u0001\u0032{S}\u0007\u0000\u0001\u0001{S}\u0000{S}\u0005ATTENDEE:mailto:a@example.com{S}"),
        "pst" => Enumerable.Range(0, 40).Select(i => (byte[])[(byte)(i % 4), (byte)(i * 7), 0, (byte)(i * 13), (byte)(i % 5), (byte)i, (byte)(i * 3), (byte)i, 0]),
        "clean" => CleanTarget.FirstInputs(),
        // For each set: whole letters, letters of four and three bytes, tables that change, and a letter that is cut off.
        "charset" => CharsetTarget.Pages.SelectMany((_, page) => new byte[][]
        {
            [0xB0, 0xA1, 0x41, 0xC8, 0xA3, 0x0A, 0xA4, 0xA2, 0x62], [0x81, 0x30, 0x81, 0x30, 0x90, 0x30, 0x81, 0x30, 0x8F, 0xA2, 0xAF, 0x82, 0xA0, 0x88, 0x62, 0xE5], [0x61, 0x81, 0x0A, 0xFF, 0x80, 0xB0, 0x41, 0x81, 0x30, 0x81],
            [0x1B, 0x24, 0x42, 0x24, 0x22, 0x2D, 0x35, 0x7C, 0x71, 0x1B, 0x28, 0x42, 0x61, 0x1B, 0x28, 0x4A, 0x5C, 0x1B, 0x24, 0x42, 0x24, 0x0A, 0x24], [.. "Plain text"u8],
        }.Select((text, i) => (byte[])[(byte)page, (byte)(i * 37 + page), (byte)i, .. text])),
        "planted" => Texts("// <!-- <mdb:mork:z v=\"1.4\"/> -->\n< <(a=c)>(80=a)(81=b)>\n{1:^80 {(k^81:c)} }\n"),
        _ => [],
    };

    private static IEnumerable<byte[]> Texts(params string[] texts) => texts.Select(Encoding.UTF8.GetBytes);

    private static string Header(string type) => $"From: Anna <anna@example.com>\r\nTo: bo@example.org\r\nSubject: Test\r\nMessage-ID: <m1@example.com>\r\nDate: Thu, 1 Jan 2026 10:00:00 +0100\r\nMIME-Version: 1.0\r\nContent-Type: {type}\r\n\r\n";

    private static byte[] Series(byte zone, int day, int minute, string lines) => [zone, (byte)day, (byte)(day >> 8), (byte)minute, (byte)(minute >> 8), .. Encoding.UTF8.GetBytes(lines)];

    private static IEnumerable<byte[]> Built()
    {
        (string Subject, string Text, string Html)[] mails =
        [
            ("Hello", "one\ntwo", "bold & <x>"), ("R\u00F8d gr\u00F8d", "bl\u00E5b\u00E6r\n", "\u00E6\u00F8\u00E5"), ("\u041F\u0440\u0438\u0432\u0435\u0442", "\u0434\u043E\u043C", "\u0434\u043E\u043C"), ("\u6771\u4EAC", "\u6771\u4EAC \u30C6\u30B9\u30C8", "\u65E5\u672C"),
            ("\u03B1\u03B2", "\u03B1\u03B2\u03B3", "\u03B1"), ("\u0645\u0631\u062D\u0628\u0627", "\u0645\u0631", "\u0628\u0627"), ("\uD83D\uDCE6 box", "\uD83D\uDCE6\ta  b ", "\uD83D\uDCE6"), ("", "", ""),
        ];
        for (int i = 0; i < 24; i++)
        {
            var (subject, text, html) = mails[i % mails.Length];
            byte[] start = [(byte)i, (byte)(i % 12)];
            yield return [.. start, .. Encoding.UTF8.GetBytes(subject + S + text + S + html + S + (i % 3 == 0 ? "" : $"fil \u00E5 {i}.txt{S}bytes{S}"))];
        }
    }

    private static string Event(string method) => $"BEGIN:VCALENDAR\r\nPRODID:-//Example//EN\r\nVERSION:2.0\r\nMETHOD:{method}\r\nBEGIN:VEVENT\r\nUID:e1@example.com\r\nDTSTAMP:20260101T080000Z\r\nDTSTART:20260105T090000Z\r\nDTEND:20260105T100000Z\r\nSUMMARY:Plan\r\nLOCATION:Room\r\nSEQUENCE:0\r\n" +
        (method == "CANCEL" ? "STATUS:CANCELLED\r\n" : "") + $"ORGANIZER;CN=Anna:mailto:anna@example.com\r\nATTENDEE;CN=Bo;ROLE=REQ-PARTICIPANT;PARTSTAT={(method == "REPLY" ? "ACCEPTED" : "NEEDS-ACTION;RSVP=TRUE")}:mailto:bo@example.com\r\nTRANSP:OPAQUE\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
}
