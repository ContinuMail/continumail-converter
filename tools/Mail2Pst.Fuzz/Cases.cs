// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
namespace Mail2Pst.Fuzz;

/// <summary>An input that showed a fault.</summary>
/// <param name="Finding">The name of the finding while it is open, and null once it is fixed. The test fails until this is changed, so no fix is left without its test.</param>
public sealed record FuzzCase(string Target, string Name, string Input, string? Finding = null);

/// <summary>The smallest input for each finding. All are synthetic.</summary>
public static class Cases
{
    public static readonly FuzzCase[] All =
    [
        new("pst", "H1 file of a kept original", "Ya8AYQBhYWEA"),
        new("pst", "H1 recipients of a kept original", "YcsAeQQdYWEA"),
        new("clean", "page of an index that is below itself", "AAAAAADzAQAA"),
        new("clean", "index far outside the file", "CAkAAAD3CgEA"),
        new("clean", "lists of subnodes with very many ways and no loop", "AQEAAADyAgEA"),
        new("clean", "list of subnodes that leads back to itself", "AQAAAADyAQAA"),
        new("clean", "allocation map that calls its own page free", "AAEAAAAAAAAA"),
        new("clean", "mail attached to itself, in a PST with originals", "CAAAAADxAQAA"),
        new("clean", "three attached mails that lead back, in 3^16 ways", "CAEAAADxAQAA"),
        new("vcard", "H2 character set that the platform refuses", "YTtDSGFSU0VUPVVURi03O0VOQ09ESU5HPVFVT1RFRC1QUklOVGFCTEU6"),
        new("ical", "H3 time zone of one backslash", "XA=="),
        new("ical", "H3 time zone that is a folder", "RXVyb3BlLw=="),
        new("mbox", "H8 file that ends in a subject", "RnJvbSAKU3ViamVjdDqg"),
        new("mbox", "H8 file that ends in the name of a file", "RnJvbSAKQ29udGVudC1UeXBlOmEvYTthPf8="),
        new("mail", "H10 a scan that says a mail is lost, and the conversion has it", "Q29udGVudC1UeXBlOm1lc3NhZ2UvcmZjODIyCgo6CkNvbnRlbnQtVHlwZTptdWx0aXBhcnQvc2lnbmVkO3Byb3RvY29sPSJhcHBsaWNhdGlvbi9wa2NzNy1zaWduYXR1cmUiYm91bmRhcnk9YgoKLS1iCi0tYgoK"),
        new("text", "utf-16 with the line ends of quoted-printable", "ABce5p2x"),
        new("vcard", "nameless line with only an escaped line end", "XG4="),
        new("vcard", "H2 bytes that are not in the character set of the card", "QkVHSU46VkNBUkQNClZFUlNJT046Mi4xDQpOO0NIQVJTRVQ9VVRGLTc7RU5DT0RJTkc9UVVPVEVELVBSSU5UQUJMRTo9Q4czR0VOREVSOjtCbw1tClRFTDtIT01FO0ZBWDoxMjM0NTY3Nw0KUEhPVE87RU5DT0RJTkc9QkE7UwAAAHJlZQ0KQztCbw1tClRFTDtIT01lbmlvJzsxO0pQRUc6LzRqLzRBQVFFTk9ESU5BRElOQVJEDQo="),
        new("vcard", "fold inside the word that ends the rule about folds", "UVUKIE9URUQtUFJJTlRhQkxFYT3/"),
        new("vcard", "line of a dot and a colon", "Ljo="),
        new("vcard", "line of a group name only", "YS46"),
        new("meeting", "NUL behind the version of a meeting", "AkJFR0lOOlZDQUxFTkRBUgpQUk9ESUQ6Ck1FVEhPRDpSRVBMWQpCRUdJTjpWRVZFTlQKVUlEOmEKRFRTVEFNUDoyMDAwMDEwMVQwMDAwMDBaDUNSRUFURUQ6CkRUU1RBUlQ6MjAwMDAxMDVUMDAwMDAwWgpEVEVORDoyMDAwMDEwNVQwMDAwMDBaClNVTU1BUlk6ClNFUVVFTkNFOjAACk9SR0FOSVpFUjtDTj1Bbm5hOm1haWx0bzphbm5hQGV4YW1wbGUuY29tCkFUVEVOREVFO0NOPUJvO1JPTEU9UkVRLVBhUlRJQ0lQYU5UO1BhUlRTVGFUPWFDQ0VQVEVEOm1haWx0bzpib0BleGFtcGxlLmNvbQpUUkFOU1A6CkVORDpWRVZFTlQKRU5EOlZDQUxFTkRBUg=="),
        new("meeting", "fold inside the word that begins the meeting", "AkJFR0lOOlZDQUxFTkRBUgpQUk9ESUQ6Ck1FVEhPRDpSRVBMWQpCRQogR0lOOlZFVkVOVApVSUQ6YQpEVFNUQU1QOjIwMDAwMTAxVDAwMDAwMFoNREVTQ1JJUFRJT046CkRUU1RBUlQ6MjAwMDAxMDVUMDAwMDAwWgpEVEVORDoyMDAwMDEwNVQwMDAwMDBaDVNUQVRVUzpDT05GSVJNRUQKTE9DQVRJT046Ck9SR0FOSVpFUjtDTj1Bbm5hOm1haWx0bzphbm5hQGV4YW1wbGUuY29tCkFUVEVOREVFO0NOPUJvO1JPTEU9UkVRLVBhUlRJQ0lQYU5UO1BhUlRTVGFUPWFDQ0VQVEVEOm1haWx0bzpib0BleGFtcGxlLmNvbQpUUkFOU1A6CkVORDpWRVZFTlQKRU5EOlZDQUxFTkRBUg=="),
        new("settings", "H4 a NUL among the digits of a code", "XHhhAA=="),
        new("settings", "H5 version of the XML with the categories", "PD94bWwgdmVyc2lvbj0iMS4wYSI/Pg=="),
    ];
}
