// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using MimeKit;
using Xunit;
using Ics = Mail2Pst.Core.Tests.Reverse.Items.Ics;

namespace Mail2Pst.Core.Tests.Changes;

/// <summary>What a reader finds in an export: one text for each mail, contact, list, appointment and task, with every value that a person can see.</summary>
internal static class Meaning
{
    private static readonly CultureInfo Same = CultureInfo.InvariantCulture;

    /// <param name="exact">With the IDs and all lines of the calendars, not only with what they mean.</param>
    internal static List<string> Of(Mail2Pst.Core.Reverse.ExportReport report, string root, bool exact = true) => [.. Mails(report, root).Concat(Contacts(root)).Concat(Items(root, exact)).Order(StringComparer.Ordinal)];

    internal static string HashOf(byte[] data) => Convert.ToHexString(SHA256.HashData(data))[..16];

    internal static IEnumerable<string> Mails(Mail2Pst.Core.Reverse.ExportReport report, string root)
    {
        string mail = Path.Combine(root, "Mail", "ContinuMail");
        foreach (string path in report.MboxFiles)
        {
            string folder = Path.GetRelativePath(mail, path).Replace('\\', '/').Replace(".sbd/", "/");
            using FileStream file = File.OpenRead(path);
            if (file.Length == 0) continue;
            var parser = new MimeParser(file, MimeFormat.Mbox);
            while (!parser.IsEndOfStream)
            {
                MimeMessage m = parser.ParseMessage();
                int state = Convert.ToInt32(m.Headers["X-Mozilla-Status"] ?? "0", 16);
                yield return $"mail|{folder}|{Of(m)}|tags={string.Join(' ', (m.Headers["X-Mozilla-Keys"] ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal))}|state={state & 0x1007:X}";
            }
        }
    }

    private static string Of(MimeMessage m)
    {
        static string People(InternetAddressList list) => string.Join(',', list.Mailboxes.Select(a => $"{a.Name}<{a.Address}>"));
        static string Text(string? text) => text is null ? "-" : HashOf(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n").TrimEnd()));
        IEnumerable<string> files = m.BodyParts.Where(p => p is MessagePart || p is MimePart { FileName: not null } or MimePart { ContentId: not null }).Select(p =>
        {
            if (p is MessagePart inner) { Assert.NotNull(inner.Message); return "{" + Of(inner.Message) + "}"; }
            using var data = new MemoryStream();
            var file = (MimePart)p;
            Assert.NotNull(file.Content);
            file.Content.DecodeTo(data);
            return $"{file.FileName}<{p.ContentId}>{HashOf(data.ToArray())}";
        });
        return string.Create(Same, $"{m.Subject?.Trim()}|{m.MessageId}|{m.Date.UtcDateTime:s}|from={People(m.From)}|to={People(m.To)}|cc={People(m.Cc)}|bcc={People(m.Bcc)}|plain={Text(m.TextBody)}|rich={Text(m.HtmlBody)}|files={string.Join(',', files)}");
    }

    internal static IEnumerable<string> Contacts(string root)
    {
        foreach (string path in Directory.EnumerateFiles(root, "abook*.sqlite").Concat(Directory.EnumerateFiles(root, "history.sqlite")).Order(StringComparer.Ordinal))
        {
            using var db = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
            db.Open();
            List<string[]> Rows(string query)
            {
                using SqliteCommand command = db.CreateCommand();
                command.CommandText = query;
                using SqliteDataReader reader = command.ExecuteReader();
                var rows = new List<string[]>();
                while (reader.Read()) rows.Add([.. Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "" : reader.GetValue(i).ToString()!)]);
                return rows;
            }
            var cards = Rows("SELECT card, name, value FROM properties").GroupBy(r => r[0]).ToDictionary(g => g.Key, g => g.ToList());
            string NameOf(string card) => cards[card].Find(r => r[1] == "DisplayName")?[2] ?? "?";
            foreach (List<string[]> card in cards.Values)
                yield return "contact|" + string.Join('|', card.Where(r => r[1] is "DisplayName" or "PrimaryEmail" or "SecondEmail" or "CellularNumber" or "Notes").Select(r => r[1] + "=" + r[2]).Order(StringComparer.Ordinal));
            foreach (string[] list in Rows("SELECT uid, name FROM lists"))
                yield return $"list|{list[1]}|" + string.Join(',', Rows($"SELECT card FROM list_cards WHERE list = '{list[0]}'").Select(r => NameOf(r[0])).Order(StringComparer.Ordinal));
        }
    }

    private static readonly HashSet<string> Seen = ["SUMMARY", "DESCRIPTION", "LOCATION", "DTSTART", "DTEND", "DUE", "RRULE", "RECURRENCE-ID", "EXDATE", "STATUS", "PRIORITY", "TRIGGER"];

    internal static IEnumerable<string> Items(string root, bool exact)
    {
        string calendars = Path.Combine(root, "Calendars");
        if (!Directory.Exists(calendars)) yield break;
        foreach (string path in Directory.EnumerateFiles(calendars, "*.ics"))
            foreach (Ics item in Ics.Read(File.ReadAllText(path)).Parts[0].Parts.Where(p => p.Kind is "VEVENT" or "VTODO"))
                yield return $"{item.Kind}|{Path.GetFileName(path)}|" + (exact ? item.Canon().Replace("\n", "|") : string.Join('|', Lines(item).Order(StringComparer.Ordinal)));

        // The text of a reminder is not shown, and a weekly rule without a day has the day of the start.
        static IEnumerable<string> Lines(Ics item) => item.Lines.Where(l => Seen.Contains(Ics.NameOf(l)) && !(item.Kind == "VALARM" && l.StartsWith("DESCRIPTION", StringComparison.Ordinal))).Select(l => Ics.NameOf(l) + ":" + Value(item, l)).Concat(item.Parts.SelectMany(Lines));
        static string Value(Ics item, string line) => Ics.NameOf(line) != "RRULE" ? Ics.ValueOf(line)
            : Ics.ValueOf(line).Replace(";BYDAY=" + DateTime.ParseExact(item.First("DTSTART")![..8], "yyyyMMdd", Same).ToString("ddd", Same)[..2].ToUpperInvariant() + ";", ";");
    }
}
